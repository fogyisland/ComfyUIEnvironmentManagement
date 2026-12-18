using System.IO;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Infrastructure;

public class SettingsDefaultsTemplateSeedTests
{
    private static readonly string ProjectRoot =
        Path.Combine(Path.GetTempPath(), "cmgr-templates-test");

    [Fact]
    public void Apply_EmptySettings_SeedsAllBuiltInTemplates()
    {
        // v1.0.0.x: 加 3 个 built-in(Forge 是 shipped 但漏注册 → #497 修复;
        // OpenVoice 是 GitHub-cloned AI 语音 default)。
        // v1.0.0.x:A1111 + SwarmUI 模板已下线,不再 seed(A1111 因 Stability-AI
        // 仓库从 github 移除;SwarmUI 因 ProcessLauncher Python 假设 functional break)。
        // v1.0.0.x (2026-08-29): +HunyuanVideo/CogVideoX → 5 → 7;
        // +HivisionIDPhotos → 8。
        // v1.0.0.x (2026-09-01) T29:Fooocus 已下线 (gated HF repo 401),保持 8。
        // v1.0.0.x (2026-09-01) T30:CoquiTTS + Bark 已下线 (>2y 无更新) → 6。
        // v1.0.0.x (2026-09-02) T31:Whisper + LTXVideo 纯 CLI 已下线 → 6 个 built-in。
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.True(s.Templates.ContainsKey("ComfyUI"));
        Assert.False(s.Templates.ContainsKey("A1111"));
        Assert.True(s.Templates.ContainsKey("Forge"));
        Assert.False(s.Templates.ContainsKey("SwarmUI"));
        Assert.True(s.Templates.ContainsKey("OpenVoice"));
        Assert.False(s.Templates.ContainsKey("Whisper"));
        Assert.False(s.Templates.ContainsKey("CoquiTTS"));
        Assert.False(s.Templates.ContainsKey("Bark"));
        Assert.False(s.Templates.ContainsKey("HunyuanVideo"));
        Assert.False(s.Templates.ContainsKey("LTXVideo"));
        Assert.True(s.Templates.ContainsKey("HivisionIDPhotos"));
        // v1.0.0.x (2026-12-11): HunyuanVideo + YuE + CogVideoX + ACE-Step 已下线。
        Assert.False(s.Templates.ContainsKey("HunyuanVideo"));
        Assert.False(s.Templates.ContainsKey("YuE"));
        Assert.False(s.Templates.ContainsKey("CogVideoX"));
        Assert.False(s.Templates.ContainsKey("ACE-Step"));
        // v1.0.0.x (2026-12-18): ACE-Step-1.5 也已下线。
        Assert.False(s.Templates.ContainsKey("ACE-Step-1.5"));

        // v1.0.0.x (2026-11-28): AI 音乐模板也要 seed(2026-12-11 YuE 下线后剩 5 个;
        // 2026-12-18 ACE-Step-1.5 下线后剩 3 个)。
        Assert.True(s.Templates.ContainsKey("SongGeneration"));
        Assert.True(s.Templates.ContainsKey("DiffRhythm"));
        Assert.True(s.Templates.ContainsKey("DiffRhythm-2"));
        // v1.0.0.x (2026-12-10): MusicVoiceSplit。
        Assert.True(s.Templates.ContainsKey("MusicVoiceSplit"));
        // v1.0.0.x (2026-12-11): GifAnimate(原色 GIF 工坊,Node 服务 + Vite 构建)。
        Assert.True(s.Templates.ContainsKey("GifAnimate"));
        // v1.0.0.x (2026-12-18): ACENode js(ACE-Step 1.5 Node.js 平台)。
        Assert.True(s.Templates.ContainsKey("ACENode js"));
    }

