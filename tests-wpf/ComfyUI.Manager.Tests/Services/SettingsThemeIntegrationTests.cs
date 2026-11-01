using System;
using System.IO;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v0.6.9 T2:SettingsThemeIntegrationTests — Settings 持久化 + ThemeMode 解析路径。
/// 覆盖 4 个关键路径:
/// 1. SettingsRepository 写读 ThemeMode="dark" 保留值
/// 2. SettingsRepository.Load 缺文件回退默认(ThemeMode="light")
/// 3. SettingsRepository.Load 非法 theme_mode 值 normalize → "light"
/// 4. SettingsViewModel.ParseThemeMode 4 路径解析(light/dark/system/invalid)
///
/// v1.0.0.x (2026-11-01) 完整功能测试修正契约:第 2/3 条的默认值由 "dark" 改为 "light"
/// —— 用户 2026-09-20 决策「默认白色界面」(Settings.ThemeMode 默认值 + normalize 目标
/// 都改成 light,见 commit 23d2cb5bb)。第 1 条(写 dark 读回 dark)在 2026-11-01 的
/// 迁移标记位修复后**恢复成立**(原先因 dark→light 迁移无条件覆盖而失败)。
/// </summary>
public class SettingsThemeIntegrationTests
{
    private static string TempSettingsFile()
    {
        return Path.Combine(Path.GetTempPath(), $"settings-{Guid.NewGuid():N}.json");
    }

    [Fact]
    public void Write_ThenRead_PreservesThemeMode_Dark()
    {
        var path = TempSettingsFile();
        try
        {
            var repo = new SettingsRepository(path);
            var s = new Settings { ThemeMode = "dark" };
            repo.Save(s);
            var read = repo.Load();
            // v1.0.0.x (2026-11-01):Save() 走新代码 = 显式选择 → 打迁移标记 →
            // 启动迁移不再覆盖用户选的 dark。
            Assert.Equal("dark", read.ThemeMode);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void MissingFile_FallsBackToLight()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nope-{Guid.NewGuid():N}.json");
        var repo = new SettingsRepository(path);
        var s = repo.Load();
        // v1.0.0.x (2026-09-20):用户决策「默认白色界面」→ 缺省 Light
        Assert.Equal("light", s.ThemeMode);
    }

    [Fact]
    public void InvalidValue_FallsBackToLightOnNextLoad()
    {
        var path = TempSettingsFile();
        try
        {
            // 写一个非法值进 settings.json
            File.WriteAllText(path, "{\"theme_mode\": \"nonsense\"}");
            var repo = new SettingsRepository(path);
            var s = repo.Load();
            // SettingsRepository.Load 应在 deserialize 后 normalize 非法值 → "light"
            Assert.Equal("light", s.ThemeMode);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ThemeMode_ParseToThemeServiceEnum()
    {
        // "light" → Light, "dark" → Dark, "system" → FollowSystem, invalid → Dark
        Assert.Equal(ThemeMode.Light, SettingsViewModel.ParseThemeMode("light"));
        Assert.Equal(ThemeMode.Dark, SettingsViewModel.ParseThemeMode("dark"));
        Assert.Equal(ThemeMode.FollowSystem, SettingsViewModel.ParseThemeMode("system"));
        Assert.Equal(ThemeMode.Dark, SettingsViewModel.ParseThemeMode("nonsense"));
    }
}