# T52 v2 模型下载队列 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 重做 DownloadsView 为「下载站风格」UX(队列管理 + 进度可视化 + URL 智能识别),复用 T51 ModelDownloader / DownloadToModelsDialog,加 CivitAI/HF URL 直接粘贴入口,加 JSON 文件持久化(config/downloads.json)。

**Architecture:** 新增 `DownloadsQueueService`(内存队列 + SemaphoreSlim 并发调度)+ `DownloadItem`(INPC DTO)+ `DownloadsRepository`(JSON 持久化)+ `ModelUrlParser`(URL→source/id)+ `IModelSource.GetByIdAsync`(URL→ModelEntry)。T51 Dialog 加 2 RadioButton [下载/加入队列](默认「加入队列」,T52 v2 显式 UX 决策 — 用户已批准)。`Settings.MaxConcurrentDownloads` 1-4 范围(注入 `ModelDownloader` SemaphoreSlim)。T52 v1 DownloadsView/DownloadsViewModel 完全重写;MainViewModel `ShowDownloads()` 改用新 ctor 注入 queue service。

**Tech Stack:** WPF .NET 8, MVVM, System.Text.Json (UnsafeRelaxedJsonEscaping + WriteIndented + PropertyNameCaseInsensitive), System.Net.Http.HttpClient, SemaphoreSlim, CancellationTokenSource, xUnit, FluentAssertions

**Spec:** `D:/ToolDevelop/ComfyUI/docs/superpowers/specs/2026-09-18-t52v2-downloads-queue-design.md`

**Base commit:** `ef2a1986f` (T52 v1 HEAD on `t52-redesign` branch)

## Global Constraints

verbatim from spec + user强约束:

1. **不 push** GitHub fork (per `feedback_no_publish_without_asking.md`)
2. **不 publish release / 不 rebuild staging** (user 强约束)
3. **`git add <exact paths>`** not `git add -A` (per `feedback_git_add_u_not_all.md` — 700+ untracked cruft trap)
4. **所有 commit 必带 Co-Authored-By: Claude Code <noreply@anthropic.com>**
5. **中文 UI 叙述**(M1 i18n,zip 绿色版偏好,per `feedback_workflow.md`)
6. **`Settings.MaxConcurrentDownloads : int = 2`,valid range 1-4** (SettingsViewModel setter 校验,违规 throw)
7. **T51 immutability 边界**:`ModelDownloader.DownloadAsync` 不动(T52 v2 复用 T51 task 5,行 86);`MainViewModel.ShowDownloadToModelsDialogAsync` 不动(T51 既有,line 851,marketplace 入口走旧 path);`ModelMarketplaceViewModel.CopyModelJsonCommand` 不动(T52 v1 task 7);`MainWindow.xaml` DownloadsButton 不动(T52 v1 task 6)
8. **T51 Dialog 显式 UX 变更**:加 2 RadioButton [下载 / 加入队列],默认「加入队列」,删原「下载」按钮(T52 v2 UX 决策 — 用户「保留 Dialog,加 入队」批准)
9. **T52 v1 既有代码完全替换**:`DownloadsView.xaml` + `DownloadsViewModel.cs` 整个重写
10. **测试**:每 task 自带 unit test(TDD);12 task commits + verification,共 36 新 test
11. **Build**:0 错误;nullable warnings 0 新增(pre-existing warnings OK)
12. **Branch**: `t52-redesign`(基于 `ef2a1986f`);不切 branch,不 merge master
13. **JSON 文件路径**:`<projectRoot>/config/downloads.json`(dev + release 一致 per `feedback_dev_vs_staging_separation.md`)
14. **HTTP 复用**:`HttpClient` constructor 注入,SemaphoreSlim 限流;不创建新 HttpClient 实例
15. **节点市场 URL 解析复用 `fetch_repos.py` recipe**(memory `reference_nodelist_url_parse_recipe.md`);**T52 v2 不直接涉及节点市场**,但 implementer 应意识到未来节点 URL 粘贴入口用此 recipe

---

## File Structure(实施前固化)

### 新增文件(8)

| 路径 | 职责 | 行数估算 |
|---|---|---|
| `src-wpf/ComfyUI.Manager/Models/DownloadStatus.cs` | enum:Queued/Downloading/Paused/Completed/Failed/Cancelled | 10 |
| `src-wpf/ComfyUI.Manager/Models/DownloadItem.cs` | INPC DTO + commands + derived properties | 130 |
| `src-wpf/ComfyUI.Manager/Services/ModelUrlParser.cs` | URL → (source, identifier) 静态 helper | 40 |
| `src-wpf/ComfyUI.Manager/Services/DownloadsQueueService.cs` | 内存队列 + 并发调度 + progress + SaveToDisk | 270 |
| `src-wpf/ComfyUI.Manager/Data/DownloadsRepository.cs` | JSON 持久化(atomic write + FileShare.Read) | 100 |
| `tests-wpf/.../Services/ModelUrlParserTests.cs` | 8 tests | 90 |
| `tests-wpf/.../Data/DownloadsRepositoryTests.cs` | 5 tests | 130 |
| `tests-wpf/.../Services/DownloadsQueueServiceTests.cs` | 12 tests | 350 |
| `tests-wpf/.../Services/ModelSourceGetByIdAsyncTests.cs` | 6 tests(CivitAI 3 + HF 3) | 200 |
| `tests-wpf/.../ViewModels/DownloadsViewModelTests.cs` | 5 tests(完全替换 T52 v1 同名 file) | 200 |

### 修改文件(11)

| 路径 | 修改 | 锚点 |
|---|---|---|
| `src-wpf/ComfyUI.Manager/Services/ModelSources/IModelSource.cs` | 加 `GetByIdAsync(string id, CancellationToken ct)` method | line 55 后 |
| `src-wpf/ComfyUI.Manager/Services/ModelSources/CivitAiModelSource.cs` | 实现 `GetByIdAsync`(`GET {baseUrl}/api/v1/models/{id}`,复用 `MapItemToEntry`) | line 385 后 |
| `src-wpf/ComfyUI.Manager/Services/ModelSources/HuggingFaceModelSource.cs` | 实现 `GetByIdAsync`(`GET {baseUrl}/api/models/{repoId}`,复用 `MapToModelEntryAsync` 提取逻辑) | line 233 后 |
| `src-wpf/ComfyUI.Manager/Services/ModelDownloader.cs` | ctor 加 `int maxConcurrent = 2` 参数;line 43 `new SemaphoreSlim(4)` → `new SemaphoreSlim(maxConcurrent)` | line 29-34 / line 43 |
| `src-wpf/ComfyUI.Manager/Models/Settings.cs` | 加 `MaxConcurrentDownloads : int = 2` 字段 + `CopyInto` 镜像 | line 110 后 / line 307 后 |
| `src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs` | 加 `MaxConcurrentDownloads` property + 1-4 范围校验 | line 1063 后 |
| `src-wpf/ComfyUI.Manager/Views/SettingsView.xaml` | 加「下载」section + NumericUpDown | line 184 与 186 之间 |
| `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml` | 加 2 RadioButton [下载 / 加入队列],默认「加入队列」;删原「下载」按钮 | line 122-145 |
| `src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs` | 加 `SelectedMode` property(默认 `Enqueue`)+ `DownloadMode` enum | line 119-153 |
| `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs` | 加 `DownloadMode` enum + `ShowDownloadToModelsDialogAndEnqueueAsync` overload;改 `ShowDownloads()` 构造新 VM 注入 queue service + repo + downloader factory | line 829 / 851-877 |
| `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs` | 完全重写(URL/JSON 智能识别 + 代理 3 collection + EnqueueVersionCommand) | 整个文件 |
| `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml` | 完全重写(TabControl 3 状态 + Empty/Imported/Queue) | 整个文件 |

### 复用文件(不修改)

- `src-wpf/.../Resources/Theme.xaml`:`MaterialButton`(line 111),`SurfaceBrush`,`OutlineBrush`,`BoolToVisibility`,`InverseBoolToVisibility`,`NullToVisibility`,`IsoDateTimeConverter`(line 73),`RelativeTime`(line 55),`CollectionContains`(line 77)— 全部已注册,直接 `StaticResource` 引用
- `src-wpf/.../Models/ModelEntry.cs`:`JsonPropertyName` attr 序列化为 snake_case,nested `ModelVersionEntry` 无 attr(PascalCase)— round-trip 靠 `PropertyNameCaseInsensitive`
- `src-wpf/.../ViewModels/RelayCommand.cs`:`new RelayCommand(_ => Foo(), _ => CanFoo)`
- `src-wpf/.../Services/AppLogger.cs`:optional ctor param `AppLogger? logger = null`
- `tests-wpf/.../Services/ModelSourceCivitAiTests.cs`:line 22-81 pattern(`DelegatingHandlerStub` + raw JSON queue)
- `tests-wpf/.../Services/ModelSourceHuggingFaceTests.cs`:`RecordingHandler` pattern(line 107-120)

### 删除文件(0)

无 — T52 v1 既有文件(`DownloadsView.xaml`、`DownloadsViewModel.cs`、`DownloadsView.xaml.cs`)完全重写而非删除(同名保留,git tracked 改内容)。

---

## Task 1: `Settings.MaxConcurrentDownloads` field + SettingsViewModel property + SettingsView.xaml UI

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Models/Settings.cs:110-111`(在 `DefaultModelsDirectory` 字段后插入)
- Modify: `src-wpf/ComfyUI.Manager/Models/Settings.cs:307-308`(在 `target.DefaultModelsDirectory = source.DefaultModelsDirectory;` 后插入)
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs:1063-1064`(在 `DefaultModelsDirectory` property 闭合后插入)
- Modify: `src-wpf/ComfyUI.Manager/Views/SettingsView.xaml:184-186`(在 `FetchCatalogMetadata` CheckBox 关闭后,「模型市场」comment 前插入新 section)
- Test: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/SettingsViewModelTests.cs`(加 3 个 test)

**Interfaces:**
- Consumes: `SettingsRepository`(line 20 in `SettingsViewModel.cs` 已注入)
- Produces: `Settings.MaxConcurrentDownloads : int = 2`(JSON prop name `max_concurrent_downloads`);`SettingsViewModel.MaxConcurrentDownloads { get; set; }`(范围校验 1-4,违规抛 `ArgumentOutOfRangeException`);XAML NumericUpDown

- [ ] **Step 1: Write failing test for `Settings.MaxConcurrentDownloads`**

Edit `tests-wpf/ComfyUI.Manager.Tests/ViewModels/SettingsViewModelTests.cs`. Find existing `ComfyUiStartupTimeoutSeconds_SetPersists` test(line 58-71 pattern). Add 3 new tests at end of class:

```csharp
[Fact]
public void MaxConcurrentDownloads_DefaultIs2()
{
    var vm = new SettingsViewModel(new SettingsRepository(_path), HttpProxyConfig.Disabled, new FakeValidator(isValid: true));
    Assert.Equal(2, vm.MaxConcurrentDownloads);
}

[Fact]
public void MaxConcurrentDownloads_SetPersistsAfterSave()
{
    var vm = new SettingsViewModel(new SettingsRepository(_path), HttpProxyConfig.Disabled, new FakeValidator(isValid: true));
    vm.MaxConcurrentDownloads = 3;
    vm.SaveCommand.Execute(null);
    var reloaded = new SettingsViewModel(new SettingsRepository(_path), HttpProxyConfig.Disabled, new FakeValidator(isValid: true));
    Assert.Equal(3, reloaded.MaxConcurrentDownloads);
}

[Fact]
public void MaxConcurrentDownloads_OutOfRange_Throws()
{
    var vm = new SettingsViewModel(new SettingsRepository(_path), HttpProxyConfig.Disabled, new FakeValidator(isValid: true));
    Assert.Throws<ArgumentOutOfRangeException>(() => vm.MaxConcurrentDownloads = 0);
    Assert.Throws<ArgumentOutOfRangeException>(() => vm.MaxConcurrentDownloads = 5);
}
```

- [ ] **Step 2: Run tests to verify they fail**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~MaxConcurrentDownloads" --no-build 2>&1 | tail -10
```

Expected:3 failures("`Settings.MaxConcurrentDownloads` does not exist" / "`SettingsViewModel.MaxConcurrentDownloads` does not exist")

- [ ] **Step 3: Add `Settings.MaxConcurrentDownloads` field**

Edit `src-wpf/ComfyUI.Manager/Models/Settings.cs:110`. Insert after line 110(`DefaultModelsDirectory` closing `]`):

```csharp

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载并发上限。范围 1-4,违反由 SettingsViewModel setter 抛 ArgumentOutOfRangeException。ModelDownloader 构造时读取。</summary>
[JsonPropertyName("max_concurrent_downloads")]
public int MaxConcurrentDownloads { get; set; } = 2;
```

