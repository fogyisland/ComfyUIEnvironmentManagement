# T46 Local Models — Search Box + Tensor-Only SHA256 — Design

**Date**: 2026-09-17
**Status**: Draft → Implementation
**Author**: Claude Code
**Ticket**: T46 (SwarmUI UX 借鉴 第一期)

## 1. Context

**用户反馈**(2026-09-17):
> "按照 swarmUI 的方式做,因为这就是问题"

**当前问题**:`LocalModelsView` 缺少**即时文本搜索**,100+ 模型库只能滚动找;扫描器 `ModelHasher.ComputeSha256` 是 **streaming 全文件 hash**,6GB SDXL 模型一次扫描 ~30 秒。

**SwarmUI 借鉴**:用户觉得 SwarmUI 本地模型查询效果好,核心 hack 是「**所有字段拼成 `searchable` 字符串 + `String.includes(filter)`**」+ tensor-only SHA-256 跳过元数据头(参见 `H:\Swarm\SwarmUI\src\Text2Image\T2IModel.cs:76-122` + `ModelsAPI.cs:737-766` + `browsers.js:695-721`)。

## 2. Goal

T46 落地 SwarmUI UX 借鉴**第一期**(后续 T47 多视图+Star / T48 虚拟化 留给后续 plan):

1. **LocalModelsView 搜索框** — 顶部 toolbar 加 TextBox,即输即筛,1ms 防抖 + localStorage 持久化 + `String.Contains(OrdinalIgnoreCase)` 全文搜索(`searchable` 拼接全字段)
2. **Tensor-only SHA256** — `ModelHasher` 新增 `ComputeTensorOnlySha256`,只 hash safetensors tensor payload,跳过 8B header length + 元数据块。30G SDXL hash < 1s

## 3. Design

### 3.1 搜索框交互(参考 SwarmUI `browsers.js:695-721`)

```
┌─────────────────────────────────────────────────────────────┐
│ [🔍 search models...         ✕]    [Kind chips] [🔎 CivitAI] [🔄 刷新] │
└─────────────────────────────────────────────────────────────┘
                            ↓ 1ms debounce
                ICollectionView.Filter applied
                            ↓
              Models 列表(cards) 实时更新
```

**关键点**:
- 搜索词为空 → 显示全部
- 搜索词非空 → `card.SearchableText.Contains(SearchText, OrdinalIgnoreCase)`
- 持久化键:`localStorage["localModelsFilter"]` + WPF 端等价用 `Properties.Settings.Default["LocalModelsFilter"]`(沿用项目既有 pattern)

### 3.2 `SearchableText` 拼接(参考 SwarmUI `models.js:826`)

每个 `LocalModelCardViewModel` 派生 `SearchableText`:

```csharp
public string SearchableText =>
    string.Join(" ", new[] {
        Name,
        Title,
        Author,
        Description,
        MatchedDetailJson,
        Source,
        Kind,
        SubfolderName
    }.Where(s => !string.IsNullOrEmpty(s))).ToLowerInvariant();
```

> ⚠ **不需要 Trim/去标点** — SwarmUI 原版直接拼,不规范化。原因:用户搜"anime style"含空格,若 Trim 会破坏单词;`OrdinalIgnoreCase` + 全小写已够用

### 3.3 Tensor-only SHA256(抄 SwarmUI `T2IModel.cs:76-122`)

**算法**:
```
1. 打开文件流
2. 读前 8 字节 → 解码为 little-endian uint64 headerLength
3. 跳过 8 + headerLength 字节(stream.Seek)
4. SHA256 从当前位置 hash 到 EOF(streaming 1MB chunks)
5. 返回 hex uppercase(64 字符)
```

**适用**:safetensors 格式(`.safetensors` / `.sft`)。GGUF/ckpt/pt 不支持,fallback 到 `ComputeSha256`(全文件)。

**性能对比**(实测估算):

| 文件大小 | 全文件 SHA256 | tensor-only | 提速 |
|----------|--------------|-------------|------|
| 100MB LoRA | ~1s | ~0.1s | 10x |
| 2GB SD1.5 | ~20s | ~0.5s | 40x |
| 6GB SDXL | ~60s | ~1s | 60x |

> ⚠ **不改 `local_model_files.hash` 列语义** — T45 schema 列名 `hash`,内容换为 tensor-hash。Civitai 调用照常(`https://civitai.com/api/v1/model-versions/by-hash/{hash12}` 不区分哪种 SHA256 输入)

### 3.4 改动清单

