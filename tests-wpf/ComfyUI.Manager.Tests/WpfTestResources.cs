using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace ComfyUI.Manager.Tests;

/// <summary>
/// v0.6.9.3 final-review fix:统一的 WPF Application + 资源字典初始化 helper。
///
/// 三个 load test 文件(SettingsViewLoadTests / GearIconButtonLoadTests /
/// ThemeToggleButtonTests)在 v0.6.9.3 final review 前各自维护私有 <c>_resourcesLoaded</c>
/// + lock + new Application() 逻辑;xunit2 并行跑多个 STA 测试 class 时两个 helper
/// thread 同时进 <c>Application.Current is null</c> 分支、两次 <c>new Application()</c>,
/// 第二个抛 <c>InvalidOperationException: 不能在同一 AppDomain 中创建多个
/// System.Windows.Application 实例</c>。测试结果:23 PASS / 3 FAIL(分支专项),
/// 全套 761 PASS / 5 FAIL / 1 SKIP 多出 3 个新 FAIL。
///
/// <see cref="StaFact"/> 也有同款初始化逻辑(走 Interlocked 单例 + 加载 Palette.Light),
/// 但三个 load test 没用 StaFact → 各写一套 → race。
///
/// 修法:抽出本 helper,所有 load test 走同一入口;StaFact 内部也委托给本 helper
/// (保留 Light palette 默认值,跟 v0.6.9.3 之前行为完全一致)。
///
/// 用法:
/// <code>
/// WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Dark);
/// </code>
///
/// 注意:必须由 **STA thread** 发起调用(<see cref="StaFact.RunOnSTA"/> 或测试自己
/// spin 的 STA 线程)—— 这不是为了加载资源(资源在专用泵线程上加载),
/// 而是因为**消费**这些资源的 WPF 控件只能在 STA 线程上构造。
/// </summary>
public static class WpfTestResources
{
    public enum PaletteVariant
    {
        Light,
        Dark,
    }

    private const string ThemeUri = "/ComfyUI.Manager;component/Resources/Theme.xaml";
    private const string LightPaletteUri = "/ComfyUI.Manager;component/Themes/Palette.Light.xaml";
    private const string DarkPaletteUri = "/ComfyUI.Manager;component/Themes/Palette.Dark.xaml";

    // 三段独立 flag — 互不阻塞,Light/Dark 可同时加载(测试套件混合跑)。
    // 只在「泵线程」上读写(每次访问都包在 Dispatcher.Invoke 里)⇒ 无需原子操作。
    private static bool _themeReady;
    private static bool _lightReady;
    private static bool _darkReady;

