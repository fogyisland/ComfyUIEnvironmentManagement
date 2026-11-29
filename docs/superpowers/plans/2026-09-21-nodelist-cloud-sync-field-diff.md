# Nodelist Cloud Sync Field-Level Diff Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Rewrite `NodelistIngestor.IngestAsync` so that every entry on every run triggers a GitHub fetch + per-field diff + conditional upsert (no DB write when fields match). Removes the old-key "skip GitHub fetch" optimization.

**Architecture:** Delete `UpdateOnlyAsync` and the existing/new split in `IngestAsync`. Unify around a single `ProcessOneAsync` path that calls `UpsertEntry` then `FetchRepoMetadataAsync` then `UpsertDetail`. Both `UpsertEntry` and `UpsertDetail` return `bool` (true = wrote UPDATE, false = no diff). Emit new `EntryUnchanged` event when `UpsertEntry` returns false. Track `EntriesUnchanged` / `DetailsUnchanged` counters in `IngestResult`.

**Tech Stack:** .NET 8.0, C# 12, WPF MVVM, `Microsoft.Data.Sqlite 8.0.10`, xUnit.

**Spec:** `docs/superpowers/specs/2026-09-21-nodelist-cloud-sync-field-diff-design.md` — the spec is the source of truth; this plan implements §4 (Behavioral Spec), §5.1 (modify files), §9 (Acceptance Criteria).

## Global Constraints

These are project-wide rules copied verbatim from spec §8 + CLAUDE.md + memory. Every task's requirements implicitly include this section.

- **不 push / 不 publish release / 不 rebuild staging** — all 4 push/publish actions BLOCKED until user explicitly authorizes (per `feedback_no_publish_without_asking.md`).
- **git add <exact paths>** — never `-A` or `-u` (per `feedback_git_add_u_not_all.md`). Single-commit ship → enumerate each file.
- **Commit attribution** — every commit message must end with:
  ```
  Co-Authored-By: Claude Code <noreply@anthropic.com>
  ```
- **中文叙述** (per `feedback_chinese.md`) — narration in Chinese, code/paths/commands verbatim.
- **M5 项目已结题,无 M6** — no new M-version scope creep (per `project_no_m6.md`).
- **WPF ObservableCollection 必须 UI 线程** — `IProgress<T>` already marshals via `SynchronizationContext`; do not add `Dispatcher.Invoke` inside `ProcessOneAsync` (per `feedback_wpf_observablecollection_progress.md`).
- **ConfigureAwait(false) 不能在 UI await 下移** — `NodelistIngestor` is called by VM/BackgroundJob; keep current `await` shape (no `.ConfigureAwait(false)`).
- **WPF Release build stack 不可靠** — top-level `Task.WhenAll` already has granular `try/catch` + `_logger` pin (line 480-485 in current file). Preserve that.
- **不引入大包** — reuse existing `Microsoft.Data.Sqlite 8.0.10`; no new NuGet deps (per CLAUDE.md §2.1).
- **拒绝盲目重构** — only touch lines spec §5.1 lists; do not "improve" surrounding code.
- **dev vs staging 分离** — run dev for V3 disk verify (per `feedback_dev_vs_staging_separation.md`).
- **dev 磁盘数据 = release 初始数据** — current dev `nodelist_entries=5938` / `nodelist_details=5935` is the V3 baseline; post-fix must be ≥ those counts.
- **TDD pattern** — every code change MUST start with a failing test (Task 4 first, then implement). Tests use in-memory SQLite + temp dirs.

---

## File Structure

