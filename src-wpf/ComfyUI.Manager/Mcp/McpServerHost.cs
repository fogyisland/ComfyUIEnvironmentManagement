using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01):进程内 MCP server 宿主。
///
/// <para><b>架构</b>:嵌在 ComfyUI.Manager.exe 里(不是独立进程),由 Settings 的「启用 MCP」勾选框控制。
/// 好处:① 单进程单写者 —— 不会跟 GUI 抢 SQLite 锁;② tool 能触达 GUI,AI 的操作实时可见。</para>
///
/// <para><b>transport</b>:Streamable HTTP(stateless),只绑 127.0.0.1 —— 不触发 Windows 防火墙弹窗。
/// <b>鉴权</b>:固定 bearer token,常量时间比较。</para>
///
/// <para><b>Task 1 实证修正(相对 brief 草稿)</b>:
/// <list type="number">
/// <item><description>tool 不用 <c>WithTools&lt;T&gt;()</c> 注册 —— 它不填 Description,
/// 而 <c>[McpServerTool]</c> 特性也没有 Description 属性,XML 注释也不生效 → tool 描述恒为空,
/// AI 判断不了语义。改走 <see cref="McpToolFactory"/> 显式构造 descriptor。</description></item>
/// <item><description><c>McpServerOptions.ToolCollection</c> 默认是 <c>null</c> 不是空集 ——
/// 直接 <c>ToolCollection.Add(x)</c> 会 NRE。</description></item>
/// <item><description>Host 头白名单保留(防 DNS rebinding);bearer 校验用 SHA-256 + 定长比较
/// —— 原始字符串直接 <c>FixedTimeEquals</c> 在长度不同时会走不同的比较路径,先哈希成定长再比更稳。</description></item>
/// </list>
/// </para>
/// </summary>
public sealed class McpServerHost : IAsyncDisposable
{
    /// <summary>MCP subsystem 名 —— 写进 <c>AppLogger</c> 的 subsystem 字段。</summary>
    public const string LogSubsystem = "MCP";

    private readonly int _port;
    private readonly string _bearerToken;
    private readonly ILoggerSink? _logger;
    private readonly List<McpServerTool> _tools;
    private readonly Action<IServiceCollection>? _configureServices;
    private WebApplication? _app;

    /// <summary>
    /// 创建 host。
    /// </summary>
    /// <param name="port">监听端口(1024-65535)。</param>
    /// <param name="bearerToken">客户端必须携带的 bearer token(非空)。</param>
    /// <param name="logger">日志出口;可为 null(测试场景)。</param>
    /// <param name="tools">要暴露的 tool 描述符。传 null 时使用默认集合
    /// —— 即 <see cref="HealthTools"/> 的两个探针(见 <see cref="CreateDefaultTools"/>)。</param>
    /// <param name="configureServices">
    /// <b>T4-T10 的依赖注入接缝</b> —— 在这里把 app 真实的服务注册进 MCP 的 DI 容器,
    /// tool 就能通过构造注入(或 <c>IServiceProvider</c> 参数)拿到它们。
    /// 例:<c>services =&gt; { services.AddSingleton(dashboardService); }</c>。
    /// 不注册的工具依赖会在**调用时**抛 <c>InvalidOperationException</c>,
    /// 所以 T4-T10 落地时务必在这里补齐。
    /// </param>
    public McpServerHost(
        int port,
        string bearerToken,
        ILoggerSink? logger,
        IEnumerable<McpServerTool>? tools = null,
        Action<IServiceCollection>? configureServices = null)
    {
        if (port is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "端口必须在 1024-65535");
        if (string.IsNullOrWhiteSpace(bearerToken))
            throw new ArgumentException("bearerToken 不能为空", nameof(bearerToken));

        _port = port;
        _bearerToken = bearerToken;
        _logger = logger;
        _tools = tools is null ? CreateDefaultTools() : new List<McpServerTool>(tools);
        _configureServices = configureServices;
    }

