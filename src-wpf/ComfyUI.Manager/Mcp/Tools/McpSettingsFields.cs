using System;
using System.Collections.Generic;
using System.Text.Json;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<c>settings_get</c> / <c>settings_set</c> 共用的
/// <b>字段白名单表</b>(Ruling 105 / Ruling 106 · 铁律 F:校验规则只写一份)。
///
/// <para><b>为什么单独一张表</b>:
/// <c>settings_get</c> 要「读哪些字段」,<c>settings_set</c> 要「能改哪些字段」,
/// 而这两个集合必须<b>互相对齐</b>(AI 能读到的字段,应该也能改;反过来也一样)
/// ⇒ 若两处各写一份清单,迟早漂移(加字段时漏一处 ⇒ AI 读得到却改不了,或反之)。
/// ⇒ 抽成一张表,<b>可读集合 = 可写集合 + 2 个只读字段</b>,一处定义两处用。</para>
///
/// <para><b>🔴 对外键名 = <c>Settings</c> 的 <c>[JsonPropertyName]</c></b>
/// —— 也就是用户在 <c>settings.inf</c> 里看到的键名
/// (<c>Services/Inf/InfSettingsSerializer.SerializeToDict</c> 就是反射这些属性生成 key 的)。
/// ⇒ AI 改的键 = 用户能自己去 <c>settings.inf</c> 里核对、能手工改的键;
/// ⇒ 落盘<b>不需要</b>任何「对外名 → C# 属性」的映射表 ⇒ 一处定义、零映射、不会漏。</para>
///
/// <para><b>🔴 白名单而非黑名单</b>:新加一个凭据字段(如某个 API token)时,
/// 它<b>默认不可见、不可改</b> —— 不需要记得去黑名单里补一行。
/// 若用「先取全部再剔几个」⇒ 新加 token 字段当天就会泄漏。</para>
///
/// <para><b>🔴 凭据字段一个都不在表里</b>:
/// <c>mcp_token</c> / <c>nodelist_api_token</c> / <c>civitai_api_token</c> /
/// <c>huggingface_api_token</c> / <c>modelscope_api_token</c> / <c>github_token</c>
/// —— <b>连键名都不出现在任何 tool 返回体里</b>(红线 1)。</para>
///
/// <para><b>⚠️ 路径字段一个都不在表里</b>:AI 改了 <c>envs_dir</c> / <c>install_path</c>
/// 这类字段会直接毁掉用户环境 ⇒ 连<b>只读</b>都不给。</para>
/// </summary>
public static class McpSettingsFields
{
    /// <summary>
    /// 全部字段定义 —— <b>顺序即对外呈现顺序</b>(description 里也是这个顺序)。
    /// </summary>
    public static readonly IReadOnlyList<McpSettingsField> All = new List<McpSettingsField>
    {
        new("theme", McpSettingsValueKind.String, readable: true, writable: true,
            read: s => s.Theme,
            write: (s, v) => s.Theme = (string)v),

        // —— 🔴 F-1:写**规范化后**的值(与 validate 共用 McpThemeMode.Normalize)——
        // 原来这里原样落盘,而 SettingsViewModel.ParseThemeMode 是**大小写敏感的精确匹配**
        // ⇒ AI 传 "Light" ⇒ 校验通过、落盘 "Light" ⇒ 应用侧落定到 Dark
        // (用户说「切浅色」结果 app 变成深色)。
        // —— 🔴 F-3:值域放宽到 light / dark / system(与 SettingsViewModel.ThemeModes 一致,
        // 协调者裁决:notes §9.5 的「只有 light/dark」是中间产物,以 app 实际能力为准)。
        new("theme_mode", McpSettingsValueKind.String, readable: true, writable: true,
            read: s => s.ThemeMode,
            write: (s, v) => s.ThemeMode = McpThemeMode.Normalize((string)v),
            validate: v =>
            {
                if (!McpThemeMode.TryNormalize((string)v, out _))
                {
                    throw new ArgumentException(
                        "theme_mode 的合法取值只有 light / dark / system(当前值:" + (string)v + ")",
                        "theme_mode");
                }
            }),

        new("language", McpSettingsValueKind.String, readable: true, writable: true,
            read: s => s.Language,
            write: (s, v) => s.Language = (string)v),

        new("catalog_auto_refresh", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.CatalogAutoRefresh,
            write: (s, v) => s.CatalogAutoRefresh = (bool)v),

        new("catalog_cache_ttl_minutes", McpSettingsValueKind.Int, readable: true, writable: true,
            read: s => s.CatalogCacheTtlMinutes,
            write: (s, v) => s.CatalogCacheTtlMinutes = (int)v,
            validate: v =>
            {
                if ((int)v < 0)
                {
                    throw new ArgumentException(
                        "catalog_cache_ttl_minutes 不能为负数(当前值:" + (int)v + ")",
                        "catalog_cache_ttl_minutes");
                }
            }),

        new("max_concurrent_downloads", McpSettingsValueKind.Int, readable: true, writable: true,
            read: s => s.MaxConcurrentDownloads,
            write: (s, v) => s.MaxConcurrentDownloads = (int)v,
            validate: v =>
            {
                if ((int)v < 1)
                {
                    throw new ArgumentException(
                        "max_concurrent_downloads 至少为 1(当前值:" + (int)v + ")",
                        "max_concurrent_downloads");
                }
            }),

        new("enable_nsfw_in_marketplace", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.EnableNsfwInMarketplace,
            write: (s, v) => s.EnableNsfwInMarketplace = (bool)v),

        // —— 🔴 只读字段:MCP 自身的开关 / 端口 ——
        // 可读但**不可改** ⇒ 排除在可写白名单之外(白名单里没有它们 ⇒ 传了也匹配不上),
        // 并且在 settings_set 里**显式还原**(双保险,Ruling 106)。
        new("mcp_enabled", McpSettingsValueKind.Bool, readable: true, writable: false,
            read: s => s.McpEnabled,
            write: (s, v) => s.McpEnabled = (bool)v),

        new("mcp_port", McpSettingsValueKind.Int, readable: true, writable: false,
            read: s => s.McpPort,
            write: (s, v) => s.McpPort = (int)v),

        new("default_python_version", McpSettingsValueKind.String, readable: true, writable: true,
            read: s => s.DefaultPythonVersion,
            write: (s, v) => s.DefaultPythonVersion = (string)v),

        new("comfyui_startup_timeout_seconds", McpSettingsValueKind.Int, readable: true, writable: true,
            read: s => s.ComfyUiStartupTimeoutSeconds,
            write: (s, v) => s.ComfyUiStartupTimeoutSeconds = (int)v,
            validate: v =>
            {
                if ((int)v < 1)
                {
                    throw new ArgumentException(
                        "comfyui_startup_timeout_seconds 至少为 1(当前值:" + (int)v + ")",
                        "comfyui_startup_timeout_seconds");
                }
            }),

        new("workflow_source_community_json_enabled", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.WorkflowSourceCommunityJsonEnabled,
            write: (s, v) => s.WorkflowSourceCommunityJsonEnabled = (bool)v),

        new("workflow_source_civitai_enabled", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.WorkflowSourceCivitAiEnabled,
            write: (s, v) => s.WorkflowSourceCivitAiEnabled = (bool)v),

        new("workflow_source_openart_enabled", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.WorkflowSourceOpenArtEnabled,
            write: (s, v) => s.WorkflowSourceOpenArtEnabled = (bool)v),

        new("model_source_civitai_enabled", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.ModelSourceCivitAiEnabled,
            write: (s, v) => s.ModelSourceCivitAiEnabled = (bool)v),

        new("model_source_huggingface_enabled", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.ModelSourceHuggingFaceEnabled,
            write: (s, v) => s.ModelSourceHuggingFaceEnabled = (bool)v),

        new("model_source_modelscope_enabled", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.ModelSourceModelScopeEnabled,
            write: (s, v) => s.ModelSourceModelScopeEnabled = (bool)v),

        new("model_source_civitai_use_mirror", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.ModelSourceCivitAiUseMirror,
            write: (s, v) => s.ModelSourceCivitAiUseMirror = (bool)v),

        new("model_source_huggingface_use_mirror", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.ModelSourceHuggingFaceUseMirror,
            write: (s, v) => s.ModelSourceHuggingFaceUseMirror = (bool)v),

        // —— 三个镜像开关是同款功能(国内镜像)⇒ 必须能力对等 ——
        // 漏掉 ModelScope 这一个 ⇒ AI 看不到它的状态 ⇒ 无法判断该不该走镜像
        // (ModelScope 恰恰是国内用户最常用的源),而用户在 UI 里能改它(SettingsView.xaml)。
        new("model_source_modelscope_use_mirror", McpSettingsValueKind.Bool, readable: true, writable: true,
            read: s => s.ModelSourceModelScopeUseMirror,
            write: (s, v) => s.ModelSourceModelScopeUseMirror = (bool)v),
    }.AsReadOnly();

