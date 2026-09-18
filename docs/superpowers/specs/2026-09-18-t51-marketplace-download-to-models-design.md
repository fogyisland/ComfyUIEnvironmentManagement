# T51 — 模型市场「下载到 Models」入口

**Status**: SHIP-READY
**Date**: 2026-09-18
**Author**: Claude (brainstorming + spec)
**Branch target**: `main`(no push per user 强约束 `feedback_no_publish_without_asking.md`)

---

## 1. Context

**用户原话**(2026-09-18):
> 参考 H:\Swarm\SwarmUI 增加 sidebar 下载模型,看下 swarm 如何下载模型和提取版本,并且下载到对应的目录中

**SwarmUI 参考要点**(from `H:\Swarm\SwarmUI\src\wwwroot\js\genpage\utiltab.js` + `WebAPI\ModelsAPI.cs`):
- UI 在 Util tab 提供 `URL → 解析 CivitAI/HF 元数据 → 类型/版本/文件选择 → 目标子文件夹 → 下载`
- URL 解析走 server-side API proxy(不本地推断版本字符串)
- 7 个 kind × 子文件夹路由(`Stable-Diffusion/LoRA/VAE/...`),用户在 Folder 下拉里选已有子文件夹
- `DoModelDownloadWS` WebSocket 推送 `overall_percent / current_percent / per_second`
- `<name>.download.tmp` → 原子改名 → `<name>.swarm.json` sidecar

**我们的现状**(v1.0.0.x T50 后):
- ✅ **完整下载基础设施**:`ModelDownloader.cs`(v0.6.20)带 atomic rename + sidecar + IProgress + GB 级 streaming
- ✅ **Kind → 子目录映射**:`ModelKindExtensions.ToComfyUiSubfolder()` — `Checkpoint→checkpoints / LORA→loras / VAE→vae / ...`
- ✅ **7 个 kind 枚举**:`ModelKind` enum(Unknown/Checkpoint/LORA/VAE/Controlnet/TextualInversion/Upscaler/Hypernetwork/Diffusers/Other)
- ✅ **路径模板**:`<modelsDir>/<kind-subfolder>/<model-slug>-<id8>/<version-slug>-<vid8>/<file>`(per-version 子目录,collision-free)
- ✅ **Settings**:`Settings.DefaultModelsDirectory` 已是模型下载目标目录 SSoT
- ✅ **Nodelist 入口**(T43f-h 系列):节点市场已成熟,模型市场有 `ModelMarketplaceView` 但**没有"粘贴 URL 下载"入口**

**用户决策**(AskUserQuestion 已确认):
1. 方案 A(新建 sidebar Model Downloader tab)/ B(模型市场加按钮+弹 dialog)/ C(Dashboard URL 框跳转):**选 B**(2026-09-18)
2. Dialog 默认选中 kind:**只选 model.kind 一项**(2026-09-18)
3. 下载进行中:**Dialog 变进度条 + 完成后"打开所在文件夹"**(2026-09-18)
4. 下载失败:**Dialog 显示错误 + "重试"按钮,.partial 不删**(2026-09-18)

## 2. Goal

模型市场(`ModelMarketplaceView`)每张卡片加 **`📥 下载到 Models` 按钮**(放在 `📋 复制链接` 按钮旁边)。点击弹 `DownloadToModelsDialog`,用户**选定 kind** 后调现有 `ModelDownloader.DownloadAsync` 把模型下载到 `Settings.DefaultModelsDirectory/<kind-subfolder>/...`。

**镜像 SwarmUI 的核心 hack**:不引入 URL 解析逻辑,**复用现有 marketplace 搜索结果作为元数据**——ModelEntry 已经有 Kind/Title/Versions/Files 全部信息。SwarmUI 走 API 解析,我们走本地已搜索到的 entry。

**YAGNI 边界**:
- ❌ 不做 sidebar 新项(用户没要求)
- ❌ 不粘贴 URL(走 marketplace 搜索结果)
- ❌ 不批量下载(一次一张卡片)
- ❌ 不下载附属文件(VAE/Text Encoder)— 过滤 Files 数组里 type=VAE/TextEncoder 的
- ⚠️ 给 `ModelDownloader.DownloadAsync` 加一个**可选 `kindOverride: ModelKind? = null` 参数**(2 行代码改动,向后兼容)— 因为现有下载逻辑写死 `version.Parent.Kind.ToComfyUiSubfolder()`,dialog 需要按用户选定 kind 重写路径(详细见 §4.3 方案 2)

