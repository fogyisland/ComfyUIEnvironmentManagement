using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Services;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T1:<see cref="McpServerHost"/> 契约测试。
///
/// <para><b>为什么用 <c>McpClient</c> 而不是裸 <c>HttpClient.PostAsync</c></b>(Task 1 实证):
/// Streamable HTTP transport 要求客户端带 <c>Accept: application/json, text/event-stream</c>,
/// 否则服务端直接返回 <b>406</b>;而且响应体是 <b>SSE 帧</b>(<c>event: message\ndata: {...}</c>)
/// 而不是裸 JSON。裸 HTTP 断言既容易写错又要手写 SSE 解析。
/// 用 SDK 自带的 <c>McpClient</c> + <c>HttpClientTransport</c> 直连,
/// 既符合真实客户端行为,又能顺带验证 tool 真的注册上了。</para>
/// </summary>
public sealed class McpServerHostTests : IDisposable
{
    private static int _nextPort = 17950;

    /// <summary>
    /// 取一个当前可用的空闲端口。
    ///
    /// <para><b>fix round 1 / F9.2</b>:原实现有两个问题 ——
    /// ① <c>port &gt; 65000</c> 后虽然重置了计数器,<b>却仍然使用那个越界 port</b>;
    /// ② 「探测 → 释放 → 之后再用」存在 <b>TOCTOU</b> 窗口(探测与真正绑定之间,
    /// 端口可能被别的进程抢走)。</para>
    ///
    /// <para><b>现在改成</b>:真正绑定一次(确认端口可用)再释放;绑不上就换下一个端口重试。
    /// 端口在探测与真正绑定之间被抢走这一残余窗口由
    /// <see cref="StartHostAsync"/> 的「绑定失败就换下一个端口」重试兜底。</para>
    /// </summary>
    internal static int FreePort()
    {
        for (var i = 0; i < 200; i++)
        {
            var port = Interlocked.Increment(ref _nextPort);
            if (port > 65000)
            {
                // 重置计数器**并**用重置后的值继续 —— 原实现这里仍用越界的 port。
                Interlocked.Exchange(ref _nextPort, 17950);
                port = 17950;
            }

            var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
            try
            {
                listener.Start();
                listener.Stop();
                return port;
            }
            catch (SocketException)
            {
                // 端口被占用,换下一个
            }
        }

        throw new InvalidOperationException("找不到空闲端口");
    }

    /// <summary>
    /// 起一个 host —— <b>端口被占用时自动换下一个端口重试</b>(fix round 1 / F9.2;
    /// 判定方式于 T13 fix round 2 / Minor #6 更正)。
    ///
    /// <para>这条重试是 TOCTOU 窗口的兜底:<see cref="FreePort"/> 探测完就释放了端口,
    /// 真正起 server 时它可能已被别的进程抢走(并行跑测试时尤其容易发生);
    /// 抢走后若不重试,异常会直接冒到用例上 ⇒ 用例变成 flaky。</para>
    ///
    /// <para><b>判定依据(T13 fix round 2 更正)</b>:绑定失败时 ASP.NET Core 抛的是
    /// <see cref="System.IO.IOException"/>(内层 <see cref="AddressInUseException"/>,
    /// 再内层 <see cref="SocketException"/>(AddressAlreadyInUse))——
    /// <b>不是</b> <see cref="SocketException"/> 本身。
    /// 所以这里必须用 <see cref="IsAddressInUse"/> 沿异常链判定,
    /// 旧的 <c>catch (SocketException)</c> 永远捕不到 ⇒ 重试形同虚设。</para>
    /// </summary>
    internal static async Task<McpServerHost> StartHostAsync(
        string bearerToken = "test-token",
        IEnumerable<McpServerTool>? tools = null,
        Action<IServiceCollection>? configureServices = null,
        Func<int>? portPicker = null)
    {
        var pickPort = portPicker ?? FreePort;

        for (var attempt = 0; attempt < 20; attempt++)
        {
            var port = pickPort();
            var host = new McpServerHost(port, bearerToken, null, tools, configureServices);
            try
            {
                await host.StartAsync();
                return host;
            }
            catch (Exception ex) when (IsAddressInUse(ex))
            {
                // 端口在探测与绑定之间被抢走 —— 换下一个重试。
                await host.DisposeAsync();
            }
        }

        throw new InvalidOperationException("连续 20 次都没能绑到空闲端口");
    }

