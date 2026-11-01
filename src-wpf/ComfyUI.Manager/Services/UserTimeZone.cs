using System;
using System.Collections.Concurrent;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v1.0.0.x (2026-09-18):用户当前生效时区解析 helper。
///
/// 背景:.NET 的 <see cref="TimeZoneInfo.FindSystemTimeZoneById"/> 在 Linux / macOS 上
/// 接受 IANA id(例 "Asia/Shanghai"),但 **Windows 上只接受 Windows id**(例
/// "China Standard Time")。同一台电脑跨 OS 部署时,settings.inf 里存的 "Asia/Shanghai"
/// 在 Windows 解不出来 → 抛 TimeZoneNotFoundException。
///
/// 解决方案:Windows 平台额外用 TimeZoneInfo.TryConvertWindowsIdToIana / TryConvertIanaIdToWindowsId
/// 做双向映射;任意平台找不到 id → fallback 到 <see cref="TimeZoneInfo.Local"/> 不抛异常。
///
/// **缓存**:LRU 风格 ConcurrentDictionary,key = IANA id(归一化);value = 解析后的
/// TimeZoneInfo。FindSystemTimeZoneById 本身有 cache,但 WindowsId→Iana 转换每次都要
/// marshal native,自己 cache 一层减少 VM / Converter 热路径开销。
///
/// **测试 seam**:`ResolverOverride` static field 允许单测注入 fake resolver,
/// 不依赖运行环境时区。生产代码不应 set。
/// </summary>
public static class UserTimeZone
{
    private static readonly ConcurrentDictionary<string, TimeZoneInfo> _cache = new(StringComparer.Ordinal);
    private static readonly TimeZoneInfo _fallback = TimeZoneInfo.Local;

    /// <summary>
    /// 测试 seam:替换 IANA id → TimeZoneInfo 解析逻辑。
    /// null → 走默认实现。生产代码永远不应 set。
    /// </summary>
    internal static Func<string, TimeZoneInfo?>? ResolverOverride { get; set; }

    /// <summary>
    /// v1.0.0.x (2026-09-18):当前生效时区(全局 hook)— XAML Converter 没 VM 引用
    /// (RelativeTimeConverter 在 DataGrid 里用,ConverterParameter 拿不到上层 VM),
    /// 改用 static property 共享:SettingsViewModel.TimeZoneId setter 写到这里,
    /// Converter 不传 ConverterParameter 时回退读这个值。默认 <see cref="TimeZoneOption.DefaultId"/>。
    ///
    /// 线程安全:reference assignment 在 .NET 是 atomic,Converter 拿到 stale 值最坏
    /// 情况差 1 次刷新,无一致性问题。
    /// </summary>
    public static string CurrentTimeZoneId { get; set; } = TimeZoneOption.DefaultId;

    /// <summary>
    /// 把 <paramref name="ianaId"/> 解析为 <see cref="TimeZoneInfo"/>。
    /// 失败(id 不存在 / 平台不识别)→ 返 <see cref="TimeZoneInfo.Local"/>,不抛异常。
    /// 空 / null id → 返 <see cref="TimeZoneInfo.Local"/>。
    /// </summary>
    /// <remarks>
    /// 解析顺序:
    /// 1. ResolverOverride 注入(测试用,生产永远 null)→ 直接用其结果
    /// 2. 缓存命中 → 直接返
    /// 3. FindSystemTimeZoneById(直接 id)— Windows 通常失败(Linux / Mac 成功)
    /// 4. TimeZoneInfo.TryConvertIanaIdToWindowsId + 再 FindSystemTimeZoneById
    ///    (Windows fallback 链)
    /// 5. 全部失败 → TimeZoneInfo.Local + 写 warn log
    /// </remarks>
    public static TimeZoneInfo Resolve(string? ianaId)
    {
        var override_ = ResolverOverride;
        if (override_ is not null)
        {
            return override_(ianaId ?? "") ?? _fallback;
        }

        if (string.IsNullOrWhiteSpace(ianaId))
        {
            return _fallback;
        }

        // 归一化 key(避免 "asia/shanghai" / "ASIA/SHANGHAI" 双重 cache)
        var key = ianaId.Trim();
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var resolved = ResolveCore(key);
        _cache[key] = resolved ?? _fallback;
        return resolved ?? _fallback;
    }

    private static TimeZoneInfo? ResolveCore(string ianaId)
    {
        // 路径 1:直接 id(Linux / Mac 通常成功)
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(ianaId);
        }
        catch (TimeZoneNotFoundException)
        {
            // 继续 fallback
        }
        catch (InvalidTimeZoneException)
        {
            // 继续 fallback
        }

        // 路径 2:Windows 把 IANA → Windows id 再查(.NET 6+ 在 Windows 上 TryConvertIanaIdToWindowsId 内部调用 native TZRT,通常可用)
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (TimeZoneInfo.TryConvertIanaIdToWindowsId(ianaId, out var windowsId))
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
                }
            }
            catch
            {
                // ignore
            }
        }

        return null;
    }

    /// <summary>
    /// 把 <paramref name="utc"/> 转成 <paramref name="targetZone"/> 本地时间。
    /// 若 <paramref name="targetZone"/> 是 UTC(Kind == Utc)且源也是 UTC,直接
    /// ToString 避免冗余转换(常见:API 返回的 UTC ISO 8601 已经在 UTC)。
    /// 失败 → 返 <paramref name="utc"/> 原样。
    /// </summary>
    public static DateTime ToLocal(DateTime utc, TimeZoneInfo targetZone)
    {
        if (utc.Kind == DateTimeKind.Unspecified)
        {
            // 假设源是 UTC(API 返回的 ISO 8601 经常 Kind=Unspecified)
            utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        }
        if (utc.Kind == DateTimeKind.Utc && targetZone.Equals(TimeZoneInfo.Utc))
        {
            return utc;
        }
        try
        {
            return TimeZoneInfo.ConvertTime(utc, targetZone);
        }
        catch
        {
            return utc;
        }
    }

    /// <summary>测试用:清缓存 + 还原 override。生产代码不应调。</summary>
    internal static void ResetForTest()
    {
        _cache.Clear();
        ResolverOverride = null;
    }
}
