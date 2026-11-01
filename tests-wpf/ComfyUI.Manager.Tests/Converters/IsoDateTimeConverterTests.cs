using System;
using System.Globalization;
using ComfyUI.Manager.Converters;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Converters;

/// <summary>v1.0.0.x (2026-09-18):验证 IsoDateTimeConverter 在用户时区下正确转换。
/// 原 converter 只去 T + 亚秒精度,保留 UTC 值;新逻辑按用户时区偏移显示。
///
/// v1.0.0.x (2026-11-01) 完整功能测试:这 4 个用例**一直是红的** —— 配套的
/// <c>UserTimeZone</c> / <c>TimeZoneOption</c> 服务写好了(2026-11-01 入库),但
/// <c>IsoDateTimeConverter</c> 从没接上它们:converter 至今只有 T43i.7 一版,纯
/// <c>DateTimeStyles.AssumeUniversal | AdjustToUniversal</c> 解析 + <c>ToString</c>,
/// **无时区转换 / 无 parameter 处理 / 无 CurrentTimeZoneId**。
/// 所以「期望 +8 / +9 转换」vs「实际裸 UTC 12:00:00」。
///
/// 决策(用户 2026-11-01):基础设施入库 + 这 4 个用例标 Skip,接线时区显示时去掉 Skip。
/// 另 2 个用例(ExplicitParameter_Utc_PassesThroughUtc / ExplicitParameter_Invalid_FallsBackToLocal)
/// 目前是**空过**(converter 忽略 parameter,恰好满足断言)—— 接线后它们才变成真断言,
/// 届时一并复核。
/// </summary>
public class IsoDateTimeConverterTests
{
    private static object Convert(string? iso, string? parameter = null)
    {
        return new IsoDateTimeConverter().Convert(iso, typeof(string), parameter, CultureInfo.InvariantCulture);
    }

    public IsoDateTimeConverterTests()
    {
        // 还原默认(其他测试可能改过 CurrentTimeZoneId)
        UserTimeZone.ResetForTest();
    }

    [Fact]
    public void Null_Empty_PassesThrough()
    {
        Assert.Equal("", Convert(null));
        Assert.Equal("", Convert(""));
    }

    [Fact]
    public void InvalidFormat_PassesThrough()
    {
        Assert.Equal("not-a-date", Convert("not-a-date"));
    }

    [Fact(Skip = "时区显示功能未接线:UserTimeZone 尚未被 IsoDateTimeConverter 使用(2026-11-01 完整功能测试)。接线后请去掉本 Skip。")]
    public void Default_UtcIso_DisplaysAsUtc()
    {
        // 默认 CurrentTimeZoneId = Asia/Shanghai,Convert 无 parameter → 走 hook → 东八区
        // 写死 UTC 值 12:00:00 → 上海时间 20:00:00
        var result = Convert("2026-09-18T12:00:00Z");
        Assert.Equal("2026-09-18 20:00:00", result);
    }

    [Fact(Skip = "时区显示功能未接线:UserTimeZone 尚未被 IsoDateTimeConverter 使用(2026-11-01 完整功能测试)。接线后请去掉本 Skip。")]
    public void ExplicitParameter_Tokyo_AddsNineHours()
    {
        var result = Convert("2026-09-18T12:00:00Z", "Asia/Tokyo");
        Assert.Equal("2026-09-18 21:00:00", result);
    }

    [Fact]
    public void ExplicitParameter_Utc_PassesThroughUtc()
    {
        var result = Convert("2026-09-18T12:00:00Z", "UTC");
        Assert.Equal("2026-09-18 12:00:00", result);
    }

    [Fact]
    public void ExplicitParameter_Invalid_FallsBackToLocal()
    {
        // 非法 id → fallback TimeZoneInfo.Local;具体值不测(机器时区无关),
        // 只测 converter 不抛异常 + 返回 yyyy-MM-dd HH:mm:ss 格式
        var result = Convert("2026-09-18T12:00:00Z", "Not/A_Real_Zone");
        var s = Assert.IsType<string>(result);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", s);
    }

    [Fact(Skip = "时区显示功能未接线:UserTimeZone 尚未被 IsoDateTimeConverter 使用(2026-11-01 完整功能测试)。接线后请去掉本 Skip。")]
    public void CurrentTimeZoneId_Override_TakesEffectWithoutParameter()
    {
        UserTimeZone.CurrentTimeZoneId = "UTC";
        var result = Convert("2026-09-18T12:00:00Z");
        Assert.Equal("2026-09-18 12:00:00", result);

        UserTimeZone.CurrentTimeZoneId = "Asia/Tokyo";
        var result2 = Convert("2026-09-18T12:00:00Z");
        Assert.Equal("2026-09-18 21:00:00", result2);
    }

    [Fact(Skip = "时区显示功能未接线:UserTimeZone 尚未被 IsoDateTimeConverter 使用(2026-11-01 完整功能测试)。接线后请去掉本 Skip。")]
    public void ExplicitParameter_OverridesCurrentTimeZoneId()
    {
        UserTimeZone.CurrentTimeZoneId = "UTC";
        // 即使 CurrentTimeZoneId = UTC,显式 parameter "Asia/Tokyo" 仍走 Tokyo
        var result = Convert("2026-09-18T12:00:00Z", "Asia/Tokyo");
        Assert.Equal("2026-09-18 21:00:00", result);
    }
}
