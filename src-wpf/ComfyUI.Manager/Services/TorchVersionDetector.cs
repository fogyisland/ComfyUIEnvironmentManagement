using System.IO;
using System.Text.RegularExpressions;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v1.0.0.x (2026-08-30):读 &lt;venv&gt;/Lib/site-packages/torch/version.py 第 1 行
/// <c>__version__ = 'X.Y.Z+cuNNN'</c> 解析 torch 实际部署版本。
/// 比启动 python <c>-c "import torch; print(torch.__version__)"</c> 快两个数量级(纯
/// file read + 正则,&lt;5ms vs 启动 python ~1.5s),适合 env-list Load 末尾同步跑
/// (10 个 env = 50ms 总开销可接受,异步会拖 UI refresh timing)。
/// </summary>
public static class TorchVersionDetector
{
    // 严格匹配 torch 官方 version.py 格式:`__version__ = '2.4.0+cu121'` /
    // `__version__ = "2.4.0"` / 含 dev suffix 等(PyTorch nightly 用 `2.6.0.dev20240101`)。
    // 不贪心捕获版本字符串内可能出现的引号(实际 torch 不会,但防御性写)。
    private static readonly Regex VersionLineRegex = new(
        @"^__version__\s*=\s*['""]([^'""\r\n]+)['""]",
        RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>
    /// 探测 env 实际部署的 torch 版本。返回版本字符串(原样,如 <c>"2.4.0+cu121"</c>),
    /// 或 <c>null</c>(venv 无 torch / version.py 不存在 / 解析失败 / env.VenvPath 空)。
    /// 不抛异常 — Load 主流程不应因 torch 探测 IO 错误而崩。
    /// </summary>
    public static string? TryDetect(Environment env)
    {
        if (string.IsNullOrEmpty(env.VenvPath)) return null;
        var versionPy = Path.Combine(env.VenvPath, "Lib", "site-packages", "torch", "version.py");
        if (!File.Exists(versionPy)) return null;

        try
        {
            // 只读前 1KB — version.py 头部声明 ~150 字节。避免读整个文件浪费 IO。
            using var fs = new FileStream(versionPy, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sr = new StreamReader(fs);
            var head = sr.ReadLine() is { } l1 ? l1 + "\n"
                     : "";
            head += sr.ReadLine() is { } l2 ? l2 + "\n" : "";
            head += sr.ReadLine() is { } l3 ? l3 + "\n" : "";
            head += sr.ReadLine() is { } l4 ? l4 : "";
            var m = VersionLineRegex.Match(head);
            return m.Success ? m.Groups[1].Value : null;
        }
        catch
        {
            return null; // IO 错误 / 权限 / 文件中途被删 — 都不致命
        }
    }
}