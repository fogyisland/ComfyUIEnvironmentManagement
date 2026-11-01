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

public enum ModelSourceKind { CivitAi = 0, HuggingFace = 1, ModelScope = 2, Unknown = 3 }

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

public enum ModelNsfwKind { SFW = 0, Mature, NSFW, None = 3 }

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

    /// <summary>v1.0.0.x (2026-09-23) T54:把 ModelKind 翻译成用户友好标签("Lora" / "Checkpoint"
    /// 等),用于 Marketplace CopyDownloadUrl 3-line 输出的第一行 + Downloads ImportPreview 文案。
    /// Unknown / Other 一律回 "Other"(让 sink 走 Dialog 路径,符合 T52 v5 spec §4.7 ruling 2)。
    /// 单一真源,替代 DownloadsViewModel.MapKindToUserFriendlyName 私有重复实现。</summary>
    public static string ToFriendlyName(this ModelKind kind) => kind switch
    {
        ModelKind.LORA => "Lora",
        ModelKind.Checkpoint => "Checkpoint",
        ModelKind.VAE => "VAE",
        ModelKind.Controlnet => "Controlnet",
        ModelKind.TextualInversion => "TextualInversion",
        ModelKind.Upscaler => "Upscaler",
        ModelKind.Hypernetwork => "Hypernetwork",
        ModelKind.Diffusers => "Diffusers",
        ModelKind.Other => "Other",
        _ => "Other",  // Unknown / fallback → "Other" 触发 sink Dialog 路径
    };

    /// <summary>
    /// v1.0.0.x (2026-11-01) 显示型标签 —— 与 <see cref="ToFriendlyName"/> 是**两个不同契约**,
    /// 不能合并。
    ///
    /// 背景:bloat audit T3.2(<c>f823fc304</c>)把
    /// <c>ModelKindToFriendlyNameConverter</c> 里的 7-case map 删掉,改委托
    /// <see cref="ToFriendlyName"/>,并在注释里断言「ModelKind enum 当前无 Unknown value,
    /// 实际无差异」。**该断言是错的** —— <see cref="ModelKind.Unknown"/> 是 enum 的
    /// **默认值 0**(见上方 enum 定义),<c>new ImportedModel()</c> / 反序列化的默认
    /// Kind 都会落在它上面,生产路径真实可达。T3.2 之后 chip 显示从 "Unknown" 变成
    /// "Other",违反 T53 契约。
    ///
    /// 两个标签的语义区别:
    /// - <see cref="ToFriendlyName"/> = **分类回环标签**(写进剪贴板 / 落库,需要能被
    ///   下游回解析)。Unknown 必须塌成 "Other",让 Downloads sink 认不出来、走 Dialog
    ///   让用户补选(T54 + T52 v5 spec §4.7 ruling 2)。
    /// - 本方法 = **纯展示标签**(给用户看「我们对这个模型知道什么」)。Unknown 就该
    ///   老实显示 "Unknown",不该被伪装成已分类的 "Other"。
    ///
    /// 单一真源仍在 <see cref="ModelKindExtensions"/>(新增枚举只改本类一处)。
    /// </summary>
    public static string ToDisplayLabel(this ModelKind kind) => kind switch
    {
        ModelKind.Unknown => "Unknown",
        _ => kind.ToFriendlyName(),
    };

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
