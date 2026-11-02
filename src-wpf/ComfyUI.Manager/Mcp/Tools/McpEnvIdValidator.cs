using System;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<b>envId 校验器</b>(所有 tool 类共用一份,铁律 F)。
///
/// <para><b>为什么要有这一层</b>(铁律 F:校验规则只写一份,所有调用方共享):
/// T6 的 <c>EnvLifecycleTools</c>、T7 的 <c>NodeLifecycleTools</c>、
/// T9 的 <c>DestructiveTools</c> 各自抄了一份「trim + 判空」的 <c>RequireEnvId</c>,
/// T10 又要写第四份 —— 同一个参数名四份实现,迟早漂移
/// (T9 的 <c>nodeId</c> 就是这么出事的:<c>preview</c> 用宽松版、<c>execute</c> 用严格版
/// ⇒ 签了一张永远用不了的票)。
/// ⇒ 抽成共享类,所有调用方都调它 ⇒ 规则永远一致。</para>
///
/// <para><b>✅ T10 fix round 1(F-6)—— 全量统一</b>:
/// 协调者逐字比对过 6 份实现(本类 + 5 个 tool 类各自的 private 副本),
/// 发现<b>逻辑 / 报错文案 / <c>ParamName</c> 三者逐字完全一致</b> ⇒ 纯冗余、零行为差异
/// ⇒ 已把 <c>DestructiveTools</c> / <c>EnvLifecycleTools</c> / <c>EnvTools</c> /
/// <c>NodeLifecycleTools</c> / <c>NodeTools</c> 里的 private <c>RequireEnvId</c>
/// <b>全部删除</b>(5 份副本 / 14 处调用点),改为统一调 <see cref="Require"/>。
/// ⇒ 现在全仓<b>只有这一份</b> envId 校验实现 ⇒ 不可能再漂移。</para>
///
/// <para><b>为什么 envId 不需要像 nodeId 那样的严格白名单</b>:
/// <c>envId</c> 只是仓库主键,最终被拿去查 SQLite(参数化查询)与拼根目录
/// —— 它<b>不直接</b>进任何 <c>Path.Combine</c> 的删除/移动路径
/// (删除路径走的是 <c>env.RootPath</c>,那是服务端从库里读出来的)。
/// ⇒ 判空 + 去空白即可。</para>
///
/// <para><b>错误码</b>:失败抛 <see cref="ArgumentException"/>(带 <c>ParamName</c>)
/// ⇒ 由 <c>McpErrorMapper</c> 映射成 <c>INVALID_ARGUMENT</c> + <c>detail.parameter</c>。</para>
/// </summary>
public static class McpEnvIdValidator
{
    /// <summary>
    /// 校验并规范化 envId —— 失败时抛 <see cref="ArgumentException"/>。
    /// </summary>
    /// <param name="envId">待校验的环境 id。</param>
    /// <returns>规范化后的 envId(去首尾空白)。</returns>
    /// <exception cref="ArgumentException">envId 为 null / 空白。</exception>
    public static string Require(string envId)
    {
        var id = (envId ?? string.Empty).Trim();
        if (id.Length == 0)
        {
            throw new ArgumentException("envId 不能为空 —— 请提供环境 id", nameof(envId));
        }

        return id;
    }
}
