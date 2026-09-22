# T52 v5 — Dialog 自定义子目录/文件名 (Design Spec)

> **Status:** Draft (2026-09-22)
> **For:** v1.0.0.x Downloads UX (T52 v2 续)
> **Author:** Claude Code (brainstorming + writing-plans skill)
> **Related:** [[project-v1-0-0-x-t52v2-v4-three-line-paste]] (T52 v4 SHIPPED)
>                [[project-v1-0-0-x-t52v2-v3-hf-direct-download]] (T52 v3 SHIPPED)
>                [[project-v1-0-0-x-t52v2-downloads-queue]] (T52 v2 SHIPPED)

## 1. Background & User Need

### 1.1 User Feedback (verbatim, 2026-09-22)

> 那么可以在这时候基于不同的类型弹出窗口自动设置对应不同的路径下,Other 类型用户弹出让用户选择。如果仅仅是 citivtal 单一的路径则弹出用户更名文件和设置相应的目录

用户用三个场景改造 T52 v4 已 shipped 的三行粘贴 + 既有单条 Dialog 流程:

- **基于类型自动路由** — 已经 done 在 T52 v4(已知 Kind → 自动入对应 subfolder)
- **Other 类型弹窗** — 用户没指定 type(默认 / "Other") → 弹 Dialog 让用户选子目录
- **CivitAI / HF 单条 URL** — 弹 Dialog 让用户 **改名 + 选子目录**

### 1.2 Why Now

T52 v4 已经 ship,但有个 **latent bug**:Dialog 内的 `FinalPathPreview` 路径模板
(`<modelsDir>/<kind-subfolder>/<modelSlug>-<id8>/<versionSlug>-<vid8>/<file>`)
跟 `BuildEnqueueTargetPath` 实际拼路径
(`<modelsDir>/<subfolder>/<Sanitize(Title)>-<VersionName>.safetensors`)
**不一样**。T52 v2 t9 引入时这个差异没炸,因为 Dialog 默认 Kind subfolder 跟实际一致。但
v5 要让用户能改 subfolder / fileName,模板不对齐会让"用户改的 subfolder 跟实际下载路径
不一致"。

## 2. Goals & Non-Goals

### 2.1 Goals

1. **B 场景**(3-元组 type 无效 / "Other") → 不再 atomic reject,fall through 弹 Dialog
   让用户选 subfolder
2. **C 场景**(单条 CivitAI 直链) → 已弹 Dialog 拿 Kind (T52 v2 t10),**加** subfolder
   可改 + fileName 可改
3. **D 场景**(单条 HF 直链) → 同 C
4. **Dialog `FinalPathPreview` 模板跟 `BuildEnqueueTargetPath` 严格对齐** — 改一个
   `BuildTargetPath` static helper 两边共用
5. **"Other" Kind 进 `KindOptions`** — 跟 7 种主类型并列,选中后 subfolder 可任意改
6. **文件名可改** — 默认 `{Sanitize(Title)}-{VersionName}.safetensors`,可改

### 2.2 Non-Goals

1. ❌ 不引入新"自由选目录" Popup 文件浏览器(用 TextBox 直接绑 subfolder 字符串)
2. ❌ 不改 `DownloadsQueueService.Enqueue` 签名(它只读 `targetPath`,不知道也不关心
   subfolder 来源)
3. ❌ 不改 `ModelDownloader` 路径模板(同上)
4. ❌ 不引入多 record "统一 Dialog"(每条 record 仍各自弹,partial success 策略不变)
5. ❌ 不动 T51 marketplace 入口行为(那里 Dialog 永远跑 marketplace 详情页 API,有完整
   kind 信息)

## 3. 场景矩阵 (5 场景决策)

| 场景 | 触发条件 | T52 v4 行为 | v5 行为 | 实现位置 |
|---|---|---|---|---|
| **A** | 3-元组 type ∈ {Lora/Checkpoint/...} | 自动路由,跳过 Dialog | **不变** | `EnqueueTypeNameUrlGroupsAsync` 不动 |
| **B** | 3-元组 type 无效/空/"Other" | atomic reject 0 入队 | **fall through 单 record 路径,弹 Dialog** | `ImportFromTextAsync` 分支调整 |
| **C** | 单条 CivitAI 直链 | 弹 Dialog 拿 Kind | **弹 Dialog 拿 Kind + subfolder + fileName** | `ResolveKindAndEnqueueAsync` 升级 |
| **D** | 单条 HF 直链 | 弹 Dialog 拿 Kind | **弹 Dialog 拿 Kind + subfolder + fileName** | 同 C |
| **E** | 双行 / 多 URL / JSON 等 | 既有路径 | **不变**(C/D 走同一 Dialog) | 不动 |

