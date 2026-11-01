using System;
using ComfyUI.Manager.Infrastructure;

namespace ComfyUI.Manager.Tests;

/// <summary>
/// v0.6.22.xx:测试套件专用 helper — 从 <c>HTTP_PROXY</c> / <c>HTTPS_PROXY</c> 环境变量
/// 解析 <see cref="HttpProxyConfig"/>,只用于 git 相关测试(GitRunner / ComfyUIManagerInstaller)
/// 避开 GitHub 偶发限流 / parallel-test contention 导致的 timeout。
///
/// <para>
/// 设计:<b>细粒度</b> — 只在调用方需要时启用,不像 CI 那种全局 <c>HTTP_PROXY</c>
/// 会污染所有网络测试(<c>NodeOperationsProgressTests</c> 用 <c>example.com/repo.git</c>,
/// 走代理会变慢 5x 反而触发新 timeout)。
/// </para>
///
/// <para>
/// 用法:<c>var proxy = TestProxyEnv.FromEnv(); var runner = new GitRunner("git", proxy);</c>
/// </para>
///
/// <para>
/// 环境变量未设置 / 解析失败 → 返 <c>null</c>(等同 <c>HttpProxyConfig.Disabled</c>),
/// 行为跟改前一致。
/// </para>
/// </summary>
public static class TestProxyEnv
{
    /// <summary>
    /// 尝试从 env 解析 proxy config。读取顺序:<c>HTTP_PROXY</c> → <c>HTTPS_PROXY</c>。
    /// 任一为合法 absolute URI(<c>http://host:port</c> / <c>socks5://host:port</c> 等)
    /// 即返 enabled config;否则返 null。
    /// </summary>
    public static HttpProxyConfig? FromEnv()
    {
        var raw = Environment.GetEnvironmentVariable("HTTP_PROXY")
               ?? Environment.GetEnvironmentVariable("HTTPS_PROXY");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return null;
        if (string.IsNullOrWhiteSpace(uri.Host)) return null;

        var port = uri.IsDefaultPort ? DefaultPortFor(uri.Scheme) : uri.Port;
        return new HttpProxyConfig
        {
            Enabled = true,
            Url = uri.Host,
            Port = port,
        };
    }

    private static int DefaultPortFor(string scheme) => scheme.ToLowerInvariant() switch
    {
        "https" => 443,
        "socks5" => 1080,
        _ => 80,
    };
}