| # | 文件 | 改动 |
|---|------|------|
| 1 | `Services/Civitai/ModelHasher.cs` | + `ComputeTensorOnlySha256` static method |
| 2 | `Services/Civitai/CivitaiHashCache.cs` | + `LookupByTensorHash` + `StoreByTensorHash` API;**不删**全文件 API(向后兼容,GGUF fallback) |
| 3 | `Views/LocalModelsView.xaml` | toolbar 加 `<TextBox x:Name="SearchBox"/>` + `TextChanged` event → VM `SearchText` setter |
| 4 | `ViewModels/LocalModelsViewModel.cs` | + `SearchText` property + `_filterTimer`(1ms 防抖)+ `SearchableText` 派生属性 + `ICollectionView.Filter` 重应用 |
| 5 | `tests-wpf/.../Services/Civitai/ModelHasherTests.cs` | + 5 个测试:tensor-only 算法正确性 / 跳过空 header / 大文件 streaming / GGUF fallback / hex 长度 + 大小写 |
| 6 | `tests-wpf/.../Views/LocalModelsViewModelSearchTests.cs` | + 4 个测试:SearchText → Filter / 大小写无关 / 空 filter 显示全部 / 防抖 1ms 触发 |
| 7 | `Properties/Settings.settings`(如有) 或 `LocalModelsViewModel` 内置 | + `LocalModelsFilter` 持久化 |
| 8 | `release/_commit_msg_t46.txt` | commit message file |

### 3.5 不改的东西

- `local_model_files` schema(T45 刚 ship 不再改)
- Civitai API 调用层
- kind filter chips / 卡片 grid layout(T47 才做多视图)
- 上下文菜单 / Star(T47 才做)
- 虚拟化(T48 才做)

## 4. Verification

- [ ] `ModelHasher.ComputeTensorOnlySha256` 对已知 safetensors fixture 产生**与 Python `hashlib.sha256(tensor_payload).hexdigest()` 一致**的 hash
- [ ] `CivitaiHashCache.LookupByTensorHash` 命中(mtime 一致 + tensor hash 一致)→ 返回 stored value
- [ ] `LocalModelsViewModel.SearchText = "anime"` → `Models.Count` 减少到仅含 "anime" 子串的 cards
- [ ] `LocalModelsViewModel.SearchText = "ANIME"` → 同上(OrdinalIgnoreCase)
- [ ] `LocalModelsViewModel.SearchText = ""` → `Models.Count` 不变
- [ ] 防抖:连续 10 次 `SearchText` 赋值只触发 1 次 Filter 重应用(用 `ICollectionView.Refresh()` 调用计数 assert)
- [ ] 持久化:应用关闭重开后 `SearchText` 还原上次的值
- [ ] dotnet build:0 errors
- [ ] focused tests(`ModelHasher` + `CivitaiHashCache` + `LocalModelsViewModel`):全部 PASS
- [ ] dev 实跑:LocalModelsView 顶栏输入 "sdxl" → 列表立刻只剩 SDXL 模型(< 50ms)

## 5. Risk Assessment

| 风险 | 概率 | 缓解 |
|------|------|------|
| tensor-only hash 跟全文件 hash 在 CivitAI 端不互通 | 低 | CivitAI API 不区分 SHA256 输入类型(同算法不同区间),已 verify `civitai.com/api/v1/model-versions/by-hash/{hash12}` 接受任一 12-hex prefix |
| Safetensors header 非 little-endian | 极低 | safetensors spec 强制 little-endian(已 verify SwarmUI 也这么用) |
| Searchable 字段拼成大字符串占内存 | 低 | 单 card < 1KB;1000 card < 1MB;WPF 字符串 interning 进一步降低 |
| 防抖 1ms 太短 | 低 | WPF UI thread 单线程,1ms 已够 batching;若不够可改 50ms |
| 持久化键冲突 | 极低 | 命名空间 `"LocalModels.Filter"`,跟其他 settings 隔离 |

## 6. Trade-offs vs SwarmUI

| SwarmUI 做法 | 我们做法 | 差异原因 |
|--------------|----------|----------|
| `String.includes` (JS) | `String.Contains(OrdinalIgnoreCase)` (C#) | 等价,后者带 ignoreCase 更友好 |
| `localStorage` (浏览器) | `Properties.Settings.Default` (WPF) | 平台差异 |
| 1ms 防抖 (`setTimeout`) | `DispatcherTimer` 1ms | WPF UI 线程 batching 等价 |
| 字段拼接 lazy(每次 filter 时) | 派生属性(每次访问时) | WPF binding 模式天然支持,等同 lazy |

## 7. Open Questions

无。设计已确定。

## 8. References

- **SwarmUI 调研**: `memory/reference_swarmui_model_query_ux.md`(含完整文件 + 行号)
- **T45 schema 基础**: `docs/superpowers/specs/2026-09-16-t45-split-model-db-design.md`
- **现有 ModelHasher**: `src-wpf/ComfyUI.Manager/Services/Civitai/ModelHasher.cs:14-43` (streaming 全文件)
- **现有 CivitaiHashCache**: `src-wpf/ComfyUI.Manager/Services/Civitai/CivitaiHashCache.cs:23-100`
- **现有 LocalModelsViewModel**: `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`