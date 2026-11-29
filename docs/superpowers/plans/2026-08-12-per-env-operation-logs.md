# v0.6.12 Per-Env Operation Logs + Settings Log Path — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:**
1. 修复 env-list "查看日志" LogViewer 显示空白的 bug(写 STA test 验证,如不过则修)
2. 把 per-env 日志从 `logs/{envId}.log`(单文件,无滚动)改为 `Logs/operation-{envName}-{date}.log`(日切 + 按环境名),且纳入 AppLogger 统管
3. 在 Settings 加日志路径设置(LogDirectory,空 = 用默认 `<projectRoot>/Logs`)

**Architecture:**
- **AppLogger** 接受可注入 `DirectoryInfo` 根路径 + `OperationLogPath(envName, date)` 静态方法(`Logs/operation-{envName}-{date}.log`,envName 经过文件名净化);新增 `WriteOperation(envName, message)` 方法
- **ProcessLauncher** `LogFilePath(envId)` 重构为 `LogFilePath(envName, envId)`(envName 由调用方传,envId 保留为 fallback 兼容)
- **EnvironmentListViewModel** `ShowLog(env)` 改用 `env.Name` + 当天日期组合新路径
- **Settings** 加 `LogDirectory`字段(空 = 默认 `<projectRoot>/Logs`),SettingsViewModel + SettingsView 加 UI row,`SettingsDefaults.Apply` 处理空值
- **env-list log viewer bug**: 写 STA test 用真 log 文件 + 真 LogViewerDialog 验证 Lines > 0 + ListBox 显示;若 test 失败就定位修

**Tech Stack:** WPF .NET 8 / C# 12 · xUnit · `Microsoft.Data.Sqlite` · hand-rolled MVVM · STA-thread load test 走 `WpfTestResources.EnsureLoaded(PaletteVariant)` · 中文 UI 文案(xaml 硬编码,无 i18n)

**base SHA:** `e3ebaa4`(v0.6.11 SDD D1 SHIP,HEAD)
**target:** `e3ebaa4..HEAD`,6-7 commits on `v0.6.12-per-env-logs` branch
**baseline tests:** 795/1/1(v0.6.11 baseline,1 FAIL pre-existing flaky `ProcessLauncherProgressTests`)+ ~24 新测试 = ~819/1/1

---

## Global Constraints

| # | Constraint | Source |
|---|---|---|
| G1 | per-env 日志路径 `Logs/operation-{envName}-{date}.log`,envName 经过文件名净化(不允许 `/\:*?"<>`) | spec §2 |
| G2 | date 格式 `yyyy-MM-dd`,取 `DateTime.Now` 本地时区 | spec §2 |
| G3 | AppLogger 现有 `Logs/yyyy-MM-dd.log` 系统日志保留,**不动** | spec §3 |
| G4 | `LogDirectory` Settings 字段为空 = default `<projectRoot>/Logs`;非空 = 相对/绝对路径,落到 AppLogger + ProcessLauncher + 各 subsystem | spec §6 |
| G5 | `LogDirectory` 变更后**不**自动迁移旧文件,只在创建新文件时用新路径 | spec §7 |
| G6 | envName 重复(UNIQUE 约束已保证 DB 唯一)不算场景,但文件名净化要处理 `firstEnv` ↔ `first env` 等边界 | spec §2 |
| G7 | 文件名净化:替换非法字符为 `_`,截断到 100 字符,空字符串 fallback `"unknown"` | spec §2 |
| G8 | **不**改 `LogTailer` 逻辑(继续 poll 文件,不断 emit new lines) | spec §4 |
| G9 | **不**改 `LogViewerViewModel`/`LogViewer.xaml` 数据形状(只是 file path 变) | spec §4 |
| G10 | bug 诊断必须先写 STA test,test pass 直接 close task,test fail 即定位数据绑定问题修 | spec §1 |
| G11 | 不 bump version / 不发 release zip / 无 ledger 提交 | `feedback_no_rebuild_zip.md` |
| G12 | 中文 UI 文案,i18n 不变 | `feedback_workflow.md` |
| G13 | 所有 Theme.xaml 新增 Setter 必须 property-element + `DynamicResource` —— v0.6.9.2 教训(参见 `feedback_wpf_style_setter_dynamic_resource.md`) | 跨 SDD 约定 |
| G14 | STA load test 走 `WpfTestResources.EnsureLoaded(PaletteVariant)` helper(`tests-wpf/.../WpfTestResources.cs:59`),不自己 new Application | v0.6.9.3 教训 |
| G15 | `AppLogger` 是所有 subsystem 默认构造时拿到的可空参数(默认 `null`,生产 DI 注入) | 既有约定 |
| G16 | 不改 `LogViewerDialog.xaml` 的 Background/Icon 解析失败 crash 问题(已知行为,跟 v0.6.9.2 一样) | 既有 |

---

## File Structure

**新建**(测试):

| 文件 | 测试数 | 用途 |
|---|---|---|
| `tests-wpf/ComfyUI.Manager.Tests/Views/LogViewerDialogLoadTests.cs` | 2 STA tests | bug 诊断 T1 |
| `tests-wpf/ComfyUI.Manager.Tests/Services/AppLoggerOperationLogTests.cs` | 6 tests | AppLogger per-env 写 + 文件名净化 + 路径 |
| `tests-wpf/ComfyUI.Manager.Tests/Models/SettingsLogDirectoryTests.cs` | 4 tests | Settings.LogDirectory 默认 + 序列化 |
| `tests-wpf/ComfyUI.Manager.Tests/ViewModels/SettingsViewModelLogDirectoryTests.cs` | 3 tests | SettingsViewModel LogDirectory Binding |

