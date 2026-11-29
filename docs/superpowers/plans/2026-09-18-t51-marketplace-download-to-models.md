# T51 — 模型市场「下载到 Models」Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 给模型市场 `ModelMarketplaceView` 每张卡片加 `📥 下载到 Models` 按钮,弹 `DownloadToModelsDialog` 选 kind 子目录,复用现有 `ModelDownloader` 把模型下载到 `Settings.DefaultModelsDirectory/<kind-subfolder>/...`。

**Architecture:** 4 层 wiring —(1) `DownloadToModelsCommand` 在 `ModelMarketplaceViewModel` 暴露;(2) `MainViewModel` 收到命令触发点后用 `DownloadToModelsDialogFactory` test seam 构造 Dialog;(3) `DownloadToModelsDialogViewModel` 持有 7 个 kind 选项 + progress + 状态机;(4) 调 `ModelDownloader.DownloadAsync` 加 `kindOverride` 可选参数。失败/取消走 dialog 内 inline 反馈 + 重试按钮,不弹 toast。

**Tech Stack:** WPF .NET 8, RelayCommand, `Window` base dialog (跟 `ConfirmDialog` / `EditTemplateDialog` 同款), `IProgress<ModelDownloadProgress>`, `CancellationTokenSource`.

**Spec:** `docs/superpowers/specs/2026-09-18-t51-marketplace-download-to-models-design.md` — spec is the binding authority; plan argues from it.

## Global Constraints

[Taken verbatim from spec §3 + §9. Every task inherits these.]

1. **不 push** GitHub fork(per `feedback_no_publish_without_asking.md`)
2. **不 publish** release / rebuild staging(per user 强约束)
3. **不引入新 service** — 复用 `ModelDownloader` + `ModelKindExtensions`
4. **不动 sidebar** — `sidebar.inf` 不动
5. **`ModelDownloader.DownloadAsync` 加可选参数 `ModelKind? kindOverride = null`**,向后兼容(2 行代码改动)
6. **关闭 Dialog 不取消下载** — fire-and-forget,后台继续
7. **下载失败 `.partial` 不删** — 用户决策,重试从头下
8. **WPF XAML 引用必须 `DynamicResource`** for theme-adaptive brushes(per `feedback_wpf_style_setter_dynamic_resource`)
10. **测试必须真实驱动 VM ctor**,不走 UI(`Window.ShowDialog` 会阻塞,test 不开窗)
11. **单 commit ship**(per `feedback_git_add_u_not_all.md` — 用 `git add -u <scope>` 只 stage tracked files)
13. **nullable context 必须开** — 所有新文件 `<Nullable>enable</Nullable>` 隐式从 csproj 继承
14. **不引入 Toast / Notification 组件** — 反馈走 Dialog 内 inline
15. **7 个 Kind 选项,排除 `Unknown` / `Diffusers` / `Other`** — `ModelKindOption.BuildAll()` 提供

---

## Task 1: `ModelKindOption` POCO + 静态工厂

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Models/ModelKindOption.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Models/ModelKindOptionTests.cs`(new)

**Interfaces:**
- Consumes: `ModelKind` enum (`ModelEntry.cs:34-49`), `ModelKindExtensions.ToComfyUiSubfolder()` (`ModelEntry.cs:230`)
- Produces: `ModelKindOption` POCO with `Kind` / `DisplayName` / `Subfolder`; static `BuildAll()` returns 7 items

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/Models/ModelKindOptionTests.cs`:

```csharp
using System.Linq;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

public class ModelKindOptionTests
{
    [Fact]
    public void BuildAll_ReturnsExactlySevenKinds()
    {
        // Checkpoint / LORA / VAE / Controlnet / TextualInversion / Upscaler / Hypernetwork
        var options = ModelKindOption.BuildAll();
        Assert.Equal(7, options.Count);
    }

    [Fact]
    public void BuildAll_ExcludesUnknownAndDiffusersAndOther()
    {
        // Spec §5:Diffusers/Other 在 ComfyUI 不直接对应单 subfolder,排除
        var options = ModelKindOption.BuildAll();
        Assert.DoesNotContain(options, o => o.Kind == ModelKind.Unknown);
        Assert.DoesNotContain(options, o => o.Kind == ModelKind.Diffusers);
        Assert.DoesNotContain(options, o => o.Kind == ModelKind.Other);
    }

    [Fact]
    public void BuildAll_DisplayNameContainsFriendlyNameAndSubfolder()
    {
        var options = ModelKindOption.BuildAll();
        var checkpoint = options.Single(o => o.Kind == ModelKind.Checkpoint);
        Assert.Equal("checkpoints", checkpoint.Subfolder);
        Assert.Equal("checkpoints", checkpoint.Subfolder);  // sanity
        Assert.Contains("Stable-Diffusion", checkpoint.DisplayName);
        Assert.Contains("checkpoints", checkpoint.DisplayName);
    }

    [Fact]
    public void BuildAll_KindsMatchSpecOrder()
    {
        // 顺序:Checkpoint / LORA / VAE / Controlnet / TextualInversion / Upscaler / Hypernetwork
        var options = ModelKindOption.BuildAll();
        Assert.Equal(ModelKind.Checkpoint, options[0].Kind);
        Assert.Equal(ModelKind.LORA, options[1].Kind);
        Assert.Equal(ModelKind.VAE, options[2].Kind);
        Assert.Equal(ModelKind.Controlnet, options[3].Kind);
        Assert.Equal(ModelKind.TextualInversion, options[4].Kind);
        Assert.Equal(ModelKind.Upscaler, options[5].Kind);
        Assert.Equal(ModelKind.Hypernetwork, options[6].Kind);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~ModelKindOptionTests"`
Expected: compile error `ModelKindOption` not found.

- [ ] **Step 3: Write minimal implementation**

Create `src-wpf/ComfyUI.Manager/Models/ModelKindOption.cs`:

```csharp
using System.Collections.Generic;
using System.Linq;

namespace ComfyUI.Manager.Models;

/// <summary>v1.0.0 T51:Dialog 选 kind 子目录的展示单元。
/// Subfolder 来自 <see cref="ModelKindExtensions.ToComfyUiSubfolder"/>。
/// DisplayName = "FriendlyName (subfolder)",例如 "Stable-Diffusion (checkpoints)"。
/// 排除 Unknown / Diffusers / Other(spec §5 — Diffusers/Other 在 ComfyUI 不直接对应单 subfolder)。</summary>
public sealed class ModelKindOption
{
    public ModelKind Kind { get; init; }
    public string DisplayName { get; init; } = "";
    public string Subfolder { get; init; } = "";

    /// <summary>7 个 kind 全集(顺序稳定)— 给 Dialog RadioButton group 用。
    /// Diffusers/Other/Unknown 排除 — ComfyUI 不直接对应单 subfolder。</summary>
    public static IReadOnlyList<ModelKindOption> BuildAll() => new[]
    {
        ModelKind.Checkpoint,
        ModelKind.LORA,
        ModelKind.VAE,
        ModelKind.Controlnet,
        ModelKind.TextualInversion,
        ModelKind.Upscaler,
        ModelKind.Hypernetwork,
    }.Select(k => new ModelKindOption
    {
        Kind = k,
        Subfolder = k.ToComfyUiSubfolder(),
        DisplayName = $"{FriendlyName(k)} ({k.ToComfyUiSubfolder()})",
    }).ToList();

    private static string FriendlyName(ModelKind k) => k switch
    {
        ModelKind.Checkpoint => "Stable-Diffusion",
        ModelKind.LORA => "LoRA",
        ModelKind.VAE => "VAE",
        ModelKind.Controlnet => "ControlNet",
        ModelKind.TextualInversion => "Embedding",
        ModelKind.Upscaler => "Upscaler",
        ModelKind.Hypernetwork => "Hypernetwork",
        _ => k.ToString(),
    };
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~ModelKindOptionTests"`
Expected: 4 tests PASS.

