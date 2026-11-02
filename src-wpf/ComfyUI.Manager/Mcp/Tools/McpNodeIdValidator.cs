using System;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-02) T9 fix round 1:<b>nodeId 白名单校验器</b>(两个 tool 类共用一份)。
///
/// <para><b>为什么要有这一层</b>(T9 review Important #3):
/// T7 的 <c>NodeLifecycleTools</c> 里有一份<b>严格</b>的 nodeId 白名单
/// (长度上限 / 无路径分隔符 / 不是 <c>.</c> 或 <c>..</c> / 不以 <c>.</c> 开头 /
/// 无 Windows 保留字符 / 无控制字符);
/// 而 T9 的 <c>DestructiveTools</c> 里只有「trim + 判空」——
/// ⇒ <b>同一个参数在两个类里的合法性判定不一致</b>,留下两个问题:
///
/// <list type="number">
/// <item><description><b>preview / execute 不对称</b>:<c>node_rollback_preview</c>
/// 用宽松版(会给 <c>..</c>、<c>../x</c> 签票),<c>node_rollback</c> 用严格版
/// (直接 INVALID_ARGUMENT)⇒ <b>签了一张永远用不了的票</b>,
/// AI 拿到的是一个自相矛盾的错误(「票无效」的真实原因其实是「id 不合法」)。</item>
///
/// <item><description><b>🔴 危险路径兜底被绕过</b>:<c>nodeId</c> 最终会进
/// <c>NodeOperations.UninstallAsync</c> 的兜底分支
/// (<c>Services/NodeOperations.cs</c>):
/// <code>
/// var targetDir = !string.IsNullOrWhiteSpace(node.PackagePath)
///     ? node.PackagePath
///     : Path.Combine(env.CustomNodesPath ?? "", nodeId);
/// </code>
/// 若节点库里存在一行 <c>PackagePath</c> 为空、而 id 是 <c>..</c> 的记录,
/// 那么 <c>Path.Combine("", "..")</c> = <c>".."</c>
/// ⇒ 会去<b>递归删除工作目录的上一级</b>。
/// 正常扫描不会产生这种行(所以不是现网可利用漏洞),
/// 但 <b>L3 破坏性路径恰恰是最该保留白名单的地方</b>,
/// 而白名单偏偏在这一层被丢了。</item>
/// </list>
///
/// <para><b>为什么抽成共享类</b>:白名单规则<b>只写一次</b>,
/// 两个 tool 类都调它 ⇒ 永远不会出现「一边严一边松」的漂移。
/// 这与 <c>McpConfirmGuard</c>「targetId 算法只写一次」是同一条原则。</para>
///
/// <para><b>合法形态</b>:ComfyUI 生态的 nodeId 形如 <c>ComfyUI-Impact-Pack</c> /
/// <c>ComfyUI-AnimateDiff-Evolved</c> / <c>rgthree-comfy</c>
/// ⇒ 纯字母数字 + 连字符 ⇒ 本白名单<b>全部放行</b>。</para>
/// </summary>
public static class McpNodeIdValidator
{
    /// <summary>nodeId 的最大长度 —— 正常的仓库目录名远小于此。</summary>
    public const int MaxNodeIdLength = 64;

    /// <summary>路径分隔符 —— nodeId 必须是<b>单个目录名</b>,不能是路径。</summary>
    private static readonly char[] PathSeparators = { '\\', '/' };

    /// <summary>Windows 文件名保留字符。</summary>
    private static readonly char[] ReservedFileNameChars = { ':', '*', '?', '"', '<', '>', '|' };

    /// <summary>
    /// 校验并规范化 nodeId —— 失败时抛 <see cref="ArgumentException"/>
    /// (⇒ 由 <c>McpErrorMapper</c> 映射成 <c>INVALID_ARGUMENT</c>)。
    /// </summary>
    /// <param name="nodeId">待校验的节点 id。</param>
    /// <returns>规范化后的 nodeId(去首尾空白)。</returns>
    /// <exception cref="ArgumentException">nodeId 为 null / 空白 / 不满足白名单。</exception>
    public static string Require(string nodeId)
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

    /// <summary>
    /// 把控制字符描述成可读形式(不直接回显原字符)—— 避免把不可见字符塞进 JSON。
    /// </summary>
    /// <param name="value">含控制字符的字符串。</param>
    /// <returns>可读描述。</returns>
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
}
