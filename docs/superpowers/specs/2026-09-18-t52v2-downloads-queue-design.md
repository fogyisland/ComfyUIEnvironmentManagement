# T52 v2 模型下载队列 — Design Spec

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task.

**Date:** 2026-09-18
**Branch:** `t52-redesign`
**Base:** T52 v1 (`ef2a1986f` — 8 task commits, build 0 err, 60/60 + 76/76 tests PASS)
**Predecessor spec:** `2026-09-18-t52-model-downloads-menu-design.md` (T52 v1 — JSON 文本框 + 弹 Dialog UX)

---

## 1. Context

T52 v1 ship 后的用户反馈(2026-09-18):
> 这个界面一点也不想个下载网站啊

T52 v1 实现是「文本框 + Import 按钮 + 版本列表」,功能正确但 UX 像表单,不像下载站(v1 spec §2 §3.2)。用户参考 GitHub Releases / HuggingFace / Civitai / SwarmUI —— 这些站点的视觉锚点是:

- **醒目 hero 区 + 进度可视化**(进度条 / 速度 / ETA)
- **并发下载可见**(多 item 并行状态)
- **队列管理**(active / completed / failed 三状态)
- **历史记录**(已完成可打开文件夹)

第二项功能需求(同样 2026-09-18):
> 因为我们也有可能是直接贴从 civital 的模型网址

T52 v1 只支持 JSON 文本粘贴。civitai.com 模型 URL 直接粘贴也该走同一入口。

**T52 v2 目标**:重做 DownloadsView XAML 为「下载站风格」+ 加快队列管理 + 加 CivitAI/HF URL 直接粘贴入口。

---

## 2. 关键参考(reuse)

| 现有实现 | 路径 | 用法 |
|---|---|---|
| `ModelDownloader.DownloadAsync` (T51 task 5) | `src-wpf/ComfyUI.Manager/Services/ModelDownloader.cs` | **直接复用** — 单文件 + ct + progress + kind override 全在 |
| `DownloadToModelsDialog` + ViewModel | `src-wpf/.../Views/DownloadToModelsDialog.xaml(.cs)` + `DownloadToModelsDialogViewModel.cs` | **复用 Dialog**(用户选 kind 子目录 + 进度条) |
| `MainViewModel.ShowDownloadToModelsDialogAsync` | `src-wpf/.../ViewModels/MainViewModel.cs:851` | **加新 overload**:enqueue path(不直接 DownloadAsync) |
| `IModelSource` interface | `src-wpf/.../Services/ModelSources/IModelSource.cs` | **加 method** `GetByIdAsync(string id, ct)` |
| `CivitAiModelSource` / `HuggingFaceModelSource` | `Services/ModelSources/CivitAiModelSource.cs` / `HuggingFaceModelSource.cs` | **加 GetByIdAsync 实现** |
| `Settings.cs` field template | `src-wpf/.../Models/Settings.cs` | 加 `MaxConcurrentDownloads : int = 2` + Clone 镜像 |
| `SettingsViewModel.cs:1061` | `src-wpf/.../ViewModels/SettingsViewModel.cs` | 加 property + MarkDirty |
| `SettingsDefaults.cs:185-205` | `src-wpf/.../Infrastructure/SettingsDefaults.cs` | 不需要 Resolve(int 无路径概念) |
| `DownloadsRepository` pattern | `src-wpf/.../Data/DownloadsRepository.cs` (新建) | 类似 T42 NodelistSourceConfig 但 JSON |
| `MaterialButton` style | `src-wpf/.../Resources/Theme.xaml:111` | XAML 复用 |
| `BoolToVisibility` / `InverseBoolToVisibility` / `NullToVisibility` / `RelativeTime` / `IsoDateTimeConverter` | Theme.xaml | XAML 复用 |
| `SizeDisplay` helper in `ModelVersionEntry` | `Models/ModelEntry.cs:156` | 用于 human-readable 大小 |
| `T46 LocalModels chips 3D style` | `Views/LocalModelsView.xaml:29-62` | TabControl TabItem 选中态镜像 |
| `T51 Ruling 8 DataContext inheritance` (T51 ledger) | precedent | 任何 ItemsControl.Command 绑外层 command 用 `RelativeSource AncestorType=UserControl` |

---

## 3. 设计

### 3.1 Component 拆分

#### 3.1.1 `DownloadsQueueService`(核心 service,新文件)

**职责**:内存队列管理 + 并发调度 + 持久化 + 进度回调

**Path**: `src-wpf/ComfyUI.Manager/Services/DownloadsQueueService.cs`

