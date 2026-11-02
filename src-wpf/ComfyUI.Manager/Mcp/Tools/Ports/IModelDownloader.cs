using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Mcp.Tools.Ports;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<b>模型下载端口</b>(Ruling 17 / Ruling 109)。
///
/// <para><b>为什么需要端口</b>:<see cref="Services.ModelDownloader"/> 是
/// <c>public class</c> 但 <c>DownloadAsync</c> <b>非 virtual</b>
/// ⇒ Moq / NSubstitute 都替身不了。而它<b>真下载文件</b>(几个 G,还要联网)
/// ⇒ 测试绝不能真跑。
/// ⇒ 生产类<b>一行不改</b>,在外面包一层窄接口 + 薄适配器,测试里用手写 fake。</para>
///
/// <para><b>🔴 为什么返回值不能直接用服务层的 <c>ModelDownloadResult</c></b>:
/// 它是 <b>class 不是 record</b>(<c>Services/ModelDownloader.cs:291</c>),
/// 而 <c>McpToolFactory</c> 的「服务对象守卫」判定式②按<b>命名空间前缀</b>
/// (<c>ComfyUI.Manager.Services</c>)判定 ⇒ 它会被判成服务对象。
/// 即便能过,它的 <c>[JsonPropertyName]</c> 也不受 MCP 契约控制。
/// ⇒ 本端口返回自己的扁平 record,由 tool 层再投影成对外 DTO。</para>
///
/// <para><b>异常约定</b>(Ruling 109):适配器只放行 <c>OperationCanceledException</c>
/// (取消不是错误,原样上抛);mapper 已有分支的异常(参数类)原样上抛;
/// 其余兜底成 <c>McpToolException(INTERNAL)</c> 且消息里不带堆栈、不带异常类型名。</para>
/// </summary>
public interface IModelDownloader
{
    /// <summary>
    /// 下载一个模型版本的主文件。
    /// </summary>
    /// <param name="version">要下载的版本(<c>ModelVersionEntry</c>);AI 不能直接传领域对象,tool 层先查好。</param>
    /// <param name="modelsDir">目标模型根目录(由 tool 层从 <c>Settings.DefaultModelsDirectory</c> 取,AI 不能传)。</param>
    /// <param name="kindOverride">
    /// 模型类型覆盖;null = 走 <c>version.Parent.Kind</c>。
    /// </param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>下载结果(成功 / 失败原因 / 文件路径 / 字节数)。</returns>
    /// <exception cref="System.OperationCanceledException">被取消 —— <b>原样上抛</b>,不转成错误。</exception>
    /// <exception cref="ComfyUI.Manager.Mcp.McpToolException">mapper 没有专门分支的失败。</exception>
    Task<ModelDownloadOutcome> DownloadAsync(
        ModelVersionEntry version,
        string modelsDir,
        ModelKind? kindOverride,
        CancellationToken ct);
}

/// <summary>
/// v1.0.0.x (2026-11-02) T10:模型下载的<b>扁平结果</b>(端口层的返回形状)。
///
/// <para>刻意与 <c>Services.ModelDownloader.ModelDownloadResult</c> 分开:
/// 后者是 class(会被服务对象守卫拦下)且字段标注不受 MCP 契约控制。</para>
/// </summary>
/// <param name="Success">是否下载成功。</param>
/// <param name="FailureReason">失败原因(成功时为 null)。</param>
/// <param name="FilePath">落盘文件路径(成功时非空)。</param>
/// <param name="SizeBytes">落盘字节数。</param>
public sealed record ModelDownloadOutcome(
    bool Success,
    string? FailureReason,
    string? FilePath,
    long SizeBytes);