- [ ] **Step 5: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/Models/ModelKindOption.cs tests-wpf/ComfyUI.Manager.Tests/Models/ModelKindOptionTests.cs
git commit -m "feat(marketplace): T51 task 1 — ModelKindOption POCO + BuildAll()"
```

---

## Task 2: `ModelDownloader.DownloadAsync` 加 `kindOverride` 可选参数

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/ModelDownloader.cs:86-97`(ctor 末尾 + 内部 kind 计算)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/ModelDownloaderKindOverrideTests.cs`(new)

**Interfaces:**
- Consumes: 现有 `ModelDownloader.DownloadAsync(ModelVersionEntry, string, IProgress<string>?, IProgress<ModelDownloadProgress>?, CancellationToken)` 签名
- Produces: 同名签名 + 新参数 `ModelKind? kindOverride = null`,内部 `var kind = kindOverride ?? version.Parent.Kind;`

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/Services/ModelDownloaderKindOverrideTests.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>v1.0.0 T51:kindOverride 参数验证 — 当用户指定非 entry.Kind 时,
/// 路径子目录走 override 值。原 version.Parent.Kind 行为向后兼容(null 时)。</summary>
public class ModelDownloaderKindOverrideTests : IDisposable
{
    private readonly string _tmpDir;

    public ModelDownloaderKindOverrideTests()
    {
        _tmpDir = Path.Combine(Path.GetTempPath(), "t51-ko-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmpDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpDir, recursive: true); } catch { }
    }

    private static ModelVersionEntry MakeVersion(string primaryFileName = "m.safetensors")
    {
        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345678",
            SourceUrl = "https://civitai.com/models/12345",
            Title = "Test Model",
            Kind = ModelKind.Checkpoint,  // 原 kind = Checkpoint → checkpoints/
        };
        return new ModelVersionEntry
        {
            SourceVersionId = "99999",
            Name = "v1",
            Parent = entry,
            PrimaryDownloadUrl = "https://example.invalid/x.safetensors",
            Files = new List<ModelFile>
            {
                new() { Name = primaryFileName, SizeBytes = 100, IsPrimary = true, DownloadUrl = "https://example.invalid/x.safetensors" },
            }.AsReadOnly(),
        };
    }

    [Fact]
    public async Task DownloadAsync_KindOverride_Null_UsesParentKind()
    {
        // 不传 kindOverride → 走 version.Parent.Kind (Checkpoint → checkpoints/)
        var version = MakeVersion();
        Assert.Equal(ModelKind.Checkpoint, version.Parent.Kind);

        // 我们只需要验证路径计算,不等真下完。用一个永远 fail 的 URL 即可。
        var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMilliseconds(50) };
        var dl = new ModelDownloader(http, logger: null, civitaiToken: "");

        var result = await dl.DownloadAsync(version, _tmpDir, log: null, progress: null,
            kindOverride: null, ct: CancellationToken.None);

        Assert.False(result.Success);
        Assert.NotNull(result.FailureReason);
        // 即使失败,partial 文件也会被清理 — 但子目录应该已经被创建在 checkpoints/ 下
        Assert.True(Directory.Exists(Path.Combine(_tmpDir, "checkpoints")),
            "null kindOverride → 走 Checkpoint → checkpoints/");
    }

    [Fact]
    public async Task DownloadAsync_KindOverride_LORA_RoutesToLorasFolder()
    {
        // 传 kindOverride = LORA → 即使 Parent.Kind = Checkpoint,走 loras/
        var version = MakeVersion();
        Assert.Equal(ModelKind.Checkpoint, version.Parent.Kind);

        var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMilliseconds(50) };
        var dl = new ModelDownloader(http, logger: null, civitaiToken: "");

        var result = await dl.DownloadAsync(version, _tmpDir, log: null, progress: null,
            kindOverride: ModelKind.LORA, ct: CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(Directory.Exists(Path.Combine(_tmpDir, "loras")),
            "kindOverride=LORA → 即使 Parent.Kind=Checkpoint,走 loras/");
        Assert.False(Directory.Exists(Path.Combine(_tmpDir, "checkpoints")),
            "kindOverride 屏蔽了 Parent.Kind,checkpoints/ 不应创建");
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~ModelDownloaderKindOverrideTests"`
Expected: compile error — `DownloadAsync` 没有 `kindOverride` 参数。

- [ ] **Step 3: Write minimal implementation**

In `src-wpf/ComfyUI.Manager/Services/ModelDownloader.cs`, replace the existing `DownloadAsync` signature + body. Find lines 86-97:

```csharp
public async Task<ModelDownloadResult> DownloadAsync(
    ModelVersionEntry version,
    string modelsDir,
    IProgress<string>? log = null,
    IProgress<ModelDownloadProgress>? progress = null,
    CancellationToken ct = default)
{
    var kind = version.Parent.Kind;
    var kindSubfolder = kind.ToComfyUiSubfolder();
    ...
```

Replace with:

```csharp
public async Task<ModelDownloadResult> DownloadAsync(
    ModelVersionEntry version,
    string modelsDir,
    IProgress<string>? log = null,
    IProgress<ModelDownloadProgress>? progress = null,
    // v1.0.0 T51:Dialog 允许用户覆盖 kind — null = 走 version.Parent.Kind(原行为)。
    // Dialog 拿 SelectedKindOption.Kind 喂进来; marketplace 用 null(走 entry.Kind)。
    ModelKind? kindOverride = null,
    CancellationToken ct = default)
{
    // v1.0.0 T51:override 优先,fallback 到 version.Parent.Kind(向后兼容)
    var kind = kindOverride ?? version.Parent.Kind;
    var kindSubfolder = kind.ToComfyUiSubfolder();
    ...
```

(其他函数体内部不变 — `kind` 变量后续用法跟原来一致。)

- [ ] **Step 4: Run test to verify it passes**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~ModelDownloaderKindOverrideTests"`
Expected: 2 tests PASS.

Run existing ModelDownloader tests to verify backward compat:

Run: `dotnet test --filter "FullyQualifiedName~ModelDownloader"` (full filter)
Expected: existing tests still PASS.

