using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace ComfyUI.Manager.Models;

/// <summary>v0.6.20:模型市场聚合模型 — 来自任意 source 的单条 model 记录。
/// 1 个 ModelEntry = 1 张卡片,内含所有 ModelVersions(per-version checkbox 多选)。</summary>
public class ModelEntry
{
    [JsonPropertyName("source")] public ModelSourceKind Source { get; init; }
    [JsonPropertyName("source_id")] public string SourceId { get; init; } = "";        // CivitAI model id
    [JsonPropertyName("source_url")] public string SourceUrl { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("author")] public string? Author { get; init; }
    [JsonPropertyName("author_url")] public string? AuthorUrl { get; init; }
    [JsonPropertyName("kind")] public ModelKind Kind { get; init; }                     // parsed from "type"
    [JsonPropertyName("base_model")] public string? BaseModel { get; init; }
    [JsonPropertyName("nsfw_kind")] public ModelNsfwKind NsfwKind { get; init; }         // parsed from nsfwLevel
    [JsonPropertyName("nsfw_level")] public int? NsfwLevel { get; init; }
    [JsonPropertyName("download_count")] public int? DownloadCount { get; init; }
    [JsonPropertyName("rating_count")] public int? RatingCount { get; init; }
    [JsonPropertyName("rating_stars")] public double? RatingStars { get; init; }
    [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; init; }
    [JsonPropertyName("tags")] public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    [JsonPropertyName("preview_image_url")] public string? PreviewImageUrl { get; init; }
    [JsonPropertyName("versions")] public IReadOnlyList<ModelVersionEntry> Versions { get; init; } = Array.Empty<ModelVersionEntry>();
}

public enum ModelSourceKind { CivitAi = 0, HuggingFace = 1, ModelScope = 2 }

public enum ModelKind
{
    Unknown = 0,
    Checkpoint,
    LORA,
    VAE,
    Controlnet,
    TextualInversion,
    Upscaler,
    Hypernetwork,
    /// <summary>v1.0.0 T12:Hugging Face Diffusers / 多文件文件夹模型 (model_index.json + unet/ + text_encoder/ 等)。
    /// 检测由 ModelFilesystemScanner 在 kindDir 子目录内进行 — 同子目录有 model_index.json 即视为 1 个 Diffusers 模型卡,
    /// 不再递归 per-file 扫 unet/ 等子目录的 .safetensors。</summary>
    Diffusers,
    Other,
}

public enum ModelNsfwKind { SFW = 0, Mature, NSFW }

/// <summary>v0.6.22+:CivitAI sort 参数 — 用户 2026-08-20 反馈"搜索似乎只传递关键词,
/// 不传递其他参数"。CivitAI API 的 sort 值大小写敏感 — 直接用 enum 名当 API value。</summary>
public enum CivitAiSort { Newest, MostDownloaded, TopRated, MostLiked, MostDiscussed }

/// <summary>v0.6.22+:CivitAI period 参数 — 跟 sort 配合缩小时间范围。</summary>
public enum CivitAiPeriod { AllTime, Year, Month, Week, Day }

/// <summary>
/// v0.6.22+:CivitAI baseModel chip 选项 — 用户 2026-08-20 反馈"模型参数是不是也可以传递?
/// 也就是 base model 列出常规可用的 Model 类型"。列出 CivitAI 官方 baseModel 枚举的
/// 常用值,All = 不过滤(API 不加 baseModels= 参数)。
/// 每个 enum 名映射到 CivitAI baseModel 字符串(见 <see cref="ApiValue"/>)。
/// HF 不支持 baseModel API,枚举仍可见以便 VM 状态保留;切到 HF 时 chip 整行折叠。
/// </summary>
public enum CivitAiBaseModel
{
    All,
    SD_1_5,
    SD_2_1,
    SD_3,
    SD_3_5,
    SD_3_5_Large,
    SDXL_1_0,
    Flux_1_D,
    Flux_1_Schnell,
    Pony,
    Pony_V6_XL,
    Stable_Cascade,
    HiDream,
    Kolors,
    Wan_Video,
    Hunyuan_Video,
    CogVideoX,
    LTXV,
    Mochi,
    Pixart,
    AuraFlow,
}

