# Move All Persisted Data to Local Project Directory

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task.

**Goal:** Move all persistent state (settings, state.db, caches) from `%APPDATA%/ComfyUI-Manager/` to `<projectRoot>/.manager/` so a single folder backup captures everything.

**Architecture:** New `LocalDataPaths` helper exposes typed paths derived from `projectRoot`. New `LocalDataMigrationService` runs once on first launch — if `.manager/` is empty AND `%APPDATA%/ComfyUI-Manager/` has files, copy them over + log INFO via AppLogger (idempotent). Two refactor patterns in existing code: (1) classes that hard-code `SpecialFolder.ApplicationData` take a `LocalDataPaths` dep via DI; (2) classes that already take `appDataDir` ctor param rename to `localDataDir` (semantic flip — same string, different meaning). `App.xaml.cs` resolves `localDataDir = Path.Combine(projectRoot, ".manager")` once and wires it through DI.

**Tech Stack:** .NET 8 / WPF / C# 12 / SQLite / xUnit

**Spec:** N/A — bounded refactor of existing code (no new spec doc).

## Global Constraints

- 7 production files refactored, 2 new files added — all under `src-wpf/ComfyUI.Manager/`
- New folder `<projectRoot>/.manager/` — add to `.gitignore`
- Migration: idempotent, runs once on startup, logs INFO via `AppLogger.Info("data-migration", ...)`
- After migration, **leave old `%APPDATA%/ComfyUI-Manager/` files in place** (less destructive; user can clean up manually)
- Exempt: `CatalogCacheStore` (already local at `<AppBaseDir>/data/catalog-cache.db`); `BrowserLauncher` (`LocalApplicationData` is for browser profile isolation, not project data)
- Tests must pass: full suite green (currently ~1261 PASS / 2 FAIL pre-existing flaky / 1 SKIP)
- Staging rebuild after tests pass

## Files to Touch

### New files

| Path | Purpose |
|------|---------|
| `src-wpf/ComfyUI.Manager/Infrastructure/LocalDataPaths.cs` | Single source of truth for all local data paths |
| `src-wpf/ComfyUI.Manager/Infrastructure/LocalDataMigrationService.cs` | One-time copy from %APPDATA% → `.manager/` |
| `tests-wpf/ComfyUI.Manager.Tests/Infrastructure/LocalDataMigrationServiceTests.cs` | Migration tests |

### Refactored production files (7)

| Path | Pattern |
|------|---------|
| `Data/SettingsRepository.cs:39` | Hard-codes `ApplicationData` → take `LocalDataPaths` ctor dep |
| `Data/SqliteConnectionFactory.cs:48` | Hard-codes `ApplicationData` → take `LocalDataPaths` ctor dep |
| `Data/BaseEnvProfileLoader.cs` | Already takes `appDataDir` → rename to `localDataDir` |
| `Data/PyTorchVersionCatalogCache.cs` | Already takes `appDataDir` → rename to `localDataDir` |
| `Data/PyTorchVersionCache.cs` | Already takes `appDataDir` → rename to `localDataDir` |
| `Services/GitHubReleaseService.cs:98` | Hard-codes `ApplicationData` → take `LocalDataPaths` ctor dep |
| `Services/MetadataCache.cs:34` | Hard-codes `ApplicationData` → take `LocalDataPaths` ctor dep |

### Wiring + housekeeping

| Path | Change |
|------|--------|
| `App.xaml.cs` (around line 258-289) | Replace `appDataDir` resolution with `LocalDataPaths` instantiation + `LocalDataMigrationService.RunIfNeeded()` call (before DI wires the path-aware services) |
| `.gitignore` | Add `.manager/` |
| All test files that mock `appDataDir` | Update to use temp dir paths (find with grep) |

## Design Details

### `LocalDataPaths`

```csharp
namespace ComfyUI.Manager.Infrastructure;

public sealed class LocalDataPaths
{
    public string Directory { get; }
    public string SettingsFile => Path.Combine(Directory, "settings.json");
    public string StateDbFile => Path.Combine(Directory, "state.db");
    public string PyTorchCatalogCacheFile => Path.Combine(Directory, "pytorch_catalog_cache.json");
    public string PyTorchVersionsCacheFile => Path.Combine(Directory, "pytorch_versions_cache.json");
    public string ReleaseCacheFile => Path.Combine(Directory, "release_cache.json");
    public string CatalogMetadataCacheFile => Path.Combine(Directory, "catalog_metadata_cache.json");
    public string BaseEnvProfilesFile => Path.Combine(Directory, "base_env_profiles.json");

    public LocalDataPaths(string projectRoot)
    {
        Directory = Path.Combine(projectRoot, ".manager");
        Directory.CreateDirectory(Directory);  // ensure exists
    }
}
```

### `LocalDataMigrationService`