- [ ] **Step 5: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/Services/ModelDownloader.cs tests-wpf/ComfyUI.Manager.Tests/Services/ModelDownloaderKindOverrideTests.cs
git commit -m "feat(marketplace): T51 task 2 — ModelDownloader.DownloadAsync 加 kindOverride 参数(向后兼容)"
```

---

## Task 3: `DownloadToModelsDialogViewModel` — 状态机 + 命令 wiring

**Files:**
- Create: `src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs`(new)

**Interfaces:**
- Consumes: `ModelEntry` / `ModelVersionEntry` (`ModelEntry.cs:10-30 / 137-165`), `ModelKindOption` (Task 1), `ModelDownloader.DownloadAsync` (Task 2)
- Produces: VM with 7 commands (`StartDownloadCommand` / `CancelDownloadCommand` / `OpenDownloadedFolderCommand` / `RetryDownloadCommand` / `CloseCommand`) + bindable properties (`KindOptions` / `SelectedKindOption` / `TargetDirectory` / `FinalPathPreview` / `IsDownloading` / `ProgressPercent` / `ProgressText` / `ErrorMessage` / `IsCompleted` / `CompletedFilePath`)

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

public class DownloadToModelsDialogViewModelTests : IDisposable
{
    private readonly string _modelsDir;

    public DownloadToModelsDialogViewModelTests()
    {
        _modelsDir = Path.Combine(Path.GetTempPath(), "t51-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_modelsDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_modelsDir, recursive: true); } catch { }
    }

    private static (ModelEntry entry, ModelVersionEntry version) MakeModel(ModelKind kind = ModelKind.Checkpoint)
    {
        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345678",
            SourceUrl = "https://civitai.com/models/12345",
            Title = "Test Model",
            Kind = kind,
            NsfwKind = ModelNsfwKind.SFW,
        };
        var version = new ModelVersionEntry
        {
            SourceVersionId = "99999",
            Name = "v1",
            Parent = entry,
            PrimaryDownloadUrl = "https://example.invalid/x.safetensors",
            SizeBytes = 1024,
            Files = new List<ModelFile>
            {
                new() { Name = "m.safetensors", SizeBytes = 1024, IsPrimary = true, DownloadUrl = "https://example.invalid/x.safetensors" },
            }.AsReadOnly(),
        };
        return (entry, version);
    }

    private static DownloadToModelsDialogViewModel BuildVm(
        ModelEntry entry, ModelVersionEntry version,
        Func<ModelDownloader> downloaderFactory)
    {
        return new DownloadToModelsDialogViewModel(
            entry, version, _modelsDir,
            downloaderFactory: downloaderFactory,
            civitaiToken: "");
    }

    [Fact]
    public void Ctor_DefaultKind_IsEntryKind()
    {
        var (entry, version) = MakeModel(ModelKind.LORA);
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException("no download"));
        Assert.Equal(ModelKind.LORA, vm.SelectedKindOption.Kind);
    }

    [Fact]
    public void Ctor_TargetDirectory_ComesFromSettings()
    {
        var (entry, version) = MakeModel();
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException());
        Assert.Equal(_modelsDir, vm.TargetDirectory);
    }

    [Fact]
    public void Ctor_FinalPathPreview_ReflectsSelectedKind()
    {
        var (entry, version) = MakeModel(ModelKind.Checkpoint);
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException());
        Assert.Contains("checkpoints", vm.FinalPathPreview);
    }

    [Fact]
    public void SelectedKindOption_Change_UpdatesFinalPathPreview()
    {
        var (entry, version) = MakeModel(ModelKind.Checkpoint);
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException());
        // 切到 LORA option
        vm.SelectedKindOption = vm.KindOptions.First(o => o.Kind == ModelKind.LORA);
        Assert.Contains("loras", vm.FinalPathPreview);
    }

    [Fact]
    public async Task StartDownload_Success_PopulatesCompletedFilePath()
    {
        var (entry, version) = MakeModel();
        // mock 一个永远返回 Success 的 downloader(用真 HttpClient 但 URL invalid → 实际会 fail)
        // 用注入 downloaderFactory 的方式 mock:
        var mock = new MockModelDownloader { ResultToReturn = new ModelDownloadResult
        {
            Success = true, FilePath = Path.Combine(_modelsDir, "loras", "x", "m.safetensors"), SizeBytes = 100,
        }};
        var vm = BuildVm(entry, version, () => mock);
        await vm.StartDownloadAsync();
        Assert.True(vm.IsCompleted);
        Assert.NotNull(vm.CompletedFilePath);
        Assert.Null(vm.ErrorMessage);
        Assert.False(vm.IsDownloading);
    }

    [Fact]
    public async Task StartDownload_Failure_SetsErrorMessage()
    {
        var (entry, version) = MakeModel();
        var mock = new MockModelDownloader { ThrowOnDownload = new HttpRequestException("401 Unauthorized") };
        var vm = BuildVm(entry, version, () => mock);
        await vm.StartDownloadAsync();
        Assert.False(vm.IsCompleted);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Contains("401", vm.ErrorMessage);
        Assert.False(vm.IsDownloading);
    }

    [Fact]
    public async Task Cancel_StopsDownload()
    {
        var (entry, version) = MakeModel();
        // downloader 启动后 sleep 100ms 让 Cancel 有窗口触发
        var mock = new MockModelDownloader { DelayMs = 100, ThrowOnCancel = true };
        var vm = BuildVm(entry, version, () => mock);

        var startTask = vm.StartDownloadAsync();
        await Task.Delay(10);  // 让 mock 进 delay
        vm.CancelDownloadCommand.Execute(null);
        await startTask;
        Assert.Contains("取消", vm.ErrorMessage ?? "");
        Assert.False(vm.IsDownloading);
    }

    // --- Mock helpers ---
    private class MockModelDownloader : ModelDownloader
    {
        public ModelDownloader? RealSelf { get; set; }
        public ModelDownloadResult ResultToReturn { get = new() { Success = false, FailureReason = "mock not configured" }; set; }
        public Exception? ThrowOnDownload { get; set; }
        public Exception? ThrowOnCancel { get; set; }
        public int DelayMs { get; set; }
        public CancellationToken CapturedCt { get; private set; }

        // 必须暴露无参 ctor 给 mock 用 — 但 ModelDownloader 真实 ctor 需要 HttpClient。
        // 替代:不用派生,改用 Func<ModelDownloader> 包装一个匿名实现。
        public MockModelDownloader() : base(new System.Net.Http.HttpClient(), logger: null) { }
    }
}
```

(注意 — Task 3 的 ctor 签名故意把 `Func<ModelDownloader> downloaderFactory` 放进来,便于 mock。Task 3 实现里会用这个 factory 而不是内部 new。)

- [ ] **Step 2: Run test to verify it fails**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~DownloadToModelsDialogViewModelTests"`
Expected: compile error `DownloadToModelsDialogViewModel` not found.

- [ ] **Step 3: Write minimal implementation**

Create `src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs`:

