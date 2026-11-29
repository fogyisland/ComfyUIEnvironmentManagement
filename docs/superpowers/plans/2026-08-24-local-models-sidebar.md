# 本地模型 (Local Models) Sidebar View Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 新建侧栏第 6 项 "本地模型",列出 `Settings.DefaultModelsDirectory` 中已下载模型,按 ModelKind 分类,仅查看无操作。

**Architecture:** 1 个新 sidebar entry + 1 懒构造 VM (`LocalModelsViewModel`) + 1 UserControl (`LocalModelsView`)。VM 调既有 `ModelFilesystemScanner.Scan()`,按 `SourceId` 合并多版本,顶部 kind chip 单选 filter + 2 列 landscape card grid。

**Tech Stack:** WPF .NET 8 (`net8.0-windows`), xUnit, `Microsoft.Data.Sqlite` 既有依赖,无新包。

**Spec:** [docs/superpowers/specs/2026-08-24-local-models-sidebar-design.md](../specs/2026-08-24-local-models-sidebar-design.md)

## Global Constraints

[Verbatim from spec — every task inherits these]

- v1.0.0 — WPF-only build, no Python service
- .NET 8 self-contained x64
- 中文 UI 文案统一从 `Resources/Strings.resx` 通过 `*Localizable` 类取(本任务无需新增 label)
- View-only — 卡片无 Delete/打开文件夹/查看 env 等操作(spec §3 YAGNI)
- Sidebar 位置:`Workflows` 与 `Templates` 之间(spec §4.2)
- VM 懒构造模式 = 镜像 `MainViewModel.ShowLocalNodes`(spec §6.3)
- Sidebar 启用走 `config/sidebar.inf` (spec §6.5):`LocalModels=1`
- 默认 sort:最新下载时间倒序(spec §3)
- 既有 `ModelFilesystemScanner.Scan` 必须加 `virtual`(spec §8.2)

---

## File Structure

| File | Role |
|------|------|
| `ViewModels/LocalModelsViewModel.cs` | 扫描 + 分组 + filter,公开 `FilteredModels` / `KindChips` / `ActiveChip` / `ReloadCommand` |
| `Views/LocalModelsView.xaml` + `.xaml.cs` | 顶部 chip strip + 2 列卡片 grid + empty state |
| `Services/ModelFilesystemScanner.cs` | **仅** Scan 方法加 `virtual`(供测试 override) |
| `ViewModels/MainViewModel.cs` | `enum MainSection` 加 `LocalModels` + `ShowLocalModels()` 懒构造 |
| `MainWindow.xaml` | 加 `LocalModelsButton` RadioButton (Workflows/Templates 之间) |
| `App.xaml.cs` | `ApplySidebarInf` 加 `ApplyButton` 调用 |
| `config/sidebar.inf` | 加 `LocalModels=1` |
| `tests-wpf/.../ViewModels/LocalModelsViewModelTests.cs` | 8 测试 + FakeScanner |

---

## Task Boundaries

| Task | Deliverable | Testable as |
|------|------------|-------------|
| 1 | VM + 8 unit tests + `virtual` on Scan | `dotnet test --filter LocalModelsViewModelTests` 全绿 |
| 2 | View XAML + .xaml.cs | `dotnet build` 成功 + 既有 XAML load 测试通过 |
| 3 | Sidebar wiring(MainSection + MainWindow + sidebar.inf + ApplySidebarInf + ShowLocalModels) | dev 启动 → sidebar 出现 "本地模型" → 点击切到 view |
| 4 | 集成测试 + GUI smoke + commit | full suite 1831± 通过 + 视觉确认 |

每个 task 一个独立 commit。

---

### Task 1: LocalModelsViewModel + unit tests

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/ModelFilesystemScanner.cs` (L22 — 给 `Scan` 加 `virtual`)
- Create: `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`
- Create: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelTests.cs`