**修改**(实现):

| 文件 | 改动 |
|---|---|
| `src-wpf/ComfyUI.Manager/Services/AppLogger.cs` | 加 `OperationLogPath(envName, date, baseDir?)` static + `WriteOperation(envName, message)` instance + 接受可选 `DirectoryInfo` 根 |
| `src-wpf/ComfyUI.Manager/Infrastructure/ProcessLauncher.cs` | `LogFilePath(string envId)` → `LogFilePath(string envName, string envId)`(envName 优先,fallback envId) |
| `src-wpf/ComfyUI.Manager/ViewModels/EnvironmentListViewModel.cs` | `ShowLog(env)` 传 `env.Name` + `env.Id` + 当天 date |
| `src-wpf/ComfyUI.Manager/Models/Settings.cs` | 加 `LogDirectory`字段(默认 `""`) |
| `src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs` | 加 `LogDirectory` 属性 + getter/setter |
| `src-wpf/ComfyUI.Manager/Views/SettingsView.xaml` | 加 LogDirectory row → TextBox + 浏览按钮 |
| `src-wpf/ComfyUI.Manager/Services/SettingsDefaults.cs` | 空值填默认路径(如果 LogDirectory 不存在,fallback) |
| `src-wpf/ComfyUI.Manager/App.xaml.cs` | LogDirectory 注入 AppLogger + ProcessLauncher |
| `src-wpf/ComfyUI.Manager/Resources/PageLocalizable.resx` | 加 LogDirectory label() resx key |

**测试 ctor 适配**:

| 文件 | 改动数 |
|---|---|
| `tests-wpf/ComfyUI.Manager.Tests/Services/ProcessLauncherTests.cs` | 既有 ctor 加 `LogDirectory` 参数(默认值) |
| `tests-wpf/ComfyUI.Manager.Tests/Services/BaseEnvInstallerTests.cs` | 有的传 AppLogger + LogDirectory,有的不传 |
| `tests-wpf/ComfyUI.Manager.Tests/ViewModels/EnvironmentListViewModelTests.cs` | 既有 ctor 看情况 |

---

## Tasks

### Task 1: Bug 诊断 — STA test 验证 LogViewer 不为空

**Files:**
- Create: `tests-wpf/ComfyUI.Manager.Tests/Views/LogViewerDialogLoadTests.cs`

**Interfaces:**
- Consumes: `LogViewerDialog` (existing), `LogTailer` (existing), `LogViewerViewModel` (existing)
- Produces: `LogViewerDialogLoadTests` with 2 STA tests — 一个设计为 fail(空 log),一个设计为 pass(有内容 log)

**目的:** 验证 LogViewer 在正确的文件 + 正确的 VM 下能显示 Lines > 0。如果 test pass → bug 是 user-specific 状态(stale DB / 环境 status 不对),不是 LogViewer 代码,close task。如果 test fail → 数据绑定 bug,定位修。

#### Step 1.1: 写 2 STA test(1 PASS + 1 FAIL sanity)

Create `tests-wpf/ComfyUI.Manager.Tests/Views/LogViewerDialogLoadTests.cs`:

```csharp
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Tests.Fakes;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views;
using Xunit;

namespace ComfyUI.Manager.Tests.Views;

/// <summary>
/// v0.6.12 STA 集成测试:实测 LogViewerDialog + LogTailer + LogViewerViewModel
/// 在 STA UI 线程下能否把文件内容渲染到 ListBox。
///
/// 用户报"env-list 点查看日志 → 日志为空的"。本测试创建 1 个 真 log 文件 + 真 LogTailer +
/// 真 LogViewerDialog,断言 ListBox 渲染 ≥ 1 行。如果 FAIL → 数据绑定 bug。
/// </summary>
public class LogViewerDialogLoadTests : IDisposable
{
    private readonly string _tmpFile;
    private LogViewerDialog? _dlg;

    public LogViewerDialogLoadTests()
    {
        WpfTestResources.EnsureLoaded(PaletteVariant.Light);
        _tmpFile = Path.Combine(Path.GetTempPath(), $"logviewer-test-{Guid.NewGuid():N}.log");
        File.WriteAllLines(_tmpFile, new[]
        {
            "[12:00:00] line 1",
            "[12:00:01] line 2",
            "[12:00:02] line 3",
        });
    }

    public void Dispose()
    {
        try { _dlg?.Close(); } catch { }
        try { File.Delete(_tmpFile); } catch { }
    }

    [StaFact]
    public void LogViewer_LoadsFileLines_IntoListBox()
    {
        var tailer = new LogTailer(_tmpFile, TimeSpan.FromMilliseconds(50));
        var vm = new LogViewerViewModel("env-test", tailer);
        _dlg = new LogViewerDialog(vm);
        _dlg.Show();
        // TailerStart 同步 emit history,让 dispatcher 处理数据绑定
        DoEvents();
        DoEvents();

        var listBox = FindListBox(_dlg);
        Assert.NotNull(listBox);
        Assert.True(listBox.Items.Count > 0, $"ListBox should show lines, got {listBox.Items.Count}");

        tailer.Stop();
    }

    [StaFact]
    public void LogViewer_EmptyFile_RendersEmptyListBox()
    {
        var emptyFile = Path.Combine(Path.GetTempPath(), $"logviewer-empty-{Guid.NewGuid():N}.log");
        File.Create(emptyFile).Dispose();
        try
        {
            var tailer = new LogTailer(emptyFile, TimeSpan.FromMilliseconds(50));
            var vm = new LogViewerViewModel("env-empty", tailer);
            _dlg = new LogViewerDialog(vm);
            _dlg.Show();
            DoEvents();

            var listBox = FindListBox(_dlg);
            Assert.NotNull(listBox);
            Assert.Empty(listBox.Items);
        }
        finally
        {
            try { File.Delete(emptyFile); } catch { }
        }
    }

    private static ListBox? FindListBox(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ListBox lb) return lb;
            var nested = FindListBox(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private static void DoEvents()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.PushFrame(frame);
    }
}
```