public static class CivitAiBaseModelExtensions
{
    /// <summary>Enum → CivitAI baseModel 字符串。All = null(API 不加 baseModels= 参数)。</summary>
    public static string? ApiValue(this CivitAiBaseModel m) => m switch
    {
        CivitAiBaseModel.All => null,
        CivitAiBaseModel.SD_1_5 => "SD 1.5",
        CivitAiBaseModel.SD_2_1 => "SD 2.1",
        CivitAiBaseModel.SD_3 => "SD 3",
        CivitAiBaseModel.SD_3_5 => "SD 3.5",
        CivitAiBaseModel.SD_3_5_Large => "SD 3.5 Large",
        CivitAiBaseModel.SDXL_1_0 => "SDXL 1.0",
        CivitAiBaseModel.Flux_1_D => "Flux.1 D",
        CivitAiBaseModel.Flux_1_Schnell => "Flux.1 Schnell",
        CivitAiBaseModel.Pony => "Pony",
        CivitAiBaseModel.Pony_V6_XL => "Pony V6 XL",
        CivitAiBaseModel.Stable_Cascade => "Stable Cascade",
        CivitAiBaseModel.HiDream => "HiDream",
        CivitAiBaseModel.Kolors => "Kolors",
        CivitAiBaseModel.Wan_Video => "Wan Video",
        CivitAiBaseModel.Hunyuan_Video => "Hunyuan Video",
        CivitAiBaseModel.CogVideoX => "CogVideoX",
        CivitAiBaseModel.LTXV => "LTXV",
        CivitAiBaseModel.Mochi => "Mochi",
        CivitAiBaseModel.Pixart => "Pixart",
        CivitAiBaseModel.AuraFlow => "AuraFlow",
        _ => null,
    };

    /// <summary>CivitAI baseModel 字符串 → enum 形式(给 VM 当 chip 默认值)。
    /// null / 空 / 找不到 → All。</summary>
    public static CivitAiBaseModel FromApi(string? apiValue)
    {
        if (string.IsNullOrWhiteSpace(apiValue)) return CivitAiBaseModel.All;
        foreach (var m in Enum.GetValues<CivitAiBaseModel>())
        {
            if (string.Equals(m.ApiValue(), apiValue, StringComparison.OrdinalIgnoreCase))
                return m;
        }
        return CivitAiBaseModel.All;
    }
}

/// <summary>v0.6.20:per-version 选中单位。Id 全局唯一 = "{SourceKind}:{ModelId}:{VersionId}"。
/// 1 个 ModelVersionEntry 对应 1 个可下载的具体文件 + meta.json sidecar。</summary>
public class ModelVersionEntry
{
    public string Id { get; init; } = "";                                               // "{CivitAi}:{modelId}:{versionId}"
    public ModelEntry Parent { get; init; } = null!;
    public string SourceVersionId { get; init; } = "";                                  // CivitAI modelVersionId
    public string Name { get; init; } = "";                                              // e.g. "v5.0 fp16"
    public string? BaseModel { get; init; }
    public long SizeBytes { get; init; }                                                 // primary file size
    public string PrimaryDownloadUrl { get; init; } = "";                                // primary file downloadUrl
    public IReadOnlyList<ModelFile> Files { get; init; } = Array.Empty<ModelFile>();
    public DateTimeOffset? PublishedAt { get; init; }
    public bool IsEarlyAccess { get; init; }

    // v0.6.22+:UI 显示辅助 — 主文件名(从 Files[0] 取) + 可读大小。XAML 卡片直接绑。
    // 用户 2026-08-20 反馈"没有下载的地址" — 卡片需要显示文件信息 + URL 入口。
    public string PrimaryFileName => Files?.FirstOrDefault()?.Name ?? "";
    public string PrimaryFileFormat => Files?.FirstOrDefault()?.Format ?? "";

    /// <summary>人类可读文件大小(B / KB / MB / GB)。空时返 "" 让 XAML 跳过显示。</summary>
    public string SizeDisplay => SizeBytes <= 0 ? "" : FormatSize(SizeBytes);

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F1} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }
}