**Interfaces (consumed by Task 2/3):**
- `public sealed class LocalModelsViewModel`
- `public System.Collections.ObjectModel.ObservableCollection<LocalModelCard> FilteredModels { get; }`
- `public System.Collections.ObjectModel.ObservableCollection<KindChip> KindChips { get; }` — 索引 0 永远是 "全部" chip (`Kind = null`)
- `public KindChip ActiveChip { get; set; }` — 默认 KindChips[0],setter 触发 `ApplyFilter()` + `OnPropertyChanged(nameof(ActiveChip))`
- `public bool IsBusy { get; }` — 扫描中
- `public string? EmptyMessage { get; }` — `null` = 不显 empty state;非 null = 显示灰色 empty card
- `public System.Windows.Input.ICommand ReloadCommand { get; }`
- `public void Initialize()` — 构造后异步扫描(不 await,fire-and-forget);ctor 不立刻扫描,让测试同步可控
- `public sealed record LocalModelCard(string Title, ModelKind Kind, ModelSourceKind Source, int VersionCount, DateTimeOffset? LatestDownloadedAt, string? SourceUrl)`
- `public sealed record KindChip(ModelKind? Kind, string Display, int Count)`

- [ ] **Step 1: 给 ModelFilesystemScanner.Scan 加 `virtual`**

Edit `src-wpf/ComfyUI.Manager/Services/ModelFilesystemScanner.cs:22`:

```csharp
public virtual IReadOnlyList<DownloadedModel> Scan(string modelsDir)
```

保留其他行不变。

- [ ] **Step 2: 写失败的 VM 测试 — empty/empty state**

Create `tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelTests.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

public sealed class LocalModelsViewModelTests
{
    private static Settings SettingsWith(string modelsDir) => new() { DefaultModelsDirectory = modelsDir };

    [Fact]
    public void Initialize_EmptySettings_ShowsUnconfiguredMessage()
    {
        var vm = new LocalModelsViewModel(new Settings(), new FakeScanner());
        vm.Initialize();

        Assert.Equal("未配置 Models 目录 — 请在设置中配置", vm.EmptyMessage);
        Assert.Empty(vm.FilteredModels);
    }

    [Fact]
    public void Initialize_EmptyDirectory_ShowsNoModelsMessage()
    {
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\nonexistent"), new FakeScanner());
        vm.Initialize();

        Assert.Equal("暂无已下载模型", vm.EmptyMessage);
        Assert.Empty(vm.FilteredModels);
    }
}
```

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests --filter "FullyQualifiedName~LocalModelsViewModelTests.Initialize_EmptySettings_ShowsUnconfiguredMessage" --no-restore -nologo`
Expected: FAIL with "LocalModelsViewModel 类型或命名空间不存在"

- [ ] **Step 3: 写 LocalModelsViewModel 最小骨架 — 让上述 2 测试通过**

Create `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.ViewModels;

/// <summary>v1.0.0:本地模型视图模型。扫 <c>Settings.DefaultModelsDirectory</c>,
/// 按 <c>SourceId</c> 合并多版本,顶部 kind chip filter + 2 列卡片。View-only。</summary>
public sealed class LocalModelsViewModel : System.ComponentModel.INotifyPropertyChanged
{
    private readonly Settings _settings;
    private readonly ModelFilesystemScanner _scanner;
    private readonly AppLogger? _logger;
    private readonly RelayCommand _reloadCommand;
    private List<LocalModelCard> _allCards = new();

    public ObservableCollection<LocalModelCard> FilteredModels { get; } = new();
    public ObservableCollection<KindChip> KindChips { get; } = new();
    public string? EmptyMessage { get; private set; }
    public bool IsBusy { get; private set; }

    public ICommand ReloadCommand => _reloadCommand;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private KindChip? _activeChip;
    public KindChip? ActiveChip
    {
        get => _activeChip;
        set
        {
            _activeChip = value;
            PropertyChanged?.Invoke(this, new(nameof(ActiveChip)));
            ApplyFilter();
        }
    }

    public LocalModelsViewModel(Settings settings, ModelFilesystemScanner scanner, AppLogger? logger = null)
    {
        _settings = settings;
        _scanner = scanner;
        _logger = logger;
        _reloadCommand = new RelayCommand(_ => ReloadAsync(), _ => !IsBusy);
    }

    public void Initialize() => ReloadAsync();

    public async Task ReloadAsync()
    {
        IsBusy = true;
        PropertyChanged?.Invoke(this, new(nameof(IsBusy)));
        _reloadCommand.RaiseCanExecuteChanged();

        var dir = _settings.DefaultModelsDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            EmptyMessage = "未配置 Models 目录 — 请在设置中配置";
            _allCards = new();
        }
        else
        {
            IReadOnlyList<DownloadedModel> raw;
            try
            {
                raw = await Task.Run(() => _scanner.Scan(dir)).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger?.Warn("local-models", $"scan failed: {ex.Message}");
                raw = Array.Empty<DownloadedModel>();
            }
            _allCards = GroupToCards(raw);
            EmptyMessage = _allCards.Count == 0 ? "暂无已下载模型" : null;
        }

