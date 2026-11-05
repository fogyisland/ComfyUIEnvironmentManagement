using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;

namespace ComfyUI.Manager.Data;

/// <summary>
/// v1.0.0.x (2026-11-05) 用户原话:「pytorch 版本是不是也推荐下」。
///
/// <para>🔴 <b>为什么必须按 CUDA tag 分别查</b>:同一个 torch 版本在各 CUDA 索引上的
/// 覆盖**并不一致**。实测(2026-11-05):</para>
/// <code>
///   cu118 max torch 2.7.1     cu126 max 2.14.1    cu130 max 2.14.1
///   cu121 max 2.5.1           cu128 max 2.11.0    cu132 max 2.15.0
///   cu124 max 2.6.0                                cu134 max 2.15.0
/// </code>
/// <para>⇒ 若按「PyPI 最新 stable(2.15.0)+ 推荐 tag(cu128)」拼建议,用户执行
/// <c>pip install torch==2.15.0 --index-url .../whl/cu128</c> 会**装不上**。
/// 所以 torch 版本必须从该 tag 自己的索引页里读「最高可装」。</para>
///
/// <para><b>数据源</b>:<c>https://download.pytorch.org/whl/{tag}/torch/</c> 的
/// HTML 索引(约 90~150 KB / 页,实测 2~3 s)。只取 <c>cp3xx-win_amd64</c> 的
/// wheel 文件名,与 <see cref="BaseEnvProfile.BuildPipArgs"/> 生成的
/// <c>--index-url https://download.pytorch.org/whl/{tag}</c> 完全对应。</para>
///
/// <para><b>失败语义</b>:任何失败(HTTP 错 / 超时 / 页面格式变化)返回 null,
/// 调用方退回「只报 CUDA 版本、不报 torch 版本」的老文案 —— 绝不猜版本号,
/// 那会让用户拿着装不上的组合去 pip。</para>
/// </summary>
public class PyTorchTorchWheelIndex
{
    /// <summary>download.pytorch.org 的 wheel 索引根。</summary>
    public const string BaseUrl = "https://download.pytorch.org/whl/";

    /// <summary>
    /// wheel 文件名里的版本段:<c>torch-2.11.0+cu128-cp312-cp312-win_amd64.whl</c>。
    /// URL 里 <c>+</c> 会被编码成 <c>%2B</c>,两种写法都认。
    /// </summary>
    private static readonly Regex WinWheelRegex = new(
        @"torch-(?<ver>\d+\.\d+\.\d+)(?:%2B|\+)cu\d+-(?<py>cp3\d+)-cp3\d+-win_amd64\.whl",
        RegexOptions.Compiled);

    private readonly HttpClient _http;

    public PyTorchTorchWheelIndex(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    /// <summary>
    /// 查 <paramref name="cudaTag"/> 索引上**最高可装**的 stable torch 版本。
    /// 查不到 / 解析不出 → <c>null</c>(不抛)。
    /// </summary>
    /// <param name="cudaTag">cu-tag,如 <c>cu128</c>;"cpu" / 空 → 直接返回 null(不走网络)。</param>
    public virtual async Task<string?> GetMaxTorchVersionAsync(
        string cudaTag, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cudaTag)) return null;
        if (string.Equals(cudaTag, "cpu", StringComparison.OrdinalIgnoreCase)) return null;

        try
        {
            var url = BaseUrl + cudaTag + "/torch/";
            var html = await _http.GetStringAsync(url, ct).ConfigureAwait(false);
            return ParseMaxTorchVersion(html);
        }
        catch (Exception ex) when (
            ex is HttpRequestException
            or TaskCanceledException
            or OperationCanceledException
            or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// 从 wheel 索引页 HTML 抽最高 stable torch 版本。纯函数,便于单测。
    /// 没有匹配 → null。
    /// </summary>
    public static string? ParseMaxTorchVersion(string? html)
    {
        if (string.IsNullOrEmpty(html)) return null;

        string? best = null;
        var bestKey = Array.Empty<int>();

        foreach (Match m in WinWheelRegex.Matches(html))
        {
            var ver = m.Groups["ver"].Value;
            var key = ParseVersionKey(ver);
            if (key is null) continue;
            if (best is null || CompareKeys(key, bestKey) > 0)
            {
                best = ver;
                bestKey = key;
            }
        }

        return best;
    }

    /// <summary><c>"2.11.0"</c> → <c>[2,11,0]</c>;含非数字段 → null。</summary>
    private static int[]? ParseVersionKey(string version)
    {
        var parts = version.Split('.');
        var key = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out key[i])) return null;
        }
        return key;
    }

    /// <summary>逐段比较,短的一方缺段按 0 处理。</summary>
    private static int CompareKeys(int[] a, int[] b)
    {
        var len = Math.Max(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var av = i < a.Length ? a[i] : 0;
            var bv = i < b.Length ? b[i] : 0;
            if (av != bv) return av.CompareTo(bv);
        }
        return 0;
    }
}