**State**:
```csharp
public ObservableCollection<DownloadItem> Active { get; }    // Downloading / Paused / Queued
public ObservableCollection<DownloadItem> Completed { get; }
public ObservableCollection<DownloadItem> Failed { get; }

private ConcurrentDictionary<Guid, DownloadItem> _lookup { get; }  // Id → item
private SemaphoreSlim _slots;     // 当前 MaxConcurrent
private readonly ModelDownloader _downloader;
private readonly DownloadsRepository _repo;
private readonly string _modelsDir;
private readonly AppLogger? _logger;
private CancellationTokenSource _shutdownCts;  // app 关闭时取消所有
```

**Public API**:
```csharp
public Task LoadFromDiskAsync(CancellationToken ct);          // 启动读 JSON
public Task SaveToDiskAsync(CancellationToken ct);            // 写 JSON(debounced)

public DownloadItem Enqueue(ModelEntry model, ModelVersionEntry version, ModelKind kind);
public void Pause(Guid id);                                    // 仅 Active 中 Downloading 项
public void Resume(Guid id);                                   // Paused → Queued → 重新调度
public void Cancel(Guid id);                                   // 任何状态 → Cancelled
public void Retry(Guid id);                                    // Failed → Queued → 重新调度
public void UpdateMaxConcurrent(int n);                        // Settings 改后调
```

**Concurrent scheduler**:
```csharp
private async Task RunWorkerLoopAsync(CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        await _slots.WaitAsync(ct);
        // 找下一个 Active 中 Queued 状态的 item → 转 Downloading
        // 调 ModelDownloader.DownloadAsync(...)
        // 完成 / 失败 / Cancel 移 collection
        // _slots.Release()
    }
}
```

**进度回调**:
- `IProgress<DownloadItemProgress>` 每 64KB chunk 触发(T51 现有)
- DownloadItem INPC 字段更新 BytesDownloaded / SpeedBps / EtaSeconds

#### 3.1.2 `DownloadItem : INotifyPropertyChanged`(持久化 DTO,新文件)

**Path**: `src-wpf/ComfyUI.Manager/Models/DownloadItem.cs`

**Fields**:
```csharp
public Guid Id { get; init; }
public string Title { get; init; }            // snapshot of ModelEntry.Title
public string Source { get; init; }           // snapshot
public string SourceId { get; init; }
public string VersionName { get; init; }
public long TotalBytes { get; init; }
public string TargetPath { get; init; }       // 完整目标路径
public ModelKind Kind { get; init; }
public DateTime CreatedAtUtc { get; init; }
public DateTime? CompletedAtUtc { get; set; }
public DownloadStatus Status { get; set; }    // Queued/Downloading/Paused/Completed/Failed/Cancelled

// 实时字段(progress 推)
public long BytesDownloaded { get; set; }
public double SpeedBps { get; set; }          // bytes per second, 滑动平均
public TimeSpan? Eta { get; set; }
public string? ErrorMessage { get; set; }

// Commands(供 XAML 直接 bind)
public ICommand PauseCommand { get; }
public ICommand ResumeCommand { get; }
public ICommand CancelCommand { get; }
public ICommand RetryCommand { get; }
public ICommand OpenFolderCommand { get; }

// Derived
public double ProgressPercent => TotalBytes > 0 ? (BytesDownloaded * 100.0 / TotalBytes) : 0;
public string ProgressText => $"{BytesDownloaded * 100.0 / Math.Max(TotalBytes, 1):F1}%";
public string SpeedDisplay => FormatSpeed(SpeedBps);
public string EtaDisplay => Eta is null ? "—" : FormatEta(Eta.Value);
public string SizeDisplay => FormatBytes(TotalBytes);
public bool CanPause => Status == DownloadStatus.Downloading;
public bool CanResume => Status == DownloadStatus.Paused;
public bool CanCancel => Status is DownloadStatus.Downloading or DownloadStatus.Paused or DownloadStatus.Queued;
public bool CanRetry => Status == DownloadStatus.Failed;
public bool CanOpenFolder => Status == DownloadStatus.Completed && !string.IsNullOrEmpty(TargetPath);
```

**Enum**:
```csharp
public enum DownloadStatus { Queued, Downloading, Paused, Completed, Failed, Cancelled }
```

#### 3.1.3 `DownloadsRepository`(JSON 持久化,新文件)

**Path**: `src-wpf/ComfyUI.Manager/Data/DownloadsRepository.cs`

**Path**: `<projectRoot>/config/downloads.json` (dev + release 路径一致 per `feedback_dev_vs_staging_separation.md`)

**API**:
```csharp
public async Task<List<DownloadItem>> LoadAsync(CancellationToken ct);
public async Task SaveAsync(IReadOnlyList<DownloadItem> items, CancellationToken ct);
```

**Serialize**:
- `System.Text.Json` + `WriteIndented = true` + `Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping`
- 字段 snake_case via `[JsonPropertyName]` (Mirror ModelEntry convention)