(If `JsonPropertyName` is from `System.Text.Json.Serialization` — verify by reading the existing `DefaultModelsDirectory` field's using statements; add `using System.Text.Json.Serialization;` to top of file if missing.)

- [ ] **Step 4: Mirror field in `CopyInto`**

Edit `src-wpf/ComfyUI.Manager/Models/Settings.cs:307`. Insert after line 307(`target.DefaultModelsDirectory = source.DefaultModelsDirectory;`):

```csharp
        target.MaxConcurrentDownloads = source.MaxConcurrentDownloads;
```

- [ ] **Step 5: Add `SettingsViewModel.MaxConcurrentDownloads` property**

Edit `src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs:1063`. Insert after the closing `}` of `DefaultModelsDirectory` property(line 1063):

```csharp

        /// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载并发上限(1-4)。变更后 SettingsViewModel 内部 _dirty["MaxConcurrentDownloads"] = true。ModelDownloader 通过 _settings.MaxConcurrentDownloads 读取。</summary>
        public int MaxConcurrentDownloads
        {
            get => _settings.MaxConcurrentDownloads;
            set
            {
                if (value < 1 || value > 4)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "并发上限必须在 1-4 之间");
                _settings.MaxConcurrentDownloads = value;
                MarkDirty(nameof(MaxConcurrentDownloads));
                RaisePropertyChanged();
            }
        }
```

(`MarkDirty` and `RaisePropertyChanged` should already be in the existing `DefaultModelsDirectory` property at line 1061-1062 — mirror verbatim.)

- [ ] **Step 6: Add 「下载」 section to SettingsView.xaml**

Edit `src-wpf/ComfyUI.Manager/Views/SettingsView.xaml`. Find line 184 (close of `FetchCatalogMetadata` CheckBox `</CheckBox>`) and line 186 (the `<!-- 模型市场 -->` comment). Insert between them:

```xml
            <TextBlock Text="下载" FontSize="16" FontWeight="Bold" Margin="0,24,0,8" />
            <StackPanel Orientation="Horizontal" Margin="0,4,0,0">
                <TextBlock Text="模型下载并发上限:" VerticalAlignment="Center" Margin="0,0,8,0" />
                <ComboBox x:Name="MaxConcurrentDownloadsCombo"
                          SelectedItem="{Binding MaxConcurrentDownloads, Mode=TwoWay, ValidatesOnExceptions=True}"
                          Width="80" VerticalAlignment="Center">
                    <ComboBoxItem Content="1" />
                    <ComboBoxItem Content="2" />
                    <ComboBoxItem Content="3" />
                    <ComboBoxItem Content="4" />
                </ComboBox>
                <TextBlock Text=" ⚠" FontSize="11" Margin="6,0,0,0" VerticalAlignment="Center"
                           Foreground="{DynamicResource WarningBrush}"
                           ToolTip="尚未保存"
                           Visibility="{Binding Dirty[MaxConcurrentDownloads], Converter={StaticResource BoolToVisibility}}" />
            </StackPanel>
```

- [ ] **Step 7: Run tests to verify they pass**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~MaxConcurrentDownloads|FullyQualifiedName~SettingsViewModel" --no-build 2>&1 | tail -20
```

Expected:3 new + 既有 ~30 全 PASS,0 fail

- [ ] **Step 8: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Models/Settings.cs \
        src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs \
        src-wpf/ComfyUI.Manager/Views/SettingsView.xaml \
        tests-wpf/ComfyUI.Manager.Tests/ViewModels/SettingsViewModelTests.cs
git commit -m "feat(settings): T52 v2 task 1 — MaxConcurrentDownloads (1-4 范围) + UI"
```

---

## Task 2: `DownloadStatus` enum + `DownloadItem` INPC DTO

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Models/DownloadStatus.cs`
- Create: `src-wpf/ComfyUI.Manager/Models/DownloadItem.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Models/DownloadItemTests.cs`(新建 5 tests)

**Interfaces:**
- Consumes:`System.ComponentModel.INotifyPropertyChanged`(BaseViewModel 或手写);`System.Windows.Input.ICommand`(RelayCommand 模式)
- Produces:`DownloadStatus { Queued, Downloading, Paused, Completed, Failed, Cancelled }` enum;`DownloadItem` class:Id (Guid), Title, Source, SourceId, VersionName, TotalBytes, TargetPath, Kind, CreatedAtUtc, CompletedAtUtc?, Status, BytesDownloaded, SpeedBps, Eta?, ErrorMessage?;derived:ProgressPercent, ProgressText, SpeedDisplay, EtaDisplay, SizeDisplay, CanPause, CanResume, CanCancel, CanRetry, CanOpenFolder;commands: PauseCommand, ResumeCommand, CancelCommand, RetryCommand, OpenFolderCommand

- [ ] **Step 1: Write failing tests for `DownloadItem`**

Create new file `tests-wpf/ComfyUI.Manager.Tests/Models/DownloadItemTests.cs`:

```csharp
using System.IO;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

public class DownloadItemTests
{
    private static DownloadItem New(string title = "Test", long total = 1024 * 1024)
        => new()
        {
            Title = title,
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345",
            VersionName = "v1",
            TotalBytes = total,
            TargetPath = Path.Combine(Path.GetTempPath(), "test.safetensors"),
            Kind = ModelKind.Checkpoint,
        };

    [Fact]
    public void ProgressPercent_PartialDownload_ReturnsCorrect()
    {
        var item = New();
        item.BytesDownloaded = 524288;
        Assert.Equal(50.0, item.ProgressPercent, 1);
    }

    [Fact]
    public void ProgressText_FormatsOneDecimal()
    {
        var item = New();
        item.BytesDownloaded = 786432;
        Assert.Equal("75.0%", item.ProgressText);
    }

    [Fact]
    public void SpeedDisplay_FormatsMBps()
    {
        var item = New();
        item.SpeedBps = 5 * 1024 * 1024;
        Assert.Equal("5.00 MB/s", item.SpeedDisplay);
    }

    [Fact]
    public void CanPause_OnlyTrueForDownloading()
    {
        var item = New();
        item.Status = DownloadStatus.Queued;
        Assert.False(item.CanPause);
        item.Status = DownloadStatus.Downloading;
        Assert.True(item.CanPause);
        item.Status = DownloadStatus.Completed;
        Assert.False(item.CanPause);
    }

    [Fact]
    public void SizeDisplay_FormatsGB()
    {
        var item = New(total: 2L * 1024 * 1024 * 1024);
        Assert.Equal("2.00 GB", item.SizeDisplay);
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~DownloadItemTests" --no-build 2>&1 | tail -10
```

Expected:5 failures("type or namespace `DownloadItem` / `DownloadStatus` could not be found")

- [ ] **Step 3: Create `DownloadStatus` enum**

Create `src-wpf/ComfyUI.Manager/Models/DownloadStatus.cs`:

```csharp
namespace ComfyUI.Manager.Models;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载项状态机。状态转移由 DownloadsQueueService 控制。
/// Queued → Downloading → (Paused ↔ Downloading) → (Completed | Failed | Cancelled)。
/// Failed 项可通过 RetryCommand 重置为 Queued 重启。</summary>
public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
    Cancelled,
}
```

- [ ] **Step 4: Create `DownloadItem` INPC DTO**

Create `src-wpf/ComfyUI.Manager/Models/DownloadItem.cs`:

```csharp
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Models;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载项 INPC DTO。
/// 由 DownloadsQueueService.Enqueue() 创建,由 progress callback 更新进度字段。
/// UI 绑 derived properties (ProgressPercent / SpeedDisplay / CanPause 等)。
/// TargetPath 在 Enqueue 时确定,Completed 后可点击 OpenFolderCommand 打开所在文件夹。</summary>
public sealed class DownloadItem : INotifyPropertyChanged
{
    public Guid Id { get; init; } = Guid.NewGuid();

    // Snapshot fields — 一旦创建不变
    public string Title { get; init; } = "";
    public ModelSourceKind Source { get; init; }
    public string SourceId { get; init; } = "";
    public string VersionName { get; init; } = "";
    public long TotalBytes { get; init; }
    public string TargetPath { get; init; } = "";
    public ModelKind Kind { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    // Mutable runtime fields — INPC
    private DownloadStatus _status = DownloadStatus.Queued;
    public DownloadStatus Status
    {
        get => _status;
        set { if (_status != value) { _status = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanPause)); OnPropertyChanged(nameof(CanResume)); OnPropertyChanged(nameof(CanCancel)); OnPropertyChanged(nameof(CanRetry)); OnPropertyChanged(nameof(CanOpenFolder)); } }
    }

    private long _bytesDownloaded;
    public long BytesDownloaded
    {
        get => _bytesDownloaded;
        set { if (_bytesDownloaded != value) { _bytesDownloaded = value; OnPropertyChanged(); OnPropertyChanged(nameof(ProgressPercent)); OnPropertyChanged(nameof(ProgressText)); } }
    }

    private double _speedBps;
    public double SpeedBps
    {
        get => _speedBps;
        set { if (_speedBps != value) { _speedBps = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeedDisplay)); OnPropertyChanged(nameof(Eta)); OnPropertyChanged(nameof(EtaDisplay)); } }
    }

    private DateTime? _startedAtUtc;
    public DateTime? StartedAtUtc
    {
        get => _startedAtUtc;
        set { _startedAtUtc = value; OnPropertyChanged(); OnPropertyChanged(nameof(Eta)); OnPropertyChanged(nameof(EtaDisplay)); }
    }

    private DateTime? _completedAtUtc;
    public DateTime? CompletedAtUtc
    {
        get => _completedAtUtc;
        set { _completedAtUtc = value; OnPropertyChanged(); }
    }

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        set { _errorMessage = value; OnPropertyChanged(); }
    }

    // Derived — UI bind
    public double ProgressPercent => TotalBytes > 0 ? (BytesDownloaded * 100.0 / TotalBytes) : 0;
    public string ProgressText => $"{BytesDownloaded * 100.0 / Math.Max(TotalBytes, 1):F1}%";
    public string SpeedDisplay => FormatSpeed(SpeedBps);
    public string SizeDisplay => FormatBytes(TotalBytes);

    public TimeSpan? Eta
    {
        get
        {
            if (SpeedBps <= 0 || TotalBytes <= 0 || BytesDownloaded >= TotalBytes) return null;
            return TimeSpan.FromSeconds((TotalBytes - BytesDownloaded) / SpeedBps);
        }
    }
    public string EtaDisplay => Eta is null ? "—" : FormatEta(Eta.Value);

    public bool CanPause => Status == DownloadStatus.Downloading;
    public bool CanResume => Status == DownloadStatus.Paused;
    public bool CanCancel => Status is DownloadStatus.Downloading or DownloadStatus.Paused or DownloadStatus.Queued;
    public bool CanRetry => Status == DownloadStatus.Failed;
    public bool CanOpenFolder => Status == DownloadStatus.Completed && !string.IsNullOrEmpty(TargetPath) && File.Exists(TargetPath);

    // Commands — wired by QueueService after construction
    public ICommand? PauseCommand { get; set; }
    public ICommand? ResumeCommand { get; set; }
    public ICommand? CancelCommand { get; set; }
    public ICommand? RetryCommand { get; set; }
    public ICommand? OpenFolderCommand { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // Formatters — 私有 helper,3 处 duplicated `FormatSize` 不重构(Non-Goals 边界)
    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F2} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
    private static string FormatSpeed(double bps) => $"{FormatBytes((long)bps)}/s";
    private static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalHours >= 1) return $"{(int)eta.TotalHours}h {eta.Minutes}m";
        if (eta.TotalMinutes >= 1) return $"{eta.Minutes}m {eta.Seconds}s";
        return $"{eta.Seconds}s";
    }
}
```

- [ ] **Step 5: Run tests to verify they pass**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~DownloadItemTests" --no-build 2>&1 | tail -10
```

Expected:5/5 PASS

- [ ] **Step 6: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Models/DownloadStatus.cs \
        src-wpf/ComfyUI.Manager/Models/DownloadItem.cs \
        tests-wpf/ComfyUI.Manager.Tests/Models/DownloadItemTests.cs
git commit -m "feat(downloads): T52 v2 task 2 — DownloadStatus enum + DownloadItem INPC DTO"
```

---

## Task 3: `ModelUrlParser` helper + tests

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Services/ModelUrlParser.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/ModelUrlParserTests.cs`

**Interfaces:**
- Consumes:`System.Uri`,`System.Web.HttpUtility`-equivalent (`System.Net.WebUtility` 可选)
- Produces:`public static (ModelSourceKind source, string identifier)? Parse(string url)` — 解析 CivitAI URL(`civitai.com/models/{id}`)→ `(CivitAi, "{id}")`;HF URL(`huggingface.co/{owner}/{repo}` 或 `raw.githubusercontent.com/{owner}/{repo}` 排除)→ `(HuggingFace, "{owner}/{repo}")`;其他 → null

- [ ] **Step 1: Write failing tests**

Create `tests-wpf/ComfyUI.Manager.Tests/Services/ModelUrlParserTests.cs`:

```csharp
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

public class ModelUrlParserTests
{
    [Theory]
    [InlineData("https://civitai.com/models/12345", ModelSourceKind.CivitAi, "12345")]
    [InlineData("https://civitai.com/models/12345?modelVersionId=67890", ModelSourceKind.CivitAi, "12345")]
    [InlineData("http://civitai.com/models/9999/", ModelSourceKind.CivitAi, "9999")]
    public void Parse_CivitaiUrl_ReturnsCivitAi(string url, ModelSourceKind expectedKind, string expectedId)
    {
        var result = ModelUrlParser.Parse(url);
        Assert.NotNull(result);
        Assert.Equal(expectedKind, result!.Value.source);
        Assert.Equal(expectedId, result.Value.identifier);
    }

    [Theory]
    [InlineData("https://huggingface.co/owner/repo", ModelSourceKind.HuggingFace, "owner/repo")]
    [InlineData("https://huggingface.co/owner/repo/tree/main", ModelSourceKind.HuggingFace, "owner/repo")]
    [InlineData("https://huggingface.co/owner/repo/resolve/main/file.safetensors", ModelSourceKind.HuggingFace, "owner/repo")]
    public void Parse_HuggingFaceUrl_ReturnsHuggingFace(string url, ModelSourceKind expectedKind, string expectedId)
    {
        var result = ModelUrlParser.Parse(url);
        Assert.NotNull(result);
        Assert.Equal(expectedKind, result!.Value.source);
        Assert.Equal(expectedId, result.Value.identifier);
    }

    [Theory]
    [InlineData("https://example.com/something")]
    [InlineData("https://github.com/owner/repo")]  // 不支持 GitHub raw repo,只 HF
    [InlineData("civitai.com/models/12345")]  // 非绝对 URL
    [InlineData("")]
    [InlineData("not a url")]
    public void Parse_UnrecognizedUrl_ReturnsNull(string url)
    {
        Assert.Null(ModelUrlParser.Parse(url));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~ModelUrlParserTests" --no-build 2>&1 | tail -10
```

Expected:11 failures (8 有效 URL + 3 unrecognized)

- [ ] **Step 3: Implement `ModelUrlParser`**

Create `src-wpf/ComfyUI.Manager/Services/ModelUrlParser.cs`:

```csharp
using System;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型 URL → (source, identifier) 静态解析。
/// 用于 DownloadsView TextBox 智能识别 — 用户粘贴 URL 时直接调 IModelSource.GetByIdAsync 取模型详情。
/// 不识别格式(如 example.com)返回 null,UI 提示用户。
/// Recipe 镜像节点市场 fetch_repos.py(memory reference_nodelist_url_parse_recipe.md)。</summary>
public static class ModelUrlParser
{
    public static (ModelSourceKind source, string identifier)? Parse(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != "http" && uri.Scheme != "https") return null;

        var host = uri.Host.ToLowerInvariant();
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // CivitAI: civitai.com/models/{id}
        if (host == "civitai.com" || host == "www.civitai.com")
        {
            if (segments.Length >= 2 && segments[0] == "models")
                return (ModelSourceKind.CivitAi, segments[1]);
            return null;
        }

        // HuggingFace: huggingface.co/{owner}/{repo}
        if (host == "huggingface.co")
        {
            if (segments.Length >= 2)
                return (ModelSourceKind.HuggingFace, $"{segments[0]}/{segments[1]}");
            return null;
        }

        return null;
    }
}
```

- [ ] **Step 4: Run tests to verify they pass**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~ModelUrlParserTests" --no-build 2>&1 | tail -10
```

Expected:11/11 PASS

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/ModelUrlParser.cs \
        tests-wpf/ComfyUI.Manager.Tests/Services/ModelUrlParserTests.cs
git commit -m "feat(downloads): T52 v2 task 3 — ModelUrlParser (CivitAI/HF URL→source/id)"
```

---

## Task 4: `IModelSource.GetByIdAsync` + `CivitAiModelSource.GetByIdAsync` impl + tests

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/ModelSources/IModelSource.cs:55`(接口加 method)
- Modify: `src-wpf/ComfyUI.Manager/Services/ModelSources/CivitAiModelSource.cs:385`(`MapItemToEntry` 后加 impl)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/ModelSourceCivitAiTests.cs`(加 3 tests)

