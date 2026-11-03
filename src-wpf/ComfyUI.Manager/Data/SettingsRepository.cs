using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services.Inf;

namespace ComfyUI.Manager.Data;

/// <summary>
/// v0.6.16: 读取/写入 settings.json。路径由 <see cref="LocalDataPaths"/> 提供
/// (默认 &lt;projectRoot&gt;/.manager/settings.json;旧版 %APPDATA%/ComfyUI-Manager/settings.json
/// 由 <see cref="LocalDataMigrationService"/> 一次性迁过来)。
/// 绑定 <see cref="Settings"/> model,WPF UI / load / save 共享同一 shape。
///
/// v1.0.0.1 (settings-to-inf):持久化从 JSON 迁到 INF ——
///   - 主路径:&lt;projectRoot&gt;/config/settings.inf(由 <see cref="InfParser"/>/<see cref="InfWriter"/> + <see cref="InfSettingsSerializer"/> 处理)
///   - 兼容路径:&lt;projectRoot&gt;/.manager/settings.json(老用户数据)
///   - Load 优先 .inf,fallback 老 .json(自动写 .inf + 删 .json 一次性迁移)
///   - Save 只写 .inf
/// </summary>
public class SettingsRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        // v0.6.22++:HttpProxyMode / ModelSourceProxyMode 枚举 → JSON 字符串(否则
        // 反序列化时未知 enum 字段会落到 0/Off,违反"默认 InheritSystem"语义)。
        // 老 JSON 数字格式(0/1/2)也能容错:JsonStringEnumConverter 默认接受数字。
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _settingsInfPath;
    private readonly string _legacyJsonPath;

    /// <summary>
    /// 生产 DI 入口 —— 接受 <see cref="LocalDataPaths"/> 提供 .inf + .json 路径。
    /// </summary>
    public SettingsRepository(LocalDataPaths paths)
    {
        _settingsInfPath = paths.SettingsInfFile;
        _legacyJsonPath = paths.SettingsFile;
    }

    /// <summary>
    /// 测试 seam —— 显式传入 .inf 路径。legacy .json 路径为 null 时 Load 永不 fallback。
    /// </summary>
    public SettingsRepository(string settingsInfPath)
        : this(settingsInfPath, legacyJsonPath: null)
    {
    }

    /// <summary>
    /// 测试 seam 重载 —— 显式传 .inf + 兼容 .json 路径,方便测迁移。
    /// </summary>
    public SettingsRepository(string settingsInfPath, string? legacyJsonPath)
    {
        if (string.IsNullOrEmpty(settingsInfPath))
            throw new ArgumentException("settingsInfPath 不能为空", nameof(settingsInfPath));
        _settingsInfPath = settingsInfPath;
        _legacyJsonPath = legacyJsonPath ?? string.Empty;
    }

    public string SettingsPath => _settingsInfPath;

    public virtual Settings Load()
    {
        // 1) 主 .inf 路径优先
        if (File.Exists(_settingsInfPath))
        {
            var s = LoadFromInf(_settingsInfPath);
            // v1.0.0.x (2026-11-01):只有"从没被新代码写过"(标记位 null)**且**当前是
            // dark 的老文件才迁移一次并写盘;其余情况一律不动磁盘 ——
            // (a) 标记位已存在 = 用户的显式选择,原样返回;
            // (b) 标记位 null 但主题是 light = 老文件本来就是 light,没什么可迁的,
            //     不必为了打标记平白重写整个 .inf(SerializeToDict 只回写 POCO 已知键,
            //     手改过的未知键会被丢掉 —— 不该为了无关紧要的标记去冒这个险)。
            //     这类文件等用户下次真的改设置时,Save() 会自动把标记写上。
            if (s.ThemeModeMigrated is null && s.ThemeMode == "dark")
            {
                MigrateDarkThemeToLightIfNeeded(s);
                TrySaveQuietly(s);
            }
            return s;
        }

        // 2) fallback 老 .json:读 → 迁移 → 写 .inf → 删 .json 一次性迁移
        //    顺序要点:先在内存迁移再写 .inf,保证 .inf 落盘的就是迁移后的值;
        //    且 Save 抛异常时不会走到 TryDeleteLegacy,老 .json 仍在 → 数据不丢。
        if (!string.IsNullOrEmpty(_legacyJsonPath) && File.Exists(_legacyJsonPath))
        {
            var s = LoadInternalJson(_legacyJsonPath);
            MigrateDarkThemeToLightIfNeeded(s);   // 老 .json fallback 同样迁移(标记位 null → 迁一次)
            Save(s);
            TryDeleteLegacy();
            return s;
        }

        // 3) 都没有 → 默认 settings(默认 "light",无需迁移)
        return new Settings();
    }

    /// <summary>
    /// v1.0.0.x (2026-09-20):用户决策"默认白色界面",Settings.ThemeMode 默认 "light"。
    /// 已存在 settings.inf 的老用户 .inf 里 ThemeMode = "dark"(老版本默认值),
    /// LoadFromInf 不 normalize(只 normalize 非法值),所以启动仍是 Dark。
    /// 这里一次性迁移:读到 dark 就改 light + 写盘。下次启动走 light。
    ///
    /// v1.0.0.x (2026-11-01) 修复(完整功能测试查出):原实现**无条件**把
    /// <c>ThemeMode == "dark"</c> 改成 "light",而且每次 <see cref="Load"/> 都跑 ——
    /// 结果**用户主动在 Settings 选 Dark 也存不住**:选 Dark → Save 写
    /// theme_mode=dark → 下次启动 Load 又被翻成 light。与本方法原注释
    /// 「用户主动切回 Dark 仍受支持」直接矛盾(Settings UI 的 ThemeModes 下拉里
    /// 一直有 "dark" 选项,App.xaml.cs:247 直接 Apply(ParseThemeMode(...)))。
    ///
    /// 修法:加 <see cref="Settings.ThemeModeMigrated"/> 标记位区分两种 dark ——
    ///   - <c>null</c> = 这份 settings 从没被新代码写过(老版本留下的)→ 允许迁移一次
    ///   - <c>true</c> = 新代码写过 → 用户的选择是显式的,不再覆盖
    /// <see cref="Save"/> 走的是新代码,写盘时自动把 null 置 true,所以
    /// 「用户主动选 Dark → Save → 重启」这条链能保住。
    ///
    /// 本方法**只改内存**,写盘由调用方决定(老 .json fallback 需要"先迁移再写 .inf,
    /// 写成功才删 .json"的顺序,不能在这里 Save)。
    /// </summary>
    private void MigrateDarkThemeToLightIfNeeded(Settings s)
    {
        if (s.ThemeModeMigrated is not null) return;   // 已迁移过 → 尊重用户显式选择
        s.ThemeModeMigrated = true;
        if (s.ThemeMode == "dark") s.ThemeMode = "light";   // 老默认 dark → light
    }

    /// <summary>
    /// 写盘失败不致命 —— 用户配置不该让启动崩掉。in-memory 已是迁移后的值,
    /// 下次启动会重试(标记位仍没写进磁盘时)。
    /// </summary>
    private void TrySaveQuietly(Settings s)
    {
        try
        {
            Save(s);
        }
        catch
        {
            // 写盘失败不致命 — in-memory 已是迁移后的值,下次启动会重试迁移
        }
    }

    /// <summary>
    /// v1.0.0 (T12):Load 重载,把磁盘上的 raw JSON 文本也一并返出来,
    /// 让调用方能把 JSON 喂给 SettingsDefaults.Apply(s, projectRoot, rawJson)
    /// 触发老字段迁移(template_comfyui_dir 等)。
    ///
    /// v1.0.0.1:从 .inf 路径读时 rawJson = null(无老字段要迁移);
    /// 从 .json legacy fallback 时 rawJson = .json 文本。
    /// </summary>
    public virtual (Settings Settings, string? RawJson) LoadWithRawJson()
    {
        if (File.Exists(_settingsInfPath))
        {
            var s = LoadFromInf(_settingsInfPath);
            // v1.0.0.x (2026-11-01):同 Load() —— 只有"标记位 null 且主题是 dark"的
            // 老文件才迁移一次并写盘。
            if (s.ThemeModeMigrated is null && s.ThemeMode == "dark")
            {
                MigrateDarkThemeToLightIfNeeded(s);
                TrySaveQuietly(s);
            }
            return (s, null);
        }

        if (!string.IsNullOrEmpty(_legacyJsonPath) && File.Exists(_legacyJsonPath))
        {
            var json = File.ReadAllText(_legacyJsonPath);
            var s = LoadInternalJson(_legacyJsonPath);
            MigrateDarkThemeToLightIfNeeded(s);   // 老 .json fallback 同样迁移
            Save(s);
            TryDeleteLegacy();
            return (s, string.IsNullOrWhiteSpace(json) ? null : json);
        }

        return (new Settings(), null);
    }

    private void TryDeleteLegacy()
    {
        try
        {
            if (!string.IsNullOrEmpty(_legacyJsonPath) && File.Exists(_legacyJsonPath))
            {
                File.Delete(_legacyJsonPath);
            }
        }
        catch
        {
            // 删不掉老 JSON 不影响功能 — 下次启动再 fallback 时 INF 已经存在会走主路径。
        }
    }

    private static Settings LoadFromInf(string path)
    {
        var dict = InfParser.ParseFile(path);
        var s = new Settings();
        InfSettingsSerializer.ApplyDictToSettings(s, dict);

        // v0.6.9 T2:G5:非法 theme_mode(老 settings.json 残留 "system" 之外的不可识别值)
        // normalize 到默认值,避免下游 ParseThemeMode 失败。
        // v1.0.0.x (2026-09-20):Settings.ThemeMode 默认值改为 "light",normalize 目标对齐。
        if (s.ThemeMode != "light" && s.ThemeMode != "dark" && s.ThemeMode != "system")
        {
            s.ThemeMode = "light";
        }
        return s;
    }

    private static Settings LoadInternalJson(string jsonPath)
    {
        var json = File.ReadAllText(jsonPath);
        if (string.IsNullOrWhiteSpace(json)) return new Settings();

        // v0.6.15.4: 检测旧 schema 字段 (git_proxy_*) → 迁移到新 schema (http_proxy_*)
        var (migratedJson, migrated) = TryMigrateOldGitProxyKeys(json);
        if (migrated)
        {
            json = migratedJson;
        }

        // v0.6.22++:迁移 2-bool(http_proxy_enabled + http_proxy_use_system)→ HttpProxyMode enum。
        var (migratedJsonV22, migratedV22) = TryMigrateOldProxyBoolFields(json);
        if (migratedV22)
        {
            json = migratedJsonV22;
        }

        var s = JsonSerializer.Deserialize<Settings>(json, JsonOptions)
            ?? new Settings();

        if (s.ThemeMode != "light" && s.ThemeMode != "dark" && s.ThemeMode != "system")
        {
            s.ThemeMode = "light";
        }

        return s;
    }

    /// <summary>
    /// v0.6.15.4: 检测 JSON 中是否有 <c>git_proxy_enabled</c> 字段,有则迁移到
    /// <c>http_proxy_*</c>。返回 (新 JSON, 是否迁移)。
    /// </summary>
    private static (string Json, bool Migrated) TryMigrateOldGitProxyKeys(string json)
    {
        if (string.IsNullOrEmpty(json)) return (json, false);
        if (!json.Contains("git_proxy_", StringComparison.Ordinal)) return (json, false);

        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
            if (node["git_proxy_enabled"] is null) return (json, false);

            var enabled = node["git_proxy_enabled"]?.GetValue<bool>() ?? false;
            var url = node["git_proxy_url"]?.GetValue<string>() ?? "";
            var port = node["git_proxy_port"]?.GetValue<int>() ?? 0;

            node.Remove("git_proxy_enabled");
            node.Remove("git_proxy_url");
            node.Remove("git_proxy_port");

            node["http_proxy_enabled"] = enabled;
            node["http_proxy_url"] = url;
            node["http_proxy_port"] = port;
            return (node.ToJsonString(JsonOptions), true);
        }
        catch
        {
            return (json, false);
        }
    }

    /// <summary>
    /// v0.6.22++: 旧 settings.json 含 bool 字段(http_proxy_enabled / http_proxy_use_system +
    /// model_source_{civitai,huggingface}_use_proxy)迁移到新 enum 字段。
    /// </summary>
    private static (string Json, bool Migrated) TryMigrateOldProxyBoolFields(string json)
    {
        if (string.IsNullOrEmpty(json)) return (json, false);
        var hasOldGlobal = json.Contains("\"http_proxy_enabled\"", StringComparison.Ordinal)
                        || json.Contains("\"http_proxy_use_system\"", StringComparison.Ordinal);
        var hasOldCivit = json.Contains("\"model_source_civitai_use_proxy\"", StringComparison.Ordinal);
        var hasOldHf = json.Contains("\"model_source_huggingface_use_proxy\"", StringComparison.Ordinal);
        if (!hasOldGlobal && !hasOldCivit && !hasOldHf) return (json, false);

        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();

            if (hasOldGlobal)
            {
                var enabled = node["http_proxy_enabled"]?.GetValue<bool>() ?? false;
                var useSystem = node["http_proxy_use_system"]?.GetValue<bool>() ?? false;
                node.Remove("http_proxy_enabled");
                node.Remove("http_proxy_use_system");
                HttpProxyMode mode;
                if (!enabled) mode = HttpProxyMode.Off;
                else if (useSystem) mode = HttpProxyMode.InheritSystem;
                else mode = HttpProxyMode.Custom;
                node["http_proxy_mode"] = mode.ToString();
            }

            if (hasOldCivit)
            {
                var useProxy = node["model_source_civitai_use_proxy"]?.GetValue<bool>() ?? true;
                node.Remove("model_source_civitai_use_proxy");
                node["model_source_civitai_proxy_mode"] = (useProxy
                    ? ModelSourceProxyMode.InheritGlobal
                    : ModelSourceProxyMode.Off).ToString();
            }
            if (hasOldHf)
            {
                var useProxy = node["model_source_huggingface_use_proxy"]?.GetValue<bool>() ?? true;
                node.Remove("model_source_huggingface_use_proxy");
                node["model_source_huggingface_proxy_mode"] = (useProxy
                    ? ModelSourceProxyMode.InheritGlobal
                    : ModelSourceProxyMode.Off).ToString();
            }

            return (node.ToJsonString(JsonOptions), true);
        }
        catch
        {
            return (json, false);
        }
    }

    public virtual void Save(Settings s)
    {
        // v1.0.0.x (2026-11-01):走新代码写盘 = 用户的显式选择 → 打 dark→light 迁移标记。
        // 没有这一步,用户主动选 Dark 会被下次启动的迁移覆盖回 Light(功能测试发现的洞)。
        if (s.ThemeModeMigrated is null) s.ThemeModeMigrated = true;

        var dict = InfSettingsSerializer.SerializeToDict(s);
        InfWriter.Write(_settingsInfPath, dict, SettingsInfHeaderLines);
    }

    /// <summary>
    /// settings.inf 的文件头注释 —— <see cref="Save"/> 与
    /// <see cref="SaveMcpFields"/> 共用,保证两种写盘方式产出同一个文件形状。
    /// </summary>
    private static readonly string[] SettingsInfHeaderLines =
    {
        "settings.inf — main user config",
        "Located at <projectRoot>/config/settings.inf",
        "Simple fields: direct key=value. Complex fields (List/Dict): JSON-encoded value.",
    };

    /// <summary>
    /// <c>theme_mode_migrated</c> —— 「这份 settings 已经被新代码写过」的标记位。
    /// 见 <see cref="SaveFields"/> 里那段注释:任何写盘路径都必须写它。
    /// </summary>
    private const string ThemeModeMigratedKey = "theme_mode_migrated";

    /// <summary>
    /// v1.0.0.x (2026-11-03) T11 fix round 1(I-1):**窄落盘** —— 只写 MCP 三个字段
    /// (<c>mcp_enabled</c> / <c>mcp_port</c> / <c>mcp_token</c>),磁盘上其它字段**一字不动**。
    ///
    /// <para>🔴 <b>为什么不能用整对象 <see cref="Save"/></b>:Settings 页的普通字段走
    /// 「未保存」语义(改完要点「保存」),而 MCP 开关走「立即落盘」语义 —— 若 MCP 落盘
    /// 顺手 <see cref="Save"/> 整个 <see cref="Settings"/>>,用户在别的字段上还没保存的改动
    /// (比如最大并发下载数)会被 MCP 勾选**顺带写进磁盘**;随后点「放弃修改」也撤不回来
    /// (磁盘已经是新值)⇒ 用户的意图静默落空。</para>
    ///
    /// <para>⚠️ <b>本方法只服务 MCP 三字段</b>。别的「立即落盘」写入路径
    /// (例如 MCP 的 <c>settings_set</c>)请用 <see cref="SaveFields"/>,它把同一套
    /// 窄写机制泛化到任意键集合 —— <b>别再回头用整对象 <see cref="Save"/></b>,
    /// 那正是本段注释在禁止的做法(最终评审 I-1)。</para>
    ///
    /// <para>🔴 <b>实现方式</b>:原地改写 .inf 文本里对应的三行 —— 其它行(注释、未知键、
    /// 用户手写的值)**逐行保留**,不做「读成对象 → 整对象序列化写回」的往返
    /// (那会丢掉手写注释与未知键)。</para>
    ///
    /// <para>🔴 <b>重复键(M-2)</b>:该键若在文件里出现多次,**所有**命中行都改成同一个值
    /// ⇒ 与 <see cref="Services.Inf.InfParser"/> 的 last-wins 语义对齐
    /// (只改第一行会让解析结果取到最后一行没被改到的旧值 ⇒ 窄写「报告成功」但值没生效)。</para>
    ///
    /// <para>⚠️ <b>必须 virtual</b>:单测用子类 fake 覆写它 —— 否则 fake 拦不住写盘,
    /// 既有用例对 SaveCount / LastSavedMcpEnabled / SaveException 的断言会全部失效。</para>
    /// </summary>
    /// <param name="enabled">MCP 开关值(写 <c>mcp_enabled</c>)。</param>
    /// <param name="port">MCP 监听端口(写 <c>mcp_port</c>)。</param>
    /// <param name="token">MCP 访问令牌(写 <c>mcp_token</c>)。</param>
    public virtual void SaveMcpFields(bool enabled, int port, string token)
    {
        SaveFields(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["mcp_enabled"] = enabled.ToString(),
            ["mcp_port"] = port.ToString(CultureInfo.InvariantCulture),
            ["mcp_token"] = token ?? "",
        });
    }

    /// <summary>
    /// v1.0.0.x (2026-11-03)最终评审 I-1:<b>泛化的窄落盘</b> —— 只写
    /// <paramref name="updates"/> 里列出的那些键,磁盘上**其它字段一字不动**。
    ///
    /// <para>🔴 <b>为什么必须窄写</b>:Settings 页的普通字段走「未保存」语义
    /// (改完要点「保存」),而 MCP 的 <c>settings_set</c> 走「立即落盘」语义。
    /// ⇒ 若用整对象 <see cref="Save"/>,用户在别的字段上还没保存的改动会被 MCP
    /// **顺带写进磁盘**;随后点「放弃修改」也撤不回来(磁盘已经是新值)
    /// ⇒ 用户的意图静默落空。详见 <see cref="SaveMcpFields"/> 的类注释。</para>
    ///
    /// <para>🔴 <b>实现方式</b>:原地改写 .inf 文本里对应的行 —— 其它行(注释、未知键、
    /// 用户手写的值)**逐行保留**,不做「读成对象 → 整对象序列化写回」的往返
    /// (那会丢掉手写注释与未知键)。</para>
    ///
    /// <para>🔴 <b>键名即 .inf 键名</b>:调用方传的键必须是 settings.inf 里的键
    /// (即 <c>Settings</c> 属性的 <c>[JsonPropertyName]</c>)——
    /// MCP 的白名单键就是这么定义的,所以零映射。</para>
    ///
    /// <para>⚠️ <b>必须 virtual</b>:单测用子类 fake 覆写它 —— 否则 fake 拦不住写盘,
    /// 既有用例对 SaveCount / LastSavedMcpEnabled / SaveException 的断言会全部失效。</para>
    /// </summary>
    /// <param name="updates">要写入的键值对(键 = settings.inf 里的键名)。</param>
    public virtual void SaveFields(IReadOnlyDictionary<string, string> updates)
    {
        if (updates is null || updates.Count == 0) return;

        var dir = Path.GetDirectoryName(_settingsInfPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var pending = new Dictionary<string, string>(updates, StringComparer.OrdinalIgnoreCase);

        // 🔴 v1.0.0.x (2026-11-03)最终评审 I-1 的连带修正:**必须同时写迁移标记位**。
        //
        // 背景:<c>theme_mode_migrated</c> 用来区分两种 dark ——
        //   null = 这份 settings 从没被新代码写过(老版本留下的)⇒ 允许迁移一次(dark → light);
        //   true = 新代码写过 ⇒ 用户的显式选择,不再覆盖。
        // 整对象 <see cref="Save"/> 会顺手把这个标记置 true;窄写**不会**。
        // ⇒ 若 MCP 用窄写把 theme_mode 写成 "dark",而文件里没有这个标记位
        //    (老文件)⇒ 下次启动 Load 看到 "标记位 null 且 是 dark" ⇒ 把用户的显式选择
        //    翻成 light ⇒ **用户明确要求的深色主题被静默改掉**。
        // ⇒ 任何写盘路径都必须把标记写上 —— 「这份文件被新代码写过」是写盘的事实,与写哪些键无关。
        //
        // ⚠️ **调用方不能自己指定这个键** —— 它的值由本方法无条件置为 "True",
        //   语义是「这次写盘就是新代码干的」:
        //   - 调用方传了它 ⇒ 忽略调用方的值,仍写 "True"(窄写=新代码写过 ⇒ 置 true 无误);
        //   - 调用方没传 ⇒ 追加 "True"。
        //   ⇒ 文件里原本是 "false"(只有用户手写 .inf 才可能产生;代码从不写 false)
        //      会被改成 "true" —— 这是**正确的**:窄写这件事本身就证明新代码写过这份文件。
        //
        // ⚠️ 为什么不设成「文件里没有才追加」:那样一份被用户手写成
        //   "theme_mode_migrated = false" 的 .inf,会在窄写后仍是 false ⇒
        //   下次启动 Load 看到「标记位非 null」⇒ 不迁移 —— 语义上没错,但
        //   「false」这个状态在代码里从未被主动写入,保留它只会让语义含混
        //   (两种写法都表示「尊重用户选择」,却让读侧多一个分支)。
        pending[ThemeModeMigratedKey] = "True";

        if (!File.Exists(_settingsInfPath))
        {
            // 磁盘上还没有这个文件 ⇒ 没有「别的字段」需要保护 ⇒ 直接建一个只含这些键的文件。
            InfWriter.Write(_settingsInfPath, pending, SettingsInfHeaderLines);
            return;
        }

        var lines = File.ReadAllLines(_settingsInfPath);
        // 🔴 M-2:命中过的键(用来区分「要追加」和「已改写」)。
        var rewritten = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#")) continue;
            // 🔴 Minor-1:键切分规则必须与读侧 InfParser **逐字一致** ——
            //    InfParser(Services/Inf/InfParser.cs:67-75)取**第一个**为 '=' 或 ':' 的字符
            //    (谁先出现用谁);写侧若「优先找 '='、没有才找 ':'」,当一行里 ':' 出现在 '=' 之前时
            //    (如手写的 "mcp_port:20003=1")两侧会切出不同的 key ⇒ 窄写报告成功但解析值没变。
            //    IndexOfAny 返回**第一个**命中的字符 ⇒ 与 InfParser 对齐。
            var sep = trimmed.IndexOfAny(new[] { '=', ':' });
            if (sep <= 0) continue;
            var key = trimmed.Substring(0, sep).Trim();
            if (!pending.TryGetValue(key, out var value)) continue;
            // 🔴 M-2:该键的**所有**命中行都改成同一个值。
            //    为什么不是「只改第一行」:InfParser 是 last-wins(重复 key → 后出现覆盖前值,
            //    见 Services/Inf/InfParser.cs 的 mutableResult[normalizedKey] = rawVal),
            //    若只改第一行,解析时取到的是**最后一行**的旧值 ⇒ 窄写「报告成功」但下次启动
            //    仍用旧值(端口 / 开关 / token 全部对不上)。改全部 ⇒ 无论哪一行赢,结果都一样。
            lines[i] = $"{key} = {value}";
            rewritten.Add(key);
        }

        var sb = new StringBuilder();
        foreach (var line in lines) sb.AppendLine(line);
        // 磁盘上原本没有的键 → 追加到末尾(顺序稳定,便于 git diff)。
        foreach (var kvp in pending
                     .Where(kvp => !rewritten.Contains(kvp.Key))
                     .OrderBy(k => k.Key, StringComparer.Ordinal))
            sb.AppendLine($"{kvp.Key} = {kvp.Value}");

        File.WriteAllText(_settingsInfPath, sb.ToString());
    }
}