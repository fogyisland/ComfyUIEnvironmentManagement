using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Tests.Fakes;
using Xunit;
using EnvModel = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T9:<see cref="DestructiveTools"/> 的单元测试(L3 破坏性 —— 环境 / 节点 / 批量更新)。
///
/// <para><b>进程 / 磁盘边界</b>:本文件里<b>没有任何一个 tool 真的删过目录、真的跑过 git</b> ——
/// 删除走 <see cref="IEnvDeleter"/> 端口的 fake、批量更新走 <see cref="IBulkUpdater"/> 端口的 fake、
/// 节点卸载走 <see cref="NodeOperations"/> 的派生替身(<c>UninstallAsync</c> 是 <c>virtual</c>)
/// ⇒ 测试绝不能碰真实环境。</para>
///
/// <para><b>🔴 本文件的核心不变量是「破坏性操作在没票据时绝不能发生」</b>:
/// 每一条 execute 测试都有两条断言 —— ① 返回<b>正确的错误码</b>;
/// ② <b>服务层的调用次数 == 0</b>(证明不是「执行了但报错了」而是「根本没执行」)。</para>
///
/// <para><b>🔴 preview 与 execute 必须共用一个 <see cref="McpConfirmStore"/></b>(Ruling 87):
/// 生产里它是 singleton;测试里也刻意让两边拿同一个实例,
/// 这样「preview 签的票能不能被 execute 用掉」这条不变量才测得出来
/// (若两边各拿一个 store,测试会永远绿,测不出装配错误)。</para>
/// </summary>
public sealed class DestructiveToolsTests : IDisposable
{
    private readonly TestDb _db = new();

    // —— fake 替身 ————————————————————————————————————————————————

    /// <summary>内存版环境仓库 —— 不碰 SQLite,也不碰磁盘。</summary>
    private sealed class FakeEnvironmentRepository : IEnvironmentRepository
    {
        private readonly List<EnvModel> _envs = new();

        public FakeEnvironmentRepository(params EnvModel[] envs)
        {
            _envs.AddRange(envs);
        }

        public List<EnvModel> ListAll() => _envs.ToList();

        public EnvModel? Get(string envId)
            => _envs.FirstOrDefault(env => string.Equals(env.Id, envId, StringComparison.Ordinal));

