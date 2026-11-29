# T48 砍掉本地模型 smart 逻辑,退化成"罗列文件" 设计

## 1. 背景与用户决策

**用户反馈链(2026-09-17)**:
1. "有刷新没有问题,现在点击刷新每次都会重新计算 hash 其实不应该每次都这样,直接写入数据库就好了" → T46/T47 走 SQLite `local_model_files` 缓存 hash 结果
2. "点了 还是一样" → fast-path 命中但 UI 没反馈
3. "继续 match 和 hash" → 维持现状
4. "算了,我能不能这样,只针对 checkpoint 目录文件 controlnet vae 和 lora unet 进行扫描 其他忽略" → 加 `AllowedKindDirs` 白名单
5. "似乎点击刷新没用" → 我加了 `[fast-path] ✓ 已是最新` console 反馈,验证 console 显示了 "✓ 已是最新 · 329 个文件 mtime 一致",但用户对此仍不满意
6. **"算了,我们完全去掉逻辑吧。只把本地的模型或者 Lora 文件罗列出来"** → 用户明确决策:**完全去掉 hash / match / DB cache / 扫描耗时这些"智能"逻辑**,只保留"罗列文件"功能

**AskUserQuestion 确认范围(2026-09-17)**:
- 去掉:SHA256 哈希 / CivitAI 查询+匹配 / SQLite `local_model_files` 缓存表(全部确认)
- 卡片视图显示:文件名 + Kind chip + 大小 + mtime + parent dir 路径(截断 `.../checkpoints/sd_xl/`)
- 视图:Cards + List 两套保留,Thumbnails 删
- 右键菜单:只保留 `打开所在文件夹` + `复制完整路径`(其他 5 个命令删)

## 2. 设计目标

**核心**:把 v1.0.0.x v1.0.0 (T42-T47) 在 LocalModels 上堆的所有"智能"功能拆掉,回到 v0.6.x 那种"扫描磁盘 + 出卡片"的最简形态 — 但保留 v1.0.0.x T47 的 UI 体验改进(卡片视图 + 多 view + Kind chip + toolbar)。

**保留**:
- Models directory 设置(`Settings.DefaultModelsDirectory`)
- `ModelFilesystemScanner` 的纯文件系统 enumeration 逻辑(白名单 5 个 kind 目录保留)
- `LocalModelCard` POCO + Kind 推断 + preview 图本地查找(同目录 .png/.jpg/.jpeg sibling)
- `LocalModelsViewModel` 的卡片组装 + Search + Kind chip filter + View mode 切换(Cards/List)
- Console panel 写一行反馈
- 用户首次打开 view 看到 placeholder "点击「🔄 刷新」加载本地模型"

**删除**:
- `LocalModelFilesRepository`(`Data/LocalModelFilesRepository.cs`) — `local_model_files` 表的 CRUD + mtime diff + DeleteNotInPaths
- `CivitAiLookupService` + `CivitaiHashMatcher` + `CivitaiHashCache` + `ModelHasher`(`Services/Civitai/*.cs`) — CivitAI API 查询 + hash 缓存 + 模型匹配
- `LocalModelOperations`(`Services/LocalModelOperations.cs`) — 7 个 ContextMenu 命令(含 hash + 复制路径 + 删除等)
- `LocalModelOverridesRepository` — `local_model_overrides` 表 + 「📁 编辑本地路径」功能
- `LocalModelSettingsRepository` — `model_settings` 表的 `LocalModelsFilter` 迁移;但保留 `ViewMode`(决定 Cards/List)持久化
- `starred_models` 表 + `IsStarred` derived property + ⭐ 收藏
- `LocalModelFilesRepository.LoadAllMtimes()` + fast-path + `TryFastLoadFromDbIfUnchanged` + `PersistScanResultsToDb` — 整套 incremental diff 逻辑
- `TensorOnlySha256Hasher` + `ComputeTensorOnlySha256` — T46 的 60x 加速
- `HashCache`(`Services/HashAndMatchService.cs` 包含 HashCache 类) — `local_hash_cache` 表
- `ContextMenu` 的 7 个命令 — 只保留「📂 打开所在文件夹」+「📋 复制完整路径」
- `LocalModelsViewModel` 的 `_lookup` / `_orchestrator` / `_hashCache` / `_civitaiCacheRepo` / `_localModelFilesRepo` / `_overridesRepo` / `_ops` / `_starredRepo` 字段
- `LocalModelCard.WithLocalPathOverride` / `LocalModelCard.DisplayPath` — override 相关
- T46i.1 KindChip 3D 描边样式 — **保留**(纯样式,不影响逻辑)
- `ComputeTensorOnlySha256` 测试 + `LocalModelFilesRepositoryTests` + `LocalModelOperationsTests` 等相关 test

