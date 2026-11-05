using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v1.0.0.x (2026-11-05) 用户原话:「在 cuda 推荐的 torch 版本下两个版本即可,
/// 例如当前的 Cuda 是 13.2 那么我们推荐用 12.8 版本的」。
///
/// 验证 <see cref="TorchCudaRecommendationService.Recommend"/> 的映射表:
/// 驱动 CUDA 上限 → (推荐档, 备选档),永远只给两个。
/// </summary>
public sealed class TorchCudaRecommendationServiceTests
{
    private static SystemInfo InfoWith(string? cuda, int gpuCount = 1)
    {
        var gpus = new List<GpuInfo>();
        for (var i = 0; i < gpuCount; i++)
        {
            gpus.Add(new GpuInfo(i, "NVIDIA GeForce RTX 4060", "596.36", 8L * 1024 * 1024 * 1024));
        }
        return new SystemInfo(
            OsVersion: "Microsoft Windows NT 10.0.26300.0",
            OsBuild: "Windows 11 Enterprise (build 26300)",
            CpuName: "test cpu",
            CpuCores: 16,
            TotalMemoryBytes: 32L * 1024 * 1024 * 1024,
            AvailableMemoryBytes: 16L * 1024 * 1024 * 1024,
            Disks: Array.Empty<DiskInfo>(),
            Gpus: gpus,
            CudaVersion: cuda,
            CollectedAt: new DateTime(2026, 11, 5, 10, 0, 0, DateTimeKind.Local));
    }

    // ---------- 用户举的那条:驱动 13.2 → 推荐 12.8 + 备选 ----------

    [Fact]
    public void Recommend_DriverCuda13_2_Recommends12_8_WithOneAlternative()
    {
        var r = TorchCudaRecommendationService.Recommend(InfoWith("13.2"));

        Assert.Equal("13.2", r.DriverCudaVersion);
        Assert.Equal("cu128", r.RecommendedTag);
        Assert.Equal("12.8", r.RecommendedLabel);
        Assert.Equal("cu126", r.AlternativeTag);
        Assert.Equal("12.6", r.AlternativeLabel);
        Assert.True(r.HasRecommendation);
        // 「两个版本即可」—— 推荐 1 + 备选 1,不多给。
        Assert.Contains("12.8", r.RecommendedDisplay);
        Assert.Contains("cu128", r.RecommendedDisplay);
        Assert.NotNull(r.AlternativeDisplay);
        Assert.Contains("cu126", r.AlternativeDisplay!);
        // 理由里要点明「不是驱动裸版本」的原因,否则用户会觉得推荐低了
        Assert.Contains("xformers", r.Reason);
    }

    [Fact]
    public void Recommend_DriverCuda13_4_StillRecommends12_8()
    {
        // 13.4 的驱动照样推荐 12.8:新索引(cu134)生态跟不上,向后兼容不受影响。
        var r = TorchCudaRecommendationService.Recommend(InfoWith("13.4"));
        Assert.Equal("cu128", r.RecommendedTag);
    }

    // ---------- 其它驱动档位 ----------

    [Theory]
    [InlineData("12.8", "cu128", "cu126")]
    [InlineData("12.9", "cu128", "cu126")]
    [InlineData("12.6", "cu126", "cu124")]
    [InlineData("12.7", "cu126", "cu124")]
    [InlineData("12.4", "cu124", "cu121")]
    [InlineData("12.5", "cu124", "cu121")]
    [InlineData("12.1", "cu121", "cu118")]
    [InlineData("12.3", "cu121", "cu118")]
    public void Recommend_Driver12x_MapsToTwoNearestTiers(
        string driver, string expectedTag, string expectedAlt)
    {
        var r = TorchCudaRecommendationService.Recommend(InfoWith(driver));

        Assert.Equal(expectedTag, r.RecommendedTag);
        Assert.Equal(expectedAlt, r.AlternativeTag);
    }

    [Fact]
    public void Recommend_Driver11_8_RecommendsCu118_NoAlternative()
    {
        var r = TorchCudaRecommendationService.Recommend(InfoWith("11.8"));

        Assert.Equal("cu118", r.RecommendedTag);
        Assert.Null(r.AlternativeTag);
        Assert.Null(r.AlternativeDisplay);
        Assert.Contains("升级", r.Reason);
    }

    [Fact]
    public void Recommend_DriverTooOld_NoRecommendation_AsksForDriverUpgrade()
    {
        var r = TorchCudaRecommendationService.Recommend(InfoWith("10.2"));

        Assert.False(r.HasRecommendation);
        Assert.Equal("", r.RecommendedTag);
        Assert.Contains("升级", r.Reason);
    }

    // ---------- 降级路径 ----------

    [Fact]
    public void Recommend_NoGpu_RecommendsCpuOnly()
    {
        var r = TorchCudaRecommendationService.Recommend(InfoWith(cuda: null, gpuCount: 0));

        Assert.Equal("cpu", r.RecommendedTag);
        Assert.True(r.HasRecommendation);
        Assert.Contains("CPU", r.RecommendedDisplay);
        Assert.Null(r.AlternativeTag);
    }