public class ModelFile
{
    public string Name { get; init; } = "";                                              // e.g. "model.safetensors"
    public string Format { get; init; } = "";                                            // "Safe Tensor" / "PickleTensor" / "ONNX" / "Other"
    public long SizeBytes { get; init; }
    public string DownloadUrl { get; init; } = "";
    public bool IsPrimary { get; init; }                                                 // marked primary in API
}

/// <summary>v0.6.20:filesystem 扫描出来的"已下载"状态(无 DB)。
/// SubfolderName = "<version-slug>-<vid8>"(per-version subfolder,collision suffix -1/-2 已 strip)。
/// v1.0.0.x T48:strip 到 file-list-only — 移除 Hash / MatchedDetail / MatchSource 3 字段
/// (civitai hash matching chain 整链被 T48 task 1 删除,不再需要这些 metadata)。</summary>
public class DownloadedModel
{
    public string SubfolderName { get; init; } = "";
    public string FullPath { get; init; } = "";
    public ModelKind Kind { get; init; }
    public string? Title { get; init; }
    public string Source { get; init; } = "";
    public string SourceId { get; init; } = "";
    public string SourceVersionId { get; init; } = "";
    public DateTime DownloadedAt { get; init; }
    /// <summary>v1.0.0 T10:absolute path to local preview image (sibling scan via BuildFlatModel).
    /// meta.json 路径(marketplace 下载)永远 null — 不扫本地 preview。</summary>
    public string? PreviewImagePath { get; init; }
}

