using System;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T1:MCP server 的运行时信息。
///
/// 作用有二:
/// ① 作为 DI 里注册的 singleton,让 tool 类能通过**构造注入**拿到它 ——
///    这是 Task 1 给 T4-T10 立的样:依赖走构造注入,AI 永远看不到。
/// ② 给 AI 一个自报家门的能力(<c>mcp_server_info</c>),让 AI 确认自己连对了实例。
/// </summary>
public sealed class McpServerInfo
{
    /// <summary>
    /// 全局说明 —— 会随 initialize 响应一起发给 AI client。
    /// 当单个 tool 的 description 不够用时,AI 可以靠这段话理解整体能力边界。
    /// </summary>
    public const string ServerInstructions = """
        ComfyUI Environment Management 的进程内 MCP server(仅监听 127.0.0.1)。
        所有 tool 都直接操作本机 ComfyUI 环境:环境/节点/模型/工作流。
        返回值一律是 JSON 字符串;失败时返回结构化错误对象(见 error 字段)。
        """;

    public McpServerInfo(int port, string baseUrl, DateTimeOffset startedAtUtc)
    {
        Port = port;
        BaseUrl = baseUrl;
        StartedAtUtc = startedAtUtc;
    }

    /// <summary>监听端口。</summary>
    public int Port { get; }

    /// <summary>完整基址,形如 <c>http://127.0.0.1:17950/mcp</c>。</summary>
    public string BaseUrl { get; }

    /// <summary>启动时刻(UTC)。</summary>
    public DateTimeOffset StartedAtUtc { get; }
}
