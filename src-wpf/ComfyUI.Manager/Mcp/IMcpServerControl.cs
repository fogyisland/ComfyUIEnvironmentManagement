using System;
using System.Threading;
using System.Threading.Tasks;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T11:MCP server 的<b>窄控制面</b>。
///
/// <para><b>为什么需要这个接口</b>:<see cref="McpServerHost"/> 是 <c>public sealed class</c>
/// 且 <c>StartAsync</c> / <c>StopAsync</c> 非 <c>virtual</c> ⇒ 替身不了;
/// 而 <see cref="ViewModels.SettingsViewModel"/> 需要在单元测试里用 fake 验证
/// 「勾选 → 启停 → 失败回滚」这条链路 ⇒ 只能依赖抽象。</para>
///
/// <para><b>🔴 为什么必须有 <see cref="RestartAsync"/></b>:<see cref="McpServerHost"/> 的
/// 端口是 <c>private readonly int _port</c>(构造时定死)⇒ <b>同一个实例改不了端口</b>。
/// 用户在 Settings 里改了端口 ⇒ 必须「停掉旧的 → new 一个新端口的 → 启动」。
/// ⇒ 端口语义必须能表达在接口上,否则「改了端口不生效」是必然的结果。</para>
///
/// <para><b>实现方</b>:T11 提供 <see cref="McpServerControlAdapter"/>(包住 sealed 的
/// <see cref="McpServerHost"/>,内部持「造 host 的工厂」);
/// T12 在 <c>App.xaml.cs</c> 装配时把工厂(DI 容器注册 / tools / logger)注入进去。</para>
/// </summary>
public interface IMcpServerControl
{
    /// <summary>server 当前是否正在监听。</summary>
    bool IsRunning { get; }

    /// <summary>基址,形如 <c>http://127.0.0.1:17890/mcp</c>。</summary>
    string BaseUrl { get; }

    /// <summary>
    /// 启动 server。已在本端口运行时应是幂等的。
    /// </summary>
    /// <exception cref="Exception">
    /// 启动失败(如端口被占用)时<b>原样上抛</b> —— 调用方必须自己 catch 并给出用户可读的提示,
    /// 不允许静默失败(调用方是 <see cref="ViewModels.SettingsViewModel"/>,它会回滚开关并写状态文本)。
    /// </exception>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>停止 server 并释放端口。重复调用是幂等的。</summary>
    Task StopAsync(CancellationToken ct = default);

    /// <summary>
    /// 换端口并重启 —— host 的端口是构造时定死的,只能重建实例。
    ///
    /// <para>失败语义:新端口起不来时<b>原样上抛</b>;实现方负责把旧端口的 host 恢复
    /// (尽力而为),调用方负责把「端口设置」回滚并提示用户。</para>
    /// </summary>
    /// <param name="port">新端口(必须在 <see cref="McpPortRange"/> 范围内)。</param>
    /// <param name="ct">取消令牌。</param>
    Task RestartAsync(int port, CancellationToken ct = default);
}

/// <summary>
/// v1.0.0.x (2026-11-02) T11:MCP 监听端口的<b>唯一边界定义</b>。
///
/// <para>🔴 <b>为什么单独抽出来</b>:<see cref="McpServerHost"/> 的构造器里硬编码了
/// <c>if (port is &lt; 1024 or &gt; 65535) throw</c>(host 在 never-touch 清单里,不能改),
/// 而 <see cref="ViewModels.SettingsViewModel"/> 也必须用<b>同一套边界</b>做用户友好的前置校验
/// ⇒ 两边共用本类常量 ⇒ 不会出现「UI 说合法但 host 起不来」。</para>
///
/// <para>边界是<b>闭区间</b>:1024 和 65535 都合法。</para>
/// </summary>
public static class McpPortRange
{
    /// <summary>最小合法端口(含)。</summary>
    public const int Min = 1024;

    /// <summary>最大合法端口(含)。</summary>
    public const int Max = 65535;

    /// <summary>端口是否落在合法闭区间内。</summary>
    public static bool IsValid(int port) => port >= Min && port <= Max;

    /// <summary>给用户看的范围描述(用于状态文本)。</summary>
    public static string Describe() => $"{Min}-{Max}";
}
