using System;
using System.IO;
using System.Threading;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Tests.Fakes;
using Xunit;

namespace ComfyUI.Manager.Tests.Infrastructure;

/// <summary>
/// v1.0.0.x (2026-11-05) 回归测试:<see cref="ProcessLauncher"/> 里另外两个
/// 「构造期快照」也必须在用户改完 Settings 后立即生效 ——
/// 日志目录(<c>Settings.LogDirectory</c>)与启动就绪超时
/// (<c>Settings.ComfyUiStartupTimeoutSeconds</c>)。
///
/// <para><b>RED 依据(对修复前的 HEAD)</b>:<c>LogFilePath</c> 用构造期的
/// <c>_logsDir</c>、<c>StartEnvAsync</c> 用构造期的 <c>_startupTimeoutSeconds</c>,
/// 而 launcher 只在 App 启动时构造一次 ⇒ 用户改了设置、下次启动 env / 下次写日志
/// 仍是老值 ⇒ <see cref="LogFilePath_FollowsSettingsLogDirectory_WithoutRestart"/> 红。</para>
///
/// <para>和 locale(e7864ed4)、models 目录(8b626f98)是同一类根因;本条把
/// <c>ProcessLauncher</c> 里剩下的 Settings 派生字段一次清完。</para>
/// </summary>
public sealed class ProcessLauncherLogsDirectoryTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _projectRoot;

    public ProcessLauncherLogsDirectoryTests()
    {
        _projectRoot = Path.Combine(Path.GetTempPath(), $"launcher-logs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_projectRoot);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_projectRoot, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(
                $"[ProcessLauncherLogsDirectoryTests] 临时目录清理失败: {_projectRoot} —— {ex.Message}");
        }
    }

    // ---------- helpers ----------

    private ProcessLauncher NewLauncher(string ctorLogsDir)
        => new ProcessLauncher(
            _projectRoot,
            _db.Factory,
            new EnvironmentRepository(_db.Factory),
            new ProcessStateRepository(_db.Factory),
            logger: null,
            comfyUiStartupTimeoutSeconds: 600,
            comfyUiLocale: "",
            modelsDirectory: "",
            linker: null,
            logsDir: ctorLogsDir);

    private void SaveLogDirectory(string? logDirectory)
    {
        var settings = new SettingsRepository(new LocalDataPaths(_projectRoot)).Load();
        settings.LogDirectory = logDirectory ?? "";
        new SettingsRepository(new LocalDataPaths(_projectRoot)).Save(settings);
    }

    private static string ExpectedOperationLog(
        string baseDir, string envName, DateTime date)
        => Path.GetFullPath(AppLogger.OperationLogPath(envName, date, baseDir));

    // ---------- Settings.LogDirectory:改完不重启也生效 ----------

    [Fact]
    public void LogFilePath_FollowsSettingsLogDirectory_WithoutRestart()
    {
        var ctorDir = Path.Combine(_projectRoot, "logs-at-startup");
        Directory.CreateDirectory(ctorDir);
        using var launcher = NewLauncher(ctorDir);

        // 用户在 Settings 页把日志目录改到另一处并点保存 —— 只落盘,不重建 launcher
        var newDir = Path.Combine(_projectRoot, "logs-after-change");
        Directory.CreateDirectory(newDir);
        SaveLogDirectory(newDir);

        var date = new DateTime(2026, 11, 5);
        var actual = launcher.LogFilePath("MyEnv", "env-1", date);

        Assert.Equal(ExpectedOperationLog(newDir, "MyEnv", date), Path.GetFullPath(actual));
        Assert.NotEqual(ExpectedOperationLog(ctorDir, "MyEnv", date), Path.GetFullPath(actual));
    }

    [Fact]
    public void LogFilePath_SettingsLogDirectoryCleared_FallsBackToCtorDirectory()
    {
        // 用户把日志目录清空:磁盘上是空串 ⇒ 回落构造期值(程序启动时那个目录),
        // **不能**因为解析不出来就抛异常 / 写到相对路径(那会落到进程 CWD)。
        var startDir = Path.Combine(_projectRoot, "logs-explicit");
        Directory.CreateDirectory(startDir);
        using var launcher = NewLauncher(startDir);
        SaveLogDirectory(startDir);

        var date = new DateTime(2026, 11, 5);
        Assert.Equal(
            ExpectedOperationLog(startDir, "Env", date),
            Path.GetFullPath(launcher.LogFilePath("Env", "env-1", date)));

        SaveLogDirectory(logDirectory: null);
        // 落盘后确认磁盘上真的是空值(否则下面的断言只是在测「没变」)。
        Assert.True(string.IsNullOrWhiteSpace(
            new SettingsRepository(new LocalDataPaths(_projectRoot)).Load().LogDirectory));

        // 过了探测节流窗口才能看到新的 mtime。
        Thread.Sleep(TimeSpan.FromMilliseconds(2200));

        Assert.Equal(
            ExpectedOperationLog(startDir, "Env", date),
            Path.GetFullPath(launcher.LogFilePath("Env", "env-1", date)));
    }

    [Fact]
    public void LogFilePath_SecondChange_IsPickedUpAfterProbeInterval()
    {
        var dirA = Path.Combine(_projectRoot, "logs-a");
        var dirB = Path.Combine(_projectRoot, "logs-b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        using var launcher = NewLauncher(dirA);
        SaveLogDirectory(dirA);

        var date = new DateTime(2026, 11, 5);
        Assert.Equal(
            ExpectedOperationLog(dirA, "Env", date),
            Path.GetFullPath(launcher.LogFilePath("Env", "env-1", date)));

        SaveLogDirectory(dirB);
        Thread.Sleep(TimeSpan.FromMilliseconds(2200));

        Assert.Equal(
            ExpectedOperationLog(dirB, "Env", date),
            Path.GetFullPath(launcher.LogFilePath("Env", "env-1", date)));
    }

    [Fact]
    public void LogFilePath_RepeatedCalls_ReturnSamePathAndStayCheap()
    {
        // 每行日志都会调一次 —— 同一个探测窗口内必须稳定返回同一路径(不受 mtime 抖动影响)。
        var dir = Path.Combine(_projectRoot, "logs-stable");
        Directory.CreateDirectory(dir);
        SaveLogDirectory(dir);
        using var launcher = NewLauncher(dir);

        var date = new DateTime(2026, 11, 5);
        var first = launcher.LogFilePath("Env", "env-1", date);
        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(first, launcher.LogFilePath("Env", "env-1", date));
        }
    }

    // ---------- Settings.ComfyUiStartupTimeoutSeconds:改完不重启也生效 ----------

    [Theory]
    [InlineData(120, 600, 120)]   // 磁盘值 > 0 ⇒ 用它
    [InlineData(0, 45, 45)]       // 磁盘值非法 ⇒ 回落构造期快照
    [InlineData(-3, 600, 600)]
    public void ResolveStartupTimeoutSeconds_DiskValueWins_WhenPositive(
        int diskValue, int ctorFallback, int expected)
    {
        var settings = new Settings { ComfyUiStartupTimeoutSeconds = diskValue };

        Assert.Equal(expected,
            ProcessLauncher.ResolveStartupTimeoutSeconds(settings, ctorFallback));
    }

    [Fact]
    public void ResolveStartupTimeoutSeconds_NullSettings_FallsBackToCtor()
    {
        Assert.Equal(45, ProcessLauncher.ResolveStartupTimeoutSeconds(null, 45));
    }

    [Fact]
    public void StartupTimeoutSeconds_Property_StillReportsCtorValue()
    {
        // 属性是诊断用的「构造期值」,别因为改成实时读盘就让它变成 0 / 抛异常。
        using var launcher = new ProcessLauncher(
            _projectRoot,
            _db.Factory,
            new EnvironmentRepository(_db.Factory),
            new ProcessStateRepository(_db.Factory),
            logger: null,
            comfyUiStartupTimeoutSeconds: 0,   // 非法值 → 归一到 600
            comfyUiLocale: "",
            modelsDirectory: "",
            linker: null,
            logsDir: _projectRoot);

        Assert.Equal(600, launcher.StartupTimeoutSeconds);
    }
}
