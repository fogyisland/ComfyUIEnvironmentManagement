using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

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
/// (<b>必须在 Save 之前</b>);③ 返回体的 <c>ignored_fields</c> 里点名
/// (fix round 1 / F-5:<b>凭据 <c>mcp_token</c> 连名字都不点</b> ——
/// 它走 <see cref="McpSettingsFields.SilentlyIgnoredKeys"/>,静默跳过、不进任何返回体)。</para>
///
/// <para><b>🔴 未知字段名 ⇒ <c>INVALID_ARGUMENT</c></b>:不静默忽略 ——
/// 静默忽略会让 AI 以为「改成功了」,而实际什么都没发生。</para>
///
/// <para><b>⚠️ 落盘语义</b>:本 tool 直接改 <b>app 内存里那一份 <see cref="Models.Settings"/></b>,
/// 再交给 <see cref="SettingsRepository.Save"/> 落盘 —— 与 T11 的 Settings UI
/// <b>同构</b>(UI 也是「改 app 内存那份 → Save」)⇒ 两条路径语义一致,
/// 不会出现「MCP 改的」与「UI 改的」互相覆盖。
/// <b>(fix round 1 / F-2 补齐了最后一处不同构:改 <c>theme_mode</c> 现在会
/// <b>在 UI 线程同步 <c>Apply</c> 主题</b> —— 与 UI 的 ComboBox 同款行为;
/// 此前只有 UI 会 Apply,MCP 改完要重启才看得到。)
/// </b></para>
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
        + "theme(字符串)、theme_mode(字符串,light/dark/system)、language(字符串)、"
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
        + "comfyui_startup_timeout_seconds ≥ 1,theme_mode 只能是 light / dark / system。"
        + "只读字段(mcp_enabled / mcp_port)改了也不会生效,会出现在返回体的 ignored_fields 里。"
        + "改 theme_mode 会立即切换界面主题(与 Settings 界面下拉框同款行为);其余字段重启后生效。"
        + "返回 JSON 字符串,含:success(是否成功)、applied_fields(实际改动的字段名数组)、"
        + "ignored_fields(被忽略的只读字段名数组)、settings(改完之后的设置快照,字段与 settings_get 一致)。"
        + "错误:字段名不存在、类型不符、值域不合法都返回 INVALID_ARGUMENT(不会静默忽略)。";

    private readonly Settings _settings;
    private readonly SettingsRepository _repository;
    private readonly IThemeService? _themeService;
    private readonly AppLogger? _logger;
    private readonly Dispatcher? _uiDispatcher;

    /// <summary>
    /// 主题 Apply 的最长等待时间(fix round 1 / F-2)——
    /// UI 线程被卡住(模态弹窗 / 死锁)时,MCP 调用不能一直挂着。
    /// </summary>
    private static readonly TimeSpan ThemeApplyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 构造 tool 实例。
    /// </summary>
    /// <param name="settings">
    /// <b>app 内存里那一份</b>设置实例(T12 必须注册 app 的同一个实例 ——
    /// <c>services.AddSingleton(settings)</c> ⇒ 与 Settings UI 改的是同一份状态)。
    /// </param>
    /// <param name="repository">设置仓库(T12 用<b>同一个实例</b>注入 —— 它持有 settings.inf 的路径)。</param>
    /// <param name="themeService">
    /// 主题服务(fix round 1 / F-2)。<b>可空且有默认值</b> ⇒
    /// ① 既有 <c>new SettingsTools(app, repo)</c> 调用点(单测)不必改;
    /// ② 容器没注册时 <c>ActivatorUtilities</c> 会退回到默认值 <c>null</c>
    /// ⇒ 「没注册」= 不即时切主题,而不是 tool 构造失败。
    /// <br/>⚠️ T12 必须注册<b>app 那同一份</b>(<c>services.AddSingleton&lt;IThemeService&gt;(app.ThemeService!)</c>)
    /// —— 两份实例 = 两个 <c>Current</c> 状态 ⇒ 主题切换状态分裂。
    /// </param>
    /// <param name="logger">
    /// 日志(fix round 1 / F-2,用于「主题 Apply 失败」留痕)。<b>可空且有默认值</b> ⇒
    /// 容器没注册时退回 <c>null</c>,此时降级为 <c>Trace.WriteLine</c>(不静默吞掉)。
    /// </param>
    /// <param name="uiDispatcher">
    /// UI 线程的 <see cref="Dispatcher"/>(fix round 1 / F-2)。<b>可空且有默认值</b>:
    /// 生产路径<b>不需要注册</b> —— 为 <c>null</c> 时回落到
    /// <c>Application.Current?.Dispatcher</c>(app 的 UI 线程)。
    /// <br/>显式注入只为了<b>可测</b>:单测里可以塞一个自己拉起来的 STA Dispatcher,
    /// 从而<b>确定性地</b>断言「Apply 确实跑在 UI 线程上」,
    /// 而不必依赖全局 <c>Application.Current</c>(别的 WPF 单测可能已经建过一个,
    /// 而它的 Dispatcher 属于一个<b>已退出的</b>线程 ⇒ 不能拿来断言)。
    /// </param>
    public SettingsTools(
        Settings settings,
        SettingsRepository repository,
        IThemeService? themeService = null,
        AppLogger? logger = null,
        Dispatcher? uiDispatcher = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _themeService = themeService;
        _logger = logger;
        _uiDispatcher = uiDispatcher;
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
                // ⚠️ F-5:分两类 —— 凭据字段(mcp_token)**连名字都不许出现在返回体里**
                // ⇒ 静默跳过;另外两个只读开关会出现在 ignored_fields 里。
                if (McpSettingsFields.SilentlyIgnoredKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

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
            // 🔴 v1.0.0.x (2026-11-03)最终评审 I-1:**窄落盘** —— 只写本次实际改动的键。
            //
            // ⚠️ 为什么**不能**用整对象 Save(settings):
            //   Settings 页的普通字段走「未保存」语义(改完要点「保存」),
            //   而 settings_set 走「立即落盘」语义。
            //   ⇒ 整对象 Save 会把用户在**别的**字段上还没保存的改动一起写进磁盘;
            //      随后用户点「放弃修改」(DiscardCommand → CopyInto(_settings, onDisk),
            //      从磁盘读回)⇒ 磁盘上已经是那些值 ⇒ **放弃修改对它们完全无效**,
            //      用户的意图静默落空。
            //   ⇒ 这正是 SettingsRepository.SaveMcpFields 的类注释明文禁止的做法
            //      (T11 为此专门做了窄落盘)—— 本方法(T10 写的)却用了整对象 Save,
            //      把刚解决的问题重新引入。两个 task 各自合规、拼起来错。
            //
            // ⚠️ 键名即 .inf 键名:白名单的 key 就是 Settings 属性的 [JsonPropertyName]
            //   ⇒ 零映射(已在 McpSettingsFields 的类注释里写明这个不变量)。
            var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var plan in planned)
            {
                // 🔴 v1.0.0.x (2026-11-03)I-1 修复的**第二次**修正:
                //   值的来源必须是 **Read(settings)**(写完之后内存对象上的实际值),
                //   **不能**是 plan.Value(转换后的原始值)。
                //
                // ⚠️ 为什么:plan.Value 是 TryConvert 的输出 —— 对字符串**不规范化**。
                //   规范化发生在 field.Write 里(theme_mode: McpThemeMode.Normalize)。
                //   ⇒ 若直接写 plan.Value,落盘的是 "  LiGhT  " 而不是 "light"
                //      ⇒ SettingsViewModel.ParseThemeMode 大小写敏感精确匹配
                //      ⇒ 用户说「切浅色」结果 app 落定到 Dark —— 正是 F-1 要消灭的 bug。
                //   ⇒ 整对象 Save 为什么对?因为它序列化的是**内存对象**,
                //      而内存对象已被 Write 规范化过 ⇒ 窄写必须等价于「读内存对象」。
                //
                // ⚠️ 用 Read 而不是「在 write 之后再算一遍」:
                //   Read 是字段白名单里与 Write 配对的读函数 ⇒ 任何 write 里的
                //   规范化 / 钳制 / 转换都自动被反映到落盘值上,
                //   窄写与整对象 Save 的语义因此**逐字节等价**(零行为差异)。
                //
                // ⚠️ 值必须与 InfSettingsSerializer.SerializeToDict 的写法一致 ——
                //   简单类型走 ToString(),bool 写 "True"/"False"(C# 惯例),
                //   int 走 InvariantCulture。读取侧 ApplyDictToSettings 用 bool.Parse /
                //   int.Parse(InvariantCulture)⇒ 两者必须对得上。
                var actual = plan.Field.Read(settings);
                updates[plan.Field.Key] = plan.Field.Kind switch
                {
                    McpSettingsValueKind.Bool => ((bool)actual!) ? "True" : "False",
                    McpSettingsValueKind.Int => ((int)actual!).ToString(CultureInfo.InvariantCulture),
                    _ => (string)actual ?? "",
                };
            }

            _repository.SaveFields(updates);

            // —— ⑥ 🔴 F-2:改完 theme_mode 立刻在 UI 线程 Apply 主题 ——
            // ⚠️ 放在 Save **之后**:先落盘再切界面 ⇒ 万一 Apply 失败,磁盘上的值仍是对的
            // (重启后按落盘值生效),不会「界面变了、磁盘没变」。
            ApplyThemeModeIfPatched(planned);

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

    /// <summary>
    /// 🔴 F-2:这批 patch 里改了 <c>theme_mode</c> ⇒ <b>在 UI 线程</b>调用
    /// <see cref="IThemeService.Apply"/> 立即切换界面主题。
    ///
    /// <para><b>为什么必须在 UI 线程</b>:<c>ThemeService.Apply</c> 会改
    /// <c>Application.Current.Resources.MergedDictionaries</c> ——
    /// WPF 的资源字典是 <see cref="System.Windows.Threading.DispatcherObject"/>,
    /// 跨线程访问会抛「此线程无法访问当前线程使用的 Dispatcher」异常。</para>
    ///
    /// <para><b>⚠️ Apply 失败不能让 <c>settings_set</c> 失败</b>:设置已经落盘了
    /// (磁盘上是对的),主题没切只是「本次没生效,重启后按落盘值生效」⇒
    /// 记一条日志,不抛。</para>
    /// </summary>
    /// <param name="planned">本批已应用的修改。</param>
    private void ApplyThemeModeIfPatched(IReadOnlyList<PlannedPatch> planned)
    {
        // 没有主题服务(T12 还没注册 / 单测)⇒ 落盘照样生效,只是不即时预览。
        if (_themeService is null)
        {
            return;
        }

        var isThemeModePatched = false;
        foreach (var plan in planned)
        {
            if (string.Equals(plan.Field.Key, "theme_mode", StringComparison.Ordinal))
            {
                isThemeModePatched = true;
                break;
            }
        }

        if (!isThemeModePatched)
        {
            return;
        }

        // ⚠️ 读**已经写进内存**的那份值(写入时已由 McpThemeMode.Normalize 规范化过)
        // ⇒ 传给 Apply 的 enum 与落盘的值必然一致。
        var mode = McpThemeMode.ToThemeMode(McpThemeMode.Normalize(_settings.ThemeMode));

        RunOnUiThread(() => _themeService.Apply(mode));
    }

    /// <summary>
    /// 把一段代码放到 UI 线程执行(<b>同步</b>)。
    ///
    /// <para><b>三种情况</b>:
    /// <list type="number">
    /// <item><description><b>根本没有 UI 线程</b>(没有 <c>Application.Current</c>)
    /// ⇒ <b>不存在「必须在 UI 线程」的约束</b> ⇒ 直接执行。</description></item>
    /// <item><description><b>已经在 UI 线程上</b>(<c>Dispatcher.CheckAccess()</c> 为 true)
    /// ⇒ 直接执行(避免 <c>Invoke</c> 自己等自己)。</description></item>
    /// <item><description><b>在别的线程上</b> ⇒ <c>Dispatcher.Invoke</c>(<b>同步</b>)
    /// 切到 UI 线程执行 —— <b>不能用 async void / await</b>:那样 MCP 会在
    /// 主题还没切完时就返回「成功」。</description></item>
    /// </list></para>
    ///
    /// <para><b>⚠️ 为什么 UI 线程可以显式注入</b>:单测环境里全局
    /// <c>Application.Current</c> <b>不一定是 null</b>(别的 WPF 单测可能已经建过一个,
    /// 而它的 Dispatcher 属于一个<b>已经退出</b>的线程 ⇒ 既不能用来断言,
    /// 也可能让 <c>Invoke</c> 永远等不到)。⇒ 单测注入自己拉起来的 STA Dispatcher,
    /// 生产路径不注入(回落到 <c>Application.Current?.Dispatcher</c>)。</para>
    /// </summary>
    /// <param name="action">要执行的代码。</param>
    private void RunOnUiThread(Action action)
    {
        var dispatcher = _uiDispatcher ?? Application.Current?.Dispatcher;

        if (dispatcher is null)
        {
            ExecuteSafely(action);
            return;
        }

        if (dispatcher.HasShutdownStarted)
        {
            // app 正在退出 ⇒ 切主题已经没意义了(而且切了也没人看)⇒ 留痕后放弃。
            LogThemeApplySkipped("UI 线程正在退出(Dispatcher 已 shutdown),跳过主题切换");
            return;
        }

        try
        {
            if (dispatcher.CheckAccess())
            {
                ExecuteSafely(action);
                return;
            }

            // ⚠️ 有界等待:UI 线程被卡住(弹窗 / 死锁)时不能让 MCP 调用一直挂着
            // ⇒ 最多等 ThemeApplyTimeout,超时则放弃本次切换(设置已落盘,重启后仍生效)。
            using var timeout = new CancellationTokenSource(ThemeApplyTimeout);
            dispatcher.Invoke(action, DispatcherPriority.Normal, timeout.Token);
        }
        catch (Exception ex)
        {
            LogThemeApplyFailure(ex);
        }
    }

    /// <summary>
    /// 执行动作并把异常兜住 —— 「主题没切成」不该让整次 tool 调用失败。
    /// </summary>
    /// <param name="action">要执行的代码。</param>
    private void ExecuteSafely(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            LogThemeApplyFailure(ex);
        }
    }

    /// <summary>
    /// 「主题 Apply 失败」的留痕 —— <b>不能静默吞掉</b>(项目规约:拒绝静默失败)。
    /// </summary>
    /// <param name="ex">捕获到的异常。</param>
    private void LogThemeApplyFailure(Exception ex)
    {
        var message =
            "settings_set 之后 Apply 主题失败(设置已落盘,不影响本次调用): " + ex.Message;

        WriteDiagnostic(message);
    }

    /// <summary>
    /// 「主题 Apply 被跳过」的留痕(例如 app 正在退出)。
    /// </summary>
    /// <param name="reason">跳过原因。</param>
    private void LogThemeApplySkipped(string reason)
    {
        WriteDiagnostic("settings_set 之后跳过主题切换(" + reason + ")");
    }

    /// <summary>
    /// 诊断信息出口:有 <see cref="AppLogger"/> 就写文件日志,
    /// 没有就退到 <c>Trace</c>(<b>不静默</b>)。
    /// </summary>
    /// <param name="message">诊断信息。</param>
    private void WriteDiagnostic(string message)
    {
        if (_logger is not null)
        {
            _logger.Warn("mcp", message);
            return;
        }

        // 没有 logger(单测 / T12 还没注册)⇒ 至少留一条 trace,不能静默。
        System.Diagnostics.Trace.WriteLine("[mcp] " + message);
    }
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
/// <param name="IgnoredFields">
/// 被忽略的只读字段名(fix round 1 / F-5:固定是 <c>mcp_enabled</c> / <c>mcp_port</c> 两个;
/// 凭据 <c>mcp_token</c> 走 <see cref="McpSettingsFields.SilentlyIgnoredKeys"/>,
/// <b>连名字都不出现在这里</b>)。
/// </param>
/// <param name="Settings">改完之后的设置快照(字段与 <c>settings_get</c> 一致)。</param>
public sealed record SettingsSetOutcome(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("applied_fields")] IReadOnlyList<string> AppliedFields,
    [property: JsonPropertyName("ignored_fields")] IReadOnlyList<string> IgnoredFields,
    [property: JsonPropertyName("settings")] IReadOnlyDictionary<string, object?> Settings);