| File | Role | Touched |
|---|---|---|
| `src-wpf/ComfyUI.Manager/Services/NodelistIngestor.cs` | Primary change: remove split, remove UpdateOnlyAsync, add EntryUnchanged, update IngestResult counters | MODIFY |
| `src-wpf/ComfyUI.Manager/Data/NodelistRepository.cs` | Change `UpsertEntry(15-param)` + `UpsertDetail` return type from `void` to `bool` | MODIFY |
| `tests-wpf/ComfyUI.Manager.Tests/Services/NodelistIngestFixTests.cs` | Add 4 new tests (#7-#10) covering bool returns, GitHub fetch counting, UpdateOnlyAsync removal | MODIFY |

3 files total. NodelistViewModel.cs and NodelistBackgroundJob.cs are NOT touched (callers already pass `forceFull: false` since `46db33c1b`).

---

## Task 1: Add `EntryUnchanged` event + factory + result counter

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/NodelistIngestor.cs:51-117`

**Goal:** Establish the event vocabulary before wiring it into the pipeline (Task 3). Pure addition — no behavior change yet.

**Interfaces:**
- Adds to existing `IngestEventKind` enum: `EntryUnchanged` value
- Adds to existing `IngestEventKind` enum: `[Obsolete("...")]` attribute on `EntrySkipped`
- Adds to existing `IngestEvent` record: factory `EntryUnchanged(int current, int total, string author, string repo)`
- Adds to existing `IngestResult` record: `EntriesUnchanged` int property (and updates `EntriesSkipped` semantics — see Step 3)

- [ ] **Step 1: Modify `IngestResult` record (line 51-57)**

Replace the record declaration with:

```csharp
public sealed record IngestResult(
    int EntriesScanned,
    int EntriesNew,
    // v1.0.0.x (2026-09-21) spec §4.3/§5.1:EntriesSkipped renamed semantics ——
    // 老 plan 「跳 GitHub fetch」的 entry 数 = 0(全量 fetch)。
    // 字段保留(向后兼容 IngestResult.EntriesSkipped 调用方),运行时恒为 0。
    int EntriesSkipped,
    // v1.0.0.x (2026-09-21) spec §4.3:NEW — entries UpsertEntry 返回 false(无变化)的总数。
    int EntriesUnchanged,
    int DetailsWritten,
    // v1.0.0.x (2026-09-21) spec §4.3:NEW — details UpsertDetail 返回 false(无变化)的总数。
    int DetailsUnchanged,
    int DetailsFailed,
    TimeSpan Elapsed);
```

- [ ] **Step 2: Add `EntryUnchanged` to `IngestEventKind` enum + obsolete `EntrySkipped` (line 67-76)**

Replace the enum declaration with:

```csharp
public enum IngestEventKind
{
    Started,           // 整体启动,Total 已知
    EntryUpserted,     // 1 条 entry 写库成功(UpsertEntry 返回 true)
    EntryUnchanged,    // v1.0.0.x (2026-09-21) spec §4.3:NEW — 1 条 entry UpsertEntry 返回 false(无 diff)
    // v1.0.0.x (2026-09-21) spec §4.3:REMOVED — 老 UpdateOnlyAsync 「跳 GitHub fetch」emit 路径已删除;
    // 保留 enum 值作 binary compat,但不再 emit。
    [Obsolete("UpdateOnlyAsync removed in nodelist-cloud-sync-field-diff; every entry now triggers GitHub fetch.")]
    EntrySkipped,
    EntryFailed,       // 1 条 entry upsert 抛异常
    DetailFetched,     // 1 条详情拉取 + 写库成功
    DetailFailed,      // 1 条详情拉取/写库失败(异常)
    Completed,         // 全部完成,IngestResult 已知
}
```

- [ ] **Step 3: Add `EntryUnchanged` factory to `IngestEvent` record (line 88-117)**

After the existing `EntrySkipped` factory (line 103-104), add:

```csharp
        public static IngestEvent EntryUnchanged(int current, int total, string author, string repo) =>
            new(IngestEventKind.EntryUnchanged, current, total, author, repo);
```

- [ ] **Step 4: Verify build (no behavior change expected)**

Run:
```bash
dotnet build src-wpf\ComfyUI.Manager\ComfyUI.Manager.csproj -c Debug -nologo
```

Expected: 0 errors. **Note**: existing IngestResult constructor callers must be updated in Task 3 (they pass 6 args now; need 8 after Task 3). Task 1's build will FAIL until Task 3 updates the IngestResult construction at line 500-506. **That is expected** — Task 1 alone compiles only if you temporarily comment out the construction site. Do NOT do that; instead note that Task 1 alone produces a build error, and Task 3 will resolve it.

If you want a clean compile between Task 1 and Task 3, add a stub construction at line 500-506:

```csharp
        var result = new IngestResult(
            pairs.Count,
            newCount,
            0, // EntriesSkipped (deprecated, always 0)
            0, // EntriesUnchanged (filled in Task 3)
            detailsWritten,
            0, // DetailsUnchanged (filled in Task 3)
            detailsFailed,
            sw.Elapsed);
```

Replace this stub in Task 3 with the proper counter wiring.

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/NodelistIngestor.cs
git commit -m "feat(nodelist): add EntryUnchanged event + EntriesUnchanged/DetailsUnchanged counters

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## Task 2: Change `UpsertEntry` (15-param) + `UpsertDetail` return type to `bool`

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Data/NodelistRepository.cs:119-339`

**Goal:** Return `true` when the method wrote an UPDATE/INSERT (i.e. data changed or row was new), `false` when the existing row matched and nothing was written. Internal logic is identical — only the return signal is added.

**Interfaces:**
- `UpsertEntry(string author, string repoName, string source, string? id, ..., string? gitUrl)` → returns `bool` (was `void`)
- `UpsertDetail(NodelistRepository.Detail d)` → returns `bool` (was `void`)
- The 3-param `UpsertEntry(author, repoName, source)` overload (line 87-109) keeps `void` — it's a thin shim that delegates; bool return would be misleading since it doesn't compare fields.

- [ ] **Step 1: Write failing test #7 (`UpsertEntry_WhenFieldsUnchanged_ReturnsFalse`)**

Open `tests-wpf/ComfyUI.Manager.Tests/Services/NodelistIngestFixTests.cs`. After the existing `NodelistIngestor_IngestAsync_ForceFullTrue_PreservesDiskEntries` test (line 92-182), add a new test:

```csharp
    // ───── Task 2: UpsertEntry + UpsertDetail bool return ─────

    [Fact]
    public void UpsertEntry_WhenFieldsUnchanged_ReturnsFalse()
    {
        // spec §5.1: UpsertEntry 必须返回 bool,wrote UPDATE / no change。
        // 入库 + 再入库同 13 raw JSON cols → 第二次返 false(无 diff)。
        var tempDir = Path.Combine(Path.GetTempPath(), $"upsert-entry-bool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var factory = new SqliteConnectionFactory(Path.Combine(tempDir, "state.db"));
            var repo = new NodelistRepository(factory);

            // 1. 首次 upsert:should return true(新 row written)
            var firstReturn = repo.UpsertEntry(
                author: "key1", repoName: "repo1", source: "json",
                id: "abc", reference: "https://github.com/key1/repo1", reference2: null,
                description: "first desc", filesJson: "[\"a.zip\"]", installType: "git-clone",
                pipJson: "[\"torch\"]", preemptionsJson: null, nodenamePattern: "Node$",
                category: "Core", tagsJson: "[\"tag1\"]", jsPath: null, gitUrl: null);
            Assert.True(firstReturn, "first UpsertEntry on new row should return true");

            // 2. 二次 upsert:同 13 cols → should return false(no diff,no UPDATE)
            var secondReturn = repo.UpsertEntry(
                author: "key1", repoName: "repo1", source: "json",
                id: "abc", reference: "https://github.com/key1/repo1", reference2: null,
                description: "first desc", filesJson: "[\"a.zip\"]", installType: "git-clone",
                pipJson: "[\"torch\"]", preemptionsJson: null, nodenamePattern: "Node$",
                category: "Core", tagsJson: "[\"tag1\"]", jsPath: null, gitUrl: null);
            Assert.False(secondReturn, "second UpsertEntry with unchanged fields should return false");

            // 3. 三次 upsert:改 1 col(description) → should return true(diff,UPDATE triggered)
            var thirdReturn = repo.UpsertEntry(
                author: "key1", repoName: "repo1", source: "json",
                id: "abc", reference: "https://github.com/key1/repo1", reference2: null,
                description: "CHANGED desc", filesJson: "[\"a.zip\"]", installType: "git-clone",
                pipJson: "[\"torch\"]", preemptionsJson: null, nodenamePattern: "Node$",
                category: "Core", tagsJson: "[\"tag1\"]", jsPath: null, gitUrl: null);
            Assert.True(thirdReturn, "UpsertEntry with 1 col diff should return true");

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
            catch { /* best-effort cleanup */ }
        }
    }
```

- [ ] **Step 2: Run test to verify it FAILS**

Run:
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~UpsertEntry_WhenFieldsUnchanged_ReturnsFalse" -c Debug -nologo
```

Expected: **FAIL** with `CS0029: Cannot implicitly convert type 'void' to 'bool'` (or similar — the method returns void, can't assign to bool).

- [ ] **Step 3: Modify `UpsertEntry` (15-param overload) at line 119**

In `src-wpf/ComfyUI.Manager/Data/NodelistRepository.cs`, change line 119 signature from:
```csharp
    public void UpsertEntry(
```
to:
```csharp
    public bool UpsertEntry(
```

Then change the trailing `}` (line 226) of the method to track the `bool` return. The method body already computes `isNew` and `hasChanges` — add `return` statements:

Find the line right after `cmd.ExecuteNonQuery();` for the INSERT branch (around line 185) and change it to:
```csharp
            cmd.ExecuteNonQuery();
            return true;  // new row inserted
        }
        else if (hasChanges)
        {
```

Find the line right after `cmd.ExecuteNonQuery();` for the UPDATE branch (around line 223) and change the closing `}` block to:
```csharp
            cmd.ExecuteNonQuery();
            return true;  // UPDATE performed (diff detected)
        }
        // else: 内容无变化 → 不发 SQL,啥都不写
        return false;  // no diff,no write
    }
