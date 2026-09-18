# T52 — 模型下载独立菜单入口 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 新 sidebar 菜单「📥 模型下载」单 model JSON 剪贴板导入 → 主界面展示版本列表 → 复用 T51 `DownloadToModelsDialog` 完成下载。不持久化(已下载文件由 ComfyUI 自己读取 `Settings.DefaultModelsDirectory`)。

**Architecture:** 5 层 wiring —(1) `DownloadsViewModel` 持有 `ImportText` / `ImportedModel` / `ImportError` 三态 + 4 个命令 (`ImportFromClipboard` / `ImportFromText` / `DownloadVersion` / `Reset`);(2) `MainSection` enum 加 `Downloads`,`MainViewModel.ShowDownloads()` lazy 构造 + `DownloadsViewFactory` test seam 镜像 `ShowModels` pattern;(3) `DownloadsView.xaml` 三态 StackPanel (空 / 主界面 / 错误),ItemsControl 绑 `ImportedModel.Versions`;(4) `SidebarView.xaml` 在「模型市场」后插入「📥 模型下载」MenuItem;(5) `ModelMarketplaceViewModel.CopyDownloadUrlCommand` → 改名 `CopyModelJsonCommand` 序列化整个 ModelEntry JSON + 卡片 📋 按钮 `CommandParameter` 改绑 `RelativeSource AncestorType=ItemsControl` 拿整张卡片 DataContext(= ModelEntry)。

**Tech Stack:** WPF .NET 8, RelayCommand, `JsonSerializer` + `JsonSerializerOptions { PropertyNameCaseInsensitive, WriteIndented, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }`, `Clipboard.SetText` / `Clipboard.GetText` (STA), BoolToVisibility / InverseBoolToVisibility / NullToVisibility converters (Theme.xaml 已注册), `IMultiValueConverter`-free binding (用 method binding 通过 VM 暴露的 method 或 DataTrigger)。

**Spec:** `docs/superpowers/specs/2026-09-18-t52-model-downloads-menu-design.md` — spec is the binding authority; plan argues from it.

## Global Constraints

[Taken verbatim from spec §1 + §6 + §10. Every task inherits these.]

1. **不 push** GitHub fork(per `feedback_no_publish_without_asking.md`)
2. **不 publish** release / rebuild staging(per user 强约束)
3. **不引入新 service** — 复用 T51 `ModelDownloader` + `DownloadToModelsDialog` + `ModelMarketplaceViewModel.DownloadToModelsCommand`(当前未绑 XAML)+ `MainViewModel.ShowDownloadToModelsDialogAsync`
4. **不动 T51 任何代码** — Tasks 1-5 ship-ready 的 commit (`06f2ba3..998a9c3c`) 不动,本 plan 只新增 T52 文件 + 修改 4 个文件 (MainSection / MainViewModel / SidebarView / ModelMarketplace VM+View)
5. **不持久化** — `DownloadsViewModel` 不写 SQLite / inf / hidden file;重启后菜单空
6. **关闭 Dialog 不取消下载** — 沿用 T51 决策(fire-and-forget,后台继续)
7. **WPF XAML 引用必须 `DynamicResource`** for theme-adaptive brushes(per `feedback_wpf_style_setter_dynamic_resource`)
8. **WPF XAML 必须 `siteoforigin:,,,/`** 引用 loose asset(per `feedback_pack_uri_scheme_rule.md`)
9. **WPF DataContext inheritance 陷阱** — ItemsControl ItemTemplate 里 DataContext 是 item,绑 VM property 必须 `Path="DataContext.X" RelativeSource AncestorType=UserControl/ItemsControl/Window`(per T51 Ruling 8)
10. **`ModelEntry` 已用 `[JsonPropertyName(...)]` + `[init]`** — `JsonSerializer.Serialize` 直接 round-trip 成功,无需额外属性或 converter
11. **`Clipboard.GetText()` / `SetText()` 必须 STA 线程** — VM 在 STA UI 线程调用安全;test 注入 STA 测试 wrapper 或避开 Clipboard 测试
12. **测试必须真实驱动 VM ctor**,不走 UI(`Window.ShowDialog` 会阻塞,test 不开窗)
13. **nullable context 必须开** — 所有新文件 `<Nullable>enable</Nullable>` 隐式从 csproj 继承
14. **`git add -u <scope>`** single-commit ship 时不要用 `git add -A`(per `feedback_git_add_u_not_all.md`)
15. **新 ViewModel 必含 4 命令**: ImportFromClipboardCommand / ImportFromTextCommand / DownloadVersionCommand / ResetCommand(spec §3.1)
16. **错误分类 7 类**: JSON 解析失败 / null / Source / SourceId / Versions 空 / version SourceVersionId / version PrimaryDownloadUrl(spec §5)

---

## File Structure

**新增 3 文件:**
| 文件 | 责任 | 行数(估) |
|---|---|---|
| `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml` | 三态 UI (空/主/错误), ItemsControl 绑 versions | ~80 |
| `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml.cs` | code-behind (空, 仅 ctor + InitializeComponent) | ~20 |
| `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs` | 状态机 + 4 命令 + JsonSerializer | ~150 |

**修改 4 文件:**
| 文件 | 改动 | 行数(估) |
|---|---|---|
| `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs` | enum 加 `Downloads`(`MainViewModel.cs:24-43`) + `ShowDownloadsCommand` property(`:402` 后) + InitCommands wire-up(`:598` 后) + `_downloadsViewModel`/`_downloadsView` 字段 + `DownloadsViewFactory` test seam + `ShowDownloads()` 方法(`:766-810` 后) | +30 |
| `src-wpf/ComfyUI.Manager/MainWindow.xaml` | 加 `DownloadsButton` RadioButton 紧邻 ModelsButton (sidebar 在 `MainWindow.xaml:137-144` 区) | +5 |
| `src-wpf/ComfyUI.Manager/ViewModels/ModelMarketplaceViewModel.cs` | `CopyDownloadUrlCommand` 删,新增 `CopyModelJsonCommand` (序列化整 ModelEntry JSON,CommandParameter = ModelEntry) | -15/+22 |
| `src-wpf/ComfyUI.Manager/Views/ModelMarketplaceView.xaml` | 卡片 📋 按钮 Command + CommandParameter + ToolTip 改造 (Grid 已是 2 列,T51 task 6 revert 后保持) | -5/+5 |

**新增 test 1 文件:**
| 文件 | 责任 |
|---|---|
| `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs` | 5 facts (Ctor_StartsEmpty / ImportFromText_ValidJson / ImportFromText_InvalidJson / ImportFromText_MissingPrimaryDownloadUrl / DownloadVersionCommand_CallsCallback) |

