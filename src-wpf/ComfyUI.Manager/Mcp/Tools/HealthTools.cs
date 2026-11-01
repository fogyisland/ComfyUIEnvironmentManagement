using System;
using System.Text.Json;
using ComfyUI.Manager.Mcp;
using ModelContextProtocol.Server;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-01) T1:MCP 存活探针 —— AI 连上后第一个该调的 tool。
///
/// <para><b>类必须是非静态的</b>(Task 1 实证:SDK 的 <c>WithTools&lt;T&gt;()</c> 对静态类报
/// CS0718;而 T1 走 <see cref="McpToolFactory"/> 的显式 descriptor 路线,注册的是
/// <c>McpServerTool</c> 实例而非类型 —— 静态类在这里同样能工作,但为与 T4-T10 保持一致,
/// 统一写成 <c>public sealed class</c>,方法用 static。</para>
///
/// <para><b>依赖走 <c>IServiceProvider</c> 参数</b>(SDK 原生支持:自动从
/// <c>RequestContext</c> 绑定,且<b>不进 JSON schema</b>),AI 看不到它。</para>
/// </summary>
public sealed class HealthTools
{
    /// <summary>tool 名 —— AI 侧看到的标识。</summary>
    public const string PingToolName = "mcp_ping";

    /// <summary>tool 描述 —— AI 靠它判断何时调用。**不要留空**。</summary>
    public const string PingToolDescription =
        "存活探针。调用它确认 MCP server 还活着,返回字符串 \"pong\"。不需要任何参数,用于排查连接问题时最先调用。";

    /// <summary>返回 server 基本信息的 tool 名。</summary>
    public const string ServerInfoToolName = "mcp_server_info";

    /// <summary>返回 server 基本信息的 tool 描述。</summary>
    public const string ServerInfoToolDescription =
        "返回本 MCP server 的基本信息(JSON):监听端口、基址 URL、启动时刻(UTC)。用于确认 AI 连的是哪个实例。";

    /// <summary>
    /// 存活探针。返回 <c>"pong"</c>。
    /// </summary>
    public static string Ping() => "pong";

    /// <summary>
    /// 返回 server 基本信息(JSON 字符串)。
    /// </summary>
    /// <param name="services">SDK 自动注入的服务提供器 —— 不进 JSON schema。</param>
    public static string ServerInfo(IServiceProvider services)
    {
        var info = services.GetService(typeof(McpServerInfo)) as McpServerInfo;
        return JsonSerializer.Serialize(new
        {
            ok = info is not null,
            port = info?.Port,
            baseUrl = info?.BaseUrl,
            startedAtUtc = info?.StartedAtUtc,
        });
    }
}
