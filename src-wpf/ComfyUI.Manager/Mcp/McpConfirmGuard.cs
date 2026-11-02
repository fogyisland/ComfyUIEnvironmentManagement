using System;
using System.Collections.Generic;
using System.Linq;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Mcp.Tools.Ports;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T9:L3 破坏性 tool 的<b>统一 confirm 护栏</b>。
///
/// <para><b>为什么要有这层</b>(spec §7.4):破坏性操作走「preview + 执行」两步 ——
/// AI 先调只读的 <c>xxx_preview</c> 拿到「将要发生什么」的清单 + 一个
/// <c>confirmToken</c>,念给用户,用户同意后再调 <c>xxx(targetId, confirmToken)</c>。
/// 票据由 <see cref="McpConfirmStore"/> 签发与校验。</para>
///
/// <para><b>🔴 这层存在的意义是「两边必须算出同一个目标 id」</b>:
/// preview 签发票据时算一遍 targetId,execute 消费票据时再算一遍 ——
/// 只要两处算法有任何偏差,票据就<b>永远匹配不上</b>(表现为「preview 正常,
/// execute 一直报 CONFIRM_INVALID」),而且这种偏差<b>极难排查</b>。
/// ⇒ targetId 的算法<b>只写一次</b>,就放在这里,两边都调。</para>
///
/// <para><b>🔴 绑定范围 = 「用户批准的那件事」的全部决定性参数</b>
/// (T9 review Important #1):票据绑什么,用户批准的就是什么。
/// ⇒ 节点回滚除了 (env, node) 还必须绑 <b>sha</b> —— 否则 AI 能拿「批准回滚到 X」
/// 的票去执行「回滚到 Y」,而 Y 从未被用户看过。</para>
///
/// <para><b>🔴 票据绑定的是「工具名 + 目标 id」</b> ⇒ 票据<b>不能跨工具串用</b>:
/// 用 <c>env_delete_preview</c> 的票去调 <c>node_uninstall</c> 会失败
/// (spec §7.4 陷阱 #2)。这正是我们要的:「我要删的是整个环境」这件事
/// 不能被当成「我要卸载某个节点」的授权。</para>
///
/// <para><b>注意</b>:本类是<b>静态</b>的 —— 它只做「算 targetId」与「校验票据」两件事,
/// 不持有任何状态。真正的票据状态在 <see cref="McpConfirmStore"/>(DI 里是
/// <b>singleton</b>,Ruling 87 —— 否则 preview 与 execute 会拿到两个 store,
/// 破坏性操作永远执行不了)。</para>
/// </summary>
public static class McpConfirmGuard
{
    /// <summary>
    /// 目标 id 的分量分隔符 —— ASCII Unit Separator(0x1F)。
    ///
    /// <para>⚠️ 与 <see cref="McpConfirmStore"/> 的 key 分隔符<b>同一个字符</b>是刻意的:
    /// 两者都是「把多个片段拼成一个 id」的场景,用同一个不可见控制字符最不容易撞。
    /// 但注意:<b>源码里写转义序列</b> <c>"\u001f"</c> 而不是字面控制字符 ——
    /// 字面控制字符在编辑器 / 复制粘贴 / grep 里极易丢失(本项目已吃过一次亏)。</para>
    /// </summary>
    private const char TargetSeparator = '\u001f';

    /// <summary>
    /// 环境级目标 id —— 就是 env id 本身。
    /// </summary>
    /// <param name="envId">环境 id。</param>
    /// <returns>目标 id。</returns>
    public static string EnvTargetId(string envId)
    {
        if (string.IsNullOrWhiteSpace(envId))
        {
            throw new ArgumentException("envId 不能为空", nameof(envId));
        }

        return envId.Trim();
    }

    /// <summary>
    /// 节点级目标 id —— <c>envId + 0x1F + nodeId</c>。
    ///
    /// <para><b>为什么不能只用 nodeId</b>:<c>scanned_nodes.id</c> 是<b>全局唯一</b>的
    /// (单列 PRIMARY KEY,Ruling 63),所以只用 nodeId 其实也够唯一 ——
    /// 但 envId 一起编进去能让票据的 targetId <b>自带上下文</b>,
    /// 日志/排查时一眼能看出「这张票是给哪个环境哪个节点的」,
    /// 也不会因为将来 <c>scanned_nodes</c> 改复合主键而与既有票据语义打架。</para>
    /// </summary>
    /// <param name="envId">环境 id。</param>
    /// <param name="nodeId">节点 id。</param>
    /// <returns>目标 id。</returns>
    public static string NodeTargetId(string envId, string nodeId)
    {
        if (string.IsNullOrWhiteSpace(envId))
        {
            throw new ArgumentException("envId 不能为空", nameof(envId));
        }

        if (string.IsNullOrWhiteSpace(nodeId))
        {
            throw new ArgumentException("nodeId 不能为空", nameof(nodeId));
        }

        return envId.Trim() + TargetSeparator + nodeId.Trim();
    }