**修改 test 文件: 无** — `CopyDownloadUrlCommand` 在 codebase 没有任何 test 覆盖(Explore agent 确认 `grep -r CopyDownloadUrl tests-wpf/` 空结果),T52 重命名不需要改 test。如果后续发现需要 add happy-path JSON round-trip test,在 Task 9 verification 阶段追加,不阻塞 ship。

---

## Task 1: `DownloadsViewModel` + 5 unit tests (TDD red→green)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs`
- Create: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs`

**Interfaces:**
- Consumes: `ModelEntry` / `ModelVersionEntry` (existing T51 models), `Clipboard.GetText` / `SetText` (System.Windows), `JsonSerializer` + `JsonSerializerOptions` (System.Text.Json), `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` (System.Text.Encodings.Web)
- Produces: `DownloadsViewModel` class with 3 state properties (`ImportText` / `ImportedModel` / `ImportError`) + 2 derived (`IsImporting` / `HasError`) + 4 ICommand properties + `INotifyPropertyChanged`;constructor takes `Action<ModelEntry, ModelVersionEntry>? onDownloadVersion`

- [ ] **Step 1: Write the failing tests**

Create `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs`:

```csharp
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

public class DownloadsViewModelTests
{
    private static ModelEntry MakeValidModel() => new ModelEntry
    {
        Source = ModelSourceKind.CivitAi,
        SourceId = "12345678",
        SourceUrl = "https://civitai.com/models/12345678",
        Title = "TestModel",
        Kind = ModelKind.Checkpoint,
        NsfwKind = ModelNsfwKind.None,
        Versions = new List<ModelVersionEntry>
        {
            new ModelVersionEntry
            {
                SourceVersionId = "v1",
                Name = "v1.0",
                PrimaryDownloadUrl = "https://civitai.com/api/download/models/123",
                SizeBytes = 100L * 1024 * 1024,
            },
        },
    };

    private static string ValidJson() => JsonSerializer.Serialize(MakeValidModel());

    [Fact]
    public void Ctor_StartsEmpty()
    {
        var vm = new DownloadsViewModel();
        Assert.Null(vm.ImportedModel);
        Assert.Null(vm.ImportError);
        Assert.Equal("", vm.ImportText);
        Assert.False(vm.IsImporting);
        Assert.False(vm.HasError);
    }

    [Fact]
    public void ImportFromText_ValidJson_PopulatesImportedModel()
    {
        var vm = new DownloadsViewModel();
        vm.ImportText = ValidJson();
        vm.ImportFromTextCommand.Execute(null);

        Assert.NotNull(vm.ImportedModel);
        Assert.Equal("TestModel", vm.ImportedModel!.Title);
        Assert.Single(vm.ImportedModel.Versions);
        Assert.Null(vm.ImportError);
        Assert.True(vm.IsImporting);
        Assert.True(vm.ImportFromTextCommand.CanExecute(null) is false or null);
        // 成功 ImportFromText 后 ImportText 清空(spec §3.1)
        Assert.Equal("", vm.ImportText);
    }

    [Fact]
    public void ImportFromText_InvalidJson_SetsImportErrorAndKeepsText()
    {
        var vm = new DownloadsViewModel();
        vm.ImportText = "{ not json at all";
        vm.ImportFromTextCommand.Execute(null);

        Assert.Null(vm.ImportedModel);
        Assert.NotNull(vm.ImportError);
        Assert.Contains("JSON 解析失败", vm.ImportError);
        Assert.Equal("{ not json at all", vm.ImportText);  // 错误时文本保留
        Assert.True(vm.HasError);
        Assert.False(vm.IsImporting);
    }

    [Fact]
    public void ImportFromText_MissingPrimaryDownloadUrl_SetsImportError()
    {
        // version.SourceVersionId 缺 → 触发 "version[0] (v1.0) 缺少 PrimaryDownloadUrl" 或 SourceVersionId 缺
        var model = MakeValidModel();
        // mutate version[0] to have empty PrimaryDownloadUrl (init-only via reflection like T51 Ruling 11)
        var version = model.Versions[0];
        typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.PrimaryDownloadUrl))!
            .SetValue(version, "");

        var vm = new DownloadsViewModel();
        vm.ImportText = JsonSerializer.Serialize(model);
        vm.ImportFromTextCommand.Execute(null);

        Assert.Null(vm.ImportedModel);
        Assert.NotNull(vm.ImportError);
        Assert.Contains("缺少 PrimaryDownloadUrl", vm.ImportError);
    }

    [Fact]
    public void DownloadVersionCommand_ParamVersion_CallsCallback()
    {
        // 用 reflection patch init-only Parent(Ruling 11 pattern,T51 precedent)
        var model = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "1",
            SourceUrl = "u",
            Title = "T",
            Kind = ModelKind.Checkpoint,
            NsfwKind = ModelNsfwKind.None,
            Versions = new List<ModelVersionEntry>
            {
                new ModelVersionEntry { Name = "v1", PrimaryDownloadUrl = "https://x" },
            },
        };
        var version = model.Versions[0];
        // init-only Parent: 通过 reflection patch
        var parentProp = typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.Parent));
        parentProp!.SetValue(version, model);

        ModelEntry? capturedModel = null;
        ModelVersionEntry? capturedVersion = null;
        var vm = new DownloadsViewModel(onDownloadVersion: (m, v) =>
        {
            capturedModel = m;
            capturedVersion = v;
        });

        vm.ImportText = JsonSerializer.Serialize(model);
        vm.ImportFromTextCommand.Execute(null);
        Assert.NotNull(vm.ImportedModel);

        vm.DownloadVersionCommand.Execute(version);

        Assert.Same(model, capturedModel);
        Assert.Same(version, capturedVersion);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~DownloadsViewModelTests"`
Expected: compile error `DownloadsViewModel` not found (5 tests fail to compile).

- [ ] **Step 3: Write minimal implementation**

