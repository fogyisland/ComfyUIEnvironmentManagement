using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Mcp.Tools.Ports;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<b>下载入队端口</b>(Ruling 17 / Ruling 27 / Ruling 109)。
///
/// <para><b>为什么需要端口</b>:<see cref="Services.DownloadsQueueService"/> 是
/// <c>public sealed class</c> 且 <c>Enqueue</c> 非 <c>virtual</c> ⇒ 替身不了。
/// 而它持有<b>进行中的下载</b>(含 CTS / 信号量 / 后台 worker)
/// ⇒ 测试绝不能真构造。</para>
///
/// <para><b>🔴 Ruling 27 —— 这个端口<b>不得</b>实现 <see cref="System.IDisposable"/></b>:
/// <c>DownloadsQueueService.Dispose()</c> 会 cancel <b>所有</b>进行中的下载
/// ⇒ 适配器一旦实现 <c>IDisposable</c>,DI 容器销毁时会把用户的下载全部掐掉。
/// ⇒ 适配器<b>只做转调</b>,不持有生命周期语义。</para>
///
/// <para><b>异常约定</b>(Ruling 109):mapper 已有分支的异常(参数类)原样上抛;
/// 其余兜底成 <c>McpToolException(INTERNAL)</c>,消息里带业务上下文但不带堆栈与异常类型名。</para>
/// </summary>
public interface IDownloadsEnqueuer
{
    /// <summary>
    /// 把一个模型版本加进下载队列。
    /// </summary>
    /// <param name="model">模型条目(领域对象,由 tool 层从市场搜索结果里查出)。</param>
    /// <param name="version">要下载的版本(领域对象)。</param>
    /// <param name="kind">模型类型(决定目标子目录)。</param>
    /// <param name="targetPath">
    /// 目标文件绝对/相对路径 —— <b>由 tool 层按 UI 同款算法算好</b>(Ruling 104),
    /// AI 不能传(否则等于让它往任意位置写文件)。
    /// </param>
    /// <returns>入队结果(队列条目 id / 标题 / 目标路径 / 状态等)。</returns>
    /// <exception cref="ComfyUI.Manager.Mcp.McpToolException">mapper 没有专门分支的失败。</exception>
    DownloadsEnqueueOutcome Enqueue(
        ModelEntry model,
        ModelVersionEntry version,
        ModelKind kind,
        string targetPath);
}

/// <summary>
/// v1.0.0.x (2026-11-02) T10:入队结果的<b>扁平形状</b>(端口层返回)。
///
/// <para>刻意不返回 <c>Models.DownloadItem</c> —— 它是 <c>INotifyPropertyChanged</c>
/// 的 UI 实体,带 WPF 命令与集合语义,序列化出去对 AI 无用且会带出 UI 细节。</para>
/// </summary>
/// <param name="ItemId">队列条目 id(Guid 的字符串形式)。</param>
/// <param name="Title">模型标题。</param>
/// <param name="Source">来源(CivitAi / HuggingFace / ModelScope)。</param>
/// <param name="SourceId">来源内的模型 id。</param>
/// <param name="VersionName">版本显示名。</param>
/// <param name="Kind">模型类型。</param>
/// <param name="Status">入队后的状态(通常是 queued)。</param>
/// <param name="TargetPath">目标文件路径。</param>
/// <param name="TotalBytes">已知体积(来源没给时为 0)。</param>
public sealed record DownloadsEnqueueOutcome(
    string ItemId,
    string Title,
    string Source,
    string SourceId,
    string VersionName,
    string Kind,
    string Status,
    string TargetPath,
    long TotalBytes);