**Atomic write**:
```csharp
// 写 .tmp → File.Move(overwrite) → 防 crash 中途坏文件
var tmpPath = path + ".tmp";
File.WriteAllText(tmpPath, json);
File.Move(tmpPath, path, overwrite: true);
```

**File lock**: `FileShare.Read` 防 dev app 多实例 + retry 3x with 100ms delay

#### 3.1.4 `DownloadsView` XAML(重写)

**Path**: `src-wpf/ComfyUI.Manager/Views/DownloadsView.xaml`(完全重写,T52 v1 placeholder 替换)

**Layout**:
```
┌──────────────────────────────────────────────┐
│ Header: 📥 模型下载                          │
├──────────────────────────────────────────────┤
│ ┌─ TabControl ────────────────────────────┐  │
│ │ 📥 当前下载 (3) │ ✅ 已完成 (12) │ ❌ 失败 (1) │  │
│ ├──────────────────────────────────────────┤  │
│ │ Empty state OR model preview OR queue grid │  │
│ └──────────────────────────────────────────┘  │
├──────────────────────────────────────────────┤
│ Import zone: TextBox + 📋粘贴 + 导入按钮     │
│ 💡 提示文案                                  │
└──────────────────────────────────────────────┘
```

**State machine**:
- **ImportedModel == null**: 显示 import zone(主区域空白 OR 显示 paste prompt)
- **ImportedModel != null && Active empty**: 显示 imported model preview + version 列表 + 入队按钮(弹 Dialog)
- **Active / Completed / Failed 各自独立 Tab**:TabControl 切换可见性

**Tab1 当前下载**:
- `ItemsControl ItemsSource="{Binding Active}"`(Active ObservableCollection)
- ItemTemplate: 64×64 cover / Title+meta / ProgressBar / 速度+ETA / Pause+Cancel 按钮
- Empty state: "无正在进行的下载"

**Tab2 已完成**:
- `ItemsControl ItemsSource="{Binding Completed}"`
- ItemTemplate: compact row / Title+version / 大小 / ✓ 完成时间 / 📂 打开文件夹按钮
- Empty state: "暂无已完成下载"

**Tab3 失败**:
- `ItemsControl ItemsSource="{Binding Failed}"`
- ItemTemplate: row / 错误摘要 / [详情▼ Expander] / 🔄 Retry 按钮
- Empty state: "暂无失败下载"

#### 3.1.5 `DownloadsViewModel`(重写,T52 v1 完全替换)

**Path**: `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs`

**State**:
```csharp
public string ImportText { get; set; }                      // 用户输入
public ModelEntry? ImportedModel { get; set; }              // 解析后
public string? ImportError { get; set; }
public bool IsImporting => ImportedModel is not null;

public ObservableCollection<DownloadItem> Active { get; }    // 代理到 QueueService
public ObservableCollection<DownloadItem> Completed { get; }
public ObservableCollection<DownloadItem> Failed { get; }

public int ActiveCount => Active.Count;
public int CompletedCount => Completed.Count;
public int FailedCount => Failed.Count;

public ICommand ImportFromClipboardCommand { get; }
public ICommand ImportFromTextCommand { get; }
public ICommand EnqueueVersionCommand { get; }              // 新 — 弹 Dialog 入队
public ICommand ResetImportCommand { get; }
```

**Input 智能识别(Step:TryImportAsync)**:
```csharp
private async Task TryImportAsync()
{
    var text = ImportText.Trim();
    if (string.IsNullOrEmpty(text)) { ImportError = "请粘贴 URL 或 JSON"; return; }
    
    if (text.StartsWith("http://") || text.StartsWith("https://"))
    {
        var parsed = ModelUrlParser.Parse(text);
        if (parsed is null) { ImportError = "无法识别的 URL(支持 civitai.com/models/{id} 或 huggingface.co/{owner}/{repo})"; return; }
        var (source, id) = parsed.Value;
        var modelSource = _sources.FirstOrDefault(s => s.SourceKind == source);
        if (modelSource is null) { ImportError = $"{source} source 未启用"; return; }
        try
        {
            var entry = await modelSource.GetByIdAsync(id, _ct.Token);
            if (entry is null) { ImportError = $"未找到 {source} 模型 (id={id})"; return; }
            ImportedModel = entry;
            ImportError = null;
        }
        catch (HttpRequestException ex) { ImportError = $"网络错误:{ex.Message}"; }
        catch (Exception ex) { ImportError = $"{ex.GetType().Name}:{ex.Message}"; }
        return;
    }
    
    if (text.StartsWith("{"))
    {
        TryImportFromJson();   // T52 v1 7-class if 链逻辑
        return;
    }
    
    ImportError = "请粘贴 CivitAI/HF URL 或 JSON";
}
```