    [Fact]
    public void Recommend_GpuButUnreadableCudaVersion_FallsBackToMostCommonTier()
    {
        // GPU 在、nvidia-smi 没给出 CUDA 版本 —— 不能空着,也不能谎称知道。
        var r = TorchCudaRecommendationService.Recommend(InfoWith(cuda: null));

        Assert.Equal("cu128", r.RecommendedTag);
        Assert.Equal("cu126", r.AlternativeTag);
        Assert.Contains("未能", r.Reason);
    }

    [Fact]
    public void Recommend_NullInfo_ReturnsNoRecommendation()
    {
        var r = TorchCudaRecommendationService.Recommend(null);

        Assert.False(r.HasRecommendation);
        Assert.NotEmpty(r.Reason);
    }

    [Fact]
    public void Recommend_GarbageVersion_FallsBackWithoutThrowing()
    {
        var r = TorchCudaRecommendationService.Recommend(InfoWith("not-a-version"));
        Assert.Equal("cu128", r.RecommendedTag);
        Assert.Contains("未能", r.Reason);
    }

    // ---------- TryParseMajorMinor ----------

    [Theory]
    [InlineData("13.2", 13, 2)]
    [InlineData("12.6", 12, 6)]
    [InlineData("12.10", 12, 10)]
    [InlineData(" 13.2 ", 13, 2)]
    [InlineData("13.2.1", 13, 2)]
    public void TryParseMajorMinor_ValidInputs(string text, int major, int minor)
    {
        Assert.True(TorchCudaRecommendationService.TryParseMajorMinor(text, out var m, out var n));
        Assert.Equal(major, m);
        Assert.Equal(minor, n);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("13")]
    [InlineData("major.minor")]
    [InlineData("0.0")]
    public void TryParseMajorMinor_InvalidInputs(string text)
    {
        Assert.False(TorchCudaRecommendationService.TryParseMajorMinor(text, out _, out _));
    }

    // ---------- 用户追加:「pytorch 版本是不是也推荐下」 ----------

    [Fact]
    public void Display_WithTorchVersion_ShowsVersionBeforeCuda()
    {
        var r = new TorchCudaRecommendation(
            DriverCudaVersion: "13.2",
            RecommendedTag: "cu128",
            RecommendedLabel: "12.8",
            AlternativeTag: "cu126",
            AlternativeLabel: "12.6",
            Reason: "x",
            RecommendedTorchVersion: "2.11.0",
            AlternativeTorchVersion: "2.14.1");

        Assert.Equal("PyTorch 2.11.0 + CUDA 12.8 (cu128)", r.RecommendedDisplay);
        Assert.Equal("PyTorch 2.14.1 + CUDA 12.6 (cu126)", r.AlternativeDisplay);
    }

