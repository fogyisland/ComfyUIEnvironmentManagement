using System;
using System.Globalization;
using System.Resources;
using System.Threading;

namespace ComfyUI.Manager.Services;

/// <summary>
/// 统一应用 UI 语言文化到当前线程与默认线程，并提供集中式 ResourceManager 查询入口。
/// 支持 "zh_CN" / "zh-CN" 与 "en_US" / "en-US"，未知值回退到 "zh-CN"。
/// </summary>
public static class LocalizationService
{
    private static readonly ResourceManager StringsResources = new(
        "ComfyUI.Manager.Resources.Strings",
        typeof(LocalizationService).Assembly);

    public static CultureInfo ResolveCulture(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return CultureInfo.GetCultureInfo("zh-CN");

        var normalized = language.Trim().Replace('_', '-');
        if (normalized.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return CultureInfo.GetCultureInfo("en-US");
        if (normalized.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return CultureInfo.GetCultureInfo("zh-CN");

        try { return CultureInfo.GetCultureInfo(normalized); }
        catch (CultureNotFoundException) { return CultureInfo.GetCultureInfo("zh-CN"); }
    }

    public static CultureInfo Apply(string? language)
    {
        var culture = ResolveCulture(language);
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        return culture;
    }

    public static string GetString(string key, string fallback)
        => StringsResources.GetString(key, CultureInfo.CurrentUICulture) ?? fallback;
}
