using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Mcp.Tools.Ports;

/// <summary>
/// v1.0.0.x (2026-11-02) T9:<b>批量更新端口</b>(Ruling 17 / 88 / 89)。
///
/// <para><b>为什么需要端口</b>:<see cref="Services.BulkUpdateOrchestrator"/> 是
/// <c>public sealed class</c> 且 <c>StartAsync</c> 非 <c>virtual</c>
/// ⇒ 替身不了。而它<b>真跑 git pull</b>(要联网、要装 git)
/// ⇒ 测试绝不能真跑。
/// ⇒ 生产类<b>一行不改</b>,在外面包一层窄接口 + 薄适配器,测试里用手写 fake。</para>
///
/// <para><b>🔴 为什么 job 用 DTO 而不是值元组</b>(Ruling 89):
/// 服务层的签名是
/// <c>IReadOnlyList<(string EnvId, BulkUpdateTargetKind TargetKind, string? NodeId)></c>,
/// 但那个<b>枚举不能直接进 JSON schema</b> —— MCP SDK 生成 schema 时用的是
/// 它自己的 serializer options,<b>不是</b> <c>McpToolRunner.JsonOpts</c>
/// ⇒ 枚举会变成<b>整数</b>(0/1/2),AI 完全猜不出哪个是哪个。
/// ⇒ 对外契约用<b>小写字符串</b> + tool 层显式映射,不让 AI 猜大小写、
/// 也不把枚举名当契约。</para>
/// </summary>
public interface IBulkUpdater
{
    /// <summary>
    /// 跑一次批量更新(串行 git pull)。
    /// </summary>
    /// <param name="jobs">要更新的目标列表(非空)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="log">可选的进度回调;MCP 侧传 null(没有 UI 面板)。</param>
    /// <returns>本次批量更新的汇总。</returns>
    /// <exception cref="ComfyUI.Manager.Mcp.McpToolException">
    /// mapper 没有专门分支、且实现方需要补充业务上下文时抛出。
    /// </exception>
    Task<BulkUpdateSummary> StartAsync(
        IReadOnlyList<BulkUpdateJob> jobs,
        CancellationToken ct = default,
        IProgress<string>? log = null);
}

/// <summary>
/// v1.0.0.x (2026-11-02) T9:批量更新的<b>单个 job</b>(对外 DTO)。
///
/// <para><b>🔴 三个字段全是字符串</b>(Ruling 89)—— <c>targetKind</c> 不用枚举,
/// 因为 MCP SDK 生成的 JSON schema 里枚举会变成整数,AI 猜不出语义。
/// 合法取值:<c>comfyui</c> / <c>comfyui_manager</c> / <c>node</c>。</para>
///
/// <para><b>🔴 字段名是 camelCase(<c>envId</c> / <c>targetKind</c> / <c>nodeId</c>),
/// 不是 snake_case</b> —— 这是 2026-11-02 实测出来的:
/// MCP SDK 2.3.0 生成 schema 与绑定入参时用的是<b>它自己的</b> serializer options,
/// <b>不是</b> <c>McpToolRunner.JsonOpts</c>;
/// 而记录上的 <c>[JsonPropertyName(...)]</c> <b>只影响输出序列化</b>,
/// <b>不影响 schema,也不影响入参绑定</b>。
/// 实测(见 <c>McpToolSchemaProbeTests.Probe_DtoArrayItem_WireFormatIsCamelCase_AndSnakeCaseSilentlyFails</c>):
/// 发 <c>{"envId":"e1"}</c> 能绑上,发 <c>{"env_id":"e1"}</c> <b>静默绑不上</b>(字段全 null,不报错)。
/// ⇒ 这里<b>刻意不加</b> <c>JsonPropertyName</c> —— 加了反而会让人误以为
/// 对外契约是 snake_case,而真正的对外契约由 schema 决定。</para>
/// </summary>
/// <param name="EnvId">环境 id(schema 里叫 <c>envId</c>)。</param>
/// <param name="TargetKind">目标种类(schema 里叫 <c>targetKind</c>):<c>comfyui</c> / <c>comfyui_manager</c> / <c>node</c>。</param>
/// <param name="NodeId">节点 id(schema 里叫 <c>nodeId</c>);<b>仅</b> <c>targetKind = "node"</c> 时有意义,其余传 null。</param>
public sealed record BulkUpdateJob(
    string EnvId,
    string TargetKind,
    string? NodeId);