/// <summary>v1.0.0:本地模型 UI 卡片 record — ViewModel 用,View 直接绑。
/// 跟 <see cref="DownloadedModel"/> 不同:<see cref="DownloadedModel"/> 是 scanner emit 的
/// per-file 记录(per-version),本 record 是按 <see cref="SourceId"/> group 后的 per-model 卡片
/// (per-model + version count + latest mtime)。
/// v1.0.0.x T48:strip 到 file-list-only — 移除 Hash / MatchedDetail / MatchSource /
/// LocalPathOverride 4 字段(civitai hash matching chain + local path override 表
/// 整链被 T48 task 1 删除,UI 不再需要这些 metadata)。</summary>
public sealed record LocalModelCard(
    /// <summary>v1.0.0 T-D5:GroupToCards group key,从 DownloadedModel 透传。用来 streaming Phase 2
    /// 按 SourceId 就地找到对应 card 做 match status 更新(其他字段 Title / Kind / VersionCount
    /// 不变 — Phase 1 已经填好)。</summary>
    string SourceId,
    string Title,
    ModelKind Kind,
    string Source,
    int VersionCount,
    DateTime? LatestDownloadedAt,
    string? SourceUrl,
    string? PreviewImagePath,
    /// <summary>v1.0.0.x (2026-09-17) T47:模型文件的绝对路径(从 <see cref="DownloadedModel.FullPath"/>
    /// 透传到 card)。所有 ContextMenu 7 命令(Star 收藏 / Open Folder / Copy Hash /
    /// Reload Hash / Refresh Metadata / Copy FileName / Delete)都通过 <c>card.SourcePath</c>
    /// 定位磁盘文件 — DB 表 <c>model_stars.source_path</c> 的 PK 也是这条路径。
    /// T4 plan §Step 1 此前计划加此字段,本 task (T3) 因 7 命令 hard-require 提前加入 record
    /// 末尾(default <c>""</c> 保证向后兼容现有 caller)。</summary>
    string SourcePath = "",
    /// <summary>v1.0.0.x (2026-09-17) T47:磁盘文件字节数(给 List 视图 Size 列显示)。
    /// 当前从磁盘 stat 拿(scan 时填到 <see cref="DownloadedModel"/> 的扩展字段,GroupToCards
    /// 透传)。Default 0(0 = unknown,UI 走 N/A)。</summary>
    long FileSize = 0,
    /// <summary>v1.0.0.x (2026-09-17) T47:Star 收藏状态 — VM 在 LoadFromDb 末尾根据
    /// <c>StarredModelsRepository.GetAll()</c> 注入到每张 card。non-INPC(record 不可变,
    /// ToggleStarCommand 通过 <c>with</c> 替换 instance 触发 WPF rebind)。
    /// 派生字段所以用 Factory 模式 — <c>card.WithIsStarred(true/false)</c> 替换成新 record,
    /// 旧 instance 走 FilteredModels IndexOf 定位替换。</summary>
    bool IsStarred = false)
{
    /// <summary>v1.0.0.x (2026-09-17) T47:LocalModelsViewModel.GroupToCards 时填 SourcePath
    /// 后用旧 card 找 index 替换(保留其他字段不变) — 跟 WithIsStarred 同款 record factory pattern。</summary>
    public LocalModelCard WithSourcePath(string sourcePath)
        => this with { SourcePath = sourcePath ?? "" };

    /// <summary>v1.0.0.x (2026-09-17) T47:重新计算文件大小后用旧 card 找 index 替换。
    /// 跟 <see cref="WithSourcePath"/> 同款 record factory pattern,
    /// record positional `with` 保证其他字段不变。</summary>
    public LocalModelCard WithFileSize(long fileSize)
        => this with { FileSize = fileSize };

    /// <summary>v1.0.0.x (2026-09-17) T47:ToggleStarCommand 执行后用旧 card 找 index 替换,
    /// 触发 FilteredModels ObservableCollection 重新渲染(non-INPC 走 reference replace)。
    /// <c>_starredPaths</c> HashSet 在 VM 同步更新避免下次 LoadFromDb 又把它 flip 回去。</summary>
    public LocalModelCard WithIsStarred(bool isStarred)
        => this with { IsStarred = isStarred };

    /// <summary>
    /// v1.0.0.x (2026-09-17) T46:LocalModelsView 搜索框用的「全部可搜索字段」拼接字符串
    /// (参考 SwarmUI models.js:826 风格 — 不规范 Trim/标点,直接拼 + lowercase,
    /// OrdinalIgnoreCase 配合 String.Contains 命中)。
    ///
    /// v1.0.0.x T48:strip 到 file-list-only — 移除 MatchedDetail.* 字段(T48 task 1
    /// 删除了整个 civitai hash matching 链)。拼接字段(按 spec §3.2):Name → SourceId
    /// (最近等价物)、Title、Source、Kind。
    /// SubfolderName 在 LocalModelCard 不存在(是 DownloadedModel 字段)。
    /// 缺哪个跳哪个 — null/empty 自动忽略。
    /// 派生属性:每次访问重算,单卡 < 1KB;1000 卡 < 1MB,WPF 字符串 interning 进一步降低。
    /// </summary>
    public string SearchableText
    {
        get
        {
            var parts = new List<string?>(4)
            {
                SourceId,
                Title,
                Source,
                Kind.ToString(),
            };
            return string.Join(" ", parts.Where(s => !string.IsNullOrEmpty(s)))
                .ToLowerInvariant();
        }
    }

    /// <summary>
    /// v1.0.0.x T48:卡片显示用的 Title — 简化到直接走 scanner 写的本地 Title。
    /// v1.0.0.x (2026-09-17) T46i.2 原版优先 CivitAI 查到的真实 title
    /// (MatchedDetail.Title 非空时),否则回退到 scanner 写的本地子目录名(Title)。
    /// T48 删除了 MatchedDetail,DisplayTitle 现在直接返回 Title ?? ""。
    /// </summary>
    public string DisplayTitle => Title ?? "";
}

/// <summary>v0.6.20:meta.json sidecar 反序列化形状。
/// DownloadAsync 写,FilesystemScanner 读。其他字段 forward-compatible。</summary>
public class ModelMetaSidecar
{
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("kind")] public ModelKind Kind { get; set; }
    [JsonPropertyName("base_model")] public string? BaseModel { get; set; }
    [JsonPropertyName("author")] public string? Author { get; set; }
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("source_id")] public string SourceId { get; set; } = "";
    [JsonPropertyName("source_version_id")] public string SourceVersionId { get; set; } = "";
    [JsonPropertyName("source_url")] public string SourceUrl { get; set; } = "";
    [JsonPropertyName("primary_filename")] public string PrimaryFilename { get; set; } = "";
    [JsonPropertyName("size_bytes")] public long SizeBytes { get; set; }
    [JsonPropertyName("nsfw_level")] public int NsfwLevel { get; set; }
    [JsonPropertyName("downloaded_at")] public DateTime DownloadedAt { get; set; }
}

