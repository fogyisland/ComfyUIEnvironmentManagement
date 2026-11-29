# Nodelist Cloud Sync Field-Level Diff Design (2026-09-21)

> **Supersedes prior spec assumptions** in `vivid-dreaming-stearns.md` Task 2 (shipped as commit `6e607a33c`).
> That plan removed the `forceFull` DELETE branch but kept `UpdateOnlyAsync` semantics — old keys skip GitHub fetch and only refresh raw JSON columns. User 2026-09-21 evening issued two semantic corrections that REOPEN this area and demand a full rework:
> 1. 「增量入库其实要去抓云端API 做对比的,不能直接就看在不在」 — incremental ingest must fetch cloud (GitHub) for every entry, not just check existence
> 2. 「当任何字段发生变化都要入库」 — ANY field change triggers DB ingest
>
> This spec defines cloud-side + field-level diff semantics for the nodelist ingest pipeline, replacing the prior 「skip GitHub for old keys」optimization with 「every entry on every run does a full GitHub fetch + per-field diff + upsert-if-changed」.

---

## 1. Problem Statement

### 1.1 Current Behavior (vivid-dreaming-stearns, shipped `6e607a33c`)

`NodelistIngestor.IngestAsync` splits entries into two buckets at line 220-222:

```csharp
var existing = forceFull ? new HashSet<(string, string)>() : _repo.GetExistingKeys();
var newEntries = pairs.Where(p => !existing.Contains(p)).ToList();
var updateEntries = forceFull ? new List<(string, string)>() : pairs.Where(p => existing.Contains(p)).ToList();
```

- **New entries** → `ProcessOneAsync` → UpsertEntry + GitHub `FetchRepoMetadataAsync` + UpsertDetail (full pipeline).
- **Update entries** → `UpdateOnlyAsync` → only `progress?.Report(IngestEvent.EntrySkipped(...))` + `_repo.UpsertEntry(author, repoName, source, ...15 fields...)` + return. **No GitHub fetch. No `UpsertDetail`.**

### 1.2 User's Two Semantic Corrections (2026-09-21 evening)

**Correction A**: 「增量入库其实要去抓云端API 做对比的,不能直接就看在不在」

> Incremental ingest must fetch cloud API for comparison, not just 「see if it's in DB」.

Implication: `UpdateOnlyAsync` cannot skip GitHub fetch just because the (author, repoName) key is already on disk. Every entry on every ingest run must do a GitHub fetch and compare cloud fields vs disk fields.

**Correction B**: 「当任何字段发生变化都要入库」

> When ANY field changes, ingest into DB.

Implication: Field-level diff against DB before upsert. Do not write a row when no field changed. When ANY of 18 entry columns (JSON-sourced) OR ANY of 19 detail columns (GitHub-sourced) differs, upsert.

### 1.3 Consequences

| Aspect | Before (vivid-dreaming-stearns) | After (this spec) |
|---|---|---|
| Old key GitHub fetch | SKIPPED (EntrySkipped event) | ALWAYS (mirrors new key path) |
| Old key DB write | Always UpsertEntry with 15 fields | Only when 18 entry cols OR 19 detail cols differ from disk |
| Old key details upsert | NEVER | Always fetch GitHub + UpsertDetail (field diff) |
| Runtime cost (5938 entries) | ~few seconds (skip fetch) | ~3.3 minutes (5938 × 33ms rate-limit) |
| Buttons affected | 「⤴ 增量入库」 silently changes | Both 「⬇ 重新下载」 AND 「⤴ 增量入库」 trigger full GitHub fetch |
| Visual feedback | EntrySkipped log lines | EntryUpserted (new) / EntryUnchanged (existing, no diff) |
| forceFull param | Already deprecated by `6e607a33c` | Stays deprecated; runtime always full-diff |

**Both buttons cost the same** (~3.3 min). The user accepts this cost in exchange for correctness — disk-vs-cloud gap is now zero after each ingest.

---

## 2. Architectural Decisions (5 decisions, AskUserQuestion verbatim 2026-09-21 evening)

### Q1: 增量入库 diff 策略 → 云端 diff,变了才 upsert