Create `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.ViewModels;

/// <summary>v1.0.0 T52:模型下载菜单的 ViewModel。三态 (空/主/错误) + 4 命令。
/// 不持久化(spec §1 — 已下载文件 ComfyUI 自己读 Settings.DefaultModelsDirectory)。
/// 复用 T51 <see cref="MainViewModel.ShowDownloadToModelsDialogAsync"/> 通过 ctor callback 注入。</summary>
public sealed class DownloadsViewModel : INotifyPropertyChanged
{
    private readonly Action<ModelEntry, ModelVersionEntry>? _onDownloadVersion;

    public DownloadsViewModel(Action<ModelEntry, ModelVersionEntry>? onDownloadVersion = null)
    {
        _onDownloadVersion = onDownloadVersion;

        ImportFromClipboardCommand = new RelayCommand(_ => ImportText = TryGetClipboard());
        ImportFromTextCommand = new RelayCommand(
            _ => TryImportFromText(),
            _ => !string.IsNullOrWhiteSpace(ImportText) && ImportedModel is null);
        DownloadVersionCommand = new RelayCommand(p =>
        {
            if (p is ModelVersionEntry v && ImportedModel is { } m && _onDownloadVersion is not null)
                _onDownloadVersion(m, v);
        });
        ResetCommand = new RelayCommand(_ =>
        {
            ImportText = "";
            ImportedModel = null;
            ImportError = null;
        });
    }

    private string _importText = "";
    public string ImportText
    {
        get => _importText;
        set { if (_importText == value) return; _importText = value; OnPropertyChanged(); }
    }

    private ModelEntry? _importedModel;
    public ModelEntry? ImportedModel
    {
        get => _importedModel;
        private set
        {
            if (_importedModel == value) return;
            _importedModel = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsImporting));
            RaiseCanExecuteChanged();
        }
    }

    private string? _importError;
    public string? ImportError
    {
        get => _importError;
        private set
        {
            if (_importError == value) return;
            _importError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool IsImporting => ImportedModel is not null;
    public bool HasError => ImportError is not null;

    public ICommand ImportFromClipboardCommand { get; }
    public ICommand ImportFromTextCommand { get; }
    public ICommand DownloadVersionCommand { get; }
    public ICommand ResetCommand { get; }

    private void TryImportFromText()
    {
        ImportError = null;
        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            };
            var model = JsonSerializer.Deserialize<ModelEntry>(ImportText, options);
            if (model is null)
            {
                ImportError = "JSON 解析失败: 反序列化结果为 null";
                return;
            }
            // 字段验证(spec §5)
            if (model.Source == ModelSourceKind.Unknown)
            {
                ImportError = "字段 Source 不能为 Unknown";
                return;
            }
            if (string.IsNullOrWhiteSpace(model.SourceId))
            {
                ImportError = "字段 SourceId 不能为空";
                return;
            }
            if (model.Versions.Count == 0)
            {
                ImportError = "至少需要 1 个 version";
                return;
            }
            for (int i = 0; i < model.Versions.Count; i++)
            {
                var v = model.Versions[i];
                if (string.IsNullOrWhiteSpace(v.SourceVersionId))
                {
                    ImportError = $"version[{i}] 缺少 SourceVersionId";
                    return;
                }
                if (string.IsNullOrWhiteSpace(v.PrimaryDownloadUrl))
                {
                    ImportError = $"version[{i}] ({v.Name}) 缺少 PrimaryDownloadUrl";
                    return;
                }
            }
            // 成功
            ImportedModel = model;
            ImportText = "";  // 清空,进入主界面
        }
        catch (JsonException ex)
        {
            ImportError = $"JSON 解析失败: {ex.Message}";
        }
    }

    private void RaiseCanExecuteChanged()
    {
        (ImportFromTextCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private static string TryGetClipboard()
    {
        try
        {
            // STA-only — VM 在 UI 线程安全
            return Clipboard.GetText();
        }
        catch
        {
            // spec §5 + §10 R1:STA 异常(测试环境)静默返空
            return "";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `cd tests-wpf/ComfyUI.Manager.Tests && dotnet test --filter "FullyQualifiedName~DownloadsViewModelTests" --no-build`
Expected: 5/5 PASS.

- [ ] **Step 5: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs
git commit -m "feat(downloads): T52 task 1 — DownloadsViewModel + 5 unit tests"
```

---

## Task 2: `MainSection.Downloads` enum 值 (在 MainViewModel.cs 里)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`(enum 定义嵌在 file 顶部,**没有独立 `Models/MainSection.cs` 文件**)

**Interfaces:**
- Consumes: existing `MainSection` enum(定义在 `MainViewModel.cs:24-43`,values: Dashboard / Environments / Nodelist / LocalNodes / Workflows / Templates / Models / Settings / BulkUpdate / SystemStatus)
- Produces: 在 `Models` enum value 之后插入 `Downloads`

- [ ] **Step 1: Read existing enum + comment pattern**

Read `MainViewModel.cs:20-45` (around `public enum MainSection`).

- [ ] **Step 2: Add Downloads enum value**

在 `Models,` 行后面插入:

```csharp
        // v1.0.0.x (2026-09-18) T52:模型下载 — clipboard JSON import。位置紧邻 Models
        // (同类"下载/内容源"分区,UI 上连排便于切换)。对应 MainWindow.xaml 新增
        // 📥 模型下载 RadioButton + ShowDownloadsCommand。
        Downloads,
        Settings,
```

(注意 enum 默认 int 序数 — 不要给 Downloads 显式赋数字值,跟现有 10 个 values 一致。)

- [ ] **Step 3: Build to verify no breakage**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug`
Expected: 0 errors. enum addition 是纯加,无 caller 破(只有新增引用方会受影响)。

- [ ] **Step 4: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs
git commit -m "feat(downloads): T52 task 2 — MainSection enum 加 Downloads"
```

---

## Task 3: `MainViewModel.ShowDownloadsCommand` + `ShowDownloads()` lazy wiring + factory test seam

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`

**Interfaces:**
- Consumes: `DownloadsViewModel` (Task 1), `DownloadsView` (Task 4), `MainSection.Downloads` (Task 2),`ShowModelsCommand`/`ShowModels` precedent pattern(`MainViewModel.cs:402` + `:598` + `:766-810`)
- Produces: `ShowDownloadsCommand` RelayCommand property + `_downloadsViewModel`/`_downloadsView` private fields + `DownloadsViewFactory` test seam + `ShowDownloads()` private method

- [ ] **Step 1: Read ShowModels precedent**

Read `MainViewModel.cs:766-810`(`ShowModels()` body) + `:402` (property decl) + `:598` (InitCommands wire-up)。Mirror exact pattern。

- [ ] **Step 2: Add ShowDownloadsCommand property declaration**

在 `ShowModelsCommand` (line 402) 后面插入:

```csharp
    public RelayCommand ShowDownloadsCommand { get; }     // v1.0.0 T52: 侧栏 📥 模型下载
```

- [ ] **Step 3: Wire ShowDownloadsCommand in InitCommands**

在 `InitCommands()` 方法体内(line 598 附近),在 `ShowModelsCommand = new RelayCommand(_ => ShowModels());` 之后插入:

```csharp
        ShowDownloadsCommand = new RelayCommand(_ => ShowDownloads());