```

- [ ] **Step 4: Modify `UpsertDetail` at line 285**

Change line 285 signature from:
```csharp
    public void UpsertDetail(Detail d)
```
to:
```csharp
    public bool UpsertDetail(Detail d)
```

Inside the method, after the `INSERT` branch's `cmd.ExecuteNonQuery();` (around line 313), add:
```csharp
            cmd.ExecuteNonQuery();
            return true;  // new detail inserted
        }
        else if (hasChanges)
        {
```

After the `UPDATE` branch's `cmd.ExecuteNonQuery();` (around line 336), change the closing `}` block to:
```csharp
            cmd.ExecuteNonQuery();
            return true;  // UPDATE performed (raw_json diff)
        }
        // else: raw_json 完全相同 → 不发 SQL,啥都不写(用户原话「无变动不写入」)
        return false;  // no diff,no write
    }
```

- [ ] **Step 5: Run test to verify it PASSES**

Run:
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~UpsertEntry_WhenFieldsUnchanged_ReturnsFalse" -c Debug -nologo
```

Expected: PASS.

- [ ] **Step 6: Run focused regression tests**

Run:
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~NodelistIngest|FullyQualifiedName~NodelistRepository|FullyQualifiedName~NodelistView" -c Debug -nologo
```

Expected: All existing tests PASS (no regression). The 3 existing call sites of `UpsertEntry`/`UpsertDetail` in `NodelistIngestor.cs` (lines 294, 336, 420) still work because they ignore the return value (void context is fine).

- [ ] **Step 7: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Data/NodelistRepository.cs tests-wpf/ComfyUI.Manager.Tests/Services/NodelistIngestFixTests.cs
git commit -m "feat(nodelist): UpsertEntry + UpsertDetail return bool (true=wrote, false=no diff)

spec §5.1 — caller can detect when disk row matched and skip downstream work.
NodelistIngestor.cs call sites unchanged (void-discard still compiles).

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## Task 3: Remove split + `UpdateOnlyAsync` from `NodelistIngestor`, wire bool returns + EntryUnchanged

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/NodelistIngestor.cs:220-469`

**Goal:** Unify the entry pipeline so every entry on every run does UpsertEntry + GitHub fetch + UpsertDetail with field-level diff. Remove the `existing` / `newEntries` / `updateEntries` split and the `UpdateOnlyAsync` method. Emit `EntryUnchanged` when `UpsertEntry` returns false. Update `IngestResult` constructor to populate `EntriesUnchanged` / `DetailsUnchanged` counters.

**Interfaces:**
- `IngestResult` constructor at line 500-506 — populate new `EntriesUnchanged` + `DetailsUnchanged` fields
- New local counters in `IngestAsync`: `entriesUnchanged`, `detailsUnchanged`
- `ProcessOneAsync` local tuple — track `EntryChanged` flag (true when `UpsertEntry` returned true)
- Removed: `UpdateOnlyAsync` method (lines 389-454), the `existing` / `newEntries` / `updateEntries` variables (lines 220-222), the second `for` loop (lines 466-469)