- **DO** fetch GitHub for every entry on every run.
- Compare fetched GitHub fields against disk.
- **Only** upsert when ANY field differs.
- Skip the DB write when all fields match.

### Q2: 哪个按钮 fetch GitHub → 两按钮都 fetch

- 「⬇ 重新下载」 = download JSON + full GitHub fetch + diff + upsert-if-changed.
- 「⤴ 增量入库」 = NO download JSON, full GitHub fetch against existing disk baseline + diff + upsert-if-changed.
- Both cost ~3.3 min for 5938 entries. No asymmetry.

### Q3: 字段变化粒度 → 任何字段变化都入库

- ANY field change (even 1 col out of 18 entry cols + 19 detail cols) triggers an upsert.
- No 「important fields only」 optimization.
- All fields strict diff.

### Q4: spec / plan 路径 → 开新 spec / 新 plan

- Reuse `vivid-dreaming-stearns.md` only as historical record.
- New spec at `docs/superpowers/specs/2026-09-21-nodelist-cloud-sync-field-diff-design.md` (this file).
- New plan at `docs/superpowers/plans/2026-09-21-nodelist-cloud-sync-field-diff.md`.
- New SDD workspace at `.superpowers/sdd/nodelist-cloud-sync-field-diff/`.

### Q5: entry+details 表覆盖范围 → entry+details 双表全量

- **entry table** (`nodelist_entries`): 18 JSON-sourced columns diffed. Includes reference, reference2, description, filesJson, installType, pipJson, preemptionsJson, nodenamePattern, category, tagsJson, jsPath, gitUrl, id, author, source + 3 auxiliary (firstSeenAt, lastIngestedAt, repoName). T43i.4 字段 diff wraps the 13 raw JSON cols + 2 key cols + 3 auxiliary = 18.
- **details table** (`nodelist_details`): 19 GitHub-sourced columns diffed. Includes version, description, stars, watchers, forks, license, defaultBranch, updatedAt, pushedAt, htmlUrl, language, openIssues, topics, rawJson, host, fetchedAt + 3 keys (author, repoName, version). T43i.4 details diff is on `raw_json` column which embeds all GitHub subfields (branches, recentReleases, releaseCount, latestRelease) as JSON content — equivalent to per-field diff at the SQL layer.
- Both tables walk field-level diff on every entry on every run.

---

## 3. Field-Level Diff Implementation (leveraging T43i.4 design)

### 3.1 Existing T43i.4 Infrastructure (already shipped, do NOT re-invent)

`NodelistRepository.cs` already contains field-level diff logic from T43i.4 (commit history):

**`UpsertEntry` (15-param overload)** — wraps:
- `EntryRawJsonColumns` private record (13 raw JSON cols: id, reference, reference2, description, filesJson, installType, pipJson, preemptionsJson, nodenamePattern, category, tagsJson, jsPath, gitUrl).
- `SelectEntryRawJsonColumns(author, repoName)` → `EntryRawJsonColumns?` (private SELECT).
- `EntryRawJsonColumnsEqual(EntryRawJsonColumns? disk, EntryRawJsonColumns fresh)` → bool (null-safe equality).
- Logic: SELECT existing row → compare 13 cols via `EntryRawJsonColumnsEqual` → UPDATE only when unequal.

**`UpsertDetail(detail)`** — wraps:
- `SelectDetailRawJson(author, repoName, version)` → string? (private SELECT, line 365).
- Logic: SELECT existing `raw_json` for (author, repo_name, version) → compare to new detail.RawJson → UPDATE only when unequal.

### 3.2 Critical Insight

> The T43i.4 `UpsertEntry` + `UpsertDetail` are already 「field-level diff that only writes on change」. The only thing missing is **calling them after a GitHub fetch in `UpdateOnlyAsync`**.

This spec does NOT invent new diff logic. It REUSES existing `UpsertEntry` + `UpsertDetail` and adds the missing GitHub fetch + UpsertDetail call inside the existing-key code path.

### 3.3 Why `UpsertDetail` Diff on `raw_json` Is Field-Level

