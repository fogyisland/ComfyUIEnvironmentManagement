# T45 Split `model.db` From `state.db` — Design

**Date**: 2026-09-16
**Status**: Draft → Implementation
**Author**: Claude Code
**Ticket**: T45 (NodelistMarketRedesign 系列衍生)

## 1. Context

**用户反馈(2026-09-16)**:
> "是不是在config目录下面建立一个model.db 不要和现在的这个db放一起,我们将来节点是要作为seed的,而模型不需要"

**当前问题**:`config/state.db` 把两类数据混一个 SQLite 文件,语义边界不清:

| 数据类别 | 表 | 是否可作为 seed? |
|---|---|---|
| 节点列表(seed 候选) | `nodelist_entries` / `nodelist_details` / `nodelist_source_config` | ✅ 是 |
| 节点 scan 结果 | `scanned_nodes` | ⚠ 边界(env 绑) |
| 环境状态 | `environments` / `process_state` / `version_history` / `dep_records` | ❌ 否 |
| **本地模型状态** | `local_model_files` / `local_model_overrides` / `civitai_card_cache` | ❌ 强本地绑 |

`local_model_files` 存的是**当前磁盘扫描结果**(每行 = 一个 model file 的 mtime/hash/full path)—— 跟用户机器硬盘 1:1 绑死,换机器 / 重装系统完全失效。

**未来 seed 计划**:节点列表数据要跨用户/跨机器同步(`git pull` 直接拿到完整 nodelist)。**绝不能让 model 表混在 seed DB 里** —— 一旦混进去,污染传播,seed 仓库自动分发到所有人磁盘上(显然错的)。

## 2. Goal

把 `state.db` 拆成两个 SQLite 文件:
- **`config/state.db`** — seed 类 + env state
  - `environments`, `scanned_nodes`, `process_state`, `version_history`, `dep_records`
  - `nodelist_entries`, `nodelist_details`, `nodelist_source_config`
- **`config/model.db`** — 本地模型纯缓存(新)
  - `local_model_files`, `local_model_overrides`, `civitai_card_cache`

## 3. Design

### 3.1 路径布局

```
<projectRoot>/config/
├── state.db          ← 现有路径不变,内容减少(8 表)
└── model.db          ← 新建,3 表(纯本地缓存)
```

两个 DB 平行放同目录,便于管理(一起备份/一起删除)。`COMFY_MGR_DB_PATH` 环境变量**只影响 state.db**(避免一个 env var 控两个 DB 增复杂度),model.db 走默认 `<configDir>/model.db`。

### 3.2 Factory 架构

**方案 A(选定):`SqliteConnectionFactory` 改支持 multi-db**

```csharp
public sealed class SqliteConnectionFactory
{
    private readonly string _dbPath;
    private readonly string _schemaKey;   // "state" | "model"

    // 默认 ctor — state(向后兼容,老 wire 不传 SchemaKind 自动走 state)
    public SqliteConnectionFactory(LocalDataPaths paths)
        : this(paths, SchemaKind.State) { }

    // 新 ctor — 显式指定
    public SqliteConnectionFactory(LocalDataPaths paths, SchemaKind kind)
    {
        _dbPath = kind switch
        {
            SchemaKind.State => paths.StateDbFile,
            SchemaKind.Model => paths.ModelDbFile,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        _schemaKey = kind.ToString().ToLowerInvariant();
    }

    // 测试 seam — 路径显式传
    public SqliteConnectionFactory(string dbPath, SchemaKind kind) { ... }

    public SqliteConnection Open() { /* PRAGMA WAL + InitSchema(_schemaKey) */ }

    private void InitSchemaIfMissing(SqliteConnection conn)
    {
        if (_schemaKey == "state")  InitStateSchema(conn);   // 现有 8 表
        else if (_schemaKey == "model") InitModelSchema(conn); // 新 3 表
    }
}

public enum SchemaKind { State, Model }
```

**为什么不建独立 factory**:`LocalDataPaths` 是唯一数据源,`LocalDataMigrationService` 已有 catalog→state 迁移 pattern,沿用更顺。`SchemaKind` enum 显式区分避免「magic string」散落各处。

### 3.3 Schema 拆分

**`state.db` InitStateSchema**(现有 8 表,**完全保持不变**):
- `environments`(含 base_python_path / python_version 列迁移代码)
- `scanned_nodes`
- `version_history`
- `dep_records`
- `process_state`
- `nodelist_entries`(含 13 raw_json 列)
- `nodelist_details`(FK → nodelist_entries,跨表同 db)
- `nodelist_source_config`

**`model.db` InitModelSchema**(新建 3 表 + 1 索引):
```sql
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
);
```

> ⚠ **FK 不能跨 db**:`local_model_files.source_id` 原本(假想)能 FK 到某张 source 表,但现在 model.db 完全独立,FK 移除。所有一致性靠 application-level 保证(LocalModelsViewModel 内部检查)。

### 3.4 一次性迁移(`LocalDataMigrationService.MigrateModelTablesToSeparateDbAsync`)

**触发**:`App.xaml.cs` 启动时,在 `SqliteConnectionFactory` 第一次 `Open()` 之前 / 之后各跑一次。

