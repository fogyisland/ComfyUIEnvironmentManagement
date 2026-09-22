using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

public class ModelUrlParserTests
{
    [Theory]
    [InlineData("https://civitai.com/models/12345", ModelSourceKind.CivitAi, "12345")]
    [InlineData("https://civitai.com/models/12345?modelVersionId=67890", ModelSourceKind.CivitAi, "12345")]
    [InlineData("http://civitai.com/models/9999/", ModelSourceKind.CivitAi, "9999")]
    public void Parse_CivitaiUrl_ReturnsCivitAi(string url, ModelSourceKind expectedKind, string expectedId)
    {
        var result = ModelUrlParser.Parse(url);
        Assert.NotNull(result);
        Assert.Equal(expectedKind, result!.Value.source);
        Assert.Equal(expectedId, result.Value.identifier);
    }

    /// <summary>v1.0.0.x (2026-09-22):CivitAI 下载直链 /api/download/models/{id} — 用户反馈
    /// "我复制出来的就是直接的 URL 啊",期望粘贴直链直接走下载。
    /// identifier 带 CivitAiDownloadMarker 前缀,caller 走 minimal-enqueue path。</summary>
    [Theory]
    [InlineData("https://civitai.com/api/download/models/12345", "civitai-download:12345")]
    [InlineData("https://civitai.com/api/download/models/12345?type=Model&format=SafeTensor", "civitai-download:12345")]
    [InlineData("http://civitai.com/api/download/models/9999/", "civitai-download:9999")]
    public void Parse_CivitaiDownloadUrl_ReturnsDownloadMarker(string url, string expectedIdentifier)
    {
        var result = ModelUrlParser.Parse(url);
        Assert.NotNull(result);
        Assert.Equal(ModelSourceKind.CivitAi, result!.Value.source);
        Assert.Equal(expectedIdentifier, result.Value.identifier);
        Assert.StartsWith(ModelUrlParser.CivitAiDownloadMarker, result.Value.identifier);
    }

    [Theory]
    [InlineData("https://huggingface.co/owner/repo", ModelSourceKind.HuggingFace, "owner/repo")]
    [InlineData("https://huggingface.co/owner/repo/tree/main", ModelSourceKind.HuggingFace, "owner/repo")]
    [InlineData("https://huggingface.co/owner/repo/resolve/main/file.safetensors", ModelSourceKind.HuggingFace, "owner/repo")]
    public void Parse_HuggingFaceUrl_ReturnsHuggingFace(string url, ModelSourceKind expectedKind, string expectedId)
    {
        var result = ModelUrlParser.Parse(url);
        Assert.NotNull(result);
        Assert.Equal(expectedKind, result!.Value.source);
        Assert.Equal(expectedId, result.Value.identifier);
    }

    [Theory]
    [InlineData("https://example.com/something")]
    [InlineData("https://github.com/owner/repo")]  // 不支持 GitHub raw repo,只 HF
    [InlineData("civitai.com/models/12345")]  // 非绝对 URL
    [InlineData("")]
    [InlineData("not a url")]
    public void Parse_UnrecognizedUrl_ReturnsNull(string url)
    {
        Assert.Null(ModelUrlParser.Parse(url));
    }

    // ───────────── v1.0.0.x (2026-09-22) T52 v3:HF 直链 ─────────────

    [Theory]
    [InlineData("https://huggingface.co/owner/repo/resolve/main/lora/foo.safetensors",
                "owner/repo", "lora/foo.safetensors", "https://huggingface.co/owner/repo")]
    [InlineData("https://huggingface.co/owner/repo/blob/main/vae/ae.safetensors",
                "owner/repo", "vae/ae.safetensors", "https://huggingface.co/owner/repo")]
    [InlineData("https://huggingface.co/owner/repo/tree/main/checkpoints/model.ckpt",
                "owner/repo", "checkpoints/model.ckpt", "https://huggingface.co/owner/repo")]
    [InlineData("https://huggingface.co/owner/repo/resolve/main/lora/sub/dir/foo.safetensors",
                "owner/repo", "lora/sub/dir/foo.safetensors", "https://huggingface.co/owner/repo")]
    public void ParseHuggingFaceDownload_ResolveBlobTree_ReturnsParsed(string url, string repoId, string filePath, string sourceUrl)
    {
        var result = ModelUrlParser.ParseHuggingFaceDownload(url);
        Assert.NotNull(result);
        Assert.Equal(repoId, result!.RepoId);
        Assert.Equal(filePath, result.FilePath);
        Assert.Equal(sourceUrl, result.SourceUrl);
    }

    [Theory]
    [InlineData("https://huggingface.co/owner/repo")]  // 无 resolve/blob/tree
    [InlineData("https://huggingface.co/owner/repo/resolve/main")]  // 缺 filepath
    [InlineData("https://huggingface.co/owner/repo/commit/abc123")]  // commit 不是文件
    [InlineData("https://huggingface.co/owner/repo/discussions/1")]  // discussions 不是文件
    [InlineData("https://civitai.com/api/download/models/12345")]  // 不是 HF
    [InlineData("https://example.com/owner/repo/resolve/main/foo.safetensors")]  // 不是 HF host
    [InlineData("")]
    [InlineData("not a url")]
    public void ParseHuggingFaceDownload_NonFileUrl_ReturnsNull(string url)
    {
        Assert.Null(ModelUrlParser.ParseHuggingFaceDownload(url));
    }

    [Theory]
    [InlineData("anything_lora_v1.safetensors", ModelKind.LORA)]
    [InlineData("myLycoris_10.safetensors", ModelKind.LORA)]
    [InlineData("control_v11p_sd15_canny.safetensors", ModelKind.Controlnet)]
    [InlineData("sd_vae-ft-mse.safetensors", ModelKind.VAE)]
    [InlineData("EasyNegative.safetensors", ModelKind.TextualInversion)]
    [InlineData("textualinversion_v1.pt", ModelKind.TextualInversion)]
    [InlineData("4x-UltraSharp.pth", ModelKind.Upscaler)]
    [InlineData("RealESRGAN_x4plus.pth", ModelKind.Upscaler)]
    [InlineData("myHypernetwork.pt", ModelKind.Hypernetwork)]
    [InlineData("v1-5-pruned-emaonly.safetensors", ModelKind.Checkpoint)]
    [InlineData("sd_xl_base_1.0.safetensors", ModelKind.Checkpoint)]
    [InlineData("", ModelKind.Checkpoint)]  // 空 → 默认
    [InlineData(null, ModelKind.Checkpoint)]  // null → 默认
    public void InferKindFromFileName_HeuristicMatches(string? fileName, ModelKind expected)
    {
        Assert.Equal(expected, ModelUrlParser.InferKindFromFileName(fileName));
    }
}