# T52 模型下载独立菜单入口 — Design Spec

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this spec task-by-task.

## 1. Context

**用户原始反馈 (2026-09-18):**
> "参考H:\Swarm\SwarmUI 增加sidebar 下载模型,看下swarm如何下载模型和提取版本,并且下载到对应的目录中"

→ 拆分:
- T51 = 「下载到 Models」Dialog 基础设施 (ship-ready, 6 commits, **task 6 卡片按钮已 revert**, 1 revert commit `3a4c0f6`)
- T52 (本 spec) = 「模型下载」独立 sidebar 菜单入口, 用 JSON 剪贴板导入单 model

**T51 复用基础设施:**
- `ModelKindOption` POCO + `BuildAll()` 7 kinds (Task 1)
- `ModelDownloader.DownloadAsync(... ModelKind? kindOverride = null, ...)` (Task 2)
- `DownloadToModelsDialogViewModel` 状态机 + 5 命令 (Task 3)
- `DownloadToModelsDialog` Window + XAML (Task 4)
- `MainViewModel.DownloadToModelsDialogFactory` test seam + `ShowDownloadToModelsDialogAsync(ModelEntry, ModelVersionEntry)` (Task 5)
- `ModelMarketplaceViewModel.DownloadToModelsCommand` (Task 5) — **task 6 卡片按钮已 revert, 此 command 当前未绑任何 XAML, 留作 T52 主界面复用**

**T52 用户决策 (brainstorming 已确认):**
- ✅ JSON 字符串粘贴 (不拖拽)
- ✅ 单 model (多 model 拥挤, 一般不下载多)
- ✅ 空状态加 「从剪贴板粘贴」按钮 (主动触发, 不自动读)
- ✅ 错误处理 = 红 Border + 详情
- ❌ 不持久化 — 重启后菜单空; 已下载文件躺在 `Settings.DefaultModelsDirectory` 里, ComfyUI 自己用即可, UI 不必记忆
- ✅ 复用 T51 Dialog + Downloader (不改 T51 任何代码)

**UX 决策:**
- 菜单位置: 侧栏放在「模型市场」下面 (用户决策路径明确)
- marketplace 卡片 Action Bar 第 1 按钮: 「复制下载链接 (URL)」 → 「复制 Model JSON」(改造现有 CopyDownloadUrlCommand → CopyModelJsonCommand)
- marketplace 卡片 Action Bar 第 2 按钮: 📥 「下载到 Models」 — **T52 不绑回卡片** (task 6 revert), 改在 Downloads 主界面版本行绑

## 2. UX 流程

### 2.1 空状态 (首次进入菜单)

```
┌──────────────────────────────────────┐
│ 📥 模型下载                          │
│ ─────────────────────────────────── │
│                                      │
│ 从模型市场复制 JSON 后粘贴此处:        │
│ ┌──────────────────────────────────┐ │
│ │ (空)                              │ │
│ │                                  │ │
│ │                                  │ │
│ └──────────────────────────────────┘ │
│ [📋 从剪贴板粘贴]    [导入]          │
│                                      │
│ 💡 模型市场 → 卡片 → 📋 → 复制 JSON │
└──────────────────────────────────────┘
```

- 用户操作 A: 点 [📋 从剪贴板粘贴] → 程序读 `Clipboard.GetText()` → 填入文本框
- 用户操作 B: 直接手动粘贴到文本框 → 改完 → 点 [导入]
- 任一操作后: 文本框内容为空 / 不空 → 解析 → 进入主界面 或 显示错误

### 2.2 导入成功 — 主界面

```
┌──────────────────────────────────────┐
│ 📥 模型下载                          │
│ ─────────────────────────────────── │
│ ┌─ Model Info Border ─────────────┐ │
│ │ TestModel · CivitAI · 12345678  │ │
│ │ Stable-Diffusion · 3 versions   │ │
│ └──────────────────────────────────┘ │
│                                      │
│ Versions:                            │
│   ┌────────────────────────────────┐ │
│ │ v1.0 · 100 MB       [📥 下载]  │ │
│ └────────────────────────────────┘ │
│   ┌────────────────────────────────┐ │
│ │ v2.0 · 200 MB       [📥 下载]  │ │
│ └────────────────────────────────┘ │
│   ┌────────────────────────────────┐ │
│ │ v3.0 fp16 · 400 MB  [📥 下载]  │ │
│ └────────────────────────────────┘ │
│                                      │
│ [🔄 导入另一个]                       │
└──────────────────────────────────────┘
```

