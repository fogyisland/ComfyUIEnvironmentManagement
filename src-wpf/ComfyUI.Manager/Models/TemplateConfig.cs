using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Models;

/// <summary>
/// v1.0.0 multi-template: source-kind discriminator for a template.
/// <see cref="Local"/> = pre-existing local checkout (T1-T12 default).
/// <see cref="GitHub"/> = clone from a public GitHub repo (T13+, wired in T14/T15).
/// Default <c>Local = 0</c> so old settings.json without <c>source_kind</c> deserializes safely.
/// </summary>
public enum TemplateSourceKind
{
    Local = 0,
    GitHub = 1,
}

/// <summary>
/// v1.0.0 multi-template: per-template configuration. String-keyed by Kind (no enum).
/// Snapshot per env (Environment.TemplateConfigSnapshot) freezes at env creation time;
/// updates to Settings.Templates do NOT affect existing envs.
/// </summary>
public class TemplateConfig
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    [JsonPropertyName("local_source_dir")]
    public string LocalSourceDir { get; set; } = "";

    [JsonPropertyName("source_kind")]
    public TemplateSourceKind SourceKind { get; set; } = TemplateSourceKind.Local;

    [JsonPropertyName("github_repo_url")]
    public string GitHubRepoUrl { get; set; } = "";

    [JsonPropertyName("entry_script")]
    public string EntryScript { get; set; } = "";

    [JsonPropertyName("entry_args")]
    public string EntryArgs { get; set; } = "";

    /// <summary>
    /// v1.0.0.x (2026-12-10): Python **模块模式**入口 ——
    /// 非空时启动命令变成 <c>python -m &lt;EntryModule&gt;</c>(而不是
    /// <c>python &lt;EntryScript&gt;</c>)。
    ///
    /// 为什么需要:不少 Python 项目的入口是包内的 <c>__main__.py</c>,用相对 import
    /// (如 <c>from .config import X</c>),直接跑文件会 ImportError,必须以包方式运行
    /// <c>python -m pkg</c> —— 此时 sys.path[0] 是**当前工作目录**,所以包所在目录
    /// 必须是工作目录(见 <see cref="EntryWorkingDir"/>)。
    ///
    /// 例:MusicVoiceSplit 引擎 = <c>python -m musicsplit_server</c>,工作目录 <c>server/</c>。
    /// 空 = 传统脚本模式(走 <see cref="EntryScript"/>)。
    /// </summary>
    [JsonPropertyName("entry_module")]
    public string EntryModule { get; set; } = "";

    /// <summary>
    /// v1.0.0.x (2026-12-10): 模块模式下的**工作目录**(相对 env 根)。
    /// 例:<c>server</c> → 工作目录 <c>&lt;env&gt;/server</c>,包 <c>musicsplit_server</c>
    /// 在其下,<c>python -m musicsplit_server</c> 才 import 得到。
    /// 空 = 用 env 根。脚本模式下此字段忽略。
    /// </summary>
    [JsonPropertyName("entry_workdir")]
    public string EntryWorkingDir { get; set; } = "";

    /// <summary>
    /// v1.0.0.x (2026-12-10): 入口运行时 ——
    /// <c>python</c>(默认,用 env 的 venv python 跑 EntryScript)或
    /// <c>node</c>(用 PATH 上的 node 跑 EntryScript,Node 生态的工具)。
    ///
    /// 例:MusicVoiceSplit 的 Web 网关是 Node.js 应用(<c>nodejs/server/index.mjs</c>),
    /// 用 node 跑;它内部再拉起 Python 分离引擎(见 EntryEnvVars)。
    /// </summary>
    [JsonPropertyName("entry_runtime")]
    public string EntryRuntime { get; set; } = "python";

    /// <summary>
    /// v1.0.0.x (2026-12-10): 启动时注入的环境变量(键 → 值)。
    ///
    /// 值支持占位符:
    /// <c>{port}</c> = env 端口;<c>{env}</c> = env 根绝对路径;<c>{python}</c> = venv python 绝对路径。
    ///
    /// 例:让 Node 网关用本模板 venv 的 python 拉起分离引擎 ——
    /// <c>MUSICSPLIT_PYTHON = "{python}"</c>。
    /// 空 = 不注入额外变量。
    /// </summary>
    [JsonPropertyName("entry_env_vars")]
    public Dictionary<string, string> EntryEnvVars { get; set; } = new();

    [JsonPropertyName("models_subdir")]
    public string ModelsSubdir { get; set; } = "models";

    [JsonPropertyName("extra_junction_targets")]
    public List<string> ExtraJunctionTargets { get; set; } = new();

    [JsonPropertyName("user_extra_args")]
    public string UserExtraArgs { get; set; } = "";

    /// <summary>
    /// v1.0.0.x: 用户/编辑器自由填的元数据(描述/作者/版本/分类/备注等)。
    /// 跟 <c>CatalogEntry.RawMetadata</c>(从 GitHub API 自动抓)概念不同 — 这是用户在
    /// <see cref="ComfyUI.Manager.Views.TemplateManagement.EditTemplateDialog"/>
    /// 编辑的「手动维护」元数据;序列化到 settings.json,EnvCreator / launcher 不读,
    /// 仅供 UI 显示 / 第三方工具读取。空字典 = 没填。
    /// </summary>
    [JsonPropertyName("meta")]
    public Dictionary<string, string> Meta { get; set; } = new();

    /// <summary>
    /// v1.0.0.x (2026-09-01): env 启动依赖 requirements 文件路径(相对 env.RootPath)。
    /// 空 = 不显示「依赖」按钮 + <see cref="ComfyUI.Manager.Services.RequirementsInstaller.ResolveRequirementsCandidates"/>
    /// 不尝试这个 candidate。
    ///
    /// 配置示例:
    /// <list type="bullet">
    ///   <item>HunyuanVideo / CogVideoX = "requirements.txt"</item>
    ///   <item>LTXVideo = ""(uv sync 装 pyproject.toml 全套依赖)</item>
    ///   <item>ComfyUI / Forge = ""(走自己 Actions Grid 的 RequirementsInstaller 路径)</item>
    /// </list>
    ///
    /// 跟 <see cref="UserExtraArgs"/> 同 pattern:<see cref="JsonPropertyNameAttribute"/>
    /// "requirements_file",default "",老 settings.json 缺字段 → default → 无 button → 零迁移成本。
    /// </summary>
    [JsonPropertyName("requirements_file")]
    public string RequirementsFile { get; set; } = "";

    /// <summary>
    /// v1.0.0.x (2026-12-11): env-create 末尾要跑的准备命令(按顺序,任一失败 → env-create
    /// 整体失败并回滚)。给「源码 clone 下来还不能直接跑」的模板用 —— 典型是 Node/Vite
    /// 前端工程:入口 <c>server/index.mjs</c> 托管静态产物 <c>dist/</c>,而 <c>dist/</c>
    /// 是 <c>package.json</c> 的 build 输出、不在 git 里(gitignore),
    /// 缺它服务直接 <c>process.exit(1)</c>。这种情况单靠「装依赖」按钮的
    /// <see cref="RequirementsFile"/>(pip)无解,必须跑 <c>npm ci</c> + <c>npm run build</c>。
    ///
    /// 执行位置 = <see cref="EntryWorkingDir"/> 解析出的目录(空 = env 根),
    /// 用系统 shell 跑(Windows <c>cmd /c</c>,Unix <c>/bin/sh -c</c>),这样用户能写
    /// 带 &amp;&amp; / 管道的组合命令。
    ///
    /// 值支持占位符(同 <see cref="EntryEnvVars"/>):
    /// <c>{port}</c> = env 端口;<c>{env}</c> = env 根绝对路径;<c>{python}</c> = venv python 绝对路径。
    ///
    /// 空 = 不跑任何准备命令(绝大多数模板是 clone 即可跑,零迁移成本)。
    /// </summary>
    [JsonPropertyName("setup_commands")]
    public List<string> SetupCommands { get; set; } = new();

    /// <summary>
    /// v1.0.0.x (2026-08-31):「已验证 可运行」项目方标记 — 区分项目方已 end-to-end 验证
    /// 的 built-in 模板(ComfyUI / Forge 等)vs 用户自定义/社区模板。纯 UI 标记,
    /// EnvCreatorService / ProcessLauncher 不读,仅 TemplateManagementView 显示绿色 ✓ badge。
    ///
    /// **项目方 only**(用户决策 2026-08-31 AskUserQuestion):EditTemplateDialog 不暴露
    /// Checkbox,只能由 <see cref="Services.TemplateConfigDefaults"/> 工厂在 ship 时设置。
    /// 用户手动编辑 settings.inf 设 true 仍生效(pure JSON 不防),但 UI 无入口 ——
    /// 防止假阳性(用户勾了不工作的模板骗自己)。
    ///
    /// 老 settings.json 缺字段 → JsonSerializer 默认 false → 没 badge,**零迁移成本**。
    ///
    /// Snapshot freeze:<see cref="Environment.TemplateConfigSnapshot"/> 用 JSON round-trip
    /// clone,env 创建后改 settings 不影响已有 env(env 启动时的 Verified 状态冻结)。
    /// </summary>
    [JsonPropertyName("verified")]
    public bool Verified { get; set; } = false;

    /// <summary>
    /// Human-readable badge for the template kind. v1.0.0+: used by TemplateManagementView
    /// card to display "[GitHub]". Not serialized — derived from SourceKind.
    /// v1.0.0.x #630: "[本地]" → "[内置]" ——
    /// 2 个图像模板(ComfyUI / Forge)是 shipped 本地 checkout,
    /// "内置源码"比"本地"更精确,避免跟"用户自定义 local" 概念冲突。
    /// v1.0.0.x (2026-08-29): A1111 + SwarmUI 模板已下线,从 4 → 2。
    /// v1.0.0.x 用户改回 "[GitHub]" 统一 ——
    /// "模板管理的内容就不需要写内置,就写成 github",所有 7 个 built-in 模板在
    /// 模板管理卡片统一显示 "[GitHub]",用户不再看到 "[内置]"(此前 #630 改成
    /// "[内置]" 也被推翻)。新策略:7 个 built-in 都视为 GitHub source(其中 2 个
    /// 图像模板走 shipped 本地 checkout 但语义上是 GitHub repo 的 source,
    /// 4 个 AI 语音模板是真正 GitHub clone)。
    /// </summary>
    [JsonIgnore]
    public string SourceKindBadge => "[GitHub]";

    /// <summary>
    /// Whether this template's source can be updated via
    /// <see cref="ComfyUI.Manager.Services.TemplateSourceUpdater.UpdateAsync"/>.
    /// GitHub templates always can (URL is in config). Local templates only if built-in
    /// (ComfyUI / Forge — they have a default repo URL). Custom Local
    /// templates have no remote.
    /// v1.0.0.x (2026-08-29): A1111 + SwarmUI 从 built-in 白名单移除(模板已下线),剩 2 个图像模板。
    /// v1.0.0+: used by TemplateManagementView "更新源码" button Visibility binding.
    /// </summary>
    [JsonIgnore]
    public bool CanUpdateSource => SourceKind == TemplateSourceKind.GitHub
        || Kind == "ComfyUI"
        || Kind == "Forge";

    /// <summary>
    /// Whether the user can delete this template from the management UI. Built-in
    /// templates are protected (G13) — they always exist as canonical templates.
    /// v1.0.0.x (2026-09-02) T31: 6 built-in kinds (2 图像 + 1 语音 + 3 视频/图像生成/工具):
    /// ComfyUI + Forge + OpenVoice +
    /// HunyuanVideo + CogVideoX + HivisionIDPhotos;
    /// A1111 + SwarmUI 已下线,T29 -Fooocus,T30 -CoquiTTS -Bark,
    /// T31 -Whisper -LTXVideo)。
    /// Hides the grayed-out Delete button on built-in cards.
    /// </summary>
    [JsonIgnore]
    public bool CanDelete => Kind switch
    {
        "ComfyUI" or "Forge"
            or "OpenVoice"
            // v1.0.0.x (2026-12-11): CogVideoX 下线(用户要求)。
            or "HivisionIDPhotos"
            // v1.0.0.x (2026-11-28): 6 个 AI 音乐模板受同款 G13 删除保护。
            // v1.0.0.x (2026-12-11): YuE 下线;ACE-Step v1 下线(保留 1.5)→ 剩 4 个。
            // v1.0.0.x (2026-12-18): ACE-Step-1.5 下线 → 剩 3 个。
            or "SongGeneration"
            or "DiffRhythm" or "DiffRhythm-2"
            // v1.0.0.x (2026-12-10): MusicVoiceSplit 同款删除保护。
            or "MusicVoiceSplit"
            // v1.0.0.x (2026-12-11): GifAnimate 同款删除保护。
            or "GifAnimate"
            // v1.0.0.x (2026-12-18): ACENode js 同款删除保护。
            or "ACENode js" => false,
        _ => true,
    };

    /// <summary>
    /// v1.0.0.x (2026-09-02) T32:此 built-in 模板项目方暂未 dev build 验证。
    /// 只对 6 个 BuiltInKinds (ComfyUI / Forge / OpenVoice / HunyuanVideo /
    /// CogVideoX / HivisionIDPhotos) 且 Verified=false (即除 ComfyUI + Forge 外
    /// 的 4 个)返回 true。用户自定义 kind 即使 Verified=false 也不返回 true ——
    /// "未开发"特指项目方未 ship 验证,用户自定义不属于此范畴。
    ///
    /// 用途:
    /// - TemplateManagementView 模板卡片显示绿色 "⚠ 未开发" badge
    /// - CreateEnvDialog Kind 下拉过滤掉 4 个 NotDeveloped built-in
    ///   (用户仍能 EditTemplateDialog + Custom Kind 输入手动启用)
    /// 镜像 <see cref="ComfyUiManagerButtonVisible"/> / <see cref="GenericActionsVisible"/> 模式,
    /// 不引入 MultiBinding 或新 converter,纯 single-line computed bool。
    /// </summary>
    [JsonIgnore]
    public bool NotDeveloped => !Verified
        && Array.IndexOf(SettingsDefaults.BuiltInKinds, Kind) >= 0;

    /// <summary>
    /// v1.0.0.x:本地源码目录是否存在(走 <see cref="TemplatePathResolver.Resolve"/> 把
    /// <c>LocalSourceDir</c> 解析为绝对路径,再检查目录 + 内部 entries)。
    /// 由 TemplateManagementViewModel 传 <see cref="ComfyUI.Manager.Infrastructure.Settings.SystemTemplateLibraryDir"/>
    /// 作 anchor(template 列表 vs 磁盘检查,内置模板路径 anchor 改内置后由 SettingsDefaults
    /// seed)。
    /// 不带 <c>[JsonIgnore]</c> — 实例方法不是 property,JsonSerializer 自然忽略。
    ///
    /// 判定规则 — 严格于 <see cref="Directory.Exists"/>:
    /// <list type="number">
    ///   <item>目录不存在 → false</item>
    ///   <item>目录存在但内部为空(用户手建空目录 / git clone 中途中断)— false</item>
    ///   <item>目录存在且有 <c>.git</c> 子目录(典型 git clone 产物)— true</item>
    ///   <item>目录存在且至少有一个文件/子目录(用户手动 copy / 部分下载)— true</item>
    /// </list>
    /// </summary>
    public bool LocalDirExists(string? systemTemplateLibraryDir)
    {
        var resolved = TemplatePathResolver.Resolve(LocalSourceDir, systemTemplateLibraryDir);
        if (string.IsNullOrWhiteSpace(resolved)) return false;
        if (!Directory.Exists(resolved)) return false;
        // v1.0.0.x hotfix:用户反馈"检查文件不能只检查目录在不在"。
        // .git 优先(标准 git clone 产物),其次只要目录非空就算有内容。
        if (Directory.Exists(Path.Combine(resolved, ".git"))) return true;
        return Directory.EnumerateFileSystemEntries(resolved).Any();
    }

    /// <summary>
    /// 本地目录缺失时的提示文案。
    ///
    /// <para>⚠️ v1.0.0.x (2026-12-03) 全量扫描后修正说明:该文案对应的
    /// 「源码未下载」徽标**已从 TemplateManagementView 移除**(用户决定,见
    /// CHANGELOG v1.0.0「去掉源码未下载徽标」)。当前 <c>LocalDirBadge</c> 与
    /// 本常量在生产 UI 上**没有任何消费者**,仅由 TemplateConfigTests 守护。
    /// 保留是因为它是纯领域方法、无副作用,后续若要做「未下载」提示可复用;
    /// 但**不要**再按旧注释去 XAML 里找那个琥珀色 badge —— 它不存在了。</para>
    ///
    /// v1.0.0.x #630: 文字"本地目录为空" → "源码未下载" ——
    /// 2 个 GitHub AI 语音模板(OpenVoice / Whisper)首次使用前没 clone,
    /// 旧文案容易被误读为「错误」;新文案直白「未下载」,语义清楚。
    /// </summary>
    public const string LocalDirBadgeHint = "源码未下载";

    /// <summary>
    /// v1.0.0.x (2026-12-10): 模板卡片上「环境要求」的内容 ——
    /// 从 <see cref="Meta"/> 里挑出跟运行环境相关的键,拼成**多行**文本
    /// (每行一个维度),让用户在选模板之前就知道本机是否合适(用户反馈「不知道是否合适」)。
    ///
    /// 行:Python / Node.js / 显存 / 界面 / 另需(deploy 里的关键前置:ffmpeg、uv、espeak、CUDA 等)。
    /// 全部缺失 → 空串(XAML 用 StringNotEmptyToVisibility 整行隐藏)。
    /// </summary>
    [JsonIgnore]
    public string RequirementsSummary
    {
        get
        {
            var lines = new List<string>();

            if (Meta.TryGetValue("python", out var py) && !string.IsNullOrWhiteSpace(py))
                lines.Add($"Python:{py}");
            if (Meta.TryGetValue("node", out var node) && !string.IsNullOrWhiteSpace(node))
                lines.Add($"Node.js:{node}");
            if (Meta.TryGetValue("vram", out var vram) && !string.IsNullOrWhiteSpace(vram))
                lines.Add($"显存:{vram}");
            if (Meta.TryGetValue("webui", out var webui) && !string.IsNullOrWhiteSpace(webui))
                lines.Add($"界面:{webui}");

            // deploy 是长段落,只抽取**关键前置**(ffmpeg / uv / espeak / CUDA / 系统包),
            // 且跳过已单独成行的维度(python/node),避免重复。
            var extras = new List<string>();
            void TryAdd(string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                var t = text.Trim();
                if (t.Length == 0 || t.Length > 40) return;
                if (extras.Any(e => e.Contains(t, StringComparison.OrdinalIgnoreCase)
                                 || t.Contains(e, StringComparison.OrdinalIgnoreCase))) return;
                extras.Add(t);
            }

            if (Meta.TryGetValue("extra", out var extra) && !string.IsNullOrWhiteSpace(extra))
                TryAdd(extra);

            if (Meta.TryGetValue("deploy", out var deploy) && !string.IsNullOrWhiteSpace(deploy))
            {
                foreach (var keyword in new[] { "ffmpeg", "espeak", "CUDA 11", "CUDA 12" })
                {
                    var idx = deploy.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
                    if (idx < 0) continue;
                    var start = deploy.LastIndexOfAny(new[] { ';', ';', ',', '。', '、', '|', '(' }, Math.Max(0, idx - 1)) + 1;
                    var end = deploy.IndexOfAny(new[] { ';', ';', ',', '。', '、', '|', ')' }, idx);
                    if (end < 0) end = deploy.Length;
                    TryAdd(deploy[start..end]);
                }
            }
            if (extras.Count > 0)
                lines.Add("另需:" + string.Join("；", extras));

            return string.Join("\n", lines);
        }
    }

    /// <summary>
    /// 返回本地目录状态文字。
    /// 目录存在 → "";目录不存在 → <see cref="LocalDirBadgeHint"/>。
    ///
    /// <para>⚠️ 同 <see cref="LocalDirBadgeHint"/>:生产 UI 已不消费此方法(2026-12-03 扫描确认),
    /// 当前仅测试在用。不要误以为它还在驱动卡片徽标。</para>
    /// </summary>
    public string LocalDirBadge(string? systemTemplateLibraryDir)
        => LocalDirExists(systemTemplateLibraryDir) ? "" : LocalDirBadgeHint;

    /// <summary>
    /// v1.0.0.x:本地目录缺失标记 — 由 <see cref="ComfyUI.Manager.ViewModels.TemplateManagementViewModel"/>
    /// 在 Add/Edit/构造时根据 <c>Settings.SystemTemplateLibraryDir</c> 计算并写入。
    ///
    /// <para>⚠️ v1.0.0.x (2026-12-03):原本由 View 用 <c>BoolToVisibility</c> 控制徽标可见性,
    /// 徽标移除后 **XAML 已无任何绑定**。ViewModel 仍在维护该值(5 处写入/刷新),
    /// 属于「有状态无消费者」的遗留。清理时需要连带删 ViewModel 里的
    /// <c>RefreshLocalDirMissing</c> 调用链,故本轮只标注不动。</para>
    ///
    /// <c>[JsonIgnore]</c> — 运行时状态,不进 settings.json。
    /// </summary>
    [JsonIgnore]
    public bool LocalDirMissing { get; set; }

    /// <summary>
    /// v1.0.0.x:把 <see cref="Meta"/> 字典序列化/反序列化为多行字符串供
    /// <see cref="ComfyUI.Manager.Views.TemplateManagement.EditTemplateDialog"/> 的
    /// TextBox 双向绑定。每行 <c>key=value</c>;空 value 允许;空 key 跳过;
    /// 含 <c>=</c> 的 value 取第一个 <c>=</c> 后的全部。空字典 → 空串。
    /// 双向 round-trip 通过 <see cref="ParseMetaRaw"/>。
    /// </summary>
    public string MetaRaw => string.Join("\n", Meta.Select(kvp => $"{kvp.Key}={kvp.Value}"));

    /// <summary>
    /// 反序列化 <see cref="MetaRaw"/> 字符串到字典。空白行忽略;<c>key</c> 为空行跳过;
    /// 没 <c>=</c> 的行跳过(避免脏数据)。返回新字典(不改 <see cref="Meta"/>)。
    /// </summary>
    public static Dictionary<string, string> ParseMetaRaw(string? raw)
    {
        var dict = new Dictionary<string, string>();
        if (string.IsNullOrEmpty(raw)) return dict;
        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            var eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;  // 没 = 或 key 空 → 跳过
            var key = trimmed[..eq].Trim();
            var val = trimmed[(eq + 1)..];
            if (key.Length == 0) continue;
            dict[key] = val;
        }
        return dict;
    }
}
