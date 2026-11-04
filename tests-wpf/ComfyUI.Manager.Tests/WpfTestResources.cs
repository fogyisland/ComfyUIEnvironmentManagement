using System;
using System.Threading;
using System.Windows;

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
/// 注意:必须在 STA thread 内调用(因为 <c>Application.Current</c> 的 STA 模型跟
/// runner 线程的 MTA 不兼容)。所有 load test 走 <see cref="StaFact.RunOnSTA"/>
/// 或自己 spin STA thread(本 helper 在调用方控制的 STA thread 内首次被调)。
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
    // 每个 flag 单独 lock,因为 Application.Current 的 new Application() 一次,
    // palette 槽位可分别添加。
    private static int _appReady;
    private static int _themeReady;
    private static int _lightReady;
    private static int _darkReady;
    private static readonly object _gate = new();

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):<see cref="Application"/> 是**线程亲和**的 ——
    /// 它的 <c>Dispatcher</c> 绑定在**创建它的那一个 STA 线程**上,
    /// <c>Application.Resources.MergedDictionaries</c> 只能由那个线程改。
    ///
    /// <para>⇒ 后果:<b>只有</b>「第一个进入 <c>EnsureLoaded</c> 的那个 STA 线程」
    /// 能碰 <c>Resources</c>;后续 STA 线程(<see cref="StaFact.RunOnSTA"/> 每次
    /// 都新建线程!)碰它 ⇒ <c>InvalidOperationException: 另一个线程拥有此
    /// Dispatcher</c> / <c>该线程无法访问此对象</c>。</para>
    ///
    /// <para>⇒ 因此本 helper 的契约是:<b>资源只在「第一个 STA 线程」上加载一次</b>;
    /// 之后的线程**只等</b>它加载完,**不重复加载</b>。</para>
    ///
    /// <para>「等」的实现:一个 <see cref="ManualResetEventSlim"/>(<c>_appReadyEvent</c>)
    /// 由第一个线程在 <c>new Application()</c> 之后(成功或失败都)<c>Set()</c>;
    /// 后到的线程 <c>Wait()</c> 它 ⇒ 返回时「初始化已经结束」这件事确定无疑
    /// ⇒ <b>窄窗口消失</b>(原实现里 CAS 失败的线程直接 return,
    /// 可能面对「第一个线程还在 <c>new Application()</c> 里」的中间态
    /// ⇒ 后续 Theme 加载被静默跳过)。</para>
    ///
    /// <para>⚠️ 等完之后 <c>Application.Current</c> 仍**可能**为 null —— 那是第一个线程的
    /// <c>new Application()</c> 抛了异常。此时由 <see cref="TryAddMergedDict"/>
    /// 带上下文抛出来(不静默),而不是在这里假装一切正常。</para>
    /// </summary>
    private static readonly ManualResetEventSlim _appReadyEvent = new(false);

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):等待 <see cref="Application"/> 初始化的上限。
    ///
    /// <para>为什么需要上限:无界 <c>Wait()</c> 一旦碰上「加载线程没走完也没抛异常」
    /// 就永久挂住 ⇒ 整个测试宿主卡死,只能靠外部 timeout 收尸
    /// (本项目已因此卡过多次)。</para>
    ///
    /// <para>为什么是 30s:<c>new Application()</c> 正常耗时在**毫秒级**;
    /// 30s 是「已经彻底不对劲」的量级,不会误伤慢机器。</para>
    /// </summary>
    private static readonly TimeSpan ApplicationInitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 确保 <see cref="Application.Current"/> 存在且 Theme.xaml + 指定 palette
    /// 已合并进 <see cref="Application.Resources"/>。<see cref="StaFact.RunOnSTA"/>
    /// 走 default(<see cref="PaletteVariant.Light"/>) 保持 v0.6.9.3 之前行为。
    /// </summary>
    public static void EnsureLoaded(PaletteVariant variant = PaletteVariant.Light)
    {
        EnsureApplication();
        EnsureTheme();
        EnsurePalette(variant);
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):确保 <see cref="Application.Current"/> 存在。
    ///
    /// <para><b>原实现的 bug</b>:<c>Interlocked.CompareExchange(ref _appReady, 1, 0)</c>
    /// 在 <c>lock</c> <b>之前</b>置位 ⇒ 第二个线程 CAS 失败 ⇒ <b>直接 return</b>
    /// ⇒ 它返回时,第一个线程可能**还在 lock 里**做 <c>new Application()</c>
    /// ⇒ 第二个线程接着走 <c>EnsureTheme()</c> ⇒ 此时
    /// <c>Application.Current</c> 仍可能是 <c>null</c>
    /// ⇒ <c>HasMergedDictEndingWith</c> 返回 false ⇒
    /// <c>TryAddMergedDict</c> 里 <c>Application.Current?.Resources</c> 也是 null
    /// ⇒ <b>什么都不加</b> ⇒ Theme 没加载 ⇒ 后续断言失败,
    /// 而失败原因指向「主题没加载」,**真正的根因(竞态)被掩盖</b>。</para>
    ///
    /// <para><b>修法</b>:第二个线程**等**第一个线程做完(CAS 放在 <c>lock</c> 内,
    /// 拿到锁之后再看「别人是否已经做完了」)。等完才返回 ⇒ 窄窗口消失,
    /// 且**不引入跨线程写 <c>Resources</c> 的问题**(见
    /// <see cref="EnsureTheme"/> 的说明)。</para>
    /// </summary>
    private static void EnsureApplication()
    {
        // 快路径:已经有人在做了(或已经做完了)⇒ 等它完成。
        if (Volatile.Read(ref _appReady) != 0)
        {
            WaitForAppReady();
            return;
        }

        lock (_gate)
        {
            if (Interlocked.CompareExchange(ref _appReady, 1, 0) == 0)
            {
                try
                {
                    if (Application.Current is null)
                    {
                        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    }
                }
                finally
                {
                    // 🔴 无论 new Application() 成功还是抛异常,都**必须** Set()
                    // ⇒ 否则等待的线程会永远挂着(死锁)。
                    // 异常本身会继续往外抛(调用方看到真因),
                    // 但等待者不能被这个异常拖死 ⇒ 它们看到的是
                    // 「Application 没起来」这个结论(由 TryAddMergedDict 的异常表达)。
                    _appReadyEvent.Set();
                }
            }
        }

        // ⚠️ 必须在**锁外**等:第一个线程要拿 _gate 才能走到
        // _appReadyEvent.Set() ⇒ 持锁等待 = 死锁。
        // 走到这里时,Application 要么已建好,要么建它的线程已经抛异常
        // (此时 Application.Current 仍为 null ⇒ TryAddMergedDict 会带上下文抛出)。
        WaitForAppReady();
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):等待 <see cref="Application"/> 初始化完成。
    ///
    /// <para>必须<b>在锁外</b>调用:第一个线程要拿 <c>_gate</c> 才能走到
    /// <c>_appReadyEvent.Set()</c> ⇒ 持锁等待 = 死锁。</para>
    ///
    /// <para>等待结束后**不检查** <c>Application.Current</c> 是否为 null ——
    /// 那个检查由 <see cref="TryAddMergedDict"/> 用异常表达(不静默)。</para>
    ///
    /// <para>🔴 <b>有界等待</b>(30s):<see cref="ManualResetEventSlim.Wait()"/> 无参版会
    /// **永久**阻塞 —— 若加载线程在 <c>new Application()</c> 内部死掉(而不是抛异常,
    /// 比如被外部 kill),等待者就会挂死整个测试宿主。本次修复的主题正是
    /// 「消灭无界等待」⇒ 这里给上限,超时就<b>抛带上下文的异常</b>
    /// (让测试以真实原因失败,而不是挂在 CI 上靠 timeout 收尸)。</para>
    /// </summary>
    private static void WaitForAppReady()
    {
        if (_appReadyEvent.Wait(ApplicationInitTimeout))
        {
            return;
        }

        throw new InvalidOperationException(
            $"[WpfTestResources] 等待 Application 初始化超时({ApplicationInitTimeout.TotalSeconds:F0}s)"
            + " —— 创建 Application 的线程未完成(它可能已被中止,或 <c>new Application()</c> 卡住)");
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):加载 Theme.xaml。
    ///
    /// <para><b>线程亲和约束</b>:<c>Application.Resources</c> 只能由
    /// <b>创建 <see cref="Application"/> 的那个线程</b> 改。
    /// ⇒ 本方法**只在那个线程上执行一次**(由 flag 保证),
    /// 后续线程直接返回 ⇒ <b>不会</b>跨线程操作 <c>Resources</c>。</para>
    ///
    /// <para>⚠️ 因此<b>不能</b>像 <see cref="EnsureApplication"/> 那样让后续线程
    /// 「等第一个线程做完」:这里的「做」在<b>别的线程</b>上,等到了也不能自己做
    /// ⇒ 后到的线程只能**直接返回**(依赖第一个线程把 Theme 加载好)。</para>
    /// </summary>
    private static void EnsureTheme()
    {
        // ⚠️ CAS 在 lock **之外**:拿到 flag 的那个线程就是「加载者」。
        // 若放在 lock 内,后到的线程会在 lock 内排队等前面的线程做完 ——
        // 而前面的线程做完就返回了,并不会替后到的线程加载 ⇒ 等也白等。
        if (Interlocked.CompareExchange(ref _themeReady, 1, 0) != 0) return;

        lock (_gate)
        {
            if (HasMergedDictEndingWith("Theme.xaml"))
            {
                return;
            }
            TryAddMergedDict(ThemeUri);
        }
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):加载指定 palette(Light / Dark)。
    ///
    /// <para>线程亲和约束同 <see cref="EnsureTheme"/>:只有「加载者」线程能改
    /// <c>Resources</c> ⇒ flag 语义保持「先到先得,后来者直接返回」。</para>
    /// </summary>
    private static void EnsurePalette(PaletteVariant variant)
    {
        var flag = variant == PaletteVariant.Light ? ref _lightReady : ref _darkReady;
        var fileName = variant == PaletteVariant.Light ? "Palette.Light.xaml" : "Palette.Dark.xaml";
        var uri = variant == PaletteVariant.Light ? LightPaletteUri : DarkPaletteUri;

        // ⚠️ 同 EnsureTheme:CAS 在 lock 外,保证「加载者」唯一。
        if (Interlocked.CompareExchange(ref flag, 1, 0) != 0) return;

        lock (_gate)
        {
            if (HasMergedDictEndingWith(fileName))
            {
                return;
            }
            TryAddMergedDict(uri);
        }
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
    /// 把 pack URI 的资源字典合并进 <see cref="Application.Current"/>。
    ///
    /// <para>🔴 v1.0.0.x (2026-11-04):原实现是<b>裸空 catch</b> —— 加载失败被完全吞掉。
    /// 后果:Theme / palette 没加载 ⇒ 后续断言报「找不到某个 Brush」,
    /// 而**真正的根因**(pack URI 加载失败)**被掩盖** ⇒ 排查方向被带偏。
    /// CLAUDE.md 明令「拒绝静默失败」⇒ 改成:失败时**抛出去**。</para>
    ///
    /// <para>为什么这里该抛:本 helper 的职责就是「确保资源已加载」。
    /// 加载不了就是**环境/生产代码有问题** ⇒ 必须让测试以「资源加载失败」这个
    /// 真实原因失败,而不是以「样式没生效」这个下游症状失败。</para>
    ///
    /// <para><b>但要区分两种失败</b>:
    /// ① <c>Application.Current</c> 为 null ⇒ 初始化顺序问题(竞态)⇒ 也要暴露;
    /// ② pack URI 加载抛异常 ⇒ 资源文件缺失/损坏 ⇒ 也要暴露。
    /// 两种都用带上下文的异常消息表达,不再静默。</para>
    ///
    /// <para>⚠️ <b>线程亲和</b>:本方法只能在<b>创建 <see cref="Application"/> 的线程</b>
    /// 上调用 ⇒ 调用方(<see cref="EnsureTheme"/> / <see cref="EnsurePalette"/>)
    /// 用 flag 保证「只有一个线程进来」。</para>
    /// </summary>
    private static void TryAddMergedDict(string packUri)
    {
        var app = Application.Current;
        if (app is null)
        {
            throw new InvalidOperationException(
                $"[WpfTestResources] 合并 {packUri} 失败:Application.Current 为 null"
                + " —— Application 尚未初始化(并发初始化竞态?)");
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
