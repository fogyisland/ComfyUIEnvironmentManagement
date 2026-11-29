# Settings 配置改写为 INF 文件 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把当前散落在 `<projectRoot>/.manager/settings.json` / `ui-preferences.json` / `base_env_profiles.json` 三份 JSON 用户配置统一改为 `<projectRoot>/config/*.inf` 格式,跟现有的 `config/sidebar.inf` 一致;`.manager/` 只留缓存 + SQLite 数据存储(state.db hash cache)。首次启动自动从老 JSON 一次性迁移。

**Architecture:**
1. 通用 INF 解析/写入层 `Services/Inf/{InfParser,InfWriter}.cs` — 基于已有 `SidebarInfParser` 扩展,支持简单 `key=value`(string/bool/int)+ 复杂值(List/Dict) JSON-encode 进单值;支持注释/空行/大小写无关 key。
2. `LocalDataPaths` 加 `ConfigDirectory` + `SettingsInfFile`/`UiPreferencesInfFile`/`BaseEnvProfilesInfFile` 三个属性,自动 `CreateDirectory`。
3. `SettingsRepository`、`UiPreferencesService`、`BaseEnvProfileLoader` 三个 service 改 INF 持久化,各带 `LoadWithLegacyJsonFallback()` 一次性迁移路径(检测老 .json → 解析 → 写新 .inf → 删老 .json)。
4. `App.xaml.cs` 启动序列在 `LocalDataMigrationService.RunIfNeeded()` 之后,各 service 的 Load 之前 — 已经在 service 内部做 fallback,启动序列无须新代码。

**Tech Stack:** .NET 8 / C# 12 / WPF / xUnit + System.Text.Json(复杂字段 JSON-encode)。

**Spec:** 当前 commit(in-flight,无独立 spec 文件,plan 即 spec)。

## Global Constraints

- **路径**:用户配置文件全部在 `<projectRoot>/config/`,跟现有 `sidebar.inf` 同目录;`.manager/` 仅留缓存 + state.db。
- **格式**:简单字段直接 `key=value`(string/bool/int),复杂字段(List/Dict/TemplateConfig 等) JSON-encode 到单值;`SidebarInfParser` 风格 — `#` 注释 / 空行 / 大小写无关 key / `=` 或 `:` 分隔。
- **迁移**:首次启动检测老 JSON 存在 → 解析 → 写 INF → 删老 JSON。`SettingsDefaults.Apply` 老字段迁移(template_comfyui_dir 等)继续走 `LoadWithRawJson` 重载。
- **SQLite 保持**:`state.db`(CivitaiHashCache 的 file_hashes 表,10k+ 行 PK 索引查询)不动 — 不是配置,是数据存储。
- **缓存 JSON 保持**:4 个 `*_cache.json`(catalog_metadata/pytorch_*/release_cache)不动 — 是缓存不是配置。
- **不破坏 test seam**:`SettingsRepository(string settingsPath)` 单参 ctor 是测试 seam,改 INF 后 `LoadWithLegacyJsonFallback` 走 .inf 路径,test seam 仍可用。
- **atomic write**:写 INF 用 `File.WriteAllText(tmp); File.Move(tmp, dest, overwrite)`(模式同 `LocalDataMigrationService` + SettingsRepository 当前直写,但加个 tmp 防止半写)— 实际现有 `SettingsRepository.Save` 是直写,先按现状不引入 tmp(避免本次改动叠加 atomic write 复杂度),后续单独 atomic-write PR 处理。
- **不改 sidebar.inf**:已是 INF,不动。
- **不删 sidebar.inf parser**:`SidebarInfParser` 仍用于 sidebar.inf(单一职责)。
- **命名**:`Settings` class 字段命名保留 camelCase `[JsonPropertyName]` 属性名作为 INF key(例:`theme`、`http_proxy_mode`、`templates`)。

---

## Task 1: 通用 INF Parser/Writer (foundation)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Services/Inf/InfParser.cs`
- Create: `src-wpf/ComfyUI.Manager/Services/Inf/InfWriter.cs`
- Create: `tests-wpf/ComfyUI.Manager.Tests/Services/Inf/InfParserTests.cs`
- Create: `tests-wpf/ComfyUI.Manager.Tests/Services/Inf/InfWriterTests.cs`

**Interfaces:**
- Produces:
  - `public static class InfParser { public static IReadOnlyDictionary<string, string> Parse(string text); public static IReadOnlyDictionary<string, string> ParseFile(string path); }` — flat dict(string key→raw string value,trim 空白),注释/空行/未知行静默跳过;大小写无关 key(归一化为 lowercase)
  - `public static class InfWriter { public static void Write(string path, IReadOnlyDictionary<string, string> entries); public static string ToText(IReadOnlyDictionary<string, string> entries); }` — 写 `# header comment` + `key = value` 格式,自动 CreateDirectory