**Step 1.2: 跑 test 验状态**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~LogViewerDialogLoadTests" -v normal`
Expected:
- `LogViewer_LoadsFileLines_IntoListBox` PASS(逻辑链路通)
- `LogViewer_EmptyFile_RendersEmptyListBox` PASS(sanity baseline)

**如果 FAIL**(bug 真实存在):
- 看 `ListBox.Items.Count` 实际值
- 0 → LogTailer 没 emit lines,看 Start_ExistingContent_EmitAllAsHistory 单元测试是否也 fail
- > 0 但 dialog 看不见 → dialog 渲染 / DataTemplate 问题
- 修 LogViewerViewModel / LogViewerDialog / LogViewer 哪里有 bug,然后 re-run to PASS

**Step 1.3: 提交**

```bash
git add tests-wpf/ComfyUI.Manager.Tests/Views/LogViewerDialogLoadTests.cs
git commit -m "test(wpf): STA load test for LogViewerDialog (v0.6.12 bug diagnosis)"
```

---

### Task 2: AppLogger — per-env `OperationLogPath` + `WriteOperation` + 6 tests

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/AppLogger.cs`(加 `OperationLogPath` static + `WriteOperation` instance + 接受可注入根目录)
- Create: `tests-wpf/ComfyUI.Manager.Tests/Services/AppLoggerOperationLogTests.cs`(6 tests)

**Interfaces:**
- Consumes: `AppLogger` (existing), `ILogger` not used here (AppLogger is concrete)
- Produces:
  - `public static string OperationLogPath(string envName, DateTime date, string? baseDir = null)` — 返回 `Logs/operation-{sanitized envName}-{yyyy-MM-dd}.log`
  - `public void WriteOperation(string envName, string message)` — 追加写入当日文件
  - `AppLogger` ctor 加可选 `string? baseDir = null` 参数(默认 `projectRoot`)

**Step 2.1: 写 6 failing tests**

Create `tests-wpf/ComfyUI.Manager.Tests/Services/AppLoggerOperationLogTests.cs`:

```csharp
using System;
using System.IO;
using System.Linq;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v0.6.12: AppLogger per-env 日志路径 + 写入。
/// 文件名净化:不允许 \ / : * ? " < > | 以及控制字符,替换为 _;截断 100 字符;空 fallback "unknown"。
/// </summary>
public class AppLoggerOperationLogTests : IDisposable
{
    private readonly string _tmpDir;