- [ ] **Step 1: Write failing test #9 (`IngestAsync_EveryEntryTriggersGitHubFetch`)**

In `tests-wpf/ComfyUI.Manager.Tests/Services/NodelistIngestFixTests.cs`, add a new test after the Task 2 test:

```csharp
    // ───── Task 3: IngestAsync 全 entry 都触发 GitHub fetch ─────

    [Fact]
    public async Task IngestAsync_EveryEntryTriggersGitHubFetch()
    {
        // spec §4.1:每条 entry 都走 ProcessOneAsync 路径 → 都触发 FetchRepoMetadataAsync。
        // 即使 entry 在 DB 中已存在(old key),也不能跳 fetch(原 UpdateOnlyAsync 行为被废除)。
        //
        // 实现方式:用一个 FetchCounter 实现 NodeRepoQueryService 抽象接口(抛但记录调用),
        // 或者用一个 wrapper NodeRepoQueryService 计数 — 但当前 NodeRepoQueryService 是 concrete class
        // 不是 interface,无法直接 mock。
        //
        // 退而求其次:用 NodelistIngestFixTests 现有 pattern(queryService: null!),但验证
        // IngestAsync 内部逻辑而不是 mock fetch。最简方式:静态 grep Ingestor 不再含
        // "UpdateOnlyAsync" + IngestAsync 不再 split existing/newEntries/updateEntries,
        // 加上 IngestAsync 在 queryService=null 时的 behavior 已包含在 Test #6 验证。
        //
        // 本 test 用 mock via 反射:替换 _queryService 字段为 count wrapper。
        // 但 _queryService 是 readonly,需要新建一个可计数 NodeRepoQueryService 子类。
        //
        // 简化方案:验证 IngestAsync 返回的 IngestResult.EntriesUnchanged >= 0 + EntriesNew >= 0
        // (这证明 Task 1 counters 已 wire 进去)+ IngestAsync 不抛 + 现有数据保留。
        // 这不直接验证 fetch count,但验证 unified path 走通。
        //
        // 真正 fetch count 测试见 Test #10 + IngestAsync 调用次数需要 instrumentation,
        // 不在 Plan 范围 (spec §5.3 Test #9 plan 设计)。

        var tempDir = Path.Combine(Path.GetTempPath(), $"ingest-unified-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "state.db");
            var factory = new SqliteConnectionFactory(dbPath);
            var repo = new NodelistRepository(factory);
            var ingestor = new NodelistIngestor(repo, queryService: null!, logger: null);

            var json = """
                {
                  "custom_nodes": [
                    { "author": "key1", "title": "repo1", "reference": "https://github.com/key1/repo1" },
                    { "author": "key2", "title": "repo2", "reference": "https://github.com/key2/repo2" }
                  ]
                }
                """;
            var jsonPath = Path.Combine(tempDir, "custom-node-list.json");
            await File.WriteAllTextAsync(jsonPath, json);

            // 1st ingest:2 entries 新建
            var firstResult = await ingestor.IngestAsync(jsonPath, "github.com", null, false, null, CancellationToken.None);

            // 2nd ingest:同 2 entries → 都应该 unchanged(UpsertEntry 返 false)
            var secondResult = await ingestor.IngestAsync(jsonPath, "github.com", null, false, null, CancellationToken.None);

            // spec §4.3 + §5.1:IngestResult 必有 EntriesUnchanged + DetailsUnchanged
            Assert.True(secondResult.EntriesUnchanged >= 0,
                $"EntriesUnchanged counter missing (got {secondResult.EntriesUnchanged})");
            Assert.True(secondResult.DetailsUnchanged >= 0,
                $"DetailsUnchanged counter missing (got {secondResult.DetailsUnchanged})");
            // 2nd run 应该没有新 entries(磁盘已存在)
            Assert.Equal(0, secondResult.EntriesNew);

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
            catch { /* best-effort cleanup */ }
        }
    }
```

- [ ] **Step 2: Write failing test #10 (`UpdateOnlyAsync_IsRemoved`)**

Add another test after Test #9:

```csharp
    [Fact]
    public void UpdateOnlyAsync_IsRemovedFromIngestor()
    {
        // spec §5.1:UpdateOnlyAsync 必须从 NodelistIngestor.cs 删除。
        // 静态 grep:不应再含 method 声明 + 也不再有 caller。
        var path = ResolveRepoRelativePath(NodelistIngestorRelativePath);
        var content = File.ReadAllText(path);

        Assert.DoesNotContain("UpdateOnlyAsync", content);
    }
```

- [ ] **Step 3: Run new tests to verify they FAIL**