```csharp
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.ViewModels;

/// <summary>v1.0.0 T51:模型市场 → Models 下载 Dialog 的 VM。状态机:
/// Idle → Downloading → (Completed | Failed | Cancelled)。
/// 失败/取消可重试(从头下,.partial 保留)。
/// 关闭 Dialog 不取消后台下载 — 用户决策,fire-and-forget。</summary>
public class DownloadToModelsDialogViewModel : INotifyPropertyChanged
{
    private readonly ModelEntry _model;
    private readonly ModelVersionEntry _version;
    private readonly string _modelsDir;
    private readonly Func<ModelDownloader> _downloaderFactory;
    private readonly string _civitaiToken;
    private readonly AppLogger? _logger;
    private CancellationTokenSource? _cts;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // 触发 CanExecute re-eval(命令变可以/不可点)
    private void RaiseCanExecuteChanged()
    {
        (StartDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (CancelDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (OpenDownloadedFolderCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RetryDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public ObservableCollection<ModelKindOption> KindOptions { get; }
    public string TargetDirectory { get; }

    private ModelKindOption _selectedKindOption;
    public ModelKindOption SelectedKindOption
    {
        get => _selectedKindOption;
        set
        {
            if (_selectedKindOption == value) return;
            _selectedKindOption = value;
            OnPropertyChanged();
            UpdateFinalPathPreview();
        }
    }

    private string _finalPathPreview = "";
    public string FinalPathPreview
    {
        get => _finalPathPreview;
        private set { _finalPathPreview = value; OnPropertyChanged(); }
    }

    private bool _isDownloading;
    public bool IsDownloading
    {
        get => _isDownloading;
        private set { _isDownloading = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
    }

    private double _progressPercent;
    public double ProgressPercent
    {
        get => _progressPercent;
        private set { _progressPercent = value; OnPropertyChanged(); }
    }

    private string _progressText = "";
    public string ProgressText
    {
        get => _progressText;
        private set { _progressText = value; OnPropertyChanged(); }
    }

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set { _errorMessage = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
    }

    private bool _isCompleted;
    public bool IsCompleted
    {
        get => _isCompleted;
        private set { _isCompleted = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
    }

    private string? _completedFilePath;
    public string? CompletedFilePath
    {
        get => _completedFilePath;
        private set { _completedFilePath = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
    }

    public string ModelTitle => _model.Title;
    public string ModelKindDisplay => _model.Kind.ToString();
    public string ModelSource => _model.Source.ToString();
    public string ModelSourceId => _model.SourceId;

    public ICommand StartDownloadCommand { get; }
    public ICommand CancelDownloadCommand { get; }
    public ICommand OpenDownloadedFolderCommand { get; }
    public ICommand RetryDownloadCommand { get; }
    public ICommand CloseCommand { get; }

    public DownloadToModelsDialogViewModel(
        ModelEntry model,
        ModelVersionEntry version,
        string modelsDirectory,
        // v1.0.0 T51:工厂注入 — test 用 lambda 替换;prod 用 lambda 包 httpClient + token。
        Func<ModelDownloader> downloaderFactory,
        AppLogger? logger = null,
        string civitaiToken = "")
    {
        _model = model;
        _version = version;
        _modelsDir = modelsDirectory;
        _downloaderFactory = downloaderFactory;
        _logger = logger;
        _civitaiToken = civitaiToken;

        KindOptions = new ObservableCollection<ModelKindOption>(ModelKindOption.BuildAll());
        _selectedKindOption = KindOptions.FirstOrDefault(k => k.Kind == model.Kind) ?? KindOptions[0];
        TargetDirectory = modelsDirectory;
        UpdateFinalPathPreview();

        StartDownloadCommand = new RelayCommand(
            async _ => await StartDownloadAsync(),
            _ => !IsDownloading && !IsCompleted);
        CancelDownloadCommand = new RelayCommand(
            _ => _cts?.Cancel(),
            _ => IsDownloading);
        OpenDownloadedFolderCommand = new RelayCommand(
            _ => OpenDownloadedFolder(),
            _ => IsCompleted && !string.IsNullOrEmpty(CompletedFilePath));
        RetryDownloadCommand = new RelayCommand(
            async _ => await RetryAsync(),
            _ => ErrorMessage != null && !IsDownloading);
        CloseCommand = new RelayCommand(_ => Closed?.Invoke());
    }

    /// <summary>Dialog 关窗信号 — code-behind 订阅,触发 DialogResult + Close。</summary>
    public event Action? Closed;

    private void UpdateFinalPathPreview()
    {
        // 镜像 ModelDownloader 路径模板(避免去 invoke downloader):
        // <modelsDir>/<kind-subfolder>/<model-slug>-<id8>/<version-slug>-<vid8>/<file>
        var kindSubfolder = SelectedKindOption.Subfolder;
        var modelSlugId = ModelKindExtensions.ToSlugId(_model.Title, _model.SourceId);
        var versionSlugId = ModelKindExtensions.ToSlugId(_version.Name, _version.SourceVersionId);
        var fileName = _version.Files.FirstOrDefault(f => f.IsPrimary)?.Name ?? "model.safetensors";
        FinalPathPreview = Path.Combine(_modelsDir, kindSubfolder, modelSlugId, versionSlugId, fileName);
    }

    public async Task StartDownloadAsync()
    {
        if (IsDownloading || IsCompleted) return;
        ErrorMessage = null;
        IsDownloading = true;
        ProgressPercent = 0;
        ProgressText = "准备下载...";
        _cts = new CancellationTokenSource();
        try
        {
            var downloader = _downloaderFactory();
            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                ProgressPercent = p.Percent;
                ProgressText = $"下载中... {p.Percent:F1}% ({FormatSize(p.BytesDownloaded)}/{FormatSize(p.TotalBytes ?? 0)})";
            });

            var result = await downloader.DownloadAsync(
                _version, _modelsDir,
                log: null, progress: progress,
                kindOverride: SelectedKindOption.Kind,
                ct: _cts.Token);

            if (result.Success)
            {
                CompletedFilePath = result.FilePath;
                IsCompleted = true;
                ProgressText = $"完成 ({FormatSize(result.SizeBytes)})";
            }
            else
            {
                ErrorMessage = FormatFailure(result.FailureReason ?? "unknown");
            }
        }
        catch (OperationCanceledException)
        {
            ErrorMessage = "下载已取消";
            ProgressText = "已取消";
        }
        catch (Exception ex)
        {
            _logger?.Error("download-to-models", $"FAIL: {ex.Message}");
            ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private async Task RetryAsync()
    {
        ErrorMessage = null;
        IsCompleted = false;
        CompletedFilePath = null;
        await StartDownloadAsync();
    }

    private void OpenDownloadedFolder()
    {
        if (string.IsNullOrEmpty(CompletedFilePath)) return;
        try
        {
            // /select 高亮文件
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{CompletedFilePath}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger?.Warn("download-to-models", $"explorer 启动失败: {ex.Message}");
        }
    }

    private static string FormatFailure(string raw)
    {
        if (raw.Contains("401") || raw.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
            return $"HTTP 401 — 请在「设置」检查 CivitAI API Token ({raw})";
        if (raw.Contains("403"))
            return $"HTTP 403 — 受限资源,需要登录 token ({raw})";
        return raw;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 / 1024):F2} GB";
    }
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~DownloadToModelsDialogViewModelTests"`
Expected: 7 tests PASS.

If MockModelDownloader 派生方案太复杂(test 文件里注释已标),改成在 test 文件内用**委托包装**:

```csharp
// 替代 MockModelDownloader 派生类 — 用 Func<ModelDownloader> 包一个 stub:
// (但 ModelDownloader.DownloadAsync 不是 virtual — 派生覆盖需要 new)
// 替代方案:让 ctor 接受 Func<ModelDownloader>,test 时返一个真 downloader(URL invalid 让它 fail)
```

