using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ComfyUI.Manager.Mcp.Resources;

/// <summary>
/// v1.0.0.x:MCP Resource 契约实现 —— spec §7.6 的 6 个只读 URI。
///
/// <para><b>为什么用显式 handler 而不是 [McpServerResource] attribute</b>:
/// SDK 2.3.0 的 URI 模板绑定无法处理 <c>env://{envId}</c> 这种「占位符在 authority 位置」
/// 的形态 —— 实测 <c>env://nope</c> 的 envId 被绑定到 DI 里注册的另一个 string
/// (ProjectRoot),返回「环境 D:\... 不存在」。因此这里走
/// <c>WithListResourcesHandler</c> / <c>WithReadResourceHandler</c>,自己解析 URI,
/// 行为完全可控(也跟 tool 侧 McpToolFactory 显式构造 descriptor 的思路一致)。</para>
///
/// <para><b>安全</b>:<c>settings://current</c> 走 <see cref="McpSettingsFields.SnapshotReadable"/>
/// —— 与 settings_get tool 同一份脱敏快照,6 个凭据字段绝不出现在内容里。</para>
/// </summary>
public sealed class ManagerResources
{
    private readonly IEnvironmentRepository _envRepo;
    private readonly INodeRepository _nodeRepo;
    private readonly CatalogRepository _catalogRepo;
    private readonly IDashboardService _dashboard;
    private readonly Settings _settings;