**步骤**:
1. 用 `stateFactory` Open state.db → `PRAGMA table_info(local_model_files)` 检测表是否存在
2. 不存在 → skip(新装 / 干净 release)
3. 存在 → 用 `modelFactory` Open model.db → `ATTACH DATABASE ? AS model`
4. `CREATE TABLE model.local_model_files AS SELECT * FROM main.local_model_files`
5. 同样迁 `local_model_overrides` / `civitai_card_cache`
6. 验证行数一致 → `DROP TABLE main.local_model_files`(等 3 个都迁完才 drop,避免半迁)
7. `DETACH DATABASE model` + commit
8. **任何步骤失败 → 不抛,记 debug log,保留 state.db 原表**(用户可能需要手动恢复)

**约束**:Release `build_staging.ps1` 清空 config 时,model.db 跟 state.db 一起被删。**首次 T45 启动跑迁移**只在 dev 路径触发,release 全清后下次启动直接 InitModelSchema 建空表。

### 3.5 改动清单

| # | 文件 | 改动 |
|---|---|---|
| 1 | `Infrastructure/LocalDataPaths.cs` | + `ModelDbFile` 属性 |
| 2 | `Data/SqliteConnectionFactory.cs` | + `SchemaKind` enum + 多 ctor + InitSchema 拆 2 方法 |
| 3 | `Data/LocalModelFilesRepository.cs` | ctor 改 `SqliteConnectionFactory(paths, SchemaKind.Model)` 注入 |
| 4 | `Data/LocalModelOverridesRepository.cs` | 同上 |
| 5 | `Data/CivitaiCardCacheRepository.cs` | 同上 |
| 6 | `Services/LocalDataMigrationService.cs` | + `MigrateModelTablesToSeparateDbAsync()` 方法 |
| 7 | `App.xaml.cs` | DI 注册 2 个 factory(state + model) + 调迁移 |
| 8 | `ViewModels/MainViewModel.cs` | 3 个 repository 注入路径不变,factory 实例换 |
| 9 | `tests-wpf/.../Fakes/TestDb.cs` | 改支持 2 db(2 个 :memory: factory) |
| 10 | `tests-wpf/.../LocalModelFilesRepositoryTests.cs` | ctor 改 |
| 11 | `tests-wpf/.../LocalModelOverridesRepositoryTests.cs` | ctor 改 |
| 12 | `tests-wpf/.../CivitaiCardCacheRepositoryTests.cs` | ctor 改 |
| 13 | `release/_commit_msg_t45.txt` | commit message |

### 3.6 不改的东西

- `LocalDataPaths.ConfigDir` 计算逻辑 → `ModelDbFile = Path.Combine(ConfigDir, "model.db")`
- `LocalDataMigrationService.MigrateCatalogDbToStateDb`(catalog.db → state.db 老迁移)不动
- 3 个 repository 内部 SQL **完全不变**,只换 ctor 注入
- `build_staging.ps1` / `build_release.ps1` 不变 —— config 目录整目录清理,model.db 一起删

## 4. Verification

- [ ] 老 state.db 含 3 model 表 → 启动后自动迁到 model.db,state.db 删表,**0 数据丢失**
- [ ] 新装(空 state.db + 空 model.db)→ 各自 InitSchema 建表
- [ ] 跑 `LocalModelFilesRepository` / `LocalModelOverridesRepository` / `CivitaiCardCacheRepository` 现有测试全部 PASS
- [ ] dotnet build: 0 errors
- [ ] focused tests (`LocalModel*` + `Civitai*`):全部 PASS
- [ ] dev 实跑:扫描本地模型 → model.db 有数据,state.db 没 `local_model_*` / `civitai_card_cache` 表
- [ ] dev 实跑:env 列表 / nodelist 视图 → state.db 数据全在,不受影响

## 5. Risk Assessment

| 风险 | 概率 | 缓解 |
|---|---|---|
| 迁移半迁(中途失败)导致 state.db 表被 drop | 低 | 验证行数一致才 drop;失败保留原表 |
| 并发访问(进程 A 写 state.db + 进程 B 写 model.db) | 极低 | SQLite 文件锁独立,WAL 各自管 |
| TestDb 漏改导致测试用错 db | 中 | 改 ctor 后跑测试就发现 |
| 老用户 commit T45 前 state.db 已含 model 表被污染 | 低 | release 清空,dev 跑迁移 |
| model.db 文件名跟别的项目冲突 | 极低 | 放 config 子目录命名空间隔离 |

## 6. Trade-offs vs SwarmUI

SwarmUI 用「每 model folder 一个 LiteDB」(`<folder>/model_metadata.ldb`)。

**你选 1 个全局 model.db 是更优解**:
- ✅ 单文件易备份/迁移/删除(用户的 `rm config/*.db` 一行)
- ✅ SQLite 关系查询 vs LiteDB document 简单查询(SQL JOIN / WHERE 强)
- ✅ WAL 性能对 321 行小数据完全够用
- ❌ 缺点:大模型库(10k+ 文件)单 DB 文件可能稍大(估计仍 < 10 MB,SQLite 上限 TB 级)

**保留 SwarmUI 一个借鉴点**(未来):tensor hash 12-hex 截断 + description URL 双 fallback。当前 `CivitAiModelSource` 已有逻辑,先验证再说。

## 7. Open Questions

无。设计已确定。

## 8. References

- 用户反馈(2026-09-16):见 MEMORY `reference_swarmui_model_query_ux.md` + 本 spec §1
- `SqliteConnectionFactory.cs` 现状:`state.db` 单一 ctor + InitSchema 8 表
- `LocalDataPaths.cs`:已有 `StateDbFile` 属性
- `LocalDataMigrationService.cs`:有 `MigrateCatalogDbToStateDb` precedent(参考迁移 pattern)
