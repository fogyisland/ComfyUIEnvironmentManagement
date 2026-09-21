using System;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型 URL → (source, identifier) 静态解析。
/// 用于 DownloadsView TextBox 智能识别 — 用户粘贴 URL 时直接调 IModelSource.GetByIdAsync 取模型详情。
/// 不识别格式(如 example.com)返回 null,UI 提示用户。
/// Recipe 镜像节点市场 fetch_repos.py(memory reference_nodelist_url_parse_recipe.md)。</summary>
public static class ModelUrlParser
{
    public static (ModelSourceKind source, string identifier)? Parse(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != "http" && uri.Scheme != "https") return null;

        var host = uri.Host.ToLowerInvariant();
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // CivitAI: civitai.com/models/{id}
        if (host == "civitai.com" || host == "www.civitai.com")
        {
            if (segments.Length >= 2 && segments[0] == "models")
                return (ModelSourceKind.CivitAi, segments[1]);
            return null;
        }

        // HuggingFace: huggingface.co/{owner}/{repo}
        if (host == "huggingface.co")
        {
            if (segments.Length >= 2)
                return (ModelSourceKind.HuggingFace, $"{segments[0]}/{segments[1]}");
            return null;
        }

        return null;
    }
}