    public ManagerResources(
        IEnvironmentRepository envRepo,
        INodeRepository nodeRepo,
        CatalogRepository catalogRepo,
        IDashboardService dashboard,
        Settings settings)
    {
        _envRepo = envRepo ?? throw new ArgumentNullException(nameof(envRepo));
        _nodeRepo = nodeRepo ?? throw new ArgumentNullException(nameof(nodeRepo));
        _catalogRepo = catalogRepo ?? throw new ArgumentNullException(nameof(catalogRepo));
        _dashboard = dashboard ?? throw new ArgumentNullException(nameof(dashboard));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>与 tool 侧一致,但额外加 snake_case —— DashboardSnapshot 等领域模型是 PascalCase。</summary>
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>spec §7.6 的 6 个 URI(descriptor 静态表,供 list 请求返回)。</summary>
    private static readonly Resource[] Descriptors =
    {
        new() { Uri = "env://list", Name = "env_list", Title = "Environment list",
                MimeType = "application/json", Description = "All environments (JSON array)." },
        new() { Uri = "env://{envId}", Name = "env_by_id", Title = "Environment by id",
                MimeType = "application/json", Description = "A single environment by id." },
        new() { Uri = "node://{envId}", Name = "nodes_by_env", Title = "Nodes in environment",
                MimeType = "application/json", Description = "Custom nodes scanned in an environment." },
        new() { Uri = "settings://current", Name = "settings_current", Title = "Current settings",
                MimeType = "application/json", Description = "Settings with all credentials redacted." },
        new() { Uri = "catalog://entries", Name = "catalog_entries", Title = "Catalog entries",
                MimeType = "application/json", Description = "Up to 200 cached catalog entries." },
        new() { Uri = "dashboard://snapshot", Name = "dashboard_snapshot", Title = "Dashboard snapshot",
                MimeType = "application/json", Description = "Dashboard aggregate snapshot." },
    };

    /// <summary>resources/list —— 返回 4 个固定资源(模板由 templates/list 返回)。</summary>
    public ValueTask<ListResourcesResult> ListResourcesAsync(
        RequestContext<ListResourcesRequestParams> ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = new ListResourcesResult();
        foreach (var d in Descriptors.Where(x => !x.Uri.Contains('{')))
            result.Resources.Add(new Resource
            {
                Uri = d.Uri, Name = d.Name, Title = d.Title,
                MimeType = d.MimeType, Description = d.Description,
            });
        return ValueTask.FromResult(result);
    }

    /// <summary>resources/templates/list —— 返回 2 个带 {envId} 的模板。</summary>
    public ValueTask<ListResourceTemplatesResult> ListTemplatesAsync(
        RequestContext<ListResourceTemplatesRequestParams> ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = new ListResourceTemplatesResult();
        foreach (var d in Descriptors.Where(x => x.Uri.Contains('{')))
            result.ResourceTemplates.Add(new ResourceTemplate
            {
                UriTemplate = d.Uri, Name = d.Name, Title = d.Title,
                MimeType = d.MimeType, Description = d.Description,
            });
        return ValueTask.FromResult(result);
    }

    /// <summary>resources/read —— 自己解析 URI,绕开 SDK 的占位符绑定缺陷。</summary>
    public async ValueTask<ReadResourceResult> ReadAsync(
        RequestContext<ReadResourceRequestParams> ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = ctx.Params.Uri ?? string.Empty;
        var text = await ResolveAsync(uri, ct).ConfigureAwait(false);
        var result = new ReadResourceResult();
        result.Contents.Add(new TextResourceContents
        {
            Uri = uri,
            MimeType = "application/json",
            Text = text,
        });
        return result;
    }

    private async Task<string> ResolveAsync(string uri, CancellationToken ct)
    {
        // env://list —— 固定资源
        if (uri.Equals("env://list", StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Serialize(_envRepo.ListAll().Select(ProjectEnv).ToList(), JsonOpts);

        // env://{envId} —— authority 段就是 envId(实测 SDK 不会替我们绑定,这里自己取)
        const string envPrefix = "env://";
        if (uri.StartsWith(envPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var id = uri[envPrefix.Length..];
            var env = _envRepo.Get(id);
            return env is null
                ? Error("ENV_NOT_FOUND", $"环境 {id} 不存在")
                : JsonSerializer.Serialize(ProjectEnv(env), JsonOpts);
        }

        const string nodePrefix = "node://";
        if (uri.StartsWith(nodePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var id = uri[nodePrefix.Length..];
            return JsonSerializer.Serialize(
                _nodeRepo.ListByEnv(id).Select(ProjectNode).ToList(), JsonOpts);
        }

        if (uri.Equals("settings://current", StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Serialize(McpSettingsFields.SnapshotReadable(_settings), JsonOpts);

        if (uri.Equals("catalog://entries", StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Serialize(
                _catalogRepo.Search(string.Empty, 200).Select(ProjectCatalog).ToList(), JsonOpts);

        if (uri.Equals("dashboard://snapshot", StringComparison.OrdinalIgnoreCase))
        {
            var snapshot = await _dashboard.GetSnapshotAsync(ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(snapshot, JsonOpts);
        }

        return Error("UNKNOWN_URI", $"未知资源 URI:{uri}");
    }

    private static string Error(string code, string message)
        => JsonSerializer.Serialize(new { error = new { code, message } }, JsonOpts);

    private static object ProjectEnv(Models.Environment env) => new
    {
        id = env.Id, name = env.Name, root_path = env.RootPath, status = env.Status,
        port = env.Port, pid = env.Pid, python_version = env.PythonVersion,
        template_kind = env.TemplateKind, bed_status = env.BedStatus,
        comfyui_source = env.ComfyuiSource, custom_nodes_path = env.CustomNodesPath,
    };

    private static object ProjectNode(ScannedNode node) => new
    {
        id = node.Id, package = node.Package, package_path = node.PackagePath,
        version = node.Version, status = node.Status, source = node.Source,
        repository_url = node.RepositoryUrl, last_scanned_at = node.LastScannedAt,
        locked = node.Locked,
    };

    private static object ProjectCatalog(CatalogEntry entry) => new
    {
        id = entry.Id, package = entry.Package, latest_version = entry.LatestVersion,
        license = entry.License, stars = entry.Stars, downloads = entry.Downloads,
        last_commit = entry.LastCommit, deprecated = entry.Deprecated,
        html_url = entry.HtmlUrl, tags = entry.Tags,
    };
}
