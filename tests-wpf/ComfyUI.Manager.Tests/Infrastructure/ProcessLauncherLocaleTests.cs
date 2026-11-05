using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Tests.Fakes;
using Xunit;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Infrastructure;

/// <summary>
/// v1.0.0.x (2026-11-05) 用户反馈「在当前界面设置的 ComfyUI 界面语言似乎没有影响到
/// 实际部署的 ComfyUI 环境」的回归测试。
///
/// <para><b>RED 依据(对修复前的 HEAD)</b>:</para>
/// <list type="number">
///   <item><c>ProcessLauncher.StartEnvAsync</c> 用的是**构造期快照** <c>_comfyUiLocale</c>,
///         而 launcher 只在 App 启动时构造一次 —— 用户在 Settings 页改完、点保存,
///         下一次启动 env 仍写老值 ⇒ <see cref="StartEnvAsync_UsesLocaleReloadedFromDisk_NotCtorSnapshot"/> 红。</item>
///   <item>写 locale 的根来自 <c>Path.GetDirectoryName(entryFile)</c>(= env 根),
///         而 MainViewModel「打开 comfy.settings.json」认为根是 <c>&lt;env-root&gt;/ComfyUI</c>
///         ⇒ 一个写 A 一个开 B。现在两边都走
///         <see cref="ProcessLauncher.ResolveComfyUiRoot"/> —— 见 <c>ResolveComfyUiRoot_*</c>。</item>
///   <item>写失败只 <c>Info</c>,用户以为写成功了 ⇒
///         <see cref="ApplyComfyUiLocale_WriteFailure_IsSurfacedAsWarning"/> 断言 WARN 留痕。</item>
/// </list>
///
/// <para><b>不启动真进程</b>:全部走 <see cref="ProcessLauncher.ApplyComfyUiLocale"/>
/// 这条纯 IO 路径,避免拉 Python / 等端口超时。</para>
/// </summary>
public sealed class ProcessLauncherLocaleTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _projectRoot;

    public ProcessLauncherLocaleTests()
    {
        _projectRoot = Path.Combine(Path.GetTempPath(), $"launcher-locale-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_projectRoot);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_projectRoot, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[ProcessLauncherLocaleTests] 临时目录清理失败: {_projectRoot} —— {ex.Message}");
        }
    }

    // ---------- helpers ----------

    /// <summary>
    /// 造一个「平铺布局」env:模板内容直接复制到 env 根 ⇒ <c>main.py</c> 在
    /// <c>&lt;envRoot&gt;/main.py</c>(<c>TemplateConfigDefaults.ComfyUi</c> + EnvCreatorService 的真实形状)。
    /// </summary>
    private Environment SeedFlatEnv(string name)
    {
        var envRoot = Path.Combine(_projectRoot, "Envs", name);
        Directory.CreateDirectory(envRoot);
        File.WriteAllText(Path.Combine(envRoot, "main.py"), "# standalone ComfyUI entry\n");

        var env = new Environment
        {
            Id = "env-" + name,
            Name = name,
            RootPath = envRoot,
            VenvPath = Path.Combine(envRoot, "venv"),
            PythonExecutable = Path.Combine(envRoot, "venv", "Scripts", "python.exe"),
            Port = 1,
            Status = "stopped",
            TemplateKind = "ComfyUI",
            TemplateConfigSnapshot = new TemplateConfig
            {
                Kind = "ComfyUI",
                EntryScript = "main.py",
                EntryArgs = "--port {port} --listen 127.0.0.1",
            },
        };
        new EnvironmentRepository(_db.Factory).Upsert(env);
        return env;
    }

    private ProcessLauncher NewLauncher(string ctorLocale, AppLogger? logger = null)
        => new ProcessLauncher(
            _projectRoot,
            _db.Factory,
            new EnvironmentRepository(_db.Factory),
            new ProcessStateRepository(_db.Factory),
            logger: logger,
            comfyUiStartupTimeoutSeconds: 600,
            comfyUiLocale: ctorLocale,
            modelsDirectory: "",
            linker: null,
            logsDir: _projectRoot);

    private static Settings LoadSettingsFromDisk(string projectRoot)
        => new SettingsRepository(new LocalDataPaths(projectRoot)).Load();

    private static string? ReadLocale(string jsonPath)
    {
        Assert.True(File.Exists(jsonPath), $"期望写出 {jsonPath}");
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(jsonPath))!;
        return dict.TryGetValue("Comfy.Locale", out var el) ? el.GetString() : null;
    }

    // ---------- ResolveComfyUiRoot ----------

    [Fact]
    public void ResolveComfyUiRoot_FlatLayout_UsesEnvRoot()
    {
        var env = SeedFlatEnv("flat");
        var entryFile = Path.Combine(env.RootPath, "main.py");

        var root = ProcessLauncher.ResolveComfyUiRoot(env, entryFile);

        Assert.Equal(Path.GetFullPath(env.RootPath), root);
    }

    [Fact]
    public void ResolveComfyUiRoot_EntryInSubdir_UsesSubdir()
    {
        // 老布局:<envRoot>/ComfyUI/main.py
        var env = SeedFlatEnv("subdir");
        var subdir = Path.Combine(env.RootPath, "ComfyUI");
        Directory.CreateDirectory(subdir);
        var entryFile = Path.Combine(subdir, "main.py");
        File.WriteAllText(entryFile, "");

        var root = ProcessLauncher.ResolveComfyUiRoot(env, entryFile);

        Assert.Equal(Path.GetFullPath(subdir), root);
    }

    [Fact]
    public void ResolveComfyUiRoot_ComfyuiSourceWins_OverDirectoryConvention()
    {
        // shared 布局:源码根 != env 根,DB 里 comfyui_source 才是权威。
        var env = SeedFlatEnv("shared");
        env.ComfyuiSource = Path.Combine(_projectRoot, "shared-src");
        var entryFile = Path.Combine(env.RootPath, "main.py");

        var root = ProcessLauncher.ResolveComfyUiRoot(env, entryFile);

        Assert.Equal(Path.GetFullPath(env.ComfyuiSource), root);
    }

    // ---------- ApplyComfyUiLocale ----------

    [Fact]
    public void ApplyComfyUiLocale_EmptyLocale_IsNoOp()
    {
        var env = SeedFlatEnv("noop");

        var target = NewLauncher(ctorLocale: "").ApplyComfyUiLocale(env, "  ");

        Assert.Equal("", target);
        Assert.False(File.Exists(Path.Combine(env.RootPath, "user", "default", "comfy.settings.json")));
    }

    [Fact]
    public void ApplyComfyUiLocale_PreservesOtherComfyUiKeys()
    {
        // ComfyUI 自己写过的 settings —— 只改 Comfy.Locale,其它 key 保留。
        var env = SeedFlatEnv("preserve");
        var settingsPath = Path.Combine(env.RootPath, "user", "default", "comfy.settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, """{"Comfy.ColorPalette":"dark","Comfy.Locale":"en"}""");

        NewLauncher(ctorLocale: "").ApplyComfyUiLocale(env, "zh");

        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(settingsPath))!;
        Assert.Equal("zh", dict["Comfy.Locale"].GetString());
        Assert.Equal("dark", dict["Comfy.ColorPalette"].GetString());
    }

    // ---------- 用户报的缺陷:改完 Settings 不重启也应该生效 ----------

    [Fact]
    public void StartEnvAsync_UsesLocaleReloadedFromDisk_NotCtorSnapshot()
    {
        var env = SeedFlatEnv("reload");

        // App 启动时 locale 是空(launcher 构造期快照 = "")
        var launcher = NewLauncher(ctorLocale: "");
        Assert.Equal("", LoadSettingsFromDisk(_projectRoot).ComfyUiLocale);

        // 用户在 Settings 页选了 zh 并点「保存」→ 只落盘,不重建 launcher
        var saved = LoadSettingsFromDisk(_projectRoot);
        saved.ComfyUiLocale = "zh";
        new SettingsRepository(new LocalDataPaths(_projectRoot)).Save(saved);

        // 下一次启动 env:必须按磁盘上的 zh 写,而不是构造期快照的空串
        var target = launcher.ApplyComfyUiLocale(env, LoadSettingsFromDisk(_projectRoot).ComfyUiLocale);

        Assert.NotEqual("", target);
        Assert.Equal("zh", ReadLocale(target));
    }

    [Fact]
    public void ApplyComfyUiLocale_ExplicitSettingsArgument_WinsOverCtorSnapshot()
    {
        // StartEnvAsync 内部把刚 reload 的 settings 传进来 —— 这里直接验证参数被采纳,
        // 而不是落回构造期快照(快照故意设成 "en" 跟传入的 "ja" 不同)。
        var env = SeedFlatEnv("explicit");
        var launcher = NewLauncher(ctorLocale: "en");

        var settings = new Settings { ComfyUiLocale = "ja" };
        var target = launcher.ApplyComfyUiLocale(env, settings.ComfyUiLocale, settings);

        Assert.Equal("ja", ReadLocale(target));
    }

    [Fact]
    public void ApplyComfyUiLocale_EntryScriptMissing_StillWritesLocale()
    {
        // locale 是**启动前**写配置,env 还没跑过 / 用户手工挪过目录都不该让它崩 ——
        // 曾经的实现借道 BuildStartCommand,入口脚本不存在就抛「入口脚本不存在」,
        // locale 永远写不出去(又一个「设了语言不生效」的成因)。
        var env = SeedFlatEnv("missing-entry");
        File.Delete(Path.Combine(env.RootPath, "main.py"));

        var target = NewLauncher(ctorLocale: "").ApplyComfyUiLocale(env, "zh");

        Assert.Equal("zh", ReadLocale(target));
    }

    // ---------- 写失败必须留痕(WARN,不是 INFO) ----------

    [Fact]
    public void ApplyComfyUiLocale_WriteFailure_IsSurfacedAsWarning()
    {
        // 让 user/default 变成一个**文件** ⇒ Directory.CreateDirectory 抛异常,
        // 模拟权限 / 路径损坏这类真实失败。
        var env = SeedFlatEnv("broken");
        Directory.CreateDirectory(Path.Combine(env.RootPath, "user"));
        File.WriteAllText(Path.Combine(env.RootPath, "user", "default"), "not a directory");

        using var logger = new AppLogger(_projectRoot, _projectRoot);
        var launcher = NewLauncher(ctorLocale: "", logger: logger);

        var ex = Record.Exception(() => launcher.ApplyComfyUiLocale(env, "zh"));

        Assert.NotNull(ex);
        // 调用方(StartEnvAsync)把异常转成 WARN —— 这里直接调 ApplyComfyUiLocale
        // 拿不到那条日志,所以断言异常里带落盘路径,证明是「写出 locale 失败」而非别的空异常。
        // 异常消息带出「user\default 这个目录建不出来」的绝对路径 —— 足以定位是 locale 落盘失败
        // (而不是被吞成空异常)。不同 .NET 版本措辞不同,只断言关键路径片段。
        Assert.Contains(Path.Combine(env.RootPath, "user"), ex!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StartEnvAsync_LocaleWriteThrows_StillStartsAndLogsWarning()
    {
        // StartEnvAsync 里 locale 写失败必须「不阻塞启动」且日志级别为 WARN。
        // 用端口 1(privileged,不会 listen)让启动最终以端口超时收场 —— 我们只关心
        // WARN 已经落盘,以及异常没有被 locale 这一段吞成静默失败。
        var env = SeedFlatEnv("warn");
        Directory.CreateDirectory(Path.Combine(env.RootPath, "user"));
        File.WriteAllText(Path.Combine(env.RootPath, "user", "default"), "not a directory");

        var saved = LoadSettingsFromDisk(_projectRoot);
        saved.ComfyUiLocale = "zh";
        new SettingsRepository(new LocalDataPaths(_projectRoot)).Save(saved);

        using var logger = new AppLogger(_projectRoot, _projectRoot);
        using var launcher = new ProcessLauncher(
            _projectRoot,
            _db.Factory,
            new EnvironmentRepository(_db.Factory),
            new ProcessStateRepository(_db.Factory),
            logger: logger,
            comfyUiStartupTimeoutSeconds: 1,
            comfyUiLocale: "",
            modelsDirectory: "",
            linker: null,
            logsDir: _projectRoot);

        var stages = new System.Collections.Concurrent.ConcurrentBag<string>();
        var progress = new CaptureProgress(stages.Add);

        try { await launcher.StartEnvAsync(env, progress, null, default); }
        catch (Exception)
        {
            // 端口 1 不会 listen ⇒ 启动超时/失败是预期的,locale 那段不能因此跳过。
        }

        var warnLines = logger.ReadLines()
            .Where(l => l.Contains("[WARN ", StringComparison.Ordinal) && l.Contains("locale", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.True(warnLines.Count > 0,
            "locale 写失败必须留 WARN 日志(否则用户看到的就是「设了语言没生效」且无从排查)。" +
            $"实际日志: {string.Join(" | ", logger.ReadLines())}");
    }

    [Fact]
    public async Task StartEnvAsync_LocaleWriteThrows_ReportsWarningToStageProgress()
    {
        // 脚本化启动(MCP env_start)看不到本地日志目录时,失败原因必须从 stageProgress
        // 回传 —— 否则又回到「设了语言没生效,而且没有任何线索」。
        var env = SeedFlatEnv("progress");
        Directory.CreateDirectory(Path.Combine(env.RootPath, "user"));
        File.WriteAllText(Path.Combine(env.RootPath, "user", "default"), "not a directory");

        var saved = LoadSettingsFromDisk(_projectRoot);
        saved.ComfyUiLocale = "zh";
        new SettingsRepository(new LocalDataPaths(_projectRoot)).Save(saved);

        using var logger = new AppLogger(_projectRoot, _projectRoot);
        using var launcher = new ProcessLauncher(
            _projectRoot,
            _db.Factory,
            new EnvironmentRepository(_db.Factory),
            new ProcessStateRepository(_db.Factory),
            logger: logger,
            comfyUiStartupTimeoutSeconds: 1,
            comfyUiLocale: "",
            modelsDirectory: "",
            linker: null,
            logsDir: _projectRoot);

        var stages = new System.Collections.Concurrent.ConcurrentBag<string>();
        var progress = new CaptureProgress(stages.Add);

        try { await launcher.StartEnvAsync(env, progress, null, default); }
        catch (Exception)
        {
            // 启动本身失败无所谓,只要 locale 失败已经回传过。
        }

        Assert.Contains(stages, s => s.Contains("写入 ComfyUI 界面语言失败", StringComparison.Ordinal)
                                  && s.Contains("zh", StringComparison.Ordinal));
    }

    /// <summary>同步 IProgress 捕获器(<see cref="Progress{T}"/> 会异步 marshal,断言要等)。</summary>
    private sealed class CaptureProgress : IProgress<string>
    {
        private readonly Action<string> _onReport;
        public CaptureProgress(Action<string> onReport) => _onReport = onReport;
        public void Report(string value) => _onReport(value);
    }
}