**EnqueueVersionCommand** (用户点 row 的 📥):
```csharp
private async Task EnqueueVersionAsync(ModelVersionEntry version)
{
    if (ImportedModel is null) return;
    
    // 弹 T51 Dialog 选 kind
    var (kind, mode) = await _mainVm.ShowDownloadToModelsDialogAndEnqueueAsync(ImportedModel, version);
    if (mode == DownloadMode.Cancel) return;
    
    var targetPath = BuildTargetPath(kind);   // 镜像 T51 UpdateFinalPathPreview
    _queueService.Enqueue(ImportedModel, version, kind, targetPath);
    ImportError = null;
}
```

#### 3.1.6 `ModelUrlParser`(新 helper)

**Path**: `src-wpf/ComfyUI.Manager/Services/ModelUrlParser.cs`

```csharp
public static class ModelUrlParser
{
    /// <summary>解析 URL → (source kind, identifier) 或 null。
    /// "https://civitai.com/models/12345" → (CivitAI, "12345")
    /// "https://civitai.com/models/12345?..." → (CivitAI, "12345")
    /// "https://huggingface.co/owner/repo" → (HuggingFace, "owner/repo")
    /// "https://huggingface.co/owner/repo/resolve/..." → (HuggingFace, "owner/repo")
    /// 其他 → null</summary>
    public static (ModelSourceKind source, string identifier)? Parse(string url);
}
```

#### 3.1.7 `IModelSource.GetByIdAsync`(接口 + 2 source 实现)

**Path**:
- 接口:`src-wpf/ComfyUI.Manager/Services/ModelSources/IModelSource.cs`(加 method)
- CivitAI:`src-wpf/.../CivitAiModelSource.cs`(加 implementation)
- HuggingFace:`src-wpf/.../HuggingFaceModelSource.cs`(加 implementation)

**新 method**:
```csharp
/// <summary>v1.0.0 T52 v2:URL → ModelEntry。identifier 由 source 内部定义:
/// CivitAI = numeric id (parsed from URL ".../models/{id}"),
/// HF = repo_id (parsed from URL ".../{owner}/{repo}").</summary>
Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct);
```

**CivitAI implementation**: HTTP GET `{baseUrl}/api/v1/models/{identifier}`,解析 response → ModelEntry(复用 SearchAsync 里那套 JSON mapping)

**HF implementation**: HTTP GET `{baseUrl}/api/models/{identifier}`, 复用 HF 现有 detail endpoint(已在 docstring 提)

#### 3.1.8 `MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync`(新 overload)

**Path**: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`(在 `ShowDownloadToModelsDialogAsync` 旁边加新 method)

**签名**:
```csharp
/// <summary>v1.0.0 T52 v2:弹 T51 dialog + 拿 user 选的 kind + 决定 mode("下载" / "加入队列" / "取消")。</summary>
public async Task<(ModelKind kind, DownloadMode mode)> ShowDownloadToModelsDialogAndEnqueueAsync(
    ModelEntry model, ModelVersionEntry version);
