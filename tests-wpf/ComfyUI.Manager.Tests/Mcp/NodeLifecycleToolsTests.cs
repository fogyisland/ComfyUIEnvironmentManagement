using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Tests.Fakes;
using Xunit;
using EnvModel = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T7:<see cref="NodeLifecycleTools"/> 的单元测试(L2 写 —— 节点生命周期)。
///
/// <para><b>进程 / 磁盘边界</b>:本文件里没有任何一个 tool 会真的跑 git、真的 clone 仓库、
/// 真的写节点库 —— <see cref="NodeOperations"/> 派生替身覆写了三个方法(它们都是
/// <c>virtual</c>)⇒ 测试绝不能碰真实环境。</para>
///
/// <para><b>为什么替身仍然要传真 repository</b>:<see cref="NodeOperations"/> 的构造函数吃的是
/// <b>具体</b> repository(不是接口),所以替身也得喂真对象 ⇒ 用 <see cref="TestDb"/> 的临时
/// SQLite 满足构造签名。生产里这两个参数本来就来自 DI。</para>
///
/// <para><b>对外契约(Ruling A)</b>:tool 返回的 JSON 字段名一律 snake_case;
/// description 里点名的字段必须真的出现在 JSON 里。</para>
///
/// <para><b>🔴 Ruling 46 的守卫</b>:本文件有一条测试断言 <c>node_install</c> 调用服务时
/// <c>catalogPipReqs</c> 是 <c>null</c>(否则服务层会弹同步 WPF modal,卡死 MCP server),
/// 另一条断言 tool 方法签名里<b>没有</b> <c>pipRequirements</c> 参数。</para>
/// </summary>
public sealed class NodeLifecycleToolsTests : IDisposable
{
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

    /// <summary>内存版节点仓库 —— 只需要 <c>Get</c>(升级 / 回滚按节点 id 查)。</summary>
    private sealed class FakeNodeRepository : INodeRepository
    {
        private readonly List<ScannedNode> _nodes = new();

        public FakeNodeRepository(params ScannedNode[] nodes)
        {
            _nodes.AddRange(nodes);
        }

        public Task<long> CountAllAsync(CancellationToken ct = default)
            => Task.FromResult((long)_nodes.Count);

        public List<ScannedNode> ListByEnv(string envId)
            => _nodes.Where(node => string.Equals(node.EnvId, envId, StringComparison.Ordinal)).ToList();

        public ScannedNode? Get(string nodeId)
            => _nodes.FirstOrDefault(node => string.Equals(node.Id, nodeId, StringComparison.Ordinal));
    }

    /// <summary>
    /// 假的节点操作服务 —— 覆写三个写操作,记录调用参数,返回预设结果。
    /// 不跑 git、不写库、不碰磁盘。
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

        /// <summary>安装被调用的次数。</summary>
        public int InstallCallCount { get; private set; }

        /// <summary>升级被调用的次数。</summary>
        public int UpgradeCallCount { get; private set; }

        /// <summary>回滚被调用的次数。</summary>
        public int RollbackCallCount { get; private set; }

        /// <summary>安装时收到的 envId。</summary>
        public string? LastInstallEnvId { get; private set; }

        /// <summary>安装时收到的 nodeId。</summary>
        public string? LastInstallNodeId { get; private set; }

        /// <summary>安装时收到的 repoUrl。</summary>
        public string? LastInstallRepoUrl { get; private set; }

        /// <summary>安装时收到的 targetTag。</summary>
        public string? LastInstallTargetTag { get; private set; }

        /// <summary>
        /// 🔴 Ruling 46 的探针:安装时收到的 <c>catalogPipReqs</c>。
        /// 必须是 null —— 非空会触发服务层的同步 modal(diff 警告弹窗),卡死 MCP server。
        /// </summary>
        public IReadOnlyList<PipRequirement>? LastInstallCatalogPipReqs { get; private set; }

