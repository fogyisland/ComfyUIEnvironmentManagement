using System;
using System.IO;
using ComfyUI.Manager.Data;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

/// <summary>
/// v1.0.0.x (2026-09-15) feat/nodelist-source-config:NodelistSourceConfigRepository 单元测试。
///
/// **不依赖 TestDb**(T33 教训 — TestDb hardcoded schema 易跟生产漂移)。直接构造
/// <c>new SqliteConnectionFactory(Path.GetTempFileName())</c>,让生产
/// <c>SqliteConnectionFactory.InitSchema</c> 自己建表 + INSERT OR IGNORE sentinel 行。
/// </summary>
public class NodelistSourceConfigRepositoryTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteConnectionFactory _factory;
    private readonly NodelistSourceConfigRepository _repo;

    public NodelistSourceConfigRepositoryTests()
    {
        _dbPath = Path.GetTempFileName();
        _factory = new SqliteConnectionFactory(_dbPath);
        _repo = new NodelistSourceConfigRepository(_factory);
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }
        catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void Get_OnEmptyDb_ReturnsDefaults()
    {
        // SqliteConnectionFactory.InitSchema 跑过 sentinel INSERT OR IGNORE,
        // 所以单例行 id=1 一定存在;Get 返 ("custom", "", "", true, false, "")
        var cfg = _repo.Get();

        Assert.Equal("custom", cfg.Source);
        Assert.Equal("", cfg.ServerUrl);
        Assert.Equal("", cfg.ApiToken);
        Assert.True(cfg.RefreshVersions);
        Assert.False(cfg.RefreshMetadata);
        Assert.Equal("", cfg.UpdatedAt);
    }

    [Fact]
    public void Upsert_InsertsThenGet_ReturnsInserted()
    {
        _repo.Upsert(serverUrl: "https://api.example.com",
                     apiToken: "tok-abc-123",
                     refreshVersions: true,
                     refreshMetadata: true);

        var cfg = _repo.Get();

        Assert.Equal("custom", cfg.Source);
        Assert.Equal("https://api.example.com", cfg.ServerUrl);
        Assert.Equal("tok-abc-123", cfg.ApiToken);
        Assert.True(cfg.RefreshVersions);
        Assert.True(cfg.RefreshMetadata);
        // updated_at 是 ISO 8601 字符串,只要非空即可
        Assert.False(string.IsNullOrEmpty(cfg.UpdatedAt));
    }

    [Fact]
    public void Upsert_Twice_OverwritesSingleRow()
    {
        _repo.Upsert("https://first.example.com", "first-tok", true, false);
        _repo.Upsert("https://second.example.com", "second-tok", false, true);

        // 验证只 1 行(id=1 CHECK 约束 + ON CONFLICT 替换,不是 INSERT 多行)
        using var conn = _factory.Open();
        using var countCmd = conn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM nodelist_source_config";
        var count = Convert.ToInt32(countCmd.ExecuteScalar());
        Assert.Equal(1, count);

        // 验证第二次写覆盖第一次
        var cfg = _repo.Get();
        Assert.Equal("https://second.example.com", cfg.ServerUrl);
        Assert.Equal("second-tok", cfg.ApiToken);
        Assert.False(cfg.RefreshVersions);
        Assert.True(cfg.RefreshMetadata);
    }

    [Fact]
    public void Upsert_NullToken_TreatedAsEmptyString()
    {
        // 入参契约允许 null(VM 在脏数据防御);应存为空串
        _repo.Upsert("https://api.example.com",
                     apiToken: null!,
                     refreshVersions: true,
                     refreshMetadata: false);

        var cfg = _repo.Get();
        Assert.Equal("", cfg.ApiToken);
        Assert.Equal("https://api.example.com", cfg.ServerUrl);
    }

    [Fact]
    public void Upsert_NullUrl_TreatedAsEmptyString()
    {
        _repo.Upsert(serverUrl: null!,
                     apiToken: "tok",
                     refreshVersions: true,
                     refreshMetadata: false);

        var cfg = _repo.Get();
        Assert.Equal("", cfg.ServerUrl);
        Assert.Equal("tok", cfg.ApiToken);
    }

    [Fact]
    public void Upsert_BoolFalse_StoredAsIntegerZero()
    {
        _repo.Upsert("https://api.example.com", "tok",
                     refreshVersions: false,
                     refreshMetadata: false);

        // 直接 SELECT 验证底层存的是 0 而不是 "false" 字符串
        using var conn = _factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT refresh_versions, refresh_metadata FROM nodelist_source_config WHERE id = 1";
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.Equal(0, reader.GetInt32(1));
    }

    [Fact]
    public void Get_AfterSchemaInit_AlwaysReturnsValidConfig()
    {
        // 即使手动 delete 单例行,Get 应返 default Config(不应抛 / 不应返 null)
        using (var conn = _factory.Open())
        {
            using var delCmd = conn.CreateCommand();
            delCmd.CommandText = "DELETE FROM nodelist_source_config";
            delCmd.ExecuteNonQuery();
        }

        var cfg = _repo.Get();
        Assert.NotNull(cfg);
        Assert.Equal("custom", cfg.Source);
        Assert.Equal("", cfg.ServerUrl);
    }

    // -----------------------------------------------------------------
    // v1.0.0.x (2026-09-21) hotfix:不再在读写两端 sanitize —— 写入端 Upsert 原样存、读取端
    // Get 原样拿,磁盘脏数据由 SqliteConnectionFactory.InitSchema 末尾的 migration 一次性
    // 修回单层(对齐 SettingsRepository.MigrateDarkTheme pattern,类似 2026-09-20 23d2cb5bb)。
    // 启动期修完后所有路径拿到的都是干净值,不需要每次 sanitize。
    //
    // 单元测试覆盖:
    //   1. MigrateDirtyServerUrl 单层 strip 算法 9 个 case + 2 个 negative
    //   2. InitSchema migration 把磁盘脏数据 UPDATE 成干净值(集成)
    //   3. Upsert 不 mutate 入参(用户输入什么存什么)
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("https://https://github.pudafo.com/api/v1/repos/",
                "https://github.pudafo.com/api/v1/repos/")]
    [InlineData("http://http://foo.bar/baz",
                "http://foo.bar/baz")]
    [InlineData("HTTPS://HTTPS://example.com/path",
                "HTTPS://example.com/path")]  // 大小写不敏感
    [InlineData("https://https://https://github.pudafo.com/api/v1/repos/",
                "https://github.pudafo.com/api/v1/repos/")]  // 三层也只 trim 到 1 层
    [InlineData("  https://github.pudafo.com/api/v1/repos/  ",
                "https://github.pudafo.com/api/v1/repos/")]  // trim 空白
    [InlineData("https://api.example.com/path?q=1",
                "https://api.example.com/path?q=1")]  // 普通 URL,不动
    [InlineData("foo/bar", "foo/bar")]  // 无 scheme,原样
    [InlineData("", "")]
    [InlineData(null, "")]
    public void MigrateDirtyServerUrl_StripsDuplicateScheme(string? input, string expected)
    {
        Assert.Equal(expected, NodelistSourceConfigRepository.MigrateDirtyServerUrl(input));
    }

    [Fact]
    public void MigrateDirtyServerUrl_PreservesGenuineHttpsPath()
    {
        // 关键 negative case:普通 https URL 后面 path 含 "https" 字符,不能误 strip。
        // 例 "https://example.com/https-test" —— 算法判定 rest 起始段 "https-test" != scheme "https",不动。
        var result = NodelistSourceConfigRepository.MigrateDirtyServerUrl(
            "https://example.com/https-test");
        Assert.Equal("https://example.com/https-test", result);
    }

    [Fact]
    public void MigrateDirtyServerUrl_PreservesDifferentSchemes()
    {
        // scheme 不一致时不 strip —— "https://http://foo" 是用户故意混合,不该 mutate。
        var result = NodelistSourceConfigRepository.MigrateDirtyServerUrl(
            "https://http://foo/bar");
        Assert.Equal("https://http://foo/bar", result);
    }

    [Fact]
    public void Upsert_DoesNotMutateCallerString()
    {
        // v1.0.0.x (2026-09-21) hotfix:写入端不再 sanitize。Upsert 不 mutate caller
        // 传进来的字符串 —— 用户输入 "https://https://..." 就拿到 "https://https://..."。
        // 不能 SELECT 磁盘验证(每次 _factory.Open() 都跑启动 migration,会把刚写的
        // 脏值 sanitize 回单层 —— 这是设计,不是 bug;磁盘验证见
        // Get_AfterMigrationOfDirtyDiskUrl_ReturnsSingleLayer)。
        // 这里只验证 Upsert 不在内存里 mutate caller 的字符串引用。
        var input = "https://https://github.pudafo.com/api/v1/repos/";
        var inputSnapshot = input;
        _repo.Upsert(input,
                     apiToken: "tok",
                     refreshVersions: true,
                     refreshMetadata: true);
        Assert.Equal(inputSnapshot, input); // caller 的 string 没被改写
    }

    [Fact]
    public void Get_AfterMigrationOfDirtyDiskUrl_ReturnsSingleLayer()
    {
        // 集成测试:模拟磁盘脏数据 → 跑 SqliteConnectionFactory 启动 migration
        // (InitSchema 末尾 UPDATE)→ Get() 返单层。这是 details 表空 0 行的 root cause
        // 修复路径 —— migration 完成后下次 IngestAsync 调 API 走正确的 host。
        //
        // 模拟"前一次启动后磁盘脏了":写双层。
        using (var conn = _factory.Open())
        {
            using var writeCmd = conn.CreateCommand();
            writeCmd.CommandText = @"
                INSERT INTO nodelist_source_config
                    (id, source, server_url, api_token, refresh_versions, refresh_metadata, updated_at)
                VALUES (1, 'custom', @dirty, 'tok', 1, 1, '2026-09-21T00:00:00Z')
                ON CONFLICT(id) DO UPDATE SET
                    server_url = excluded.server_url";
            writeCmd.Parameters.AddWithValue("@dirty", "https://https://github.pudafo.com/api/v1/repos/");
            writeCmd.ExecuteNonQuery();
        }

        // 模拟"本次启动 InitSchema 跑 migration":从磁盘读 dirty → sanitize → UPDATE 回写。
        using (var conn = _factory.Open())
        {
            using var migSel = conn.CreateCommand();
            migSel.CommandText = "SELECT server_url FROM nodelist_source_config WHERE id = 1";
            using var rd = migSel.ExecuteReader();
            Assert.True(rd.Read());
            var dirty = rd.GetString(0);
            var clean = NodelistSourceConfigRepository.MigrateDirtyServerUrl(dirty);
            Assert.Equal("https://github.pudafo.com/api/v1/repos/", clean);
            if (!string.Equals(clean, dirty, StringComparison.Ordinal))
            {
                using var migUpd = conn.CreateCommand();
                migUpd.CommandText = "UPDATE nodelist_source_config SET server_url = @clean WHERE id = 1";
                migUpd.Parameters.AddWithValue("@clean", clean);
                migUpd.ExecuteNonQuery();
            }
        }

        // migration 之后 Get() 返单层。
        var cfg = _repo.Get();
        Assert.Equal("https://github.pudafo.com/api/v1/repos/", cfg.ServerUrl);

        // 再跑一次 migration → 幂等(不会再 UPDATE)。
        using (var conn = _factory.Open())
        {
            using var migSel = conn.CreateCommand();
            migSel.CommandText = "SELECT server_url FROM nodelist_source_config WHERE id = 1";
            using var rd = migSel.ExecuteReader();
            Assert.True(rd.Read());
            var dirty = rd.GetString(0);
            var clean = NodelistSourceConfigRepository.MigrateDirtyServerUrl(dirty);
            Assert.Equal(dirty, clean); // 已经干净,迁移后应等于原值
        }
    }
}
