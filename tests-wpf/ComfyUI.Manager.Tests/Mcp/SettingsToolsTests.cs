using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<see cref="SettingsTools"/> 的契约测试
/// (<c>settings_get</c> / <c>settings_set</c>)。
///
/// <para><b>🔴 硬断言(notes §5.2)</b>:<c>settings_get</c> 的返回体里
/// <b>既不能出现任何 token 的值,也不能出现 token 的键名</b>。</para>
///
/// <para><b>🔴 还原断言(notes §5.3)</b>:<c>settings_set</c> 改不动
/// <c>mcp_token</c> / <c>mcp_enabled</c> / <c>mcp_port</c>,
/// 改完它们仍是原值,且返回体里说明了被忽略。</para>
///
/// <para><b>落盘对象断言</b>(协调者裁决 3):<c>Save</c> 收到的必须是
/// <b>app 内存那一份</b> <c>Settings</c> 实例(不是从磁盘 Load 出来的新对象)⇒
/// 用户的 UI 未保存改动不会被静默抹掉。</para>
/// </summary>
public sealed class SettingsToolsTests
{
    // —— 替身 ————————————————————————————————————————————————————

    /// <summary>设置仓库替身 —— 记录 <c>Save</c> 收到的对象与次数。</summary>
    private sealed class FakeSettingsRepository : SettingsRepository
    {
        public FakeSettingsRepository(Settings backing)
            : base(Path.Combine(Path.GetTempPath(), "t10-settings.inf"))
        {
            Backing = backing;
        }

        /// <summary>磁盘上的那份(本 tool <b>不</b>用它 —— 只用于验证「没有被 Load 覆盖」)。</summary>
        public Settings Backing { get; }

        public int SaveCount { get; private set; }

        public Settings? SavedInstance { get; private set; }

        public override Settings Load() => Backing;

        public override void Save(Settings s)
        {
            SaveCount++;
            SavedInstance = s;
        }
    }

    // —— 测试脚手架 ————————————————————————————————————————————

    private static Settings NewAppSettings()
    {
        var settings = new Settings
        {
            Theme = "material_purple",
            ThemeMode = "light",
            Language = "zh_CN",
            McpEnabled = true,
            McpPort = 17890,
            McpToken = "super-secret-mcp-token",
            CivitAiApiToken = "super-secret-civitai-token",
            HuggingFaceApiToken = "super-secret-hf-token",
            ModelSourceModelScopeApiToken = "super-secret-modelscope-token",
            NodelistApiToken = "super-secret-nodelist-token",
            GitHubToken = "super-secret-github-token",
            InstallPath = @"C:\secret-install-path",
            EnvsDir = @"C:\secret-envs-dir",
            DefaultModelsDirectory = @"C:\secret-models-dir",
        };

        return settings;
    }

    private static (SettingsTools Tool, Settings App, FakeSettingsRepository Repo) NewTool()
    {
        var app = NewAppSettings();
        var repo = new FakeSettingsRepository(app);
        var tool = new SettingsTools(app, repo);
        return (tool, app, repo);
    }

    private static List<string> ReadTopLevelKeys(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().Select(property => property.Name).ToList();
    }

    private static string ReadErrorCode(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(
            doc.RootElement.TryGetProperty("error", out var error),
            $"期望结构化错误 envelope,实际: {json}");
        Assert.True(
            error.TryGetProperty("code", out var code),
            $"错误 envelope 里没有 code 字段: {json}");
        return code.GetString() ?? string.Empty;
    }

    /// <summary>
    /// 取 JSON 里的一个属性 —— 缺键时把<b>整段 JSON</b> 拼进失败消息。
    ///
    /// <para>为什么不用 <c>GetProperty</c>:<c>GetProperty</c> 缺键抛
    /// <c>KeyNotFoundException</c>,<b>看不到实际返回了什么</b> ⇒ 断言失败时无法定位
    /// (本项目吃过的亏)。</para>
    /// </summary>
    private static JsonElement Req(JsonElement root, string name, string json)
    {
        Assert.True(
            root.TryGetProperty(name, out var value),
            $"返回体里没有 '{name}' 字段 —— 实际 JSON:{json}");
        return value;
    }

