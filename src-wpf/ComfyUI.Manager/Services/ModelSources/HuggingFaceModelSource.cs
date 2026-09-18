using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services.ModelSources;

/// <summary>v0.6.21:HuggingFace Hub API fetcher.
/// Search: GET {baseUrl}/api/models?search={q}&limit={n}&full=true
/// Detail: GET {baseUrl}/api/models/{repo_id} (siblings, cardData, tags)
/// Auth: optional Bearer token for higher rate limit + gated models.
/// Kind: tag-based heuristic (lora/checkpoint/vae/...); NSFW: any tag contains "nsfw".</summary>
public class HuggingFaceModelSource : IModelSource
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiToken;
    private readonly AppLogger? _logger;
    private readonly HttpProxyConfig? _proxy;
    private const int PageSize = 50;  // HF default limit per page

    public ModelSourceKind SourceKind => ModelSourceKind.HuggingFace;
    public string DisplayName => "HuggingFace";
    public bool IsEnabled { get; set; } = true;  // factory decides enabled via construction (returns null if disabled)

    public HuggingFaceModelSource(HttpClient http, string baseUrl, string apiToken, AppLogger? logger = null, HttpProxyConfig? proxy = null)
    {
        _http = http;
        _baseUrl = baseUrl.TrimEnd('/');
        _apiToken = apiToken ?? "";
        _logger = logger;
        _proxy = proxy;
        if (_baseUrl != "https://huggingface.co")
        {
            _logger?.Info("model-mirror", $"using HF mirror: {_baseUrl}");
        }
    }

    public async Task<IReadOnlyList<ModelEntry>> SearchAsync(string query, int maxResults, CancellationToken ct, bool includeNsfw = true, string? baseModel = null, IProgress<string>? progress = null)
    {
        // v0.6.22+:SearchPageAsync 的循环包装,保持向后兼容。
        var results = new List<ModelEntry>();
        string? cursor = null;
        const int maxPages = 10;

        for (var pageCount = 1; pageCount <= maxPages && results.Count < maxResults; pageCount++)
        {
            var (entries, nextCursor) = await SearchPageAsync(
                query, cursor, PageSize, CivitAiSort.Newest, CivitAiPeriod.AllTime, ct, includeNsfw, baseModel,
                progress: pageCount == 1 ? progress : null);
            results.AddRange(entries);
            cursor = nextCursor;
            if (string.IsNullOrEmpty(cursor)) break;
        }

        return results.Take(maxResults).ToList();
    }

    /// <summary>
    /// v0.6.22+:UI 显式分页入口。HF API 不支持 cursor 续接(单页 limit 上限),
    /// cursor 参数仅留作接口一致 — 始终忽略,固定返回 (本页, nextCursor=null)。
    /// sort/period 参数 HF 不支持,直接忽略(对结果无影响)。
    /// SearchAsync 内循环调用本接口也是为对齐 IModelSource 协议,实际上不会真正续接。
    /// </summary>
    public async Task<(IReadOnlyList<ModelEntry> entries, string? nextCursor)> SearchPageAsync(
        string query, string? cursor, int pageSize,
        CivitAiSort sort, CivitAiPeriod period, CancellationToken ct,
        bool includeNsfw = true, string? baseModel = null,
        IProgress<string>? progress = null)
    {
        var results = new List<ModelEntry>();
        var qs = new List<string>
        {
            $"limit={pageSize}",
            "full=true",
        };
        if (!string.IsNullOrWhiteSpace(query)) qs.Add($"search={Uri.EscapeDataString(query)}");
        // v0.6.22+:HF 不支持 baseModel API 参数(只通过 tag 标记)— 接收参数但忽略。
        var url = $"{_baseUrl}/api/models?{string.Join("&", qs)}";
        // v0.6.22+:report URL via progress — 同 CivitAI 模式,用户可见。
        progress?.Report($"[URL] {url}");
        // v0.6.22++:rich debug log — proxy / port / status / bytes / duration(同 CivitAI)
        var uri = new Uri(url);
        var proxyInfo = CivitAiModelSource.FormatProxyInfo(_proxy);
        progress?.Report($"[HuggingFace] → {uri.Host}:{uri.Port} ({uri.Scheme.ToUpper()}, {proxyInfo})");
        _logger?.Info("model-huggingface", $"search page nsfw={includeNsfw} bm={baseModel}: {url}");

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(_apiToken) && _baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiToken);
        }

        // v0.6.22++:stopwatch + 错误也走 progress 报告(同 CivitAI 模式)
        var sw = Stopwatch.StartNew();
        try
        {
            var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            sw.Stop();
            progress?.Report($"[HuggingFace] ← {(int)resp.StatusCode} {resp.StatusCode} ({sw.ElapsedMilliseconds}ms, {body.Length} bytes)");

            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"HF 返回 {(int)resp.StatusCode} {resp.StatusCode},body {body.Length} bytes,耗时 {sw.ElapsedMilliseconds}ms");
            }

            var items = JsonSerializer.Deserialize<List<HfModelSummary>>(body, JsonOpts);
            if (items is null) return (results, null);

            foreach (var item in items)
            {
                if (string.IsNullOrEmpty(item.Id)) continue;
                var entry = await MapToModelEntryAsync(item, ct).ConfigureAwait(false);
                // v0.6.22+:HF API 不支持 NSFW 参数(只通过 tag 标记);includeNsfw=false 时
                // post-filter 掉 NsfwKind != SFW 的条目。等价于 VM post-filter 但在 source 层
                // 完成,确保后续 caller 拿到的就是筛选后的干净集合。
                if (entry is null) continue;
                if (!includeNsfw && entry.NsfwKind != ModelNsfwKind.SFW) continue;
                results.Add(entry);
            }
            progress?.Report($"[HuggingFace] ✓ {results.Count} 项, 下一页: 无(HF 单页 limit 上限)");
            return (results, null);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            progress?.Report($"[HuggingFace] ⏹ 已取消 ({sw.ElapsedMilliseconds}ms)");
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            progress?.Report($"[HuggingFace] ✗ {ex.GetType().Name} ({sw.ElapsedMilliseconds}ms): {ex.Message}");
            throw;
        }
    }

    private async Task<ModelEntry?> MapToModelEntryAsync(HfModelSummary summary, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/api/models/{summary.Id}");
            if (!string.IsNullOrEmpty(_apiToken) && _baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiToken);
            }
            var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var detail = JsonSerializer.Deserialize<HfModelDetail>(body, JsonOpts);
            if (detail is null) return null;

            var tags = detail.Tags ?? new List<string>();
            var kind = MapKindFromTags(tags);
            var nsfwKind = tags.Any(t => t.Contains("nsfw", StringComparison.OrdinalIgnoreCase))
                ? ModelNsfwKind.NSFW
                : ModelNsfwKind.SFW;
            var primary = PickPrimaryFile(detail.Siblings, summary.Id, _baseUrl);
            if (primary is null) return null;  // no model files in siblings

            var sha = detail.Sha ?? summary.Id;
            var sha8 = sha.Length >= 8 ? sha.Substring(0, 8) : sha;

            // Construct entry first (without Parent back-ref since Version needs entry ref)
            var entry = new ModelEntry
            {
                Source = ModelSourceKind.HuggingFace,
                SourceId = summary.Id,
                SourceUrl = $"{_baseUrl}/{summary.Id}",
                Title = summary.Id,
                Description = detail.CardData?.Description,
                Author = summary.Id.Contains('/') ? summary.Id.Split('/')[0] : "",
                Kind = kind,
                NsfwKind = nsfwKind,
                PreviewImageUrl = "",
                Tags = (detail.Tags ?? new List<string>()).AsReadOnly(),
                Versions = Array.Empty<ModelVersionEntry>(),
                PublishedAt = detail.LastModified.HasValue
                    ? new DateTimeOffset(DateTime.SpecifyKind(detail.LastModified.Value, DateTimeKind.Utc))
                    : null,
            };

            var version = new ModelVersionEntry
            {
                Id = $"{ModelSourceKind.HuggingFace}:{summary.Id}:{sha8}",
                SourceVersionId = sha,
                Name = detail.Id ?? summary.Id,
                PrimaryDownloadUrl = primary.DownloadUrl,
                SizeBytes = primary.SizeBytes,
                Files = new List<ModelFile> { primary }.AsReadOnly(),
                Parent = entry,
            };

            // Replace entry with one that has the version list containing the back-ref
            var finalEntry = new ModelEntry
            {
                Source = entry.Source,
                SourceId = entry.SourceId,
                SourceUrl = entry.SourceUrl,
                Title = entry.Title,
                Description = entry.Description,
                Author = entry.Author,
                AuthorUrl = entry.AuthorUrl,
                Kind = entry.Kind,
                BaseModel = entry.BaseModel,
                NsfwKind = entry.NsfwKind,
                NsfwLevel = entry.NsfwLevel,
                DownloadCount = entry.DownloadCount,
                RatingCount = entry.RatingCount,
                RatingStars = entry.RatingStars,
                PublishedAt = entry.PublishedAt,
                Tags = entry.Tags,
                PreviewImageUrl = entry.PreviewImageUrl,
                Versions = new List<ModelVersionEntry> { version }.AsReadOnly(),
            };
            return finalEntry;
        }
        catch (Exception ex)
        {
            _logger?.Warn("model-huggingface", $"failed to map {summary.Id}: {ex.Message}");
            return null;
        }
    }

    /// <summary>v1.0.0.x (2026-09-18) T52 v2 task 5:通过 repo_id 拉取单个 HuggingFace ModelEntry。
    /// ModelUrlParser 解析 "https://huggingface.co/owner/repo" → identifier "owner/repo" →
    /// GET /api/models/{repo_id} 单条 endpoint,200 → inline map HfModelDetail,404 → null,
    /// 其他错误 → throw HttpRequestException(由 caller 隔离)。</summary>
    public async Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct)
    {
        var url = $"{_baseUrl}/api/models/{Uri.EscapeDataString(identifier)}";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        var detail = await resp.Content.ReadFromJsonAsync<HfModelDetail>(cancellationToken: ct).ConfigureAwait(false);
        if (detail is null) return null;

        var versions = new List<ModelVersionEntry>
        {
            new()
            {
                Id = $"{detail.Id}-main",
                SourceVersionId = detail.Id,
                Name = "latest",
                BaseModel = string.Join(", ", detail.Tags?.Take(3) ?? Array.Empty<string>()),
                SizeBytes = 0L,
                PrimaryDownloadUrl = $"https://huggingface.co/{detail.Id}/resolve/main/{{sibling.rfilename}}",
                Files = (detail.Siblings ?? new List<HfSibling>()).Select(s => new ModelFile
                {
                    Name = s.Rfilename,
                    Format = Path.GetExtension(s.Rfilename).TrimStart('.'),
                    SizeBytes = 0L,
                    DownloadUrl = $"https://huggingface.co/{detail.Id}/resolve/main/{s.Rfilename}",
                    IsPrimary = s == (detail.Siblings?.FirstOrDefault() ?? s),
                }).ToList(),
                PublishedAt = DateTime.UtcNow,
            }
        };

        return new ModelEntry
        {
            Source = ModelSourceKind.HuggingFace,
            SourceId = detail.Id,
            Title = detail.Id,
            Tags = detail.Tags ?? new List<string>(),
            Versions = versions,
        };
    }

    /// <summary>Priority-order tag → ModelKind mapping. Unknown → Other.</summary>
    internal static ModelKind MapKindFromTags(IList<string> tags)
    {
        if (tags.Any(t => t.Equals("lora", StringComparison.OrdinalIgnoreCase))) return ModelKind.LORA;
        if (tags.Any(t => t.Equals("checkpoint", StringComparison.OrdinalIgnoreCase))) return ModelKind.Checkpoint;
        if (tags.Any(t => t.Equals("vae", StringComparison.OrdinalIgnoreCase))) return ModelKind.VAE;
        if (tags.Any(t => t.Equals("controlnet", StringComparison.OrdinalIgnoreCase))) return ModelKind.Controlnet;
        if (tags.Any(t => t.Equals("textual-inversion", StringComparison.OrdinalIgnoreCase))) return ModelKind.TextualInversion;
        if (tags.Any(t => t.Equals("upscaler", StringComparison.OrdinalIgnoreCase))) return ModelKind.Upscaler;
        if (tags.Any(t => t.Equals("hypernetwork", StringComparison.OrdinalIgnoreCase))) return ModelKind.Hypernetwork;
        return ModelKind.Other;
    }

    /// <summary>Pick largest *.safetensors / *.bin from siblings; fallback to first one if size missing.</summary>
    internal static ModelFile? PickPrimaryFile(IList<HfSibling>? siblings, string repoId, string baseUrl)
    {
        if (siblings is null || siblings.Count == 0) return null;
        var candidates = siblings
            .Where(s => !string.IsNullOrEmpty(s.Rfilename) &&
                       (s.Rfilename!.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ||
                        s.Rfilename.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (candidates.Count == 0) return null;
        var withSize = candidates.Where(s => s.Size.HasValue).OrderByDescending(s => s.Size!.Value).FirstOrDefault();
        var pick = withSize ?? candidates.First();
        return new ModelFile
        {
            Name = pick.Rfilename!,
            Format = pick.Rfilename!.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ? "Safetensors" : "Other",
            SizeBytes = pick.Size ?? 0,
            DownloadUrl = $"{baseUrl.TrimEnd('/')}/{repoId}/resolve/main/{pick.Rfilename}",
            IsPrimary = true,
        };
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // —— DTOs (internal so PickPrimaryFile's parameter type is accessible) ——
    internal class HfModelSummary
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
    }
    internal class HfModelDetail
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("sha")] public string? Sha { get; set; }
        [JsonPropertyName("tags")] public List<string>? Tags { get; set; }
        [JsonPropertyName("siblings")] public List<HfSibling>? Siblings { get; set; }
        [JsonPropertyName("lastModified")] public DateTime? LastModified { get; set; }
        [JsonPropertyName("cardData")] public HfCardData? CardData { get; set; }
    }
    internal class HfSibling
    {
        [JsonPropertyName("rfilename")] public string? Rfilename { get; set; }
        [JsonPropertyName("size")] public long? Size { get; set; }
    }
    internal class HfCardData
    {
        [JsonPropertyName("description")] public string? Description { get; set; }
    }
}
