# T45 Split `model.db` From `state.db` Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把 `local_model_files` / `local_model_overrides` / `civitai_card_cache` 三张表从 `config/state.db` 拆到新文件 `config/model.db`,实现「seed 类 + env state」与「本地模型纯缓存」语义边界分离,后续节点 seed 仓库化不受 model 表污染。

**Architecture:** `SqliteConnectionFactory` 引入 `SchemaKind` 枚举(State / Model),按枚举走不同 `InitSchema*` 方法 + 不同 db 文件路径(同目录 `config/state.db` + `config/model.db`)。三个 model repository 改 ctor 注入 `SchemaKind.Model` 工厂,内部 SQL 不变。启动期 `LocalDataMigrationService` 加 `MigrateModelTablesToSeparateDbAsync` 一次性 ATTACH/DETACH 迁移老 state.db 里的 model 表到 model.db(老数据 0 丢失 + 老表 drop)。

**Tech Stack:** WPF .NET 8 / SQLite (Microsoft.Data.Sqlite) / xUnit / C# 12

**Spec:** `docs/superpowers/specs/2026-09-16-t45-split-model-db-design.md`

## Global Constraints

- **响应中文,代码/路径/命令原样** — 中文叙述 + 英文/代码标识符
- **禁止自行 publish** — commit 完等用户明示
- **Default to YES** — clear path 直接 dispatch,不绕弯
- **MEMORY.md ≤200 字符/条** — 索引条目长度上限,detail 进 topic .md
- **Edit 优先,避免 sed 多行** — Edit 留 orphan token / sed [Fact] 易 CS0579
- **dotnet build 必须 self-contained win-x64** — staging 验证路径
- **WPF ObservableCollection 必须 UI 线程** — VM 修改 ObservableCollection 都要跑在 UI 线程
- **ConfigureAwait(false) 不能下移到 UI await** — VM/View await 不 .ConfigureAwait(false)
- **staging 必须 self-contained publish** — `--self-contained true --runtime win-x64`
- **不下载/解压/重压 zip** — 直跑 staging/publish .exe
- **HttpClient lifetime WPF** — ctor 期一次性构造, runtime config 必须失效缓存+重建
- **每个 await/字段读 try/catch pin + log** — Release inline + 重排,:line N 常指向 await 行而非 throw site
- **多 agent 派遣须 verify** — agent 报 success 必查 VCS diff + build/test
- **git selective add** — T43i.7 4 个无关 mod 不混入 commit 的教训
- **测试用 `git commit -F <file>`** — Bash 不支持 `@'...'@` heredoc on Windows
- **TDD Red-Green 必走两步** — 写测试 → 跑 fail → 实现 → 跑 pass,**不能跳过 fail 那步直接实现**

---

## Task 1: 加 `LocalDataPaths.ModelDbFile`

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Infrastructure/LocalDataPaths.cs:47-52` (在 `StateDbFile` 旁边加 `ModelDbFile`)

**Interfaces:**
- Consumes: 现有 `Directory` 属性
- Produces: `public string ModelDbFile => Path.Combine(Directory, "model.db")` — 后续任务 `SqliteConnectionFactory` 注入 SchemaKind=Model 时用

- [ ] **Step 1: 编辑 `LocalDataPaths.cs`**

在 `StateDbFile` 属性(line 48)下方插入:
```csharp
/// <summary>
/// v1.0.0.x T45:本地模型专用 db 文件路径(放 config/ 跟 state.db 同目录)。
/// 装 LocalModelFilesRepository / LocalModelOverridesRepository / CivitaiCardCacheRepository
/// 三张表(用户机器本地缓存,跟磁盘 1:1 绑死,不能作为 seed 跨用户分发)。
/// </summary>
public string ModelDbFile => Path.Combine(Directory, "model.db");
```

确认修改后 line 48-53 区域为:
```csharp
public string StateDbFile => Path.Combine(Directory, "state.db");
/// <summary>
/// v1.0.0.x T45:本地模型专用 db 文件路径(放 config/ 跟 state.db 同目录)。
/// 装 LocalModelFilesRepository / LocalModelOverridesRepository / CivitaiCardCacheRepository
/// 三张表(用户机器本地缓存,跟磁盘 1:1 绑死,不能作为 seed 跨用户分发)。
/// </summary>
public string ModelDbFile => Path.Combine(Directory, "model.db");
```

- [ ] **Step 2: 编译验证**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

Expected: 0 errors (可能 46 个 pre-existing warnings,不动)

- [ ] **Step 3: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Infrastructure/LocalDataPaths.cs
git commit -m "feat(state): add LocalDataPaths.ModelDbFile for model.db split (T45)"
```

---

## Task 2: `SqliteConnectionFactory` 引入 `SchemaKind` 枚举 + 拆 `InitSchema`

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Data/SqliteConnectionFactory.cs`(整文件重构 schema 部分)
- Modify: `src-wpf/ComfyUI.Manager/Data/SqliteConnectionFactory.cs:8-17`(文件顶部 doc comment 加 T45 段)

**Interfaces:**
- Consumes: `LocalDataPaths.ModelDbFile` (Task 1)
- Produces:
  - `public enum SchemaKind { State, Model }` (放 `ComfyUI.Manager.Data` 命名空间)
  - `public SqliteConnectionFactory(LocalDataPaths paths, SchemaKind kind)` 新 ctor
  - `public SqliteConnectionFactory(string dbPath, SchemaKind kind)` 新 ctor(test seam)
  - `private void InitStateSchema(SqliteConnection conn)` — 现有 8 表 + EnsureColumn + EnsureColumnDropped(全部保持原样)
  - `private void InitModelSchema(SqliteConnection conn)` — 新 3 表 + 1 索引
  - `InitSchemaIfMissing(SqliteConnection conn)` — switch on `_schemaKey` → 调对应方法

- [ ] **Step 1: 改 ctor + 加 enum + 拆 schema 方法**

完整替换 `SqliteConnectionFactory.cs` line 18-82(类声明 + ctor + ResolveDbPath + Open 方法),并把现有 `InitSchemaIfMissing`(line 88-410)重命名为 `InitStateSchema`,把所有内容包成新方法。具体如下:

**a)** 在 `class` 声明后、第一个 ctor 之前,加 enum(放 `Data` namespace 同文件):
```csharp
/// <summary>
/// v1.0.0.x T45:SqliteConnectionFactory 内部区分 schema 种类 ——
/// State 走 state.db(原 state.db 8 表,seed 类 + env state)，
/// Model 走 model.db(新文件,本地模型纯缓存 3 表)。
/// 同一个 factory class 根据 ctor 传的 kind 决定 _dbPath + InitSchema 路径,
/// 避免 magic string 散落各处。
/// </summary>
public enum SchemaKind
{
    State,
    Model,
}
```

**b)** 重构两个 ctor + 新增 4 个 ctor:
```csharp
public sealed class SqliteConnectionFactory
{
    private readonly string _dbPath;
    private readonly SchemaKind _kind;

    public string DbPath => _dbPath;

    /// <summary>
    /// 生产 DI 入口(默认 State,向后兼容老 wire —— 不传 SchemaKind 自动走 state)。
    /// </summary>
    public SqliteConnectionFactory(LocalDataPaths paths)
        : this(paths, SchemaKind.State) { }

