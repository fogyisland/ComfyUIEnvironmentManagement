using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

/// <summary>
/// v1.0.0.x (2026-08-30):Forge env 未装 BED 时,行 meta 应追加 "torch X.Y.Z 待装" 提示。
/// 已装 BED(<see cref="Environment.BedProfileId"/> 非空)或非 Forge 模板(<see cref="Environment.TemplateKind"/>
/// != "Forge")返回 null,UI 端 <c>TargetNullValue=""</c> 隐藏整段 separator+文本。
/// </summary>
public class EnvironmentPendingBedHintTests
{
    [Fact]
    public void PendingBedHint_Forge_NoBed_ReturnsTorchVersionHint()
    {
        var env = new Environment { TemplateKind = "Forge", BedProfileId = null };
        Assert.Equal($"torch {ForgeBaseEnvConstants.TorchVersion} 待装", env.PendingBedHint);
    }

    [Fact]
    public void PendingBedHint_Forge_BedInstalled_ReturnsNull()
    {
        var env = new Environment
        {
            TemplateKind = "Forge",
            BedProfileId = "pytorch-2.4.0-cu118-stable",
            BedStatus = "done",
        };
        Assert.Null(env.PendingBedHint);
    }

    [Fact]
    public void PendingBedHint_ComfyUI_NoBed_ReturnsNull()
    {
        // ComfyUI / 其他模板 torch 版本由用户在「装 BED」对话框选,不强加 hint
        var env = new Environment { TemplateKind = "ComfyUI", BedProfileId = null };
        Assert.Null(env.PendingBedHint);
    }

    [Fact]
    public void PendingBedHint_ComfyUI_BedInstalled_ReturnsNull()
    {
        var env = new Environment
        {
            TemplateKind = "ComfyUI",
            BedProfileId = "pytorch-2.5.0-cu121-stable",
            BedStatus = "done",
        };
        Assert.Null(env.PendingBedHint);
    }

    [Fact]
    public void PendingBedHint_Forge_BedFailed_StillNullBecauseProfileIdSet()
    {
        // BED 失败时 profileId 已写入,提示让位给 BedDisplay 的 ❌ 行,不在 meta 重复
        var env = new Environment
        {
            TemplateKind = "Forge",
            BedProfileId = "pytorch-2.4.0-cu118-stable",
            BedStatus = "failed",
            BedFailedReason = "wheel 缺失",
        };
        Assert.Null(env.PendingBedHint);
    }

    [Fact]
    public void PendingBedHint_Forge_MarkerExistsButDbNotBackfilled_ReturnsNull()
    {
        // v1.0.0.x (2026-08-30):state desync 老 env — SQLite bed_profile_id null
        // 但 .forge_base_env_installed marker 在盘上(BaseEnvUninstaller.IsInstalled true)。
        // 这种情况下 BedDisplayId 会返 "✓ 已部署",hint 必须让位不重复。
        var env = new Environment
        {
            TemplateKind = "Forge",
            BedProfileId = null,
            IsBaseEnvInstalled = true, // 模拟 Load 末尾从 marker 算出的运行时 flag
        };
        Assert.Null(env.PendingBedHint);
    }
}
