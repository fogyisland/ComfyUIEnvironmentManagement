using System;
using System.Collections.Generic;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-02) T10 fix round 1 / <b>F-1 + F-3</b>:
/// <c>theme_mode</c> 的<b>共享规范化</b>。
///
/// <para><b>为什么单独一个文件</b>(铁律 F:校验规则只写一份):
/// F-1 的根因是「<c>validate</c> 里做了一次 <c>.Trim().ToLowerInvariant()</c>,
/// <c>write</c> 里却是<b>原样落盘</b>」⇒ 两处各写一份、其中一份漏了 ⇒
/// AI 传 <c>"Light"</c> 时校验通过、落盘却是 <c>"Light"</c>,而
/// <see cref="SettingsViewModel.ParseThemeMode"/> 是<b>大小写敏感的精确匹配</b>
/// ⇒ 落定到 <c>Dark</c> —— 用户说「切浅色」结果 app 变成深色。
/// ⇒ 把「规范化 + 合法值域 + string→enum」收到本文件,<c>validate</c> 与
/// <c>write</c> <b>共用同一份实现</b>,不可能再漂移。</para>
///
/// <para><b>⚠️ 值域为什么是 light / dark / system</b>(F-3,协调者裁决):
/// notes §9.5 写的「只有 light / dark」是中间产物,与 app 实际能力不符 ——
/// <see cref="SettingsViewModel.ThemeModes"/> 就是这三个(SettingsView 的下拉框同款),
/// 且 <see cref="SettingsViewModel.ParseThemeMode"/> 认识 <c>"system"</c>
/// ⇒ <see cref="Services.ThemeMode.FollowSystem"/>。
/// ⇒ 以 app 实际能力为准,<b>放宽</b>而不是拒绝 <c>"system"</c>。</para>
///
/// <para><b>⚠️ 为什么 enum 映射直接调 <c>SettingsViewModel.ParseThemeMode</c></b>:
/// 那是 app 里「字符串 → <see cref="ThemeMode"/>」的<b>唯一</b>实现 ⇒ 复用它
/// ⇒ MCP 侧不可能再和应用侧漂移(否则又会出现「MCP 认为改了、UI 认为没改」)。</para>
/// </summary>
public static class McpThemeMode
{
    /// <summary>
    /// <c>theme_mode</c> 的合法取值(= <see cref="SettingsViewModel.ThemeModes"/>)。
    /// </summary>
    public static readonly IReadOnlyList<string> SupportedValues = new[]
    {
        "light",
        "dark",
        "system",
    }.AsReadOnly();

    /// <summary>
    /// 规范化:<b>去空白 + 转小写</b>。
    ///
    /// <para><b>🔴 validate 与 write 必须共用它</b>(F-1)——
    /// 这是「校验通过的值」与「真正落盘的值」必须一致的唯一保证。</para>
    /// </summary>
    /// <param name="raw">原始值(AI 传来的字符串,可能带空白 / 大小写混杂)。</param>
    /// <returns>规范化后的值(去空白 + 小写)。</returns>
    public static string Normalize(string? raw)
        => (raw ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// 规范化 + 判值域。
    /// </summary>
    /// <param name="raw">原始值。</param>
    /// <param name="normalized">规范化后的值(合法与否都返回)。</param>
    /// <returns>落在 <see cref="SupportedValues"/> 里返回 <c>true</c>。</returns>
    public static bool TryNormalize(string? raw, out string normalized)
    {
        normalized = Normalize(raw);

        foreach (var supported in SupportedValues)
        {
            if (string.Equals(supported, normalized, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 规范化后的字符串 → <see cref="ThemeMode"/>(委托给 app 的唯一实现)。
    /// </summary>
    /// <param name="normalized">已经规范化的值(见 <see cref="Normalize"/>)。</param>
    /// <returns>对应的主题模式。</returns>
    public static ThemeMode ToThemeMode(string normalized)
        => SettingsViewModel.ParseThemeMode(normalized);
}