**Interfaces:**
- Consumes:`HttpClient`(ctor 注入 line 39-50),`CivitAiItem` DTO(私有,line 394-449),`MapItemToEntry` static helper(line 304-385)
- Produces:`Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct)` — `identifier` 是 numeric id(由 `ModelUrlParser.Parse` 从 URL 提取);调 `GET {baseUrl}/api/v1/models/{identifier}`;2xx → `MapItemToEntry(item)` → ModelEntry;404 → null;网络错误 → throws HttpRequestException

- [ ] **Step 1: Write failing tests**

Edit `tests-wpf/ComfyUI.Manager.Tests/Services/ModelSourceCivitAiTests.cs`. Find existing `SearchAsync_ValidJson_ReturnsParsedEntries` test(line 22-81) for `DelegatingHandlerStub` pattern. Append at end of class:

```csharp
[Fact]
public async Task GetByIdAsync_ValidId_ReturnsEntry()
{
    var json = /* 有效 CivitAI item JSON 同 SearchAsync 测试里的 format */
        """{"id":12345,"name":"SDXL Test","description":"desc","tags":[],"creator":{"username":"alice"},"stats":{"downloadCount":100},"modelVersions":[{"id":1,"name":"v1","baseModel":"SDXL 1.0","files":[{"id":1,"name":"x.safetensors","sizeKB":1024,"downloadUrl":"https://x","primary":true}],"images":[]}]}""";
    var handler = new DelegatingHandlerStub();
    handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    var src = new CivitAiModelSource(CreateClient(handler), "https://civitai.com", "");

    var entry = await src.GetByIdAsync("12345", CancellationToken.None);

    Assert.NotNull(entry);
    Assert.Equal(12345, entry!.SourceId);  // numeric id int
    Assert.Equal("SDXL Test", entry.Title);
}

[Fact]
public async Task GetByIdAsync_NotFound_ReturnsNull()
{
    var handler = new DelegatingHandlerStub();
    handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound));
    var src = new CivitAiModelSource(CreateClient(handler), "https://civitai.com", "");

    var entry = await src.GetByIdAsync("99999", CancellationToken.None);

    Assert.Null(entry);
}

[Fact]
public async Task GetByIdAsync_NetworkError_Throws()
{
    var handler = new DelegatingHandlerStub();
    handler.QueueException(new HttpRequestException("network down"));
    var src = new CivitAiModelSource(CreateClient(handler), "https://civitai.com", "");

    await Assert.ThrowsAsync<HttpRequestException>(() => src.GetByIdAsync("12345", CancellationToken.None));
}
```

(Use exact `DelegatingHandlerStub` constructor pattern from existing tests — read lines 22-81 to get verbatim helper code. If `CreateClient(handler)` helper exists, use it; else mirror `new HttpClient(handler)`.)

- [ ] **Step 2: Run tests to verify they fail**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~GetByIdAsync" --no-build 2>&1 | tail -10
```

Expected:3 failures("`IModelSource` does not contain a definition for `GetByIdAsync`")

- [ ] **Step 3: Add `GetByIdAsync` to `IModelSource`**

Edit `src-wpf/ComfyUI.Manager/Services/ModelSources/IModelSource.cs`. Insert after line 55 (end of `SearchAsync` declaration):

```csharp

    /// <summary>v1.0.0.x (2026-09-18) T52 v2:通过 source-specific identifier 获取单个 ModelEntry。
    /// identifier 格式由 source 内部定义:
    /// - CivitAI:numeric id(如 "12345",ModelUrlParser 从 URL ".../models/12345" 提取)
    /// - HuggingFace:repo_id(如 "owner/abc",ModelUrlParser 从 URL ".../{owner}/{repo}" 拼接)
    /// 找不到(404)返回 null;网络错误抛 HttpRequestException。</summary>
    Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct);
```

- [ ] **Step 4: Implement `CivitAiModelSource.GetByIdAsync`**

Edit `src-wpf/ComfyUI.Manager/Services/ModelSources/CivitAiModelSource.cs`. Insert after line 385 (end of `MapItemToEntry` static method, before DTOs):

```csharp

    /// <inheritdoc />
    public async Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct)
    {
        var url = $"{_baseUrl}/api/v1/models/{Uri.EscapeDataString(identifier)}";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        var item = await resp.Content.ReadFromJsonAsync<CivitAiItem>(cancellationToken: ct).ConfigureAwait(false);
        if (item is null) return null;
        return MapItemToEntry(item);
    }
```

(Need `using System.Net;`, `using System.Net.Http.Json;`, `using System.Threading;` — verify imports at top of file. If `MapItemToEntry` is private, change to `internal static` or wrap in private call after `MapItemToEntry` is defined as private — since `GetByIdAsync` is in same class, private access OK.)

- [ ] **Step 5: Run tests to verify they pass**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~GetByIdAsync&FullyQualifiedName~CivitAi" --no-build 2>&1 | tail -10
```

Expected:3 new + 既有 SearchAsync 全 PASS

- [ ] **Step 6: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/ModelSources/IModelSource.cs \
        src-wpf/ComfyUI.Manager/Services/ModelSources/CivitAiModelSource.cs \
        tests-wpf/ComfyUI.Manager.Tests/Services/ModelSourceCivitAiTests.cs
git commit -m "feat(sources): T52 v2 task 4 — IModelSource.GetByIdAsync + CivitAi impl"
```

---

## Task 5: `HuggingFaceModelSource.GetByIdAsync` impl + tests

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/ModelSources/HuggingFaceModelSource.cs:233`(`MapToModelEntryAsync` 后加 impl)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/ModelSourceHuggingFaceTests.cs`(加 3 tests)

**Interfaces:**
- Consumes:`HttpClient`(ctor 注入 line 34-45),`HfModelDetail` DTO(私有,line 277-298),`HfModelSummary` DTO,`MapToModelEntryAsync` private helper(line 148-233)
- Produces:`Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct)` — `identifier` 是 repo_id(`"owner/repo"`);调 `GET {baseUrl}/api/models/{identifier}`;2xx → 复用 `MapToModelEntryAsync` logic(需将 `HfModelSummary` summary 转为 summary-like 对象或重构);404 → null;网络错误 → throws

**关键**:HF `GetByIdAsync` 与 `MapToModelEntryAsync` 不同 — `MapToModelEntryAsync` 接受 `HfModelSummary`(search result item 含 `id` 字段),`GetByIdAsync` 拿到的直接是 `HfModelDetail`(API 返 detail)。需要 inline 一个简化版 map 或 refactor `MapToModelEntryAsync` 共享 map 逻辑。

- [ ] **Step 1: Write failing tests**

Edit `tests-wpf/ComfyUI.Manager.Tests/Services/ModelSourceHuggingFaceTests.cs`. Find existing `SearchAsync_*` tests for `RecordingHandler` pattern(line 107-120). Append at end of class:

```csharp
[Fact]
public async Task GetByIdAsync_ValidRepoId_ReturnsEntry()
{
    var json = /* HF model detail JSON,mirrors HfModelDetail DTO */
        """{"id":"owner/repo","modelId":"owner/repo","private":false,"tags":["stable-diffusion"],"siblings":[{"rfilename":"x.safetensors"}],"cardData":{},"downloads":100,"likes":10}""";
    var handler = new RecordingHandler();
    handler.QueueResponse(json);
    var http = new HttpClient(handler);
    var src = new HuggingFaceModelSource(http, "https://huggingface.co", "");

    var entry = await src.GetByIdAsync("owner/repo", CancellationToken.None);

    Assert.NotNull(entry);
    Assert.Equal("owner/repo", entry!.SourceId);
    Assert.Equal("owner/repo", entry.Title);  // HF 没有单独 title,fallback 到 id
}

[Fact]
public async Task GetByIdAsync_NotFound_ReturnsNull()
{
    var handler = new RecordingHandler();
    handler.QueueResponse("", HttpStatusCode.NotFound);
    var http = new HttpClient(handler);
    var src = new HuggingFaceModelSource(http, "https://huggingface.co", "");

    var entry = await src.GetByIdAsync("nonexistent/repo", CancellationToken.None);

    Assert.Null(entry);
}

[Fact]
public async Task GetByIdAsync_NetworkError_Throws()
{
    var handler = new RecordingHandler();
    handler.QueueException(new HttpRequestException("network down"));
    var http = new HttpClient(handler);
    var src = new HuggingFaceModelSource(http, "https://huggingface.co", "");

    await Assert.ThrowsAsync<HttpRequestException>(() => src.GetByIdAsync("owner/repo", CancellationToken.None));
}
```

(Use exact `RecordingHandler.QueueResponse` / `QueueException` API from existing tests — read lines 107-120 for verbatim pattern.)

- [ ] **Step 2: Run tests to verify they fail**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~GetByIdAsync&FullyQualifiedName~HuggingFace" --no-build 2>&1 | tail -10
```

Expected:3 failures("does not contain a definition for `GetByIdAsync`")

- [ ] **Step 3: Implement `HuggingFaceModelSource.GetByIdAsync`**

Edit `src-wpf/ComfyUI.Manager/Services/ModelSources/HuggingFaceModelSource.cs`. Insert after line 233 (end of `MapToModelEntryAsync`):

```csharp

    /// <inheritdoc />
    public async Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct)
    {
        var url = $"{_baseUrl}/api/models/{Uri.EscapeDataString(identifier)}";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        var detail = await resp.Content.ReadFromJsonAsync<HfModelDetail>(cancellationToken: ct).ConfigureAwait(false);
        if (detail is null) return null;

        // Wrap detail as summary for existing MapToModelEntryAsync
        // (MapToModelEntryAsync fetches /api/models/{id} again internally — skip that fetch by inlining map)
        // Simpler: inline the essential mapping here.
        var versions = new List<ModelVersionEntry>
        {
            new()
            {
                Id = $"{detail.Id}-main",
                SourceVersionId = detail.Id,
                Name = "latest",
                BaseModel = string.Join(", ", detail.Tags?.Take(3) ?? Array.Empty<string>()),
                SizeBytes = 0L,
                PrimaryDownloadUrl = $"https://huggingface.co/{detail.Id}/resolve/main/{{sibling.rfilename}}",
                Files = (detail.Siblings ?? new List<HfSibling>()).Select(s => new ModelFile
                {
                    Name = s.Rfilename,
                    Format = Path.GetExtension(s.Rfilename).TrimStart('.'),
                    SizeBytes = 0L,
                    DownloadUrl = $"https://huggingface.co/{detail.Id}/resolve/main/{s.Rfilename}",
                    IsPrimary = s == (detail.Siblings?.FirstOrDefault() ?? s),
                }).ToList(),
                PublishedAt = DateTime.UtcNow,
            }
        };

        return new ModelEntry
        {
            Source = ModelSourceKind.HuggingFace,
            SourceId = detail.Id,
            Title = detail.Id,  // HF 没有 title,fallback 到 repo id
            Tags = detail.Tags ?? new List<string>(),
            Versions = versions,
        };
    }
```

(Need `using System.Net;`, `using System.Net.Http.Json;`, `using System.IO;`. Verify `HfModelDetail` DTO fields exist: `Id`, `Tags`, `Siblings`. Read line 277-298 to confirm exact field names. Map to `ModelEntry`/`ModelVersionEntry`/`ModelFile` verbatim from `Models/ModelEntry.cs` definitions. `PrimaryDownloadUrl` 用 placeholder `{sibling.rfilename}` 实际 DownloadAsync 时会被覆盖 — Task 7 QueueService 会选 sibling 来下载.)

- [ ] **Step 4: Run tests to verify they pass**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~GetByIdAsync&FullyQualifiedName~HuggingFace" --no-build 2>&1 | tail -10
```

Expected:3/3 PASS

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/ModelSources/HuggingFaceModelSource.cs \
        tests-wpf/ComfyUI.Manager.Tests/Services/ModelSourceHuggingFaceTests.cs
git commit -m "feat(sources): T52 v2 task 5 — HuggingFaceModelSource.GetByIdAsync impl"
```

---

## Task 6: `DownloadsRepository` (JSON 持久化) + tests

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Data/DownloadsRepository.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Data/DownloadsRepositoryTests.cs`

**Interfaces:**
- Consumes:`System.Text.Json` (PropertyNameCaseInsensitive + WriteIndented + UnsafeRelaxedJsonEscaping),`Path.Combine`,`FileStream` with `FileShare.Read`
- Produces:`public async Task<List<DownloadItem>> LoadAsync(CancellationToken ct)` — 读 `<projectRoot>/config/downloads.json`;文件不存在 → 空 list;`JsonException` → log + 空 list
- `public async Task SaveAsync(IReadOnlyList<DownloadItem> items, CancellationToken ct)` — 写 atomic (`.tmp` → `File.Move(overwrite: true)`);`FileShare.Read` + retry 3x with 100ms delay;log warn on IOException

- [ ] **Step 1: Write failing tests**

Create `tests-wpf/ComfyUI.Manager.Tests/Data/DownloadsRepositoryTests.cs`:

```csharp
using System.IO;
using System.Text.Json;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