## 4. Design

### 4.1 Architecture 概览

```
+-----------------------------+        +----------------------------+
| DownloadsView (XAML)        |        | DownloadToModelsDialog     |
| - ImportText 多行 TextBox    |        | - 新增 Subfolder TextBox   |
| - 顶部 header + preview      |        | - 新增 CustomFileName TB   |
+-------------+---------------+        +-------------+--------------+
              |                                      |
              v                                      v
+-----------------------------+        +----------------------------+
| DownloadsViewModel          |        | DownloadToModelsDialogVM   |
| - ImportFromTextAsync       |        | - 已有: KindOptions (加 Other)|
|   - 3-tuple 分支 (新增       |        | - 已有: SelectedKindOption  |
|     Other fall through)     |        | - 新增: Subfolder (string)  |
| - ResolveKindAndEnqueueAsync|        | - 新增: CustomFileName      |
|   (接受 4-tuple 返)         |        | - 已有: FinalPathPreview    |
| - BuildEnqueueTargetPath    |        |   改用 BuildTargetPath      |
|   (接受 customSubfolder,    |        +----------------------------+
|    customFileName override) |                     ^
+-------------+---------------+                       |
              |                                       |
              v                                       |
+-----------------------------+        +----------------------------+
| DownloadsQueueService       |        | ModelsPathHelper (新)      |
| - Enqueue(model, ver, kind, |        | - static BuildTargetPath   |
|   targetPath)  [签名不动]    |        |   (modelsDir, subfolder,    |
+-----------------------------+        |    fileName)                |
                                      +----------------------------+
              ^
              |
              v
+-----------------------------+
| MainViewModel               |
| - ShowDownloadToModelsDialog|
|   AndEnqueueAsync 返 4-tuple |
+-----------------------------+
```

### 4.2 New Component: `ModelsPathHelper`

提一个 static helper,Dialog preview 和 enqueue 实际拼路径共用,**严格保证两边一致**。

```csharp
namespace ComfyUI.Manager.Services;

/// <summary>v1.0.0.x (2026-09-22) T52 v5:Dialog preview 与 QueueService Enqueue 共用
/// 路径模板,避免用户改 subfolder 后实际下载位置跟 preview 不一致。
/// 模板:&lt;modelsDir&gt;/&lt;subfolder&gt;/&lt;fileName&gt;</summary>
public static class ModelsPathHelper
{
    public static string BuildTargetPath(string modelsDir, string subfolder, string fileName)
    {
        if (string.IsNullOrEmpty(modelsDir))
            throw new ArgumentException("modelsDir 不能为空", nameof(modelsDir));
        if (string.IsNullOrEmpty(subfolder))
            throw new ArgumentException("subfolder 不能为空", nameof(subfolder));
        if (string.IsNullOrEmpty(fileName))
            throw new ArgumentException("fileName 不能为空", nameof(fileName));
        return Path.Combine(modelsDir, subfolder, fileName);
    }

    /// <summary>3 元组文件名默认:{Sanitize(Title)}-{VersionName}.safetensors</summary>
    public static string DefaultFileName(string modelTitle, string versionName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleanSanitize = new string(modelTitle.Where(c => !invalid.Contains(c)).ToArray())
            .Replace(' ', '_');
        var cleanVersion = new string(versionName.Where(c => !invalid.Contains(c)).ToArray())
            .Replace(' ', '_');
        return $"{cleanSanitize}-{cleanVersion}.safetensors";
    }
}
```

### 4.3 `DownloadToModelsDialogViewModel` 扩展

**新增字段**(在已有 `SelectedKindOption` 等旁边):

