using System;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp.Tools.Adapters;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<see cref="DownloadsQueueService"/> ⇒ <see cref="IDownloadsEnqueuer"/>
/// 的<b>薄适配器</b>(Ruling 17 / Ruling 27 / Ruling 109)。
///
/// <para><b>生产类一行不改</b> —— <c>DownloadsQueueService</c> 是 <c>public sealed class</c>
/// 且 <c>Enqueue</c> 非 <c>virtual</c> ⇒ 替身不了,只能在外面包一层。</para>
///
/// <para><b>🔴 Ruling 27 —— 本类绝不能实现 <see cref="System.IDisposable"/></b>:
/// <c>DownloadsQueueService.Dispose()</c> 会 <c>_shutdownCts.Cancel()</c>
/// ⇒ <b>取消所有进行中的下载</b>。若 MCP 的 DI 容器持有本适配器并在销毁时 Dispose 它
/// ⇒ 用户的下载被无声掐掉。
/// ⇒ 适配器只做转调,<b>不持有也不暴露</b>任何生命周期语义;
/// 并且 <c>DownloadsQueueService</c> 本身必须由 T12 注册成<b>app 的同一实例</b>
/// (<c>services.AddSingleton(sp =&gt; appDownloadsQueueService)</c>),
/// 绝不能让 DI 容器自己 new 一个。</para>
///
/// <para><b>异常处理约定</b>(Ruling 109):参数类异常原样上抛(mapper 已有分支);
/// 其余兜底成 <c>McpToolException(INTERNAL)</c>,消息带业务上下文但不带堆栈与类型名。</para>
/// </summary>
public sealed class DownloadsEnqueuerAdapter : IDownloadsEnqueuer
{
    private readonly DownloadsQueueService _queue;

    /// <summary>构造适配器。</summary>
    /// <param name="queue">应用的下载队列服务(T12 用<b>同一个实例</b>注入)。</param>
    public DownloadsEnqueuerAdapter(DownloadsQueueService queue)
        => _queue = queue ?? throw new ArgumentNullException(nameof(queue));

    /// <inheritdoc />
    public DownloadsEnqueueOutcome Enqueue(
        ModelEntry model,
        ModelVersionEntry version,
        ModelKind kind,
        string targetPath)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(version);

        try
        {
            var item = _queue.Enqueue(model, version, kind, targetPath);

            return new DownloadsEnqueueOutcome(
                item.Id.ToString(),
                item.Title ?? string.Empty,
                item.Source.ToString(),
                item.SourceId ?? string.Empty,
                item.VersionName ?? string.Empty,
                kind.ToString(),
                item.Status.ToString(),
                item.TargetPath ?? string.Empty,
                item.TotalBytes);
        }
        catch (OperationCanceledException)
        {
            // 取消不是错误 —— 原样上抛。
            throw;
        }
        catch (McpToolException)
        {
            // 自带错误码 —— 原样上抛。
            throw;
        }
        catch (ArgumentException)
        {
            // mapper 已有分支(INVALID_ARGUMENT)—— 原样上抛。
            throw;
        }
        catch (Exception ex)
        {
            throw new McpToolException(
                McpErrorMapper.Internal,
                $"下载入队失败(版本 {version.Id}):{SafeReason(ex)}");
        }
    }

    /// <summary>
    /// 取一条可以安全交给 AI 的失败原因 —— 不含堆栈、不含异常类型全名。
    /// </summary>
    private static string SafeReason(Exception ex)
    {
        var message = ex.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            return "(原因未提供详细信息)";
        }

        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            var typeFullName = current.GetType().FullName;
            if (!string.IsNullOrEmpty(typeFullName)
                && message.Contains(typeFullName, StringComparison.Ordinal))
            {
                return "(原因未提供详细信息)";
            }
        }

        return message;
    }
}
