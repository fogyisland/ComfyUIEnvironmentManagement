using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<b>L1 只读 tool —— 市场搜索类</b>(3 个)。
///
/// <para><b>形状</b>(conventions §1 / Ruling 12):非静态类 + <b>构造注入</b> + 公开实例方法。
/// 依赖走构造函数 ⇒ 服务对象不会进 JSON schema,测试也能直接 <c>new MarketTools(fake, ...)</c>。</para>
///
/// <para><b>NSFW 必须尊重用户设置</b>(Ruling 13):<c>includeNsfw</c> 参数类型是
/// <see cref="bool"/>,默认 <c>null</c>:
/// <list type="bullet">
/// <item><description><c>null</c> = <b>跟随</b> <see cref="Settings.EnableNsfwInMarketplace"/>(默认 false);</description></item>
/// <item><description>显式 <c>true</c> / <c>false</c> = <b>覆盖</b>用户设置。</description></item>
/// </list>
/// 服务层 <c>LoadAllAsync</c> 的 <c>includeNsfw</c> 默认是 <c>true</c>(向后兼容),
/// 若 tool 不显式传就会绕过用户设置把 NSFW 结果推给 AI —— 所以这里必须显式解析。</para>
///
/// <para><b>为什么输出用 DTO 而不是直接序列化领域模型</b>(与 research §6 的建议有偏差,详见 task-4-report.md):
/// <list type="number">
/// <item><description><b>回指造成循环引用</b>:<c>ModelVersionEntry.Parent</c> 指回 <c>ModelEntry</c>,
/// 而 <c>ModelEntry.Versions</c> 又持有该 version —— 直接序列化必然抛
/// <c>JsonException: A possible object cycle was detected</c>(生产数据真的会出现这个回指,
/// 见 <c>CivitAiModelSource.MapItemToEntry</c> 的 backfill)。</description></item>
/// <item><description><b>领域模型有 UI 专用字段</b>:<c>CatalogEntry.Author</c> / <c>Description</c> /
/// <c>PipRequirements</c> 带 <c>[JsonIgnore]</c>(给 XAML 绑定用),直接序列化会让 AI 看不到这些信息。</description></item>
/// <item><description><b>payload 长度不受控</b>:CivitAI 的 description 可达数千字符,全量塞给 AI 浪费上下文。</description></item>
/// </list>
/// ⇒ 本类定义一组 <b>AI 面向的扁平 DTO</b>(snake_case 字段名),字段取舍明确、不会循环引用。
/// 注意 DTO 放在 <c>ComfyUI.Manager.Mcp.Tools</c> 命名空间,不放进
/// <c>Services</c> / <c>Data</c> —— 后者会被 <c>McpToolFactory</c> 的「服务对象守卫」误判成服务。</para>
///
/// <para><b>只读</b>:本类<b>不做任何写操作</b> —— 只查询,不下载、不安装、不改设置。</para>
/// </summary>
public sealed class MarketTools
{
    /// <summary>模型搜索 tool 名。</summary>
    public const string ModelSearchToolName = "model_search";

    /// <summary>模型搜索 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string ModelSearchToolDescription =
        "在模型市场(CivitAI / HuggingFace / ModelScope)搜索可下载模型(只读)。"
        + "参数:query(必填,非空关键词);maxResultsPerSource(可选,默认 50,上限 100,单个来源最多取几条);"
        + "sourceFilter(可选,只查某一个来源,合法取值只有三个:CivitAi / HuggingFace / ModelScope —— "
        + "不传则查所有已启用来源);"
        + "includeNsfw(可选,默认 null = 跟随用户在设置里的 NSFW 开关;显式传 true/false 则覆盖该开关);"
        + "baseModel(可选,按基础模型过滤,如 SDXL / Flux)。"
        + "返回 JSON 字符串,是命中模型数组,每项含:source(来源)、source_id(来源内 id)、title(标题)、"
        + "kind(类型:Checkpoint / LORA / VAE / Controlnet / …)、base_model(基础模型)、author(作者)、"
        + "nsfw_kind(NSFW 分级)、download_count(下载数)、rating_stars(评分)、tags(标签)、"
        + "source_url(模型页面地址)、preview_image_url(预览图地址),"
        + "以及 versions(可下载版本数组,每项含 id / name / size_bytes / primary_download_url / "
        + "primary_file_name / primary_file_format / files(文件数组,含 name / format / size_bytes / "
        + "download_url / is_primary))。"
        + "用途:回答「有没有 SDXL 的某某模型 / 某个模型在哪下」这类问题。";

