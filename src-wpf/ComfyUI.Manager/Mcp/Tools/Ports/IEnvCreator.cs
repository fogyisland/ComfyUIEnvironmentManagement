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
/// <para><b>⚠️ 异常约定(Ruling 41 —— 与 T6 fix round 1 / I2 之前的写法相反)</b>:
/// 实现方<b>不得</b>转换 mapper 已有分支的异常(目前是
/// <c>EnvCreatorService.CreateEnvException</c>),必须<b>原样上抛</b>,
/// 由 <see cref="Mcp.McpErrorMapper"/> 统一映射。
///
/// <para>为什么:<see cref="EnvCreatorService.CreateEnvException"/> 自带细粒度原因码
/// (ENV_NAME_INVALID / TEMPLATE_CONFIG_MISSING / TEMPLATE_SOURCE_NOT_FOUND /
/// ENV_NAME_DUPLICATE / …),而 <see cref="Mcp.McpErrorMapper"/><b>已经</b>为它写好了
/// 专属分支:<c>code = ENV_CREATE_FAILED</c>(粗粒度、封闭稳定集)+
/// <c>detail.cause_code = 领域码</c>(细粒度)—— 两样信息都不丢。
/// ⇒ 实现方若抢先 catch 并转成 <see cref="Mcp.McpToolException"/>,那条分支就变成死代码,
/// code 从「稳定常量集」退化成开放领域码集。
/// ⇒ 只有 mapper <b>没有</b>专门分支的异常,才由实现方包成
/// <see cref="Mcp.McpToolException"/> 带业务上下文上抛。</para></para>
/// </summary>
public interface IEnvCreator
{
    /// <summary>
    /// 创建一个新环境。
    /// </summary>
    /// <param name="name">环境名(非空)。</param>
    /// <param name="templateConfig">模板配置(<c>LocalSourceDir</c> 决定源码来源)。</param>
    /// <param name="pythonExe">
    /// python 解释器路径;null ⇒ 由<b>调用方</b>(<c>EnvLifecycleTools</c>)按 Settings
    /// 解析出绝对路径后传入 —— 服务层不做解析(GUI 入口自己解析好了,GUI 传空是合法的)。
    /// </param>
    /// <param name="port">端口;null ⇒ 服务自动分配空闲端口。</param>
    /// <param name="notes">备注;null ⇒ 无备注。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>新建好的环境(已持久化)。</returns>
    /// <exception cref="ComfyUI.Manager.Services.EnvCreatorService.CreateEnvException">
    /// 创建失败(名称重复 / 源码缺失 / python 不存在等)—— <b>原样上抛</b>,
    /// 由 <see cref="Mcp.McpErrorMapper"/> 映射为 <c>ENV_CREATE_FAILED</c> +
    /// <c>detail.cause_code</c>。
    /// </exception>
    /// <exception cref="ComfyUI.Manager.Mcp.McpToolException">
    /// mapper 没有专门分支、且实现方需要补充业务上下文时抛出。
    /// </exception>
    Task<Environment> CreateAsync(
        string name,
        TemplateConfig templateConfig,
        string? pythonExe,
        int? port,
        string? notes,
        CancellationToken ct);
}
