using System.IO;
using System.Text.Json;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Infrastructure;

public class SettingsDefaultsLocalNodeDirectoryTests
{
    // v0.6.5.9: 新 LocalNodeDirectory 字段,template-style 默认子目录名,
    // 跟 TemplatePythonDir / TemplateComfyuiDir 同语义(包自带资源类,落到程序根下)。
    // v1.0.0:目录重构,默认子目录名 PascalCase(旧名 "local-nodes" 自动迁移)。
    // 旧 settings.json 没这字段 → JSON 反序列化用字段默认值 "" → Apply 兜底填默认名。
    // v1.0.0.x #592:LocalNodeDirectory 现在走 ResolveAsAbsolute — 空/相对 → 转绝对,
    // 绝对路径保留不动(包括 projectRoot 下)。
    // v1.0.0.x:默认名从 "LocalNodes" 改为 "LocalNodeDownloads" —— 原值与批量源
    // "localnodes" 只差大小写,在 Windows 上是同一个物理目录(实测),必须拉开。

    [Fact]
    public void Settings_LocalNodeDirectory_DefaultsToAbsoluteSubdir()
    {
        var s = new Settings();
        SettingsDefaults.Apply(s, projectRoot: @"C:\fake\root");
        Assert.Equal(@"C:\fake\root\LocalNodeDownloads", s.LocalNodeDirectory);
    }

    [Fact]
    public void Settings_LocalNodeDirectory_PersistsAcrossReload()
    {
        var s = new Settings { LocalNodeDirectory = @"D:\my-nodes" };
        var json = JsonSerializer.Serialize(s);
        var s2 = JsonSerializer.Deserialize<Settings>(json)!;
        Assert.Equal(@"D:\my-nodes", s2.LocalNodeDirectory);
    }

    [Fact]
    public void Settings_LocalNodeDirectory_OldDefaultAbsolute_MigratedToNewDefault()
    {
        // v1.0.0.x:上一版用 ResolveAsAbsolute 把默认值写成绝对形态
        // (<root>\LocalNodes),所以真实用户的 settings.inf 里就是绝对值 —— 实测。
        // 那个值跟批量源 <root>\localnodes 只差大小写(Windows 上同一目录),
        // 因此"恰好等于旧默认值"的绝对路径也要迁到新默认名。
        var s = new Settings { LocalNodeDirectory = @"C:\fake\root\LocalNodes" };
        SettingsDefaults.Apply(s, projectRoot: @"C:\fake\root");
        Assert.Equal(@"C:\fake\root\LocalNodeDownloads", s.LocalNodeDirectory);
    }

    [Fact]
    public void Settings_LocalNodeDirectory_CustomAbsoluteOutsideRoot_KeptAsIs()
    {
        // 用户主动选到别处(不等于旧默认值)→ 不迁移,尊重用户选择。
        var s = new Settings { LocalNodeDirectory = @"D:\elsewhere\LocalNodes" };
        SettingsDefaults.Apply(s, projectRoot: @"C:\fake\root");
        Assert.Equal(@"D:\elsewhere\LocalNodes", s.LocalNodeDirectory);
    }

    [Fact]
    public void Settings_LocalNodeDirectory_AbsolutePathOutsideProjectRoot_KeptAsIs()
    {
        var s = new Settings { LocalNodeDirectory = @"D:\elsewhere\nodes" };
        SettingsDefaults.Apply(s, projectRoot: @"C:\fake\root");
        Assert.Equal(@"D:\elsewhere\nodes", s.LocalNodeDirectory);
    }

    [Fact]
    public void Settings_LocalNodeDirectory_LegacyLowercase_MigratedToAbsolute()
    {
        // v1.0.0.x #592:老 "local-nodes" → MigrateOldSubdirName 改默认名 →
        // ResolveAsAbsolute 转绝对 = projectRoot + 默认名。
        var s = new Settings { LocalNodeDirectory = "local-nodes" };
        SettingsDefaults.Apply(s, projectRoot: @"C:\fake\root");
        Assert.Equal(@"C:\fake\root\LocalNodeDownloads", s.LocalNodeDirectory);
    }

    [Fact]
    public void Settings_LocalNodeDirectory_LegacyRelativePascalCase_MigratedToNewDefault()
    {
        // v1.0.0.x:相对 "LocalNodes"(上一版默认名,与批量源 localnodes 撞目录)→ 迁到新默认名。
        var s = new Settings { LocalNodeDirectory = "LocalNodes" };
        SettingsDefaults.Apply(s, projectRoot: @"C:\fake\root");
        Assert.Equal(@"C:\fake\root\LocalNodeDownloads", s.LocalNodeDirectory);
    }
}
