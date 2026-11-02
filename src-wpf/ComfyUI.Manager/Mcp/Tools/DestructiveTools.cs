using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-02) T9:<b>L3 破坏性 tool —— 环境 / 节点 / 批量更新</b>。
///
/// <para><b>本类含 7 个 tool</b>(spec §7.4):
/// <list type="bullet">
/// <item><description>3 个执行 tool:<c>env_delete</c> / <c>node_uninstall</c> / <c>bulk_update</c>;</description></item>
/// <item><description>4 个 preview tool:<c>env_delete_preview</c> / <c>node_uninstall_preview</c> /
/// <c>bulk_update_preview</c> / <c>node_rollback_preview</c>。</description></item>
/// </list></para>
///
/// <para><b>🔴 为什么 preview 与 execute 必须放在同一个类</b>(Ruling 86):
/// 票据绑定的是 (工具名, 目标 id),而目标 id 的算法<b>必须两边完全一致</b> ——
/// 只要有一处偏差,票据就永远匹配不上(表现为「preview 正常,execute 一直报
/// CONFIRM_INVALID」),且这种偏差极难排查。
/// ⇒ 目标 id 算法只写一次,放在 <see cref="McpConfirmGuard"/>,两边都调它。</para>
///
/// <para><b>🔴 依赖选型</b>(Ruling 17 / 88):
/// <list type="bullet">
/// <item><description><c>EnvDeleterService</c> 是 <c>sealed</c> + 方法非 <c>virtual</c>
/// ⇒ 走<b>端口 + 适配器</b>(<see cref="IEnvDeleter"/>);</description></item>
/// <item><description><c>BulkUpdateOrchestrator</c> 同理 ⇒ <see cref="IBulkUpdater"/>;</description></item>
/// <item><description><c>NodeOperations</c> <b>不是 sealed</b>且 <c>UninstallAsync</c> 是
/// <c>virtual</c> ⇒ <b>不需要</b>端口/适配器,直接依赖(与 T7 同一判据)。</description></item>
/// </list></para>
///
/// <para><b>🔴 绝不触发同步 modal</b>(Ruling 46 的同源约束):
/// MCP server 跑在 WPF 进程内 ⇒ 任何同步 WPF modal 都会把<b>整个 server 卡死</b>。
/// 本类的 4 个服务依赖(删除 / 卸载 / 批量更新)<b>都没有</b>同步弹窗分支
/// ⇒ 安全;但<b>新增</b>依赖时必须重新确认这一条。</para>
///
/// <para><b>形状</b>(conventions §1 / Ruling 12):非静态 <c>sealed</c> 类 + <b>构造注入</b> +
/// 公开实例方法;依赖全走构造函数 ⇒ 服务对象不会进 JSON schema。</para>
/// </summary>
public sealed class DestructiveTools
{
    // —— 工具名 ————————————————————————————————————————————————

    /// <summary>环境删除 preview tool 名。</summary>
    public const string EnvDeletePreviewToolName = "env_delete_preview";

    /// <summary>环境删除 tool 名。</summary>
    public const string EnvDeleteToolName = "env_delete";

    /// <summary>节点卸载 preview tool 名。</summary>
    public const string NodeUninstallPreviewToolName = "node_uninstall_preview";

    /// <summary>节点卸载 tool 名。</summary>
    public const string NodeUninstallToolName = "node_uninstall";

    /// <summary>批量更新 preview tool 名。</summary>
    public const string BulkUpdatePreviewToolName = "bulk_update_preview";

    /// <summary>批量更新 tool 名。</summary>
    public const string BulkUpdateToolName = "bulk_update";

    /// <summary>节点回滚 preview tool 名。</summary>
    public const string NodeRollbackPreviewToolName = "node_rollback_preview";

    // —— 工具描述 ——————————————————————————————————————————————

    /// <summary>环境删除 preview tool 描述。</summary>
    public const string EnvDeletePreviewToolDescription =
        "预览「删除某个环境」会发生什么(只读,不删除任何东西)。"
        + "参数:envId(必填,环境 id)。"
        + "返回 JSON 字符串,含:目标摘要(环境名、根路径、状态、节点数、将删除的目录)、"
        + "confirm_token(下一步执行时必须原样带回)、expires_in_seconds(票据有效期秒数)。"
        + "请把摘要念给用户,得到明确同意后,再调 env_delete(envId, confirmToken) 执行删除。";

    /// <summary>环境删除 tool 描述。</summary>
    public const string EnvDeleteToolDescription =
        "删除一个环境及其根目录(不可逆:会递归删除环境目录,并移除本地记录)。"
        + "参数:envId(必填,环境 id);confirmToken(必填,来自 env_delete_preview)。"
        + "返回 JSON 字符串,含:success、operation、env_id、deleted_root_path(被删除的环境根路径)。"
        + "confirmToken 缺失时返回 CONFIRM_REQUIRED;无效或已过期时返回 CONFIRM_INVALID;"
        + "环境不存在时返回 ENV_NOT_FOUND;删除失败时返回 ENV_DELETE_FAILED。";

