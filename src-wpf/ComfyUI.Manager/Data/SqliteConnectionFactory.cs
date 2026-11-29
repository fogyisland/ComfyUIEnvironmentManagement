using System;
using System.IO;
using Microsoft.Data.Sqlite;
using ComfyUI.Manager.Infrastructure;

namespace ComfyUI.Manager.Data;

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

/// <summary>
/// SqliteConnectionFactory:用户数据表 db (environments / scanned_nodes /
/// process_state / version_history / nodes 等)。路径由 <see cref="LocalDataPaths"/>
/// 提供(默认 <projectRoot>/.manager/state.db;旧版 %APPDATA%/ComfyUI-Manager/state.db
/// 由 <see cref="LocalDataMigrationService"/> 一次性迁过来)。
///
/// 升级兼容:首次 v0.6.4 启动时,如果旧的 catalog.db 存在且 state.db 不存在,
/// 自动 File.Move(catalog.db → state.db),把旧 db 里残留的 user 表带过去。
/// 旧 db 里的 catalog_cache 会被丢弃(用户主动去 Settings 重新刷新)。
///
/// v1.0.0.x T45: 拆出 SchemaKind 枚举 ——
///   • SchemaKind.State  → <configDir>/state.db(8 表:environments / scanned_nodes /
///     version_history / dep_records / process_state / nodelist_entries /
///     nodelist_details / nodelist_source_config + ix_scanned_nodes_env_pkg_source
///     + ix_nodelist_entries_repo + ix_nodelist_details_entry + ix_nodelist_source_config_updated)
///   • SchemaKind.Model  → <configDir>/model.db(3 表:local_model_files /
///     local_model_overrides / civitai_card_cache + ix_local_model_files_source_id)
/// 老 wire 不传 SchemaKind 自动走 state(向后兼容)。
/// </summary>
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

    /// <summary>
    /// CREATE TABLE IF NOT EXISTS for state.db (8 表 + EnsureColumn/EnsureColumnDropped 增量升级
    /// + A1111 cleanup + sentinel INSERT)。原 SqliteConnectionFactory.InitSchemaIfMissing 完整迁移,
    /// 一行不改 —— T45 仅做拆分,不动 state schema 行为。
    /// </summary>
    private void InitStateSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS environments (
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
                pid INTEGER
            );
            CREATE TABLE IF NOT EXISTS scanned_nodes (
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
            -- v1.0.0.x:version_history / dep_records 两张表保留但当前无读写方。
            -- 历史:QML 时代由 DepPanel / VersionPanel / HistoryDialog 读写的
            -- DepRepository / VersionRepository 已随那三个未接线面板一起删除
            -- (它们的命令全是 TODO(M5.2-T7) 占位弹框,且整个代码库从未实例化过)。
            -- 表本身不 DROP:老用户的 state.db 里已有历史数据,线上做 DDL 移除需要
            -- 迁移脚本,本轮不做;保留 CREATE 让新装库结构与老库一致。
            -- 需要恢复依赖分析 / 版本历史回滚时,先重新设计读写方再决定是否复用这两张表。
            CREATE TABLE IF NOT EXISTS version_history (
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
            CREATE TABLE IF NOT EXISTS dep_records (
                id TEXT PRIMARY KEY,
                env_id TEXT NOT NULL,
                package TEXT NOT NULL,
                source TEXT NOT NULL,
                dep_name TEXT NOT NULL,
                dep_version_spec TEXT,
                scanned_at TEXT NOT NULL,
                UNIQUE(env_id, package, source, dep_name)
            );
            CREATE TABLE IF NOT EXISTS process_state (
                env_id TEXT PRIMARY KEY,
                pid INTEGER NOT NULL,
                port INTEGER NOT NULL,
                started_at TIMESTAMP NOT NULL
            );
            -- v1.0.0.x (2026-09-05) feat/nodelist-redesign:节点列表目录
            -- NodesList = 节点 owner+repo_name 列表(Nodesdetail FK 父)
            -- Nodesdetail = 拉云端 /api/v1/repos/{owner}/{repo} 拿的 metadata
            -- 一对多:N 个版本(latest + historical releases)
            CREATE TABLE IF NOT EXISTS nodelist_entries (
                author TEXT NOT NULL,
                repo_name TEXT NOT NULL,
                -- 首次入库时间,ISO 8601 UTC
                first_seen_at TEXT NOT NULL,
                -- 最近一次增量入库时间
                last_ingested_at TEXT,
                -- 是否在最新 json 中还在(source=json / source=user_added)
                source TEXT NOT NULL DEFAULT 'json',
                -- v1.0.0.x (2026-09-15) T43h+user:raw JSON 全量入库字段(数组/对象走 JSON 字符串)。
                -- 字符串/数字字段直接存;数组(pip/tags/preemptions/files)/对象(dependencies)
                -- 用 JsonSerializer.Serialize。
                -- v1.0.0.x (2026-09-16) T43i.2.2-fix:删 5 个 ≤0.017% 覆盖率列
                -- (apt_dependency/dependencies_json/nickname/last_update/badges_json)
                -- —— 它们在 raw JSON 各仅 1/5942 entry 出现,纯 dead code。
                id TEXT,                       -- ComfyUI-Manager 节点 ID (e.g. comfyui-impact-pack)
                reference TEXT,                -- 主仓库 URL (通常 https://github.com/{author}/{repo})
                reference2 TEXT,               -- 备用仓库 URL(部分条目才有)
                -- v1.0.0.x (2026-09-16) T43i.1+user 「把 author / title / reference / description 入库」:
                -- raw description 字段(节点作者自填,跟 nodelist_details.description
                -- 区分 —— 那个是 GitHub API metadata.description;两者并存,可能略不同)。
                description TEXT,              -- raw JSON 顶层 description(节点作者自填)
                files_json TEXT,               -- JSON array of URLs
                install_type TEXT,             -- git-clone / unzip / copy
                pip_json TEXT,                 -- JSON array of pip requirements
                preemptions_json TEXT,         -- JSON array of preemption packs(需要预装)
                nodename_pattern TEXT,         -- nodename 检测 pattern
                category TEXT,                 -- 类别(少数条目)
                tags_json TEXT,                -- JSON array,raw tags(跟 GitHub API topics 不同源)
                js_path TEXT,                  -- JS 路径(部分条目才有)
                -- v1.0.0.x (2026-09-21) user「将 files 第一个作为项目 git 仓库地址」:
                -- raw JSON `files[0]`(节点作者钦定的 git clone URL)。Ingestor.ParseEntry 解析时填,
                -- 老 DB backfill 后新列为 NULL,下次入库时被刷新。NodelistViewModel 装/下载优先用,
                -- fallback 拼 https://github.com/{author}/{repo}.git。
                git_url TEXT,
                PRIMARY KEY (author, repo_name)
            );
            CREATE INDEX IF NOT EXISTS ix_nodelist_entries_repo
                ON nodelist_entries(repo_name);
            CREATE TABLE IF NOT EXISTS nodelist_details (
                -- author/repo_name + version = 唯一
                author TEXT NOT NULL,
                repo_name TEXT NOT NULL,
                version TEXT NOT NULL,
                description TEXT,
                stars INTEGER,
                watchers INTEGER,
                -- v1.0.0.x T43f+user:右边详情加更多字段。forks / pushed_at / html_url / language /
                -- open_issues / topics(逗号分隔 string)都来自 raw_json。
                forks INTEGER,
                license TEXT,
                default_branch TEXT,
                updated_at TEXT,
                pushed_at TEXT,
                html_url TEXT,
                language TEXT,
                open_issues INTEGER,
                topics TEXT,
                raw_json TEXT,
                host TEXT NOT NULL DEFAULT 'github',
                fetched_at TEXT NOT NULL,
                PRIMARY KEY (author, repo_name, version),
                FOREIGN KEY (author, repo_name)
                    REFERENCES nodelist_entries(author, repo_name)
                    ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ix_nodelist_details_entry
                ON nodelist_details(author, repo_name);
            -- v1.0.0.x: 节点查询源配置(替代 settings.inf 4 个字段)。
            -- 单例行 id=1(CHECK 约束),host/token 读取都从这拿。
            -- Settings.SaveCommand 镜像写;BackgroundJob / Scanner / NodelistViewModel 读。
            CREATE TABLE IF NOT EXISTS nodelist_source_config (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                source TEXT NOT NULL DEFAULT 'custom',
                server_url TEXT NOT NULL DEFAULT '',
                api_token TEXT NOT NULL DEFAULT '',
                refresh_versions INTEGER NOT NULL DEFAULT 1,
                refresh_metadata INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS ix_nodelist_source_config_updated
                ON nodelist_source_config(updated_at);";
        cmd.ExecuteNonQuery();

        // 增量升级:旧 db 没有 base_python_path / python_version 列 → ALTER TABLE ADD COLUMN。
        // PRAGMA table_info 返回每一列一行,检查列名是否已存在。
        EnsureColumn(conn, "environments", "base_python_path", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(conn, "environments", "python_version", "TEXT NOT NULL DEFAULT ''");
        // BED 列(无 NOT NULL DEFAULT '' — null = "未装",UI BedDisplay 走 default 分支)
        EnsureColumn(conn, "environments", "bed_profile_id", "TEXT");
        EnsureColumn(conn, "environments", "bed_status", "TEXT");
        EnsureColumn(conn, "environments", "bed_failed_reason", "TEXT");
        // v0.6.7.2:用户备注(在 CreateEnvDialog 输入,默认空)
        EnsureColumn(conn, "environments", "notes", "TEXT");
        // v1.0.0 multi-template T3:每个 env 持久化它创建时的 template kind + 配置快照,
        // 老行 backfill 到 ComfyUI 默认(snapshot 由 EnvironmentRepository.Read 兜底)。
        EnsureColumn(conn, "environments", "template_kind", "TEXT NOT NULL DEFAULT 'ComfyUI'");
        EnsureColumn(conn, "environments", "template_config_snapshot", "TEXT");
        // v0.6.11:scanned_nodes.source(老 db backfill 为 'env';新唯一索引支持 download 行)
        EnsureColumn(conn, "scanned_nodes", "source", "TEXT NOT NULL DEFAULT 'env'");
        // v0.6.15.1 hotfix:节点 git URL(本地下载行才有,env 装行 NULL 即可)
        EnsureColumn(conn, "scanned_nodes", "repository_url", "TEXT");

        // v1.0.0.x T43f+user:右边详情加更多字段(Forks/PushedAt/HtmlUrl/Language/OpenIssues/Topics)。
        // 老 DB backfill:新列都允许 NULL,直接 ADD COLUMN 即可,空值让 UI 走"未知"分支。
        EnsureColumn(conn, "nodelist_details", "forks", "INTEGER");
        EnsureColumn(conn, "nodelist_details", "pushed_at", "TEXT");
        EnsureColumn(conn, "nodelist_details", "html_url", "TEXT");
        EnsureColumn(conn, "nodelist_details", "language", "TEXT");
        EnsureColumn(conn, "nodelist_details", "open_issues", "INTEGER");
        EnsureColumn(conn, "nodelist_details", "topics", "TEXT");
        EnsureColumn(conn, "scanned_nodes", "repository_url", "TEXT");

        // v1.0.0.x (2026-09-15) T43h+user:raw JSON 全量入库字段(22 个新列)。
        // Ingestor 之前只解析 author + title 两个字段,其它 22 个全丢。
        // 用户反馈"分析出当前 API 得出的所有内容字段,在数据库为这些数据建立必要字段并解析" —
        // 现把 custom-node-list.json 全部 distinct 字段入库(数组/对象走 JSON 字符串)。
        // 新列都允许 NULL(老 DB backfill 时无值),后续 IngestAsync 会重新填充。
        EnsureColumn(conn, "nodelist_entries", "id", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "reference", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "reference2", "TEXT");
        // v1.0.0.x (2026-09-16) T43i.1+user 「把 description 入库」:backfill 老 DB
        // — 加 description 列,老 entry 取 NULL,下次入库会被刷新填上。
        EnsureColumn(conn, "nodelist_entries", "description", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "files_json", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "install_type", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "pip_json", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "preemptions_json", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "nodename_pattern", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "category", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "tags_json", "TEXT");
        EnsureColumn(conn, "nodelist_entries", "js_path", "TEXT");
        // v1.0.0.x (2026-09-21) user「将 files 第一个作为项目 git 仓库地址」:
        // raw JSON custom-node-list.json 每个 entry 顶层有 files: ["https://github.com/foo/bar.git", ...],
        // 这是节点作者实际部署的 git clone URL(权威串解析后)。之前 UI 安装/下载走 entry.Author + entry.RepoName
        // 拼成 https://github.com/{author}/{repo}.git —— 但 11% entry 的 author 字段 != reference URL 的
        // GitHub owner(节点作者字段可能是 display name),且 raw reference URL 自身偶有拼错(typo);
        // files[0] 是 ComfyUI-Manager 维护方钦定的 git clone URL,跟实际 clone 行为匹配。
        // 新列存 files[0],NodelistViewModel 装/下载优先用 DB 值,fallback 拼 https://github.com/{author}/{repo}.git。
        // 老 DB backfill:列加 NULL,下次入库时被刷新(增量 / 完整入库都走 UpsertEntry)。
        EnsureColumn(conn, "nodelist_entries", "git_url", "TEXT");

        // v1.0.0.x (2026-09-16) T43i.2.1-fix+user「raw_stars/raw_license 列 0% 覆盖率,删掉」:
        // 老 DB 已经 ship 过(staging release),必须 ALTER TABLE DROP COLUMN 清掉。
        // EnsureColumnDropped 幂等:列不存在 → 抛错 → catch 吞,新 DB 不会重复 DROP。
        EnsureColumnDropped(conn, "nodelist_entries", "raw_stars");
        EnsureColumnDropped(conn, "nodelist_entries", "raw_license");
        // v1.0.0.x (2026-09-16) T43i.2.2-fix+user「5 个 raw JSON 列 ≤0.017% 覆盖率,删掉」:
        // 跟 raw_stars/raw_license 同样的处理 —— 老 DB 还在这 5 列,InitSchemaIfMissing
        // 末尾 ALTER TABLE DROP COLUMN 清掉;EnsureColumnDropped 幂等,新 DB CREATE TABLE
        // 不会再建这些列,SqliteException SqliteErrorCode=1 (no such column) 吞掉。
        // 覆盖率统计(5942 entry 全扫):
        //   apt_dependency     1/5942  paulo-coronado/comfy_clip_blip_node
        //   dependencies_json  1/5942  PaoloC68/ComfyUI-PuLID-Flux-Chroma
        //   nickname           1/5942  sinanzoo2nd/ComfyUI-Seed-Wildcard-Pack
        //   last_update        1/5942  PaoloC68/ComfyUI-PuLID-Flux-Chroma
        //   badges_json        1/5942  PaoloC68/ComfyUI-PuLID-Flux-Chroma
        EnsureColumnDropped(conn, "nodelist_entries", "apt_dependency");
        EnsureColumnDropped(conn, "nodelist_entries", "dependencies_json");
        EnsureColumnDropped(conn, "nodelist_entries", "nickname");
        EnsureColumnDropped(conn, "nodelist_entries", "last_update");
        EnsureColumnDropped(conn, "nodelist_entries", "badges_json");

        // v0.6.11:支持 (env_id, package, source) 三元组唯一 — 让 download(env_id='', source='download')
        // 不与 env 装(env_id='env-1', source='env')同名包冲突,两个 download 同包也能独立存在。
        // CREATE TABLE 里 UNIQUE(env_id, package) 保留(老 DB 兼容),不破坏既有数据。
        using (var idx = conn.CreateCommand())
        {
            idx.CommandText =
                "CREATE UNIQUE INDEX IF NOT EXISTS ix_scanned_nodes_env_pkg_source " +
                "ON scanned_nodes(env_id, package, source)";
            idx.ExecuteNonQuery();
        }

        // v1.0.0.x: A1111 模板已下线 — Stability-AI/stablediffusion 仓库已从 github 移除,
        // A1111 pre-flight + sdweb 启动都 fail paths.py:34。启动期删所有 template_kind='A1111'
        // 的 env 行(同步删 scanned_nodes FK + 清空 A1111 entries 的 Settings.Templates
        // 由 SettingsDefaults 那边处理 — 老 settings.inf 里的 A1111 entry 留原样,用户
        // 在 Settings 面板手动 remove)。FK 行为:scanned_nodes.env_id ON DELETE CASCADE?
        // 这里显式两步:先删 scanned_nodes(env_id IN a1111 envs),再删 environments ——
        // 避免依赖 FK cascade 行为变化。安全幂等(没 A1111 行时不报错)。
        using (var cleanup = conn.CreateCommand())
        {
            cleanup.CommandText = @"
                DELETE FROM scanned_nodes
                WHERE env_id IN (SELECT id FROM environments WHERE template_kind = 'A1111')";
            cleanup.ExecuteNonQuery();
        }
        using (var cleanup = conn.CreateCommand())
        {
            cleanup.CommandText =
                "DELETE FROM environments WHERE template_kind = 'A1111'";
            cleanup.ExecuteNonQuery();
        }

        // v0.6.15.3 hotfix: scanned_nodes.env_id 上有 FK 到 environments.id(老 migration 加的,
        // 当前 source 的 CREATE TABLE 没体现 → 新 DB 没 FK,老 DB 有)。DownloadAsync 写
        // EnvId="" 作 local-download sentinel,但 environments 表若没 id="" 行 → FK 失败,
        // app 崩(SQLite Error 19)。这里 INSERT OR IGNORE 一行 sentinel 让 FK 通过。
        // 不影响 env 装路径(env_id 是真值本来就匹配),也不被 EnvironmentListView 显示
        // (ListAsync 等不查 id='')。name='(local download)' 唯一不冲突。
        using (var sentinel = conn.CreateCommand())
        {
            sentinel.CommandText = @"
                INSERT OR IGNORE INTO environments
                    (id, name, root_path, comfyui_layout, base_python_path, python_version)
                VALUES
                    ('', '(local download)', '', 'standalone', '', '')";
            sentinel.ExecuteNonQuery();
        }

        // v1.0.0.x: nodelist_source_config 单例行 sentinel(id=1)。
        // 对齐 environments(id='','(local download)') pattern — 保证 Get() 永远能读到 1 行。
        using (var sentinel = conn.CreateCommand())
        {
            sentinel.CommandText = @"INSERT OR IGNORE INTO nodelist_source_config (id) VALUES (1)";
            sentinel.ExecuteNonQuery();
        }

        // v1.0.0.x (2026-09-21) hotfix:启动期一次性修磁盘脏数据。
        // 历史:某次 Save 镜像把 "https://" 拼到了已经含 https:// 的 URL 之前,致
        // nodelist_source_config.server_url 落 "https://https://github.pudafo.com/..."。
        // Ingestor 拿这坏 host 调 GitHub API → DNS 失败 → nodelist_details 全 0 行(1154
        // entries / 0 details)。用户决策:不要在读写两端 sanitize —— 写入端原样存、读取
        // 端原样拿,只在启动期修一次磁盘脏数据(对齐 SettingsRepository.MigrateDarkTheme
        // pattern)。之后所有路径拿到的都是干净值,读写无需 sanitize。
        //
        // 幂等:迁移后 server_url 已经单层 → MigrateDirtyServerUrl 返原值 → UPDATE 不改行
        // → rowcount=0 → skip。可多次启动重跑。
        using (var migSel = conn.CreateCommand())
        {
            migSel.CommandText = "SELECT server_url FROM nodelist_source_config WHERE id = 1";
            using var rd = migSel.ExecuteReader();
            if (rd.Read())
            {
                var dirty = rd.GetString(0);
                var clean = NodelistSourceConfigRepository.MigrateDirtyServerUrl(dirty);
                if (!string.Equals(clean, dirty, StringComparison.Ordinal))
                {
                    using var migUpd = conn.CreateCommand();
                    migUpd.CommandText = @"
                        UPDATE nodelist_source_config
                        SET server_url = @clean,
                            updated_at = @ts
                        WHERE id = 1";
                    migUpd.Parameters.AddWithValue("@clean", clean);
                    migUpd.Parameters.AddWithValue("@ts", DateTime.UtcNow.ToString("o"));
                    migUpd.ExecuteNonQuery();
                }
            }
        }
    }

    /// <summary>
    /// v1.0.0.x T45:CREATE TABLE IF NOT EXISTS for model.db (3 表 + 1 索引)。
    /// 装本地模型 scan / override / CivitAI 缓存,纯用户机器本地缓存,不能作为 seed 跨用户分发。
    /// FK 全部移除(没有跨 db FK 概念),一致性靠 application-level 保证。
    /// v1.0.0.x (2026-09-17) T47:追加 2 表 + 1 索引 ——
    ///   • model_stars    (Star 收藏 PK source_path + idx 按 starred_at DESC 排序)
    ///   • model_settings (UI 状态 K-V PK key)
    /// </summary>
    private static void InitModelSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            -- v1.0.0.x:本地模型 scan 结果 per-file cache。Primary key = FullPath
            -- (每个磁盘文件 1 行;SourceId groups 多 version/file 进同一 card)。
            -- 用途:第一次手动 ReloadAsync 跑 full scan + 入库;后续 view 打开直接读此表
            -- 不再扫文件系统(用户原话「一次刷新就入库,后续不需要直接读」)。
            -- 手动刷新走 mtime-based diff:新增 / mtime 变 → 重新入库;未变 → skip。
            -- v1.0.0.x (2026-09-17) T48:hash / match_source / matched_detail_json 三列已删
            -- (T48 NO Hash / NO MatchedDetail / NO MatchSource)。civitai_card_cache 表虽然
            -- 保留 CREATE TABLE 段(back-compat,老 user DB 不 DROP),但 CivitaiCardCacheRepository
            -- 已删 + 不再有写者,等价于只读死表。
            -- file_mtime 是 diff key(scanner 用 ISO 8601 UTC,跟 scanned_at 同样格式)。
            CREATE TABLE IF NOT EXISTS local_model_files (
                file_path TEXT PRIMARY KEY,
                source_id TEXT NOT NULL,
                source_version_id TEXT NOT NULL,
                subfolder_name TEXT NOT NULL,
                file_name TEXT NOT NULL,
                title TEXT NOT NULL,
                kind TEXT NOT NULL,
                source TEXT NOT NULL,
                preview_image_path TEXT,
                downloaded_at TEXT NOT NULL,
                file_mtime TEXT NOT NULL,
                scanned_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_local_model_files_source_id
                ON local_model_files(source_id);

            -- v1.0.0.x: 用户为本地模型手设的本地绝对路径覆盖(默认 = scanner 推算的 FullPath)。
            -- key = DownloadedModel.SourceId;UI 在 LocalModelsView 显示 + 提供编辑 dialog。
            -- Phase B (后续): EnvCreatorService / ProcessLauncher 用 override_path 替代扫描路径做 junction。
            CREATE TABLE IF NOT EXISTS local_model_overrides (
                source_id TEXT PRIMARY KEY,
                override_path TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            -- v1.0.0.x:用户手动查询 CivitAI 后的详情缓存。Toolbar「🔎 CivitAI 查询」
            -- 按钮命中后写一行;LocalModelsViewModel.GroupToCards / ReloadAsync 启动时
            -- LoadAll → 覆盖到对应 LocalModelCard.MatchedDetail (MatchSource=UserQuery)。
            -- 应用重启后无刷新动作即可看到上次结果(用户原话:「在没有刷新之前就以上次
            -- 获取的数据为准,除非手动刷新」)。
            -- detail_json 存 JSON 序列化的 CivitAiDetailDto(SqliteConnectionFactory 不
            -- 知道该类型,repository 内部用 System.Text.Json 反序列化)。
            CREATE TABLE IF NOT EXISTS civitai_card_cache (
                source_id TEXT PRIMARY KEY,
                detail_json TEXT NOT NULL,
                fetched_at TEXT NOT NULL
            );

            -- v1.0.0.x (2026-09-17) T47:Star 收藏持久化。PK = model card 的稳定
            -- source_path(与 LocalModelCard.SourcePath 同源;Windows 路径在 SQLite 默认
            -- BINARY collation 下大小写敏感,本项目接受这个行为 —— 用户复制路径时保持
            -- 原样)。starred_at 用 datetime('now') 默认值,SortBy 走 idx_model_stars_at。
            CREATE TABLE IF NOT EXISTS model_stars (
                source_path TEXT PRIMARY KEY NOT NULL,
                starred_at  TEXT NOT NULL DEFAULT (datetime('now'))
            );
            CREATE INDEX IF NOT EXISTS idx_model_stars_at ON model_stars(starred_at DESC);

            -- v1.0.0.x (2026-09-17) T47:LocalModels UI 状态 K-V(view_mode / stars_only /
            -- search)。key 命名约定 'localmodels.<setting>' 走 settings-style namespace。
            -- updated_at 方便排查缓存与磁盘失同步;Set() 时刷新。
            CREATE TABLE IF NOT EXISTS model_settings (
                key        TEXT PRIMARY KEY NOT NULL,
                value      TEXT NOT NULL,
                updated_at TEXT NOT NULL DEFAULT (datetime('now'))
            )";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 幂等地保证 <paramref name="table"/> 上有 <paramref name="column"/> 列。
    ///
    /// <para>🔴 v1.0.0.x (2026-11-05):修掉 <b>check-then-act 竞态</b>。
    /// 原实现:先 <c>PRAGMA table_info</c> 查列在不在,不在就 <c>ALTER TABLE ADD COLUMN</c>。
    /// <see cref="Open"/> 每次都跑 schema 初始化,而 <c>NodelistIngestor</c> 会开
    /// <b>10 个并发 worker</b>,每个 worker 各自 <see cref="Open"/> 一条连接 ⇒
    /// <b>空库第一次运行时</b>,多个连接会同时查到「列不存在」⇒ 同时执行 ALTER ⇒
    /// 从第二个开始抛
    /// <c>SQLite Error 1: 'duplicate column name: &lt;列名&gt;'</c>
    /// ⇒ 该异常从 <see cref="Open"/> 冒到调用方(例如 <c>NodelistRepository.UpsertEntry</c>)
    /// ⇒ 被当成业务失败 ⇒ <b>条目静默丢写</b>。</para>
    ///
    /// <para><b>实测</b>(探针 <c>D:\temp\nlprobe</c>,12 轮 × 6 条 entry,全新 temp db):
    /// <b>8/12 轮</b>出现 <c>EntryFailed</c>,共 14 次,失败信息全是
    /// <c>duplicate column name: bed_profile_id</c> / <c>bed_status</c> / <c>notes</c> /
    /// <c>template_config_snapshot</c> ⇒ 落库条目数 2~5(期望 6)。</para>
    ///
    /// <para><b>修法</b>:把「别人刚加了这一列」当作成功 —— 捕获
    /// <c>SQLITE_ERROR</c> 且消息含 <c>duplicate column name</c> 时忽略。
    /// 这与同文件 <see cref="EnsureColumnDropped"/> 的既有风格一致
    /// (那条也是把幂等 DDL 的预期错误咽掉)。</para>
    ///
    /// <para>⚠️ 只咽<b>这一种</b>错误:其他 <c>SQLITE_ERROR</c>(表不存在 / 语法错)
    /// 必须继续抛 —— 否则真的 schema 损坏会被静默当成「已迁移」。</para>
    /// </summary>
    private static void EnsureColumn(SqliteConnection conn, string table, string column, string type)
    {
        using (var info = conn.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table})";
            using var reader = info.ExecuteReader();
            bool exists = false;
            while (reader.Read())
            {
                if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
            if (exists) return;
        }
        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
        try
        {
            alter.ExecuteNonQuery();
        }
        catch (SqliteException ex) when (
            ex.SqliteErrorCode == 1
            && ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
        {
            // 并发初始化竞态:另一个连接刚刚加了同一列 ⇒ 目标状态已达成。
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-09-16) T43i.2.1-fix:反向 EnsureColumn —— 老 DB 已经 ship 过某列,
    /// schema 演化要 drop 该列时用。SQLite 3.35+ 支持 ALTER TABLE ... DROP COLUMN。
    /// 幂等:列不存在时抛 SqliteException,吞掉(SQLITE_ERROR 1 = "no such column")。
    /// </summary>
    private static void EnsureColumnDropped(SqliteConnection conn, string table, string column)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"ALTER TABLE {table} DROP COLUMN {column}";
            cmd.ExecuteNonQuery();
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 1)
        {
            // SQLITE_ERROR "no such column" → 已 drop 过,忽略
        }
    }
}
