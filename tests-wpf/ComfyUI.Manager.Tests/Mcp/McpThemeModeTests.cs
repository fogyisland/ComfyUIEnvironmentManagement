using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T10 fix round 1 / F-1 + F-3:
/// <see cref="McpThemeMode"/> 的契约测试 —— <b>共享规范化</b>。
///
/// <para>本类是「铁律 F(校验规则只写一份)」的护栏:规范化逻辑一旦
/// <b>validate / write 两边各写一份</b>,就会重现 F-1(落盘 "Light" ⇒ 应用落定到 Dark)。</para>
/// </summary>
public sealed class McpThemeModeTests
{
    /// <summary>规范化 = 去空白 + 转小写。</summary>
    [Theory]
    [InlineData("light", "light")]
    [InlineData("Light", "light")]
    [InlineData("LIGHT", "light")]
    [InlineData("  light  ", "light")]
    [InlineData(" light ", "light")]
    [InlineData("system", "system")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Normalize_TrimsAndLowercases(string? raw, string expected)
    {
        Assert.Equal(expected, McpThemeMode.Normalize(raw));
    }

    /// <summary>值域 = light / dark / system(F-3:协调者裁决「放宽」,不拒绝 "system")。</summary>
    [Theory]
    [InlineData("light", true)]
    [InlineData("Light", true)]
    [InlineData("dark", true)]
    [InlineData("DARK", true)]
    [InlineData("system", true)]
    [InlineData("System", true)]
    [InlineData("purple", false)]
    [InlineData("solarized", false)]
    [InlineData("", false)]
    public void TryNormalize_AcceptsOnlyTheThreeAppModes(string raw, bool expected)
    {
        Assert.Equal(expected, McpThemeMode.TryNormalize(raw, out _));
    }

    /// <summary>合法值集合必须与应用 UI 的下拉框一致(light / dark / system)。</summary>
    [Fact]
    public void SupportedValues_AreLightDarkSystem()
    {
        Assert.Equal(
            new[] { "light", "dark", "system" },
            McpThemeMode.SupportedValues);
    }

    /// <summary>
    /// 🔴 防漂移:MCP 侧映射出来的 enum 必须与 <b>app 侧的唯一实现</b>
    /// (<c>SettingsViewModel.ParseThemeMode</c>)给出同一个答案。
    /// </summary>
    [Theory]
    [InlineData("light", ThemeMode.Light)]
    [InlineData("dark", ThemeMode.Dark)]
    [InlineData("system", ThemeMode.FollowSystem)]
    public void ToThemeMode_MatchesTheAppsOwnParser(string value, ThemeMode expected)
    {
        Assert.Equal(expected, McpThemeMode.ToThemeMode(value));

        // app 侧的唯一实现也必须给出同一个答案 —— 否则就是漂移。
        Assert.Equal(expected, SettingsViewModel.ParseThemeMode(value));
    }

    /// <summary>
    /// 规范化后再映射 ⇒ 与「先映射再规范化」无关,只认规范化后的值
    /// (validate 与 write 共用 <c>Normalize</c> 就是靠这条性质)。
    /// </summary>
    [Theory]
    [InlineData("Light", ThemeMode.Light)]
    [InlineData("  DARK  ", ThemeMode.Dark)]
    [InlineData("System", ThemeMode.FollowSystem)]
    public void ToThemeMode_AfterNormalize_IsCaseAndWhitespaceInsensitive(string raw, ThemeMode expected)
    {
        Assert.True(McpThemeMode.TryNormalize(raw, out var normalized));
        Assert.Equal(expected, McpThemeMode.ToThemeMode(normalized));
    }
}
