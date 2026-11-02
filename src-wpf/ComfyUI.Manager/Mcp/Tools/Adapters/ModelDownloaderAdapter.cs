using System;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp.Tools.Adapters;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<see cref="ModelDownloader"/> ⇒ <see cref="IModelDownloader"/>
/// 的<b>薄适配器</b>(Ruling 17 / Ruling 109)。
///
/// <para><b>生产类一行不改</b> —— <c>ModelDownloader.DownloadAsync</c> 非 <c>virtual</c>,
/// 替身不了,所以在外面包一层;本类只做两件事:
/// ① <b>转调</b>(progress / log 一律传 null —— MCP 没有进度条面板);
/// ② 把服务层的 <c>ModelDownloadResult</c>(class!)投影成端口层的
/// <see cref="ModelDownloadOutcome"/>(record)。</para>
///
/// <para><b>🔴 异常处理约定(Ruling 109)</b>:
/// <list type="number">
/// <item><description><c>OperationCanceledException</c> —— <b>原样 rethrow</b>。
/// 取消不是错误;转成 <c>INTERNAL</c> 会让 SDK 把「用户主动取消」误报成「tool 失败」。</description></item>
/// <item><description><c>McpToolException</c> —— 原样 rethrow(它自带错误码)。</description></item>
/// <item><description><c>ArgumentException</c> 族 —— 原样 rethrow。
/// <c>McpErrorMapper</c> 已有分支把它映射成 <c>INVALID_ARGUMENT</c> + <c>detail.parameter</c>
/// ⇒ 抢先 catch 会让那条分支变成死代码(与 T6 fix round 1 / I2 同款教训)。</description></item>
/// <item><description>其余异常 —— 兜底成 <c>McpToolException(INTERNAL)</c>,
/// 消息里带<b>业务上下文</b>(哪个模型版本),但<b>不带堆栈、不带异常类型名</b>。</description></item>
/// </list></para>
///
/// <para><b>⚠️ 本类不得实现 <see cref="System.IDisposable"/></b> ——
/// 端口与适配器都不得有生命周期语义(见 <see cref="IDownloadsEnqueuer"/> 的说明)。</para>
/// </summary>
public sealed class ModelDownloaderAdapter : IModelDownloader
{
    private readonly ModelDownloader _downloader;

    /// <summary>构造适配器。</summary>
    /// <param name="downloader">真实的模型下载服务(T12 用<b>同一个实例</b>注入)。</param>
    public ModelDownloaderAdapter(ModelDownloader downloader)
        => _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));

    /// <inheritdoc />
    public async Task<ModelDownloadOutcome> DownloadAsync(
        ModelVersionEntry version,
        string modelsDir,
        ModelKind? kindOverride,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);

        try
        {
            var result = await _downloader.DownloadAsync(
                    version,
                    modelsDir,
                    log: null,
                    progress: null,
                    kindOverride: kindOverride,
                    ct: ct)
                .ConfigureAwait(false);

            return new ModelDownloadOutcome(
                result.Success,
                result.FailureReason,
                result.FilePath,
                result.SizeBytes);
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
            // mapper 已有分支(INVALID_ARGUMENT)—— 原样上抛,不要抢先转成 INTERNAL。
            throw;
        }
        catch (Exception ex)
        {
            throw new McpToolException(
                McpErrorMapper.Internal,
                $"模型下载失败(版本 {version.Id}):{SafeReason(ex)}");
        }
    }

    /// <summary>
    /// 取一条可以安全交给 AI 的失败原因 —— 不含堆栈、不含异常类型全名。
    ///
    /// <para><b>为什么要自己过滤</b>:<c>McpErrorMapper.SafeMessage</c> 只认<b>当前</b>
    /// 异常的类型全名;而这里已经把原异常包进了 <c>McpToolException</c>
    /// ⇒ mapper 看不到内层异常的类型名 ⇒ 内层的「框架默认文案」会被原样带出去
    /// (形如 "Exception of type 'XxxException' was thrown.")。
    /// ⇒ 在这里就把内层异常的类型全名剔掉。</para>
    /// </summary>
    private static string SafeReason(Exception ex)
    {
        var message = ex.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            return "(原因未提供详细信息)";
        }

        if (ContainsTypeName(message, ex))
        {
            return "(原因未提供详细信息)";
        }

        return message;
    }

    /// <summary>消息里是否出现了异常(或其内部异常)的类型全名。</summary>
    private static bool ContainsTypeName(string message, Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            var typeFullName = current.GetType().FullName;
            if (!string.IsNullOrEmpty(typeFullName)
                && message.Contains(typeFullName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
