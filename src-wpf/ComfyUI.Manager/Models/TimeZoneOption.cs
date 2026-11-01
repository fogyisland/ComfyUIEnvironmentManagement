using System;
using System.Collections.Generic;

namespace ComfyUI.Manager.Models;

/// <summary>
/// v1.0.0.x (2026-09-18):用户在 Settings 选时区。IANA ID 为存储形式
/// (跨平台 .NET 直接解析),Display 给 ComboBox 展示(用户友好),UtcOffset
/// 仅用于排序(UTC 在前,亚洲居中,美洲在后)。底层数据(SQLite / .inf /
/// GitHub API 返回的 ISO-8601)保持 UTC,VM 显示时 ConvertTime 到此处选项。
/// </summary>
/// <param name="IanaId">IANA 时区 ID,例 "Asia/Shanghai", "UTC"。存盘 / FindSystemTimeZoneById 用。</param>
/// <param name="Display">ComboBox 显示文本,例 "中国 (UTC+8)"。</param>
/// <param name="UtcOffsetMinutes">相对 UTC 的偏移(分钟),只用于排序 + 展示。不参与转换(转换走 TimeZoneInfo,自动处理 DST)。</param>
public sealed record TimeZoneOption(string IanaId, string Display, int UtcOffsetMinutes)
{
    /// <summary>
    /// v1.0.0.x (2026-09-18):常用 25 个时区选项。覆盖全球主要城市,默认 "Asia/Shanghai"
    /// (东八区)排第 1 — 用户原话"默认为东八区"。按 UTC 偏移升序:UTC → 亚洲 → 大洋洲 →
    /// 美洲 → 太平洋(负偏移在尾部)。CommonNames 取代表性城市而非 IANA id,显示更直观。
    /// </summary>
    public static IReadOnlyList<TimeZoneOption> Common { get; } = new[]
    {
        new TimeZoneOption("UTC",                "协调世界时 (UTC+0)",   0),
        new TimeZoneOption("Europe/London",      "英国 / 爱尔兰 (UTC+0)",  0),
        new TimeZoneOption("Europe/Berlin",      "德国 / 法国 / 西班牙 (UTC+1)",  60),
        new TimeZoneOption("Europe/Athens",      "希腊 / 芬兰 (UTC+2)",  120),
        new TimeZoneOption("Africa/Cairo",       "埃及 / 南非 (UTC+2)",  120),
        new TimeZoneOption("Europe/Moscow",      "俄罗斯莫斯科 (UTC+3)",  180),
        new TimeZoneOption("Asia/Tehran",        "伊朗 (UTC+3:30)",  210),
        new TimeZoneOption("Asia/Dubai",         "阿联酋迪拜 (UTC+4)",  240),
        new TimeZoneOption("Asia/Karachi",       "巴基斯坦 (UTC+5)",  300),
        new TimeZoneOption("Asia/Kolkata",       "印度 (UTC+5:30)",  330),
        new TimeZoneOption("Asia/Dhaka",         "孟加拉 (UTC+6)",  360),
        new TimeZoneOption("Asia/Bangkok",       "泰国 / 越南 (UTC+7)",  420),
        new TimeZoneOption("Asia/Shanghai",      "中国 / 新加坡 (UTC+8)",  480),
        new TimeZoneOption("Asia/Tokyo",         "日本 (UTC+9)",  540),
        new TimeZoneOption("Australia/Adelaide", "澳大利亚中部 (UTC+9:30)",  570),
        new TimeZoneOption("Australia/Sydney",   "澳大利亚东部 (UTC+10)",  600),
        new TimeZoneOption("Pacific/Guam",       "关岛 (UTC+10)",  600),
        new TimeZoneOption("Pacific/Auckland",   "新西兰 (UTC+12)",  720),
        new TimeZoneOption("Atlantic/Azores",    "亚速尔群岛 (UTC-1)",  -60),
        new TimeZoneOption("America/Sao_Paulo",  "巴西圣保罗 (UTC-3)",  -180),
        new TimeZoneOption("America/New_York",   "美国东部 (UTC-5)",  -300),
        new TimeZoneOption("America/Chicago",    "美国中部 (UTC-6)",  -360),
        new TimeZoneOption("America/Denver",     "美国山地 (UTC-7)",  -420),
        new TimeZoneOption("America/Los_Angeles","美国西部 (UTC-8)",  -480),
        new TimeZoneOption("Pacific/Honolulu",   "夏威夷 (UTC-10)",  -600),
    };

    /// <summary>默认时区(中国 / 新加坡,东八区)。用户原话"默认为东八区"。</summary>
    public const string DefaultId = "Asia/Shanghai";
}
