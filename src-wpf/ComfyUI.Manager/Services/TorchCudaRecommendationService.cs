using System;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v1.0.0.x (2026-11-05) 用户原话:「在 cuda 推荐的 torch 版本下两个版本即可,
/// 例如当前的 Cuda 是 13.2 那么我们推荐用 12.8 版本的」——
/// 系统状态页给出「装基础环境选哪个 CUDA 变体」的建议:一个推荐 + 一个备选,共两个。
///
/// <para>🔴 <b>为什么不直接推荐驱动报的那个版本</b>:<c>nvidia-smi</c> 的
/// <c>CUDA Version</c> 是**驱动能支持的上限**,不是该装哪个 torch wheel。
/// 驱动 13.2 的机器装 <c>cu132</c> 的 torch 当然跑得起来,但 ——</para>
/// <list type="number">
///   <item><c>download.pytorch.org</c> 上新 CUDA 索引的 torch 版本覆盖窄
///         (实测 cu132 只有 torch ≥ 2.12.0);</item>
///   <item>更关键的是 <c>xformers</c> / 各 custom node 的**预编译 wheel** 跟不上,
///         <c>pip install xformers</c> 会退化成源码编译或直接失败;</item>
///   <item>CUDA 向后兼容 —— 12.8 的 wheel 在 13.2 驱动上照跑。</item>
/// </list>
/// <para>⇒ 降一个大版本、取该大版本里生态最成熟的那档,是稳定性最优解。
/// 本类把这条判断集中成一张表,便于以后 pytorch.org 变更时只改一处。</para>
///
/// <para><b>「两个版本」的语义</b>:推荐档 + 备选档。备选给「显存/驱动有余量想试新一点」
/// 或「推荐档装不上想退一档」的用户,不铺开 6~8 个选项。</para>
/// </summary>
public static class TorchCudaRecommendationService
{
    /// <summary>
    /// 按系统信息算出 CUDA 变体建议。纯函数,不抛异常 ——
    /// 未检测到 GPU / 版本串解析失败都返回「仅 CPU」或「未检测到」的降级结果。
    /// </summary>
    public static TorchCudaRecommendation Recommend(SystemInfo? info)
    {
        if (info is null)
        {
            return new TorchCudaRecommendation(
                DriverCudaVersion: "",
                RecommendedTag: "",
                RecommendedLabel: "",
                AlternativeTag: null,
                AlternativeLabel: null,
                Reason: "尚未收集系统信息,点「刷新」后给出建议。");
        }

        var driver = info.CudaVersion ?? "";
        // 有 GPU 才谈 CUDA 变体;nvidia-smi 拿不到 CUDA 版本也按「不知道」处理,
        // 但 GPU 存在时至少给出最保守的一档,避免整个建议栏空着。
        var hasGpu = info.Gpus.Count > 0;

        if (!hasGpu && string.IsNullOrWhiteSpace(driver))
        {
            return new TorchCudaRecommendation(
                DriverCudaVersion: "",
                RecommendedTag: "cpu",
                RecommendedLabel: "",
                AlternativeTag: null,
                AlternativeLabel: null,
                Reason: "未检测到 NVIDIA GPU(或 nvidia-smi 不在 PATH)。选 CPU 版即可,或用 GPU 版手动指定。");
        }

        if (!TryParseMajorMinor(driver, out var major, out var minor))
        {
            // GPU 在、但读不到驱动 CUDA 版本 → 给最稳的一档 + 备选,并说明依据不足。
            return new TorchCudaRecommendation(
                DriverCudaVersion: driver,
                RecommendedTag: "cu128",
                RecommendedLabel: "12.8",
                AlternativeTag: "cu126",
                AlternativeLabel: "12.6",
                Reason: "未能从驱动读出 CUDA 版本,按最通用的一档推荐(12.8);12.6 作为备选。");
        }

        // ---- 映射表:驱动上限 → (推荐, 备选)。见类注释里的三条理由。 ----
        if (major >= 13 || (major == 12 && minor >= 8))
        {
            return new TorchCudaRecommendation(
                DriverCudaVersion: driver,
                RecommendedTag: "cu128",
                RecommendedLabel: "12.8",
                AlternativeTag: "cu126",
                AlternativeLabel: "12.6",
                Reason: $"驱动支持到 CUDA {driver}。推荐 12.8:新 CUDA 索引上 torch 版本覆盖窄,"
                      + "且 xformers / custom node 的预编译 wheel 跟不上;CUDA 向后兼容,12.8 在更高驱动上照跑。");
        }

        if (major == 12 && minor >= 6)
        {
            return new TorchCudaRecommendation(
                DriverCudaVersion: driver,
                RecommendedTag: "cu126",
                RecommendedLabel: "12.6",
                AlternativeTag: "cu124",
                AlternativeLabel: "12.4",
                Reason: $"驱动支持到 CUDA {driver}。推荐 12.6(该档 torch / xformers wheel 覆盖最全)。");
        }

        if (major == 12 && minor >= 4)
        {
            return new TorchCudaRecommendation(
                DriverCudaVersion: driver,
                RecommendedTag: "cu124",
                RecommendedLabel: "12.4",
                AlternativeTag: "cu121",
                AlternativeLabel: "12.1",
                Reason: $"驱动支持到 CUDA {driver}。推荐 12.4;12.1 作为备选。");
        }

        if (major == 12 && minor >= 1)
        {
            return new TorchCudaRecommendation(
                DriverCudaVersion: driver,
                RecommendedTag: "cu121",
                RecommendedLabel: "12.1",
                AlternativeTag: "cu118",
                AlternativeLabel: "11.8",
                Reason: $"驱动支持到 CUDA {driver}。推荐 12.1;11.8 作为备选。");
        }

        if (major == 11 && minor >= 8)
        {
            return new TorchCudaRecommendation(
                DriverCudaVersion: driver,
                RecommendedTag: "cu118",
                RecommendedLabel: "11.8",
                AlternativeTag: null,
                AlternativeLabel: null,
                Reason: $"驱动支持到 CUDA {driver}。只能用 11.8;建议升级 NVIDIA 驱动以获得更好的 torch 版本支持。");
        }

        // major < 11,或 11.x 但 minor < 8 —— 驱动太旧,没有任何官方 CUDA wheel 覆盖。
        return new TorchCudaRecommendation(
            DriverCudaVersion: driver,
            RecommendedTag: "",
            RecommendedLabel: "",
            AlternativeTag: null,
            AlternativeLabel: null,
            Reason: $"驱动 CUDA {driver} 过旧,官方 torch CUDA wheel 已无对应索引。请先升级 NVIDIA 驱动。");
    }