    [Fact]
    public void Display_WithoutTorchVersion_FallsBackToTagOnly()
    {
        // 拉不到索引时**不能**编一个版本号出来 —— 只报档位。
        var r = TorchCudaRecommendationService.Recommend(InfoWith("13.2"));

        Assert.Null(r.RecommendedTorchVersion);
        Assert.Equal("PyTorch + CUDA 12.8 (cu128)", r.RecommendedDisplay);
        // 「PyTorch」后面紧跟的必须是「+」——若偷偷补了版本号,这里会是 "PyTorch 2.11.0 + ..."。
        Assert.DoesNotContain("PyTorch 2", r.RecommendedDisplay, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enrich_NullWheelIndex_ReturnsUnchanged()
    {
        var baseRec = TorchCudaRecommendationService.Recommend(InfoWith("13.2"));

        var enriched = await TorchCudaRecommendationService
            .EnrichWithTorchVersionsAsync(baseRec, wheelIndex: null);

        Assert.Same(baseRec, enriched);
    }

    [Fact]
    public async Task Enrich_FillsBothTiers_FromTheirOwnIndex()
    {
        // cu128 与 cu126 的覆盖**不同** —— 必须各查各的,不能把同一个版本号复制过去。
        var index = new FakeWheelIndex(new Dictionary<string, string?>
        {
            ["cu128"] = "2.11.0",
            ["cu126"] = "2.14.1",
        });
        var baseRec = TorchCudaRecommendationService.Recommend(InfoWith("13.2"));

        var enriched = await TorchCudaRecommendationService
            .EnrichWithTorchVersionsAsync(baseRec, index);

        Assert.Equal("2.11.0", enriched.RecommendedTorchVersion);
        Assert.Equal("2.14.1", enriched.AlternativeTorchVersion);
        Assert.Equal("PyTorch 2.11.0 + CUDA 12.8 (cu128)", enriched.RecommendedDisplay);
        Assert.Equal("PyTorch 2.14.1 + CUDA 12.6 (cu126)", enriched.AlternativeDisplay);
    }

    [Fact]
    public async Task Enrich_RecommendedFails_AlternativeStillFilled()
    {
        var index = new FakeWheelIndex(new Dictionary<string, string?>
        {
            ["cu128"] = null,          // 推荐档索引页挂了
            ["cu126"] = "2.14.1",
        });
        var baseRec = TorchCudaRecommendationService.Recommend(InfoWith("13.2"));

        var enriched = await TorchCudaRecommendationService
            .EnrichWithTorchVersionsAsync(baseRec, index);

        Assert.Null(enriched.RecommendedTorchVersion);
        Assert.Equal("2.14.1", enriched.AlternativeTorchVersion);
        // 推荐档仍显示档位,只是没版本号
        Assert.Equal("PyTorch + CUDA 12.8 (cu128)", enriched.RecommendedDisplay);
    }

    [Fact]
    public async Task Enrich_NoRecommendation_DoesNotCallIndex()
    {
        var index = new FakeWheelIndex(new Dictionary<string, string?>());
        var none = TorchCudaRecommendationService.Recommend(InfoWith("10.2"));

        var enriched = await TorchCudaRecommendationService
            .EnrichWithTorchVersionsAsync(none, index);

        Assert.Empty(index.Requested);
        Assert.Same(none, enriched);
    }

    [Fact]
    public async Task Enrich_NullAlternative_OnlyQueriesRecommended()
    {
        var index = new FakeWheelIndex(new Dictionary<string, string?>
        {
            ["cu118"] = "2.7.1",
        });
        var baseRec = TorchCudaRecommendationService.Recommend(InfoWith("11.8"));
        Assert.Null(baseRec.AlternativeTag);

        var enriched = await TorchCudaRecommendationService
            .EnrichWithTorchVersionsAsync(baseRec, index);

        Assert.Equal(new[] { "cu118" }, index.Requested.ToArray());
        Assert.Equal("2.7.1", enriched.RecommendedTorchVersion);
        Assert.Null(enriched.AlternativeDisplay);
    }

    // ---------- PyTorchTorchWheelIndex.ParseMaxTorchVersion ----------

    [Fact]
    public void ParseMaxTorchVersion_PicksHighest_IgnoresOlderEntries()
    {
        var html = """
            <a href="https://download-r2.pytorch.org/whl/cu128/torch-2.7.1%2Bcu128-cp312-cp312-win_amd64.whl#sha256=aa">a</a>
            <a href="https://download-r2.pytorch.org/whl/cu128/torch-2.11.0%2Bcu128-cp312-cp312-win_amd64.whl#sha256=bb">b</a>
            <a href="https://download-r2.pytorch.org/whl/cu128/torch-2.9.1%2Bcu128-cp312-cp312-win_amd64.whl#sha256=cc">c</a>
            """;

        Assert.Equal("2.11.0", PyTorchTorchWheelIndex.ParseMaxTorchVersion(html));
    }

    [Fact]
    public void ParseMaxTorchVersion_ComparesNumerically_NotLexically()
    {
        // 字符串序会把 "2.9.1" 判成 > "2.10.0"(因为 '9' > '1'),数值序才对。
        var html = """
            torch-2.10.0%2Bcu126-cp312-cp312-win_amd64.whl
            torch-2.9.1%2Bcu126-cp312-cp312-win_amd64.whl
            """;

        Assert.Equal("2.10.0", PyTorchTorchWheelIndex.ParseMaxTorchVersion(html));
    }

    [Fact]
    public void ParseMaxTorchVersion_IgnoresNonWindowsAndLinuxOnlyWheels()
    {
        // 只有 linux / mac 的条目不算 —— 本程序只装 Windows。
        var html = """
            torch-2.15.0-cp312-cp312-manylinux_2_28_x86_64.whl
            torch-2.11.0%2Bcu128-cp312-cp312-win_amd64.whl
            """;

        Assert.Equal("2.11.0", PyTorchTorchWheelIndex.ParseMaxTorchVersion(html));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html><body>nothing here</body></html>")]
    public void ParseMaxTorchVersion_NoMatch_ReturnsNull(string html)
    {
        Assert.Null(PyTorchTorchWheelIndex.ParseMaxTorchVersion(html));
    }

    /// <summary>不碰网络的假索引 —— 只回放预设答案,并记录问过哪些 tag。</summary>
    private sealed class FakeWheelIndex : PyTorchTorchWheelIndex
    {
        private readonly Dictionary<string, string?> _answers;

        public FakeWheelIndex(Dictionary<string, string?> answers)
            : base(new System.Net.Http.HttpClient())
        {
            _answers = answers;
        }

        public List<string> Requested { get; } = new();

        public override Task<string?> GetMaxTorchVersionAsync(
            string cudaTag, System.Threading.CancellationToken ct = default)
        {
            Requested.Add(cudaTag);
            return Task.FromResult(_answers.TryGetValue(cudaTag, out var v) ? v : null);
        }
    }
}