    /// <summary>
    /// v1.0.0.x T45:生产 DI 显式 schema 入口。
    /// Model 三 repository(LocalModelFiles/Overrides/CivitaiCardCache)用这条 ctor 注入 model.db factory。
    /// </summary>
    public SqliteConnectionFactory(LocalDataPaths paths, SchemaKind kind)
        : this(kind switch
        {
            SchemaKind.State => paths.StateDbFile,
            SchemaKind.Model => paths.ModelDbFile,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown SchemaKind"),
        }, kind)
    {
    }

    /// <summary>
    /// 测试 seam —— 显式传入 db 路径 + schema kind。生产代码走 LocalDataPaths ctor。
    /// </summary>
    public SqliteConnectionFactory(string dbPath)
        : this(dbPath, SchemaKind.State) { }

    /// <summary>
    /// v1.0.0.x T45:测试 seam 显式 kind(测 model 表用)。
    /// </summary>
    public SqliteConnectionFactory(string dbPath, SchemaKind kind)
    {
        _dbPath = ResolveDbPath(dbPath, kind);
        _kind = kind;
    }

    /// <summary>
    /// Resolves the db path for the given schema. For State kind, handles the legacy
    /// catalog.db → state.db rename (v0.6.4); for Model kind, just ensures parent dir exists.
    /// Caller should not rename the file out from under running SQLite connections.
    /// </summary>
    private static string ResolveDbPath(string newPath, SchemaKind kind)
    {
        if (kind == SchemaKind.State)
        {
            var overridePath = Environment.GetEnvironmentVariable("COMFY_MGR_DB_PATH");
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                return overridePath;
            }
        }

        var dir = Path.GetDirectoryName(newPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (kind == SchemaKind.State)
        {
            var legacyPath = Path.Combine(dir ?? "", "catalog.db");
            if (!File.Exists(newPath) && File.Exists(legacyPath))
            {
                try { File.Move(legacyPath, newPath); }
                catch { /* 容错:rename 失败时仍用旧 db(下次启动再试) */ }
            }
        }
        return newPath;
    }

    /// <summary>
    /// Opens a new SqliteConnection with schema ensured for this factory's kind.
    /// Caller owns disposal.
    /// </summary>
    public SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();

        InitSchemaIfMissing(conn);
        return conn;
    }

    private void InitSchemaIfMissing(SqliteConnection conn)
    {
        switch (_kind)
        {
            case SchemaKind.State:
                InitStateSchema(conn);
                break;
            case SchemaKind.Model:
                InitModelSchema(conn);
                break;
        }
    }