- [ ] **Step 1: 写 InfParserTests 的失败测试(简单 + 注释 + 大小写无关 + JSON value)**

```csharp
[Fact] public void Parse_SimpleKeyValue_ReturnsDict()
[Fact] public void Parse_BlankLinesAndComments_Skipped()
[Fact] public void Parse_ColonOrEqualsSeparator_BothAccepted()
[Fact] public void Parse_KeyCaseInsensitive_NormalizesToLowercase()
[Fact] public void Parse_JsonEncodedValue_PreservedAsRawString()
[Fact] public void Parse_UnknownLine_SkippedSilently()
[Fact] public void Parse_DuplicateKey_LastWins()
[Fact] public void ParseFile_MissingFile_ThrowsFileNotFoundException() // production; tests 自己用 Parse(text) 测
```

- [ ] **Step 2: 跑测试确认 fail**

```bash
cd /d/ToolDevelop/ComfyUI && dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~InfParserTests" --nologo -v minimal
```

Expected: FAIL — InfParser class 还不存在。

- [ ] **Step 3: 写 `InfParser.cs`**

实现 Parse(TextReader) 走 StringReader + 行级 trim + `=` / `:` 分隔查找 + 大小写无关 → lowercase key + 跳过空行/`#` 注释/未知行(无分隔符或空 key)/重复 key(last-wins)。

- [ ] **Step 4: 跑测试确认 PASS**

Expected: 8/8 PASS。

- [ ] **Step 5: 写 InfWriterTests 的失败测试(round-trip + 注释 header + CreateDirectory)**

```csharp
[Fact] public void Write_ThenParse_RoundTripsAllEntries()
[Fact] public void Write_HeaderComment_AppearsInOutput()
[Fact] public void Write_JsonEncodedValue_WrittenAsRawString()
[Fact] public void Write_CreatesParentDirectoryIfMissing()
```

- [ ] **Step 6: 跑测试确认 fail**

- [ ] **Step 7: 写 `InfWriter.cs`**

实现 ToText(dict) → `# header (固定一行)\n\n` + 排序后的 `key = value\n`(稳定输出,git diff 友好)+ Write(path, dict) 走 `Directory.CreateDirectory(dir)` + `File.WriteAllText`。

- [ ] **Step 8: 跑测试确认 PASS**

Expected: 4/4 PASS。

- [ ] **Step 9: Commit**

```bash
cd /d/ToolDevelop/ComfyUI && git add src-wpf/ComfyUI.Manager/Services/Inf/ tests-wpf/ComfyUI.Manager.Tests/Services/Inf/ && git commit -m "feat(settings): general INF parser/writer foundation for config/*.inf"
```

---