    /// <summary>
    /// v1.0.0.x (2026-11-05) 用户追加:「pytorch 版本是不是也推荐下」——
    /// 在 <see cref="Recommend"/> 算出的 CUDA 档位上,**逐档**查该 tag 的 wheel 索引,
    /// 补出「这个 tag 上最高可装的 torch 版本」。
    ///
    /// <para>🔴 两档并行查、互不影响:推荐档查失败只少一个版本号,不影响备选档,
    /// 也不会让整条建议消失。</para>
    ///
    /// <para>返回新 record(不就地改),<see cref="Recommend"/> 仍是纯函数 —— 单测
    /// 只测它就能确定性断言,不必 mock HTTP。</para>
    /// </summary>
    /// <param name="recommendation"><see cref="Recommend"/> 的结果。</param>
    /// <param name="wheelIndex">wheel 索引查询器;null → 原样返回(不补版本号)。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task<TorchCudaRecommendation> EnrichWithTorchVersionsAsync(
        TorchCudaRecommendation recommendation,
        PyTorchTorchWheelIndex? wheelIndex,
        CancellationToken ct = default)
    {
        if (recommendation is null) throw new ArgumentNullException(nameof(recommendation));
        if (wheelIndex is null) return recommendation;
        if (!recommendation.HasRecommendation) return recommendation;

        var recommendedTask = wheelIndex.GetMaxTorchVersionAsync(
            recommendation.RecommendedTag, ct);
        var alternativeTask = recommendation.AlternativeTag is null
            ? Task.FromResult<string?>(null)
            : wheelIndex.GetMaxTorchVersionAsync(recommendation.AlternativeTag, ct);

        var recommendedTorch = await recommendedTask.ConfigureAwait(false);
        var alternativeTorch = await alternativeTask.ConfigureAwait(false);

        return recommendation with
        {
            RecommendedTorchVersion = recommendedTorch,
            AlternativeTorchVersion = alternativeTorch,
        };
    }

    /// <summary>
    /// 解析 <c>"13.2"</c> / <c>"12.6"</c> / <c>"12.10"</c> 这类
    /// <c>MAJOR.MINOR</c> 版本串。末尾带额外段落(如 <c>"13.2.1"</c>)也接受。
    /// 空 / 非数字 / 负数 → false。
    /// </summary>
    internal static bool TryParseMajorMinor(string? text, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Trim().Split('.');
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], out major)) return false;
        if (!int.TryParse(parts[1], out minor)) return false;
        return major > 0 && minor >= 0;
    }
}
