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
}