    [Fact]
    public void Apply_EmptySettings_GitHubVoiceTemplates_HaveRepoUrlsAndSourceKind()
    {
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        var ov = s.Templates["OpenVoice"];
        // v1.0.0.x (2026-11-29):项目方实测部署成功 → Verified=true
        Assert.True(ov.Verified);
        Assert.Equal(TemplateSourceKind.GitHub, ov.SourceKind);
        Assert.Equal("https://github.com/myshell-ai/OpenVoice.git", ov.GitHubRepoUrl);
        // v1.0.0.x (2026-08-31): api.py 是 library;真实 entry 是 openvoice/openvoice_app.py (Gradio UI)
        Assert.Equal("openvoice/openvoice_app.py", ov.EntryScript);
        Assert.Equal("--share", ov.EntryArgs);

        // v1.0.0.x (2026-09-02) T31:Whisper 模板已下线 — 不再 seed。
        // verify PruneDeprecatedBuiltInKinds 没在空 settings 里插回(空 settings
        // 走 if-not-exists seed,Whisper factory 已删 → 不会有 s.Templates["Whisper"] key)。
        Assert.False(s.Templates.ContainsKey("Whisper"),
            "v1.0.0.x T31:Whisper 模板已下线,SettingsDefaults 不应 seed");
    }

    [Fact]
    public void Apply_EmptySettings_LocalImageTemplates_AreLocalSourceKind()
    {
        // v1.0.0.x (2026-08-29): Forge 是本地 shipped,SourceKind = Local,无 GitHubRepoUrl。
        // SwarmUI 已下线,不再 seed。
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        var fg = s.Templates["Forge"];
        Assert.Equal(TemplateSourceKind.Local, fg.SourceKind);
        Assert.Equal("", fg.GitHubRepoUrl);
        Assert.Equal("webui.py", fg.EntryScript);
        Assert.Equal("--port {port} --api", fg.EntryArgs);

        Assert.False(s.Templates.ContainsKey("SwarmUI"));
    }

    [Fact]
    public void Apply_EmptySettings_ComfyUITemplateHasCorrectDefaults()
    {
        // G5: ComfyUI defaults
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        var c = s.Templates["ComfyUI"];
        Assert.Equal("ComfyUI", c.Name);
        Assert.Equal("ComfyUI", c.Kind);
        Assert.Equal("main.py", c.EntryScript);
        Assert.Equal("--port {port} --listen 0.0.0.0", c.EntryArgs);
        Assert.Equal("models", c.ModelsSubdir);
        // v1.0.0.x (2026-08-31): ComfyUI 项目方已 dev build 验证 → 默认 Verified=true
        Assert.True(c.Verified);
    }

    [Fact]
    public void Apply_EmptySettings_ForgeTemplateHasCorrectDefaults()
    {
        // v1.0.0.x (2026-08-31): Forge 项目方已 dev build 验证 → 默认 Verified=true
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        var c = s.Templates["Forge"];
        Assert.Equal("Forge", c.Name);
        Assert.Equal("Forge", c.Kind);
        Assert.Equal("webui.py", c.EntryScript);
        Assert.Equal("--port {port} --api", c.EntryArgs);
        Assert.Equal("models/Stable-diffusion", c.ModelsSubdir);
        Assert.True(c.Verified);
    }

    /// <summary>
    /// v1.0.0.x (2026-11-28): 6 个 AI 音乐模板的部署契约 — 每个都必须:
    /// Verified=false(未实测)、GitHub source + 有效 repo URL、LocalSourceDir=Kind、
    /// Meta 写明 deploy/vram/python/webui 四项(把本地部署的核查结论固化进代码)。
    /// </summary>
    [Theory]
    [InlineData("SongGeneration", "3.8.12+", "tools/gradio/app.py (需先备权重)")]
    [InlineData("DiffRhythm", "3.10", "无官方 WebUI(CLI 推理)")]
    [InlineData("DiffRhythm-2", "3.8+", "无官方 WebUI(CLI 推理)")]
    public void Apply_MusicTemplates_HaveVerifiedFalse_AndDeployMeta(
        string kind, string expectedPython, string expectedWebUi)
    {
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        var cfg = s.Templates[kind];
        Assert.False(cfg.Verified, $"{kind}: 未经项目方实测,必须 Verified=false");
        Assert.Equal(TemplateSourceKind.GitHub, cfg.SourceKind);
        Assert.StartsWith("https://github.com/", cfg.GitHubRepoUrl);
        Assert.Equal(kind, cfg.LocalSourceDir, ignoreCase: true);
        Assert.Equal("音乐生成", cfg.Meta["category"]);
        Assert.Equal(expectedPython, cfg.Meta["python"]);
        Assert.Equal(expectedWebUi, cfg.Meta["webui"]);
        Assert.True(cfg.Meta.ContainsKey("deploy") && cfg.Meta["deploy"].Length > 20,
            $"{kind}: Meta.deploy 必须写清真实部署要求");
        Assert.True(cfg.Meta.ContainsKey("vram"), $"{kind}: Meta.vram 必须写明显存要求");
    }