    /// <summary>键名 → 字段定义(大小写不敏感查找 —— AI 传 <c>Theme</c> 也能命中)。</summary>
    private static readonly Dictionary<string, McpSettingsField> ByKey = BuildLookup();

    /// <summary>
    /// 🔴 <b>静默忽略</b>的字段名 —— <c>settings_set</c> 命中即跳过,
    /// 且<b>不出现在任何返回体里</b>(连 <c>ignored_fields</c> 里都没有)。
    ///
    /// <para><b>⚠️ 为什么 <c>mcp_token</c> 在这里</b>(F-5):它是<b>凭据</b> ——
    /// <c>settings_get</c> 的返回体里连<b>键名</b>都不许出现(红线 1);
    /// <c>settings_set</c> 的返回体里若点名它,等于把凭据字段名散播出去
    /// ⇒ 彻底不提。</para>
    /// </summary>
    public static readonly IReadOnlyList<string> SilentlyIgnoredKeys = new[]
    {
        "mcp_token",
    }.AsReadOnly();

    /// <summary>
    /// 🔴 <b>只读、且永不可改</b>的字段名 —— <c>settings_set</c> 的返回体
    /// <c>ignored_fields</c> 里固定列出这两个,让 AI 知道「这些改了也没用」。
    ///
    /// <para><b>⚠️ 这里不含 <c>mcp_token</c></b>(F-5):它是凭据 ⇒
    /// 见 <see cref="SilentlyIgnoredKeys"/>(彻底不提,而不是「提了但不提值」)。</para>
    /// </summary>
    public static readonly IReadOnlyList<string> IgnoredKeys = new[]
    {
        "mcp_enabled",
        "mcp_port",
    }.AsReadOnly();

