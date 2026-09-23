using System;
using System.Globalization;
using ComfyUI.Manager.Converters;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Converters;

/// <summary>
/// v1.0.0.x (2026-09-23) T53:ImportedModel 预览卡 Kind chip 显示。
/// ModelKind enum → 用户友好中文/英文标签("Checkpoint"/"Lora"/"VAE"/...)
/// 钉死 9 种枚举(7 user-facing + Unknown/Other fallback)避免默默增加而 UI 走错。
/// </summary>
public class ModelKindToFriendlyNameConverterTests
{
    private readonly ModelKindToFriendlyNameConverter _converter = new();

    [Fact]
    public void Convert_Checkpoint_ReturnsCheckpoint()
        => Assert.Equal("Checkpoint", _converter.Convert(ModelKind.Checkpoint, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_LORA_ReturnsLora()
        => Assert.Equal("Lora", _converter.Convert(ModelKind.LORA, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_VAE_ReturnsVAE()
        => Assert.Equal("VAE", _converter.Convert(ModelKind.VAE, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_Controlnet_ReturnsControlnet()
        => Assert.Equal("Controlnet", _converter.Convert(ModelKind.Controlnet, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_TextualInversion_ReturnsTextualInversion()
        => Assert.Equal("TextualInversion", _converter.Convert(ModelKind.TextualInversion, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_Upscaler_ReturnsUpscaler()
        => Assert.Equal("Upscaler", _converter.Convert(ModelKind.Upscaler, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_Hypernetwork_ReturnsHypernetwork()
        => Assert.Equal("Hypernetwork", _converter.Convert(ModelKind.Hypernetwork, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_Diffusers_ReturnsDiffusers()
        => Assert.Equal("Diffusers", _converter.Convert(ModelKind.Diffusers, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_Unknown_ReturnsUnknownString()
        => Assert.Equal("Unknown", _converter.Convert(ModelKind.Unknown, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_NullValue_ReturnsEmptyString()
        => Assert.Equal(string.Empty, _converter.Convert(null, typeof(object), null, CultureInfo.InvariantCulture));

    [Fact]
    public void ConvertBack_ThrowsNotSupported()
        => Assert.Throws<NotSupportedException>(() => _converter.ConvertBack("Checkpoint", typeof(object), null, CultureInfo.InvariantCulture));
}
