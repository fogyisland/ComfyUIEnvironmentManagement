using System;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型 URL → (source, identifier) 静态解析。
/// 用于 DownloadsView TextBox 智能识别 — 用户粘贴 URL 时直接调 IModelSource.GetByIdAsync 取模型详情。
/// v1.0.0.x (2026-09-22):扩展支持 CivitAI /api/download/models/{id} 下载直链 + HuggingFace
/// resolve/blob/tree 直链 — 用户"模型下载贴入 URL 提示无法识别"反馈。
/// v1.0.0.x (2026-09-22) v3:用户"也可能直接去 huggingface 下载"—— HuggingFace 下载直链
/// (/{owner}/{repo}/resolve/{ref}/{filepath}) 提取 owner/repo + 文件路径走 GetByIdAsync 拿真 Kind。
/// Recipe 镜像节点市场 fetch_repos.py(memory reference_nodelist_url_parse_recipe.md)。</summary>
public static class ModelUrlParser
{
    /// <summary>特殊 marker — 表示该 URL 是 CivitAI 下载直链(/api/download/models/{id}),
    /// 返回 identifier 是数字 model id。Caller 应当跳过 ModelSource.GetByIdAsync 拉详情,
    /// 直接走 enqueue 路径(仅 URL 即可下载)。</summary>
    public const string CivitAiDownloadMarker = "civitai-download:";

    /// <summary>v1.0.0.x (2026-09-22) v3:HuggingFace 直链 marker — 表示该 URL 是
    /// resolve/{ref}/{filepath} 下载直链,identifier 形如 "owner/repo|filepath"。Caller 拆
    /// "|" 拿到 owner/repo 走 GetByIdAsync 拿真 Kind + 真文件 entries,filepath 用于匹配
    /// 或构造 entry.File[0].Name。</summary>
    public const string HuggingFaceDownloadMarker = "huggingface-download:";

    /// <summary>v1.0.0.x (2026-09-22) v3:HuggingFace 直链解析结果。
    /// <see cref="RepoId"/> 是 owner/repo; <see cref="FilePath"/> 是 resolve/{ref}/ 后面的
    /// 路径(用作 default fileName);<see cref="SourceUrl"/> 是归一化后的 owner/repo 页面
    /// URL(走 HuggingFaceModelSource.GetByIdAsync 拉详情)。</summary>
    public sealed record HuggingFaceDownloadParse(string RepoId, string FilePath, string SourceUrl);

    public static (ModelSourceKind source, string identifier)? Parse(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != "http" && uri.Scheme != "https") return null;

        var host = uri.Host.ToLowerInvariant();
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // CivitAI: civitai.com/models/{id} 详情页 + /api/download/models/{id} 下载直链
        if (host == "civitai.com" || host == "www.civitai.com")
        {
            // 详情页 /models/{id}
            if (segments.Length >= 2 && segments[0] == "models")
                return (ModelSourceKind.CivitAi, segments[1]);
            // 下载直链 /api/download/models/{id}[?...]
            if (segments.Length >= 4 && segments[0] == "api" && segments[1] == "download" && segments[2] == "models")
                return (ModelSourceKind.CivitAi, CivitAiDownloadMarker + segments[3]);
            return null;
        }

        // HuggingFace: huggingface.co/{owner}/{repo}[/{resolve|blob|tree}/...]
        if (host == "huggingface.co")
        {
            if (segments.Length >= 2)
                return (ModelSourceKind.HuggingFace, $"{segments[0]}/{segments[1]}");
            return null;
        }

