using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T11:把 <c>sealed</c> 的 <see cref="McpServerHost"/> 包成
/// <see cref="IMcpServerControl"/> 窄接口的实现。
///
/// <para><b>为什么需要适配器</b>:<see cref="McpServerHost"/> 是 <c>public sealed class</c>
/// 且方法非 <c>virtual</c> ⇒ 子类化 / 打桩都做不到;而 SettingsViewModel 需要在
/// 单元测试里用 fake 验证启停与回滚链路 ⇒ 必须有窄接口 + 真实实现。</para>
///
/// <para><b>🔴 为什么要「造 host 的工厂」</b>(notes §3.4.1):
/// <see cref="McpServerHost"/> 的端口是 <c>private readonly int _port</c> ⇒ <b>构造时定死</b>
/// ⇒ 改端口只能重建实例。而重建需要 <c>port + token + logger + tools + configureServices</c>,
/// 后 4 个只有 app 装配期(T12)才知道 ⇒ 本类只接收委托,不认识具体依赖。</para>
///
/// <para><b>生命周期</b>:本类实现 <see cref="IAsyncDisposable"/> —— 它持有 host,
/// 释放即等于停掉 server。但 <b>不要依赖 DI 容器在退出时才 Dispose 它</b>:
/// T12 必须在 app 退出时显式 <c>StopAsync()</c>(见 T11 报告的「T12 连带登记」)。</para>
/// </summary>
public sealed class McpServerControlAdapter : IMcpServerControl, IAsyncDisposable
{
    /// <summary>造 host 的工厂 —— 由 T12 在 <c>App.xaml.cs</c> 装配时提供。</summary>
    private readonly Func<int, McpServerHost> _hostFactory;

    /// <summary>
    /// 🔴 测试 seam:替换「造 host」的动作 —— 为 null 时走构造函数传入的
    /// <see cref="_hostFactory"/> 造**真的** <see cref="McpServerHost"/>(生产路径)。
    ///
    /// <para><b>为什么需要这个缝</b>:<see cref="McpServerHost"/> 是 <c>public sealed class</c>
    /// 且 <c>StartAsync</c> / <c>IsRunning</c> 非 virtual ⇒ 单测**打桩不了** ⇒
    /// 「恢复旧端口时的 bind 重试」(M-6)这条路径在单测里永远走不到
    /// ⇒ 只能靠 <see cref="IMcpServerHostHandle"/> 这个窄句柄把 host 抽象掉。</para>
    ///
    /// <para>⚠️ 生产代码**不设置**本属性 ⇒ 行为与没有这个缝时逐字一致。</para>
    /// </summary>
    internal Func<int, IMcpServerHostHandle>? HostFactoryOverride { get; set; }

    /// <summary>当前期望端口的读取器 —— 生产环境读共享的 <c>Settings.McpPort</c>。</summary>
    private readonly Func<int> _portProvider;

    /// <summary>可选日志出口(装配期提供);为 null 时不写日志。</summary>
    private readonly ILoggerSink? _logger;

    /// <summary>串行化 start / stop / restart —— 避免并发操作撞端口。</summary>
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private IMcpServerHostHandle? _host;
    private int _currentPort;
    private bool _isDisposed;

    /// <summary>
    /// 构造适配器。
    /// </summary>
    /// <param name="hostFactory">
    /// 造 host 的工厂:<c>port =&gt; new McpServerHost(port, token, logger, tools, configureServices)</c>。
    /// ⚠️ 工厂内部读 token 时必须是<b>调用那一刻</b>的值(生产环境读共享 Settings 实例),
    /// 否则「首次启用时生成的 token」不会被用上。
    /// </param>
    /// <param name="portProvider">当前期望端口的读取器(生产环境读共享 <c>Settings.McpPort</c>)。</param>
    /// <param name="logger">可选日志出口;为 null 时不写日志。</param>
    public McpServerControlAdapter(
        Func<int, McpServerHost> hostFactory,
        Func<int> portProvider,
        ILoggerSink? logger = null)
    {
        _hostFactory = hostFactory ?? throw new ArgumentNullException(nameof(hostFactory));
        _portProvider = portProvider ?? throw new ArgumentNullException(nameof(portProvider));
        _logger = logger;
        // 🔴 I-3 / M-1:_currentPort 必须在构造期就有值(兜底 0)——
        //    否则「还没 StartAsync 就直接 RestartAsync」时 oldPort=0,
        //    恢复旧端口会变成「恢复旧端口 0 失败:端口必须在 1024-65535」,
        //    用户完全看不懂、排查方向被带偏。
        _currentPort = TryGetCurrentPort();
    }