## Task 2: LocalDataPaths ConfigDirectory + INF 路径属性

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Infrastructure/LocalDataPaths.cs`

**Interfaces:**
- Produces:
  - `public string ConfigDirectory { get; }` → `<projectRoot>/config`(`CreateDirectory` 保证存在)
  - `public string SettingsInfFile => Path.Combine(ConfigDirectory, "settings.inf");`
  - `public string UiPreferencesInfFile => Path.Combine(ConfigDirectory, "ui-preferences.inf");`
  - `public string BaseEnvProfilesInfFile => Path.Combine(ConfigDirectory, "base-env-profiles.inf");`
- 旧的 `SettingsFile`(指向 `.manager/settings.json`)、`BaseEnvProfilesFile`(指向 `.manager/base_env_profiles.json`)保留 — SettingsRepository 还要用它做 legacy JSON 检测;后续 Task 3/5 完成后这两个属性可删。

- [ ] **Step 1: 改 `LocalDataPaths.cs`** — 加 `ConfigDirectory` 属性 + 3 个 INF 路径属性;ctor 在 `Directory.CreateDirectory(Directory)` 后追加 `Directory.CreateDirectory(ConfigDirectory)`。

- [ ] **Step 2: Build 主项目确认编译**

```bash
cd /d/ToolDevelop/ComfyUI && dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj --nologo -v minimal
```

Expected: BUILD SUCCESS(没有调用方还在用新属性,所以不影响)。

- [ ] **Step 3: Commit**

```bash
cd /d/ToolDevelop/ComfyUI && git add src-wpf/ComfyUI.Manager/Infrastructure/LocalDataPaths.cs && git commit -m "feat(paths): add ConfigDirectory + settings/UI/base-env INF paths"
```

---

## Task 3: SettingsRepository migrate to INF (with legacy JSON fallback)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Data/SettingsRepository.cs`
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Data/SettingsRepositoryTests.cs`(改 + 加测试)

**Interfaces:**
- Produces:
  - ctor 不变 — `_settingsPath` 内部重命名为 `_settingsInfPath`,通过 LocalDataPaths 注入(`SettingsInfFile`)— 改 ctor 内部签名 `public SettingsRepository(LocalDataPaths paths) { _settingsInfPath = paths.SettingsInfFile; _legacyJsonPath = paths.SettingsFile; }`
  - `public virtual Settings Load()` → 优先 `_settingsInfPath`,不存在 → 走 `LoadWithLegacyJsonFallback()`,都不存在 → `new Settings()`
  - `public virtual (Settings, string? RawJson) LoadWithRawJson()` → 同上,但返 raw text 给 `SettingsDefaults.Apply` 做老字段迁移 — 这里 raw text 取自 .inf(给 SettingsDefaults.Apply 喂,SettingsDefaults.Apply 的 `TryMigrateOldTemplateComfyuiDir` 走 `JsonDocument.Parse(rawJson)` — 但 .inf 不是 JSON,会抛。**需调整 SettingsDefaults.Apply**:把 TryMigrateOldTemplateComfyuiDir 改成"如果 rawJson 是 .inf,跳过迁移(用户已是新格式,无老字段);如果是 .json,照常迁移",或者把 rawJson 来源改成"只在 legacy 路径下返 JSON 文本")
  - `public virtual void Save(Settings s)` → 写 `_settingsInfPath`(JSON-encode 复杂字段到 .inf)

- 复杂字段 JSON-encode helper:
  - `[JsonPropertyName]` 标注的 List/Dict 字段 → 序列化到 JSON string 当作 .inf value
  - 简单字段(string/bool/int/enum) → ToString()

- [ ] **Step 1: 写 SettingsRepositoryTests 新加 5 个失败测试**

```csharp
[Fact] public void Load_PrefersInfOverJson() // 新建 inf + 旧 json 都在 → load 的是 inf
[Fact] public void Load_FallsBackToLegacyJson_OnFirstRun() // 只有 json,没 inf → load json + 写 inf + 删 json
[Fact] public void Save_WritesInfFile()
[Fact] public void Load_ComplexFields_PreservedViaJsonEncode() // QuerySources 是 List<NodeSource>,round-trip 等值
[Fact] public void Load_DeletesLegacyJson_AfterMigration() // fallback 后老 .json 不存在
```

- [ ] **Step 2: 跑测试确认 fail**

- [ ] **Step 3: 改 `SettingsRepository.cs`**

实现 InfWriteStrategy:
- 简单字段:用反射遍历 `Settings` 属性 → `[JsonPropertyName]` → 取值 → ToString
- 复杂字段:List/Dict → JsonSerializer.Serialize(value)
- 写 .inf:header comment `# settings.inf — ...\n# <exeDir>/config/settings.inf\n# ...` + 排序 entries

Load 路径:
- `_settingsInfPath` 存在 → `InfParser.ParseFile(...)` → 反射写回 Settings 字段(简单字段 TryParse;复杂字段 JsonSerializer.Deserialize)→ 返
- 不存在 + `_legacyJsonPath` 存在 → `LoadInternal(legacyJson)` + `Save(s)` + `File.Delete(_legacyJsonPath)` + 返
- 都不存在 → `new Settings()`

- [ ] **Step 4: 改 SettingsDefaults.Apply 的 rawJson 处理**

`TryMigrateOldTemplateComfyuiDir` 现在走 `JsonDocument.Parse(rawJson)` — rawJson 是 .inf 时会失败。改成:`if (rawJson is null || !rawJson.TrimStart().StartsWith("{")) return;`(只在看起来是 JSON 的 rawJson 上跑迁移)— .inf 不会以 `{` 开头。

- [ ] **Step 5: 跑 SettingsRepositoryTests + 现有 SettingsDefaults.Apply 测试**

Expected: 新加 5/5 PASS,老的 SettingsRepositoryTests 仍 PASS(Load/Save 行为对调用方等价)。

- [ ] **Step 6: 跑全 settings 相关测试**

```bash
cd /d/ToolDevelop/ComfyUI && dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~Settings" --nologo -v minimal
```

Expected: 0 FAIL。

- [ ] **Step 7: Commit**

```bash
cd /d/ToolDevelop/ComfyUI && git add src-wpf/ComfyUI.Manager/Data/SettingsRepository.cs src-wpf/ComfyUI.Manager/Infrastructure/SettingsDefaults.cs tests-wpf/ComfyUI.Manager.Tests/Data/SettingsRepositoryTests.cs && git commit -m "feat(settings): SettingsRepository migrate to INF + legacy JSON fallback"
```

---

## Task 4: UiPreferencesService migrate to INF

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/UiPreferencesService.cs`
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Services/UiPreferencesServiceTests.cs`(如存在,改;不存在则新建)

