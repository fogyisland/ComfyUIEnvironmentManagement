using System;
using System.IO;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

/// <summary>
/// v1.0.0.x (2026-11-01):dark→light 一次性迁移的语义锁死。
///
/// 背景(完整功能测试查出):2026-09-20 加的 <c>MigrateDarkThemeToLightIfNeeded</c>
/// 无条件把 <c>ThemeMode == "dark"</c> 改成 "light",而且每次 <c>Load()</c> 都跑 ——
/// 结果**用户主动在 Settings 选 Dark 也存不住**:
/// 选 Dark → Save 写 theme_mode=dark → 下次启动 Load 又被翻成 light。
/// 与代码原注释「用户主动切回 Dark 仍受支持」直接矛盾(Settings UI 的 ThemeModes 下拉
/// 里一直有 "dark",App.xaml.cs:247 直接 Apply(ParseThemeMode(...)))。
///
/// 修法:加 <see cref="Settings.ThemeModeMigrated"/> 标记位。
///   - <c>null</c> = 这份 settings 从没被新代码写过(老版本留下的)→ 允许迁移一次
///   - <c>true</c> = 新代码写过 → 用户的显式选择(哪怕是 dark)不再被启动迁移覆盖
/// </summary>
public sealed class SettingsRepositoryThemeMigrationTests : IDisposable
{
    private readonly string _dir;
    private readonly string _infPath;

    public SettingsRepositoryThemeMigrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "settings-theme-migrate-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _infPath = Path.Combine(_dir, "settings.inf");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>造一份"老版本 app 写的"settings.inf —— 没有 theme_mode_migrated 键。</summary>
    private void WriteLegacyInf(string themeMode)
    {
        File.WriteAllText(_infPath,
            "# 老版本 app 写的 settings.inf(没有 theme_mode_migrated 键)\n"
            + $"theme_mode = {themeMode}\n"
            + "language = zh_CN\n");
    }

    [Fact]
    public void LegacyFile_Dark_MigratesToLight_AndWritesMarker()
    {
        WriteLegacyInf("dark");
        var repo = new SettingsRepository(_infPath);

        var s = repo.Load();

        // 老用户的 dark(老版本默认值)→ 一次性迁移成 light
        Assert.Equal("light", s.ThemeMode);
        Assert.True(s.ThemeModeMigrated);
        // 标记写回磁盘 → 下次启动不会再动
        var disk = File.ReadAllText(_infPath);
        Assert.Contains("theme_mode_migrated", disk, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("light", disk, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LegacyFile_Dark_MigrationIsOneShot()
    {
        WriteLegacyInf("dark");
        new SettingsRepository(_infPath).Load();          // 第一次:迁移 + 打标记

        var second = new SettingsRepository(_infPath).Load();

        Assert.Equal("light", second.ThemeMode);
        Assert.True(second.ThemeModeMigrated);
    }

    [Fact]
    public void UserChosenDark_SurvivesReload()
    {
        // 用户主动选 Dark → Save(走新代码 = 显式选择,自动打标记)→ 重启不被覆盖
        var repo = new SettingsRepository(_infPath);
        repo.Save(new Settings { ThemeMode = "dark" });

        var reloaded = new SettingsRepository(_infPath).Load();

        Assert.Equal("dark", reloaded.ThemeMode);
        Assert.True(reloaded.ThemeModeMigrated);
    }

    [Fact]
    public void UserChosenDark_SurvivesReload_AfterMigrationHappened()
    {
        // 先走一遍老文件迁移(拿到标记),再让用户显式选 dark → 依然保住
        WriteLegacyInf("dark");
        new SettingsRepository(_infPath).Load();

        var repo = new SettingsRepository(_infPath);
        var s = repo.Load();
        s.ThemeMode = "dark";
        repo.Save(s);

        var reloaded = new SettingsRepository(_infPath).Load();

        Assert.Equal("dark", reloaded.ThemeMode);
    }

    [Fact]
    public void LegacyFile_Light_StaysLight_AndIsNotRewritten()
    {
        WriteLegacyInf("light");
        var before = File.ReadAllText(_infPath);
        var repo = new SettingsRepository(_infPath);

        var s = repo.Load();

        // 老文件本来就是 light → 没什么可迁的,不该为了打标记平白重写整个 .inf
        // (SerializeToDict 只回写 POCO 已知键,用户手改过的未知键会被丢掉)。
        Assert.Equal("light", s.ThemeMode);
        Assert.Equal(before, File.ReadAllText(_infPath));
    }

    [Fact]
    public void LegacyFile_Light_MarkerLandsOnNextSave()
    {
        WriteLegacyInf("light");
        var repo = new SettingsRepository(_infPath);
        var s = repo.Load();
        Assert.Equal("light", s.ThemeMode);
        Assert.Null(s.ThemeModeMigrated);

        // 用户之后改了任意设置 → Save 走新代码 → 标记落盘
        s.Language = "en_US";
        repo.Save(s);

        Assert.Contains("theme_mode_migrated", File.ReadAllText(_infPath), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingFile_DefaultsToLight()
    {
        var s = new SettingsRepository(_infPath).Load();

        Assert.Equal("light", s.ThemeMode);
    }
}