## 3. 新文件结构

```
src-wpf/ComfyUI.Manager/
├── Services/ModelFilesystemScanner.cs           (大幅瘦身,删除 EnumeratePathsWithMtime 中不用的 DB 关联 + 简化 ScanCore 的 Diffusers/meta.json/3-level 处理为纯文件枚举)
├── ViewModels/LocalModelsViewModel.cs            (大幅瘦身,只保留 enumeration + cards + UI state)
├── Views/LocalModelsView.xaml                    (删除 Card 上 preview image + match badge + CivitAI 查询 toolbar)
├── Views/LocalModels/CardsView.xaml              (删除 preview image binding + match badge)
├── Views/LocalModels/ListView.xaml               (删除 preview image binding + match badge)
├── Views/LocalModels/ThumbnailsView.xaml(.cs)    (删除整个文件)
├── Views/LocalModels/ViewModeTemplateSelector.cs (保留,改 Cards/List 枚举)
└── Views/LocalModelsView.xaml.cs                 (改右键 menu 只剩 2 项)

Data/
└── (无变更 — 不动 NodelistRepository / SettingsRepository / 等)

Services/
├── Civitai/         (整个目录删除:3 个文件)
├── LocalModelOperations.cs  (删除)
├── LocalModelFilesRepository.cs  (删除)
├── CivitAiLookupService.cs  (删除,引用方已删)
└── ...其他不动
```

## 4. 核心新行为

### 4.1 `ReloadAsync` 新流程(伪代码)

```csharp
public async Task ReloadAsync() {
    if (IsBusy) return;
    IsBusy = true;
    var dir = _settings.DefaultModelsDirectory;
    if (string.IsNullOrWhiteSpace(dir)) {
        EmptyMessage = "未设置 Models 目录,请在「应用设置」中配置";
        IsBusy = false;
        return;
    }
    try {
        var rows = await Task.Run(() => _scanner.Enumerate(dir)).ConfigureAwait(true);
        _streamedRaw.Clear();
        foreach (var r in rows) _streamedRaw.Add(r);
        RebuildCardsAndChips();
        EmptyMessage = _allCards.Count == 0 ? "暂无已下载模型" : null;
        ConsoleLog.Add($"[scan] 完成,枚举到 {rows.Count} 个文件,耗时 {(int)sw.ElapsedMilliseconds} ms");
    } finally {
        IsBusy = false;
    }
}
```

`scanner.Enumerate(dir)` 直接 enumeration:遍历 `dir/<kind>/...` 找 `.safetensors`/`.ckpt`/`.gguf`/`.pt`/`.bin`/`.pth` 文件 → 每文件产一个 `DownloadedModel`(Kind 由父目录的 kind 名推断)+ parent dir 路径 + 文件大小 + mtime。无 DB 写,无 hash,无 API 调用。

### 4.2 卡片字段(显示)

| 字段 | 来源 | 格式 |
|---|---|---|
| Title | 文件名(去扩展名) | "sd_xl_base_1.0" |
| Kind | 父目录的 kind 名(checkpoint/lora/vae/controlnet/unet) | Kind chip |
| FullPath | 完整路径 | `<root>/<kind>/<model>/<file>.safetensors` |
| FileSize | `FileInfo.Length` | "6.5 GB" |
| ModifiedAt | `File.GetLastWriteTime` | "2026-09-12" |
| ParentDirDisplay | `Path.GetDirectoryName(FullPath)`,截断 | ".../checkpoints/sd_xl/" |
| PreviewImagePath | 同目录 sibling 找 `.png/.jpg/.jpeg`,basename 相同 | 找不到 = null(本地 fallback 不下载) |

### 4.3 右键菜单(ContextMenu,只 2 项)

```xml
<ContextMenu>
    <MenuItem Header="📂 打开所在文件夹" Command="{Binding OpenFolderCommand}" />
    <MenuItem Header="📋 复制完整路径" Command="{Binding CopyFullPathCommand}" />
</ContextMenu>
```

`OpenFolderCommand`:`explorer.exe /select,"{card.FullPath}"` —— Windows 选中文件。
`CopyFullPathCommand`:`Clipboard.SetText(card.FullPath)`。

### 4.4 ViewMode 持久化

保留 `model_settings.LocalModelsViewMode`(Cards/List),新增一个迁移:旧 T47 `LocalModelsViewMode` key 已存在,无需改。