    /// <summary>
    /// 判断一个异常是不是「地址已被占用」—— T13 fix round 2 / Minor #6。
    ///
    /// <para><b>为什么需要它</b>:Kestrel 的 <c>ListenLocalhost</c> 绑定失败时抛的是
    /// <see cref="AddressInUseException"/>(基类是 <see cref="InvalidOperationException"/>,
    /// 位于 <c>Microsoft.AspNetCore.Connections.Abstractions.dll</c>),
    /// <b>不是</b> <see cref="SocketException"/> ⇒ 旧的 <c>catch (SocketException)</c>
    /// 是<b>死代码</b>,20 次重试一次都不会触发。</para>
    ///
    /// <para><b>判定规则</b>:沿 <c>ex</c> / <c>InnerException</c> 链逐层查找,命中下列任一即为 true ——
    /// <list type="number">
    /// <item><description><see cref="AddressInUseException"/>;</description></item>
    /// <item><description><see cref="SocketException"/> 且
    /// <see cref="SocketException.SocketErrorCode"/> == <see cref="SocketError.AddressAlreadyInUse"/>。</description></item>
    /// </list>
    /// 链上没有任何一层命中则返回 false —— 例如 <see cref="SocketError.HostUnreachable"/>
    /// 这类「也是 SocketException 但不是端口冲突」的错误必须放过,否则
    /// <see cref="StartHostAsync"/> 会把真错误当成端口冲突一路重试,最后抛出
    /// 一个误导性的异常。</para>
    /// </summary>
    internal static bool IsAddressInUse(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is AddressInUseException)
            {
                return true;
            }

            if (current is SocketException socketException
                && socketException.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>从 <see cref="McpServerHost.BaseUrl"/> 里取端口号。</summary>
    internal static int PortOf(McpServerHost host)
    {
        var uri = new Uri(host.BaseUrl);
        return uri.Port;
    }

    /// <summary>用 SDK 客户端连上 host。</summary>
    internal static async Task<McpTestConnection> ConnectAsync(string baseUrl, string? bearerToken = null)
    {
        var http = new HttpClient();
        if (bearerToken is not null)
        {
            http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
        }

        // ownsHttpClient: true ⇒ transport 被释放时会连带释放这个 HttpClient。
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(baseUrl) },
            http,
            loggerFactory: null,
            ownsHttpClient: true);