- 每个 version 行: 名字 + size + 1 个 📥 按钮
- 点 📥 → T51 Dialog (kind 子目录选择 → 下载 → 进度 → 完成)
- 点 [🔄 导入另一个] → 清空 ImportedModel + 回空状态

### 2.3 导入失败 — 错误 Border

```
┌──────────────────────────────────────┐
│ 📥 模型下载                          │
│ ─────────────────────────────────── │
│                                      │
│ (文本框保持内容, 不清空)              │
│ ┌──────────────────────────────────┐ │
│ │ { 不完整的 JSON, ...              │ │
│ └──────────────────────────────────┘ │
│ [📋 从剪贴板粘贴]    [导入]          │
│                                      │
│ ┌─ ❌ 导入失败 ──────────────────┐ │
│ │ 字段 PrimaryDownloadUrl 不能为空  │ │
│ │ 或: JSON 解析失败: Unexpected... │ │
│ └────────────────────────────────┘ │
└──────────────────────────────────────┘
```

- 错误 Border 显隐由 `ImportError != null` 决定 (BoolToVisibility converter, Theme.xaml 已注册)
- 文本框内容保留, 用户改完再点 [导入]

## 3. Architecture

### 3.1 新 ViewModel: `DownloadsViewModel`

```csharp
namespace ComfyUI.Manager.ViewModels;

public class DownloadsViewModel : INotifyPropertyChanged
{
    private string _importText = "";
    private ModelEntry? _importedModel;
    private string? _importError;
    private readonly Action<ModelEntry, ModelVersionEntry>? _onDownloadVersion;

    public DownloadsViewModel(
        Action<ModelEntry, ModelVersionEntry>? onDownloadVersion = null)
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

    public string ImportText { get; set; }
    public ModelEntry? ImportedModel { get; private set; }
    public string? ImportError { get; private set; }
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
            // 字段验证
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
            ImportText = "";  // 清空, 进入主界面
        }
        catch (JsonException ex)
        {
            ImportError = $"JSON 解析失败: {ex.Message}";
        }
    }

    private static string TryGetClipboard()
    {
        try { return Clipboard.GetText(); }
        catch { return ""; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
```

### 3.2 新 View: `DownloadsView.xaml`

单 UserControl, 3 状态切换:

```xml
<UserControl x:Class="ComfyUI.Manager.Views.DownloadsView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:vm="clr-namespace:ComfyUI.Manager.ViewModels"
             xmlns:models="clr-namespace:ComfyUI.Manager.Models">
    <!--
      T52:模型下载独立入口 — 空状态 (ImportText) + 主界面 (ImportedModel) + 错误 (ImportError)
      三态共存, IsImporting + HasError 决定可见性 (BoolToVisibility / NullToVisibility 已注册)
    -->
    <Grid>
        <!-- 空状态 / 错误 — ImportText 区域 -->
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

        <!-- 主界面 — ImportedModel 区域 -->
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
                                <TextBlock Text="{Binding SizeDisplay}" FontSize="10"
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
</UserControl>
```

### 3.3 MainViewModel 集成

`MainSection` 加 `Downloads`:

```csharp
public enum MainSection
{
    Environments,
    Models,        // 模型市场 — browse
    Downloads,     // v1.0.0 T52: 模型下载 — clipboard import
    ...
}
```

`MainViewModel` 加 `ShowDownloads()` 方法 + factory + `DownloadsViewModel` 缓存字段:

```csharp
private DownloadsViewModel? _downloadsViewModel;
private DownloadsView? _downloadsView;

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

### 3.4 Sidebar 集成

`SidebarView.xaml` 加菜单项 (镜像 `Models` 项 pattern):

```xml
<MenuItem Header="📥 模型下载"
          Command="{Binding ShowSectionCommand}"
          CommandParameter="{x:Static vm:MainSection.Downloads}" />