`StarsOnlyFilter` 完全删除:不再有 `model_settings.LocalModelsStarsOnly` key,也不再有 toolbar 的 "⭐ 仅显示收藏" toggle。

### 4.5 SearchFilterMigration 范围缩小

只迁移 `Settings.LocalModelsFilter` → `model_settings.LocalModelsFilter`(原本就有),无改动。

## 5. 删除清单(列出每个被删的 source artifact)

| 删除 | 文件 |
|---|---|
| `LocalModelFilesRepository` | `Data/LocalModelFilesRepository.cs` |
| `LocalModelFilesRepositoryTests` | `tests-wpf/.../Data/LocalModelFilesRepositoryTests.cs`(如有) |
| `LocalModelOperations` | `Services/LocalModelOperations.cs` |
| `LocalModelOperationsTests` | `tests-wpf/.../Services/LocalModelOperationsTests.cs`(如有) |
| `LocalModelOverridesRepository` | `Data/LocalModelOverridesRepository.cs`(如有) |
| `CivitaiHashMatcher` | `Services/Civitai/CivitaiHashMatcher.cs` |
| `CivitaiHashCache` | `Services/Civitai/CivitaiHashCache.cs` |
| `ModelHasher` | `Services/Civitai/ModelHasher.cs` |
| `CivitAiLookupService` | `Services/CivitAiLookupService.cs` |
| `LocalModelFilesRepository.LoadAllMtimes` + fast-path | 集成在 `LocalModelsViewModel.cs`,删除相关 method |
| `LocalModelsViewModel.HashCache` field | 删 |
| `LocalModelsViewModel._lookup` / `_orchestrator` / `_civitaiCacheRepo` field | 删 |
| `LocalModelsViewModel._localModelFilesRepo` field | 删 |
| `LocalModelsViewModel._overridesRepo` field | 删 |
| `LocalModelsViewModel._ops` field | 删 |
| `LocalModelsViewModel._starredRepo` field | 删 |
| `LocalModelsViewModel.WithLocalPathOverride` / `SetOverridePath` / `DisplayPath` / `GetDefaultFullPath` | method 删 |
| `LocalModelCard.WithLocalPathOverride` / `LocalPathOverride` property | POCO 字段删 |
| `LocalModelCard.IsStarred` derived property | 删 |
| `LocalModelsViewModel.LookupCivitAiCommand` / `CopyFileNameCommand` / `CopyFullPathCommand` 之外 5 个 ContextMenu 命令 | 删 |
| `LocalModelsViewModel.StarCommand` | 删 |
| `LocalModelsViewModel.ReloadAsync` 里的 fast-path + Phase 1 + Phase 2 拆分 | 简化为单次 enumeration |
| `ThumbnailsView.xaml(.cs)` | 文件删除 |
| `ModelFilesystemScanner.HashAndMatch` method | 删 |
| `ModelFilesystemScanner.EnumeratePathsWithMtime` method(仅 fast-path 用) | 删 |
| `ModelFilesystemScanner.Phase1Completed` callback in ScanContext | 删 |
| `ModelFilesystemScanner.ScanContext` 类 | 简化为仅含 `IProgress<DownloadedModel>?`(纯 enumeration progress) |

## 6. 保留清单

| 保留 | 原因 |
|---|---|
| `ModelFilesystemScanner.Enumerate(string dir)` (新方法) | 纯 enumeration,返回 `List<DownloadedModel>` |
| `ModelFilesystemScanner.AllowedKindDirs` 白名单 | 用户明确要求 |
| `ModelFilesystemScanner.KindAliases` + `InferKind` | checkpoint/controlnet/vae/lora/unet → ModelKind enum |
| `ModelFilesystemScanner.FindPreviewImage` | 本地 sibling 同名 .png/.jpg/.jpeg |
| `LocalModelCard` POCO | Title/Kind/FullPath/Source/SourceId/SourceVersionId/DownloadedAt/SubfolderName/PreviewImagePath |
| `LocalModelsViewModel._streamedRaw` + `_allCards` + `FilteredModels` | UI 数据流 |
| `LocalModelsViewModel._searchText` + `ApplyFilter` + `ActiveChip` | UI state |
| `LocalModelsViewModel.IsConsoleVisible` + `ConsoleLog` + `_consoleSink` | T-D5 console panel |
| `LocalModelsViewModel.ReloadCommand` + `OpenFolderCommand` + `CopyFullPathCommand` | 3 个核心命令 |
| `LocalModelsViewModel.SearchBoxVisible` + `SearchText` | T46 search |
| `LocalModelsViewModel.ActiveChip` (kind chip filter) | T46/T47 UI |
| `LocalModelsViewModel.ViewMode` + Cards/List template selector | T47 view mode |
| `LocalModelsViewModel._localModelsSettings` (model_settings repo, 仅用 ViewMode key) | 持久化 view mode |
| `LocalModelSettingsRepository` + `model_settings` 表 | 保留,只 ViewMode 一个 key |
| `SearchFilterMigration` | 旧 Settings.LocalModelsFilter → model_settings |
| `LocalModelsView.xaml` + `LocalModelsView.xaml.cs` (右键 menu 只 2 项) | UI 容器 |
| `CardsView.xaml(.cs)` + `ListView.xaml(.cs)` | 两套 view |
| `ViewModeTemplateSelector` | 改枚举 |
| `LocalModelCardViewModel` (如有,纯 wrapper) | 保留 |
| T46i.1 KindChip 3D 描边样式 | 纯样式 |
| T46 search box debounce | 保留 |
| T47.7 IsoDateTimeConverter + `FormatDateTime` VM helper | 保留(显示 mtime 用) |