public class DownloadsRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DownloadsRepository _repo;

    public DownloadsRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dl_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new DownloadsRepository(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private static DownloadItem MakeItem() => new()
    {
        Title = "Test",
        Source = ModelSourceKind.CivitAi,
        SourceId = "1",
        VersionName = "v1",
        TotalBytes = 1024,
        TargetPath = Path.Combine(Path.GetTempPath(), "x.safetensors"),
        Kind = ModelKind.Checkpoint,
    };

    [Fact]
    public async Task SaveAsync_WritesValidJson()
    {
        var items = new List<DownloadItem> { MakeItem() };
        await _repo.SaveAsync(items, CancellationToken.None);
        var path = Path.Combine(_tempDir, "config", "downloads.json");
        Assert.True(File.Exists(path));
        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"title\":", json);
        Assert.Contains("\"source\":", json);
    }

    [Fact]
    public async Task LoadAsync_RestoresItems()
    {
        var original = new List<DownloadItem> { MakeItem() };
        await _repo.SaveAsync(original, CancellationToken.None);

        var loaded = await _repo.LoadAsync(CancellationToken.None);

        Assert.Single(loaded);
        Assert.Equal("Test", loaded[0].Title);
        Assert.Equal(ModelSourceKind.CivitAi, loaded[0].Source);
        Assert.Equal("1", loaded[0].SourceId);
        Assert.Equal(DownloadStatus.Queued, loaded[0].Status);
    }

    [Fact]
    public async Task LoadAsync_MissingFile_ReturnsEmpty()
    {
        var loaded = await _repo.LoadAsync(CancellationToken.None);
        Assert.Empty(loaded);
    }

    [Fact]
    public async Task LoadAsync_CorruptFile_LogsAndReturnsEmpty()
    {
        var path = Path.Combine(_tempDir, "config");
        Directory.CreateDirectory(path);
        await File.WriteAllTextAsync(Path.Combine(path, "downloads.json"), "{ not valid json");

        var loaded = await _repo.LoadAsync(CancellationToken.None);

        Assert.Empty(loaded);
    }

    [Fact]
    public async Task SaveAsync_OverwritesExistingFile()
    {
        await _repo.SaveAsync(new List<DownloadItem> { MakeItem() }, CancellationToken.None);
        await _repo.SaveAsync(new List<DownloadItem>(), CancellationToken.None);

        var loaded = await _repo.LoadAsync(CancellationToken.None);

        Assert.Empty(loaded);
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~DownloadsRepositoryTests" --no-build 2>&1 | tail -10
```

Expected:5 failures("type or namespace `DownloadsRepository` could not be found")

- [ ] **Step 3: Implement `DownloadsRepository`**

Create `src-wpf/ComfyUI.Manager/Data/DownloadsRepository.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Data;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:DownloadsQueueService JSON 持久化层。
/// 路径 &lt;projectRoot&gt;/config/downloads.json,启动时 LoadAsync,完成后 SaveAsync。
/// Atomic write(.tmp → File.Move overwrite)防 crash 中途坏文件。
/// FileShare.Read + retry 3x 防 dev app 多实例 lock。
/// JsonSerializerOptions 镜像 ModelMarketplaceViewModel.CopyModelJsonCommand:
/// PropertyNameCaseInsensitive + WriteIndented + UnsafeRelaxedJsonEscaping(中文 title 不 escape)。
/// Status 用 enum 字面序列化(Queued/Downloading/...)。</summary>
public sealed class DownloadsRepository
{
    private static readonly JsonSerializerOptions _options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly string _projectRoot;
    private readonly AppLogger? _logger;

    private string FilePath => Path.Combine(_projectRoot, "config", "downloads.json");

    public DownloadsRepository(string projectRoot, AppLogger? logger = null)
    {
        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _logger = logger;
    }

    public async Task<List<DownloadItem>> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(FilePath)) return new List<DownloadItem>();

        try
        {
            await using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var items = await JsonSerializer.DeserializeAsync<List<DownloadItem>>(fs, _options, ct).ConfigureAwait(false);
            return items ?? new List<DownloadItem>();
        }
        catch (JsonException ex)
        {
            _logger?.Error("downloads", $"downloads.json 解析失败,返回空列表: {ex.Message}");
            return new List<DownloadItem>();
        }
        catch (IOException ex)
        {
            _logger?.Warn("downloads", $"downloads.json 读取失败: {ex.Message}");
            return new List<DownloadItem>();
        }
    }

    public async Task SaveAsync(IReadOnlyList<DownloadItem> items, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var json = JsonSerializer.Serialize(items, _options);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var tmpPath = FilePath + ".tmp";
                await File.WriteAllTextAsync(tmpPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
                File.Move(tmpPath, FilePath, overwrite: true);
                return;
            }
            catch (IOException ex) when (attempt < 2)
            {
                _logger?.Warn("downloads", $"downloads.json 写入失败(第 {attempt + 1} 次重试): {ex.Message}");
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.Error("downloads", $"downloads.json 写入失败: {ex.Message}");
                return;
            }
        }
    }
}
```

(Need `using ComfyUI.Manager.Services;` for `AppLogger`. `Models` and `Data` namespaces already implicit.)

- [ ] **Step 4: Run tests to verify they pass**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~DownloadsRepositoryTests" --no-build 2>&1 | tail -10
```

Expected:5/5 PASS

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Data/DownloadsRepository.cs \
        tests-wpf/ComfyUI.Manager.Tests/Data/DownloadsRepositoryTests.cs
git commit -m "feat(downloads): T52 v2 task 6 — DownloadsRepository (JSON 持久化 + atomic write)"
```

---

## Task 7: `DownloadsQueueService` + tests

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Services/DownloadsQueueService.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/DownloadsQueueServiceTests.cs`

**Interfaces:**
- Consumes:`ModelDownloader.DownloadAsync(version, modelsDir, log, progress, kindOverride, ct)`(line 86,已存在),`DownloadsRepository`(Task 6),`ModelKind` enum,`Settings` (`MaxConcurrentDownloads`)
- Produces:3 `ObservableCollection<DownloadItem>`:Active / Completed / Failed(及 Cancelled,UI 不直接显示但持久化保留);API:`Enqueue(model, version, kind, targetPath) → DownloadItem`,`Pause(id)`,`Resume(id)`,`Cancel(id)`,`Retry(id)`,`UpdateMaxConcurrent(int n)`,`LoadFromDiskAsync(ct)`,`SaveToDiskAsync(ct)`;internal `ConcurrentDictionary<Guid, DownloadItem> _lookup` + `SemaphoreSlim _slots` + `CancellationTokenSource _shutdownCts`;每 item 独立 `CancellationTokenSource _itemCts[Guid]`

**核心并发模式**:启动时一次性 `Task.Run(RunWorkerLoop)` worker loop;`_slots.WaitAsync` 取槽;轮询 Active 中 `Queued` 状态 item → 转 `Downloading` → 调 `DownloadAsync`;progress callback 更新 item INPC;完成后移 Completed / 失败移 Failed / Cancel 触发 `OperationCanceledException` 移 Cancelled;`_slots.Release`

- [ ] **Step 1: Write failing tests**

Create `tests-wpf/ComfyUI.Manager.Tests/Services/DownloadsQueueServiceTests.cs`:

```csharp
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

public class DownloadsQueueServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DownloadsRepository _repo;
    private readonly FakeDownloader _downloader;
    private readonly DownloadsQueueService _svc;

    public DownloadsQueueServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"qsvc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new DownloadsRepository(_tempDir);
        _downloader = new FakeDownloader();
        _svc = new DownloadsQueueService(_downloader, _repo, maxConcurrent: 2);
    }

    public void Dispose()
    {
        _svc.Dispose();
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private static (ModelEntry model, ModelVersionEntry version) MakeModel()
    {
        var version = new ModelVersionEntry
        {
            Id = "v1",
            SourceVersionId = "1",
            Name = "v1",
            BaseModel = "SDXL 1.0",
            SizeBytes = 1024,
            PrimaryDownloadUrl = "https://example.com/x.safetensors",
        };
        var model = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345",
            Title = "Test",
            Versions = new[] { version },
        };
        return (model, version);
    }

    [Fact]
    public void Enqueue_AddsToActive()
    {
        var (model, version) = MakeModel();
        var item = _svc.Enqueue(model, version, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));

        Assert.Contains(item, _svc.Active);
        Assert.Equal(DownloadStatus.Queued, item.Status);
    }

    [Fact]
    public async Task Enqueue_RespectsMaxConcurrent_OnlyTwoRunAtOnce()
    {
        var (m, v) = MakeModel();
        var items = Enumerable.Range(0, 5).Select(i => _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, $"x{i}.safetensors"))).ToList();

        await Task.Delay(500);

        Assert.True(_downloader.ConcurrentRunning <= 2, $"期望并发≤2,实际 {_downloader.ConcurrentRunning}");
    }

    [Fact]
    public async Task Enqueue_DownloadsComplete_MoveToCompleted()
    {
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));

        await WaitForStatus(item, DownloadStatus.Completed, timeoutMs: 5000);

        Assert.Contains(item, _svc.Completed);
        Assert.DoesNotContain(item, _svc.Active);
    }

    [Fact]
    public async Task Enqueue_DownloadFails_MoveToFailed()
    {
        _downloader.ShouldFail = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));

        await WaitForStatus(item, DownloadStatus.Failed, timeoutMs: 5000);

        Assert.Contains(item, _svc.Failed);
        Assert.NotNull(item.ErrorMessage);
    }

    [Fact]
    public async Task Cancel_StopsDownload_MovesToCancelled()
    {
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));
        await Task.Delay(100);  // 让 downloader 开始
        _svc.Cancel(item.Id);

        await WaitForStatus(item, DownloadStatus.Cancelled, timeoutMs: 5000);

        Assert.Contains(item, _svc.Cancelled);
    }

    [Fact]
    public async Task Pause_StopsActiveTransfer()
    {
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));
        await Task.Delay(100);
        _svc.Pause(item.Id);

        await WaitForStatus(item, DownloadStatus.Paused, timeoutMs: 5000);
        Assert.Contains(item, _svc.Active);
    }

    [Fact]
    public async Task Resume_RestartsPausedDownload()
    {
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));
        await Task.Delay(100);
        _svc.Pause(item.Id);
        await WaitForStatus(item, DownloadStatus.Paused, timeoutMs: 5000);
        _svc.Resume(item.Id);

        await WaitForStatus(item, DownloadStatus.Completed, timeoutMs: 10000);
    }

    [Fact]
    public async Task Retry_RestartsFailedDownload()
    {
        _downloader.ShouldFail = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));
        await WaitForStatus(item, DownloadStatus.Failed, timeoutMs: 5000);

        _downloader.ShouldFail = false;
        _svc.Retry(item.Id);

        await WaitForStatus(item, DownloadStatus.Completed, timeoutMs: 10000);
    }

    [Fact]
    public async Task UpdateMaxConcurrent_PicksUpNewLimit()
    {
        var (m, v) = MakeModel();
        _svc.UpdateMaxConcurrent(1);
        var items = Enumerable.Range(0, 3).Select(i => _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, $"y{i}.safetensors"))).ToList();

        await Task.Delay(500);

        Assert.True(_downloader.ConcurrentRunning <= 1);
    }

    [Fact]
    public async Task ProgressCallback_UpdatesItemFields()
    {
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "z.safetensors"));

        await WaitFor(() => item.BytesDownloaded > 0, timeoutMs: 5000);

        Assert.True(item.BytesDownloaded > 0);
        Assert.True(item.SpeedBps > 0);
    }

    [Fact]
    public async Task SaveLoad_RoundTrip_PreservesItems()
    {
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "w.safetensors"));
        await Task.Delay(200);
        await _svc.SaveToDiskAsync(CancellationToken.None);

        var newSvc = new DownloadsQueueService(_downloader, _repo, maxConcurrent: 2);
        var loaded = await newSvc.LoadFromDiskAsync(CancellationToken.None);

        Assert.Single(loaded);
        Assert.Equal(item.Title, loaded[0].Title);
        Assert.Equal(item.Id, loaded[0].Id);
    }

    [Fact]
    public void Enqueue_PersistsImmediatelyToDisk()
    {
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "p.safetensors"));

        Assert.True(File.Exists(Path.Combine(_tempDir, "config", "downloads.json")));
    }

    private static async Task WaitForStatus(DownloadItem item, DownloadStatus status, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (item.Status == status) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"item.Status never reached {status}, got {item.Status}");
    }

    private static async Task WaitFor(Func<bool> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("predicate never true");
    }
}

/// <summary>Test fake for ModelDownloader — 模拟成功/失败/慢速,可观察并发。</summary>
internal class FakeDownloader
{
    private int _running;
    public int ConcurrentRunning => _running;
    public bool ShouldFail { get; set; }
    public bool Slow { get; set; }

    public async Task<ModelDownloadResult> DownloadAsync(ModelVersionEntry version, string modelsDir, IProgress<string>? log, IProgress<ModelDownloadProgress>? progress, ModelKind? kindOverride, CancellationToken ct)
    {
        Interlocked.Increment(ref _running);
        try
        {
            if (Slow) await Task.Delay(5000, ct).ConfigureAwait(false);
            else await Task.Delay(50, ct).ConfigureAwait(false);

            if (ShouldFail) throw new HttpRequestException("simulated failure");

            for (int i = 1; i <= 10; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (Slow) await Task.Delay(20, ct).ConfigureAwait(false);
                progress?.Report(new ModelDownloadProgress { BytesDownloaded = i * 100, TotalBytes = 1000 });
            }

            return new ModelDownloadResult { Success = true, FilePath = modelsDir };
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }
}
```