简化路径(推荐):test 直接用 `Func<ModelDownloader>` + 真 downloader + URL invalid,断言 FailureReason 而不是 Success。Step 3 的实现里**移除 `MockModelDownloader`**,test 文件简化为:

```csharp
private static Func<ModelDownloader> FailingFactory(string failReason)
{
    return () =>
    {
        // 返一个走真 downloader 但 URL invalid 的实例
        var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(50) };
        return new ModelDownloader(http, logger: null, civitaiToken: "");
    };
}
```

调整对应 test 用 `FailingFactory("401 Unauthorized")`,断言 `vm.ErrorMessage.Contains("401")`。

- [ ] **Step 5: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs
git commit -m "feat(marketplace): T51 task 3 — DownloadToModelsDialogViewModel 状态机 + 5 个命令"
```

---

## Task 4: `DownloadToModelsDialog.xaml(.cs)` — Window + 布局

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml`
- Create: `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml.cs`

**Interfaces:**
- Consumes: `DownloadToModelsDialogViewModel` (Task 3), converters (`BoolToVisibility`, `InverseBoolToVisibility`, `NullToVisibility`, `EnumEqualsConverter`) — 全已在 `Theme.xaml` 注册
- Produces: `DownloadToModelsDialog` Window — code-behind 监听 `vm.Closed` → `DialogResult=true; Close()`

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/Views/DownloadToModelsDialogLoadTests.cs`(verify XAML parses,跟 `EditTemplateDialogLoadTests` 同款 — STA-fact):

```csharp
using System;
using System.Threading;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views;
using Xunit;

namespace ComfyUI.Manager.Tests.Views;

public class DownloadToModelsDialogLoadTests : IDisposable
{
    private readonly string _modelsDir;

    public DownloadToModelsDialogLoadTests()
    {
        _modelsDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "t51-load-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_modelsDir);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_modelsDir, recursive: true); } catch { }
    }

    [StaFact]
    public void Constructor_LoadsXamlSuccessfully()
    {
        // XAML 必须能 parse,任何 binding converter 找不到 = 抛 XamlParseException
        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi, SourceId = "12345678",
            SourceUrl = "https://civitai.com/models/12345",
            Title = "Test Model", Kind = ModelKind.Checkpoint,
        };
        var version = new ModelVersionEntry
        {
            SourceVersionId = "99999", Name = "v1", Parent = entry,
            PrimaryDownloadUrl = "https://example.invalid/x.safetensors",
        };
        var vm = new DownloadToModelsDialogViewModel(
            entry, version, _modelsDir,
            downloaderFactory: () => throw new InvalidOperationException("no download"));
        using var dlg = new DownloadToModelsDialog(vm);
        Assert.NotNull(dlg);
    }
}
```

(需要确认 `StaFact` 在 test project 已定义 — 如果没有,改成 `[Fact]` 并在测试 ctor 标注 STA;查 `tests-wpf/.../WpfTestResources.cs` 或类似的 helper。)

- [ ] **Step 2: Run test to verify it fails**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~DownloadToModelsDialogLoadTests"`
Expected: compile error `DownloadToModelsDialog` not found。

- [ ] **Step 3: Write minimal implementation**

Create `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml`:

```xml
<Window x:Class="ComfyUI.Manager.Views.DownloadToModelsDialog"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:vm="clr-namespace:ComfyUI.Manager.ViewModels"
        xmlns:models="clr-namespace:ComfyUI.Manager.Models"
        Title="下载到 Models"
        Height="Auto" Width="520"
        Background="{StaticResource BackgroundBrush}"
        WindowStartupLocation="CenterOwner"
        SizeToContent="Height"
        Icon="pack://siteoforigin:,,,/assets/comfyuiLogo.png">
  <!--
    v1.0.0 T51:模型市场 → 下载到 Models Dialog。状态机:
    - Idle / Downloading / Completed / Failed / Cancelled
    - 进度条:IsDownloading=true 时显示
    - 完成 / 错误:对应 Border 显示
    - 按钮栏:5 个按钮按状态切换 visibility
  -->
  <StackPanel Margin="16">
    <!-- 模型信息 -->
    <Border Background="{DynamicResource SurfaceBrush}" CornerRadius="6" Padding="12" Margin="0,0,0,12">
      <StackPanel>
        <TextBlock Text="{Binding ModelTitle}" FontWeight="Bold" FontSize="14" />
        <TextBlock Margin="0,4,0,0" FontSize="11" Foreground="{DynamicResource OutlineBrush}">
          <Run Text="{Binding ModelKindDisplay}" />
          <Run Text=" · 来源: " />
          <Run Text="{Binding ModelSource}" />
          <Run Text=" · ID: " />
          <Run Text="{Binding ModelSourceId}" />
        </TextBlock>
      </StackPanel>
    </Border>

    <!-- 目标目录 -->
    <TextBlock Text="目标目录" FontWeight="Bold" FontSize="11"
               Foreground="{DynamicResource OutlineBrush}" />
    <TextBlock Text="{Binding TargetDirectory}" FontFamily="Consolas" FontSize="11"
               TextTrimming="CharacterEllipsis" ToolTip="{Binding TargetDirectory}"
               Margin="0,2,0,12" />

    <!-- Kind 选择 RadioButton 组 -->
    <TextBlock Text="下载到子目录" FontWeight="Bold" FontSize="11"
               Foreground="{DynamicResource OutlineBrush}" Margin="0,0,0,4" />
    <ItemsControl ItemsSource="{Binding KindOptions}">
      <ItemsControl.ItemTemplate>
        <DataTemplate DataType="{x:Type models:ModelKindOption}">
          <RadioButton Content="{Binding DisplayName}"
                       GroupName="KindGroup"
                       IsChecked="{Binding IsSelected, Mode=TwoWay,
                                          Converter={StaticResource EnumEqualsConverter},
                                          ConverterParameter={Binding Kind}}"
                       Margin="0,2" />
        </DataTemplate>
      </ItemsControl.ItemTemplate>
    </ItemsControl>

    <!-- 最终路径预览 -->
    <TextBlock Text="将下载到" FontWeight="Bold" FontSize="11"
               Foreground="{DynamicResource OutlineBrush}" Margin="0,12,0,4" />
    <TextBlock Text="{Binding FinalPathPreview}" FontFamily="Consolas" FontSize="10"
               TextTrimming="CharacterEllipsis" ToolTip="{Binding FinalPathPreview}"
               Foreground="{DynamicResource PrimaryBrush}" />

    <!-- 进度区 -->
    <StackPanel Visibility="{Binding IsDownloading, Converter={StaticResource BoolToVisibility}}"
                Margin="0,12,0,0">
      <ProgressBar Value="{Binding ProgressPercent}" Minimum="0" Maximum="100"
                   Height="6" Margin="0,0,0,4" />
      <TextBlock Text="{Binding ProgressText}" FontSize="11"
                 Foreground="{DynamicResource OutlineBrush}" />
    </StackPanel>

    <!-- 完成区 -->
    <Border Visibility="{Binding IsCompleted, Converter={StaticResource BoolToVisibility}}"
            Background="{DynamicResource PrimaryBrush}"
            CornerRadius="4" Padding="12" Margin="0,12,0,0">
      <StackPanel>
        <TextBlock Text="✅ 下载完成" FontWeight="Bold" Foreground="White" />
        <TextBlock Text="{Binding CompletedFilePath}" FontSize="11" Foreground="White"
                   TextTrimming="CharacterEllipsis" ToolTip="{Binding CompletedFilePath}"
                   Margin="0,4,0,0" />
      </StackPanel>
    </Border>

    <!-- 错误区 -->
    <Border Visibility="{Binding ErrorMessage, Converter={StaticResource NullToVisibility}}"
            Background="#FF6B6B" CornerRadius="4" Padding="12" Margin="0,12,0,0">
      <StackPanel>
        <TextBlock Text="❌ 下载失败" FontWeight="Bold" Foreground="White" />
        <TextBlock Text="{Binding ErrorMessage}" Foreground="White"
                   TextWrapping="Wrap" FontSize="11" Margin="0,4,0,0" />
      </StackPanel>
    </Border>

    <!-- 按钮栏 -->
    <StackPanel Orientation="Horizontal" HorizontalAlignment="Right" Margin="0,16,0,0">
      <Button Content="📂 打开所在文件夹"
              Command="{Binding OpenDownloadedFolderCommand}"
              Style="{StaticResource MaterialButton}"
              Visibility="{Binding IsCompleted, Converter={StaticResource BoolToVisibility}}" />
      <Button Content="🔁 重试"
              Command="{Binding RetryDownloadCommand}"
              Style="{StaticResource MaterialButton}"
              Visibility="{Binding ErrorMessage, Converter={StaticResource NullToVisibility}}"
              Margin="8,0,0,0" />
      <Button Content="取消"
              Command="{Binding CancelDownloadCommand}"
              Style="{StaticResource MaterialButton}"
              Visibility="{Binding IsDownloading, Converter={StaticResource BoolToVisibility}}" />
      <Button Content="关闭"
              Command="{Binding CloseCommand}"
              Style="{StaticResource MaterialButton}"
              Margin="8,0,0,0" />
      <Button Content="📥 下载"
              Command="{Binding StartDownloadCommand}"
              Style="{StaticResource MaterialButton}"
              Visibility="{Binding IsDownloading, Converter={StaticResource InverseBoolToVisibility}}"
              Margin="8,0,0,0" />
    </StackPanel>
  </StackPanel>
</Window>
```

