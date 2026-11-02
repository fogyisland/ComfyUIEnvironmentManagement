using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
    /// <param name="envRepo">环境仓库替身。</param>
    /// <param name="nodeRepo">节点仓库替身。</param>
    /// <param name="ops">节点操作替身。</param>
    /// <param name="confirmStore">
    /// 票据存储。<b>🔴 生产上是 singleton</b>(Ruling 87)——
    /// 测试里也刻意<b>每个 tool 一个</b>,这样「preview 签的票能不能被 execute 用掉」
    /// 这条不变量才测得出来(若两边拿的是同一个 store,测试就永远绿,测不出装配错误)。
    /// </param>
    private NodeLifecycleTools CreateTool(
        IEnvironmentRepository envRepo,
        INodeRepository nodeRepo,
        FakeNodeOperations? ops = null,
        McpConfirmStore? confirmStore = null)
        => new(envRepo, nodeRepo, ops ?? new FakeNodeOperations(_db), confirmStore ?? new McpConfirmStore());

    /// <summary>
    /// 造一张<b>有效的</b> rollback 票据 —— 与 <c>DestructiveTools.NodeRollbackPreviewAsync</c>
    /// 用<b>同一个</b>目标 id 算法(通过 <c>McpConfirmGuard.NodeRollbackTargetId</c>)。
    ///
    /// <para>🔴 sha <b>必须</b>进目标 id(T9 review Important #1):
    /// 票据绑的是「用户批准的那件事」—— 「回滚到哪个提交」是决定性参数。
    /// ⇒ 这里必须传<b>与执行时完全相同</b>的 sha,否则票据对不上。</para>
    /// </summary>
    /// <param name="store">票据存储。</param>
    /// <param name="envId">环境 id。</param>
    /// <param name="nodeId">节点 id。</param>
    /// <param name="sha">要回滚到的提交 id 或 tag(必须与执行时一致)。</param>
    /// <returns>可直接传给 <c>NodeRollbackAsync</c> 的票据。</returns>
    private static string IssueRollbackToken(McpConfirmStore store, string envId, string nodeId, string sha)
        => store.Issue(
            NodeLifecycleTools.NodeRollbackToolName,
            McpConfirmGuard.NodeRollbackTargetId(envId, nodeId, sha));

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

        Assert.DoesNotContain(parameters, IsPipRequirementsParameter);
    }

    /// <summary>
    /// 🔴 Ruling 43 的<b>元测试</b>:证明上面那条反射守卫<b>真的会在违规时变红</b>,而不是恒真。
    ///
    /// <para>做法:造三个「故意违规」的私有类型(它们的 <c>node_install</c> 方法签名里分别带
    /// <c>pipRequirements</c> / <c>Pip_Requirements</c> / <c>pipRequirementsJson</c> 形参),
    /// 用<b>与守卫完全相同的判定式</b>(<see cref="IsPipRequirementsParameter"/>)
    /// 断言它们<b>被检出</b>(守卫是 <c>Assert.DoesNotContain</c>,
    /// 所以这里用 <c>Assert.Contains</c> 断言同一个谓词为真)⇒ 守卫对这些违规参数<b>必然变红</b>。
    /// 再反向断言合规签名求值为 false,防止谓词被改成「恒真方向」。</para>
    ///
    /// <para><b>🔴 样本必须覆盖两类变体</b>(窄评审 I-3):
    /// ① 大小写/分隔符类(<c>pipRequirements</c> / <c>Pip_Requirements</c>);
    /// ② 后缀类(<c>pipRequirementsJson</c>)—— 「归一后精确相等」会漏掉这一类。</para>
    ///
    /// <para><b>判定式与守卫逐字一致</b> —— 两者调用<b>同一个</b>
    /// <see cref="IsPipRequirementsParameter"/> 方法 ⇒ 判定式被改坏时本测试会一起失败,
    /// 守卫与其元测试互相钉死。</para>
    /// </summary>
    [Fact]
    public void NodeInstallGuardAssertion_DetectsViolatingSignature()
    {
        var violatingParameters = typeof(NodeInstallGuardViolation)
            .GetMethod(nameof(NodeInstallGuardViolation.NodeInstallAsync))!
            .GetParameters();

        Assert.Contains(
            violatingParameters,
            IsPipRequirementsParameter);

        var violatingCasedParameters = typeof(NodeInstallGuardCasingViolation)
            .GetMethod(nameof(NodeInstallGuardCasingViolation.NodeInstallAsync))!
            .GetParameters();

        Assert.Contains(
            violatingCasedParameters,
            IsPipRequirementsParameter);

        var violatingSuffixedParameters = typeof(NodeInstallGuardSuffixViolation)
            .GetMethod(nameof(NodeInstallGuardSuffixViolation.NodeInstallAsync))!
            .GetParameters();

        Assert.Contains(
            violatingSuffixedParameters,
            IsPipRequirementsParameter);

        // 反向对照:合规签名必须求值为 false,否则守卫会对它误报。
        var compliantParameters = typeof(NodeLifecycleTools)
            .GetMethod(nameof(NodeLifecycleTools.NodeInstallAsync))!
            .GetParameters();

        Assert.DoesNotContain(
            compliantParameters,
            IsPipRequirementsParameter);
    }

    /// <summary>
    /// 反射守卫的判定式 —— <b>守卫与元测试共用这一个</b>(Ruling 43:判定式逐字一致,
    /// 守卫与元测试才互相钉死)。
    ///
    /// <para>规范化:去 <c>_</c> / <c>-</c> + 转小写 ⇒ <c>pipRequirements</c> /
    /// <c>pip_requirements</c> / <c>piprequirements</c> / <c>PIP_REQUIREMENTS</c> 全部归一到
    /// 同一个键 ⇒ 再怎么改大小写/分隔符都逃不掉(原先的「精确等于 pipRequirements」
    /// 只挡得住一种写法)。</para>
    ///
    /// <para><b>🔴 为什么用「包含」而不是「精确相等」</b>(窄评审 I-3):
    /// 精确相等的逃逸面是 <c>pipRequirements2</c> / <c>pipRequirementsList</c> /
    /// <c>extraPipRequirements</c> / <c>pipRequirementsJson</c> —— 归一后都<b>不等于</b>
    /// <c>piprequirements</c> ⇒ 全部逃逸 ⇒ 守卫覆盖面净收缩(原先的子串版恰好能抓住这一类)。
    /// ⇒ 改成「归一后<b>包含</b> <c>piprequirements</c>」;
    /// 合规形参(<c>envId</c> / <c>nodeId</c> / <c>repoUrl</c> / <c>targetTag</c> / <c>ct</c>)
    /// 归一后都不含它 ⇒ 不会误报。</para>
    /// </summary>
    /// <param name="parameter">被检查的方法形参。</param>
    /// <returns>该形参是否是被禁止的 pip 依赖参数。</returns>
    private static bool IsPipRequirementsParameter(ParameterInfo parameter)
        => NormalizeParameterName(parameter.Name).Contains("piprequirements", StringComparison.Ordinal);

    /// <summary>规范化形参名:去掉 <c>_</c> / <c>-</c> 并转小写。</summary>
    private static string NormalizeParameterName(string? name)
        => (name ?? string.Empty)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();

    /// <summary>元测试用的故意违规签名(方法里带 <c>pipRequirements</c> 形参)。</summary>
    private sealed class NodeInstallGuardViolation
    {
        /// <summary>故意违规 —— 暴露 <c>pipRequirements</c> 参数。</summary>
        public void NodeInstallAsync(
            string envId,
            string nodeId,
            string repoUrl,
            string pipRequirements)
        {
            // 元测试占位实现 —— 本类永不进入生产路径。
        }
    }

    /// <summary>
    /// 元测试用的第二种故意违规签名(参数名换了大小写/分隔符:
    /// <c>Pip_Requirements</c>)—— 原先「精确等于 pipRequirements」的判定式会漏掉它。
    /// </summary>
    private sealed class NodeInstallGuardCasingViolation
    {
        /// <summary>故意违规 —— 暴露 <c>Pip_Requirements</c> 参数。</summary>
        public void NodeInstallAsync(
            string envId,
            string nodeId,
            string repoUrl,
            string Pip_Requirements)
        {
            // 元测试占位实现 —— 本类永不进入生产路径。
        }
    }

    /// <summary>
    /// 元测试用的第三种故意违规签名(参数名带后缀:<c>pipRequirementsJson</c>)——
    /// 「归一后精确相等」的判定式会漏掉它(窄评审 I-3)。
    /// </summary>
    private sealed class NodeInstallGuardSuffixViolation
    {
        /// <summary>故意违规 —— 暴露 <c>pipRequirementsJson</c> 参数。</summary>
        public void NodeInstallAsync(
            string envId,
            string nodeId,
            string repoUrl,
            string pipRequirementsJson)
        {
            // 元测试占位实现 —— 本类永不进入生产路径。
        }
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
        // 🔴 M-1:证明**服务层确实被调用过** —— 否则这条测试分不清
        // 「服务失败被如实传播」与「tool 层提前拦截」。
        Assert.Equal(1, ops.InstallCallCount);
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

    /// <summary>
    /// 🔴 Ruling 63(fix round 1 / F3):env 归属不匹配时,错误文案必须说清
    /// 「该 nodeId 登记在<b>另一个</b> env」,不能笼统说「不存在」——
    /// 因为 <c>scanned_nodes.id</c> 是单列 PRIMARY KEY,<c>Upsert</c> 走
    /// <c>ON CONFLICT(id) DO UPDATE SET env_id=…</c>
    /// ⇒ 同名节点装在两个环境时库里只剩一行,被覆盖的那一方磁盘上其实装了,
    /// 说成「不存在」是误导 ⇒ AI 会拿同一个 envId 反复重试。
    ///
    /// <para><b>错误码不变</b>(仍是 <c>NODE_NOT_FOUND</c>),不动映射契约。</para>
    /// </summary>
    [Fact]
    public async Task NodeUpgradeAsync_NodeBelongsToAnotherEnv_MessageSaysRegisteredUnderOtherEnv()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"), MakeEnv("env-2", "Beta")),
            new FakeNodeRepository(MakeNode("env-2", "my-node")),
            ops);

        var json = await tool.NodeUpgradeAsync("env-1", "my-node");

        Assert.Equal(McpErrorMapper.NodeNotFound, ReadErrorCode(json));

        var message = ReadErrorMessage(json);

        // 文案要点:点名了「登记在哪个环境」+「请求的是哪个环境」+ 提示了同名节点的库内限制。
        Assert.Contains("env-2", message, StringComparison.Ordinal);
        Assert.Contains("env-1", message, StringComparison.Ordinal);
        Assert.Contains("登记于", message, StringComparison.Ordinal);
        Assert.DoesNotContain("不存在", message, StringComparison.Ordinal);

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
        // 🔴 M-1:证明服务层确实被调用过(区分「失败被如实传播」与「tool 层提前拦截」)。
        Assert.Equal(1, ops.UpgradeCallCount);
    }

    // —— node_rollback ———————————————————————————————————————————

    [Fact]
    public async Task NodeRollbackAsync_Success_ReturnsRollbackJson()
    {
        var ops = new FakeNodeOperations(_db);
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops,
            store);

        var json = await tool.NodeRollbackAsync(
            "env-1", "my-node", "deadbeef", IssueRollbackToken(store, "env-1", "my-node", "deadbeef"));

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
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops,
            store);

        var json = await tool.NodeRollbackAsync(
            "env-1", "my-node", "   ", IssueRollbackToken(store, "env-1", "my-node", "deadbeef"));

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    [Fact]
    public async Task NodeRollbackAsync_BlankEnvId_ReturnsInvalidArgument_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops,
            store);

        // ⚠️ 不传票据:空 envId 在参数校验阶段就应被拒(INVALID_ARGUMENT),
        // 而票据本身也无法为空白 id 签发(McpConfirmGuard.NodeTargetId 会拒收)。
        var json = await tool.NodeRollbackAsync("", "my-node", "deadbeef", null);

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    [Fact]
    public async Task NodeRollbackAsync_BlankNodeId_ReturnsInvalidArgument_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops,
            store);

        // ⚠️ 不传票据:空 nodeId 在参数校验阶段就应被拒(INVALID_ARGUMENT)。
        var json = await tool.NodeRollbackAsync("env-1", "   ", "deadbeef", null);

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    [Fact]
    public async Task NodeRollbackAsync_MissingEnvironment_ReturnsEnvNotFound_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops,
            store);

        var json = await tool.NodeRollbackAsync(
            "env-missing", "my-node", "deadbeef", IssueRollbackToken(store, "env-missing", "my-node", "deadbeef"));

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    [Fact]
    public async Task NodeRollbackAsync_MissingNode_ReturnsNodeNotFound_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops,
            store);

        var json = await tool.NodeRollbackAsync(
            "env-1", "missing-node", "deadbeef", IssueRollbackToken(store, "env-1", "missing-node", "deadbeef"));

        Assert.Equal(McpErrorMapper.NodeNotFound, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    /// <summary>
    /// 🔴 错误码优先级:<b>目标不存在 ⇒ 先报 NODE_NOT_FOUND / ENV_NOT_FOUND</b>,
    /// 哪怕票据也是错的。
    ///
    /// <para>理由同 <c>DestructiveTools</c> 里的同类规则:目标不存在时 AI 唯一能做的
    /// 修复是「换个对的 id」;若先报 CONFIRM_INVALID,AI 会去重新 preview ——
    /// 而 preview 同样报「不存在」⇒ AI 陷入「重拿票据 → 再失败」的死循环。</para>
    /// </summary>
    [Fact]
    public async Task NodeRollbackAsync_MissingTarget_ReturnsNotFound_EvenWithWrongToken()
    {
        var ops = new FakeNodeOperations(_db);
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops,
            store);

        var json = await tool.NodeRollbackAsync(
            "env-1", "missing-node", "deadbeef", "definitely-not-a-valid-token");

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
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops,
            store);

        var json = await tool.NodeRollbackAsync(
            "env-1", "my-node", "deadbeef", IssueRollbackToken(store, "env-1", "my-node", "deadbeef"));

        Assert.Equal(McpErrorMapper.GitFailed, ReadErrorCode(json));
        Assert.Contains("退出码 128", ReadErrorMessage(json), StringComparison.Ordinal);
        // 🔴 M-1:证明服务层确实被调用过(区分「失败被如实传播」与「tool 层提前拦截」)。
        Assert.Equal(1, ops.RollbackCallCount);
    }

    // —— node_rollback 的 confirm 护栏(Ruling 85)—————————————————

    /// <summary>
    /// 🔴 Ruling 85:<c>node_rollback</c> 是 L3 破坏性操作(<c>git reset --hard</c> 不可逆)
    /// ⇒ 缺 confirmToken 必须被拒,且<b>服务层一次都不能被调用</b>。
    /// </summary>
    [Fact]
    public async Task NodeRollbackAsync_MissingConfirmToken_ReturnsConfirmRequired_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeRollbackAsync("env-1", "my-node", "deadbeef", null);

        Assert.Equal(McpErrorMapper.ConfirmRequired, ReadErrorCode(json));
        // 🔴 关键断言:破坏性操作<b>绝不能</b>在没票据时发生。
        Assert.Equal(0, ops.RollbackCallCount);
    }

    /// <summary>
    /// 🔴 token 不匹配 ⇒ <c>CONFIRM_INVALID</c>,且<b>服务层一次都不能被调用</b>。
    /// </summary>
    [Fact]
    public async Task NodeRollbackAsync_WrongConfirmToken_ReturnsConfirmInvalid_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeRollbackAsync("env-1", "my-node", "deadbeef", "deadbeef-not-a-real-token");

        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
    }

    /// <summary>
    /// 🔴 票据是<b>一次一用</b>(spec §7.4)⇒ 同一张票第二次用必须被拒。
    /// </summary>
    [Fact]
    public async Task NodeRollbackAsync_ConfirmToken_IsOneShot()
    {
        var ops = new FakeNodeOperations(_db);
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops,
            store);

        var token = IssueRollbackToken(store, "env-1", "my-node", "deadbeef");

        var first = await tool.NodeRollbackAsync("env-1", "my-node", "deadbeef", token);
        AssertSuccess(first);
        Assert.Equal(1, ops.RollbackCallCount);

        var second = await tool.NodeRollbackAsync("env-1", "my-node", "deadbeef", token);
        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(second));
        Assert.Equal(1, ops.RollbackCallCount);
    }

    /// <summary>
    /// 🔴 票据绑定 (tool 名, 目标 id) ⇒ 用 <b>env-1</b> 的票去回滚 <b>env-2</b> 的节点必须被拒。
    ///
    /// <para><b>这条为什么重要</b>:票据若只按 nodeId 绑定,AI 拿到「删 env-2 的节点」的票
    /// (或反之)就能跨目标执行 ⇒ 确认就失去意义了。</para>
    /// </summary>
    [Fact]
    public async Task NodeRollbackAsync_ConfirmTokenForAnotherEnv_ReturnsConfirmInvalid_AndDoesNotRollback()
    {
        var ops = new FakeNodeOperations(_db);
        var store = new McpConfirmStore();
        var tool = CreateTool(
            new FakeEnvironmentRepository(
                MakeEnv("env-1", "Alpha"),
                MakeEnv("env-2", "Beta")),
            new FakeNodeRepository(MakeNode("env-2", "my-node")),
            ops,
            store);

        // 票是给 env-1 的,却拿去回滚 env-2 的节点。
        var token = IssueRollbackToken(store, "env-1", "my-node", "deadbeef");

        var json = await tool.NodeRollbackAsync("env-2", "my-node", "deadbeef", token);

        Assert.Equal(McpErrorMapper.ConfirmInvalid, ReadErrorCode(json));
        Assert.Equal(0, ops.RollbackCallCount);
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
        var store = new McpConfirmStore();
        var tool = CreateTool(envRepo, nodeRepo, confirmStore: store);

        var responses = new[]
        {
            await tool.NodeInstallAsync("env-1", "my-node", "https://example.invalid/repo.git"),
            await tool.NodeUpgradeAsync("env-1", "my-node"),
            await tool.NodeRollbackAsync(
                "env-1", "my-node", "deadbeef", IssueRollbackToken(store, "env-1", "my-node", "deadbeef")),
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

    // —— M-2 —— 三个未覆盖的行为 ————————————————————————————————

    /// <summary>
    /// M-2①:<c>NodeOperationResult.Reason</c> 为空/空白时,错误消息必须落到
    /// <b>兜底文案</b>(操作名级别的描述),而不是空串。
    ///
    /// <para>为什么重要:AI 拿到空消息 =「失败了,不知道为什么」⇒ 它只能瞎猜重试。
    /// 兜底文案至少告诉它<b>是哪一步失败</b>(安装 / 升级 / 回滚)。</para>
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task NodeInstallAsync_FailureWithoutReason_UsesFallbackReason(string? reason)
    {
        var ops = new FakeNodeOperations(_db)
        {
            InstallResult = NodeOperationResult.Fail(reason!),
        };
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync("env-1", "my-node", "https://example.invalid/repo.git");

        Assert.Equal(McpErrorMapper.GitFailed, ReadErrorCode(json));

        var message = ReadErrorMessage(json);
        Assert.False(string.IsNullOrWhiteSpace(message), "兜底原因不能是空串");
        Assert.Contains("安装", message, StringComparison.Ordinal);
    }

    /// <summary>
    /// M-2②:空白 <c>targetTag</c> 必须被当作「没传」⇒ 传给服务层的是 <c>null</c>,
    /// 不是 <c>"   "</c>。
    ///
    /// <para>为什么重要:服务层拿非空 tag 会去 <c>git checkout <tag></c>
    /// ⇒ 传空白串会让 git 报一个莫名其妙的错。</para>
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public async Task NodeInstallAsync_BlankTargetTag_TreatedAsNotProvided(string targetTag)
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync(
            "env-1",
            "my-node",
            "https://example.invalid/repo.git",
            targetTag);

        Assert.Equal(1, ops.InstallCallCount);
        Assert.Null(ops.LastInstallTargetTag);
        Assert.DoesNotContain("\"error\"", json, StringComparison.Ordinal);
    }

    /// <summary>
    /// M-2③:取消的 <c>CancellationToken</c> ⇒ 抛 <see cref="OperationCanceledException"/>,
    /// <b>不是</b>被吞成普通的错误 envelope。
    ///
    /// <para>为什么重要:<c>McpToolRunner.RunAsync</c> 显式<b>不吞</b>
    /// <c>OperationCanceledException</c>(取消不是错误)⇒ 这条测试锁住那条约定
    /// —— 取消绝不能变成「一个假的失败结果」。</para>
    /// </summary>
    [Fact]
    public async Task NodeInstallAsync_CancelledToken_ThrowsOperationCanceled()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tool.NodeInstallAsync(
                "env-1",
                "my-node",
                "https://example.invalid/repo.git",
                null,
                cts.Token));

        Assert.Equal(0, ops.InstallCallCount);
    }

    // —— 🔴 Ruling 70 —— nodeId 路径穿越 ————————————————————————————

    /// <summary>
    /// 🔴 Ruling 70:<c>nodeId</c> 必须是「单个目录名」—— 否则 <c>Path.Combine</c> 会
    /// 把 clone 目标带出 <c>custom_nodes</c>(目录穿越)。
    ///
    /// <para><b>证据链</b>:<c>NodeOperations.cs:154</c> ——
    /// <c>Path.Combine(env.CustomNodesPath, nodeId)</c>;
    /// <c>:167</c> —— <c>git clone --progress -- <repoUrl> <nodeId></c>;
    /// <c>:156-159</c> 的 <c>Directory.Exists</c> 只拦**已存在**的目录 ⇒ 挡不住这条路径。</para>
    ///
    /// <para><b>🔴 断言 <c>InstallCallCount == 0</c></b> —— 证明白名单在
    /// <b>服务层被调用之前</b>就拦住了 ⇒ 没有任何 git 进程会被启动。</para>
    /// </summary>
    [Theory]
    [InlineData(@"..\..\evil")]
    [InlineData("../evil")]
    [InlineData(@"sub\child")]
    [InlineData("sub/child")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".git")]
    [InlineData(".hidden")]
    public async Task NodeInstallAsync_NodeIdIsNotPlainDirectoryName_ReturnsInvalidArgument_AndDoesNotInstall(
        string nodeId)
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync(
            "env-1",
            nodeId,
            "https://example.invalid/repo.git");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Contains("nodeId", ReadErrorMessage(json), StringComparison.Ordinal);
        Assert.Equal(0, ops.InstallCallCount);
    }

    /// <summary>
    /// 🔴 Ruling 70 的配套正向测试:ComfyUI 生态**真实**的 nodeId 形态必须**全部放行** ——
    /// 白名单不能误伤合法输入(误伤 ⇒ AI 装不了任何一个真节点)。
    /// </summary>
    [Theory]
    [InlineData("ComfyUI-Impact-Pack")]
    [InlineData("ComfyUI-AnimateDiff-Evolved")]
    [InlineData("rgthree-comfy")]
    [InlineData("was-node-suite")]
    [InlineData("node")]
    public async Task NodeInstallAsync_LegitimateNodeId_IsAccepted(string nodeId)
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync(
            "env-1",
            nodeId,
            "https://example.invalid/repo.git");

        Assert.Equal(1, ops.InstallCallCount);
        Assert.Equal(nodeId, ops.LastInstallNodeId);
        Assert.DoesNotContain("\"error\"", json, StringComparison.Ordinal);
    }

    /// <summary>
    /// 🔴 Ruling 70:<c>nodeId</c> 超长(上限 64)也必须被拒 —— 防止超长路径引发的
    /// 各平台路径长度问题,以及 AI 拿一整段 URL 当 nodeId。
    /// </summary>
    [Fact]
    public async Task NodeInstallAsync_NodeIdTooLong_ReturnsInvalidArgument_AndDoesNotInstall()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync(
            "env-1",
            new string('n', 65),
            "https://example.invalid/repo.git");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.InstallCallCount);
    }

    /// <summary>
    /// 🔴 Ruling 70:<c>node_upgrade</c> 走<b>同一个</b> <c>RequireNodeId</c>
    /// ⇒ 同一道防线必须对升级路径同样生效(否则 AI 换个 tool 就绕过去了)。
    /// </summary>
    [Fact]
    public async Task NodeUpgradeAsync_NodeIdIsPathTraversal_ReturnsInvalidArgument_AndDoesNotUpgrade()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(MakeNode("env-1", "my-node")),
            ops);

        var json = await tool.NodeUpgradeAsync("env-1", @"..\..\evil");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.UpgradeCallCount);
    }

    // —— 🔴 Ruling 71 —— repoUrl 传输协议白名单 ———————————————————————

    /// <summary>
    /// 🔴 Ruling 71:<c>repoUrl</c> 不得使用 git 的「传输协议」——
    /// 尤其 <c>ext::</c>(它会让 git <b>执行 repoUrl 里带的 shell 命令</b>)。
    ///
    /// <para><b>已实证</b>:本机 <c>git version 2.54.0.windows.1</c>,
    /// <c>git config --get protocol.ext.allow</c> <b>未设置</b>
    /// ⇒ 走 git 内置默认 <c>user</c> ⇒ <c>ext::</c> 对本地用户默认可用
    /// ⇒ 而 MCP server 与 CLI 同权限 ⇒ 这条路是真实的 RCE。</para>
    ///
    /// <para><b>🔴 断言 <c>InstallCallCount == 0</c></b> —— 证明白名单在服务层之前生效
    /// ⇒ <b>没有任何 git 进程被启动</b>(本测试里的 <c>ext::</c> 字符串只是被白名单挡下的
    /// 普通字符串,<b>不会</b>真的执行)。</para>
    /// </summary>
    [Theory]
    [InlineData("ext::sh -c whoami")]
    [InlineData("ext::whatever")]
    [InlineData("fd::whatever")]
    [InlineData("file:///c:/temp/x.git")]
    [InlineData("ftp://example.invalid/x.git")]
    [InlineData("rsync://example.invalid/x")]
    [InlineData("bundle://x.bundle")]
    [InlineData("git+ssh://example.invalid/x.git")]
    public async Task NodeInstallAsync_RepoUrlUsesDisallowedTransport_ReturnsInvalidArgument_AndDoesNotInstall(
        string repoUrl)
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync("env-1", "my-node", repoUrl);

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Contains("repoUrl", ReadErrorMessage(json), StringComparison.Ordinal);
        Assert.Equal(0, ops.InstallCallCount);
    }

    /// <summary>
    /// 🔴 Ruling 71 的配套正向测试:<b>合法</b>的仓库地址必须**全部放行**
    /// —— 白名单不能把正常用法堵死(否则这个 tool 不可用)。
    /// </summary>
    [Theory]
    [InlineData("https://github.com/comfyanonymous/ComfyUI.git")]
    [InlineData("http://example.invalid/repo.git")]
    [InlineData("ssh://git@example.invalid/repo.git")]
    [InlineData("git@github.com:owner/repo.git")]
    [InlineData("git@example.invalid:owner/repo.git")]
    [InlineData(@"D:\repos\my-node")]
    [InlineData("./relative/repo.git")]
    public async Task NodeInstallAsync_AllowedRepoUrl_IsAccepted(string repoUrl)
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync("env-1", "my-node", repoUrl);

        Assert.Equal(1, ops.InstallCallCount);
        Assert.Equal(repoUrl, ops.LastInstallRepoUrl);
        Assert.DoesNotContain("\"error\"", json, StringComparison.Ordinal);
    }

    /// <summary>
    /// 🔴 Ruling 71 的通用规则:<c>repoUrl</c> 不能含空白字符 ——
    /// git 仓库地址里不该有空格,多半是拼错了 ⇒ 直接拒,避免传给 git 时产生歧义。
    /// </summary>
    [Fact]
    public async Task NodeInstallAsync_RepoUrlContainsWhitespace_ReturnsInvalidArgument_AndDoesNotInstall()
    {
        var ops = new FakeNodeOperations(_db);
        var tool = CreateTool(
            new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha")),
            new FakeNodeRepository(),
            ops);

        var json = await tool.NodeInstallAsync(
            "env-1",
            "my-node",
            "https://example.invalid/my repo.git");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, ops.InstallCallCount);
    }

    /// <summary>清理临时 SQLite —— 别在 %TEMP% 里留垃圾。</summary>
    public void Dispose()
    {
        _db.Dispose();
    }
}