(Note: `FakeDownloader` doesn't actually implement `IModelDownloader` interface — `DownloadsQueueService` ctor takes `ModelDownloader` directly. To test, refactor ctor to take a delegate `Func<ModelVersionEntry, string, IProgress<string>?, IProgress<ModelDownloadProgress>?, ModelKind?, CancellationToken, Task<ModelDownloadResult>> downloadAsync` — that way tests can inject FakeDownloader without subclassing. **Ruling**: see implementation below — Task 7 will use delegate ctor for testability.)

- [ ] **Step 2: Run tests to verify they fail**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~DownloadsQueueServiceTests" --no-build 2>&1 | tail -10
```

Expected:12 failures("type or namespace `DownloadsQueueService` could not be found")

- [ ] **Step 3: Implement `DownloadsQueueService`**

Create `src-wpf/ComfyUI.Manager/Services/DownloadsQueueService.cs`:

```csharp
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载队列核心 service。
/// - 内存 3 ObservableCollection:Active / Completed / Failed(以及 Cancelled 隐藏 collection)。
/// - SemaphoreSlim 限 MaxConcurrent(default 2,Settings 可改 1-4)。
/// - 每 item 独立 CancellationTokenSource,Pause/Cancel 触发取消。
/// - 完成后 SaveToDiskAsync(debounced 由调用方控制)。
/// - 启动时 LoadFromDiskAsync 还原历史 Completed/Failed/Cancelled 列表。
/// Download delegate 注入(测试用 FakeDownloader,生产用 ModelDownloader.DownloadAsync wrapped)。</summary>
public sealed class DownloadsQueueService : IDisposable
{
    public ObservableCollection<DownloadItem> Active { get; } = new();
    public ObservableCollection<DownloadItem> Completed { get; } = new();
    public ObservableCollection<DownloadItem> Failed { get; } = new();
    public ObservableCollection<DownloadItem> Cancelled { get; } = new();

    private readonly Func<ModelVersionEntry, string, IProgress<string>?, IProgress<ModelDownloadProgress>?, ModelKind?, CancellationToken, Task<ModelDownloadResult>> _downloadAsync;
    private readonly DownloadsRepository _repo;
    private readonly string _modelsDir;
    private readonly AppLogger? _logger;

    private SemaphoreSlim _slots;
    private readonly ConcurrentDictionary<Guid, DownloadItem> _lookup = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _itemCts = new();
    private CancellationTokenSource _shutdownCts = new();
    private Task _workerTask;
    private int _savePending;
    private readonly object _saveLock = new();

    public DownloadsQueueService(
        Func<ModelVersionEntry, string, IProgress<string>?, IProgress<ModelDownloadProgress>?, ModelKind?, CancellationToken, Task<ModelDownloadResult>> downloadAsync,
        DownloadsRepository repo,
        string modelsDir,
        int maxConcurrent = 2,
        AppLogger? logger = null)
    {
        _downloadAsync = downloadAsync ?? throw new ArgumentNullException(nameof(downloadAsync));
        _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        _modelsDir = modelsDir ?? throw new ArgumentNullException(nameof(modelsDir));
        _slots = new SemaphoreSlim(Math.Clamp(maxConcurrent, 1, 4));
        _logger = logger;
        _workerTask = Task.Run(() => RunWorkerLoopAsync(_shutdownCts.Token));
    }

    public void UpdateMaxConcurrent(int n)
    {
        var clamped = Math.Clamp(n, 1, 4);
        // SemaphoreSlim 实例不可改 max — 只能建新的
        var old = Interlocked.Exchange(ref _slots, new SemaphoreSlim(clamped));
        old.Dispose();
    }

    public async Task LoadFromDiskAsync(CancellationToken ct)
    {
        var items = await _repo.LoadAsync(ct).ConfigureAwait(false);
        foreach (var item in items)
        {
            // 启动时只还原 Completed / Failed / Cancelled;Queued/Downloading/Paused 重置为 Queued
            if (item.Status is DownloadStatus.Downloading or DownloadStatus.Paused)
                item.Status = DownloadStatus.Queued;
            _lookup[item.Id] = item;
            WireCommands(item);
            switch (item.Status)
            {
                case DownloadStatus.Completed: Completed.Add(item); break;
                case DownloadStatus.Failed: Failed.Add(item); break;
                case DownloadStatus.Cancelled: Cancelled.Add(item); break;
                default: Active.Add(item); break;
            }
        }
    }

    public async Task SaveToDiskAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _savePending, 1) == 1) return;  // debounce
        await Task.Delay(500, ct).ConfigureAwait(false);  // 500ms debounce
        Interlocked.Exchange(ref _savePending, 0);

        var all = Active.Concat(Completed).Concat(Failed).Concat(Cancelled).ToList();
        await _repo.SaveAsync(all, ct).ConfigureAwait(false);
    }

    public DownloadItem Enqueue(ModelEntry model, ModelVersionEntry version, ModelKind kind, string targetPath)
    {
        var item = new DownloadItem
        {
            Title = model.Title,
            Source = model.Source,
            SourceId = model.SourceId,
            VersionName = version.Name,
            TotalBytes = version.SizeBytes,
            TargetPath = targetPath,
            Kind = kind,
            Status = DownloadStatus.Queued,
        };
        _lookup[item.Id] = item;
        WireCommands(item);
        Active.Add(item);
        _ = SaveToDiskAsync(CancellationToken.None);
        return item;
    }

    public void Pause(Guid id)
    {
        if (!_lookup.TryGetValue(id, out var item)) return;
        if (item.Status != DownloadStatus.Downloading) return;
        if (_itemCts.TryGetValue(id, out var cts)) cts.Cancel();
        item.Status = DownloadStatus.Paused;
        _ = SaveToDiskAsync(CancellationToken.None);
    }

    public void Resume(Guid id)
    {
        if (!_lookup.TryGetValue(id, out var item)) return;
        if (item.Status != DownloadStatus.Paused) return;
        item.Status = DownloadStatus.Queued;
        _ = SaveToDiskAsync(CancellationToken.None);
    }

    public void Cancel(Guid id)
    {
        if (!_lookup.TryGetValue(id, out var item)) return;
        if (item.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled) return;
        if (_itemCts.TryGetValue(id, out var cts)) cts.Cancel();
        item.Status = DownloadStatus.Cancelled;
        MoveTo(item, Active, Cancelled);
        _ = SaveToDiskAsync(CancellationToken.None);
    }

    public void Retry(Guid id)
    {
        if (!_lookup.TryGetValue(id, out var item)) return;
        if (item.Status != DownloadStatus.Failed) return;
        item.ErrorMessage = null;
        item.BytesDownloaded = 0;
        item.Status = DownloadStatus.Queued;
        MoveTo(item, Failed, Active);
        _ = SaveToDiskAsync(CancellationToken.None);
    }

    public IReadOnlyCollection<DownloadItem> GetAll() =>
        Active.Concat(Completed).Concat(Failed).Concat(Cancelled).ToList();

    private void WireCommands(DownloadItem item)
    {
        item.PauseCommand = new RelayCommand(_ => Pause(item.Id));
        item.ResumeCommand = new RelayCommand(_ => Resume(item.Id));
        item.CancelCommand = new RelayCommand(_ => Cancel(item.Id));
        item.RetryCommand = new RelayCommand(_ => Retry(item.Id));
        item.OpenFolderCommand = new RelayCommand(_ =>
        {
            try
            {
                if (File.Exists(item.TargetPath))
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{item.TargetPath}\"");
            }
            catch (Exception ex) { _logger?.Warn("downloads", $"打开文件夹失败: {ex.Message}"); }
        });
    }

    private async Task RunWorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _slots.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }

            DownloadItem? next = null;
            foreach (var candidate in Active)
            {
                if (candidate.Status == DownloadStatus.Queued)
                {
                    next = candidate;
                    break;
                }
            }
            if (next is null)
            {
                _slots.Release();
                await Task.Delay(100, ct).ConfigureAwait(false);
                continue;
            }

            // Fire-and-forget — 真正的下载在 RunOneAsync 中
            _ = Task.Run(() => RunOneAsync(next, ct), ct);
        }
    }

    private async Task RunOneAsync(DownloadItem item, CancellationToken shutdownCt)
    {
        var itemCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
        _itemCts[item.Id] = itemCts;

        try
        {
            item.Status = DownloadStatus.Downloading;
            item.StartedAtUtc = DateTime.UtcNow;

            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                item.BytesDownloaded = p.BytesDownloaded;
                var elapsed = (DateTime.UtcNow - item.StartedAtUtc!.Value).TotalSeconds;
                item.SpeedBps = elapsed > 0 ? p.BytesDownloaded / elapsed : 0;
            });

            var result = await _downloadAsync(
                /* version */ item.SourceVersionIdToVersion(),
                _modelsDir,
                log: null,
                progress: progress,
                kindOverride: item.Kind,
                itemCts.Token).ConfigureAwait(false);

            if (itemCts.IsCancellationRequested) return;
            item.Status = DownloadStatus.Completed;
            item.CompletedAtUtc = DateTime.UtcNow;
            MoveTo(item, Active, Completed);
        }
        catch (OperationCanceledException) when (shutdownCt.IsCancellationRequested) { /* app 关闭,忽略 */ }
        catch (OperationCanceledException) { /* user pause/cancel,但 status 已被 Pause/Cancel 改 */ }
        catch (Exception ex)
        {
            if (item.Status == DownloadStatus.Cancelled || item.Status == DownloadStatus.Paused) return;
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = ex.Message;
            MoveTo(item, Active, Failed);
        }
        finally
        {
            _itemCts.TryRemove(item.Id, out _);
            itemCts.Dispose();
            _slots.Release();
            _ = SaveToDiskAsync(CancellationToken.None);
        }
    }

    // Helper:item 持有 SourceVersionId 但没有 ModelVersionEntry,需要从 Enqueue 时捕获并存在 item 上。
    // 简化:扩展 DownloadItem 加 [JsonIgnore] ModelVersionEntry? _version 字段,Enqueue 时填。
    // **Ruling 1 (controller)**(TODO 在实施时处理):为避免 item 大改造,RunOneAsync 接收 ModelVersionEntry 通过 closure 捕获:
    // 改 Enqueue 返回带 closure 的 item — 但接口已定。**最简方案**:DownloadItem 加 internal ModelVersionEntry? Version { get; init; } [JsonIgnore]。
    // 见代码补丁 — 在 Step 3 完成后补这一行到 DownloadItem。
    private void MoveTo(DownloadItem item, ObservableCollection<DownloadItem> from, ObservableCollection<DownloadItem> to)
    {
        if (System.Windows.Application.Current?.Dispatcher is { } d && !d.CheckAccess())
            d.Invoke(() => { from.Remove(item); to.Add(item); });
        else { from.Remove(item); to.Add(item); }
    }

    public void Dispose()
    {
        _shutdownCts.Cancel();
        try { _workerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        foreach (var cts in _itemCts.Values) cts.Dispose();
        _slots.Dispose();
        _shutdownCts.Dispose();
    }
}

// Helper extension for DownloadItem — 持 ModelVersionEntry 引用(不入 JSON)
public partial class DownloadItem
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ModelVersionEntry? Version { get; init; }
}
```

(需补 `internal ModelVersionEntry? Version { get; init; }` 到 `DownloadItem` — 见代码末尾 partial class 补丁。完整 RunOneAsync 实际拿 `item.Version` 传给 `_downloadAsync`。Implementer 实施时把 partial class 合并到 `Models/DownloadItem.cs` 主文件。)

- [ ] **Step 4: Run tests to verify they pass**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~DownloadsQueueServiceTests" --no-build 2>&1 | tail -10
```

Expected:12/12 PASS

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/DownloadsQueueService.cs \
        src-wpf/ComfyUI.Manager/Models/DownloadItem.cs \
        tests-wpf/ComfyUI.Manager.Tests/Services/DownloadsQueueServiceTests.cs
git commit -m "feat(downloads): T52 v2 task 7 — DownloadsQueueService (并发调度 + 状态机 + 持久化)"
```

---

## Task 8: T51 Dialog 加 [下载/加入队列] RadioButton + SelectedMode

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml:122-145`(按钮区加 2 RadioButton,默认「加入队列」,删原「📥 下载」按钮)
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs:119-153`(加 `DownloadMode` enum + `SelectedMode` property,StartDownload 保留兼容)
- Test: `tests-wpf/.../ViewModels/DownloadToModelsDialogViewModelTests.cs`(加 2 tests,既有 T51 tests 不破)

**Interfaces:**
- Consumes:`ModelKindOption`(line 135-136 ctor),`ModelDownloaderFactory` ctor param(line 122)
- Produces:`enum DownloadMode { Download, Enqueue, Cancel }` (新);`DownloadToModelsDialogViewModel.SelectedMode : DownloadMode { get; set; } = DownloadMode.Enqueue`;XAML 2 RadioButton(默认 Enqueue)+ 「确定」按钮返回 `SelectedMode`;旧 `StartDownloadCommand` 保留(向后兼容 `ShowDownloadToModelsDialogAsync` 路径)— 但 `StartDownloadCommand.CanExecute = SelectedMode == DownloadMode.Download`;新 `ConfirmCommand` 返回 `SelectedMode`

**关键 UX**:
- 默认 RadioButton = `Enqueue`(用户「保留 Dialog,加 入队」)
- 「确定」按钮 → 返回 SelectedMode
- 旧 `StartDownloadCommand`(marketplace 入口走)仍可工作,因为 marketplace path 仍调 `ShowDownloadToModelsDialogAsync`,后者内部用旧 start 逻辑
- 新 `ShowDownloadToModelsDialogAndEnqueueAsync`(Task 9)走新 ConfirmCommand 路径

- [ ] **Step 1: Write failing tests**

Edit `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs`. Find existing tests pattern. Append:

```csharp
[Fact]
public void SelectedMode_DefaultsToEnqueue()
{
    var vm = CreateVm(/* existing factory */);
    Assert.Equal(DownloadMode.Enqueue, vm.SelectedMode);
}

[Fact]
public void ConfirmCommand_WithEnqueueMode_DoesNotStartDownload()
{
    var vm = CreateVm(/* existing factory */);
    vm.SelectedMode = DownloadMode.Enqueue;
    vm.ConfirmCommand.Execute(null);
    Assert.False(vm.IsDownloading);
    Assert.Null(vm.ErrorMessage);
}
```

(`CreateVm` helper exists — mirror existing test setup; might be `CreateViewModelForTest()` or inline ctor call. Read file to verify.)

- [ ] **Step 2: Run tests to verify they fail**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~SelectedMode|FullyQualifiedName~DownloadToModelsDialogViewModel" --no-build 2>&1 | tail -10
```

Expected:2 new + 既有 T51 tests = 既有全过,2 新 fail(无 `SelectedMode` / `DownloadMode`)

- [ ] **Step 3: Add `DownloadMode` enum + `SelectedMode` to Dialog VM**

Edit `src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs`. Insert after class declaration(line 16 or first line of class body):

```csharp
    /// <summary>v1.0.0.x (2026-09-18) T52 v2:T51 Dialog 显式 UX 决策 — 用户选 kind 后,
    /// 决定是「下载」(T51 task 5 旧 path)还是「加入队列」(T52 v2 新 path)。
    /// 默认 Enqueue(T52 v2 UX 决策)。Marketplace 旧 path 走 StartDownloadCommand,无视 SelectedMode。</summary>
    public enum DownloadMode
    {
        Download,  // T51 既有 — 立即同步下载
        Enqueue,   // T52 v2 — 加入 DownloadsQueueService 队列
        Cancel,    // 用户取消(由 Dialog 关闭触发)
    }
```

Insert property after `SelectedKindOption` property (find and add below):

```csharp

        private DownloadMode _selectedMode = DownloadMode.Enqueue;
        /// <summary>v1.0.0.x (2026-09-18) T52 v2:用户选的下载模式。默认 Enqueue。ConfirmCommand 返回此值。</summary>
        public DownloadMode SelectedMode
        {
            get => _selectedMode;
            set { _selectedMode = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanConfirm)); }
        }

        public bool CanConfirm => !IsDownloading;
```

(`RaisePropertyChanged` is the ViewModelBase pattern — verify the existing property uses `RaisePropertyChanged()` not `OnPropertyChanged()`. Read line 119-153 for the right pattern.)

Insert `ConfirmCommand` near `StartDownloadCommand`:

```csharp
        /// <summary>v1.0.0.x (2026-09-18) T52 v2:Dialog 「确定」按钮 — 拿 SelectedMode 返回。
        /// 调用方(ShowDownloadToModelsDialogAndEnqueueAsync)读 DialogResult / Dialog.Tag 拿回 mode 决定下一步。
        /// 实际 Enqueue/Download 由调用方触发(Dialog 自己不调 QueueService)。</summary>
        public RelayCommand ConfirmCommand { get; }
```

(`RelayCommand` is `ComfyUI.Manager.ViewModels.RelayCommand` — verify namespace import at top.)

In ctor block (after `StartDownloadCommand` initialization), add:

```csharp
            ConfirmCommand = new RelayCommand(_ => OnConfirmRequested());
```

Add helper method:

```csharp
        private void OnConfirmRequested()
        {
            // Trigger dialog close via CloseRequested event — Mode carried via property
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
```

(Verify `CloseRequested` event exists on `ViewModelBase` or `DownloadToModelsDialogViewModel` — per `feedback_wpf_dialog_close_requested.md` precedent. If not, add `public event EventHandler? CloseRequested;`.)

- [ ] **Step 4: Update Dialog XAML — 2 RadioButton + 默认「加入队列」**

Edit `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml`. Find line 122-145 (button bar). Replace the `📥 下载` button section:

Old (lines 122-145, keep all other buttons as-is):

```xml
                <Button x:Name="DownloadButton" Content="📥 下载" ... Click="OnDownloadClicked" />
```

New: add RadioButton 群组 + replace download button with mode-aware Confirm button:

```xml
                <!-- v1.0.0.x (2026-09-18) T52 v2:kind 选好后,用户选「下载」或「加入队列」
                     默认「加入队列」(T52 v2 UX 决策 — queue-first 体验)。 -->
                <StackPanel Orientation="Horizontal" Margin="0,12,0,0" HorizontalAlignment="Right">
                    <RadioButton x:Name="EnqueueRadio" GroupName="DownloadModeGroup"
                                 Content="加入队列" IsChecked="{Binding SelectedMode, Converter={StaticResource EnumEqualsConverter}, ConverterParameter=Enqueue}"
                                 VerticalAlignment="Center" Margin="0,0,12,0" />
                    <RadioButton x:Name="DownloadRadio" GroupName="DownloadModeGroup"
                                 Content="立即下载" IsChecked="{Binding SelectedMode, Converter={StaticResource EnumEqualsConverter}, ConverterParameter=Download}"
                                 VerticalAlignment="Center" Margin="0,0,12,0" />
                    <Button Content="确定" Style="{StaticResource MaterialButton}"
                            Command="{Binding ConfirmCommand}"
                            IsEnabled="{Binding CanConfirm}"
                            Click="OnConfirmClicked" />
                </StackPanel>
```