        public void Upsert(EnvModel env)
        {
            var index = _envs.FindIndex(item => string.Equals(item.Id, env.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                _envs[index] = env;
                return;
            }

            _envs.Add(env);
        }

        public int? GetMaxPort() => null;

        public int CountByStatus(string status)
            => _envs.Count(env => string.Equals(env.Status, status, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>内存版节点仓库。</summary>
    private sealed class FakeNodeRepository : INodeRepository
    {
        private readonly List<ScannedNode> _nodes = new();

        public FakeNodeRepository(params ScannedNode[] nodes)
        {
            _nodes.AddRange(nodes);
        }

        /// <summary>登记一个节点(测试里逐个加节点时用)。</summary>
        public void Upsert(ScannedNode node)
        {
            var index = _nodes.FindIndex(item => string.Equals(item.Id, node.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                _nodes[index] = node;
                return;
            }

            _nodes.Add(node);
        }

        public Task<long> CountAllAsync(CancellationToken ct = default)
            => Task.FromResult((long)_nodes.Count);

        public List<ScannedNode> ListByEnv(string envId)
            => _nodes.Where(node => string.Equals(node.EnvId, envId, StringComparison.Ordinal)).ToList();

        public ScannedNode? Get(string nodeId)
            => _nodes.FirstOrDefault(node => string.Equals(node.Id, nodeId, StringComparison.Ordinal));
    }

    /// <summary>
    /// 假的环境删除端口 —— <b>记录调用,绝不真删目录</b>。
    /// </summary>
    private sealed class FakeEnvDeleter : IEnvDeleter
    {
        /// <summary>删除被调用的次数。</summary>
        public int DeleteCallCount { get; private set; }

        /// <summary>被删除的环境 id。</summary>
        public string? LastEnvId { get; private set; }

        /// <summary>被删除的环境根路径。</summary>
        public string? LastRootPath { get; private set; }

        /// <summary>要抛的异常(null ⇒ 正常返回)。</summary>
        public Exception? ThrowOnDelete { get; set; }

        public Task DeleteAsync(EnvModel env, CancellationToken ct)
        {
            DeleteCallCount++;
            LastEnvId = env.Id;
            LastRootPath = env.RootPath;

            if (ThrowOnDelete is not null)
            {
                throw ThrowOnDelete;
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 假的批量更新端口 —— <b>记录调用,绝不真跑 git</b>。
    /// </summary>
    private sealed class FakeBulkUpdater : IBulkUpdater
    {
        /// <summary>更新被调用的次数。</summary>
        public int StartCallCount { get; private set; }

        /// <summary>最近一次收到的 job 列表。</summary>
        public IReadOnlyList<BulkUpdateJob> LastJobs { get; private set; } = Array.Empty<BulkUpdateJob>();

        /// <summary>要返回的汇总。</summary>
        public BulkUpdateSummary Summary { get; set; } = new(
            0, 0, 0, 0, new List<BulkUpdateRow>());

        public Task<BulkUpdateSummary> StartAsync(
            IReadOnlyList<BulkUpdateJob> jobs,
            CancellationToken ct = default,
            IProgress<string>? log = null)
        {
            StartCallCount++;
            LastJobs = jobs.ToList();
            return Task.FromResult(Summary);
        }
    }

    /// <summary>
    /// 假的节点操作服务 —— 覆写 <c>UninstallAsync</c>(它是 <c>virtual</c>),记录调用参数。
    /// 不跑 git、不删目录、不写库。
    /// </summary>
    private sealed class FakeNodeOperations : NodeOperations
    {
        public FakeNodeOperations(TestDb db)
            : base(
                new GitRunner("git"),
                new EnvironmentRepository(db.Factory),
                new NodeRepository(db.Factory),
                new Settings(),
                new NodeInstallDiffService(
                    (exe, args, timeout, ct) =>
                        Task.FromResult(new ProcessResult(false, -1, string.Empty, string.Empty))))
        {
        }

        /// <summary>卸载被调用的次数。</summary>
        public int UninstallCallCount { get; private set; }

        /// <summary>回滚被调用的次数。</summary>
        public int RollbackCallCount { get; private set; }

        /// <summary>卸载时收到的 nodeId。</summary>
        public string? LastUninstallNodeId { get; private set; }

        /// <summary>回滚时收到的 sha。</summary>
        public string? LastRollbackSha { get; private set; }

        /// <summary>卸载要返回的结果(默认成功)。</summary>
        public NodeOperationResult UninstallResult { get; set; } = NodeOperationResult.Ok("dddd444");

        /// <summary>回滚要返回的结果(默认成功)。</summary>
        public NodeOperationResult RollbackResult { get; set; } = NodeOperationResult.Ok("cccc333");

        public override Task<NodeOperationResult> UninstallAsync(
            string envId,
            string nodeId,
            CancellationToken ct = default)
        {
            UninstallCallCount++;
            LastUninstallNodeId = nodeId;
            return Task.FromResult(UninstallResult);
        }

        public override Task<NodeOperationResult> RollbackAsync(
            string envId,
            string nodeId,
            string sha,
            CancellationToken ct = default)
        {
            RollbackCallCount++;
            LastRollbackSha = sha;
            return Task.FromResult(RollbackResult);
        }
    }

    // —— 测试脚手架 ————————————————————————————————————————————————

    /// <summary>造一个测试用环境。</summary>
    private static EnvModel MakeEnv(string id, string name, string status = "stopped")
        => new()
        {
            Id = id,
            Name = name,
            Status = status,
            RootPath = $@"D:\envs\{name}",
            CustomNodesPath = $@"D:\envs\{name}\ComfyUI\custom_nodes",
            ModelsDirectory = $@"D:\models\{name}",
            ComfyuiLayout = "isolated",
            TemplateKind = "ComfyUI",
        };

    /// <summary>造一个测试用节点。</summary>
    private static ScannedNode MakeNode(string envId, string package)
        => new()
        {
            Id = package,
            EnvId = envId,
            Package = package,
            PackagePath = $@"D:\envs\{envId}\ComfyUI\custom_nodes\{package}",
            Version = "1.2.3",
            Status = "enabled",
            Source = "env",
        };

    /// <summary>被测 tool 的依赖包 —— 避免每个用例都写一长串构造参数。</summary>
    private sealed class Harness
    {
        public Harness(TestDb db)
        {
            Ops = new FakeNodeOperations(db);
        }

        public FakeEnvironmentRepository EnvRepo { get; } = new();

        public FakeNodeRepository NodeRepo { get; } = new();

        public FakeEnvDeleter EnvDeleter { get; } = new();

        public FakeBulkUpdater BulkUpdater { get; } = new();

        public FakeNodeOperations Ops { get; }

        public McpConfirmStore Store { get; } = new();

        public DestructiveTools Tool => new(
            EnvRepo, NodeRepo, EnvDeleter, Ops, BulkUpdater, Store);
    }

    private Harness MakeHarness(
        params EnvModel[] envs)
    {
        var harness = new Harness(_db);
        foreach (var env in envs)
        {
            harness.EnvRepo.Upsert(env);
        }

        return harness;
    }

    public void Dispose()
    {
        _db.Dispose();
    }

    // —— 断言 / 解析辅助 ————————————————————————————————————————

    /// <summary>读错误 envelope 的 code(缺键 ⇒ 失败并打印整段 JSON)。</summary>
    private static string ReadErrorCode(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(
            doc.RootElement.TryGetProperty("error", out var error),
            $"期望结构化错误 envelope,实际: {json}");
        Assert.True(
            error.TryGetProperty("code", out var code),
            $"错误 envelope 里没有 code 字段: {json}");
        return code.GetString() ?? string.Empty;
    }

    /// <summary>读错误 envelope 的 message(缺键 ⇒ 失败并打印整段 JSON)。</summary>
    private static string ReadErrorMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(
            doc.RootElement.TryGetProperty("error", out var error),
            $"期望结构化错误 envelope,实际: {json}");
        Assert.True(
            error.TryGetProperty("message", out var message),
            $"错误 envelope 里没有 message 字段: {json}");
        return message.GetString() ?? string.Empty;
    }

    /// <summary>断言返回的是成功 body(不是错误 envelope),并返回根元素。</summary>
    private static JsonElement AssertSuccess(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.False(
            doc.RootElement.TryGetProperty("error", out _),
            $"期望成功 body,实际拿到错误 envelope:{json}");
        return doc.RootElement.Clone();
    }

    /// <summary>读 preview 返回体里的 confirm_token。</summary>
    private static string ReadConfirmToken(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(
            doc.RootElement.TryGetProperty("confirm_token", out var token),
            $"preview 返回体里没有 confirm_token: {json}");
        var value = token.GetString();
        Assert.False(string.IsNullOrWhiteSpace(value), $"confirm_token 是空的: {json}");
        return value!;
    }

    // —— env_delete_preview ————————————————————————————————————————

    [Fact]
    public async Task EnvDeletePreviewAsync_ReturnsStructuredSummary_WithConfirmToken()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha", "running"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "node-a"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "node-b"));

        var json = await harness.Tool.EnvDeletePreviewAsync("env-1");

        var root = AssertSuccess(json);
        var summary = root.GetProperty("summary");

        Assert.Equal("env_delete", summary.GetProperty("tool").GetString());
        Assert.Equal("env-1", summary.GetProperty("target_id").GetString());
        Assert.Equal("删除环境", summary.GetProperty("action").GetString());

        var detail = summary.GetProperty("detail");
        Assert.Equal("Alpha", detail.GetProperty("env_name").GetString());
        Assert.Equal(@"D:\envs\Alpha", detail.GetProperty("root_path").GetString());
        Assert.Equal("running", detail.GetProperty("status").GetString());
        // 🔴 plan 明确要求:preview 必须返回「将删除:环境名 / 路径 / 节点数」。
        Assert.Equal(2, detail.GetProperty("node_count").GetInt32());

        // 票据 + 有效期。
        Assert.False(string.IsNullOrWhiteSpace(ReadConfirmToken(json)));
        Assert.True(root.GetProperty("expires_in_seconds").GetInt32() > 0);
        Assert.Contains("confirmToken", root.GetProperty("next_step").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnvDeletePreviewAsync_RunningEnv_MentionsAutoStopInRisks()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha", "running"));

        var json = await harness.Tool.EnvDeletePreviewAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var risks = doc.RootElement.GetProperty("summary").GetProperty("risks").GetString();
        Assert.Contains("停止", risks!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnvDeletePreviewAsync_MissingEnvironment_ReturnsEnvNotFound()
    {
        var harness = MakeHarness();

        var json = await harness.Tool.EnvDeletePreviewAsync("env-missing");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
    }

    [Fact]
    public async Task EnvDeletePreviewAsync_BlankEnvId_ReturnsInvalidArgument()
    {
        var harness = MakeHarness();

        var json = await harness.Tool.EnvDeletePreviewAsync("   ");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
    }

    [Fact]
    public async Task EnvDeletePreviewAsync_DoesNotDeleteAnything()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));

        await harness.Tool.EnvDeletePreviewAsync("env-1");

        // 🔴 preview 是只读的 —— 一个删除动作都不许发生。
        Assert.Equal(0, harness.EnvDeleter.DeleteCallCount);
    }

    // —— env_delete ————————————————————————————————————————————

    [Fact]
    public async Task EnvDeleteAsync_WithValidToken_DeletesEnvironment()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var token = ReadConfirmToken(await harness.Tool.EnvDeletePreviewAsync("env-1"));

        var json = await harness.Tool.EnvDeleteAsync("env-1", token);

        var root = AssertSuccess(json);
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("env_delete", root.GetProperty("operation").GetString());
        Assert.Equal("env-1", root.GetProperty("env_id").GetString());
        Assert.Equal(@"D:\envs\Alpha", root.GetProperty("deleted_root_path").GetString());

        Assert.Equal(1, harness.EnvDeleter.DeleteCallCount);
        Assert.Equal("env-1", harness.EnvDeleter.LastEnvId);
    }

    [Fact]
    public async Task EnvDeleteAsync_WithoutToken_ReturnsConfirmRequired_AndDoesNotDelete()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));

        var json = await harness.Tool.EnvDeleteAsync("env-1", null);

        Assert.Equal(McpErrorMapper.ConfirmRequired, ReadErrorCode(json));
        // 🔴 关键断言:没有票据 ⇒ 绝不能删。
        Assert.Equal(0, harness.EnvDeleter.DeleteCallCount);
    }

    [Fact]
    public async Task EnvDeleteAsync_WithWrongToken_ReturnsConfirmInvalid_AndDoesNotDelete()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));

