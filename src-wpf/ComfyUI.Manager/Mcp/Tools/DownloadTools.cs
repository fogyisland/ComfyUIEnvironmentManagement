using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<b>L2 写 tool —— 模型下载 / 下载入队</b>(2 个:
/// <c>model_download</c> / <c>downloads_enqueue</c>)。
///
/// <para><b>形状</b>:非静态 <c>sealed</c> 类 + <b>构造注入</b> + 公开实例方法。</para>
///
/// <para><b>🔴 入参形状 = <c>(query, versionId, kind)</c></b>(Ruling 103):
/// 模型市场<b>没有「按 id 取详情」的 API</b>(<c>IModelSource</c> 只有 <c>SearchPageAsync</c> /
/// <c>SearchAsync</c>),而 <c>ModelEntry</c> / <c>ModelVersionEntry</c> <b>不落 SQLite</b>
/// ⇒ AI 不能直接传领域对象。
/// ⇒ tool 内部先按 <c>query</c> 搜出候选,再按 <c>versionId</c> 精确匹配
/// (<c>ModelVersionEntry.Id</c> 的格式是 <c>"{Source}:{modelId}:{versionId}"</c> ⇒ 全局唯一且稳定)。</para>
///
/// <para><b>🔴 路径一律不让 AI 传</b>(红线 3 / Ruling 104 / Ruling 108):
/// <c>model_download</c> 的 <c>modelsDir</c> 与 <c>downloads_enqueue</c> 的 <c>targetPath</c>
/// 都由 tool 内部算 —— AI 传绝对路径等于让它往任意位置写文件(路径穿越 / 写进系统目录)。
/// ⇒ <c>Settings.DefaultModelsDirectory</c> 为空 ⇒ <c>INVALID_ARGUMENT</c>(提示先去设置里填模型目录)。</para>
///
/// <para><b>🔴 NSFW 必须尊重用户设置</b>(Ruling 104):
/// <c>ModelMarketplaceService.LoadAllAsync</c> 的<b>所有重载默认 <c>includeNsfw: true</c></b>
/// ⇒ 直接调 ⇒ 哪怕用户在 UI 里明确关掉了 NSFW,NSFW 模型也会被搜到
/// ⇒ 用户以为关掉了,其实没关。
/// ⇒ 这里<b>显式传</b> <c>includeNsfw: Settings.EnableNsfwInMarketplace</c>,
/// 且<b>不</b>给 AI 暴露 NSFW 开关(那是用户的选择,不是 AI 的)。</para>
///
/// <para><b>🔴 枚举不进 schema</b>(铁律 D):<c>kind</c> 用<b>小写字符串</b>
/// + tool 层显式映射,不让 AI 猜整数。</para>
/// </summary>
public sealed class DownloadTools
{
    /// <summary>模型下载 tool 名。</summary>
    public const string ModelDownloadToolName = "model_download";

    /// <summary>
    /// 模型下载 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para><b>🔴 必须写明「可能耗时较久」</b>(Ruling 108):下载是同步阻塞的,
    /// 大模型几个 G ⇒ MCP 请求线程会被占住很久 ⇒ AI 要有预期。</para>
    /// </summary>
    public const string ModelDownloadToolDescription =
        "把模型市场里的某个模型版本直接下载到本机的模型目录(有写副作用:会真的下载几个 G 的文件,可能耗时较久)。"
        + "参数:query(必填,搜索关键词 —— 应与当初 model_search 用的关键词一致,否则可能搜不到);"
        + "versionId(必填,版本 id —— 取自 model_search 返回的 versions[].id,格式是 \"来源:模型id:版本id\");"
        + "kind(必填,模型类型,合法取值:checkpoint / lora / vae / controlnet / textualinversion / "
        + "upscaler / hypernetwork / diffusers / other)。"
        + "返回 JSON 字符串,含:success(是否下载成功)、model_title(模型标题)、version_id、version_name、"
        + "kind、file_path(落盘路径,成功时非空)、size_bytes(落盘字节数)、"
        + "failure_reason(失败原因,成功时为 null —— 下载失败会返回 success=false 而不是错误码)。"
        + "目标目录由应用设置里的模型目录决定(不是参数),该目录未配置时返回 INVALID_ARGUMENT。";

    /// <summary>下载入队 tool 名。</summary>
    public const string DownloadsEnqueueToolName = "downloads_enqueue";

    /// <summary>
    /// 下载入队 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para><b>🔴 目标路径不暴露</b>(Ruling 104):AI 传绝对路径 = 让它往任意位置写文件。</para>
    /// </summary>
    public const string DownloadsEnqueueToolDescription =
        "把模型市场里的某个模型版本加入应用的下载队列(有写副作用:会真的开始下载并占用网络与磁盘;"
        + "下载在后台队列里跑,可以稍后用 downloads 相关视图看进度)。"
        + "参数:query(必填,搜索关键词 —— 应与当初 model_search 用的关键词一致,否则可能搜不到);"
        + "versionId(必填,版本 id —— 取自 model_search 返回的 versions[].id,格式是 \"来源:模型id:版本id\");"
        + "kind(必填,模型类型,合法取值:checkpoint / lora / vae / controlnet / textualinversion / "
        + "upscaler / hypernetwork / diffusers / other)。"
        + "返回 JSON 字符串,含:success(是否入队成功)、item_id(队列条目 id)、title(模型标题)、"
        + "source(来源)、source_id(来源内模型 id)、version_name、kind、status(入队后的状态)、"
        + "target_path(目标文件路径,由应用按模型类型自动计算)、total_bytes(已知体积,来源没给时为 0)。"
        + "目标目录由应用设置里的模型目录决定(不是参数),该目录未配置时返回 INVALID_ARGUMENT。";

    /// <summary>
    /// 查版本时每个来源最多取多少条候选 —— 比 <c>model_search</c> 的默认(50)更宽,
    /// 目的是提高「AI 搜到的那个版本」被再次找到的概率。
    /// </summary>
    private const int VersionLookupMaxResults = 100;

    /// <summary>合法模型类型(小写字符串)—— 与 description 里承诺的清单一一对应。</summary>
    public static readonly IReadOnlyList<string> SupportedKindNames = new[]
    {
        "checkpoint",
        "lora",
        "vae",
        "controlnet",
        "textualinversion",
        "upscaler",
        "hypernetwork",
        "diffusers",
        "other",
    };

    private readonly IModelDownloader _downloader;
    private readonly IDownloadsEnqueuer _enqueuer;
    private readonly ModelMarketplaceService _marketplace;
    private readonly Settings _settings;

    /// <summary>
    /// 构造 tool 实例。
    /// </summary>
    /// <param name="downloader">模型下载端口(Ruling 109 的适配器)。</param>
    /// <param name="enqueuer">下载入队端口(Ruling 109 的适配器)。</param>
    /// <param name="marketplace">模型市场聚合服务(T12 用<b>同一个实例</b>注入)。</param>
    /// <param name="settings">应用设置 —— 取模型目录与 NSFW 开关。</param>
    public DownloadTools(
        IModelDownloader downloader,
        IDownloadsEnqueuer enqueuer,
        ModelMarketplaceService marketplace,
        Settings settings)
    {
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
        _enqueuer = enqueuer ?? throw new ArgumentNullException(nameof(enqueuer));
        _marketplace = marketplace ?? throw new ArgumentNullException(nameof(marketplace));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>
    /// 直接下载一个模型版本到本机模型目录。
    /// </summary>
    /// <param name="query">搜索关键词(必填)。</param>
    /// <param name="versionId">版本 id(必填)。</param>
    /// <param name="kind">模型类型(必填,小写字符串)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>下载结果的 JSON 字符串。</returns>
    public Task<string> ModelDownloadAsync(
        string query,
        string versionId,
        string kind,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            // 🔴 铁律 C:先答「这个版本存在吗」,再答别的。
            var resolved = await ResolveVersionAsync(query, versionId, ct).ConfigureAwait(false);
            var modelKind = ParseKind(kind);
            var modelsDir = RequireModelsDirectory();

            var outcome = await _downloader
                .DownloadAsync(resolved.Version, modelsDir, modelKind, ct)
                .ConfigureAwait(false);

            var dto = new ModelDownloadItem(
                outcome.Success,
                resolved.Entry.Title ?? string.Empty,
                resolved.Version.Id,
                resolved.Version.Name ?? string.Empty,
                modelKind.ToString(),
                outcome.FilePath,
                outcome.SizeBytes,
                outcome.FailureReason);

            return JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 把一个模型版本加入下载队列。
    /// </summary>
    /// <param name="query">搜索关键词(必填)。</param>
    /// <param name="versionId">版本 id(必填)。</param>
    /// <param name="kind">模型类型(必填,小写字符串)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>入队结果的 JSON 字符串。</returns>
    public Task<string> DownloadsEnqueueAsync(
        string query,
        string versionId,
        string kind,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var resolved = await ResolveVersionAsync(query, versionId, ct).ConfigureAwait(false);
            var modelKind = ParseKind(kind);
            var modelsDir = RequireModelsDirectory();

            // 🔴 目标路径由 tool 内部算(Ruling 104)—— 照抄 UI 的算法
            // (ViewModels/DownloadsViewModel.cs:712 BuildEnqueueTargetPath)。
            var subfolder = KindToSubfolder(modelKind);
            var fileName = ModelsPathHelper.DefaultFileName(
                resolved.Entry.Title ?? string.Empty,
                resolved.Version.Name ?? string.Empty);
            var targetPath = ModelsPathHelper.BuildTargetPath(modelsDir, subfolder, fileName);

            var outcome = _enqueuer.Enqueue(resolved.Entry, resolved.Version, modelKind, targetPath);

            var dto = new DownloadsEnqueueItem(
                true,
                outcome.ItemId,
                outcome.Title,
                outcome.Source,
                outcome.SourceId,
                outcome.VersionName,
                outcome.Kind,
                outcome.Status,
                outcome.TargetPath,
                outcome.TotalBytes);

            return JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts);
        }, ct);

    // —— 内部实现 ————————————————————————————————————————————————

    /// <summary>
    /// 按 <c>query</c> 搜出候选,再按 <c>versionId</c> 精确匹配版本。
    ///
    /// <para><b>🔴 NSFW 必须尊重用户设置</b>:显式传 <c>includeNsfw: _settings.EnableNsfwInMarketplace</c>,
    /// 绝不沿用服务层「默认 true」的旧行为。</para>
    ///
    /// <para><b>找不到 ⇒ <c>INVALID_ARGUMENT</c></b>(不是 <c>ENV_NOT_FOUND</c> 那种「目标不存在」):
    /// 错误码集合里没有「模型版本不存在」这一项,而 <c>INVALID_ARGUMENT</c> 的行动建议
    /// 恰好是「你给的 id 不对,换一个」⇒ 语义吻合。消息里带上候选 id 列表帮 AI 自我纠正。</para>
    /// </summary>
    private async Task<(ModelEntry Entry, ModelVersionEntry Version)> ResolveVersionAsync(
        string query,
        string versionId,
        CancellationToken ct)
    {
        var trimmedQuery = (query ?? string.Empty).Trim();
        if (trimmedQuery.Length == 0)
        {
            throw new ArgumentException("query 不能为空 —— 请提供当初搜索该模型用的关键词", nameof(query));
        }

        var trimmedVersionId = (versionId ?? string.Empty).Trim();
        if (trimmedVersionId.Length == 0)
        {
            throw new ArgumentException("versionId 不能为空 —— 请用 model_search 返回的 versions[].id", nameof(versionId));
        }

        var entries = await _marketplace.LoadAllAsync(
                query: trimmedQuery,
                maxResultsPerSource: VersionLookupMaxResults,
                sourceFilter: null,
                progress: null,
                includeNsfw: _settings.EnableNsfwInMarketplace,
                baseModel: null,
                ct: ct)
            .ConfigureAwait(false);

        foreach (var entry in entries)
        {
            foreach (var version in entry.Versions)
            {
                if (string.Equals(version.Id, trimmedVersionId, StringComparison.Ordinal))
                {
                    return (entry, version);
                }
            }
        }

        var candidates = entries
            .SelectMany(entry => entry.Versions)
            .Select(version => version.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Take(20)
            .ToList();

        var hint = candidates.Count == 0
            ? "(该关键词没有搜到任何版本 —— 先用 model_search 确认关键词)"
            : string.Join("、", candidates);

        throw new ArgumentException(
            $"versionId '{trimmedVersionId}' 在 query='{trimmedQuery}' 的搜索结果里不存在 —— "
            + $"请用 model_search 返回的 versions[].id。当前候选:{hint}",
            nameof(versionId));
    }

    /// <summary>
    /// 解析模型类型 —— 对外是小写字符串(铁律 D:枚举不进 schema),
    /// 非法取值 ⇒ <c>INVALID_ARGUMENT</c>。
    /// </summary>
    private static ModelKind ParseKind(string kind)
    {
        var normalized = (kind ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            throw new ArgumentException(
                "kind 不能为空 —— 合法取值:" + string.Join(" / ", SupportedKindNames),
                nameof(kind));
        }

        return normalized switch
        {
            "checkpoint" => ModelKind.Checkpoint,
            "lora" => ModelKind.LORA,
            "vae" => ModelKind.VAE,
            "controlnet" => ModelKind.Controlnet,
            "textualinversion" => ModelKind.TextualInversion,
            "upscaler" => ModelKind.Upscaler,
            "hypernetwork" => ModelKind.Hypernetwork,
            "diffusers" => ModelKind.Diffusers,
            "other" => ModelKind.Other,
            _ => throw new ArgumentException(
                $"kind '{kind}' 不是合法取值 —— 合法取值:" + string.Join(" / ", SupportedKindNames),
                nameof(kind)),
        };
    }

    /// <summary>
    /// 取模型根目录 —— 空 ⇒ <c>INVALID_ARGUMENT</c>(提示先去设置里填)。
    ///
    /// <para><b>🔴 属性名是 <c>DefaultModelsDirectory</c></b>(不是 <c>ModelsDir</c> ——
    /// 老字段 <c>models_directory</c> 在 v0.6.22+ 已硬删)。</para>
    /// </summary>
    private string RequireModelsDirectory()
    {
        var dir = (_settings.DefaultModelsDirectory ?? string.Empty).Trim();
        if (dir.Length == 0)
        {
            throw new ArgumentException(
                "模型目录未配置(Settings.DefaultModelsDirectory 为空) —— "
                + "请先在应用的设置里填好模型目录,再调用本 tool",
                "modelsDir");
        }

        return dir;
    }

    /// <summary>
    /// 模型类型 → ComfyUI 标准子目录。
    ///
    /// <para><b>照抄 UI 的映射</b>(<c>ViewModels/DownloadsViewModel.KindToSubfolder</c>,
    /// 亦即 Ruling 104 给的版本)。</para>
    ///
    /// <para><b>⚠️ 与 <c>ModelKindExtensions.ToComfyUiSubfolder</c> 的已知差异</b>:
    /// 后者的映射表<b>没有 Diffusers 这一项</b> ⇒ Diffusers 会被归到 <c>other</c>;
    /// 而 UI 与本方法把它归到 <c>diffusers</c>。
    /// ⇒ 本方法按 UI / Ruling 104 的口径(下载队列的目标目录要与 UI 一致);
    /// 而 <c>model_download</c> 走的是 <c>ModelDownloader</c> 自己的路径算法(它用
    /// <c>ToComfyUiSubfolder</c>)⇒ 同一个 Diffusers 模型经这两个 tool 会落到不同子目录。
    /// 这是**生产侧既存的差异**,本 task 不改生产代码,只在此记录。</para>
    /// </summary>
    private static string KindToSubfolder(ModelKind kind) => kind switch
    {
        ModelKind.Checkpoint => "checkpoints",
        ModelKind.LORA => "loras",
        ModelKind.VAE => "vae",
        ModelKind.Controlnet => "controlnet",
        ModelKind.TextualInversion => "embeddings",
        ModelKind.Upscaler => "upscale_models",
        ModelKind.Hypernetwork => "hypernetworks",
        ModelKind.Diffusers => "diffusers",
        _ => "other",
    };
}

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<c>model_download</c> 的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Success">是否下载成功。</param>
/// <param name="ModelTitle">模型标题。</param>
/// <param name="VersionId">版本 id。</param>
/// <param name="VersionName">版本显示名。</param>
/// <param name="Kind">模型类型(领域枚举名)。</param>
/// <param name="FilePath">落盘路径(失败时为 null)。</param>
/// <param name="SizeBytes">落盘字节数。</param>
/// <param name="FailureReason">失败原因(成功时为 null)。</param>
public sealed record ModelDownloadItem(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("model_title")] string ModelTitle,
    [property: JsonPropertyName("version_id")] string VersionId,
    [property: JsonPropertyName("version_name")] string VersionName,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("file_path")] string? FilePath,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("failure_reason")] string? FailureReason);

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<c>downloads_enqueue</c> 的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Success">是否入队成功。</param>
/// <param name="ItemId">队列条目 id。</param>
/// <param name="Title">模型标题。</param>
/// <param name="Source">来源。</param>
/// <param name="SourceId">来源内的模型 id。</param>
/// <param name="VersionName">版本显示名。</param>
/// <param name="Kind">模型类型。</param>
/// <param name="Status">入队后的状态。</param>
/// <param name="TargetPath">目标文件路径。</param>
/// <param name="TotalBytes">已知体积(来源没给时为 0)。</param>
public sealed record DownloadsEnqueueItem(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("item_id")] string ItemId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("source_id")] string SourceId,
    [property: JsonPropertyName("version_name")] string VersionName,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("target_path")] string TargetPath,
    [property: JsonPropertyName("total_bytes")] long TotalBytes);