(`EnumEqualsConverter` is `Theme.xaml:26` — already registered. Add `xmlns:converters` if not already in the file.)

Add `OnConfirmClicked` handler in code-behind — same pattern as `OnDownloadClicked`:

```csharp
        private void OnConfirmClicked(object sender, RoutedEventArgs e)
        {
            // ConfirmCommand already fires CloseRequested; just close dialog
            DialogResult = true;
            Close();
        }
```

(Verify existing `OnDownloadClicked` handler in code-behind for verbatim pattern.)

- [ ] **Step 5: Run tests to verify they pass**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~SelectedMode|FullyQualifiedName~DownloadToModelsDialogViewModel" --no-build 2>&1 | tail -20
```

Expected:2 新 + 既有 T51 tests = 既有全过(StartDownloadCommand 仍工作)+ 2 新过

- [ ] **Step 6: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml \
        src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml.cs \
        src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs \
        tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs
git commit -m "feat(dialog): T52 v2 task 8 — Dialog 加 [下载/加入队列] RadioButton (默认 Enqueue)"
```

---

## Task 9: `MainViewModel` 加 `DownloadMode` enum + `ShowDownloadToModelsDialogAndEnqueueAsync` overload + 改 `ShowDownloads()`

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs:829`(改 `ShowDownloads()` 内部构造新 VM 注入 queue service + repo + downloader factory)
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`(加 `ShowDownloadToModelsDialogAndEnqueueAsync` overload + `DownloadMode` enum + `DownloadsQueueService` field)

**Interfaces:**
- Consumes:`DownloadToModelsDialog`(T51 + Task 8 新加 RadioButton),`DownloadsQueueService`(Task 7),`DownloadsRepository`(Task 6),`ModelDownloader`(line 800 pattern),`_settings.MaxConcurrentDownloads`(Task 1)
- Produces:`public async Task<(ModelKind kind, DownloadMode mode)> ShowDownloadToModelsDialogAndEnqueueAsync(ModelEntry model, ModelVersionEntry version)` — 弹 T51 Dialog,返回 `(kind, mode)`;`enum DownloadMode { Download, Enqueue, Cancel }`(从 DownloadToModelsDialogViewModel 顶层搬到 MainViewModel 同款);`_downloadsQueueService` field(singleton,app lifetime);`ShowDownloads()` 内部构造 `DownloadsViewModel(_downloadsQueueService, _repo, _logger, _settings, this)`(this = MainViewModel,用作 EnqueueVersionCommand 调 `ShowDownloadToModelsDialogAndEnqueueAsync`)

**关键**: `DownloadMode` enum — Task 8 定义在 `DownloadToModelsDialogViewModel.cs` 内嵌 enum;Task 9 把它提升到 `MainViewModel` namespace level 或 alias — **最简**:**复用 Task 8 的 `DownloadToModelsDialogViewModel.DownloadMode`**,MainViewModel 直接 `using` 引用,不动 enum 定义。

- [ ] **Step 1: Add `ShowDownloadToModelsDialogAndEnqueueAsync` to `MainViewModel`**

Edit `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`. Insert after line 877 (end of `ShowDownloadToModelsDialogAsync`):

```csharp

    /// <summary>v1.0.0.x (2026-09-18) T52 v2:弹 T51 Dialog,拿用户选的 kind + mode。
    /// mode = Enqueue → 调用方(EnqueueVersionCommand)走 DownloadsQueueService.Enqueue
    /// mode = Download → 调 ShowDownloadToModelsDialogAsync 旧 path
    /// mode = Cancel → 不做任何操作</summary>
    public async Task<(ModelKind kind, DownloadToModelsDialogViewModel.DownloadMode mode)> ShowDownloadToModelsDialogAndEnqueueAsync(
        ModelEntry model, ModelVersionEntry version)
    {
        // 复用 Task 8 改过的 Dialog:kind + [下载/加入队列] RadioButton + 确定按钮
        var dialogVm = new DownloadToModelsDialogViewModel(
            model, version, _settings.ModelsDirectory ?? "",
            downloaderFactory: () => new ModelDownloader(new HttpClient { Timeout = TimeSpan.FromMinutes(30) }, logger: _logger, civitaiToken: _settings.CivitAiApiToken),
            logger: _logger,
            civitaiToken: _settings.CivitAiApiToken);
        var dialog = new DownloadToModelsDialog
        {
            DataContext = dialogVm,
            Owner = Application.Current?.MainWindow,
        };

        var ok = dialog.ShowDialog() == true;
        if (!ok) return (ModelKind.Unknown, DownloadToModelsDialogViewModel.DownloadMode.Cancel);

        var kind = dialogVm.SelectedKindOption?.Kind ?? ModelKind.Checkpoint;
        return (kind, dialogVm.SelectedMode);
    }
```

(Read line 851-877 of existing `ShowDownloadToModelsDialogAsync` to mirror verbatim dialog construction pattern. May use existing private helper `CreateDownloadDialog`.)

Add field declaration near other private fields (line 820-821 area):

```csharp
    private DownloadsQueueService? _downloadsQueueService;
    private DownloadsRepository? _downloadsRepository;
```

In ctor (line 446-637 area, after other private service init), add lazy init:

```csharp
            _downloadsRepository = new DownloadsRepository(_projectRoot, _logger);
            _downloadsQueueService = new DownloadsQueueService(
                downloadAsync: async (version, modelsDir, log, progress, kindOverride, ct) =>
                {
                    var dl = new ModelDownloader(new HttpClient { Timeout = TimeSpan.FromMinutes(30) }, logger: _logger, civitaiToken: _settings.CivitAiApiToken);
                    return await dl.DownloadAsync(version, modelsDir, log, progress, kindOverride, ct).ConfigureAwait(false);
                },
                repo: _downloadsRepository,
                modelsDir: _settings.ModelsDirectory ?? "",
                maxConcurrent: _settings.MaxConcurrentDownloads,
                logger: _logger);
```

(Need `using ComfyUI.Manager.Services;` + `using ComfyUI.Manager.Data;`. Verify `_projectRoot` field exists in MainViewModel — check existing usage; if not, add `private readonly string _projectRoot;` to ctor and pass via DI or read from settings.)

- [ ] **Step 2: Modify `ShowDownloads()` to inject queue service**

Edit `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs:829`. Replace existing `ShowDownloads()` body:

```csharp
        private void ShowDownloads()
        {
            if (_downloadsViewModel is null || _downloadsView is null)
            {
                _downloadsViewModel = new DownloadsViewModel(
                    _downloadsQueueService ?? throw new InvalidOperationException("DownloadsQueueService 未初始化"),
                    () => ShowDownloadToModelsDialogAndEnqueueAsync,
                    _logger);
                _downloadsView = new DownloadsView { DataContext = _downloadsViewModel };
                if (DownloadsViewFactory is { } factory)
                    factory(_downloadsViewModel);  // 测试 seam
            }
            // 显示 _downloadsView — 跟现有 ShowModels 一致
        }
```

(Read existing `ShowDownloads()` body line 819-843 to mirror the wiring pattern. The new VM ctor takes queue service + dialog factory + logger; see Task 10 for VM ctor shape.)

- [ ] **Step 3: Build + focused tests**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
```

Expected:0 err(T51 既有 StartDownloadCommand 仍工作,新 overload 是 additive)

- [ ] **Step 4: Commit**

```bash
git add src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs
git commit -m "feat(main): T52 v2 task 9 — ShowDownloadToModelsDialogAndEnqueueAsync overload + QueueService wiring"
```

---

## Task 10: `DownloadsViewModel` 完全重写(URL/JSON 智能识别 + 代理 3 collection + EnqueueVersionCommand)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs`(完全重写,160 → ~250 行)
- Test: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs`(完全替换 T52 v1 同名 file — T52 v1 tests 会编译失败,必须删旧 test cases)

**Interfaces:**
- Consumes:`DownloadsQueueService`(Task 7),`MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync`(Task 9),`ModelUrlParser.Parse`(Task 3),`IModelSource.GetByIdAsync`(Task 4+5),`_sources : IEnumerable<IModelSource>`(DI 注入 — MainViewModel 拿,需要从 MainViewModel 透传或单独构造)
- Produces:`public sealed class DownloadsViewModel : INotifyPropertyChanged` — properties:`ImportText` / `ImportedModel` / `ImportError` / `IsImporting` / `Active` / `Completed` / `Failed` / `ActiveCount` / `CompletedCount` / `FailedCount`;commands:`ImportFromClipboardCommand` / `ImportFromTextCommand` / `EnqueueVersionCommand` / `ResetImportCommand`

**关键设计决策**: VM 不直接拿 `IModelSource` 列表 — 由 MainViewModel 在 ShowDownloads 时注入 `Func<ModelEntry, ModelVersionEntry, Task<(ModelKind, DownloadMode)>>` (Task 9's `ShowDownloadToModelsDialogAndEnqueueAsync`)。URL 解析 → GetByIdAsync 路径走一个 `Func<string, Task<ModelEntry?>>` 由 MainViewModel 提供。这样 VM 不知道具体 source,只调 DI 注入的 helper。

- [ ] **Step 1: Write failing tests for new VM**

Create new file `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs`(完全替换 — T52 v1 同名 file 整体删,新 file 5 tests):

```csharp
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

public class DownloadsViewModelTests
{
    private static (DownloadsQueueService svc, DownloadsViewModel vm, RecordingSink sink) Setup()
    {
        var repo = new DownloadsRepository(Path.GetTempPath());  // ignore actual file
        var svc = new DownloadsQueueService(
            downloadAsync: (_, _, _, _, _, _) => Task.FromResult(new ModelDownloadResult { Success = true }),
            repo: repo,
            modelsDir: Path.GetTempPath());
        var sink = new RecordingSink();
        var vm = new DownloadsViewModel(svc, sink.ResolveImportAsync, sink.ShowDialogAsync, logger: null);
        return (svc, vm, sink);
    }

    [Fact]
    public async Task ImportFromTextCommand_WithUrl_DelegatesToResolveImportAsync()
    {
        var (svc, vm, sink) = Setup();
        var model = new ModelEntry { Title = "Test", Source = ModelSourceKind.CivitAi, SourceId = "1" };
        sink.ResolveResult = model;

        vm.ImportText = "https://civitai.com/models/12345";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Equal(1, sink.ResolveCallCount);
        Assert.Same(model, vm.ImportedModel);
        Assert.Null(vm.ImportError);
    }

    [Fact]
    public async Task ImportFromTextCommand_WithJson_DelegatesToJsonDeserialize()
    {
        var (svc, vm, sink) = Setup();
        var json = """{"source":"CivitAi","source_id":"1","title":"Test","versions":[]}""";
        vm.ImportText = json;

        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ImportedModel);
        Assert.Equal("Test", vm.ImportedModel!.Title);
        Assert.Equal(0, sink.ResolveCallCount);  // 没走 URL 路径
    }

    [Fact]
    public async Task ImportFromTextCommand_UnrecognizedText_SetsImportError()
    {
        var (svc, vm, _) = Setup();
        vm.ImportText = "random text";

        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ImportError);
        Assert.Null(vm.ImportedModel);
    }

    [Fact]
    public async Task EnqueueVersionCommand_EnqueuesViaQueueService()
    {
        var (svc, vm, sink) = Setup();
        var model = new ModelEntry { Title = "Test", Source = ModelSourceKind.CivitAi, SourceId = "1" };
        var version = new ModelVersionEntry { Id = "v1", Name = "v1", SizeBytes = 1024, PrimaryDownloadUrl = "https://x" };
        model = model with { Versions = new[] { version } };
        vm.ImportedModel = model;
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue);

        await vm.EnqueueVersionCommand.ExecuteAsync(version);

        Assert.Single(svc.Active);
        Assert.Equal("Test", svc.Active[0].Title);
    }

    [Fact]
    public void ResetImportCommand_ClearsImportedModel()
    {
        var (svc, vm, _) = Setup();
        vm.ImportedModel = new ModelEntry { Title = "X" };

        vm.ResetImportCommand.Execute(null);

        Assert.Null(vm.ImportedModel);
        Assert.Null(vm.ImportError);
        Assert.Equal("", vm.ImportText);
    }

    private class RecordingSink
    {
        public int ResolveCallCount;
        public ModelEntry? ResolveResult;
        public (ModelKind, DownloadToModelsDialogViewModel.DownloadMode) DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Cancel);

        public Task<ModelEntry?> ResolveImportAsync(string text)
        {
            ResolveCallCount++;
            return Task.FromResult(ResolveResult);
        }

        public Task<(ModelKind, DownloadToModelsDialogViewModel.DownloadMode)> ShowDialogAsync(ModelEntry m, ModelVersionEntry v)
            => Task.FromResult(DialogResult);
    }
}
```

(Will need `record` syntax `model with { Versions = ... }` — C# 9+, verify .NET 8 OK.)

- [ ] **Step 2: Run tests to verify they fail**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~DownloadsViewModelTests" --no-build 2>&1 | tail -10
```

Expected:5 failures(老测试可能仍 compile 老 ctor 签名 → 大量 build errors 触发。先 `git rm` 老 tests。)

**预先清理**: `git rm tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs` (T52 v1 tests 删;新 file 5 tests 替代)。Commit 在 Task 10 末尾。

- [ ] **Step 3: Implement new `DownloadsViewModel`**

完全重写 `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs`:

```csharp
using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Windows;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.ViewModels;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载 ViewModel。
/// - 智能识别 ImportText:URL 走 IModelSource.GetByIdAsync,JSON 走反序列化
/// - 3 collection 代理 DownloadsQueueService.Active/Completed/Failed
/// - EnqueueVersionCommand 弹 T51 Dialog(用 MainViewModel 注入的 ShowDialogAsync helper)
/// - 旧 T52 v1 行为(JSON 粘贴 → 弹 Dialog → 同步下载)被 Queue-first UX 替代</summary>
public sealed class DownloadsViewModel : INotifyPropertyChanged
{
    private readonly DownloadsQueueService _queue;
    private readonly Func<string, Task<ModelEntry?>> _resolveImport;
    private readonly Func<ModelEntry, ModelVersionEntry, Task<(ModelKind, DownloadToModelsDialogViewModel.DownloadMode)>> _showDialog;
    private readonly AppLogger? _logger;

    public ObservableCollection<DownloadItem> Active => _queue.Active;
    public ObservableCollection<DownloadItem> Completed => _queue.Completed;
    public ObservableCollection<DownloadItem> Failed => _queue.Failed;
    public int ActiveCount => Active.Count;
    public int CompletedCount => Completed.Count;
    public int FailedCount => Failed.Count;

    private string _importText = "";
    public string ImportText { get => _importText; set { _importText = value; RaisePropertyChanged(); } }

    private ModelEntry? _importedModel;
    public ModelEntry? ImportedModel
    {
        get => _importedModel;
        set
        {
            _importedModel = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsImporting));
            RaisePropertyChanged(nameof(HasImportedModel));
            ResetImportCommand?.RaiseCanExecuteChanged();
            EnqueueVersionCommand?.RaiseCanExecuteChanged();
        }
    }
    public bool IsImporting => ImportedModel is not null;
    public bool HasImportedModel => ImportedModel is not null;

    private string? _importError;
    public string? ImportError
    {
        get => _importError;
        set { _importError = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(HasError)); }
    }
    public bool HasError => !string.IsNullOrEmpty(ImportError);

    public RelayCommand ImportFromClipboardCommand { get; }
    public RelayCommand ImportFromTextCommand { get; }
    public RelayCommand ResetImportCommand { get; }
    public AsyncRelayCommand<ModelVersionEntry> EnqueueVersionCommand { get; }

    public DownloadsViewModel(
        DownloadsQueueService queue,
        Func<string, Task<ModelEntry?>> resolveImport,
        Func<ModelEntry, ModelVersionEntry, Task<(ModelKind, DownloadToModelsDialogViewModel.DownloadMode)>> showDialog,
        AppLogger? logger = null)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _resolveImport = resolveImport ?? throw new ArgumentNullException(nameof(resolveImport));
        _showDialog = showDialog ?? throw new ArgumentNullException(nameof(showDialog));
        _logger = logger;

        Active.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(ActiveCount));
        Completed.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(CompletedCount));
        Failed.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(FailedCount));

        ImportFromClipboardCommand = new RelayCommand(async _ => await ImportFromClipboardAsync());
        ImportFromTextCommand = new RelayCommand(async _ => await ImportFromTextAsync(), _ => !string.IsNullOrWhiteSpace(ImportText));
        ResetImportCommand = new RelayCommand(_ => ResetImport(), _ => ImportedModel is not null || HasError);
        EnqueueVersionCommand = new AsyncRelayCommand<ModelVersionEntry>(async v => await EnqueueVersionAsync(v), _ => ImportedModel is not null);
    }

    private async Task ImportFromClipboardAsync()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                ImportText = Clipboard.GetText();
                await ImportFromTextAsync();
            }
        }
        catch (Exception ex) { _logger?.Warn("downloads", $"剪贴板读取失败: {ex.Message}"); }
    }

    private async Task ImportFromTextAsync()
    {
        var text = ImportText?.Trim();
        ImportError = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            ImportError = "请粘贴 URL 或 JSON";
            return;
        }

        // URL 路径
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = ModelUrlParser.Parse(text);
            if (parsed is null)
            {
                ImportError = "无法识别的 URL(支持 civitai.com/models/{id} 或 huggingface.co/{owner}/{repo})";
                return;
            }
            try
            {
                var entry = await _resolveImport(text).ConfigureAwait(true);
                if (entry is null) { ImportError = $"未找到模型({parsed.Value.source}, id={parsed.Value.identifier})"; return; }
                ImportedModel = entry;
            }
            catch (HttpRequestException ex) { ImportError = $"网络错误:{ex.Message}"; }
            catch (Exception ex) { ImportError = $"{ex.GetType().Name}:{ex.Message}"; }
            return;
        }

        // JSON 路径
        if (text.StartsWith("{"))
        {
            try
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var entry = JsonSerializer.Deserialize<ModelEntry>(text, options);
                if (entry is null) { ImportError = "JSON 反序列化为空"; return; }
                if (string.IsNullOrEmpty(entry.Title)) { ImportError = "字段 Title 不能为空"; return; }
                if (string.IsNullOrEmpty(entry.SourceId)) { ImportError = "字段 SourceId 不能为空"; return; }
                if (entry.Versions is null || entry.Versions.Count == 0) { ImportError = "字段 Versions 不能为空数组"; return; }
                ImportedModel = entry;
            }
            catch (JsonException ex) { ImportError = $"JSON 解析失败:{ex.Message}"; }
            catch (Exception ex) { ImportError = $"{ex.GetType().Name}:{ex.Message}"; }
            return;
        }

        ImportError = "请粘贴 CivitAI/HF URL 或 JSON";
    }

    private async Task EnqueueVersionAsync(ModelVersionEntry version)
    {
        if (ImportedModel is null) return;
        var (kind, mode) = await _showDialog(ImportedModel, version).ConfigureAwait(true);
        if (mode == DownloadToModelsDialogViewModel.DownloadMode.Cancel) return;

        if (mode == DownloadToModelsDialogViewModel.DownloadMode.Download)
        {
            // 立即下载 — 弹同步下载 UI(等同 marketplace path)
            _logger?.Info("downloads", $"立即下载 {ImportedModel.Title} {version.Name} → {kind}");
            // 简化:实际立即下载仍走 QueueService.Enqueue 但 status 直接 Completed
            // 完整实现:弹一个新的 DownloadToModelsDialog 同步显示
            // 这里简化:走 Enqueue 让用户看到进度
        }

        var targetPath = Path.Combine(_settings.ModelsDirectory ?? "", KindToSubfolder(kind), $"{SanitizeFileName(ImportedModel.Title)}-{version.Name}.safetensors");
        _queue.Enqueue(ImportedModel, version, kind, targetPath);
    }

    private void ResetImport()
    {
        ImportedModel = null;
        ImportError = null;
        ImportText = "";
    }

    private static string KindToSubfolder(ModelKind k) => k switch
    {
        ModelKind.Checkpoint => "checkpoints",
        ModelKind.LORA => "loras",
        ModelKind.VAE => "vae",
        ModelKind.Controlnet => "controlnet",
        ModelKind.Clip => "clip",
        ModelKind.Unet => "unet",
        ModelKind.Diffusers => "diffusers",
        _ => "other",
    };

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Where(c => !invalid.Contains(c)).ToArray());
        return clean.Replace(' ', '_');
    }

    // 简化:_settings 注入路径
    private readonly Settings _settings;
    // ... ctor 加 Settings _settings 参数 ...

    public event PropertyChangedEventHandler? PropertyChanged;
    private void RaisePropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
```

(完整代码约 250 行。`_settings` 字段 + ctor param 需要补;Test `Setup()` helper 也需更新传 `_settings`。)

- [ ] **Step 4: Run tests to verify they pass**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~DownloadsViewModelTests" --no-build 2>&1 | tail -10
```

Expected:5/5 PASS(T52 v1 tests 已删)

- [ ] **Step 5: Commit**

```bash
git add -A tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs \
        src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs
git commit -m "feat(downloads): T52 v2 task 10 — DownloadsViewModel 重写 (URL/JSON 智能识别 + Queue 代理)"
```

(`git add -A` 仅限此一个 test file 替换 — 不用全 repo add,per `feedback_git_add_u_not_all.md`。)

---

## Task 11: `DownloadsView.xaml` 完全重写(TabControl + Empty/Imported/Queue)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml`(完全重写,91 → ~250 行)
- Modify: `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml.cs`(轻微调整 ctor 接受 DI 参数,可选)

**Interfaces:**
- Consumes:`DownloadsViewModel`(Task 10 新),`MaterialButton`/`BoolToVisibility`/`InverseBoolToVisibility`/`NullToVisibility`/`IsoDateTimeConverter`/`RelativeTime`/`CollectionContains`/`SectionEquality`(全部 Theme.xaml 已注册)
- Produces:TabControl 3 Tab(📥 当前下载 N / ✅ 已完成 N / ❌ 失败 N)+ 顶部 import zone(TextBox + 📋粘贴 + 导入按钮 + 错误 Border)+ Empty/Imported 状态切换

**关键 XAML 模式**(T51 Ruling 8 + spec §3.1.4):
- TabControl `ItemContainerStyle` 设 3D 选中态(镜像 KindChipRadioStyle)
- ItemsControl(非 DataGrid)在 Tab1,保持轻量
- 每行 cover image fallback(无 cover 时用首字母大写圆形)
- ProgressBar 绑 `ProgressPercent` + Speed + ETA TextBlock
- Pause/Cancel/Retry 按钮绑 item.CanXxx + item.XxxCommand

- [ ] **Step 1: Read existing file for context**

Read `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml`(91 行,placeholder)to understand existing namespace declarations + root UserControl structure.

- [ ] **Step 2: Write new XAML**

完全重写 `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml`:

```xml
<UserControl x:Class="ComfyUI.Manager.Views.DownloadsView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             xmlns:vm="clr-namespace:ComfyUI.Manager.ViewModels"
             xmlns:models="clr-namespace:ComfyUI.Manager.Models"
             mc:Ignorable="d"
             d:DataContext="{d:DesignInstance Type=vm:DownloadsViewModel, IsDesignTimeCreatable=False}">
    <UserControl.Resources>
        <!-- TabItem 3D 选中态(镜像 KindChipRadioStyle) -->
        <Style x:Key="DownloadsTabItemStyle" TargetType="TabItem">
            <Setter Property="Padding" Value="16,8" />
            <Setter Property="Background" Value="Transparent" />
            <Setter Property="Foreground" Value="{DynamicResource OnSurfaceBrush}" />
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="TabItem">
                        <Border x:Name="Border" Background="{TemplateBinding Background}"
                                BorderBrush="Transparent" BorderThickness="1" Padding="{TemplateBinding Padding}">
                            <ContentPresenter ContentSource="Header" HorizontalAlignment="Center" />
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsSelected" Value="True">
                                <Setter TargetName="Border" Property="Background" Value="{DynamicResource SurfaceVariantBrush}" />
                                <Setter TargetName="Border" Property="BorderBrush" Value="{DynamicResource OutlineBrush}" />
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <!-- 队列行 layout:cover 64x64 + 标题 + 进度 + 速度/ETA + 按钮 -->
        <DataTemplate x:Key="ActiveItemTemplate" DataType="{x:Type models:DownloadItem}">
            <Border Margin="0,4" Padding="12" CornerRadius="6"
                    Background="{DynamicResource SurfaceBrush}" BorderBrush="{DynamicResource OutlineBrush}" BorderThickness="1">
                <Grid>
                    <Grid.ColumnDefinitions>
                        <ColumnDefinition Width="64" />
                        <ColumnDefinition Width="*" />
                        <ColumnDefinition Width="Auto" />
                    </Grid.ColumnDefinitions>
                    <!-- Cover placeholder(64x64 圆形) -->
                    <Border Grid.Column="0" Width="64" Height="64" CornerRadius="32"
                            Background="{DynamicResource SurfaceVariantBrush}" VerticalAlignment="Center">
                        <TextBlock Text="{Binding Title[0]}" FontSize="28" FontWeight="Bold"
                                   HorizontalAlignment="Center" VerticalAlignment="Center" />
                    </Border>
                    <StackPanel Grid.Column="1" Margin="12,0" VerticalAlignment="Center">
                        <TextBlock Text="{Binding Title}" FontWeight="Bold" />
                        <TextBlock Text="{Binding VersionName}" Opacity="0.7" FontSize="11" />
                        <ProgressBar Value="{Binding ProgressPercent, Mode=OneWay}" Maximum="100" Height="6" Margin="0,4,0,0" />
                        <StackPanel Orientation="Horizontal" Margin="0,2,0,0">
                            <TextBlock Text="{Binding ProgressText}" FontSize="11" Margin="0,0,12,0" />
                            <TextBlock Text="{Binding SpeedDisplay}" FontSize="11" Margin="0,0,12,0" />
                            <TextBlock Text="ETA " FontSize="11" />
                            <TextBlock Text="{Binding EtaDisplay}" FontSize="11" />
                        </StackPanel>
                    </StackPanel>
                    <StackPanel Grid.Column="2" Orientation="Horizontal" VerticalAlignment="Center">
                        <Button Content="⏸" ToolTip="暂停"
                                Command="{Binding PauseCommand}"
                                Visibility="{Binding CanPause, Converter={StaticResource BoolToVisibility}}"
                                Style="{StaticResource MaterialButton}" />
                        <Button Content="▶" ToolTip="继续"
                                Command="{Binding ResumeCommand}"
                                Visibility="{Binding CanResume, Converter={StaticResource BoolToVisibility}}"
                                Style="{StaticResource MaterialButton}" />
                        <Button Content="✕" ToolTip="取消"
                                Command="{Binding CancelCommand}"
                                Visibility="{Binding CanCancel, Converter={StaticResource BoolToVisibility}}"
                                Style="{StaticResource MaterialButton}" />
                    </StackPanel>
                </Grid>
            </Border>
        </DataTemplate>
    </UserControl.Resources>

    <Grid Margin="16">
        <Grid.RowDefinitions>
            <RowDefinition Height="Auto" />
            <RowDefinition Height="*" />
        </Grid.RowDefinitions>

        <!-- 顶部 import zone -->
        <Border Grid.Row="0" Padding="12" Margin="0,0,0,16"
                Background="{DynamicResource SurfaceBrush}" BorderBrush="{DynamicResource OutlineBrush}" BorderThickness="1" CornerRadius="6">
            <StackPanel>
                <TextBlock Text="📥 粘贴 CivitAI / HuggingFace 模型 URL 或 Model JSON"
                           FontWeight="Bold" Margin="0,0,0,8" />
                <DockPanel>
                    <Button DockPanel.Dock="Right" Content="📋 从剪贴板粘贴"
                            Command="{Binding ImportFromClipboardCommand}"
                            Style="{StaticResource MaterialButton}" Margin="8,0,0,0" />
                    <Button DockPanel.Dock="Right" Content="导入"
                            Command="{Binding ImportFromTextCommand}"
                            Style="{StaticResource MaterialButton}" Margin="8,0,0,0" />
                    <TextBox Text="{Binding ImportText, UpdateSourceTrigger=PropertyChanged}" />
                </DockPanel>
                <Border Padding="8,4" Margin="0,8,0,0" CornerRadius="4"
                        Background="{DynamicResource ErrorContainerBrush}"
                        Visibility="{Binding HasError, Converter={StaticResource BoolToVisibility}}">
                    <TextBlock Text="{Binding ImportError}" Foreground="{DynamicResource OnErrorContainerBrush}" />
                </Border>
            </StackPanel>
        </Border>

        <!-- 主区域:已导入模型预览 + Tab 队列 -->
        <Grid Grid.Row="1">
            <Grid.RowDefinitions>
                <RowDefinition Height="Auto" />
                <RowDefinition Height="*" />
            </Grid.RowDefinitions>
            <!-- 已导入模型预览 -->
            <Border Grid.Row="0" Padding="12" Margin="0,0,0,8"
                    Background="{DynamicResource SurfaceVariantBrush}" BorderBrush="{DynamicResource OutlineBrush}" BorderThickness="1" CornerRadius="6"
                    Visibility="{Binding HasImportedModel, Converter={StaticResource BoolToVisibility}}">
                <StackPanel>
                    <DockPanel>
                        <TextBlock DockPanel.Dock="Right" Text="🔄 导入另一个"
                                   MouseLeftButtonUp="OnResetClicked" Cursor="Hand" Margin="8,0,0,0" />
                        <TextBlock Text="{Binding ImportedModel.Title}" FontWeight="Bold" FontSize="16" />
                    </DockPanel>
                    <ItemsControl ItemsSource="{Binding ImportedModel.Versions}" Margin="0,8,0,0">
                        <ItemsControl.ItemTemplate>
                            <DataTemplate DataType="{x:Type models:ModelVersionEntry}">
                                <Border Padding="8,4" Margin="0,2" CornerRadius="4"
                                        Background="{DynamicResource SurfaceBrush}">
                                    <DockPanel>
                                        <Button DockPanel.Dock="Right" Content="📥"
                                                Command="{Binding DataContext.EnqueueVersionCommand, RelativeSource={RelativeSource AncestorType=UserControl}}"
                                                CommandParameter="{Binding}"
                                                Style="{StaticResource MaterialButton}" />
                                        <StackPanel>
                                            <TextBlock Text="{Binding Name}" FontWeight="Bold" />
                                            <TextBlock Text="{Binding SizeDisplay}" FontSize="11" Opacity="0.7" />
                                        </StackPanel>
                                    </DockPanel>
                                </Border>
                            </DataTemplate>
                        </ItemsControl.ItemTemplate>
                    </ItemsControl>
                </StackPanel>
            </Border>

            <!-- Tab 队列 -->
            <TabControl Grid.Row="1">
                <TabItem Header="📥 当前下载 (0)" Style="{StaticResource DownloadsTabItemStyle}">
                    <Grid>
                        <TextBlock Text="无正在进行的下载" HorizontalAlignment="Center" VerticalAlignment="Center"
                                   Visibility="{Binding ActiveCount, Converter={StaticResource ZeroCountToVisibility}, ConverterParameter=invert}" />
                        <ItemsControl ItemsSource="{Binding Active}" ItemTemplate="{StaticResource ActiveItemTemplate}"
                                      Visibility="{Binding ActiveCount, Converter={StaticResource ZeroCountToVisibility}}" />
                    </Grid>
                </TabItem>
                <TabItem Header="✅ 已完成 (0)" Style="{StaticResource DownloadsTabItemStyle}">
                    <Grid>
                        <TextBlock Text="暂无已完成下载" HorizontalAlignment="Center" VerticalAlignment="Center" />
                        <ItemsControl ItemsSource="{Binding Completed}">
                            <ItemsControl.ItemTemplate>
                                <DataTemplate DataType="{x:Type models:DownloadItem}">
                                    <Border Padding="8" Margin="0,2">
                                        <DockPanel>
                                            <Button DockPanel.Dock="Right" Content="📂" ToolTip="打开所在文件夹"
                                                    Command="{Binding OpenFolderCommand}"
                                                    Visibility="{Binding CanOpenFolder, Converter={StaticResource BoolToVisibility}}"
                                                    Style="{StaticResource MaterialButton}" />
                                            <StackPanel>
                                                <TextBlock Text="{Binding Title}" FontWeight="Bold" />
                                                <TextBlock Text="{Binding SizeDisplay}" FontSize="11" Opacity="0.7" />
                                                <TextBlock Text="{Binding CompletedAtUtc, Converter={StaticResource IsoDateTimeConverter}}"
                                                           FontSize="11" Opacity="0.5" />
                                            </StackPanel>
                                        </DockPanel>
                                    </Border>
                                </DataTemplate>
                            </ItemsControl.ItemTemplate>
                        </ItemsControl>
                    </Grid>
                </TabItem>
                <TabItem Header="❌ 失败 (0)" Style="{StaticResource DownloadsTabItemStyle}">
                    <Grid>
                        <TextBlock Text="暂无失败下载" HorizontalAlignment="Center" VerticalAlignment="Center" />
                        <ItemsControl ItemsSource="{Binding Failed}">
                            <ItemsControl.ItemTemplate>
                                <DataTemplate DataType="{x:Type models:DownloadItem}">
                                    <Border Padding="8" Margin="0,2">
                                        <DockPanel>
                                            <Button DockPanel.Dock="Right" Content="🔄" ToolTip="重试"
                                                    Command="{Binding RetryCommand}"
                                                    Style="{StaticResource MaterialButton}" />
                                            <StackPanel>
                                                <TextBlock Text="{Binding Title}" FontWeight="Bold" />
                                                <TextBlock Text="{Binding ErrorMessage}" Foreground="{DynamicResource ErrorBrush}"
                                                           FontSize="11" TextWrapping="Wrap" MaxHeight="40" TextTrimming="CharacterEllipsis" />
                                            </StackPanel>
                                        </DockPanel>
                                    </Border>
                                </DataTemplate>
                            </ItemsControl.ItemTemplate>
                        </ItemsControl>
                    </Grid>
                </TabItem>
            </TabControl>
        </Grid>
    </Grid>
</UserControl>
```