```

- [ ] **Step 4: Add Downloads wiring fields + factory + Show method**

在 `ShowModels()` (line 766-810) 之后插入(所有 `Show*` 方法共处):

```csharp
    // v1.0.0 T52: 模型下载菜单 — clipboard JSON import (复用 T51 ShowDownloadToModelsDialogAsync)
    private DownloadsViewModel? _downloadsViewModel;
    private DownloadsView? _downloadsView;

    /// <summary>
    /// v1.0.0 T52:构造 <see cref="DownloadsView"/> 的工厂 hook。
    /// 默认 new 真实 View;测试可注入 stub 返回,绕开 WPF STA 初始化。
    /// </summary>
    internal Func<DownloadsViewModel, object?>? DownloadsViewFactory { get; set; }

    private void ShowDownloads()
    {
        CurrentSection = MainSection.Downloads;
        if (_downloadsViewModel is null)
        {
            // 复用 T51 ShowDownloadToModelsDialogAsync(已 public)
            _downloadsViewModel = new DownloadsViewModel(
                onDownloadVersion: ShowDownloadToModelsDialogAsync);
            _downloadsView = DownloadsViewFactory is null
                ? new DownloadsView { DataContext = _downloadsViewModel }
                : DownloadsViewFactory(_downloadsViewModel) as DownloadsView;
        }
        CurrentView = _downloadsView;
    }
```

- [ ] **Step 5: Add `using` for `ComfyUI.Manager.Views` (if not already present)**

Check top of `MainViewModel.cs`. If `using ComfyUI.Manager.Views;` is not present, add it.

- [ ] **Step 6: Verify build fails as expected (compile error on DownloadsView)**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug`
Expected: compile error `The type or namespace name 'DownloadsView' could not be found`. **This is OK** — Task 4 will add it.

- [ ] **Step 7: Commit (build broken is intentional — Task 4 fixes it)**

```bash
git add -u src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs
git commit -m "feat(downloads): T52 task 3 — MainViewModel.ShowDownloadsCommand + ShowDownloads + DownloadsViewFactory"
```

---

## Task 4: `DownloadsView.xaml(.cs)` placeholder + build pass

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml`
- Create: `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml.cs`

**Interfaces:**
- Consumes: `DownloadsViewModel` (Task 1), converters (`BoolToVisibility` / `InverseBoolToVisibility` / `NullToVisibility` — all registered in `Theme.xaml` from prior tasks), style resources (`MaterialButton`, brushes from `Palette.{Light,Dark}.xaml`)
- Produces: `DownloadsView` UserControl class + XAML root grid with placeholder content

- [ ] **Step 1: Create DownloadsView.xaml.cs (minimal code-behind)**

Create `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml.cs`:

```csharp
using System.Windows.Controls;

namespace ComfyUI.Manager.Views;

/// <summary>v1.0.0 T52:模型下载菜单 View。绑 <see cref="ViewModels.DownloadsViewModel"/>。
/// Task 4 只搭壳 (空 Grid + DataContext binding);Task 5 加 3 状态 UI。</summary>
public partial class DownloadsView : UserControl
{
    public DownloadsView()
    {
        InitializeComponent();
    }
}
```

- [ ] **Step 2: Create DownloadsView.xaml (placeholder)**

Create `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml`:

```xml
<UserControl x:Class="ComfyUI.Manager.Views.DownloadsView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:vm="clr-namespace:ComfyUI.Manager.ViewModels"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             mc:Ignorable="d"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             d:DataContext="{d:DesignInstance Type=vm:DownloadsViewModel, IsDesignTimeCreatable=False}">
    <!--
      T52 模型下载独立入口 — Task 4 占位 (空 Grid);
      Task 5 加 3 状态 StackPanel (空/主/错误)。
    -->
    <Grid>
        <TextBlock Text="📥 模型下载 — Task 5 即将填充" VerticalAlignment="Center" HorizontalAlignment="Center"
                   Foreground="{DynamicResource OutlineBrush}" />
    </Grid>
</UserControl>
```

- [ ] **Step 3: Build to verify MainViewModel wiring compiles**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug`
Expected: 0 errors. MainViewModel.ShowDownloads now resolves `DownloadsView`.

- [ ] **Step 4: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml.cs
git commit -m "feat(downloads): T52 task 4 — DownloadsView placeholder shell"
```

---

## Task 5: `DownloadsView.xaml` 三态 UI (空 / 主界面 / 错误)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml`

**Interfaces:**
- Consumes: `DownloadsViewModel.ImportText` / `ImportedModel` / `ImportError` / `IsImporting` / `HasError`, `ImportFromClipboardCommand` / `ImportFromTextCommand` / `DownloadVersionCommand` / `ResetCommand`, `ModelVersionEntry.Name` / `.SizeBytes` (use `ModelDownloader.FormatSize` or inline — verify by grep), converters from Theme.xaml
- Produces: 完整 XAML with 3 stacked StackPanels toggled by `IsImporting` visibility

- [ ] **Step 1: Verify ModelVersionEntry helper properties exist**

Run: `grep -n "SizeDisplay\|PrimaryFileName\|public.*Name" src-wpf/ComfyUI.Manager/Models/ModelEntry.cs` (lines 137-165 contain `ModelVersionEntry`)

**已确认** (Explore agent + 我的二次 verify):
- `ModelVersionEntry.Name : string` (line 142)
- `ModelVersionEntry.SizeBytes : long` (line 144) — raw bytes
- `ModelVersionEntry.SizeDisplay : string` (line 156) — **人类可读**(B/KB/MB/GB)— 内置 `FormatSize` static helper (line 158-164)
- `ModelVersionEntry.PrimaryFileName : string` (line 152)
- `ModelVersionEntry.PrimaryDownloadUrl : string` (line 145)
- `ModelVersionEntry.SourceVersionId : string` (line 141)

**用 `SizeDisplay`** 而不是 `{Binding SizeBytes, StringFormat={}{0:N0} bytes}` — 跟 marketplace 卡片 precedent 一致(`ModelMarketplaceView.xaml:435` 已绑 `SizeDisplay`)。

- [ ] **Step 2: Replace placeholder Grid with 3-state XAML**

Replace the entire `<Grid>` content in `DownloadsView.xaml` with:

