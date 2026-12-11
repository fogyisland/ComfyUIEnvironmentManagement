using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;
using Xunit;

namespace ComfyUI.Manager.Tests.Infrastructure;

/// <summary>
/// <see cref="DrainableProgress{T}"/> —— 带「排空」语义的 <c>IProgress&lt;T&gt;</c>。
///
/// <para>盘点(2026-12-03)显示它此前<b>零测试引用</b>。它的存在理由是一个真实事故:
/// <c>Progress&lt;T&gt;</c> 的 <c>Post</c> 是「投递即返回」,await 完安装流程后立刻枚举
/// 被回调改写的 <c>ObservableCollection</c> 会抛 <c>Collection was modified</c>。</para>
///
/// <para>因此要钉住三条契约:①无 SynchronizationContext 时就地同步执行;
/// ②有消息泵时 <c>DrainAsync</c> 会等回调真正跑完;③回调卡住时 <c>DrainAsync</c>
/// 到点返回 <c>false</c> 而<b>不是永久挂住</b>(这条是它的安全阀)。</para>
/// </summary>
public class DrainableProgressTests
{
    /// <summary>把 Post 丢到线程池的 context —— 相当于「有消息泵,但不阻塞投递方」。</summary>
    private sealed class ThreadPoolSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => Task.Run(() => d(state));
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    [Fact]
    public void NullHandler_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new DrainableProgress<int>(null!));
    }

    [Fact]
    public async Task WithoutSynchronizationContext_ReportsSynchronously()
    {
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var seen = new List<int>();
            var sut = new DrainableProgress<int>(seen.Add);

            sut.Report(1);
            sut.Report(2);

            // 无 context ⇒ 就地执行,Report 返回时回调已经跑完
            Assert.Equal(new[] { 1, 2 }, seen);
            Assert.True(await sut.DrainAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
    }

    [Fact]
    public async Task WithPumpContext_DrainWaitsUntilCallbacksFinish()
    {
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new ThreadPoolSyncContext());
        try
        {
            var gate = new ManualResetEventSlim(false);
            var started = new ManualResetEventSlim(false);
            var seen = new List<int>();

            var sut = new DrainableProgress<int>(v =>
            {
                started.Set();
                gate.Wait(TimeSpan.FromSeconds(10));
                lock (seen) seen.Add(v);
            });

            sut.Report(7);
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)), "回调没有在 5s 内开始执行。");

            // 回调还卡着 ⇒ pending > 0 ⇒ 必须到点返回 false,而不是永久挂住
            var drainedWhileBlocked = await sut.DrainAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            Assert.False(drainedWhileBlocked);

            gate.Set();
            Assert.True(await sut.DrainAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false),
                "回调放行后 DrainAsync 应当排空。");
            lock (seen) Assert.Equal(new[] { 7 }, seen);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
    }

    [Fact]
    public async Task HandlerThrows_PendingIsStillReleased()
    {
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var sut = new DrainableProgress<int>(_ => throw new InvalidOperationException("boom"));

            // 无 context ⇒ 异常直接冒出来(与 Progress<T> 的 fallback 路径一致)
            Assert.Throws<InvalidOperationException>(() => sut.Report(1));

            // 🔴 关键:finally 里必须已经 _pending--,否则这里会一直等到超时
            Assert.True(await sut.DrainAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
    }

    [Fact]
    public async Task DrainAsync_WithNothingPending_ReturnsImmediately()
    {
        var sut = new DrainableProgress<int>(_ => { });
        var started = DateTime.UtcNow;
        Assert.True(await sut.DrainAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5),
            "没有待处理回调时 DrainAsync 不应该等待。");
    }
}