    // —— settings_get ————————————————————————————————————————

    [Fact]
    public async Task SettingsGet_ReturnsExactlyTheWhitelistedFields()
    {
        var (tool, _, _) = NewTool();

        var json = await tool.SettingsGetAsync();

        var keys = ReadTopLevelKeys(json);
        Assert.Equal(McpSettingsFields.ReadableKeys.OrderBy(k => k, StringComparer.Ordinal),
            keys.OrderBy(k => k, StringComparer.Ordinal));
    }

    /// <summary>
    /// 🔴🔴 <b>红线 1 的硬断言</b>:返回体里<b>既不能出现 token 的值,也不能出现 token 的键名</b>。
    ///
    /// <para>键名也要断 —— 因为 AI 拿到键名就会知道「这里有个 token 字段」,
    /// 进而可能去猜、去别处找它的值。</para>
    /// </summary>
    [Fact]
    public async Task SettingsGet_NeverLeaksTokenValuesOrTokenKeyNames()
    {
        var (tool, _, _) = NewTool();

        var json = await tool.SettingsGetAsync();

        // —— 值一个都不许出现 ——
        foreach (var secret in new[]
        {
            "super-secret-mcp-token",
            "super-secret-civitai-token",
            "super-secret-hf-token",
            "super-secret-modelscope-token",
            "super-secret-nodelist-token",
            "super-secret-github-token",
        })
        {
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        }

        // —— 键名一个都不许出现 ——
        foreach (var forbiddenKey in new[]
        {
            "mcp_token",
            "civitai_api_token",
            "huggingface_api_token",
            "modelscope_api_token",
            "nodelist_api_token",
            "github_token",
            "McpToken",
        })
        {
            Assert.DoesNotContain(forbiddenKey, json, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 🔴 路径类字段<b>连只读都不给</b> —— AI 改了路径会毁掉用户环境。
    /// </summary>
    [Fact]
    public async Task SettingsGet_DoesNotExposePathFields()
    {
        var (tool, _, _) = NewTool();

        var json = await tool.SettingsGetAsync();

        foreach (var forbiddenKey in new[]
        {
            "install_path",
            "envs_dir",
            "default_models_directory",
            "log_directory",
            "nodelist_directory",
            "workflows_directory",
            "global_nodes_dir",
        })
        {
            Assert.DoesNotContain(forbiddenKey, json, StringComparison.Ordinal);
        }

        // 值也不许出现(路径里带用户的真实目录名)。
        Assert.DoesNotContain("secret-install-path", json, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-models-dir", json, StringComparison.Ordinal);
    }

    /// <summary>
    /// 可读字段集合必须与可写字段集合保持「只读字段只多两个 MCP 字段」的关系 ——
    /// AI 能读到的就该能改(否则 AI 读到一个改不动的字段,会反复重试)。
    /// </summary>
    [Fact]
    public void ReadableAndWritableSets_DifferOnlyByTheTwoMcpReadOnlyFields()
    {
        var readable = McpSettingsFields.ReadableKeys.ToHashSet(StringComparer.Ordinal);
        var writable = McpSettingsFields.WritableKeys.ToHashSet(StringComparer.Ordinal);

        var readableOnly = readable.Except(writable).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var writableOnly = writable.Except(readable).OrderBy(k => k, StringComparer.Ordinal).ToList();

        Assert.Equal(new[] { "mcp_enabled", "mcp_port" }, readableOnly);
        Assert.Empty(writableOnly);
    }

    /// <summary>
    /// 🔴 <b>description 必须逐个列出返回字段名</b>(铁律 E)
    /// —— AI 照 description 找字段 ⇒ description 少写一个,AI 就读不到那个值。
    ///
    /// <para>白名单表与 description 是两份独立的文本 ⇒ 必须有一条测试把它们钉在一起
    /// (否则加字段时只改表忘了改 description,AI 就默默读不到 / 改不了)。</para>
    /// </summary>
    [Fact]
    public void ToolDescriptions_ListEveryWhitelistedField()
    {
        foreach (var key in McpSettingsFields.ReadableKeys)
        {
            Assert.Contains(key, SettingsTools.SettingsGetToolDescription, StringComparison.Ordinal);
        }

        foreach (var key in McpSettingsFields.WritableKeys)
        {
            Assert.Contains(key, SettingsTools.SettingsSetToolDescription, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 🔴 三个镜像开关是同款功能 ⇒ 能力必须对等
    /// (漏一个,AI 就看不到那个源的镜像状态 ⇒ 无法判断该不该走镜像)。
    /// </summary>
    [Fact]
    public void AllThreeMirrorSwitches_AreReadableAndWritable()
    {
        foreach (var key in new[]
        {
            "model_source_civitai_use_mirror",
            "model_source_huggingface_use_mirror",
            "model_source_modelscope_use_mirror",
        })
        {
            Assert.Contains(key, McpSettingsFields.ReadableKeys);
            Assert.Contains(key, McpSettingsFields.WritableKeys);
        }
    }

    // —— settings_set ————————————————————————————————————————

    [Fact]
    public async Task SettingsSet_AppliesWritableField_AndPersists()
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "dark"),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.Contains("theme_mode", ReadAppliedFields(doc.RootElement, json));

        // 内存态改了。
        Assert.Equal("dark", app.ThemeMode);

        // 落盘了,而且落盘的是 **app 那一份实例**(协调者裁决 3)。
        Assert.Equal(1, repo.SaveCount);
        Assert.Same(app, repo.SavedInstance);

        // 返回的快照也反映新值。
        var snapshot = Req(doc.RootElement, "settings", json);
        Assert.Equal("dark", Req(snapshot, "theme_mode", json).GetString());
    }

    /// <summary>
    /// 🔴🔴 <b>红线 2 的硬断言</b>:AI 试图改 <c>mcp_token</c> / <c>mcp_enabled</c> /
    /// <c>mcp_port</c> ⇒ 改不动,且返回体里说明了被忽略。
    /// </summary>
    [Fact]
    public async Task SettingsSet_CannotChangeMcpTokenEnabledOrPort()
    {
        var (tool, app, repo) = NewTool();

        var originalToken = app.McpToken;
        var originalEnabled = app.McpEnabled;
        var originalPort = app.McpPort;

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("mcp_token", "hacked"),
            new SettingsPatchItem("mcp_enabled", false),
            new SettingsPatchItem("mcp_port", 1),
            new SettingsPatchItem("theme_mode", "dark"),
        });

        // —— 三个字段一个都没变 ——
        Assert.Equal(originalToken, app.McpToken);
        Assert.Equal(originalEnabled, app.McpEnabled);
        Assert.Equal(originalPort, app.McpPort);

        // —— 返回体点名被忽略的字段 ——
        using var doc = JsonDocument.Parse(json);
        var ignored = Req(doc.RootElement, "ignored_fields", json)
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToList();

        Assert.Contains("mcp_token", ignored);
        Assert.Contains("mcp_enabled", ignored);
        Assert.Contains("mcp_port", ignored);

        // —— 可改的那个确实改了 ——
        Assert.Equal("dark", app.ThemeMode);
        Assert.Contains("theme_mode", ReadAppliedFields(doc.RootElement, json));
        Assert.DoesNotContain("mcp_token", ReadAppliedFields(doc.RootElement, json));
        Assert.Equal(1, repo.SaveCount);
    }

    [Fact]
    public async Task SettingsSet_UnknownField_ReturnsInvalidArgument()
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("no_such_field", "x"),
        });

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));

        // 未知字段 ⇒ 一个都不能改,也不能落盘。
        Assert.Equal(0, repo.SaveCount);
        Assert.Equal("light", app.ThemeMode);
    }

    [Fact]
    public async Task SettingsSet_TypeMismatch_ReturnsInvalidArgument()
    {
        var (tool, _, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("catalog_auto_refresh", "yes"),
        });

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, repo.SaveCount);
    }

    [Fact]
    public async Task SettingsSet_IntFieldGivenString_ReturnsInvalidArgument()
    {
        var (tool, _, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("max_concurrent_downloads", "4"),
        });

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, repo.SaveCount);
    }

    [Theory]
    [InlineData("catalog_cache_ttl_minutes", 0, true)]     // 0 = 合法边界
    [InlineData("catalog_cache_ttl_minutes", -1, false)]   // 负数 = 非法
    [InlineData("max_concurrent_downloads", 1, true)]       // 1 = 合法下界
    [InlineData("max_concurrent_downloads", 0, false)]      // 0 = 非法
    [InlineData("comfyui_startup_timeout_seconds", 1, true)]
    [InlineData("comfyui_startup_timeout_seconds", 0, false)]
    public async Task SettingsSet_IntRange_Validated(string key, int value, bool shouldSucceed)
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem(key, value),
        });

        if (shouldSucceed)
        {
            using var doc = JsonDocument.Parse(json);
            Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
            Assert.Equal(1, repo.SaveCount);
        }
        else
        {
            Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
            Assert.Equal(0, repo.SaveCount);
        }
    }

    [Theory]
    [InlineData("light", true)]
    [InlineData("dark", true)]
    [InlineData("solarized", false)]
    [InlineData("", false)]
    public async Task SettingsSet_ThemeMode_OnlyLightOrDark(string value, bool shouldSucceed)
    {
        var (tool, _, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", value),
        });

        if (shouldSucceed)
        {
            using var doc = JsonDocument.Parse(json);
            Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
        }
        else
        {
            Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
            Assert.Equal(0, repo.SaveCount);
        }
    }

    [Fact]
    public async Task SettingsSet_EmptyPatches_ReturnsInvalidArgument()
    {
        var (tool, _, repo) = NewTool();

        var json = await tool.SettingsSetAsync(Array.Empty<SettingsPatchItem>());

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, repo.SaveCount);
    }

    /// <summary>
    /// 🔴 <b>原子性</b>:一批 patch 里只要有一项不合法 ⇒ <b>一项都不改</b>、也不落盘。
    /// (边改边校验会让内存与磁盘不一致。)
    /// </summary>
    [Fact]
    public async Task SettingsSet_OneInvalidPatch_AppliesNothing()
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "dark"),
            new SettingsPatchItem("max_concurrent_downloads", 0),
        });

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal("light", app.ThemeMode);
        Assert.Equal(0, repo.SaveCount);
    }

    [Fact]
    public async Task SettingsSet_BoolField_AcceptsRealBoolean()
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("catalog_auto_refresh", true),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.True(app.CatalogAutoRefresh);
        Assert.Equal(1, repo.SaveCount);
    }

    [Fact]
    public async Task SettingsSet_SameKeyTwice_AppliedOnce()
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "dark"),
            new SettingsPatchItem("theme_mode", "light"),
        });

        using var doc = JsonDocument.Parse(json);
        var applied = ReadAppliedFields(doc.RootElement, json);
        Assert.Single(applied);
        Assert.Equal("light", app.ThemeMode);
    }

    /// <summary>
    /// 🔴 <c>settings_set</c> 的返回体也<b>不许泄漏 token 的值</b>
    /// (它带着改完之后的设置快照)。
    /// </summary>
    [Fact]
    public async Task SettingsSet_ResponseDoesNotLeakTokenValues()
    {
        var (tool, _, _) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "dark"),
        });

        Assert.DoesNotContain("super-secret-mcp-token", json, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-civitai-token", json, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-github-token", json, StringComparison.Ordinal);
    }

    private static List<string> ReadAppliedFields(JsonElement root, string json)
        => Req(root, "applied_fields", json)
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToList();
}