```

**Enum** (新,放 MainViewModel.cs 顶部):
```csharp
public enum DownloadMode { Download, Enqueue, Cancel }
```

**T51 Dialog 修改**:加 2 个 RadioButton + 返回 mode
- `DownloadToModelsDialog.xaml`: 底部加 RadioButton 「下载」/「加入队列」,默认 「加入队列」
- `DownloadToModelsDialogViewModel.cs`: 加 `SelectedMode` property + Dialog 返回元组

**T51 Dialog immutability caveat**:
- T51 Dialog **改默认行为**:原「下载」按钮(默认行为 = 选 kind → 下载)→ 加 2 个 RadioButton [下载 / 加入队列],**默认「加入队列」**(T52 v2 UX 决策 — queue-first 体验)
- T51 task 5 `ShowDownloadToModelsDialogAsync` 旧路径(ModelMarketplace 入口)仍可调 — 该路径的调用方不变,marketplace 入口 UX 不在 T52 v2 scope
- T51 原「下载」「取消」按钮删除(被 RadioButton + StartDownloadAsync 替代)— 是 **显式行为变更**,用户已批准「保留 Dialog,加 入队」

#### 3.1.9 `Settings.MaxConcurrentDownloads`(新字段)

**Path**:
- `src-wpf/.../Models/Settings.cs`(加字段 + Clone 镜像)
- `src-wpf/.../ViewModels/SettingsViewModel.cs`(加 property)
- `src-wpf/.../Views/SettingsView.xaml`(加 input + section)

**Field**:
```csharp
public int MaxConcurrentDownloads { get; set; } = 2;  // 1-4 范围
```

**Validation**: SettingsViewModel setter 校验 1-4 范围,违规 throw ArgumentOutOfRangeException → View 边界提示

**UI**: SettingsView 「下载」section 加 NumericUpDown 1-4 默认 2

---

### 3.2 T51 / T52 v1 改动边界

**T51 immutability**(commits `06f2ba3..998a9c3c`):
- `ModelDownloader.DownloadAsync` **不动**(T52 v2 复用 T51 task 5)
- `DownloadToModelsDialog.xaml(.cs)` **加 2 RadioButton + SelectedMode,默认「加入队列」**(T52 v2 显式行为变更 — 用户已批准「保留 Dialog,加 入队」)
- `DownloadToModelsDialogViewModel` **加 SelectedMode property + 双 RadioButton 处理**
- `MainViewModel.ShowDownloadToModelsDialogAsync` **不动**(T51 task 5 仍可用 — marketplace 入口走旧 path)
- `MainViewModel` **加新 overload** `ShowDownloadToModelsDialogAndEnqueueAsync` 返回 `(kind, mode)` 元组,Downloads 入口走新 path

**T52 v1 改动**:
- `DownloadsView.xaml` **完全重写**(v1 placeholder + 3 状态 UI 删)
- `DownloadsViewModel.cs` **完全重写**(URL 识别 + Enqueue + 代理 QueueService collection)
- `ModelMarketplaceView.xaml` **不改**(T52 v1 task 8 📋 binding 保留 — 用户在 marketplace 复制 JSON 仍走 📋)
- `MainViewModel.cs:807` `ShowModelsCommand` 保留(Models tab 不变)
- `MainViewModel.cs:819-843` `ShowDownloadsCommand` 保留(只改 `ShowDownloads()` 内部,不再 `new DownloadsView`,而是 `new DownloadsView { DataContext = new DownloadsViewModel(...) }`,让 DownloadsViewModel 持有 QueueService 引用)

**IModelSource 改动边界**:
- 接口加 1 个 method `GetByIdAsync`,**不改旧 method**
- 2 个 source 各加 implementation,内部复用现有 JSON mapping 代码

---

### 3.3 Data Flow 完整路径

```
用户粘贴 URL 或 JSON 到 TextBox
  ↓ ImportFromTextCommand
DownloadsViewModel.TryImportAsync()
  ↓ URL → ModelUrlParser.Parse → (CivitAI/HF, id)
  ↓     ↓ IModelSource.GetByIdAsync(id, ct) → ModelEntry
  ↓ JSON → JsonSerializer.Deserialize<ModelEntry>(T52 v1 7-class if)
  ↓
ImportedModel 落定
  ↓
UI 显示 model preview + version 列表(每个 row 有 [📥 下载] 按钮)
  ↓ 用户点 row 📥 → EnqueueVersionCommand
MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync(model, version)
  ↓ 弹 T51 Dialog
  ↓ 用户选 kind 子目录 + RadioButton [下载 / 加入队列]
  ↓ 用户点 [确定] / [取消]
  ↓
返回 (kind, mode)
  ↓ mode = "下载" → 现有 StartDownloadAsync 行为(同步,Dialog 内)
  ↓ mode = "加入队列" → DownloadsQueueService.Enqueue(model, version, kind)
    → DownloadItem 加进 Active collection
    → Background worker (SemaphoreSlim(MaxConcurrent))
    → ModelDownloader.DownloadAsync(version, modelsDir, log, progress, kindOverride, ct)
    → Progress callback → DownloadItem INPC 更新
    → Complete → Active → Completed + SaveToDisk (debounced 500ms)
    → Fail → Active → Failed + SaveToDisk
    → Cancel → Active → Cancelled + SaveToDisk
  ↓ mode = "取消" → 不入队,清空 import text
