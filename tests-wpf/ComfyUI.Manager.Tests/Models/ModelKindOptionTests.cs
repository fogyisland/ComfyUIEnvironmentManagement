using System.Linq;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

public class ModelKindOptionTests
{
    [Fact]
    public void BuildAll_ReturnsSevenKindsPlusOther()
    {
        // v1.0.0.x (2026-09-22) T52 v5 task 2:7 个真实 kind + Other (ModelKind.Unknown) = 8
        // Checkpoint / LORA / VAE / Controlnet / TextualInversion / Upscaler / Hypernetwork / Other
        var options = ModelKindOption.BuildAll();
        Assert.Equal(8, options.Count);
    }

    [Fact]
    public void BuildAll_ExcludesDiffusers()
    {
        // Spec §5:Diffusers 在 ComfyUI 不直接对应单 subfolder,排除
        // v1.0.0.x (2026-09-22) T52 v5 task 2:Other (ModelKind.Unknown) 重新包含 — Dialog 让用户选 Other 自改 Subfolder。
        var options = ModelKindOption.BuildAll();
        Assert.DoesNotContain(options, o => o.Kind == ModelKind.Diffusers);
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
        // 顺序:Checkpoint / LORA / VAE / Controlnet / TextualInversion / Upscaler / Hypernetwork / Other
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