    /// <summary>节点卸载 preview tool 描述。</summary>
    public const string NodeUninstallPreviewToolDescription =
        "预览「卸载某个自定义节点」会发生什么(只读,不删除任何东西)。"
        + "参数:envId(必填,环境 id);nodeId(必填,节点 id)。"
        + "返回 JSON 字符串,含:目标摘要(环境名、节点 id、节点包名、版本、节点目录路径、目录是否存在)、"
        + "confirm_token、expires_in_seconds。"
        + "请把摘要念给用户,得到明确同意后,再调 node_uninstall(envId, nodeId, confirmToken) 执行卸载。";

    /// <summary>节点卸载 tool 描述。</summary>
    public const string NodeUninstallToolDescription =
        "卸载某个环境里的一个自定义节点(不可逆:会递归删除该节点的目录,并移除本地节点记录)。"
        + "参数:envId(必填,环境 id);nodeId(必填,节点 id);confirmToken(必填,来自 node_uninstall_preview)。"
        + "返回 JSON 字符串,含:success、operation、env_id、node_id、version。"
        + "confirmToken 缺失时返回 CONFIRM_REQUIRED;无效或已过期时返回 CONFIRM_INVALID;"
        + "环境不存在时返回 ENV_NOT_FOUND;节点不存在时返回 NODE_NOT_FOUND;卸载失败时返回 GIT_FAILED。";

    /// <summary>批量更新 preview tool 描述。</summary>
    public const string BulkUpdatePreviewToolDescription =
        "预览「批量更新」会更新哪些目标(只读,不执行任何 git 操作)。"
        + "参数:jobs(必填,目标数组,每项含 envId、targetKind、nodeId;"
        + "targetKind 取值为 comfyui / comfyui_manager / node;nodeId 仅在 targetKind=node 时需要)。"
        + "返回 JSON 字符串,含:目标摘要(逐项列出环境名、目标种类、节点 id)、job_count、"
        + "confirm_token、expires_in_seconds。"
        + "请把摘要念给用户,得到明确同意后,再调 bulk_update(jobs, confirmToken) 执行更新。";

    /// <summary>批量更新 tool 描述。</summary>
    public const string BulkUpdateToolDescription =
        "批量更新若干 ComfyUI 源 / ComfyUI-Manager / 自定义节点(会执行 git pull,写本地仓库)。"
        + "参数:jobs(必填,目标数组,每项含 envId、targetKind、nodeId;"
        + "targetKind 取值为 comfyui / comfyui_manager / node);"
        + "confirmToken(必填,来自 bulk_update_preview)。"
        + "返回 JSON 字符串,含:success、total、succeeded、skipped、failed、rows(逐项结果)。"
        + "confirmToken 缺失时返回 CONFIRM_REQUIRED;无效或已过期时返回 CONFIRM_INVALID;"
        + "jobs 为空时返回 INVALID_ARGUMENT。";

    /// <summary>节点回滚 preview tool 描述。</summary>
    public const string NodeRollbackPreviewToolDescription =
        "预览「把某个自定义节点回滚到指定提交」会发生什么(只读,不执行任何 git 操作)。"
        + "参数:envId(必填,环境 id);nodeId(必填,节点 id);sha(必填,要回滚到的提交 id 或 tag)。"
        + "返回 JSON 字符串,含:目标摘要(环境名、节点 id、当前版本、目标提交、节点目录路径、"
        + "不可逆警告)、confirm_token、expires_in_seconds。"
        + "请把摘要念给用户,得到明确同意后,再调 node_rollback(envId, nodeId, sha, confirmToken) 执行回滚。";

    // —— 依赖 ————————————————————————————————————————————————

    private readonly IEnvironmentRepository _envRepo;
    private readonly INodeRepository _nodeRepo;
    private readonly IEnvDeleter _envDeleter;
    private readonly NodeOperations _nodeOperations;
    private readonly IBulkUpdater _bulkUpdater;
    private readonly McpConfirmStore _confirmStore;