    /// <summary>工作流搜索 tool 名。</summary>
    public const string WorkflowSearchToolName = "workflow_search";

    /// <summary>工作流搜索 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string WorkflowSearchToolDescription =
        "在工作流市场(CivitAI / OpenArt / 社区 JSON 源)搜索可下载工作流(只读)。"
        + "参数:query(必填,非空关键词);maxResultsPerSource(可选,默认 50,上限 100)。"
        + "返回 JSON 字符串,是命中工作流数组,每项含来源、来源 id、标题、作者、描述、下载数、标签、"
        + "所需节点列表(requiredNodes)、工作流 JSON 下载地址与预览图地址。"
        + "用途:回答「有没有某个工作流 / 这个工作流需要哪些节点」这类问题。";

    /// <summary>节点目录搜索 tool 名。</summary>
    public const string CatalogSearchToolName = "catalog_search";

    /// <summary>节点目录搜索 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string CatalogSearchToolDescription =
        "在本地节点目录缓存(catalog_cache)里搜索节点包(只读,查本地 SQLite,不发网络请求)。"
        + "参数:query(必填,非空关键词,按包名或原始 metadata 模糊匹配);"
        + "limit(可选,默认 50,上限 500,返回条数上限)。"
        + "返回 JSON 字符串,是命中节点数组,每项含包名、来源地址、最新版本、作者、描述、"
        + "star 数、下载数、标签、license、是否已废弃、安装方式与 Python/系统兼容列表。"
        + "用途:回答「本地节点库里有没有 xxx 节点 / 它是什么版本 / 还能用吗」这类问题。";

    private readonly ModelMarketplaceService _modelMarketplace;
    private readonly WorkflowMarketplaceService _workflowMarketplace;
    private readonly CatalogRepository _catalog;
    private readonly Settings _settings;