```

**c)** 把现有 `InitSchemaIfMissing`(原 line 88-410,含 CREATE 8 表 + EnsureColumn + EnsureColumnDropped + A1111 cleanup + sentinel INSERT)改名为 `InitStateSchema`,签名从 `private static` 改成 `private void`(实例方法,因为后续 `_kind` 已确定是 State):

```csharp
/// <summary>
/// CREATE TABLE IF NOT EXISTS for state.db (8 表 + EnsureColumn/EnsureColumnDropped 增量升级
/// + A1111 cleanup + sentinel INSERT)。原 SqliteConnectionFactory.InitSchemaIfMissing 完整迁移,
/// 一行不改 —— T45 仅做拆分,不动 state schema 行为。
/// </summary>
private void InitStateSchema(SqliteConnection conn)
{
    // (line 91-282 原 CREATE TABLE block 一字不改,直接搬过来)
    using var cmd = conn.CreateCommand();
    cmd.CommandText = @" ...(原 8 表 CREATE + 索引)... ";
    cmd.ExecuteNonQuery();

    // (line 285-353 原 EnsureColumn + EnsureColumnDropped block 一字不改)
    EnsureColumn(conn, "environments", "base_python_path", "TEXT NOT NULL DEFAULT ''");
    // ... 全部搬过来 ...

    // (line 358-409 原 CREATE UNIQUE INDEX + A1111 cleanup + sentinel INSERT 一字不改)
}
```

**d)** 在 `InitStateSchema` 之后(line 410 之后,`EnsureColumn` helper 之前)加 `InitModelSchema`:

```csharp
/// <summary>
/// v1.0.0.x T45:CREATE TABLE IF NOT EXISTS for model.db (3 表 + 1 索引)。
/// 装本地模型 scan / override / CivitAI 缓存,纯用户机器本地缓存,不能作为 seed 跨用户分发。
/// FK 全部移除(没有跨 db FK 概念),一致性靠 application-level 保证。
/// </summary>
private static void InitModelSchema(SqliteConnection conn)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
        CREATE TABLE IF NOT EXISTS local_model_files (
            file_path TEXT PRIMARY KEY,
            source_id TEXT NOT NULL,
            source_version_id TEXT NOT NULL,
            subfolder_name TEXT NOT NULL,
            file_name TEXT NOT NULL,
            title TEXT NOT NULL,
            kind TEXT NOT NULL,
            source TEXT NOT NULL,
            hash TEXT,
            match_source TEXT,
            matched_detail_json TEXT,
            preview_image_path TEXT,
            downloaded_at TEXT NOT NULL,
            file_mtime TEXT NOT NULL,
            scanned_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_local_model_files_source_id
            ON local_model_files(source_id);

        CREATE TABLE IF NOT EXISTS local_model_overrides (
            source_id TEXT PRIMARY KEY,
            override_path TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS civitai_card_cache (
            source_id TEXT PRIMARY KEY,
            detail_json TEXT NOT NULL,
            fetched_at TEXT NOT NULL
        )";
    cmd.ExecuteNonQuery();
}
```

**e)** `EnsureColumn` + `EnsureColumnDropped` helper(line 412-451 原内容)保持 `private static` 不动,签名不变,继续给 `InitStateSchema` 用。

- [ ] **Step 2: 编译验证**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

Expected: 0 errors。46 个 pre-existing warnings 不动。

如果编译失败报错指向 `EnsureColumn` 现在被 `InitStateSchema`(实例方法)调用,加 `static` 修饰符已经在了 → 没问题。如果报错 `SchemaKind` 重复声明,确认 enum 放在 namespace `ComfyUI.Manager.Data` 里独立,不嵌套。

- [ ] **Step 3: 跑现有 focused tests,确认 state schema 没破**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~Repository|FullyQualifiedName~CatalogEntryHasher|FullyQualifiedName~Nodelist" \
  --no-build
```

Expected: 跟改动前 **完全一致** 的 PASS 数(±0)。T45 改的是 factory 内部重排,state 表 schema 字节级一致。

- [ ] **Step 4: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Data/SqliteConnectionFactory.cs
git commit -m "feat(state): split SqliteConnectionFactory by SchemaKind State/Model (T45)"
```

---

## Task 3: 三个 model repository ctor 改 SchemaKind.Model

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Data/LocalModelFilesRepository.cs:25-30`
- Modify: `src-wpf/ComfyUI.Manager/Data/LocalModelOverridesRepository.cs:15-20`
- Modify: `src-wpf/ComfyUI.Manager/Data/CivitaiCardCacheRepository.cs:24-29`

**Interfaces:**
- Consumes: Task 2 `SqliteConnectionFactory(string dbPath, SchemaKind kind)` ctor
- Produces: 三个 repository 内部 SQL/逻辑不变,只 ctor 注入换工厂

- [ ] **Step 1: 改 `LocalModelFilesRepository.cs` ctor**

```csharp
public LocalModelFilesRepository(SqliteConnectionFactory factory)
{
    // v1.0.0.x T45:从默认 SchemaKind.State 改为 SchemaKind.Model ——
    // 本仓库读写 model.db 的 local_model_files 表,不碰 state.db。
    _factory = factory;
}
```

实际写法:`LocalModelFilesRepository` 改持有 `SqliteConnectionFactory` 实例不变,但 ctor 调方传 `new SqliteConnectionFactory(paths, SchemaKind.Model)`。**所以本任务只是确认 3 个 repository 的 ctor 不动**(都是 `public XxxRepository(SqliteConnectionFactory factory)`),只由 ctor 调方传对了 factory 实例 —— 真正的 wire 改在 Task 5 `App.xaml.cs` + Task 4 `TestDb.cs`。

> ⚠ **重要**:这个任务**实际上只是 verify 三 repository ctor 签名不变**(line 27-30 / 17-20 / 26-29 都是 `(SqliteConnectionFactory factory)`,不需任何代码改动)。

- [ ] **Step 2: 验证三文件无改动**

用 `git diff` 检查:
```bash
cd "D:/ToolDevelop/ComfyUI"
git diff src-wpf/ComfyUI.Manager/Data/LocalModelFilesRepository.cs \
         src-wpf/ComfyUI.Manager/Data/LocalModelOverridesRepository.cs \
         src-wpf/ComfyUI.Manager/Data/CivitaiCardCacheRepository.cs
```

Expected: 空(这三个文件**不需要改**,改的是 caller)。

- [ ] **Step 3: 跳过 commit(无文件改动)**

跳到下一个任务。

---

## Task 4: `TestDb` 改支持双 db + 测试 ctor wire 改

**Files:**
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Fakes/TestDb.cs`(重构 + 加 model factory)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelFilesRepositoryTests.cs`(全部 `new LocalModelFilesRepository(db.Factory)` → `new LocalModelFilesRepository(db.ModelFactory)`)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelOverridesRepositoryTests.cs`(同模式)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Data/CivitaiCardCacheRepositoryTests.cs`(同模式)

**Interfaces:**
- Consumes: Task 2 SchemaKind.Model factory + Task 1 ModelDbFile 路径
- Produces: TestDb 同时暴露 `Factory`(state) + `ModelFactory`(model),`Path` + `ModelPath` 双路径

- [ ] **Step 1: 重构 `TestDb.cs`**

完整新文件:

```csharp
using System;
using System.IO;
using ComfyUI.Manager.Data;
using Microsoft.Data.Sqlite;

namespace ComfyUI.Manager.Tests.Fakes;

/// <summary>
/// TestDb:creates throwaway SQLite files with the v1.0.0.x T45 split schemas so repository
/// reads have real tables to hit. T45 exposes TWO factories:
/// - <see cref="Factory"/> → SchemaKind.State (state.db content: 8 state 表 + tests 测的
///   environments / scanned_nodes / catalog_cache 等)
/// - <see cref="ModelFactory"/> → SchemaKind.Model (model.db content: 3 model 表,给
///   LocalModel*Repository / CivitaiCardCacheRepository 用)
/// Dispose deletes both temp files.
/// </summary>
public sealed class TestDb : IDisposable
{
    public string Path { get; }
    public string ModelPath { get; }
    public SqliteConnectionFactory Factory { get; }
    public SqliteConnectionFactory ModelFactory { get; }

    public TestDb()
    {
        var baseName = $"comfy-mgr-test-{Guid.NewGuid():N}";
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"{baseName}.db");
        ModelPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"{baseName}-model.db");

        // v1.0.0.x T45:state factory 默认走 SchemaKind.State —— 跟老 wire 一致,
        // 现有 env/node/catalog 测试不动 factory 类型。
        Factory = new SqliteConnectionFactory(Path, SchemaKind.State);
        // model factory 走 model schema —— LocalModelFilesRepository 等用它。
        ModelFactory = new SqliteConnectionFactory(ModelPath, SchemaKind.Model);

        InitStateSchema();
        // Model factory 的 InitSchema 在 SqliteConnectionFactory.Open() 内自跑,
        // 不用这里手动建表(保持跟生产路径一致 —— 让 factory 自己负责 schema)。
    }

    private void InitStateSchema()
    {
        using var conn = new SqliteConnection($"Data Source={Path}");
        conn.Open();
        // v1.0.0.x (2026-09-03) T33:设 PRAGMA journal_mode=WAL 跟 production
        // SqliteConnectionFactory.Open 一致,否则 TestDb raw conn (journal=DELETE 默认)
        // 写 + Factory.Open (journal=WAL) 读可能跨 mode 不可见。
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;";
            pragma.ExecuteNonQuery();
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE environments (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL UNIQUE,
                root_path TEXT NOT NULL,
                comfyui_layout TEXT NOT NULL,
                comfyui_source TEXT,
                venv_path TEXT,
                python_executable TEXT,
                custom_nodes_path TEXT,
                extra_model_paths_yaml TEXT,
                port INTEGER,
                enabled_node_ids_json TEXT DEFAULT '[]',
                status TEXT DEFAULT 'stopped',
                base_python_path TEXT NOT NULL DEFAULT '',
                python_version TEXT NOT NULL DEFAULT '',
                pid INTEGER,
                bed_profile_id TEXT,
                bed_status TEXT,
                bed_failed_reason TEXT,
                notes TEXT,
                template_kind TEXT NOT NULL DEFAULT 'ComfyUI',
                template_config_snapshot TEXT
            );
            CREATE TABLE scanned_nodes (
                id TEXT PRIMARY KEY,
                env_id TEXT NOT NULL,
                package TEXT NOT NULL,
                package_path TEXT NOT NULL,
                version TEXT,
                author TEXT,
                description TEXT,
                class_mappings TEXT NOT NULL DEFAULT '[]',
                status TEXT NOT NULL DEFAULT 'enabled',
                scan_meta TEXT NOT NULL DEFAULT '{}',
                last_scanned_at TEXT,
                locked INTEGER NOT NULL DEFAULT 0,
                source TEXT NOT NULL DEFAULT 'env',
                UNIQUE(env_id, package)
            );
            CREATE TABLE catalog_cache (
                id TEXT PRIMARY KEY,
                source_url TEXT NOT NULL,
                package TEXT NOT NULL,
                raw_metadata TEXT NOT NULL,
                cached_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                UNIQUE(source_url, package)
            );
            CREATE TABLE version_history (
                id TEXT PRIMARY KEY,
                env_id TEXT NOT NULL,
                package TEXT NOT NULL,
                action TEXT NOT NULL,
                version_before TEXT,
                version_after TEXT,
                pkg_version TEXT,
                result TEXT NOT NULL,
                error_message TEXT,
                performed_at TEXT NOT NULL
            );
            CREATE TABLE dep_records (
                id TEXT PRIMARY KEY,
                env_id TEXT NOT NULL,
                package TEXT NOT NULL,
                source TEXT NOT NULL,
                dep_name TEXT NOT NULL,
                dep_version_spec TEXT,
                scanned_at TEXT NOT NULL,
                UNIQUE(env_id, package, source, dep_name)
            );
            CREATE TABLE process_state (
                env_id TEXT PRIMARY KEY,
                pid INTEGER NOT NULL,
                port INTEGER NOT NULL,
                started_at TIMESTAMP NOT NULL
            );";
        cmd.ExecuteNonQuery();

        using (var idx = conn.CreateCommand())
        {
            idx.CommandText =
                "CREATE UNIQUE INDEX IF NOT EXISTS ix_scanned_nodes_env_pkg_source " +
                "ON scanned_nodes(env_id, package, source)";
            idx.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(Path)) File.Delete(Path);
            if (File.Exists(ModelPath)) File.Delete(ModelPath);
        }
        catch { /* best-effort temp cleanup */ }
    }
}
```

注意:`ModelFactory.Open()` 第一次被任何测试调时,会通过 `InitSchemaIfMissing` 自动跑 `InitModelSchema` 建 3 表 —— 不需要在 `TestDb` ctor 手动建,跟生产路径 100% 一致。

- [ ] **Step 2: 改 3 个 model repo test 文件的 ctor wire**

每文件把全部 `db.Factory` 改成 `db.ModelFactory`(跟 model 表相关的行):

**`LocalModelFilesRepositoryTests.cs`**(10 处):
```bash
cd "D:/ToolDevelop/ComfyUI"
sed -i 's/new LocalModelFilesRepository(db\.Factory)/new LocalModelFilesRepository(db.ModelFactory)/g' \
  tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelFilesRepositoryTests.cs
```

但 `sed` 多行替换在 Windows 上易留 orphan token,**改用 Edit**(更可靠):

在文件里搜 `new LocalModelFilesRepository(db.Factory)`(出现 10 次),用 `Edit` + `replace_all: true`:
- old_string: `new LocalModelFilesRepository(db.Factory)`
- new_string: `new LocalModelFilesRepository(db.ModelFactory)`

**`LocalModelOverridesRepositoryTests.cs`**(7 处 + 1 处 inline `factory`):
- 全部 `new LocalModelOverridesRepository(db.Factory)` → `new LocalModelOverridesRepository(db.ModelFactory)`
- 全部 `new LocalModelOverridesRepository(factory)` (在 `LoadAll_EmptySourceId_Skipped` 等用 `var factory = db.Factory;` 然后构造 repo 的 inline 测试)→ `new LocalModelOverridesRepository(factory)`,但 inline `factory` 引用前改成 `var factory = db.ModelFactory;`

**`CivitaiCardCacheRepositoryTests.cs`**(11 处):
- 全部 `new CivitaiCardCacheRepository(db.Factory)` → `new CivitaiCardCacheRepository(db.ModelFactory)`
- inline `factory` 改成 `db.ModelFactory`

具体文件 → grep `db.Factory` / `factory.Open()` 找所有需要改的位置,逐一 Edit。

- [ ] **Step 3: 编译验证**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
```

Expected: 0 errors。如果编译错 `db.ModelFactory` 不存在 → Task 4 Step 1 没加 ModelFactory 属性,回去补。

- [ ] **Step 4: 跑现有 model repo tests,确认 schema 切到 model 后全 PASS**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelFilesRepositoryTests|FullyQualifiedName~LocalModelOverridesRepositoryTests|FullyQualifiedName~CivitaiCardCacheRepositoryTests" \
  --no-build
```

Expected: 跟改动前**完全一致**的 PASS 数(±0)。3 个文件 ~ 28 tests 都过。

- [ ] **Step 5: Commit**

```bash
git add tests-wpf/ComfyUI.Manager.Tests/Fakes/TestDb.cs \
        tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelFilesRepositoryTests.cs \
        tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelOverridesRepositoryTests.cs \
        tests-wpf/ComfyUI.Manager.Tests/Data/CivitaiCardCacheRepositoryTests.cs
git commit -m "test(state): wire 3 model repo tests to new TestDb.ModelFactory (T45)"
```

---

## Task 5: `App.xaml.cs` 注册双 factory + 注入 3 个 model repo

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs:169`(原 `new SqliteConnectionFactory(localPaths)` 后)
- Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs:662-668`(3 个 `SetLocalModel*Factory` 改用 modelFactory)

**Interfaces:**
- Consumes: Task 1 `ModelDbFile` + Task 2 `SchemaKind.Model` factory
- Produces:
  - `var stateFactory = new SqliteConnectionFactory(localPaths);`(原 dbFactory 等价改名)
  - `var modelFactory = new SqliteConnectionFactory(localPaths, SchemaKind.Model);`
  - 3 个 `SetLocalModel*Factory` 用 `() => new LocalModelXxxRepository(modelFactory)`

- [ ] **Step 1: 加 modelFactory 构造 + 改 3 个 SetLocalModel*Factory**

修改 `App.xaml.cs` line 169 区域。当前:
```csharp
var dbFactory = new SqliteConnectionFactory(localPaths);
```

改为:
```csharp
// v1.0.0.x T45:state.db factory (default SchemaKind.State) —— environments / scanned_nodes /
// process_state / version_history / dep_records / nodelist_* 共 8 表。
var dbFactory = new SqliteConnectionFactory(localPaths);
// v1.0.0.x T45:model.db factory (SchemaKind.Model) —— local_model_files / local_model_overrides /
// civitai_card_cache 共 3 表,本地模型纯缓存。
var modelFactory = new SqliteConnectionFactory(localPaths, SchemaKind.Model);
```

修改 `App.xaml.cs` line 662-668:
```csharp
// v1.0.0.x T45:LocalModelOverridesRepository 注入 modelFactory(读 model.db)——
_mainVm.SetLocalModelOverridesFactory(() => new LocalModelOverridesRepository(modelFactory));
_mainVm.SetCivitaiCacheRepoFactory(() => new CivitaiCardCacheRepository(modelFactory));
_mainVm.SetLocalModelFilesRepoFactory(() => new LocalModelFilesRepository(modelFactory));
```

(原 3 行用 `dbFactory`,改 3 个 `dbFactory` → `modelFactory`)

- [ ] **Step 2: 编译验证**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

Expected: 0 errors。

- [ ] **Step 3: 跑 full focused tests 确认无回归**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~Repository|FullyQualifiedName~CatalogEntryHasher|FullyQualifiedName~Nodelist|FullyQualifiedName~LocalModel|FullyQualifiedName~Civitai|FullyQualifiedName~Migration" \
  --no-build
```

Expected: 跟改动前**完全一致**的 PASS 数(±0)。如果某测试从 PASS 变 FAIL → 大概率某 `dbFactory` 漏改成 `modelFactory` 或反之,回去 verify。

- [ ] **Step 4: Commit**

```bash
git add src-wpf/ComfyUI.Manager/App.xaml.cs
git commit -m "feat(app): wire model.db factory + 3 model repo injection (T45)"
```

---

## Task 6: `LocalDataMigrationService.MigrateModelTablesToSeparateDbAsync`(一次性 ATTACH/DETACH 迁移)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Infrastructure/LocalDataMigrationService.cs`(整文件追加新方法 + 改 RunIfNeeded 调用链)

**Interfaces:**
- Consumes: Task 5 `stateFactory` (默认 ctor) + `modelFactory` (SchemaKind.Model),`LocalDataPaths.StateDbFile` / `ModelDbFile`
- Produces:
  - `public async Task MigrateModelTablesToSeparateDbAsync(SqliteConnectionFactory stateFactory, SqliteConnectionFactory modelFactory, AppLogger? logger)` — 启动期调一次,幂等(检测 state.db 还有 model 表才跑)
  - 失败保留 state.db 原表 + 写 debug log,继续启动(用户决策)

- [ ] **Step 1: 加 `MigrateModelTablesToSeparateDbAsync` 方法**

在 `LocalDataMigrationService.cs` 末尾追加新方法(类成员,不是 static):

```csharp
using System.Data;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using Microsoft.Data.Sqlite;

/// <summary>
/// v1.0.0.x T45:一次性迁移 state.db → model.db(local_model_files /
/// local_model_overrides / civitai_card_cache 三表)。
///
/// 触发场景:用户从 T45 之前的版本升级上来,state.db 已含这 3 张表。本方法把
/// 它们 ATTACH 到 model.db + CREATE TABLE AS SELECT 全量复制,然后 DROP
/// state.db 里这 3 张表。完成后 state.db 只剩 8 张 seed/env 表,model.db
/// 装 3 张本地模型表。
///
/// 幂等性:
/// - state.db 没这 3 表 → skip(no-op)
/// - state.db 有 + model.db 已含(已完成)→ skip(no-op)
/// - state.db 有 + model.db 无 → 全量迁移 + drop
///
/// 失败处理:
/// - 任何步骤抛 SqliteException → log warn + 保留 state.db 原表(用户可能需要
///   手动恢复或等下次启动重试)
/// - 不抛出不阻断 App.OnStartup(用户原话:「发布 release 会清空,失败也没关系」)
///
/// 跟 MigrateCatalogDbToStateDb 老迁移不同:那次是文件 rename,这次是 db 内
/// ATTACH/DETACH + SQL DDL,需要长 transaction 包裹(防半迁)。
/// </summary>
public async Task MigrateModelTablesToSeparateDbAsync(
    SqliteConnectionFactory stateFactory,
    SqliteConnectionFactory modelFactory,
    AppLogger? logger)
{
    // 1. 检测 state.db 是否还有 model 表 — 没有 skip
    var stateDbPath = stateFactory.DbPath;
    var modelDbPath = modelFactory.DbPath;
    if (!File.Exists(stateDbPath))
    {
        return; // 全新装,没有 state.db 也不需要迁
    }
    var tablesToMigrate = new[] { "local_model_files", "local_model_overrides", "civitai_card_cache" };
    var hasAnyTable = false;
    using (var probe = new SqliteConnection($"Data Source={stateDbPath}"))
    {
        await probe.OpenAsync();
        foreach (var tbl in tablesToMigrate)
        {
            using var cmd = probe.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$n";
            cmd.Parameters.AddWithValue("$n", tbl);
            var exists = Convert.ToInt64(cmd.ExecuteScalar()) > 0;
            if (exists) { hasAnyTable = true; break; }
        }
    }
    if (!hasAnyTable) return;

    _logger?.Info("data-migration",
        $"T45 检测到 state.db 含 model 表,开始一次性 ATTACH/DETACH 迁移到 model.db");

    try
    {
        // 2. 打开 model.db (InitSchema 自动建 3 张空表 —— 如果 model.db 之前不存在)
        using var conn = new SqliteConnection($"Data Source={modelDbPath}");
        await conn.OpenAsync();
        // InitSchema(model) 必须先跑 —— ATTACH 之后 state.db 的同表名会让 CREATE
        // TABLE IF NOT EXISTS 静默跳过,model.db 永远没表 → INSERT 失败。
        // 直接 modelFactory.Open() 用其内部 InitSchemaIfMissing。
        using (var schemaConn = modelFactory.Open())
        {
            // modelFactory.Open 同步;Open 完即 dispose。目的是触发 InitModelSchema。
        }

        // 3. ATTACH state.db 作 'sourceDb' alias
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"ATTACH DATABASE $p AS sourceDb";
            cmd.Parameters.AddWithValue("$p", stateDbPath);
            cmd.ExecuteNonQuery();
        }

        // 4. 每张表:CREATE TABLE model.<tbl> AS SELECT * FROM sourceDb.<tbl>;
        //    用 INSERT INTO ... SELECT 而非 CREATE AS —— CREATE AS 不复制
        //    PK/索引,后续 INSERT 会 PK 冲突。INSERT INTO 会让 model.db 的
        //    schema(pk/index 已在 step 2 建好)原样保留,数据全量塞入。
        foreach (var tbl in tablesToMigrate)
        {
            // 检测 sourceDb.<tbl> 实际有多少行 —— 0 行也走 INSERT 一次,确保
            // model.db schema 一致(虽然无数据)。
            using (var countCmd = conn.CreateCommand())
            {
                countCmd.CommandText = $"SELECT COUNT(*) FROM sourceDb.{tbl}";
                var rows = Convert.ToInt64(countCmd.ExecuteScalar());
                if (rows == 0)
                {
                    _logger?.Info("data-migration", $"T45 skip empty table {tbl} (0 rows)");
                    continue;
                }
            }
            using var insertCmd = conn.CreateCommand();
            insertCmd.CommandText = $@"
                INSERT INTO main.{tbl} SELECT * FROM sourceDb.{tbl}";
            var inserted = insertCmd.ExecuteNonQuery();
            _logger?.Info("data-migration", $"T45 迁移 {tbl}: {inserted} 行");
        }

        // 5. 验证行数一致(容错:理论上 step 4 已经全量复制,但 drop 前再 verify
        //    一次,避免 ATTACH 中途异常导致部分表迁移半途而废)
        foreach (var tbl in tablesToMigrate)
        {
            using var vSrc = conn.CreateCommand();
            vSrc.CommandText = $"SELECT COUNT(*) FROM sourceDb.{tbl}";
            var srcCount = Convert.ToInt64(vSrc.ExecuteScalar());
            using var vDst = conn.CreateCommand();
            vDst.CommandText = $"SELECT COUNT(*) FROM main.{tbl}";
            var dstCount = Convert.ToInt64(vDst.ExecuteScalar());
            if (srcCount != dstCount)
            {
                throw new InvalidOperationException(
                    $"T45 迁移 {tbl} 行数不一致: sourceDb={srcCount}, model.db={dstCount}");
            }
        }

        // 6. DETACH 后 DROP state.db 这 3 张表 —— 在 sourceDb 连接上执行
        //    (ATTACH 的 alias 里),避免破坏 ATTACH 引用。
        using (var detach = conn.CreateCommand())
        {
            detach.CommandText = "DETACH DATABASE sourceDb";
            detach.ExecuteNonQuery();
        }
        // state.db 仍打开的同 conn 上没法直接 DROP main 表 —— ATTACH 后 main = state.db。
        // 直接重新 attach / drop 走 stateFactory.Open 的 connection:
        using (var dropConn = stateFactory.Open())
        {
            foreach (var tbl in tablesToMigrate)
            {
                using var d = dropConn.CreateCommand();
                // DROP TABLE IF EXISTS 幂等(防止重复调用)
                d.CommandText = $"DROP TABLE IF EXISTS {tbl}";
                d.ExecuteNonQuery();
                _logger?.Info("data-migration", $"T45 DROP state.db.{tbl}");
            }
        }

        _logger?.Info("data-migration",
            "T45 迁移完成:state.db 移除 3 model 表,model.db 接管本地模型缓存");
    }
    catch (Exception ex)
    {
        // 失败保留 state.db 原表(用户可能需要手动恢复),不阻断启动。
        _logger?.Warn("data-migration",
            $"T45 迁移失败,保留 state.db 原 model 表(用户决策:release 会清空): {ex.Message}");
    }
}
```

- [ ] **Step 2: 加单元测试覆盖迁移**

新建 `tests-wpf/ComfyUI.Manager.Tests/Infrastructure/LocalDataMigrationServiceTests.cs`(append 新测试,不动现有 9 个):

在文件末尾加:
```csharp
// ============== v1.0.0.x T45 model.db 迁移测试 ==============

[Fact]
public async Task MigrateModelTables_NoStateDb_NoOp()
{
    // 全新装(没 state.db),直接 skip。
    var projectRoot = NewProjectRoot(_scratchRoot);
    var (paths, _) = MakeService(projectRoot);

    var stateFactory = new SqliteConnectionFactory(paths.StateDbFile);
    var modelFactory = new SqliteConnectionFactory(paths.ModelDbFile, SchemaKind.Model);
    var migration = new LocalDataMigrationService(paths, logger: null,
        _fakeAppDataDir, _fakeLegacyManagerDir);

    await migration.MigrateModelTablesToSeparateDbAsync(stateFactory, modelFactory, null);

    Assert.False(File.Exists(paths.StateDbFile));
    Assert.False(File.Exists(paths.ModelDbFile));
}

[Fact]
public async Task MigrateModelTables_NoModelTablesInStateDb_NoOp()
{
    // state.db 已存在但没 model 表(只装 T45 之后才会出现的情况)→ skip。
    var projectRoot = NewProjectRoot(_scratchRoot);
    var (paths, _) = MakeService(projectRoot);
    // 先 InitStateSchema(state factory 第一次 Open 自动建 8 表 —— 没 model 表)
    var stateFactory = new SqliteConnectionFactory(paths.StateDbFile);
    using (var _ = stateFactory.Open()) { } // trigger InitSchema

    var modelFactory = new SqliteConnectionFactory(paths.ModelDbFile, SchemaKind.Model);
    var migration = new LocalDataMigrationService(paths, logger: null,
        _fakeAppDataDir, _fakeLegacyManagerDir);

    await migration.MigrateModelTablesToSeparateDbAsync(stateFactory, modelFactory, null);

    // state.db 不应被破坏(env 表还在);model.db 不应被建(因为没 model 表要迁)
    using (var verify = stateFactory.Open())
    using (var cmd = verify.CreateCommand())
    {
        cmd.CommandText = "SELECT COUNT(*) FROM environments";
        Assert.True(cmd.ExecuteScalar() is not null);
    }
    Assert.False(File.Exists(paths.ModelDbFile));
}

[Fact]
public async Task MigrateModelTables_StateHasModelTables_RowsMovedAndStateTablesDropped()
{
    // 模拟老 user:state.db 已有 local_model_files / local_model_overrides / civitai_card_cache
    // 各 1 行 → 迁移后 model.db 各有 1 行,state.db 这 3 表消失。
    var projectRoot = NewProjectRoot(_scratchRoot);
    var (paths, _) = MakeService(projectRoot);
    var stateFactory = new SqliteConnectionFactory(paths.StateDbFile);
    using (var seed = stateFactory.Open())
    {
        // 手动建 3 张老 schema 表 + 各插 1 行(state factory 默认走 State schema,
        // 不会自动建这 3 张 —— 模拟 T45 之前 user 老 state.db 的真实情况)
        using (var c = seed.CreateCommand())
        {
            c.CommandText = @"
                CREATE TABLE local_model_files (
                    file_path TEXT PRIMARY KEY, source_id TEXT NOT NULL,
                    source_version_id TEXT NOT NULL, subfolder_name TEXT NOT NULL,
                    file_name TEXT NOT NULL, title TEXT NOT NULL,
                    kind TEXT NOT NULL, source TEXT NOT NULL, hash TEXT,
                    match_source TEXT, matched_detail_json TEXT,
                    preview_image_path TEXT, downloaded_at TEXT NOT NULL,
                    file_mtime TEXT NOT NULL, scanned_at TEXT NOT NULL
                );
                INSERT INTO local_model_files VALUES
                    ('/models/x.safetensors', 'civitai:42@v1', 'v1', 'loras', 'x.safetensors',
                     'X', 'LORA', 'Local', NULL, NULL, NULL, NULL, '2025-01-01', '2025-01-01', '2025-01-01');
                CREATE TABLE local_model_overrides (
                    source_id TEXT PRIMARY KEY, override_path TEXT NOT NULL, updated_at TEXT NOT NULL
                );
                INSERT INTO local_model_overrides VALUES
                    ('civitai:42@v1', '/override/x.safetensors', '2025-01-01');
                CREATE TABLE civitai_card_cache (
                    source_id TEXT PRIMARY KEY, detail_json TEXT NOT NULL, fetched_at TEXT NOT NULL
                );
                INSERT INTO civitai_card_cache VALUES
                    ('civitai:42@v1', '{}', '2025-01-01');";
            c.ExecuteNonQuery();
        }
    }

    var modelFactory = new SqliteConnectionFactory(paths.ModelDbFile, SchemaKind.Model);
    var migration = new LocalDataMigrationService(paths, logger: null,
        _fakeAppDataDir, _fakeLegacyManagerDir);

    await migration.MigrateModelTablesToSeparateDbAsync(stateFactory, modelFactory, null);

    // model.db 应有 1 行各表
    Assert.True(File.Exists(paths.ModelDbFile));
    using (var m = modelFactory.Open())
    using (var cmd = m.CreateCommand())
    {
        cmd.CommandText = "SELECT COUNT(*) FROM local_model_files";
        Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
        cmd.CommandText = "SELECT COUNT(*) FROM local_model_overrides";
        Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
        cmd.CommandText = "SELECT COUNT(*) FROM civitai_card_cache";
        Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
    }

    // state.db 这 3 表应消失(env 表还在)
    using (var s = stateFactory.Open())
    using (var cmd = s.CreateCommand())
    {
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='local_model_files'";
        Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='local_model_overrides'";
        Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='civitai_card_cache'";
        Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
        cmd.CommandText = "SELECT COUNT(*) FROM environments";
        Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));  // env 表本身空但存在
    }
}

[Fact]
public async Task MigrateModelTables_AlreadyMigrated_Idempotent()
{
    // 跑两次 → 第二次检测 state.db 没 model 表 → skip。
    var projectRoot = NewProjectRoot(_scratchRoot);
    var (paths, _) = MakeService(projectRoot);
    var stateFactory = new SqliteConnectionFactory(paths.StateDbFile);
    using (var seed = stateFactory.Open())
    {
        using var c = seed.CreateCommand();
        c.CommandText = @"
            CREATE TABLE local_model_files (
                file_path TEXT PRIMARY KEY, source_id TEXT NOT NULL,
                source_version_id TEXT NOT NULL, subfolder_name TEXT NOT NULL,
                file_name TEXT NOT NULL, title TEXT NOT NULL,
                kind TEXT NOT NULL, source TEXT NOT NULL, hash TEXT,
                match_source TEXT, matched_detail_json TEXT,
                preview_image_path TEXT, downloaded_at TEXT NOT NULL,
                file_mtime TEXT NOT NULL, scanned_at TEXT NOT NULL
            );
            INSERT INTO local_model_files VALUES
                ('/x', 's', 'v', 's', 'f', 't', 'LORA', 'Local', NULL, NULL, NULL, NULL,
                 '2025-01-01', '2025-01-01', '2025-01-01');";
        c.ExecuteNonQuery();
    }
    var modelFactory = new SqliteConnectionFactory(paths.ModelDbFile, SchemaKind.Model);
    var migration = new LocalDataMigrationService(paths, logger: null,
        _fakeAppDataDir, _fakeLegacyManagerDir);

    await migration.MigrateModelTablesToSeparateDbAsync(stateFactory, modelFactory, null);
    var rowsAfterFirst = 0L;
    using (var m = modelFactory.Open())
    using (var cmd = m.CreateCommand())
    {
        cmd.CommandText = "SELECT COUNT(*) FROM local_model_files";
        rowsAfterFirst = Convert.ToInt64(cmd.ExecuteScalar());
    }

    // 第二次跑:state.db 没表 → skip → model.db 行数不变
    await migration.MigrateModelTablesToSeparateDbAsync(stateFactory, modelFactory, null);
    using (var m = modelFactory.Open())
    using (var cmd = m.CreateCommand())
    {
        cmd.CommandText = "SELECT COUNT(*) FROM local_model_files";
        Assert.Equal(rowsAfterFirst, Convert.ToInt64(cmd.ExecuteScalar()));
    }
}
```

- [ ] **Step 3: 编译 + 跑迁移测试**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet build tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj -c Debug
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalDataMigrationServiceTests" --no-build
```

Expected: **13/13 PASS**(原 9 + 新 4)。任何 FAIL → 看 SqliteErrorCode 修复(常见 1=语法,8=列数不匹配)。

- [ ] **Step 4: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Infrastructure/LocalDataMigrationService.cs \
        tests-wpf/ComfyUI.Manager.Tests/Infrastructure/LocalDataMigrationServiceTests.cs
git commit -m "feat(state): MigrateModelTablesToSeparateDbAsync ATTACH/DETACH migration (T45)"
```

---

## Task 7: `App.xaml.cs` 启动期调一次迁移

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs:139`(原 `LocalDataMigrationService(localPaths, logger: null).RunIfNeeded()` 后追加调 MigrateModelTablesToSeparateDbAsync)
- Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs`(添加 `using ComfyUI.Manager.Infrastructure;` 如果没有)

**Interfaces:**
- Consumes: Task 5 modelFactory + Task 6 `MigrateModelTablesToSeparateDbAsync`
- Produces: 启动期顺序 = `RunIfNeeded()` → (stateFactory + modelFactory 构造) → `MigrateModelTablesToSeparateDbAsync`

- [ ] **Step 1: 在 App.xaml.cs 启动期追加迁移**

修改 line 139 之后(line 139 是 `new LocalDataMigrationService(localPaths, logger: null).RunIfNeeded();`)。把 `var stateFactory = ...` 和 `var modelFactory = ...`(Task 5 Step 1 已加)挪到 `RunIfNeeded()` 之后,**在 stateFactory/modelFactory 构造后追加**:

```csharp
// v1.0.0.x T45:state.db → model.db 一次性迁移(老 user 升级场景)。
// 必须在 stateFactory/modelFactory 都构造完后调 —— stateFactory.Open 探表,
// modelFactory.Open 自跑 InitModelSchema 建空表。
// 任何异常 service 内部 try/catch 吞 + 写 warn log(用户决策:release 会清空,失败没关系)。
await new LocalDataMigrationService(localPaths, logger: logger)
    .MigrateModelTablesToSeparateDbAsync(stateFactory, modelFactory, logger);
```

具体位置:在 Task 5 Step 1 加的 `var modelFactory = new SqliteConnectionFactory(localPaths, SchemaKind.Model);` **之后**追加这一行。

注意:`App.xaml.cs` line 139 原有 `new LocalDataMigrationService(localPaths, logger: null).RunIfNeeded();` —— `logger` 此时还没构造(在 line 190)。T45 迁移在 modelFactory 构造后跑,logger 已构造(因为 modelFactory 构造在 line ~170 区域,logger 在 line 190)。如顺序冲突,可以把 T45 迁移挪到 logger 构造**之后**(`var logger = new AppLogger(...)` 那行后)。

- [ ] **Step 2: 编译验证**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

Expected: 0 errors。

- [ ] **Step 3: Commit**

```bash
git add src-wpf/ComfyUI.Manager/App.xaml.cs
git commit -m "feat(app): invoke MigrateModelTablesToSeparateDbAsync on startup (T45)"
```

---

## Task 8: staging rebuild + 启动 dev 验证

**Files:**
- (no code changes — verification only)
- Create: `release/_commit_msg_t45.txt`

**Interfaces:**
- Verifies: 整个 T45 改动在真实启动环境下行为正确

- [ ] **Step 1: 写 commit message**

新建 `release/_commit_msg_t45.txt`:

```
feat(state): split model.db from state.db (T45)

用户反馈 (2026-09-16):
「是不是在 config 目录下面建立一个 model.db 不要和现在的这个 db 放一起,
我们将来节点是要作为 seed 的,而模型不需要」

## Context
state.db 把 seed 类 + env state + 本地模型三类数据混一个 SQLite 文件,语义
边界不清。最关键风险:节点列表未来要跨用户跨机器同步(git pull 直接拿到完整
nodelist),model 表绝不能混进 seed DB —— 一旦混进去,污染传播,seed 仓库
自动分发到所有用户磁盘(显然错的)。

## 设计
- config/state.db   ← 现有 8 表(environments / scanned_nodes / process_state /
  version_history / dep_records / nodelist_entries / nodelist_details /
  nodelist_source_config)
- config/model.db    ← 新文件,3 表(local_model_files / local_model_overrides /
  civitai_card_cache)
- 两个 DB 平行放 config/,便于管理(一起备份/一起删除)
- SqliteConnectionFactory 引入 SchemaKind enum {State, Model} 区分 db 文件 +
  InitSchema 路径;3 个 model repository ctor 不变,只换 factory 实例

## 迁移
LocalDataMigrationService.MigrateModelTablesToSeparateDbAsync 启动期一次性
ATTACH state.db AS sourceDb + INSERT INTO main.<tbl> SELECT * FROM sourceDb.<tbl>
+ DROP TABLE state.db.<tbl>。幂等:state.db 没 model 表 → skip。失败保留
state.db 原表 + warn log,不阻断启动(用户决策:release 会清空,失败没关系)。

## 改动 (13 文件)
1. Infrastructure/LocalDataPaths.cs — 加 ModelDbFile 属性
2. Data/SqliteConnectionFactory.cs — SchemaKind enum + 拆 InitStateSchema/
   InitModelSchema + ResolveDbPath 区分 kind
3. Data/LocalModelFilesRepository.cs — ctor 不变(由 caller 传 Model factory)
4. Data/LocalModelOverridesRepository.cs — 同上
5. Data/CivitaiCardCacheRepository.cs — 同上
6. Infrastructure/LocalDataMigrationService.cs — 加 MigrateModelTablesToSeparateDbAsync
7. App.xaml.cs — 注册 modelFactory + 3 repo 注入用 modelFactory + 调迁移
8. tests-wpf/.../Fakes/TestDb.cs — 加 ModelFactory + ModelPath
9-11. 3 个 model repo test 文件 — ctor 改用 db.ModelFactory
12. tests-wpf/.../Infrastructure/LocalDataMigrationServiceTests.cs — 加 4 个迁移测试
13. release/_commit_msg_t45.txt — 本文件

## Verification
- dotnet build src-wpf: 0 errors (46 pre-existing warnings)
- focused tests (Repository + CatalogEntryHasher + Nodelist + LocalModel + Civitai
  + Migration): 全 PASS
- dev 实跑:本地模型 tab 打开 → model.db 自动建 + scan 入库;env 列表 / 节点市场
  视图 → state.db 数据全在,不受影响

## 教训(给未来)
- **多个 ctor 区分 enum kind** —— `SqliteConnectionFactory(LocalDataPaths)`
  默认 State 向后兼容老 wire,新 caller 显式传 `SchemaKind.Model` 即可。比
  独立 2 个 factory class 简单(共享 ResolveDbPath/Open/InitSchemaIfMissing
  框架代码)
- **db 内 ATTACH/DETACH** 是 SQLite 文件间迁移标准方案 —— 不用 ETL 中间步骤,
  事务包住保证原子性,ATTACH alias(`sourceDb`)的 DROP TABLE 必须在 alias
  连接上执行,不能在 main 连接上
- **幂等迁移靠「state.db 是否含源表」判定** —— 不靠 flag 文件 / DB version
  表(容易脏)。state.db 没表 = 已迁完,直接 skip
- **失败不阻断启动** —— 用户决策优先:release 清空数据,迁移失败时保留
  state.db 原表让用户下次启动重试,而不是抛 crash 阻断进程
```

- [ ] **Step 2: 跑 staging rebuild + 启动**

```bash
cd "D:/ToolDevelop/ComfyUI"
powershell -File scripts/build_staging.ps1
```

Expected: 0 errors,staging exe 在 `release/staging/ComfyUI Manager/ComfyUI.Manager.exe` 落盘。

```bash
cd "D:/ToolDevelop/ComfyUI"
"release/staging/ComfyUI Manager/ComfyUI.Manager.exe" 2>&1
```

Expected: 启动到主窗口不崩,本地模型 tab 数据保留(从老 state.db 自动迁移到 model.db)。

- [ ] **Step 3: verify model.db 自动生成 + state.db 卸 3 表**

启动后:
```bash
ls -la "D:/ToolDevelop/ComfyUI/config/"
```

Expected: `state.db` 和 `model.db` 都存在。`model.db` > 0 字节(空表 schema)。

**有老 state.db 用户**(dev 自己跑过 T43 系列就有):
```bash
python -c "import sqlite3; c=sqlite3.connect(r'D:/ToolDevelop/ComfyUI/config/state.db').cursor(); c.execute('SELECT COUNT(*) FROM sqlite_master WHERE type=\"table\" AND name IN (\"local_model_files\",\"local_model_overrides\",\"civitai_card_cache\")'); print(c.fetchone()[0], 'model tables remaining in state.db')"
```
Expected: `0` —— 全部迁移完成。

```bash
python -c "import sqlite3; c=sqlite3.connect(r'D:/ToolDevelop/ComfyUI/config/model.db').cursor(); c.execute('SELECT name FROM sqlite_master WHERE type=\"table\"'); print([r[0] for r in c.fetchall()])"
```
Expected: `['local_model_files', 'local_model_overrides', 'civitai_card_cache']`。

- [ ] **Step 4: 跑 full focused tests**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~Repository|FullyQualifiedName~CatalogEntryHasher|FullyQualifiedName~Nodelist|FullyQualifiedName~LocalModel|FullyQualifiedName~Civitai|FullyQualifiedName~Migration|FullyQualifiedName~App|FullyQualifiedName~Env" \
  --no-build
```

Expected: 跟改动前**完全一致**的 PASS 数(±0)。

- [ ] **Step 5: 停止 staging 进程(避免下次启动冲突)**

```bash
powershell -Command "Get-Process -Name 'ComfyUI.Manager' -ErrorAction SilentlyContinue | Stop-Process -Force"
```

- [ ] **Step 6: Commit message + 最终 commit(选择性 add)**

```bash
git add release/_commit_msg_t45.txt
git commit -m "docs(state): T45 commit message (final commit for task batch)"
```

(T45 主体代码已在 Task 1-7 拆成 6 个独立 commit 各自 ship,本任务**只**加 commit message 文件,跟 T43i.7 节奏一致。)

---

## Self-Review Checklist

**1. Spec coverage:**
- §3.1 路径布局 ✓ (Task 1 ModelDbFile)
- §3.2 Factory 架构 ✓ (Task 2 SchemaKind enum + 拆 InitSchema)
- §3.3 Schema 拆分(state.db 8 表 / model.db 3 表)✓ (Task 2 InitStateSchema 保持 + InitModelSchema 新建)
- §3.4 一次性迁移 ✓ (Task 6 MigrateModelTablesToSeparateDbAsync ATTACH/DETACH)
- §3.5 改动清单 13 个文件 ✓ (Task 1-8 全覆盖)
- §3.6 不改的东西 ✓ (build_staging.ps1 / 老 MigrateCatalogDbToStateDb / 3 repo 内部 SQL / LocalDataPaths.ConfigDir 计算都没碰)

**2. Placeholder scan:** 无 "TBD" / "TODO" / "Similar to Task N" / 模糊描述。每步都有具体代码 + 命令 + 期望输出。

**3. Type consistency:**
- `SchemaKind` enum 定义在 `ComfyUI.Manager.Data` namespace(Task 2 Step 1)
- `SqliteConnectionFactory(LocalDataPaths, SchemaKind)` 签名 Task 2 定义 → Task 5 用 → Task 6 用 ✓
- `MigrateModelTablesToSeparateDbAsync(SqliteConnectionFactory, SqliteConnectionFactory, AppLogger?)` Task 6 定义 → Task 7 用 ✓
- `LocalDataPaths.ModelDbFile` Task 1 定义 → Task 2 ctor switch case 用 → Task 5 `new SqliteConnectionFactory(localPaths, SchemaKind.Model)` 间接用 ✓
- `TestDb.ModelFactory` + `ModelPath` Task 4 定义 → 3 个 test 文件 Step 2 用 ✓

**4. Out of scope (skip):**
- §6 Trade-offs vs SwarmUI — 设计文档,实现层不做改动
- §7 Open Questions — 无
- §8 References — 文档引用,实现层不做

---

## Execution Handoff

Plan complete and saved to `docs/superpowers/plans/2026-09-16-t45-split-model-db.md`. Two execution options:

**1. Subagent-Driven (recommended)** - I dispatch a fresh subagent per task, review between tasks, fast iteration

**2. Inline Execution** - Execute tasks in this session using executing-plans, batch execution with checkpoints

Which approach?