## 3. Architecture

### 3.1 文件改动表

| 类别 | 路径 | 状态 | 用途 |
|---|---|---|---|
| 新 ViewModel | `src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs` | new | Dialog 状态机:Kind 列表 + SelectedKind + IsDownloading + ProgressPercent + ErrorMessage + 6 个命令 |
| 新 View | `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml(.cs)` | new | `Window` 类(跟 `ConfirmDialog` 同款)— Dialog 内容布局(模态阻塞) |
| 新 POCO | `src-wpf/ComfyUI.Manager/Models/ModelKindOption.cs` | new | 7 个 kind 标签 + Subfolder 路径 + DisplayName(= `Kind` enum 友好名) |
| 修改 | `src-wpf/ComfyUI.Manager/ViewModels/ModelMarketplaceViewModel.cs` | modify | 加 `DownloadToModelsCommand` (param=ModelEntry) |
| 修改 | `src-wpf/ComfyUI.Manager/Views/ModelMarketplaceView.xaml` | modify | 卡片版本行 Action Bar 加 `📥 下载到 Models` 按钮(在 `📋` 复制按钮旁) |
| 修改 | `src-wpf/ComfyUI.Manager/Views/ModelMarketplaceView.xaml.cs` | modify | `OnDownloadToModelsClicked(sender, e)` code-behind 取 `ModelVersionEntry` 喂 Command |
| 修改 | `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs` | modify | 加 `ShowDownloadToModelsDialogAsync(ModelEntry, ModelVersionEntry)` + `DownloadToModelsDialogFactory` test seam(跟 `ModelMarketplaceViewFactory` 同模式) |
| 修改 | `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs` | modify | 懒构造 `ModelDownloader` 时同时 wire 给 `ModelMarketplaceViewModel.DownloadToModelsCommand`(via `Action<ModelEntry, ModelVersionEntry>` callback) |
| 测试 | `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs` | new | 6 个 test:DefaultKind / TargetDirFromSettings / FinalPathPreview / StartDownload_Success / StartDownload_Failure / Cancel_Stops |
| 测试 | `tests-wpf/ComfyUI.Manager.Tests/ViewModels/ModelMarketplaceViewModelTests.cs` | modify | 2 个 test:DownloadToModelsCommand_CallsMainCallback / DownloadToModelsCommand_NullEntry_Noop |

**总改动量**:**5 新 + 5 改 ≈ 600 行**(含 ~150 行 test)。

### 3.2 数据流

```
[ModelMarketplaceView 卡片]
   用户点 "📥 下载到 Models" 按钮
   ↓ (CommandParameter = ModelVersionEntry; DataContext 是 ModelEntry 通过 ItemTemplate 隐式)
[ModelMarketplaceViewModel.DownloadToModelsCommand]
   ↓ 调 _mainVm.ShowDownloadToModelsDialogAsync(model, version)
[MainViewModel.ShowDownloadToModelsDialogAsync]
   ↓ 构造 DownloadToModelsDialogViewModel(model, version, settings, downloader)
   ↓ 调 DownloadToModelsDialogFactory?.Invoke(vm) ?? new DownloadToModelsDialog(vm) { Owner = MainWindow }.ShowDialog()
   ↓ 阻塞返回(ShowDialog)
[DownloadToModelsDialogViewModel]
   ↓ 用户在 Dialog UI 点 "📥 下载"
   ↓ StartDownloadCommand 调 ModelDownloader.DownloadAsync(version, modelsDir, IProgress, ct)
   ↓ Progress<T> report → IsDownloading=true → ProgressPercent / ProgressText 更新
   ↓ 完成 → IsCompleted=true + CompletedFilePath 设值 → "📂 打开所在文件夹" 按钮可见
   ↓ 失败 → ErrorMessage=ex.Message + ShowRetryButton=true → "🔁 重试"
   ↓ 取消 → CancellationTokenSource.Cancel() → ModelDownloader 抛 OperationCanceledException
[用户关 Dialog] → ShowDialog 返回 → MainViewModel 收尾(无 side effect)
```

### 3.3 命令布线

