using System;
using ComfyUI.Manager.Mcp;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// MCP 监听端口边界:<b>「唯一真源」与实际执行者的一致性</b>测试。
///
/// <para><c>McpPortRange</c> 存在的理由(见其文档注释)是:<c>McpServerHost</c> 的构造器
/// 硬编码了 <c>if (port is &lt; 1024 or &gt; 65535) throw</c>(host 在 never-touch 清单里),
/// 而 <c>SettingsViewModel</c> 要用<b>同一套边界</b>做用户友好的前置校验 ——
/// 两边共用常量才不会「UI 说合法、host 起不来」。</para>
///
/// <para>但<b>没有任何测试钉住这两边不许漂移</b>:改了一边,另一边悄悄过期,用户就看到
/// 「设置里能填、点启动就报错」。本文件用<b>行为对比</b>(而不是复述常量)把两者焊在一起:
/// 对一批探针端口,比较「<c>McpPortRange.IsValid</c> 的判定」与「host 构造器是否接受」,
/// 必须完全一致 —— 谁改了边界而另一边没跟上,这条立刻红。</para>
/// </summary>
public class McpPortRangeContractTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(80)]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(17890)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(70000)]
    public void HostAcceptance_AgreesWithMcpPortRange(int port)
    {
        bool hostAccepted;
        try
        {
            _ = new McpServerHost(port, "test-token", null);
            hostAccepted = true;
        }
        catch (ArgumentOutOfRangeException)
        {
            hostAccepted = false;
        }

        Assert.Equal(McpPortRange.IsValid(port), hostAccepted);
    }

    [Fact]
    public void HostRejection_MessageTellsUserTheLegalRange()
    {
        // 报错要可执行:用户得从消息里直接知道合法范围,而不是只看到 "越界"
        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => new McpServerHost(80, "test-token", null));
        Assert.Contains("1024-65535", ex.Message);
    }

    [Fact]
    public void PortRange_IsClosedInterval()
    {
        Assert.Equal(1024, McpPortRange.Min);
        Assert.Equal(65535, McpPortRange.Max);

        Assert.True(McpPortRange.IsValid(1024));
        Assert.True(McpPortRange.IsValid(65535));
        Assert.False(McpPortRange.IsValid(1023));
        Assert.False(McpPortRange.IsValid(65536));
        Assert.False(McpPortRange.IsValid(0));
        Assert.False(McpPortRange.IsValid(-1));
    }

    [Fact]
    public void Describe_MatchesConstants()
    {
        // 状态文本用的是 Describe(),它必须跟常量一致,否则界面会显示过期范围
        Assert.Equal($"{McpPortRange.Min}-{McpPortRange.Max}", McpPortRange.Describe());
        Assert.Equal("1024-65535", McpPortRange.Describe());
    }
}