    /// <summary>
    /// 构造 tool 实例。
    /// </summary>
    /// <param name="envRepo">环境仓库(接口)。</param>
    /// <param name="nodeRepo">节点仓库(接口)。</param>
    /// <param name="envDeleter">环境删除端口(生产上是 <c>EnvDeleterAdapter</c>)。</param>
    /// <param name="nodeOperations">节点操作服务(非 sealed + virtual ⇒ 可派生替身)。</param>
    /// <param name="bulkUpdater">批量更新端口(生产上是 <c>BulkUpdateAdapter</c>)。</param>
    /// <param name="confirmStore">
    /// 票据存储。<b>🔴 必须是 DI 里的 singleton</b>(Ruling 87)——
    /// 否则 preview 与 execute 会拿到两个 store ⇒ 票据永远匹配不上
    /// ⇒ 破坏性操作<b>永远执行不了</b>。
    /// </param>
    public DestructiveTools(
        IEnvironmentRepository envRepo,
        INodeRepository nodeRepo,
        IEnvDeleter envDeleter,
        NodeOperations nodeOperations,
        IBulkUpdater bulkUpdater,
        McpConfirmStore confirmStore)
    {
        _envRepo = envRepo ?? throw new ArgumentNullException(nameof(envRepo));
        _nodeRepo = nodeRepo ?? throw new ArgumentNullException(nameof(nodeRepo));
        _envDeleter = envDeleter ?? throw new ArgumentNullException(nameof(envDeleter));
        _nodeOperations = nodeOperations ?? throw new ArgumentNullException(nameof(nodeOperations));
        _bulkUpdater = bulkUpdater ?? throw new ArgumentNullException(nameof(bulkUpdater));
        _confirmStore = confirmStore ?? throw new ArgumentNullException(nameof(confirmStore));
    }

    // —— 环境删除 ——————————————————————————————————————————————

