using System;
using System.Threading;
using System.Windows;
using Xunit;

namespace ComfyUI.Manager.Tests;

/// <summary>
/// v0.6.6 T2:STA 跑测试 helper。
/// xunit 2.x 不内置 STA 支持。<see cref="RunOnSTA(System.Action)"/> 把 WPF 元素构造
/// marshaling 到 STA helper thread,主 runner 线程 Join 等结果;异常 marshal 回去 throw。
///
/// 资源加载委托给 <see cref="WpfTestResources.EnsureLoaded"/> —— 所有 load test
/// 共享同一个 Application 单例,避免 v0.6.9.3 final review 报告的 race:
/// 多个测试 class 各自 new Application 第二次抛 InvalidOperationException。
/// 默认走 Light palette 跟 v0.6.9.3 之前的行为一致;SettingsView / GearIconButton
/// 的 Dark 测试自行调用 <see cref="WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Dark)"/>。
///
/// <para>
/// 用法:[Fact] test 方法 body 里调 <see cref="RunOnSTA(System.Action)"/>,在
/// 该 action 内构造 <see cref="System.Windows.Controls.UserControl"/> 或
/// <see cref="System.Windows.Window"/> 并断言。
/// </para>
/// </summary>
public static class StaFact
{
    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):STA action 的**有界**等待上限。
    ///
    /// <para>为什么需要上限:原实现是 <c>t.Join()</c>(无参 = 永久等待)。
    /// 若 <paramref name="action"/> 内部阻塞(例如在同一个 STA 线程上
    /// <c>Dispatcher.Invoke</c> 到自己、或等一个永远不会被 <c>Set</c> 的
    /// <see cref="ManualResetEventSlim"/>)⇒ 主 runner 线程**永久挂住**
    /// ⇒ 整个 testhost 卡死,只能靠外部 timeout 收尸(本项目已因此卡过多次)。</para>
    ///
    /// <para>为什么是 120s:正常 STA load test 在**毫秒~秒级**;
    /// 120s 是「已经彻底不对劲」的量级,不会误伤慢机器上的正常用例。
    /// 超时后<b>抛异常让该用例失败</b>,而不是挂死整个套件。</para>
    ///
    /// <para>⚠️ 超时后那个 STA 线程 <b>仍在跑</b> —— .NET Core 的
    /// <see cref="Thread.Abort"/> 抛 <see cref="PlatformNotSupportedException"/>,
    /// 无法强行终止。这是有意的取舍:<b>泄漏一个线程 + 一条明确失败</b>
    /// 远好过<b>挂死整个测试宿主</b>。</para>
    /// </summary>
    private static readonly TimeSpan StaActionTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// 在 STA thread 上跑 <paramref name="action"/>,并确保
    /// <c>Resources/Theme.xaml</c> + <c>Themes/Palette.Light.xaml</c> 已合并到
    /// <see cref="Application.Resources"/>(缺省 Application.Current 在测试下为
    /// null,需要 new 一个占位)。
    /// </summary>
    public static void RunOnSTA(Action action)
    {
        if (action is null) throw new ArgumentNullException(nameof(action));

        Exception? caught = null;
        var t = new Thread(() =>
        {
            try
            {
                WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Light);
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();

        // 🔴 有界 Join:见 StaActionTimeout 的说明。
        // Join 成功返回 ⇒ 提供 happens-before 保证 ⇒ 读 caught 安全。
        if (!t.Join(StaActionTimeout))
        {
            throw new InvalidOperationException(
                $"[StaFact] STA action 超时({StaActionTimeout.TotalSeconds:F0}s)未完成"
                + " —— 该线程仍在后台运行(无法强行终止),它可能卡在 Dispatcher 调用"
                + " 或一个永不完成的等待上。这一条用例判定为失败,但不阻塞套件继续。");
        }

        if (caught is not null) throw caught;
    }
}