    [Fact]
    public void Apply_SongGeneration_UsesPreservedFork_AndMarksRepoDeleted()
    {
        // 官方 tencent-ailab/SongGeneration 已 404 —— 必须指向保留的镜像 fork,
        // 且 Meta 显式标注 repo_status,避免用户以为官方仓库还在。
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        var cfg = s.Templates["SongGeneration"];
        Assert.Contains("6Morpheus6/songgeneration-tencent", cfg.GitHubRepoUrl);
        Assert.Equal("官方已删除;使用镜像 fork", cfg.Meta["repo_status"]);
    }

    [Theory]
    [InlineData("SongGeneration")]
    [InlineData("DiffRhythm")]
    [InlineData("DiffRhythm-2")]
    public void Apply_EmptySettings_UnverifiedBuiltInTemplate_VerifiedDefaultsToFalse(string kind)
    {
        // v1.0.0.x (2026-08-31):非 ComfyUI/Forge built-in 默认 Verified=false ——
        // 验证后逐个 ship 时由 TemplateConfigDefaults factory 改 true。
        // 锁当前 default 防止后续手抖改默认值。
        // v1.0.0.x (2026-09-01) T30:CoquiTTS + Bark 已下线。
        // v1.0.0.x (2026-09-02) T31:Whisper + LTXVideo 已下线。
        // v1.0.0.x (2026-11-29):OpenVoice 实测部署成功 → 已移出本列表,Verified=true。
        // v1.0.0.x (2026-12-11):HivisionIDPhotos / GifAnimate / MusicVoiceSplit
        // 实测通过 → 也移出本列表(见下面的 VerifiedNodeTemplates 断言)。
        // v1.0.0.x (2026-12-11):CogVideoX / ACE-Step v1 已下线 → 也从列表移除。
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.True(s.Templates.ContainsKey(kind), $"built-in '{kind}' should be seeded");
        Assert.False(s.Templates[kind].Verified);
    }

    [Theory]
    [InlineData("HivisionIDPhotos")]
    [InlineData("GifAnimate")]
    [InlineData("MusicVoiceSplit")]
    // v1.0.0.x (2026-12-18): ACENode js 已实测平台侧 env-create + 启动 + 页面 200 → Verified=true。
    [InlineData("ACENode js")]
    public void Apply_EmptySettings_VerifiedNodeTemplate_IsTrue(string kind)
    {
        // v1.0.0.x (2026-12-11): 三个 Node 模板项目方已端到端实测,
        // 空 settings 里 seed 出来就该是 Verified=true。
        // 注意 InlineData 用的是 Kind 字符串(HivisionIDPhotos 大写 ID),
        // 跟工厂方法名 HivisionIdPhotos 不同。
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.True(s.Templates.ContainsKey(kind), $"built-in '{kind}' should be seeded");
        Assert.True(s.Templates[kind].Verified, $"{kind}: 已实测通过,应 Verified=true");
    }

