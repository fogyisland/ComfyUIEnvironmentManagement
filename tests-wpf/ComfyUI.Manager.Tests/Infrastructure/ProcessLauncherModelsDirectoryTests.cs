using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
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
/// v1.0.0.x (2026-11-05) 回归测试:共享 models 目录在「用户改完 Settings 但不重启程序」后
/// 也必须生效。
///
/// <para><b>RED 依据(对修复前的 HEAD)</b>:<c>EnsureModelsJunctionAsync</c> 只读
/// <c>_modelsDirectory</c> —— 那是 App 启动、<see cref="ProcessLauncher"/> 构造时的快照,
/// 而 launcher 全程只构造一次(<c>App.xaml.cs</c>)。用户在 Settings 页把模型目录从 A 改到 B
/// 并点保存,下一次启动 env 仍然检查 / 重建指向 A 的 junction,B 永远建不出来 ⇒
/// <see cref="StartEnvAsync_ModelsDirectory_ComesFromDiskNotCtorSnapshot"/> 与
/// <see cref="EnsureModelsJunction_ExplicitDirectory_Wins_OverCtorSnapshot"/> 红。</para>
///
/// <para>与 locale 那次(commit e7864ed4)是同一类根因 —— 修法也一致:
/// 启动那一刻从磁盘 reload 的 <c>Settings.DefaultModelsDirectory</c> 优先,
/// 构造期快照只做兜底。</para>
/// </summary>
public sealed class ProcessLauncherModelsDirectoryTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _projectRoot;

    public ProcessLauncherModelsDirectoryTests()
    {
        _projectRoot = Path.Combine(Path.GetTempPath(), $"launcher-models-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_projectRoot);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_projectRoot, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(
                $"[ProcessLauncherModelsDirectoryTests] 临时目录清理失败: {_projectRoot} —— {ex.Message}");
        }
    }

    // ---------- helpers ----------

    /// <summary>造一个能走到「models junction 检查」这一步的最小 env(平铺布局)。</summary>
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

    /// <summary>造一个目录并返回绝对路径(当作「共享 models 目录」)。</summary>
    private string NewModelsDir(string leaf)
    {
        var dir = Path.Combine(_projectRoot, "shared", leaf);
        Directory.CreateDirectory(dir);
        return Path.GetFullPath(dir);
    }

    private ProcessLauncher NewLauncher(
        string ctorModelsDirectory, JunctionLinker linker, AppLogger? logger = null)
        => new ProcessLauncher(
            _projectRoot,
            _db.Factory,
            new EnvironmentRepository(_db.Factory),
            new ProcessStateRepository(_db.Factory),
            logger: logger,
            comfyUiStartupTimeoutSeconds: 1,
            comfyUiLocale: "",
            modelsDirectory: ctorModelsDirectory,
            linker: linker,
            logsDir: _projectRoot);

    private static Settings LoadSettingsFromDisk(string projectRoot)
        => new SettingsRepository(new LocalDataPaths(projectRoot)).Load();

    // ---------- EnsureModelsJunctionAsync:目标目录来源 ----------

    [Fact]
    public async Task EnsureModelsJunction_ExplicitDirectory_Wins_OverCtorSnapshot()
    {
        // 构造期快照 A,启动那一刻从磁盘读到的是 B ⇒ 必须用 B。
        var snapshotDir = NewModelsDir("ctor-a");
        var freshDir = NewModelsDir("disk-b");
        var linker = new RecordingJunctionLinker();
        var launcher = NewLauncher(snapshotDir, linker);
        var envRoot = Path.Combine(_projectRoot, "Envs", "explicit");
        Directory.CreateDirectory(envRoot);

        await launcher.EnsureModelsJunctionAsync(envRoot, default, freshDir);

        var created = Assert.Single(linker.Created);
        Assert.Equal(Path.Combine(envRoot, "models"), created.Link);
        Assert.Equal(freshDir, created.Target);
    }

    [Fact]
    public async Task EnsureModelsJunction_NoExplicitDirectory_FallsBackToCtorSnapshot()
    {
        // 老调用方(测试 / 脚本)只传 comfyuiRoot —— 行为必须和以前一致。
        var snapshotDir = NewModelsDir("ctor-only");
        var linker = new RecordingJunctionLinker();
        var launcher = NewLauncher(snapshotDir, linker);
        var envRoot = Path.Combine(_projectRoot, "Envs", "fallback");
        Directory.CreateDirectory(envRoot);

        await launcher.EnsureModelsJunctionAsync(envRoot);

        var created = Assert.Single(linker.Created);
        Assert.Equal(snapshotDir, created.Target);
    }

    [Fact]
    public async Task EnsureModelsJunction_BothEmpty_DoesNothing()
    {
        // 用户没配共享目录 ⇒ 走独立布局,**不能**凭空建 junction。
        var linker = new RecordingJunctionLinker();
        var launcher = NewLauncher("", linker);
        var envRoot = Path.Combine(_projectRoot, "Envs", "none");
        Directory.CreateDirectory(envRoot);

        await launcher.EnsureModelsJunctionAsync(envRoot, default, "   ");

        Assert.Empty(linker.Created);
        Assert.False(Directory.Exists(Path.Combine(envRoot, "models")));
    }

    [Fact]
    public async Task EnsureModelsJunction_ExistingLinkToSameTarget_NoRelink()
    {
        var target = NewModelsDir("same");
        var linker = new RecordingJunctionLinker();
        var launcher = NewLauncher(target, linker);
        var envRoot = Path.Combine(_projectRoot, "Envs", "same");
        Directory.CreateDirectory(envRoot);
        var modelsLink = Path.Combine(envRoot, "models");
        Directory.CreateDirectory(modelsLink);
        linker.PretendLinkExists(modelsLink, target);

        await launcher.EnsureModelsJunctionAsync(envRoot, default, target);

        // 已经指向正确目标 ⇒ 不删不建(否则每次启动都重建,ComfyUI 会看到 models 抖动)。
        Assert.Empty(linker.Created);
        Assert.True(Directory.Exists(modelsLink));
    }

    [Fact]
    public async Task EnsureModelsJunction_ExistingLinkToOldTarget_IsRelinked()
    {
        var oldTarget = NewModelsDir("old");
        var newTarget = NewModelsDir("new");
        var linker = new RecordingJunctionLinker();
        var launcher = NewLauncher(oldTarget, linker);
        var envRoot = Path.Combine(_projectRoot, "Envs", "relink");
        Directory.CreateDirectory(envRoot);
        var modelsLink = Path.Combine(envRoot, "models");
        Directory.CreateDirectory(modelsLink);
        linker.PretendLinkExists(modelsLink, oldTarget);

        await launcher.EnsureModelsJunctionAsync(envRoot, default, newTarget);

        var created = Assert.Single(linker.Created);
        Assert.Equal(newTarget, created.Target);
    }

    [Fact]
    public async Task EnsureModelsJunction_RelativeDirectory_AnchorsAtProjectRoot()
    {
        // settings.inf 可能是手改写进去的相对路径 —— 必须按 projectRoot 解析,
        // 不能落到进程 CWD(否则同一份配置在不同启动方式下指向不同目录)。
        var linker = new RecordingJunctionLinker();
        var launcher = NewLauncher("", linker);
        var envRoot = Path.Combine(_projectRoot, "Envs", "relative");
        Directory.CreateDirectory(envRoot);

        await launcher.EnsureModelsJunctionAsync(envRoot, default, "Models");

        var created = Assert.Single(linker.Created);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_projectRoot, "Models")),
            created.Target);
    }

    // ---------- 用户报的缺陷:改完 Settings 不重启也应该生效 ----------

    [Fact]
    public async Task StartEnvAsync_ModelsDirectory_ComesFromDiskNotCtorSnapshot()
    {
        var env = SeedFlatEnv("reload");
        var ctorDir = NewModelsDir("ctor");
        var diskDir = NewModelsDir("disk");

        // App 启动:launcher 构造,快照 = ctorDir(落盘的 settings 此刻没有共享目录)
        var linker = new RecordingJunctionLinker();
        using var launcher = NewLauncher(ctorDir, linker);

        // 用户在 Settings 页把模型目录改成 diskDir 并点保存 —— 只落盘,不重建 launcher
        var saved = LoadSettingsFromDisk(_projectRoot);
        saved.DefaultModelsDirectory = diskDir;
        new SettingsRepository(new LocalDataPaths(_projectRoot)).Save(saved);

        // 下一次启动 env:junction 必须指向 diskDir。
        // 这个 env 的 python 是假的 ⇒ 走到 Process.Start 会抛 ServiceLaunchException,
        // 但 junction 那段在那之前就完成了,正是我们要断言的部分。
        try { await launcher.StartEnvAsync(env, stageProgress: null, logProgress: null); }
        catch (Exception ex) when (ex is ServiceLaunchException or InvalidOperationException)
        {
            // 预期:假 python 启不来。这里只关心 junction 已经按磁盘设置建好。
        }

        var created = Assert.Single(linker.Created);
        Assert.Equal(Path.Combine(Path.GetFullPath(env.RootPath), "models"), created.Link);
        Assert.Equal(diskDir, created.Target);
        Assert.NotEqual(ctorDir, created.Target);
    }

    /// <summary>
    /// 不碰真实文件系统的 junction 替身:CreateAsync 在磁盘上建一个普通目录顶替
    /// (让 <c>Directory.Exists</c> / <c>Directory.Delete</c> 这两步走真实分支),
    /// GetTargetAsync 回放登记表。
    /// </summary>
    private sealed class RecordingJunctionLinker : JunctionLinker
    {
        private readonly Dictionary<string, string> _links =
            new(StringComparer.OrdinalIgnoreCase);

        public List<(string Link, string Target)> Created { get; } = new();

        public void PretendLinkExists(string linkPath, string targetPath)
            => _links[Path.GetFullPath(linkPath)] = Path.GetFullPath(targetPath);

        public override Task CreateAsync(
            string linkPath, string targetPath, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var linkFull = Path.GetFullPath(linkPath);
            var targetFull = Path.GetFullPath(targetPath);
            Created.Add((linkFull, targetFull));
            _links[linkFull] = targetFull;
            Directory.CreateDirectory(linkFull);
            return Task.CompletedTask;
        }

        public override Task<string?> GetTargetAsync(
            string linkPath, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var linkFull = Path.GetFullPath(linkPath);
            return Task.FromResult<string?>(
                _links.TryGetValue(linkFull, out var target) ? target : null);
        }
    }
}