```

(放在 `<MenuItem Header="模型市场">` 之后, 其他环境/节点项之前 — 用户决策:「模型下载」紧跟「模型市场」)

### 3.5 Marketplace 改造

`ModelMarketplaceViewModel.CopyDownloadUrlCommand` → 改名 `CopyModelJsonCommand`:

```csharp
// 旧: 复制单个 version 的 PrimaryDownloadUrl
// 新: 复制整个 ModelEntry JSON
public ICommand CopyModelJsonCommand { get; }  // 替换 CopyDownloadUrlCommand

// ctor:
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
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,  // 中文 title 不 escape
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

`ModelMarketplaceView.xaml` 改卡片 Action Bar 第 1 按钮 (镜像 T51 brief step 3 反向 — Grid 改回 `* / Auto`):

```xml
<Button Grid.Column="1" Content="📋"
        Padding="4,0" Margin="2,0,0,0"
        VerticalAlignment="Center"
        ToolTip="复制 Model JSON 到剪贴板(用于「模型下载」菜单粘贴)"
        Command="{Binding DataContext.CopyModelJsonCommand,
                  RelativeSource={RelativeSource AncestorType=UserControl}}"
        CommandParameter="{Binding DataContext,
                          RelativeSource={RelativeSource AncestorType=ItemsControl}}" />
```

注意: `CommandParameter` 必须绑 ModelEntry (整张卡片), 不是 version (行)。所以 `RelativeSource AncestorType=ItemsControl` 拿当前卡片的 DataContext (= ModelEntry)。

## 4. JSON 数据契约 (round-trip 验证)

Marketplace `CopyModelJsonCommand` 序列化的 JSON 格式 = Downloads `TryImportFromText` 反序列化期望的格式。两者用相同 `JsonSerializerOptions`(PropertyNameCaseInsensitive + WriteIndented + UnsafeRelaxedJsonEscaping)。

**关键字段** (ModelEntry + ModelVersionEntry):
- `source` (ModelSourceKind 枚举: 0=CivitAi, 1=HuggingFace, 2=ModelScope)
- `source_id` (string)
- `source_url` (string)
- `title` (string)
- `kind` (ModelKind 枚举)
- `nsfw_kind` (ModelNsfwKind 枚举)
- `versions` (Array<ModelVersionEntry>):
  - `SourceVersionId` (string)
  - `Name` (string)
  - `PrimaryDownloadUrl` (string)
  - `SizeBytes` (long)
  - `Files` (Array<ModelFile>)

**Marketplace ModelEntry 已用 `[JsonPropertyName(...)]` 标注 + `[init]` 属性**, 直接 `JsonSerializer.Serialize` 能 round-trip。已有 precedent: T43 的 `nodelist_entries.raw_json` 列存的就是这种格式。

## 5. 错误处理分类

| 错误类型 | 触发条件 | ImportError 文案 |
|---|---|---|
| JSON 解析失败 | `JsonException` | `JSON 解析失败: {ex.Message}` |
| 反序列化空 | `JsonSerializer.Deserialize` 返回 null | `JSON 解析失败: 反序列化结果为 null` |
| Source 缺失 | `model.Source == ModelSourceKind.Unknown` | `字段 Source 不能为 Unknown` |
| SourceId 缺失 | `string.IsNullOrWhiteSpace(model.SourceId)` | `字段 SourceId 不能为空` |
| Versions 空 | `model.Versions.Count == 0` | `至少需要 1 个 version` |
| version SourceVersionId 缺失 | 单个 version 校验 | `version[{i}] 缺少 SourceVersionId` |
| version PrimaryDownloadUrl 缺失 | 单个 version 校验 | `version[{i}] ({v.Name}) 缺少 PrimaryDownloadUrl` |

剪贴板读取失败 → `TryGetClipboard()` 静默返 "" (STA 异常时), 用户手动粘贴 fallback。

## 6. 复用 T51 接口

直接 inject, 不改 T51 代码:
- `MainViewModel.ShowDownloadToModelsDialogAsync(ModelEntry, ModelVersionEntry)` — public, 异步方法
- `MainViewModel.DownloadToModelsDialogFactory` — internal test seam, 测试可注入

`DownloadsViewModel` ctor `onDownloadVersion` callback = `ShowDownloadToModelsDialogAsync`, 直接复用 T51 弹 dialog 流程。

## 7. 改动文件清单

**新增 3:**
1. `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml`
2. `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml.cs`
3. `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs`

