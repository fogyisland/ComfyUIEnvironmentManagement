using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

/// <summary>
/// v1.0.0.x (2026-08-30):meta 行第三段(BedProfileId 位置)四态 fallback —
/// 解决老 env SQLite <c>bed_profile_id</c> 未回填但 BED marker 已写的 state desync
/// (用户反馈"其实 forge 已经装好了"但 UI 显"未部署")+ 让用户看到实际 torch 版本。
/// 四态:
/// <list type="number">
/// <item><see cref="Environment.InstalledTorchVersion"/> 非空 → "torch X.Y.Z+cuNNN"</item>
/// <item><c>BedProfileId</c> 非空 → profile id(正常态 / 探测失败 fallback)</item>
/// <item>BedProfileId null 但 <see cref="Environment.IsBaseEnvInstalled"/> true
///       → "✓ 已部署"</item>
/// <item>其它 → null,UI TargetNullValue="未部署"</item>
/// </list>
/// </summary>
public class EnvironmentBedDisplayIdTests
{
    [Fact]
    public void BedDisplayId_InstalledTorchVersion_ReturnsActualTorchVersion()
    {
        var env = new Environment { InstalledTorchVersion = "2.4.0+cu121" };
        Assert.Equal("torch 2.4.0+cu121", env.BedDisplayId);
    }

    [Fact]
    public void BedDisplayId_TorchVersionBeatsBedProfileId()
    {
        // 优先级:实际 torch 版本 > DB profile id(让用户看到真东西,profile id 只是
        // SQLite 历史记录,可能 stale)
        var env = new Environment
        {
            InstalledTorchVersion = "2.4.0+cu121",
            BedProfileId = "pytorch-2.5.0-cu121-stable",
        };
        Assert.Equal("torch 2.4.0+cu121", env.BedDisplayId);
    }

    [Fact]
    public void BedDisplayId_ProfileIdSet_NoTorchVersion_ReturnsProfileId()
    {
        var env = new Environment
        {
            BedProfileId = "pytorch-2.5.0-cu121-stable",
            InstalledTorchVersion = null,
        };
        Assert.Equal("pytorch-2.5.0-cu121-stable", env.BedDisplayId);
    }

    [Fact]
    public void BedDisplayId_ProfileIdSet_IgnoresIsBaseEnvInstalled()
    {
        // 正常态 SQLite 有 profile id,IsBaseEnvInstalled true/false 都无关紧要
        var env = new Environment
        {
            BedProfileId = "pytorch-2.5.0-cu121-stable",
            IsBaseEnvInstalled = false,
        };
        Assert.Equal("pytorch-2.5.0-cu121-stable", env.BedDisplayId);
    }

    [Fact]
    public void BedDisplayId_NullProfileId_ButMarkerInstalled_NoTorchVersion_ReturnsInstalledHint()
    {
        // v1.0.0.x (2026-08-30):state desync 老 env — marker 在盘上但 SQLite 没回填
        // 且 venv torch 探测失败(罕见:损坏的 site-packages)
        var env = new Environment
        {
            BedProfileId = null,
            InstalledTorchVersion = null,
            IsBaseEnvInstalled = true,
        };
        Assert.Equal("✓ 已部署", env.BedDisplayId);
    }

    [Fact]
    public void BedDisplayId_NullProfileId_NoMarker_ReturnsNull()
    {
        // 真正没装 BED → null,UI TargetNullValue="未部署"
        var env = new Environment
        {
            BedProfileId = null,
            InstalledTorchVersion = null,
            IsBaseEnvInstalled = false,
        };
        Assert.Null(env.BedDisplayId);
    }
}