    /// <summary>
    /// 构造 MarketTools。
    /// </summary>
    /// <param name="modelMarketplace">模型市场聚合服务(多个 <c>IModelSource</c> 的合并去重)。</param>
    /// <param name="workflowMarketplace">工作流市场聚合服务(多个 <c>IWorkflowSource</c> 的合并去重)。</param>
    /// <param name="catalog">本地节点目录缓存仓储。</param>
    /// <param name="settings">应用设置 —— 只读 <c>EnableNsfwInMarketplace</c> 以尊重用户的 NSFW 选择。</param>
    public MarketTools(
        ModelMarketplaceService modelMarketplace,
        WorkflowMarketplaceService workflowMarketplace,
        CatalogRepository catalog,
        Settings settings)
    {
        _modelMarketplace = modelMarketplace ?? throw new ArgumentNullException(nameof(modelMarketplace));
        _workflowMarketplace = workflowMarketplace ?? throw new ArgumentNullException(nameof(workflowMarketplace));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>
    /// 搜索模型市场 —— 返回 JSON 文本(命中模型数组)。
    /// </summary>
    /// <param name="query">搜索关键词,必填且非空白。</param>
    /// <param name="maxResultsPerSource">单个来源最多取几条,默认 50,上限 100。</param>
    /// <param name="sourceFilter">只查某一个来源;null = 查所有已启用来源。</param>
    /// <param name="includeNsfw">
    /// null = 跟随 <see cref="Settings.EnableNsfwInMarketplace"/>;显式值 = 覆盖该设置。
    /// </param>
    /// <param name="baseModel">按基础模型过滤(如 SDXL / Flux);null / 空 = 不过滤。</param>
    /// <param name="ct">取消令牌。</param>
    public Task<string> ModelSearchAsync(
        string query,
        int maxResultsPerSource = 50,
        ModelSourceFilter? sourceFilter = null,
        bool? includeNsfw = null,
        string? baseModel = null,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            var trimmed = query?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
            {
                throw new ArgumentException("query 不能为空 —— 请提供要搜索的关键词", nameof(query));
            }

            if (maxResultsPerSource is < 1 or > 100)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxResultsPerSource), maxResultsPerSource, "maxResultsPerSource 必须在 1-100 之间");
            }

            // Ruling 13:null → 跟随用户设置;显式值 → 覆盖。绝不把服务层的默认值(true)直接透传。
            var isNsfwEnabled = includeNsfw ?? _settings.EnableNsfwInMarketplace;

            var entries = await _modelMarketplace.LoadAllAsync(
                query: trimmed,
                maxResultsPerSource: maxResultsPerSource,
                sourceFilter: ToModelSourceKind(sourceFilter),
                progress: null,
                includeNsfw: isNsfwEnabled,
                baseModel: string.IsNullOrWhiteSpace(baseModel) ? null : baseModel.Trim(),
                ct: ct).ConfigureAwait(false);

            var items = entries.Select(ProjectModel).ToList();
            return JsonSerializer.Serialize(items, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 把对外的 <see cref="ModelSourceFilter"/> 翻译成领域层的 <see cref="ModelSourceKind"/>。
    ///
    /// <para><b>为什么不直接用 <see cref="ModelSourceKind"/></b>(fix round 1 / #10):
    /// 领域枚举带一个哨兵值 <c>Unknown = 3</c> —— 它是「解析不出来」的内部标记,
    /// 不是合法的来源筛选值。若直接拿它当 tool 参数,SDK 生成的 JSON schema 会把
    /// <c>"Unknown"</c> 一起列进枚举 ⇒ AI 传 <c>"Unknown"</c> 会匹配不到任何 source
    /// ⇒ <b>静默返回空数组</b>(AI 以为「没搜到」,实际是参数非法)。
    /// 对外枚举只列三个真来源,schema 与 description 一致,语义无歧义。</para>
    /// </summary>
    private static ModelSourceKind? ToModelSourceKind(ModelSourceFilter? filter) => filter switch
    {
        null => null,
        ModelSourceFilter.CivitAi => ModelSourceKind.CivitAi,
        ModelSourceFilter.HuggingFace => ModelSourceKind.HuggingFace,
        ModelSourceFilter.ModelScope => ModelSourceKind.ModelScope,
        _ => throw new ArgumentOutOfRangeException(
            nameof(filter), filter, "sourceFilter 只接受 CivitAi / HuggingFace / ModelScope"),
    };

    /// <summary>
    /// 搜索工作流市场 —— 返回 JSON 文本(命中工作流数组)。
    /// </summary>
    /// <param name="query">搜索关键词,必填且非空白。</param>
    /// <param name="maxResultsPerSource">单个来源最多取几条,默认 50,上限 100。</param>
    /// <param name="ct">取消令牌。</param>
    public Task<string> WorkflowSearchAsync(
        string query,
        int maxResultsPerSource = 50,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            var trimmed = query?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
            {
                throw new ArgumentException("query 不能为空 —— 请提供要搜索的关键词", nameof(query));
            }

            if (maxResultsPerSource is < 1 or > 100)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxResultsPerSource), maxResultsPerSource, "maxResultsPerSource 必须在 1-100 之间");
            }

            var entries = await _workflowMarketplace
                .LoadAllAsync(trimmed, maxResultsPerSource, ct)
                .ConfigureAwait(false);

            var items = entries.Select(ProjectWorkflow).ToList();
            return JsonSerializer.Serialize(items, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 搜索本地节点目录缓存 —— 返回 JSON 文本(命中节点数组)。
    /// </summary>
    /// <param name="query">搜索关键词,必填且非空白。</param>
    /// <param name="limit">返回条数上限,默认 50,上限 500。</param>
    /// <param name="ct">取消令牌。</param>
    public Task<string> CatalogSearchAsync(string query, int limit = 50, CancellationToken ct = default)
        => McpToolRunner.RunAsync(() =>
        {
            var trimmed = query?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
            {
                throw new ArgumentException("query 不能为空 —— 请提供要搜索的关键词", nameof(query));
            }

            if (limit is < 1 or > 500)
            {
                throw new ArgumentOutOfRangeException(nameof(limit), limit, "limit 必须在 1-500 之间");
            }

            var entries = _catalog.Search(trimmed, limit);
            var items = entries.Select(ProjectCatalog).ToList();
            return Task.FromResult(JsonSerializer.Serialize(items, McpToolRunner.JsonOpts));
        }, ct);

    // —— 领域模型 → AI 面向 DTO 的投影 ————————————————————————————————

    /// <summary>
    /// <c>ModelEntry</c> → DTO。
    /// <para><b>刻意不投影 <c>Version.Parent</c></b> —— 那是 UI 用的回指(指回 ModelEntry),
    /// 序列化出来既是循环引用,也是 AI 完全用不上的冗余。</para>
    /// </summary>
    private static ModelSearchItem ProjectModel(ModelEntry entry) => new(
        Source: entry.Source.ToString(),
        SourceId: entry.SourceId,
        Title: entry.Title,
        Kind: entry.Kind.ToString(),
        BaseModel: entry.BaseModel,
        Author: entry.Author,
        NsfwKind: entry.NsfwKind.ToString(),
        DownloadCount: entry.DownloadCount,
        RatingStars: entry.RatingStars,
        Tags: entry.Tags,
        SourceUrl: entry.SourceUrl,
        PreviewImageUrl: entry.PreviewImageUrl,
        Versions: entry.Versions.Select(ProjectVersion).ToList());

    /// <summary><c>ModelVersionEntry</c> → DTO(丢掉 <c>Parent</c> 回指)。</summary>
    private static ModelVersionItem ProjectVersion(ModelVersionEntry version) => new(
        Id: version.Id,
        Name: version.Name,
        SizeBytes: version.SizeBytes,
        PrimaryDownloadUrl: version.PrimaryDownloadUrl,
        PrimaryFileName: version.PrimaryFileName,
        PrimaryFileFormat: version.PrimaryFileFormat,
        Files: version.Files.Select(f => new ModelFileItem(
            Name: f.Name,
            Format: f.Format,
            SizeBytes: f.SizeBytes,
            DownloadUrl: f.DownloadUrl,
            IsPrimary: f.IsPrimary)).ToList());

    /// <summary><c>WorkflowEntry</c> → DTO。</summary>
    private static WorkflowSearchItem ProjectWorkflow(WorkflowEntry entry) => new(
        Source: entry.Source.ToString(),
        SourceId: entry.SourceId,
        Title: entry.Title,
        Description: entry.Description,
        Author: entry.Author,
        DownloadCount: entry.DownloadCount,
        Tags: entry.Tags,
        RequiredNodes: entry.RequiredNodes,
        SourceUrl: entry.SourceUrl,
        WorkflowJsonUrl: entry.WorkflowJsonUrl,
        PreviewImageUrl: entry.PreviewImageUrl,
        PublishedAt: entry.PublishedAt);

    /// <summary>
    /// <c>CatalogEntry</c> → DTO。
    /// <para>领域模型上 <c>Author</c> / <c>Description</c> / <c>PipRequirements</c> 带
    /// <c>[JsonIgnore]</c>(给 XAML 绑定用,不走 JSON),直接序列化会让 AI 看不到 ——
    /// 这里显式投影出来。</para>
    /// </summary>
    private static CatalogSearchItem ProjectCatalog(CatalogEntry entry) => new(
        Package: entry.Package,
        SourceUrl: entry.SourceUrl,
        LatestVersion: entry.LatestVersion,
        Author: entry.Author,
        Description: entry.Description,
        InstallType: entry.InstallType,
        Reference: entry.Reference,
        LastUpdate: entry.LastUpdate,
        License: entry.License,
        Tags: entry.Tags,
        Stars: entry.Stars,
        Downloads: entry.Downloads,
        Deprecated: entry.Deprecated,
        PythonCompat: entry.PythonCompat,
        OsCompat: entry.OsCompat,
        HtmlUrl: entry.HtmlUrl,
        Homepage: entry.Homepage);
}

