using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T6 fix round 1 / I4:<see cref="McpToolRunner"/> 的
/// <b>对外 JSON envelope 契约</b>。
///
/// <para><b>为什么要有这个文件</b>:T4 交付了 <see cref="McpToolRunner"/> 与错误 envelope
/// (<c>{"error":{"code":...,"message":...,"detail":{...}}}</c>),但<b>没有配套的测试文件</b> ——
/// <c>McpErrorMapperTests</c> 只断言映射出来的 <c>McpError</c> <b>对象</b>
/// (Code / Message / Detail <b>字典</b>),<b>从没断言过序列化后的 JSON 键名</b>。
/// ⇒ <c>McpToolErrorBody.Detail</c> 漏写 <c>[property: JsonPropertyName("detail")]</c>,
/// 序列化出来是 CLR 名 <c>"Detail"</c>(大写 D),与 spec §3 的 <c>"detail"</c> 不符 ——
/// 这个缺陷在 T4 / T5 两个 task 里都<b>没被发现</b>,直到 T6 的
/// <c>EnvCreateAsync_CreationFailure_ReturnsEnvCreateFailed_WithCauseCode</c>
/// 第一次真的去读这个键才暴露。</para>
///
/// <para>本文件把 envelope 的<b>键名、字典键、缺省行为、取消语义</b>全部钉死。</para>
/// </summary>
public sealed class McpToolRunnerTests
{
    // —— envelope 键名 ————————————————————————————————————————————————

    /// <summary>
    /// 错误 envelope 的三个键必须<b>全小写</b>:<c>code</c> / <c>message</c> / <c>detail</c>。
    ///
    /// <para>🔴 这条断言就是为了钉住旧缺陷:<c>Detail</c> 属性当时漏了
    /// <c>JsonPropertyName</c> ⇒ 键是 <c>"Detail"</c>。同一个 record 里
    /// <c>Code</c> / <c>Message</c> 写了、第三个忘了写 —— 混着写就是埋雷。</para>
    /// </summary>
    [Fact]
    public async Task RunAsync_Error_UsesLowercaseJsonKeys()
    {
        var json = await McpToolRunner.RunAsync(
            () => Task.FromException<string>(new InvalidOperationException("boom")));

        using var doc = JsonDocument.Parse(json);

        // 根对象只有一个 error 字段。
        Assert.Equal(new[] { "error" }, PropertyNames(doc.RootElement));

        var error = doc.RootElement.GetProperty("error");
        var names = PropertyNames(error);

        Assert.Contains("code", names);
        Assert.Contains("message", names);
        Assert.Contains("detail", names);

        // 显式点名 CLR 名 —— 旧缺陷就是这里出的("Detail" 大写 D)。
        Assert.DoesNotContain("Code", names);
        Assert.DoesNotContain("Message", names);
        Assert.DoesNotContain("Detail", names);

        // 通用规则:对外 JSON 的键名一律全小写(新加字段自动受这条约束)。
        Assert.All(names, name => Assert.Equal(name.ToLowerInvariant(), name));
    }

    /// <summary>
    /// <c>detail</c> 字典里的键必须<b>原样保留</b>(<c>cause_code</c> 不能变成 <c>causeCode</c>)。
    ///
    /// <para>AI 读的是键名,不是值 —— 键名被任何 naming policy 改写,等于悄悄换了契约。</para>
    /// </summary>
    [Fact]
    public async Task RunAsync_Error_DetailKeys_ArePreservedVerbatim()
    {
        var json = await McpToolRunner.RunAsync(
            () => Task.FromException<string>(
                new EnvCreatorService.CreateEnvException("ENV_NAME_DUPLICATE", "环境名已存在")));

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");

        Assert.True(
            error.TryGetProperty("detail", out var detail),
            $"错误 envelope 里没有 detail 字段:{json}");
        Assert.True(
            detail.TryGetProperty("cause_code", out var cause),
            $"detail 里没有 cause_code 字段:{json}");
        Assert.Equal("ENV_NAME_DUPLICATE", cause.GetString());

        // 字典键不受 naming policy 影响 —— 不能被改成 camelCase。
        Assert.False(detail.TryGetProperty("causeCode", out _), $"detail 键被改写了:{json}");
    }

    /// <summary>
    /// 没有附加信息时,<b>整个 <c>detail</c> 字段都不出现</b>(不是输出 <c>"detail": null</c>)。
    /// </summary>
    [Fact]
    public async Task RunAsync_Error_WithoutDetail_OmitsDetailField()
    {
        var json = await McpToolRunner.RunAsync(
            () => Task.FromException<string>(
                new McpToolException(McpErrorMapper.EnvNotFound, "环境 xyz 不存在")));

        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");

        Assert.False(error.TryGetProperty("detail", out _), $"detail 不该出现:{json}");
        Assert.Equal(McpErrorMapper.EnvNotFound, error.GetProperty("code").GetString());
    }

    // —— 正常路径 ————————————————————————————————————————————————————

    /// <summary>正常返回时,body <b>原样</b>返回(runner 不碰内容)。</summary>
    [Fact]
    public async Task RunAsync_Success_ReturnsBodyVerbatim()
    {
        const string body = "{\"ok\":true}";

        var json = await McpToolRunner.RunAsync(() => Task.FromResult(body));

        Assert.Equal(body, json);
    }

    // —— 取消语义 ————————————————————————————————————————————————————

    /// <summary>入口处已取消 ⇒ 抛 <see cref="OperationCanceledException"/>,<b>不走错误 envelope</b>。</summary>
    [Fact]
    public async Task RunAsync_AlreadyCancelled_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => McpToolRunner.RunAsync(() => Task.FromResult("never"), cts.Token));
    }

    /// <summary>
    /// body 内部抛 <see cref="OperationCanceledException"/> ⇒ <b>原样上抛</b>,
    /// 不被转成错误 envelope —— 取消不是错误(Ruling 16)。
    /// </summary>
    [Fact]
    public async Task RunAsync_BodyThrowsOperationCanceled_RethrowsInsteadOfErrorEnvelope()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => McpToolRunner.RunAsync(
                () => Task.FromCanceled<string>(new CancellationToken(canceled: true))));
    }

    // —— 参数校验 ————————————————————————————————————————————————————

    /// <summary>body 为 null ⇒ <see cref="ArgumentNullException"/>(不留静默通过)。</summary>
    [Fact]
    public async Task RunAsync_NullBody_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => McpToolRunner.RunAsync(null!));
    }

    // —— 辅助 ————————————————————————————————————————————————————————

    /// <summary>取一个 JSON 对象的属性名列表(按出现顺序)。</summary>
    private static List<string> PropertyNames(JsonElement element)
    {
        var names = new List<string>();
        foreach (var property in element.EnumerateObject())
        {
            names.Add(property.Name);
        }

        return names;
    }
}