    /// <summary>
    /// 预览删除环境(只读)。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>预览 JSON(含 confirm_token)。</returns>
    public Task<string> EnvDeletePreviewAsync(string envId, CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = RequireEnvId(envId);
            var env = RequireEnv(id);

            var nodeCount = _nodeRepo.ListByEnv(id).Count;
            var targetId = McpConfirmGuard.EnvTargetId(id);

            var summary = new DestructivePreviewSummary(
                EnvDeleteToolName,
                targetId,
                "删除环境",
                new EnvDeletePreviewDetail(
                    env.Name,
                    env.RootPath,
                    env.Status,
                    nodeCount,
                    Directory.Exists(env.RootPath),
                    env.CustomNodesPath,
                    string.IsNullOrWhiteSpace(env.ModelsDirectory) ? null : env.ModelsDirectory),
                DescribeEnvRisks(env, nodeCount));

            return SerializePreview(summary, _confirmStore.Issue(EnvDeleteToolName, targetId), _confirmStore.Ttl);
        }, ct);

    /// <summary>
    /// 删除环境(不可逆)。
    ///
    /// <para><b>🔴 <paramref name="confirmToken"/> 故意<b>不给默认值</b></b>:
    /// MCP SDK 生成 JSON schema 时,「带 C# 默认值的参数」会被排除在 <c>required</c> 数组之外
    /// ⇒ 若写成 <c>string? confirmToken = null</c>,AI 看到的 schema 会说
    /// 「confirmToken 可选」⇒ 它可能不带票直接调删除 ⇒ 只能靠运行时的 CONFIRM_REQUIRED 兜底。
    /// 而 AI 是<b>照 schema 填参数</b>的 —— schema 说可选,它就敢不填。
    /// ⇒ 去掉默认值,让 schema 如实声明它必填。</para>
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="confirmToken">来自 <c>env_delete_preview</c> 的票据(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>删除结果 JSON。</returns>
    public Task<string> EnvDeleteAsync(
        string envId,
        string? confirmToken,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = RequireEnvId(envId);
            var targetId = McpConfirmGuard.EnvTargetId(id);

            // 🔴 先查目标存在性,再校验票据 —— 错误码的「可行动性」优先级:
            // 环境不存在时,AI 唯一能做的修复是「换个对的 env id」;
            // 若先校验票据,AI 拿到的是 CONFIRM_INVALID ⇒ 它会去重新 preview
            // ⇒ 而 preview 同样报 ENV_NOT_FOUND ⇒ AI 陷入「重拿票据 → 失败」的
            // 死循环,永远看不到真正的原因。
            // ⇒ 目标不存在时一律先报 ENV_NOT_FOUND。
            //
            // 注:这不构成信息泄露 —— MCP server 跑在本机用户自己的进程里,
            // 同一个 env_list tool 已经把所有环境 id 暴露给 AI 了。
            var env = RequireEnv(id);

            // 🔴 票据校验在真正删除之前 —— 而且校验通过即消费(一次一用)。
            McpConfirmGuard.RequireConfirmed(
                _confirmStore, EnvDeleteToolName, targetId, confirmToken, "删除环境");

            await _envDeleter.DeleteAsync(env, ct).ConfigureAwait(false);

            return JsonSerializer.Serialize(
                new EnvDeleteOutcome(true, EnvDeleteToolName, id, env.RootPath),
                McpToolRunner.JsonOpts);
        }, ct);

    // —— 节点卸载 ——————————————————————————————————————————————

    /// <summary>
    /// 预览卸载节点(只读)。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="nodeId">节点 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>预览 JSON(含 confirm_token)。</returns>
    public Task<string> NodeUninstallPreviewAsync(
        string envId,
        string nodeId,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = RequireEnvId(envId);
            var node = RequireNodeId(nodeId);

            var env = RequireEnv(id);
            var scanned = RequireNodeInEnv(node, id);

            var targetId = McpConfirmGuard.NodeTargetId(id, node);

            var summary = new DestructivePreviewSummary(
                NodeUninstallToolName,
                targetId,
                "卸载自定义节点",
                new NodeUninstallPreviewDetail(
                    env.Name,
                    node,
                    scanned.Package,
                    scanned.Version,
                    scanned.PackagePath,
                    Directory.Exists(scanned.PackagePath)),
                "卸载会递归删除该节点的目录,并移除本地节点库里的记录 —— 不可撤销。");

            return SerializePreview(summary, _confirmStore.Issue(NodeUninstallToolName, targetId), _confirmStore.Ttl);
        }, ct);

    /// <summary>
    /// 卸载节点(不可逆)。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="nodeId">节点 id(必填)。</param>
    /// <param name="confirmToken">来自 <c>node_uninstall_preview</c> 的票据(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>卸载结果 JSON。</returns>
    public Task<string> NodeUninstallAsync(
        string envId,
        string nodeId,
        string? confirmToken,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = RequireEnvId(envId);
            var node = RequireNodeId(nodeId);
            var targetId = McpConfirmGuard.NodeTargetId(id, node);

            // 🔴 先查目标存在性,再校验票据 —— 理由同 EnvDeleteAsync:
            // 目标不存在时唯一可行动的是「换个对的 id」,先报 CONFIRM_INVALID
            // 会让 AI 陷入「重拿票据 → 失败」的死循环。
            _ = RequireEnv(id);
            _ = RequireNodeInEnv(node, id);

            // 🔴 票据校验在真正删除之前 —— 而且校验通过即消费(一次一用)。
            McpConfirmGuard.RequireConfirmed(
                _confirmStore, NodeUninstallToolName, targetId, confirmToken, "卸载节点");

            var result = await _nodeOperations
                .UninstallAsync(id, node, ct)
                .ConfigureAwait(false);

            if (!result.Success)
            {
                var reason = string.IsNullOrWhiteSpace(result.Reason) ? "卸载节点失败" : result.Reason!;
                throw new McpToolException(McpErrorMapper.GitFailed, reason);
            }

            return JsonSerializer.Serialize(
                new NodeUninstallOutcome(true, NodeUninstallToolName, id, node, result.Version),
                McpToolRunner.JsonOpts);
        }, ct);

    // —— 批量更新 ——————————————————————————————————————————————

    /// <summary>
    /// 预览批量更新(只读)。
    /// </summary>
    /// <param name="jobs">目标数组(必填,非空)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>预览 JSON(含 confirm_token)。</returns>
    public Task<string> BulkUpdatePreviewAsync(
        IReadOnlyList<BulkUpdateJob> jobs,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var normalized = NormalizeJobs(jobs);
            var targetId = McpConfirmGuard.BulkTargetId(normalized);

            var details = normalized
                .Select(job =>
                {
                    var env = _envRepo.Get(job.EnvId);
                    return new BulkUpdatePreviewItem(
                        job.EnvId,
                        env?.Name ?? "(环境不存在)",
                        job.TargetKind,
                        job.NodeId,
                        env is null);
                })
                .ToList();

            var summary = new DestructivePreviewSummary(
                BulkUpdateToolName,
                targetId,
                "批量更新",
                new BulkUpdatePreviewDetail(details.Count, details),
                "批量更新会在每个目标目录里执行 git pull —— 会改动本地仓库内容,"
                + "目标缺失的项会被跳过(skipped),git 失败的项会记为 failed。");

            return SerializePreview(summary, _confirmStore.Issue(BulkUpdateToolName, targetId), _confirmStore.Ttl);
        }, ct);

    /// <summary>
    /// 执行批量更新(会跑 git pull)。
    /// </summary>
    /// <param name="jobs">目标数组(必填,非空)。</param>
    /// <param name="confirmToken">来自 <c>bulk_update_preview</c> 的票据(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>批量更新结果 JSON。</returns>
    public Task<string> BulkUpdateAsync(
        IReadOnlyList<BulkUpdateJob> jobs,
        string? confirmToken,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var normalized = NormalizeJobs(jobs);
            var targetId = McpConfirmGuard.BulkTargetId(normalized);

            // 🔴 票据校验在真正跑 git 之前 —— 而且校验通过即消费(一次一用)。
            McpConfirmGuard.RequireConfirmed(
                _confirmStore, BulkUpdateToolName, targetId, confirmToken, "批量更新");

            var summary = await _bulkUpdater
                .StartAsync(normalized, ct, log: null)
                .ConfigureAwait(false);

            return JsonSerializer.Serialize(
                new BulkUpdateOutcome(
                    true,
                    BulkUpdateToolName,
                    summary.Total,
                    summary.Succeeded,
                    summary.Skipped,
                    summary.Failed,
                    summary.Rows
                        .Select(row => new BulkUpdateOutcomeRow(
                            row.EnvId,
                            row.TargetKind.ToString(),
                            row.NodeId,
                            row.Status,
                            row.Reason,
                            row.LatencyMs))
                        .ToList()),
                McpToolRunner.JsonOpts);
        }, ct);

    // —— 节点回滚 preview(执行 tool 在 NodeLifecycleTools)————————————

    /// <summary>
    /// 预览节点回滚(只读)。
    ///
    /// <para><b>为什么 preview 在本类、执行在 <see cref="NodeLifecycleTools"/></</b>:
    /// <c>node_rollback</c> 的执行方法在 T7 就已实现(只是<b>刻意没注册</b>),
    /// 移到本类会改 T7 的既有测试 ⇒ 按「拒绝盲目重构」(CLAUDE.md §3.2)保留原处,
    /// 只给它补上 confirmToken 校验。
    /// 而 preview <b>只读</b> ⇒ 放在本类与其它 3 个 preview 同居,
    /// 保证「preview 说的 = execute 做的」这条不变量集中可查。</para>
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="nodeId">节点 id(必填)。</param>
    /// <param name="sha">要回滚到的提交 id / tag(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>预览 JSON(含 confirm_token)。</returns>
    public Task<string> NodeRollbackPreviewAsync(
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

            var env = RequireEnv(id);
            var scanned = RequireNodeInEnv(node, id);

            // 🔴 目标 id 必须与 NodeLifecycleTools.NodeRollbackAsync 算的一致 ——
            // 两边都调 McpConfirmGuard.NodeRollbackTargetId(envId, nodeId, sha)。
            //
            // 🔴🔴 sha **必须**进 targetId(T9 review Important #1):
            // preview 把 target_sha 念给用户,用户批准的是「回滚到 X」;
            // 若票据只绑 (env, node),AI 拿同一张票把 sha 换成 Y 一样能过校验
            // ⇒ 执行的是用户**从未看过**的 Y ⇒ 整个「二次确认」的意义就没了。
            var targetId = McpConfirmGuard.NodeRollbackTargetId(id, node, target);

            var summary = new DestructivePreviewSummary(
                NodeLifecycleTools.NodeRollbackToolName,
                targetId,
                "回滚自定义节点到指定提交",
                new NodeRollbackPreviewDetail(
                    env.Name,
                    node,
                    scanned.Package,
                    scanned.Version,
                    target,
                    scanned.PackagePath),
                "回滚会在节点目录里执行 git reset --hard —— 会丢弃该目录里所有未提交的改动,不可撤销。");

            return SerializePreview(summary, _confirmStore.Issue(NodeLifecycleTools.NodeRollbackToolName, targetId), _confirmStore.Ttl);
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

    /// <summary>
    /// 校验 nodeId —— 走<b>共享白名单</b>(T9 review Important #3)。
    ///
    /// <para><b>🔴 为什么不能在这里只做「trim + 判空」</b>:
    /// <c>node_rollback_preview</c> / <c>node_uninstall_preview</c> 与
    /// <c>node_install</c> / <c>node_rollback</c> 走的是<b>同一个参数</b>,
    /// 但两边的合法性判定一旦不一致,就会出现「preview 给 <c>..</c> 签了票,
    /// execute 却报 CONFIRM_INVALID」这种自相矛盾的结果 ——
    /// AI 完全无法据此恢复。
    /// ⇒ 白名单规则<b>只写一次</b>(<see cref="McpNodeIdValidator"/>),两边共用。</para>
    /// </summary>
    /// <param name="nodeId">待校验的节点 id。</param>
    /// <returns>规范化后的 nodeId。</returns>
    private static string RequireNodeId(string nodeId)
        => McpNodeIdValidator.Require(nodeId);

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

    /// <summary>取环境 —— 不存在则抛 <c>ENV_NOT_FOUND</c>(Ruling 44)。</summary>
    private Environment RequireEnv(string envId)
        => _envRepo.Get(envId)
           ?? throw new McpToolException(McpErrorMapper.EnvNotFound, $"环境 {envId} 不存在");

    /// <summary>
    /// 取节点 —— 不存在则抛 <c>NODE_NOT_FOUND</c>;存在但不属于该环境也抛同一个码
    /// (Ruling 44 / 63,详见 <c>NodeLifecycleTools.RequireNodeInEnv</c>)。
    /// </summary>
    private ScannedNode RequireNodeInEnv(string nodeId, string envId)
    {
        var node = _nodeRepo.Get(nodeId)
            ?? throw new McpToolException(McpErrorMapper.NodeNotFound, $"节点 {nodeId} 不存在");

        if (!string.Equals(node.EnvId, envId, StringComparison.Ordinal))
        {
            var owner = string.IsNullOrWhiteSpace(node.EnvId)
                ? "节点库里的非环境来源条目(没有归属环境)"
                : $"环境 {node.EnvId}";

            throw new McpToolException(
                McpErrorMapper.NodeNotFound,
                $"节点 {nodeId} 在节点库里登记于{owner},不属于环境 {envId}"
                + " —— 请确认 envId(同名节点装在多个环境时,节点库只保留一条记录)");
        }

        return node;
    }

    /// <summary>
    /// 归一化 job 列表 —— 校验 envId / targetKind / nodeId 的组合是否合法。
    ///
    /// <para><b>🔴 校验顺序很重要</b>:<c>target_kind = "node"</c> 时
    /// <b>必须</b>给 <c>nodeId</c> —— 服务层若拿到 null,会在那一行
    /// 直接记 skipped(而不是失败)⇒ AI 看到「更新完成」,实际那个节点
    /// <b>根本没被更新</b> ⇒ 静默的漏做。
    /// ⇒ 在 tool 层就判为 <c>INVALID_ARGUMENT</c>。</para>
    /// </summary>
    /// <param name="jobs">原始 job 数组。</param>
    /// <returns>归一化后的 job 数组(envId / targetKind 去空白,nodeId 去空白或 null)。</returns>
    /// <exception cref="ArgumentException">jobs 为 null / 空,或某一项字段非法。</exception>
    private static IReadOnlyList<BulkUpdateJob> NormalizeJobs(IReadOnlyList<BulkUpdateJob>? jobs)
    {
        if (jobs is null)
        {
            throw new ArgumentException("jobs 不能为空 —— 请提供要更新的目标数组", nameof(jobs));
        }

        if (jobs.Count == 0)
        {
            throw new ArgumentException("jobs 不能为空 —— 至少要有一个更新目标", nameof(jobs));
        }

        var normalized = new List<BulkUpdateJob>(jobs.Count);
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i]
                ?? throw new ArgumentException($"jobs[{i}] 不能为空", nameof(jobs));

            var envId = (job.EnvId ?? string.Empty).Trim();
            if (envId.Length == 0)
            {
                throw new ArgumentException($"jobs[{i}].envId 不能为空", nameof(jobs));
            }

            var targetKind = (job.TargetKind ?? string.Empty).Trim().ToLowerInvariant();
            if (targetKind.Length == 0)
            {
                throw new ArgumentException($"jobs[{i}].targetKind 不能为空", nameof(jobs));
            }

            // 提前用适配器同款的映射校验取值 —— 非法值必须在 preview 阶段就暴露,
            // 不能等到 execute 才炸(那时 git 已经在跑了)。
            _ = Adapters.BulkUpdateAdapter.ParseTargetKind(targetKind);

            var nodeId = string.IsNullOrWhiteSpace(job.NodeId) ? null : job.NodeId.Trim();
            if (targetKind == "node" && nodeId is null)
            {
                throw new ArgumentException(
                    $"jobs[{i}].nodeId 不能为空 —— targetKind 为 node 时必须指定节点 id",
                    nameof(jobs));
            }

            if (targetKind != "node" && nodeId is not null)
            {
                throw new ArgumentException(
                    $"jobs[{i}].nodeId 只在 targetKind 为 node 时才有意义 —— 当前 targetKind='{targetKind}'",
                    nameof(jobs));
            }

            normalized.Add(new BulkUpdateJob(envId, targetKind, nodeId));
        }

        return normalized;
    }

    /// <summary>描述删除环境时会发生的副作用 —— 让用户知道会损失什么。</summary>
    private static string DescribeEnvRisks(Environment env, int nodeCount)
    {
        var parts = new List<string>
        {
            "会递归删除环境根目录 —— 不可撤销。",
        };

        if (string.Equals(env.Status, "running", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add("该环境正在运行,删除时会先自动停止它。");
        }

        if (nodeCount > 0)
        {
            parts.Add($"该环境下的 {nodeCount} 个自定义节点目录会一并消失。");
        }

        if (!Directory.Exists(env.RootPath))
        {
            parts.Add("(注意:根目录当前已不存在,只会清理本地记录。)");
        }

        return string.Join("", parts);
    }

    /// <summary>把 preview 摘要序列化成对外 JSON(含票据)。</summary>
    /// <param name="summary">预览摘要。</param>
    /// <param name="confirmToken">刚签发的票据。</param>
    /// <param name="ttl">票据有效期 —— <b>读 store 实例的真实 TTL</b>,不写死常量。</param>
    private static string SerializePreview(DestructivePreviewSummary summary, string confirmToken, TimeSpan ttl)
        => JsonSerializer.Serialize(
            new DestructivePreviewEnvelope(
                summary,
                confirmToken,
                (int)ttl.TotalSeconds,
                summary.Tool switch
                {
                    EnvDeleteToolName => "调用 env_delete(envId, confirmToken) 执行删除",
                    NodeUninstallToolName => "调用 node_uninstall(envId, nodeId, confirmToken) 执行卸载",
                    BulkUpdateToolName => "调用 bulk_update(jobs, confirmToken) 执行更新",
                    _ => "调用对应的执行 tool 并带上 confirmToken 执行",
                }),
            McpToolRunner.JsonOpts);
}