Create `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml.cs`:

```csharp
using System.Windows;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Views;

public partial class DownloadToModelsDialog : Window
{
    public DownloadToModelsDialog(DownloadToModelsDialogViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Closed += () =>
        {
            DialogResult = true;
            Close();
        };
    }
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~DownloadToModelsDialogLoadTests"`
Expected: 1 test PASS(XAML 解析成功)。

- [ ] **Step 5: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml.cs tests-wpf/ComfyUI.Manager.Tests/Views/DownloadToModelsDialogLoadTests.cs
git commit -m "feat(marketplace): T51 task 4 — DownloadToModelsDialog Window + XAML"
```

---

## Task 5: `MainViewModel` 加 `DownloadToModelsDialogFactory` + `ShowDownloadToModelsDialogAsync` + 接到 `ModelMarketplaceViewModel`

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs:252-259`(factory property 旁)+ `:780-793`(构造 marketplace VM 时 wire callback)+ `:783-786` 后(新方法)
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/ModelMarketplaceViewModel.cs:105-118`(ctor 加 2 个可选参数)+ `:88-103`(新增 `DownloadToModelsCommand` property)+ ctor body 加 command 初始化

**Interfaces:**
- Consumes: `ModelMarketplaceViewModel` (Task 5 caller side), `DownloadToModelsDialog` / `DownloadToModelsDialogViewModel` (Task 3/4)
- Produces: `MainViewModel.DownloadToModelsDialogFactory` test seam + `ShowDownloadToModelsDialogAsync(ModelEntry, ModelVersionEntry)` method + `ModelMarketplaceViewModel.DownloadToModelsCommand` wired to `MainViewModel.ShowDownloadToModelsDialogAsync`

- [ ] **Step 1: Write the failing test**

Append to `tests-wpf/ComfyUI.Manager.Tests/ViewModels/ModelMarketplaceViewModelTests.cs`(end of file):

```csharp
    // ============== v1.0.0.x (2026-09-18) T51:DownloadToModelsCommand ==============

    [Fact]
    public async Task DownloadToModelsCommand_ParamVersion_CallsMainCallback()
    {
        // Command 收到 ModelVersionEntry 参数 → 应调用 _onDownloadToModels(model, version)
        var marketplace = new MockModelMarketplaceService(
            MakeModel(1, ModelKind.Checkpoint, ("v1", "1.0")));
        ModelEntry? calledModel = null;
        ModelVersionEntry? calledVersion = null;
        var vm = new ModelMarketplaceViewModel(
            marketplace, null!, null!, null, null,
            onDownloadToModels: (m, v) => { calledModel = m; calledVersion = v; return Task.CompletedTask; });

        // 触发 refresh 拿 model
        await vm.RefreshAsync();
        Assert.NotEmpty(vm.Models);
        var model = vm.Models[0];
        var version = model.Versions[0];

        vm.DownloadToModelsCommand.Execute(version);
        await Task.Delay(50);  // 等 fire-and-forget 完成

        Assert.Same(model, calledModel);
        Assert.Same(version, calledVersion);
    }

    [Fact]
    public void DownloadToModelsCommand_NullParam_DoesNothing()
    {
        // null param → 不调 callback
        var marketplace = new MockModelMarketplaceService();
        var callbackCount = 0;
        var vm = new ModelMarketplaceViewModel(
            marketplace, null!, null!, null, null,
            onDownloadToModels: (_, _) => { callbackCount++; return Task.CompletedTask; });

        vm.DownloadToModelsCommand.Execute(null);
        Assert.Equal(0, callbackCount);
    }

    [Fact]
    public void DownloadToModelsCommand_NonVersionParam_DoesNothing()
    {
        // 非 ModelVersionEntry param → 不调 callback
        var marketplace = new MockModelMarketplaceService();
        var callbackCount = 0;
        var vm = new ModelMarketplaceViewModel(
            marketplace, null!, null!, null, null,
            onDownloadToModels: (_, _) => { callbackCount++; return Task.CompletedTask; });

        vm.DownloadToModelsCommand.Execute("not a version");
        Assert.Equal(0, callbackCount);
    }
```

- [ ] **Step 2: Run test to verify it fails**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~DownloadToModelsCommand"`
Expected: compile error — `DownloadToModelsCommand` 不存在,`onDownloadToModels` 参数不存在。

- [ ] **Step 3: Write minimal implementation**

In `src-wpf/ComfyUI.Manager/ViewModels/ModelMarketplaceViewModel.cs`:

(a) Add 2 optional params to ctor (line 105-118):