```xml
<Grid>
    <!-- ============================================================ -->
    <!-- 空状态 / 错误: ImportText 文本框 + 2 按钮 + 错误 Border       -->
    <!-- ============================================================ -->
    <StackPanel Visibility="{Binding IsImporting, Converter={StaticResource InverseBoolToVisibility}}">
        <TextBlock Text="从模型市场复制 JSON 后粘贴此处:" Margin="0,0,0,8" />
        <TextBox Text="{Binding ImportText, UpdateSourceTrigger=PropertyChanged}"
                 AcceptsReturn="True" TextWrapping="Wrap"
                 Height="200" VerticalScrollBarVisibility="Auto"
                 FontFamily="Consolas" />
        <StackPanel Orientation="Horizontal" Margin="0,8,0,0">
            <Button Content="📋 从剪贴板粘贴" Command="{Binding ImportFromClipboardCommand}"
                    Style="{StaticResource MaterialButton}" />
            <Button Content="导入" Command="{Binding ImportFromTextCommand}"
                    Style="{StaticResource MaterialButton}" Margin="8,0,0,0" />
        </StackPanel>
        <Border Background="#FF6B6B" CornerRadius="4" Padding="12" Margin="0,12,0,0"
                Visibility="{Binding ImportError, Converter={StaticResource NullToVisibility}}">
            <StackPanel>
                <TextBlock Text="❌ 导入失败" FontWeight="Bold" Foreground="White" />
                <TextBlock Text="{Binding ImportError}" Foreground="White"
                           TextWrapping="Wrap" FontSize="11" Margin="0,4,0,0" />
            </StackPanel>
        </Border>
        <TextBlock Text="💡 模型市场 → 卡片 → 📋 → 复制 JSON"
                   FontSize="10" Foreground="{DynamicResource OutlineBrush}"
                   Margin="0,16,0,0" />
    </StackPanel>

    <!-- ============================================================ -->
    <!-- 主界面: Model Info Border + 版本列表 (ItemsControl) + Reset   -->
    <!-- ============================================================ -->
    <StackPanel Visibility="{Binding IsImporting, Converter={StaticResource BoolToVisibility}}">
        <Border Background="{DynamicResource SurfaceBrush}" CornerRadius="6" Padding="12">
            <StackPanel>
                <TextBlock Text="{Binding ImportedModel.Title}" FontWeight="Bold" FontSize="14" />
                <TextBlock FontSize="11" Foreground="{DynamicResource OutlineBrush}" Margin="0,4,0,0">
                    <Run Text="{Binding ImportedModel.Source}" />
                    <Run Text=" · ID: " />
                    <Run Text="{Binding ImportedModel.SourceId}" />
                    <Run Text=" · " />
                    <Run Text="{Binding ImportedModel.Kind}" />
                    <Run Text=" · " />
                    <Run Text="{Binding ImportedModel.Versions.Count, Mode=OneWay}" />
                    <Run Text=" versions" />
                </TextBlock>
            </StackPanel>
        </Border>
        <TextBlock Text="Versions:" FontWeight="Bold" Margin="0,16,0,8" />
        <ItemsControl ItemsSource="{Binding ImportedModel.Versions}">
            <ItemsControl.ItemTemplate>
                <DataTemplate DataType="{x:Type models:ModelVersionEntry}">
                    <Grid Margin="0,4">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="*" />
                            <ColumnDefinition Width="Auto" />
                        </Grid.ColumnDefinitions>
                        <StackPanel Grid.Column="0">
                            <TextBlock Text="{Binding Name}" FontWeight="SemiBold" />
                            <TextBlock Text="{Binding SizeDisplay, Mode=OneWay}"
                                       FontSize="10"
                                       Foreground="{DynamicResource OutlineBrush}" />
                        </StackPanel>
                        <Button Grid.Column="1" Content="📥 下载" Padding="8,4"
                                Style="{StaticResource MaterialButton}"
                                Command="{Binding DataContext.DownloadVersionCommand,
                                          RelativeSource={RelativeSource AncestorType=UserControl}}"
                                CommandParameter="{Binding}" />
                    </Grid>
                </DataTemplate>
            </ItemsControl.ItemTemplate>
        </ItemsControl>
        <Button Content="🔄 导入另一个" Command="{Binding ResetCommand}"
                Style="{StaticResource MaterialButton}" Margin="0,16,0,0" />
    </StackPanel>
</Grid>
```

Also add `xmlns:models="clr-namespace:ComfyUI.Manager.Models"` to the root `<UserControl>` attributes (alongside existing `xmlns:vm=...`).