// —— AI 面向的 DTO(字段名 snake_case,让 AI 读得直白)———————————————————

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<c>model_search</c> 的 <c>sourceFilter</c> 参数取值。
///
/// <para><b>为什么不直接暴露领域枚举 <c>ModelSourceKind</c></b>(fix round 1 / #10):
/// 领域枚举带一个哨兵值 <c>Unknown = 3</c> —— 它是「解析不出来」的<b>内部标记</b>,
/// 不是合法的来源筛选值。若直接拿它当 tool 参数,SDK 生成的 JSON schema 会把
/// <c>"Unknown"</c> 一起列进枚举 ⇒ AI 传 <c>"Unknown"</c> 匹配不到任何 source
/// ⇒ <b>静默返回空数组</b>(AI 以为「没搜到」,实际是参数非法)。</para>
///
/// <para>本枚举只列三个真来源 ⇒ schema 枚举与 description 承诺完全一致,语义无歧义。</para>
/// </summary>
public enum ModelSourceFilter
{
    /// <summary>CivitAI 模型市场。</summary>
    CivitAi = 0,

    /// <summary>HuggingFace 模型市场。</summary>
    HuggingFace = 1,

    /// <summary>ModelScope(魔搭)模型市场。</summary>
    ModelScope = 2,
}

