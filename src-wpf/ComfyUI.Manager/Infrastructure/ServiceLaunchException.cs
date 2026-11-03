using System;

namespace ComfyUI.Manager.Infrastructure;

/// <summary>
/// 服务启动失败。
///
/// <para>🔴 v1.0.0.x (2026-11-03)最终评审 M-3:<b>本异常携带结构化的「端口冲突」标记</b>,
/// 不再让调用方靠匹配异常消息里的字面量来判定。</para>
///
/// <para><b>为什么需要这个标记</b>:MCP 的错误契约要区分
/// <c>PORT_IN_USE</c>(AI 该「换个端口重试」)与 <c>SERVICE_LAUNCH_FAILED</c>。
/// 原来的判定方式是「消息里含『被占用』三个字」——
/// 而那三个字来自生产文案「端口 {port} 已被占用,无法启动 env '{env.Name}'」
/// (<c>ProcessLauncher.cs:181</c>)。
/// ⇒ 哪天有人把这句话本地化 / 改写,这个分流就<b>静默失效</b>:
/// AI 会拿到 <c>SERVICE_LAUNCH_FAILED</c>,于是用同一个坏端口反复重试。
/// 这是「生产文案一改就坏」的耦合 —— 同一批代码刚在 <c>GitRunner</c> 上修过一个
/// 4KB 管道死锁,那也是「一个看不出来的耦合」。</para>
///
/// <para><b>怎么用</b>:端口冲突的抛出点传 <c>isPortConflict: true</c>;
/// 其它启动失败保持默认 <c>false</c>。
/// 判定方(如 <c>McpErrorMapper</c>)读 <see cref="IsPortConflict"/>,
/// <b>不再</b>匹配消息文本。</para>
/// </summary>
public class ServiceLaunchException : Exception
{
    /// <summary>
    /// 🔴 是否为**端口冲突**(端口已被占用)。
    /// <c>false</c> = 其它启动失败(缺依赖、进程提前退出等)。
    /// </summary>
    public bool IsPortConflict { get; }

    public ServiceLaunchException(string message) : base(message) { }

    public ServiceLaunchException(string message, Exception inner)
        : base(message, inner) { }

    /// <summary>
    /// 构造一个**端口冲突**的启动失败。
    /// </summary>
    /// <param name="message">面向用户的错误文案。</param>
    /// <param name="port">被占用的端口。</param>
    public ServiceLaunchException(string message, int port)
        : base(message)
    {
        IsPortConflict = true;
        Port = port;
    }

    /// <summary>
    /// 构造一个**端口冲突**的启动失败(带内层异常)。
    /// </summary>
    /// <param name="message">面向用户的错误文案。</param>
    /// <param name="port">被占用的端口。</param>
    /// <param name="inner">内层异常。</param>
    public ServiceLaunchException(string message, int port, Exception inner)
        : base(message, inner)
    {
        IsPortConflict = true;
        Port = port;
    }

    /// <summary>
    /// 🔴 冲突的端口号(仅当 <see cref="IsPortConflict"/> 为 true 时有意义)。
    /// 给调用方做「换个端口重试」这类建议用。
    /// </summary>
    public int? Port { get; }
}