/// <summary>
/// v1.0.0.x (2026-11-02) T9:preview tool 的<b>对外 JSON 形状</b>。
///
/// <para>preview 是只读的 ⇒ 返回体里<b>不含任何"已执行"语义</b>,
/// 只有「将要发生什么」+ 一张一次性的票据。</para>
/// </summary>
/// <param name="Summary">目标摘要(见 <see cref="DestructivePreviewSummary"/>)。</param>
/// <param name="ConfirmToken">票据 —— 执行 tool 时必须原样带回。</param>
/// <param name="ExpiresInSeconds">票据有效期(秒)。</param>
/// <param name="NextStep">给 AI 的下一步指引(人类可读)。</param>
public sealed record DestructivePreviewEnvelope(
    [property: JsonPropertyName("summary")] DestructivePreviewSummary Summary,
    [property: JsonPropertyName("confirm_token")] string ConfirmToken,
    [property: JsonPropertyName("expires_in_seconds")] int ExpiresInSeconds,
    [property: JsonPropertyName("next_step")] string NextStep);

/// <summary>
/// v1.0.0.x (2026-11-02) T9:preview 摘要的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Tool">对应的执行 tool 名(AI 拿它决定下一步调谁)。</param>
/// <param name="TargetId">目标 id(票据绑定的那个)。</param>
/// <param name="Action">人类可读的动作名。</param>
/// <param name="Detail">具体细节(按 tool 不同,形状不同)。</param>
/// <param name="Risks">副作用说明 —— 念给用户听的部分。</param>
public sealed record DestructivePreviewSummary(
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("target_id")] string TargetId,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("detail")] object Detail,
    [property: JsonPropertyName("risks")] string Risks);

