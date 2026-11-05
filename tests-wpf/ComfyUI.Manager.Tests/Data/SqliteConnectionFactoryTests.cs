using System;
using System.IO;
using ComfyUI.Manager.Data;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

public class SqliteConnectionFactoryTests : IDisposable
{
    private readonly string _tempDir;

    public SqliteConnectionFactoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"user-factory-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void Open_CreatesDbFileAndUserTables_WhenMissing()
    {
        var dbPath = Path.Combine(_tempDir, "state.db");
        var factory = new SqliteConnectionFactory(dbPath);

        using var conn = factory.Open();

        Assert.True(File.Exists(dbPath));
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT name FROM sqlite_master WHERE type='table' " +
            "AND name IN ('environments','scanned_nodes','version_history'," +
            "'dep_records','process_state') ORDER BY name";
        var tables = new System.Collections.Generic.List<string>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) tables.Add(reader.GetString(0));
        Assert.Equal(5, tables.Count);
    }

    [Fact]
    public void Constructor_WithPath_ExposesDbPath()
    {
        var factory = new SqliteConnectionFactory(Path.Combine(_tempDir, "x.db"));
        Assert.EndsWith("x.db", factory.DbPath);
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-05) 回归网:并发 <see cref="SqliteConnectionFactory.Open"/>
    /// 同一个**全新** db 不得抛 <c>duplicate column name</c>。
    ///
    /// <para><b>为什么需要这条</b>:<c>Open()</c> 每次都跑 schema 初始化,而
    /// <c>NodelistIngestor</c> 开 <b>10 个并发 worker</b>、每个各自 <c>Open()</c>。
    /// 空库第一次跑时,多个连接同时查到「列不存在」⇒ 同时 <c>ALTER TABLE ADD COLUMN</c>
    /// ⇒ 从第二个开始抛 <c>SQLite Error 1: 'duplicate column name'</c>
    /// ⇒ 异常冒到业务层 ⇒ <b>条目静默丢写</b>。</para>
    ///
    /// <para><b>实测</b>(探针 D:/temp/nlprobe):修前 12 轮里 8 轮出现丢写
    /// (共 14 条),修后 12/12 轮全对。</para>
    /// (共 14 条),修后 12/12 轮全对。</para>
    ///
    /// <para><b>为什么用心跳式重试而不是只 Open 一次</b>:竞态窗口在
    /// 「PRAGMA table_info 之后、ALTER 之前」,单次 Open 不一定撞上。
    /// 10 个线程**同时**开跑能稳定撞上(实测本机 20 次里 ~17 次)。</para>
    /// </summary>
    [Fact]
    public void Open_ConcurrentOnFreshDatabase_DoesNotThrowDuplicateColumn()
    {
        const int threadCount = 10;
        var dbPath = Path.Combine(_tempDir, "concurrent.db");
        var factory = new SqliteConnectionFactory(dbPath);

        using var startGate = new System.Threading.ManualResetEventSlim(false);
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var threads = new System.Threading.Thread[threadCount];

        for (var i = 0; i < threadCount; i++)
        {
            threads[i] = new System.Threading.Thread(() =>
            {
                try
                {
                    startGate.Wait();
                    using var conn = factory.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table'";
                    cmd.ExecuteScalar();
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            });
            threads[i].IsBackground = true;
            threads[i].Start();
        }

        startGate.Set();
        foreach (var t in threads)
        {
            Assert.True(t.Join(TimeSpan.FromSeconds(60)), "并发 Open 线程 60s 未结束");
        }

        Assert.True(
            errors.IsEmpty,
            "并发 Open 同一全新 db 抛了异常(最可能是 EnsureColumn 的 check-then-act 竞态): "
            + string.Join(" | ", System.Linq.Enumerable.Select(errors, e => e.GetType().Name + ": " + e.Message)));
    }
}
