using System;
using System.Threading;

namespace ComfyUI.Manager.Tests;

/// <summary>
/// STA helper 线程的**有界** Join。
///
/// <para>🔴 v1.0.0.x (2026-12-03):收敛历史遗留的无界 <c>thread.Join()</c>。</para>
///
/// <para><b>问题</b>:项目里曾有多处测试各自手写
/// <c>new Thread(...); thread.SetApartmentState(STA); thread.Start(); thread.Join();</c>
/// —— 无参 <see cref="Thread.Join()"/> 是<b>永久等待</b>。若那个 STA 线程内部卡住
/// (等一个永不 Set 的事件 / Dispatcher 自调用 / 慢 IO 上阻塞),
/// 主 runner 线程会<b>永久挂住</b> ⇒ 整个 testhost 卡死,只能靠外部 timeout 收尸。</para>
///
/// <para><b>既有先例</b>:<see cref="StaFact.RunOnSTA(System.Action)"/> 早已改成
/// 120s 有界 Join(见其 <c>StaActionTimeout</c> 注释)。但那批手写的
/// <c>RunOnSta</c> 局部辅助方法没跟着改 —— 本类就是把它们统一到同一套语义。</para>
///
/// <para><b>为什么是 120s</b>:正常 STA load test 在毫秒~秒级;
/// 120s 是「已经彻底不对劲」的量级,不会误伤慢机器上的正常用例。</para>
///
/// <para>⚠️ <b>超时后线程仍在跑</b>:.<c>Thread.Abort</c> 在 .NET Core 上抛
/// <see cref="PlatformNotSupportedException"/>,无法强行终止。这里做了两层取舍:</para>
/// <list type="number">
///   <item>超时<b>抛异常让该用例失败</b>,而不是挂死整个套件 —— 失败信息里带上
///     上下文,便于定位是哪个 load test 卡的。</item>
///   <item>超时后把残留线程降级为<b>后台线程</b>(<see cref="Thread.IsBackground"/>
///     允许在 Start 之后设置),这样即使它永不结束,也不会阻止 testhost 退出。</item>
/// </list>
/// </summary>
public static class StaJoin
{
    /// <summary>
    /// 默认等待上限,与 <see cref="StaFact"/> 的 <c>StaActionTimeout</c> 保持一致(120s)。
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// 有界等待 <paramref name="thread"/> 结束;超时抛 <see cref="TimeoutException"/>。
    /// </summary>
    /// <param name="thread">已 <see cref="Thread.Start"/> 的线程。</param>
    /// <param name="timeout">等待上限;传 <c>null</c> 用 <see cref="DefaultTimeout"/>。</param>
    /// <param name="context">
    /// 可选上下文(通常是测试方法名),会拼进超时异常消息,方便在 798 个用例里定位。
    /// </param>
    public static void Bounded(Thread thread, TimeSpan? timeout = null, string? context = null)
    {
        if (thread is null) throw new ArgumentNullException(nameof(thread));

        var limit = timeout ?? DefaultTimeout;
        // Join 成功返回 ⇒ 提供 happens-before 保证 ⇒ 调用方随后读 caught / result 安全。
        if (thread.Join(limit)) return;

        // 超时:残留线程降级为后台线程,避免它阻止 testhost 退出。
        // IsBackground 允许在 Start 之后设置(与 SetApartmentState 不同)。
        try { thread.IsBackground = true; } catch { /* 线程已终止时忽略 */ }

        var who = string.IsNullOrWhiteSpace(context) ? "" : $" [{context}]";
        throw new TimeoutException(
            $"[StaJoin]{who} STA 线程超时({limit.TotalSeconds:F0}s)未完成"
            + " —— 该线程仍在后台运行(无法强行终止),它可能卡在 Dispatcher 调用、"
            + "一个永不完成的等待,或慢盘 IO 上。这一条用例判定为失败,但不阻塞套件继续。");
    }
}
