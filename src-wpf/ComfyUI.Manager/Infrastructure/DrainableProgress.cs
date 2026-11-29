using System;
using System.Threading;
using System.Threading.Tasks;

namespace ComfyUI.Manager.Infrastructure;

/// <summary>
/// 可"排空"的 <see cref="IProgress{T}"/>:跟 <c>Progress&lt;T&gt;</c> 一样把回调
/// marshal 回构造时捕获的 <see cref="SynchronizationContext"/>(WPF = UI 线程),
/// 但额外提供 <see cref="DrainAsync"/> —— 等所有已投递、尚未执行的回调跑完再返回。
///
/// <para><b>为什么需要</b>:<c>Progress&lt;T&gt;</c> 的 <c>Post</c> 是"投递即返回"。
/// <c>await SomeInstallAsync(progress)</c> 完成的那一刻,可能还有若干回调排在 UI 消息
/// 队列里没执行 ⇒ 紧接着枚举被回调改写的 <c>ObservableCollection</c> 会抛
/// <c>InvalidOperationException: Collection was modified</c>
/// (实测:BaseEnvStatusViewModelTests.LogLines_CappedAtMaxLogLines 在全量并行下偶发)。</para>
///
/// <para><b>实现选择</b>:用"未完成回调计数 + 轮询等待"而不是 TaskCompletionSource ——
/// 计数归零后的 reset 竞态在这里不值得引入;轮询间隔 5ms、通常 pending=0 立即返回,
/// 开销可忽略。<see cref="DrainAsync"/> 有超时上限:没有消息泵的环境(某些测试宿主)
/// 投递的回调永远不会执行,不能让调用方无限挂住。</para>
/// </summary>
public sealed class DrainableProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    private readonly SynchronizationContext? _syncContext;
    private int _pending;

    public DrainableProgress(Action<T> handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _syncContext = SynchronizationContext.Current;
    }

    public void Report(T value)
    {
        Interlocked.Increment(ref _pending);
        if (_syncContext is null)
        {
            // 无 SynchronizationContext(控制台 / 部分测试宿主)→ 就地同步执行,
            // 语义等价于 Progress<T> 的 fallback 路径。
            Invoke(value);
        }
        else
        {
            _syncContext.Post(state => Invoke((T)state!), value);
        }
    }

    private void Invoke(T value)
    {
        try
        {
            _handler(value);
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    /// <summary>
    /// 等待所有已 <see cref="Report"/> 的回调执行完毕;超过 <paramref name="timeout"/>
    /// 仍未排空则直接返回(留给调用方自己决定要不要记日志),不抛异常。
    /// 返回 <c>true</c> = 已排空。
    /// </summary>
    public async Task<bool> DrainAsync(TimeSpan timeout)
    {
        if (Volatile.Read(ref _pending) <= 0) return true;

        var deadline = DateTime.UtcNow + timeout;
        while (Volatile.Read(ref _pending) > 0)
        {
            if (DateTime.UtcNow >= deadline) return false;
            // ConfigureAwait(true):在 UI 线程上必须回到消息泵,否则投递的回调永远排不上。
            await Task.Delay(5).ConfigureAwait(true);
        }
        return true;
    }
}