        /// <summary>升级时收到的 nodeId。</summary>
        public string? LastUpgradeNodeId { get; private set; }

        /// <summary>回滚时收到的 sha。</summary>
        public string? LastRollbackSha { get; private set; }

        /// <summary>安装要返回的结果(默认成功)。</summary>
        public NodeOperationResult InstallResult { get; set; } = NodeOperationResult.Ok("aaaa111");

        /// <summary>升级要返回的结果(默认成功)。</summary>
        public NodeOperationResult UpgradeResult { get; set; } = NodeOperationResult.Ok("bbbb222");

        /// <summary>回滚要返回的结果(默认成功)。</summary>
        public NodeOperationResult RollbackResult { get; set; } = NodeOperationResult.Ok("cccc333");

        public override Task<NodeOperationResult> InstallAsync(
            string envId,
            string nodeId,
            string repoUrl,
            string? targetTag = null,
            IReadOnlyList<PipRequirement>? catalogPipReqs = null,
            IProgress<string>? progress = null,
            CancellationToken ct = default)
        {
            InstallCallCount++;
            LastInstallEnvId = envId;
            LastInstallNodeId = nodeId;
            LastInstallRepoUrl = repoUrl;
            LastInstallTargetTag = targetTag;
            LastInstallCatalogPipReqs = catalogPipReqs;

            return Task.FromResult(InstallResult);
        }

        public override Task<NodeOperationResult> UpgradeAsync(
            string envId,
            string nodeId,
            IProgress<string>? progress = null,
            CancellationToken ct = default)
        {
            UpgradeCallCount++;
            LastUpgradeNodeId = nodeId;

            return Task.FromResult(UpgradeResult);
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

    private readonly TestDb _db = new();

    /// <summary>造一个测试用环境。</summary>
    private static EnvModel MakeEnv(string id, string name)
        => new()
        {
            Id = id,
            Name = name,
            Status = "stopped",
            RootPath = $@"D:\envs\{name}",
            CustomNodesPath = $@"D:\envs\{name}\ComfyUI\custom_nodes",
            ComfyuiLayout = "isolated",
            TemplateKind = "ComfyUI",
        };

    /// <summary>造一个测试用节点(生产里 node id 就是节点目录名)。</summary>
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

    /// <summary>造一个被测 tool —— 依赖全是 fake,不需要 DI 容器。</summary>
    private NodeLifecycleTools CreateTool(
        IEnvironmentRepository envRepo,
        INodeRepository nodeRepo,
        FakeNodeOperations? ops = null)
        => new(envRepo, nodeRepo, ops ?? new FakeNodeOperations(_db));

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

    /// <summary>断言返回的是成功 body(不是错误 envelope)。</summary>
    private static JsonElement AssertSuccess(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.False(
            doc.RootElement.TryGetProperty("error", out _),
            $"期望成功 body,实际拿到错误 envelope:{json}");
        return doc.RootElement.Clone();
    }

    // —— node_install ————————————————————————————————————————————

    [Fact]
    public async Task NodeInstallAsync_Success_ReturnsInstallJson()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync(
            "env-1",
            "my-node",
            "https://github.com/example/my-node.git");

        var root = AssertSuccess(json);
        Assert.True(root.TryGetProperty("success", out var success), $"JSON 里没有 success 字段:{json}");
        Assert.True(success.GetBoolean());
        Assert.Equal("install", root.GetProperty("operation").GetString());
        Assert.Equal("env-1", root.GetProperty("env_id").GetString());
        Assert.Equal("my-node", root.GetProperty("node_id").GetString());
        Assert.Equal("aaaa111", root.GetProperty("version").GetString());

        Assert.Equal(1, ops.InstallCallCount);
        Assert.Equal("env-1", ops.LastInstallEnvId);
        Assert.Equal("my-node", ops.LastInstallNodeId);
        Assert.Equal("https://github.com/example/my-node.git", ops.LastInstallRepoUrl);
    }

