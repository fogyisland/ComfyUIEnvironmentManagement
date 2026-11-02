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
/// 替身不了,所以在外面包一层;本类只做两件事:
/// <b>(1)</b> 转调 <c>CreateAsync</c>;<b>(2)</b> 把领域异常翻译成 MCP 错误出口。</para>
///
/// <para><b>🔴 异常翻译(Ruling 22)</b>:<see cref="EnvCreatorService.CreateEnvException"/>
/// 自带一个细粒度原因码(ENV_NAME_INVALID / TEMPLATE_CONFIG_MISSING /
/// TEMPLATE_SOURCE_NOT_FOUND / ENV_NAME_DUPLICATE / …),本适配器把它转成
/// <see cref="ComfyUI.Manager.Mcp.McpToolException"/>,让 tool 层只面对一种错误出口;
/// 原因码原样保留在 <c>code</c> 上,AI 能据此决定要不要换名字 / 换模板 / 换端口。</para>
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
        try
        {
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
        catch (EnvCreatorService.CreateEnvException ex)
        {
            // 原因码为空(理论上不会发生)时兜底成粗粒度的 ENV_CREATE_FAILED,
            // McpToolException 拒绝空 code。
            var code = string.IsNullOrWhiteSpace(ex.Code)
                ? McpErrorMapper.EnvCreateFailed
                : ex.Code;

            var message = string.IsNullOrWhiteSpace(ex.Message)
                ? "创建环境失败"
                : ex.Message;

            throw new McpToolException(code, message);
        }
    }
}