## 7. 改动文件清单(预计 12-15 个 + 删 6-8 个)

**删除**:
1. `src-wpf/ComfyUI.Manager/Data/LocalModelFilesRepository.cs`
2. `src-wpf/ComfyUI.Manager/Services/CivitAiLookupService.cs`
3. `src-wpf/ComfyUI.Manager/Services/Civitai/CivitaiHashMatcher.cs`
4. `src-wpf/ComfyUI.Manager/Services/Civitai/CivitaiHashCache.cs`
5. `src-wpf/ComfyUI.Manager/Services/Civitai/ModelHasher.cs`
6. `src-wpf/ComfyUI.Manager/Services/LocalModelOperations.cs`
7. `src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml`
8. `src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml.cs`
9. 相关测试文件(若有): `LocalModelFilesRepositoryTests`, `LocalModelOperationsTests`, `CivitAiLookupServiceTests`, `CivitaiHashMatcherTests`, `CivitaiHashCacheTests`, `ModelHasherTests`, `TensorOnlySha256HasherTests`(如存在)

**修改**:
1. `src-wpf/ComfyUI.Manager/Services/ModelFilesystemScanner.cs` — 简化为 `Enumerate(dir)` 纯 enumeration;删 `EnumeratePathsWithMtime` + `ScanContext` 复杂结构 + `HashAndMatch`
2. `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs` — 大幅瘦身,删除 ~ 600 行;新增 `OpenFolderCommand` + `CopyFullPathCommand`
3. `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs` — 删 `LocalModelOperations` / `LocalModelFilesRepository` / `LocalModelOverridesRepository` / `CivitAiLookupService` / `CivitaiHashCache` / `ModelHasher` 等 DI wire
4. `src-wpf/ComfyUI.Manager/App.xaml.cs` — 删 `OnStartup` 里对应的 factory 创建 + 注入
5. `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml` — 删除「🔎 CivitAI 查询」toolbar 按钮(若保留 toolbar 结构)+ 调整 layout
6. `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml.cs` — ContextMenu 只剩 2 项
7. `src-wpf/ComfyUI.Manager/Views/LocalModels/CardsView.xaml(.cs)` — 删除 preview image binding(match badge 不存在了)
8. `src-wpf/ComfyUI.Manager/Views/LocalModels/ListView.xaml(.cs)` — 同上
9. `src-wpf/ComfyUI.Manager/Views/LocalModels/ViewModeTemplateSelector.cs` — 改枚举值
10. `src-wpf/ComfyUI.Manager/Data/SqliteConnectionFactory.cs` — 删 `local_model_files` + `local_hash_cache` + `local_model_overrides` + `civitai_card_cache` + `starred_models` 表的 CREATE TABLE 段 + `EnsureColumn` 系列
11. `src-wpf/ComfyUI.Manager/Data/LocalModelSettingsRepository.cs` — 删 `LocalModelsStarsOnly` 相关 setter/getter(若有)

**测试新增**:
1. `tests-wpf/ComfyUI.Manager.Tests/Services/ModelFilesystemScannerTests.cs` — 新增 `Enumerate_OnlyAllowedKinds_SkipsOtherDirs` 测试(白名单验证)

## 8. 验证标准

1. **Build 0 错**
2. **Focused tests 全 PASS**(删 7 个测试文件后,新增 1 个白名单测试;其他不动)
3. **full-suite 测试**:全 PASS(可能有 0-2 个 pre-existing flaky)
4. **production 验证**:
   - 启动 app
   - 点击「本地模型」sidebar → 看到「点击「🔄 刷新」加载本地模型」placeholder
   - 点击「🔄 刷新」→ Console 显示 `[scan] 完成,枚举到 N 个文件,耗时 Xms`
   - 卡片展示文件名 + Kind chip + 大小 + mtime + parent dir 路径(截断)
   - 右键 → 只看到 2 项菜单
   - 「📂 打开所在文件夹」→ Windows 文件管理器打开对应目录并选中文件
   - 「📋 复制完整路径」→ 剪贴板有完整路径