/// <summary>v1.0.0.x (2026-11-02) T9:<c>env_delete_preview</c> 的细节。</summary>
/// <param name="EnvName">环境名。</param>
/// <param name="RootPath">环境根路径(将被递归删除)。</param>
/// <param name="Status">当前状态(running 时会先自动停服)。</param>
/// <param name="NodeCount">该环境下的自定义节点数量。</param>
/// <param name="RootDirectoryExists">根目录当前是否存在。</param>
/// <param name="CustomNodesPath">自定义节点目录(会被一并删除)。</param>
/// <param name="ModelsDirectory">模型目录(若在根目录外,则不会被删)。</param>
public sealed record EnvDeletePreviewDetail(
    [property: JsonPropertyName("env_name")] string EnvName,
    [property: JsonPropertyName("root_path")] string RootPath,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("node_count")] int NodeCount,
    [property: JsonPropertyName("root_directory_exists")] bool RootDirectoryExists,
    [property: JsonPropertyName("custom_nodes_path")] string? CustomNodesPath,
    [property: JsonPropertyName("models_directory")] string? ModelsDirectory);

/// <summary>v1.0.0.x (2026-11-02) T9:<c>node_uninstall_preview</c> 的细节。</summary>
/// <param name="EnvName">环境名。</param>
/// <param name="NodeId">节点 id。</param>
/// <param name="Package">节点包名。</param>
/// <param name="Version">当前版本。</param>
/// <param name="PackagePath">节点目录路径(将被递归删除)。</param>
/// <param name="DirectoryExists">节点目录当前是否存在。</param>
public sealed record NodeUninstallPreviewDetail(
    [property: JsonPropertyName("env_name")] string EnvName,
    [property: JsonPropertyName("node_id")] string NodeId,
    [property: JsonPropertyName("package")] string Package,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("package_path")] string PackagePath,
    [property: JsonPropertyName("directory_exists")] bool DirectoryExists);

