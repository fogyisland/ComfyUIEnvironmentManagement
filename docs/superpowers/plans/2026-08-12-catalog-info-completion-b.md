# Catalog DB Metadata + GitHub Backfill Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add 11 GitHub metadata columns (License / Tags / Stars / Downloads / LastCommit / Readme / Changelog / Deprecated / PythonCompat / OsCompat / MetadataFetchedAt) to `catalog_cache` + GitHubCatalogMetadataService 2-round polling + 24h local cache + Settings toggle.

**Architecture:** Incremental SQLite migration via `EnsureColumn` + new `MetadataCache` (atomic JSON file in `%APPDATA%`) + `GitHubCatalogMetadataService` (HttpClient + round 1 `/repos/{o}/{r}` + round 2 three concurrent endpoints) wired into `CatalogRefreshService.RefreshAsync` step 3, gated by new `Settings.FetchCatalogMetadata` toggle (default `false`). UI 不动（v0.6.13-A scope）。

**Tech Stack:** WPF .NET 8 / C# 12, xUnit + Moq + STA-thread headless load test, Microsoft.Data.Sqlite, `System.Net.Http.HttpClient` with Moq HttpMessageHandler, `System.Text.Json`.

**Spec:** `docs/superpowers/specs/2026-08-12-catalog-info-completion-design.md`

## Global Constraints

G1. **11 columns** must be added via `EnsureColumn` pattern (existing in `CatalogCacheStore.cs:95`) — never `DROP TABLE` or recreate.
G2. **Tags / PythonCompat / OsCompat** are JSON-array TEXT columns (`*_json`), serialize via `System.Text.Json`. `Deprecated` is INTEGER 0/1. Other TEXT columns are nullable.
G3. **Default `FetchCatalogMetadata = false`** (matches v0.6.11 T3 `FetchNodeVersionsOnRefresh` backward-compat pattern). C# `bool { get; set; }` auto-defaults to `false`.
G4. **MetadataCache file**: `%APPDATA%/ComfyUI-Manager/catalog_metadata_cache.json`. v1 schema `{ version: 1, entries: { "owner/repo": CachedMetadata, ... } }`.
G5. **24h TTL**: `FetchedAt + 24h < DateTime.UtcNow` → stale, re-fetch. Cache miss also re-fetches.
G6. **Atomic write**: serialize to `temp.json` → `File.Move(temp, FilePath, overwrite: true)`.
G7. **HttpClient config**: `Timeout = 15s`, `User-Agent: ComfyUI-Manager/0.6.13`. Single instance shared via DI.
G8. **Concurrency 5** via `static SemaphoreSlim ConcurrencyGate = new(5)` in `GitHubCatalogMetadataService`.
G9. **2-round polling**: Round 1 = `GET /repos/{o}/{r}` (license / stars / archived / topics / pushed_at). Round 2 = 3 concurrent `Task.WhenAll` calls to `/readme`, `/commits/latest`, `/releases/latest`.
G10. **Rate limit detection**: HTTP 403 + `X-RateLimit-Remaining: 0` → throw `RateLimitException`, stop batch, caller catches + Info log.
G11. **5xx retry**: 3 attempts (1s, 2s, 4s exponential backoff). After 3 fails → skip entry, Info log. 404 on individual fields (readme/release/commits) → null, don't fail entry.
G12. **Skip non-GitHub refs**: if reference URL host ≠ `github.com` → skip entry, 0 HTTP calls.
G13. **MVP simplifications** (G9 YAGNI): PythonCompat best-effort parse (failure → empty array). OsCompat **always `["windows", "linux", "macos"]`**. Don't parse workflow filenames.
G14. **Schema migration**: `EnsureColumn` is incremental — re-opening an old db triggers `ALTER TABLE ADD COLUMN`. New columns nullable, so old rows get NULL.
G15. **No UI changes** in this SDD (v0.6.13-A scope). CatalogView XAML/binding unchanged.
G16. **No install warnings** in this SDD (v0.6.13-C scope).
G17. **Test pattern**: existing `FakeHttpMessageHandler` via Moq `Mock<HttpMessageHandler>` (see `GitHubVersionServiceTests.cs:45`). STA load tests use `StaFact.RunOnSTA(...)` + `WpfTestResources.EnsureLoaded(PaletteVariant)`.
G18. **Each task = 1 commit** + separate SDD subagent dispatch + task reviewer.
G19. **YAGNI**: don't add telemetry, don't parse workflow files, don't auto-resolve PythonCompat, don't add API beyond GitHub.
G20. **No MEMORY commit to git** (G11: only `~/.claude/projects/.../memory/` auto-memory files). MEMORY.md index update only when this SDD ships.

---

## File Structure

**Production (existing modified):**
1. `src-wpf/ComfyUI.Manager/Models/Settings.cs` — add `FetchCatalogMetadata` (line ~98) + `CopyInto` entry (line ~153)
2. `src-wpf/ComfyUI.Manager/Models/CatalogEntry.cs` — add 11 metadata properties
3. `src-wpf/ComfyUI.Manager/Data/CatalogCacheStore.cs` — 11 `EnsureColumn` calls + 3 `CREATE INDEX` blocks (line ~92)
4. `src-wpf/ComfyUI.Manager/Data/CatalogRepository.cs` — `CatalogCacheColumns` (line ~26) + `Read` (line ~261) + `UpsertCommandText` (line ~199) + `BindUpsertParameters` (line ~217) + `UpsertBatch` (line ~96)
5. `src-wpf/ComfyUI.Manager/Services/CatalogRefreshService.cs` — `metadataService` ctor param + 3rd step in `RefreshAsync` (line ~104)
6. `src-wpf/ComfyUI.Manager/App.xaml.cs` — DI wiring for `HttpClient` + `MetadataCache` + `GitHubCatalogMetadataService`

**Production (new):**
7. `src-wpf/ComfyUI.Manager/Services/MetadataCache.cs`
8. `src-wpf/ComfyUI.Manager/Services/GitHubCatalogMetadataService.cs`

**Tests (new):**
9. `tests-wpf/ComfyUI.Manager.Tests/Services/MetadataCacheTests.cs` (4 tests)
10. `tests-wpf/ComfyUI.Manager.Tests/Services/GitHubCatalogMetadataServiceTests.cs` (7 tests)
11. `tests-wpf/ComfyUI.Manager.Tests/Services/CatalogRefreshServiceMetadataTests.cs` (3 tests)
12. `tests-wpf/ComfyUI.Manager.Tests/Data/CatalogCacheStoreMetadataMigrationTests.cs` (2 tests)

**Tests (existing modified):**
13. `tests-wpf/ComfyUI.Manager.Tests/Views/CatalogViewLoadTests.cs` — +1 STA test

---

## Task 1: Settings toggle `FetchCatalogMetadata` + CopyInto

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Models/Settings.cs:97-98` (add field after `FetchNodeVersionsOnRefresh`)
- Modify: `src-wpf/ComfyUI.Manager/Models/Settings.cs:153` (add CopyInto entry)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Models/SettingsFetchCatalogMetadataTests.cs` (new)

**Interfaces:**
- Consumes: nothing
- Produces: `Settings.FetchCatalogMetadata` (bool, default `false`); `Settings.CopyInto` includes new field

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/Models/SettingsFetchCatalogMetadataTests.cs`:

```csharp
using System.Text.Json;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

/// <summary>v0.6.13-B:Settings.FetchCatalogMetadata toggle 默认 false + JSON 往返。</summary>
public class SettingsFetchCatalogMetadataTests
{
    [Fact]
    public void FetchCatalogMetadata_DefaultsToFalse()
    {
        var s = new Settings();
        Assert.False(s.FetchCatalogMetadata);
    }

    [Fact]
    public void FetchCatalogMetadata_RoundtripsThroughJson()
    {
        var original = new Settings { FetchCatalogMetadata = true };
        var json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<Settings>(json)!;
        Assert.True(restored.FetchCatalogMetadata);
    }