`nodelist_details.raw_json` is the **complete GitHub API response** stored as JSON string. It contains all the GitHub-derived fields embedded:
- `branches` (array)
- `recentReleases` (array)
- `releaseCount` (int)
- `latestRelease` (object)
- All 19 GitHub-sourced columns exist inside this JSON.

When ANY of those sub-fields changes (new release, new branch, star count ticks up), `raw_json` content differs → string equality fails → `UPDATE` triggers. **Effectively per-field diff at the SQL layer without per-field SELECT overhead.**

If raw_json were instead split into per-field columns, we would need 19 SELECT + 19 comparison calls. The T43i.4 raw_json approach is one SELECT + one comparison.

---

## 4. Behavioral Spec

### 4.1 New `IngestAsync` Flow

```
IngestAsync(jsonFilePath, forceFull):
  parsedEntries = ParseJson(jsonFilePath)  // 5938 entries (or whatever JSON has)

  for each parsed entry (author, repoName, parsed):
    SpawnProcessOneAsync(author, repoName, parsed)  // GitHub fetch + field diff + upsert-if-changed

  await all spawned tasks
  Report Completed with stats
```

**There is no longer a split into `newEntries` and `updateEntries`.** Every entry goes through the same code path. `forceFull` parameter is preserved for backward compatibility but the runtime behavior is now identical for both values — full GitHub fetch + diff + upsert-if-changed.

### 4.2 New `ProcessOneAsync` Per-Entry Flow (replaces both old `ProcessOneAsync` AND `UpdateOnlyAsync`)

```
ProcessOneAsync(index, total, author, repoName, parsed):
  Report EntryStarted(index, total, author, repoName)

  // Step 1: Field-level entry diff (T43i.4 UpsertEntry handles this)
  rateLimit.WaitAsync()
  try:
    UpsertEntry(author, repoName, parsed.Source, parsed.Id, parsed.Reference, ...18 fields...)
    // ↑ UpsertEntry internally SELECTs existing row, compares 13 raw JSON cols, UPDATEs only on diff
  finally:
    rateLimit.Release()

  // Step 2: GitHub fetch (NEW for old-key path; was already present for new-key path)
  rateLimit.WaitAsync()
  try:
    meta = FetchRepoMetadataAsync(author, repoName, parsed.GitUrl)  // GET /repos/{owner}/{repo}
  finally:
    rateLimit.Release()

  // Step 3: Field-level details diff (T43i.4 UpsertDetail handles this)
  if meta succeeded:
    rateLimit.WaitAsync()
    try:
      detail = new Detail(author, repoName, meta.Version, ...19 fields from meta...)
      UpsertDetail(detail)
      // ↑ UpsertDetail internally SELECTs existing raw_json, compares, UPDATEs only on diff
      Report DetailFetched(index, total, author, repoName)
    finally:
      rateLimit.Release()
  else:
    Report DetailFailed(index, total, author, repoName, meta.Error)

  Report EntryCompleted(index, total, author, repoName, entryChanged: bool, detailChanged: bool)
```

### 4.3 Event Kinds (modify existing `IngestEventKind` enum)

Current enum: `Started, EntryUpserted, EntrySkipped, EntryFailed, DetailFetched, DetailFailed, Completed`.

**Add**: `EntryUnchanged` — emitted when `UpsertEntry` decided the row matches disk (no UPDATE performed). Log line: `[unchanged] {author}/{repoName}`.

**Keep**: `EntryUpserted` — emitted when `UpsertEntry` actually wrote an UPDATE.

**Remove** `EntrySkipped` from `UpdateOnlyAsync`'s emit site — that path no longer exists. Keep the enum value as deprecated for binary compat (no callers in production code).

### 4.4 Concurrent Execution

- 10 concurrent per-entry tasks (matches current `IngestAsync` line 463-465 `Task.WhenAll`).
- GitHub API rate limit: `SemaphoreSlim(1, 1)` + `TimeSpan.FromMilliseconds(33)` (1s/30req = 33ms/req). 5938 × 33ms ≈ 3.3 min.
- SQLite writes are serialized through the existing `_repo` instance — no extra concurrency control needed (T43i.4 verified safe).