    private static readonly object _gate = new();
    private static readonly ManualResetEventSlim _appReadyEvent = new(false);

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-05):等待 <see cref="Application"/> 初始化的上限。
    ///
    /// <para>为什么需要上限:无界等待一旦碰上「泵线程没起来也没抛异常」就永久挂住
    /// ⇒ 整个测试宿主卡死,只能靠外部 timeout 收尸。30s 是「已经彻底不对劲」的量级
    /// (<c>new Application()</c> 正常是毫秒级),不会误伤慢机器。</para>
    /// </summary>
    private static readonly TimeSpan ApplicationInitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-05):一次 <see cref="Dispatcher.Invoke{TResult}(Func{TResult})"/> 的上限。
    ///
    /// <para>泵线程活着时 Invoke 是**微秒级**的;30s 说明泵线程已经死了或卡住
    /// ⇒ 抛异常让用例失败,而不是让整个套件挂住。</para>
    /// </summary>
    private static readonly TimeSpan DispatcherInvokeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-05):承载 <see cref="Application"/> 的**专用 STA 泵线程**。
    /// </summary>
    private static Thread? _pumpThread;

    /// <summary>
    /// 确保 <see cref="Application.Current"/> 存在且 Theme.xaml + 指定 palette
    /// 已合并进 <see cref="Application.Resources"/>。<see cref="StaFact.RunOnSTA"/>
    /// 走 default(<see cref="PaletteVariant.Light"/>) 保持 v0.6.9.3 之前行为。
    /// </summary>
    public static void EnsureLoaded(PaletteVariant variant = PaletteVariant.Light)
    {
        EnsureApplication();

        // 🔴 资源只在**泵线程**上改。调用方(任意 STA 测试线程)通过 Dispatcher
        // 把工作投递过去 —— 这样既满足 WPF 的线程亲和,又不会出现
        // 「A 线程加载、B 线程以为没加载又加载一次」。
        RunOnDispatcher(() =>
        {
            EnsureTheme();
            EnsurePalette(variant);
        });
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-05):确保 <see cref="Application"/> 存在,**并且它所在的
    /// STA 线程有活着的消息泵**。
    ///
    /// <para><b>为什么必须有活的泵</b>(这是本次修复的核心):
    /// WPF 的 <see cref="Dispatcher.Invoke(Action)"/> 在**目标线程已经没有消息泵**
    /// 时 <b>永久阻塞</b>(不是抛异常,是不返回)。原实现把 <c>new Application()</c>
    /// 放在 <see cref="StaFact.RunOnSTA"/> 创建的**短命 STA 线程**上 ——
    /// 该线程跑完测试就 <c>Join</c> 结束。</para>
    ///
    /// <para>⇒ 后果:<b>任何一个后来在别的线程上调用
    /// <c>Application.Current.Dispatcher.Invoke(...)</c> 的代码都会永久挂住</b>。
    /// 本项目里就有:<c>DownloadsQueueService</c> 的 <c>MoveTo</c> / <c>Enqueue</c>
    /// 用 <c>Application.Current?.Dispatcher</c> 判断是否跨线程,跨线程就
    /// <c>d.Invoke(...)</c> ⇒ 一旦有 WPF 测试跑过(Application 已建在死线程上),
    /// 后续**所有**下载队列测试都会挂死。</para>
    ///
    /// <para>实测(探针 <c>D:\temp\dispprobe</c>):Application 建在一个「做完就退出」的
    /// STA 线程上之后,<c>HasShutdownStarted=false</c>、<c>CheckAccess()=false</c>,
    /// 而另一线程 <c>Invoke</c> <b>5 秒内不返回</b> ⇒ 确认永久阻塞。
    /// 换成「专用 STA 线程 + <see cref="Dispatcher.Run"/>」之后,
    /// 同一 <c>Invoke</c> <b>0~3ms 返回</b>(探针 <c>D:\temp\dispprobe2</c>)。</para>
    ///
    /// <para><b>修法</b>:起一个**专用 STA 线程**,在它上面 <c>new Application()</c>
    /// 然后 <see cref="Dispatcher.Run"/> 常驻(设为 background ⇒ 不会阻止进程退出)。
    /// 之后所有 <c>Resources</c> 的改动都通过 <c>Dispatcher.Invoke</c> 投递到这个线程。</para>
    /// </summary>
    private static void EnsureApplication()
    {
        // 快路径:泵线程已经在跑 —— 但仍要确保它「已经完成 new Application()」,
        // 否则 Application.Current 可能还是 null(另一个线程正在建)。
        if (Volatile.Read(ref _pumpThread) is { IsAlive: true })
        {
            WaitForAppReadyOrThrow();
            return;
        }

        Exception? startError = null;

        lock (_gate)
        {
            if (_pumpThread is { IsAlive: true })
            {
                // 别的线程刚把泵线程拉起来 ⇒ 出锁后统一等它完成。
            }
            else
            {
                var pump = new Thread(() =>
                {
                    try
                    {
                        if (Application.Current is null)
                        {
                            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        }
                    }
                    catch (Exception ex)
                    {
                        startError = ex;
                        _appReadyEvent.Set();
                        return;
                    }

                    _appReadyEvent.Set();

                    // 常驻消息泵:Invoke 才有线程可以落地。
                    // 该线程是 background ⇒ 进程退出时不会被它拖住。
                    Dispatcher.Run();
                })
                {
                    // 🔴 background:否则测试宿主退出时会等这个线程,
                    // 而 Dispatcher.Run 不会自己返回 ⇒ 进程退不出去。
                    IsBackground = true,
                    Name = "WpfTestResources.Pump",
                };
                pump.SetApartmentState(ApartmentState.STA);
                pump.Start();
                _pumpThread = pump;
            }
        }

        // ⚠️ 必须在**锁外**等:泵线程里 new Application() 期间不需要这把锁,
        // 但持锁等待会让任何要拿 _gate 的路径卡住 ⇒ 一律锁外等。
        WaitForAppReadyOrThrow();

        if (startError is not null)
        {
            throw new InvalidOperationException(
                $"[WpfTestResources] 创建 Application 失败: {startError.Message}", startError);
        }
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-05):**有界**等待泵线程完成 <c>new Application()</c>。
    ///
    /// <para>无界等待一旦碰上「泵线程没起来也没抛异常」就永久挂住 ⇒ 整个测试宿主卡死。
    /// 超时抛带上下文的异常,让用例失败而不是挂死套件。</para>
    /// </summary>
    private static void WaitForAppReadyOrThrow()
    {
        if (_appReadyEvent.Wait(ApplicationInitTimeout))
        {
            return;
        }

        throw new InvalidOperationException(
            $"[WpfTestResources] 等待 Application 初始化超时"
            + $"({ApplicationInitTimeout.TotalSeconds:F0}s)—— 泵线程未完成 new Application()");
    }

    /// <summary>
    /// 把 <paramref name="work"/> 投递到泵线程执行,并**有界**等待完成。
    ///
    /// <para>泵线程活着时 Invoke 立即返回;超时说明泵线程死了/卡住
    /// ⇒ 抛带上下文的异常,让用例失败而不是挂死整个套件。</para>
    /// </summary>
    private static void RunOnDispatcher(Action work)
    {
        var app = Application.Current;
        if (app is null)
        {
            throw new InvalidOperationException(
                "[WpfTestResources] Application.Current 为 null —— 泵线程初始化后仍不可用");
        }

        var dispatcher = app.Dispatcher;
        if (dispatcher.CheckAccess())
        {
            work();
            return;
        }

        var op = dispatcher.InvokeAsync(work);
        if (op.Task.Wait(DispatcherInvokeTimeout))
        {
            // Wait 返回 true 只代表「任务结束」,若它 faulted 要原样抛出。
            op.Task.GetAwaiter().GetResult();
            return;
        }

        throw new InvalidOperationException(
            $"[WpfTestResources] 泵线程 {DispatcherInvokeTimeout.TotalSeconds:F0}s 未响应"
            + " —— 它可能已经退出(Dispatcher 无消息泵时 Invoke 会永久阻塞)");
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-05):加载 Theme.xaml。**只在泵线程上执行**。
    /// </summary>
    private static void EnsureTheme()
    {
        if (_themeReady) return;
        _themeReady = true;

        if (HasMergedDictEndingWith("Theme.xaml"))
        {
            return;
        }
        TryAddMergedDict(ThemeUri);
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-05):加载指定 palette(Light / Dark)。**只在泵线程上执行**。
    /// </summary>
    private static void EnsurePalette(PaletteVariant variant)
    {
        var isLight = variant == PaletteVariant.Light;
        if (isLight)
        {
            if (_lightReady) return;
            _lightReady = true;
        }
        else
        {
            if (_darkReady) return;
            _darkReady = true;
        }

        var fileName = isLight ? "Palette.Light.xaml" : "Palette.Dark.xaml";
        var uri = isLight ? LightPaletteUri : DarkPaletteUri;

        if (HasMergedDictEndingWith(fileName))
        {
            return;
        }
        TryAddMergedDict(uri);
    }

    private static bool HasMergedDictEndingWith(string suffix)
    {
        if (Application.Current?.Resources.MergedDictionaries is not { } merged) return false;
        foreach (var d in merged)
        {
            if (d.Source is { } src && src.ToString().EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 把 pack URI 的资源字典合并进 <see cref="Application.Current"/>(泵线程上)。
    ///
    /// <para>🔴 v1.0.0.x (2026-11-04):原实现是<b>裸空 catch</b> —— 加载失败被完全吞掉。
    /// 后果:Theme / palette 没加载 ⇒ 后续断言报「找不到某个 Brush」,
    /// 而**真正的根因**(pack URI 加载失败)**被掩盖** ⇒ 排查方向被带偏。
    /// CLAUDE.md 明令「拒绝静默失败」⇒ 改成:失败时**抛出去**。</para>
    /// </summary>
    private static void TryAddMergedDict(string packUri)
    {
        var app = Application.Current;
        if (app is null)
        {
            throw new InvalidOperationException(
                $"[WpfTestResources] 合并 {packUri} 失败:Application.Current 为 null");
        }

        try
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(packUri, UriKind.Relative),
            });
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"[WpfTestResources] 合并 {packUri} 失败: {ex.Message}", ex);
        }
    }
}
