using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>v0.6.20:扫描 ModelsDirectory 找到已下载的 model versions。
/// v1.0.0 T5:同遍既识别 meta.json 三层布局 <see cref="SourceKind"/> meta.json paths,
/// 也识别标准 ComfyUI 二层布局 &lt;kind&gt;/&lt;model&gt;/&lt;file&gt;.ext (Source="Local", SourceId="local:...").
/// v1.0.0 T6:同遍也识别扁平布局 &lt;kind&gt;/&lt;file&gt;.ext,每顶层 model 文件 = 1 条记录(SourceId="local:{kind}/{file}".ToLowerInvariant())。
/// v1.0.0 T7:3-level 二层布局也改成 per-file(每 &lt;kind&gt;/&lt;model&gt;/&lt;file&gt;.ext = 1 card,Title=文件名),统一 flat/3-level 都走 BuildFlatModel helper。
/// v1.0.0.x (2026-09-17) T48:strip 到 file-list-only — 删除 meta.json 路径 + hash/match/cover download 整链。
/// 只保留 pure enumeration + 3 种 layout(白名单 kind 目录内的 Diffusers subdir / 3-level 文件 / flat 文件)+ 同目录 sibling preview scan。
/// Kind 强约束 = 父目录 kind 名(<see cref="AllowedKindDirs"/> 白名单),Diffusers subdir 也走父目录 kind,不强制 ModelKind.Diffusers。</summary>
public class ModelFilesystemScanner
{
    private static readonly Dictionary<string, ModelKind> KindAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["checkpoint"]      = ModelKind.Checkpoint,
        ["checkpoints"]     = ModelKind.Checkpoint,
        ["lora"]            = ModelKind.LORA,
        ["loras"]           = ModelKind.LORA,
        ["vae"]             = ModelKind.VAE,
        ["controlnet"]      = ModelKind.Controlnet,
        ["unet"]            = ModelKind.Diffusers,
        ["embedding"]       = ModelKind.TextualInversion,
        ["embeddings"]      = ModelKind.TextualInversion,
        ["textualinversion"]= ModelKind.TextualInversion,
        ["upscale"]         = ModelKind.Upscaler,
        ["upscaler"]        = ModelKind.Upscaler,
        ["upscale_models"]  = ModelKind.Upscaler,
        ["hypernetwork"]    = ModelKind.Hypernetwork,
        ["hypernetworks"]   = ModelKind.Hypernetwork,
        // v1.0.0 T12:Diffusers 文件夹模型 — kindDir 名 = "diffusers" 时也走 Diffusers 检测
        // (注意:即便 kindDir 不是 diffusers,subdir 有 model_index.json 仍 emit Diffusers — Kind 强写)
        ["diffusers"]       = ModelKind.Diffusers,
        ["diffuser"]        = ModelKind.Diffusers,
    };

    // v1.0.0.x (2026-09-17) 用户反馈:「只针对 checkpoint / controlnet / vae / lora / unet
    // 这 5 个目录扫描,其他忽略」。理由:用户的 models 目录里有几百 GB 的 misc/garbage 文件
    // (TextualInversion / Upscaler / Hypernetwork / Other 等),即使 mtime 没变,scanner 还要
    // Directory.EnumerateDirectories 全扫一遍,enumeration 本身就几秒 — fast-path 命中与否
    // 都嫌慢。硬白名单这 5 个目录(忽略其他),scanner + pre-check 都只在这些目录里 enumeration,
    // 大幅减少 IO 开销。注意:KindAliases 仍然保留所有 kind 映射 — 因为可能有 metadata / 老 DB
    // 引用到非白名单 kind,反序列化时不报错;只是 enumeration 不再扫它们。
    private static readonly HashSet<string> AllowedKindDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "checkpoint", "checkpoints",
        "controlnet", "controlnets",
        "vae", "vaes",
        "lora", "loras",
        "unet", "unets",
    };

    private static readonly HashSet<string> ModelFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".safetensors", ".ckpt", ".pt", ".pth", ".bin", ".onnx", ".gguf",
    };

    /// <summary>v1.0.0 T10:preview image 同目录 sibling 扫描 — 同 basename + image extension set,
    /// 字典序 first match。WPF Image 原生支持 .gif 动画。</summary>
    private static readonly HashSet<string> PreviewImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif",
    };

    private readonly AppLogger? _logger;

    public ModelFilesystemScanner(AppLogger? logger = null)
    {
        _logger = logger;
    }

    /// <summary>v1.0.0.x (2026-09-17) T48:pure enumeration — 仅返回磁盘上的 model 文件 / 目录,
    /// 不做 hash compute / match / cover download(整条 chain 已删除)。返回纯文件列表,
    /// VM 拿到后入 model.db 直接显示,不做 hash metadata 增强。
    /// v1.0.0.x (2026-09-18) T49:[scan-debug] 日志 ——
    /// 用户反馈"刷新中...+暂无"看不出 scanner 是否在跑。加 entry/exit/elapsed/threw
    /// 日志,prod debug 只需 grep `\[scan-debug\]` 即可看到入口路径、结果条数、耗时、异常。</summary>
    public virtual IReadOnlyList<DownloadedModel> Scan(string modelsDir)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger?.Info("model-scanner", $"[scan-debug] entry modelsDir='{modelsDir}'");
        try
        {
            if (string.IsNullOrWhiteSpace(modelsDir) || !Directory.Exists(modelsDir))
            {
                _logger?.Info("model-scanner",
                    $"[scan-debug] exit empty (dir missing) modelsDir='{modelsDir}' elapsed {(int)sw.ElapsedMilliseconds} ms");
                return Array.Empty<DownloadedModel>();
            }
            var rows = ScanCore(modelsDir);
            _logger?.Info("model-scanner",
                $"[scan-debug] exit rows={rows.Count} modelsDir='{modelsDir}' elapsed {(int)sw.ElapsedMilliseconds} ms");
            return rows;
        }
        catch (Exception ex)
        {
            // v1.0.0.x T49:full stack per memory feedback_wpf_release_stack_release_unreliable.md
            _logger?.Warn("model-scanner", $"[scan-debug] threw modelsDir='{modelsDir}' {ex}");
            throw;
        }
    }

    private IReadOnlyList<DownloadedModel> ScanCore(string modelsDir)
    {
        var results = new List<DownloadedModel>();
        if (string.IsNullOrWhiteSpace(modelsDir) || !Directory.Exists(modelsDir))
            return results;

        foreach (var kindDir in Directory.EnumerateDirectories(modelsDir))
        {
            var kindName = Path.GetFileName(kindDir);
            // 用户硬约束 §12.1:Kind 由父目录 kind 名决定,只识别白名单 5 个值。
            // 不识别 model_index.json 时强制改 Kind,不解析 meta.json(父目录 = 真理)。
            if (!AllowedKindDirs.Contains(kindName)) continue;
            var kind = InferKind(kindName);

            // v1.0.0.x (2026-09-18):每个 kindDir 顶层(扁平布局)一次性 EnumerateFiles 建
            // 预览图缓存字典(basename → imagePath)。后续 per-file preview lookup 走 dict
            // 0 IO。原 per-file `EnumerateFiles(dir, "{basename}.*")` 在大目录(几百文件)
            // 是 N² IO,实测 192 文件 ≈ 2.6s(2026-09-18 实测 H:\SD\StableDiffusionALL);
            // 改缓存后该阶段 O(1)。
            var kindPreviewCache = BuildKindLevelPreviewCache(kindDir);

            foreach (var modelDir in Directory.EnumerateDirectories(kindDir))
            {
                var subdirName = Path.GetFileName(modelDir);
                if (subdirName.StartsWith(".")) continue;

                // Diffusers:含 model_index.json → 1 个卡(Kind 强写 = 父目录 kind)
                if (File.Exists(Path.Combine(modelDir, "model_index.json")))
                {
                    try
                    {
                        // 同一个 subdir 也复用缓存:BuildDirModel 内部走 FindFirstPngInDir
                        // 不依赖 sibling scan,但 kindPreviewCache 仍按 dir 复用避免重复 enumeration。
                        results.Add(BuildDirModel(kind, kindName, subdirName, modelDir));
                    }
                    catch (Exception ex)
                    {
                        // v1.0.0 T-D3:symlink loops or perms errors — skip folder, don't crash scan
                        _logger?.Warn("model-scanner",
                            $"skip {modelDir}: enumerate failed {ex.GetType().Name}: {ex.Message}");
                    }
                    continue;
                }

                // 3-level 二层:<kind>/<model>/<file>.ext
                // 同 modelDir 下多个 file 共享一次 EnumerateFiles 建 per-dir preview 缓存,
                // per-file preview lookup 走 dict — 之前 N 次 EnumerateFiles → 现在 1 次。
                var modelPreviewCache = BuildModelLevelPreviewCache(modelDir);
                foreach (var file in Directory.EnumerateFiles(modelDir))
                {
                    if (!ModelFileExtensions.Contains(Path.GetExtension(file))) continue;
                    var fileNameNoExt = Path.GetFileNameWithoutExtension(file);
                    results.Add(BuildFlatModel(kind, kindName, fileNameNoExt, file, modelPreviewCache));
                }
            }

            // 扁平:<kind>/<file>.ext — 走 kindPreviewCache,0 IO lookup
            foreach (var file in Directory.EnumerateFiles(kindDir))
            {
                if (!ModelFileExtensions.Contains(Path.GetExtension(file))) continue;
                var fileNameNoExt = Path.GetFileNameWithoutExtension(file);
                results.Add(BuildFlatModel(kind, kindName, fileNameNoExt, file, kindPreviewCache));
            }
        }

        return results;
    }

    /// <summary>v1.0.0.x (2026-09-18):per-kindDir 预览图缓存 ——
    /// 一次性 EnumerateFiles 顶层,按 basename(OrdinalIgnoreCase) 分组到字典。
    /// 同字典序 first match(原 <see cref="FindPreviewImage"/> OrderBy 语义)。
    /// 异常/不可读目录 → 返回空 dict,不 crash scan。</summary>
    private static IReadOnlyDictionary<string, string> BuildKindLevelPreviewCache(string kindDir)
    {
        var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in Directory.EnumerateFiles(kindDir))
            {
                if (!PreviewImageExtensions.Contains(Path.GetExtension(f))) continue;
                var baseName = Path.GetFileNameWithoutExtension(f);
                if (!cache.ContainsKey(baseName)) cache[baseName] = f;  // 字典序 first
            }
        }
        catch (Exception ex)
        {
            _ = ex;  // 不可读目录 → 返空 cache,后续 preview lookup 返 null
        }
        return cache;
    }

    /// <summary>v1.0.0.x (2026-09-18):per-modelDir 预览图缓存(3-level 布局) ——
    /// 同 <see cref="BuildKindLevelPreviewCache"/>,作用域限定在单个 model 子目录。
    /// </summary>
    private static IReadOnlyDictionary<string, string> BuildModelLevelPreviewCache(string modelDir)
    {
        var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in Directory.EnumerateFiles(modelDir))
            {
                if (!PreviewImageExtensions.Contains(Path.GetExtension(f))) continue;
                var baseName = Path.GetFileNameWithoutExtension(f);
                if (!cache.ContainsKey(baseName)) cache[baseName] = f;
            }
        }
        catch (Exception ex)
        {
            _ = ex;
        }
        return cache;
    }

    private static DownloadedModel BuildFlatModel(
        ModelKind kind,
        string kindName,
        string fileNameNoExt,
        string fullPath,
        IReadOnlyDictionary<string, string> previewCache)
    {
        return new DownloadedModel
        {
            SubfolderName = kindName,                                // 统一 flat/3-level 都用 kindName
            FullPath = fullPath,
            Title = PrettyPrint(fileNameNoExt),                      // 用文件名(不是 dir 名)
            Source = "Local",
            SourceId = $"local:{kindName}/{fileNameNoExt}".ToLowerInvariant(),  // 统一 flat/3-level 格式
            SourceVersionId = "",
            DownloadedAt = File.GetLastWriteTime(fullPath),          // 文件 mtime(不是 dir mtime)
            Kind = kind,                                             // 用户硬约束:Kind = 父目录 kind 名
            PreviewImagePath = LookupPreview(previewCache, fileNameNoExt),  // v1.0.0.x:缓存查表,0 IO
        };
    }

    /// <summary>v1.0.0.x (2026-09-18):缓存查表替代原 per-file EnumerateFiles ——
    /// 返回同 basename 字典序 first image;无 → null。</summary>
    private static string? LookupPreview(IReadOnlyDictionary<string, string> cache, string basenameNoExt)
        => cache.TryGetValue(basenameNoExt, out var path) ? path : null;

    /// <summary>v1.0.0 T12:Diffusers 文件夹模型 — subdir 内第一个 .png (字典序,顶层, 不递归)。
    /// 跟 FindPreviewImage 不同:这个找 subdir 内**任意** .png(无 basename 约束,Diffusers folder 里 preview 图通常不跟 dir 同名),
    /// 不递归(unet/preview.png 这种子目录里的图忽略,只看 Diffusers 根目录的 preview 图)。
    /// 无 .png → null(卡片显示 kind badge fallback)。
    /// v1.0.0.x T48:Kind 改为父目录 kind(不再强写 Diffusers)。</summary>
    private static DownloadedModel BuildDirModel(ModelKind kind, string kindName, string dirName, string fullPath)
    {
        DateTime latestMtime;
        try
        {
            latestMtime = Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories)
                .Select(File.GetLastWriteTime)
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();
        }
        catch
        {
            latestMtime = DateTime.MinValue;
        }
        return new DownloadedModel
        {
            SubfolderName = kindName,
            FullPath = fullPath,
            Title = PrettyPrint(dirName),
            Source = "Local",
            SourceId = $"local:{kindName}/{dirName}".ToLowerInvariant(),
            SourceVersionId = "",
            DownloadedAt = latestMtime,
            Kind = kind,    // 用户硬约束:Kind = 父目录 kind 名,Diffusers 也走父目录
            PreviewImagePath = FindFirstPngInDir(fullPath),  // 同目录 sibling(顶层,不递归)
        };
    }

    /// <summary>v1.0.0 T12:Diffusers 文件夹模型 — subdir 内第一个 .png (字典序,顶层, 不递归)。</summary>
    private static string? FindFirstPngInDir(string dirPath)
    {
        if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath)) return null;
        return Directory.EnumerateFiles(dirPath, "*.png", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static ModelKind InferKind(string kindDirName)
        => KindAliases.TryGetValue(kindDirName, out var k) ? k : ModelKind.Other;

    private static string PrettyPrint(string raw)
    {
        var spaced = raw.Replace('-', ' ').Replace('_', ' ');
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(spaced.ToLowerInvariant());
    }
}
