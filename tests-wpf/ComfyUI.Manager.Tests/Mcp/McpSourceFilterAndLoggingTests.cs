using System;
using System.IO;
using System.Linq;
using System.Reflection;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// MCP 层的两个「对外契约」:<b>模型来源筛选枚举</b>与<b>日志出口适配器</b>。
///
/// <para>① <c>ModelSourceFilter</c> 是给 AI 用的 tool 参数类型。它必须<b>只列真来源</b>:
/// 领域枚举 <c>ModelSourceKind</c> 带一个哨兵值 <c>Unknown = 3</c>(解析不出来的内部标记),
/// 一旦把它混进对外枚举,SDK 生成的 JSON schema 会允许 AI 传 "Unknown" ⇒ 匹配不到任何来源
/// ⇒ <b>静默返回空数组</b>(AI 以为「没搜到」,实际是参数非法)。</para>
///
/// <para>② <c>AppLoggerSink</c> 是 MCP 层唯一的日志出口。它必须把消息<b>原样</b>转发到
/// <c>AppLogger</c> 并统一打上 <c>MCP</c> subsystem;token 绝不能进日志,适配器不做任何拼接。</para>
/// </summary>
public class McpSourceFilterAndLoggingTests : IDisposable
{
    private readonly string _tempDir;

    public McpSourceFilterAndLoggingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "mcp-sink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { /* 清理失败不影响断言结论 */ }
    }

    // ── ModelSourceFilter ───────────────────────────────────────────────────

    [Fact]
    public void PublicFilterEnum_ListsExactlyTheThreeRealSources()
    {
        var names = Enum.GetNames(typeof(ModelSourceFilter));

        Assert.Equal(new[] { "CivitAi", "HuggingFace", "ModelScope" }, names);
        // 哨兵值绝不能出现在对外枚举里(否则 AI 能传 "Unknown" 拿到空结果)
        Assert.DoesNotContain("Unknown", names);
    }

    [Fact]
    public void EveryPublicFilterValue_MapsToADistinctRealDomainKind()
    {
        foreach (var name in Enum.GetNames(typeof(ModelSourceFilter)))
        {
            var filter = (ModelSourceFilter)Enum.Parse(typeof(ModelSourceFilter), name);
            var kind = InvokeToModelSourceKind(filter);

            Assert.NotNull(kind);
            Assert.NotEqual(ModelSourceKind.Unknown, kind!.Value);
        }

        var kinds = Enum.GetNames(typeof(ModelSourceFilter))
            .Select(n => InvokeToModelSourceKind((ModelSourceFilter)Enum.Parse(typeof(ModelSourceFilter), n)))
            .Select(k => k!.Value)
            .ToList();
        Assert.Equal(kinds.Count, kinds.Distinct().Count());   // 三个来源不能映射到同一个 kind
    }

    [Fact]
    public void NullFilter_MeansNoFiltering()
    {
        Assert.Null(InvokeToModelSourceKind(null));
    }

    [Fact]
    public void UnknownFilterValue_ThrowsWithActionableMessage()
    {
        // 辅助方法会把 TargetInvocationException 拆开,这里直接断言内层异常
        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => InvokeToModelSourceKind((ModelSourceFilter)99));
        // 报错要可执行:得告诉调用方只接受哪几个值
        Assert.Contains("CivitAi", ex.Message);
        Assert.Contains("HuggingFace", ex.Message);
        Assert.Contains("ModelScope", ex.Message);
    }

    // ── AppLoggerSink ──────────────────────────────────────────────────────

    [Fact]
    public void Sink_NullLogger_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new AppLoggerSink(null!));
    }

    [Fact]
    public void Sink_Info_ForwardsMessageVerbatimUnderMcpSubsystem()
    {
        using var logger = new AppLogger(_tempDir, _tempDir);
        var sink = new AppLoggerSink(logger);

        sink.Info("server started on 17890");

        var lines = logger.ReadLines();
        var line = Assert.Single(lines.Where(l => l.Contains("server started on 17890")));
        Assert.Contains("INFO", line);
        Assert.Contains(McpServerHost.LogSubsystem, line);
    }

    [Fact]
    public void Sink_Warn_ForwardsMessageVerbatimUnderMcpSubsystem()
    {
        using var logger = new AppLogger(_tempDir, _tempDir);
        var sink = new AppLoggerSink(logger);

        sink.Warn("port 17890 already in use");

        var lines = logger.ReadLines();
        var line = Assert.Single(lines.Where(l => l.Contains("port 17890 already in use")));
        Assert.Contains("WARN", line);
        Assert.Contains(McpServerHost.LogSubsystem, line);
    }

    [Fact]
    public void Sink_DoesNotRewriteTheMessage()
    {
        using var logger = new AppLogger(_tempDir, _tempDir);
        var sink = new AppLoggerSink(logger);

        const string raw = "token=abc123 payload=xyz";
        sink.Info(raw);

        var line = Assert.Single(logger.ReadLines().Where(l => l.Contains("payload=xyz")));
        // 原样转发:不能被截断、替换或改写
        Assert.Contains(raw, line);
    }

    [Fact]
    public void Sink_Subsystem_IsTheSharedMcpConstant()
    {
        // subsystem 常量必须还是 "MCP" —— grep 日志文件时靠它
        Assert.Equal("MCP", McpServerHost.LogSubsystem);
    }

    // ── 反射辅助(私有静态映射方法) ─────────────────────────────────────────

    private static ModelSourceKind? InvokeToModelSourceKind(ModelSourceFilter? filter)
    {
        var method = typeof(MarketTools).GetMethod(
            "ToModelSourceKind", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);   // 方法被改名/删掉时必须红,而不是静默通过
        try
        {
            return (ModelSourceKind?)method!.Invoke(null, new object?[] { filter });
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }
}
