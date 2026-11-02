using System;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Services;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Mcp.Tools.Adapters;

/// <summary>
/// v1.0.0.x (2026-11-02) T9:<see cref="EnvDeleterService"/> ⇒ <see cref="IEnvDeleter"/>
/// 的<b>薄适配器</b>(Ruling 17 / 88)。
///
/// <para><b>生产类一行不改</b> —— <c>EnvDeleterService</c> 是 <c>public sealed class</c>,
/// 替身不了,所以在外面包一层;本类只做一件事:<b>转调</b> <c>DeleteAsync</c>。</para>
///
/// <para><b>🔴 异常一律不 catch(Ruling 41)</b>:
/// <see cref="EnvDeleterService.DeleteException"/> 自带细粒度原因码
/// (DELETE_DIR_FAILED / DELETE_DB_FAILED),而 <c>McpErrorMapper</c> <b>已经</b>为它写好了
/// 专属分支:<c>code = ENV_DELETE_FAILED</c> + <c>detail.cause_code</c>
/// ⇒ <b>原样冒泡</b>,让 <c>McpToolRunner.RunAsync</c> → <c>McpErrorMapper.Map</c> 处理。
/// 适配器若抢先 catch 并转成 <c>McpToolException(ex.Code, …)</c>,那条分支就变成死代码,
/// 且 code 从「稳定常量集」退化成开放领域码集。</para>
/// </summary>
public sealed class EnvDeleterAdapter : IEnvDeleter
{
    private readonly EnvDeleterService _service;

    /// <summary>构造适配器。</summary>
    /// <param name="service">真实的环境删除服务(T12 用<b>同一个实例</b>注入)。</param>
    public EnvDeleterAdapter(EnvDeleterService service)
        => _service = service ?? throw new ArgumentNullException(nameof(service));

    /// <inheritdoc />
    public Task DeleteAsync(Environment env, CancellationToken ct)
    {
        if (env is null)
        {
            throw new ArgumentNullException(nameof(env));
        }

        // 🔴 不 catch 领域异常 —— 见类注释:DeleteException 必须原样冒泡给
        // McpErrorMapper,才能拿到「ENV_DELETE_FAILED + detail.cause_code」的
        // 粗细两级错误契约。
        return _service.DeleteAsync(env, ct);
    }
}
