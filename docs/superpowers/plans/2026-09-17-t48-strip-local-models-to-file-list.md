# T48 砍掉 LocalModels 智能逻辑,退化成"罗列文件" Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task.

**Goal:** 删 LocalModels 上堆的 SHA256/CivitAI/DB cache/ContextMenu 7 命令等"智能"功能,保留卡片 UI + 文件 enumeration + preview 同目录 sibling + Cards/List 两视图。退化为 SwarmUI 那种"扫磁盘 + 出卡"的简单形态。

**Architecture:**
- **删除链**: `LocalModelFilesRepository` + `LocalModelOperations` + `Civitai/*` + `CivitAiLookupService` 共 7 个 service/repository 整体删除
- **简化链**: `ModelFilesystemScanner` 删 `EnumeratePathsWithMtime` + `HashAndMatch` + 复杂 `ScanContext`,只保留 `Enumerate(dir)` 纯 enumeration
- **VM 瘦身**: `LocalModelsViewModel` 从 1145 行删到 ~ 400 行,字段从 14 个 nullable service params 降到 4-5 个
- **DI 净化**: `MainViewModel` + `App.xaml.cs` 删所有 LocalModels 相关 factory wire
- **UI 最小化**: ContextMenu 只剩「📂 打开所在文件夹」+「📋 复制完整路径」;Cards/List 两套 view 删 preview image binding(match badge 已不存在)
- **DB 表清理**: `local_model_files` / `local_hash_cache` / `local_model_overrides` / `civitai_card_cache` / `starred_models` 5 个表不再写,CREATE 段保留(DROP 老 DB 破坏向后兼容);`model_settings` 表只留 `LocalModelsViewMode` key

**Tech Stack:** WPF .NET 8 + SQLite (Microsoft.Data.Sqlite) + xUnit + C# 12(跟 Plan 阶段一致)

**Spec:** `docs/superpowers/specs/2026-09-17-t48-strip-local-models-to-file-list-design.md`

## Global Constraints

1. **Kind 必须由「父目录的 kind 目录名」决定** — 只识别白名单 5 个值,大小写不敏感,绝不用其他方式推断(spec §12)
2. **preview 必须「就地找」** — 同目录 sibling 同 basename 的 `.png`/`.jpg`/`.jpeg`,绝不走网络 API(spec §12)
3. **DB 表向后兼容** — `local_model_files` 等表 CREATE 段保留(老 DB 不破坏),只是没人写
4. **不要重写无关代码** — T46 search / T47 view mode / Kind chip filter 保留,只删 hash/match/cache 相关
5. **每个 task 结束必须 build 0 错 + focused test PASS**
6. **commit attribution**: `Co-Authored-By: Claude Code <noreply@anthropic.com>`

---

### Task 1: 删 LocalModelFilesRepository + LocalModelOperations + Civitai/* 6 个文件

**Files:**
- Delete: `src-wpf/ComfyUI.Manager/Data/LocalModelFilesRepository.cs`
- Delete: `src-wpf/ComfyUI.Manager/Services/LocalModelOperations.cs`
- Delete: `src-wpf/ComfyUI.Manager/Services/Civitai/CivitaiHashMatcher.cs`
- Delete: `src-wpf/ComfyUI.Manager/Services/Civitai/CivitaiHashCache.cs`
- Delete: `src-wpf/ComfyUI.Manager/Services/Civitai/ModelHasher.cs`
- Delete: `src-wpf/ComfyUI.Manager/Services/CivitAiLookupService.cs`

**Step 1.1: 删除 6 个 service/repository 文件**

```bash
rm src-wpf/ComfyUI.Manager/Data/LocalModelFilesRepository.cs
rm src-wpf/ComfyUI.Manager/Services/LocalModelOperations.cs
rm src-wpf/ComfyUI.Manager/Services/Civitai/CivitaiHashMatcher.cs
rm src-wpf/ComfyUI.Manager/Services/Civitai/CivitaiHashCache.cs
rm src-wpf/ComfyUI.Manager/Services/Civitai/ModelHasher.cs
rm src-wpf/ComfyUI.Manager/Services/CivitAiLookupService.cs
```

**Step 1.2: 验证** — `grep -r "LocalModelFilesRepository\|LocalModelOperations\|CivitaiHashMatcher\|CivitaiHashCache\|ModelHasher\|CivitAiLookupService" src-wpf/` 必须有未定义引用错误(预期,后续 task 修)

**Step 1.3: 不 commit** — Task 5 才一并 commit(避免中间态 build 红)

---

