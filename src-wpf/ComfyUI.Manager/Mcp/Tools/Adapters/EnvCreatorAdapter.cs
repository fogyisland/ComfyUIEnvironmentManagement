using System;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Mcp.Tools.Adapters;

/// <summary>
/// v1.0.0.x (2026-11-01) T6:<see cref="EnvCreatorService"/> ⇒ <see cref="IEnvCreator"/>
/// 的<b>薄适配器</b>(Ruling 17)。
///
/// <para><b>生产类一行不改</b> —— <c>EnvCreatorService</c> 是 <c>public sealed class</c>,
/// 替身不了,所以在外面包一层;本类只做一件事:<b>转调</b> <c>CreateAsync</c>
/// (并把 <c>sourceOverride</c> 固定成 null,保证 MCP 走生产校验路径)。</para>
///
/// <para><b>🔴 异常一律不 catch(T6 fix round 1 / I2)</b>:
/// <see cref="EnvCreatorService.CreateEnvException"/> 自带一个细粒度原因码
/// (ENV_NAME_INVALID / TEMPLATE_CONFIG_MISSING / TEMPLATE_SOURCE_NOT_FOUND /
/// ENV_NAME_DUPLICATE / …),而 <c>McpErrorMapper</c> <b>已经</b>为它写好了专属分支:
/// <c>code = ENV_CREATE_FAILED</c>(粗粒度、封闭稳定集)+ <c>detail.cause_code = 领域码</c>
/// (细粒度)—— <b>两样信息都不丢</b>。
/// ⇒ 适配器若抢先 catch 并转成 <c>McpToolException(ex.Code, …)</c>,那条分支就变成死代码,
/// code 从「13 个稳定常量」退化成开放领域码集,还与姊妹 tool
/// (<c>env_delete</c> ⇒ <c>ENV_DELETE_FAILED</c> + cause_code)形态不一致。
/// ⇒ <b>原样冒泡</b>,让 <c>McpToolRunner.RunAsync</c> → <c>McpErrorMapper.Map</c> 处理。</para>
/// </summary>
public sealed class EnvCreatorAdapter : IEnvCreator
{
    private readonly EnvCreatorService _service;

    /// <summary>构造适配器。</summary>
    /// <param name="service">真实的环境创建服务(T12 用<b>同一个实例</b>注入)。</param>
    public EnvCreatorAdapter(EnvCreatorService service)
        => _service = service ?? throw new ArgumentNullException(nameof(service));

    /// <inheritdoc />
    public async Task<Environment> CreateAsync(
        string name,
        TemplateConfig templateConfig,
        string? pythonExe,
        int? port,
        string? notes,
        CancellationToken ct)
    {
        // 🔴 不 catch 领域异常 —— 见类注释(T6 fix round 1 / I2):
        // CreateEnvException 必须原样冒泡给 McpErrorMapper,才能拿到
        // 「ENV_CREATE_FAILED + detail.cause_code」的粗细两级错误契约。
        //
        // sourceOverride 固定传 null —— MCP 走生产路径(源码目录 + python 存在性全量校验),
        // 不开后门。
        return await _service.CreateAsync(
                name,
                templateConfig,
                pythonExe,
                port,
                notes,
                sourceOverride: null,
                ct: ct)
            .ConfigureAwait(false);
    }
}