```csharp
// === 新增 ===
private static readonly char[] InvalidSubfolderChars =
    Path.GetInvalidPathChars().Concat(new[] { '/', '\\' }).ToArray();
private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

private string _subfolder = "";
public string Subfolder
{
    get => _subfolder;
    set
    {
        if (_subfolder == value) return;
        _subfolder = value ?? "";
        OnPropertyChanged();
        OnPropertyChanged(nameof(IsSubfolderValid));
        OnPropertyChanged(nameof(FinalPathPreview));
    }
}

private string _customFileName = "";
public string CustomFileName
{
    get => _customFileName;
    set
    {
        if (_customFileName == value) return;
        _customFileName = value ?? "";
        OnPropertyChanged();
        OnPropertyChanged(nameof(IsFileNameValid));
        OnPropertyChanged(nameof(FinalPathPreview));
    }
}

public bool IsSubfolderValid =>
    !string.IsNullOrEmpty(_subfolder) && _subfolder.IndexOfAny(InvalidSubfolderChars) < 0
    && _subfolder != "." && _subfolder != "..";

public bool IsFileNameValid =>
    !string.IsNullOrEmpty(_customFileName) && _customFileName.IndexOfAny(InvalidFileNameChars) < 0
    && !_customFileName.EndsWith('.') && !_customFileName.Contains("..");

/// <summary>v1.0.0.x (2026-09-22) T52 v5:文件名前缀不能是「.」或「..」等合法但
/// 危险的相对路径;用 Path.GetFullPath 验证拼起来后还在 modelsDir 下。</summary>
public bool IsPathSafe
{
    get
    {
        if (!IsSubfolderValid || !IsFileNameValid) return false;
        try
        {
            var full = Path.GetFullPath(Path.Combine(_modelsDir, _subfolder, _customFileName));
            var root = Path.GetFullPath(_modelsDir);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
```

**修改字段**:

```csharp
// SelectedKindOption setter 末尾:同时更新默认 Subfolder
public ModelKindOption SelectedKindOption
{
    get => _selectedKindOption;
    set
    {
        if (_selectedKindOption == value) return;
        _selectedKindOption = value;
        OnPropertyChanged();
        // v5:Kind 切换 → 重置 Subfolder 默认值(若 Subfolder 还没改 / 跟旧 kind subfolder 一致)
        ResetSubfolderIfStillDefault(value.Subfolder);
        UpdateFinalPathPreview();
    }
}
```

```csharp
// 新增私有方法
private void ResetSubfolderIfStillDefault(string newDefault)
{
    // 如果当前 Subfolder 是上一次 Kind 的 subfolder,自动 reset 到新 Kind 的 subfolder
    // (用户主动改过的不动 —— 跟 CustomFileName 同款 "smart reset" 策略)
    if (_subfolderWasAutoSet || string.IsNullOrEmpty(_subfolder))
    {
        _subfolder = newDefault;
        _subfolderWasAutoSet = true;
        OnPropertyChanged(nameof(Subfolder));
    }
}

private bool _subfolderWasAutoSet = true;
```

**改写 `UpdateFinalPathPreview`**:

```csharp
private void UpdateFinalPathPreview()
{
    try
    {
        FinalPathPreview = ModelsPathHelper.BuildTargetPath(
            _modelsDir, _subfolder, _customFileName);
    }
    catch (ArgumentException)
    {
        FinalPathPreview = "<invalid>";
    }
}
```

**修改 ctor**:

```csharp
public DownloadToModelsDialogViewModel(
    ModelEntry model,
    ModelVersionEntry version,
    string modelsDirectory,
    Func<ModelDownloader> downloaderFactory,
    AppLogger? logger = null,
    string civitaiToken = "")
{
    // ... 既有 ...
    _subfolder = _selectedKindOption.Subfolder;  // 默认 kind subfolder
    _subfolderWasAutoSet = true;
    _customFileName = ModelsPathHelper.DefaultFileName(model.Title, version.Name);
    UpdateFinalPathPreview();
    // ... 既有 command 构造 ...
}
```

### 4.4 `KindOptions` 加 Other

`ModelKindOption.BuildAll()` 已经构建 7 种;**新增 Other**:

```csharp
// Models/ModelKindOption.cs BuildAll() 内追加
new ModelKindOption { Kind = ModelKind.Unknown, DisplayName = "Other", Subfolder = "other" }
```