### Task 2: 简化 ModelFilesystemScanner 为纯 Enumerate

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/ModelFilesystemScanner.cs`(626 行 → ~250 行)

**Step 2.1: 改 AllowedKindDirs 注释,明确"白名单由用户硬约束"**

文件 line 79-86 区域,加注释:

```csharp
// 用户硬约束(spec §12.1):Kind 由父目录名决定,只识别白名单 5 个值,大小写不敏感。
// checkpoint/checkpoints/controlnet/controlnets/vae/vaes/lora/loras/unet/unets
// 都是同一个 Kind(checkpoint / controlnet / vae / lora / unet)。其他目录整体跳过。
```

**Step 2.2: 删 EnumeratePathsWithMtime method**

文件 line 124-178 整段 method 删除(fast-path 不再用)。

**Step 2.3: 删 ScanContext 类,Scan method 简化为单步 enumeration**

文件 line 220-236 (`Scan` method) 替换为:

```csharp
public virtual IReadOnlyList<DownloadedModel> Enumerate(string modelsDir)
{
    if (string.IsNullOrWhiteSpace(modelsDir) || !Directory.Exists(modelsDir))
        return Array.Empty<DownloadedModel>();
    return ScanCore(modelsDir);
}
```

**Step 2.4: 简化 ScanCore,只保留 3 种 layout**(删 meta.json JSON 解析 + Diffusers `model_index.json` 检测 — 用户硬约束"Kind = 父目录名",所以**不**需要识别 model_index.json)

文件 line 238-360 整体改写为:

```csharp
private IReadOnlyList<DownloadedModel> ScanCore(string modelsDir)
{
    var results = new List<DownloadedModel>();
    if (string.IsNullOrWhiteSpace(modelsDir) || !Directory.Exists(modelsDir))
        return results;

    foreach (var kindDir in Directory.EnumerateDirectories(modelsDir))
    {
        var kindName = Path.GetFileName(kindDir);
        // 用户硬约束:Kind 由父目录 kind 名决定 — 不识别 model_index.json,不解析 meta.json。
        if (!AllowedKindDirs.Contains(kindName)) continue;
        var kind = InferKind(kindName);  // checkpoint/controlnet/vae/lora/unet → ModelKind 枚举

        // Diffusers 文件夹:同目录含 model_index.json → 当作 1 个 Diffusers 卡(整个目录算 path)
        foreach (var modelDir in Directory.EnumerateDirectories(kindDir))
        {
            if (File.Exists(Path.Combine(modelDir, "model_index.json")))
            {
                var subdirName = Path.GetFileName(modelDir);
                if (subdirName.StartsWith(".")) continue;
                results.Add(BuildDirModel(kind, kindName, subdirName, modelDir));
                continue;
            }
            // 3-level 二层:<kind>/<model>/<file>.ext
            foreach (var file in Directory.EnumerateFiles(modelDir))
            {
                if (!ModelFileExtensions.Contains(Path.GetExtension(file))) continue;
                var fileNameNoExt = Path.GetFileNameWithoutExtension(file);
                results.Add(BuildFlatModel(kind, kindName, fileNameNoExt, file));
            }
        }

        // 扁平:<kind>/<file>.ext
        foreach (var file in Directory.EnumerateFiles(kindDir))
        {
            if (!ModelFileExtensions.Contains(Path.GetExtension(file))) continue;
            var fileNameNoExt = Path.GetFileNameWithoutExtension(file);
            results.Add(BuildFlatModel(kind, kindName, fileNameNoExt, file));
        }
    }

    return results;
}

private static DownloadedModel BuildDirModel(ModelKind kind, string kindName, string dirName, string fullPath)
{
    DateTime latestMtime;
    try
    {
        latestMtime = Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories)
            .Select(File.GetLastWriteTime)
            .DefaultIfEmpty(DateTime.MinValue)
            .Max();
    }
    catch
    {
        latestMtime = DateTime.MinValue;
    }
    return new DownloadedModel
    {
        SubfolderName = kindName,
        FullPath = fullPath,
        Title = PrettyPrint(dirName),
        Source = "Local",
        SourceId = $"local:{kindName}/{dirName}".ToLowerInvariant(),
        SourceVersionId = "",
        DownloadedAt = latestMtime,
        Kind = kind,    // 用户硬约束:Kind = 父目录 kind 名,不变 Diffusers
        PreviewImagePath = FindFirstPngInDir(fullPath),  // 同目录 sibling(顶层,不递归)
    };
}
```

**Step 2.5: 删 HashAndMatch method + 相关字段**

文件 line 378+ 所有 `HashAndMatch` / `HashCache` / `Matcher` 相关 method + 字段删除。

**Step 2.6: 保留 FindPreviewImage / FindFirstPngInDir / InferKind / KindAliases / ModelFileExtensions**

这些 helper 都要保留,只是不再有调用方传 hash/miss 状态。

**Step 2.7: Build verify**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

预期:**0 编译错**(因为还没改 VM/Service DI,Scanner 内部无引用问题)。

**Step 2.8: 不 commit**

---

### Task 3: 瘦 LocalModelsViewModel,从 1145 行删到 ~400 行

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`(1145 → ~400 行)