    /// <summary>
    /// 默认 tool 集合 —— <see cref="HealthTools"/> 的两个探针。
    /// T4-T10 会往这里追加各业务 tool。
    /// </summary>
    public static List<McpServerTool> CreateDefaultTools() => new()
    {
        McpToolFactory.CreateStatic<HealthTools>(
            nameof(HealthTools.Ping),
            HealthTools.PingToolName,
            HealthTools.PingToolDescription),

        McpToolFactory.CreateStatic<HealthTools>(
            nameof(HealthTools.ServerInfo),
            HealthTools.ServerInfoToolName,
            HealthTools.ServerInfoToolDescription),
    };

    /// <summary>server 是否已启动。</summary>
    public bool IsRunning => _app is not null;

    /// <summary>基址,形如 <c>http://127.0.0.1:17950/mcp</c>。</summary>
    public string BaseUrl => $"http://127.0.0.1:{_port}/mcp";

    /// <summary>已注册的 tool 数量。</summary>
    public int ToolCount => _tools.Count;

    /// <summary>
    /// 启动 server。重复调用是幂等的(已在跑就直接返回)。
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_app is not null)
        {
            return;
        }

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(McpServerHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });

        // CreateSlimBuilder 默认不带 console logger —— WPF WinExe 没有 console,避免噪音。
        // 注意:这会连 ASP.NET Core 内部日志(Kestrel 等)一起清掉;要留诊断信息就改成显式 AddProvider。
        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(options =>
        {
            // 只绑 loopback:不弹防火墙、不暴露到局域网
            options.ListenLocalhost(_port);
        });

        builder.Services.AddSingleton(new McpServerInfo(_port, BaseUrl, DateTimeOffset.UtcNow));

        // T4-T10 的依赖注入接缝 —— app 真实服务在这里进容器。
        _configureServices?.Invoke(builder.Services);

        builder.Services
            .AddMcpServer(options =>
            {
                // 全局说明兜底:单个 tool 的 description 之外,再给 AI 一段整体能力边界。
                options.ServerInstructions = McpServerInfo.ServerInstructions;
            })
            .WithHttpTransport(options =>
            {
                // stateless:不跟踪 session,无需 per-client 隔离
                options.SessionMode = HttpServerSessionMode.Stateless;
            })
            .WithTools(_tools);

        var app = builder.Build();

        // Host 头白名单 —— 防 DNS rebinding(本地 server 被浏览器经攻击者域名打到)。
        app.Use(async (ctx, next) =>
        {
            var host = ctx.Request.Host.Host;
            if (host is not ("localhost" or "127.0.0.1" or "::1"))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            await next();
        });

        // bearer token —— 常量时间比较,防时序侧信道
        app.Use(async (ctx, next) =>
        {
            var header = ctx.Request.Headers.Authorization.ToString();
            const string prefix = "Bearer ";
            var ok = header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                     && CryptographicEquals(header[prefix.Length..], _bearerToken);
            if (!ok)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                _logger?.Warn($"MCP 请求未通过鉴权:{ctx.Request.Method} {ctx.Request.Path}");
                return;
            }
            await next();
        });

        app.MapMcp("/mcp");

        try
        {
            await app.StartAsync(ct);
        }
        catch (Exception ex)
        {
            // 启动失败(如端口被占用)时把 app 释放掉,避免 Kestrel 句柄泄漏。
            await app.DisposeAsync();
            _logger?.Warn($"MCP server 启动失败(端口 {_port}):{ex.Message}");
            throw;
        }

        _app = app;
        _logger?.Info($"MCP server 已启动:{BaseUrl}({_tools.Count} 个 tool)");
    }

    /// <summary>
    /// 停止 server 并释放端口。重复调用是幂等的。
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_app is null)
        {
            return;
        }

        var app = _app;
        _app = null;
        try
        {
            await app.StopAsync(ct);
        }
        finally
        {
            await app.DisposeAsync();
            _logger?.Info("MCP server 已停止");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    /// <summary>
    /// 常量时间比较:先把两边都哈希成定长 SHA-256,再 <c>FixedTimeEquals</c>。
    /// 直接比原始字符串在长度不同时会走不同分支,可能泄漏长度信息。
    /// </summary>
    private static bool CryptographicEquals(string a, string b)
    {
        var ha = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        var hb = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(ha, hb);
    }
}