    [Fact]
    public void Apply_ExistingSettings_ComfyUIWithoutVerifiedField_IsUpgradedToTrue()
    {
        // v1.0.0.x (2026-08-31): shipped 用户的 settings.inf 没 verified 字段
        // (本轮新加的)→ Apply 末尾 MarkVerifiedBuiltIns 一次性 upgrade 到 true。
        // 否则 dev build 模板管理卡片 ComfyUI / Forge 不显示绿色 ✓ badge。
        // 项目方 only:用户不能通过 UI 设 false,严格 upgrade 安全。
        var s = new Settings();
        s.Templates["ComfyUI"] = new TemplateConfig
        {
            Name = "ComfyUI",
            Kind = "ComfyUI",
            LocalSourceDir = "ComfyUI",
            EntryScript = "main.py",
            EntryArgs = "--port {port} --listen 0.0.0.0",
            ModelsSubdir = "models",
            // Verified 字段未设 → JsonSerializer 反序列化默认 false
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.True(s.Templates["ComfyUI"].Verified);  // 升级到 true
    }

    [Fact]
    public void Apply_ExistingSettings_OpenVoiceWithoutVerifiedField_IsUpgradedToTrue()
    {
        // v1.0.0.x (2026-11-29):OpenVoice 实测部署成功 → 加入项目方白名单。
        // 老 settings.inf 里的 OpenVoice entry 没 verified 字段 / 为 false →
        // Apply 末尾 MarkVerifiedBuiltIns 一次性 upgrade 到 true。
        var s = new Settings();
        s.Templates["OpenVoice"] = new TemplateConfig
        {
            Name = "OpenVoice",
            Kind = "OpenVoice",
            LocalSourceDir = "OpenVoice",
            SourceKind = TemplateSourceKind.GitHub,
            GitHubRepoUrl = "https://github.com/myshell-ai/OpenVoice.git",
            EntryScript = "openvoice/openvoice_app.py",
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.True(s.Templates["OpenVoice"].Verified);
    }

    [Fact]
    public void Apply_ExistingSettings_ForgeWithoutVerifiedField_IsUpgradedToTrue()
    {
        // 同上 — Forge 项目方白名单第 2 项
        var s = new Settings();
        s.Templates["Forge"] = new TemplateConfig
        {
            Name = "Forge",
            Kind = "Forge",
            LocalSourceDir = "Forge",
            EntryScript = "webui.py",
            EntryArgs = "--port {port} --api",
            ModelsSubdir = "models/Stable-diffusion",
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.True(s.Templates["Forge"].Verified);
    }

    // v1.0.0.x (2026-09-02) T31:删 Apply_ExistingSettings_NonWhitelistedBuiltIn_StaysUnverified
    // 整 [Fact] — 原测试只测 Whisper factory,Whisper 模板已下线,无意义。
    // 其它非白名单 built-in (OpenVoice / HunyuanVideo / CogVideoX / HivisionIDPhotos) 是否被
    // upgrade 由后续 wave ship 时再写新 test。

    [Fact]
    public void Apply_ExistingSettings_AlreadyVerified_StaysTrue()
    {
        // 幂等:已 Verified=true 的 entry 不会被改回 false
        var s = new Settings();
        s.Templates["ComfyUI"] = new TemplateConfig
        {
            Name = "ComfyUI",
            Kind = "ComfyUI",
            LocalSourceDir = "ComfyUI",
            EntryScript = "main.py",
            EntryArgs = "--port {port} --listen 0.0.0.0",
            ModelsSubdir = "models",
            Verified = true,
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.True(s.Templates["ComfyUI"].Verified);
    }

    [Fact]
    public void Apply_EmptySettings_A1111NotSeeded_TemplateDeprecated()
    {
        // v1.0.0.x: A1111 模板已下线 — Stability-AI/stablediffusion 仓库已从 github 移除。
        // A1111 不再出现在 SettingsDefaults 的 seed 默认列表,即便用户 settings.inf 是
        // 空文件 Apply 后也不会有 A1111 entry。老 settings 里残留的 A1111 entry 由
        // 用户在 Settings 面板手动 remove。
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.False(s.Templates.ContainsKey("A1111"));
    }

    [Fact]
    public void Apply_UserCustomizedTemplate_NotOverwritten()
    {
        // G4: never overwrite user customization
        var s = new Settings();
        s.Templates["ComfyUI"] = new TemplateConfig
        {
            Name = "MyCustomName",
            Kind = "ComfyUI",
            LocalSourceDir = "D:/my-fork",
            EntryScript = "main.py",
            EntryArgs = "--port {port} --listen 127.0.0.1",
            ModelsSubdir = "models",
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.Equal("MyCustomName", s.Templates["ComfyUI"].Name);
        Assert.Equal("D:/my-fork", s.Templates["ComfyUI"].LocalSourceDir);
        Assert.Equal("--port {port} --listen 127.0.0.1", s.Templates["ComfyUI"].EntryArgs);
    }

    [Fact]
    public void Apply_OldTemplateComfyuiDirField_MigratedToTemplatesDict()
    {
        // G6: migrate from old Settings.TemplateComfyuiDir (JSON property
        // "template_comfyui_dir") -> Settings.Templates["ComfyUI"].LocalSourceDir。
        // T12 移除 Settings.TemplateComfyuiDir 字段 — 改走 rawJson + JsonDocument
        // 读老 JSON property。模拟老 settings.json 整文件 deserialize 后,
        // Apply 用 rawJson 触发迁移。
        var s = new Settings();
        var oldJson = "{\"template_comfyui_dir\":\"D:/old/comfyui-source\"}";

        SettingsDefaults.Apply(s, ProjectRoot, oldJson);

        Assert.True(s.Templates.ContainsKey("ComfyUI"));
        Assert.Equal("D:/old/comfyui-source", s.Templates["ComfyUI"].LocalSourceDir);
        Assert.Equal("main.py", s.Templates["ComfyUI"].EntryScript);
    }

    [Fact]
    public void Apply_OldTemplateComfyuiDir_NotMigrated_WhenRawJsonNull()
    {
        // T12 后:无 rawJson(纯 in-memory settings,没经过 SettingsRepository.Load)
        // → 不迁移,只 seed 默认 ComfyUI entry。保护 caller 不被"凭空迁移"覆盖。
        var s = new Settings();

        SettingsDefaults.Apply(s, ProjectRoot, rawJson: null);

        // Templates["ComfyUI"] 由 SeedBuiltInTemplatesIfMissing 填默认,
        // LocalSourceDir 指向 "<Kind>"(v1.0.0.x bug #509 修正:之前是
        // "envTemplates/ComfyUI" 多一层嵌套,跟 SystemTemplateLibraryDir 拼起来是
        // <system_template_library_dir>/envTemplates/ComfyUI 不正确)。
        Assert.True(s.Templates.ContainsKey("ComfyUI"));
        Assert.Equal("ComfyUI",
            s.Templates["ComfyUI"].LocalSourceDir);
    }

    [Fact]
    public void Apply_OldTemplateComfyuiDir_NotMigrated_WhenUserAlreadyHasComfyUI()
    {
        // G4:用户已设过 ComfyUI template → 不让老 JSON 字段覆盖当前 entry。
        var s = new Settings();
        s.Templates["ComfyUI"] = new TemplateConfig
        {
            Name = "ComfyUI",
            Kind = "ComfyUI",
            LocalSourceDir = "D:/user-picked",
            EntryScript = "main.py",
            EntryArgs = "--port {port}",
            ModelsSubdir = "models",
        };
        var oldJson = "{\"template_comfyui_dir\":\"D:/old/comfyui-source\"}";

        SettingsDefaults.Apply(s, ProjectRoot, oldJson);

        Assert.Equal("D:/user-picked", s.Templates["ComfyUI"].LocalSourceDir);
    }

    [Fact]
    public void Apply_OldTemplateComfyuiDir_EmptyValue_NotMigrated()
    {
        // 老 JSON 字段为空字符串 → 不迁移,跟原 Settings 字段空白的语义一致。
        var s = new Settings();
        var oldJson = "{\"template_comfyui_dir\":\"\"}";

        SettingsDefaults.Apply(s, ProjectRoot, oldJson);

        // seed 默认 ComfyUI entry(LocalSourceDir 指向 "<Kind>" — v1.0.0.x bug #509 修正,
        // 之前是 "envTemplates/ComfyUI" 多一层嵌套)
        Assert.True(s.Templates.ContainsKey("ComfyUI"));
        Assert.Equal("ComfyUI",
            s.Templates["ComfyUI"].LocalSourceDir);
    }

    [Fact]
    public void Apply_OldTemplateComfyuiDir_MalformedJson_DoesNotThrow()
    {
        // 防御:JSON 解析失败 → 静默不抛,后续 seed 走默认 ComfyUI entry。
        var s = new Settings();
        var badJson = "{this is not valid json";

        var ex = Record.Exception(() => SettingsDefaults.Apply(s, ProjectRoot, badJson));

        Assert.Null(ex);
        Assert.True(s.Templates.ContainsKey("ComfyUI"));
    }

    // --- v1.0.0.x bug #509: LocalSourceDir 嵌套 envTemplates/ 前缀 ---

    [Fact]
    public void Apply_EmptySettings_AllBuiltInTemplates_HaveLocalSourceDirWithoutEnvTemplatesPrefix()
    {
        // v1.0.0.x bug #509: 旧 default 的 LocalSourceDir = "envTemplates\<Kind>",
        // 跟 Settings.SystemTemplateLibraryDir (= 用户配的 ENVTemplate/) 一拼 →
        // <system_template_library_dir>/envTemplates/<Kind> 多一层嵌套。修法:
        // default 直接写 "<Kind>",新装用户走这条路。
        // v1.0.0.x (2026-08-29): SwarmUI 已下线,8 个 built-in 减到 6 个;
        // +3 个 GitHub-clone 视频/图像生成模板(HunyuanVideo/LTXVideo/CogVideoX)
        // 共 9 个;+HivisionIDPhotos → 10 个。
        // v1.0.0.x (2026-09-01) T29:Fooocus 已下线,保持 10 个。
        // v1.0.0.x (2026-09-01) T30:CoquiTTS + Bark 已下线 → 8 个。
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.Equal("ComfyUI", s.Templates["ComfyUI"].LocalSourceDir);
        Assert.Equal("Forge", s.Templates["Forge"].LocalSourceDir);
        Assert.Equal("OpenVoice", s.Templates["OpenVoice"].LocalSourceDir);
        // v1.0.0.x (2026-09-02) T31:Whisper + LTXVideo 模板已下线,无 seed entry。
        // v1.0.0.x (2026-12-11): HunyuanVideo + YuE 已下线,无 seed entry。
        // v1.0.0.x (2026-12-11): CogVideoX 已下线,无 seed entry。
        // v1.0.0.x (2026-12-11): HivisionIDPhotos 换源为 Node.js 移植版,
        // 源码目录跟随新仓库名(不再是 kind 名)。
        Assert.Equal("hivisionphotowithNODEJS", s.Templates["HivisionIDPhotos"].LocalSourceDir);
    }

    [Fact]
    public void Apply_PreExistingEnvTemplatesPrefix_NormalizedToKind()
    {
        // v1.0.0.x bug #509: 已 shipped 用户的 settings.inf 里 GitHub AI voice
        // (OpenVoice) 已经被种了 "envTemplates\<Kind>" →
        // Apply 时通过 NormalizeBuiltInTemplatePaths 替换成 "<Kind>"。
        // v1.0.0.x (2026-09-01) T30:CoquiTTS + Bark 已下线,不再 seed,不再 normalize。
        // v1.0.0.x (2026-09-02) T31:Whisper 已下线,不再 normalize。
        // Custom templates(用户手填的 LocalSourceDir)一律不动。
        var s = new Settings();
        s.Templates["OpenVoice"] = new TemplateConfig
        {
            Name = "OpenVoice",
            Kind = "OpenVoice",
            LocalSourceDir = Path.Combine("envTemplates", "OpenVoice"),
            SourceKind = TemplateSourceKind.GitHub,
            GitHubRepoUrl = "https://github.com/myshell-ai/OpenVoice.git",
            // v1.0.0.x (2026-08-31):真实 entry 是 openvoice/openvoice_app.py
            EntryScript = "openvoice/openvoice_app.py",
            EntryArgs = "--share",
        };
        s.Templates["MyCustom"] = new TemplateConfig
        {
            Name = "MyCustom",
            Kind = "MyCustom",
            LocalSourceDir = Path.Combine("envTemplates", "MyCustom"),
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "main.py",
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.Equal("OpenVoice", s.Templates["OpenVoice"].LocalSourceDir);
        // custom kind 不被 normalize,保持原值
        Assert.Equal(Path.Combine("envTemplates", "MyCustom"),
            s.Templates["MyCustom"].LocalSourceDir);
    }

    [Fact]
    public void Apply_PreExistingAbsolutePath_TrailingKindSegment_NormalizedToKind()
    {
        // v1.0.0.x bug #572: 老 settings.json 时代(<c>template_comfyui_dir</c> 字段)写死了
        // 项目根下的绝对路径(如 <c>D:\ToolDevelop\ComfyUI\ComfyUI</c>)。
        // #569 后所有内置模板统一应落在 ENVTemplate/<Kind> 下,但 shipped 用户的 settings.inf
        // 里 ComfyUI.LocalSourceDir = "D:\ToolDevelop\ComfyUI\ComfyUI" 仍指向老位置,
        // TemplatePathResolver.Resolve 把绝对路径原样返回 → 跑老位置而不是 ENVTemplate/ComfyUI。
        // NormalizeBuiltInTemplatePaths 现在检测「绝对路径末段 == <Kind>」→ 改成相对 "<Kind>",
        // 后续 Resolve 锚定到 SystemTemplateLibraryDir (=ENVTemplate) 拼出正确路径。
        //
        // 8 个 built-in kind 都测一遍,顺带验证非 builtin(custom)不动。
        var s = new Settings();
        s.Templates["ComfyUI"] = new TemplateConfig
        {
            Name = "ComfyUI",
            Kind = "ComfyUI",
            LocalSourceDir = @"D:\ToolDevelop\ComfyUI\ComfyUI",  // 老位置
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "main.py",
        };
        // v1.0.0.x: A1111 不再是 built-in,不再进 NormalizeBuiltInTemplatePaths 测试夹具。
        s.Templates["MyCustom"] = new TemplateConfig
        {
            Name = "MyCustom",
            Kind = "MyCustom",
            LocalSourceDir = @"D:\custom\MyCustom",  // custom kind 末段也匹配,但不动
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "x.py",
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.Equal("ComfyUI", s.Templates["ComfyUI"].LocalSourceDir);
        // custom 模板不动 — 用户可能故意放在别处
        Assert.Equal(@"D:\custom\MyCustom", s.Templates["MyCustom"].LocalSourceDir);
    }

    [Fact]
    public void Apply_PreExistingAbsolutePath_TrailingNotMatchingKind_LeftAlone()
    {
        // v1.0.0.x bug #572 防御性:绝对路径但末段 ≠ <Kind>(用户故意放到不同名目录里)不归一化。
        // 例如 ComfyUI 模板被放到 <projectRoot>/stable-diffusion 目录 — 不是命名冲突,而是
        // 用户主动选择,不要重写。
        var s = new Settings();
        s.Templates["ComfyUI"] = new TemplateConfig
        {
            Name = "ComfyUI",
            Kind = "ComfyUI",
            LocalSourceDir = @"D:\my-software\stable-diffusion",  // 末段 != Kind
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "main.py",
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.Equal(@"D:\my-software\stable-diffusion",
            s.Templates["ComfyUI"].LocalSourceDir);
    }

    // --- v1.0.0.x (2026-08-29): PruneDeprecatedBuiltInKinds(A1111 + SwarmUI cleanup) ---

    [Fact]
    public void Apply_PreExistingA1111Entry_RemovedFromTemplatesDict()
    {
        // v1.0.0.x (2026-08-29): 用户 settings.inf persist 老 A1111 条目(已下线,
        // Stability-AI/stablediffusion 仓库从 github 移除)。Apply 末尾调
        // PruneDeprecatedBuiltInKinds 把 A1111 从 s.Templates dict 清掉 ——
        // TemplateManagementViewModel 直接遍历 _settings.Templates,不清的话
        // 模板管理 UI 仍会显示这个已下线的模板。
        var s = new Settings();
        s.Templates["A1111"] = new TemplateConfig
        {
            Name = "A1111", Kind = "A1111",
            LocalSourceDir = "A1111",
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "webui.py",
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.DoesNotContain(s.Templates, kvp => kvp.Key == "A1111");
    }

    [Fact]
    public void Apply_PreExistingSwarmUIEntry_RemovedFromTemplatesDict()
    {
        // v1.0.0.x (2026-08-29): SwarmUI 已下线(commit 0845067 hard-remove ——
        // ProcessLauncher Python 假设对 SwarmUI .NET app functional break)。
        // 老 settings.inf 残留的 SwarmUI 条目 Apply 时清掉,模板管理 UI 不再显示。
        var s = new Settings();
        s.Templates["SwarmUI"] = new TemplateConfig
        {
            Name = "SwarmUI", Kind = "SwarmUI",
            LocalSourceDir = "SwarmUI",
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "Launch-windows.bat",
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.DoesNotContain(s.Templates, kvp => kvp.Key == "SwarmUI");
    }

    [Fact]
    public void Apply_PreExistingDeprecatedAndCustomEntries_CustomKeptDeprecatedRemoved()
    {
        // v1.0.0.x (2026-08-29): PruneDeprecatedBuiltInKinds 只清 DeprecatedBuiltInKinds
        // 列出的 kind,custom templates(用户手填的,kind 不在 deprecated 列表)一律不动。
        var s = new Settings();
        s.Templates["A1111"] = new TemplateConfig
        {
            Name = "A1111", Kind = "A1111",
            LocalSourceDir = "A1111",
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "webui.py",
        };
        s.Templates["SwarmUI"] = new TemplateConfig
        {
            Name = "SwarmUI", Kind = "SwarmUI",
            LocalSourceDir = "SwarmUI",
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "Launch-windows.bat",
        };
        s.Templates["MyCustomA1111Like"] = new TemplateConfig
        {
            Name = "MyCustomA1111Like", Kind = "MyCustomA1111Like",
            LocalSourceDir = "MyCustomA1111Like",
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "main.py",
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        Assert.DoesNotContain(s.Templates, kvp => kvp.Key == "A1111");
        Assert.DoesNotContain(s.Templates, kvp => kvp.Key == "SwarmUI");
        // user-named kind 即使跟 deprecated 撞名也不算 — 必须 kind 字符串精确等于才 prune
        Assert.Contains(s.Templates, kvp => kvp.Key == "MyCustomA1111Like");
    }

    [Fact]
    public void Apply_RunMultipleTimes_IdempotentDoesNotCorruptState()
    {
        // v1.0.0.x (2026-08-29): PruneDeprecatedBuiltInKinds 是幂等的 ——
        // 多次跑(理论上不会发生,但 SettingsDefaults.Apply 会被同一 session 调多次)
        // 不该触发异常、不该影响其他 built-in / custom 模板。
        var s = new Settings();
        s.Templates["A1111"] = new TemplateConfig
        {
            Name = "A1111", Kind = "A1111",
            LocalSourceDir = "A1111",
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "webui.py",
        };
        s.Templates["ComfyUI"] = new TemplateConfig
        {
            Name = "ComfyUI", Kind = "ComfyUI",
            LocalSourceDir = "CustomComfyuiDir",
            SourceKind = TemplateSourceKind.Local,
            EntryScript = "main.py",
        };

        SettingsDefaults.Apply(s, ProjectRoot);
        var firstPass = new System.Collections.Generic.Dictionary<string, TemplateConfig>(
            s.Templates, System.StringComparer.Ordinal);

        SettingsDefaults.Apply(s, ProjectRoot);
        var secondPass = new System.Collections.Generic.Dictionary<string, TemplateConfig>(
            s.Templates, System.StringComparer.Ordinal);

        Assert.Equal(firstPass.Count, secondPass.Count);
        foreach (var kvp in firstPass)
        {
            Assert.True(secondPass.ContainsKey(kvp.Key));
            Assert.Equal(kvp.Value.Name, secondPass[kvp.Key].Name);
        }
        Assert.DoesNotContain(secondPass, kvp => kvp.Key == "A1111");
        Assert.Contains(secondPass, kvp => kvp.Key == "ComfyUI");
    }
}