```csharp
// ModelMarketplaceViewModel (新增)
public ICommand DownloadToModelsCommand { get; }
// 内部:
private async Task ExecuteDownloadToModelsAsync(object? param)
{
    // param = ModelVersionEntry(从卡片按钮 CommandParameter)
    // 通过关联的 ModelEntry 来自 ItemsControl ItemContainer.DataContext
    if (param is not ModelVersionEntry v) return;
    var model = v.Parent;  // ModelEntry 已经是 v.Parent
    await _onDownloadToModels(model, v);  // Action callback → MainViewModel
}

// 构造函数新增参数:
public ModelMarketplaceViewModel(
    ...,
    // v1.0.0.x T51:模型市场 → 模型下载 Dialog 触发钩子 — 委托给 MainViewModel 调 dialog。
    // test 时传 null + DownloadToModelsCommandOverride 验证 wiring。
    Func<ModelEntry, ModelVersionEntry, Task>? onDownloadToModels = null,
    // test seam:直接替代 dialog 调用(验证 command 行为不依赖 UI)。
    Action<ModelEntry, ModelVersionEntry>? downloadToModelsOverride = null)
{
    ...
    DownloadToModelsCommand = new RelayCommand(async p =>
    {
        if (p is ModelVersionEntry v)
        {
            var model = v.Parent;
            if (downloadToModelsOverride is not null)
                downloadToModelsOverride(model, v);
            else if (onDownloadToModels is not null)
                await onDownloadToModels(model, v);
        }
    });
}
```

```csharp
// MainViewModel (新增)
public Func<DownloadToModelsDialogViewModel, DownloadToModelsDialog>? DownloadToModelsDialogFactory { get; set; }

// 在懒构造 _modelMarketplaceViewModel 时:
_modelMarketplaceViewModel = new ModelMarketplaceViewModel(
    marketplace, downloader, _settings, logger: _logger,
    settingsRepo: _settingsRepo,
    onDownloadToModels: ShowDownloadToModelsDialogAsync);

// 新方法:
public async Task ShowDownloadToModelsDialogAsync(ModelEntry model, ModelVersionEntry version)
{
    var vm = new DownloadToModelsDialogViewModel(
        model, version, _settings.DefaultModelsDirectory, _httpBuilder ?? BuildDefaultHttp, _logger,
        civitaiToken: _settings.CivitAiApiToken);
    var dlg = DownloadToModelsDialogFactory is null
        ? new DownloadToModelsDialog(vm) { Owner = Application.Current.MainWindow }
        : DownloadToModelsDialogFactory(vm);
    dlg.ShowDialog();  // 模态阻塞,直到用户关
}
```

```csharp
// DownloadToModelsDialogViewModel 字段(节选)
private readonly ModelEntry _model;
private readonly ModelVersionEntry _version;
private readonly string _modelsDir;
private readonly Func<HttpProxyConfig?, HttpClient> _httpBuilder;
private readonly AppLogger? _logger;
private readonly string _civitaiToken;
private CancellationTokenSource? _cts;

public ObservableCollection<ModelKindOption> KindOptions { get; }  // 7 个
public ModelKindOption SelectedKindOption { get; set; }  // 默认 _model.Kind
public string TargetDirectory { get; }  // _modelsDir(不可变)
public string FinalPathPreview { get; private set; }  // 实时更新

public bool IsDownloading { get; private set; }
public double ProgressPercent { get; private set; }
public string ProgressText { get; private set; } = "";
public string? ErrorMessage { get; private set; }
public bool IsCompleted { get; private set; }
public string? CompletedFilePath { get; private set; }

public ICommand StartDownloadCommand { get; }  // StartDownloadAsync()
public ICommand CancelDownloadCommand { get; }  // 调 _cts.Cancel()
public ICommand OpenDownloadedFolderCommand { get; }  // Process.Start "explorer.exe" + 父目录
public ICommand RetryDownloadCommand { get; }  // 重置 ErrorMessage + 调 StartDownloadAsync
public ICommand CloseCommand { get; }  // DialogResult=true; Close()
```

### 3.4 状态机

```
[Idle (Dialog 打开,等用户点开始)]
   │ 点 "📥 下载"
   ↓
[Downloading]
   │  Progress report → ProgressPercent / ProgressText 更新
   │  ┌─ 成功 → [Completed] (CompletedFilePath 设值, "打开所在文件夹" 按钮可见)
   │  ├─ 失败 → [Failed]    (ErrorMessage 设值, "重试" 按钮可见)
   │  └─ 取消 → [Idle]      (ErrorMessage="用户取消",Close 按钮可见)
   │ 任何状态点 "✕ 关闭" → DialogResult=true → Close
```

