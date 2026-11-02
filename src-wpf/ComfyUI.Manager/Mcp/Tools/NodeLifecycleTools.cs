using System;
using System.IO;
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
    ///
    /// <para><b>🔴 Ruling 85</b>:这是 L3 破坏性操作 ⇒ 描述里必须写清
    /// 「先 preview 再执行」,否则 AI 会直接调它 ⇒ 绕过用户确认。</para>
    /// </summary>
    public const string NodeRollbackToolDescription =
        "把指定环境里的自定义节点回滚到指定提交(有写副作用:会在节点目录里执行 git reset --hard,"
        + "会丢弃该目录里未提交的改动,不可撤销)。"
        + "🔴 这是破坏性操作,必须先调 node_rollback_preview(envId, nodeId, sha) 拿到 confirmToken,"
        + "把预览摘要念给用户确认后,再调用本工具。"
        + "参数:envId(必填,环境 id);nodeId(必填,节点 id);sha(必填,要回滚到的提交 id 或 tag);"
        + "confirmToken(必填,来自 node_rollback_preview)。"
        + "返回 JSON 字符串,含:success、operation、env_id、node_id、version。"
        + "confirmToken 缺失时返回 CONFIRM_REQUIRED;无效或已过期时返回 CONFIRM_INVALID;"
        + "环境不存在时返回 ENV_NOT_FOUND;该环境下没有这个节点时返回 NODE_NOT_FOUND;"
        + "回滚失败时返回 GIT_FAILED。";

    private readonly IEnvironmentRepository _envRepo;
    private readonly INodeRepository _nodeRepo;
    private readonly NodeOperations _nodeOperations;
    private readonly McpConfirmStore _confirmStore;

    /// <summary>
    /// 构造 tool 实例。
    /// </summary>
    /// <param name="envRepo">环境仓库(接口)。</param>
    /// <param name="nodeRepo">节点仓库(接口)。</param>
    /// <param name="nodeOperations">节点操作服务(非 sealed + virtual ⇒ 可派生替身)。</param>
    /// <param name="confirmStore">
    /// 票据存储。<b>🔴 必须是 DI 里的 singleton</b>(Ruling 87)——
    /// 否则 preview 与 execute 会拿到两个 store ⇒ 票据永远匹配不上
    /// ⇒ <c>node_rollback</c> 永远执行不了。
    /// </param>
    public NodeLifecycleTools(
        IEnvironmentRepository envRepo,
        INodeRepository nodeRepo,
        NodeOperations nodeOperations,
        McpConfirmStore confirmStore)
    {
        _envRepo = envRepo ?? throw new ArgumentNullException(nameof(envRepo));
        _nodeRepo = nodeRepo ?? throw new ArgumentNullException(nameof(nodeRepo));
        _nodeOperations = nodeOperations ?? throw new ArgumentNullException(nameof(nodeOperations));
        _confirmStore = confirmStore ?? throw new ArgumentNullException(nameof(confirmStore));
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
    /// <para><b>🔴 破坏性操作 —— 必须带 <c>confirmToken</c></b>(Ruling 85):
    /// <c>git reset --hard</c> <b>不可逆</b>(会丢弃未提交的改动)⇒ 归入
    /// spec §7.4 的「preview + 执行」两步。
    /// ⇒ 先调 <c>node_rollback_preview</c>(在 <see cref="DestructiveTools"/> 里,
    /// 只读)拿到票据,再调本方法。</para>
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="nodeId">节点 id(必填)。</param>
    /// <param name="sha">目标提交 id / tag(必填)。</param>
    /// <param name="confirmToken">
    /// 来自 <c>node_rollback_preview</c> 的票据(必填)。
    /// 缺失 ⇒ <c>CONFIRM_REQUIRED</c>;不匹配 / 过期 ⇒ <c>CONFIRM_INVALID</c>。
    /// </param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>回滚结果的 JSON 字符串。</returns>
    public Task<string> NodeRollbackAsync(
        string envId,
        string nodeId,
        string sha,
        string? confirmToken,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = RequireEnvId(envId);
            var node = RequireNodeId(nodeId);
            var target = RequireSha(sha);

            // 🔴 目标 id 必须与 DestructiveTools.NodeRollbackPreviewAsync 算的一致 ——
            // 两边都调 McpConfirmGuard.NodeTargetId(envId, nodeId)。
            var targetId = McpConfirmGuard.NodeTargetId(id, node);

            // 🔴 先查目标存在性,再校验票据 —— 理由同 DestructiveTools.EnvDeleteAsync:
            // 目标不存在时唯一可行动的是「换个对的 id」,先报 CONFIRM_INVALID
            // 会让 AI 陷入「重拿票据 → 失败」的死循环。
            _ = RequireEnv(id);
            _ = RequireNodeInEnv(node, id);

            // 🔴 票据校验在真正执行 git reset --hard 之前 —— 校验通过即消费(一次一用)。
            McpConfirmGuard.RequireConfirmed(
                _confirmStore, NodeRollbackToolName, targetId, confirmToken, "回滚节点");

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

    /// <summary>
    /// 校验 nodeId —— 空串 / 空白算「没给参数」(INVALID_ARGUMENT),不是「没找到」。
    ///
    /// <para><b>🔴 Ruling 70 —— nodeId 必须是「单个目录名」</b>(路径穿越防线)。</para>
    ///
    /// <para><b>为什么这是必须的</b>:服务层 <c>NodeOperations.InstallAsync</c> 拿 nodeId
    /// 拼目标目录 ——
    /// <c>Path.Combine(env.CustomNodesPath, nodeId)</c>(<c>NodeOperations.cs:154</c>)——
    /// 然后 <c>git clone --progress -- <repoUrl> <nodeId></c>(<c>:167</c>)。
    /// nodeId 里的 <c>..</c> 会让 <c>Path.Combine</c> 直接<b>跳出 <c>custom_nodes</c></b>
    /// ⇒ 攻击者的仓库被 clone 到<b>任意可写目录</b>(目录穿越)。
    /// 而服务层那道 <c>Directory.Exists</c> 检查(<c>:156-159</c>)<b>只拦已存在的目录</b>
    /// ⇒ 挡不住这条路径。</para>
    ///
    /// <para><b>用白名单而不是黑名单</b>:黑名单要枚举「所有危险写法」
    /// (<c>..</c> / <c>..\</c> / <c>%2e%2e%2f</c> / UNC / 盘符 / 绝对路径 …),
    /// 漏一个就漏一条逃逸路径;白名单只承认「一个普通目录名」,其余全拒。</para>
    /// </invoke    /// <remarks>
    /// 合法形态:ComfyUI 生态的 nodeId 形如 <c>ComfyUI-Impact-Pack</c> /
    /// <c>ComfyUI-AnimateDiff-Evolved</c> / <c>rgthree-comfy</c>
    /// ⇒ 纯字母数字 + 连字符 ⇒ 本白名单<b>全部放行</b>。
    /// </remarks>
    /// </summary>
    private static string RequireNodeId(string nodeId)
    {
        var node = (nodeId ?? string.Empty).Trim();
        if (node.Length == 0)
        {
            throw new ArgumentException("nodeId 不能为空 —— 请提供节点 id", nameof(nodeId));
        }

        // —— 白名单:必须是「单个普通目录名」——
        if (node.Length > MaxNodeIdLength)
        {
            throw new ArgumentException(
                $"nodeId 过长(上限 {MaxNodeIdLength} 字符,当前 {node.Length} 字符)"
                + " —— 请用节点仓库的目录名/包名,不要用完整 URL 或路径",
                nameof(nodeId));
        }

        if (node.IndexOfAny(PathSeparators) >= 0)
        {
            throw new ArgumentException(
                $"nodeId 必须是单个目录名,不能含路径分隔符 —— 当前值:'{node}'",
                nameof(nodeId));
        }

        if (node is "." or "..")
        {
            throw new ArgumentException(
                $"nodeId 不能是 '.' 或 '..' —— 当前值:'{node}'",
                nameof(nodeId));
        }

        if (node[0] == '.')
        {
            throw new ArgumentException(
                $"nodeId 不能以 '.' 开头(隐藏目录)—— 当前值:'{node}'",
                nameof(nodeId));
        }

        if (node.IndexOfAny(ReservedFileNameChars) >= 0)
        {
            throw new ArgumentException(
                $"nodeId 含 Windows 保留字符(不能有 : * ? \" < > |)—— 当前值:'{node}'",
                nameof(nodeId));
        }

        foreach (var ch in node)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException(
                    $"nodeId 含控制字符 —— 当前值:{DescribeControlChar(node)}",
                    nameof(nodeId));
            }
        }

        return node;
    }

    /// <summary>nodeId 的长度上限 —— 远超 ComfyUI 生态实际 nodeId 长度。</summary>
    private const int MaxNodeIdLength = 64;

    /// <summary>路径分隔符 —— Windows 的 <c>\</c> 与 POSIX 的 <c>/</c> 都要挡。</summary>
    private static readonly char[] PathSeparators = { '\\', '/' };

    /// <summary>Windows 文件名保留字符 —— 同时挡掉 <c>:</c>(盘符 / ADS)。</summary>
    private static readonly char[] ReservedFileNameChars = { ':', '*', '?', '"', '<', '>', '|' };

    /// <summary>
    /// 把控制字符描述成可读形式(不直接回显原字符)—— 避免把不可见字符塞进 JSON。
    /// </summary>
    private static string DescribeControlChar(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return $"U+{(int)ch:X4}";
            }
        }

        return "(不可见字符)";
    }

    /// <summary>
    /// 校验 repoUrl —— 空串 / 空白算「没给参数」(INVALID_ARGUMENT)。
    ///
    /// <para><b>🔴 Ruling 49</b>:服务层对空 repoUrl 会静默回落到「active download source
    /// 的 URL 模板」—— 那是模型下载源模板,装出来的东西与 nodeId 无关 ⇒ 必须在这里拦下。</para>
    ///
    /// <para><b>🔴 Ruling 71 —— 必须做「传输协议白名单」</b>(否则是 RCE)。</para>
    ///
    /// <para><b>为什么这是必须的</b>:服务层把 repoUrl 原样交给
    /// <c>git clone --progress -- <repoUrl> <nodeId></c>(<c>NodeOperations.cs:167</c>)
    /// ⇒ <b>git 会按 repoUrl 里的传输协议决定怎么取仓库</b>。
    /// git 有一族「传输协议」(<c>ext::</c> / <c>fd::</c> / <c>file://</c> …),
    /// 其中 <c>ext::</c> 会<b>执行 repoUrl 里带的 shell 命令</b>。</para>
    ///
    /// <para><b>已实证这不是假设</b>:本机 <c>git version 2.54.0.windows.1</c>,
    /// <c>git config --get protocol.ext.allow</c> <b>未设置</b>
    /// ⇒ 走 git <b>内置默认值 <c>user</c></b>(<c>--global</c> 里也没有覆盖)
    /// ⇒ <c>ext::</c> 对<b>本地用户</b>默认可用。而 MCP server 与 CLI 同权限
    /// ⇒ AI 只要传 <c>repoUrl = "ext::sh -c ..."</c> 就能让 git 执行任意命令。</para>
    ///
    /// <para><b>用白名单而不是黑名单</b>:git 的传输协议族会增长
    /// (<c>ext::</c> / <c>fd::</c> / <c>file://</c> / <c>ftp://</c> / <c>rsync://</c> /
    /// <c>bundle://</c> / <c>git+ssh://</c> …),黑名单必然漏一个
    /// ⇒ 只放行明确列出的少数几种。</para>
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

        // —— 通用规则:先挡掉明显畸形的输入,再判协议 ——
        if (repo.Length > MaxRepoUrlLength)
        {
            throw new ArgumentException(
                $"repoUrl 过长(上限 {MaxRepoUrlLength} 字符,当前 {repo.Length} 字符)",
                nameof(repoUrl));
        }

        foreach (var ch in repo)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException(
                    $"repoUrl 含控制字符 —— 当前值在 U+{(int)ch:X4} 处",
                    nameof(repoUrl));
            }

            if (char.IsWhiteSpace(ch))
            {
                throw new ArgumentException(
                    "repoUrl 不能含空白字符 —— git 仓库地址里不该有空格(多半是拼错了)",
                    nameof(repoUrl));
            }
        }

        // 🔴 关键规则:含 "::" 就是 git 的「传输协议前缀」(ext:: / fd:: / git+ssh:: …)。
        // 这条必须放在最前面 —— 它是唯一能拦住 ext:: 的规则。
        if (repo.Contains("::", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "repoUrl 不允许使用 git 传输协议(ext:: / fd:: 等)—— "
                + "只允许 https:// / http:// / ssh:// / git@host:path / 本地路径",
                nameof(repoUrl));
        }

        // —— 协议白名单 ——
        if (!IsAllowedRepoUrl(repo))
        {
            throw new ArgumentException(
                "repoUrl 的协议不在允许列表 —— 只允许 https:// / http:// / ssh:// / "
                + "git@host:path / 本地路径(例:https://github.com/owner/repo.git)",
                nameof(repoUrl));
        }

        return repo;
    }

    /// <summary>repoUrl 的长度上限 —— 远超正常 git 仓库地址长度。</summary>
    private const int MaxRepoUrlLength = 2048;

    /// <summary>
    /// 判断 repoUrl 是否落在允许的协议白名单里。
    /// </summary>
    /// <remarks>
    /// 允许的四类:
    /// <list type="number">
    /// <item><description><c>https://</c> / <c>http://</c> —— 常规远程仓库;</description></item>
    /// <item><description><c>ssh://</c> —— 常规远程仓库(SSH);</description></item>
    /// <item><description>scp-like <c>git@host:path</c> —— SSH 的老写法(注意它含 <c>:</c>
    /// 但<b>不含</b> <c>::</c>,已在上游被 <c>RequireRepoUrl</c> 挡掉 <c>::</c> 之后处理);</description></item>
    /// <item><description>本地路径 —— 绝对路径或含路径分隔符的相对路径。</description></item>
    /// </list>
    /// </remarks>
    private static bool IsAllowedRepoUrl(string repo)
    {
        // —— 本地路径:绝对路径,或含分隔符的相对路径 ——
        if (Path.IsPathRooted(repo))
        {
            return true;
        }

        // 🔴 判定顺序很关键:**先判「是不是 scheme:// 形态」**。
        //
        // 原因:scp-like 的 `host:path` 与 URL 的 `scheme://host/path` **形态相似**
        // ⇒ 若先按「第一个冒号前是 host」来判,`ftp://example.invalid/x.git` 的
        // 冒号前是 "ftp" ⇒ 会被**误当成 scp-like 放行** ⇒ 白名单形同虚设。
        //
        // ⇒ 规则:出现 "://" ⇒ 它就是 URL ⇒ **只认白名单里的 scheme**;
        //        没有 "://" ⇒ 才可能是 scp-like。
        var schemeSeparator = repo.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator > 0)
        {
            var scheme = repo[..schemeSeparator];
            foreach (var allowed in AllowedRepoUrlSchemes)
            {
                if (string.Equals(scheme, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // scheme 不在白名单里 ⇒ 拒(而不是继续往 scp-like 分支掉)。
            return false;
        }

        // scp-like:user@host:path —— 冒号后必须是路径,且冒号前不能是盘符形态。
        // "C:\path" 已被上面的 IsPathRooted 拦掉,这里只处理真正的 user@host:path。
        var atIndex = repo.IndexOf('@', StringComparison.Ordinal);
        if (atIndex > 0)
        {
            var colonIndex = repo.IndexOf(':', atIndex + 1);
            if (colonIndex > atIndex + 1)
            {
                var host = repo[(atIndex + 1)..colonIndex];
                return host.Length > 0 && !host.Contains('/') && !host.Contains('\\');
            }

            return false;
        }

        // 纯 "host:path"(无 user@)—— 也算 scp-like。
        // ⚠️ 必须排在「scheme://」判定之后 —— 否则 `ftp://x/y` 会被误当成 host:path。
        var firstColon = repo.IndexOf(':');
        if (firstColon > 0)
        {
            var host = repo[..firstColon];
            if (!host.Contains('/') && !host.Contains('\\') && host.Length > 0)
            {
                return true;
            }
        }

        // 相对本地路径:含路径分隔符且以分隔符开头(./ 或 ../)。
        if (repo.StartsWith("./", StringComparison.Ordinal)
            || repo.StartsWith(".\\", StringComparison.Ordinal)
            || repo.StartsWith("../", StringComparison.Ordinal)
            || repo.StartsWith("..\\", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// 允许的 repoUrl URL scheme —— <b>白名单</b>,不在表里的一律拒。
    /// ⚠️ 存的是<b>纯 scheme 名</b>(不带 <c>://</c>)—— 判定时拿它跟
    /// <c>repoUrl</c> 里 <c>"://"</c> 之前的那一段比较。
    /// </summary>
    private static readonly string[] AllowedRepoUrlSchemes =
    {
        "https",
        "http",
        "ssh",
    };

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
    ///
    /// <para><b>🔴 这道 env 归属校验是必要防线,绝对不要删或放宽</b>:
    /// 服务层 <c>NodeOperations.UpgradeAsync</c> / <c>RollbackAsync</c> 自己也是
    /// <c>_nodeRepo.Get(nodeId)</c> 取 <c>PackagePath</c>,<b>完全忽略 <c>envId</c></b>
    /// ⇒ 没有这道校验,AI 传 env A 就会去 git pull / git reset 掉 env B 的节点目录。</para>
    ///
    /// <para><b>Ruling 63 —— 两种「找不到」要分开说</b>:<c>scanned_nodes.id</c> 是
    /// <b>单列 PRIMARY KEY</b>(全局唯一),而 <c>Upsert</c> 走
    /// <c>ON CONFLICT(id) DO UPDATE SET env_id=…</c>
    /// ⇒ <b>同名节点装在两个环境时,库里只剩一行</b>,<c>env_id</c> = 最后写入者
    /// ⇒ 被覆盖的那一方<b>磁盘上确实装了</b>却会被判「不存在」⇒ 笼统的
    /// 「环境 X 下不存在节点 Y」是<b>误导</b>,AI 会拿同一个 envId 反复重试。
    /// ⇒ 归属不匹配时改用「登记在另一个 env」的措辞(错误码不变,仍是
    /// <c>NODE_NOT_FOUND</c>,不动映射契约)。</para>
    /// </summary>
    private ScannedNode RequireNodeInEnv(string nodeId, string envId)
    {
        var node = _nodeRepo.Get(nodeId)
            ?? throw new McpToolException(McpErrorMapper.NodeNotFound, $"节点 {nodeId} 不存在");

        if (!string.Equals(node.EnvId, envId, StringComparison.Ordinal))
        {
            // env_id 为空是 download sentinel(节点不在任何环境里)—— 也要说清楚,别显示成「登记于环境 」。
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