    /// <summary>可读字段名(对外 key 清单,顺序 = <see cref="All"/> 的顺序)。</summary>
    public static IReadOnlyList<string> ReadableKeys { get; } = BuildKeys(readableOnly: true);

    /// <summary>可写字段名(对外 key 清单)。</summary>
    public static IReadOnlyList<string> WritableKeys { get; } = BuildKeys(readableOnly: false);

    /// <summary>
    /// 按 key 查字段定义 —— 大小写不敏感。
    /// </summary>
    /// <param name="key">对外键名。</param>
    /// <param name="field">命中时的字段定义。</param>
    /// <returns>命中返回 <c>true</c>。</returns>
    public static bool TryGet(string key, out McpSettingsField field)
        => ByKey.TryGetValue((key ?? string.Empty).Trim(), out field!);

    /// <summary>
    /// 读出全部可读字段的快照(键 → 值)—— <c>settings_get</c> 的输出内容。
    /// </summary>
    /// <param name="settings">源设置。</param>
    /// <returns>键 → 值的字典(键序与 <see cref="All"/> 一致)。</returns>
    public static IReadOnlyDictionary<string, object?> SnapshotReadable(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var snapshot = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in All)
        {
            if (!field.Readable)
            {
                continue;
            }

            snapshot[field.Key] = field.Read(settings);
        }

