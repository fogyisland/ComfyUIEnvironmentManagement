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
        // v1.0.0.x (2026-09-21) bug fix:写入前 sanitize ——
        // 历史脏数据:某次 Save 镜像时把 "https://" 拼到了已经含 https:// 的 URL 之前,
        // 致 SQLite nodelist_source_config.server_url 落 "https://https://github.pudafo.com/..."。
        // Ingestor 拿这坏 host 调 GitHub API → DNS 失败 → 详情全 0。
        // NormalizeServerUrl 在写入前 strip 单层重复前缀,防御性 sanitize。
        cmd.Parameters.AddWithValue("@url", NormalizeServerUrl(serverUrl));
        cmd.Parameters.AddWithValue("@token", apiToken ?? "");
        cmd.Parameters.AddWithValue("@rv", refreshVersions ? 1 : 0);
        cmd.Parameters.AddWithValue("@rm", refreshMetadata ? 1 : 0);
        cmd.Parameters.AddWithValue("@ts", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 读单例行。不存在返 default Config("custom", "", "", true, false, "")。
    /// sentinel INSERT OR IGNORE 保证正常情况下永远读到 1 行;只在异常删除行后才走 default。
    /// 读出时也 sanitize 兜底,防御已存在的脏数据(下次 Upsert 写盘时会被覆盖,本兜底
    /// 用于过渡期未再次保存的情况下读出来的 host 仍是正确的单 https)。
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
            NormalizeServerUrl(reader.GetString(1)),
            reader.GetString(2),
            reader.GetInt32(3) != 0,
            reader.GetInt32(4) != 0,
            reader.GetString(5));
    }

    /// <summary>
    /// v1.0.0.x (2026-09-21) bug fix:URL 前缀 sanitize ——
    /// 历史脏数据 SQLite 里 server_url 写成 "https://https://github.pudafo.com/..."。
    /// Ingestor 拿这坏 host 调 GitHub API 全部失败 → 详情全 0。
    ///
    /// Sanitize 规则:trim 空白 → 若 host 含 "://" 且其后第一个非空字符是 "/" 或
    /// 又是 "://"(已经 sanit 过的字符串),strip 一个 scheme 前缀;否则保留。
    ///
    /// 例:
    ///   "  https://github.pudafo.com/api/v1/repos/  " → "https://github.pudafo.com/api/v1/repos/"
    ///   "https://https://github.pudafo.com/api/v1/repos/" → "https://github.pudafo.com/api/v1/repos/"
    ///   "http://http://foo/bar"                            → "http://foo/bar"
    ///   "" 或 null                                         → ""
    ///   "foo/bar"                                          → "foo/bar"(无 scheme,原样)
    ///
    /// 实现:SchemeMatcher 重复 trim "https://"/"http://"(大小写不敏感)。最多 trim 4 层
    /// 防御疯狂拼接(实际最多见过 2 层)。非 http(s) scheme 原样返回。
    /// </summary>
    public static string NormalizeServerUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var url = raw.Trim();
        for (int i = 0; i < 4; i++)
        {
            int idx = url.IndexOf("://", StringComparison.OrdinalIgnoreCase);
            if (idx <= 0) break;
            var scheme = url[..idx];
            var rest = url[(idx + 3)..];
            // 只在 rest 又以 "/" 开头(已经是另一层 scheme) 或再次含 "://" 时 strip。
            // 普通 https://github.com/foo 后跟 path(无 "://" 也无开 "/") → 不动。
            if (rest.StartsWith("://", StringComparison.OrdinalIgnoreCase)
                || (rest.Length > 0 && rest[0] == '/' && scheme.Equals(rest.Split('/', 2)[0], StringComparison.OrdinalIgnoreCase)))
            {
                // rest 整体已含另一层(以 / 或 :// 开头),strip 一层 prefix。
                url = rest.TrimStart('/');
                continue;
            }
            break;
        }
        return url;
    }
}
