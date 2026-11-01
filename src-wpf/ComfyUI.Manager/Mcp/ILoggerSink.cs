namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T1:MCP 层的日志出口。
///
/// 为什么单独定义而不是直接用 <c>AppLogger</c>:
/// AppLogger 绑死了「写本地文件 + 特定 subsystem 命名」的语义,MCP 层只是想在
/// 「启停 / 端口占用 / 鉴权失败」这类事件上留一条痕。把接口放在 MCP 命名空间下,
/// 由 App.xaml.cs 在装配时把 AppLogger 适配过来,即可保持 MCP 层零依赖。
/// </summary>
public interface ILoggerSink
{
    /// <summary>常规信息(启动成功、停止成功等)。</summary>
    void Info(string message);

    /// <summary>可恢复的异常情况(端口占用、鉴权失败等)。</summary>
    void Warn(string message);
}