**修改 5:**
4. `src-wpf/ComfyUI.Manager/Models/MainSection.cs` (或类似 enum 文件) — 加 `Downloads = <next-id>`
5. `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs` — 加 `ShowDownloads()` + `_downloadsViewModel`/`_downloadsView` 字段 + `DownloadsViewFactory` test seam
6. `src-wpf/ComfyUI.Manager/Views/SidebarView.xaml` — 加 `<MenuItem Header="📥 模型下载">`
7. `src-wpf/ComfyUI.Manager/ViewModels/ModelMarketplaceViewModel.cs` — `CopyDownloadUrlCommand` → `CopyModelJsonCommand`, 序列化 ModelEntry JSON
8. `src-wpf/ComfyUI.Manager/Views/ModelMarketplaceView.xaml` — 卡片 Action Bar Grid 改回 `* / Auto`, 第 1 按钮绑 `CopyModelJsonCommand` + 改 CommandParameter = ModelEntry (ItemsControl DataContext)

**新增 test 1:**
9. `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs` — 4 facts:
   - `Ctor_StartsEmpty` (ImportedModel null, ImportError null, ImportText "")
   - `ImportFromText_ValidJson_PopulatesImportedModel` (含完整 ModelEntry JSON round-trip)
   - `ImportFromText_InvalidJson_SetsImportErrorAndKeepsText`
   - `ImportFromText_MissingPrimaryDownloadUrl_SetsImportError`
   - `DownloadVersionCommand_ParamVersion_CallsCallback` (用 callback lambda + Assert.Same)

**修改 test 1:**
10. `tests-wpf/ComfyUI.Manager.Tests/ViewModels/ModelMarketplaceViewModelTests.cs` — 改 `CopyDownloadUrlCommand` 相关 test → `CopyModelJsonCommand` 测试 (验证剪贴板含 JSON, 含 model.Title, 含完整 Versions)

## 8. Verification

### 8.1 Build
```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```
预期: 0 err (Nullable warnings 必须为 0)

### 8.2 Focused tests
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~DownloadsViewModel|FullyQualifiedName~CopyModelJson|FullyQualifiedName~ModelMarketplace|FullyQualifiedName~DownloadToModels" \
  --no-build