```

---

### 3.4 错误处理

| 错误场景 | 处理 |
|---|---|
| URL 解析失败 | ImportError: "无法识别的 URL(支持 civitai.com/models/{id} 或 huggingface.co/{owner}/{repo})" |
| GetByIdAsync HttpRequestException | ImportError: "网络错误:{ex.Message}" |
| GetByIdAsync 404 | ImportError: "未找到 {source} 模型 (id={id})" |
| GetByIdAsync source 未启用 | ImportError: "{source} source 未启用" |
| JSON 反序列化 7 类错 | 复用 T52 v1 7-class if 链 |
| Kind 选择 dialog 取消 | 不入队,清空 ImportText |
| Downloader HttpRequestException | DownloadItem.ErrorMessage = ex.Message, status=Failed, 自动 SaveToDisk |
| Downloader IOException | 同上 |
| Downloader OperationCanceledException | status=Cancelled (Pause/Cancel 触发), 自动 SaveToDisk |
| JSON 写盘 IOException | log warn, UI 继续(in-memory 状态保留),用户下次启动重 save |
| JSON 读盘 JsonException | log error, 启动空 state(用户可重新 import) |
| JSON 读盘 file lock | retry 3x with 100ms delay, 全失败 log error + 启动空 state |
| Settings.MaxConcurrent 范围外 | SettingsViewModel setter 校验, 违规 throw → View 边界提示 |
| Dev app 多实例 file lock | FileShare.Read + retry 3x |
| App crash mid-write | atomic write (write .tmp → File.Move overwrite),防坏文件 |

---

### 3.5 测试

**`DownloadsQueueServiceTests`** (12 cases):
1. Enqueue_AddsToActive
2. Enqueue_RespectsMaxConcurrent_Only2RunAtOnce
3. Pause_StopsActiveTransfer_StaysPaused
4. Resume_RestartsDownload_PreservesItem
5. Cancel_MovesToCancelledState
6. Retry_FromFailed_ResetsAndReEnqueues
7. MultipleEnqueue_QueuesBehindActive
8. UpdateMaxConcurrent_PicksUpNewLimit
9. Progress_Callback_UpdatesItemFields
10. Completed_MovesToCompletedCollection
11. Failed_MovesToFailedCollection
12. SaveLoad_RoundTrip_PreservesAllItems

**`DownloadsRepositoryTests`** (5 cases):
1. SaveAsync_WritesValidJson
2. LoadAsync_RestoresItems
3. LoadAsync_MissingFile_ReturnsEmpty
4. LoadAsync_CorruptFile_LogsAndReturnsEmpty
5. SaveAsync_ConcurrentCalls_NoCorruption

**`ModelUrlParserTests`** (8 cases):
1. Parse_CivitaiUrl_ReturnsCivitAI
2. Parse_CivitaiUrlWithQueryString_ExtractsId
3. Parse_HuggingFaceUrl_ReturnsHuggingFace
4. Parse_HuggingFaceUrlWithPath_ExtractsOwnerRepo
5. Parse_UnknownUrl_ReturnsNull
6. Parse_EmptyString_ReturnsNull
7. Parse_NonHttpUrl_ReturnsNull
8. Parse_LowercaseScheme_Accepts

**`ModelSourceGetByIdAsyncTests`** (CivitAI + HF 各 3 cases):
- CivitAI: valid id → ModelEntry / 404 → null / network fail → throws
- HF: valid repo_id → ModelEntry / 404 → null / network fail → throws

**`DownloadsViewModelTests`** (5 cases):
1. TryImportAsync_Url_DelegatesToGetByIdAsync
2. TryImportAsync_Json_DelegatesToJsonDeserialize
3. TryImportAsync_UnknownText_SetsImportError
4. EnqueueVersionCommand_OpensDialogThenEnqueues
5. CancelDownloadCommand_CallsQueueService

**总计**: 12 + 5 + 8 + 6 + 5 = **36 新 test cases**

---

## 4. 改动文件清单

**新增 6**:
1. `src-wpf/ComfyUI.Manager/Models/DownloadItem.cs` — DTO + INPC (~120 行)
2. `src-wpf/ComfyUI.Manager/Services/DownloadsQueueService.cs` — 核心 service (~250 行)
3. `src-wpf/ComfyUI.Manager/Services/ModelUrlParser.cs` — URL parser (~40 行)
4. `src-wpf/ComfyUI.Manager/Data/DownloadsRepository.cs` — JSON 持久化 (~100 行)
5. `src-wpf/ComfyUI.Manager/Models/DownloadStatus.cs` — enum (~10 行)
6. (XAML 重写 1) `src-wpf/.../Views/DownloadsView.xaml` — 完全重写 (~250 行)

**新增测试 5**:
7. `tests-wpf/.../Services/DownloadsQueueServiceTests.cs`
8. `tests-wpf/.../Data/DownloadsRepositoryTests.cs`
9. `tests-wpf/.../Services/ModelUrlParserTests.cs`
10. `tests-wpf/.../Services/ModelSources/CivitAiGetByIdAsyncTests.cs` + `HuggingFaceGetByIdAsyncTests.cs`
11. `tests-wpf/.../ViewModels/DownloadsViewModelTests.cs`(完全替换 T52 v1 同名 file)

**修改 8**:
12. `src-wpf/.../Views/DownloadsView.xaml.cs` — 替换 `DataContext = _downloadsViewModel`(T52 v1 pattern 改写,适配新 VM ctor)
13. `src-wpf/.../ViewModels/DownloadsViewModel.cs` — 完全重写
14. `src-wpf/.../ViewModels/MainViewModel.cs` — 加 `DownloadMode` enum + `ShowDownloadToModelsDialogAndEnqueueAsync` overload + 改 `ShowDownloads()` 内部构造新 VM
15. `src-wpf/.../ViewModels/DownloadToModelsDialogViewModel.cs` — 加 `SelectedMode` + RadioButton 处理
16. `src-wpf/.../Views/DownloadToModelsDialog.xaml` — 加 2 个 RadioButton(默认「加入队列」)
17. `src-wpf/.../Services/ModelSources/IModelSource.cs` — 加 `GetByIdAsync` method
18. `src-wpf/.../Services/ModelSources/CivitAiModelSource.cs` — 加 `GetByIdAsync` impl
19. `src-wpf/.../Services/ModelSources/HuggingFaceModelSource.cs` — 加 `GetByIdAsync` impl
20. `src-wpf/.../Models/Settings.cs` — 加 `MaxConcurrentDownloads` field + Clone 镜像
21. `src-wpf/.../ViewModels/SettingsViewModel.cs` — 加 property + 范围验证
22. `src-wpf/.../Views/SettingsView.xaml` — 加 numeric input

**Docs / 配置 1**:
23. `docs/superpowers/specs/2026-09-18-t52v2-downloads-queue-design.md` — 本 spec(已写)
24. `docs/superpowers/plans/2026-09-18-t52v2-downloads-queue.md` — plan (待写)

**总计**: 6 新源 + 1 新 XAML + 5 新 test files + 11 修改源 + 2 doc 文件

---

## 5. 实施顺序(依赖链)

| Task | 文件 | 依赖 |
|---|---|---|
| **T1** Settings.MaxConcurrentDownloads | Settings.cs + SettingsViewModel.cs + SettingsView.xaml | — |
| **T2** DownloadStatus enum + DownloadItem DTO | DownloadStatus.cs + DownloadItem.cs | — |
| **T3** ModelUrlParser + tests | ModelUrlParser.cs + tests | — |
| **T4** IModelSource.GetByIdAsync + CivitAI impl | IModelSource.cs + CivitAiModelSource.cs + tests | — |
| **T5** HuggingFace GetByIdAsync impl | HuggingFaceModelSource.cs + tests | T4(同 IModelSource 改) |
| **T6** DownloadsRepository + tests | DownloadsRepository.cs + tests | T2 |
| **T7** DownloadsQueueService + tests | DownloadsQueueService.cs + tests | T2 + T6 + T1 |
| **T8** T51 Dialog 加 RadioButton | DownloadToModelsDialog.xaml + ViewModel.cs | — |
| **T9** MainViewModel overload + DownloadMode enum + ShowDownloads() 改 | MainViewModel.cs | T2 + T7 + T8 |
| **T10** DownloadsViewModel 重写 + tests | DownloadsViewModel.cs + tests | T3 + T4 + T7 + T9 |
| **T11** DownloadsView.xaml 重写 | DownloadsView.xaml | T10 |
| **T12** Verification: build + focused tests + dev app smoke | — | T1-T11 |

**关键依赖**:
- T7 强依赖 T2 (DownloadItem DTO)
- T7 依赖 T6 (Repository)
- T10 依赖 T3 (URL parser) + T4 (GetByIdAsync) + T7 (QueueService) + T9 (MainVM overload)
- T11 依赖 T10 (新 VM)
- T12 verify 所有

---

## 6. Verification

### 6.1 Build
```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
```
预期:0 err

### 6.2 Focused tests
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~DownloadsQueueService|FullyQualifiedName~DownloadsRepository|FullyQualifiedName~ModelUrlParser|FullyQualifiedName~GetByIdAsync|FullyQualifiedName~DownloadsViewModel|FullyQualifiedName~Settings.MaxConcurrent" \
  --no-build
```
预期:36 新 + T52 v1 既有 + T51 既有 = ~120 总,全 PASS

