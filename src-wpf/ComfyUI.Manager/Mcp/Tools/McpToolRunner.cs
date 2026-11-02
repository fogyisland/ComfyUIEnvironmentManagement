using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:MCP tool 的<b>统一错误出口</b> + <b>统一 JSON 序列化约定</b>。
///
/// <para><b>为什么要有这层</b>(conventions §3 / Ruling 16):
/// tool 方法体<b>不自己写 try/catch</b> —— 每个 tool 方法把主体交给
/// <see cref="RunAsync"/>,由它统一:
/// <list type="number">
/// <item><description>正常 → 返回 body 的 JSON 字符串;</description></item>
/// <item><description>异常 → <see cref="McpErrorMapper.Map"/> → 序列化成
/// <c>{"error":{"code":"...","message":"...","detail":{...}}}</c> 返回
/// —— AI 拿到的是<b>稳定错误码 + 一句话原因</b>,而不是一坨 stack trace;</description></item>
/// <item><description><see cref="OperationCanceledException"/> <b>不吞</b> —— 取消不是错误,
/// 直接向上抛,让 SDK 走正常的取消语义。</description></item>
/// </list>
/// </para>
///
/// <para><b>铁律</b>:异常信息里绝不能出现 stack trace 或异常类型名 ——
/// 那既是内部实现细节,也会帮攻击者定位代码。<see cref="McpErrorMapper"/> 已经保证了这一点
/// (类型名只放结构化的 <c>detail</c> 字段)。</para>
/// </summary>
public static class McpToolRunner
{
    /// <summary>
    /// v1.0.0.x (2026-11-01) T4:<b>全部 MCP tool 共用的 JSON 序列化选项</b>。
    ///
    /// <para><b><see cref="JsonStringEnumConverter"/> 必须有</b> —— 返回体含
    /// <c>ModelKind</c> / <c>ModelSourceKind</c> / <c>ModelNsfwKind</c> 等枚举,
    /// 不转就输出数字(0 / 1 / 2),AI 读不懂「这是 checkpoint 还是 lora」。</para>
    ///
    /// <para><b>不需要 <c>ReferenceHandler.IgnoreCycles</c></b> —— 唯一有回指的类型
    /// (<c>ModelVersionEntry.Parent</c> → <c>ModelEntry</c>)在 <c>MarketTools</c> 里
    /// 被投影成扁平 DTO 绕开了,详见该文件的说明。</para>
    /// </summary>
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// 执行 tool 主体,统一处理异常与取消。
    /// </summary>
    /// <param name="body">tool 主体 —— 返回值就是 tool 返回给 AI 的 JSON 文本。</param>
    /// <param name="ct">
    /// 取消令牌。已取消时抛 <see cref="OperationCanceledException"/>(直接向上抛,
    /// <b>不</b>转成错误 envelope —— 取消不是错误)。
    /// </param>
    /// <returns>
    /// 正常 → <paramref name="body"/> 的返回值;
    /// 异常 → 结构化错误 envelope 的 JSON 文本。
    /// </returns>
    public static async Task<string> RunAsync(Func<Task<string>> body, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        try
        {
            // fix round 1 / #3:此前 ct 形参收了却完全没用 —— 取消请求根本不会中断
            // tool。在入口处显式检查一次,取消语义才有意义。
            ct.ThrowIfCancellationRequested();

            return await body().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消不是错误 —— 吞掉它会让 SDK 把「用户主动取消」误报成「tool 失败」。
            throw;
        }
        catch (Exception ex)
        {
            var error = McpErrorMapper.Map(ex);
            return JsonSerializer.Serialize(
                new McpToolErrorEnvelope(
                    new McpToolErrorBody(error.Code, error.Message, error.Detail)),
                JsonOpts);
        }
    }
}

/// <summary>
/// v1.0.0.x (2026-11-01) T4:tool 失败时的 <b>对外 JSON 形状</b>。
///
/// <para>约定(conventions §3):<c>{"error":{"code":"...","message":"...","detail":{...}}}</c>。
/// 字段名用<b>显式 <see cref="JsonPropertyNameAttribute"/></b> 写死 —— 不依赖
/// <c>PropertyNamingPolicy</c>,免得以后有人改了全局命名策略就把对外契约改了。
/// </para>
/// </summary>
/// <param name="Error">错误体。</param>
public sealed record McpToolErrorEnvelope(
    [property: JsonPropertyName("error")] McpToolErrorBody Error);

/// <summary>
/// v1.0.0.x (2026-11-01) T4:错误体的对外 JSON 形状。
///
/// <para><b>🔴 fix round 1 / T6-I4</b>:本 record 原先<b>漏了 <c>Detail</c> 的
/// <see cref="JsonPropertyNameAttribute"/></b>(只有 <see cref="JsonIgnoreAttribute"/>)——
/// <c>JsonIgnore</c> 只管「要不要输出」,不管「叫什么名字」⇒ 序列化出来的键是 CLR 名
/// <c>"Detail"</c>(大写 D),与 spec §3 的 <c>"detail"</c> 不符。
/// 同一个 record 里 <c>Code</c> / <c>Message</c> 写了 <c>JsonPropertyName</c> ⇒ 它们是对的
/// —— <b>正因为三个属性写法不一致,这条缺陷在 T4 / T5 阶段一直没被发现</b>(那两个 task
/// 没有断言 JSON 键名的测试)。T6 的
/// <c>EnvCreateAsync_CreationFailure_ReturnsEnvCreateFailed_WithCauseCode</c> 第一次
/// 读这个键,把它打了出来。
/// ⇒ <b>教训:同一 record 的对外属性要么全写 <c>JsonPropertyName</c>,要么全不写;
/// 混着写就是埋雷。</b>回归网见 <c>McpToolRunnerTests</c>。</para>
/// </summary>
/// <param name="Code">稳定错误码(见 <see cref="McpErrorMapper"/> 的常量)。</param>
/// <param name="Message">人类可读的一句话原因(不含堆栈、不含异常类型名)。</param>
/// <param name="Detail">可选的结构化附加信息;null 时不输出该字段。</param>
public sealed record McpToolErrorBody(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("detail")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, string>? Detail);