**关键约束**:
- 关闭 Dialog **不取消**正在进行的下载(用户可能在另一个进程看日志)— 通过 fire-and-forget `Task.Run` 启下载,Dialog 关了 task 继续
- `CancellationToken` 仅用户主动点"取消"时 fire

### 3.5 XAML 布局

```xml
<!-- DownloadToModelsDialog.xaml -->
<Window x:Class="ComfyUI.Manager.Views.DownloadToModelsDialog"
        xmlns="..." Title="下载到 Models"
        Height="Auto" Width="500"
        Background="{StaticResource BackgroundBrush}"
        WindowStartupLocation="CenterOwner"
        Icon="pack://siteoforigin:,,,/assets/comfyuiLogo.png"
        SizeToContent="Height">
  <StackPanel Margin="16">
    <!-- 模型信息 -->
    <Border Background="{DynamicResource SurfaceBrush}" CornerRadius="6" Padding="12" Margin="0,0,0,12">
      <StackPanel>
        <TextBlock Text="{Binding ModelTitle}" FontWeight="Bold" FontSize="14" />
        <TextBlock Margin="0,4,0,0" FontSize="11" Foreground="{DynamicResource OutlineBrush}">
          <Run Text="{Binding ModelKindDisplay}" />
          <Run Text=" · 来源:" />
          <Run Text="{Binding ModelSource}" />
          <Run Text=" · ID:" />
          <Run Text="{Binding ModelSourceId}" />
        </TextBlock>
      </StackPanel>
    </Border>

    <!-- 目标目录(只读) -->
    <TextBlock Text="目标目录" FontWeight="Bold" FontSize="11" Foreground="{DynamicResource OutlineBrush}" />
    <TextBlock Text="{Binding TargetDirectory}" FontFamily="Consolas" FontSize="11"
               TextTrimming="CharacterEllipsis" ToolTip="{Binding TargetDirectory}"
               Margin="0,2,0,8" />

    <!-- Kind 选择 RadioButton 组 -->
    <TextBlock Text="下载到子目录" FontWeight="Bold" FontSize="11"
               Foreground="{DynamicResource OutlineBrush}" Margin="0,0,0,4" />
    <ItemsControl ItemsSource="{Binding KindOptions}">
      <ItemsControl.ItemTemplate>
        <DataTemplate>
          <RadioButton Content="{Binding DisplayName}"
                       GroupName="KindGroup"
                       IsChecked="{Binding IsSelected, Mode=TwoWay,
                                          RelativeSource={RelativeSource AncestorType=ItemsControl},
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
               TextTrimming="CharacterEllipsis"
               ToolTip="{Binding FinalPathPreview}"
               Foreground="{DynamicResource PrimaryBrush}" />

    <!-- 进度区(只在 IsDownloading=true 时显示) -->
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
                   TextTrimming="CharacterEllipsis" ToolTip="{Binding CompletedFilePath}" Margin="0,4,0,0" />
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
              Visibility="{Binding IsDownloading, Converter={StaticResource InverseBoolToVisibility}}" />
    </StackPanel>
  </StackPanel>
</Window>
```

### 3.6 ModelKindOption POCO

```csharp
namespace ComfyUI.Manager.Models;

public class ModelKindOption
{
    public ModelKind Kind { get; init; }
    public string DisplayName { get; init; } = "";       // "Stable-Diffusion (checkpoint)"
    public string Subfolder { get; init; } = "";          // "checkpoints" (from ToComfyUiSubfolder)

    public static IReadOnlyList<ModelKindOption> BuildAll()
    {
        // 7 个 ComfyUI 兼容 kind + Unknown 排除 + Diffusers/Other 排除(T51 spec §5)
        var kinds = new[]
        {
            ModelKind.Checkpoint,
            ModelKind.LORA,
            ModelKind.VAE,
            ModelKind.Controlnet,
            ModelKind.TextualInversion,
            ModelKind.Upscaler,
            ModelKind.Hypernetwork,
        };
        return kinds.Select(k => new ModelKindOption
        {
            Kind = k,
            DisplayName = $"{FriendlyName(k)} ({k.ToComfyUiSubfolder()})",
            Subfolder = k.ToComfyUiSubfolder(),
        }).ToList();

        static string FriendlyName(ModelKind k) => k switch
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
}
```

