using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-03) T11 fix round 2 —— M-6 回归测试:
/// 「换端口失败 → 恢复旧端口」这条路径必须**重试 bind**。
///
/// <para><b>为什么必须重试</b>:换端口时旧端口刚被释放,最可能处于 <c>TIME_WAIT</c>
/// ⇒ 恢复旧端口的第一次 bind 极可能撞「地址已在使用」(<see cref="SocketException"/>)
/// ⇒ 而这条路径本来是**可恢复**的(旧 host 重建成功即可),不该因为一次偶发的 bind
/// 失败就判定「服务已停」⇒ 把 MCP 开关关掉。</para>
///
/// <para><b>为什么用假 host</b>:<see cref="McpServerHost"/> 是 <c>public sealed class</c>
/// 且方法非 virtual ⇒ 打桩不了 ⇒ 适配器提供了 <c>HostFactoryOverride</c> 这个测试缝
/// (生产路径不设置它 ⇒ 行为不变)。</para>
///
/// <para><b>断言是确定性的</b>:假 host 的 bind 失败次数是**写死**的
/// (前两次 SocketException、第三次成功),不依赖任何计时器。</para>
/// </summary>
public sealed class McpServerControlAdapterTests
{
    [Fact]
    public async Task RestartAsync_WhenRestoreBindFails_RetriesRestore()
    {
        var factory = new FakeMcpHostFactory();
        var adapter = new McpServerControlAdapter(
            // ⚠️ 真实工厂在单测里**绝不能**被调用(会去真的绑端口)
            //    ⇒ 一旦被调用就立刻炸,让「测试缝没生效」立刻暴露。
            hostFactory: _ => throw new InvalidOperationException("单测不应使用真实 host 工厂"),
            portProvider: () => FakeMcpHostFactory.InitialPort,
            logger: null);
        adapter.HostFactoryOverride = factory.Create;

        // 正常启动(旧端口 17890)
        await adapter.StartAsync();
        Assert.True(adapter.IsRunning);

        // 换端口 ⇒ 新端口起不来(非 bind 类异常 ⇒ 不重试)⇒ 触发「恢复旧端口」分支
        await Assert.ThrowsAnyAsync<Exception>(
            () => adapter.RestartAsync(FakeMcpHostFactory.NewPort));

        // 🔴 M-6:恢复旧端口时必须走 bind 重试(3 次尝试:2 次失败 + 1 次成功)
        Assert.NotNull(factory.RestoredHost);
        Assert.Equal(3, factory.RestoredHost!.StartAttempts);

        // 恢复成功 ⇒ 服务仍然在跑,而且跑在**旧端口**上
        //    (修前:恢复不重试 ⇒ 直接失败 ⇒ _host=null ⇒ IsRunning=false)
        Assert.True(adapter.IsRunning);
        Assert.Equal(
            $"http://127.0.0.1:{FakeMcpHostFactory.InitialPort}/mcp",
            adapter.BaseUrl);
    }

    /// <summary>
    /// 假 host 工厂:按端口 + 调用次序决定「这个 host 启动时会发生什么」。
    /// <list type="bullet">
    /// <item><description>新端口 ⇒ 启动抛 <see cref="InvalidOperationException"/>(真错误,不重试)。</description></item>
    /// <item><description>旧端口的**首次** host(正常启动)⇒ 一次成功。</description></item>
    /// <item><description>旧端口的**第二个** host(恢复路径)⇒ 前两次 bind 失败
    /// (<see cref="SocketException"/>),第三次成功。</description></item>
    /// </list>
    /// </summary>
    private sealed class FakeMcpHostFactory
    {
        /// <summary>旧端口(换端口前 / 恢复后)。</summary>
        public const int InitialPort = 17890;

        /// <summary>新端口(换端口的目标)。</summary>
        public const int NewPort = 20003;

        private readonly Dictionary<int, int> _callsPerPort = new();

        /// <summary>恢复旧端口时造出来的那个 host(null ⇒ 根本没走到恢复路径)。</summary>
        public FakeMcpHostHandle? RestoredHost { get; private set; }

        /// <summary>造一个 host 句柄。</summary>
        public IMcpServerHostHandle Create(int port)
        {
            var callIndex = _callsPerPort.TryGetValue(port, out var seen) ? seen : 0;
            _callsPerPort[port] = callIndex + 1;

            var host = new FakeMcpHostHandle(port);
            if (port == NewPort)
            {
                // 新端口被占用 —— 真错误(不是 bind 抖动)⇒ 适配器**不该**重试它
                host.OnStart = _ => throw new InvalidOperationException($"端口 {port} 被占用");
            }
            else if (callIndex == 0)
            {
                // 首次启动 ⇒ 直接成功(OnStart 为 null 即默认成功)
            }
            else
            {
                // 恢复旧端口 ⇒ 前两次 bind 失败(端口还在 TIME_WAIT),第三次成功
                RestoredHost = host;
                host.OnStart = h =>
                {
                    if (h.StartAttempts < 3)
                    {
                        throw new SocketException((int)SocketError.AddressAlreadyInUse);
                    }
                    return Task.CompletedTask;
                };
            }

            return host;
        }
    }

    /// <summary>假 host 句柄(实现适配器的窄句柄接口)。</summary>
    private sealed class FakeMcpHostHandle : IMcpServerHostHandle
    {
        public int Port { get; }

        /// <summary>被要求启动过多少次(用来断言「重试确实发生了」)。</summary>
        public int StartAttempts { get; private set; }

        public bool IsRunning { get; private set; }

        public string BaseUrl => $"http://127.0.0.1:{Port}/mcp";

        /// <summary>启动时的行为(可注入异常);null ⇒ 默认一次成功。</summary>
        public Func<FakeMcpHostHandle, Task>? OnStart { get; set; }

        public FakeMcpHostHandle(int port) => Port = port;

        public async Task StartAsync(CancellationToken ct = default)
        {
            StartAttempts++;
            if (OnStart is not null) await OnStart(this);
            IsRunning = true;
        }

        public ValueTask DisposeAsync()
        {
            IsRunning = false;
            return ValueTask.CompletedTask;
        }
    }
}