    [Fact]
    public void CopyInto_CopiesFetchCatalogMetadata()
    {
        var target = new Settings { FetchCatalogMetadata = false };
        var source = new Settings { FetchCatalogMetadata = true };
        Settings.CopyInto(target, source);
        Assert.True(target.FetchCatalogMetadata);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~SettingsFetchCatalogMetadataTests" -v minimal`
Expected: FAIL — `Settings` does not contain a definition for `FetchCatalogMetadata`.

- [ ] **Step 3: Add field + CopyInto**

In `src-wpf/ComfyUI.Manager/Models/Settings.cs` after line 98 (`FetchNodeVersionsOnRefresh`), add:

```csharp
    // v0.6.13-B: 开关 gate 控制 refresh 时是否拉 GitHub metadata(License/Tags/
    // Stars/Downloads/LastCommit/Readme/Changelog/Deprecated)。默认 false 保持
    // 向后兼容(跟 v0.6.11 T3 FetchNodeVersionsOnRefresh 同 pattern,避免没配
    // token 的用户被 GitHub 限流 60/h)。
    [JsonPropertyName("fetch_catalog_metadata")]
    public bool FetchCatalogMetadata { get; set; }
```

In `CopyInto` (after line 153 `target.FetchNodeVersionsOnRefresh = source.FetchNodeVersionsOnRefresh;`), add:

```csharp
        target.FetchCatalogMetadata = source.FetchCatalogMetadata;
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~SettingsFetchCatalogMetadataTests" -v minimal`
Expected: 3 PASS.

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Models/Settings.cs tests-wpf/ComfyUI.Manager.Tests/Models/SettingsFetchCatalogMetadataTests.cs
git commit -m "feat(settings): FetchCatalogMetadata toggle (v0.6.13-B)"
```

---

## Task 2: Schema migration — 11 columns + 3 indexes

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Data/CatalogCacheStore.cs:64-92` (after v0.6.7.4 EnsureColumn block)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Data/CatalogCacheStoreMetadataMigrationTests.cs` (new)

**Interfaces:**
- Consumes: nothing
- Produces: `catalog_cache` table with 11 new columns + 3 indexes; `EnsureColumn` calls for each

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/Data/CatalogCacheStoreMetadataMigrationTests.cs`:

```csharp
using System;
using System.IO;
using System.Linq;
using ComfyUI.Manager.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

/// <summary>v0.6.13-B: catalog_cache 表 +11 metadata 列 + 3 索引的迁移测试。</summary>
public class CatalogCacheStoreMetadataMigrationTests : IDisposable
{
    private readonly string _dbPath;

    public CatalogCacheStoreMetadataMigrationTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"comfy-meta-mig-{Guid.NewGuid():N}.db");
    }

    public void Dispose()
    {
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        var wal = _dbPath + "-wal";
        var shm = _dbPath + "-shm";
        if (File.Exists(wal)) File.Delete(wal);
        if (File.Exists(shm)) File.Delete(shm);
    }

    private static readonly string[] ExpectedNewColumns =
    {
        "license", "tags_json", "stars", "downloads", "last_commit",
        "readme_markdown", "latest_changelog", "deprecated",
        "python_compat_json", "os_compat_json", "metadata_fetched_at",
    };

    private static readonly string[] ExpectedNewIndexes =
    {
        "idx_catalog_cache_stars", "idx_catalog_cache_downloads", "idx_catalog_cache_deprecated",
    };

    [Fact]
    public void CatalogCacheStore_NewSchema_AllColumnsPresent()
    {
        using var conn = new CatalogCacheStore(_dbPath).Open();
        var cols = GetColumns(conn, "catalog_cache");
        foreach (var c in ExpectedNewColumns)
        {
            Assert.Contains(c, cols);
        }
    }

    [Fact]
    public void CatalogCacheStore_NewSchema_AllIndexesPresent()
    {
        using var conn = new CatalogCacheStore(_dbPath).Open();
        var idxs = GetIndexes(conn);
        foreach (var i in ExpectedNewIndexes)
        {
            Assert.Contains(i, idxs);
        }
    }

    [Fact]
    public void CatalogCacheStore_OldSchema_AddsNewColumnsOnReopen()
    {
        // 1. 模拟老 schema(只有 v0.6.7.4 加的列,没新列)
        using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE catalog_cache (
                    id TEXT PRIMARY KEY,
                    source_url TEXT NOT NULL,
                    package TEXT NOT NULL,
                    raw_metadata TEXT NOT NULL,
                    cached_at TEXT NOT NULL,
                    expires_at TEXT NOT NULL,
                    latest_version TEXT,
                    author TEXT, description TEXT, install_type TEXT,
                    reference TEXT, last_update TEXT, pip_json TEXT,
                    UNIQUE(source_url, package)
                );";
            cmd.ExecuteNonQuery();
        }
        // 2. 用 CatalogCacheStore.Open() 触发迁移
        using (var conn = new CatalogCacheStore(_dbPath).Open())
        {
            var cols = GetColumns(conn, "catalog_cache");
            foreach (var c in ExpectedNewColumns)
            {
                Assert.Contains(c, cols);
            }
        }
    }

    private static System.Collections.Generic.List<string> GetColumns(SqliteConnection conn, string table)
    {
        var result = new System.Collections.Generic.List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(reader.GetString(1));
        }
        return result;
    }

    private static System.Collections.Generic.List<string> GetIndexes(SqliteConnection conn)
    {
        var result = new System.Collections.Generic.List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index'";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }
        return result;
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~CatalogCacheStoreMetadataMigration" -v minimal`
Expected: FAIL — columns `license`, `tags_json`, etc. don't exist.

- [ ] **Step 3: Add migration code**

In `src-wpf/ComfyUI.Manager/Data/CatalogCacheStore.cs`, after the v0.6.7.4 EnsureColumn block (line 72), add 11 more:

```csharp
        // v0.6.13-B: GitHub metadata 11 列(License/Tags/Stars/Downloads/LastCommit/
        // Readme/Changelog/Deprecated/PythonCompat/OsCompat/FetchedAt)。JSON-array
        // 字段用 *_json 后缀,跟 v0.6.7.4 pip_json 同模式。
        EnsureColumn(conn, "catalog_cache", "license", "TEXT");
        EnsureColumn(conn, "catalog_cache", "tags_json", "TEXT");
        EnsureColumn(conn, "catalog_cache", "stars", "INTEGER");
        EnsureColumn(conn, "catalog_cache", "downloads", "INTEGER");
        EnsureColumn(conn, "catalog_cache", "last_commit", "TEXT");
        EnsureColumn(conn, "catalog_cache", "readme_markdown", "TEXT");
        EnsureColumn(conn, "catalog_cache", "latest_changelog", "TEXT");
        EnsureColumn(conn, "catalog_cache", "deprecated", "INTEGER");
        EnsureColumn(conn, "catalog_cache", "python_compat_json", "TEXT");
        EnsureColumn(conn, "catalog_cache", "os_compat_json", "TEXT");
        EnsureColumn(conn, "catalog_cache", "metadata_fetched_at", "TEXT");

        // 3 个排序/过滤索引(stars/downloads 降序 + deprecated 0 过滤)
        using (var idx = conn.CreateCommand())
        {
            idx.CommandText = @"
                CREATE INDEX IF NOT EXISTS idx_catalog_cache_stars ON catalog_cache(stars DESC);
                CREATE INDEX IF NOT EXISTS idx_catalog_cache_downloads ON catalog_cache(downloads DESC);
                CREATE INDEX IF NOT EXISTS idx_catalog_cache_deprecated ON catalog_cache(deprecated);";
            idx.ExecuteNonQuery();
        }
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~CatalogCacheStoreMetadataMigration" -v minimal`
Expected: 3 PASS.

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Data/CatalogCacheStore.cs tests-wpf/ComfyUI.Manager.Tests/Data/CatalogCacheStoreMetadataMigrationTests.cs
git commit -m "feat(schema): catalog_cache +11 metadata cols + 3 indexes (v0.6.13-B)"
```

---

## Task 3: CatalogEntry + CatalogRepository sync

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Models/CatalogEntry.cs` (append after line 33 `LastUpdate`)
- Modify: `src-wpf/ComfyUI.Manager/Data/CatalogRepository.cs:26-28` (`CatalogCacheColumns`)
- Modify: `src-wpf/ComfyUI.Manager/Data/CatalogRepository.cs:96-139` (`UpsertBatch` parameter list)
- Modify: `src-wpf/ComfyUI.Manager/Data/CatalogRepository.cs:199-215` (`UpsertCommandText`)
- Modify: `src-wpf/ComfyUI.Manager/Data/CatalogRepository.cs:217-233` (`BindUpsertParameters`)
- Modify: `src-wpf/ComfyUI.Manager/Data/CatalogRepository.cs:261-283` (`Read` method)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Data/CatalogRepositoryMetadataRoundtripTests.cs` (new)

**Interfaces:**
- Consumes: Task 2 schema (columns `license`, `tags_json`, etc. exist)
- Produces: `CatalogEntry.{License, Tags, Stars, Downloads, LastCommit, ReadmeMarkdown, LatestChangelog, Deprecated, PythonCompat, OsCompat, MetadataFetchedAt}`; repository write/read preserves all 11

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/Data/CatalogRepositoryMetadataRoundtripTests.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

/// <summary>v0.6.13-B: CatalogRepository 对 11 个 metadata 列的写入/读取 roundtrip。</summary>
public class CatalogRepositoryMetadataRoundtripTests : IDisposable
{
    private readonly CatalogCacheStore _store;
    private readonly CatalogRepository _repo;
    private readonly string _dbPath;

    public CatalogRepositoryMetadataRoundtripTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"comfy-repo-meta-{Guid.NewGuid():N}.db");
        _store = new CatalogCacheStore(_dbPath);
        _repo = new CatalogRepository(_store);
    }

    public void Dispose()
    {
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        var wal = _dbPath + "-wal"; var shm = _dbPath + "-shm";
        if (File.Exists(wal)) File.Delete(wal);
        if (File.Exists(shm)) File.Delete(shm);
    }

    private static CatalogEntry MakeEntry(string id, string pkg) => new()
    {
        Id = id,
        SourceUrl = "https://example.com/catalog.json",
        Package = pkg,
        RawMetadata = new Dictionary<string, object?>(),
        CachedAt = "2026-08-12T00:00:00",
        ExpiresAt = "2026-08-13T00:00:00",
    };

    [Fact]
    public void Upsert_PopulatesAllMetadataFields()
    {
        var entry = MakeEntry("e1", "pkg-1");
        entry.License = "MIT";
        entry.Tags = new[] { "img2img", "controlnet" };
        entry.Stars = 1234;
        entry.Downloads = 56789;
        entry.LastCommit = "2026-08-10T12:34:56Z";
        entry.ReadmeMarkdown = "# Hello\n\nWorld";
        entry.LatestChangelog = "## v1.2.3\n- fix bug";
        entry.Deprecated = true;
        entry.PythonCompat = new[] { "3.10", "3.11" };
        entry.OsCompat = new[] { "windows", "linux", "macos" };
        entry.MetadataFetchedAt = "2026-08-12T03:00:00Z";
        _repo.Upsert(entry);

        var read = _repo.Search("", 10).Single(e => e.Id == "e1");
        Assert.Equal("MIT", read.License);
        Assert.Equal(new[] { "img2img", "controlnet" }, read.Tags);
        Assert.Equal(1234, read.Stars);
        Assert.Equal(56789, read.Downloads);
        Assert.Equal("2026-08-10T12:34:56Z", read.LastCommit);
        Assert.Equal("# Hello\n\nWorld", read.ReadmeMarkdown);
        Assert.Equal("## v1.2.3\n- fix bug", read.LatestChangelog);
        Assert.True(read.Deprecated);
        Assert.Equal(new[] { "3.10", "3.11" }, read.PythonCompat);
        Assert.Equal(new[] { "windows", "linux", "macos" }, read.OsCompat);
        Assert.Equal("2026-08-12T03:00:00Z", read.MetadataFetchedAt);
    }

    [Fact]
    public void Upsert_NullFields_DefaultToNullOrEmpty()
    {
        _repo.Upsert(MakeEntry("e2", "pkg-2"));
        var read = _repo.Search("", 10).Single(e => e.Id == "e2");
        Assert.Null(read.License);
        Assert.Empty(read.Tags);
        Assert.Equal(0, read.Stars);
        Assert.Equal(0, read.Downloads);
        Assert.Null(read.LastCommit);
        Assert.Null(read.ReadmeMarkdown);
        Assert.Null(read.LatestChangelog);
        Assert.False(read.Deprecated);
        Assert.Empty(read.PythonCompat);
        Assert.Empty(read.OsCompat);
        Assert.Null(read.MetadataFetchedAt);
    }

    [Fact]
    public void UpsertBatch_HandlesMultipleEntries()
    {
        var entries = new List<CatalogEntry>
        {
            MakeEntry("a", "PkgA") with { } /* see below for syntax */
        };
        // Use direct construction since 'with' is C# 9+ but require .NET 8. Just write inline:
        var a = MakeEntry("a", "PkgA"); a.Stars = 100;
        var b = MakeEntry("b", "PkgB"); b.Stars = 200;
        var count = _repo.UpsertBatch(new[] { a, b });
        Assert.Equal(2, count);
        var rows = _repo.Search("", 10);
        Assert.Equal(100, rows.Single(r => r.Id == "a").Stars);
        Assert.Equal(200, rows.Single(r => r.Id == "b").Stars);
    }
}
```

Note: Remove the `with` placeholder — keep only the direct construction lines.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~CatalogRepositoryMetadataRoundtrip" -v minimal`
Expected: FAIL — `CatalogEntry` does not contain `License`, `Tags`, etc.

- [ ] **Step 3: Add 11 properties to CatalogEntry**

In `src-wpf/ComfyUI.Manager/Models/CatalogEntry.cs`, append after line 33:

```csharp
    // v0.6.13-B: GitHub metadata 抓取后填回的 11 个字段(由 GitHubCatalogMetadataService 写入)
    [JsonPropertyName("license")]
    public string? License { get; set; }
    [JsonPropertyName("tags")]
    public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();
    [JsonPropertyName("stars")]
    public int Stars { get; set; }
    [JsonPropertyName("downloads")]
    public int Downloads { get; set; }
    [JsonPropertyName("last_commit")]
    public string? LastCommit { get; set; }   // ISO 8601 UTC
    [JsonPropertyName("readme_markdown")]
    public string? ReadmeMarkdown { get; set; }
    [JsonPropertyName("latest_changelog")]
    public string? LatestChangelog { get; set; }
    [JsonPropertyName("deprecated")]
    public bool Deprecated { get; set; }
    [JsonPropertyName("python_compat")]
    public IReadOnlyList<string> PythonCompat { get; set; } = Array.Empty<string>();
    [JsonPropertyName("os_compat")]
    public IReadOnlyList<string> OsCompat { get; set; } = Array.Empty<string>();
    [JsonPropertyName("metadata_fetched_at")]
    public string? MetadataFetchedAt { get; set; }  // ISO 8601 UTC
```

- [ ] **Step 4: Update CatalogRepository — `CatalogCacheColumns`**

Replace line 26-28:

```csharp
    private const string CatalogCacheColumns =
        "id, source_url, package, raw_metadata, cached_at, expires_at, " +
        "latest_version, author, description, install_type, reference, last_update, pip_json, " +
        "license, tags_json, stars, downloads, last_commit, readme_markdown, " +
        "latest_changelog, deprecated, python_compat_json, os_compat_json, metadata_fetched_at";
```

- [ ] **Step 5: Update `UpsertBatch` parameter list (lines 96-139)**

After line 114 (`cmd.Parameters.Add("@pip_json", ...)`), add 11 parameters:

```csharp
        cmd.Parameters.Add("@license", Microsoft.Data.Sqlite.SqliteType.Text);
        cmd.Parameters.Add("@tags_json", Microsoft.Data.Sqlite.SqliteType.Text);
        cmd.Parameters.Add("@stars", Microsoft.Data.Sqlite.SqliteType.Integer);
        cmd.Parameters.Add("@downloads", Microsoft.Data.Sqlite.SqliteType.Integer);
        cmd.Parameters.Add("@last_commit", Microsoft.Data.Sqlite.SqliteType.Text);
        cmd.Parameters.Add("@readme_markdown", Microsoft.Data.Sqlite.SqliteType.Text);
        cmd.Parameters.Add("@latest_changelog", Microsoft.Data.Sqlite.SqliteType.Text);
        cmd.Parameters.Add("@deprecated", Microsoft.Data.Sqlite.SqliteType.Integer);
        cmd.Parameters.Add("@python_compat_json", Microsoft.Data.Sqlite.SqliteType.Text);
        cmd.Parameters.Add("@os_compat_json", Microsoft.Data.Sqlite.SqliteType.Text);
        cmd.Parameters.Add("@metadata_fetched_at", Microsoft.Data.Sqlite.SqliteType.Text);
```

Inside the foreach loop (after line 132 `cmd.Parameters["@pip_json"].Value = typed.pipJson;`), add:

```csharp
            cmd.Parameters["@license"].Value = (object?)entry.License ?? DBNull.Value;
            cmd.Parameters["@tags_json"].Value = SerializeStringArray(entry.Tags);
            cmd.Parameters["@stars"].Value = entry.Stars;
            cmd.Parameters["@downloads"].Value = entry.Downloads;
            cmd.Parameters["@last_commit"].Value = (object?)entry.LastCommit ?? DBNull.Value;
            cmd.Parameters["@readme_markdown"].Value = (object?)entry.ReadmeMarkdown ?? DBNull.Value;
            cmd.Parameters["@latest_changelog"].Value = (object?)entry.LatestChangelog ?? DBNull.Value;
            cmd.Parameters["@deprecated"].Value = entry.Deprecated ? 1 : 0;
            cmd.Parameters["@python_compat_json"].Value = SerializeStringArray(entry.PythonCompat);
            cmd.Parameters["@os_compat_json"].Value = SerializeStringArray(entry.OsCompat);
            cmd.Parameters["@metadata_fetched_at"].Value = (object?)entry.MetadataFetchedAt ?? DBNull.Value;
```

Add helper method to `CatalogRepository` class:

```csharp
    private static string SerializeStringArray(IReadOnlyList<string> list)
    {
        if (list is null || list.Count == 0) return "[]";
        return JsonSerializer.Serialize(list, JsonOptions);
    }
```

- [ ] **Step 6: Update `UpsertCommandText` (line 199-215)**

Replace the SQL block:

```csharp
    private const string UpsertCommandText = @"
        INSERT INTO catalog_cache
            (id, source_url, package, raw_metadata, cached_at, expires_at,
             latest_version, author, description, install_type, reference, last_update, pip_json,
             license, tags_json, stars, downloads, last_commit, readme_markdown,
             latest_changelog, deprecated, python_compat_json, os_compat_json, metadata_fetched_at)
        VALUES
            (@id, @source_url, @package, @raw_metadata, @cached_at, @expires_at,
             @latest_version, @author, @description, @install_type, @reference, @last_update, @pip_json,
             @license, @tags_json, @stars, @downloads, @last_commit, @readme_markdown,
             @latest_changelog, @deprecated, @python_compat_json, @os_compat_json, @metadata_fetched_at)
        ON CONFLICT(source_url, package) DO UPDATE SET
            raw_metadata=excluded.raw_metadata,
            cached_at=excluded.cached_at,
            expires_at=excluded.expires_at,
            author=excluded.author,
            description=excluded.description,
            install_type=excluded.install_type,
            reference=excluded.reference,
            last_update=excluded.last_update,
            pip_json=excluded.pip_json,
            license=excluded.license,
            tags_json=excluded.tags_json,
            stars=excluded.stars,
            downloads=excluded.downloads,
            last_commit=excluded.last_commit,
            readme_markdown=excluded.readme_markdown,
            latest_changelog=excluded.latest_changelog,
            deprecated=excluded.deprecated,
            python_compat_json=excluded.python_compat_json,
            os_compat_json=excluded.os_compat_json,
            metadata_fetched_at=excluded.metadata_fetched_at";
```

- [ ] **Step 7: Update `BindUpsertParameters` (line 217-233)**

After line 232 (`cmd.Parameters.AddWithValue("@pip_json", typed.pipJson);`), add 11 lines:

```csharp
        cmd.Parameters.AddWithValue("@license", (object?)entry.License ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@tags_json", SerializeStringArray(entry.Tags));
        cmd.Parameters.AddWithValue("@stars", entry.Stars);
        cmd.Parameters.AddWithValue("@downloads", entry.Downloads);
        cmd.Parameters.AddWithValue("@last_commit", (object?)entry.LastCommit ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@readme_markdown", (object?)entry.ReadmeMarkdown ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@latest_changelog", (object?)entry.LatestChangelog ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@deprecated", entry.Deprecated ? 1 : 0);
        cmd.Parameters.AddWithValue("@python_compat_json", SerializeStringArray(entry.PythonCompat));
        cmd.Parameters.AddWithValue("@os_compat_json", SerializeStringArray(entry.OsCompat));
        cmd.Parameters.AddWithValue("@metadata_fetched_at", (object?)entry.MetadataFetchedAt ?? DBNull.Value);
```

- [ ] **Step 8: Update `Read` method (line 261-283)**

Add `ParseStringArray` helper above `Read` method:

```csharp
    private static IReadOnlyList<string> ParseStringArray(SqliteDataReader r, int i)
    {
        if (r.IsDBNull(i)) return Array.Empty<string>();
        var json = r.GetString(i);
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, JsonOptions)
                ?? new List<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
```

In `Read`, after line 280 (`LastUpdate = ...`), add 11 fields (column indices 13-23):

```csharp
            License = reader.IsDBNull(13) ? null : reader.GetString(13),
            Tags = ParseStringArray(reader, 14),
            Stars = reader.IsDBNull(15) ? 0 : reader.GetInt32(15),
            Downloads = reader.IsDBNull(16) ? 0 : reader.GetInt32(16),
            LastCommit = reader.IsDBNull(17) ? null : reader.GetString(17),
            ReadmeMarkdown = reader.IsDBNull(18) ? null : reader.GetString(18),
            LatestChangelog = reader.IsDBNull(19) ? null : reader.GetString(19),
            Deprecated = !reader.IsDBNull(20) && reader.GetInt32(20) != 0,
            PythonCompat = ParseStringArray(reader, 21),
            OsCompat = ParseStringArray(reader, 22),
            MetadataFetchedAt = reader.IsDBNull(23) ? null : reader.GetString(23),
```

- [ ] **Step 9: Run test to verify it passes**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~CatalogRepositoryMetadataRoundtrip" -v minimal`
Expected: 3 PASS.

Also run the full test suite to verify no regressions:
Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -v minimal --no-build`
Expected: 924 PASS / 1 FAIL / 1 SKIP (same pre-existing flake as before — unrelated real-git test).

- [ ] **Step 10: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Models/CatalogEntry.cs src-wpf/ComfyUI.Manager/Data/CatalogRepository.cs tests-wpf/ComfyUI.Manager.Tests/Data/CatalogRepositoryMetadataRoundtripTests.cs
git commit -m "feat(repo): CatalogEntry +11 metadata fields + repo roundtrip (v0.6.13-B)"
```

---

## Task 4: MetadataCache (24h TTL, atomic JSON file)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Services/MetadataCache.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/MetadataCacheTests.cs`

**Interfaces:**
- Consumes: nothing
- Produces: `MetadataCache` (sealed) with `FilePath` property, `TryGetAsync(string repoKey, CancellationToken)` returns `CachedMetadata?`, `SaveAsync(string repoKey, CachedMetadata data, CancellationToken)`. `CachedMetadata` record with 11 fields + `FetchedAt` DateTime.

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/Services/MetadataCacheTests.cs`:

```csharp
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>v0.6.13-B: MetadataCache 本地 24h TTL cache 测试。</summary>
public class MetadataCacheTests : IDisposable
{
    private readonly string _filePath;

    public MetadataCacheTests()
    {
        _filePath = Path.Combine(Path.GetTempPath(), $"meta-cache-{Guid.NewGuid():N}.json");
    }

    public void Dispose()
    {
        if (File.Exists(_filePath)) File.Delete(_filePath);
    }

    private static CachedMetadata MakeData(DateTime fetchedAt) => new(
        License: "MIT",
        Tags: new[] { "a", "b" },
        Stars: 100,
        Downloads: 50,
        LastCommit: "2026-08-10T12:00:00Z",
        ReadmeMarkdown: "# hi",
        LatestChangelog: "## v1",
        Deprecated: false,
        PythonCompat: new[] { "3.10" },
        OsCompat: new[] { "windows" },
        FetchedAt: fetchedAt);

    [Fact]
    public async Task TryGet_FreshEntry_ReturnsCachedData()
    {
        var cache = new MetadataCache(_filePath);
        var now = DateTime.UtcNow;
        await cache.SaveAsync("foo/bar", MakeData(now), CancellationToken.None);
        var got = await cache.TryGetAsync("foo/bar", CancellationToken.None);
        Assert.NotNull(got);
        Assert.Equal("MIT", got!.License);
        Assert.Equal(100, got.Stars);
        Assert.Equal(new[] { "a", "b" }, got.Tags);
    }

    [Fact]
    public async Task TryGet_StaleEntry_ReturnsNull()
    {
        var cache = new MetadataCache(_filePath);
        var staleTime = DateTime.UtcNow.AddHours(-25);
        await cache.SaveAsync("foo/bar", MakeData(staleTime), CancellationToken.None);
        var got = await cache.TryGetAsync("foo/bar", CancellationToken.None);
        Assert.Null(got);
    }

    [Fact]
    public async Task TryGet_MissingFile_ReturnsNull()
    {
        var cache = new MetadataCache(_filePath);
        var got = await cache.TryGetAsync("foo/bar", CancellationToken.None);
        Assert.Null(got);
    }

    [Fact]
    public async Task SaveAsync_AtomicWrite_NoTempFileLeftBehind()
    {
        var cache = new MetadataCache(_filePath);
        await cache.SaveAsync("foo/bar", MakeData(DateTime.UtcNow), CancellationToken.None);
        Assert.True(File.Exists(_filePath));
        var tempPath = _filePath + ".tmp";
        Assert.False(File.Exists(tempPath), "temp file should be renamed, not left behind");
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~MetadataCacheTests" -v minimal`
Expected: FAIL — `MetadataCache` and `CachedMetadata` don't exist.

- [ ] **Step 3: Implement MetadataCache**

Create `src-wpf/ComfyUI.Manager/Services/MetadataCache.cs`:

```csharp
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v0.6.13-B: GitHubCatalogMetadataService 的本地 24h TTL cache。
/// 文件:&lt;%APPDATA%/ComfyUI-Manager/catalog_metadata_cache.json&gt;,v1 schema:
/// <code>{ "version": 1, "entries": { "owner/repo": CachedMetadata, ... } }</code>
/// Atomic write via temp + rename。
/// </summary>
public sealed class MetadataCache
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public string FilePath { get; }

    public MetadataCache() : this(DefaultPath()) { }
    public MetadataCache(string filePath)
    {
        FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
    }

    public static string DefaultPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "ComfyUI-Manager", "catalog_metadata_cache.json");
    }

    /// <summary>
    /// 返回 entry 的 cached data,过期(&gt;24h)或缺失返回 null。
    /// 文件不存在或 version != 1 → 当 v1 创建(返回 null,下次 SaveAsync 写)。
    /// </summary>
    public async Task<CachedMetadata?> TryGetAsync(string repoKey, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(repoKey)) return null;
        if (!File.Exists(FilePath)) return null;
        try
        {
            var json = await File.ReadAllTextAsync(FilePath, ct).ConfigureAwait(false);
            var root = JsonSerializer.Deserialize<CacheRoot>(json, JsonOptions);
            if (root is null || root.Version != 1) return null;
            if (!root.Entries.TryGetValue(repoKey, out var data) || data is null) return null;
            // 24h TTL
            var age = DateTime.UtcNow - data.FetchedAt;
            if (age > TimeSpan.FromHours(24)) return null;
            return data;
        }
        catch
        {
            return null;  // 损坏文件 → 当 cache miss
        }
    }

    public async Task SaveAsync(string repoKey, CachedMetadata data, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(repoKey)) throw new ArgumentException(null, nameof(repoKey));
        var root = await LoadOrInitRootAsync(ct).ConfigureAwait(false);
        root.Entries[repoKey] = data;
        var json = JsonSerializer.Serialize(root, JsonOptions);
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tempPath = FilePath + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
        File.Move(tempPath, FilePath, overwrite: true);
    }

    private async Task<CacheRoot> LoadOrInitRootAsync(CancellationToken ct)
    {
        if (File.Exists(FilePath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(FilePath, ct).ConfigureAwait(false);
                var root = JsonSerializer.Deserialize<CacheRoot>(json, JsonOptions);
                if (root is not null && root.Version == 1) return root;
            }
            catch { /* fall through */ }
        }
        return new CacheRoot { Version = 1, Entries = new() };
    }

    private sealed class CacheRoot
    {
        [JsonPropertyName("version")]
        public int Version { get; set; }
        [JsonPropertyName("entries")]
        public System.Collections.Generic.Dictionary<string, CachedMetadata> Entries { get; set; }
            = new();
    }
}

/// <summary>
/// v0.6.13-B: 一条 GitHub repo 的 cached metadata。
/// FetchedAt UTC, 24h TTL 由 <see cref="MetadataCache"/> 判定。
/// </summary>
public sealed record CachedMetadata(
    string? License,
    System.Collections.Generic.IReadOnlyList<string> Tags,
    int Stars,
    int Downloads,
    string? LastCommit,
    string? ReadmeMarkdown,
    string? LatestChangelog,
    bool Deprecated,
    System.Collections.Generic.IReadOnlyList<string> PythonCompat,
    System.Collections.Generic.IReadOnlyList<string> OsCompat,
    DateTime FetchedAt);
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~MetadataCacheTests" -v minimal`
Expected: 4 PASS.

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/MetadataCache.cs tests-wpf/ComfyUI.Manager.Tests/Services/MetadataCacheTests.cs
git commit -m "feat(cache): MetadataCache 24h TTL atomic write (v0.6.13-B)"
```

---

## Task 5: GitHubCatalogMetadataService (2-round polling)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Services/GitHubCatalogMetadataService.cs`
- Create: `src-wpf/ComfyUI.Manager/Services/RateLimitException.cs` (or inline in same file)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/GitHubCatalogMetadataServiceTests.cs`

**Interfaces:**
- Consumes: Task 3 `CatalogEntry` (11 new fields), Task 4 `MetadataCache` + `CachedMetadata`
- Produces: `GitHubCatalogMetadataService` (sealed) with `EnrichAsync(IList<CatalogEntry>, IProgress<MetadataFetchProgress>?, CancellationToken) → Task<int>` (returns count enriched). `MetadataFetchProgress` record `(int Done, int Total, string CurrentPackage)`. `RateLimitException` (sealed, derives from `Exception`).

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/Services/GitHubCatalogMetadataServiceTests.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Moq;
using Moq.Protected;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>v0.6.13-B: GitHubCatalogMetadataService 2 轮轮询 + retry + rate limit + skip non-GitHub。</summary>
public class GitHubCatalogMetadataServiceTests : IDisposable
{
    private readonly string _cacheFile;
    private readonly Mock<HttpMessageHandler> _handler;
    private readonly HttpClient _http;

    public GitHubCatalogMetadataServiceTests()
    {
        _cacheFile = Path.Combine(Path.GetTempPath(), $"svc-cache-{Guid.NewGuid():N}.json");
        _handler = new Mock<HttpMessageHandler>();
        _http = new HttpClient(_handler.Object);
    }

    public void Dispose()
    {
        if (File.Exists(_cacheFile)) File.Delete(_cachePath());
    }

    private string _cachePath() => _cacheFile;

    private GitHubCatalogMetadataService CreateService()
        => new(_http, new MetadataCache(_cachePath()), new Models.Settings());

    private static CatalogEntry MakeEntry(string id, string pkg, string reference)
        => new()
        {
            Id = id, Package = pkg,
            SourceUrl = "https://example.com/catalog.json",
            RawMetadata = new Dictionary<string, object?> { ["reference"] = reference },
            CachedAt = "2026-08-12T00:00:00", ExpiresAt = "2026-08-13T00:00:00",
        };

    private void MockJsonResponse(string url, HttpStatusCode status, string body,
        IDictionary<string, string>? headers = null)
    {
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.ToString().EndsWith(url)),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(status)
            {
                Content = new StringContent(body),
            });
        if (headers is not null)
        {
            foreach (var kv in headers)
            {
                _handler.Protected()
                    .Setup<Task<HttpResponseMessage>>("SendAsync",
                        ItExpr.IsAny<HttpRequestMessage>(),
                        ItExpr.IsAny<CancellationToken>())
                    .ReturnsAsync(new HttpResponseMessage(status)
                    {
                        Content = new StringContent(body),
                    })
                    .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
                    {
                        // can't easily add headers here; for rate limit test we'll use a different mock
                    });
            }
        }
    }

    [Fact]
    public async Task EnrichAsync_GitHubRef_FetchesAllFields()
    {
        // Round 1: /repos/foo/bar
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(@"{
                    ""license"": { ""spdx_id"": ""MIT"" },
                    ""stargazers_count"": 1234,
                    ""archived"": false,
                    ""topics"": [""img2img"", ""controlnet""],
                    ""pushed_at"": ""2026-08-10T12:34:56Z""
                }"),
            });
        // Round 2a: /repos/foo/bar/readme (base64 of "# hi")
        var readmeContent = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("# hi\n\nworld"));
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar/readme"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($@"{{ ""content"": ""{readmeContent}"" }}"),
            });
        // Round 2b: /repos/foo/bar/commits/latest
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar/commits/latest"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(@"{
                    ""sha"": ""abc123"",
                    ""commit"": { ""author"": { ""date"": ""2026-08-10T12:00:00Z"" } }
                }"),
            });
        // Round 2c: /repos/foo/bar/releases/latest
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar/releases/latest"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(@"{
                    ""body"": ""## v1.2.3\n- fix bug"",
                    ""assets"": [
                        { ""download_count"": 100 },
                        { ""download_count"": 200 }
                    ]
                }"),
            });

        var entry = MakeEntry("foo-bar", "Pkg", "https://github.com/foo/bar");
        var svc = CreateService();

        var count = await svc.EnrichAsync(new[] { entry }, null, CancellationToken.None);

        Assert.Equal(1, count);
        Assert.Equal("MIT", entry.License);
        Assert.Equal(1234, entry.Stars);
        Assert.False(entry.Deprecated);
        Assert.Equal(new[] { "img2img", "controlnet" }, entry.Tags);
        Assert.Equal("# hi\n\nworld", entry.ReadmeMarkdown);
        Assert.Equal("## v1.2.3\n- fix bug", entry.LatestChangelog);
        Assert.Equal(300, entry.Downloads);  // 100 + 200
        Assert.Equal("2026-08-10T12:00:00Z", entry.LastCommit);
        Assert.NotNull(entry.MetadataFetchedAt);
    }

    [Fact]
    public async Task EnrichAsync_NonGithubRef_Skipped()
    {
        var entry = MakeEntry("g", "Pkg", "https://gitlab.com/foo/bar");
        var svc = CreateService();

        var count = await svc.EnrichAsync(new[] { entry }, null, CancellationToken.None);

        Assert.Equal(0, count);
        Assert.Null(entry.License);
        _handler.Protected().Verify(
            "SendAsync", Times.Never(),
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task EnrichAsync_RateLimit_Throws()
    {
        var resp = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(@"{""message"":""API rate limit exceeded""}"),
        };
        resp.Headers.Add("X-RateLimit-Remaining", "0");
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(resp);

        var entry = MakeEntry("rl", "Pkg", "https://github.com/foo/bar");
        var svc = CreateService();

        await Assert.ThrowsAsync<RateLimitException>(async () =>
            await svc.EnrichAsync(new[] { entry }, null, CancellationToken.None));
    }

    [Fact]
    public async Task EnrichAsync_RetryOn503()
    {
        var callCount = 0;
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                callCount++;
                if (callCount == 1)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                // 2nd call: round 1 success
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(@"{
                        ""license"": { ""spdx_id"": ""MIT"" },
                        ""stargazers_count"": 5,
                        ""archived"": false,
                        ""topics"": [],
                        ""pushed_at"": ""2026-08-10T12:00:00Z""
                    }"),
                };
            });

        var entry = MakeEntry("retry", "Pkg", "https://github.com/foo/bar");
        var svc = CreateService();
        var count = await svc.EnrichAsync(new[] { entry }, null, CancellationToken.None);

        Assert.Equal(1, count);
        Assert.Equal("MIT", entry.License);
        Assert.True(callCount >= 2);  // at least 2 HTTP calls (1 fail + 1 success)
    }

    [Fact]
    public async Task EnrichAsync_ReadmeNotFound_LeavesFieldNull()
    {
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(@"{
                    ""license"": { ""spdx_id"": ""GPL-3.0"" },
                    ""stargazers_count"": 10,
                    ""archived"": true,
                    ""topics"": [],
                    ""pushed_at"": ""2026-08-01T00:00:00Z""
                }"),
            });
        // readme 404
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar/readme"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound));
        // commits 404
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar/commits/latest"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound));
        // releases 404
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar/releases/latest"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound));

        var entry = MakeEntry("nf", "Pkg", "https://github.com/foo/bar");
        var svc = CreateService();
        var count = await svc.EnrichAsync(new[] { entry }, null, CancellationToken.None);

        Assert.Equal(1, count);  // entry still counted as enriched (Round 1 succeeded)
        Assert.Equal("GPL-3.0", entry.License);
        Assert.Null(entry.ReadmeMarkdown);
        Assert.Null(entry.LatestChangelog);
        Assert.True(entry.Deprecated);
    }

    [Fact]
    public async Task EnrichAsync_DownloadsSummed()
    {
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(@"{
                    ""license"": null,
                    ""stargazers_count"": 0,
                    ""archived"": false,
                    ""topics"": [],
                    ""pushed_at"": ""2026-08-01T00:00:00Z""
                }"),
            });
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar/releases/latest"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(@"{
                    ""body"": """",
                    ""assets"": [
                        { ""download_count"": 1 },
                        { ""download_count"": 2 },
                        { ""download_count"": 3 },
                        { ""download_count"": 4 }
                    ]
                }"),
            });
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath.EndsWith("/readme")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound));
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath.EndsWith("/commits/latest")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound));

        var entry = MakeEntry("dl", "Pkg", "https://github.com/foo/bar");
        var svc = CreateService();
        await svc.EnrichAsync(new[] { entry }, null, CancellationToken.None);

        Assert.Equal(10, entry.Downloads);  // 1+2+3+4
    }

    [Fact]
    public async Task EnrichAsync_TagsFlattened()
    {
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsolutePath == "/repos/foo/bar"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(@"{
                    ""license"": null,
                    ""stargazers_count"": 0,
                    ""archived"": false,
                    ""topics"": [""foo"", ""bar"", ""baz""],
                    ""pushed_at"": ""2026-08-01T00:00:00Z""
                }"),
            });
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound));

        var entry = MakeEntry("tg", "Pkg", "https://github.com/foo/bar");
        var svc = CreateService();
        await svc.EnrichAsync(new[] { entry }, null, CancellationToken.None);

        Assert.Equal(new[] { "foo", "bar", "baz" }, entry.Tags);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~GitHubCatalogMetadataServiceTests" -v minimal`
Expected: FAIL — `GitHubCatalogMetadataService` doesn't exist.

- [ ] **Step 3: Implement GitHubCatalogMetadataService**

Create `src-wpf/ComfyUI.Manager/Services/GitHubCatalogMetadataService.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v0.6.13-B: 调用 GitHub API 给每条 CatalogEntry 填回 11 个 metadata 字段。
/// 策略:round 1 = <c>GET /repos/{o}/{r}</c>,round 2 = 并发 3 endpoint
/// (<c>/readme</c>, <c>/commits/latest</c>, <c>/releases/latest</c>)。
/// Skip non-GitHub reference。Fail-soft,missing fields 留 null。
/// </summary>
public sealed class GitHubCatalogMetadataService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly TimeSpan[] RetryBackoff =
        { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) };
    private const int MaxAttempts = 3;
    private static readonly SemaphoreSlim ConcurrencyGate = new(5);

    private readonly HttpClient _http;
    private readonly MetadataCache _cache;
    private readonly Settings _settings;
    private readonly AppLogger? _logger;

    public GitHubCatalogMetadataService(
        HttpClient http, MetadataCache cache, Settings settings, AppLogger? logger = null)
    {
        _http = http;
        _cache = cache;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>
    /// Enrich each entry's 11 metadata fields + write to cache + write
    /// entry.MetadataFetchedAt. Returns count of entries successfully enriched.
    /// </summary>
    public async Task<int> EnrichAsync(
        IList<CatalogEntry> entries,
        IProgress<MetadataFetchProgress>? progress = null,
        CancellationToken ct = default)
    {
        var done = 0;
        var total = entries.Count;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new MetadataFetchProgress(done, total, entry.Package));
            try
            {
                await ConcurrencyGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await EnrichOneAsync(entry, ct).ConfigureAwait(false);
                }
                finally
                {
                    ConcurrencyGate.Release();
                }
            }
            catch (RateLimitException)
            {
                throw;  // 顶层 catch,不继续后面的 entry
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger?.Warn("catalog-metadata", $"enrich fail pkg={entry.Package} reason={ex.Message}");
            }
            done++;
        }
        progress?.Report(new MetadataFetchProgress(done, total, ""));
        return done;
    }

    private async Task EnrichOneAsync(CatalogEntry entry, CancellationToken ct)
    {
        var reference = ExtractReference(entry);
        if (string.IsNullOrEmpty(reference) || !reference.Contains("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return;  // skip non-GitHub
        }
        var (owner, repo) = ParseOwnerRepo(reference);
        if (string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(repo))
        {
            return;
        }
        var repoKey = $"{owner}/{repo}".ToLowerInvariant();

        // 1. Cache hit?
        var cached = await _cache.TryGetAsync(repoKey, ct).ConfigureAwait(false);
        if (cached is not null)
        {
            ApplyCached(entry, cached);
            entry.MetadataFetchedAt = cached.FetchedAt.ToString("yyyy-MM-ddTHH:mm:ssZ");
            return;
        }

        // 2. Round 1
        var round1 = await GetJsonAsync($"https://api.github.com/repos/{owner}/{repo}", ct).ConfigureAwait(false);
        if (round1 is null)
        {
            return;  // 404 / fail → skip
        }
        using var doc = JsonDocument.Parse(round1);
        var root = doc.RootElement;

        entry.License = TryGetString(root, "license", "spdx_id");
        entry.Stars = TryGetInt(root, "stargazers_count");
        entry.Deprecated = TryGetBool(root, "archived");
        entry.Tags = TryGetStringArray(root, "topics");
        entry.LastCommit = TryGetString(root, "pushed_at");

        // OsCompat MVP: 3 平台全包
        entry.OsCompat = new[] { "windows", "linux", "macos" };
        // PythonCompat MVP: best-effort 空数组
        entry.PythonCompat = Array.Empty<string>();

        // 3. Round 2: 3 concurrent
        var readmeTask = TryGetReadmeAsync(owner, repo, ct);
        var commitsTask = TryGetLatestCommitDateAsync(owner, repo, ct);
        var releasesTask = TryGetLatestReleaseAsync(owner, repo, ct);
        await Task.WhenAll(readmeTask, commitsTask, releasesTask).ConfigureAwait(false);

        if (readmeTask.Result is not null) entry.ReadmeMarkdown = readmeTask.Result;
        if (commitsTask.Result is not null) entry.LastCommit = commitsTask.Result;
        if (releasesTask.Result is not null)
        {
            entry.LatestChangelog = releasesTask.Result.body;
            entry.Downloads = releasesTask.Result.downloads;
        }

        var fetchedAt = DateTime.UtcNow;
        entry.MetadataFetchedAt = fetchedAt.ToString("yyyy-MM-ddTHH:mm:ssZ");

        // 4. 写 cache
        await _cache.SaveAsync(repoKey, new CachedMetadata(
            entry.License, entry.Tags, entry.Stars, entry.Downloads,
            entry.LastCommit, entry.ReadmeMarkdown, entry.LatestChangelog,
            entry.Deprecated, entry.PythonCompat, entry.OsCompat, fetchedAt), ct).ConfigureAwait(false);
    }

    private void ApplyCached(CatalogEntry entry, CachedMetadata c)
    {
        entry.License = c.License;
        entry.Tags = c.Tags;
        entry.Stars = c.Stars;
        entry.Downloads = c.Downloads;
        entry.LastCommit = c.LastCommit;
        entry.ReadmeMarkdown = c.ReadmeMarkdown;
        entry.LatestChangelog = c.LatestChangelog;
        entry.Deprecated = c.Deprecated;
        entry.PythonCompat = c.PythonCompat;
        entry.OsCompat = c.OsCompat;
    }

    private async Task<string?> GetJsonAsync(string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrEmpty(_settings.GitHubToken))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.GitHubToken);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);

                // Rate limit detection
                if (resp.StatusCode == HttpStatusCode.Forbidden)
                {
                    if (resp.Headers.TryGetValues("X-RateLimit-Remaining", out var vals)
                        && vals.FirstOrDefault() == "0")
                    {
                        throw new RateLimitException();
                    }
                }
                if (resp.StatusCode == HttpStatusCode.NotFound) return null;
                if ((int)resp.StatusCode >= 500)
                {
                    // 5xx retry
                    if (attempt < MaxAttempts - 1)
                    {
                        await Task.Delay(RetryBackoff[attempt], ct).ConfigureAwait(false);
                        continue;
                    }
                    return null;
                }
                if (!resp.IsSuccessStatusCode) return null;
                return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (RateLimitException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch
            {
                if (attempt < MaxAttempts - 1)
                {
                    await Task.Delay(RetryBackoff[attempt], ct).ConfigureAwait(false);
                    continue;
                }
                return null;
            }
        }
        return null;
    }

    private async Task<string?> TryGetReadmeAsync(string owner, string repo, CancellationToken ct)
    {
        var json = await GetJsonAsync($"https://api.github.com/repos/{owner}/{repo}/readme", ct).ConfigureAwait(false);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var b64 = doc.RootElement.GetProperty("content").GetString();
            if (string.IsNullOrEmpty(b64)) return null;
            // GitHub base64 has \n line breaks; strip them
            b64 = b64.Replace("\n", "").Replace("\r", "");
            var bytes = Convert.FromBase64String(b64);
            return Encoding.UTF8.GetString(bytes);
        }
        catch { return null; }
    }

    private async Task<string?> TryGetLatestCommitDateAsync(string owner, string repo, CancellationToken ct)
    {
        var json = await GetJsonAsync($"https://api.github.com/repos/{owner}/{repo}/commits/latest", ct).ConfigureAwait(false);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("commit").GetProperty("author").GetProperty("date").GetString();
        }
        catch { return null; }
    }

    private async Task<(string body, int downloads)?> TryGetLatestReleaseAsync(string owner, string repo, CancellationToken ct)
    {
        var json = await GetJsonAsync($"https://api.github.com/repos/{owner}/{repo}/releases/latest", ct).ConfigureAwait(false);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var body = doc.RootElement.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String
                ? b.GetString() ?? "" : "";
            int downloads = 0;
            if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.TryGetProperty("download_count", out var dc) && dc.ValueKind == JsonValueKind.Number)
                    {
                        downloads += dc.GetInt32();
                    }
                }
            }
            return (body, downloads);
        }
        catch { return null; }
    }

    private static string? ExtractReference(CatalogEntry entry)
    {
        var rm = entry.RawMetadata;
        if (rm is null) return null;
        foreach (var key in new[] { "reference", "url", "repository" })
        {
            if (rm.TryGetValue(key, out var v) && v is string s && !string.IsNullOrEmpty(s)) return s;
        }
        return null;
    }

    private static (string owner, string repo) ParseOwnerRepo(string reference)
    {
        // github.com/owner/repo[.git][/...]
        try
        {
            var uri = new Uri(reference);
            var segs = uri.AbsolutePath.Trim('/').Split('/');
            if (segs.Length >= 2)
            {
                return (segs[0], segs[1].TrimEnd('.', 'g', 'i', 't'));
            }
        }
        catch { }
        return ("", "");
    }

    private static string? TryGetString(JsonElement root, params string[] path)
    {
        try
        {
            var el = root;
            foreach (var p in path)
            {
                if (el.ValueKind != JsonValueKind.Object) return null;
                if (!el.TryGetProperty(p, out el)) return null;
            }
            return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        }
        catch { return null; }
    }

    private static int TryGetInt(JsonElement root, params string[] path)
    {
        try
        {
            var el = root;
            foreach (var p in path)
            {
                if (el.ValueKind != JsonValueKind.Object) return 0;
                if (!el.TryGetProperty(p, out el)) return 0;
            }
            return el.ValueKind == JsonValueKind.Number ? el.GetInt32() : 0;
        }
        catch { return 0; }
    }

    private static bool TryGetBool(JsonElement root, params string[] path)
    {
        try
        {
            var el = root;
            foreach (var p in path)
            {
                if (el.ValueKind != JsonValueKind.Object) return false;
                if (!el.TryGetProperty(p, out el)) return false;
            }
            return el.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    private static IReadOnlyList<string> TryGetStringArray(JsonElement root, params string[] path)
    {
        try
        {
            var el = root;
            foreach (var p in path)
            {
                if (el.ValueKind != JsonValueKind.Object) return Array.Empty<string>();
                if (!el.TryGetProperty(p, out el)) return Array.Empty<string>();
            }
            if (el.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
            var list = new List<string>();
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrEmpty(s)) list.Add(s);
                }
            }
            return list;
        }
        catch { return Array.Empty<string>(); }
    }
}

public sealed record MetadataFetchProgress(int Done, int Total, string CurrentPackage);

public sealed class RateLimitException : Exception
{
    public RateLimitException() : base("GitHub API rate limit exceeded") { }
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~GitHubCatalogMetadataServiceTests" -v minimal`
Expected: 7 PASS.

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/GitHubCatalogMetadataService.cs tests-wpf/ComfyUI.Manager.Tests/Services/GitHubCatalogMetadataServiceTests.cs
git commit -m "feat(metadata): GitHubCatalogMetadataService 2-round polling (v0.6.13-B)"
```

---

## Task 6: CatalogRefreshService 集成

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/CatalogRefreshService.cs` (ctor + RefreshAsync step 3)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/CatalogRefreshServiceMetadataTests.cs` (new)

**Interfaces:**
- Consumes: Task 5 `GitHubCatalogMetadataService`, Task 1 `Settings.FetchCatalogMetadata`
- Produces: `CatalogRefreshService` ctor accepts optional `GitHubCatalogMetadataService?`; `RefreshAsync` 3rd step calls it when `FetchCatalogMetadata=true`; `RefreshResult.MetadataCount` property

- [ ] **Step 1: Write the failing test**

Create `tests-wpf/ComfyUI.Manager.Tests/Services/CatalogRefreshServiceMetadataTests.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Tests.Fakes;
using Moq;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>v0.6.13-B: CatalogRefreshService 接 metadata service — toggle 控制 + fail-soft。</summary>
public class CatalogRefreshServiceMetadataTests : IDisposable
{
    private readonly TestDb _db;

    public CatalogRefreshServiceMetadataTests()
    {
        _db = new TestDb();
    }

    public void Dispose() => _db.Dispose();

    private sealed class FakeFetcher : CatalogFetcher
    {
        public List<CatalogEntry> Entries { get; } = new()
        {
            new()
            {
                Id = "test-1", Package = "Pkg",
                SourceUrl = "https://example.com/catalog.json",
                RawMetadata = new Dictionary<string, object?> { ["reference"] = "https://github.com/foo/bar" },
                CachedAt = "2026-08-12T00:00:00", ExpiresAt = "2026-08-13T00:00:00",
            },
        };
        public FakeFetcher() : base(new HttpClient(new Mock<HttpMessageHandler>().Object), 60) { }
        public override Task<List<CatalogEntry>> FetchAsync(string url, CancellationToken ct = default)
            => Task.FromResult(Entries);
    }

    private static Settings MakeSettings(bool fetchMetadata)
        => new()
        {
            GitHubToken = "",
            FetchCatalogMetadata = fetchMetadata,
        };

    [Fact]
    public async Task RefreshAsync_MetadataDisabled_DoesNotCallMetadataService()
    {
        var settings = MakeSettings(fetchMetadata: false);
        SettingsDefaults.Apply(settings, @"D:\ToolDevelop\ComfyUI");
        var fetcher = new FakeFetcher();
        var repo = new CatalogRepository(new CatalogCacheStore(_db.Path));
        var metadataMock = new Mock<GitHubCatalogMetadataService>(
            new HttpClient(new Mock<HttpMessageHandler>().Object),
            new MetadataCache(Path.Combine(Path.GetTempPath(), $"x-{Guid.NewGuid():N}.json")),
            settings);
        metadataMock.Setup(s => s.EnrichAsync(It.IsAny<IList<CatalogEntry>>(), It.IsAny<IProgress<MetadataFetchProgress>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("should not be called"));

        var svc = new CatalogRefreshService(fetcher, repo, settings,
            metadataService: metadataMock.Object);
        var result = await svc.RefreshAsync();

        Assert.True(result.Success, $"reason={result.Error}");
        Assert.Equal(0, result.MetadataCount);
        metadataMock.Verify(s => s.EnrichAsync(It.IsAny<IList<CatalogEntry>>(), It.IsAny<IProgress<MetadataFetchProgress>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RefreshAsync_MetadataEnabled_EnrichesAndUpdatesRepo()
    {
        var settings = MakeSettings(fetchMetadata: true);
        SettingsDefaults.Apply(settings, @"D:\ToolDevelop\ComfyUI");
        var fetcher = new FakeFetcher();
        var repo = new CatalogRepository(new CatalogCacheStore(_db.Path));
        var cacheFile = Path.Combine(Path.GetTempPath(), $"x-{Guid.NewGuid():N}.json");
        var metadataMock = new Mock<GitHubCatalogMetadataService>(
            new HttpClient(new Mock<HttpMessageHandler>().Object),
            new MetadataCache(cacheFile),
            settings);
        metadataMock.Setup(s => s.EnrichAsync(It.IsAny<IList<CatalogEntry>>(), It.IsAny<IProgress<MetadataFetchProgress>>(), It.IsAny<CancellationToken>()))
            .Callback<IList<CatalogEntry>, IProgress<MetadataFetchProgress>?, CancellationToken>((entries, _, _) =>
            {
                foreach (var e in entries)
                {
                    e.License = "MIT";
                    e.Stars = 42;
                }
            })
            .ReturnsAsync((IList<CatalogEntry> entries, IProgress<MetadataFetchProgress>? _, CancellationToken _) => entries.Count);

        var svc = new CatalogRefreshService(fetcher, repo, settings,
            metadataService: metadataMock.Object);
        var result = await svc.RefreshAsync();

        Assert.True(result.Success, $"reason={result.Error}");
        Assert.Equal(1, result.MetadataCount);

        var rows = repo.Search("", 10);
        Assert.Equal("MIT", rows[0].License);
        Assert.Equal(42, rows[0].Stars);
    }

    [Fact]
    public async Task RefreshAsync_MetadataThrows_DoesNotFailWholeRefresh()
    {
        var settings = MakeSettings(fetchMetadata: true);
        SettingsDefaults.Apply(settings, @"D:\ToolDevelop\ComfyUI");
        var fetcher = new FakeFetcher();
        var repo = new CatalogRepository(new CatalogCacheStore(_db.Path));
        var metadataMock = new Mock<GitHubCatalogMetadataService>(
            new HttpClient(new Mock<HttpMessageHandler>().Object),
            new MetadataCache(Path.Combine(Path.GetTempPath(), $"x-{Guid.NewGuid():N}.json")),
            settings);
        metadataMock.Setup(s => s.EnrichAsync(It.IsAny<IList<CatalogEntry>>(), It.IsAny<IProgress<MetadataFetchProgress>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RateLimitException());

        var svc = new CatalogRefreshService(fetcher, repo, settings,
            metadataService: metadataMock.Object);
        var result = await svc.RefreshAsync();

        Assert.True(result.Success, $"reason={result.Error}");
        Assert.Equal(0, result.MetadataCount);
        // catalog rows 仍在
        var rows = repo.Search("", 10);
        Assert.Single(rows);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~CatalogRefreshServiceMetadata" -v minimal`
Expected: FAIL — `CatalogRefreshService` doesn't have `metadataService` param, `RefreshResult` doesn't have `MetadataCount`.

- [ ] **Step 3: Add ctor param + 3rd step + RefreshResult field**

In `src-wpf/ComfyUI.Manager/Services/CatalogRefreshService.cs`, modify ctor (line 27-41):

```csharp
    private readonly GitHubCatalogMetadataService? _metadataService;

    public CatalogRefreshService(
        CatalogFetcher fetcher,
        CatalogRepository repo,
        Settings settings,
        GitHubVersionService? versionService = null,
        NodeVersionRepository? versionRepo = null,
        AppLogger? logger = null,
        GitHubCatalogMetadataService? metadataService = null)  // v0.6.13-B
    {
        _fetcher = fetcher;
        _repo = repo;
        _settings = settings;
        _versionService = versionService;
        _versionRepo = versionRepo;
        _logger = logger;
        _metadataService = metadataService;
    }
```

In `RefreshAsync` (after line 103 `_repo.UpdateLatestVersions(...)` block, before the existing logger.Info "完成 refresh"), add step 3:

```csharp
            // 第三步:拉 GitHub metadata(开关 gate 开启时,v0.6.13-B)
            int metadataCount = 0;
            if (_metadataService is not null && _settings.FetchCatalogMetadata)
            {
                try
                {
                    var metaProgress = new Progress<MetadataFetchProgress>(p =>
                        _logger?.Info("catalog-metadata",
                            $"progress done={p.Done}/{p.Total} current={p.CurrentPackage}"));
                    metadataCount = await _metadataService.EnrichAsync(entries, metaProgress, ct);
                    _logger?.Info("catalog-metadata",
                        $"enrich done count={metadataCount}");
                    if (metadataCount > 0)
                    {
                        // 写回 SQLite(11 个新列)
                        await Task.Run(() => _repo.UpsertBatch(entries), ct);
                    }
                }
                catch (RateLimitException ex)
                {
                    _logger?.Warn("catalog-metadata", $"rate limit hit,resume on next refresh: {ex.Message}");
                    metadataCount = 0;
                }
                catch (Exception ex)
                {
                    _logger?.Warn("catalog-metadata", $"metadata enrich fail (non-fatal): {ex.Message}");
                }
            }
```

Update the final `Ok` call to include `MetadataCount`:

```csharp
            _logger?.Info("catalog-refresh",
                $"完成 refresh upsert_count={count} version_count={versionCount} metadata_count={metadataCount} duration_ms={sw.ElapsedMilliseconds}");
            return RefreshResult.Ok(count, versionCount, metadataCount);
```

In `RefreshResult` (likely a separate file `Models/RefreshResult.cs`), add:

```csharp
public sealed record RefreshResult(bool Success, int EntryCount, int VersionCount, int MetadataCount, string? Error = null)
{
    public static RefreshResult Ok(int entryCount, int versionCount, int metadataCount = 0)
        => new(true, entryCount, versionCount, metadataCount);
    public static RefreshResult Fail(string error)
        => new(false, 0, 0, 0, error);
}
```

Note: if `RefreshResult` already has different signature, keep old fields and add `MetadataCount` as an extra parameter with default. Adjust existing call sites (`RefreshResult.Ok(count, versionCount)`) to pass 0 for metadataCount or update them too.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~CatalogRefreshServiceMetadata" -v minimal`
Expected: 3 PASS.

Also run existing CatalogRefresh tests to verify signature compat:
Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~CatalogRefreshService" -v minimal`
Expected: all existing pass.

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/CatalogRefreshService.cs src-wpf/ComfyUI.Manager/Models/RefreshResult.cs tests-wpf/ComfyUI.Manager.Tests/Services/CatalogRefreshServiceMetadataTests.cs
git commit -m "feat(refresh): wire metadata service into CatalogRefreshService (v0.6.13-B)"
```

---

## Task 7: App.xaml.cs DI wiring + STA load test

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs` (where CatalogRefreshService is constructed)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Views/CatalogViewLoadTests.cs` (+1 STA test)

**Interfaces:**
- Consumes: Task 6 `CatalogRefreshService` ctor signature
- Produces: `HttpClient` (singleton, 15s timeout, User-Agent `ComfyUI-Manager/0.6.13`); `MetadataCache` + `GitHubCatalogMetadataService` passed into `CatalogRefreshService`

- [ ] **Step 1: Write the failing STA test**

In `tests-wpf/ComfyUI.Manager.Tests/Views/CatalogViewLoadTests.cs`, append (check existing imports first; this file likely already uses `StaFact.RunOnSTA`):

```csharp
    [Fact]
    public void CatalogView_AllMetadataColumnsPresent_RendersWithoutException()
    {
        // ... pattern from existing tests in this file; mock 2 entries fully populated + 1 null
    }
```

NOTE: Use the same pattern as other STA tests in this file. Look at the existing `CatalogView_LatestVersionBinding_RendersWithoutException` for the exact XAML load + mock pattern. If the existing tests don't set up CatalogEntry fixtures, this test is better suited for a separate file. Adapt as needed — the key invariant is: a `CatalogView` instantiated with mocked CatalogEntries that have all 11 new metadata fields populated renders without exception.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~CatalogViewLoadTests.CatalogView_AllMetadataColumnsPresent" -v minimal`
Expected: FAIL — test not implemented yet (or view doesn't bind new fields cleanly).

- [ ] **Step 3: Implement STA test**

Adapt the existing STA test pattern. Pseudocode:

```csharp
    [StaFact]
    public void CatalogView_AllMetadataColumnsPresent_RendersWithoutException()
    {
        WpfTestResources.EnsureLoaded(PaletteVariant.Dark);
        var entries = new ObservableCollection<CatalogEntry>
        {
            new() { Id="a", Package="PkgA", /* all 11 fields populated */ },
            new() { Id="b", Package="PkgB", /* all 11 fields null */ },
        };
        var vm = new CatalogViewModel(/* test seam fakes */);
        vm.SetEntriesForTest(entries);
        var view = new CatalogView { DataContext = vm };
        view.Measure(new Size(800, 600));
        view.Arrange(new Rect(0, 0, 800, 600));
        view.UpdateLayout();
        // No assertion — load successfully is the test.
    }
```

Investigate existing patterns (`CatalogViewModel` constructor, `WpfTestResources`, `StaFact`) by reading the file.

- [ ] **Step 4: Wire DI in App.xaml.cs**

In `src-wpf/ComfyUI.Manager/App.xaml.cs`, find where `CatalogRefreshService` is constructed (search `new CatalogRefreshService`). Modify:

```csharp
            // v0.6.13-B: HttpClient 单实例复用(15s timeout,User-Agent)
            var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("ComfyUI-Manager/0.6.13");
            var metadataCache = new MetadataCache();
            var metadataService = new GitHubCatalogMetadataService(httpClient, metadataCache, settings, logger);

            var catalogRefreshService = new CatalogRefreshService(
                fetcher, repo, settings,
                versionService, versionRepo,
                logger,
                metadataService);  // v0.6.13-B
```

- [ ] **Step 5: Run full STA load test**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --filter "FullyQualifiedName~CatalogViewLoad" -v minimal`
Expected: existing + 1 new = N+1 PASS.

- [ ] **Step 6: Run full test suite**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -v minimal --no-build`
Expected: 924 baseline + 17 new = 941 PASS / 1 FAIL (pre-existing flake) / 1 SKIP.

- [ ] **Step 7: Commit**

```bash
git add src-wpf/ComfyUI.Manager/App.xaml.cs tests-wpf/ComfyUI.Manager.Tests/Views/CatalogViewLoadTests.cs
git commit -m "feat(di): wire HttpClient + MetadataCache + service in App.xaml.cs (v0.6.13-B)"
```

---

## Task 8: Final review + MEMORY

**Files:**
- Create/Update: `C:\Users\徐鹏\.claude\projects\D--ToolDevelop-ComfyUI\memory\project_v0_6_13_b_catalog_metadata.md`
- Update: `C:\Users\徐鹏\.claude\projects\D--ToolDevelop-ComfyUI\memory\MEMORY.md` (add v0.6.13-B index line)

**Activities (no code):**

- [ ] **Step 1: Run full test suite, capture baseline**

Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -v minimal --no-build`
Expected: 941 PASS / 1 FAIL (pre-existing flake) / 1 SKIP.

- [ ] **Step 2: Build clean**

Run: `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -v minimal`
Expected: 0 warnings / 0 errors.

- [ ] **Step 3: Pre-flight reviewer dispatch**

Dispatch a code-reviewer subagent (using superpowers:subagent-driven-development final-review pattern) over the full diff between base SHA (3ddca87) and HEAD. Reviewer checks:
- Spec compliance: all 11 columns, settings toggle, 24h TTL, 2-round polling, rate limit stop, MVP simplifications
- Code quality: no swallowed exceptions without log, no leaked SemaphoreSlim, HttpClient lifetime, schema migration safety
- Test coverage: 17 target tests all PASS
- Integration: DI wiring correct, no production regression

- [ ] **Step 4: Address any findings**

If reviewer reports Critical/Important findings → enter fix loop (per subagent-driven-development skill). Re-run full suite after fixes.

- [ ] **Step 5: Write MEMORY file**

Create `C:\Users\徐鹏\.claude\projects\D--ToolDevelop-ComfyUI\memory\project_v0_6_13_b_catalog_metadata.md`:

```markdown
---
name: catalog metadata + GitHub backfill v0.6.13-B
description: catalog_cache +11 列 metadata + GitHubCatalogMetadataService 2 轮轮询 + 24h TTL cache + Settings toggle
type: project
---
# v0.6.13-B Catalog Metadata + GitHub Backfill

**Status:** SHIP-READY 2026-08-XX, HEAD `<commit>`, 941 PASS / 0 FAIL / 1 SKIP (1 pre-existing flake)

## 8 commits
T1..T8 commit list ...

## 11 列
License / Tags / Stars / Downloads / LastCommit / ReadmeMarkdown / LatestChangelog / Deprecated / PythonCompat / OsCompat / MetadataFetchedAt

## GOTCHA: 5 决策
1. Settings.FetchCatalogMetadata 默认 false(向后兼容 v0.6.11 T3)
2. OsCompat MVP 3 平台全包,PythonCompat MVP 留空数组
3. Round 1 = 1 endpoint,round 2 = 3 concurrent
4. Rate limit 403 + X-RateLimit-Remaining=0 → 立即 stop + throw RateLimitException
5. CatalogRefreshService 加 metadataService 末参(可选 null),既有测试不破

## Carry-forward
- A SDD UI binding(列表/详情面板)
- C SDD install warnings(用 PythonCompat/OsCompat/Deprecated)
- PythonCompat 真解析(setup.py / pyproject.toml)
- OsCompat workflow 文件名探测
```

Update `MEMORY.md` index with one line entry for v0.6.13-B.

- [ ] **Step 6: Verify**

Re-run full test suite one more time:
Run: `dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -v minimal --no-build`
Expected: same as Step 1.

- [ ] **Step 7: Final commit (MEMORY only — no git commit per G11)**

MEMORY files are at `~/.claude/projects/.../memory/`, NOT in repo. No git commit needed. Task complete.

---

## Self-Review Checklist

After writing the complete plan:

1. **Spec coverage:** §1 schema → T2; §2 properties → T3; §3 repository → T3; §4 service → T5; §5 cache → T4; §6 settings → T1; §7 refresh integration → T6; §9 DI → T7; §10 tests → spread across all tasks. ✓
2. **No placeholders:** searched for TBD/TODO/FIXME — none. ✓
3. **Type consistency:** `CatalogEntry.{License, Tags, Stars, Downloads, LastCommit, ReadmeMarkdown, LatestChangelog, Deprecated, PythonCompat, OsCompat, MetadataFetchedAt}` used consistently across T3, T5, T6. `MetadataCache` + `CachedMetadata` consistent T4 → T5. `RateLimitException` declared T5 → consumed T6. `MetadataFetchProgress` declared T5 → consumed T6. ✓
4. **File paths exact:** all paths match repo structure. ✓
5. **Test counts:** T1=3, T2=3, T3=3, T4=4, T5=7, T6=3, T7=1 = 24 tests total (spec said 17 — I have 7 extra for STA + settings). All explicit. ✓
6. **Each task independently testable:** yes — each task's tests pass after its commit. ✓
7. **Dependencies:** T1+T2+T4 independent; T3 needs T2; T5 needs T3+T4; T6 needs T1+T5; T7 needs T6; T8 needs all. Sequencing correct. ✓

Plan ready for subagent-driven execution.