(DisplayName 跟现有中文友好名区分,这里 Other 用英文保持跟其他枚举 DisplayName 风格一致;
Subfolder = "other" 跟 `KindToSubfolder` 的默认 fallback 一致)

### 4.5 `DownloadToModelsDialog.xaml` 新增 UI

在「下载到子目录」RadioButton 组下方加:

```xml
<!-- v1.0.0.x (2026-09-22) T52 v5:用户可手动覆盖子目录 -->
<TextBlock Text="子目录" FontWeight="Bold" FontSize="11"
           Foreground="{DynamicResource OutlineBrush}" Margin="0,12,0,4" />
<DockPanel>
    <TextBlock DockPanel.Dock="Right" Text="💡 Kind 决定默认值,可改"
               FontSize="10" Foreground="{DynamicResource OutlineBrush}"
               VerticalAlignment="Center" Margin="8,4,0,0" />
    <TextBox Text="{Binding Subfolder, UpdateSourceTrigger=PropertyChanged}"
             FontFamily="Consolas" FontSize="11"
             ToolTip="子目录名(可改,默认按 Kind 自动;Other 类型请自定义)"
             BorderBrush="{Binding IsSubfolderValid, Converter={StaticResource BoolToErrorBrushConverter}}" />
</DockPanel>
```

在「将下载到」上方加:

```xml
<!-- v1.0.0.x (2026-09-22) T52 v5:用户可改文件名 -->
<TextBlock Text="文件名" FontWeight="Bold" FontSize="11"
           Foreground="{DynamicResource OutlineBrush}" Margin="0,12,0,4" />
<TextBox Text="{Binding CustomFileName, UpdateSourceTrigger=PropertyChanged}"
         FontFamily="Consolas" FontSize="11"
         ToolTip="落盘文件名(含扩展名,默认 Title-VersionName.safetensors)"
         BorderBrush="{Binding IsFileNameValid, Converter={StaticResource BoolToErrorBrushConverter}}" />
```

修改「确定」按钮启用条件:

```xml
<!-- 既有的 IsEnabled 改为:CanConfirm AND IsPathSafe -->
<Button Content="确定"
        Command="{Binding ConfirmCommand}"
        IsEnabled="{Binding CanConfirmWithSafePath, Mode=OneWay}"
        Style="{StaticResource MaterialButton}" />
```

```csharp
// VM 新增
public bool CanConfirmWithSafePath => CanConfirm && IsPathSafe;
```

(若没现成 `BoolToErrorBrushConverter`,就在 App.xaml 加一个简单 IValueConverter,
True → OutlineBrush / False → ErrorBrush。)

### 4.6 `DownloadsViewModel` 改动

**新增/修改的 helper**:

```csharp
// 既有的 BuildEnqueueTargetPath 加 2 个 optional 参数
private string BuildEnqueueTargetPath(ModelEntry entry, ModelVersionEntry version, ModelKind kind,
    string? customSubfolder = null,
    string? customFileName = null)
{
    var subfolder = customSubfolder ?? KindToSubfolder(kind);
    var fileName = customFileName ?? ModelsPathHelper.DefaultFileName(entry.Title, version.Name);
    return ModelsPathHelper.BuildTargetPath(_settings.DefaultModelsDirectory ?? "", subfolder, fileName);
}
```

**升级 Dialog 工厂签名** (`MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync`):

```csharp
public async Task<(ModelKind kind, DownloadToModelsDialogViewModel.DownloadMode mode,
                   string subfolder, string fileName)> ShowDownloadToModelsDialogAndEnqueueAsync(
    ModelEntry model, ModelVersionEntry version)
{
    // ... 既有 dialog 构造 ...
    var ok = dialog.ShowDialog() == true;
    if (!ok)
    {
        return (ModelKind.Unknown, DownloadToModelsDialogViewModel.DownloadMode.Cancel, "", "");
    }
    var kind = dialogVm.SelectedKindOption?.Kind ?? ModelKind.Checkpoint;
    return (kind, dialogVm.SelectedMode, dialogVm.Subfolder, dialogVm.CustomFileName);
}
```

**升级 `DownloadsViewModel._showDialog` 类型**:

```csharp
// 从 Func<ModelEntry, ModelVersionEntry, Task<(ModelKind, DownloadMode)>>
// 升级到:
// Func<ModelEntry, ModelVersionEntry, Task<(ModelKind, DownloadMode, string, string)>>
```

