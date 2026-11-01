using System;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>v1.0.0.x (2026-09-18):覆盖 IANA id → TimeZoneInfo 解析 + 跨平台 Windows id 映射。
/// 重点验证:默认东八区、UTC、非法 id fallback、UTC/Local 转换正确性、缓存幂等。</summary>
public class UserTimeZoneTests
{
    public UserTimeZoneTests()
    {
        // 每个测试前清状态,避免上一测试污染 CurrentTimeZoneId
        UserTimeZone.ResetForTest();
        UserTimeZone.CurrentTimeZoneId = "Asia/Shanghai";  // 默认
    }

    [Fact]
    public void Resolve_DefaultEastEight_IsAsiaShanghai()
    {
        var zone = UserTimeZone.Resolve("Asia/Shanghai");
        Assert.NotNull(zone);
        Assert.Equal(8, zone.GetUtcOffset(DateTime.UtcNow).TotalHours);
    }

    [Fact]
    public void Resolve_Utc_ReturnsUtcZone()
    {
        var zone = UserTimeZone.Resolve("UTC");
        Assert.Equal(TimeSpan.Zero, zone.BaseUtcOffset);
    }

    [Fact]
    public void Resolve_EmptyId_FallsBackToLocal()
    {
        var zone = UserTimeZone.Resolve("");
        Assert.Same(TimeZoneInfo.Local, zone);
    }

    [Fact]
    public void Resolve_NullId_FallsBackToLocal()
    {
        var zone = UserTimeZone.Resolve(null);
        Assert.Same(TimeZoneInfo.Local, zone);
    }

    [Fact]
    public void Resolve_InvalidId_FallsBackToLocal()
    {
        var zone = UserTimeZone.Resolve("Not/A_Real_Zone_12345");
        Assert.Same(TimeZoneInfo.Local, zone);
    }

    [Fact]
    public void Resolve_RepeatedCall_ReturnsCachedInstance()
    {
        var first = UserTimeZone.Resolve("Asia/Shanghai");
        var second = UserTimeZone.Resolve("Asia/Shanghai");
        Assert.Same(first, second);
    }

    [Fact]
    public void Resolve_TokyoOffset_IsNineHours()
    {
        var zone = UserTimeZone.Resolve("Asia/Tokyo");
        Assert.Equal(9, zone.GetUtcOffset(DateTime.UtcNow).TotalHours);
    }

    [Fact]
    public void Resolve_Override_RespectsTestSeam()
    {
        var custom = TimeZoneInfo.CreateCustomTimeZone("X", TimeSpan.FromHours(7), "X", "X");
        UserTimeZone.ResolverOverride = _ => custom;
        try
        {
            Assert.Same(custom, UserTimeZone.Resolve("anything"));
        }
        finally
        {
            UserTimeZone.ResolverOverride = null;
        }
    }

    [Fact]
    public void ToLocal_UtcSource_TokyoZone_AddsNineHours()
    {
        var utc = new DateTime(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);
        var tokyo = UserTimeZone.Resolve("Asia/Tokyo");
        var local = UserTimeZone.ToLocal(utc, tokyo);
        Assert.Equal(new DateTime(2026, 9, 18, 21, 0, 0), local);
    }

    [Fact]
    public void ToLocal_UtcSource_ShanghaiZone_AddsEightHours()
    {
        var utc = new DateTime(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);
        var shanghai = UserTimeZone.Resolve("Asia/Shanghai");
        var local = UserTimeZone.ToLocal(utc, shanghai);
        Assert.Equal(new DateTime(2026, 9, 18, 20, 0, 0), local);
    }

    [Fact]
    public void ToLocal_UnspecifiedKind_TreatedAsUtc()
    {
        var unspecified = new DateTime(2026, 9, 18, 12, 0, 0, DateTimeKind.Unspecified);
        var tokyo = UserTimeZone.Resolve("Asia/Tokyo");
        var local = UserTimeZone.ToLocal(unspecified, tokyo);
        Assert.Equal(new DateTime(2026, 9, 18, 21, 0, 0), local);
    }

    [Fact]
    public void ToLocal_UtcSourceUtcZone_ReturnsSameValue()
    {
        var utc = new DateTime(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc);
        var local = UserTimeZone.ToLocal(utc, TimeZoneInfo.Utc);
        Assert.Equal(utc, local);
    }
}