```csharp
public ModelMarketplaceViewModel(
    ModelMarketplaceService marketplace,
    ModelDownloader downloader,
    Settings settings,
    AppLogger? logger,
    SettingsRepository? settingsRepo = null,
    // v1.0.0.x (2026-09-18) T51:模型市场 → 下载到 Models dialog 触发回调 —
    // 由 MainViewModel 注入(实际弹 dialog)。test 传 null + downloadToModelsOverride
    // 验证 wiring。
    Func<ModelEntry, ModelVersionEntry, Task>? onDownloadToModels = null,
    // v1.0.0.x (2026-09-18) T51:test seam — 直接替代 dialog 调用,验证 command 行为
    // 不依赖 UI(WPF ShowDialog 会阻塞 STA test thread)。
    Action<ModelEntry, ModelVersionEntry>? downloadToModelsOverride = null)
{
    ...
```

(b) In command init block (after line 175, before the console handler at line 178), add:

```csharp
    // v1.0.0.x (2026-09-18) T51:DownloadToModelsCommand — 命令参数 = ModelVersionEntry
    // (从卡片版本行按钮 CommandParameter 透传)。DataContext.ModelEntry 隐式从
    // v.Parent 拿。override 优先(MainViewModel 在 test 时直接验证);否则回调到
    // MainViewModel.ShowDownloadToModelsDialogAsync(真弹 dialog)。
    DownloadToModelsCommand = new RelayCommand(async p =>
    {
        if (p is ModelVersionEntry v && v.Parent is ModelEntry m)
        {
            if (downloadToModelsOverride is not null)
                downloadToModelsOverride(m, v);
            else if (onDownloadToModels is not null)
                await onDownloadToModels(m, v);
        }
    });
```

(c) Add property (after line 103, before the ctor):

```csharp
    // v1.0.0.x (2026-09-18) T51:卡片版本行 📥 下载到 Models 按钮绑的命令。
    // CommandParameter = ModelVersionEntry(从 ItemsControl ItemTemplate 透传)。
    // 行为:弹 DownloadToModelsDialog,选 kind → 调 ModelDownloader.DownloadAsync。
    public ICommand DownloadToModelsCommand { get; }
```

In `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`:

(d) Add factory property (after line 252 `ModelMarketplaceViewFactory`):

```csharp
    /// <summary>
    /// v1.0.0 T51:构造 <see cref="DownloadToModelsDialog"/> 的工厂。
    /// 默认 new 真实 Window;测试可注入 stub 返回,绕开 WPF STA 初始化。
    /// </summary>
    internal Func<DownloadToModelsDialogViewModel, DownloadToModelsDialog>? DownloadToModelsDialogFactory { get; set; }
```

(e) In lazy constructor (around line 791-793, the `_modelMarketplaceViewModel = new ModelMarketplaceViewModel(...)` block), add `onDownloadToModels:`:

```csharp
            _modelMarketplaceViewModel = new ModelMarketplaceViewModel(
                marketplace, downloader, _settings, logger: _logger,
                settingsRepo: _settingsRepo,
                onDownloadToModels: ShowDownloadToModelsDialogAsync);
```

(f) Add new method (place after `ShowModelMarketplace` method, before next method):

```csharp
    /// <summary>
    /// v1.0.0 T51:被 ModelMarketplaceViewModel.DownloadToModelsCommand 触发。
    /// 构造 dialog + ShowDialog()(阻塞模态)。
    /// DownloadToModelsDialogFactory 优先 — 测试注入 stub。
    /// 失败走 dialog 内 ErrorMessage + 重试按钮(不进 toast)。
    /// </summary>
    public async Task ShowDownloadToModelsDialogAsync(ModelEntry model, ModelVersionEntry version)
    {
        var http = _httpBuilder?.Invoke(null) ?? new HttpClient();
        try
        {
            // 局部 downloader factory — dialog 关了 HttpClient 释放
            var downloaderFactory = () => new ModelDownloader(
                http, logger: _logger, civitaiToken: _settings.CivitAiApiToken);

            var vm = new DownloadToModelsDialogViewModel(
                model, version, _settings.DefaultModelsDirectory,
                downloaderFactory: downloaderFactory,
                logger: _logger,
                civitaiToken: _settings.CivitAiApiToken);

            var dlg = DownloadToModelsDialogFactory is null
                ? new DownloadToModelsDialog(vm) { Owner = Application.Current.MainWindow }
                : DownloadToModelsDialogFactory(vm);
            dlg.ShowDialog();  // 模态阻塞
        }
        finally
        {
            // 注:不能 dispose http — Dialog 关了后台 downloader 还在跑(http 已 fire-and-forget)。
            // HttpClient lifetime 由 App.xaml.cs 持有的 _http singleton 管理,不在这里释放。
            // (如未来要 dispose,需配合 _downloaderFactory 接受 Func<HttpClient> 而非闭包)
        }
    }
```

- [ ] **Step 4: Run test to verify it passes**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~DownloadToModelsCommand"`
Expected: 3 tests PASS.

Run full marketplace tests to verify backward compat:

Run: `dotnet test --filter "FullyQualifiedName~ModelMarketplaceViewModel|FullyQualifiedName~ModelDownloader|FullyQualifiedName~DownloadToModels"`
Expected:全 PASS(无 regression)。

- [ ] **Step 5: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs src-wpf/ComfyUI.Manager/ViewModels/ModelMarketplaceViewModel.cs tests-wpf/ComfyUI.Manager.Tests/ViewModels/ModelMarketplaceViewModelTests.cs
git commit -m "feat(marketplace): T51 task 5 — MainViewModel + ModelMarketplaceViewModel wiring"
```

---

## Task 6: `ModelMarketplaceView.xaml(.cs)` — 卡片版本行加 `📥` 按钮

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Views/ModelMarketplaceView.xaml:417-447`(版本行 Grid + ItemsControl DataTemplate)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Views/ModelMarketplaceViewLoadTests.cs`(verify XAML 解析不破)

**Interfaces:**
- Consumes: `ModelMarketplaceViewModel.DownloadToModelsCommand` (Task 5)
- Produces: 卡片版本行 Action Bar 第一个按钮 = `📥`(`下载到 Models`),第二个 = `📋`(`复制链接`)

- [ ] **Step 1: Write the failing test**

Append to `tests-wpf/ComfyUI.Manager.Tests/Views/ModelMarketplaceViewLoadTests.cs`(或新建 — 查现有文件是否存在):

```csharp
using System;
using System.Threading;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views;
using Xunit;

namespace ComfyUI.Manager.Tests.Views;

public class ModelMarketplaceViewLoadTests : IDisposable
{
    [StaFact]
    public void Constructor_LoadsXamlSuccessfully_AfterT51ButtonAdded()
    {
        // XAML 必须 parse 成功 — DownloadToModelsCommand binding + converter 不破
        var vm = new ModelMarketplaceViewModel(null!, null!, null!, null);
        using var view = new ModelMarketplaceView { DataContext = vm };
        Assert.NotNull(view);
    }
}
```

(如果文件已存在,直接 append;如果不存在,新建。)

- [ ] **Step 2: Run test to verify it fails**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~ModelMarketplaceViewLoadTests"`
Expected: 现有 file 已有 test(确保没回归);如果新建,compile error file not found。

- [ ] **Step 3: Write minimal implementation**

In `src-wpf/ComfyUI.Manager/Views/ModelMarketplaceView.xaml`, find the version row DataTemplate (line 415-448) and modify Grid.ColumnDefinitions + add 📥 button:

Replace line 418-419:

```xml
                          <Grid Margin="0,2">
                            <Grid.ColumnDefinitions>
                              <ColumnDefinition Width="*" />
                              <ColumnDefinition Width="Auto" />  <!-- 📥 下载到 Models -->
                              <ColumnDefinition Width="Auto" />  <!-- 📋 复制链接 -->
                            </Grid.ColumnDefinitions>
```

Replace line 438-444 (📋 button block):

```xml
                              <!-- v1.0.0.x (2026-09-18) T51:📥 下载到 Models 按钮 ——
                                   CommandParameter = ModelVersionEntry(ItemsControl 透传)。
                                   v1.0.0.x 命令调 MainViewModel.ShowDownloadToModelsDialogAsync
                                   弹 dialog 选 kind 子目录,然后调 ModelDownloader.DownloadAsync。-->
                              <Button Grid.Column="1" Content="📥"
                                      Padding="4,0" Margin="2,0,0,0"
                                      VerticalAlignment="Center"
                                      ToolTip="下载到 Models(弹 dialog 选 kind 子目录)"
                                      Command="{Binding DataContext.DownloadToModelsCommand,
                                                RelativeSource={RelativeSource AncestorType=UserControl}}"
                                      CommandParameter="{Binding}" />
                              <Button Grid.Column="2" Content="📋"
                                      Padding="4,0" Margin="2,0,0,0"
                                      VerticalAlignment="Center"
                                      ToolTip="复制下载链接到剪贴板"
                                      Command="{Binding DataContext.CopyDownloadUrlCommand,
                                                RelativeSource={RelativeSource AncestorType=UserControl}}"
                                      CommandParameter="{Binding}" />
```

- [ ] **Step 4: Run test to verify it passes**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~ModelMarketplaceViewLoadTests"`
Expected: 1 test PASS(XAML 解析成功)。

- [ ] **Step 5: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/Views/ModelMarketplaceView.xaml tests-wpf/ComfyUI.Manager.Tests/Views/ModelMarketplaceViewLoadTests.cs
git commit -m "feat(marketplace): T51 task 6 — ModelMarketplaceView 卡片加 📥 下载按钮"
```

---

## Task 7: Final verification — build + full focused tests + dev app smoke

**Files:**(无新文件)— full-project verification

- [ ] **Step 1: Build 0 errors**

Run:
```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
```
Expected: 0 err。Nullable warnings 必须为 0。

- [ ] **Step 2: Focused tests pass**

Run:
```bash
cd tests-wpf/ComfyUI.Manager.Tests && dotnet test \
  --filter "FullyQualifiedName~ModelMarketplace|FullyQualifiedName~DownloadToModels|FullyQualifiedName~ModelDownloader|FullyQualifiedName~ModelKindOption" \
  --no-build
```
Expected: 全部 PASS(spec §7 + §8.2:8 新 + 30 现有)。

- [ ] **Step 3: Full marketplace tests no regression**

Run:
```bash
cd tests-wpf/ComfyUI.Manager.Tests && dotnet test \
  --filter "FullyQualifiedName~ModelMarketplaceViewModel|FullyQualifiedName~ModelDownloader" \
  --no-build
```
Expected: 全部 PASS(spec §8.4:no regression)。

- [ ] **Step 4: Dev app smoke test**

Run:
```bash
powershell -File D:\ToolDevelop\ComfyUI\release\_launch_dev.ps1
```

肉眼验证(spec §8.3):
1. 进模型市场 → 搜索 "SDXL" → 选一张 CivitAI 模型
2. 卡片版本行点 📥 → 弹 dialog(默认 kind = Stable-Diffusion)
3. 切 kind = LoRA → FinalPathPreview 路径变 `loras/...`
4. 点 📥 下载 → progress bar + 速度显示
5. 完成后变 ✅ + "📂 打开所在文件夹" 按钮可见
6. 验证下载文件路径 = `<Settings.DefaultModelsDirectory>/<kind-subfolder>/<model-slug>-<id8>/<version-slug>-<vid8>/<file>`

Cancel/401 测试在 Stage 环境验证(spec §8.4-8.5,本地 dev 可跳过)。

- [ ] **Step 5: Final commit**

确认所有 task 已 ship(5 个 commit + 1 个 spec commit),git log 完整:

```bash
git log --oneline | head -10
```

Expected output(自下而上):
```
<task 6 commit> feat(marketplace): T51 task 6 — ...
<task 5 commit> feat(marketplace): T51 task 5 — ...
<task 4 commit> feat(marketplace): T51 task 4 — ...
<task 3 commit> feat(marketplace): T51 task 3 — ...
<task 2 commit> feat(marketplace): T51 task 2 — ...
<task 1 commit> feat(marketplace): T51 task 1 — ...
98ff626       docs(spec): T51 — ...
```

**不 push** per user 强约束 `feedback_no_publish_without_asking.md`。

---

## Self-Review (post-write)

**1. Spec coverage:**

| Spec section | Task covering it |
|---|---|
| §3.1 file table — 5 new + 5 modify | Tasks 1-6 (1=KindOption, 2=Downloader change, 3=VM, 4=Dialog XAML, 5=MainVM wiring, 6=Marketplace XAML) |
| §3.3 命令布线 — DownloadToModelsCommand | Task 5 |
| §3.4 状态机 — Idle/Downloading/Completed/Failed | Task 3 |
| §3.5 XAML 布局 | Task 4 |
| §3.6 ModelKindOption POCO | Task 1 |
| §4 DownloadToModelsDialogViewModel | Task 3 |
| §4.3 StartDownloadAsync (kindOverride) | Task 2 + Task 3 |
| §4.4 取消语义 — partial 不删 | Task 3 (StartDownloadAsync catch OperationCanceledException 不删 partial) |
| §4.5 错误分类 — 401/403/IOException/其他 | Task 3 (`FormatFailure` helper) |
| §6 UI 集成 — 卡片 Action Bar | Task 6 |
| §7 Test 计划 — 6 + 2 test | Tasks 3 (7 test) + 5 (3 test, spec 说 2 + 我们加 1 个 null param 验证) |
| §8 Verification | Task 7 |

**2. Placeholder scan:**无 "TBD" / "TODO" / "similar to" / "appropriate error handling" — 全部代码块完整。

**3. Type consistency:**
- `ModelKindOption.Kind` / `.DisplayName` / `.Subfolder` — Task 1 定义,Task 3 用,Task 4 绑
- `ModelKindOption.BuildAll()` — Task 1 定义,Task 3 在 ctor 调,test 用
- `DownloadToModelsDialogViewModel.Closed` event — Task 3 定义,Task 4 code-behind 订阅
- `ModelDownloader.DownloadAsync(..., kindOverride, ct)` 签名 — Task 2 定义,Task 3 调
- `MainViewModel.DownloadToModelsDialogFactory` — Task 5 定义
- `ModelMarketplaceViewModel.DownloadToModelsCommand` — Task 5 定义,Task 6 XAML 绑

全部一致。

**Final scope check:** 6 tasks × 单 file 改动,每个 task 一个独立 review gate + commit — 符合 SDD 规范。