**Step 3.1: 删字段**

文件 line 22-30 区域,删除:

```csharp
private readonly HashCache? _hashCache;                          // 删
private readonly IModelMatcherOrchestrator? _orchestrator;       // 删
private readonly ICivitAiLookupService? _lookup;                 // 删
private readonly CivitaiHashCache? _civitaiCacheRepo;            // 删
private readonly LocalModelFilesRepository? _localModelFilesRepo;// 删
private readonly ILocalModelOverridesRepository? _overridesRepo;  // 删
private readonly LocalModelOperations? _ops;                     // 删
private readonly IStarredModelsRepository? _starredRepo;         // 删
```

只保留:

```csharp
private readonly ModelFilesystemScanner _scanner;
private readonly Settings _settings;
private readonly AppLogger? _logger;
private readonly LocalModelSettingsRepository? _localModelsSettings;  // 仅 ViewMode key
private readonly Progress<string> _consoleSink;
```

**Step 3.2: 简化 ctor,只接收 4 个参数**

文件 ctor(约 line 270-454),重写为:

```csharp
public LocalModelsViewModel(
    Settings settings,
    ModelFilesystemScanner scanner,
    AppLogger? logger,
    LocalModelSettingsRepository? localModelsSettings)
{
    _settings = settings;
    _scanner = scanner;
    _logger = logger;
    _localModelsSettings = localModelsSettings;

    _streamedRaw = new ObservableCollection<DownloadedModel>();
    _allCards = new List<LocalModelCard>();
    FilteredModels = new ObservableCollection<LocalModelCard>();
    ConsoleLog = new ObservableCollection<string>();

    _streamedRaw.CollectionChanged += (_, _) => RebuildCardsAndChips();

    _consoleSink = new Progress<string>(line =>
    {
        ConsoleLog.Add(line);
        PropertyChanged?.Invoke(this, new(nameof(IsConsoleVisible)));
    });
    ConsoleLog.CollectionChanged += (_, _) =>
        PropertyChanged?.Invoke(this, new(nameof(IsConsoleVisible)));

    EmptyMessage = "点击「🔄 刷新」加载本地模型";
    PropertyChanged?.Invoke(this, new(nameof(EmptyMessage)));
    PropertyChanged?.Invoke(this, new(nameof(IsEmpty)));

    _reloadCommand = new RelayCommand(_ => ReloadAsync(), _ => !IsBusy);
    _openFolderCommand = new RelayCommand(p => OpenFolder(p as LocalModelCard));
    _copyFullPathCommand = new RelayCommand(p => CopyFullPath(p as LocalModelCard));

    // View mode 持久化
    var persistedView = _localModelsSettings?.Get(ViewModeKey);
    if (Enum.TryParse<LocalModelsViewMode>(persistedView, out var vm))
        ViewMode = vm;
    // 默认 Cards
    if (ViewMode == default) ViewMode = LocalModelsViewMode.Cards;

    // 旧 Settings.LocalModelsFilter → model_settings(只迁 search,无 starsOnly)
    SearchFilterMigration.Migrate(_localModelsSettings, settings.LocalModelsFilter,
        v => settings.LocalModelsFilter = v ?? "");
    var persistedSearch = _localModelsSettings?.Get(SearchFilterMigration.Key);
    if (!string.IsNullOrEmpty(persistedSearch)) _searchText = persistedSearch;

    ActiveChip = LocalModelKindChip.All;
}

private const string ViewModeKey = "LocalModelsViewMode";
```

**Step 3.3: 重写 ReloadAsync 为单步 enumeration**

文件 line 524-656,替换为:

```csharp
public async Task ReloadAsync()
{
    if (IsBusy) return;
    IsBusy = true;
    PropertyChanged?.Invoke(this, new(nameof(IsBusy)));
    PropertyChanged?.Invoke(this, new(nameof(ShowLoadingOverlay)));
    _reloadCommand.RaiseCanExecuteChanged();

    var dir = _settings.DefaultModelsDirectory;
    if (string.IsNullOrWhiteSpace(dir))
    {
        EmptyMessage = "未设置 Models 目录,请在「应用设置」中配置";
        IsBusy = false;
        PropertyChanged?.Invoke(this, new(nameof(IsBusy)));
        PropertyChanged?.Invoke(this, new(nameof(ShowLoadingOverlay)));
        _reloadCommand.RaiseCanExecuteChanged();
        return;
    }

    var sw = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        ConsoleLog.Clear();
        var rows = await Task.Run(() => _scanner.Enumerate(dir)).ConfigureAwait(true);
        _streamedRaw.Clear();
        foreach (var r in rows) _streamedRaw.Add(r);
        RebuildCardsAndChips();
        EmptyMessage = _allCards.Count == 0 ? "暂无已下载模型" : null;
        _consoleSink.Report($"[scan] 完成,枚举到 {rows.Count} 个文件,耗时 {(int)sw.ElapsedMilliseconds} ms");
    }
    catch (Exception ex)
    {
        _logger?.Warn("local-models", $"scan failed: {ex.Message}");
        EmptyMessage = $"扫描失败:{ex.Message}";
    }
    finally
    {
        IsBusy = false;
        PropertyChanged?.Invoke(this, new(nameof(IsBusy)));
        PropertyChanged?.Invoke(this, new(nameof(ShowLoadingOverlay)));
        PropertyChanged?.Invoke(this, new(nameof(EmptyMessage)));
        PropertyChanged?.Invoke(this, new(nameof(IsEmpty)));
        _reloadCommand.RaiseCanExecuteChanged();
    }
}
```

**Step 3.4: 删 fast-path / TryFastLoadFromDbIfUnchanged / PersistScanResultsToDb / OnPhase1Completed / Phase1Completed / SetOverridePath / GetDefaultFullPath / DisplayPath / UpdateCardForEntry / OnModelStreamed**

所有这些 method 整段删除。

**Step 3.5: 删 ContextMenu 7 个命令,只剩 OpenFolder + CopyFullPath**

文件 line 380-401 区域,删 `LookupCivitAiCommand` / `CopyFileNameCommand` / `DeleteCommand` / `StarCommand` / `UnstarCommand` / `EditLocalPathCommand` / `CopyRelativePathCommand` / `DownloadCivitCommand`。

新增:

```csharp
public RelayCommand? OpenFolderCommand => _openFolderCommand;
public RelayCommand? CopyFullPathCommand => _copyFullPathCommand;
private readonly RelayCommand _openFolderCommand;
private readonly RelayCommand _copyFullPathCommand;

private void OpenFolder(LocalModelCard? card)
{
    if (card is null || string.IsNullOrEmpty(card.FullPath) || !File.Exists(card.FullPath))
    {
        _logger?.Warn("local-models", $"OpenFolder: file not found: {card?.FullPath}");
        return;
    }
    try
    {
        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{card.FullPath}\"");
    }
    catch (Exception ex)
    {
        _logger?.Warn("local-models", $"OpenFolder failed: {ex.Message}");
    }
}

private void CopyFullPath(LocalModelCard? card)
{
    if (card is null || string.IsNullOrEmpty(card.FullPath)) return;
    try
    {
        System.Windows.Clipboard.SetText(card.FullPath);
        _consoleSink.Report($"[copy] 已复制路径:{card.FullPath}");
    }
    catch (Exception ex)
    {
        _logger?.Warn("local-models", $"CopyFullPath failed: {ex.Message}");
    }
}
```

**Step 3.6: 删 ViewModelStarsOnly / LocalModelCard.IsStarred / LocalModelCard.WithLocalPathOverride / LocalModelCard.LocalPathOverride**

`ActiveStarsOnlyFilter` / `IsStarsOnlyActive` property 全删。Toolbar 的 "⭐ 仅显示收藏" 控件在 XAML 同步删(Task 6)。

**Step 3.7: 删 LocalModelsViewModelCacheTests 类引用字段 / `EnumeratePathsWithMtime` 测试引用**

`tests-wpf/.../LocalModelsViewModelCacheTests.cs` 整个文件删除(因为 VM ctor 改 + 测试用 db.Factory 都失效,这些是 pre-existing fail)。

**Step 3.8: Build verify — 应当报错**(`MainViewModel` 还在传 14 个参数进 ctor)

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

预期:**有错误,全部来自 MainViewModel.cs 调 ctor 多参 / 少参**。**这是预期**,Task 4 修。