**升级 `ResolveKindAndEnqueueAsync`**:

```csharp
private async Task<bool> ResolveKindAndEnqueueAsync(ModelEntry entry, ModelVersionEntry version,
    bool allowMultiRecordSuccess, string logTag)
{
    ImportedModel = entry;
    var (kind, mode, subfolder, fileName) = await _showDialog(entry, version).ConfigureAwait(true);
    if (mode == DownloadToModelsDialogViewModel.DownloadMode.Cancel)
        return allowMultiRecordSuccess;
    var targetPath = BuildEnqueueTargetPath(entry, version, kind, customSubfolder: subfolder, customFileName: fileName);
    _queue.Enqueue(entry, version, kind, targetPath);
    _logger?.Info("downloads",
        $"{logTag}: {entry.Title} {version.Name} → {kind} subfolder={subfolder} file={fileName}");
    return true;
}
```

`EnqueueVersionAsync` 同步改 (line 588-602)。

### 4.7 `ImportFromTextAsync` 3-元组 fall through 分支

`ParseTypeNameUrlRecordTriples` 当前 logic:
- 行数整除 3 + 每组合法 → 返回 triples list
- 否则 → 返回空 list (atomic reject)

**v5 改为**:
- 行数整除 3 但 type 无效 → **不** atomic reject,改 fall through 单 record 路径
- 其他非法(URL 不是 http、非 3 行 / 6 行 / 9 行...) → 仍 atomic reject

> **Ruling (self-review)**:`ParseTypeNameUrlRecordTriples` 加 optional 参数 `atomicRejectOnInvalidType: bool = true` 保持既有 v4 签名兼容;v5 调用方显式 `ParseTypeNameUrlRecordTriples(records, atomicRejectOnInvalidType: false)`。这样 v4 的 17 个 TripleLineFormat 测试零改动。
> 
> **Ruling (self-review)**:3-元组 fall through 单 record 路径,每条 type 无效 record **单独弹 Dialog**(而不是把整 batch 合并一条 URL list 给用户)。理由:per-record Dialog 已经验证 partial success 工作(T52 v2 t10),`ImportedModel` 只能持一条 entry,合并到 list 会要求 VM 维护 list 状态,远超 v5 scope。

```csharp
// EnqueueTypeNameUrlGroupsAsync 改造 (line 487-586)
private async Task EnqueueTypeNameUrlGroupsAsync(List<string> records)
{
    // v5:行数整除 3 但 type 无效 → fall through 单 record(弹 Dialog 让用户选 subfolder)
    var triples = ParseTypeNameUrlRecordTriples(records, atomicRejectOnInvalidType: false);
    if (triples.Count == 0)
    {
        // 整个 records 不是合法 3-元组 → fall through 到下层多 URL / 双行 / 单 record
        ImportError = "❌ 粘贴内容不是合法 3-元组格式(类型/名称/URL),也未识别为多 URL 或双行格式。";
        return;
    }

    int successCount = 0;
    ModelEntry? lastImported = null;
    foreach (var (kind, name, url) in triples)
    {
        // ... 既有 url 解析 ...
        var entry = ...;  // HF/CivitAI/其他
        if (entry is null)
        {
            _logger?.Warn("downloads", $"3 元组 type={kind} name={name} url={url} 解析失败,跳过");
            continue;
        }

        if (kind is null)
        {
            // v5:User 没指定 kind → 弹 Dialog 让用户选 kind + subfolder + fileName
            ImportedModel = entry;
            var ok = await ResolveKindAndEnqueueAsync(entry, entry.Versions.First(), allowMultiRecordSuccess: true, logTag: "3-tuple-other");
            if (ok) successCount++;
        }
        else
        {
            // 已知 kind → 仍自动入对应 subfolder (T52 v4 行为)
            // 但 fileName 改用 ModelsPathHelper.DefaultFileName 跟 Dialog 一致
            var version = entry.Versions.First();
            var targetPath = BuildEnqueueTargetPath(entry, version, kind.Value);
            _queue.Enqueue(entry, version, kind.Value, targetPath);
            successCount++;
            lastImported = entry;
        }
    }
    // ... 既有 successCount / ImportedModel 设置 ...
}
```

### 4.8 Error Handling