        return null;
    }

    /// <summary>v1.0.0.x (2026-09-22) v3:HuggingFace 下载直链检测 ——
    /// `huggingface.co/{owner}/{repo}/resolve/{ref}/{filepath...}` 或
    /// `huggingface.co/{owner}/{repo}/blob/{ref}/{filepath...}` (blob 实际是页面,不是直链,
    /// 但用户复制时常混,这里都识别 — blob 走 GetByIdAsync 后 entry 拿真文件 URL)。
    /// 返回 <c>HuggingFaceDownloadParse?</c>;非 HF 直链 → null。
    /// 关键修复:用户原话"也可能直接去 huggingface 下载模型",直接 copy 浏览器地址栏的
    /// resolve URL 即可走 GetByIdAsync 拉真 Kind(避免 fallback 硬编码 Checkpoint)。</summary>
    public static HuggingFaceDownloadParse? ParseHuggingFaceDownload(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != "http" && uri.Scheme != "https") return null;
        if (uri.Host.ToLowerInvariant() != "huggingface.co") return null;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // 至少需要 owner/repo/something/ref/... — segments.Length >= 4
        if (segments.Length < 4) return null;

        // segment[0] = owner, segment[1] = repo, segment[2] = 动作(resolve/blob/tree)
        var owner = segments[0];
        var repo = segments[1];
        var action = segments[2].ToLowerInvariant();

        // 仅识别 resolve/blob/tree — "commit" / "discussions" 等不是文件直链
        if (action is not ("resolve" or "blob" or "tree")) return null;

        // segment[3] = ref(main / commit hash), segment[4..] = filepath
        if (segments.Length < 5) return null;
        var repoId = $"{owner}/{repo}";
        var filePath = string.Join('/', segments[4..]);
        var sourceUrl = $"https://huggingface.co/{repoId}";
        return new HuggingFaceDownloadParse(repoId, filePath, sourceUrl);
    }

    /// <summary>v1.0.0.x (2026-09-22) v3:从 URL/文件名启发式推断 ModelKind ——
    /// 用于直链 fallback / 双行 / HF 直链 fallback 时给 entry.Kind 一个合理默认(避免
    /// 全部硬编码 Checkpoint,影响 DisplayTitle 的 "Kind-Title-BaseModel" 拼接)。
    /// 优先级(顺序很重要):
    ///   1) lora / lycoris → LORA(用户最关心)
    ///   2) controlnet / control_ 前缀 → Controlnet(社区约定 control_v11p_sd15_* 文件名前缀)
    ///   3) vae → VAE
    ///   4) embedding / textualinversion / easynegative 等已知 TI 名单 → TextualInversion
    ///   5) upscaler / upscale / esrgan / ultrasharp / real-esrgan / realesrgan → Upscaler
    ///   6) hypernetwork → Hypernetwork
    ///   7) 其它 → Checkpoint(直链无法 100% 判断时,主流是 Checkpoint 模型,且 Dialog 让用户覆盖)
    /// 注意:这只是 hint;Dialog 弹出时仍允许用户覆盖。规则要简单,关键词社区约定。</summary>
    public static ModelKind InferKindFromFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return ModelKind.Checkpoint;
        var f = fileName.ToLowerInvariant();

        // 顺序很重要 — lora 要比 checkpoint 先匹配("stable-diffusion-xl" 不含 lora,
        // 但 "lora_stable_diffusion" 含 lora 必须命中 LORA)。
        if (f.Contains("lora", StringComparison.Ordinal)
            || f.Contains("lycoris", StringComparison.Ordinal))
            return ModelKind.LORA;

        if (f.Contains("controlnet", StringComparison.Ordinal)
            || f.StartsWith("control_", StringComparison.Ordinal))
            return ModelKind.Controlnet;

        if (f.Contains("vae", StringComparison.Ordinal))
            return ModelKind.VAE;

        if (f.Contains("textualinversion", StringComparison.Ordinal)
            || f.Contains("embedding", StringComparison.Ordinal)
            || f.Contains("easynegative", StringComparison.Ordinal)
            || f.Contains("badhandv", StringComparison.Ordinal)
            || f.Contains("verybadimagenegative", StringComparison.Ordinal))
            return ModelKind.TextualInversion;

        if (f.Contains("upscaler", StringComparison.Ordinal)
            || f.Contains("upscale", StringComparison.Ordinal)
            || f.Contains("esrgan", StringComparison.Ordinal)
            || f.Contains("ultrasharp", StringComparison.Ordinal)
            || f.Contains("real-esrgan", StringComparison.Ordinal)
            || f.Contains("realesrgan", StringComparison.Ordinal))
            return ModelKind.Upscaler;

        if (f.Contains("hypernetwork", StringComparison.Ordinal))
            return ModelKind.Hypernetwork;

        // 默认 Checkpoint — 大多数 HF 下载模型是 base model,且 Dialog 让用户覆盖。
        return ModelKind.Checkpoint;
    }
}