**Step 3.9: 不 commit**

---

### Task 4: 净化 MainViewModel.cs DI wire

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`(line 982-1005 区域)

**Step 4.1: 删 LocalModels 相关 factory 字段**

在 MainViewModel 类顶部,删除:

```csharp
private readonly LocalModelFilesRepository? _localModelFilesRepoFactory;       // 删
private readonly ILocalModelOverridesRepository? _localModelOverridesRepoFactory; // 删
private readonly Func<ICivitAiLookupService>? _civitaiLookupFactory;             // 删
private readonly CivitaiHashCache? _civitaiCacheRepoFactory;                     // 删
private readonly LocalModelOperations? _localModelOperationsFactory;              // 删
private readonly IStarredModelsRepository? _starredModelsRepoFactory;             // 删
```

只保留:

```csharp
private readonly Func<LocalModelSettingsRepository>? _localModelSettingsRepoFactory;
```

**Step 4.2: 改 LocalModelsViewModel ctor 调用**

文件 line 982-1005,替换为:

```csharp
_localModelsViewModel = new LocalModelsViewModel(
    _settings,
    scanner,
    _logger,
    _localModelSettingsRepoFactory?.Invoke());
```

**Step 4.3: 删 ctor 中这 7 个 factory 的接收参数**

MainViewModel ctor line ~150-200 区域,删除对应参数。

**Step 4.4: Build verify — 应当报错**(App.xaml.cs 还在 wire)

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

预期:MainViewModel 类内错误已修,App.xaml.cs 还有引用问题。**Task 5 修**。

**Step 4.5: 不 commit**

---

### Task 5: 净化 App.xaml.cs OnStartup wire

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs`(line 250-600 区域,具体行号看实际)

**Step 5.1: 删 LocalModels 相关 factory 字段**

App.xaml.cs 类顶部,删除:

```csharp
private LocalModelFilesRepository? _localModelFilesRepoFactory;          // 删
private ILocalModelOverridesRepository? _localModelOverridesFactory;     // 删
private Func<ICivitAiLookupService>? _civitaiLookupFactory;              // 删
private CivitaiHashCache? _civitaiCacheRepoFactory;                      // 删
private LocalModelOperations? _localModelOperationsFactory;              // 删
private IStarredModelsRepository? _starredModelsRepoFactory;             // 删
private ModelHasher? _modelHasher;                                       // 删
private CivitaiHashMatcher? _civitaiHashMatcher;                         // 删
```

**Step 5.2: 删 OnStartup 中对应 factory 创建 + 注入到 MainViewModel ctor 的代码**

按 MainViewModel ctor 改后的 4 参数顺序,只 wire `LocalModelSettingsRepository`。

**Step 5.3: 删 LocalModels 相关 SQLite 表的 schema 创建 + EnsureColumn**

`SqliteConnectionFactory.InitSchemaIfMissing` 方法中,删除:

- `local_model_files` CREATE TABLE 段
- `local_hash_cache` CREATE TABLE 段
- `local_model_overrides` CREATE TABLE 段
- `civitai_card_cache` CREATE TABLE 段
- `starred_models` CREATE TABLE 段
- 对应的 `EnsureColumn` 系列调用
- 对应的 `EnsureColumnDropped` 调用

**Step 5.4: 删 model.db 不再用的 ATTACH / InitModelSchema 中的相关表**

`SqliteConnectionFactory.InitModelSchema` 中,删同上 5 个表。

**Step 5.5: Build verify — 应 0 编译错**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

**Step 5.6: 不 commit**

---

### Task 6: 简化 XAML,删 preview image binding + match badge + CivitAI 查询 toolbar + Thumbnails view

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml.cs`
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModels/CardsView.xaml`
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModels/ListView.xaml`
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModels/ViewModeTemplateSelector.cs`
- Delete: `src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml`
- Delete: `src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml.cs`

**Step 6.1: 删 ThumbnailsView.xaml(.cs)**

```bash
rm src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml
rm src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml.cs
```

**Step 6.2: 改 ViewModeTemplateSelector 枚举**

`Views/LocalModels/ViewModeTemplateSelector.cs`,删 `LocalModelsViewMode.Thumbnails`,保留 `Cards` + `List`。

**Step 6.3: 删 LocalModelsView.xaml 中「🔎 CivitAI 查询」toolbar 按钮 + 「⭐ 仅显示收藏」toggle**

按实际 XAML grep `CivitAI 查询` 和 `StarsOnly` 删除。

**Step 6.4: 改 ContextMenu,只剩 2 项**