```csharp
namespace ComfyUI.Manager.Infrastructure;

/// <summary>
/// One-time migration from %APPDATA%/ComfyUI-Manager/ to &lt;projectRoot&gt;/.manager/.
/// Idempotent — only migrates if .manager/ is empty and old dir has files.
/// </summary>
public sealed class LocalDataMigrationService
{
    private readonly LocalDataPaths _paths;
    private readonly AppLogger _logger;

    public LocalDataMigrationService(LocalDataPaths paths, AppLogger? logger = null)
    {
        _paths = paths;
        _logger = logger;
    }

    /// <summary>Returns true if migration ran (files were copied).</summary>
    public bool RunIfNeeded()
    {
        var oldDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ComfyUI-Manager");

        if (!Directory.Exists(oldDir)) return false;
        // Already migrated (or user already populated .manager/) — skip
        if (Directory.EnumerateFileSystemEntries(_paths.Directory).Any()) return false;

        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(oldDir))
        {
            var dest = Path.Combine(_paths.Directory, Path.GetFileName(file));
            File.Copy(file, dest, overwrite: false);
            copied++;
        }

        _logger?.Info("data-migration",
            $"Migrated {copied} file(s) from {oldDir} → {_paths.Directory}");
        return copied > 0;
    }
}
```

### `App.xaml.cs` wiring change

Currently (around lines 258-289):
```csharp
var appDataDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    "ComfyUI-Manager");
Directory.CreateDirectory(appDataDir);
// ... pass appDataDir to BaseEnvProfileLoader, PyTorchVersionCache, PyTorchVersionCatalogCache, etc.
```

Replace with:
```csharp
var localPaths = new LocalDataPaths(projectRoot);
new LocalDataMigrationService(localPaths, logger).RunIfNeeded();
// ... pass localPaths to all services
```

### SettingsRepository refactor

Before:
```csharp
private static string FilePath => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    "ComfyUI-Manager", "settings.json");
```

After:
```csharp
private readonly LocalDataPaths _paths;
public SettingsRepository(LocalDataPaths paths) { _paths = paths; }
private string FilePath => _paths.SettingsFile;
```

(All static usages → instance methods/fields.)

### SqliteConnectionFactory refactor

Before:
```csharp
private static string DbPath => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    "ComfyUI-Manager", "state.db");
```

After:
```csharp
private readonly LocalDataPaths _paths;
public SqliteConnectionFactory(LocalDataPaths paths) { _paths = paths; }
public string DbPath => _paths.StateDbFile;
```

### Ctor param rename (3 classes)

Before:
```csharp
public BaseEnvProfileLoader(string projectRoot, string appDataDir, HttpClient http)
public PyTorchVersionCache(string appDataDir)
public PyTorchVersionCatalogCache(string appDataDir)
```

After:
```csharp
public BaseEnvProfileLoader(string projectRoot, string localDataDir, HttpClient http)
public PyTorchVersionCache(string localDataDir)
public PyTorchVersionCatalogCache(string localDataDir)
```

(Rename the parameter name throughout the file — string value stays the same.)

### GitHubReleaseService + MetadataCache refactor

Before: hard-code `SpecialFolder.ApplicationData`
After: take `LocalDataPaths` ctor dep, use `_paths.ReleaseCacheFile` / `_paths.CatalogMetadataCacheFile`

## Tests

### `LocalDataMigrationServiceTests` (new)

1. `RunIfNeeded_NoOldDir_ReturnsFalse` — fresh machine, no %APPDATA% dir, no exception
2. `RunIfNeeded_OldDirHasFiles_NewDirEmpty_CopiesAndReturnsTrue`
3. `RunIfNeeded_NewDirAlreadyHasFiles_SkipsAndReturnsFalse` (idempotent)
4. `RunIfNeeded_BothDirsEmpty_ReturnsFalse`
5. `RunIfNeeded_OldDirHasSubdirs_OnlyCopiesFiles`

### Updated existing tests

Grep for `appDataDir` in tests and update paths to use temp dirs. Tests that instantiated these classes with `appDataDir` will need to switch to `localDataDir` (or `LocalDataPaths` instance).

## Verification

1. `dotnet build` — no errors
2. `dotnet test tests-wpf/ComfyUI.Manager.Tests` — full suite green (~1261 PASS / 2 FAIL pre-existing / 1 SKIP, the 2 FAIL are pre-existing flaky)
3. `dotnet publish src-wpf/ComfyUI.Manager -c Release -r win-x64 --self-contained -p:PublishSingleFile=false -o "release/staging/ComfyUI Manager"`
4. GUI smoke (desktop, deferred to user):
   - Launch staging
   - Verify `<projectRoot>/.manager/` is created on first launch
   - If old `%APPDATA%/ComfyUI-Manager/` has files: verify they're moved (one INFO log line in `Logs/`)
   - Verify settings persist across restarts
   - Verify env-list / catalog work normally

## Out of Scope

- Cleanup of old `%APPDATA%/ComfyUI-Manager/` files (user can delete manually)
- UI changes (no settings panel field for data location — keep simple)
- Migration of any files in `Logs/` (already local, no change)
- `CatalogCacheStore` refactor (already local)
- `BrowserLauncher.cs:77` (LocalApplicationData is browser profile isolation)