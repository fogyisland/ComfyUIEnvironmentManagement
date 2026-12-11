using System.Collections.Generic;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services.Inf;
using Xunit;

namespace ComfyUI.Manager.Tests.Services.Inf;

/// <summary>
/// <see cref="InfSettingsSerializer"/> —— Settings POCO ↔ <c>settings.inf</c> flat key=value 的双向映射。
///
/// <para>盘点(2026-12-03)显示它此前<b>零测试引用</b>,而它是用户配置的落盘格式:
/// 一旦某个字段的 INF key 与 <c>[JsonPropertyName]</c> 漂移,老用户升级后那项设置会
/// <b>静默回到默认值</b>(不报错、不提示),只能靠用户自己发现「我的配置怎么没了」。</para>
/// </summary>
public class InfSettingsSerializerTests
{
    [Fact]
    public void SerializeToDict_UsesJsonPropertyNameKeys_AndSkipsNulls()
    {
        var s = new Settings
        {
            ThemeMode = "dark",
            McpPort = 12345,
            McpEnabled = true,
            ThemeModeMigrated = null,   // 可空字段为 null → 跳过
        };

        var dict = InfSettingsSerializer.SerializeToDict(s);

        Assert.Equal("dark", dict["theme_mode"]);
        Assert.Equal("12345", dict["mcp_port"]);
        Assert.Equal("True", dict["mcp_enabled"]);
        Assert.False(dict.ContainsKey("theme_mode_migrated"));
    }

    [Fact]
    public void SerializeToDict_ComplexTypes_AreSingleLineJson()
    {
        var s = new Settings();
        s.ExtraPaths.Add(new ExtraPath { Name = "models", Path = @"D:\models" });

        var dict = InfSettingsSerializer.SerializeToDict(s);
        var json = dict["extra_paths"];

        Assert.StartsWith("[", json);
        Assert.DoesNotContain("\n", json);   // INF 是 flat key=value,不能嵌多行
        Assert.Contains("models", json);
        Assert.Contains(@"D:\\models", json);  // JSON 转义后的反斜杠
    }

    [Fact]
    public void RoundTrip_RestoresScalarsEnumsAndCollections()
    {
        var src = new Settings
        {
            ThemeMode = "dark",
            McpPort = 999,
            McpEnabled = true,
            CatalogViewMode = CatalogViewMode.Tile,
            ThemeModeMigrated = true,
        };
        src.ExtraPaths.Add(new ExtraPath { Name = "n1", Path = "p1" });
        src.ExtraPaths.Add(new ExtraPath { Name = "n2", Path = "p2" });

        var dict = InfSettingsSerializer.SerializeToDict(src);

        var dst = new Settings();
        InfSettingsSerializer.ApplyDictToSettings(dst, dict);

        Assert.Equal("dark", dst.ThemeMode);
        Assert.Equal(999, dst.McpPort);
        Assert.True(dst.McpEnabled);
        Assert.Equal(CatalogViewMode.Tile, dst.CatalogViewMode);
        Assert.True(dst.ThemeModeMigrated);
        Assert.Equal(2, dst.ExtraPaths.Count);
        Assert.Equal("n1", dst.ExtraPaths[0].Name);
        Assert.Equal("p2", dst.ExtraPaths[1].Path);
    }

    [Fact]
    public void ApplyDictToSettings_BadValue_KeepsDefaultAndDoesNotThrow()
    {
        var dst = new Settings();
        var dict = new Dictionary<string, string>
        {
            ["mcp_port"] = "not-a-number",
            ["theme_mode"] = "dark",
        };

        // 单字段坏数据 → 跳过、保留默认,绝不抛(用户配置不该让程序起不来)
        InfSettingsSerializer.ApplyDictToSettings(dst, dict);

        Assert.Equal(17890, dst.McpPort);
        Assert.Equal("dark", dst.ThemeMode);   // 其余字段照常应用
    }

    [Fact]
    public void ApplyDictToSettings_UnknownKeys_AreIgnored()
    {
        var dst = new Settings();
        InfSettingsSerializer.ApplyDictToSettings(dst, new Dictionary<string, string>
        {
            ["no_such_key"] = "x",
        });

        Assert.Equal("light", dst.ThemeMode);
        Assert.Equal(17890, dst.McpPort);
    }

    [Fact]
    public void ApplyDictToSettings_EmptyDict_LeavesAllDefaults()
    {
        var dst = new Settings();
        InfSettingsSerializer.ApplyDictToSettings(dst, new Dictionary<string, string>());

        Assert.Equal("light", dst.ThemeMode);
        Assert.Equal(17890, dst.McpPort);
        Assert.Equal(CatalogViewMode.List, dst.CatalogViewMode);
    }

    [Fact]
    public void ApplyDictToSettings_EnumIsCaseInsensitive()
    {
        var dst = new Settings();
        InfSettingsSerializer.ApplyDictToSettings(dst, new Dictionary<string, string>
        {
            ["catalog_view_mode"] = "tile",
        });

        Assert.Equal(CatalogViewMode.Tile, dst.CatalogViewMode);
    }

    [Fact]
    public void ApplyDictToSettings_BadComplexJson_KeepsDefaultCollection()
    {
        var dst = new Settings();
        dst.ExtraPaths.Add(new ExtraPath { Name = "keep", Path = "me" });

        InfSettingsSerializer.ApplyDictToSettings(dst, new Dictionary<string, string>
        {
            ["extra_paths"] = "{ not json",
        });

        // 反序列化失败 → 跳过该字段,原值不动
        Assert.Single(dst.ExtraPaths);
        Assert.Equal("keep", dst.ExtraPaths[0].Name);
    }
}