- [ ] **Step 4: Build to verify XAML compiles**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug`
Expected: 0 errors.

**Common XAML compile errors and fixes:**
- `BoolToVisibility` / `InverseBoolToVisibility` / `NullToVisibility` not found → grep `Theme.xaml` to verify registered key names (may be `BooleanToVisibilityConverter` / `InverseBoolToVisibilityConverter` / similar — adjust `StaticResource` key accordingly).
- `MaterialButton` not found → grep `Theme.xaml`; may be `MaterialPrimaryButton` or similar — adjust.
- `SurfaceBrush` / `OutlineBrush` not found → grep `Palette.{Light,Dark}.xaml`; keys are usually lowercase-with-brush-suffix.
- `models:` namespace not declared → add `xmlns:models="clr-namespace:ComfyUI.Manager.Models"` to root `<UserControl>`.

- [ ] **Step 5: Verify dev app smoke (manual UI check)**

Run: `powershell -File D:\ToolDevelop\ComfyUI\release\_launch_dev.ps1`

肉眼验证:
1. App 启动不崩溃,sidebar 出现新菜单(「📥 模型下载」)
2. 点击新菜单 → 显示空状态 UI(文本框 + 2 按钮 + 💡 hint)
3. 文本框粘贴 `{` → 点导入 → 红 Border 显示「JSON 解析失败: ...」

- [ ] **Step 6: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml
git commit -m "feat(downloads): T52 task 5 — DownloadsView 三态 UI (空/主/错误)"
```

---

## Task 6: `MainWindow.xaml` Sidebar RadioButton 加「📥 模型下载」

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/MainWindow.xaml`

**Interfaces:**
- Consumes: existing `ModelsButton` RadioButton pattern(`MainWindow.xaml:141-144`),`ShowDownloadsCommand` (Task 3), `SectionEquality` converter + `SidebarRadioButtonStyle` style (existing)
- Produces: 新增 `<RadioButton x:Name="DownloadsButton">` 紧邻 `ModelsButton` 之后

**重要更正**: sidebar **没有独立 `SidebarView.xaml` 文件** — sidebar 嵌在 `MainWindow.xaml`(Explore agent 确认)。Sidebar items 是 `RadioButton`(不是 `MenuItem`),`GroupName="SidebarNav"`,绑各 `ShowXxxCommand`(不是统一 `ShowSectionCommand`)。`IsChecked` 用 `SectionEquality` converter + `ConverterParameter=<SectionName>`。

- [ ] **Step 1: Read ModelsButton precedent**

Read `MainWindow.xaml:137-144` (around `ModelsButton`) + sibling `LocalNodesButton` (line 145-148) for full 8-line pattern。

- [ ] **Step 2: Insert DownloadsButton immediately after ModelsButton**

在 `ModelsButton`(line 141-144)的 `</RadioButton>` 之后、`LocalNodesButton`(line 145)之前,插入:

```xml
                <!-- v1.0.0 T52:模型下载 — clipboard JSON import。位置紧邻 ModelsButton
                     (同类"下载/市场"分区,UI 上连排便于切换)。复用 T51
                     MainViewModel.ShowDownloadToModelsDialogAsync 弹 dialog。
                     v1.0.0:IsEnabled 由 sidebar.inf 控制(Downloads=0 灰显);命令实现已存在。 -->
                <RadioButton x:Name="DownloadsButton" Content="📥 模型下载" GroupName="SidebarNav"
                             Command="{Binding ShowDownloadsCommand}"
                             IsChecked="{Binding CurrentSection, Converter={StaticResource SectionEquality}, ConverterParameter=Downloads, Mode=OneWay}"
                             Style="{StaticResource SidebarRadioButtonStyle}" />
```

**⚠ Emoji precedent 提醒**: sidebar 现有 RadioButton `Content` 全是纯中文,无 emoji (e.g. `"模型市场"`, `"工作流库"`)。本 task 首次引入 emoji `📥` 到 sidebar — 这跟 spec §3.4 一致(spec 明确写 `📥 模型下载`),非错误,但 reviewer 可能 flag。**Decision**: spec OK 就照做;如果 reviewer reject emoji,降级为 `Content="模型下载"`(spec §3.4 备选)。

- [ ] **Step 3: Build to verify**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug`
Expected: 0 errors.

- [ ] **Step 4: Verify dev app smoke (manual UI check)**

Run: `powershell -File D:\ToolDevelop\ComfyUI\release\_launch_dev.ps1`

肉眼验证:
1. Sidebar 出现「📥 模型下载」RadioButton(紧跟「模型市场」)
2. 点击 → 切到 DownloadsView 空状态(CurrentView = _downloadsView)

- [ ] **Step 5: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/MainWindow.xaml
git commit -m "feat(downloads): T52 task 6 — MainWindow sidebar 加 DownloadsButton"
```

---

## Task 7: `ModelMarketplaceViewModel.CopyModelJsonCommand` (替换 CopyDownloadUrlCommand)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/ModelMarketplaceViewModel.cs`

**Interfaces:**
- Consumes: `ModelEntry`(`Models/ModelEntry.cs` 有 `[JsonPropertyName]` snake_case attr,但 nested `ModelVersionEntry` + `ModelFile` **没有 `[JsonPropertyName]`** — round-trip 用 PascalCase key,如 `"SourceVersionId"`/`"Name"`/`"PrimaryDownloadUrl"`/`"SizeBytes"`/`"Files"`),`JsonSerializerOptions { PropertyNameCaseInsensitive, WriteIndented, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }`(用 case-insensitive 让反序列化兼容 marketplace 输出的 snake_case outer + PascalCase nested),`Clipboard.SetText`,`AppendConsole`
- Produces: 删 `CopyDownloadUrlCommand` property + init,新增 `CopyModelJsonCommand` (序列化整 ModelEntry JSON)

**重要更正**: `CopyDownloadUrlCommand` **没有 test 覆盖**(Explore agent 确认 — repo-wide grep 无 `CopyDownloadUrl` in `tests-wpf/`)。所以 Task 7 只改 VM,不改 test 文件 — Test 改动延后到 Task 8 一起(如果需要)。

- [ ] **Step 1: Locate CopyDownloadUrlCommand**

Read `ModelMarketplaceViewModel.cs:103` (property decl) + `:171-187` (init block) for full context。

- [ ] **Step 2: Replace property declaration + init in VM**

**Property declaration** (line 103):

旧:
```csharp
    // v0.6.22+:卡片每行 📋 按钮 — 把 ModelVersionEntry.PrimaryDownloadUrl 复制到系统剪贴板。
    // 用户 2026-08-20 反馈"没有下载的地址"。
    public ICommand CopyDownloadUrlCommand { get; }
```

新:
```csharp
    // v1.0.0 T52:卡片每行 📋 按钮 — 把整个 ModelEntry 序列化为 JSON 复制到剪贴板,
    // 用于「📥 模型下载」菜单粘贴导入。CommandParameter = ModelEntry(整张卡片),
    // 不是 ModelVersionEntry(行)— 由 MainWindow sidebar MenuItem + ModelMarketplaceView
    // XAML 的 RelativeSource AncestorType=ItemsControl 决定 DataContext 来源。
    // 失败(测试环境无 clipboard / STA 异常)catch 不抛 — UX 不强制成功。
    public ICommand CopyModelJsonCommand { get; }
```

**Init in ctor** (line 171-187):

旧:
```csharp
        // v0.6.22+:CopyDownloadUrlCommand — 参数是 ModelVersionEntry,clipboard 写 PrimaryDownloadUrl。
        // 失败(测试环境无 clipboard / STA 异常)catch 不抛 — UX 不强制成功。
        CopyDownloadUrlCommand = new RelayCommand(p =>
        {
            if (p is ModelVersionEntry v && !string.IsNullOrEmpty(v.PrimaryDownloadUrl))
            {
                try
                {
                    Clipboard.SetText(v.PrimaryDownloadUrl);
                    AppendConsole($"[复制] {v.PrimaryDownloadUrl}");
                }
                catch (Exception ex)
                {
                    _logger?.Warn("model-marketplace", $"clipboard 写入失败: {ex.Message}");
                }
            }
        });
```

新:
```csharp
        // v1.0.0 T52:CopyModelJsonCommand — 参数是 ModelEntry(整张卡片,不是 row),
        // 序列化为 JSON(outer snake_case per [JsonPropertyName] + nested PascalCase)
        // 写到剪贴板。「📥 模型下载」菜单粘后用 PropertyNameCaseInsensitive 反序列化。
        // UnsafeRelaxedJsonEscaping 让中文 title 不 escape。
        CopyModelJsonCommand = new RelayCommand(p =>
        {
            if (p is ModelEntry m)
            {
                try
                {
                    var options = new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        WriteIndented = true,
                        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    };
                    var json = JsonSerializer.Serialize(m, options);
                    Clipboard.SetText(json);
                    AppendConsole($"[复制] Model JSON ({m.Title}) 已复制到剪贴板");
                }
                catch (Exception ex)
                {
                    _logger?.Warn("model-marketplace", $"clipboard 写入失败: {ex.Message}");
                }
            }
        });
```

**Add `using` statements** (if not present):

```csharp
using System.Text.Encodings.Web;
using System.Text.Json;
```

(`using System.Windows;` for `Clipboard` 应该已存在 — verify by grep `Clipboard.SetText` in the file.)

- [ ] **Step 3: Build to verify no breakage**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug`
Expected: 0 errors. 旧的 `CopyDownloadUrlCommand` 引用全部失效 — **grep 整个 codebase 看有没有遗漏的引用**:

```bash
grep -rn "CopyDownloadUrlCommand" src-wpf/ tests-wpf/
```

如果还有引用 → 全部改 `CopyModelJsonCommand`。(预期:Task 8 XAML 会改 📋 按钮的 Command binding,所以本 step 后 grep 应该无结果。)

- [ ] **Step 4: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/ViewModels/ModelMarketplaceViewModel.cs
git commit -m "feat(marketplace): T52 task 7 — CopyModelJsonCommand (替换 CopyDownloadUrlCommand, 序列化 ModelEntry JSON)"
```

---

## Task 8: `ModelMarketplaceView.xaml` 卡片 📋 按钮 Command + CommandParameter + ToolTip 改造

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Views/ModelMarketplaceView.xaml`

**Interfaces:**
- Consumes: 现有 📋 按钮(`ModelMarketplaceView.xaml:438-444`) 当前绑 `CopyDownloadUrlCommand` + `CommandParameter="{Binding}"` (= ModelVersionEntry row),卡片 Grid 已是 2 列 `* / Auto`(T51 task 6 revert 后,Explore agent 确认 — `MainViewModel.cs:418-446`)
- Produces: 📋 按钮 `Command` → `CopyModelJsonCommand`,`CommandParameter` → `{Binding DataContext, RelativeSource={RelativeSource AncestorType=ItemsControl}}` (= 整张卡片 ModelEntry),`ToolTip` 改文案

**重要更正**: T51 task 6 revert 已经把 Grid 改回 2 列 `* / Auto`(Explore agent 确认 `MainViewModel.cs:420-422`)。本 task 只需要改按钮的 3 个属性(Command / CommandParameter / ToolTip),不需要改 Grid。

- [ ] **Step 1: Read existing 📋 button**

Read `ModelMarketplaceView.xaml:438-444` (around the 📋 button)。

- [ ] **Step 2: Update 📋 button**

旧 (line 438-444):
```xml
                <Button Grid.Column="1" Content="📋"
                        Padding="4,0" Margin="2,0,0,0"
                        VerticalAlignment="Center"
                        ToolTip="复制下载链接到剪贴板"
                        Command="{Binding DataContext.CopyDownloadUrlCommand,
                                  RelativeSource={RelativeSource AncestorType=UserControl}}"
                        CommandParameter="{Binding}" />