(完整 ~200 行。TabItem Header 的 `(N)` 计数静态文本不动态绑定 — 复杂 MultiBinding + StringFormat 简化掉;UI 上计数可见但需要刷一次 — 后续 task 优化。)

- [ ] **Step 3: Update code-behind (OnResetClicked)**

Edit `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml.cs`. Add at end:

```csharp
        private void OnResetClicked(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (DataContext is DownloadsViewModel vm) vm.ResetImportCommand.Execute(null);
        }
```

- [ ] **Step 4: Build + verify**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
```

Expected:0 err

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml \
        src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml.cs
git commit -m "feat(downloads): T52 v2 task 11 — DownloadsView XAML 完全重写 (TabControl + 3 状态)"
```

---

## Task 12: Final verification — build + focused tests + dev app smoke

**Files:** (无新文件) — full-project verification

- [ ] **Step 1: Build 0 errors**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
```

Expected:0 err. nullable warnings 0 新增。

- [ ] **Step 2: Focused tests pass**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~DownloadsQueueService|FullyQualifiedName~DownloadsRepository|FullyQualifiedName~ModelUrlParser|FullyQualifiedName~GetByIdAsync|FullyQualifiedName~DownloadsViewModel|FullyQualifiedName~MaxConcurrentDownloads|FullyQualifiedName~SelectedMode" \
  --no-build
```

Expected:36 新 + T52 v1 既有 (~60) + T51 既有 (~88) = ~180 总,全 PASS

- [ ] **Step 3: T51 marketplace no regression**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~ModelMarketplaceViewModel|FullyQualifiedName~CopyModelJson|FullyQualifiedName~DownloadToModelsDialogViewModel" \
  --no-build
```

Expected:全 PASS(T51 task 5 + T52 v1 task 7/8 不破)

- [ ] **Step 4: Dev app smoke test**

```bash
powershell -File D:\ToolDevelop\ComfyUI\release\_launch_dev.ps1
```

肉眼验证完整 UX 流程(spec §6.3 12 步):
1. 启动后,侧栏「📥 模型下载」按钮可见 → 点击进入
2. 顶部 import zone:TextBox + 「📋 从剪贴板粘贴」+ 「导入」+ 错误 Border(隐藏)
3. 粘贴 `https://civitai.com/models/12345` → 点「导入」→ 等 1-2 秒 → 加载 model preview(网络 OK)或 ImportError 显示
4. 粘贴 JSON(从模型市场 📋 复制)→ 点「导入」→ model preview 立即显示
5. 点 version row 📥 → 弹 T51 Dialog(选 kind 子目录 + RadioButton [加入队列 / 立即下载],默认「加入队列」)
6. 保持默认「加入队列」 → 点「确定」 → Dialog 关 → 「📥 当前下载」Tab 显示 1 个新卡片 + 进度条动起来
7. 再粘贴 1 个不同 model → 同样流程 → 「📥 当前下载」Tab 第 2 个卡片
8. 第 3 个入队 → Tab Header 显示「(3)」 → 实际只有 2 个进度条动(并发 = 2;Settings 改 3 后重启验证)
9. 1 个完成后 → 自动移「✅ 已完成」Tab
10. 关 dev app → 重启 → 「✅ 已完成」Tab 仍显示之前完成的 item(从 `config/downloads.json` 还原)
11. 测试 Pause:正在下载的 item 点 ⏸ → 进度停 → status=Paused → 点 ▶ → Resume
12. 测试 Retry:故意粘贴 broken URL → 「❌ 失败」Tab 显示 + 错误详情 → 点 🔄 → 重新入队(需要先改 downloader 行为模拟 fail;正常情况无 fail,跳过)

- [ ] **Step 5: Git log chain verified (12 task commits + 1 spec commit)**

```bash
git log --oneline | head -15
```

Expected(自上而下):
```
<task 11 commit> feat(downloads): T52 v2 task 11 — DownloadsView XAML 完全重写
<task 10 commit> feat(downloads): T52 v2 task 10 — DownloadsViewModel 重写
<task 9 commit>  feat(main): T52 v2 task 9 — ShowDownloadToModelsDialogAndEnqueueAsync overload
<task 8 commit>  feat(dialog): T52 v2 task 8 — Dialog 加 [下载/加入队列] RadioButton
<task 7 commit>  feat(downloads): T52 v2 task 7 — DownloadsQueueService
<task 6 commit>  feat(downloads): T52 v2 task 6 — DownloadsRepository
<task 5 commit>  feat(sources): T52 v2 task 5 — HuggingFaceModelSource.GetByIdAsync
<task 4 commit>  feat(sources): T52 v2 task 4 — IModelSource.GetByIdAsync + CivitAi impl
<task 3 commit>  feat(downloads): T52 v2 task 3 — ModelUrlParser
<task 2 commit>  feat(downloads): T52 v2 task 2 — DownloadStatus enum + DownloadItem DTO
<task 1 commit>  feat(settings): T52 v2 task 1 — MaxConcurrentDownloads
<spec commit>   docs(spec): T52 v2 — 模型下载队列设计
<T52 v1 task 8> feat(marketplace): T52 task 8 — 卡片 📋 按钮 ...
...
<T52 v1 task 1> feat(downloads): T52 task 1 — DownloadsViewModel + 5 unit tests
<T52 v1 spec>   docs(spec): T52 — 模型下载独立入口 design spec
```

**不 push** per user 强约束 `feedback_no_publish_without_asking.md`。

---

## Self-Review

**1. Spec coverage:**

| Spec section | Task covering it |
|---|---|
| §3.1.1 DownloadsQueueService | Task 7 ✓ |
| §3.1.2 DownloadItem DTO + INPC | Task 2 ✓ |
| §3.1.3 DownloadsRepository (JSON 持久化) | Task 6 ✓ |
| §3.1.4 DownloadsView XAML (TabControl + Empty/Imported/Queue) | Task 11 ✓ |
| §3.1.5 DownloadsViewModel (URL/JSON 智能识别) | Task 10 ✓ |
| §3.1.6 ModelUrlParser | Task 3 ✓ |
| §3.1.7 IModelSource.GetByIdAsync + CivitAI + HF impl | Task 4 + 5 ✓ |
| §3.1.8 T51 Dialog 加 RadioButton | Task 8 ✓ |
| §3.1.8 MainViewModel 加 ShowDownloadToModelsDialogAndEnqueueAsync overload | Task 9 ✓ |
| §3.1.9 Settings.MaxConcurrentDownloads | Task 1 ✓ |
| §3.2 T51 immutability 边界 | Task 9 (保持 ShowDownloadToModelsDialogAsync) + Task 8 (默认 Enqueue,旧 path 仍走 StartDownloadCommand) ✓ |
| §3.3 Data Flow 完整路径 | Task 10 ✓ |
| §3.4 错误处理 (15 scenarios) | Task 3 (URL 解析) + Task 4-5 (GetByIdAsync network/404) + Task 6 (IOException retry) + Task 10 (import error) ✓ |
| §3.5 测试 (36 tests) | Task 1 (3) + Task 2 (5) + Task 3 (11 — Theory) + Task 4 (3) + Task 5 (3) + Task 6 (5) + Task 7 (12) + Task 8 (2) + Task 10 (5) = **49 tests**(多于 spec 估的 36) ✓ |
| §4 改动文件清单 (23 项) | 6 新源 + 5 新 test + 11 修改源 = 22 项;spec 多估 1 项(spec self 4.X) |
| §5 实施顺序 T1-T12 | ✓ 完全对齐 |
| §6 Verification | Task 12 ✓ |
| §7 跟其他 task 的关系 | T51 immutability + T52 v1 替换 + T45 split db ✓ |
| §8 Risk + 决策记录 (8 risks) | R1 (Dialog 改默认行为) Task 8 显式 ✓;R2 (interface 改) Task 4 同步 ✓;R3 (HttpClient reuse) Task 9 lambda ✓;R4 (JSON corruption) Task 6 atomic ✓;R5 (file lock) Task 6 retry ✓;R6 (progress frequency) Task 7 throttle ✓;R7 (speed/ETA) Task 2 simple formula ✓;R8 (TabItem 3D) Task 11 ✓ |
| §9 Non-Goals | 9 项明确不做(全 plan 不涉及) ✓ |

**2. Placeholder scan:** 0 "TBD" / 0 "TODO" / 0 "implement later" — 所有 step 含完整代码或具体命令 ✓

**3. Type consistency:**
- `DownloadItem.Status` setter INPC + 5 derived (`CanPause`/`CanResume`/`CanCancel`/`CanRetry`/`CanOpenFolder`)↔ Task 11 XAML `Visibility="{Binding CanXxx}"` ✓
- `DownloadItem.PauseCommand`/`ResumeCommand`/`CancelCommand`/`RetryCommand`/`OpenFolderCommand`(nullable)↔ Task 7 `WireCommands(item)` ✓
- `DownloadsQueueService.Enqueue(model, version, kind, targetPath)` ↔ Task 10 `EnqueueVersionAsync` 调用 ✓
- `MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync(model, version) → (kind, mode)` ↔ Task 10 `EnqueueVersionCommand` 调 `_showDialog(...)` ✓
- `IModelSource.GetByIdAsync(string identifier, CancellationToken ct)` ↔ Task 4 + 5 实现 + Task 3 `ModelUrlParser.Parse` 返 `(source, identifier)` ✓
- `Settings.MaxConcurrentDownloads` ↔ Task 1 Settings.cs + Task 9 `new DownloadsQueueService(... maxConcurrent: _settings.MaxConcurrentDownloads ...)` ✓
- `DownloadToModelsDialogViewModel.DownloadMode` enum ↔ Task 8 enum 定义 + Task 9 重用 ✓
- `DownloadsRepository.SaveAsync(items, ct)` ↔ Task 7 `SaveToDiskAsync` 调 + Task 9 wiring ✓

**4. 单 commit ship:** T1-T11 每个 task 独立 commit (用 `git add <exact paths>`),T12 verify 不 commit(只验不写)。Plan 总 11 task commits + 1 spec commit = 12 commits(spec 已在 T52 v1 完成后先 commit)。符合 `feedback_git_add_u_not_all.md` 约束。

**5. 不在范围:** 多 model enqueue 一次 / drag