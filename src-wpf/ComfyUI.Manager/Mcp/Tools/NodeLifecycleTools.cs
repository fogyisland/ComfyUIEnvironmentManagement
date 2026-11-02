using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-02) T7:<b>L2 写 tool —— 节点生命周期</b>(3 个:
/// <c>node_install</c> / <c>node_upgrade</c> / <c>node_rollback</c>)。
///
/// <para><b>形状</b>(conventions §1 / Ruling 12):非静态 <c>sealed</c> 类 + <b>构造注入</b> +
/// 公开实例方法;依赖全走构造函数 ⇒ 服务对象不会进 JSON schema。</para>
///
/// <para><b>🔴 L2 = 有副作用</b>:这三个 tool 会 <c>git clone</c> / <c>git pull</c> /
/// <c>git reset --hard</c> 并写本地节点库。tool 描述里<b>必须</b>明写「有写副作用」
/// (与 T5 <c>node_rescan</c> / T6 三个 env tool 同一约定)。</para>
///
/// <para><b>依赖选型</b>(Ruling 17 / 24):<see cref="NodeOperations"/> <b>不是 sealed</b>,
/// 且 <c>InstallAsync</c> / <c>UpgradeAsync</c> / <c>RollbackAsync</c> 三个方法<b>都是
/// <c>virtual</c></b> ⇒ 按判定标准<b>不需要端口/适配器</b>,直接依赖即可
/// (测试里派生替身,不真跑 git)。它也没有 <c>ProcessLauncher</c> 那种
/// 「Dispose 会 kill 运行中 env 进程树」的副作用 ⇒ Ruling 27 的理由不成立。</para>
///
/// <para><b>🔴 Ruling 46 —— 绝不触发同步 modal</b>:<see cref="NodeOperations.InstallAsync"/>
/// 里有一条分支,当 <c>catalogPipReqs</c> 非空时会调 <c>_showDiffDialog</c> ——
/// 那是一个<b>同步的 WPF modal 弹窗</b>。MCP server 跑在 WPF 进程内(Kestrel)⇒
/// 这个 modal 会把<b>整个 MCP server 卡死</b>到用户手动关闭。
/// ⇒ 本 tool ① 恒传 <c>catalogPipReqs: null</c>(整个 diff 分支被跳过);
/// ② 方法签名里<b>不出现</b> <c>pipRequirements</c> 参数 —— 暴露它等于给 AI 一个
/// 能触发同步 modal 的开关。</para>
///
/// <para><b>🔴 Ruling 49 —— <c>repoUrl</c> 必填</b>:服务层对空 <c>repoUrl</c> <b>不报错</b>,
/// 而是回落到「active download source 的 URL 模板」—— 那是<b>模型下载源</b>模板,
/// 通常不含 <c>{node}</c> 占位符 ⇒ 原样返回 ⇒ <c>git clone &lt;某个模型源URL&gt; &lt;nodeId&gt;</c>
/// ⇒ 装进去的东西跟 <c>nodeId</c> 无关,但目录名叫 <c>nodeId</c> ⇒ 后续升级/回滚
/// 会对这个错目录操作,而 AI 只看到「安装成功」。
/// ⇒ tool 层把空/空白 <c>repoUrl</c> 判为 <c>INVALID_ARGUMENT</c>,<b>不暴露这条回落路径</b>。</para>
///
/// <para><b>🔴 Ruling 44 —— 自己预查 env / node</b>:服务层的 <c>RequireEnv</c> 抛
/// <see cref="InvalidOperationException"/>,会落错误映射器的兜底分支 ⇒ <c>INTERNAL</c>
/// ⇒ AI 读成「内部坏了,稍后重试」⇒ 会拿同一个错 id 反复重试。
/// ⇒ tool 层先查,自己抛领域错误码:<c>ENV_NOT_FOUND</c> / <c>NODE_NOT_FOUND</c>。</para>
///
/// <para><b>🔴 Ruling 45 —— 失败转成异常</b>:<see cref="NodeOperationResult"/> 的
/// <c>Success == false</c> 是<b>领域结果</b>不是异常。tool 层把它转成
/// <see cref="McpToolException"/>(<c>GIT_FAILED</c>)交给统一错误出口 ——
/// 否则 AI 拿到的是「一个成功的响应」里套着 <c>success:false</c>,
/// 分不清「调用失败」与「调用成功但结果为否」。</para>
/// </summary>
public sealed class NodeLifecycleTools
{
    /// <summary>节点安装 tool 名。</summary>
    public const string NodeInstallToolName = "node_install";

    /// <summary>
    /// 节点安装 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para>Ruling 26:<b>必须</b>包含「有写副作用」—— 这个 tool 会写本地节点库。</para>
    /// </summary>
    public const string NodeInstallToolDescription =
        "在指定环境里安装一个自定义节点(有写副作用:会在环境的自定义节点目录里 git clone 仓库,并写入本地节点库)。"
        + "参数:envId(必填,环境 id);nodeId(必填,节点目录名/包名);"
        + "repoUrl(必填,git 仓库地址,不能为空);"
        + "targetTag(可选,钉到指定 tag 或提交,不传则用仓库默认分支)。"
        + "返回 JSON 字符串,含:success、operation、env_id、node_id、version。"
        + "环境不存在时返回 ENV_NOT_FOUND;参数缺失或仓库地址为空时返回 INVALID_ARGUMENT;"
        + "clone 失败时返回 GIT_FAILED。";

    /// <summary>节点升级 tool 名。</summary>
    public const string NodeUpgradeToolName = "node_upgrade";

    /// <summary>
    /// 节点升级 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para>Ruling 26:<b>必须</b>包含「有写副作用」—— 这个 tool 会写本地节点库。</para>
    /// </summary>
    public const string NodeUpgradeToolDescription =
        "升级指定环境里已安装的自定义节点(有写副作用:会在节点目录里执行 git pull,并写入本地节点库)。"
        + "参数:envId(必填,环境 id);nodeId(必填,节点 id,先用节点列表工具查)。"
        + "返回 JSON 字符串,含:success、operation、env_id、node_id、version。"
        + "环境不存在时返回 ENV_NOT_FOUND;该环境下没有这个节点时返回 NODE_NOT_FOUND;"
        + "pull 失败时返回 GIT_FAILED。";

    /// <summary>节点回滚 tool 名。</summary>
    public const string NodeRollbackToolName = "node_rollback";

    /// <summary>
    /// 节点回滚 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para>Ruling 26:<b>必须</b>包含「有写副作用」—— 这个 tool 会写本地节点库。</para>
    /// </summary>
    public const string NodeRollbackToolDescription =
        "把指定环境里的自定义节点回滚到指定提交(有写副作用:会在节点目录里执行 git reset --hard,"
        + "会丢弃该目录里未提交的改动,不可撤销)。"
        + "参数:envId(必填,环境 id);nodeId(必填,节点 id);sha(必填,要回滚到的提交 id 或 tag)。"
        + "返回 JSON 字符串,含:success、operation、env_id、node_id、version。"
        + "环境不存在时返回 ENV_NOT_FOUND;该环境下没有这个节点时返回 NODE_NOT_FOUND;"
        + "回滚失败时返回 GIT_FAILED。";

    private readonly IEnvironmentRepository _envRepo;
    private readonly INodeRepository _nodeRepo;
    private readonly NodeOperations _nodeOperations;

    /// <summary>
    /// 构造 tool 实例。
    /// </summary>
    /// <param name="envRepo">环境仓库(接口)。</param>
    /// <param name="nodeRepo">节点仓库(接口)。</param>
    /// <param name="nodeOperations">节点操作服务(非 sealed + virtual ⇒ 可派生替身)。</param>
    public NodeLifecycleTools(
        IEnvironmentRepository envRepo,
        INodeRepository nodeRepo,
        NodeOperations nodeOperations)
    {
        _envRepo = envRepo ?? throw new ArgumentNullException(nameof(envRepo));
        _nodeRepo = nodeRepo ?? throw new ArgumentNullException(nameof(nodeRepo));
        _nodeOperations = nodeOperations ?? throw new ArgumentNullException(nameof(nodeOperations));
    }

    /// <summary>
    /// 在指定环境里安装节点(<c>git clone</c> 到该环境的自定义节点目录)。
    ///
    /// <para><b>🔴 Ruling 46</b>:恒传 <c>catalogPipReqs: null</c> —— 服务层只有在该参数
    /// 非空时才会走 diff 检查分支,而那个分支会弹<b>同步 modal</b>,会把 MCP server 卡死。</para>
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="nodeId">节点目录名/包名(必填)。</param>
    /// <param name="repoUrl">git 仓库地址(必填,不能为空 —— Ruling 49)。</param>
    /// <param name="targetTag">可选:钉到指定 tag / 提交。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>安装结果的 JSON 字符串。</returns>
    public Task<string> NodeInstallAsync(
        string envId,
        string nodeId,
        string repoUrl,
        string? targetTag = null,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = RequireEnvId(envId);
            var node = RequireNodeId(nodeId);
            var repo = RequireRepoUrl(repoUrl);
            var tag = NormalizeOptionalText(targetTag);

            _ = RequireEnv(id);

            // 🔴 Ruling 46:恒传 null —— 见上方说明。绝不能在这里传 catalog 的 pip 依赖。
            var result = await _nodeOperations
                .InstallAsync(id, node, repo, tag, catalogPipReqs: null, progress: null, ct)
                .ConfigureAwait(false);

            var version = EnsureSuccess(result, "安装节点失败");

            return Serialize("install", id, node, version);
        }, ct);

    /// <summary>
    /// 升级节点(<c>git pull --ff-only</c>)。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="nodeId">节点 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>升级结果的 JSON 字符串。</returns>
    public Task<string> NodeUpgradeAsync(
        string envId,
        string nodeId,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = RequireEnvId(envId);
            var node = RequireNodeId(nodeId);

            _ = RequireEnv(id);
            _ = RequireNodeInEnv(node, id);

            var result = await _nodeOperations
                .UpgradeAsync(id, node, progress: null, ct)
                .ConfigureAwait(false);

            var version = EnsureSuccess(result, "升级节点失败");

            return Serialize("upgrade", id, node, version);
        }, ct);

    /// <summary>
    /// 回滚节点到指定提交(<c>git reset --hard</c>)。
    ///
    /// <para><b>🔴 本 tool 尚未注册到 <see cref="McpToolRegistry"/></b> ——
    /// <c>git reset --hard</c> <b>不可逆</b>(会丢弃未提交的改动),需等 T8 的
    /// confirm 护栏落地后才暴露给 AI。T8 接手时只需在
    /// <see cref="McpToolRegistry.CreateAll"/> 里追加一次注册。</para>
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="nodeId">节点 id(必填)。</param>
    /// <param name="sha">目标提交 id / tag(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>回滚结果的 JSON 字符串。</returns>
    public Task<string> NodeRollbackAsync(
        string envId,
        string nodeId,
        string sha,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = RequireEnvId(envId);
            var node = RequireNodeId(nodeId);
            var target = RequireSha(sha);

            _ = RequireEnv(id);
            _ = RequireNodeInEnv(node, id);

            var result = await _nodeOperations
                .RollbackAsync(id, node, target, ct)
                .ConfigureAwait(false);

            var version = EnsureSuccess(result, "回滚节点失败");

            return Serialize("rollback", id, node, version);
        }, ct);

    // —— 内部实现 ————————————————————————————————————————————————

    /// <summary>校验 envId —— 空串 / 空白算「没给参数」(INVALID_ARGUMENT),不是「没找到」。</summary>
    private static string RequireEnvId(string envId)
    {
        var id = (envId ?? string.Empty).Trim();
        if (id.Length == 0)
        {
            throw new ArgumentException("envId 不能为空 —— 请提供环境 id", nameof(envId));
        }

        return id;
    }

    /// <summary>校验 nodeId —— 空串 / 空白算「没给参数」(INVALID_ARGUMENT),不是「没找到」。</summary>
    private static string RequireNodeId(string nodeId)
    {
        var node = (nodeId ?? string.Empty).Trim();
        if (node.Length == 0)
        {
            throw new ArgumentException("nodeId 不能为空 —— 请提供节点 id", nameof(nodeId));
        }

        return node;
    }

    /// <summary>
    /// 校验 repoUrl —— 空串 / 空白算「没给参数」(INVALID_ARGUMENT)。
    ///
    /// <para><b>🔴 Ruling 49</b>:服务层对空 repoUrl 会静默回落到「active download source
    /// 的 URL 模板」—— 那是模型下载源模板,装出来的东西与 nodeId 无关 ⇒ 必须在这里拦下。</para>
    /// </summary>
    private static string RequireRepoUrl(string repoUrl)
    {
        var repo = (repoUrl ?? string.Empty).Trim();
        if (repo.Length == 0)
        {
            throw new ArgumentException(
                "repoUrl 不能为空 —— 请提供节点仓库的 git 地址(留空会回落到模型下载源模板,装错东西)",
                nameof(repoUrl));
        }

        return repo;
    }

    /// <summary>校验 sha —— 空串 / 空白算「没给参数」(INVALID_ARGUMENT)。</summary>
    private static string RequireSha(string sha)
    {
        var target = (sha ?? string.Empty).Trim();
        if (target.Length == 0)
        {
            throw new ArgumentException("sha 不能为空 —— 请提供要回滚到的提交 id 或 tag", nameof(sha));
        }

        return target;
    }

    /// <summary>
    /// 归一化可选文本 —— <b>空串 / 空白 ⇒ null(当没传)</b>,其余去空白。
    ///
    /// <para>与 T6 一致:AI 很容易把「没填」序列化成 <c>""</c>,当成非法参数报错会让它反复重试。</para>
    /// </summary>
    private static string? NormalizeOptionalText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    /// <summary>取环境 —— 不存在则抛 <c>ENV_NOT_FOUND</c>(Ruling 44)。</summary>
    private Models.Environment RequireEnv(string envId)
        => _envRepo.Get(envId)
           ?? throw new McpToolException(McpErrorMapper.EnvNotFound, $"环境 {envId} 不存在");

    /// <summary>
    /// 取节点 —— 不存在则抛 <c>NODE_NOT_FOUND</c>;存在但不属于该环境也抛同一个码
    /// (Ruling 44):服务层的 <c>UpgradeAsync</c> / <c>RollbackAsync</c> 是按节点 id 找目录的,
    /// 不校验环境 ⇒ 如果不在 tool 层拦下,AI 传错环境就会操作到别的环境的节点目录。
    /// </summary>
    private ScannedNode RequireNodeInEnv(string nodeId, string envId)
    {
        var node = _nodeRepo.Get(nodeId)
            ?? throw new McpToolException(McpErrorMapper.NodeNotFound, $"节点 {nodeId} 不存在");

        if (!string.Equals(node.EnvId, envId, StringComparison.Ordinal))
        {
            throw new McpToolException(
                McpErrorMapper.NodeNotFound,
                $"环境 {envId} 下不存在节点 {nodeId}");
        }

        return node;
    }

    /// <summary>
    /// 把领域失败结果转成异常(Ruling 45)—— 失败是<b>领域结果</b>不是异常,
    /// 但 tool 对外只暴露「成功」或「错误 envelope」两种形态。
    /// </summary>
    /// <returns>成功时的版本号(可能是 null —— 有些操作拿不到 HEAD sha)。</returns>
    private static string? EnsureSuccess(NodeOperationResult result, string fallbackReason)
    {
        if (result.Success)
        {
            return result.Version;
        }

        var reason = string.IsNullOrWhiteSpace(result.Reason) ? fallbackReason : result.Reason!;

        // node 的三个操作(clone / pull / git reset --hard)全是 git 操作 ⇒ GIT_FAILED。
        throw new McpToolException(McpErrorMapper.GitFailed, reason);
    }

    /// <summary>序列化成对外 JSON。</summary>
    private static string Serialize(string operation, string envId, string nodeId, string? version)
        => JsonSerializer.Serialize(
            new NodeLifecycleOutcome(true, operation, envId, nodeId, version),
            McpToolRunner.JsonOpts);
}

/// <summary>
/// v1.0.0.x (2026-11-02) T7:节点生命周期结果的<b>对外 JSON 形状</b>(AI 面向的扁平 DTO)。
///
/// <para>三个 tool 共用这一个 record —— 字段完全一致,拆成三份只会带来三处漂移风险。</para>
/// </summary>
/// <param name="Success">是否成功(失败会走错误 envelope,不会出现在这里)。</param>
/// <param name="Operation">操作名(install / upgrade / rollback)。</param>
/// <param name="EnvId">环境 id。</param>
/// <param name="NodeId">节点 id。</param>
/// <param name="Version">操作后的版本(HEAD sha / tag),拿不到时为 null。</param>
public sealed record NodeLifecycleOutcome(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("node_id")] string NodeId,
    [property: JsonPropertyName("version")] string? Version);