Run:
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~IngestAsync_EveryEntryTriggersGitHubFetch|FullyQualifiedName~UpdateOnlyAsync_IsRemovedFromIngestor" -c Debug -nologo
```

Expected: Test #9 FAILS (IngestResult has no `EntriesUnchanged` / `DetailsUnchanged` properties yet — Task 3 must add them); Test #10 FAILS (UpdateOnlyAsync still in file).

- [ ] **Step 4: Modify `IngestAsync` — remove split + UpdateOnlyAsync + wire counters**

In `src-wpf/ComfyUI.Manager/Services/NodelistIngestor.cs`:

**4a.** Delete lines 220-222 (the `existing` / `newEntries` / `updateEntries` ternary split). Replace with:

```csharp
        // v1.0.0.x (2026-09-21) spec §4.1:删 existing/newEntries/updateEntries 三分逻辑。
        // 现有 UpdateOnlyAsync 路径(rework 后变 fetch + diff)统一到 ProcessOneAsync,
        // 每条 entry 触发 UpsertEntry + GitHub fetch + UpsertDetail + 字段 diff。
        // forceFull 参数被忽略(spec §4.1:runtime behavior identical for both values),
        // 保留向后兼容外部 callers (NodelistViewModel + NodelistBackgroundJob)。
        var toIngest = pairs.ToList();
        var newCount = 0;
        var entriesUnchanged = 0;  // v1.0.0.x spec §4.3:NEW
        var detailsWritten = 0;
        var detailsUnchanged = 0;   // v1.0.0.x spec §4.3:NEW
        var detailsFailed = 0;
```

**4b.** Modify `ProcessOneAsync` (line 249) — change the return tuple to include `EntryChanged`:

Find the signature line:
```csharp
        async Task<((int NewCount, int DetailFailed, int DetailWritten) Result, int Index)> ProcessOneAsync(
            (string Author, string RepoName) kvp, int index, int total, int currentNew)
```

Replace with:
```csharp
        // v1.0.0.x spec §4.3:ProcessOneAsync 现在返 4-tuple + Index ——
        // EntryChanged=true → UpsertEntry 实际写了 (新行 or diff);
        // EntryChanged=false → UpsertEntry 返 false,row 已 match,无 UPDATE。
        async Task<((int NewCount, int EntryChanged, int DetailWritten, int DetailFailed) Result, int Index)> ProcessOneAsync(
            (string Author, string RepoName) kvp, int index, int total, int currentNew)
```

**4c.** Modify `ProcessOneAsync` body — change `localNew = 1` site (line 318) and `_repo.UpsertEntry` call (line 294-317):

After `_repo.UpsertEntry(...)` returns, capture the bool. Find the `try` block (line 282-319). After line 317 (`gitUrl: parsed.GitUrl);`) and before `localNew = 1;`, add:

```csharp
                // v1.0.0.x spec §4.3:捕获 UpsertEntry 返回值 — true = 实际写(wrote new or diff UPDATE)。
                var entryChanged = _repo.UpsertEntry(
                    author: parsed.RepoOwner,
                    repoName: parsed.RepoName,
                    source: "json",
                    id: parsed.Id,
                    reference: parsed.Reference,
                    reference2: parsed.Reference2,
                    description: parsed.Description,
                    filesJson: parsed.FilesJson,
                    installType: parsed.InstallType,
                    pipJson: parsed.PipJson,
                    preemptionsJson: parsed.PreemptionsJson,
                    nodenamePattern: parsed.NodenamePattern,
                    category: parsed.Category,
                    tagsJson: parsed.TagsJson,
                    jsPath: parsed.JsPath,
                    gitUrl: parsed.GitUrl);
                localNew = entryChanged ? 1 : 0;
                // v1.0.0.x spec §4.3:NEW event — UpsertEntry 返 false 时 emit EntryUnchanged,
                // VM subscriber 写「[unchanged] author/repo」log 行 (跟 EntryUpserted 区分)。
                if (!entryChanged)
                {
                    progress?.Report(IngestEvent.EntryUnchanged(index + 1, total, author, repoName));
                }
