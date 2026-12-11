using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v1.0.0.x (2026-08-31): 锁 <see cref="TemplateConfigDefaults"/> built-in 工厂的
/// <c>Verified</c> 默认值 ——
/// <list type="bullet">
///   <item>ComfyUI + Forge + OpenVoice = <c>true</c>(项目方已实测 env-create + 启动 + 接口可达)</item>
///   <item>HivisionIdPhotos / GifAnimate / MusicVoiceSplit = <c>true</c>
///     (v1.0.0.x 2026-12-11 实测通过)</item>
///   <item>CogVideoX = <c>false</c>(未实测)</item>
/// </list>
/// T29 (2026-09-01): Fooocus 已下线,从 9 → 8。
/// T30 (2026-09-01): CoquiTTS + Bark 已下线,从 8 → 6。
/// T31 (2026-09-02): Whisper + LTXVideo 已下线,从 6 → 4。
///
/// 用户决策(AskUserQuestion 2026-08-31):EditTemplateDialog 不暴露 Checkbox,
/// Verified 只能由工厂在 ship 时设置。
/// </summary>
public sealed class TemplateConfigDefaultsVerifiedTests
{
    private const string ProjectRoot = "D:/proj";

    [Fact]
    public void ComfyUi_Verified_IsTrue()
    {
        var cfg = TemplateConfigDefaults.ComfyUi(ProjectRoot);
        Assert.True(cfg.Verified);
    }

    [Fact]
    public void Forge_Verified_IsTrue()
    {
        var cfg = TemplateConfigDefaults.Forge(ProjectRoot);
        Assert.True(cfg.Verified);
    }

    [Fact]
    public void OpenVoice_Verified_IsTrue()
    {
        // v1.0.0.x (2026-11-29):项目方实测部署成功(Gradio UI HTTP 200) → Verified=true
        Assert.True(TemplateConfigDefaults.OpenVoice(ProjectRoot).Verified);
    }

    [Theory]
    [InlineData("HivisionIdPhotos")]
    [InlineData("GifAnimate")]
    [InlineData("MusicVoiceSplit")]
    public void VerifiedNodeTemplates_AreTrue(string factoryName)
    {
        // v1.0.0.x (2026-12-11): 这三个 Node 模板项目方已端到端实测 ——
        // env-create 全流程跑通、启动后界面/接口可达,故 Verified=true。
        // 反射工厂方法:注意 C# method 命名是 CamelCase "HivisionIdPhotos"
        // (虽然 Kind 字段是 "HivisionIDPhotos")。
        var method = typeof(TemplateConfigDefaults)
            .GetMethod(factoryName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            ?? throw new System.InvalidOperationException($"Factory method '{factoryName}' not found on TemplateConfigDefaults");
        var cfg = (ComfyUI.Manager.Models.TemplateConfig)method.Invoke(null, new object[] { ProjectRoot })!;

        Assert.True(cfg.Verified, $"{factoryName}: 已实测通过,应 Verified=true");
    }

    [Fact]
    public void CogVideoX_Verified_DefaultsToFalse()
    {
        // 仍未实测 —— 保持 false(NotDeveloped 徽标 + 新建环境下拉过滤)。
        Assert.False(TemplateConfigDefaults.CogVideoX(ProjectRoot).Verified);
    }
}