/// <summary>v1.0.0.x (2026-11-01) T4:<c>model_search</c> 的单条命中模型。</summary>
/// <param name="Source">来源(CivitAi / HuggingFace / ModelScope)。</param>
/// <param name="SourceId">来源内的模型 id。</param>
/// <param name="Title">模型标题。</param>
/// <param name="Kind">模型类型(Checkpoint / LORA / VAE / …)。</param>
/// <param name="BaseModel">基础模型(SDXL / Flux / …),可能为空。</param>
/// <param name="Author">作者,可能为空。</param>
/// <param name="NsfwKind">NSFW 分级(SFW / Mature / NSFW / None)。</param>
/// <param name="DownloadCount">下载数,来源没给时为 null。</param>
/// <param name="RatingStars">评分,来源没给时为 null。</param>
/// <param name="Tags">标签列表。</param>
/// <param name="SourceUrl">模型页面地址。</param>
/// <param name="PreviewImageUrl">预览图地址,可能为空。</param>
/// <param name="Versions">可下载版本列表。</param>
public sealed record ModelSearchItem(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("source_id")] string SourceId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("base_model")] string? BaseModel,
    [property: JsonPropertyName("author")] string? Author,
    [property: JsonPropertyName("nsfw_kind")] string NsfwKind,
    [property: JsonPropertyName("download_count")] int? DownloadCount,
    [property: JsonPropertyName("rating_stars")] double? RatingStars,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags,
    [property: JsonPropertyName("source_url")] string SourceUrl,
    [property: JsonPropertyName("preview_image_url")] string? PreviewImageUrl,
    [property: JsonPropertyName("versions")] IReadOnlyList<ModelVersionItem> Versions);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>model_search</c> 的单个可下载版本。</summary>
/// <param name="Id">版本全局唯一 id。</param>
/// <param name="Name">版本显示名(如 "v5.0 fp16")。</param>
/// <param name="SizeBytes">主文件体积(字节)。</param>
/// <param name="PrimaryDownloadUrl">主文件下载地址。</param>
/// <param name="PrimaryFileName">主文件名。</param>
/// <param name="PrimaryFileFormat">主文件格式。</param>
/// <param name="Files">该版本的全部文件。</param>
public sealed record ModelVersionItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("primary_download_url")] string PrimaryDownloadUrl,
    [property: JsonPropertyName("primary_file_name")] string PrimaryFileName,
    [property: JsonPropertyName("primary_file_format")] string PrimaryFileFormat,
    [property: JsonPropertyName("files")] IReadOnlyList<ModelFileItem> Files);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>model_search</c> 的单个文件。</summary>