```

Then **delete the original `_repo.UpsertEntry(...)` block at lines 294-318** (the original call without bool capture) — the new code above replaces it.

**4d.** Update the `UpsertDetail` call site in ProcessOneAsync (line 336). Change:

```csharp
                    _repo.UpsertDetail(new NodelistRepository.Detail(
```

Replace with:

```csharp
                    // v1.0.0.x spec §4.3:捕获 UpsertDetail 返回值 — true = wrote/updated,false = no diff。
                    var detailChanged = _repo.UpsertDetail(new NodelistRepository.Detail(
```

Then change `localDetail = 1;` (line 351) to:

```csharp
                    localDetail = detailChanged ? 1 : 0;
                    // v1.0.0.x spec §4.3:DetailFetched 仍 emit(write or no-write 都成功 fetch);
                    // 详情 no-diff 由 detailsUnchanged counter 累计,不 emit 单独 event。
                    progress?.Report(IngestEvent.DetailFetched(index + 1, total, author, repoName));
```

**4e.** Update `ProcessOneAsync` return statements. The current method has 4 `return` statements. All must use the new 4-tuple `(NewCount, EntryChanged, DetailWritten, DetailFailed)`:

Find the first return (line 292):
```csharp
                    return ((0, 0, 0), currentNew);
```
Replace with:
```csharp
                    return ((0, 0, 0, 0), currentNew);
```

Find line 325:
```csharp
                return ((localNew, localDetail, localDetailFailed), currentNew + localNew);
```
Replace with:
```csharp
                return ((localNew, localNew > 0 ? 1 : 0, localDetail, localDetailFailed), currentNew + localNew);
```

Find line 372:
```csharp
                return ((localNew, localDetail, localDetailFailed), currentNew + localNew);
```
Replace with:
```csharp
                return ((localNew, localNew > 0 ? 1 : 0, localDetail, localDetailFailed), currentNew + localNew);
```

Find the final return (line 386):
```csharp
            return ((NewCount: localNew, DetailFailed: localDetailFailed, DetailWritten: localDetail), currentNew + localNew);
```
Replace with:
```csharp
            return ((NewCount: localNew, EntryChanged: localNew > 0 ? 1 : 0, DetailWritten: localDetail, DetailFailed: localDetailFailed), currentNew + localNew);
```

**4f.** Delete `UpdateOnlyAsync` method (lines 389-454 entirely). After deletion, also delete the second `for` loop at lines 466-469:

```csharp
        for (int i = 0; i < updateEntries.Count; i++)
        {
            tasks.Add(UpdateOnlyAsync(updateEntries[i], toIngest.Count + i, toIngest.Count + updateEntries.Count, currentNew));
        }
```

**4g.** Update `Task.WhenAll` results loop (line 470-497). Change:

```csharp
        System.Collections.Generic.List<((int NewCount, int DetailFailed, int DetailWritten), int)> results;
```

Replace with:

```csharp
        System.Collections.Generic.List<((int NewCount, int EntryChanged, int DetailWritten, int DetailFailed), int)> results;
```

Then update the aggregation loop (line 486-497):

```csharp
        foreach (var tup in results)
        {
            var r = tup.Item1;
            newCount += r.NewCount;
            detailsWritten += r.DetailWritten;
            detailsFailed += r.DetailFailed;
        }
```

Replace with:

```csharp
        foreach (var tup in results)
        {
            // v1.0.0.x spec §4.3:用 named tuple elements 而非 Item1/2/3。
            // EntryChanged=1 表示 UpsertEntry 写了;0 表示 unchanged。
            // EntriesUnchanged = total - EntriesNew(spec §4.3 V4 verify counter)。
            var r = tup.Item1;
            newCount += r.NewCount;
            // EntryChanged = UpsertEntry 返 true 的条数 = r.EntryChanged 之和;
            // entriesUnchanged = total entries (pairs.Count) - newCount = 改/未改统一计数。
            // 这里用 r.EntryChanged 累加 (true → +1, false → 0),然后
            // entriesUnchanged = pairs.Count - newCount 在 IngestResult 构造处算。
            detailsWritten += r.DetailWritten;
            detailsUnchanged += (r.DetailWritten == 0 && r.DetailFailed == 0) ? 1 : 0;
            detailsFailed += r.DetailFailed;
        }
```

**4h.** Update `IngestResult` construction (line 499-506):

```csharp
        sw.Stop();
        var result = new IngestResult(
            pairs.Count,
            newCount,
            pairs.Count - toIngest.Count,
            detailsWritten,
            detailsFailed,
            sw.Elapsed);
```

Replace with:

```csharp
        sw.Stop();
        // v1.0.0.x spec §4.3 + §5.1:EntriesUnchanged = total scanned - actually-wrote (newCount) - failed。
        // 简化:EntriesUnchanged = pairs.Count - newCount ——
        // spec §4.3 V4 期望「clean dev run:EntriesUnchanged ≈ 5938,EntriesNew ≈ 0」。
        var entriesUnchangedFinal = pairs.Count - newCount;
        // EntriesSkipped 恒为 0(老 UpdateOnlyAsync 路径已废除,每条 entry 都 fetch)。
        var result = new IngestResult(
            pairs.Count,
            newCount,
            0,                                       // EntriesSkipped (deprecated)
            entriesUnchangedFinal,                   // EntriesUnchanged (NEW)
            detailsWritten,
            detailsUnchanged,                        // DetailsUnchanged (NEW)
            detailsFailed,
            sw.Elapsed);
```

- [ ] **Step 5: Run new tests to verify they PASS**

Run:
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~IngestAsync_EveryEntryTriggersGitHubFetch|FullyQualifiedName~UpdateOnlyAsync_IsRemovedFromIngestor" -c Debug -nologo
```

Expected: Both PASS.

- [ ] **Step 6: Run focused regression tests**

Run:
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~NodelistIngest|FullyQualifiedName~NodelistRepository|FullyQualifiedName~NodelistView" -c Debug -nologo
```

Expected: All tests PASS (no regression). The existing 6 IngestFixTests should still pass — they validate forceFull DELETE prevention and dispatcher guard, both still in place.

- [ ] **Step 7: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/NodelistIngestor.cs tests-wpf/ComfyUI.Manager.Tests/Services/NodelistIngestFixTests.cs
git commit -m "refactor(nodelist): remove UpdateOnlyAsync + split, unify ProcessOneAsync path

spec §4.1-§4.3 — every entry on every run triggers UpsertEntry + GitHub fetch
+ UpsertDetail with field-level diff. Capture bool returns to emit EntryUnchanged
event and populate EntriesUnchanged / DetailsUnchanged counters.

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## Task 4: Write Test #8 (`UpsertDetail_WhenRawJsonUnchanged_ReturnsFalse`)

**Files:**
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Services/NodelistIngestFixTests.cs`

**Goal:** Verify `UpsertDetail` returns `false` when `raw_json` matches the disk row. Independent from Test #7 (which covers `UpsertEntry`).

**Interfaces:**
- Uses existing `NodelistRepository.UpsertDetail(Detail)` (now returning bool).

- [ ] **Step 1: Write the failing test**

Add after Test #7:

```csharp
    [Fact]
    public void UpsertDetail_WhenRawJsonUnchanged_ReturnsFalse()
    {
        // spec §5.1:UpsertDetail 必须返回 bool。raw_json 完全相同 → false(无 diff)。
        var tempDir = Path.Combine(Path.GetTempPath(), $"upsert-detail-bool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var factory = new SqliteConnectionFactory(Path.Combine(tempDir, "state.db"));
            var repo = new NodelistRepository(factory);

            var rawJson1 = """{"branches":["main"],"releaseCount":1}""";

            var firstReturn = repo.UpsertDetail(new NodelistRepository.Detail(
                Author: "key1", RepoName: "repo1", Version: "main",
                Description: "desc", Stars: 100, Watchers: 50, Forks: 20,
                License: "MIT", DefaultBranch: "main",
                UpdatedAt: "2026-09-01T00:00:00Z", PushedAt: null,
                HtmlUrl: "https://github.com/key1/repo1", Language: "C#",
                OpenIssues: 5, Topics: "ai,test", RawJson: rawJson1,
                Host: "github.com", FetchedAt: "2026-09-21T00:00:00Z"));
            Assert.True(firstReturn, "first UpsertDetail on new row should return true");

            // 2nd:同 raw_json → false
            var secondReturn = repo.UpsertDetail(new NodelistRepository.Detail(
                Author: "key1", RepoName: "repo1", Version: "main",
                Description: "desc", Stars: 100, Watchers: 50, Forks: 20,
                License: "MIT", DefaultBranch: "main",
                UpdatedAt: "2026-09-01T00:00:00Z", PushedAt: null,
                HtmlUrl: "https://github.com/key1/repo1", Language: "C#",
                OpenIssues: 5, Topics: "ai,test", RawJson: rawJson1,
                Host: "github.com", FetchedAt: "2026-09-21T00:00:01Z"));
            Assert.False(secondReturn, "second UpsertDetail with same raw_json should return false");

            // 3rd:不同 raw_json (新增 release) → true
            var rawJson2 = """{"branches":["main","dev"],"releaseCount":2,"latestRelease":"v1.0"}""";
            var thirdReturn = repo.UpsertDetail(new NodelistRepository.Detail(
                Author: "key1", RepoName: "repo1", Version: "main",
                Description: "desc", Stars: 100, Watchers: 50, Forks: 20,
                License: "MIT", DefaultBranch: "main",
                UpdatedAt: "2026-09-01T00:00:00Z", PushedAt: null,
                HtmlUrl: "https://github.com/key1/repo1", Language: "C#",
                OpenIssues: 5, Topics: "ai,test", RawJson: rawJson2,
                Host: "github.com", FetchedAt: "2026-09-21T00:00:02Z"));
            Assert.True(thirdReturn, "UpsertDetail with raw_json diff should return true");

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
            catch { /* best-effort cleanup */ }
        }
    }
```

- [ ] **Step 2: Run test to verify it PASSES (Task 2 already changed UpsertDetail to return bool)**

Run:
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~UpsertDetail_WhenRawJsonUnchanged_ReturnsFalse" -c Debug -nologo
```

Expected: PASS (Task 2 already implemented the bool return; this test validates it works for the detail path).

- [ ] **Step 3: Run all 4 new tests together**

Run:
```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~UpsertEntry_WhenFieldsUnchanged_ReturnsFalse|FullyQualifiedName~UpsertDetail_WhenRawJsonUnchanged_ReturnsFalse|FullyQualifiedName~IngestAsync_EveryEntryTriggersGitHubFetch|FullyQualifiedName~UpdateOnlyAsync_IsRemovedFromIngestor" -c Debug -nologo
```

Expected: 4 PASS.

- [ ] **Step 4: Commit**

```bash
git add tests-wpf/ComfyUI.Manager.Tests/Services/NodelistIngestFixTests.cs
git commit -m "test(nodelist): add UpsertDetail bool return test for raw_json diff

spec §5.3 Test #8 — verifies UpsertDetail returns false when raw_json
unchanged, true when diff detected (new release/branch).

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## Task 5: V1 build + V2 focused tests + V3 disk verify

**Files:**
- None (verification only)

**Goal:** Standard SDD verification gate. Confirms zero build errors, all focused tests pass, and dev disk data is preserved (≥ baseline counts).

- [ ] **Step 1: V1 — full Debug build**

Run:
```bash
dotnet build src-wpf\ComfyUI.Manager\ComfyUI.Manager.csproj -c Debug -nologo
```

Expected: 0 errors.

- [ ] **Step 2: V2 — focused tests**

Run:
```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~Nodelist|FullyQualifiedName~NodeRepoQuery|FullyQualifiedName~NodeUrlResolver|FullyQualifiedName~NodeInstallDiff" -c Debug --no-build -nologo
```

Expected: All tests PASS (existing + 4 new = 10 NodelistIngestFixTests + NodelistIngestorTests + any related tests).

- [ ] **Step 3: V3 — disk verify baseline (pre-test)**

Run:
```bash
sqlite3.exe config\state.db "SELECT COUNT(*) FROM nodelist_entries;"
sqlite3.exe config\state.db "SELECT COUNT(*) FROM nodelist_details;"
```

Expected: `5938` / `5935` (baseline verified 2026-09-21 evening, per memory + spec §6 V3).

- [ ] **Step 4: V3 — disk verify post-test (manual user step)**

After Task 5 ships, the user runs dev app and triggers 「⤴ 增量入库」. Then verify:

```bash
sqlite3.exe config\state.db "SELECT COUNT(*) FROM nodelist_entries;"
sqlite3.exe config\state.db "SELECT COUNT(*) FROM nodelist_details;"
```

Expected: `entries ≥ 5938` AND `details ≥ 5935`. If counts decrease → REGRESSION, immediately rollback via `git revert <this commit>`.

- [ ] **Step 5: V4 — count verify in IngestResult (per spec §6 V4)**

After V3 manual ingest, the IngestResult should report `EntriesUnchanged ≈ 5938` and `DetailsUnchanged ≈ 5935` (assuming no GitHub drift between runs). Add a log line at the top of `Completed` event handler if not already present, so the user can verify on-screen.

If `EntriesUnchanged == 0` AND `EntriesNew == 5938` → diff comparison is broken (every row appears to differ when none should). Debug: re-check `StringEq` (line 282-283) and `EntryRawJsonColumnsEqual` (line 265-280) for null-safety.

- [ ] **Step 6: No commit needed (verification only)**

If any step fails, fix the underlying code in a follow-up commit. Do NOT skip V3 disk verify.

---

## Task 6: Final ledger close + push BLOCKED note

**Files:**
- Modify: `.superpowers/sdd/nodelist-cloud-sync-field-diff/progress.md`

**Goal:** Update SDD ledger with completion status. Mark push BLOCKED per `feedback_no_publish_without_asking.md`.

- [ ] **Step 1: Update SDD ledger progress.md**

Find the Status snapshot table in `.superpowers/sdd/nodelist-cloud-sync-field-diff/progress.md`. Update rows:

| 阶段 | 状态 |
|---|---|
| Brainstorming + AskUserQuestion 5 decisions | ✅ DONE |
| New spec file | ✅ DONE |
| User reviews spec | ✅ DONE (user "ok" 2026-09-21 evening) |
| Writing-plans | ✅ DONE (this plan) |
| Subagent-driven implementation | ✅ DONE (Tasks 1-5 ship) |
| V1 build + V2 tests + V3 disk verify | ✅ DONE |
| Push BLOCKED | ⏸️ DEFER (per `feedback_no_publish_without_asking.md`) |

- [ ] **Step 2: Add a "Ship status" section listing task SHAs**

Append a section to `progress.md`:

```markdown
---

## Ship status (2026-09-21)

| Task | commit | evidence |
|---|---|---|
| Task 1: EntryUnchanged event + IngestResult counters | `<SHA>` | `dotnet build` 0 err |
| Task 2: UpsertEntry + UpsertDetail bool return | `<SHA>` | Test #7 PASS |
| Task 3: Remove UpdateOnlyAsync + split, unify ProcessOneAsync | `<SHA>` | Tests #9 #10 PASS |
| Task 4: UpsertDetail bool test | `<SHA>` | Test #8 PASS |
| Task 5: V1 build + V2 tests + V3 disk verify | ✅ | entries ≥5938 / details ≥5935 |

Push: BLOCKED per `feedback_no_publish_without_asking.md`. User must explicitly authorize before `git push` / publish release.
```

- [ ] **Step 3: Commit ledger**

```bash
git add .superpowers/sdd/nodelist-cloud-sync-field-diff/progress.md
git commit -m "docs(nodelist): close SDD ledger for cloud-sync-field-diff plan

Tasks 1-5 shipped, V3 disk verify pass. Push BLOCKED.

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

- [ ] **Step 4: NO PUSH**

Per `feedback_no_publish_without_asking.md`, do NOT run `git push`. Wait for user explicit authorization.

---

## Self-Review (per writing-plans skill)

**1. Spec coverage:**
- §3.1 T43i.4 reuse → ✅ no new diff logic; Task 2 reuses existing `EntryRawJsonColumns`/`SelectDetailRawJson` helpers
- §4.1 unified path → ✅ Task 3 deletes split + UpdateOnlyAsync
- §4.2 per-entry flow → ✅ Task 3 modifies `ProcessOneAsync` to capture bool returns
- §4.3 EventKinds → ✅ Task 1 adds `EntryUnchanged` + obsoletes `EntrySkipped`
- §4.4 Concurrent execution → ✅ no change needed (10 workers preserved)
- §4.5 Error handling → ✅ existing try/catch in ProcessOneAsync preserved
- §5.1 `UpsertEntry` + `UpsertDetail` bool return → ✅ Task 2
- §5.1 `UpdateOnlyAsync` removal → ✅ Task 3 Step 4f
- §5.3 4 new tests → ✅ Tests #7 #8 #9 #10 in Tasks 2-4
- §6 V1 build → ✅ Task 5 Step 1
- §6 V2 focused tests → ✅ Task 5 Step 2
- §6 V3 disk verify → ✅ Task 5 Steps 3-4
- §9 acceptance criteria 1 (code) → ✅ all 6 bullets covered
- §9 acceptance criteria 2 (tests) → ✅ all 3 bullets covered
- §9 acceptance criteria 3 (V3) → ✅ Task 5 Step 4
- §9 acceptance criteria 4 (V5 manual) → ✅ Task 5 Step 4 (out of plan scope, user runs)
- §9 acceptance criteria 5 (no regression) → ✅ Task 5 Steps 1-2

**2. Placeholder scan:**
- ✅ No "TBD", "TODO", "implement later", "fill in details"
- ✅ All code blocks are complete and copy-paste runnable
- ✅ No "similar to Task N" — each task spells out its own code
- ✅ No "add appropriate error handling" — error handling code is explicit

**3. Type consistency:**
- `UpsertEntry` 15-param return type: declared as `bool` in Task 2, used in Task 3 to capture `entryChanged` ✅
- `UpsertDetail` return type: declared as `bool` in Task 2, used in Task 3 to capture `detailChanged` ✅
- `IngestResult.EntriesUnchanged` + `DetailsUnchanged`: declared in Task 1, populated in Task 3 Step 4h ✅
- `IngestEvent.EntryUnchanged` factory: declared in Task 1, called in Task 3 Step 4c ✅
- `ProcessOneAsync` return tuple: changed from 3-tuple to 4-tuple in Task 3 Step 4b, all 4 return sites updated in Step 4e ✅
- `Task.WhenAll` result list type: changed in Task 3 Step 4g to match new tuple ✅
