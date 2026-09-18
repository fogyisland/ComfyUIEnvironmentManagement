using System.Linq;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

public class ModelKindOptionTests
{
    [Fact]
    public void BuildAll_ReturnsExactlySevenKinds()
    {
        // Checkpoint / LORA / VAE / Controlnet / TextualInversion / Upscaler / Hypernetwork
        var options = ModelKindOption.BuildAll();
        Assert.Equal(7, options.Count);
    }

    [Fact]
    public void BuildAll_ExcludesUnknownAndDiffusersAndOther()
    {
        // Spec §5:Diffusers/Other 在 ComfyUI 不直接对应单 subfolder,排除
        var options = ModelKindOption.BuildAll();
        Assert.DoesNotContain(options, o => o.Kind == ModelKind.Unknown);
        Assert.DoesNotContain(options, o => o.Kind == ModelKind.Diffusers);
        Assert.DoesNotContain(options, o => o.Kind == ModelKind.Other);
    }

    [Fact]
    public void BuildAll_DisplayNameContainsFriendlyNameAndSubfolder()
    {
        var options = ModelKindOption.BuildAll();
        var checkpoint = options.Single(o => o.Kind == ModelKind.Checkpoint);
        Assert.Equal("checkpoints", checkpoint.Subfolder);
        Assert.Equal("checkpoints", checkpoint.Subfolder);  // sanity
        Assert.Contains("Stable-Diffusion", checkpoint.DisplayName);
        Assert.Contains("checkpoints", checkpoint.DisplayName);
    }

    [Fact]
    public void BuildAll_KindsMatchSpecOrder()
    {
        // 顺序:Checkpoint / LORA / VAE / Controlnet / TextualInversion / Upscaler / Hypernetwork
        var options = ModelKindOption.BuildAll();
        Assert.Equal(ModelKind.Checkpoint, options[0].Kind);
        Assert.Equal(ModelKind.LORA, options[1].Kind);
        Assert.Equal(ModelKind.VAE, options[2].Kind);
        Assert.Equal(ModelKind.Controlnet, options[3].Kind);
        Assert.Equal(ModelKind.TextualInversion, options[4].Kind);
        Assert.Equal(ModelKind.Upscaler, options[5].Kind);
        Assert.Equal(ModelKind.Hypernetwork, options[6].Kind);
    }
}