    /// <summary>
    /// 节点回滚级目标 id —— <c>envId + 0x1F + nodeId + 0x1F + sha</c>。
    ///
    /// <para><b>🔴 为什么回滚必须多绑一个 sha</b>(T9 review Important #1):
    /// <c>git reset --hard <sha></c> 的决定性参数是 <b>(env, node, sha)</b>。
    /// 节点回滚的 preview 会把 <c>target_sha</c> 念给用户,用户点头批准的是
    /// 「<b>回滚到 X</b>」这件事。
    /// ⇒ 若票据只绑 (env, node),AI 就能拿**同一张票**把 sha 换成 **Y** 一样通过校验,
    /// 执行 <c>git reset --hard Y</c> —— 而 **Y 从未被用户看过**。
    /// ⇒ 这违反了整个特性的核心前提:「confirmToken 让用户批准的就是被执行的那一件事」。
    ///
    /// <para>⚠️ <b>规范化规则只做 trim,不改大小写</b> —— git 的 commit id 十六进制
    /// 大小写不敏感,但 <b>tag 名大小写敏感</b>(<c>v1.0</c> ≠ <c>V1.0</c>)⇒
    /// 统一改小写会把「回滚到 tag <c>V1.0</c>」误认成「回滚到 tag <c>v1.0</c>」。
    /// ⇒ 只 trim,大小写原样保留,两边用**同一个函数**做规范化即可保证一致。</para>
    /// </summary>
    /// <param name="envId">环境 id。</param>
    /// <param name="nodeId">节点 id。</param>
    /// <param name="sha">要回滚到的提交 id 或 tag。</param>
    /// <returns>目标 id。</returns>
    /// <exception cref="ArgumentException">三者之一为 null / 空白。</exception>
    public static string NodeRollbackTargetId(string envId, string nodeId, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha))
        {
            throw new ArgumentException("sha 不能为空", nameof(sha));
        }

        // NodeTargetId 内部已校验 envId / nodeId 并做 trim ⇒ 直接复用,保证「只写一次」。
        return NodeTargetId(envId, nodeId) + TargetSeparator + sha.Trim();
    }

    /// <summary>
    /// 批量更新目标 id —— 由 job 列表规范化后拼出。
    ///
    /// <para><b>🔴 必须是「规范化」的</b>:AI 调用 preview 与 execute 时
    /// <b>完全可能给出顺序不同但内容相同的 job 列表</b>
    /// (例如 preview 传 <c>[A, B]</c>,execute 传 <c>[B, A]</c>)。
    /// 若 targetId 直接按输入顺序拼,两张票就对不上 ⇒ execute 永远报
    /// CONFIRM_INVALID,而 AI 完全不知道为什么。
    /// ⇒ 这里<b>先排序</b>再拼 ⇒ 同内容不同顺序得到同一个 targetId。</para>
    ///
    /// <para>排序键 = <c>envId + 分隔符 + targetKind + 分隔符 + nodeId</c>
    /// 拼成<b>整串</b>后的字典序(<c>StringComparer.Ordinal</c>)——
    /// 顺序稳定且与输入顺序无关。</para>
    ///
    /// <para>⚠️ <b>排的是「拼好的整串」,不是「三元组」</b>(T9 review Minor #7):
    /// 两者在绝大多数情况下结论一致(分隔符 0x1F 比任何可见字符都小,起终止符作用),
    /// 但严格来说不是同一件事 ⇒ 实现与文档统一按「整串」表述,避免后来者
    /// 按「三元组」去理解或改写这段代码。</para>
    /// </summary>
    /// <param name="jobs">
    /// job 列表。<b>必须非空</b> —— 空列表没有「目标」可言,
    /// 会让所有空列表共用同一张票。
    /// </param>
    /// <returns>目标 id。</returns>
    /// <exception cref="ArgumentException"><paramref name="jobs"/> 为 null 或空。</exception>
    public static string BulkTargetId(IReadOnlyList<BulkUpdateJob> jobs)
    {
        if (jobs is null)
        {
            throw new ArgumentNullException(nameof(jobs));
        }

        if (jobs.Count == 0)
        {
            throw new ArgumentException("jobs 不能为空 —— 没有目标可确认", nameof(jobs));
        }

        // 规范化:排序 + 去掉 null nodeId 的歧义。
        var normalized = jobs
            .Select(job => string.Join(
                TargetSeparator,
                job.EnvId.Trim(),
                job.TargetKind.Trim(),
                job.NodeId?.Trim() ?? string.Empty))
            .OrderBy(text => text, StringComparer.Ordinal)
            .ToList();

        return string.Join(TargetSeparator, normalized);
    }

    /// <summary>
    /// 校验 confirmToken —— <b>不通过就抛异常</b>。
    /// </summary>
    /// <param name="store">票据存储(DI 里是 singleton)。</param>
    /// <param name="toolName">执行 tool 的名字(票据与工具名绑定)。</param>
    /// <param name="targetId">目标 id(算法必须与 preview 一致)。</param>
    /// <param name="confirmToken">AI 回传的票据。</param>
    /// <param name="actionLabel">人类可读的动作名(错误信息里用)。</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> 为 null。</exception>
    /// <exception cref="McpConfirmException">
    /// token 缺失 / 空白 ⇒ <see cref="McpErrorMapper.ConfirmRequired"/>;
    /// token 不匹配 / 过期 / 已消费 ⇒ <see cref="McpErrorMapper.ConfirmInvalid"/>。
    /// </exception>
    public static void RequireConfirmed(
        McpConfirmStore store,
        string toolName,
        string targetId,
        string? confirmToken,
        string actionLabel)
    {
        if (store is null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        if (string.IsNullOrWhiteSpace(confirmToken))
        {
            throw new McpConfirmException(
                McpErrorMapper.ConfirmRequired,
                $"{actionLabel}是破坏性操作,必须先调对应的 preview 工具拿到 confirmToken,"
                + "把清单念给用户确认后再执行");
        }

        if (!store.TryConsume(toolName, targetId, confirmToken))
        {
            throw new McpConfirmException(
                McpErrorMapper.ConfirmInvalid,
                $"{actionLabel}的 confirmToken 无效、已过期或已被使用 —— "
                + "请重新调 preview 工具获取新的票据");
        }
    }
}