/// <summary>v1.0.0.x (2026-11-02) T9:<c>bulk_update_preview</c> 的细节。</summary>
/// <param name="JobCount">目标数量。</param>
/// <param name="Items">逐项目标。</param>
public sealed record BulkUpdatePreviewDetail(
    [property: JsonPropertyName("job_count")] int JobCount,
    [property: JsonPropertyName("items")] IReadOnlyList<BulkUpdatePreviewItem> Items);

/// <summary>v1.0.0.x (2026-11-02) T9:<c>bulk_update_preview</c> 的单个目标。</summary>
/// <param name="EnvId">环境 id。</param>
/// <param name="EnvName">环境名(环境不存在时为占位文案)。</param>
/// <param name="TargetKind">目标种类。</param>
/// <param name="NodeId">节点 id(非 node 目标为 null)。</param>
/// <param name="EnvMissing">环境是否已不存在(会被跳过)。</param>
public sealed record BulkUpdatePreviewItem(
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("env_name")] string EnvName,
    [property: JsonPropertyName("target_kind")] string TargetKind,
    [property: JsonPropertyName("node_id")] string? NodeId,
    [property: JsonPropertyName("env_missing")] bool EnvMissing);

/// <summary>v1.0.0.x (2026-11-02) T9:<c>node_rollback_preview</c> 的细节。</summary>
/// <param name="EnvName">环境名。</param>
/// <param name="NodeId">节点 id。</param>
/// <param name="Package">节点包名。</param>
/// <param name="CurrentVersion">当前版本。</param>
/// <param name="TargetSha">要回滚到的提交。</param>
/// <param name="PackagePath">节点目录路径。</param>
public sealed record NodeRollbackPreviewDetail(
    [property: JsonPropertyName("env_name")] string EnvName,
    [property: JsonPropertyName("node_id")] string NodeId,
    [property: JsonPropertyName("package")] string Package,
    [property: JsonPropertyName("current_version")] string? CurrentVersion,
    [property: JsonPropertyName("target_sha")] string TargetSha,
    [property: JsonPropertyName("package_path")] string PackagePath);

