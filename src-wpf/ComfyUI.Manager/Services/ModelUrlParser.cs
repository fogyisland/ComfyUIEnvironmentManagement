using System;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型 URL → (source, identifier) 静态解析。
/// 用于 DownloadsView TextBox 智能识别 — 用户粘贴 URL 时直接调 IModelSource.GetByIdAsync 取模型详情。
/// v1.0.0.x (2026-09-22):扩展支持 CivitAI /api/download/models/{id} 下载直链 + HuggingFace
/// resolve/blob/tree 直链 — 用户"模型下载贴入 URL 提示无法识别"反馈。
/// Recipe 镜像节点市场 fetch_repos.py(memory reference_nodelist_url_parse_recipe.md)。</summary>
public static class ModelUrlParser
{
    /// <summary>特殊 marker — 表示该 URL 是 CivitAI 下载直链(/api/download/models/{id}),
    /// 返回 identifier 是数字 model id。Caller 应当跳过 ModelSource.GetByIdAsync 拉详情,
    /// 直接走 enqueue 路径(仅 URL 即可下载)。</summary>
    public const string CivitAiDownloadMarker = "civitai-download:";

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
}