        RebuildKindChips();
        ActiveChip = KindChips[0];   // "全部" chip
        ApplyFilter();

        IsBusy = false;
        PropertyChanged?.Invoke(this, new(nameof(IsBusy)));
        PropertyChanged?.Invoke(this, new(nameof(EmptyMessage)));
        _reloadCommand.RaiseCanExecuteChanged();
    }

    private static List<LocalModelCard> GroupToCards(IReadOnlyList<DownloadedModel> raw)
    {
        return raw
            .GroupBy(d => d.SourceId)
            .Select(g =>
            {
                var first = g.First();
                var latest = g.Max(d => d.DownloadedAt);
                return new LocalModelCard(
                    Title: first.Title,
                    Kind: first.Kind,
                    Source: first.Source,
                    VersionCount: g.Count(),
                    LatestDownloadedAt: latest,
                    SourceUrl: null);
            })
            .OrderByDescending(c => c.LatestDownloadedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private void RebuildKindChips()
    {
        KindChips.Clear();
        KindChips.Add(new KindChip(null, "全部", _allCards.Count));
        var byKind = _allCards.GroupBy(c => c.Kind).OrderBy(g => g.Key.ToString());
        foreach (var g in byKind)
        {
            KindChips.Add(new KindChip(g.Key, g.Key.ToString(), g.Count()));
        }
    }

    private void ApplyFilter()
    {
        FilteredModels.Clear();
        var src = _activeChip?.Kind is null
            ? _allCards
            : _allCards.Where(c => c.Kind == _activeChip!.Kind).ToList();
        foreach (var c in src) FilteredModels.Add(c);
    }
}

public sealed record LocalModelCard(
    string Title,
    ModelKind Kind,
    ModelSourceKind Source,
    int VersionCount,
    DateTimeOffset? LatestDownloadedAt,
    string? SourceUrl);

public sealed record KindChip(ModelKind? Kind, string Display, int Count);
```

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests --filter "FullyQualifiedName~LocalModelsViewModelTests" --no-restore -nologo`
Expected: 2 tests PASS

- [ ] **Step 4: 加测试 — 扫描数据 → cards + kind chips**

Append to test class:

```csharp
[Fact]
public void Initialize_ThreeModels_BuildsThreeCardsAndFourKindChips()
{
    var fake = new FakeScanner
    {
        Entries = new List<DownloadedModel>
        {
            new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.CivitAi, SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTimeOffset.Now.AddDays(-3) },
            new() { Title = "m2", Kind = ModelKind.Lora, Source = ModelSourceKind.CivitAi, SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTimeOffset.Now.AddDays(-2) },
            new() { Title = "m3", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.HuggingFace, SourceId = "3", SourceVersionId = "v3", DownloadedAt = DateTimeOffset.Now.AddDays(-1) },
        }
    };
    var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
    vm.Initialize();

    Assert.Equal(3, vm.FilteredModels.Count);
    Assert.Null(vm.EmptyMessage);
    Assert.Equal(4, vm.KindChips.Count);   // 全部 + Checkpoint(2) + Lora(1)
    Assert.Equal("全部", vm.KindChips[0].Display);
    Assert.Null(vm.KindChips[0].Kind);
    Assert.Equal(2, vm.KindChips[1].Count);  // Checkpoint
    Assert.Equal(1, vm.KindChips[2].Count);  // Lora
}

[Fact]
public void Initialize_TwoVersionsSameSourceId_GroupsIntoOneCard()
{
    var fake = new FakeScanner
    {
        Entries = new List<DownloadedModel>
        {
            new() { Title = "shared", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.CivitAi, SourceId = "42", SourceVersionId = "v1", DownloadedAt = DateTimeOffset.Now.AddDays(-5) },
            new() { Title = "shared", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.CivitAi, SourceId = "42", SourceVersionId = "v2", DownloadedAt = DateTimeOffset.Now.AddDays(-1) },
        }
    };
    var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
    vm.Initialize();

    Assert.Single(vm.FilteredModels);
    Assert.Equal(2, vm.FilteredModels[0].VersionCount);
    Assert.Equal(vm.FilteredModels[0].LatestDownloadedAt, fake.Entries[1].DownloadedAt);  // 最新 = 最新 version
}
```

Run: tests 4 PASS

- [ ] **Step 5: 加测试 — kind chip filter**

Append:

```csharp
[Fact]
public void ActiveChip_ChangedToLora_FiltersToLoraOnly()
{
    var fake = new FakeScanner
    {
        Entries = new List<DownloadedModel>
        {
            new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.CivitAi, SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTimeOffset.Now },
            new() { Title = "m2", Kind = ModelKind.Lora, Source = ModelSourceKind.CivitAi, SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTimeOffset.Now },
        }
    };
    var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
    vm.Initialize();

    var loraChip = vm.KindChips.Single(c => c.Kind == ModelKind.Lora);
    vm.ActiveChip = loraChip;

    Assert.Single(vm.FilteredModels);
    Assert.Equal(ModelKind.Lora, vm.FilteredModels[0].Kind);
}

[Fact]
public void ActiveChip_BackToAll_RestoresFullList()
{
    var fake = new FakeScanner
    {
        Entries = new List<DownloadedModel>
        {
            new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.CivitAi, SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTimeOffset.Now },
            new() { Title = "m2", Kind = ModelKind.Lora, Source = ModelSourceKind.CivitAi, SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTimeOffset.Now },
        }
    };
    var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
    vm.Initialize();
    vm.ActiveChip = vm.KindChips.Single(c => c.Kind == ModelKind.Lora);
    vm.ActiveChip = vm.KindChips[0];   // 全部

    Assert.Equal(2, vm.FilteredModels.Count);
}
```

Run: tests 6 PASS

- [ ] **Step 6: 加测试 — Reload 重扫重置 filter**

Append:

```csharp
[Fact]
public void ReloadAsync_RerunsScanAndResetsActiveChipToAll()
{
    var fake = new FakeScanner
    {
        Entries = new List<DownloadedModel>
        {
            new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.CivitAi, SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTimeOffset.Now },
        }
    };
    var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
    vm.Initialize();
    vm.ActiveChip = vm.KindChips[0];   // 全部
    fake.Entries = new List<DownloadedModel>
    {
        new() { Title = "m2", Kind = ModelKind.Lora, Source = ModelSourceKind.CivitAi, SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTimeOffset.Now },
    };

    vm.ReloadAsync().GetAwaiter().GetResult();

    Assert.Single(vm.FilteredModels);
    Assert.Equal(ModelKind.Lora, vm.FilteredModels[0].Kind);
    Assert.Equal("全部", vm.ActiveChip!.Display);
}

[Fact]
public void ReloadAsync_ScannerThrows_EmptyStateAndNoCrash()
{
    var fake = new FakeScanner { Throw = new InvalidOperationException("disk fail") };
    var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
    vm.Initialize();

    Assert.Empty(vm.FilteredModels);
    Assert.Equal("暂无已下载模型", vm.EmptyMessage);
}
```

Run: tests 8 PASS

- [ ] **Step 7: 加测试 — sort 默认最新下载时间倒序**

Append:

```csharp
[Fact]
public void Initialize_OrdersByLatestDownloadedAtDescending()
{
    var fake = new FakeScanner
    {
        Entries = new List<DownloadedModel>
        {
            new() { Title = "old", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.CivitAi, SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTimeOffset.Now.AddDays(-30) },
            new() { Title = "newest", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.CivitAi, SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTimeOffset.Now.AddDays(-1) },
            new() { Title = "mid", Kind = ModelKind.Checkpoint, Source = ModelSourceKind.CivitAi, SourceId = "3", SourceVersionId = "v3", DownloadedAt = DateTimeOffset.Now.AddDays(-7) },
        }
    };
    var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
    vm.Initialize();

    Assert.Equal("newest", vm.FilteredModels[0].Title);
    Assert.Equal("mid", vm.FilteredModels[1].Title);
    Assert.Equal("old", vm.FilteredModels[2].Title);
}
```

Run: tests 9 PASS

- [ ] **Step 8: 加 FakeScanner 测试辅助类**

Append at end of test file (inside namespace, outside test class):

```csharp
internal sealed class FakeScanner : ModelFilesystemScanner
{
    public IReadOnlyList<DownloadedModel> Entries { get; set; } = Array.Empty<DownloadedModel>();
    public Exception? Throw { get; set; }

    public override IReadOnlyList<DownloadedModel> Scan(string modelsDir)
    {
        if (Throw is not null) throw Throw;
        return Entries;
    }
}
```

Run: `dotnet test --filter "FullyQualifiedName~LocalModelsViewModelTests"` — 9 tests PASS

- [ ] **Step 9: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/ModelFilesystemScanner.cs src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelTests.cs
git commit -m "feat(v1.0.0): LocalModelsViewModel + 9 unit tests (T1 of 本地模型 sidebar)"
```

---

### Task 2: LocalModelsView XAML + code-behind

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`
- Create: `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml.cs`

**Interfaces (consumed by Task 3):**
- `public sealed partial class LocalModelsView : System.Windows.Controls.UserControl`
- 无 ctor 参数 — DataContext 由 MainViewModel 在 ShowLocalModels() 中赋值

**参考**: 跟 `Views/WorkflowMarketplaceView.xaml` 同款布局(top toolbar → 2-col grid → 底部 empty state placeholder),但用 `ItemsControl` + `WrapPanel` (1 行 2 个) 而不是 `ListView`。

- [ ] **Step 1: 写 LocalModelsView.xaml**

Create `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`:

```xml
<UserControl x:Class="ComfyUI.Manager.Views.LocalModelsView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:vm="clr-namespace:ComfyUI.Manager.ViewModels"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             mc:Ignorable="d"
             d:DataContext="{d:DesignInstance Type=vm:LocalModelsViewModel}"
             Background="{DynamicResource BackgroundBrush}">
    <Grid Margin="16">
        <Grid.RowDefinitions>
            <RowDefinition Height="Auto" />
            <RowDefinition Height="*" />
        </Grid.RowDefinitions>

        <!-- ============ 顶部 toolbar + kind filter strip ============ -->
        <Border Grid.Row="0" Padding="12" Margin="0,0,0,12"
                Background="{DynamicResource SurfaceBrush}" CornerRadius="6">
            <DockPanel>
                <Button DockPanel.Dock="Right" Content="🔄 刷新"
                        Command="{Binding ReloadCommand}"
                        Style="{StaticResource MaterialButton}" MinWidth="80" />
                <TextBlock Text="本地模型" FontSize="16" FontWeight="Bold"
                           VerticalAlignment="Center" Margin="0,0,12,0" />
                <ItemsControl ItemsSource="{Binding KindChips, Mode=OneWay}">
                    <ItemsControl.ItemsPanel>
                        <ItemsPanelTemplate>
                            <StackPanel Orientation="Horizontal" />
                        </ItemsPanelTemplate>
                    </ItemsControl.ItemsPanel>
                    <ItemsControl.ItemTemplate>
                        <DataTemplate>
                            <RadioButton GroupName="KindFilter"
                                         Content="{Binding Display, Mode=OneWay}"
                                         Tag="{Binding}"
                                         Margin="0,0,6,0"
                                         IsChecked="{Binding DataContext.ActiveChip, RelativeSource={RelativeSource AncestorType=UserControl}, Converter={StaticResource EqualityToBool}, ConverterParameter={Binding}}"
                                         Style="{StaticResource KindChipRadioStyle}" />
                        </DataTemplate>
                    </ItemsControl.ItemTemplate>
                </ItemsControl>
            </DockPanel>
        </Border>

        <!-- ============ Loading / Empty / Cards ============ -->
        <Grid Grid.Row="1">
            <TextBlock Text="加载中..."
                       Foreground="Gray" HorizontalAlignment="Center" VerticalAlignment="Center"
                       Visibility="{Binding IsBusy, Converter={StaticResource BoolToVisibility}}" />

            <Border Background="{DynamicResource SurfaceBrush}" CornerRadius="6"
                    Padding="20"
                    Visibility="{Binding EmptyMessage, Converter={StaticResource NullToVisibility}, ConverterParameter=invert}">
                <StackPanel HorizontalAlignment="Center" VerticalAlignment="Center">
                    <TextBlock Text="📦" FontSize="48" HorizontalAlignment="Center" Foreground="Gray" />
                    <TextBlock Text="{Binding EmptyMessage, Mode=OneWay}"
                               FontSize="14" Foreground="Gray"
                               HorizontalAlignment="Center" Margin="0,12,0,0" />
                </StackPanel>
            </Border>

            <ScrollViewer VerticalScrollBarVisibility="Auto"
                          Visibility="{Binding EmptyMessage, Converter={StaticResource NullToVisibility}}">
                <ItemsControl ItemsSource="{Binding FilteredModels, Mode=OneWay}">
                    <ItemsControl.ItemsPanel>
                        <ItemsPanelTemplate>
                            <WrapPanel Orientation="Horizontal" />
                        </ItemsPanelTemplate>
                    </ItemsControl.ItemsPanel>
                    <ItemsControl.ItemTemplate>
                        <DataTemplate>
                            <Border Width="540" Height="220" Margin="0,0,12,12"
                                    Background="{DynamicResource SurfaceBrush}"
                                    CornerRadius="6" Padding="16">
                                <Grid>
                                    <Grid.ColumnDefinitions>
                                        <ColumnDefinition Width="Auto" />
                                        <ColumnDefinition Width="*" />
                                    </Grid.ColumnDefinitions>

                                    <!-- 左:kind badge -->
                                    <Border Grid.Column="0"
                                            Background="{DynamicResource PrimaryBrush}"
                                            CornerRadius="4" Padding="10,4"
                                            VerticalAlignment="Top">
                                        <TextBlock Text="{Binding Kind, Mode=OneWay}"
                                                   Foreground="{DynamicResource OnPrimaryBrush}"
                                                   FontWeight="Bold" FontSize="11" />
                                    </Border>

                                    <!-- 右:title + meta -->
                                    <StackPanel Grid.Column="1" Margin="12,0,0,0">
                                        <TextBlock Text="{Binding Title, Mode=OneWay}"
                                                   FontSize="15" FontWeight="Bold"
                                                   TextWrapping="Wrap" MaxHeight="44" />
                                        <TextBlock Foreground="Gray" FontSize="11" Margin="0,4,0,0">
                                            <Run Text="📦 " />
                                            <Run Text="{Binding VersionCount, Mode=OneWay}" />
                                            <Run Text=" 个版本" />
                                        </TextBlock>
                                        <TextBlock Foreground="Gray" FontSize="11" Margin="0,2,0,0">
                                            <Run Text="🌐 " />
                                            <Run Text="{Binding Source, Mode=OneWay}" />
                                        </TextBlock>
                                        <TextBlock Foreground="Gray" FontSize="11" Margin="0,2,0,0">
                                            <Run Text="📅 " />
                                            <Run Text="{Binding LatestDownloadedAt, Mode=OneWay, StringFormat='{}{0:yyyy-MM-dd}', TargetNullValue='—'}" />
                                        </TextBlock>
                                    </StackPanel>
                                </Grid>
                            </Border>
                        </DataTemplate>
                    </ItemsControl.ItemTemplate>
                </ItemsControl>
            </ScrollViewer>
        </Grid>
    </Grid>
</UserControl>
```

**Converters required** (assume existing in `App.xaml` resources):
- `EqualityToBool` — value equality → bool;exists in project (used by Template Management similar radio binding). If not, see Step 1a.
- `BoolToVisibility` — standard project converter
- `NullToVisibility` — standard project converter (with `ConverterParameter=invert` for "show when NOT null")

- [ ] **Step 1a: 检查 converters 存在**

Grep `EqualityToBool` and `NullToVisibility` in `src-wpf/ComfyUI.Manager/`. If `EqualityToBool` missing, add to `Resources/Converters/` and register in `App.xaml`. Do NOT spend more than 5 min on this — if missing, fall back to using `IsChecked="{Binding ...}"` with a code-behind `Tag`-based setter (see Note in Step 2).

- [ ] **Step 2: 写 LocalModelsView.xaml.cs**

Create `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml.cs`:

```csharp
using System.Windows.Controls;

namespace ComfyUI.Manager.Views;

public sealed partial class LocalModelsView : UserControl
{
    public LocalModelsView()
    {
        InitializeComponent();
    }
}
```

- [ ] **Step 3: 检查 `KindChipRadioStyle` 存在**

Grep `KindChipRadioStyle` in `src-wpf/ComfyUI.Manager/Resources/Theme.xaml` and `Resources/Styles.xaml`. If absent, define a minimal style in this XAML's `<UserControl.Resources>`:

```xml
<UserControl.Resources>
    <Style x:Key="KindChipRadioStyle" TargetType="RadioButton">
        <Setter Property="Background" Value="Transparent" />
        <Setter Property="Foreground" Value="{DynamicResource OnSurfaceBrush}" />
        <Setter Property="Padding" Value="10,4" />
        <Setter Property="Cursor" Value="Hand" />
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="RadioButton">
                    <Border x:Name="Bd" Background="{TemplateBinding Background}"
                            CornerRadius="12" Padding="{TemplateBinding Padding}">
                        <ContentPresenter />
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="{DynamicResource SurfaceVariantBrush}" />
                        </Trigger>
                        <Trigger Property="IsChecked" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="{DynamicResource PrimaryBrush}" />
                            <Setter Property="Foreground" Value="{DynamicResource OnPrimaryBrush}" />
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
</UserControl.Resources>
```

Insert at top of `LocalModelsView.xaml` after the opening `<UserControl ...>` tag.

- [ ] **Step 4: Build**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug -nologo`
Expected: 0 errors. Warnings OK if pre-existing.

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml.cs
git commit -m "feat(v1.0.0): LocalModelsView XAML + code-behind (T2 of 本地模型 sidebar)"
```

---

### Task 3: Sidebar wiring (enum + RadioButton + sidebar.inf + ApplySidebarInf + ShowLocalModels)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`
- Modify: `src-wpf/ComfyUI.Manager/MainWindow.xaml`
- Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs`
- Modify: `config/sidebar.inf`

**Interfaces (consumed by Task 4 verification):**
- `MainSection` enum value `LocalModels`(位置: Workflows 与 Templates 之间)
- `MainViewModel.ShowLocalModels()` 私有方法(同 `ShowLocalNodes` 模式)
- `MainWindow.xaml` 含 `<RadioButton x:Name="LocalModelsButton" ... />`
- `App.xaml.cs ApplySidebarInf` 含 `ApplyButton(main, "LocalModelsButton", MainSection.LocalModels)`
- `config/sidebar.inf` 含 `LocalModels=1`

- [ ] **Step 1: MainSection enum 加 `LocalModels`**

Edit `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs:22-37`. After `Workflows,` and before `Templates,` add:

```csharp
    // v1.0.0: 本地模型 — 已下载模型的纯查看页面,Kind 分类。
    LocalModels,
```

(注释按文件现有风格写)

- [ ] **Step 2: MainViewModel 加 fields + ShowLocalModels 方法**

在 `MainViewModel.cs` 类里找 `_workflowMarketplaceViewModel`/`_workflowMarketplaceView` 字段声明附近,加:

```csharp
    private LocalModelsViewModel? _localModelsViewModel;
    private LocalModelsView? _localModelsView;
```

加方法:

```csharp
    // v1.0.0:本地模型页 — 侧栏新 entry "本地模型"。懒构造 LocalModelsViewModel,
    // 复用 ModelFilesystemScanner(settings.DefaultModelsDirectory 扫描)。
    // 切走再回来复用同一份 VM 保留 sort/filter/滚动位置。
    private void ShowLocalModels()
    {
        CurrentSection = MainSection.LocalModels;
        if (_localModelsViewModel is null)
        {
            _localModelsViewModel = new LocalModelsViewModel(_settings, _modelScanner, _logger);
            _localModelsView = new LocalModelsView { DataContext = _localModelsViewModel };
            _localModelsViewModel.Initialize();
        }
        CurrentView = _localModelsView;
    }
```

注意: `_modelScanner` 字段已存在于 MainViewModel 吗? 若不存在,需先注入或懒构造 `new ModelFilesystemScanner(_logger)`.

Grep `_modelScanner` in `MainViewModel.cs` first. If absent, in ctor or `ShowLocalModels` use `new ModelFilesystemScanner(_logger)` directly (cheapest — no shared state).

- [ ] **Step 3: MainViewModel 命令绑定 — LocalModelsButton.Click → ShowLocalModels**

Find the existing command binding for `WorkflowsButton` or `TemplatesButton` in `MainWindow.xaml.cs` (Command pattern via `ShowWorkflowsCommand`/`ShowTemplateManagementCommand`). Mirror exactly for `LocalModelsButton`. Typical pattern:

- `MainWindow.xaml`: `<RadioButton x:Name="LocalModelsButton" Command="{Binding ShowLocalModelsCommand}" ... />`
- `MainViewModel.cs`: 加 `ShowLocalModelsCommand` (RelayCommand)

如果 sidebar 用的是 `RadioButton.Checked` 直接绑 handler 而非 Command,follow the same pattern as WorkflowsButton.

- [ ] **Step 4: MainWindow.xaml 加 LocalModelsButton RadioButton**

Insert between `WorkflowsButton` and `TemplatesButton`. Mirror the existing pattern (use same `SidebarRadioButtonStyle`, same Margin, same x:Name, same Command binding or Checked handler as the other buttons).

- [ ] **Step 5: App.xaml.cs ApplySidebarInf 加调用**

Edit `src-wpf/ComfyUI.Manager/App.xaml.cs` around line 510-512 (between `ApplyButton(main, "WorkflowsButton", ...)` and `ApplyButton(main, "TemplatesButton", ...)`):

```csharp
        ApplyButton(main, "LocalModelsButton", MainSection.LocalModels);
```

- [ ] **Step 6: config/sidebar.inf 加 LocalModels=1**

Edit `config/sidebar.inf`, insert after `Workflows=0` and before `Templates=1`:

```
LocalModels=1
```

- [ ] **Step 7: Build**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug -nologo`
Expected: 0 errors.

- [ ] **Step 8: Commit**

```bash
git add src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs src-wpf/ComfyUI.Manager/MainWindow.xaml src-wpf/ComfyUI.Manager/App.xaml.cs config/sidebar.inf
git commit -m "feat(v1.0.0): wire 本地模型 sidebar entry (T3 of 本地模型 sidebar)"
```

---

### Task 4: Full test suite + GUI smoke + final commit (if needed)

**Files:** none expected — verification only

- [ ] **Step 1: Run full test suite**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -nologo --logger "console;verbosity=minimal"`
Expected: 1839+ PASS (1831 baseline + 9 new LocalModels tests — 1 possibly +1 XAML load smoke) / ≤ 3 FAIL pre-existing flaky / 6 SKIP

- [ ] **Step 2: Launch dev exe + GUI smoke**

```bash
taskkill /F /IM ComfyUI.Manager.exe /T   # kill any running instance
src-wpf/ComfyUI.Manager/bin/Debug/net8.0-windows/ComfyUI.Manager.exe &
sleep 4
# Use existing _shot_dashboard_nav.ps1 (or similar) to navigate to 本地模型
powershell -ExecutionPolicy Bypass -File tools/_shot_local_models.ps1
# Inspect screenshot
```

Verify:
- Sidebar has "本地模型" entry between "工作流库" and "模板管理"
- Click → grid shows cards (or empty state if no models)
- Kind filter chips at top
- No crash in app-stderr / Logs/

- [ ] **Step 3: If smoke fails, fix or document**

If issues:
- Card layout broken → adjust XAML
- Filter not working → recheck converter binding
- Empty state wrong → recheck EmptyMessage logic

Fix in same commit chain. Do not start a new feature.

- [ ] **Step 4: Final commit (if Step 3 made changes)**

```bash
git add <changed-files>
git commit -m "fix(v1.0.0): 本地模型 sidebar GUI smoke fixes"
```

If no changes, skip this step.

---

## Self-Review Notes

- Spec §1-3 → Task 1 (VM + tests covers spec)
- Spec §4 UX → Task 2 (XAML matches layout)
- Spec §5 architecture → Tasks 1 (VM grouping + ICollectionView-ish via FilteredModels) + 2 (View binds to FilteredModels)
- Spec §6 sidebar wiring → Task 3 (enum + RadioButton + sidebar.inf + App.xaml.cs + MainViewModel)
- Spec §7 error handling → Task 1 Step 3 (EmptyMessage 2-case split) + Step 6 (scanner throw)
- Spec §8 testing → Task 1 (9 unit tests) + Task 2 step 1a/3 (XAML convertes + style verification)
- Spec §9 files → Tasks 1-3 explicit file lists

Type consistency:
- `KindChip.Kind` = `ModelKind?` — defined in Task 1, used in Task 2 binding
- `LocalModelCard.Kind` = `ModelKind` — same
- `ActiveChip` = `KindChip?` — same
- `KindChips[0]` is "全部" (Kind=null) — used in Task 1 tests + Task 2 binding's "all" radio

Placeholder check: No "TBD" / "TODO" / vague steps. Each code block is verbatim implementable.

Ambiguity check:
- "default sort" → Task 1 step 3 GroupToCards uses OrderByDescending on LatestDownloadedAt ✓
- "sidebar position" → Task 3 step 4 explicit insert location ✓
- "active kind filter persistence" → explicitly NOT done per spec §3 ✓
- "icon" / "kind badge color" → spec §4.1 says "color per kind" — implementation uses PrimaryBrush for all badges (YAGNI per-kind palette). If user wants per-kind colors in follow-up, add a converter. Document this as a deliberate simplification in the commit message.