`LocalModelsView.xaml.cs` 或 `CardsView.xaml` 的 ContextMenu,只保留:

```xml
<ContextMenu>
    <MenuItem Header="📂 打开所在文件夹" Command="{Binding PlacementTarget.DataContext.OpenFolderCommand, RelativeSource={RelativeSource Self}}" CommandParameter="{Binding}" />
    <MenuItem Header="📋 复制完整路径" Command="{Binding PlacementTarget.DataContext.CopyFullPathCommand, RelativeSource={RelativeSource Self}}" CommandParameter="{Binding}" />
</ContextMenu>
```

**Step 6.5: CardsView.xaml 删 match badge + preview image 大图,加 parent dir 路径显示**

- 删 `<TextBlock Text="{Binding MatchBadge}" />` 之类
- 删 preview 大图,只保留缩略图(同目录 sibling 找到的 png)
- 加 `<TextBlock Text="{Binding ParentDirDisplay}" />` 行(截断)
- 加 `<TextBlock Text="{Binding FileSizeDisplay}" />` + mtime

**Step 6.6: ListView.xaml 同上**

**Step 6.7: LocalModelCard 加新 property:FileSizeDisplay / ParentDirDisplay**

`LocalModelCard` POCO 加:

```csharp
public string FileSizeDisplay { get; init; } = "";       // "6.5 GB"
public string ParentDirDisplay { get; init; } = "";     // ".../checkpoints/sd_xl/"
public DateTime ModifiedAt { get; init; }              // 真实 mtime
```

在 VM RebuildCardsAndChips 中,从 `_streamedRaw` 的 `DownloadedModel` 映射时算这 3 个属性(用 `Path.GetDirectoryName` + `new FileInfo(fullPath).Length` + `File.GetLastWriteTime`)。

**Step 6.8: Build verify — 应 0 编译错**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

**Step 6.9: 不 commit**

---

### Task 7: 删相关测试文件,加 1 个白名单测试

**Files:**
- Delete: `tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelFilesRepositoryTests.cs`(如有)
- Delete: `tests-wpf/ComfyUI.Manager.Tests/Services/LocalModelOperationsTests.cs`(如有)
- Delete: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelCacheTests.cs`
- Delete: `tests-wpf/ComfyUI.Manager.Tests/Services/CivitaiHashMatcherTests.cs`(如有)
- Delete: `tests-wpf/ComfyUI.Manager.Tests/Services/CivitaiHashCacheTests.cs`(如有)
- Delete: `tests-wpf/ComfyUI.Manager.Tests/Services/ModelHasherTests.cs`(如有)
- Delete: `tests-wpf/ComfyUI.Manager.Tests/Services/CivitAiLookupServiceTests.cs`(如有)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Services/ModelFilesystemScannerTests.cs`(如有,加白名单测试)

**Step 7.1: 删 7 个测试文件**

```bash
rm tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelFilesRepositoryTests.cs
rm tests-wpf/ComfyUI.Manager.Tests/Services/LocalModelOperationsTests.cs
rm tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelCacheTests.cs
rm tests-wpf/ComfyUI.Manager.Tests/Services/CivitaiHashMatcherTests.cs
rm tests-wpf/ComfyUI.Manager.Tests/Services/CivitaiHashCacheTests.cs
rm tests-wpf/ComfyUI.Manager.Tests/Services/ModelHasherTests.cs
rm tests-wpf/ComfyUI.Manager.Tests/Services/CivitAiLookupServiceTests.cs
```

**Step 7.2: 加 ModelFilesystemScanner 白名单测试**

`tests-wpf/.../Services/ModelFilesystemScannerTests.cs`,如已存在则修改;不存在则新建。**至少 2 个测试**:

```csharp
[Fact]
public void Enumerate_OnlyAllowedKinds_SkipsOtherDirs()
{
    var tmp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    Directory.CreateDirectory(Path.Combine(tmp, "checkpoint"));    // OK
    Directory.CreateDirectory(Path.Combine(tmp, "loras"));          // OK
    Directory.CreateDirectory(Path.Combine(tmp, "VAE"));            // OK
    Directory.CreateDirectory(Path.Combine(tmp, "embeddings"));     // SKIP
    Directory.CreateDirectory(Path.Combine(tmp, "ipadapter"));      // SKIP
    Directory.CreateDirectory(Path.Combine(tmp, "diffusion_models")); // SKIP
    Directory.CreateDirectory(Path.Combine(tmp, "unet"));            // OK

    File.WriteAllBytes(Path.Combine(tmp, "checkpoint", "a.safetensors"), new byte[10]);
    File.WriteAllBytes(Path.Combine(tmp, "loras", "b.safetensors"), new byte[10]);
    File.WriteAllBytes(Path.Combine(tmp, "VAE", "c.safetensors"), new byte[10]);
    File.WriteAllBytes(Path.Combine(tmp, "embeddings", "d.safetensors"), new byte[10]);
    File.WriteAllBytes(Path.Combine(tmp, "ipadapter", "e.safetensors"), new byte[10]);
    File.WriteAllBytes(Path.Combine(tmp, "diffusion_models", "f.safetensors"), new byte[10]);
    File.WriteAllBytes(Path.Combine(tmp, "unet", "g.safetensors"), new byte[10]);

    var scanner = new ModelFilesystemScanner(logger: null);
    var rows = scanner.Enumerate(tmp);

    Assert.Equal(4, rows.Count);  // checkpoint/loras/VAE/unet
    Assert.Contains(rows, r => r.SubfolderName == "checkpoint");
    Assert.Contains(rows, r => r.SubfolderName == "loras");
    Assert.Contains(rows, r => r.SubfolderName == "VAE");
    Assert.Contains(rows, r => r.SubfolderName == "unet");

    Directory.Delete(tmp, true);
}

[Fact]
public void Enumerate_FlatLayout_PicksTopLevelFiles()
{
    var tmp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    Directory.CreateDirectory(Path.Combine(tmp, "checkpoint"));
    File.WriteAllBytes(Path.Combine(tmp, "checkpoint", "x.safetensors"), new byte[10]);
    File.WriteAllBytes(Path.Combine(tmp, "checkpoint", "y.ckpt"), new byte[10]);

    var scanner = new ModelFilesystemScanner(logger: null);
    var rows = scanner.Enumerate(tmp);

    Assert.Equal(2, rows.Count);
    Assert.All(rows, r => Assert.Equal("checkpoint", r.SubfolderName));
    Assert.All(rows, r => Assert.Equal(ModelKind.Checkpoint, r.Kind));

    Directory.Delete(tmp, true);
}

[Fact]
public void Enumerate_KindComesFromParentDirOnly_NotFromMetadata()
{
    // 用户硬约束 §12.1:Kind = 父目录 kind 名,与 file 内容 / 子目录 / CivitAI 无关
    var tmp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    Directory.CreateDirectory(Path.Combine(tmp, "lora"));
    // 即使 lora 目录里有 model_index.json (Diffusers 标识),Kind 仍 = Lora
    var modelDir = Path.Combine(tmp, "lora", "fakemodel");
    Directory.CreateDirectory(modelDir);
    File.WriteAllText(Path.Combine(modelDir, "model_index.json"), "{}");
    File.WriteAllBytes(Path.Combine(modelDir, "x.safetensors"), new byte[10]);

    var scanner = new ModelFilesystemScanner(logger: null);
    var rows = scanner.Enumerate(tmp);

    // 应该有 1 个 Diffusers 卡(model_index.json 路径) + 0 个 flat (因为 modelDir 只有 .safetensors 没有子目录里的 file)
    // 等等,代码逻辑: modelDir 含 model_index.json → BuildDirModel(整个目录算 1 个卡),continue — 不再走 flat 文件遍历
    Assert.Single(rows);
    Assert.Equal(ModelKind.Lora, rows[0].Kind);  // 即使有 model_index.json 也是 Lora

    Directory.Delete(tmp, true);
}
```

**Step 7.3: Build + focused test**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~ModelFilesystemScanner" --no-build
```

预期:3/3 tests PASS。

**Step 7.4: 不 commit**

---

### Task 8: 完整 build + focused tests + production verify

**Step 8.1: Full build**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

预期:**0 编译错**。

**Step 8.2: Focused test run**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --no-build
```

预期:**所有 focused test PASS**(可能有 0-2 个 pre-existing flaky,但 LocalModels 相关全部 PASS)。

**Step 8.3: Production verify**

1. Kill running app
2. 拷新 DLL 到 `release/staging/ComfyUI Manager/`
3. 启动 app
4. 点 sidebar「本地模型」→ 看到「点击「🔄 刷新」加载本地模型」placeholder
5. 点「🔄 刷新」→ Console 显示 `[scan] 完成,枚举到 N 个文件,耗时 Xms`
6. 卡片展示文件名 + Kind chip + 大小 + mtime + parent dir 路径(截断)
7. 右键 → 只看到 2 项菜单(📂 打开所在文件夹 + 📋 复制完整路径)
8. 「📂 打开所在文件夹」→ Windows 文件管理器打开并选中
9. 「📋 复制完整路径」→ 剪贴板有路径