```

新:
```xml
                <!-- v1.0.0 T52:复制整张卡片 ModelEntry JSON 到剪贴板 — CommandParameter
                     必须绑 ModelEntry(整张卡片),不是 ModelVersionEntry(行)。
                     RelativeSource AncestorType=ItemsControl 拿外层 ItemsControl 的
                     DataContext(= 当前 ModelEntry),避 T51 R8 同款 DataContext inheritance 陷阱。 -->
                <Button Grid.Column="1" Content="📋"
                        Padding="4,0" Margin="2,0,0,0"
                        VerticalAlignment="Center"
                        ToolTip="复制 Model JSON 到剪贴板(用于「模型下载」菜单粘贴)"
                        Command="{Binding DataContext.CopyModelJsonCommand,
                                  RelativeSource={RelativeSource AncestorType=UserControl}}"
                        CommandParameter="{Binding DataContext,
                                          RelativeSource={RelativeSource AncestorType=ItemsControl}}" />
```

**Critical binding note (per T51 R8 + spec §10 R3)**: `CommandParameter` 必须绑整张卡片的 DataContext (= ModelEntry),不是当前行的 DataContext (= ModelVersionEntry)。`RelativeSource AncestorType=ItemsControl` 找到外层 ItemsControl 的 DataContext = 当前 ModelEntry。绑 `RelativeSource AncestorType=UserControl` 会拿到 ViewModel (没有当前 ModelEntry),绑 `RelativeSource Self` 拿到按钮自己,绑 `{Binding}` (默认 row) 拿到 ModelVersionEntry — 都不对。

- [ ] **Step 3: Build + verify**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug`
Expected: 0 errors。

- [ ] **Step 4: Verify dev app smoke (manual UI check)**

Run: `powershell -File D:\ToolDevelop\ComfyUI\release\_launch_dev.ps1`

肉眼验证:
1. 进模型市场 → 搜索 SDXL → 选一张 CivitAI 模型
2. 卡片点 📋 → 打开剪贴板查看器(Win+V 或第三方)确认含完整 Model JSON(包含 `"source"`, `"source_id"`, `"title"`, `"versions"` 等字段,不只单个 URL)
3. 切到「📥 模型下载」菜单 → 点「从剪贴板粘贴」→ 文本框填充 JSON → 点「导入」 → 进主界面(完整 model info + 3 个版本行)
4. **回归测试**: 旧的 `CopyDownloadUrlCommand` 已删 — 项目里所有引用都被 Task 7 grep + 改完 → 不应该有残留 compile error

- [ ] **Step 5: Commit**

```bash
git add -u src-wpf/ComfyUI.Manager/Views/ModelMarketplaceView.xaml
git commit -m "feat(marketplace): T52 task 8 — 卡片 📋 按钮 CommandParameter 改绑 ModelEntry (复用 T52 CopyModelJsonCommand)"
```

---

## Task 9: Final verification — build + full focused tests + dev app smoke

**Files:** (无新文件) — full-project verification

- [ ] **Step 1: Build 0 errors**

Run:
```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
```
Expected: 0 err. Nullable warnings 必须为 0.

- [ ] **Step 2: Focused tests pass**

Run:
```bash
cd tests-wpf/ComfyUI.Manager.Tests && dotnet test \
  --filter "FullyQualifiedName~DownloadsViewModel|FullyQualifiedName~CopyModelJson|FullyQualifiedName~ModelMarketplace|FullyQualifiedName~DownloadToModels" \
  --no-build
```
Expected: 全部 PASS(spec §8.2: 5 新 + 6 modify + T51 88 既有 = 99 总)。

- [ ] **Step 3: Full marketplace tests no regression**

Run:
```bash
cd tests-wpf/ComfyUI.Manager.Tests && dotnet test \
  --filter "FullyQualifiedName~ModelMarketplaceViewModel|FullyQualifiedName~DownloadsViewModel" \
  --no-build
```
Expected: 全部 PASS(spec §8.2: no regression)。

- [ ] **Step 4: Dev app smoke test**

Run:
```bash
powershell -File D:\ToolDevelop\ComfyUI\release\_launch_dev.ps1
```

肉眼验证完整 UX 流程(spec §8.3 12 步):
1. 启动后,侧栏出现「📥 模型下载」菜单,点击进入空状态
2. 切到「模型市场」,搜索 SDXL,选一张 CivitAI 模型
3. 卡片点 📋 → 复制整个 Model JSON(打开剪贴板查看器确认)
4. 切到「📥 模型下载」菜单 → 文本框空白,错误 Border 隐藏
5. 点 [📋 从剪贴板粘贴] → 文本框自动填充 JSON
6. 点 [导入] → 进入主界面,显示 model info + 3 个版本行(每个 1 个 📥 按钮)
7. 点版本行 📥 → 弹 T51 Dialog(kind 子目录选择,默认 = Stable-Diffusion)
8. 切 kind = LoRA → FinalPathPreview 路径变 `loras/...`
9. 点 📥 下载 → 进度条 + 速度显示
10. 完成后变 ✅ + 「📂 打开所在文件夹」按钮可见
11. 回到「📥 模型下载」菜单,点 [🔄 导入另一个] → 回空状态
12. 错误测试: 粘贴不完整 JSON (`{"source": "CivitAi"}`) → 错误 Border 红框 + 「字段 SourceId 不能为空」

