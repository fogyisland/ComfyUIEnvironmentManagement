using System;
using System.Collections.Generic;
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
}