        try
        {
            var client = await McpClient.CreateAsync(transport, null, null, CancellationToken.None);
            return new McpTestConnection(client, transport, http);
        }
        catch
        {
            // 建连失败(例如 token 错误)时没有 connection 出来接管这些资源 ⇒ 这里必须自己释放。
            await transport.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public async Task StartAsync_ServesMcpEndpoint_AndRegistersTools()
    {
        await using var host = await StartHostAsync();

        Assert.True(host.IsRunning);
        Assert.Equal($"http://127.0.0.1:{PortOf(host)}/mcp", host.BaseUrl);

        await using var connection = await ConnectAsync(host.BaseUrl, "test-token");
        var client = connection.Client;

        var tools = await client.ListToolsAsync();

        Assert.Contains(tools, t => t.Name == HealthTools.PingToolName);
        Assert.Contains(tools, t => t.Name == HealthTools.ServerInfoToolName);
    }

    /// <summary>
    /// Task 1 实证发现:纯 <c>[McpServerTool]</c> 特性路线的 description 恒为空
    /// (特性没有 Description 属性,XML 注释也不被 SDK 读取),AI 判断不了 tool 语义。
    /// 本测试锁死「description 必须显式给」这个约定。
    /// </summary>
    [Fact]
    public async Task ListToolsAsync_EveryToolHasNonEmptyDescription()
    {
        await using var host = await StartHostAsync();

        await using var connection = await ConnectAsync(host.BaseUrl, "test-token");
        var client = connection.Client;

        var tools = await client.ListToolsAsync();

        Assert.NotEmpty(tools);
        foreach (var tool in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description),
                $"tool '{tool.Name}' 的 description 为空 —— AI 无法判断何时调用它");
        }
    }

    [Fact]
    public async Task CallToolAsync_Ping_ReturnsPong()
    {
        await using var host = await StartHostAsync();

        await using var connection = await ConnectAsync(host.BaseUrl, "test-token");
        var client = connection.Client;

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = HealthTools.PingToolName,
            Arguments = new Dictionary<string, JsonElement>(),
        });

        var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        Assert.Equal("pong", text);
    }

    /// <summary>
    /// tool 的 JSON schema **不能**把服务对象暴露给 AI。
    ///
    /// <para><b>fix round 1 / F5</b>:原断言是「schema 文本里不含 <c>McpServerInfo</c> /
    /// <c>IServiceProvider</c>」—— <b>这是空断言</b>:只要 tool 恰好没有这两个类型的参数就必然通过,
    /// 哪怕 schema 里塞满了别的东西也一样通过。现在改成<b>结构断言</b>:
    /// 逐个属性检查 —— 不允许出现 <c>type: object</c> / <c>type: array</c> 这类复合类型,
    /// 也不允许 schema 里出现 <c>$ref</c> / <c>$defs</c>(它们指向被内联的复杂对象定义)。</para>
    ///
    /// <para>同时用一个<b>带标量参数</b>的探针 tool 兜底:它必须有那两个标量属性 ——
    /// 证明结构断言不是靠「什么都没注册」蒙混过关。</para>
    /// </summary>
    [Fact]
    public async Task ListToolsAsync_SchemaExposesOnlyScalarProperties()
    {
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateStatic<ToolsWithScalarParam>("Good", "mcp_scalar_probe", "标量参数探针"),
        };

        await using var host = await StartHostAsync(tools: tools);

        await using var connection = await ConnectAsync(host.BaseUrl, "test-token");
        var client = connection.Client;

        var listed = await client.ListToolsAsync();

        var probe = Assert.Single(listed, t => t.Name == "mcp_scalar_probe");
        var schema = probe.JsonSchema;

        // ① 探针必须**有**那两个标量属性 —— 否则下面的断言就是空断言。
        var properties = schema.TryGetProperty("properties", out var propsElement)
            ? propsElement
            : default;
        Assert.True(schema.TryGetProperty("properties", out _),
            "探针 tool 的 schema 必须有 properties 节点");
        Assert.True(properties.TryGetProperty("label", out _), "schema 里必须有 label 标量属性");
        Assert.True(properties.TryGetProperty("count", out _), "schema 里必须有 count 标量属性");

        foreach (var tool in listed)
        {
            var toolSchema = tool.JsonSchema;

            // ② 不允许引用外部/内联定义 —— 那是复杂对象(服务)的入口。
            Assert.False(toolSchema.TryGetProperty("$defs", out _),
                $"tool '{tool.Name}' 的 schema 出现了 $defs —— 疑似泄漏了服务对象定义");
            Assert.False(toolSchema.TryGetProperty("$ref", out _),
                $"tool '{tool.Name}' 的 schema 出现了 $ref —— 疑似泄漏了服务对象定义");

            // ③ 逐个属性:只允许标量 / 枚举 / 数组(标量数组),不允许 object。
            if (!toolSchema.TryGetProperty("properties", out var toolProps))
            {
                continue;
            }

            foreach (var prop in toolProps.EnumerateObject())
            {
                if (!prop.Value.TryGetProperty("type", out var typeElement))
                {
                    // 没有 type 的属性只可能是 $ref 形态,上面已排除。
                    continue;
                }

                var type = typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString()
                    : null;

                Assert.True(type is "string" or "integer" or "number" or "boolean",
                    $"tool '{tool.Name}' 的参数 '{prop.Name}' 类型是 '{type ?? "(多类型)"}' —— " +
                    "只允许标量,复合类型意味着服务对象被暴露给了 AI");
            }
        }
    }

    [Fact]
    public async Task StartAsync_WithoutToken_RejectsUnauthorized()
    {
        await using var host = await StartHostAsync("secret-token");

        using var http = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Post, host.BaseUrl)
        {
            Content = new StringContent(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        // Streamable HTTP 要求客户端声明可接受 SSE —— 否则先吃 406,测不到鉴权。
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");

        var response = await http.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task StartAsync_WithWrongToken_RejectsUnauthorized()
    {
        await using var host = await StartHostAsync("secret-token");

        // 错 token 时 SDK 客户端在**建连**阶段就收到 401 并抛异常(不是等到 ListTools)。
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            // 万一将来 SDK 改成「建连成功、首个请求才 401」,这里也不能把连接漏掉。
            await using var connection = await ConnectAsync(host.BaseUrl, "wrong-token");
        });
    }

    [Fact]
    public async Task StopAsync_ReleasesPort()
    {
        await using var host = await StartHostAsync("t");
        var port = PortOf(host);

        await host.StopAsync();

        Assert.False(host.IsRunning);

        // 端口应已释放 —— 能重新绑定即证明释放成功。
        var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
        listener.Start();
        listener.Stop();
    }

    [Fact]
    public async Task StartAsync_IsIdempotent()
    {
        await using var host = await StartHostAsync("t");

        await host.StartAsync();
        await host.StartAsync();

        Assert.True(host.IsRunning);
        Assert.Equal(2, host.ToolCount);
    }

    /// <summary>
    /// fix round 1 / F6:<b>并发</b>两次 <c>StartAsync</c> —— 两次都应成功返回(幂等),
    /// 不得有一方撞端口后抛异常。
    ///
    /// <para>原实现里「幂等检查」与「建 server」之间没有锁 ⇒ 两个调用者会双双进入,
    /// 后到的那个在 <c>ListenLocalhost</c> 撞端口 ⇒ 抛 <see cref="SocketException"/>。</para>
    /// </summary>
    [Fact]
    public async Task StartAsync_ConcurrentCalls_BothSucceed()
    {
        await using var host = await StartHostAsync("t");

        // 已经在跑的 host 上再并发两次 —— 幂等,不抛。
        await Task.WhenAll(host.StartAsync(), host.StartAsync());

        Assert.True(host.IsRunning);

        // 并发窗口过后端口依然可用(没有半启动的残留)。
        await using var connection = await ConnectAsync(host.BaseUrl, "t");
        var client = connection.Client;

        var tools = await client.ListToolsAsync();
        Assert.NotEmpty(tools);
    }

    /// <summary>
    /// fix round 1 / F6:<b>并发</b>两次 <c>StartAsync</c> 打到同一个**全新** host ——
    /// 这是最容易复现原缺陷的路径(两个调用者同时看到「还没启动」)。
    /// </summary>
    [Fact]
    public async Task StartAsync_ConcurrentCallsOnFreshHost_BothSucceed()
    {
        var port = FreePort();
        await using var host = new McpServerHost(port, "t", null);

        await Task.WhenAll(host.StartAsync(), host.StartAsync());

        Assert.True(host.IsRunning);
        await using var connection = await ConnectAsync(host.BaseUrl, "t");
        var client = connection.Client;

        var tools = await client.ListToolsAsync();
        Assert.NotEmpty(tools);
    }

    /// <summary>
    /// fix round 1 / F6:<c>StopAsync</c> 之后立刻 <c>StartAsync</c> —— 必须能**重绑同一端口**。
    ///
    /// <para>原实现里 <c>StopAsync</c> 先把 <c>_app</c> 置 null 再 await,
    /// 窗口内 <c>IsRunning</c> 已报 false 而端口还没释放 ⇒ 此时的 Start 会撞端口。</para>
    /// </summary>
    [Fact]
    public async Task StopAsync_ThenStartAsync_RebindsSamePort()
    {
        await using var host = await StartHostAsync("t");
        var port = PortOf(host);

        await host.StopAsync();
        Assert.False(host.IsRunning);

        // 重绑同一端口 —— 必须成功。
        await host.StartAsync();

        Assert.True(host.IsRunning);
        Assert.Equal($"http://127.0.0.1:{port}/mcp", host.BaseUrl);

        await using var connection = await ConnectAsync(host.BaseUrl, "t");
        var client = connection.Client;

        var tools = await client.ListToolsAsync();
        Assert.NotEmpty(tools);
    }

    [Fact]
    public void Constructor_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpServerHost(80, "t", null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpServerHost(70000, "t", null));
        Assert.Throws<ArgumentException>(() => new McpServerHost(18000, "  ", null));
    }

    /// <summary>
    /// Ruling 2 的守卫:tool 方法把服务对象当参数 → SDK 会把它序列化成 AI 必填的
    /// JSON schema 字段。工厂必须在**注册时**就拦下。
    /// </summary>
    [Fact]
    public void McpToolFactory_RejectsServiceObjectAsParameter()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            McpToolFactory.CreateInstance<ToolsWithServiceParam>("Bad", "bad", "描述"));

        // fix round 1 / F9.1:断言**稳定文案**。原断言用 "service",而 "service" 恰好也是
        // 测试自己的参数名('service') —— 断言等于在断言参数名,换掉参数名就失效。
        Assert.Contains("不允许", ex.Message, StringComparison.Ordinal);
        Assert.Contains("FakeAppService", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Ruling 2 明确允许标量 / DTO 参数 —— 守卫不能误伤。</summary>
    [Fact]
    public void McpToolFactory_AllowsScalarAndDtoParameters()
    {
        var tool = McpToolFactory.CreateInstance<ToolsWithDtoParam>("Good", "good", "描述");

        Assert.Equal("good", tool.ProtocolTool.Name);
        Assert.Equal("描述", tool.ProtocolTool.Description);
    }

    /// <summary>IServiceProvider 参数是 SDK 原生支持的依赖通道,不该被拦。</summary>
    [Fact]
    public void McpToolFactory_AllowsServiceProviderParameter()
    {
        var tool = McpToolFactory.CreateStatic<ToolsWithServiceProviderParam>("Good", "good", "描述");

        Assert.Equal("good", tool.ProtocolTool.Name);
    }

    /// <summary>Ruling 7:description 空 = AI 判断不了语义,必须在注册时就拦下。</summary>
    [Fact]
    public void McpToolFactory_RejectsEmptyDescription()
    {
        Assert.Throws<ArgumentException>(() =>
            McpToolFactory.CreateStatic<ToolsWithServiceProviderParam>("Good", "good", "   "));

        Assert.Throws<ArgumentException>(() =>
            McpToolFactory.CreateStatic<ToolsWithServiceProviderParam>("Good", "good", string.Empty));
    }

    /// <summary>
    /// T4-T10 的依赖注入接缝:app 的真实服务通过 <c>configureServices</c> 进容器,
    /// tool 再通过 <c>IServiceProvider</c> 参数拿到它 —— 全程不进 JSON schema。
    /// </summary>
    [Fact]
    public async Task ConfigureServices_RegisteredServiceIsResolvableByTool()
    {
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateStatic<ToolsWithServiceProviderParam>("Echo", "mcp_echo", "回声"),
        };

        await using var host = await StartHostAsync(
            tools: tools,
            configureServices: services => services.AddSingleton(new FakeAppService { Value = "注入成功" }));

        await using var connection = await ConnectAsync(host.BaseUrl, "test-token");
        var client = connection.Client;

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "mcp_echo",
            Arguments = new Dictionary<string, JsonElement>(),
        });

        var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        Assert.Equal("注入成功", text);
    }

    /// <summary>
    /// fix round 1 / F1:<b>注册 N 个 descriptor ⇒ <c>ListTools</c> 必须返回 N 个</b>。
    ///
    /// <para>这是 <c>.WithTools((IEnumerable&lt;McpServerTool&gt;)_tools)</c> 显式转型的
    /// 回归护栏:若 SDK 哪天改了重载解析(或泛型重载被优先选中),tool 会**静默变成 0 个** ——
    /// 不抛异常,AI 侧只表现为「工具不见了」。这条测试把那种静默失败变成红色。</para>
    /// </summary>
    [Fact]
    public async Task ListToolsAsync_ReturnsExactlyTheRegisteredToolCount()
    {
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateStatic<ToolsWithScalarParam>("Good", "mcp_probe_a", "探针 A"),
            McpToolFactory.CreateStatic<ToolsWithScalarParam>("Good", "mcp_probe_b", "探针 B"),
            McpToolFactory.CreateStatic<ToolsWithScalarParam>("Good", "mcp_probe_c", "探针 C"),
        };

        await using var host = await StartHostAsync(tools: tools);

        Assert.Equal(3, host.ToolCount);

        await using var connection = await ConnectAsync(host.BaseUrl, "test-token");
        var client = connection.Client;

        var listed = await client.ListToolsAsync();

        Assert.Equal(3, listed.Count);
        Assert.Contains(listed, t => t.Name == "mcp_probe_a");
        Assert.Contains(listed, t => t.Name == "mcp_probe_b");
        Assert.Contains(listed, t => t.Name == "mcp_probe_c");
    }

    /// <summary>
    /// fix round 1 / F3(规则①):<b>真实 record DTO</b> 作参数 ⇒ 必须<b>放行</b>。
    ///
    /// <para>为什么这条必须用<b>真实类型</b>而不是测试里造的假 DTO:仓库里大量真 DTO
    /// (<c>NodeOperationResult</c> 等)是 <c>sealed record</c>,却声明在
    /// <c>ComfyUI.Manager.Services</c> 命名空间下 —— 若守卫按命名空间一刀切,
    /// 它们会被全部误判成「服务对象」而拒收,与 Ruling 2「DTO 允许」直接冲突。
    /// 假 DTO(普通 class、自家命名空间)测不到这条规则。</para>
    /// </summary>
    [Fact]
    public void McpToolFactory_AllowsRealRecordDtoAsParameter()
    {
        var tool = McpToolFactory.CreateInstance<ToolsWithRealRecordParam>("Good", "good_record", "描述");

        Assert.Equal("good_record", tool.ProtocolTool.Name);
        Assert.Equal("描述", tool.ProtocolTool.Description);
    }

    /// <summary>
    /// fix round 1 / F3(规则②):<b>真实 Infrastructure 服务类</b>(<c>LogTailer</c>)作参数
    /// ⇒ 必须<b>被拒</b>。它持有文件句柄,绝不能进 JSON schema 让 AI 传。
    /// </summary>
    [Fact]
    public void McpToolFactory_RejectsRealInfrastructureServiceAsParameter()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            McpToolFactory.CreateInstance<ToolsWithInfrastructureParam>("Bad", "bad_infra", "描述"));

        Assert.Contains("不允许", ex.Message, StringComparison.Ordinal);
        Assert.Contains("LogTailer", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// T13 fix round 2 / Minor #6(A):<b>端口被占用时 Kestrel 抛的异常类型被钉死</b>。
    ///
    /// <para>用 <see cref="TcpListener"/> <b>独占</b>占住一个端口(<c>ExclusiveAddressUse = true</c>
    /// ⇒ 别的 socket 绑不上)⇒ 让 <see cref="McpServerHost"/> 去绑它 ⇒ 断言抛出的异常
    /// <b>确实</b>被 <see cref="IsAddressInUse"/> 认出来。</para>
    ///
    /// <para>这条测试锁住「重试判定的依据」—— 依据变了(例如 SDK 换异常类型、
    /// 或 Kestrel 改成先抛别的异常)就会红;它同时钉住「它<b>不是</b> <see cref="SocketException"/>」
    /// —— 那正是旧实现 <c>catch (SocketException)</c> 变成死代码的原因。</para>
    /// </summary>
    [Fact]
    public async Task StartAsync_PortAlreadyInUse_ThrowsAddressInUseRecognizedByIsAddressInUse()
    {
        var port = FreePort();
        var blocker = new TcpListener(System.Net.IPAddress.Loopback, port);
        blocker.ExclusiveAddressUse = true;
        blocker.Start();
        try
        {
            await using var host = new McpServerHost(port, "test-token", null);

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

            Assert.True(McpServerHostTests.IsAddressInUse(ex),
                $"端口被占用时抛的异常是 '{ex.GetType().FullName}',"
                + $"IsAddressInUse 认不出来 ⇒ 重试逻辑失效。异常链:{ex}");
            Assert.False(ex is SocketException,
                $"异常类型变成了 {ex.GetType().FullName} —— 判定逻辑需要同步更新");
        }
        finally
        {
            blocker.Stop();
        }
    }

    /// <summary>
    /// T13 fix round 2 / Minor #6(B):<b>判定函数自身的单元测试</b>。
    ///
    /// <para>命中(返回 true):<list type="bullet">
    /// <item><description><see cref="AddressInUseException"/>(Kestrel 绑定冲突);</description></item>
    /// <item><description><see cref="SocketException"/> 且
    /// <see cref="SocketException.SocketErrorCode"/> == <see cref="SocketError.AddressAlreadyInUse"/>;</description></item>
    /// <item><description>被 <see cref="InvalidOperationException"/> 包一层的
    /// <see cref="AddressInUseException"/>(沿 <c>InnerException</c> 链找)。</description></item>
    /// </list></para>
    /// </summary>
    [Fact]
    public void IsAddressInUse_RecognizesAddressInUseAndAddressAlreadyInUse()
    {
        Assert.True(McpServerHostTests.IsAddressInUse(new AddressInUseException("端口已被占用")));
        Assert.True(McpServerHostTests.IsAddressInUse(new SocketException((int)SocketError.AddressAlreadyInUse)));
        Assert.True(McpServerHostTests.IsAddressInUse(
            new InvalidOperationException("包装了一层", new AddressInUseException("端口已被占用"))));
    }

    /// <summary>
    /// T13 fix round 2 / Minor #6(B):<b>判定函数不得误伤</b>。
    /// 普通异常与「地址不可达」类 <see cref="SocketException"/> 都必须返回 false ——
    /// 否则 <c>StartHostAsync</c> 会把真错误当成端口冲突,一路重试 20 次再抛一个假象的异常。
    /// </summary>
    [Fact]
    public void IsAddressInUse_RejectsUnrelatedExceptions()
    {
        Assert.False(McpServerHostTests.IsAddressInUse(new InvalidOperationException("普通错误")));
        Assert.False(McpServerHostTests.IsAddressInUse(new SocketException((int)SocketError.HostUnreachable)));
    }

    /// <summary>
    /// T13 fix round 2 / Minor #6:<b>端口重试必须是活的</b>(不是死代码)。
    ///
    /// <para>构造真实的 TOCTOU 场景:<see cref="FreePort"/> 只探测 <b>IPv4 回环</b>,
    /// 而 Kestrel 的 <c>ListenLocalhost</c> 会<b>同时</b>绑 <c>127.0.0.1</c> 与 <c>[::1]</c>
    /// ⇒ 只要把 <c>[::1]</c> 那半边占住,IPv4 探测会「通过」,真正绑定时却撞端口。</para>
    ///
    /// <para><b>修前</b>:异常类型不是 <see cref="SocketException"/> ⇒ 旧 catch 捕不到
    /// ⇒ 异常直接逃逸、用例红。<b>修后</b>:换下一个端口重试 ⇒ 拿到一个<b>能用的</b> host。</para>
    /// </summary>
    [Fact]
    public async Task StartHostAsync_PortStolenBetweenProbeAndBind_RetriesOnAnotherPort()
    {
        var stolen = FreePort();
        var blocker = new TcpListener(System.Net.IPAddress.IPv6Loopback, stolen);
        blocker.ExclusiveAddressUse = true;
        blocker.Start();
        try
        {
            var picks = 0;
            Func<int> picker = () => picks++ == 0 ? stolen : FreePort();

            await using var host = await McpServerHostTests.StartHostAsync(portPicker: picker);

            Assert.True(host.IsRunning);
            Assert.NotEqual(stolen, McpServerHostTests.PortOf(host));
            Assert.True(picks >= 2, $"应当至少换端口重试一次(实际共取端口 {picks} 次)");
        }
        finally
        {
            blocker.Stop();
        }
    }

    /// <summary>
    /// T13 fix round 2 / Minor #7:<b>连接用的 <see cref="HttpClient"/> 不能泄漏</b>。
    ///
    /// <para><b>修前</b>:<c>ConnectAsync</c> 里 <c>new HttpClient()</c> 之后交给
    /// <c>HttpClientTransport(..., ownsHttpClient: false)</c> ⇒ transport 不释放它、
    /// 也没有第二个人释放它 ⇒ <b>每连一次泄漏一个 HttpClient</b>。</para>
    ///
    /// <para><b>修后</b>:<see cref="McpTestConnection"/> 一次性持有
    /// <see cref="McpClient"/> + <see cref="HttpClientTransport"/> + <see cref="HttpClient"/>,
    /// 释放它 ⇒ transport 连带释放 HttpClient ⇒ 本用例断言「释放连接之后再用这个
    /// HttpClient 发请求会抛 <see cref="ObjectDisposedException"/>」。</para>
    /// </summary>
    [Fact]
    public async Task ConnectAsync_DisposingTheConnection_DisposesTheUnderlyingHttpClient()
    {
        await using var host = await StartHostAsync();

        var connection = await ConnectAsync(host.BaseUrl, "test-token");
        var http = connection.Http;

        await connection.DisposeAsync();

        var ex = await Record.ExceptionAsync(async () => await http.GetAsync("http://127.0.0.1:1/"));
        Assert.IsType<ObjectDisposedException>(ex);
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// 一次 MCP 连接 —— <b>同时持有客户端、transport 与底层 <see cref="HttpClient"/>,
/// 由本对象统一负责释放</b>(T13 fix round 2 / Minor #7)。
///
/// <para><b>为什么要有这个包装类</b>(实测结论,见 fix round 2 报告):
/// MCP SDK 2.3.0 里 <c>McpClient.DisposeAsync()</c> <b>不会</b>连带释放
/// <c>HttpClientTransport</c>;真正会释放底层 <see cref="HttpClient"/> 的是
/// <c>HttpClientTransport.DisposeAsync()</c>(且要求 <c>ownsHttpClient: true</c>)。
/// 所以只释放 <c>McpClient</c> 是<b>不够</b>的 —— 必须有人负责释放 transport。
/// 本包装类就是那个人:<b>调用方 <c>await using</c> 它一次,三样东西全部释放。</b></para>
///
/// <para><b>用法</b>:<c>await using var connection = await ConnectAsync(url, token);</c>
/// 然后用 <c>connection.Client</c> 发请求。<b>不要</b>单独 Dispose
/// <see cref="Http"/> —— 它由本对象统一释放(<see cref="HttpClient.Dispose()"/> 本身幂等,
/// 但混用所有权会让「谁负责释放」这件事再次说不清)。</para>
/// </summary>
internal sealed class McpTestConnection : IAsyncDisposable
{
    private readonly HttpClientTransport _transport;
    private bool _isDisposed;

    internal McpTestConnection(McpClient client, HttpClientTransport transport, HttpClient http)
    {
        Client = client;
        _transport = transport;
        Http = http;
    }

    /// <summary>SDK 客户端 —— 发请求用它。</summary>
    internal McpClient Client { get; }

    /// <summary>底层 HttpClient —— <b>仅供观察</b>,不要单独释放。</summary>
    internal HttpClient Http { get; }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;

        await Client.DisposeAsync();
        // transport 以 ownsHttpClient: true 创建 ⇒ 这里会连带释放底层 HttpClient。
        await _transport.DisposeAsync();
    }
}

/// <summary>合规样例:真实 record DTO 作参数(fix round 1 / F3 规则①)。</summary>
public sealed class ToolsWithRealRecordParam
{
    public string Good(NodeOperationResult result) => result.Success ? "ok" : "failed";
}

/// <summary>违规样例:真实 Infrastructure 服务类作参数(fix round 1 / F3 规则②)。</summary>
public sealed class ToolsWithInfrastructureParam
{
    public string Bad(LogTailer tailer) => tailer.ToString() ?? string.Empty;
}

/// <summary>违规样例:把服务对象当 tool 方法参数。</summary>
public sealed class ToolsWithServiceParam
{
    public string Bad(FakeAppService service) => service.Value;
}

/// <summary>合规样例:标量 + DTO 参数。</summary>
public sealed class ToolsWithDtoParam
{
    public string Good(string name, int limit, FakeDto dto) => $"{name}{limit}{dto.Value}";
}

/// <summary>合规样例:纯标量参数 —— 用来证明 schema 结构断言不是空断言。</summary>
public sealed class ToolsWithScalarParam
{
    public static string Good(string label, int count) => $"{label}{count}";
}

/// <summary>合规样例:IServiceProvider 参数(SDK 自动绑定,不进 schema)。</summary>
public sealed class ToolsWithServiceProviderParam
{
    public static string Good(System.IServiceProvider services) => "ok";

    /// <summary>从容器里取注册好的服务 —— T4-T10 的标准写法。</summary>
    public static string Echo(System.IServiceProvider services)
    {
        var svc = services.GetRequiredService<FakeAppService>();
        return svc.Value;
    }
}

/// <summary>测试用的假 DTO。</summary>
public sealed class FakeDto
{
    public string Value { get; set; } = "";
}

/// <summary>测试用的假服务(命名空间判定应把它识别成服务)。</summary>
public sealed class FakeAppService
{
    public string Value { get; set; } = "x";
}
