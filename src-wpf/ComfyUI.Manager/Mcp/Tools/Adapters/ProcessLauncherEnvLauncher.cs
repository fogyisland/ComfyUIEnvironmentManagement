using System;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp.Tools.Ports;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Mcp.Tools.Adapters;

/// <summary>
/// v1.0.0.x (2026-11-01) T6:<see cref="ProcessLauncher"/> ⇒ <see cref="IEnvLauncher"/>
/// 的<b>薄适配器</b>(Ruling 17 + Ruling 27)。
///
/// <para><b>🔴 本类绝对不能实现 <see cref="IDisposable"/>,也不能继承它</b>:
/// <c>ProcessLauncher.Dispose()</c> 会 kill 掉所有正在运行的 env 进程树
/// (<c>Infrastructure/ProcessLauncher.cs</c> 的 <c>TryKillProcessTree</c>)。
/// DI 容器在关闭时会 Dispose 它注册过的 <see cref="IDisposable"/> 服务 ——
/// 一旦 <c>ProcessLauncher</c> 进容器,用户正在跑的 ComfyUI 会在容器关闭时被莫名杀掉。
/// 所以:<c>ProcessLauncher</c> 只作为本适配器的<b>私有字段</b>存在,
/// <b>永远不会被容器 Dispose</b>;进程的收尾仍由应用自身的生命周期负责。</para>
///
/// <para><b>错误分流</b>:<see cref="ServiceLaunchException"/> 在
/// <c>ProcessLauncher</c> 里有 4 个抛出点,只有 1 个是端口被占用 ——
/// <see cref="McpErrorMapper"/> 已经按「被占用」标记做过四义分流
/// (端口冲突 ⇒ PORT_IN_USE,其余 ⇒ SERVICE_LAUNCH_FAILED),本适配器<b>原样放行</b>,
/// 不重复实现那套字符串标记判断(两处判断迟早会漂移)。</para>
/// </summary>
public sealed class ProcessLauncherEnvLauncher : IEnvLauncher
{
    private readonly ProcessLauncher _launcher;

    /// <summary>构造适配器。</summary>
    /// <param name="launcher">真实的进程启动器(T12 用<b>同一个实例</b>注入,不注册进 DI)。</param>
    public ProcessLauncherEnvLauncher(ProcessLauncher launcher)
        => _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));

    /// <inheritdoc />
    public async Task StartAsync(Environment env, CancellationToken ct)
    {
        try
        {
            await _launcher.StartEnvAsync(env, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消不是错误 —— 不能被吞掉(Ruling:取消必须向上抛)。
            throw;
        }
        catch (ServiceLaunchException)
        {
            // 交给 McpErrorMapper 分流:含「被占用」⇒ PORT_IN_USE,否则 SERVICE_LAUNCH_FAILED。
            throw;
        }
        catch (ArgumentException)
        {
            // env 缺关键字段(VenvPath / Port 等)⇒ McpErrorMapper 分流 INVALID_ARGUMENT。
            throw;
        }
        catch (Exception ex)
        {
            // 其余启动失败(已运行 / main.py 找不到 / 启动超时 …)统一归 SERVICE_LAUNCH_FAILED。
            throw new McpToolException(
                McpErrorMapper.ServiceLaunchFailed,
                string.IsNullOrWhiteSpace(ex.Message) ? "启动环境失败" : ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(Environment env, int timeoutSeconds, CancellationToken ct)
    {
        try
        {
            await _launcher.StopEnvAsync(env, timeoutSeconds, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new McpToolException(
                McpErrorMapper.ServiceLaunchFailed,
                string.IsNullOrWhiteSpace(ex.Message) ? "停止环境失败" : ex.Message);
        }
    }

    /// <inheritdoc />
    public string LogFilePath(string envName, string envId)
        => _launcher.LogFilePath(envName, envId);
}