- [ ] **Step 5: Final commit**

确认所有 task 已 ship(8 个 task commit + 1 个 spec commit),git log 完整:

```bash
git log --oneline | head -12
```

Expected output(自下而上):
```
<task 8 commit> feat(marketplace): T52 task 8 — ...
<task 7 commit> feat(marketplace): T52 task 7 — ...
<task 6 commit> feat(downloads): T52 task 6 — ...
<task 5 commit> feat(downloads): T52 task 5 — ...
<task 4 commit> feat(downloads): T52 task 4 — ...
<task 3 commit> feat(downloads): T52 task 3 — ...
<task 2 commit> feat(downloads): T52 task 2 — ...
<task 1 commit> feat(downloads): T52 task 1 — ...
<spec commit> docs(spec): T52 — 模型下载独立入口 design spec
<T51 task 6 revert commit>
<T51 task 6 commit>
```

**不 push** per user 强约束 `feedback_no_publish_without_asking.md`。

---

## Self-Review

**1. Spec coverage:**

| Spec section | Task covering it |
|---|---|
| §1 Context (T51 reuse) | Task 1 (复用 T51 接口) + Task 5 (绑 DownloadVersionCommand) |
| §2.1 空状态 UX | Task 5 (StackPanel 1) |
| §2.2 主界面 UX | Task 5 (StackPanel 2) |
| §2.3 错误 UX | Task 5 (红 Border) |
| §3.1 VM | Task 1 |
| §3.2 View | Task 4 (壳) + Task 5 (3 状态 UI) |
| §3.3 MainVM | Task 2 (enum) + Task 3 (ShowDownloadsCommand + Show method) |
| §3.4 Sidebar | Task 6 (DownloadsButton RadioButton) |
| §3.5 Marketplace | Task 7 (CopyModelJsonCommand) + Task 8 (XAML 改造) |
| §4 JSON 契约 | Task 7 (JsonSerializerOptions: PropertyNameCaseInsensitive + WriteIndented + UnsafeRelaxedJsonEscaping) + Task 1 (反序列化同款 options) |
| §5 错误分类 | Task 1 (TryImportFromText 7 类 if) |
| §6 T51 复用 | Task 1 ctor callback + Task 3 ShowDownloads 注入 `ShowDownloadToModelsDialogAsync` |
| §7 改动文件 | All 8 files covered(3 new + 4 modify + 1 new test) |
| §8 Verification | Task 9 (build + tests + dev smoke 12 步) |
| §10 R1-R5 风险 | Task 1 R1 (clipboard STA 异常静默返空) + Task 7 R2 (JsonSerializerOptions 已存 attr;outter snake_case + nested PascalCase 用 case-insensitive 反序列化兼容) + Task 8 R3 (CommandParameter 用 ItemsControl DataContext) + Task 5 R4 (3 状态 by IsImporting + HasError 双 flag) + Task 1 R5 (不持久化) |

**2. Placeholder scan:** 无 "TBD" / "TODO" / "implement later" — 全部代码块完整(包括 Task 4 placeholder commit 是显式的 design 决策,不是 stub)。

**3. Type consistency:**
- `DownloadsViewModel.{ImportText, ImportedModel, ImportError, IsImporting, HasError}` ↔ View XAML binding paths (Task 1 vs Task 5) ✓
- `DownloadsViewModel.{ImportFromClipboardCommand, ImportFromTextCommand, DownloadVersionCommand, ResetCommand}` ↔ View XAML Command bindings (Task 1 vs Task 5) ✓
- `MainSection.Downloads` ↔ MainWindow.xaml DownloadsButton `SectionEquality ConverterParameter` (Task 2 vs Task 6) ✓
- `MainViewModel.{ShowDownloadsCommand, _downloadsViewModel, _downloadsView, DownloadsViewFactory, ShowDownloads}` (Task 3) — 镜像 `ShowModelsCommand` / `ShowModels` 命名 ✓
- `MainViewModel.ShowDownloadToModelsDialogAsync(ModelEntry, ModelVersionEntry)` (T51 既有) ↔ `DownloadsViewModel` ctor callback (Task 1) ✓
- `ModelMarketplaceViewModel.CopyModelJsonCommand` (Task 7) ↔ View XAML Command (Task 8) ✓
- `ModelEntry` round-trip JSON (Task 7 序列化 outer snake_case + nested PascalCase ↔ Task 1 反序列化 case-insensitive) — 同款 JsonSerializerOptions ✓
- `ModelVersionEntry.{Name, SizeDisplay}` (PascalCase helper property) ↔ XAML `ItemsControl.ItemTemplate` bindings (Task 5) — 用 `SizeDisplay` 而非 raw `SizeBytes` ✓

**4. 单 commit ship:** Task 1-8 每个 task 独立 commit (用 `git add -u <scope>`),Task 9 verify 不 commit(只验不写)。Plan 总 8 task commits + 1 spec commit = 9 commits。符合 `feedback_git_add_u_not_all.md` 约束。

**5. 不在范围:** 多 model / 拖拽 / 持久化 / 自动读 clipboard / 卡片 📥 回绑 / 改 T51 代码 — 全部不在本 plan,符合 spec §11。

**6. Codebase 校准 (Explore agent 验证后):**
- `MainSection` enum 嵌在 `MainViewModel.cs:24-43`,不是独立文件 — Task 2 改对 ✓
- sidebar 在 `MainWindow.xaml` 不是 `SidebarView.xaml`,RadioButton 不是 MenuItem — Task 6 改对 ✓
- `ShowModelsCommand` pattern 在 `MainViewModel.cs:402` + `:598` + `:766-810` — Task 3 镜像对 ✓
- `ModelsButton` 紧邻 `LocalNodesButton`(不是反),`DownloadsButton` 插在两者之间 — Task 6 改对 ✓
- T51 task 6 revert 已把 Grid 改回 2 列,T52 不需改 Grid — Task 8 改对(只改按钮 Command/CommandParameter/ToolTip)✓
- `CopyDownloadUrlCommand` 在 codebase 无 test 覆盖 — Task 7 不改 test 文件 ✓
- `ModelVersionEntry.SizeDisplay` 内置 human-readable formatter — Task 5 用 `SizeDisplay` 而非 `SizeBytes StringFormat` ✓
- `ModelVersionEntry` 无 `[JsonPropertyName]` — Task 1 + Task 7 round-trip 显式用 `PropertyNameCaseInsensitive` ✓

---

**Plan complete and saved to `docs/superpowers/plans/2026-09-18-t52-model-downloads-menu.md`. Two execution options:**

**1. Subagent-Driven (recommended)** - I dispatch a fresh subagent per task, review between tasks, fast iteration

**2. Inline Execution** - Execute tasks in this session using executing-plans, batch execution with checkpoints

**Which approach?**