/// <summary>
/// v1.0.0.x (2026-11-02) T9 fix:<c>env_delete</c> 执行成功时的对外 JSON 形状。
///
/// <para><b>🔴 为什么要拆成两个 record</b>(T9 review Important #2):
/// 之前 <c>env_delete</c> 与 <c>node_uninstall</c> 共用一个 outcome record,
/// 里面的 <c>target</c> 字段<b>在两个 tool 里含义完全不同</b>
/// (<c>env_delete</c> 是「被递归删除的根路径」,<c>node_uninstall</c> 是「节点 id」),
/// 而两个 tool 的 description 又分别写着 <c>deleted_root_path</c> / <c>node_id</c>
/// ⇒ <b>描述与实现对不上</b>:AI 照 description 去取 <c>deleted_root_path</c>,
/// 拿到的却是 <c>target</c>(或者反过来取不到)。
/// ⇒ 拆成两个<b>语义各自明确</b>的 record,让 description 与实现<b>一字不差</b>。</para>
/// </summary>
/// <param name="Success">恒为 true(失败会走错误 envelope)。</param>
/// <param name="Operation">操作名。</param>
/// <param name="EnvId">环境 id。</param>
/// <param name="DeletedRootPath">被递归删除的环境根路径。</param>
public sealed record EnvDeleteOutcome(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("deleted_root_path")] string DeletedRootPath);

/// <summary>
/// v1.0.0.x (2026-11-02) T9 fix:<c>node_uninstall</c> 执行成功时的对外 JSON 形状。
///
/// <para>与 <see cref="EnvDeleteOutcome"/> 分开的原因见那里的说明(Important #2)。</para>
/// </summary>
/// <param name="Success">恒为 true(失败会走错误 envelope)。</param>
/// <param name="Operation">操作名。</param>
/// <param name="EnvId">环境 id。</param>
/// <param name="NodeId">被卸载的节点 id。</param>
/// <param name="Version">卸载后节点库里的版本(拿不到时为 null)。</param>
public sealed record NodeUninstallOutcome(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("node_id")] string NodeId,
    [property: JsonPropertyName("version")] string? Version);

/// <summary>
/// v1.0.0.x (2026-11-02) T9:<c>bulk_update</c> 执行结果的对外 JSON 形状。
/// </summary>
/// <param name="Success">恒为 true(失败会走错误 envelope)。</param>
/// <param name="Operation">操作名。</param>
/// <param name="Total">目标总数。</param>
/// <param name="Succeeded">成功数。</param>
/// <param name="Skipped">跳过数。</param>
/// <param name="Failed">失败数。</param>
/// <param name="Rows">逐项结果。</param>
public sealed record BulkUpdateOutcome(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("succeeded")] int Succeeded,
    [property: JsonPropertyName("skipped")] int Skipped,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("rows")] IReadOnlyList<BulkUpdateOutcomeRow> Rows);

/// <summary>
/// v1.0.0.x (2026-11-02) T9:<c>bulk_update</c> 单项结果的对外 JSON 形状。
/// </summary>
/// <param name="EnvId">环境 id。</param>
/// <param name="TargetKind">目标种类(枚举名)。</param>
/// <param name="NodeId">节点 id(非 node 目标为 null)。</param>
/// <param name="Status">状态(succeeded / skipped / failed)。</param>
/// <param name="Reason">失败或跳过的原因。</param>
/// <param name="LatencyMs">耗时(毫秒)。</param>
public sealed record BulkUpdateOutcomeRow(
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("target_kind")] string TargetKind,
    [property: JsonPropertyName("node_id")] string? NodeId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("latency_ms")] int LatencyMs);