/// <param name="Name">文件名。</param>
/// <param name="Format">文件格式。</param>
/// <param name="SizeBytes">体积(字节)。</param>
/// <param name="DownloadUrl">下载地址。</param>
/// <param name="IsPrimary">是否主文件。</param>
public sealed record ModelFileItem(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("format")] string Format,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("download_url")] string DownloadUrl,
    [property: JsonPropertyName("is_primary")] bool IsPrimary);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>workflow_search</c> 的单条命中工作流。</summary>
/// <param name="Source">来源(CommunityJson / CivitAi / OpenArt)。</param>
/// <param name="SourceId">来源内的工作流 id。</param>
/// <param name="Title">标题。</param>
/// <param name="Description">描述,可能为空。</param>
/// <param name="Author">作者,可能为空。</param>
/// <param name="DownloadCount">下载数,来源没给时为 null。</param>
/// <param name="Tags">标签列表。</param>
/// <param name="RequiredNodes">所需节点 id 列表。</param>
/// <param name="SourceUrl">工作流页面地址。</param>
/// <param name="WorkflowJsonUrl">工作流 JSON 下载地址。</param>
/// <param name="PreviewImageUrl">预览图地址,可能为空。</param>
/// <param name="PublishedAt">发布时间,来源没给时为 null。</param>
public sealed record WorkflowSearchItem(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("source_id")] string SourceId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("author")] string? Author,
    [property: JsonPropertyName("download_count")] int? DownloadCount,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags,
    [property: JsonPropertyName("required_nodes")] IReadOnlyList<string> RequiredNodes,
    [property: JsonPropertyName("source_url")] string SourceUrl,
    [property: JsonPropertyName("workflow_json_url")] string WorkflowJsonUrl,
    [property: JsonPropertyName("preview_image_url")] string? PreviewImageUrl,
    [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>catalog_search</c> 的单条命中节点。</summary>
/// <param name="Package">节点包名。</param>
/// <param name="SourceUrl">来源地址。</param>
/// <param name="LatestVersion">最新版本,可能为空。</param>
/// <param name="Author">作者,可能为空。</param>
/// <param name="Description">描述,可能为空。</param>
/// <param name="InstallType">安装方式(git / pip 等),可能为空。</param>
/// <param name="Reference">来源引用(reference 字段),可能为空。</param>
/// <param name="LastUpdate">来源侧的最后更新时间,可能为空。</param>
/// <param name="License">license,可能为空。</param>
/// <param name="Tags">标签列表。</param>
/// <param name="Stars">star 数。</param>
/// <param name="Downloads">下载数。</param>
/// <param name="Deprecated">是否已废弃。</param>
/// <param name="PythonCompat">兼容的 Python 版本列表。</param>
/// <param name="OsCompat">兼容的操作系统列表。</param>
/// <param name="HtmlUrl">项目主页地址,可能为空。</param>
/// <param name="Homepage">项目站点地址,可能为空。</param>
public sealed record CatalogSearchItem(
    [property: JsonPropertyName("package")] string Package,
    [property: JsonPropertyName("source_url")] string SourceUrl,
    [property: JsonPropertyName("latest_version")] string? LatestVersion,
    [property: JsonPropertyName("author")] string? Author,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("install_type")] string? InstallType,
    [property: JsonPropertyName("reference")] string? Reference,
    [property: JsonPropertyName("last_update")] string? LastUpdate,
    [property: JsonPropertyName("license")] string? License,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags,
    [property: JsonPropertyName("stars")] int Stars,
    [property: JsonPropertyName("downloads")] int Downloads,
    [property: JsonPropertyName("deprecated")] bool Deprecated,
    [property: JsonPropertyName("python_compat")] IReadOnlyList<string> PythonCompat,
    [property: JsonPropertyName("os_compat")] IReadOnlyList<string> OsCompat,
    [property: JsonPropertyName("html_url")] string? HtmlUrl,
    [property: JsonPropertyName("homepage")] string? Homepage);