```
预期: 全 PASS (5 新 + 6 modify + T51 88 既有 = 99 总)

### 8.3 Dev app smoke
```bash
powershell -File D:\ToolDevelop\ComfyUI\release\_launch_dev.ps1
```

肉眼验证:
1. 启动后, 侧栏出现「📥 模型下载」菜单, 点击进入空状态
2. 切到「模型市场」, 搜索 SDXL, 选一张 CivitAI 模型
3. 卡片点 📋 → 应复制整个 Model JSON (打开剪贴板查看器确认)
4. 切到「📥 模型下载」菜单 → 文本框空白, 错误 Border 隐藏
5. 点 [📋 从剪贴板粘贴] → 文本框自动填充 JSON
6. 点 [导入] → 进入主界面, 显示 model info + 3 个版本行 (每个 1 个 📥 按钮)
7. 点版本行 📥 → 弹 T51 Dialog (kind 子目录选择, 默认 = Stable-Diffusion)
8. 切 kind = LoRA → FinalPathPreview 路径变 `loras/...`
9. 点 📥 下载 → 进度条 + 速度显示
10. 完成后变 ✅ + 「📂 打开所在文件夹」按钮可见
11. 回到「📥 模型下载」菜单, 点 [🔄 导入另一个] → 回空状态
12. 错误测试: 粘贴不完整 JSON (`{"source": "CivitAi"}`) → 错误 Border 红框 + 「字段 SourceId 不能为空」

### 8.4 Cancel/401 测试
- 在 Stage 环境验证 (本地 dev 可跳过)

## 9. Self-Review (spec author)

**1. Spec coverage:**

| Spec section | 实现位置 |
|---|---|
| §2.1 空状态 UX | DownloadsView.xaml StackPanel (TextBox + 2 buttons) |
| §2.2 主界面 UX | DownloadsView.xaml StackPanel (Border + ItemsControl + Reset button) |
| §2.3 错误 UX | DownloadsView.xaml 红 Border + ImportError binding |
| §3.1 VM | DownloadsViewModel.cs |
| §3.2 View | DownloadsView.xaml(.cs) |
| §3.3 MainVM | MainViewModel.cs ShowDownloads() + factory |
| §3.4 Sidebar | SidebarView.xaml MenuItem |
| §3.5 Marketplace | ModelMarketplaceViewModel.CopyModelJsonCommand + .xaml CommandParameter |
| §4 JSON 契约 | JsonSerializerOptions PropertyNameCaseInsensitive + WriteIndented + UnsafeRelaxedJsonEscaping |
| §5 错误分类 | DownloadsViewModel.TryImportFromText 内 7 条 if |
| §6 T51 复用 | ctor onDownloadVersion 注入 ShowDownloadToModelsDialogAsync |
| §7 改动文件 | 8 prod + 2 test = 10 files |
| §8 Verification | build + focused tests + dev smoke |

**2. Placeholder scan:** 无 "TBD" / "TODO" / "similar to" / 完整代码块

**3. Type consistency:**
- `DownloadsViewModel.ImportText` (string) ↔ View TextBox binding
- `DownloadsViewModel.ImportedModel` (ModelEntry?) ↔ View ItemsControl ItemsSource
- `DownloadsViewModel.ImportError` (string?) ↔ View 错误 Border TextBlock
- `DownloadsViewModel.DownloadVersionCommand` (param ModelVersionEntry) ↔ View CommandParameter
- `MainSection.Downloads` (enum) ↔ Sidebar MenuItem CommandParameter
- `MainViewModel.DownloadsViewFactory` (test seam) ↔ MainViewModel constructor

**4. 跟 T51 一致性:**
- 复用 `MainViewModel.ShowDownloadToModelsDialogAsync` (Task 5 已是 public)
- 复用 `DownloadToModelsDialog` (Task 4) — Dialog 通过 `DownloadToModelsDialogFactory` 注入, T52 不动
- 复用 `ModelDownloader.DownloadAsync(..., kindOverride, ct)` (Task 2) — Dialog VM 内部用, T52 不动
- 复用 `ModelKindOption.BuildAll()` (Task 1) — Dialog VM ctor 用, T52 不动
- T51 `ModelMarketplaceViewModel.DownloadToModelsCommand` (Task 5) 当前**未绑 XAML** (task 6 revert), 但**不删** — 留作未来 marketplace 内嵌下载入口 (本 spec 不动)

**5. Scope:** 单 spec, 单 plan, 单 View + VM + sidebar 集成 + marketplace 1 button 改造。合理范围。

## 10. 风险 / 决策

- **R1**: clipboard 读失败 (`Clipboard.GetText()` 抛 STA 异常) → 静默返 "" + 不报错, 用户手动粘贴 fallback。STA 异常通常在 headless 测试环境触发, prod 用户环境 OK。
- **R2**: JSON 序列化用 `[JsonPropertyName]` 已存在 attribute, 不需要额外 attribute 标注。ModelEntry / ModelVersionEntry / ModelFile / ModelNsfwKind / ModelKind 都是 `[init]` 属性, 可直接 round-trip。
- **R3**: marketplace 卡片 Action Bar 第 1 按钮 CommandParameter 必须绑 ModelEntry (整张卡片), 不是 version (行) — 用 `RelativeSource AncestorType=ItemsControl` 拿卡片 DataContext。T51 task 6 错绑过 version (按 `RelativeSource AncestorType=UserControl` 直接传 row), 这次明确避免。
- **R4**: `DownloadsViewModel` 状态机: 3 态 (`Empty`/`HasModel`/`Error`) 共存, 由 `IsImporting` (Bool) + `ImportError != null` (Bool) 双 flag 控制可见性, 不用 enum (简单)。
- **R5**: 不持久化 (用户决策), 启动后菜单空, 已下载文件由 ComfyUI 自己读取 `Settings.DefaultModelsDirectory`。

## 11. 不在范围

- ❌ 多 model 批量导入 (用户决定单 model 足够)
- ❌ 拖拽导入 (用户决定粘贴)
- ❌ JSON 持久化 (用户决定不持久化)
- ❌ 自动从剪贴板读取 (用户决定显式 [📋 粘贴] 按钮)
- ❌ ModelMarketplace 卡片 📥 按钮回绑 (T51 task 6 revert 决策保留)
- ❌ 改动 T51 任何代码 (Dialog VM + Downloader + Dialog XAML + MainViewModel factory 全部复用)
