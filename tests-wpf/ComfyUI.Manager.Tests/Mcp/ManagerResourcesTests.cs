using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp.Resources;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Tests.Fakes;
using Xunit;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x:spec §7.6 的 6 个 MCP Resource 契约测试。
///
/// <para><b>锁住的核心回归</b>:SDK 2.3.0 的 [McpServerResource] URI 模板无法绑定
/// authority 段的 {envId}(实测 env://nope 的 envId 会被换成 DI 里另一个 string =
/// ProjectRoot)。实现改用显式 handler 自己解析 URI,这里直接调
/// <see cref="ManagerResources.ReadAsync"/> 并断言 envId 真的是 URI 里那一段。</para>
/// </summary>
public sealed class ManagerResourcesTests : IDisposable
{
    private readonly TestDb _db;
    private readonly ManagerResources _resources;

    public ManagerResourcesTests()
    {
        _db = new TestDb();
        var envRepo = new EnvironmentRepository(_db.Factory);
        var nodeRepo = new NodeRepository(_db.Factory);
        var catalogRepo = new CatalogRepository(new CatalogCacheStore(_db.Path));

        // seed 一个 env + 一个 node,让 resource 返回非空,断言才有意义。
        envRepo.Upsert(new Environment
        {
            Id = "env-alpha", Name = "Alpha", RootPath = "C:\\envs\\alpha",
            Status = "stopped", TemplateKind = "ComfyUI", Port = 8188,
        });
        nodeRepo.Upsert(new ScannedNode
        {
            Id = "env-alpha:my-node", EnvId = "env-alpha", Package = "my-node",
            PackagePath = "C:\\envs\\alpha\\custom_nodes\\my-node",
            Status = "enabled", Source = "env", Version = "1.2.3",
        });

        _resources = new ManagerResources(
            envRepo, nodeRepo, catalogRepo,
            new StubDashboard(),
            new Settings { Language = "zh_CN", ThemeMode = "dark", McpToken = "SUPER_SECRET_TOKEN" });
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Read_ENV_LIST_ReturnsSeededEnvironment()
    {
        var text = await Resolve("env://list");
        using var doc = JsonDocument.Parse(text);
        var arr = doc.RootElement;
        Assert.Equal(1, arr.GetArrayLength());
        Assert.Equal("env-alpha", arr[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Read_ENV_BY_ID_UsesUriSegment_NotDiString()
    {
        // 🔴 核心回归:URI 里的 "env-alpha" 必须被当作 envId,不能被别的 string 顶替。
        var text = await Resolve("env://env-alpha");
        using var doc = JsonDocument.Parse(text);
        Assert.Equal("Alpha", doc.RootElement.GetProperty("name").GetString());

        var missing = await Resolve("env://nope");
        using var missingDoc = JsonDocument.Parse(missing);
        var error = missingDoc.RootElement.GetProperty("error");
        Assert.Equal("ENV_NOT_FOUND", error.GetProperty("code").GetString());
        // 报错里必须是 URI 里的 id,绝不能是 ProjectRoot 之类的 DI 字符串。
        Assert.Contains("nope", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Read_NODE_BY_ENV_ReturnsSeededNode()
    {
        var text = await Resolve("node://env-alpha");
        using var doc = JsonDocument.Parse(text);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        Assert.Equal("my-node", doc.RootElement[0].GetProperty("package").GetString());
        Assert.Equal("1.2.3", doc.RootElement[0].GetProperty("version").GetString());
    }

    [Fact]
    public async Task Read_SETTINGS_RedactsAllCredentialFields()
    {
        var text = await Resolve("settings://current");
        Assert.DoesNotContain("SUPER_SECRET_TOKEN", text);
        Assert.DoesNotContain("mcp_token", text);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal("zh_CN", doc.RootElement.GetProperty("language").GetString());
        Assert.Equal("dark", doc.RootElement.GetProperty("theme_mode").GetString());
    }

    [Fact]
    public async Task Read_CATALOG_AND_DASHBOARD_ReturnValidJson()
    {
        var catalog = await Resolve("catalog://entries");
        using (JsonDocument.Parse(catalog)) { }  // 不抛 = 合法 JSON

        var dashboard = await Resolve("dashboard://snapshot");
        using var doc = JsonDocument.Parse(dashboard);
        // 领域模型 PascalCase 被 snake_case 策略转换 —— 与 tool 侧形状一致。
        Assert.True(doc.RootElement.TryGetProperty("node_count", out _)
                    || doc.RootElement.TryGetProperty("NodeCount", out _));
    }

    [Fact]
    public async Task Read_UNKNOWN_URI_ReturnsStructuredError()
    {
        var text = await Resolve("bogus://whatever");
        using var doc = JsonDocument.Parse(text);
        Assert.Equal("UNKNOWN_URI", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>反射调私有 ResolveAsync(绕过 RequestContext 构造,专测 URI 分发逻辑)。</summary>
    private async Task<string> Resolve(string uri)
    {
        var method = typeof(ManagerResources).GetMethod(
            "ResolveAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return await (Task<string>)method.Invoke(_resources, new object[] { uri, CancellationToken.None })!;
    }

    private sealed class StubDashboard : IDashboardService
    {
        public Task<DashboardSnapshot> GetSnapshotAsync(CancellationToken ct = default)
            => Task.FromResult(new DashboardSnapshot(
                new EnvironmentCounts(0, 0, 0), 1, Array.Empty<RecentOperation>(),
                null, false, DateTimeOffset.UtcNow));
    }
}