        return snapshot;
    }

    /// <summary>
    /// 把 AI 传来的原始值转成目标字段类型。
    ///
    /// <para><b>为什么不能直接强转</b>:<c>SettingsPatchItem.Value</c> 的 C# 类型是
    /// <c>object</c>(协调者裁定)⇒ MCP SDK 反序列化时会把 JSON 值物化成
    /// <see cref="JsonElement"/>(System.Text.Json 对 <c>object</c> 的既定行为)
    /// ⇒ 运行时拿到的既不是 <c>bool</c> 也不是 <c>int</c>,而是 <c>JsonElement</c>。
    /// ⇒ 这里统一把 <see cref="JsonElement"/> 与原生 CLR 类型都吃一遍。</para>
    ///
    /// <para><b>类型不符 ⇒ 失败</b>(Ruling 106:类型不符必须 <c>INVALID_ARGUMENT</c>,
    /// 不能静默转换 —— 静默转换会让 AI 以为「改成 light 了」而实际写进去的是别的值)。</para>
    /// </summary>
    /// <param name="raw">原始值(可能是 <see cref="JsonElement"/> / 原生 CLR 值 / null)。</param>
    /// <param name="kind">目标类型。</param>
    /// <param name="value">转换后的值(成功时)。</param>
    /// <param name="error">失败原因(失败时,人类可读)。</param>
    /// <returns>转换成功返回 <c>true</c>。</returns>
    public static bool TryConvert(
        object? raw,
        McpSettingsValueKind kind,
        out object? value,
        out string error)
    {
        value = null;
        error = string.Empty;

        if (raw is null)
        {
            error = "value 不能为 null";
            return false;
        }

        // —— JsonElement(SDK 反序列化 object 后的实际形态)——
        if (raw is JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.True:
                case JsonValueKind.False:
                    if (kind != McpSettingsValueKind.Bool)
                    {
                        error = ExpectedTypeHint(kind);
                        return false;
                    }

                    value = element.GetBoolean();
                    return true;

                case JsonValueKind.Number:
                    if (kind != McpSettingsValueKind.Int)
                    {
                        error = ExpectedTypeHint(kind);
                        return false;
                    }

                    if (!element.TryGetInt32(out var number))
                    {
                        error = "value 必须是 32 位整数(当前值超出范围或不是整数)";
                        return false;
                    }

                    value = number;
                    return true;

                case JsonValueKind.String:
                    if (kind != McpSettingsValueKind.String)
                    {
                        error = ExpectedTypeHint(kind);
                        return false;
                    }

                    value = element.GetString() ?? string.Empty;
                    return true;

                case JsonValueKind.Null:
                    error = "value 不能为 null";
                    return false;

                default:
                    error = "value 必须是标量(bool / 整数 / 字符串),不能是对象或数组";
                    return false;
            }
        }

        // —— 原生 CLR 值(单测直接调 tool 方法时走这条)——
        switch (kind)
        {
            case McpSettingsValueKind.Bool:
                if (raw is bool boolValue)
                {
                    value = boolValue;
                    return true;
                }

                error = ExpectedTypeHint(kind);
                return false;

            case McpSettingsValueKind.Int:
                if (raw is int intValue)
                {
                    value = intValue;
                    return true;
                }

                if (raw is long longValue && longValue >= int.MinValue && longValue <= int.MaxValue)
                {
                    value = (int)longValue;
                    return true;
                }

                if (raw is short shortValue)
                {
                    value = (int)shortValue;
                    return true;
                }

                error = ExpectedTypeHint(kind);
                return false;

            default:
                if (raw is string stringValue)
                {
                    value = stringValue;
                    return true;
                }

                error = ExpectedTypeHint(kind);
                return false;
        }
    }

    /// <summary>类型不符时的提示语。</summary>
    private static string ExpectedTypeHint(McpSettingsValueKind kind) => kind switch
    {
        McpSettingsValueKind.Bool => "value 必须是布尔值 true / false",
        McpSettingsValueKind.Int => "value 必须是整数",
        _ => "value 必须是字符串",
    };

    /// <summary>建键名索引(大小写不敏感)。</summary>
    private static Dictionary<string, McpSettingsField> BuildLookup()
    {
        var lookup = new Dictionary<string, McpSettingsField>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in All)
        {
            lookup[field.Key] = field;
        }

        return lookup;
    }

    /// <summary>取可读 / 可写字段名清单。</summary>
    private static IReadOnlyList<string> BuildKeys(bool readableOnly)
    {
        var keys = new List<string>();
        foreach (var field in All)
        {
            var include = readableOnly ? field.Readable : field.Writable;
            if (include)
            {
                keys.Add(field.Key);
            }
        }

        return keys.AsReadOnly();
    }
}