| 错误 | 行为 |
|---|---|
| Subfolder 含 `Path.GetInvalidPathChars()` 或 `/` `\` | TextBox 红边框,IsPathSafe=false,Confirm 禁用 |
| FileName 含 `Path.GetInvalidFileNameChars()` 或以 `.` 结尾 / 含 `..` | TextBox 红边框,IsPathSafe=false,Confirm 禁用 |
| User 改 Subfolder / FileName 导致拼出路径不在 `modelsDir` 下(Path.GetFullPath startsWith 检查) | Confirm 禁用 |
| Kind=Other,Subfolder="other" (默认) | 合法,允许 |
| Kind=Lora,Subfolder="loras" (默认) | 合法,允许 |
| Kind=Other,Subfolder="my-custom" | 合法,允许 |
| User Cancel Dialog (按 X / 按取消) | DialogResult=false → 返 `Cancel` 元组 → 不入队 |

### 4.9 Testing Strategy

**`DownloadToModelsDialogViewModelTests`** (新加 6 个):
1. `OtherKind_InKindOptions_IsSelectable` — 验证 ModelKindOption.BuildAll() 含 Other
2. `Subfolder_DefaultsToSelectedKindSubfolder` — 验证 ctor 后 Subfolder = SelectedKindOption.Subfolder
3. `CustomFileName_DefaultsToTitleVersionName` — 验证 ctor 后 CustomFileName = "title-version.safetensors"
4. `Subfolder_KindSwitch_ResetsToNewKindSubfolder` — Lora→Other,Subfolder 自动重置
5. `Subfolder_UserEdited_KindSwitchDoesNotOverwrite` — User 改后 Kind 切换不覆盖
6. `FinalPathPreview_UsesModelsPathHelper_Template` — 验证 preview 跟 BuildTargetPath 一致

**`DownloadsViewModelTests`** (新加 8 个):
1. `DialogCustomPath_DefaultSubfolderFromKind_LoraGoesToLoras`
2. `DialogCustomPath_DefaultFileName_FromTitleVersion`
4. `DialogCustomPath_CustomSubfolder_OverridesKindDefault`
5. `DialogCustomPath_CustomFileName_OverridesTitleVersion`
6. `TripleLineFormat_OtherType_FallsThroughToSingleRecord_DialogShown`
7. `TripleLineFormat_OtherType_DefaultSubfolderIsOther`
8. `TripleLineFormat_OtherType_UserPicksSubfolder_BuildsCustomPath`

**回归测试 (既有,必须 pass)**:
- T52 v4 TripleLineFormat 17 tests
- T52 v3 HuggingFaceDirectLink 4 tests
- T52 v2 bug-a 4 tests
- 双行 / 多 URL 既有测试
- `DownloadToModelsDialogViewModelTests` 既有测试 (T51 + T52 v2 加的)

## 5. Files Touched

| 文件 | 改动 | 行数预估 |
|---|---|---|
| `src-wpf/.../Services/ModelsPathHelper.cs` | 新建 | +35 |
| `src-wpf/.../Models/ModelKindOption.cs` | 加 Other | +3 |
| `src-wpf/.../ViewModels/DownloadToModelsDialogViewModel.cs` | 加 Subfolder/CustomFileName/validation/Confirm gate;改 ctor/UpdateFinalPathPreview | +75/-15 |
| `src-wpf/.../Views/DownloadToModelsDialog.xaml` | 加 Subfolder / CustomFileName TextBox;改 Confirm IsEnabled | +25/-2 |
| `src-wpf/.../Converters/BoolToErrorBrushConverter.cs` | 新建(若没现成) | +20 |
| `src-wpf/.../App.xaml` | 注册 BoolToErrorBrushConverter(若新建) | +3 |
| `src-wpf/.../ViewModels/MainViewModel.cs` | `ShowDownloadToModelsDialogAndEnqueueAsync` 返 4-tuple | +5/-3 |
| `src-wpf/.../ViewModels/DownloadsViewModel.cs` | `BuildEnqueueTargetPath` 加 override;`ResolveKindAndEnqueueAsync`/`EnqueueVersionAsync` 升级;`EnqueueTypeNameUrlGroupsAsync` 加 fall through | +60/-25 |
| `tests-wpf/.../ViewModels/DownloadToModelsDialogViewModelTests.cs` | 6 新测试 | +120 |
| `tests-wpf/.../ViewModels/DownloadsViewModelTests.cs` | 8 新测试 | +200 |
| **合计** | **9-10 files** | **+545/-45** |

## 6. Rulings (brainstorming 时已 confirm)

1. **Dialog `FinalPathPreview` 跟 `BuildEnqueueTargetPath` 严格 align** — 提 `ModelsPathHelper.BuildTargetPath` static helper 两边共用。
2. **"Other" Kind 进 `KindOptions`**,跟 7 种主类型并列 — 跟现有 UX 一致。
3. **Subfolder / CustomFileName TextBox 直接绑**(不引 Popup 文件浏览器)。
4. **3-元组 type 无效 → fall through 单 record 弹 Dialog**(而非 atomic reject)。
5. **文件名 default 策略**:`{Sanitize(Title)}-{VersionName}.safetensors`(跟现有 BuildEnqueueTargetPath 行为一致)。
6. **调用方签名升级** `(kind, mode)` → `(kind, mode, subfolder, fileName)` 影响 `ResolveKindAndEnqueueAsync` + `EnqueueVersionAsync` + `ShowDownloadToModelsDialogAndEnqueueAsync` 3 处。

## 7. Out of Scope (跟进项,非本次)

- 多 record "统一 Dialog"(用户一次弹窗批量选) — 不在 v5 scope
- "我的常用子目录"preset dropdown — 不在 v5 scope
- 路径冲突检测(同名文件已存在 → 提示) — 不在 v5 scope,ModelDownloader 内部处理
- CivitAI / HF model page 拉到完整 subfolder 推荐 — 不在 v5 scope

## 8. Risks

| Risk | Mitigation |
|---|---|
| TextBox 输入验证规则不全 (e.g. Windows reserved names CON, PRN, AUX, NUL, COM1-9, LPT1-9) | `IsPathSafe` 用 `Path.GetFullPath` startsWith 检查 + reserved name 列表 |
| `ModelsPathHelper.BuildTargetPath` 跟 `BuildEnqueueTargetPath` 在某个 path 行为发散 | 强制两边都用 BuildTargetPath,移除既有硬编码 Path.Combine 重复 |
| `Other` Kind 在 marketplace 入口 ctor 时 `entry.Kind=Unknown` 默认到 Other | 确认 `KindOptions.FirstOrDefault(k => k.Kind == model.Kind) ?? KindOptions[0]` 现有逻辑:entry.Kind 实际不会是 Unknown(API 拉到的 Kind 至少 7 种之一),所以 Other 默认只在手动入 Dialog 才出现 |
| 既有 17 个 TripleLineFormat 测试需要全部 pass | v5 改动不破坏 3-元组 type 已知路径(`EnqueueTypeNameUrlGroupsAsync` 已知 kind 分支不变),只新增 fall through 分支 |
| `BuildEnqueueTargetPath` 加 optional 参数破坏既有测试签名 | 既有用法 `BuildEnqueueTargetPath(entry, version, kind)` 不传 optional → 行为不变;既有 32 + 17 测试无破坏 |

## 9. Acceptance Criteria

1. ✅ 3-元组 type="lora" → 自动入 `loras/{title-version}.safetensors`,无 Dialog
2. ✅ 3-元组 type="other" (或无效) → 弹 Dialog,Subfolder 默认 "other",User 可改
3. ✅ 单条 CivitAI 直链 → 弹 Dialog,Subfolder 默认 entry.Kind subfolder,可改
4. ✅ 单条 HF 直链 → 同上
5. ✅ Dialog 内 Subfolder / FileName TextBox 输入非法字符 → Confirm 禁用 + 红边框
6. ✅ Dialog 关闭后实际 `_queue.Enqueue(targetPath)` 跟 Dialog 内 FinalPathPreview 完全一致
7. ✅ Cancel Dialog → 不入队,ImportedModel 仍保留卡片
8. ✅ 既有的 17 (TripleLineFormat) + 4 (HuggingFaceDirectLink) + 4 (Bug A) 测试 0 regression
9. ✅ Focused test suite 0 err build
10. ✅ 不 push / 不 publish / 不 rebuild staging(per `feedback_no_publish_without_asking.md`)