**Interfaces:**
- Produces:
  - `DefaultPath` 属性:`<projectRoot>/config/ui-preferences.inf`(`UiPreferencesInfFile` 注入)
  - ctor 接受 `LocalDataPaths`:`public UiPreferencesService(LocalDataPaths paths, AppLogger? logger = null) { _paths = paths; ...; DefaultPath = paths.UiPreferencesInfFile; }`
  - 测试 seam:保持 `UiPreferencesService(string projectRoot, AppLogger? logger = null)` 单参 ctor(DefaultPath = `<projectRoot>/config/ui-preferences.inf`)
  - `LoadFromFile(path)`:`path` 优先 — 不存在 + 旧 `config/ui-preferences.json` 存在 → fallback 一次 + 删旧;都不存在 → defaults
  - `SaveToFile(path, prefs)`:写 .inf(8 字段全简单,无需 JSON-encode)

- [ ] **Step 1: 写测试** (类似 SettingsRepository:Load 优先 .inf + 旧 JSON fallback + Save 写 .inf + complex not needed 因为全简单)

```csharp
[Fact] public void LoadFromFile_InfExists_LoadsIt()
[Fact] public void LoadFromFile_LegacyJsonExists_MigratesToInf()
[Fact] public void LoadFromFile_BothMissing_ReturnsDefaults()
[Fact] public void SaveToFile_WritesInf()
[Fact] public void SaveThenLoad_RoundTripsAllFields()
```

- [ ] **Step 2-7: 同 Task 3 pattern(写失败测试 → 改 impl → 跑 PASS → commit)**

---

## Task 5: BaseEnvProfileLoader migrate to INF

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Data/BaseEnvProfileLoader.cs`
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Data/BaseEnvProfileLoaderTests.cs`(如存在)

**Interfaces:**
- Produces:
  - 加载/保存路径:`<projectRoot>/config/base-env-profiles.inf`(`BaseEnvProfilesInfFile`)
  - 旧的 `.manager/base_env_profiles.json` fallback(同上 pattern)

- [ ] **Step 1-7: 同 Task 3 pattern**

---

## Task 6: 启动序列 + 全套回归 + GUI smoke

**Files:** (Build / smoke 不产生 src 改动,但加 release staging 清理)

**Steps:**

- [ ] **Step 1: 跑全 suite**

```bash
cd /d/ToolDevelop/ComfyUI && dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --nologo -v minimal
```

Expected: PASS 数 + 老 flaky FAIL 数与 baseline 一致(无回归)。

- [ ] **Step 2: build_release.ps1 检查是否需更新**

如果脚本里 hardcode 了 `.manager/settings.json` 路径(用作 source-of-truth 拷贝),改为不拷 settings(运行时生成)— 实际看 build_release.ps1 当前逻辑。

- [ ] **Step 3: 触发 staging build**

```bash
cd /d/ToolDevelop/ComfyUI && powershell -File build_release.ps1
```

- [ ] **Step 4: GUI smoke 验证**

启动 staging,验证:
1. 老 `.manager/settings.json` 存在 → 启动后变成 `<projectRoot>/config/settings.inf`,settings 内容一致
2. 改 settings 页面 theme/language → 写回 `.inf` 成功(检查文件 mtime + 内容)
3. 关闭 app 再开 → 改动保留
4. `config/ui-preferences.inf` 同样迁移
5. `config/base-env-profiles.inf` 同样迁移
6. `config/sidebar.inf` 不动
7. `.manager/state.db` 不动
8. `.manager/*_cache.json` 不动

- [ ] **Step 5: Commit 收尾**

```bash
cd /d/ToolDevelop/ComfyUI && git add ... && git commit -m "chore(settings): release staging + GUI smoke verified"
```

---

## Self-Review

**Spec coverage:** 全 6 个用户配置文件 + 启动迁移 + SQLite 保持 + 缓存保持 都有任务覆盖。

**Placeholder scan:** 无 TBD / TODO / "实现细节"。

**Type consistency:** `InfParser.ParseFile` 返 `IReadOnlyDictionary<string,string>`,Task 3/4/5 都用同一签名。`LocalDataPaths.ConfigDirectory` 在 Task 2 定义,Task 3/4/5 引用。

**潜在冲突点:**
- Task 3 改 `SettingsDefaults.Apply` 的 `TryMigrateOldTemplateComfyuiDir` rawJson 判断 — 验证:老的 Apply 测试会仍然通过(legacy JSON 走 JSON 解析,INF 直接 return)
- Task 5 的 `BaseEnvProfileLoader` 当前是否真有写入?Grep 显示只在 LocalDataPaths 路径定义,实际代码可能在别处。先看后改,可能 Task 5 改成 no-op / 简化。
- Task 6 的 `build_release.ps1` 检查 — 可能脚本不拷贝 settings.json,而是 settings 由运行时生成 → Task 6 Step 2 改成 no-op。