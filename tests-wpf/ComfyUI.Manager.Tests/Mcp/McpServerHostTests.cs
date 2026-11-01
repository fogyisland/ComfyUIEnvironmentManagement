using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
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

    /// <summary>递增取一个当前空闲端口,避免并行跑时撞端口。</summary>
    private static int FreePort()
    {
        for (var i = 0; i < 200; i++)
        {
            var port = Interlocked.Increment(ref _nextPort);
            if (port > 65000)
            {
                Interlocked.Exchange(ref _nextPort, 17950);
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

    /// <summary>用 SDK 客户端连上 host。</summary>
    private static async Task<McpClient> ConnectAsync(string baseUrl, string? bearerToken = null)
    {
        var http = new HttpClient();
        if (bearerToken is not null)
        {
            http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
        }

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(baseUrl) },
            http,
            loggerFactory: null,
            ownsHttpClient: false);

        return await McpClient.CreateAsync(transport, null, null, CancellationToken.None);
    }

    [Fact]
    public async Task StartAsync_ServesMcpEndpoint_AndRegistersTools()
    {
        var port = FreePort();
        await using var host = new McpServerHost(port, "test-token", null);

        await host.StartAsync();

        Assert.True(host.IsRunning);
        Assert.Equal($"http://127.0.0.1:{port}/mcp", host.BaseUrl);

        await using var client = await ConnectAsync(host.BaseUrl, "test-token");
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
        var port = FreePort();
        await using var host = new McpServerHost(port, "test-token", null);
        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "test-token");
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
        var port = FreePort();
        await using var host = new McpServerHost(port, "test-token", null);
        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "test-token");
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
    /// 探针 tool 没有业务参数,schema 应为空 —— 依赖是走 IServiceProvider 注入的。
    /// </summary>
    [Fact]
    public async Task ListToolsAsync_SchemaDoesNotLeakServiceObjects()
    {
        var port = FreePort();
        await using var host = new McpServerHost(port, "test-token", null);
        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "test-token");
        var tools = await client.ListToolsAsync();

        foreach (var tool in tools)
        {
            var schema = tool.JsonSchema.ToString();
            Assert.DoesNotContain("McpServerInfo", schema, StringComparison.Ordinal);
            Assert.DoesNotContain("IServiceProvider", schema, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task StartAsync_WithoutToken_RejectsUnauthorized()
    {
        var port = FreePort();
        await using var host = new McpServerHost(port, "secret-token", null);
        await host.StartAsync();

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
        var port = FreePort();
        await using var host = new McpServerHost(port, "secret-token", null);
        await host.StartAsync();

        // 错 token 时 SDK 客户端在**建连**阶段就收到 401 并抛异常(不是等到 ListTools)。
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await ConnectAsync(host.BaseUrl, "wrong-token");
        });
    }

    [Fact]
    public async Task StopAsync_ReleasesPort()
    {
        var port = FreePort();
        await using var host = new McpServerHost(port, "t", null);
        await host.StartAsync();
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
        var port = FreePort();
        await using var host = new McpServerHost(port, "t", null);

        await host.StartAsync();
        await host.StartAsync();

        Assert.True(host.IsRunning);
        Assert.Equal(2, host.ToolCount);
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

        // 错误信息要指出是哪个参数出的问题,便于定位
        Assert.Contains("service", ex.Message, StringComparison.Ordinal);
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
        var port = FreePort();
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateStatic<ToolsWithServiceProviderParam>("Echo", "mcp_echo", "回声"),
        };

        await using var host = new McpServerHost(
            port,
            "test-token",
            null,
            tools,
            services => services.AddSingleton(new FakeAppService { Value = "注入成功" }));

        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "test-token");
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "mcp_echo",
            Arguments = new Dictionary<string, JsonElement>(),
        });

        var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        Assert.Equal("注入成功", text);
    }

    public void Dispose()
    {
    }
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
