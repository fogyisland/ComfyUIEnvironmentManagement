using System;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-03) T12:把 <see cref="AppLogger"/> 适配成 MCP 层的
/// <see cref="ILoggerSink"/>。
///
/// <para><b>为什么必须有这个适配器</b>:<see cref="AppLogger"/> 的签名是
/// <b>双参</b>(<c>Info(string subsystem, string message)</c> /
/// <c>Warn(string subsystem, string message)</c>),
/// 而 <see cref="ILoggerSink"/> 是<b>单参</b>(<c>Info(string message)</c>)——
/// 两者形状不同,<b>不能</b>直接把 <c>AppLogger</c> 当成 <c>ILoggerSink</c> 传进去
/// (编译期就过不去)。</para>
///
/// <para><b>subsystem 固定为 <see cref="McpServerHost.LogSubsystem"/>("MCP")</b> ——
/// MCP 的所有日志都归到一个 subsystem,便于在日志文件里 grep。</para>
///
/// <para>🔴 <b>token 绝不能进日志</b>:本适配器只原样转发调用方给的 message,
/// 不做任何拼接;调用方(App.xaml.cs)负责不把 token 写进 message。</para>
/// </summary>
public sealed class AppLoggerSink : ILoggerSink
{
    private readonly AppLogger _logger;

    /// <summary>构造适配器。</summary>
    /// <param name="logger">app 共享的日志器(与其它 service 同一份)。</param>
    /// <exception cref="ArgumentNullException"><paramref name="logger"/> 为 null。</exception>
    public AppLoggerSink(AppLogger logger)
        => _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <inheritdoc />
    public void Info(string message)
        => _logger.Info(McpServerHost.LogSubsystem, message);

    /// <inheritdoc />
    public void Warn(string message)
        => _logger.Warn(McpServerHost.LogSubsystem, message);
}
