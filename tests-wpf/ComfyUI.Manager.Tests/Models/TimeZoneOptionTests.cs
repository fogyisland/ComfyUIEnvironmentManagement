using System.Linq;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

/// <summary>v1.0.0.x (2026-09-18):验证 25 个常用时区覆盖,默认东八区,IANA id 唯一。</summary>
public class TimeZoneOptionTests
{
    [Fact]
    public void Default_IsAsiaShanghai()
    {
        Assert.Equal("Asia/Shanghai", TimeZoneOption.DefaultId);
    }

    [Fact]
    public void Common_HasAtLeast20Options()
    {
        // 25 个常用时区,实际只有 25;至少 20 是 sanity check(若未来删减失败时 prompt 开发者)
        Assert.True(TimeZoneOption.Common.Count >= 20,
            $"只配置了 {TimeZoneOption.Common.Count} 个时区,ComboBox 太单薄");
    }

    [Fact]
    public void Common_ContainsDefault()
    {
        Assert.Contains(TimeZoneOption.Common, t => t.IanaId == TimeZoneOption.DefaultId);
    }

    [Fact]
    public void Common_IanaIds_AreUnique()
    {
        var ids = TimeZoneOption.Common.Select(t => t.IanaId).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void Common_HasUtc()
    {
        Assert.Contains(TimeZoneOption.Common, t => t.IanaId == "UTC");
    }

    [Fact]
    public void Common_DisplaysContainUtcOffset()
    {
        // 防御性:每个 Display 应包含 "UTC" 字符(可读性)
        foreach (var tz in TimeZoneOption.Common)
        {
            Assert.Contains("UTC", tz.Display);
        }
    }
}