    public AppLoggerOperationLogTests()
    {
        _tmpDir = Path.Combine(Path.GetTempPath(), $"applogger-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tmpDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpDir, true); } catch { }
    }

    [Fact]
    public void OperationLogPath_RegularEnvName_ReturnsExpectedFormat()
    {
        var path = AppLogger.OperationLogPath("firstEnv", new DateTime(2026, 8, 12), _tmpDir);
        Assert.Equal(Path.Combine(_tmpDir, "Logs", "operation-firstEnv-2026-08-12.log"), path);
    }

    [Fact]
    public void OperationLogPath_SpecialChars_ReplacedWithUnderscore()
    {
        var path = AppLogger.OperationLogPath("foo/bar:baz", new DateTime(2026, 8, 12), _tmpDir);
        var fileName = Path.GetFileName(path);
        Assert.Equal("operation-foo_bar_baz-2026-08-12.log", fileName);
    }

    [Fact]
    public void OperationLogPath_EmptyEnvName_FallsBackToUnknown()
    {
        var path = AppLogger.OperationLogPath("", new DateTime(2026, 8, 12), _tmpDir);
        var fileName = Path.GetFileName(path);
        Assert.Equal("operation-unknown-2026-08-12.log", fileName);
    }

    [Fact]
    public void OperationLogPath_LongEnvName_TruncatedTo100Chars()
    {
        var longName = new string('a', 200);
        var path = AppLogger.OperationLogPath(longName, new DateTime(2026, 8, 12), _tmpDir);
        var fileName = Path.GetFileName(path);
        // operation-{sanitized}-2026-08-12.log 总长 ≤ 100 + 20 后缀
        Assert.True(fileName.Length <= 121, $"fileName too long: {fileName.Length}");
        Assert.StartsWith("operation-", fileName);
    }

    [Fact]
    public void WriteOperation_CreatesFile_AndAppendsLine()
    {
        var logger = new AppLogger(_tmpDir);
        logger.WriteOperation("firstEnv", "test message 1");
        logger.WriteOperation("firstEnv", "test message 2");

        var path = AppLogger.OperationLogPath("firstEnv", DateTime.Now, _tmpDir);
        Assert.True(File.Exists(path), $"Expected file at {path}");
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        Assert.Contains("test message 1", lines[0]);
        Assert.Contains("test message 2", lines[1]);
    }

    [Fact]
    public void WriteOperation_DifferentEnvNames_WritesToDifferentFiles()
    {
        var logger = new AppLogger(_tmpDir);
        logger.WriteOperation("envA", "msg A");
        logger.WriteOperation("envB", "msg B");

        var pathA = AppLogger.OperationLogPath("envA", DateTime.Now, _tmpDir);
        var pathB = AppLogger.OperationLogPath("envB", DateTime.Now, _tmpDir);
        Assert.True(File.Exists(pathA));
        Assert.True(File.Exists(pathB));
        Assert.Single(File.ReadAllLines(pathA));
        Assert.Single(File.ReadAllLines(pathB));
    }
}
```

**Step 2.2: 跑 test 确认 fail**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~AppLoggerOperationLogTests" -v normal`
Expected: 6 FAIL(API 还没实现)

**Step 2.3: 实现 `OperationLogPath` + `WriteOperation` + ctor 接受 baseDir**

Modify `src-wpf/ComfyUI.Manager/Services/AppLogger.cs`:

```csharp
using System;
using System.IO;
using System.Text;

namespace ComfyUI.Manager.Services;

public sealed class AppLogger : IDisposable
{
    private readonly string _projectRoot;
    private readonly string _logsDir;
    private readonly object _fileLock = new();

    /// <summary>
    /// v0.6.12:baseDir 可注入,默认 = projectRoot。Settings.LogDirectory 改了之后
    /// AppLogger / ProcessLauncher / 各 subsystem 都从 Settings 拿这个目录。
    /// </summary>
    public AppLogger(string projectRoot, string? baseDir = null)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
            throw new ArgumentException("projectRoot 不能为空", nameof(projectRoot));
        _projectRoot = projectRoot.TrimEnd('\\', '/');
        _logsDir = (baseDir ?? _projectRoot).TrimEnd('\\', '/');
        Directory.CreateDirectory(_logsDir);
    }

    /// <summary>
    /// v0.6.12:per-env operation log 文件路径。envName 净化非法字符 + 截断 100 字符 +
    /// 空 fallback "unknown"。baseDir 默认 = 调用方 AppLogger 的 _logsDir;静态调用可显式传。
    /// </summary>
    public static string OperationLogPath(string envName, DateTime date, string? baseDir = null)
    {
        var dir = baseDir ?? throw new ArgumentNullException(nameof(baseDir),
            "OperationLogPath 静态调用必须显式传 baseDir");
        var sanitized = SanitizeFileName(envName);
        var fileName = $"operation-{sanitized}-{date:yyyy-MM-dd}.log";
        return Path.Combine(dir, "Logs", fileName);
    }

    /// <summary>
    /// v0.6.12:追加一行到 per-env 当日 operation log。
    /// </summary>
    public void WriteOperation(string envName, string message)
    {
        var path = OperationLogPath(envName, DateTime.Now, _logsDir);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        lock (_fileLock)
        {
            // FileShare.ReadWrite|Delete 兼容 LogTailer 同步读
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{envName}] {message}{Environment.NewLine}";
            var bytes = Encoding.UTF8.GetBytes(line);
            fs.Write(bytes, 0, bytes.Length);
        }
    }

    private static string SanitizeFileName(string envName)
    {
        if (string.IsNullOrWhiteSpace(envName)) return "unknown";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(envName.Length);
        foreach (var c in envName)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        var sanitized = sb.ToString().Trim();
        if (sanitized.Length > 100) sanitized = sanitized.Substring(0, 100);
        return string.IsNullOrEmpty(sanitized) ? "unknown" : sanitized;
    }

    // === 保留既有 Info / Error / CleanupOlderThan / ReadLines 行为 ===
    public void Info(string subsystem, string message) { /* existing */ }
    public void Error(string subsystem, string message, Exception? ex = null) { /* existing */ }
    public static int CleanupOlderThan(string projectRoot, int days) { /* existing */ return 0; }
    public static System.Collections.Generic.IEnumerable<string> ReadLines(string logFilePath) { /* existing */ yield break; }
    public void Dispose() { /* existing */ }
}
```

**Step 2.4: 跑 test 确认 pass**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~AppLoggerOperationLogTests" -v normal`
Expected: 6 PASS

**Step 2.5: 跑全套 test 确认不破坏**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -v minimal`
Expected: baseline 795/1/1 + 6 new = ~801/1/1(1 既有 FAIL 是 flaky `ProcessLauncherProgressTests`)

**Step 2.6: 提交**

```bash
git add src-wpf/ComfyUI.Manager/Services/AppLogger.cs tests-wpf/ComfyUI.Manager.Tests/Services/AppLoggerOperationLogTests.cs
git commit -m "feat(logger): per-env OperationLogPath + WriteOperation (v0.6.12)"
```

---

### Task 3: Settings.LogDirectory 字段 + SettingsDefaults + 4 tests

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Models/Settings.cs`(加 `LogDirectory` 字段)
- Modify: `src-wpf/ComfyUI.Manager/Services/SettingsDefaults.cs`(空值填默认)
- Create: `tests-wpf/ComfyUI.Manager.Tests/Models/SettingsLogDirectoryTests.cs`(4 tests)

**Interfaces:**
- Consumes: `Settings` (existing)
- Produces: `Settings.LogDirectory` (string, 默认 `""`)

**Step 3.1: 写 4 failing tests**

Create `tests-wpf/ComfyUI.Manager.Tests/Models/SettingsLogDirectoryTests.cs`:

```csharp
using System.IO;
using System.Text.Json;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

/// <summary>
/// v0.6.12:Settings.LogDirectory 序列化 + 默认值 + SettingsDefaults.Apply 行为。
/// </summary>
public class SettingsLogDirectoryTests
{
    [Fact]
    public void Settings_LogDirectory_DefaultsToEmpty()
    {
        var settings = new Settings();
        Assert.Equal("", settings.LogDirectory);
    }

    [Fact]
    public void Settings_LogDirectory_RoundtripsThroughJson()
    {
        var original = new Settings { LogDirectory = @"D:\my-logs" };
        var json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<Settings>(json);
        Assert.Equal(@"D:\my-logs", restored.LogDirectory);
    }

    [Fact]
    public void SettingsDefaults_Apply_EmptyLogDirectory_StaysEmpty()
    {
        var settings = new Settings { LogDirectory = "" };
        SettingsDefaults.Apply(settings, projectRoot: @"C:\fake-root");
        Assert.Equal("", settings.LogDirectory);
    }

    [Fact]
    public void SettingsDefaults_Apply_CreatesDirectoryIfNotExists()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"settings-logdir-{Guid.NewGuid():N}");
        try
        {
            var settings = new Settings { LogDirectory = tmpDir };
            SettingsDefaults.Apply(settings, projectRoot: @"C:\fake-root");
            Assert.True(Directory.Exists(tmpDir), $"Expected {tmpDir} created");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }
}
```

**Step 3.2: 跑 test 确认 fail**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~SettingsLogDirectoryTests" -v normal`
Expected: 4 FAIL(字段还没)

**Step 3.3: 加 `LogDirectory` 字段到 Settings**

Modify `src-wpf/ComfyUI.Manager/Models/Settings.cs`:

```csharp
public class Settings
{
    // ... 既有字段 ...
    /// <summary>
    /// v0.6.12:日志根目录。空 = 默认 &lt;projectRoot&gt;/Logs。
    /// 改了之后 AppLogger / ProcessLauncher / 各 subsystem 都从这个目录创建 Logs/ 子目录。
    /// </summary>
    public string LogDirectory { get; set; } = "";
}
```

**Step 3.4: `SettingsDefaults.Apply` 创建目录**

Modify `src-wpf/ComfyUI.Manager/Services/SettingsDefaults.cs` —— 在 `Apply(settings, projectRoot)` 末尾加:

```csharp
// v0.6.12:LogDirectory 非空则 Directory.CreateDirectory,失败静默
if (!string.IsNullOrWhiteSpace(settings.LogDirectory))
{
    try
    {
        var dir = settings.LogDirectory;
        if (!Path.IsPathRooted(dir))
            dir = Path.Combine(projectRoot, dir);
        Directory.CreateDirectory(dir);
    }
    catch { /* 权限/盘满/路径非法 → 静默,运行时再 CreateDirectory 兜底 */ }
}
```

**Step 3.5: 跑 test 确认 pass**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~SettingsLogDirectoryTests" -v normal`
Expected: 4 PASS

**Step 3.6: 提交**

```bash
git add src-wpf/ComfyUI.Manager/Models/Settings.cs src-wpf/ComfyUI.Manager/Services/SettingsDefaults.cs tests-wpf/ComfyUI.Manager.Tests/Models/SettingsLogDirectoryTests.cs
git commit -m "feat(settings): LogDirectory field + SettingsDefaults create (v0.6.12)"
```

---

### Task 4: SettingsViewModel.LogDirectory + SettingsView.xaml UI + 3 VM tests

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs`(加 LogDirectory 属性)
- Modify: `src-wpf/ComfyUI.Manager/Views/SettingsView.xaml`(加 UI row)
- Modify: `src-wpf/ComfyUI.Manager/Resources/PageLocalizable.resx`(+ resx key)
- Create: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/SettingsViewModelLogDirectoryTests.cs`(3 tests)

**Interfaces:**
- Consumes: `Settings` (existing)
- Produces: `SettingsViewModel.LogDirectory` (string, 双向 binding)

**Step 4.1: 写 3 failing tests**

Create `tests-wpf/ComfyUI.Manager.Tests/ViewModels/SettingsViewModelLogDirectoryTests.cs`:

```csharp
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// v0.6.12:SettingsViewModel.LogDirectory 绑定测试。setter 写回 Settings 内字段。
/// </summary>
public class SettingsViewModelLogDirectoryTests
{
    [Fact]
    public void LogDirectory_Getter_ReturnsSettingsValue()
    {
        var settings = new Settings { LogDirectory = @"D:\foo" };
        var vm = new SettingsViewModel(settings);
        Assert.Equal(@"D:\foo", vm.LogDirectory);
    }

    [Fact]
    public void LogDirectory_Setter_WritesBackToSettings()
    {
        var settings = new Settings();
        var vm = new SettingsViewModel(settings);
        vm.LogDirectory = @"D:\bar";
        Assert.Equal(@"D:\bar", settings.LogDirectory);
    }

    [Fact]
    public void LogDirectory_DefaultEmpty()
    {
        var settings = new Settings();
        var vm = new SettingsViewModel(settings);
        Assert.Equal("", vm.LogDirectory);
    }
}
```

**Step 4.2: 跑 test 确认 fail**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~SettingsViewModelLogDirectoryTests" -v normal`
Expected: 3 FAIL(LogDirectory 属性还没)

**Step 4.3: 加 LogDirectory 属性**

Modify `src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs`,在 文件类内加:

```csharp
/// <summary>
/// v0.6.12:日志根目录。空 = 默认 &lt;projectRoot&gt;/Logs。
/// 改后 Settings.Save() 持久化,App 启动时 AppLogger / ProcessLauncher 读这个字段。
/// </summary>
public string LogDirectory
{
    get => _settings.LogDirectory;
    set
    {
        if (_settings.LogDirectory == value) return;
        _settings.LogDirectory = value;
        OnPropertyChanged();
    }
}
```

确认 `_settings` 是构造时注入的 `Settings` 字段(看既有属性如 `PipMirror` 怎么写的,同款 pattern)。

**Step 4.4: SettingsView.xaml 加 UI row**

在 SettingsView.xaml 找到 Settings section 的最后(或 logs / paths 区块),加:

```xml
<!-- v0.6.12:日志路径设置 -->
<Grid Margin="0,8,0,0">
    <Grid.ColumnDefinitions>
        <ColumnDefinition Width="180" />
        <ColumnDefinition Width="*" />
        <ColumnDefinition Width="Auto" />
    </Grid.ColumnDefinitions>
    <TextBlock Grid.Column="0" Text="{x:Static models:PageLocalizable.LogDirectoryLabel}"
               VerticalAlignment="Center" />
    <TextBox Grid.Column="1" Text="{Binding LogDirectory, UpdateSourceTrigger=PropertyChanged}"
             Margin="0,0,8,0" />
    <Button Grid.Column="2" Content="浏览..."
            Command="{Binding BrowseLogDirectoryCommand}"
            Style="{StaticResource MaterialButton}" />
</Grid>
<TextBlock Text="{x:Static models:PageLocalizable.LogDirectoryHint}"
           Foreground="Gray" FontSize="11" Margin="0,2,0,0" />
```

**Step 4.5: PageLocalizable.resx 加 keys**

加 2 个 resx key:
- `LogDirectoryLabel` = "日志目录"
- `LogDirectoryHint` = "日志文件保存位置;空 = 默认 &lt;安装目录&gt;/Logs"

**Step 4.6: SettingsViewModel 加 BrowseLogDirectoryCommand(可选,可选实现)**

`BrowseLogDirectory` 用 `Microsoft.Win32.OpenFolderDialog`(WPF .NET 8 内置)。如果觉得 command 越界可以 omit,只留 TextBox 手动输入。**MVP: omit command,纯 TextBox**——简化测试。

**Step 4.7: 跑 test 确认 pass**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~SettingsViewModelLogDirectoryTests" -v normal`
Expected: 3 PASS

**Step 4.8: 提交**

```bash
git add src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs src-wpf/ComfyUI.Manager/Views/SettingsView.xaml src-wpf/ComfyUI.Manager/Resources/PageLocalizable.resx tests-wpf/ComfyUI.Manager.Tests/ViewModels/SettingsViewModelLogDirectoryTests.cs
git commit -m "feat(settings): LogDirectory UI binding + resx (v0.6.12)"
```

---

### Task 5: ProcessLauncher.LogFilePath — envName + date + LogDirectory

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Infrastructure/ProcessLauncher.cs`(`LogFilePath` 加 envName 参数 + date + LogDirectory)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Services/ProcessLauncherTests.cs`(既有 ctor 加 baseDir 参数)

**Interfaces:**
- Consumes: `AppLogger` (existing)
- Produces: `ProcessLauncher.LogFilePath(string envName, string envId, DateTime? date = null)` — 返回 `Logs/operation-{sanitized envName}-{date}.log`(既有 envId 路径废弃)

**Step 5.1: 改 ProcessLauncher**

```csharp
// src-wpf/ComfyUI.Manager/Infrastructure/ProcessLauncher.cs

public sealed class ProcessLauncher
{
    private readonly string _logsDir;  // 项目根 or Settings.LogDirectory

    public ProcessLauncher(string projectRoot, /* ... 既有参数 ...,*/ string? logsDir = null)
    {
        // ... 既有 init ...
        _logsDir = (logsDir ?? projectRoot).TrimEnd('\\', '/');
    }

    /// <summary>
    /// v0.6.12:per-env operation log 路径。
    /// 从 <c>logs/{envId}.log</c>(单文件,无滚动)改为 <c>Logs/operation-{envName}-{date}.log</c>(日切)。
    /// </summary>
    public string LogFilePath(string envName, string envId, DateTime? date = null)
    {
        var d = date ?? DateTime.Now;
        // delegate filename sanitization to AppLogger.OperationLogPath
        return AppLogger.OperationLogPath(envName, d, _logsDir);
    }
}
```

**Step 5.2: 既有测试 ctor 适配**

`tests-wpf/ComfyUI.Manager.Tests/Services/ProcessLauncherTests.cs` —— 找 `new ProcessLauncher(...)` ctor calls,加 `logsDir: null` 末参。**grep 整个 tests-wpf 目录**确认所有 ctor 都覆盖。

**Step 5.3: 加 2 unit tests for new LogFilePath**

如果现有 `ProcessLauncherTests.cs` 已经有 LogFilePath 相关 test,加 2 个:

```csharp
[Fact]
public void LogFilePath_RegularEnvName_ReturnsNewFormat()
{
    var sut = new ProcessLauncher(@"C:\root", /* ... */, logsDir: @"C:\root");
    var path = sut.LogFilePath("firstEnv", "env-d651ab01", new DateTime(2026, 8, 12));
    Assert.Equal(@"C:\root\Logs\operation-firstEnv-2026-08-12.log", path);
}

[Fact]
public void LogFilePath_SpecialCharsInName_Sanitized()
{
    var sut = new ProcessLauncher(@"C:\root", /* ... */, logsDir: @"C:\root");
    var path = sut.LogFilePath("foo/bar", "env-x", new DateTime(2026, 8, 12));
    Assert.Equal(@"C:\root\Logs\operation-foo_bar-2026-08-12.log", path);
}
```

**Step 5.4: 跑 test**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -v minimal`
Expected: baseline + 6 (T2) + 4 (T3) + 3 (T4) + 2 (T5) = ~810/1/1

**Step 5.5: 提交**

```bash
git add src-wpf/ComfyUI.Manager/Infrastructure/ProcessLauncher.cs tests-wpf/ComfyUI.Manager.Tests/Services/ProcessLauncherTests.cs
git commit -m "feat(launcher): LogFilePath uses envName + date (v0.6.12)"
```

---

### Task 6: EnvironmentListViewModel.ShowLog 用新路径 + App.xaml.cs 注入 LogDirectory

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/EnvironmentListViewModel.cs`(`ShowLog(env)` 传 `env.Name + env.Id`)
- Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs`(把 `Settings.LogDirectory` 注入 AppLogger + ProcessLauncher)

**Step 6.1: ShowLog 改**

```csharp
private void ShowLog(Environment? env)
{
    if (env is null) return;
    var logPath = _launcher.LogFilePath(env.Name, env.Id);
    LogViewerDialog.Show(env.Name, logPath);
}
```

注:`LogViewerDialog.Show` 第一参数 `envId` 实际只是窗口 Title 显示用,这里改传 `env.Name`(用户友好)。

**Step 6.2: App.xaml.cs 注入 LogDirectory**

找到 `App.xaml.cs` 里 `new AppLogger(projectRoot)` 和 `new ProcessLauncher(...)` 的 ctor call,改成:

```csharp
// v0.6.12:Settings.LogDirectory 注入
var logsDir = !string.IsNullOrWhiteSpace(settings.LogDirectory)
    ? (Path.IsPathRooted(settings.LogDirectory)
        ? settings.LogDirectory
        : Path.Combine(projectRoot, settings.LogDirectory))
    : projectRoot;

var logger = new AppLogger(projectRoot, logsDir);
```

```csharp
_launcher = new ProcessLauncher(
    projectRoot, dbFactory, envRepo, processStateRepo, logger,
    settings.ComfyUiStartupTimeoutSeconds,
    settings.ComfyUiLocale,
    settings.DefaultModelsDirectory,
    logsDir);  // v0.6.12:末参
```

**Step 6.3: 跑全套 test**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -v minimal`
Expected: baseline + 15 新 = ~810/1/1

**Step 6.4: 提交**

```bash
git add src-wpf/ComfyUI.Manager/ViewModels/EnvironmentListViewModel.cs src-wpf/ComfyUI.Manager/App.xaml.cs
git commit -m "feat(env-list): ShowLog uses new per-env log path + DI logsDir (v0.6.12)"
```

---

### Task 7: Subsystem operations 通过 AppLogger.WriteOperation 写入 per-env 文件

**Files:**
- Modify: 各 subsystem service 加 `_logger?.WriteOperation(env.Name, ...)` 调用

**Subsystem 调用点(grep 现成 `Info` / `Error` 加并排的 `WriteOperation`)**:

| Subsystem | 现有 logger 调 | 加 WriteOperation |
|---|---|---|
| `BaseEnvInstaller` | `logger.Info("base-env", ...)` | `WriteOperation(env.Name, ...)` |
| `BaseEnvUninstaller` | (新建 v0.6.5.22) | 同 |
| `RequirementsInstaller` | `logger.Info("requirements", ...)` | 同 |
| `RequirementsUninstaller` | (新建 v0.6.5.22) | 同 |
| `ProcessLauncher` | (env-start spawn) | `WriteOperation(envName, "starting comfui at port X")` |
| `NodeOperations.InstallAsync` | `logger.Info("node-install", ...)` | `WriteOperation(env.Name, ...)` |

**Step 7.1: 选定 3-4 个最关键 event**(避免每条 log 都双写,选跟 ComfyUI stdout 互补的):
- env-start: `WriteOperation(envName, "[env-start] spawning comfui port={port}")`
- env-stop: `WriteOperation(envName, "[env-stop] pid={pid} exit_code={code}")`
- BED install/uninstall: `WriteOperation(envName, "[bed-install] profile={profileId}")`
- requirements install/uninstall: `WriteOperation(envName, "[requirements-install] count={n}")`

具体哪几个由 implementer 看 code 选,目标:让 per-env 日志不只有 ComfyUI 输出,还能看到 ComfyUI 启动/停止/床位事件。

**Step 7.2: 加 2 tests**

`tests-wpf/ComfyUI.Manager.Tests/Services/BaseEnvInstallerOperationLogTests.cs`:

```csharp
[Fact]
public async Task InstallAsync_WritesOperationLogEntry()
{
    var tmpDir = CreateTempDir();
    var logger = new AppLogger(tmpDir);
    var env = new Environment { Id = "env-x", Name = "testEnv", RootPath = tmpDir };
    // ... 构造 sut 传入 logger ...
    await sut.InstallAsync(env, default);
    var path = AppLogger.OperationLogPath("testEnv", DateTime.Now, tmpDir);
    Assert.True(File.Exists(path));
    var lines = File.ReadAllLines(path);
    Assert.Contains(lines, l => l.Contains("testEnv") && l.Contains("bed-install"));
}
```

**Step 7.3: 跑 test**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -v minimal`
Expected: baseline + 17 新 = ~812/1/1

**Step 7.4: 提交**

```bash
git add src-wpf/ComfyUI.Manager/Services/BaseEnvInstaller.cs src-wpf/ComfyUI.Manager/Services/ProcessLauncher.cs src-wpf/ComfyUI.Manager/Services/RequirementsInstaller.cs tests-wpf/ComfyUI.Manager.Tests/Services/BaseEnvInstallerOperationLogTests.cs
git commit -m "feat(logger): hook subsystem operations to per-env log (v0.6.12)"
```

---

### Task 8: Final review + MEMORY commit

**Files:**
- 不改代码,只 review

**Step 8.1: 跑全套 test**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -v minimal`
Expected: baseline 795/1/1 + ~17 new = ~812/1/1(1 既有 FAIL = flaky `ProcessLauncherProgressTests`,非本次回归)

**Step 8.2: dotnet build release**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Release -v minimal`
Expected: 0 errors

**Step 8.3: 回归 App.xaml.cs 的 DI 路径**

确认:
- `Settings.LogDirectory` = "" → `_logsDir = projectRoot`,行为等同 v0.6.11
- `Settings.LogDirectory` = `custom-logs`(相对) → `_logsDir = projectRoot/custom-logs`,Logs/ 子目录建在 custom-logs 下
- `Settings.LogDirectory` = `D:\abs-logs` → `_logsDir = D:\abs-logs`

**Step 8.4: build staging**

```bash
cd /d/ToolDevelop/ComfyUI
dotnet publish src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Release -r win-x64 --self-contained true -o "release/staging/ComfyUI Manager"
```

**Step 8.5: MEMORY update**

更新 `project_v0_6_12_per_env_logs.md`,写:
- v0.6.12 SHIP-READY,HEAD SHA
- 7 commits + 17 tests
- 改动文件列表
- 用户原话(3 条)
- 决策(envName 优先 + sanitize + LogDirectory 可注入)
- 修的 bug(type1 fix)
- 下一步(staging GUI smoke 验证 + 用户桌面跑)

**Step 8.6: 提交 MEMORY**

```bash
git add docs/
git commit -m "docs: v0.6.12 per-env logs + settings path MEMORY"
```

---

## Test Summary

| Task | 测试类型 | 测试数 |
|---|---|---|
| T1 | STA WPF load | 2 |
| T2 | unit | 6 |
| T3 | unit | 4 |
| T4 | unit | 3 |
| T5 | unit | 2 |
| T7 | unit | 2 |
| **Total** | | **~19** |

baseline 795/1/1,加 19 = **~814/1/1**(1 既有 FAIL 是 flaky `ProcessLauncherProgressTests`,非本次回归)

---

## Risks / Known Issues

| Issue | Mitigation |
|---|---|
| LogViewer 空 bug 真实存在时,需要进一步调查(dialog 渲染 / DataTemplate / ListBox) | T1 STA test 失败 → 修;直接走 T2 链路 |
| 用户改了 LogDirectory 之后,旧的 `logs/{envId}.log` 文件不会被迁移或清理 | spec §7 决策:G5,不迁移 |
| 同一天重启多次 → 同名文件追加(AppLogger 仍然 append) | 不变,跟现状一致 |
| envName 包含 emoji / RTL / 不可见 Unicode | 净化替换为 `_`,测试覆盖 `foo/bar` 等 |
| GUI smoke 验证 LogViewer 显示需用户在 staging 桌面点击 | 下次桌面跑 staging,本 plan 只 ship 代码 |

---

## 决策记录(plan self-review)

| # | 决策 | 理由 |
|---|---|---|
| D1 | 文件命名 `operation-{envName}-{date}.log` | 用户原话直接要求 |
| D2 | envName 优先,fallback envId 仅在文件名边界 | DB UNIQUE 保证 envName 唯一 |
| D3 | 文件名净化:`/\:*?"<>` + 控制字符 → `_`, 100 字符截断 | Windows 文件名 + 路径长度限制 |
| D4 | LogDirectory 在 SettingsDefaults.Apply 时创建 | 启动时 sanity 创建,失败静默 |
| D5 | AppLogger 接受 baseDir ctor 末参,processLauncher 也 | DI 注入,默认 = projectRoot |
| D6 | LogViewerDialog 窗口 Title 改用 envName(不是 envId) | 用户友好 |
| D7 | T1 bug 诊断先写 STA test,test pass 直接 close | 避免无 bug 时 over-engineer |
| D8 | T7 subsystem hook 选 3-4 个关键 event,不全覆盖 | YAGNI,关键节点足够定位问题 |
| D9 | 不改 `LogViewer.xaml` / `LogViewerViewModel.cs` 数据形状 | 文件路径变化不影响 UI binding |
| D10 | 不 bump version / 不发 zip / 无 ledger | `feedback_no_rebuild_zip.md` |