    /// <summary>
    /// 读当前期望端口(读不到就兜底 0)。
    /// <para>🔴 读端口本身可能抛(装配期的 provider 还没准备好)⇒ 不能让构造函数炸掉。</para>
    /// </summary>
    private int TryGetCurrentPort()
    {
        try
        {
            return _portProvider();
        }
        catch (Exception ex)
        {
            _logger?.Warn($"MCP 读取当前端口失败(兜底 0):{ex.Message}");
            return 0;
        }
    }

    /// <inheritdoc />
    public bool IsRunning => _host?.IsRunning ?? false;

    /// <inheritdoc />
    public string BaseUrl => _host?.BaseUrl ?? "";

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            var port = _portProvider();
            if (_host is not null && _currentPort == port)
            {
                // 同一端口的 host 已在 → 只补一次启动(幂等)。
                if (!_host.IsRunning) await _host.StartAsync(ct);
                return;
            }
            await DisposeHostAsync();
            var host = CreateHost(port);
            _host = host;
            _currentPort = port;
            try
            {
                await StartHostWithRetryAsync(host, ct);
            }
            catch
            {
                // 启动失败 ⇒ 释放半成品 host(端口 / 句柄必须归还),再上抛。
                await DisposeHostAsync();
                throw;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (_isDisposed) return;
            await DisposeHostAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task RestartAsync(int port, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            var oldPort = _currentPort;
            // 🔴 I-3:「之前到底有没有 host 在跑」—— 没有 host 时恢复旧端口毫无意义
            //    (会把 oldPort=0 / 未监听的端口当成「要恢复」,报出无法理解的错误)。
            var hadHost = _host is not null;
            // ⚠️ 端口是构造时定死的 ⇒ 必须先彻底释放旧 host,再起新端口的。
            await DisposeHostAsync();
            try
            {
                var newHost = CreateHost(port);
                _host = newHost;
                _currentPort = port;
                await StartHostWithRetryAsync(newHost, ct);
            }
            catch (Exception ex)
            {
                await DisposeHostAsync();   // _host=null,_currentPort=0
                // 失败 ⇒ 尽力把旧端口恢复回去(调用方还会把设置回滚到旧端口,
                // 两边保持一致,用户仍能用旧端口连上)。
                // 🔴 只有「之前确实有 host 在跑」且「旧端口是合法端口」才尝试恢复。
                if (hadHost && oldPort >= McpPortRange.Min)
                {
                    try
                    {
                        var restored = CreateHost(oldPort);
                        // 🔴 M-6:恢复旧端口**同样要走 bind 重试** ——
                        //    旧端口刚被释放(换端口时 dispose 掉了),最可能还处于 TIME_WAIT
                        //    ⇒ 第一次 bind 极可能撞「地址已在使用」(SocketException)。
                        //    这条路径本来是可恢复的(重建成功即可),不该因为一次偶发的
                        //    bind 失败就判定「服务已停」⇒ 走进 restoreEx 分支把开关关掉。
                        //    ⚠️ 重试期间 _host 仍然是 null(赋值在下面)⇒ 失败时 IsRunning=false
                        //    与事实一致(与修复前的语义一致)。
                        await StartHostWithRetryAsync(restored, ct);
                        _host = restored;
                        _currentPort = oldPort;
                    }
                    catch (Exception restoreEx)
                    {
                        _logger?.Warn(
                            $"MCP 切换端口失败且恢复旧端口({oldPort})也失败:{restoreEx.Message}");
                        // 🔴 I-3:恢复也失败 ⇒ 进程里一个 host 都不剩 ⇒
                        //    _host 保持 null、_currentPort 归 0,让 IsRunning 与事实一致
                        //    (调用方据此把开关也回滚掉)。
                        _host = null;
                        _currentPort = 0;
                        throw new InvalidOperationException(
                            $"MCP 切换端口 {port} 失败:{ex.Message};恢复旧端口 {oldPort} 失败:{restoreEx.Message}",
                            ex);
                    }
                }
                throw;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// 启动 host,端口刚被释放时可能还没完全松开 ⇒ 遇到<b>端口占用类</b>异常做有限次重试。
    ///
    /// <para>🔴 <b>只抓 <see cref="SocketException"/>(以及少见的 <see cref="IOException"/>)</b>:
    /// Kestrel bind 冲突抛的是 <c>System.Net.Sockets.SocketException</c>
    /// (继承链 SocketException → Win32Exception → ExternalException → SystemException),
    /// <b>它不是 <see cref="IOException"/> 的子类</b> ⇒ 只 catch IOException 会让重试形同虚设。
    /// 本仓既有惯例也一致(<c>McpServerHostTests</c> 等测试 catch 的都是 SocketException)。</para>
    ///
    /// <para>⚠️ <b>绝不放宽成裸 catch(Exception)</b> —— 那会把「token 为空」「tools 没装配」
    /// 这类真错误也重试 3 次,掩盖真正的失败原因。</para>
    /// </summary>
    private async Task StartHostWithRetryAsync(IMcpServerHostHandle host, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await host.StartAsync(ct);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientBindFailure(ex))
            {
                await Task.Delay(200, ct);
            }
        }
    }

    /// <summary>
    /// 判断异常是否属于「端口刚释放、还没完全松开」这类<b>可重试</b>的绑定失败。
    /// 只认 <see cref="SocketException"/>(Kestrel bind 冲突)与 <see cref="IOException"/>
    /// (部分 Windows 路径下的端口占用也走 IO 异常)—— 其余一律视为真错误,直接上抛。
    /// </summary>
    private static bool IsTransientBindFailure(Exception ex) =>
        ex is SocketException || ex is IOException;

    /// <summary>释放当前 host(停 server + 归还端口),并把引用清空。</summary>
    private async Task DisposeHostAsync()
    {
        var host = _host;
        _host = null;
        // 🔴 I-3:_host 没了 ⇒ 端口上也没有服务了 ⇒ _currentPort 必须一起归 0,
        //    否则 IsRunning=false 而 _currentPort 还指着新端口 ⇒ 状态自相矛盾。
        _currentPort = 0;
        if (host is null) return;
        try
        {
            await host.DisposeAsync();
        }
        catch (Exception ex)
        {
            // 释放失败只记日志 —— 不能掩盖调用方真正要处理的那个异常。
            _logger?.Warn($"MCP server 释放资源失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 造一个 host 句柄 —— 测试 seam(<see cref="HostFactoryOverride"/>)优先,
    /// 否则走构造函数注入的工厂造真的 <see cref="McpServerHost"/>。
    /// </summary>
    private IMcpServerHostHandle CreateHost(int port) =>
        HostFactoryOverride?.Invoke(port) ?? new RealMcpServerHostHandle(_hostFactory(port));

    private void ThrowIfDisposed()
    {
        if (_isDisposed)
            throw new ObjectDisposedException(nameof(McpServerControlAdapter));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_isDisposed) return;
            await DisposeHostAsync();
            _isDisposed = true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }
}

/// <summary>
/// 🔴 测试 seam:适配器真正依赖的 host 的<b>窄句柄</b>。
///
/// <para><b>为什么需要</b>:<see cref="McpServerHost"/> 是 <c>public sealed class</c>
/// 且 <c>StartAsync</c> / <c>IsRunning</c> / <c>BaseUrl</c> 非 virtual ⇒ 单测**打桩不了**。
/// 而「换端口失败后恢复旧端口」这条路径(M-6 的 bind 重试)必须能被单测覆盖
/// ⇒ 把 host 抽象成这四个成员,生产路径由 <see cref="RealMcpServerHostHandle"/>
/// 包住真的 <see cref="McpServerHost"/>(行为与抽象前逐字一致)。</para>
///
/// <para>⚠️ 本接口是 <c>internal</c> —— 只有单测程序集可见(InternalsVisibleTo),
/// 生产装配(T12)不需要、也不应该引用它。</para>
/// </summary>
internal interface IMcpServerHostHandle
{
    /// <summary>server 是否正在监听(与 <see cref="McpServerHost.IsRunning"/> 同义)。</summary>
    bool IsRunning { get; }

    /// <summary>基址(与 <see cref="McpServerHost.BaseUrl"/> 同义)。</summary>
    string BaseUrl { get; }

    /// <summary>启动 server(与 <see cref="McpServerHost.StartAsync"/> 同义)。</summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>释放 server(与 <see cref="McpServerHost.DisposeAsync"/> 同义)。</summary>
    ValueTask DisposeAsync();
}

/// <summary>
/// 把真的 <see cref="McpServerHost"/> 包成 <see cref="IMcpServerHostHandle"/>
/// —— 生产路径用它(逐字转发,不含任何额外逻辑)。
/// </summary>
internal sealed class RealMcpServerHostHandle : IMcpServerHostHandle
{
    private readonly McpServerHost _host;

    /// <summary>包装一个真的 host。</summary>
    public RealMcpServerHostHandle(McpServerHost host) => _host = host;

    /// <inheritdoc />
    public bool IsRunning => _host.IsRunning;

    /// <inheritdoc />
    public string BaseUrl => _host.BaseUrl;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken ct = default) => _host.StartAsync(ct);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _host.DisposeAsync();
}
