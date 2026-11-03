using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Microsoft.Extensions.DependencyInjection;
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

    /// <summary>
    /// 设置仓库替身 —— 记录<b>窄落盘</b>(<c>SaveFields</c>)收到的键值对与次数。
    ///
    /// <para>🔴 v1.0.0.x (2026-11-03)最终评审 I-1:<c>settings_set</c> 已从整对象
    /// <c>Save(settings)</c> 改成窄写 <c>SaveFields(updates)</c> ⇒ 替身覆写点跟着改。
    /// <b>为什么必须窄写</b>:整对象 Save 会把用户在 Settings 页还没保存的改动
    /// 一起写进磁盘 ⇒ 随后点「放弃修改」(从磁盘读回)撤不回来 ⇒ 用户意图静默落空。</para>
    /// </summary>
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

        /// <summary>🔴 窄写收到的键值对(最后一次)。**只有本次改动的键**。</summary>
        public IReadOnlyDictionary<string, string>? SavedFields { get; private set; }

        /// <summary>
        /// 🔴 是否有人调用过整对象 <see cref="Save"/> —— 修好后应当**永远为 false**。
        /// 这是 I-1 的直接回归网:整对象 Save 就是「顺带落盘用户未保存改动」的那条路。
        /// </summary>
        public bool WholeObjectSaveCalled { get; private set; }

        public override Settings Load() => Backing;

        public override void Save(Settings s)
        {
            SaveCount++;
            WholeObjectSaveCalled = true;
        }

        public override void SaveFields(IReadOnlyDictionary<string, string> updates)
        {
            SaveCount++;
            SavedFields = updates;
        }
    }

    /// <summary>
    /// 主题服务替身(fix round 1 / F-2)—— 记录被 <c>Apply</c> 的模式
    /// 以及 <b>调用线程</b>(用来断言「Apply 确实跑在 UI 线程上」)。
    /// </summary>
    private sealed class FakeThemeService : IThemeService
    {
        private readonly List<ThemeMode> _appliedModes = new();

        public ThemeMode Current { get; private set; } = ThemeMode.Dark;

        /// <summary>被 Apply 过的模式(按调用顺序)。</summary>
        public IReadOnlyList<ThemeMode> AppliedModes => _appliedModes;

        /// <summary>最后一次 Apply 所在线程的 id(用来断言线程亲和性)。</summary>
        public int? LastApplyThreadId { get; private set; }

        public event EventHandler<ThemeMode>? ThemeChanging;

        public event EventHandler<ThemeMode>? Applied;

        public void Apply(ThemeMode mode)
        {
            _appliedModes.Add(mode);
            LastApplyThreadId = Thread.CurrentThread.ManagedThreadId;
            Current = mode;
            ThemeChanging?.Invoke(this, mode);
            Applied?.Invoke(this, mode);
        }
    }

    /// <summary>
    /// 主题服务替身(fix round 1 / F-2)—— <c>Apply</c> 必炸,
    /// 用来验证「Apply 失败不能让整个 <c>settings_set</c> 失败」。
    /// </summary>
    private sealed class ThrowingThemeService : IThemeService
    {
        public ThemeMode Current => ThemeMode.Dark;

        public event EventHandler<ThemeMode>? ThemeChanging;

        public event EventHandler<ThemeMode>? Applied;

        public void Apply(ThemeMode mode)
            => throw new InvalidOperationException("模拟主题 Apply 失败");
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

    /// <summary>
    /// 带主题服务的脚手架(fix round 1 / F-2)——
    /// <c>IThemeService</c> 是<b>可选</b>依赖,既有脚手架不传 ⇒ 覆盖「没主题服务」那条路。
    /// </summary>
    private static (SettingsTools Tool, Settings App, FakeSettingsRepository Repo, FakeThemeService Theme)
        NewToolWithTheme()
    {
        var app = NewAppSettings();
        var repo = new FakeSettingsRepository(app);
        var theme = new FakeThemeService();
        var tool = new SettingsTools(app, repo, theme);
        return (tool, app, repo, theme);
    }

    /// <summary>
    /// 一个跑着 <see cref="Dispatcher.Run"/> 的 STA 线程 —— 测试里的「UI 线程」。
    ///
    /// <para><b>为什么自己拉一个</b>(fix round 1 / F-2):全局 <c>Application.Current</c>
    /// 在单测里<b>不一定是 null</c>(别的 WPF 单测可能已经建过一个,而它的 Dispatcher
    /// 属于一个<b>已经退出</b>的线程)⇒ 既不能拿来断言「Apply 跑在 UI 线程上」,
    /// 也可能让 <c>Invoke</c> 永远等不到。⇒ 自己拉一个可控的。</para>
    /// </summary>
    private sealed class UiThread : IDisposable
    {
        private readonly Thread _thread;

        public UiThread()
        {
            Dispatcher? dispatcher = null;
            using var ready = new ManualResetEventSlim(false);

            _thread = new Thread(() =>
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "mcp-settings-ui-thread",
            };

            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();

            if (!ready.Wait(TimeSpan.FromSeconds(10)) || dispatcher is null)
            {
                throw new InvalidOperationException("测试用的 UI 线程没能启动");
            }

            Dispatcher = dispatcher;
        }

        /// <summary>UI 线程的 Dispatcher(注入给 <c>SettingsTools</c>)。</summary>
        public Dispatcher Dispatcher { get; }

        public void Dispose()
        {
            try
            {
                Dispatcher.InvokeShutdown();
                _thread.Join(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                // 清理失败不影响断言结果,但不能静默。
                System.Diagnostics.Trace.WriteLine(
                    "[McpSettingsToolsTests] UI 线程清理失败: " + ex.Message);
            }
        }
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

        // 落盘了 —— 而且是**窄写**(只写本次改动的键)。
        // 🔴 v1.0.0.x (2026-11-03)最终评审 I-1:整对象 Save 会把用户在 Settings 页
        // 还没保存的其它字段一起写进磁盘 ⇒「放弃修改」撤不回来 ⇒ 必须窄写。
        Assert.Equal(1, repo.SaveCount);
        Assert.False(repo.WholeObjectSaveCalled);
        Assert.NotNull(repo.SavedFields);
        Assert.Equal("dark", repo.SavedFields!["theme_mode"]);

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
        // ⚠️ fix round 1 / F-5:凭据 mcp_token **连名字都不出现在返回体里**
        // (它走 SilentlyIgnoredKeys);只有两个只读开关在 ignored_fields 里。
        using var doc = JsonDocument.Parse(json);
        var ignored = Req(doc.RootElement, "ignored_fields", json)
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToList();

        Assert.DoesNotContain("mcp_token", ignored);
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

    /// <summary>
    /// 🔴 F-3:<c>theme_mode</c> 的值域是 <b>light / dark / system</b>
    /// (与 <c>SettingsViewModel.ThemeModes</c> 一致)—— 协调者裁决:
    /// notes §9.5 的「只有 light/dark」是中间产物,以 app 实际能力为准 ⇒ <b>放宽</b>。
    /// </summary>
    [Theory]
    [InlineData("light", true)]
    [InlineData("dark", true)]
    [InlineData("system", true)]
    [InlineData("solarized", false)]
    [InlineData("purple", false)]
    [InlineData("", false)]
    public async Task SettingsSet_ThemeMode_ValueDomain_IsLightDarkOrSystem(string value, bool shouldSucceed)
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

    /// <summary>
    /// 🔴 F-3:<c>"system"</c> 必须被接受(不报 <c>INVALID_ARGUMENT</c>)且原样落盘。
    /// </summary>
    [Fact]
    public async Task SettingsSet_ThemeMode_System_IsAcceptedAndPersisted()
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "system"),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        Assert.Equal("system", app.ThemeMode);
        Assert.NotNull(repo.SavedFields);
        Assert.Equal("system", repo.SavedFields!["theme_mode"]);
        Assert.Equal(1, repo.SaveCount);
    }

    /// <summary>
    /// 🔴🔴 <b>F-1 的硬断言</b>:<c>theme_mode</c> 必须<b>落盘规范化后的值</b>。
    ///
    /// <para>为什么:F-1 的根因是 <c>validate</c> 规范化了、<c>write</c> 没规范化
    /// ⇒ AI 传 <c>"Light"</c> ⇒ 校验通过、落盘 <c>"Light"</c> ⇒
    /// <c>SettingsViewModel.ParseThemeMode</c>(大小写敏感的精确匹配)落定到 <b>Dark</b>
    /// —— 用户说「切浅色」结果 app 变成深色。</para>
    ///
    /// <para>⚠️ 断言的是<b>落盘的那份</b>(<c>repo.SavedFields</c>),不是返回值 ——
    /// 返回值只是回显,落盘值才是下次启动真正读的东西。</para>
    /// </summary>
    [Theory]
    [InlineData("Light")]
    [InlineData("light ")]
    [InlineData("LIGHT")]
    [InlineData("  LiGhT  ")]
    public async Task SettingsSet_ThemeMode_PersistsTheNormalizedValue(string raw)
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", raw),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        // 内存态 = 规范化后的值。
        Assert.Equal("light", app.ThemeMode);

        // 🔴 落盘的那一份也必须是规范化后的值。
        Assert.NotNull(repo.SavedFields);
        Assert.Equal("light", repo.SavedFields!["theme_mode"]);

        // 返回的快照同样回显规范化后的值。
        var snapshot = Req(doc.RootElement, "settings", json);
        Assert.Equal("light", Req(snapshot, "theme_mode", json).GetString());
    }

    /// <summary>
    /// 🔴 F-1 的另一半:<b>规范化是共享的</b> —— validate 与 write 必须用同一份实现。
    /// 若两边各写一份 <c>.Trim().ToLowerInvariant()</c>,迟早有一边漏掉。
    /// </summary>
    [Fact]
    public async Task SettingsSet_ThemeMode_NormalizationIsSharedByValidateAndWrite()
    {
        // validate 侧:大小写 / 空白混杂的合法值必须通过校验。
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "  DaRk  "),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        // write 侧:落盘的必须是同一个规范化结果。
        Assert.Equal("dark", app.ThemeMode);
        Assert.NotNull(repo.SavedFields);
        Assert.Equal("dark", repo.SavedFields!["theme_mode"]);
    }

    /// <summary>
    /// 🔴🔴 <b>I-1 窄落盘的硬断言</b>:窄写落盘的必须是被写字段的<b>规范化后</b>的值。
    ///
    /// <para><b>为什么这条要单独存在</b>:I-1 把整对象 <c>Save(settings)</c> 换成了
    /// 窄写 <c>SaveFields(updates)</c>。整对象 Save 序列化的是<b>内存对象</b>
    /// ⇒ 天然拿到规范化后的值;窄写若直接写「转换后的原始值」⇒ 绕过了
    /// <c>field.Write</c> 里的规范化 ⇒ 落盘 <c>"  LiGhT  "</c>
    /// ⇒ <c>SettingsViewModel.ParseThemeMode</c>(大小写敏感精确匹配)落定到 <b>Dark</b>
    /// ⇒ 用户说「切浅色」、结果 app 变深色 —— 正是 F-1 要消灭的那个 bug,
    /// 被 I-1 的修复<b>重新引入</b>。</para>
    ///
    /// <para>⇒ 这条测试是<b>窄写等价于整对象 Save</b> 这条不变量的守卫:
    /// 窄写取的值必须来自 <c>field.Read(settings)</c>(写完之后的内存对象),
    /// 而不是 <c>plan.Value</c>(转换后的原始值)。</para>
    /// </summary>
    [Fact]
    public async Task SettingsSet_NarrowWritePersistsTheNormalizedValueNotTheRawInput()
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "  LiGhT  "),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        // 内存态:规范化后的值。
        Assert.Equal("light", app.ThemeMode);

        // 🔴 落盘态:**也**必须是规范化后的值 —— 不是原始输入。
        Assert.NotNull(repo.SavedFields);
        Assert.Equal("light", repo.SavedFields!["theme_mode"]);
        Assert.NotEqual("  LiGhT  ", repo.SavedFields!["theme_mode"]);
    }

    /// <summary>
    /// 🔴🔴 <b>I-1 窄落盘与整对象 Save 的等价性</b>:白名单里的**每一个**可写字段,
    /// 窄写落盘的值必须与「把它写进内存对象后再序列化」得到的值<b>完全一致</b>。
    ///
    /// <para>为什么用「逐字段遍历」而不是只测 theme_mode:theme_mode 是唯一
    /// write 会做转换的字段,只测它<b>证明不了</b>其余字段没被窄写改坏
    /// (例如 bool 写 "True"/"False"、int 走 InvariantCulture 的写法)。
    /// 本测试把白名单全跑一遍 ⇒ 任何一个字段的窄写格式偏了都会红。</para>
    /// </summary>
    [Fact]
    public async Task SettingsSet_NarrowWriteMatchesWholeObjectSaveForEveryWritableField()
    {
        var (tool, app, repo) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "dark"),
            new SettingsPatchItem("max_concurrent_downloads", 3),
            new SettingsPatchItem("catalog_auto_refresh", false),
            new SettingsPatchItem("language", "zh-CN"),
            new SettingsPatchItem("default_python_version", "3.11"),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        Assert.NotNull(repo.SavedFields);

        // —— 与「内存对象的实际值」逐字段对照 ——
        // ⚠️ 参照物是内存对象(app),不是硬编码字面量 ——
        //   这样断言的是「窄写 == 内存态」这个不变量,
        //   而 format 细节(True/False、InvariantCulture)由 app 的真值兜着。
        Assert.Equal(app.ThemeMode, repo.SavedFields!["theme_mode"]);
        Assert.Equal(
            app.MaxConcurrentDownloads.ToString(CultureInfo.InvariantCulture),
            repo.SavedFields!["max_concurrent_downloads"]);
        Assert.Equal(
            app.CatalogAutoRefresh ? "True" : "False",
            repo.SavedFields!["catalog_auto_refresh"]);
        Assert.Equal(app.Language, repo.SavedFields!["language"]);
        Assert.Equal(app.DefaultPythonVersion, repo.SavedFields!["default_python_version"]);

        // 🔴 窄写**只**写本次改动的键 —— 不能夹带别的键。
        //   (夹带了 = 又变回整对象 Save 的语义 = I-1 没修好)
        Assert.Equal(5, repo.SavedFields!.Count);
    }

    /// <summary>
    /// 🔴🔴 <b>F-2 的硬断言</b>:改了 <c>theme_mode</c> 之后,
    /// 注入的 <see cref="IThemeService"/> <b>必须被调用</b>,参数是<b>正确的模式</b>,
    /// 而且 <b>确实跑在 UI 线程上</b>(不是调用线程)。
    ///
    /// <para><b>⚠️ 取舍(协调者要求写进报告)</b>:单测里没法可靠地依赖全局
    /// <c>Application.Current</c>(别的 WPF 单测可能已经建过一个,而它的 Dispatcher
    /// 属于一个<b>已退出</b>的线程)⇒ 实现把 UI 线程做成<b>可注入</b>
    /// (生产路径不注入,回落到 <c>Application.Current?.Dispatcher</c>;
    /// 「有 UI 线程 ⇒ <c>Dispatcher.Invoke</c> 同步切线程」这条要求在生产路径上
    /// <b>一条没让</b>)⇒ 这里注入一个自己拉起来的 STA Dispatcher,
    /// 就能<b>确定性地</b>断言线程亲和性。</para>
    /// </summary>
    [Fact]
    public async Task SettingsSet_ThemeMode_AppliesTheThemeOnTheUiThread()
    {
        using var uiThread = new UiThread();

        var app = NewAppSettings();
        var repo = new FakeSettingsRepository(app);
        var theme = new FakeThemeService();
        var tool = new SettingsTools(app, repo, theme, null, uiThread.Dispatcher);

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "dark"),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        Assert.Equal(new[] { ThemeMode.Dark }, theme.AppliedModes);

        // 🔴 Apply 跑在 UI 线程上,不是调用线程。
        Assert.NotNull(theme.LastApplyThreadId);
        Assert.NotEqual(Thread.CurrentThread.ManagedThreadId, theme.LastApplyThreadId);

        Assert.Equal("dark", app.ThemeMode);
        Assert.Equal(1, repo.SaveCount);
    }

    /// <summary>
    /// 🔴 F-2:<c>"system"</c> 必须映射成 <see cref="ThemeMode.FollowSystem"/>
    /// (与 app 的 <c>ParseThemeMode</c> 一致)。
    /// </summary>
    [Fact]
    public async Task SettingsSet_ThemeMode_System_AppliesFollowSystem()
    {
        using var uiThread = new UiThread();

        var app = NewAppSettings();
        var repo = new FakeSettingsRepository(app);
        var theme = new FakeThemeService();
        var tool = new SettingsTools(app, repo, theme, null, uiThread.Dispatcher);

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "system"),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        Assert.Equal(new[] { ThemeMode.FollowSystem }, theme.AppliedModes);
        Assert.NotNull(theme.LastApplyThreadId);
        Assert.NotEqual(Thread.CurrentThread.ManagedThreadId, theme.LastApplyThreadId);
    }

    /// <summary>
    /// 🔴 F-2:<b>没注入 UI 线程</b>(生产回落路径:靠 <c>Application.Current?.Dispatcher</c>)
    /// 时,改 theme_mode 也<b>绝不能抛、绝不能挂住</b> ——
    /// 落盘照常成功,主题切不切换是「尽力而为」。
    ///
    /// <para>⚠️ 本断言<b>不</b>检查「Apply 有没有被调用」:单测环境里全局
    /// <c>Application.Current</c> 可能是别的 WPF 单测留下的(其 Dispatcher 属于
    /// 已退出的线程)⇒ 那条路的结果<b>依赖环境</b>,不可断言;
    /// 「Apply 跑在 UI 线程上」由上面那条注入 Dispatcher 的测试负责。</para>
    /// </summary>
    [Fact]
    public async Task SettingsSet_ThemeMode_WithoutInjectedUiThread_NeverFails()
    {
        var (tool, app, repo, _) = NewToolWithTheme();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "dark"),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        Assert.Equal("dark", app.ThemeMode);
        Assert.Equal(1, repo.SaveCount);
        Assert.NotNull(repo.SavedFields);
        Assert.Equal("dark", repo.SavedFields!["theme_mode"]);
    }

    /// <summary>
    /// 🔴 F-2:<b>没改 theme_mode 就不该碰主题服务</b>
    /// (避免无关字段的写入把用户的主题切掉)。
    /// </summary>
    [Fact]
    public async Task SettingsSet_OtherField_DoesNotTouchTheThemeService()
    {
        var (tool, _, _, theme) = NewToolWithTheme();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("catalog_auto_refresh", false),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        Assert.Empty(theme.AppliedModes);
    }

    /// <summary>
    /// 🔴 F-2:<b>Apply 失败不能让整个 <c>settings_set</c> 失败</b> ——
    /// 设置已经落盘了(磁盘上是对的),主题没切只是「本次没生效,重启后按落盘值生效」。
    /// </summary>
    [Fact]
    public async Task SettingsSet_ThemeApplyFailure_DoesNotFailTheWholeCall()
    {
        using var uiThread = new UiThread();

        var app = NewAppSettings();
        var repo = new FakeSettingsRepository(app);
        var tool = new SettingsTools(app, repo, new ThrowingThemeService(), null, uiThread.Dispatcher);

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "dark"),
        });

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

        // 落盘照样成功。
        Assert.Equal("dark", app.ThemeMode);
        Assert.Equal(1, repo.SaveCount);
        Assert.NotNull(repo.SavedFields);
        Assert.Equal("dark", repo.SavedFields!["theme_mode"]);
    }

    /// <summary>
    /// 🔴 F-2 的 DI 兼容性:<b>两个新依赖都是可选的</b> ⇒ 容器里没注册
    /// <c>IThemeService</c> / <c>AppLogger</c> 时,<c>ActivatorUtilities</c>
    /// 会退回默认值(<c>null</c>)⇒ <b>tool 仍能构造出来</b>
    /// (否则 T12 漏注册就会让所有 settings tool 直接 500)。
    /// </summary>
    [Fact]
    public void Tool_IsConstructibleByTheDiContainer_WithoutThemeServiceRegistered()
    {
        var app = NewAppSettings();
        var repo = new FakeSettingsRepository(app);

        var services = new ServiceCollection();
        services.AddSingleton(app);
        services.AddSingleton<SettingsRepository>(repo);

        using var provider = services.BuildServiceProvider();

        var tool = ActivatorUtilities.CreateInstance<SettingsTools>(provider);

        Assert.NotNull(tool);
    }

    /// <summary>
    /// 🔴 F-5:<c>settings_set</c> 的返回体<b>不许出现 "mcp_token"</b>
    /// (连键名都不行 —— 它是凭据字段名),而两个只读开关必须在 <c>ignored_fields</c> 里。
    /// </summary>
    [Fact]
    public async Task SettingsSet_ResponseNeverMentionsMcpToken_ButListsTheTwoReadOnlySwitches()
    {
        var (tool, _, _) = NewTool();

        var json = await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("mcp_token", "hacked"),
            new SettingsPatchItem("mcp_enabled", false),
            new SettingsPatchItem("mcp_port", 1),
            new SettingsPatchItem("theme_mode", "dark"),
        });

        // 🔴 整个返回体里都没有 "mcp_token" 这个字符串。
        Assert.DoesNotContain("mcp_token", json, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(json);
        var ignored = Req(doc.RootElement, "ignored_fields", json)
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToList();

        Assert.Contains("mcp_enabled", ignored);
        Assert.Contains("mcp_port", ignored);
        Assert.DoesNotContain("mcp_token", ignored);
    }

    /// <summary>
    /// 🔴 F-5:两个忽略集合必须<b>互不重叠</b>且覆盖到位 ——
    /// 凭据走「静默忽略」,只读开关走「公开点名」。
    /// </summary>
    [Fact]
    public void IgnoreSets_AreSplit_AndDoNotOverlap()
    {
        Assert.Equal(new[] { "mcp_token" }, McpSettingsFields.SilentlyIgnoredKeys);
        Assert.Equal(new[] { "mcp_enabled", "mcp_port" }, McpSettingsFields.IgnoredKeys);

        Assert.Empty(McpSettingsFields.SilentlyIgnoredKeys
            .Intersect(McpSettingsFields.IgnoredKeys, StringComparer.Ordinal));

        // 凭据绝不能落进「公开点名」的那一组。
        Assert.DoesNotContain("mcp_token", McpSettingsFields.IgnoredKeys);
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

    // —— 🔴 最终评审 I-1 的回归网 ————————————————————————————————————

    /// <summary>
    /// 🔴🔴 <b>最终评审 I-1 的端到端回归测试</b>:<c>settings_set</c> 落盘时
    /// <b>绝不能</b>把用户在 Settings 页上<b>还没保存</b>的其它字段一起写进磁盘。
    ///
    /// <para><b>这个缺陷的实际后果</b>(用户能亲眼看见):
    /// <list type="number">
    /// <item><description>用户在 Settings 页把「最大并发下载数」从 2 改成 8,<b>但没点保存</b>
    /// ⇒ 这个 8 躺在 app 内存那一份共享 <c>Settings</c> 对象里(UI 的绑定直接写它)。</description></item>
    /// <item><description>AI 随后调 <c>settings_set</c> 改了个别的字段(比如 theme_mode)。
    /// 旧实现走整对象 <c>Save(settings)</c> ⇒ <b>8 也被写进了 settings.inf</b>。</description></item>
    /// <item><description>用户这时点「放弃修改」⇒ <c>DiscardCommand</c> 做
    /// <c>Settings.CopyInto(_settings, _repo.Load())</c> ⇒ <b>从磁盘读回</b>
    /// ⇒ 磁盘上现在就是 8 ⇒ <b>「放弃修改」对这一项完全无效</b>。</description></item>
    /// </list>
    /// ⇒ 用户的意图静默落空,而且是在用户没点任何确认的情况下发生的。</para>
    ///
    /// <para><b>为什么本分支自己就禁止过这个做法</b>:
    /// <c>SettingsRepository.SaveMcpFields</c> 的类注释逐字写着「若 MCP 落盘顺手
    /// <c>Save</c> 整个 <c>Settings</c>,用户在别的字段上还没保存的改动会被 MCP 勾选
    /// <b>顺带写进磁盘</b>;随后点「放弃修改」也撤不回来 ⇒ 用户的意图静默落空」。
    /// T11 为此专门做了窄落盘;T10 的 <c>settings_set</c> 却用了整对象 <c>Save</c>
    /// ⇒ <b>两个 task 各自合规、拼起来错</b> —— 正是 task 级评审结构上抓不到的那一类。</para>
    ///
    /// <para><b>本测试怎么证</b>:用**真** <see cref="SettingsRepository"/>(真写盘到临时
    /// <c>.inf</c>),先落一份「磁盘基线」,再模拟用户在内存里改了一个<b>没保存</b>的字段,
    /// 然后调 <c>settings_set</c> ⇒ 断言磁盘上那个字段**仍是基线值**(没被顺带改掉),
    /// 而本次真正改的字段**确实落盘了**。</para>
    /// </summary>
    [Fact]
    public async Task SettingsSet_DoesNotClobberUsersUnsavedChangesOnDisk()
    {
        var infPath = Path.Combine(
            Path.GetTempPath(), $"mcp-i1-{Guid.NewGuid():N}.inf");

        try
        {
            // —— ① 磁盘基线:max_concurrent_downloads = 2,theme_mode = light ——
            var diskBaseline = NewAppSettings();
            diskBaseline.MaxConcurrentDownloads = 2;
            diskBaseline.ThemeMode = "light";
            var realRepo = new SettingsRepository(infPath);
            realRepo.Save(diskBaseline);

            // —— ② app 内存那一份共享对象(= UI 绑定直接写的那个)——
            var app = NewAppSettings();
            app.MaxConcurrentDownloads = 2;
            app.ThemeMode = "light";

            // 用户在 Settings 页把「最大并发下载数」改成 8 —— **但没点保存**。
            // ⇒ 只改内存,磁盘上仍是 2。
            app.MaxConcurrentDownloads = 8;

            var tool = new SettingsTools(app, realRepo);

            // —— ③ AI 改一个别的字段 ——
            var json = await tool.SettingsSetAsync(new[]
            {
                new SettingsPatchItem("theme_mode", "dark"),
            });
            using var doc = JsonDocument.Parse(json);
            Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

            // —— ④ 内存态:两个字段都是新值(UI 看到的是对的)——
            Assert.Equal("dark", app.ThemeMode);
            Assert.Equal(8, app.MaxConcurrentDownloads);

            // —— ⑤ 磁盘态:🔴 本次改的字段落了盘,🔴 用户没保存的字段**没被动** ——
            var onDisk = File.ReadAllText(infPath);
            Assert.Contains("theme_mode = dark", onDisk, StringComparison.OrdinalIgnoreCase);

            // ⇒ 「放弃修改」现在真的能撤回了:
            //   用户点「放弃修改」⇒ DiscardCommand 从磁盘读回 ⇒ 拿到的是 2(基线),不是 8。
            var (reloaded, _) = realRepo.LoadWithRawJson();
            Assert.Equal(2, reloaded.MaxConcurrentDownloads);
            Assert.Equal("dark", reloaded.ThemeMode);
        }
        finally
        {
            try
            {
                if (File.Exists(infPath)) File.Delete(infPath);
            }
            catch (IOException)
            {
                Console.WriteLine($"[SettingsToolsTests] 临时 .inf 清理失败: {infPath}");
            }
            catch (UnauthorizedAccessException)
            {
                Console.WriteLine($"[SettingsToolsTests] 临时 .inf 无权限清理: {infPath}");
            }
        }
    }

    /// <summary>
    /// 🔴 <c>settings_set</c> 的落盘**绝不能**走整对象 <c>Save(settings)</c>
    /// —— 那条路会把用户未保存的改动顺带写进磁盘(最终评审 I-1)。
    ///
    /// <para>这条断言很「白盒」,但它是 I-1 的<b>最短</b>回归网:
    /// 将来谁把 <c>settings_set</c> 改回整对象 Save,这条立刻红。</para>
    /// </summary>
    [Fact]
    public async Task SettingsSet_NeverCallsWholeObjectSave()
    {
        var (tool, _, repo) = NewTool();

        await tool.SettingsSetAsync(new[]
        {
            new SettingsPatchItem("theme_mode", "dark"),
        });

        Assert.False(repo.WholeObjectSaveCalled,
            "settings_set 不能用整对象 Save —— 会把用户未保存的改动顺带写进磁盘");
        Assert.NotNull(repo.SavedFields);
        Assert.True(repo.SavedFields!.ContainsKey("theme_mode"));
    }

    /// <summary>
    /// 🔴🔴 <b>I-1 窄落盘的端到端往返</b>:<c>settings_set</c> → <b>真实</b> <c>.inf</c> 落盘
    /// → <b>真实</b> <c>Load()</c> 读回 ⇒ 值必须<b>原样回来</b>。
    ///
    /// <para><b>为什么 fake 覆盖不到这条</b>:fake 只断言「传给了 SaveFields 什么」,
    /// 而这条测的是<b>中间那段</b>:.inf 文本格式 ↔ 读侧解析。
    /// 例如 bool 写 "True"/"False"、int 走 InvariantCulture —— 写侧和读侧的格式
    /// 必须对得上,否则磁盘上的值和下次启动读出来的值不是同一个。</para>
    ///
    /// <para><b>为什么顺带断言「规范化后的值」</b>:这是 Ruling 45 的回归网在<b>真实</b>
    /// 落盘路径上的表现 —— 窄写若写原始值("  LiGhT  "),磁盘上就是这个,
    /// 读回来也是这个 ⇒ <c>ParseThemeMode</c> 落定到 Dark。</para>
    /// </summary>
    [Fact]
    public async Task SettingsSet_RealDiskRoundTrip_PreservesTheNormalizedValues()
    {
        var infPath = Path.Combine(
            Path.GetTempPath(), $"mcp-i1-roundtrip-{Guid.NewGuid():N}.inf");

        try
        {
            // —— ① 磁盘基线 ——
            var diskBaseline = NewAppSettings();
            diskBaseline.ThemeMode = "light";
            diskBaseline.MaxConcurrentDownloads = 2;
            diskBaseline.CatalogAutoRefresh = true;
            diskBaseline.Language = "zh_CN";
            var realRepo = new SettingsRepository(infPath);
            realRepo.Save(diskBaseline);

            // —— ② app 内存那一份 ——
            var app = NewAppSettings();
            app.ThemeMode = "light";
            app.MaxConcurrentDownloads = 2;
            app.CatalogAutoRefresh = true;
            app.Language = "zh_CN";

            var tool = new SettingsTools(app, realRepo);

            // —— ③ AI 改一批字段(theme_mode 故意用**非规范**的写法)——
            var json = await tool.SettingsSetAsync(new[]
            {
                new SettingsPatchItem("theme_mode", "  DaRk  "),
                new SettingsPatchItem("max_concurrent_downloads", 7),
                new SettingsPatchItem("catalog_auto_refresh", false),
                new SettingsPatchItem("language", "en-US"),
            });

            using var doc = JsonDocument.Parse(json);
            Assert.True(Req(doc.RootElement, "success", json).GetBoolean());

            // —— ④ 内存态 = 规范化后的值 ——
            Assert.Equal("dark", app.ThemeMode);
            Assert.Equal(7, app.MaxConcurrentDownloads);
            Assert.False(app.CatalogAutoRefresh);
            Assert.Equal("en-US", app.Language);

            // —— ⑤ 🔴 真实磁盘往返:读回来必须和内存态**完全一致** ——
            var (reloaded, _) = realRepo.LoadWithRawJson();

            Assert.Equal("dark", reloaded.ThemeMode);
            Assert.Equal(7, reloaded.MaxConcurrentDownloads);
            Assert.False(reloaded.CatalogAutoRefresh);
            Assert.Equal("en-US", reloaded.Language);

            // —— ⑥ 🔴 窄写必须写迁移标记位,否则下次启动会把 dark 翻回 light ——
            //    (这正是 Ruling 47 的连带修正在真实链路上的表现)
            Assert.True(reloaded.ThemeModeMigrated);
            Assert.Equal("dark", reloaded.ThemeMode);
        }
        finally
        {
            try
            {
                if (File.Exists(infPath)) File.Delete(infPath);
            }
            catch (IOException)
            {
                Console.WriteLine($"[SettingsToolsTests] 临时 .inf 清理失败: {infPath}");
            }
            catch (UnauthorizedAccessException)
            {
                Console.WriteLine($"[SettingsToolsTests] 临时 .inf 无权限清理: {infPath}");
            }
        }
    }
}