        var json = await harness.Tool.EnvDeleteAsync("env-1", "not-a-real-token");

        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(json));
        Assert.Equal(0, harness.EnvDeleter.DeleteCallCount);
    }

    [Fact]
    public async Task EnvDeleteAsync_TokenIsOneShot()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var token = ReadConfirmToken(await harness.Tool.EnvDeletePreviewAsync("env-1"));

        AssertSuccess(await harness.Tool.EnvDeleteAsync("env-1", token));
        Assert.Equal(1, harness.EnvDeleter.DeleteCallCount);

        var second = await harness.Tool.EnvDeleteAsync("env-1", token);
        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(second));
        Assert.Equal(1, harness.EnvDeleter.DeleteCallCount);
    }

    [Fact]
    public async Task EnvDeleteAsync_TokenForAnotherEnv_ReturnsConfirmInvalid_AndDoesNotDelete()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"), MakeEnv("env-2", "Beta"));
        var token = ReadConfirmToken(await harness.Tool.EnvDeletePreviewAsync("env-1"));

        var json = await harness.Tool.EnvDeleteAsync("env-2", token);

        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(json));
        Assert.Equal(0, harness.EnvDeleter.DeleteCallCount);
    }

    /// <summary>
    /// 🔴 错误码优先级:<b>目标不存在 ⇒ 一律先报 ENV_NOT_FOUND</b>,哪怕票据也是错的。
    ///
    /// <para>理由:目标不存在时,AI 唯一能做的修复是「换个对的 env id」;
    /// 若先报 CONFIRM_INVALID,AI 会去重新 preview —— 而 preview 同样报
    /// ENV_NOT_FOUND ⇒ AI 陷入「重拿票据 → 再失败」的死循环,永远看不到真正的原因。</para>
    /// </summary>
    [Fact]
    public async Task EnvDeleteAsync_MissingEnvironment_ReturnsEnvNotFound_EvenWithWrongToken()
    {
        var harness = MakeHarness();

        var json = await harness.Tool.EnvDeleteAsync("env-missing", "some-token");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, harness.EnvDeleter.DeleteCallCount);
    }

    /// <summary>
    /// 同一条优先级规则的另一半:<b>环境存在但票据不对 ⇒ CONFIRM_INVALID</b>。
    /// (两条合起来锁住「先查存在性、再校验票据」的顺序,防止有人以后把它改回去。)
    /// </summary>
    [Fact]
    public async Task EnvDeleteAsync_ExistingEnvironment_WithWrongToken_ReturnsConfirmInvalid()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));

        var json = await harness.Tool.EnvDeleteAsync("env-1", "wrong-token");

        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(json));
        Assert.Equal(0, harness.EnvDeleter.DeleteCallCount);
    }

    [Fact]
    public async Task EnvDeleteAsync_ServiceThrowsDeleteException_IsPropagatedAsEnvDeleteFailed()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.EnvDeleter.ThrowOnDelete =
            new EnvDeleterService.DeleteException("DELETE_DIR_FAILED", "目录删除失败 (3 次重试用尽)");

        var token = ReadConfirmToken(await harness.Tool.EnvDeletePreviewAsync("env-1"));
        var json = await harness.Tool.EnvDeleteAsync("env-1", token);

        Assert.Equal(McpErrorMapper.EnvDeleteFailed, ReadErrorCode(json));
        Assert.Equal(1, harness.EnvDeleter.DeleteCallCount);
    }

    // —— node_uninstall_preview ——————————————————————————————————

    [Fact]
    public async Task NodeUninstallPreviewAsync_ReturnsStructuredSummary_WithConfirmToken()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        var json = await harness.Tool.NodeUninstallPreviewAsync("env-1", "my-node");

        var root = AssertSuccess(json);
        var summary = root.GetProperty("summary");
        Assert.Equal("node_uninstall", summary.GetProperty("tool").GetString());

        var detail = summary.GetProperty("detail");
        Assert.Equal("Alpha", detail.GetProperty("env_name").GetString());
        Assert.Equal("my-node", detail.GetProperty("node_id").GetString());
        Assert.Equal("my-node", detail.GetProperty("package").GetString());
        Assert.Equal("1.2.3", detail.GetProperty("version").GetString());
        Assert.Equal(
            @"D:\envs\env-1\ComfyUI\custom_nodes\my-node",
            detail.GetProperty("package_path").GetString());

        Assert.False(string.IsNullOrWhiteSpace(ReadConfirmToken(json)));
    }

    [Fact]
    public async Task NodeUninstallPreviewAsync_MissingNode_ReturnsNodeNotFound()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));

        var json = await harness.Tool.NodeUninstallPreviewAsync("env-1", "missing-node");

        Assert.Equal(McpErrorMapper.NodeNotFound, ReadErrorCode(json));
    }

    [Fact]
    public async Task NodeUninstallPreviewAsync_NodeBelongsToAnotherEnv_ReturnsNodeNotFound()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-2", "my-node"));

        var json = await harness.Tool.NodeUninstallPreviewAsync("env-1", "my-node");

        Assert.Equal(McpErrorMapper.NodeNotFound, ReadErrorCode(json));
    }

    [Fact]
    public async Task NodeUninstallPreviewAsync_DoesNotUninstallAnything()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        await harness.Tool.NodeUninstallPreviewAsync("env-1", "my-node");

        Assert.Equal(0, harness.Ops.UninstallCallCount);
    }

    // —— node_uninstall ——————————————————————————————————————————

    [Fact]
    public async Task NodeUninstallAsync_WithValidToken_UninstallsNode()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));
        var token = ReadConfirmToken(await harness.Tool.NodeUninstallPreviewAsync("env-1", "my-node"));

        var json = await harness.Tool.NodeUninstallAsync("env-1", "my-node", token);

        var root = AssertSuccess(json);
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("node_uninstall", root.GetProperty("operation").GetString());
        Assert.Equal("env-1", root.GetProperty("env_id").GetString());
        // 节点 id 放在自己的语义字段 node_id 里 —— 不与 env_delete 共用多义的 target。
        Assert.Equal("my-node", root.GetProperty("node_id").GetString());

        Assert.Equal(1, harness.Ops.UninstallCallCount);
        Assert.Equal("my-node", harness.Ops.LastUninstallNodeId);
    }

    [Fact]
    public async Task NodeUninstallAsync_WithoutToken_ReturnsConfirmRequired_AndDoesNotUninstall()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        var json = await harness.Tool.NodeUninstallAsync("env-1", "my-node", null);

        Assert.Equal(McpErrorMapper.ConfirmRequired, ReadErrorCode(json));
        Assert.Equal(0, harness.Ops.UninstallCallCount);
    }

    [Fact]
    public async Task NodeUninstallAsync_WithWrongToken_ReturnsConfirmInvalid_AndDoesNotUninstall()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        var json = await harness.Tool.NodeUninstallAsync("env-1", "my-node", "bogus-token");

        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(json));
        Assert.Equal(0, harness.Ops.UninstallCallCount);
    }

    /// <summary>
    /// 🔴 同一条错误码优先级规则(目标不存在优先于票据无效)。
    /// 节点不存在 ⇒ NODE_NOT_FOUND;环境不存在 ⇒ ENV_NOT_FOUND。
    /// </summary>
    [Fact]
    public async Task NodeUninstallAsync_MissingNode_ReturnsNodeNotFound_EvenWithWrongToken()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));

        var json = await harness.Tool.NodeUninstallAsync("env-1", "missing-node", "bogus-token");

        Assert.Equal(McpErrorMapper.NodeNotFound, ReadErrorCode(json));
        Assert.Equal(0, harness.Ops.UninstallCallCount);
    }

    /// <summary>
    /// 🔴 环境不存在 ⇒ ENV_NOT_FOUND(先于票据校验)。
    /// </summary>
    [Fact]
    public async Task NodeUninstallAsync_MissingEnvironment_ReturnsEnvNotFound_EvenWithWrongToken()
    {
        var harness = MakeHarness();

        var json = await harness.Tool.NodeUninstallAsync("env-missing", "my-node", "bogus-token");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, harness.Ops.UninstallCallCount);
    }

    [Fact]
    public async Task NodeUninstallAsync_TokenIsOneShot()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));
        var token = ReadConfirmToken(await harness.Tool.NodeUninstallPreviewAsync("env-1", "my-node"));

        AssertSuccess(await harness.Tool.NodeUninstallAsync("env-1", "my-node", token));
        Assert.Equal(1, harness.Ops.UninstallCallCount);

        var second = await harness.Tool.NodeUninstallAsync("env-1", "my-node", token);
        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(second));
        Assert.Equal(1, harness.Ops.UninstallCallCount);
    }

    [Fact]
    public async Task NodeUninstallAsync_OperationFailure_ReturnsGitFailed()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));
        harness.Ops.UninstallResult = NodeOperationResult.Fail("删目录失败:Access denied");
        var token = ReadConfirmToken(await harness.Tool.NodeUninstallPreviewAsync("env-1", "my-node"));

        var json = await harness.Tool.NodeUninstallAsync("env-1", "my-node", token);

        Assert.Equal(McpErrorMapper.GitFailed, ReadErrorCode(json));
        Assert.Contains("Access denied", ReadErrorMessage(json), StringComparison.Ordinal);
        Assert.Equal(1, harness.Ops.UninstallCallCount);
    }

    // —— bulk_update_preview ——————————————————————————————————————

    [Fact]
    public async Task BulkUpdatePreviewAsync_ReturnsStructuredSummary_WithConfirmToken()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"), MakeEnv("env-2", "Beta"));
        var jobs = new[]
        {
            new BulkUpdateJob("env-1", "comfyui", null),
            new BulkUpdateJob("env-2", "node", "my-node"),
        };

        var json = await harness.Tool.BulkUpdatePreviewAsync(jobs);

        var root = AssertSuccess(json);
        var summary = root.GetProperty("summary");
        Assert.Equal("bulk_update", summary.GetProperty("tool").GetString());

        var detail = summary.GetProperty("detail");
        Assert.Equal(2, detail.GetProperty("job_count").GetInt32());

        var items = detail.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("Alpha", items[0].GetProperty("env_name").GetString());
        Assert.Equal("comfyui", items[0].GetProperty("target_kind").GetString());
        Assert.Equal("my-node", items[1].GetProperty("node_id").GetString());

        Assert.False(string.IsNullOrWhiteSpace(ReadConfirmToken(json)));
    }

    [Fact]
    public async Task BulkUpdatePreviewAsync_MissingEnvironment_IsFlaggedInPreview()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var jobs = new[]
        {
            new BulkUpdateJob("env-1", "comfyui", null),
            new BulkUpdateJob("env-gone", "comfyui", null),
        };

        var json = await harness.Tool.BulkUpdatePreviewAsync(jobs);

        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("summary").GetProperty("detail").GetProperty("items");
        Assert.False(items[0].GetProperty("env_missing").GetBoolean());
        Assert.True(items[1].GetProperty("env_missing").GetBoolean());
    }

    [Fact]
    public async Task BulkUpdatePreviewAsync_EmptyJobs_ReturnsInvalidArgument()
    {
        var harness = MakeHarness();

        var json = await harness.Tool.BulkUpdatePreviewAsync(Array.Empty<BulkUpdateJob>());

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
    }

    [Fact]
    public async Task BulkUpdatePreviewAsync_NodeKindWithoutNodeId_ReturnsInvalidArgument()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var jobs = new[] { new BulkUpdateJob("env-1", "node", null) };

        var json = await harness.Tool.BulkUpdatePreviewAsync(jobs);

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
    }

    [Fact]
    public async Task BulkUpdatePreviewAsync_InvalidTargetKind_ReturnsInvalidArgument()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var jobs = new[] { new BulkUpdateJob("env-1", "comfyui_manager_v2", null) };

        var json = await harness.Tool.BulkUpdatePreviewAsync(jobs);

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
    }

    [Fact]
    public async Task BulkUpdatePreviewAsync_DoesNotStartAnyUpdate()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var jobs = new[] { new BulkUpdateJob("env-1", "comfyui", null) };

        await harness.Tool.BulkUpdatePreviewAsync(jobs);

        Assert.Equal(0, harness.BulkUpdater.StartCallCount);
    }

    // —— bulk_update ——————————————————————————————————————————————

    [Fact]
    public async Task BulkUpdateAsync_WithValidToken_StartsUpdate()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.BulkUpdater.Summary = new BulkUpdateSummary(
            1, 1, 0, 0,
            new List<BulkUpdateRow>
            {
                new("env-1", BulkUpdateTargetKind.ComfyUi, "succeeded", null, 12),
            });

        var jobs = new[] { new BulkUpdateJob("env-1", "comfyui", null) };
        var token = ReadConfirmToken(await harness.Tool.BulkUpdatePreviewAsync(jobs));

        var json = await harness.Tool.BulkUpdateAsync(jobs, token);

        var root = AssertSuccess(json);
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("bulk_update", root.GetProperty("operation").GetString());
        Assert.Equal(1, root.GetProperty("total").GetInt32());
        Assert.Equal(1, root.GetProperty("succeeded").GetInt32());

        Assert.Equal(1, harness.BulkUpdater.StartCallCount);
    }

    [Fact]
    public async Task BulkUpdateAsync_WithoutToken_ReturnsConfirmRequired_AndDoesNotStart()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var jobs = new[] { new BulkUpdateJob("env-1", "comfyui", null) };

        var json = await harness.Tool.BulkUpdateAsync(jobs, null);

        Assert.Equal(McpErrorMapper.ConfirmRequired, ReadErrorCode(json));
        Assert.Equal(0, harness.BulkUpdater.StartCallCount);
    }

    [Fact]
    public async Task BulkUpdateAsync_WithWrongToken_ReturnsConfirmInvalid_AndDoesNotStart()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var jobs = new[] { new BulkUpdateJob("env-1", "comfyui", null) };

        var json = await harness.Tool.BulkUpdateAsync(jobs, "bogus-token");

        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(json));
        Assert.Equal(0, harness.BulkUpdater.StartCallCount);
    }

    [Fact]
    public async Task BulkUpdateAsync_TokenIsOneShot()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var jobs = new[] { new BulkUpdateJob("env-1", "comfyui", null) };
        var token = ReadConfirmToken(await harness.Tool.BulkUpdatePreviewAsync(jobs));

        AssertSuccess(await harness.Tool.BulkUpdateAsync(jobs, token));
        Assert.Equal(1, harness.BulkUpdater.StartCallCount);

        var second = await harness.Tool.BulkUpdateAsync(jobs, token);
        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(second));
        Assert.Equal(1, harness.BulkUpdater.StartCallCount);
    }

    /// <summary>
    /// 🔴 Ruling 89 的核心不变式:<b>preview 与 execute 的 job 顺序不同也要能对上</b>。
    ///
    /// <para>AI 完全可能在 preview 传 <c>[A, B]</c>、execute 传 <c>[B, A]</c>。
    /// 若目标 id 按输入顺序拼,两张票就对不上 ⇒ execute 永远报 CONFIRM_INVALID,
    /// 而 AI 完全不知道为什么 ⇒ 目标 id 必须<b>先排序再拼</b>。</para>
    /// </summary>
    [Fact]
    public async Task BulkUpdateAsync_TokenSurvivesJobReordering()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"), MakeEnv("env-2", "Beta"));
        var previewJobs = new[]
        {
            new BulkUpdateJob("env-1", "comfyui", null),
            new BulkUpdateJob("env-2", "comfyui", null),
        };
        var executeJobs = new[]
        {
            new BulkUpdateJob("env-2", "comfyui", null),
            new BulkUpdateJob("env-1", "comfyui", null),
        };

        var token = ReadConfirmToken(await harness.Tool.BulkUpdatePreviewAsync(previewJobs));
        var json = await harness.Tool.BulkUpdateAsync(executeJobs, token);

        AssertSuccess(json);
        Assert.Equal(1, harness.BulkUpdater.StartCallCount);
    }

    /// <summary>
    /// 🔴 反面:<b>内容不同</b>的 job 列表<b>不能</b>共用同一张票。
    /// </summary>
    [Fact]
    public async Task BulkUpdateAsync_TokenForDifferentJobs_ReturnsConfirmInvalid_AndDoesNotStart()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"), MakeEnv("env-2", "Beta"));
        var previewJobs = new[] { new BulkUpdateJob("env-1", "comfyui", null) };
        var executeJobs = new[]
        {
            new BulkUpdateJob("env-1", "comfyui", null),
            new BulkUpdateJob("env-2", "comfyui", null),
        };

        var token = ReadConfirmToken(await harness.Tool.BulkUpdatePreviewAsync(previewJobs));
        var json = await harness.Tool.BulkUpdateAsync(executeJobs, token);

        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(json));
        Assert.Equal(0, harness.BulkUpdater.StartCallCount);
    }

    // —— node_rollback_preview ————————————————————————————————————

    [Fact]
    public async Task NodeRollbackPreviewAsync_ReturnsStructuredSummary_WithConfirmToken()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        var json = await harness.Tool.NodeRollbackPreviewAsync("env-1", "my-node", "deadbeef");

        var root = AssertSuccess(json);
        var summary = root.GetProperty("summary");
        Assert.Equal(NodeLifecycleTools.NodeRollbackToolName, summary.GetProperty("tool").GetString());

        var detail = summary.GetProperty("detail");
        Assert.Equal("Alpha", detail.GetProperty("env_name").GetString());
        Assert.Equal("my-node", detail.GetProperty("node_id").GetString());
        Assert.Equal("1.2.3", detail.GetProperty("current_version").GetString());
        Assert.Equal("deadbeef", detail.GetProperty("target_sha").GetString());

        // 不可逆警告必须出现在摘要里(AI 要念给用户听)。
        var risks = summary.GetProperty("risks").GetString();
        Assert.Contains("不可撤销", risks!, StringComparison.Ordinal);

        Assert.False(string.IsNullOrWhiteSpace(ReadConfirmToken(json)));
    }

    [Fact]
    public async Task NodeRollbackPreviewAsync_BlankSha_ReturnsInvalidArgument()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        var json = await harness.Tool.NodeRollbackPreviewAsync("env-1", "my-node", "   ");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
    }

    /// <summary>
    /// 🔴 最关键的一条:<b>preview 签的票必须能被 execute 用掉</b>。
    ///
    /// <para>这两处 target id 算法若有任何偏差,票据就永远匹配不上
    /// (表现为「preview 正常,execute 一直报 CONFIRM_INVALID」),
    /// 而且这种偏差<b>极难排查</b> ⇒ 必须有一条测试直接锁住它。</para>
    /// </summary>
    [Fact]
    public async Task NodeRollbackPreview_Token_IsAcceptedByNodeRollbackAsync()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        var previewJson = await harness.Tool.NodeRollbackPreviewAsync("env-1", "my-node", "deadbeef");
        var token = ReadConfirmToken(previewJson);

        // 用 DestructiveTools 的 preview 签的票,去调 NodeLifecycleTools 的 execute。
        var rollbackTool = new NodeLifecycleTools(
            harness.EnvRepo, harness.NodeRepo, harness.Ops, harness.Store);

        var json = await rollbackTool.NodeRollbackAsync("env-1", "my-node", "deadbeef", token);

        AssertSuccess(json);
        Assert.Equal(1, harness.Ops.RollbackCallCount);
    }

    /// <summary>
    /// 🔴 T9 review Important #1:<b>sha 必须进票据</b>。
    ///
    /// <para>用户在 preview 里批准的是「<b>回滚到 deadbeef</b>」这件事 ——
    /// preview 的摘要里明确念出了 <c>target_sha = deadbeef</c>。
    /// 若票据只绑 (env, node),AI 就能拿<b>同一张票</b>把 sha 换成
    /// <b>cafebabe</b> 一样通过校验,执行 <c>git reset --hard cafebabe</c> ——
    /// 而 <b>cafebabe 从未被用户看过</b> ⇒ 整个「二次确认」形同虚设。</para>
    ///
    /// <para>断言两条:① 错误码是 CONFIRM_INVALID;
    /// ② <b>服务层调用次数 == 0</b>(证明不是「执行了但报错」而是「根本没执行」)。</para>
    /// </summary>
    [Fact]
    public async Task NodeRollbackPreview_TokenForDifferentSha_IsRejected_AndDoesNotRollback()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        // 用户批准的是「回滚到 deadbeef」。
        var previewJson = await harness.Tool.NodeRollbackPreviewAsync("env-1", "my-node", "deadbeef");
        var token = ReadConfirmToken(previewJson);

        var rollbackTool = new NodeLifecycleTools(
            harness.EnvRepo, harness.NodeRepo, harness.Ops, harness.Store);

        // AI 拿同一张票换一个 sha 执行 —— 必须被拒,且绝不能真的回滚。
        var json = await rollbackTool.NodeRollbackAsync("env-1", "my-node", "cafebabe", token);

        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(json));
        Assert.Equal(0, harness.Ops.RollbackCallCount);
    }

    /// <summary>
    /// 🔴 T9 review Important #3:<b>preview 与 execute 的 nodeId 校验必须一致</b>。
    ///
    /// <para>以前 <c>DestructiveTools.RequireNodeId</c> 只做「trim + 判空」,
    /// <c>NodeLifecycleTools.RequireNodeId</c> 却有完整白名单 ⇒
    /// preview 会给 <c>..</c> 签一张票,execute 却报 INVALID_ARGUMENT ——
    /// AI 拿到的是一个自相矛盾的结果(「票无效」的真实原因其实是「id 不合法」),
    /// 永远无法据此恢复。</para>
    ///
    /// <para>⇒ 现在两边共用 <c>McpNodeIdValidator</c> ⇒ preview 阶段就应当拒掉。</para>
    /// </summary>
    [Theory]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData(".hidden")]
    [InlineData("")]
    public async Task NodeRollbackPreview_IllegalNodeId_ReturnsInvalidArgument_AndIssuesNoTicket(
        string nodeId)
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        var json = await harness.Tool.NodeRollbackPreviewAsync("env-1", nodeId, "deadbeef");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
    }

    /// <summary>
    /// 🔴 T9 review Important #3 的另一半:<b>execute 侧也必须用同一份白名单</b> ——
    /// 不许因为两边校验不一致而让 preview 签出「永远用不了的票」。
    /// </summary>
    [Fact]
    public async Task NodeUninstallPreview_IllegalNodeId_ReturnsInvalidArgument_AndIssuesNoTicket()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        var json = await harness.Tool.NodeUninstallPreviewAsync("env-1", "..");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
    }

    // —— description 契约 ————————————————————————————————————————

    /// <summary>
    /// 🔴 T9 review Important #2:<b>description 里点名的字段必须真的存在</b>。
    ///
    /// <para>description 是 AI 唯一的「字段名说明书」—— AI 照它点名的字段取值。
    /// 若实现里的字段名与 description 不一致(例如 description 写 <c>deleted_root_path</c>,
    /// 实现却只给 <c>target</c>),AI 会拿到 null 却完全不知道为什么
    /// ⇒ 这条测试<b>直接从 description 里把字段名解析出来</b>再逐个核对,
    /// 以后谁改了 description 或改了 record 而忘了改另一边,立刻红。</para>
    /// </summary>
    [Fact]
    public async Task EnvDeleteAsync_ResponseContainsEveryFieldNamedInItsDescription()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var token = ReadConfirmToken(await harness.Tool.EnvDeletePreviewAsync("env-1"));

        var json = await harness.Tool.EnvDeleteAsync("env-1", token);
        var root = AssertSuccess(json);

        foreach (var field in ParseNamedFields(DestructiveTools.EnvDeleteToolDescription))
        {
            Assert.True(
                root.TryGetProperty(field, out _),
                $"env_delete 返回体缺字段 '{field}' —— description 承诺过它。返回体:{json}");
        }
    }

    /// <summary>与上面同一条契约,针对 <c>node_uninstall</c>。</summary>
    [Fact]
    public async Task NodeUninstallAsync_ResponseContainsEveryFieldNamedInItsDescription()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));
        var token = ReadConfirmToken(await harness.Tool.NodeUninstallPreviewAsync("env-1", "my-node"));

        var json = await harness.Tool.NodeUninstallAsync("env-1", "my-node", token);
        var root = AssertSuccess(json);

        foreach (var field in ParseNamedFields(DestructiveTools.NodeUninstallToolDescription))
        {
            Assert.True(
                root.TryGetProperty(field, out _),
                $"node_uninstall 返回体缺字段 '{field}' —— description 承诺过它。返回体:{json}");
        }
    }

    /// <summary>与上面同一条契约,针对 <c>bulk_update</c>。</summary>
    [Fact]
    public async Task BulkUpdateAsync_ResponseContainsEveryFieldNamedInItsDescription()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        var jobs = new[]
        {
            new BulkUpdateJob("env-1", "comfyui", null),
        };
        var token = ReadConfirmToken(await harness.Tool.BulkUpdatePreviewAsync(jobs));

        var json = await harness.Tool.BulkUpdateAsync(jobs, token);
        var root = AssertSuccess(json);

        foreach (var field in ParseNamedFields(DestructiveTools.BulkUpdateToolDescription))
        {
            Assert.True(
                root.TryGetProperty(field, out _),
                $"bulk_update 返回体缺字段 '{field}' —— description 承诺过它。返回体:{json}");
        }
    }

    /// <summary>
    /// 从 description 的「含:a、b、c」片段里抽出字段名。
    ///
    /// <para>格式约定:description 里用「返回 JSON 字符串,含:&lt;字段1&gt;、&lt;字段2&gt;。」这一段
    /// 点名返回体的字段。括号里的说明(如 <c>deleted_root_path(被删除的环境根路径)</c>)
    /// 只是给人看的,解析时剥掉。</para>
    /// </summary>
    /// <param name="description">tool description。</param>
    /// <returns>description 里点名的字段名。</returns>
    private static IReadOnlyList<string> ParseNamedFields(string description)
    {
        var start = description.IndexOf("含:", StringComparison.Ordinal);
        Assert.True(start >= 0, $"description 里找不到「含:」字段清单: {description}");
        start += 2;

        var end = description.IndexOf('。', start);
        if (end < 0)
        {
            end = description.Length;
        }

        return description
            .Substring(start, end - start)
            .Split('、', StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Split('(')[0].Trim())
            .Where(item => item.Length > 0)
            .ToList();
    }


    /// <summary>
    /// 每个 description 都必须非空(Ruling 7),且<b>破坏性 tool 必须明写 confirmToken 流程</b>
    /// —— 否则 AI 会直接调 execute tool ⇒ 绕过用户确认(spec §7.4 的核心意图)。
    /// </summary>
    [Theory]
    [InlineData(DestructiveTools.EnvDeleteToolDescription)]
    [InlineData(DestructiveTools.NodeUninstallToolDescription)]
    [InlineData(DestructiveTools.BulkUpdateToolDescription)]
    public void ExecuteToolDescriptions_MentionConfirmTokenAndPreview(string description)
    {
        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.Contains("confirmToken", description, StringComparison.Ordinal);
        Assert.Contains("preview", description, StringComparison.Ordinal);
    }

    /// <summary>
    /// preview tool 的 description 必须说明它是<b>只读</b>的。
    /// </summary>
    [Theory]
    [InlineData(DestructiveTools.EnvDeletePreviewToolDescription)]
    [InlineData(DestructiveTools.NodeUninstallPreviewToolDescription)]
    [InlineData(DestructiveTools.BulkUpdatePreviewToolDescription)]
    [InlineData(DestructiveTools.NodeRollbackPreviewToolDescription)]
    public void PreviewToolDescriptions_MentionReadOnly(string description)
    {
        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.Contains("只读", description, StringComparison.Ordinal);
        Assert.Contains("confirm_token", description, StringComparison.Ordinal);
    }

    /// <summary>
    /// 🔴 对外 JSON 字段名一律 snake_case —— AI 按 description 里点名的字段名取值。
    /// </summary>
    [Fact]
    public async Task PreviewResponses_UseSnakeCaseFieldNames()
    {
        var harness = MakeHarness(MakeEnv("env-1", "Alpha"));
        harness.NodeRepo.Upsert(MakeNode("env-1", "my-node"));

        var json = await harness.Tool.EnvDeletePreviewAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        foreach (var field in new[] { "summary", "confirm_token", "expires_in_seconds", "next_step" })
        {
            Assert.True(
                root.TryGetProperty(field, out _),
                $"preview 返回体里没有 '{field}' 字段。实际 JSON:{json}");
        }

        var summary = root.GetProperty("summary");
        foreach (var field in new[] { "tool", "target_id", "action", "detail", "risks" })
        {
            Assert.True(
                summary.TryGetProperty(field, out _),
                $"summary 里没有 '{field}' 字段。实际 JSON:{json}");
        }
    }
}