## 4. 数据契约 — `DownloadToModelsDialogViewModel`

### 4.1 构造函数

```csharp
public DownloadToModelsDialogViewModel(
    ModelEntry model,
    ModelVersionEntry version,
    string modelsDirectory,                   // 来自 Settings.DefaultModelsDirectory
    Func<HttpProxyConfig?, HttpClient> httpBuilder,  // MainViewModel 注入,test 时传 null
    AppLogger? logger = null,
    string civitaiToken = "")
{
    _model = model;
    _version = version;
    _modelsDir = modelsDirectory;
    _httpBuilder = httpBuilder;
    _logger = logger;
    _civitaiToken = civitaiToken;

    KindOptions = new ObservableCollection<ModelKindOption>(ModelKindOption.BuildAll());
    SelectedKindOption = KindOptions.FirstOrDefault(k => k.Kind == model.Kind)
                         ?? KindOptions[0];
    TargetDirectory = modelsDirectory;
    UpdateFinalPathPreview();
    ...
}
```

### 4.2 命令 CanExecute 守卫

| 命令 | CanExecute | 副作用 |
|---|---|---|
| `StartDownloadCommand` | `!IsDownloading && !IsCompleted` | 调 StartDownloadAsync |
| `CancelDownloadCommand` | `IsDownloading` | `_cts?.Cancel()` |
| `OpenDownloadedFolderCommand` | `IsCompleted && CompletedFilePath != null` | `Process.Start("explorer.exe", $"/select,\"{CompletedFilePath}\"`)` |
| `RetryDownloadCommand` | `ErrorMessage != null && !IsDownloading` | reset ErrorMessage + 调 StartDownloadAsync |
| `CloseCommand` | `true` | 触发 `Closed` → 关闭 Dialog |

### 4.3 StartDownloadAsync 实现

```csharp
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
        // 复用现有 ModelDownloader;但要传一个新的临时 HttpClient + 临时 ModelDownloader
        // (因为现有 _downloader 在 marketplace VM 持有,catch 不到这里的 cancel)。
        // 不直接复用 _marketplace 的 _downloader — 它的 lifetime 可能被 VM 释放。
        // 临时构造一个:
        HttpClient? http = null;
        try
        {
            http = _httpBuilder?.Invoke(null) ?? new HttpClient();
            var downloader = new ModelDownloader(http, _logger, _civitaiToken);

            // ModelDownloader.DownloadAsync 用 model.kind 算子目录;我们要按 SelectedKindOption.Kind 算
            // 改法:下载前先 mutate _version.Parent.Kind? NO — 引用污染。
            // 正确做法:新写一个本地方法 BuildFinalDir + 复用 _downloader 的 DownloadFileCore 逻辑。
            // **简化**:在 DownloadAsync 内 hook 路径 = 重写一个轻量 wrapper (下面 §6)
            var overrideKind = SelectedKindOption.Kind;
            var result = await DownloadWithKindOverrideAsync(
                downloader, _version, _modelsDir, overrideKind,
                new Progress<ModelDownloadProgress>(p =>
                {
                    ProgressPercent = p.Percent;
                    ProgressText = $"下载中... {p.Percent:F1}% ({FormatSize(p.BytesDownloaded)}/{FormatSize(p.TotalBytes ?? 0)})";
                }),
                _cts.Token);
            if (result.Success)
            {
                CompletedFilePath = result.FilePath;
                IsCompleted = true;
                ProgressText = $"完成 ({FormatSize(result.SizeBytes)})";
                ErrorMessage = null;
            }
            else
            {
                ErrorMessage = result.FailureReason;
            }
        }
        finally
        {
            http?.Dispose();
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
```

**`DownloadWithKindOverrideAsync`** — 因为现有 `ModelDownloader.DownloadAsync` 内部 `version.Parent.Kind.ToComfyUiSubfolder()` 写死 kind 来源,有 2 个方案:

- **方案 1 (轻量)**:在 `DownloadToModelsDialogViewModel` 内**复制 DownloadAsync 路径构造逻辑**(20 行),不调 `ModelDownloader.DownloadAsync`。**复用 IProgress<T>** 和 atomic rename。
- **方案 2 (干净)**:给 `ModelDownloader.DownloadAsync` 加一个**可选 `kindOverride: ModelKind? = null` 参数**,内部 `var kind = kindOverride ?? version.Parent.Kind`。**2 行代码改动**,向后兼容(测试 5 参 ctor 不破)。

**采纳方案 2**:`ModelDownloader.DownloadAsync` 加 `ModelKind? kindOverride = null`,default null = 用 `version.Parent.Kind`(原行为)。

### 4.4 取消语义

- 用户点 `取消` → `_cts.Cancel()` → `ModelDownloader.DownloadAsync` 抛 `OperationCanceledException` → catch 设 `ErrorMessage="下载已取消"`
- 已下载的 `.partial` 文件**保留**(T51 spec §5 用户决策)
- Dialog 关闭 → 不 fire cancel(用户可能在另一个进程看日志)— DownloadAsync 已 fire-and-forget

### 4.5 错误分类

| ex 类型 | ErrorMessage 文案 |
|---|---|
| `HttpRequestException` 含 "401" 或 "Unauthorized" | `"HTTP 401 — 请在「设置」检查 CivitAI API Token"` |
| `HttpRequestException` 含 "403" | `"HTTP 403 — 受限资源,需要登录 token"` |
| `IOException` 含 "already exists" | "文件已存在,跳过下载" |
| `OperationCanceledException` | "下载已取消" |
| 其他 Exception | `"{ex.GetType().Name}: {ex.Message}"` |

## 5. YAGNI / 决策记录

| 决策 | 理由 |
|---|---|
| **不引入 IModelSource URL 反查** | Marketplace 搜索结果已经有完整 ModelEntry(Kind/Title/Versions/Files)— SwarmUI 走 API 解析是 cshtml web app 必需,我们走本地已搜结果 |
| **不下载附属文件**(VAE/Text Encoder) | SwarmUI 自动过滤,用户决策 "默认只选 model.kind 一项",行为一致 |
| **不做批量下载** | 一次一张卡片 = 一次一个文件,跟 SwarmUI 单次 model 入口对齐;批量已有 `DownloadSelectedCommand`(走 Settings.DefaultModelsDirectory,不再 dialog)|
| **不引入 toast 组件** | Dialog 内显示就够了;失败/成功都 inline |
| **不动 sidebar** | 用户原话"参考 SwarmUI 增加 sidebar"实际语义是"加下载入口",不是"加 sidebar tab" — 决策 B 满足 |
| **`ModelDownloader.DownloadAsync` 加可选 `kindOverride` 参数**(方案 2) | 改动最小(2 行)+ 向后兼容 + 测试 ctor 不破;避免复制 DownloadAsync 逻辑 |
| **Dialog 用 `Window` 类**(不是 `UserControl`) | 跟 `ConfirmDialog` / `EditTemplateDialog` 同款,`ShowDialog()` 模态阻塞;`UserControl` 需要 `Window` 包裹反而复杂 |
| **关闭 Dialog 不取消下载** | 跟 `BulkUpdateProgressViewModel` 同款 fire-and-forget 模式;用户在 Settings 改 path 时仍能下完 |
| **Diffusers/Other Kind 不在 KindOptions** | 我们 `ModelKind` enum 有 Diffusers(多文件模型)和 Other(未知),但 marketplace 主要给单文件场景,这 2 个 kind 在 ComfyUI 不直接对应单 subfolder。spec §5 排除;用户想下 Diffusers 走 Manual copy |
| **TargetDirectory 只读** | 改路径必须去 Settings(避免 dialog 内 path picker 复杂度)— 跟 `DownloadSelectedCommand` 行为一致 |

## 6. UI 集成

### 6.1 `ModelMarketplaceView.xaml` 卡片 Action Bar 改动

**当前**(line 437-444):
```xml
<Button Grid.Column="1" Content="📋"
        Padding="4,0" Margin="2,0,0,0"
        VerticalAlignment="Center"
        ToolTip="复制下载链接到剪贴板"
        Command="{Binding DataContext.CopyDownloadUrlCommand,
                  RelativeSource={RelativeSource AncestorType=UserControl}}"
        CommandParameter="{Binding}" />
