using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<b>L2 写 tool —— 设置读写</b>(2 个:
/// <c>settings_get</c> / <c>settings_set</c>)。
///
/// <para><b>形状</b>:非静态 <c>sealed</c> 类 + <b>构造注入</b> + 公开实例方法。</para>
///
/// <para><b>🔴 红线 1 —— <c>settings_get</c> 绝不泄漏凭据</b>:
/// 只输出 <see cref="McpSettingsFields"/> 里<b>显式列出</b>的白名单字段(20 个),
/// 6 个凭据字段(<c>mcp_token</c> / <c>nodelist_api_token</c> / <c>civitai_api_token</c> /
/// <c>huggingface_api_token</c> / <c>modelscope_api_token</c> / <c>github_token</c>)
/// <b>连键名都不出现</b>在返回体里 —— 用了白名单而不是黑名单,
/// 新加凭据字段当天就自动不可见。</para>
///
/// <para><b>🔴 红线 2 —— <c>settings_set</c> 改不动 MCP 自身</b>:
/// <c>mcp_token</c> / <c>mcp_enabled</c> / <c>mcp_port</c> 三个字段<b>只读</b>。
/// 三重保险:① 可写白名单里<b>根本没有</b>它们;② 应用 patch 后<b>显式还原</b>为原值
/// (<b>必须在 Save 之前</b>);③ 返回体的 <c>ignored_fields</c> 里点名。</para>
///
/// <para><b>🔴 未知字段名 ⇒ <c>INVALID_ARGUMENT</c></b>:不静默忽略 ——
/// 静默忽略会让 AI 以为「改成功了」,而实际什么都没发生。</para>
///
/// <para><b>⚠️ 落盘语义</b>:本 tool 直接改 <b>app 内存里那一份 <see cref="Models.Settings"/></b>,
/// 再交给 <see cref="SettingsRepository.Save"/> 落盘 —— 与 T11 的 Settings UI
/// <b>完全同构</b>(UI 也是「改 app 内存那份 → Save」)⇒ 两条路径语义一致,
/// 不会出现「MCP 改的」与「UI 改的」互相覆盖。</para>
///
/// <para><b>🔴 为什么不走 <c>SettingsRepository.Load()</c></b>(协调者 2026-11-02 裁决 3):
/// <c>Save(s)</c> 写的是<b>整个对象</b>(没有「只写一个键」的选项)。
/// 若先 <c>Load()</c> 再改再 <c>Save()</c>,写回的是<b>磁盘旧值 + 补丁</b>
/// ⇒ 用户在 Settings 界面改了但<b>还没点保存</b>(UI 走 <c>MarkDirty</c> 延迟保存)的那些改动
/// 会被<b>静默抹掉</b>;而且 app 内存那份与磁盘那份本来就是<b>两个对象</b>,
/// 「读 A 改 B 写 C」会制造第三份状态。
/// ⇒ 一律用 app 那一个实例。</para>
/// </summary>
public sealed class SettingsTools
{
    /// <summary>读设置 tool 名。</summary>
    public const string SettingsGetToolName = "settings_get";

    /// <summary>
    /// 读设置 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para><b>🔴 必须逐个列出返回字段名</b>(铁律 E):AI 照 description 找字段
    /// ⇒ description 少写一个,AI 就读不到那个值。</para>
    ///
    /// <para><b>⚠️ 描述里不点任何 token 的名字</b>:只说「凭据类字段一律不返回」——
    /// 连键名都不提,免得 description 本身把敏感字段名散播出去。</para>
    /// </summary>
    public const string SettingsGetToolDescription =
        "读取应用当前的设置(只读,无参数)。"
        + "返回 JSON 对象,只包含以下白名单字段(键名与 settings.inf 里的键名完全一致):"
        + "theme(字符串)、theme_mode(字符串,light/dark)、language(字符串)、"
        + "catalog_auto_refresh(布尔)、catalog_cache_ttl_minutes(整数)、"
        + "max_concurrent_downloads(整数)、enable_nsfw_in_marketplace(布尔)、"
        + "mcp_enabled(布尔,只读)、mcp_port(整数,只读)、default_python_version(字符串)、"
        + "comfyui_startup_timeout_seconds(整数)、workflow_source_community_json_enabled(布尔)、"
        + "workflow_source_civitai_enabled(布尔)、workflow_source_openart_enabled(布尔)、"
        + "model_source_civitai_enabled(布尔)、model_source_huggingface_enabled(布尔)、"
        + "model_source_modelscope_enabled(布尔)、model_source_civitai_use_mirror(布尔)、"
        + "model_source_huggingface_use_mirror(布尔)、model_source_modelscope_use_mirror(布尔)。"
        + "凭据类字段(各类 API token)一律不会返回;路径类字段也不返回 —— 避免改坏用户环境。";

    /// <summary>改设置 tool 名。</summary>
    public const string SettingsSetToolName = "settings_set";

    /// <summary>
    /// 改设置 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para><b>🔴 必须写明「有写副作用 + 会落盘」</b>:AI 要知道这不是预览,
    /// 改完立刻生效且重启后仍在。</para>
    /// </summary>
    public const string SettingsSetToolDescription =
        "修改应用设置(有写副作用:会真的落盘到 settings.inf,重启后依然生效)。"
        + "参数:patches(必填,数组;每项含 key(字符串,字段名)与 value(该字段的新值))。"
        + "可改字段共 18 个:theme、theme_mode、language、catalog_auto_refresh、"
        + "catalog_cache_ttl_minutes、max_concurrent_downloads、enable_nsfw_in_marketplace、"
        + "default_python_version、comfyui_startup_timeout_seconds、"
        + "workflow_source_community_json_enabled、workflow_source_civitai_enabled、"
        + "workflow_source_openart_enabled、model_source_civitai_enabled、"
        + "model_source_huggingface_enabled、model_source_modelscope_enabled、"
        + "model_source_civitai_use_mirror、model_source_huggingface_use_mirror、"
        + "model_source_modelscope_use_mirror。"
        + "value 的类型必须与字段类型严格一致:布尔字段传 true/false,整数字段传整数,字符串字段传字符串。"
        + "值域限制:catalog_cache_ttl_minutes ≥ 0,max_concurrent_downloads ≥ 1,"
        + "comfyui_startup_timeout_seconds ≥ 1,theme_mode 只能是 light 或 dark。"
        + "只读字段(mcp_token / mcp_enabled / mcp_port)改了也不会生效,会出现在返回体的 ignored_fields 里。"
        + "返回 JSON 字符串,含:success(是否成功)、applied_fields(实际改动的字段名数组)、"
        + "ignored_fields(被忽略的只读字段名数组)、settings(改完之后的设置快照,字段与 settings_get 一致)。"
        + "错误:字段名不存在、类型不符、值域不合法都返回 INVALID_ARGUMENT(不会静默忽略)。";

    private readonly Settings _settings;
    private readonly SettingsRepository _repository;

    /// <summary>
    /// 构造 tool 实例。
    /// </summary>
    /// <param name="settings">
    /// <b>app 内存里那一份</b>设置实例(T12 必须注册 app 的同一个实例 ——
    /// <c>services.AddSingleton(settings)</c> ⇒ 与 Settings UI 改的是同一份状态)。
    /// </param>
    /// <param name="repository">设置仓库(T12 用<b>同一个实例</b>注入 —— 它持有 settings.inf 的路径)。</param>
    public SettingsTools(Settings settings, SettingsRepository repository)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    /// <summary>
    /// 读取设置(白名单)。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>设置快照的 JSON 字符串。</returns>
    public Task<string> SettingsGetAsync(CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            // 🔴 读的是 app 内存那一份 —— 与 settings_set 改的是同一份状态
            // (不是从磁盘 Load 出来的另一个副本)。
            var snapshot = McpSettingsFields.SnapshotReadable(_settings);

            return JsonSerializer.Serialize(snapshot, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 修改设置(白名单 + 只读字段还原 + 落盘)。
    /// </summary>
    /// <param name="patches">待修改项(必填,非空)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>修改结果的 JSON 字符串。</returns>
    public Task<string> SettingsSetAsync(
        IReadOnlyList<SettingsPatchItem> patches,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            if (patches is null || patches.Count == 0)
            {
                throw new ArgumentException("patches 不能为空 —— 至少要有一个待修改项", nameof(patches));
            }

            var settings = _settings;

            // —— ① 全量校验(原子)——
            // ⚠️ 先把**所有**项校验完再改:边改边校验 ⇒ 后面的项不合法时,
            // 前面几项已经改了却没落盘 ⇒ 内存与磁盘不一致。
            var planned = new List<PlannedPatch>(patches.Count);

            foreach (var patch in patches)
            {
                if (patch is null)
                {
                    throw new ArgumentException("patches 里不能有 null 项", nameof(patches));
                }

                var key = (patch.Key ?? string.Empty).Trim();
                if (key.Length == 0)
                {
                    throw new ArgumentException("patches 里有 key 为空的项", nameof(patches));
                }

                // 🔴 只读字段(含凭据)⇒ 忽略,不报错、不修改。
                if (McpSettingsFields.IgnoredKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!McpSettingsFields.TryGet(key, out var field))
                {
                    throw new ArgumentException(
                        $"未知的设置字段 '{key}' —— 可改字段:{string.Join("、", McpSettingsFields.WritableKeys)}",
                        nameof(patches));
                }

                if (!field.Writable)
                {
                    throw new ArgumentException(
                        $"设置字段 '{field.Key}' 是只读的 —— 可改字段:{string.Join("、", McpSettingsFields.WritableKeys)}",
                        nameof(patches));
                }

                if (!McpSettingsFields.TryConvert(patch.Value, field.Kind, out var value, out var convertError))
                {
                    throw new ArgumentException(
                        $"设置字段 '{field.Key}' 的值类型不对 —— {convertError}",
                        nameof(patches));
                }

                if (field.Validate is not null)
                {
                    try
                    {
                        field.Validate(value!);
                    }
                    catch (ArgumentException ex)
                    {
                        throw new ArgumentException(
                            $"设置字段 '{field.Key}' 的值不合法 —— {ex.Message}",
                            nameof(patches));
                    }
                }

                planned.Add(new PlannedPatch(field, value!));
            }

            // —— ② 记下 MCP 三字段的原值(还原用)——
            var originalToken = settings.McpToken;
            var originalEnabled = settings.McpEnabled;
            var originalPort = settings.McpPort;

            // —— ③ 应用白名单内的字段 ——
            foreach (var plan in planned)
            {
                plan.Field.Write(settings, plan.Value);
            }

            // —— ④ 🔴 显式还原三个 MCP 字段(双保险)——
            // ⚠️ 顺序必须在 Save **之前**:先 Save 再还原 ⇒ 落盘的是被篡改的值
            // ⇒ 下次启动 MCP 状态与用户预期不符(例如 token 被改 ⇒ 用户的客户端再也连不上)。
            settings.McpToken = originalToken;
            settings.McpEnabled = originalEnabled;
            settings.McpPort = originalPort;

            // —— ⑤ 落盘(不改就等于没改:重启就没了)——
            // ⚠️ 落盘的是 **app 内存那一份** ⇒ 用户在 Settings 界面改了还没保存的那些改动
            // 会**一起落盘**(不丢)—— 这正是我们要的(与 UI 路径同构)。
            _repository.Save(settings);

            var applied = planned
                .Select(plan => plan.Field.Key)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var dto = new SettingsSetOutcome(
                true,
                applied,
                McpSettingsFields.IgnoredKeys.ToList(),
                McpSettingsFields.SnapshotReadable(settings));

            return JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 已通过校验、待应用的一项修改。
    /// </summary>
    /// <param name="Field">目标字段定义。</param>
    /// <param name="Value">转换后的值。</param>
    private sealed record PlannedPatch(McpSettingsField Field, object Value);
}

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<c>settings_set</c> 的<b>单项入参</b>。
///
/// <para><b>形状</b>:照 T9 的 <c>BulkUpdateJob</c> 范式 —— 单一 record、两个属性、
/// <b>不带 <c>[JsonPropertyName]</c></b>(入参绑定由 SDK 自己的 serializer 负责,
/// 属性名走 camelCase ⇒ 对外就是 <c>key</c> / <c>value</c>;camelCase == snake_case,
/// 两套命名规则碰巧一致,不冲突)。</para>
///
/// <para><b>🔴 <c>Value</c> 必须是必填</b>(协调者裁定):<c>object Value</c> <b>不给默认值</b> ——
/// 给了默认值,SDK 生成 schema 时就会把它排除出 <c>required</c>
/// ⇒ AI 看到 schema 说「value 可选」⇒ 它敢不传就调。</para>
///
/// <para><b>⚠️ <c>Value</c> 的类型是 <c>object</c>(不是 <c>JsonElement</c>)</b>:
/// 对外契约里不出现任何 .NET 专有类型名;运行时拿到的是 <c>JsonElement</c>
/// (System.Text.Json 对 <c>object</c> 的既定物化行为)⇒ 转换逻辑见
/// <see cref="McpSettingsFields.TryConvert"/>。</para>
/// </summary>
/// <param name="Key">设置字段名(= <c>settings.inf</c> 的键)。</param>
/// <param name="Value">新值(类型须与字段类型一致)。</param>
public sealed record SettingsPatchItem(string Key, object Value);

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<c>settings_set</c> 的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Success">是否成功(本 tool 走到返回体就意味着成功)。</param>
/// <param name="AppliedFields">实际改动的字段名。</param>
/// <param name="IgnoredFields">被忽略的只读字段名(固定包含 MCP 的三个只读字段)。</param>
/// <param name="Settings">改完之后的设置快照(字段与 <c>settings_get</c> 一致)。</param>
public sealed record SettingsSetOutcome(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("applied_fields")] IReadOnlyList<string> AppliedFields,
    [property: JsonPropertyName("ignored_fields")] IReadOnlyList<string> IgnoredFields,
    [property: JsonPropertyName("settings")] IReadOnlyDictionary<string, object?> Settings);
