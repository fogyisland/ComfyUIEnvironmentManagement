using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Mcp.Tools.Ports;

/// <summary>
/// v1.0.0.x (2026-11-01) T6:<b>env 创建端口</b>(Ruling 17)。
///
/// <para><b>为什么需要端口</b>:<c>EnvCreatorService</c> 是 <c>public sealed class</c>
/// 且方法非 <c>virtual</c> ⇒ Moq / NSubstitute 都替身不了。Ruling 17 因此规定:
/// 生产类<b>一行不改</b>,在外面包一层窄接口 + 薄适配器,测试里用手写 fake。</para>
///
/// <para><b>接口只声明 tool 用得到的东西</b> —— <c>sourceOverride</c>(跳过源码目录 /
/// python 存在性校验的测试专用后门)与 <c>progress</c>(UI 进度条)都不在端口上,
/// 因为 MCP tool 用不到它们,也不该让 AI 能触达。</para>
///
/// <para><b>⚠️ 异常约定</b>:实现方必须把领域异常(目前是
/// <c>EnvCreatorService.CreateEnvException</c>)转换成
/// <see cref="Mcp.McpToolException"/>,让 tool 层只面对一种错误出口
/// (Ruling 22)。</para>
/// </summary>
public interface IEnvCreator
{
    /// <summary>
    /// 创建一个新环境。
    /// </summary>
    /// <param name="name">环境名(非空)。</param>
    /// <param name="templateConfig">模板配置(<c>LocalSourceDir</c> 决定源码来源)。</param>
    /// <param name="pythonExe">python 解释器路径;null ⇒ 用服务内部默认值。</param>
    /// <param name="port">端口;null ⇒ 服务自动分配空闲端口。</param>
    /// <param name="notes">备注;null ⇒ 无备注。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>新建好的环境(已持久化)。</returns>
    /// <exception cref="ComfyUI.Manager.Mcp.McpToolException">创建失败(名称重复 / 源码缺失 / python 不存在等)。</exception>
    Task<Environment> CreateAsync(
        string name,
        TemplateConfig templateConfig,
        string? pythonExe,
        int? port,
        string? notes,
        CancellationToken ct);
}