```

**新增**(复制按钮左侧):
```xml
<Button Grid.Column="1" Content="📥"
        Padding="4,0" Margin="2,0,0,0"
        VerticalAlignment="Center"
        ToolTip="下载到 Models(弹 dialog 选 kind 子目录)"
        Command="{Binding DataContext.DownloadToModelsCommand,
                  RelativeSource={RelativeSource AncestorType=UserControl}}"
        CommandParameter="{Binding}" />
```

**布局调整**:Grid ColumnDefinitions 从 `* | Auto` 改成 `* | Auto | Auto`(加一列):
```xml
<Grid.ColumnDefinitions>
  <ColumnDefinition Width="*" />
  <ColumnDefinition Width="Auto" />  <!-- 📥 下载 -->
  <ColumnDefinition Width="Auto" />  <!-- 📋 复制 -->
</Grid.ColumnDefinitions>
```

### 6.2 Command 解析 — `ModelEntry.Parent`

- `DataTemplate DataType="{x:Type models:ModelVersionEntry}"` 内 `CommandParameter="{Binding}"` 传 `ModelVersionEntry`
- `ModelVersionEntry.Parent` 已经是 `ModelEntry`(line 140 已设)
- Command 内部:`var model = v.Parent;` → 拿 `model.Kind`(用作默认)

## 7. Test 计划

### 7.1 `DownloadToModelsDialogViewModelTests`(6 test)

| Test | 断言 |
|---|---|
| `Ctor_DefaultKind_IsEntryKind` | `new DownloadToModelsDialogViewModel(entry(kind=Checkpoint), version, dir, builder).SelectedKindOption.Kind == Checkpoint` |
| `Ctor_TargetDirectory_ComesFromSettings` | `vm.TargetDirectory == "D:/models"` |
| `Ctor_FinalPathPreview_ReflectsSelectedKind` | `vm.FinalPathPreview.Contains("checkpoints")` |
| `StartDownload_Success_PopulatesCompletedFilePath_TriggersProgressReports` | mock `ModelDownloader.DownloadAsync` 返 Success + report Progress → `IsCompleted=true`,`CompletedFilePath != null` |
| `StartDownload_Failure_SetsErrorMessage_LeavesPartial` | mock 抛 HttpRequestException "401" → `ErrorMessage.Contains("401")`,`IsDownloading=false` |
| `Cancel_StopsDownload` | `IsDownloading=true` 时 `CancelDownloadCommand.Execute(null)` → `_cts.IsCancellationRequested=true`,下载中途抛 `OperationCanceledException` → `ErrorMessage="下载已取消"` |

**Mock 策略**:`ModelDownloader.DownloadAsync` 是 virtual,test 派生 `class TestDownloader : ModelDownloader` override 它;或通过构造 `DownloadToModelsDialogViewModel` 接受 `Func<ModelDownloader> downloaderFactory` 参数(更轻)。

### 7.2 `ModelMarketplaceViewModelTests` 增量(2 test)

| Test | 断言 |
|---|---|
| `DownloadToModelsCommand_ParamVersion_CallsMainCallback` | 传 `ModelVersionEntry` + `downloadToModelsOverride = (m, v) => called=true` → command 执行后 `called=true` 且 `m == v.Parent` |
| `DownloadToModelsCommand_NullParam_DoesNothing` | `command.Execute(null)` → override 不触发 |

### 7.3 全量回归

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~ModelMarketplace|FullyQualifiedName~DownloadToModels|FullyQualifiedName~ModelDownloader"
```

