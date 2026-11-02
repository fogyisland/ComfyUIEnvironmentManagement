using System;
using System.Security.Cryptography;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T11:MCP bearer token 的生成器。
///
/// <para><b>为什么放这里而不是 SettingsViewModel 私有方法</b>:token 的「首次生成」
/// 有两个触发点 —— ① T11 的 Settings 勾选框启用 MCP 时;② T12 的 App 启动时
/// (settings 已有 <c>mcp_enabled=true</c> 但 token 为空)。两处必须用<b>同一套算法</b>
/// ⇒ 抽成公共工具,避免两个地方生成出不同格式的 token。</para>
///
/// <para><b>格式</b>:32 字节 CSPRNG 随机数 → 小写 hex(64 个字符)。
/// 与 <c>Models/Settings.McpToken</c> 的注释一致。</para>
///
/// <para><b>🔴 token 绝不能进日志</b> —— 本类只返回 token 字符串,不写任何日志。</para>
/// </summary>
public static class McpTokenGenerator
{
    /// <summary>token 字节长度(32 字节 = 64 个 hex 字符)。</summary>
    public const int TokenByteLength = 32;

    /// <summary>
    /// 生成一个新的 bearer token(小写 hex,64 字符)。
    /// </summary>
    public static string Generate()
    {
        Span<byte> buffer = stackalloc byte[TokenByteLength];
        RandomNumberGenerator.Fill(buffer);
        return Convert.ToHexString(buffer).ToLowerInvariant();
    }
}