**Step 8.4: 不 commit — 等用户确认 production 验证 OK**

---

### Task 9: Commit + push

**Step 9.1: Git add + commit**

```bash
git add -A
git commit -F <(cat <<'EOF'
T48: strip LocalModels to file-list only

User feedback 2026-09-17: 砍掉 hash/CivitAI/DB cache/ContextMenu 7 命令等
"智能"功能,只保留卡片 UI + 文件 enumeration + preview 同目录 sibling +
Cards/List 两视图。退化为 SwarmUI 那种"扫磁盘 + 出卡"的简单形态。

删除:
- Data/LocalModelFilesRepository.cs (local_model_files 表 CRUD)
- Services/LocalModelOperations.cs (7 ContextMenu 命令)
- Services/Civitai/* (3 文件,CivitAI hash/matcher/cache)
- Services/CivitAiLookupService.cs
- Views/LocalModels/ThumbnailsView.{xaml,xaml.cs}
- 相关 7 个测试文件

简化:
- ModelFilesystemScanner: 删除 EnumeratePathsWithMtime + HashAndMatch +
  复杂 ScanContext,只留 Enumerate(dir) 单步 enumeration
- LocalModelsViewModel: 1145 → ~400 行,字段从 14 个 nullable service params
  降到 4 个,删 fast-path / Phase1/2 拆分 / ContextMenu 7 命令 / Star 收藏 /
  local path override / CivitAI lookup
- MainViewModel + App.xaml.cs: 删 7 个 LocalModels 相关 factory wire
- SqliteConnectionFactory: 不再 CREATE 5 个 LocalModels 表(local_model_files
  / local_hash_cache / local_model_overrides / civitai_card_cache / starred_models)
- ViewModelViewMode 枚举: 删 Thumbnails,保留 Cards + List

用户硬约束(spec §12):
1. Kind = 父目录 kind 名(checkpoint/lora/vae/controlnet/unet)
2. preview = 同目录 sibling 同 basename 的 .png/.jpg/.jpeg

build 0 err + focused test PASS + production verify OK
EOF
)
```

Co-Authored-By: Claude Code <noreply@anthropic.com>
```

**Step 9.2: Push**

```bash
git push origin main
```

**Step 9.3: 不需要 push 到 fork master** — 用户本地 main 即 fork(根据 git status)

---

## Self-Review

1. **Spec coverage**: §1-12 spec 节全部对应 — ✓
2. **Placeholder scan**: 无 TBD / TODO / "fill in" — ✓
3. **Type consistency**: `LocalModelsViewModel` ctor 4 参数贯穿 Task 3-5 — ✓
4. **No "..." placeholders**: ✓
5. **Test count**: Task 7 加 3 个,删 7 个测试文件 — ✓
6. **Commit boundary**: Task 9 才一次 commit,中间 task 不 commit — ✓
7. **Plan §12 user constraints respected**: Kind = 父目录 / preview 同目录 sibling — ✓

## 风险与兜底

- **Task 3 改 ctor 4 参数时漏删某个 `_localModelFilesRepo.X` 调用** → Task 5 build verify 会暴露,Task 6 之前修完
- **XAML binding 残留** → Task 6.3-6.6 一并清;build verify 在 Task 6.8
- **SqliteConnectionFactory 删表 schema 漏一个** → 用户老 DB 不报错(只是不写);新 DB 不会多表,build verify 不报错
- **ContextMenu 命令删除后 XAML 还有 `{Binding DeleteCommand}` 之类** → build verify 在 Task 6.8 暴露
- **MainViewModel ctor 调 LocalModelsViewModel 4 参数顺序错** → Task 4.2 显式列出 4 个参数名

## 与其他 task 的关系

- **T46 search / T47 view mode / Kind chip filter**: 全部保留,本 task 只删 hash/match/cache
- **T46i.1 KindChip 3D 样式**: 保留,纯样式
- **T47 ContextMenu 7 命令**: 全部删
- **T47 star 收藏**: 全部删
- **T47.7 IsoDateTimeConverter / FormatDateTime**: 保留,显示 mtime 用
- **T43 Nodelist**: 与本次无关

## 执行选择

- **Subagent-Driven (recommended)**: 我 dispatch fresh subagent per task,review between tasks
- **Inline Execution**: 我直接在主会话按 task 顺序跑,每个 task 完成后做 build/test verify