预期:全 PASS(新增 8 + 现有 ~30)。

## 8. Verification

### 8.1 Build
```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
```
预期:0 err,0 warn(开 nullable)

### 8.2 Focused tests
```bash
dotnet test tests-wpf/.../ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~DownloadToModels|FullyQualifiedName~ModelMarketplace|FullyQualifiedName~ModelDownloader" \
  --no-build
```
预期:8 new + 30 existing PASS

### 8.3 Dev app 肉眼验证
```bash
powershell -File D:\ToolDevelop\ComfyUI\release\_launch_dev.ps1
```
流程:
1. 进模型市场 → 搜索 "SDXL Pony" → 选一张 CivitAI 模型
2. 卡片版本行点 📥 → 弹 dialog
3. 验证:默认 kind = Stable-Diffusion / FinalPathPreview 显示完整路径
4. 切 kind = LoRA → FinalPathPreview 路径同步更新
5. 点 📥 下载 → progress bar 出现 + percentage 递增 + 速度显示
6. 完成后 dialog 变 ✅ + "📂 打开所在文件夹" 按钮可见
7. 点 📂 打开 → Windows Explorer 跳到文件
8. 验证下载的文件在 `<Settings.DefaultModelsDirectory>/<kind-subfolder>/<model-slug>-<id8>/<version-slug>-<vid8>/<file>`