    /// <summary>可选的 targetTag 要能透传 —— AI 可能要钉到指定版本。</summary>
    [Fact]
    public async Task NodeInstallAsync_PassesTargetTagThrough()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        await tool.NodeInstallAsync("env-1", "my-node", "https://example.invalid/repo.git", "v1.2.3");

        Assert.Equal("v1.2.3", ops.LastInstallTargetTag);
    }

    /// <summary>
    /// 🔴 Ruling 46:<c>node_install</c> 必须恒传 <c>catalogPipReqs: null</c> ——
    /// 非空会触发服务层的同步 WPF modal(diff 警告弹窗),把 MCP server 卡死。
    /// </summary>
    [Fact]
    public async Task NodeInstallAsync_AlwaysPassesNullCatalogPipReqs()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        await tool.NodeInstallAsync("env-1", "my-node", "https://example.invalid/repo.git");

        Assert.Null(ops.LastInstallCatalogPipReqs);
    }

    /// <summary>
    /// 🔴 Ruling 46 的另一半:<b>tool 方法签名里不能出现 <c>pipRequirements</c> 参数</b> ——
    /// 暴露它等于给 AI 一个能触发同步 modal 的开关。
    /// </summary>
    [Fact]
    public void NodeInstallAsync_HasNoPipRequirementsParameter()
    {
        var parameters = typeof(NodeLifecycleTools)
            .GetMethod(nameof(NodeLifecycleTools.NodeInstallAsync))!
            .GetParameters();

        Assert.DoesNotContain(parameters, p => string.Equals(p.Name, "pipRequirements", StringComparison.Ordinal));
    }

    /// <summary>
    /// 🔴 Ruling 49:空 repoUrl 必须被 tool 层拒绝(INVALID_ARGUMENT)——
    /// 服务层会静默回落到「模型下载源 URL 模板」,装出来的东西与 nodeId 无关。
    /// </summary>
    [Fact]
    public async Task NodeInstallAsync_BlankRepoUrl_ReturnsInvalidArgument_AndDoesNotInstall()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync("env-1", "my-node", "   ");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Contains("repoUrl", ReadErrorMessage(json), StringComparison.Ordinal);
        Assert.Equal(0, ops.InstallCallCount);
    }

    [Fact]
    public async Task NodeInstallAsync_BlankEnvId_ReturnsInvalidArgument_AndDoesNotInstall()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync("  ", "my-node", "https://example.invalid/repo.git");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.InstallCallCount);
    }

    [Fact]
    public async Task NodeInstallAsync_BlankNodeId_ReturnsInvalidArgument_AndDoesNotInstall()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync("env-1", "   ", "https://example.invalid/repo.git");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.InstallCallCount);
    }

    /// <summary>Ruling 44:环境不存在 ⇒ ENV_NOT_FOUND(不是 INTERNAL)。</summary>
    [Fact]
    public async Task NodeInstallAsync_MissingEnvironment_ReturnsEnvNotFound_AndDoesNotInstall()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(new FakeEnvironmentRepository(), new FakeNodeRepository(), ops);

        var json = await tool.NodeInstallAsync("env-missing", "my-node", "https://example.invalid/repo.git");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, ops.InstallCallCount);
    }

    /// <summary>Ruling 45:领域失败结果 ⇒ GIT_FAILED(不是「一个成功的响应里套着 success:false」)。</summary>
    [Fact]
    public async Task NodeInstallAsync_OperationFailure_ReturnsGitFailed()
    {
        var ops = new FakeNodeOperations(_db)
        {
            InstallResult = NodeOperationResult.Fail("目录已存在:D:\\envs\\Alpha\\ComfyUI\\custom_nodes\\my-node"),
        };
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync("env-1", "my-node", "https://example.invalid/repo.git");

        Assert.Equal(McpErrorMapper.GitFailed, ReadErrorCode(json));
        Assert.Contains("目录已存在", ReadErrorMessage(json), StringComparison.Ordinal);
    }

    // —— node_upgrade ————————————————————————————————————————————

    [Fact]
    public async Task NodeUpgradeAsync_Success_ReturnsUpgradeJson()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeUpgradeAsync("env-1", "my-node");

        var root = AssertSuccess(json);
        Assert.True(root.TryGetProperty("success", out var success), $"JSON 里没有 success 字段:{json}");
        Assert.True(success.GetBoolean());
        Assert.Equal("upgrade", root.GetProperty("operation").GetString());
        Assert.Equal("env-1", root.GetProperty("env_id").GetString());
        Assert.Equal("my-node", root.GetProperty("node_id").GetString());
        Assert.Equal("bbbb222", root.GetProperty("version").GetString());

        Assert.Equal(1, ops.UpgradeCallCount);
        Assert.Equal("my-node", ops.LastUpgradeNodeId);
    }

    [Fact]
    public async Task NodeUpgradeAsync_BlankEnvId_ReturnsInvalidArgument_AndDoesNotUpgrade()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeUpgradeAsync("   ", "my-node");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.UpgradeCallCount);
    }

    [Fact]
    public async Task NodeUpgradeAsync_BlankNodeId_ReturnsInvalidArgument_AndDoesNotUpgrade()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeUpgradeAsync("env-1", "  ");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.UpgradeCallCount);
    }

    [Fact]
    public async Task NodeUpgradeAsync_MissingEnvironment_ReturnsEnvNotFound_AndDoesNotUpgrade()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeUpgradeAsync("env-missing", "my-node");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, ops.UpgradeCallCount);
    }

    /// <summary>Ruling 44:节点未注册 ⇒ NODE_NOT_FOUND(不是 GIT_FAILED)。</summary>
    [Fact]
    public async Task NodeUpgradeAsync_MissingNode_ReturnsNodeNotFound_AndDoesNotUpgrade()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeUpgradeAsync("env-1", "missing-node");

        Assert.Equal(McpErrorMapper.NodeNotFound, ReadErrorCode(json));
        Assert.Equal(0, ops.UpgradeCallCount);
    }

    /// <summary>
    /// 节点存在但不属于该环境 ⇒ 同样是 NODE_NOT_FOUND ——
    /// 服务层按节点 id 找目录、不校验环境,不在 tool 层拦下就会操作到别的环境的节点。
    /// </summary>
    [Fact]
    public async Task NodeUpgradeAsync_NodeBelongsToAnotherEnv_ReturnsNodeNotFound_AndDoesNotUpgrade()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"), MakeEnv("env-2", "Beta")),
            new FakeNodeRepository(MakeNode("env-2", "my-node")),
            ops);

        var json = await tool.NodeUpgradeAsync("env-1", "my-node");

        Assert.Equal(McpErrorMapper.NodeNotFound, ReadErrorCode(json));
        Assert.Equal(0, ops.UpgradeCallCount);
    }

    [Fact]
    public async Task NodeUpgradeAsync_OperationFailure_ReturnsGitFailed()
    {
        var ops = new FakeNodeOperations(_db)
        {
            UpgradeResult = NodeOperationResult.Fail("git pull --ff-only 退出码 1"),
        };
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeUpgradeAsync("env-1", "my-node");

        Assert.Equal(McpErrorMapper.GitFailed, ReadErrorCode(json));
        Assert.Contains("退出码 1", ReadErrorMessage(json), StringComparison.Ordinal);
    }

    // —— node_rollback ———————————————————————————————————————————

    [Fact]
    public async Task NodeRollbackAsync_Success_ReturnsRollbackJson()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeRollbackAsync("env-1", "my-node", "deadbeef");

        var root = AssertSuccess(json);
        Assert.True(root.TryGetProperty("success", out var success), $"JSON 里没有 success 字段:{json}");
        Assert.True(success.GetBoolean());
        Assert.Equal("rollback", root.GetProperty("operation").GetString());
        Assert.Equal("env-1", root.GetProperty("env_id").GetString());
        Assert.Equal("my-node", root.GetProperty("node_id").GetString());
        Assert.Equal("cccc333", root.GetProperty("version").GetString());

        Assert.Equal(1, ops.RollbackCallCount);
        Assert.Equal("deadbeef", ops.LastRollbackSha);
    }

    [Fact]
    public async Task NodeRollbackAsync_BlankSha_ReturnsInvalidArgument_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeRollbackAsync("env-1", "my-node", "   ");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    [Fact]
    public async Task NodeRollbackAsync_BlankEnvId_ReturnsInvalidArgument_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeRollbackAsync("", "my-node", "deadbeef");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    [Fact]
    public async Task NodeRollbackAsync_BlankNodeId_ReturnsInvalidArgument_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeRollbackAsync("env-1", "   ", "deadbeef");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    [Fact]
    public async Task NodeRollbackAsync_MissingEnvironment_ReturnsEnvNotFound_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeRollbackAsync("env-missing", "my-node", "deadbeef");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    [Fact]
    public async Task NodeRollbackAsync_MissingNode_ReturnsNodeNotFound_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeRollbackAsync("env-1", "missing-node", "deadbeef");

        Assert.Equal(McpErrorMapper.NodeNotFound, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    [Fact]
    public async Task NodeRollbackAsync_OperationFailure_ReturnsGitFailed()
    {
        var ops = new FakeNodeOperations(_db)
        {
            RollbackResult = NodeOperationResult.Fail("git reset --hard 退出码 128"),
        };
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeRollbackAsync("env-1", "my-node", "deadbeef");

        Assert.Equal(McpErrorMapper.GitFailed, ReadErrorCode(json));
        Assert.Contains("退出码 128", ReadErrorMessage(json), StringComparison.Ordinal);
    }

    // —— description 契约(Ruling A / Ruling 7)————————————————————

    /// <summary>
    /// 每个 description 都必须<b>非空</b>(工厂在注册时就炸)且<b>明写「有写副作用」</b>
    /// (Ruling 26)—— AI 决策前要知道这三个 tool 不是纯只读。
    /// </summary>
    [Theory]
    [InlineData(NodeLifecycleTools.NodeInstallToolDescription)]
    [InlineData(NodeLifecycleTools.NodeUpgradeToolDescription)]
    [InlineData(NodeLifecycleTools.NodeRollbackToolDescription)]
    public void ToolDescriptions_AreNonEmpty_AndMentionWriteSideEffect(string description)
    {
        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.Contains("有写副作用", description, StringComparison.Ordinal);
    }

    /// <summary>
    /// description 里点名的字段必须真的出现在 JSON 里(三个 tool 共用同一份字段集)。
    /// </summary>
    [Fact]
    public async Task ToolDescriptions_PromisedFieldNames_AllExistInResponse()
    {
        var envRepo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var nodeRepo = new FakeNodeRepository(MakeNode("env-1", "my-node"));
        var tool = CreateTool(envRepo, nodeRepo);

        var responses = new[]
        {
            await tool.NodeInstallAsync("env-1", "my-node", "https://example.invalid/repo.git"),
            await tool.NodeUpgradeAsync("env-1", "my-node"),
            await tool.NodeRollbackAsync("env-1", "my-node", "deadbeef"),
        };

        var promised = new[] { "success", "operation", "env_id", "node_id", "version" };

        foreach (var json in responses)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            foreach (var field in promised)
            {
                Assert.True(
                    root.TryGetProperty(field, out _),
                    $"description 承诺的字段 '{field}' 在实际 JSON 里不存在。实际 JSON:{json}");
            }
        }
    }

    /// <summary>清理临时 SQLite —— 别在 %TEMP% 里留垃圾。</summary>
    public void Dispose()
    {
        _db.Dispose();
    }
}
