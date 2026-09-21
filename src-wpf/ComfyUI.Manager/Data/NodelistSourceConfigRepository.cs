using System;
using Microsoft.Data.Sqlite;

namespace ComfyUI.Manager.Data;

/// <summary>
/// v1.0.0.x: nodelist_source_config 单例行仓库。
///
/// 表 schema(id INTEGER PRIMARY KEY CHECK (id = 1),source/server_url/api_token/
/// refresh_versions/refresh_metadata/updated_at)在 SqliteConnectionFactory.InitSchema
/// 里 CREATE TABLE IF NOT EXISTS,SqliteConnectionFactory 同时 INSERT OR IGNORE 一行
/// sentinel(id=1)保证 Get() 永远能读到 1 行(空表返 default Config)。
///
/// 写入:SettingsViewModel.SaveCommand 在 _repo.Save(_settings) 之后调 Upsert —— 把
/// NodelistServerUrl/NodelistApiToken/Refresh* 镜像到 SQLite。失败 try/catch warn
/// 不 throw(.inf 已落盘,SQLite 镜像失败下次启动 Get() 返默认空 host/token,BG job /
/// Scanner 自动 skip,用户手动重保存即可)。
///
/// 读取:NodelistBackgroundJob / NodeListScanner / NodelistViewModel / MainViewModel /
/// SettingsViewModel.ScanNodeListAsync 全部从这里读 host + token(替代原来的
/// _settings.NodelistHostKind/NodelistHostToken/NodelistCustomHostUrl/NodelistCustomToken
/// 四字段)。
///
/// v1.0.0.x (2026-09-21) hotfix:不再在读写两端做 NormalizeServerUrl —— 写入侧
/// SettingsViewModel 不会主动加 "https://" 前缀(只是把 _settings.NodelistServerUrl
/// 原样传进来),读出侧 Get() 拿到就是磁盘原值。历史脏数据("https://https://...")由
/// SqliteConnectionFactory.InitSchema 末尾的 migration 一次性清回单层,之后所有路径
/// 拿到的都是干净值。
/// </summary>
public sealed class NodelistSourceConfigRepository
{
    private readonly SqliteConnectionFactory _factory;

    public NodelistSourceConfigRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public sealed record Config(
        string Source,         // "custom" — 列保留以备 future host kinds(GitHub 已删)
        string ServerUrl,
        string ApiToken,
        bool RefreshVersions,
        bool RefreshMetadata,
        string UpdatedAt);

    /// <summary>
    /// INSERT or UPDATE 单例行 id=1。updated_at 写入 UTC ISO 8601(由 System.Text.Json 用 'o')。
    /// null 入参当空字符串存。
    /// </summary>
    public void Upsert(string serverUrl, string apiToken, bool refreshVersions, bool refreshMetadata)
    {
        using var conn = _factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO nodelist_source_config
                (id, source, server_url, api_token, refresh_versions, refresh_metadata, updated_at)
            VALUES (1, 'custom', @url, @token, @rv, @rm, @ts)
            ON CONFLICT(id) DO UPDATE SET
                source         = excluded.source,
                server_url     = excluded.server_url,
                api_token      = excluded.api_token,
                refresh_versions  = excluded.refresh_versions,
                refresh_metadata  = excluded.refresh_metadata,
                updated_at     = excluded.updated_at";
        // 不做 sanitize —— SettingsViewModel 不会主动加 "https://" 前缀,写盘就是用户
        // 在 UI 输入的真实字符串。脏数据已被 InitSchema 启动期 migration 修干净。
        cmd.Parameters.AddWithValue("@url", serverUrl ?? "");
        cmd.Parameters.AddWithValue("@token", apiToken ?? "");
        cmd.Parameters.AddWithValue("@rv", refreshVersions ? 1 : 0);
        cmd.Parameters.AddWithValue("@rm", refreshMetadata ? 1 : 0);
        cmd.Parameters.AddWithValue("@ts", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 读单例行。不存在返 default Config("custom", "", "", true, false, "")。
    /// sentinel INSERT OR IGNORE 保证正常情况下永远读到 1 行;只在异常删除行后才走 default。
    /// 不做读侧 sanitize —— 磁盘值就是用户 Insert 时的值,历史脏数据已被启动期 migration 修掉。
    /// </summary>
    public Config Get()
    {
        using var conn = _factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT source, server_url, api_token, refresh_versions, refresh_metadata, updated_at
                            FROM nodelist_source_config WHERE id = 1";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return new Config("custom", "", "", true, false, "");
        }
        return new Config(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3) != 0,
            reader.GetInt32(4) != 0,
            reader.GetString(5));
    }

    /// <summary>
    /// v1.0.0.x (2026-09-21) migration helper:把磁盘里写错的 nodelist_source_config.server_url
    /// 单层 "scheme://" 重复前缀 strip 掉。**只由 SqliteConnectionFactory.InitSchema 末尾调**
    /// (启动期一次性),运行时读写都假定 server_url 已经是干净值。
    ///
    /// 历史脏数据:bf0aec741 之前的某次 Save 镜像时把 "https://" 拼到了已经含 https:// 的
    /// URL 之前,致磁盘 server_url 落 "https://https://github.pudafo.com/..."。Ingestor 拿这
    /// 坏 host 调 GitHub API → DNS 失败 → nodelist_details 全 0 行。
    ///
    /// Sanitize 规则:trim 空白 → 重复 trim "scheme://",scheme 跟 rest 起始 "scheme://"
    /// 大小写不敏感相等即视为重复前缀,保留最外层(rest 含 rest).最多 trim 4 层防御疯狂拼接。
    ///
    /// 例:
    ///   "  https://github.pudafo.com/api/v1/repos/  " → "https://github.pudafo.com/api/v1/repos/"
    ///   "https://https://github.pudafo.com/api/v1/repos/" → "https://github.pudafo.com/api/v1/repos/"
    ///   "http://http://foo/bar"                            → "http://foo/bar"
    ///   "" 或 null                                         → ""
    ///   "foo/bar"                                          → "foo/bar"(无 scheme,原样)
    ///   "https://api.example.com/path"                     → "https://api.example.com/path"(rest 起始段 "api" != scheme "https",不动)
    /// </summary>
    internal static string MigrateDirtyServerUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var url = raw.Trim();
        for (int i = 0; i < 4; i++)
        {
            int idx = url.IndexOf("://", StringComparison.OrdinalIgnoreCase);
            if (idx <= 0) break;
            var scheme = url[..idx];
            var rest = url[(idx + 3)..];
            if (rest.Length == 0) break;
            if (rest.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase))
            {
                // rest 开头是同 scheme 的另一层 —— 把整个 rest 作为新 url 继续 sanitize,
                // 剩余的重复 scheme 在下一轮迭代继续 trim(最多 4 层)。
                url = rest;
                continue;
            }
            // 兜底:rest 已以 "://" 开头但 scheme 不同(疯狂拼接)。
            if (rest.StartsWith("://", StringComparison.OrdinalIgnoreCase))
            {
                url = rest.TrimStart('/');
                continue;
            }
            break;
        }
        return url;
    }
}