### 8.4 Cancel test
- 1. 选大文件 → 点 📥 下载 → 立刻点 取消 → ErrorMessage="下载已取消" + .partial 保留
- 2. 再点 🔁 重试 → 重新从头下(不接续 .partial — 因为 .partial 可能损坏)

### 8.5 401 test
- 1. Settings 清空 ApiToken → 选受限模型 → 点 📥 → ErrorMessage 提示 token
- 2. 恢复 token 后重试 → 成功

## 9. 不做(显式排除)

- ❌ 不 publish release zip(per `feedback_no_publish_without_asking.md`)
- ❌ 不 push fork(per 用户强约束)
- ❌ 不 rebuild staging
- ❌ 不改 sidebar.inf(不动 sidebar)
- ❌ 不做批量 dialog(已有 DownloadSelectedCommand 走 Settings.DefaultModelsDirectory)
- ❌ 不改 `ModelDownloader` 公开 API(只加可选参数 `kindOverride` = null,向后兼容)

## 10. 单 commit

```
feat(marketplace): T51 — 模型市场「📥 下载到 Models」入口 + DownloadToModelsDialog
```

`Co-Authored-By: Claude Code <noreply@anthropic.com>`

**不 push** per user 强约束。

## 11. 风险 / 边界情况

| 风险 | 缓解 |
|---|---|
| Dialog 关闭后下载继续 → 用户困惑"下载跑哪去了" | DownloadAsync fire-and-forget + ConsoleLog append(`[✓ OK] xxx.safetensors`)+ Windows 通知(staging 之后) |
| .partial 文件累计占空间 | T51 不做 cleanup;后续 T52 加 .partial TTL GC(spec 边界外) |
| 用户改 DefaultModelsDirectory 路径在 dialog 中 | dialog TargetDirectory 在 ctor 锁定不变;改路径必须先关 dialog |
| 多个 dialog 同时打开(用户连点几张卡片) | `ShowDialog()` 阻塞 MainViewModel 方法,UI 串行化;只有上一个关了下个才显示 |
| DownloadAsync 内部 NRE(version.Parent == null) | `ModelVersionEntry.Parent` 在 marketplace 创建时已 set(line 140 `= null!` + ctor 设);test 用 null! 强制;runtime 不会 null |
| 32-bit overflow in ProgressPercent | 用 double,百分比 0-100 |
| 长文件路径(>260 chars) Windows MAX_PATH | `ModelDownloader` 内部已用 `\\?\` 长路径前缀;T51 不重复处理 |

## 12. 跟其他 task 的关系

- **T50 (LocalModels 删除)**:T51 复用 `ModelKindExtensions.ToComfyUiSubfolder()` — T50 删了但 extension 保留(grep 仍存在)
- **T43-T45 (Nodelist 节点市场)**:模式镜像 — Nodelist 用 `💾 下载到本地` 按钮(T43i.5),T51 镜像成 `📥 下载到 Models`
- **T46 (LocalModels 搜索 + tensor hash)**:被 T50 删除,无关
- **Settings.DefaultModelsDirectory** (v0.6.22+):已是模型市场 `DownloadSelectedCommand` 目标目录,T51 复用
- **feedback_no_publish_without_asking.md**:不 push / publish

## 13. 教训(给未来)

- 复用已存在 service 永远比新建 service 干净 — T51 整链 0 个新 service,只加 dialog + button
- `Window` + `vm.Closed += ...` 模式比 `UserControl` 包裹更轻;Project 内 5+ dialog 同款
- `ModelDownloader` 加可选参数比改 command 模式更向后兼容 — T51 走 kindOverride 而不改 ctor
- 单 commit ship — T50 验证后无回归,T51 同款流程

---

**Why**:用户原话"参考 SwarmUI 增加 sidebar 下载模型"+ 决策 "模型市场 + dialog"(2026-09-18)。
**How to apply**:按 §3 文件改动表实施,§8 verification 三步骤跑通。