/// <summary>v0.6.20:Kind → ComfyUI standard subfolder 映射。
/// Public,供 Downloader / Symlinker / FilesystemScanner 共享。</summary>
public static class ModelKindExtensions
{
    private static readonly Dictionary<ModelKind, string> KindToSubfolder = new()
    {
        [ModelKind.Checkpoint] = "checkpoints",
        [ModelKind.LORA] = "loras",
        [ModelKind.VAE] = "vae",
        [ModelKind.Controlnet] = "controlnet",
        [ModelKind.TextualInversion] = "embeddings",
        [ModelKind.Upscaler] = "upscale_models",
        [ModelKind.Hypernetwork] = "hypernetworks",
        [ModelKind.Unknown] = "other",
        [ModelKind.Other] = "other",
    };

    public static string ToComfyUiSubfolder(this ModelKind kind) =>
        KindToSubfolder.TryGetValue(kind, out var s) ? s : "other";

    /// <summary>v0.6.20:从 CivitAI "type" 字符串解析 Kind(case-insensitive, normalized)。</summary>
    public static ModelKind ParseKind(string? typeString)
    {
        if (string.IsNullOrWhiteSpace(typeString)) return ModelKind.Other;
        return typeString.Trim().ToLowerInvariant() switch
        {
            "checkpoint" => ModelKind.Checkpoint,
            "lora" or "lyocris" => ModelKind.LORA,
            "vae" => ModelKind.VAE,
            "controlnet" => ModelKind.Controlnet,
            "textualinversion" => ModelKind.TextualInversion,
            "upscaler" or "esrgan" or "realesrgan" => ModelKind.Upscaler,
            "hypernetwork" => ModelKind.Hypernetwork,
            _ => ModelKind.Other,
        };
    }

    /// <summary>v0.6.20:从 CivitAI nsfwLevel / nsfw bool 解析 NsfwKind。
    /// nsfwLevel 0/1 → SFW;2 → Mature;3+ → NSFW。nsfwLevel 缺失但 nsfw=true → Mature;nsfw false → SFW。</summary>
    public static ModelNsfwKind ParseNsfwKind(int? nsfwLevel, bool? nsfwBool)
    {
        if (nsfwLevel.HasValue)
        {
            if (nsfwLevel.Value <= 1) return ModelNsfwKind.SFW;
            if (nsfwLevel.Value == 2) return ModelNsfwKind.Mature;
            return ModelNsfwKind.NSFW;
        }
        if (nsfwBool == true) return ModelNsfwKind.Mature;
        return ModelNsfwKind.SFW;
    }

    /// <summary>v0.6.20:Slug 生成 + 8-char id 拼成 "<slug>-<id8>"。
    /// Slug = lowercase, non-[a-z0-9-] → '-', collapse repeated '-', trim。
    /// Id8 = first 8 chars of source id (pad if shorter than 8)。..</summary>
    public static string ToSlugId(string title, string sourceId)
    {
        var slug = (title ?? "").ToLowerInvariant();
        var sb = new System.Text.StringBuilder(slug.Length);
        char last = '\0';
        foreach (var c in slug)
        {
            // v0.6.20 T10 polish:collapse dead-condition ternary. alnum→c, all other→'-'
            // (covers '-', ' ', '_' uniformly). Behavior unchanged.
            var ch = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ? c : '-';
            if (ch == '-' && last == '-') continue;
            sb.Append(ch);
            last = ch;
        }
        var trimmed = sb.ToString().Trim('-');
        if (string.IsNullOrEmpty(trimmed)) trimmed = "model";
        var id8 = (sourceId ?? "").Length >= 8 ? (sourceId ?? "").Substring(0, 8) : (sourceId ?? "").PadRight(8, '0');
        return $"{trimmed}-{id8}";
    }
}