### 6.3 Dev app smoke 12 步(spec §8.3)
```bash
powershell -File D:\ToolDevelop\ComfyUI\release\_launch_dev.ps1
```
1. 启动后,侧栏「📥 模型下载」RadioButton 可见 → 点击
2. Empty state: 显示 import zone + hint「粘贴 CivitAI/HF URL 或 Model JSON」
3. 粘贴 `https://civitai.com/models/12345` → 点「导入」→ 等 1-2 秒 → 加载 model preview(网络 OK)或 ImportError
4. 粘贴 JSON(从模型市场 📋 复制)→ 点「导入」→ model preview 立即显示
5. 点 version row 📥 → 弹 T51 Dialog(选 kind 子目录 + RadioButton [下载 / 加入队列])
6. 默认 RadioButton = 「加入队列」→ 点 [确定] → Dialog 关 → 「当前下载」Tab 显示 1 个新卡片 + 进度条动起来
7. 再粘贴 1 个不同 model URL → 同样流程 → 「当前下载」Tab 第 2 个卡片
8. 第 3 个入队 → Tab 显示 (3) → 实际只有 2 个进度条动(并发 = 2)
9. 1 个完成后 → 自动移「✅ 已完成」Tab
10. 关 dev app → 重启 → 「✅ 已完成」Tab 仍显示之前完成的 item
11. 测试 Pause: 正在下载的 item 点 ⏸ → 进度停 → 状态 Paused → 点 ▶ → Resume
12. 测试 Retry: 故意粘贴 broken URL → 「❌ 失败」Tab 显示 + 错误详情 → 点 🔄 → 重新入队