### 4.5 Error Handling

- Per-entry exception: catch, log, emit `EntryFailed` (no `EntryFailed` for partial success; new event = `EntryCompleted` with both flags = false in catch block).
- Continue with remaining entries; do not abort the whole ingest.
- Top-level `Task.WhenAll` catches aggregate exceptions and writes to `nodelist_debug.log` per WPF Release stack best practice.

---

## 5. Files Touched

### 5.1 Modify

**`D:\ToolDevelop\ComfyUI\src-wpf\ComfyUI.Manager\Services\NodelistIngestor.cs`** — primary change:

| Location | Change |
|---|---|
| Line 220-222 split logic | DELETE — no longer needed; remove `existing`, `newEntries`, `updateEntries` |
| `UpdateOnlyAsync` method (lines 389-454) | DELETE — replaced by unified `ProcessOneAsync` path |
| `ProcessOneAsync` (lines 249-387) | MODIFY — remove the `existing` lookup (no longer split); add `EntryUnchanged` event emission when `UpsertEntry` reports no diff |
| `IngestEventKind` enum (line ~70) | ADD `EntryUnchanged`; mark `EntrySkipped` as `[Obsolete]` |
| `IngestEvent` record (line ~80) | ADD factory `EntryUnchanged(index, total, author, repoName)` |
| `IngestResult` record | ADD `EntriesUnchanged` counter alongside `EntriesNew` |

**`D:\ToolDevelop\ComfyUI\src-wpf\ComfyUI.Manager\Services\NodelistRepository.cs`** — minor (only if needed):

- May need to add `WasUpdated` return signal on `UpsertEntry` + `UpsertDetail` (currently `void`). Two options:
  - Option A (preferred): Change return type to `bool` (true = wrote UPDATE, false = no diff). Requires touching all callers (1 in `Ingestor`).
  - Option B: Compare rowid/version before and after (more invasive).
- Pick **Option A** during implementation — minimal change, explicit signal, no side-channel.

### 5.2 Do NOT Modify

- `NodelistViewModel.cs` — already correctly invokes `IngestAsync` via `RunIngestAsync` + `RunIngestBackgroundAsync`; both pass `forceFull: false` since `46db33c1b`. No caller changes needed.
- `NodelistBackgroundJob.cs` — same, already calls `IngestAsync(... forceFull: false)`.
- `UpsertEntry` (3-param overload) and `UpsertDetail` SQL — already correct from T43i.4; no schema changes.
- `nodelist_entries` / `nodelist_details` schemas — unchanged.

### 5.3 Test Files

**Modify** `D:\ToolDevelop\ComfyUI\tests-wpf\ComfyUI.Manager.Tests\Services\NodelistIngestFixTests.cs` — extend from 6 to ~10 tests:

- Keep existing 6 tests (Ruling #2 + #3 patterns still apply).
- ADD Test #7: `UpsertEntry_WhenFieldsUnchanged_ReturnsFalse` (SQLite integration test against in-memory test DB; verify row not modified).
- ADD Test #8: `UpsertDetail_WhenRawJsonUnchanged_ReturnsFalse` (SQLite integration test).
- ADD Test #9: `IngestAsync_EveryEntryTriggersGitHubFetch` (verify by counting `FetchRepoMetadataAsync` invocations against a mock — 5938 calls regardless of which keys are 「new」 vs 「existing」).
- ADD Test #10: `UpdateOnlyAsync_IsRemoved` (static grep — `UpdateOnlyAsync` no longer in `NodelistIngestor.cs`).

---

## 6. Verification

### V1: Build

```
dotnet build src-wpf\ComfyUI.Manager\ComfyUI.Manager.csproj -c Debug
```

Expected: 0 errors.

### V2: Focused tests

```
dotnet test tests-wpf\ComfyUI.Manager.Tests\ --filter "FullyQualifiedName~NodelistIngestFixTests|FullyQualifiedName~NodelistIngest|FullyQualifiedName~NodelistRepository|FullyQualifiedName~NodelistView"
```

Expected: 10 + existing focused tests all PASS. No regression in `NodeRepoQueryService` tests.

### V3: Disk verify (Bug B guard, also applies here)

Pre-change baseline: `entries=5938 / details=5935` (verified 2026-09-21 evening).

After running the modified ingest on dev:

```
sqlite3.exe config\state.db "SELECT COUNT(*) FROM nodelist_entries;"
sqlite3.exe config\state.db "SELECT COUNT(*) FROM nodelist_details;"
```

Expected: `entries ≥ 5938` AND `details ≥ 5935`. Could exceed baselines if GitHub has new entries. **Any decrease = regression, immediate rollback**.

### V4: Per-entry verify (NEW for this spec)

Add a debug-only counter on `IngestEvent.Completed.Result`:

- `EntriesScanned` (existing) = JSON file's parsed entry count.
- `EntriesNew` (existing) — repurposed: count of `EntryUpserted` events where `UpsertEntry` returned `true` (wrote UPDATE).
- `EntriesUnchanged` (NEW) = count of `EntryUnchanged` events.
- `DetailsWritten` (existing) — count of `DetailFetched` where `UpsertDetail` returned `true`.
- `DetailsUnchanged` (NEW) — count of `DetailFetched` where `UpsertDetail` returned `false`.

Expected on a clean dev run (no GitHub drift): `EntriesUnchanged ≈ 5938` (essentially everything matches), `DetailsUnchanged ≈ 5935`.

If `EntriesUnchanged == 0` AND `EntriesNew == 5938` → something is wrong with the diff comparison (every row appears to differ when none should). Debug.

### V5: dev app 肉眼验证 (user runs)

Launch dev app (`release/_launch_dev.ps1`), click 「⬇ 重新下载」:

1. Click 「⬇ 重新下载」 → ingestion starts; UI still responsive (mirroring V4 regression fix `46db33c1b`).
2. Watch log panel: `[新]` for entries that changed, `[unchanged]` for the rest.
3. Watch `StatusText`: throttled every 100 entries.
4. Total runtime ≈ 3.3 minutes for 5938 entries (at 33ms rate-limit × 5938 ≈ 195 sec).
5. On completion: status text shows `完成 — 扫 5938,新增 X,跳过 Y` where X is small (a few GitHub-updated entries per typical day) and Y ≈ 5938.
6. Click 「⤴ 增量入库」 again (re-run, no JSON download): expect ≈ 5938 unchanged, no new entries, ~3.3 min runtime (matches first run cost).

---

## 7. Out of Scope

The following are explicitly NOT part of this spec:

- **Rate-limit optimization** to 60 req/s (would cut runtime to ~1.6 min but needs user OK on higher rate-limit risk).
- **Hash-based fast skip** (e.g. compare ETags from GitHub `If-None-Match` to avoid re-parsing) — explicit user choice Q2 「两按钮都 fetch」 means full fetch every time.
- **Importance-based diff** (e.g. ignore whitespace differences in description) — explicit user choice Q3 「任何字段变化都入库」 means strict equality.
- **Partial re-fetch** (e.g. only refetch stars, not topics) — would require per-field GitHub calls; not supported by GitHub API anyway.
- **Lazy / async / on-demand** ingest (e.g. fetch details only when user opens detail panel).
- **Appending the prior `UpdateOnlyAsync` optimization** as an opt-in fast path (would re-introduce the Q1/Q3 violation).

---

## 8. Risks & Mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| 5938 × GitHub fetch takes 3.3 min — long blocking ingest | User-perceived 「卡」 | V4 regression fix `46db33c1b` already wraps ingest in `Task.Run`; UI stays responsive. Log + StatusText throttled. |
| SQLite lock contention from concurrent upserts | Errors, slow writes | T43i.4 already manages this; `_repo` is the single SQLite writer; 10 concurrent fetches serialize through `UpsertEntry`/`UpsertDetail` calls (which take < 1ms each). |
| GitHub rate limit hit (30 req/s anonymous, 5000/hr authenticated) | Ingest aborts mid-run | Current setup uses authenticated token from `settings.inf` (5000/hr); 5938 × 1 req = 18% of hourly budget. Multiple runs/day OK. If budget exhausted, fall back to anonymous 60 req/hr — out of scope for this spec. |
| Network flake / GitHub 5xx | Some details fail, retry needed | Per-entry try/catch logs `DetailFailed`; `IngestResult.DetailsFailed` counter surfaces for user. Subsequent re-run fixes it (idempotent via diff). |
| `UpsertEntry` 15-param overload + `UpsertDetail` return type change (void → bool) breaks other callers | Compile errors | Audit callers: `grep -rn "UpsertEntry\|UpsertDetail" src-wpf/`. Only caller is `NodelistIngestor`. Update in lockstep. |
| Test fixtures (JSON + SQLite) for `NodelistIngestFixTests` grow large | Slow tests | Use minimal fixtures: 3-entry JSON, in-memory SQLite. Real 5938-entry JSON stays in dev manual verify (V3-V5). |
| User changes mind on a decision (e.g. wants faster rate-limit) | Spec rework | Decisions are AskUserQuestion-captured; reopening is fine but requires new brainstorming session. |

---

## 9. Acceptance Criteria

This spec is DONE when all of the following hold:

1. **Code**:
   - `NodelistIngestor.cs` no longer contains `UpdateOnlyAsync` method.
   - `IngestAsync` no longer splits into `existing` / `newEntries` / `updateEntries`.
   - Every entry on every run triggers exactly one `FetchRepoMetadataAsync` call.
   - `UpsertEntry` + `UpsertDetail` return `bool` (wrote UPDATE / no change).
   - `IngestEventKind.EntryUnchanged` event emitted when `UpsertEntry` returns false.
   - `IngestResult.EntriesUnchanged` + `DetailsUnchanged` counters populated.

2. **Tests**:
   - 10 focused tests pass (6 existing + 4 new).
   - `UpdateOnlyAsync` static grep test confirms removal.
   - Per-entry GitHub fetch count test passes.

3. **Disk verify (V3)**:
   - After run: `entries ≥ 5938` AND `details ≥ 5935`.

4. **Manual dev verify (V5)**:
   - UI responsive during 3.3 min ingest.
   - Log shows `[unchanged]` lines for entries with no GitHub drift.
   - Status text throttled to ~60 updates over the full run.
   - Re-run is idempotent (second run ≈ all unchanged).

5. **No regression**:
   - V1 build 0 errors.
   - V2 focused tests ≥ all pre-existing tests passing.
   - Bug B fix from `6e607a33c` (no DELETE) still in place.

---

## 10. References

- **Prior plan (superseded)**: `docs/superpowers/plans/vivid-dreaming-stearns.md` (Tasks 1-3 shipped as `7ef5cbd75`, `6e607a33c`, `dfce62bc0`; V4 regression fix shipped as `46db33c1b`).
- **T43i.4 design** (source of `UpsertEntry`/`UpsertDetail` field-level diff): `docs/superpowers/plans/2026-09-15-t43i-nodelist-ingest.md` (Task 4 in that series).
- **GitHub API rate limit**: `docs/superpowers/specs/2026-09-15-t43i-github-rate-limit-design.md` (or equivalent; check plan workspace).
- **SDD ledger for this spec**: `.superpowers/sdd/nodelist-cloud-sync-field-diff/progress.md`.
- **Project memory**: `~/.claude/projects/D--ToolDevelop-ComfyUI/memory/project_nodelist_redo_perf_forcefull_pause.md`.
- **Brainstorming decision log**: in ledger, Q1-Q5 verbatim.

---

## 11. Open Questions for User Review

Before implementation, please confirm:

1. **Spec scope** is correct: cloud-side diff + field-level diff on both entry + details tables, every entry on every run, both buttons same cost.
2. **3.3 min runtime** is acceptable for both buttons.
3. **No rate-limit change** (stays at 30 req/s, 5938 × 33ms ≈ 3.3 min).
4. **`UpsertEntry` + `UpsertDetail` return type** change to `bool` is OK (preferred Option A in §5.1).
5. **`UpdateOnlyAsync` method removal** (vs keeping as `[Obsolete]` no-op) is acceptable.

If all five are yes, proceed to writing-plans skill for the implementation plan.
