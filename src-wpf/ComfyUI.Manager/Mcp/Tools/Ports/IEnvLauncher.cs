using System.Threading;
using System.Threading.Tasks;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Mcp.Tools.Ports;

/// <summary>
/// v1.0.0.x (2026-11-01) T6:<b>env 启停端口</b>(Ruling 17)。
///
/// <para><b>为什么需要端口</b>:<c>ProcessLauncher</c> 是 <c>public sealed class</c>
/// 且方法非 <c>virtual</c> ⇒ 替身不了,只能在外面包一层窄接口 + 薄适配器。</para>
///
/// <para><b>🔴 本接口绝不继承 <see cref="IDisposable"/>(Ruling 27)</b>:
/// <c>ProcessLauncher.Dispose()</c> 会 <b>kill 掉所有正在运行的 env 进程树</b>
/// (<c>Infrastructure/ProcessLauncher.cs</c> 的 <c>TryKillProcessTree</c>)——
/// 适配器一旦实现 <c>IDisposable</c>,DI 容器在关闭时就会 Dispose 它,
/// 于是用户正在跑的 ComfyUI 被莫名杀掉。适配器因此只持有 <c>ProcessLauncher</c>
/// 作为私有字段,<b>永不交给容器 Dispose</b>。</para>
///
/// <para><b>日志路径为什么也走端口</b>:<c>ProcessLauncher.LogFilePath()</c> 是
/// <b>纯路径计算</b>(不碰进程),但它内部才知道日志根目录(按 Settings.LogDirectory
/// 实时解析,见 <c>ProcessLauncher.ResolveLogsDir()</c>)——
/// 所以由适配器转发给 tool,tool 不直接依赖 <c>ProcessLauncher</c>。</para>
/// </summary>
public interface IEnvLauncher
{
    /// <summary>
    /// 启动环境(拉起 python 进程并等待端口就绪)。
    /// </summary>
    /// <param name="env">目标环境。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="ComfyUI.Manager.Mcp.McpToolException">启动失败(端口被占用 ⇒ PORT_IN_USE,其它 ⇒ SERVICE_LAUNCH_FAILED)。</exception>
    Task StartAsync(Environment env, CancellationToken ct);

    /// <summary>
    /// 停止环境(先优雅退出,超时则 kill 进程树)。
    /// </summary>
    /// <param name="env">目标环境。</param>
    /// <param name="timeoutSeconds">优雅退出等待秒数。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="ComfyUI.Manager.Mcp.McpToolException">停止失败。</exception>
    Task StopAsync(Environment env, int timeoutSeconds, CancellationToken ct);

    /// <summary>
    /// 计算该环境的操作日志文件路径(<b>纯路径计算,不碰进程</b>)。
    /// </summary>
    /// <param name="envName">环境名(日志文件名的一部分)。</param>
    /// <param name="envId">环境 id(保留参数,兼容 <c>ProcessLauncher</c> 原签名)。</param>
    /// <returns>日志文件绝对路径。</returns>
    string LogFilePath(string envName, string envId);
}