## 9. 风险与边界

| 风险 | 缓解 |
|---|---|
| 删除过多导致 XAML 找不到 binding | 删前 grep 全部 binding 引用,删除 XAML 对应 binding |
| `MainViewModel.cs` 注入链复杂,漏改一个 factory 参数 | Plan task 里列每个 factory 的删除 + 每个 wire 调用点的更新 |
| `App.xaml.cs OnStartup` 里 `_civitaiCacheRepoFactory` 等工厂创建需要全部删 | 同上 |
| 测试集中在 `db.Factory`(state.db)写 `local_model_files` 行导致 pre-existing fail,本次需手动修测试或确认 pre-existing | 测试跟随 service 一起删,所以删后不再 fail |
| SqliteConnectionFactory 里 `EnsureColumn` 调用要同步删,否则新 DB 多余列 | 删 service 同时清 factory |
| Schema 迁移对老 DB:local_model_files 等表还存在但没人写 | 留着(不 DROP),下次 SQLite 启动不报错;用户视角无影响 |

## 10. 与已 shipped 功能的关系

- **T42 / T43 / T44 / T45 / T46 / T47**:这些 ship 的 commit 涉及 LocalModels 增强,本次相当于"反 T46+T47 退化"
- **T46 search box**:保留,纯 UI 改进
- **T47 多视图**:只保留 Cards/List,删 Thumbnails(需 preview)
- **T47 ContextMenu 7 命令**:全部删,只剩 2 项
- **T47 star 收藏**:全删
- **T47 view mode 持久化**:保留 ViewMode,删 StarsOnlyFilter
- **T47.7 raw JSON 解析 / T43 Nodelist**:与本次无关

## 11. 教训(给未来)

- **scope creep 警示**:T42-T47 在 LocalModels 上堆的功能严重超出用户实际需要。"用户问『能不能列文件』" 已经暗示了方向,任何"智能匹配/缓存/网络请求"的扩展都必须重新对齐用户意图
- **不必要的依赖注入污染**:14 个 nullable params 进 `LocalModelsViewModel` ctor,使得删除/替换极其痛苦 — 至少 4-5 个 service 删了之后还要回头清 MainViewModel 和 App.xaml.cs 的 wire。下次设计 VM 应当考虑 ctor 参数总数不超过 4-5 个
- **DB cache 不是越多越好**:329 个 model 文件的 mtime 比对省不了多少时间(磁盘 enumeration 几十 ms),DB cache 引入的复杂度远超收益
- **网络 API 调用不要默认开启**:CivitAI 查询每次都慢,用户没要求默认启用

## 12. 用户硬约束(2026-09-17 最终确认)

用户两次明确这两条,作为本 spec 实现阶段的硬约束,任何 subagent 不得违背:

1. **Kind 必须由「父目录的 kind 目录名」决定**
   - 即 `<root>/<kind>/...` 中的 `<kind>` segment
   - 只识别 5 个白名单值:`checkpoint`(可含 `checkpoints`)、`controlnet`(可含 `controlnets`)、`vae`(可含 `vaes`)、`lora`(可含 `loras`)、`unet`(可含 `unets`)
   - 大小写不敏感(`checkpoints` / `Checkpoints` / `CHECKPOINTS` 等价)
   - 用户原话:"是 checkpoint 就是 checkpoint,如果是 lora 就引用 preview"
   - **绝不可**用 model name / 子目录名 / 文件扩展名 / CivitAI metadata 推断 Kind

2. **preview 图必须「就地找」**
   - 同一目录 (`Path.GetDirectoryName(FullPath)`) 内 sibling 同 basename 的 `.png` / `.jpg` / `.jpeg` 文件
   - 字典序 first match
   - 用户原话:"如果有 preview 就用 preview 图,如果是 lora 就引用 preview"
   - **绝不可**走 CivitAI / HuggingFace / 任何网络 API 下载 preview
   - **绝不可**递归到子目录找
   - 找不到 preview 图 → `PreviewImagePath = null`,UI 用 placeholder 图 fallback(灰色背景 + 文件图标)
   - `Lora` / `lora` / `loras` 等大小写/复数变体都按"是 lora 就引用 preview"处理 — 即本地 sibling 搜索规则一致,不区分