### 6.4 Regression check
- T51 model marketplace 功能不变(marketplace → 📋 → JSON copy 仍可用)
- T52 v1 既有 5 个 DownloadsViewModel test 失败(DownloadsViewModel 完全重写,旧 test 用 `[Fact]` 标记 obsolete 或删)
- T51 既有 88 个 test 全过(marketplace + dialog + downloader)
- 完整 focused 测试 ~150 总 PASS

---

## 7. 跟其他 task 的关系

- **T52 v1** (shipped `377ab6cb..ef2a1986`): 新 spec 替换 v1,但 v1 commit 保留作历史(`t52-redesign` branch 上)
- **T51** (shipped `06f2ba3..998a9c3c`): 加新 overload `DownloadSingleAsync` 不需要(已有 `DownloadAsync`),只改 Dialog 加 2 RadioButton(可选,也可不改走 default mode = "下载",但 spec 选加以支持入队 path)
- **T48** (LocalModels strip): 无影响
- **T45** (split model.db): 无影响(downloads.json 是独立文件)
- **T42** (NodelistSourceConfig): 无影响

---

## 8. Risk + 决策记录

- **R1**: T51 Dialog 加 RadioButton = T51 源码改动 → 用户已同意「同意 T51 加新 API(推荐)」+ 「保留 Dialog,加 入队 (推荐)」
- **R2**: IModelSource.GetByIdAsync 改接口 → 现有 T51 实现 `CivitAiModelSource` / `HuggingFaceModelSource` 必须同步加 impl。ModelMarketplaceService 等可能 mock IModelSource — 检查后同步加 mock impl
- **R3**: HttpClient reuse — T51 ModelDownloader 用 constructor 注入 HttpClient,QueueService 复用同 instance;SemaphoreSlim 限流,不需要额外 HttpClient
- **R4**: JSON file corruption — atomic write (.tmp → File.Move overwrite)
- **R5**: dev app 多实例 file lock — FileShare.Read + retry 3x
- **R6**: Progress callback frequency — T51 每 64KB chunk 报一次;DownloadItem INPC throttle 用 property setter 跳过相同值(`if (_value == value) return;`);UI ObservableCollection 不卡
- **R7**: Speed / ETA 计算 — simple formula:`SpeedBps = BytesDownloaded / elapsed_seconds`;Eta = (TotalBytes - BytesDownloaded) / SpeedBps。简单但够用(speed 滑动平均后续 task 优化)
- **R8**: TabControl 3D 选中态 — 镜像 T46 LocalModels chips style;TabItem 加 SurfaceVariantBrush + OutlineBrush 描边 + OnSurfaceBrush 文字

---

## 9. Non-Goals(明确不做)

- ❌ 多 model enqueue 一次(单 model → 多 version OK,import 多个 model 不做)
- ❌ Queue row drag-drop reorder
- ❌ In-progress 重启续传(只持久化 completed 历史)
- ❌ File kind 改(rename folder) — 需要 cancel + re-enqueue,scope creep
- ❌ Queue 全局 search / filter(用 WPF DataGrid 默认功能)
- ❌ 队列 share / import / export
- ❌ Dashboard widget 集成 queue counts(后续 task)
- ❌ Speed 滑动平均优化(简单公式够用)
- ❌ Notification / system tray 提示(完成时)

---

## 10. Spec Self-Review

1. **Placeholder scan**: 无 "TBD" / "TODO"(所有 method signature / field 完整)
2. **Internal consistency**:
   - Section 3.1.1 `DownloadsQueueService` API ↔ Section 3.3 Data Flow ✓
   - Section 3.1.2 `DownloadItem` properties ↔ Section 3.1.4 XAML bindings ✓
   - Section 3.1.5 `DownloadsViewModel` commands ↔ Section 3.3 ✓
   - Section 3.1.7 `IModelSource.GetByIdAsync` ↔ Section 3.1.6 `ModelUrlParser` ✓
3. **Scope check**: 单 plan focus(下载站 UX + 队列 + URL 入口),不分散
4. **Ambiguity check**:
   - "kind 改" 明确不做 (Non-Goals)
   - "并发上限" 明确 1-4 + Settings
   - "持久化" 明确 JSON file 启动+完成
   - "URL vs JSON 入口" 明确同一 TextBox 自动识别

---

**Spec complete. Awaiting user review.**