/// <summary>
/// v1.0.0.x (2026-11-02) T10:设置字段的<b>值类型</b>。
/// </summary>
public enum McpSettingsValueKind
{
    /// <summary>布尔。</summary>
    Bool,

    /// <summary>32 位整数。</summary>
    Int,

    /// <summary>字符串。</summary>
    String,
}

/// <summary>
/// v1.0.0.x (2026-11-02) T10:一个设置字段的<b>白名单定义</b>。
/// </summary>
/// <param name="Key">对外键名(= <c>settings.inf</c> 的键)。</param>
/// <param name="Kind">值类型。</param>
/// <param name="Readable">是否出现在 <c>settings_get</c> 里。</param>
/// <param name="Writable">是否出现在 <c>settings_set</c> 的可改白名单里。</param>
/// <param name="Read">读值函数。</param>
/// <param name="Write">写值函数。</param>
/// <param name="Validate">额外的值域校验(失败抛 <see cref="ArgumentException"/>)。</param>
public sealed class McpSettingsField
{
    /// <summary>构造字段定义。</summary>
    /// <param name="key">对外键名。</param>
    /// <param name="kind">值类型。</param>
    /// <param name="readable">是否可读。</param>
    /// <param name="writable">是否可写。</param>
    /// <param name="read">读值函数。</param>
    /// <param name="write">写值函数。</param>
    /// <param name="validate">值域校验(可选)。</param>
    public McpSettingsField(
        string key,
        McpSettingsValueKind kind,
        bool readable,
        bool writable,
        Func<Settings, object?> read,
        Action<Settings, object> write,
        Action<object>? validate = null)
    {
        Key = key;
        Kind = kind;
        Readable = readable;
        Writable = writable;
        Read = read;
        Write = write;
        Validate = validate;
    }

    /// <summary>对外键名(= <c>settings.inf</c> 的键)。</summary>
    public string Key { get; }

    /// <summary>值类型。</summary>
    public McpSettingsValueKind Kind { get; }

    /// <summary>是否出现在 <c>settings_get</c> 里。</summary>
    public bool Readable { get; }

    /// <summary>是否出现在 <c>settings_set</c> 的可改白名单里。</summary>
    public bool Writable { get; }

    /// <summary>读值函数。</summary>
    public Func<Settings, object?> Read { get; }

    /// <summary>写值函数。</summary>
    public Action<Settings, object> Write { get; }

    /// <summary>额外的值域校验(失败抛 <see cref="ArgumentException"/>)。</summary>
    public Action<object>? Validate { get; }
}
