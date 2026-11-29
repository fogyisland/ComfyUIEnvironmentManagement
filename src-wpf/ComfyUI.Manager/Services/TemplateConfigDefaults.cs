using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v1.0.0 multi-template: built-in default TemplateConfig singletons.
/// Used by SettingsDefaults.Apply to seed on first run. Read-only after construction.
///
/// v1.0.0.x: 加 4 个 built-in — Forge(本地 shipped,但之前没注册 → #497 用户
/// 看到「只有 2 个模板」)+ OpenVoice/Whisper(GitHub clone,AI 语音服务)。
/// v1.0.0.x (2026-08-29): SwarmUI 已下线 — ProcessLauncher 的 Python 假设对 SwarmUI
/// (.NET app)functional break,venv python 不存在 + Models junction 路径错 +
/// PYTHONPATH 无意义。用户决定去掉 SwarmUI 模板。
/// v1.0.0.x (2026-09-01) T30: CoquiTTS (coqui-ai/TTS, coqui 公司 2024 关停) +
/// Bark (suno-ai/bark, repo 已 archived) 已下线 (>2y 无更新)。剩 6 个 built-in 都受
/// G13 delete 保护(改 <see cref="TemplateConfig.CanDelete"/>)。
/// v1.0.0.x (2026-09-02) T31: Whisper (openai/whisper 纯 CLI one-shot transcribe,
/// 无 Web UI) + LTXVideo (Lightricks/LTX-Video run-ltx2-distilled.bat 纯 CLI batch,
/// 无 Web UI) 已下线 — 用户决策 "删除所有不带 Web UI 的"。剩 4 个非 ComfyUI/Forge
/// built-in (OpenVoice / HunyuanVideo / CogVideoX / HivisionIDPhotos) + ComfyUI/Forge
/// = 6 个 built-in 都受 G13 delete 保护。
/// </summary>
public static class TemplateConfigDefaults
{
    // v1.0.0.x: LocalSourceDir 是相对路径,<see cref="TemplatePathResolver.Resolve"/>
    // 锚定到 Settings.SystemTemplateLibraryDir(= 用户配的 ENVTemplate 之类模板根)。
    // 所以 default 直接写 "<Kind>"(<system_template_library_dir>/ComfyUI),**不**加
    // "envTemplates/" 前缀 — 加了会被 resolve 成 <system_template_library_dir>/envTemplates/ComfyUI
    // 多一层(用户 2026-08-26 反馈 git clone 创建了 nested envTemplate/envtemplate/ 子目录)。
    // 2 个 image templates (ComfyUI/Forge) 老 settings 里就是这个形式
    // (LocalSourceDir = "<Kind>"),2 个 GitHub AI voice (OpenVoice/Whisper) 是新建,
    // 统一对齐。v1.0.0.x: A1111 + SwarmUI + CoquiTTS + Bark + Whisper + LTXVideo
    // 模板已下线 — A1111 因 Stability-AI/stablediffusion 仓库已从 github 移除;
    // SwarmUI 因 ProcessLauncher Python 假设 functional break(A1111 pre-flight +
    // sdweb 启动都 fail paths.py:34;SwarmUI 是 .NET app,venv python 不存在)。
    // v1.0.0.x (2026-09-01) T30: CoquiTTS (coqui 公司 2024 关停) + Bark
    // (repo archived, >2y 无更新)。
    // v1.0.0.x (2026-09-02) T31: Whisper + LTXVideo 纯 CLI,无 Web UI,已下线。
    // Forge 替代 SD 角色。
    public static TemplateConfig ComfyUi(string projectRoot) => new()
    {
        Name = "ComfyUI",
        Kind = "ComfyUI",
        LocalSourceDir = "ComfyUI",
        EntryScript = "main.py",
        EntryArgs = "--port {port} --listen 0.0.0.0",
        ModelsSubdir = "models",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        // v1.0.0.x (2026-08-31): 项目方已在 dev build 验证 env-create + 启动 + 接口可达,
        // 标记 Verified=true 显示绿色 ✓ 「已验证 可运行」badge。其它 9 个 built-in
        // 验证后逐个 ship 时再加。
        Verified = true,
        // v1.0.0.x: 内置 Meta 元数据 — 描述/分类/作者/官方仓库,用户可在
        // EditTemplateDialog 自由修改;只读内置模板(seed 时填,SettingsDefaults
        // 不会重新覆盖 — 用户改了永远跟用户走)。
        Meta = new()
        {
            ["category"] = "图像生成",
            ["description"] = "ComfyUI:节点式 Stable Diffusion 工作流引擎",
            ["author"] = "comfyanonymous",
            ["repo"] = "https://github.com/comfyanonymous/ComfyUI",
        },
    };

    /// <summary>
    /// v1.0.0.x: 修复 #497 — Forge 在 ENVTemplate/ 已 shipped 但 TemplateConfigDefaults
    /// 漏注册。Forge 是 A1111 的衍生 fork,entry 用 webui.py(同 A1111 模式),默认
    /// 启动多 --api 方便 ComfyUI-Manager / API 消费者调用。
    /// </summary>
    public static TemplateConfig Forge(string projectRoot) => new()
    {
        Name = "Forge",
        Kind = "Forge",
        LocalSourceDir = "Forge",
        EntryScript = "webui.py",
        EntryArgs = "--port {port} --api",
        ModelsSubdir = "models/Stable-diffusion",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        // v1.0.0.x (2026-08-31): 项目方已在 dev build 验证 env-create + 启动 + 接口可达,
        // 标记 Verified=true 显示绿色 ✓ 「已验证 可运行」badge。
        Verified = true,
        Meta = new()
        {
            ["category"] = "图像生成",
            ["description"] = "Stable Diffusion WebUI Forge — A1111 优化 fork",
            ["author"] = "lllyasviel",
            ["repo"] = "https://github.com/lllyasviel/stable-diffusion-webui-forge",
        },
    };

    /// <summary>
    /// v1.0.0.x: AI 语音 — OpenVoice (myshell-ai/OpenVoice)。voice cloning TTS。
    /// GitHub clone source。空环境由 EnvCreator 装 venv + pip install -e .。
    /// v1.0.0.x (2026-08-31): entry script 从 api.py 改成 openvoice/openvoice_app.py —
    /// api.py 是 library (BaseSpeakerTTS, ToneColorConverter),不是 server entry。
    /// 真实 entry 是 openvoice_app.py (Gradio UI demo.launch()),argparse 只接受
    /// --share;port 通过 GRADIO_SERVER_PORT env var 注入(ProcessLauncher 设,
    /// 零 upstream 改动)。
    /// </summary>
    public static TemplateConfig OpenVoice(string projectRoot) => new()
    {
        Name = "OpenVoice",
        Kind = "OpenVoice",
        LocalSourceDir = "OpenVoice",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/myshell-ai/OpenVoice.git",
        EntryScript = "openvoice/openvoice_app.py",
        EntryArgs = "--share",
        // v1.0.0.x (2026-11-29):项目方实测部署成功 —— venv + torch 2.5.1+cu121 +
        // 431MB checkpoints + wavmark 水印模型,Gradio UI http://127.0.0.1:7865/ HTTP 200
        // (scripts/deploy_openvoice.ps1 一键复现)。源码零改动,只钉依赖版本。
        Verified = true,
        ModelsSubdir = "outputs",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
    };

    /// <summary>
    /// v1.0.0.x: HunyuanVideo Native Gradio WebUI (Tencent-Hunyuan/HunyuanVideo)。
    /// 腾讯混元视频生成模型的官方 Gradio WebUI。GitHub-clone source。
    /// Entry: <c>gradio_webui.py</c>(仓库根目录),通过 <c>--port {port} --listen 0.0.0.0</c>
    /// 监听所有接口,默认 Gradio 端口 7860(用户可在 Settings 改)。
    /// </summary>
    public static TemplateConfig HunyuanVideo(string projectRoot) => new()
    {
        Name = "HunyuanVideo",
        Kind = "HunyuanVideo",
        LocalSourceDir = "HunyuanVideo",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/Tencent-Hunyuan/HunyuanVideo.git",
        EntryScript = "gradio_webui.py",
        EntryArgs = "--port {port} --listen 0.0.0.0",
        ModelsSubdir = "models",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        // v1.0.0.x (2026-09-01): HunyuanVideo 仓库有 requirements.txt,pyproject.toml 要求 torch ≥2.5.1。
        // BaseEnv 按钮 → BaseEnvProfilePickerDialog 让用户选 ≥2.5.1 live defaults;
        // 依赖按钮 → pip install requirements.txt
        RequirementsFile = "requirements.txt",
    };

    /// <summary>
    /// v1.0.0.x: CogVideoX WebUI (THUDM/CogVideo)。
    /// 智谱 CogVideoX 模型的官方 Gradio WebUI。GitHub-clone source。
    /// Entry: <c>inference/gradio_web_demo.py</c>(在 inference/ 子目录)。
    /// 通过 <c>--server_port {port}</c> 设端口(Gradio demo 标准 CLI)。
    /// 注意 entry script 含子目录 — env-create 复制源码后,env 根目录下
    /// 有 <c>inference/gradio_web_demo.py</c>,ProcessLauncher 应支持路径相对解析。
    /// </summary>
    public static TemplateConfig CogVideoX(string projectRoot) => new()
    {
        Name = "CogVideoX",
        Kind = "CogVideoX",
        LocalSourceDir = "CogVideoX",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/THUDM/CogVideo.git",
        EntryScript = "inference/gradio_web_demo.py",
        EntryArgs = "--server_port {port}",
        ModelsSubdir = "models",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        // v1.0.0.x (2026-09-01): CogVideoX 仓库有 requirements.txt + pyproject.toml,
        // pyproject.toml 要求 torch ≥2.5.1。
        // BaseEnv 按钮 → BaseEnvProfilePickerDialog 让用户选 ≥2.5.1 live defaults;
        // 依赖按钮 → pip install requirements.txt
        RequirementsFile = "requirements.txt",
    };

    /// <summary>
    /// v1.0.0.x: HivisionIDPhotos (Zeyi-Lin/HivisionIDPhotos)。
    /// AI 身份证 / 护照照片生成 Gradio app ——
    /// 用 CNN 检测人像 + 生成符合规格的标准证件照(支持自定义背景色 / 尺寸 / 美颜)。
    /// GitHub-clone source。Entry: <c>app.py</c>(仓库根目录的 Gradio app 启动脚本),
    /// 通过 <c>--port {port}</c> 设端口(Gradio 标准 CLI);默认 Gradio 端口 7860
    /// (用户可在 Settings 改 {port} 占位)。
    /// </summary>
    public static TemplateConfig HivisionIdPhotos(string projectRoot) => new()
    {
        Name = "HivisionIDPhotos",
        Kind = "HivisionIDPhotos",
        LocalSourceDir = "HivisionIDPhotos",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/Zeyi-Lin/HivisionIDPhotos.git",
        EntryScript = "app.py",
        EntryArgs = "--port {port}",
        ModelsSubdir = "models",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
    };

    // =====================================================================
    // v1.0.0.x (2026-11-28): 6 个 AI 音乐生成模板(用户要求)。
    //
    // 🔴 重要事实(全部 Verified=false,未经项目方端到端验证):
    // 1. 这些是**独立的 AI 音乐应用**,不是 ComfyUI 节点;多数官方启动方式是
    //    console 脚本(uv run acestep / yue2 generate)或 CLI 推理脚本,不是
    //    "python <entry> --port {port}" —— EntryScript/EntryArgs 是按各仓库
    //    Gradio/WebUI 入口尽力填写,用户实际部署前请读 Meta.deploy 说明。
    // 2. Python 版本:ACE-Step v1.5 要 3.11-3.12, YuE(YuE2)要 3.12,本机/
    //    随包 venv 是 3.10 ⇒ 这两个需用户自备 3.11/3.12 + uv,否则无法安装。
    // 3. 显存:8GB(本机 RTX 4060 Laptop)只能跑部分低配模式;YuE2 官方 24GB,
    //    SongGeneration base 10GB;Meta.vram 写明要求。
    // 4. DiffRhythm / DiffRhythm2 / YuE(YuE2)官方仓库**没有 Web UI**
    //    (Gradio 在 TODO),EntryScript 指向的 gradio app 在官方 HF Space /
    //    第三方仓库 —— Meta.webui 标注,避免用户以为点启动就有界面。
    // 5. SongGeneration 官方 tencent-ailab/SongGeneration 已从 GitHub 删除(404),
    //    GitHubRepoUrl 用保留的完整镜像 fork,权重需手动下载(Meta.deploy 说明)。
    //
    // 共同约定:LocalSourceDir = Kind(单层,不加 envTemplates/ 前缀,见类注释);
    // Verified=false(NotDeveloped=true ⇒ CreateEnvDialog 默认过滤,用户在
    // 模板管理页 Edit 后可启用);SourceKind=GitHub(可 Clone/Update)。
    // =====================================================================

    /// <summary>ACE-Step v1 (ace-step/ACE-Step) — 音乐生成基础模型,Gradio UI(app.py)。
    /// Python 3.10+,默认端口 7865,需 CUDA + ffmpeg;Windows 开 torch.compile 要
    /// pip install triton-windows。Verified=false(未实测)。</summary>
    public static TemplateConfig AceStep(string projectRoot) => new()
    {
        Name = "ACE-Step",
        Kind = "ACE-Step",
        LocalSourceDir = "ACE-Step",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/ace-step/ACE-Step.git",
        EntryScript = "app.py",
        EntryArgs = "--port {port} --device_id 0",
        ModelsSubdir = "models",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        RequirementsFile = "requirements.txt",
        Meta = new()
        {
            ["category"] = "音乐生成",
            ["description"] = "ACE-Step v1 — ACE Studio × StepFun 音乐生成基础模型(Gradio WebUI,首启自动下权重)",
            ["author"] = "ace-step (ACE Studio / StepFun)",
            ["repo"] = "https://github.com/ace-step/ACE-Step",
            ["deploy"] = "Python 3.10+;pip install -e .(Windows CUDA 先装 torch cu126);需 ffmpeg;8GB 显存加 --cpu_offload --chunked;官方也提供 console 脚本 acestep --port 7865",
            ["vram"] = "8GB+(cpu_offload), 推荐 16GB",
            ["python"] = "3.10",
            ["webui"] = "app.py (Gradio, 7865)",
        },
    };

    /// <summary>ACE-Step 1.5 (ACE-Step/ACE-Step-1.5) — v1.5 强版,uv + Python 3.11-3.12。
    /// 官方 console 入口 `uv run acestep`(app.py 也在),默认 7860。</summary>
    public static TemplateConfig AceStep15(string projectRoot) => new()
    {
        Name = "ACE-Step-1.5",
        Kind = "ACE-Step-1.5",
        LocalSourceDir = "ACE-Step-1.5",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/ACE-Step/ACE-Step-1.5.git",
        EntryScript = "app.py",
        EntryArgs = "--port {port}",
        ModelsSubdir = "models",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        Meta = new()
        {
            ["category"] = "音乐生成",
            ["description"] = "ACE-Step v1.5 — 新一代音乐基础模型(2B/XL,官方 uv 管理,首启自动下权重)",
            ["author"] = "ACE-Step",
            ["repo"] = "https://github.com/ACE-Step/ACE-Step-1.5",
            ["deploy"] = "⚠ 需 Python 3.11-3.12 + uv(随包 venv 是 3.10,需自备);官方:uv sync && uv run acestep(console 脚本,默认 7860,也可 python app.py --port)。2B 约 4.7GB / XL 约 9GB 权重",
            ["vram"] = "4GB(DiT-only), 推荐 16GB+",
            ["python"] = "3.11-3.12 + uv",
            ["webui"] = "app.py / uv run acestep (Gradio, 7860)",
        },
    };

    /// <summary>SongGeneration (腾讯 AI Lab,LeVo) — 官方仓库已删除(404),用保留的
    /// 完整镜像 fork。权重需手动从 HF 下载 ckpt + third_party + new_prompt.pt。</summary>
    public static TemplateConfig SongGeneration(string projectRoot) => new()
    {
        Name = "SongGeneration",
        Kind = "SongGeneration",
        LocalSourceDir = "SongGeneration",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/6Morpheus6/songgeneration-tencent.git",
        EntryScript = "tools/gradio/app.py",
        EntryArgs = "--server_port {port}",
        ModelsSubdir = "models",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        RequirementsFile = "requirements.txt",
        Meta = new()
        {
            ["category"] = "音乐生成",
            ["description"] = "SongGeneration (LeVo) — 腾讯 AI Lab 多偏好对齐歌曲生成;原官方仓库已从 GitHub 删除,此模板用保留的完整镜像 fork",
            ["author"] = "Tencent AI Lab (镜像 fork: 6Morpheus6)",
            ["repo"] = "https://github.com/tencent-ailab/SongGeneration (已删除); 镜像: https://github.com/6Morpheus6/songgeneration-tencent",
            ["deploy"] = "⚠ 官方 tencent-ailab/SongGeneration 已 404;须手动下载权重:HF lglg666/SongGeneration-Runtime 的 ckpt+third_party 放项目根,new_prompt.pt 放 tools/,再下 ckpt_path 模型;官方 Gradio:sh tools/gradio/run.sh <ckpt_path>(--server_port 可改端口)。Python 3.8.12+,CUDA 11.8+,需 flash-attn",
            ["vram"] = "10GB(base 无参考音) / 16GB(带参考音), large 22-28GB",
            ["python"] = "3.8.12+",
            ["webui"] = "tools/gradio/app.py (需先备权重)",
            ["repo_status"] = "官方已删除;使用镜像 fork",
        },
    };

    /// <summary>DiffRhythm v1 (ASLP-lab/DiffRhythm) — 谛韵,西北工业大学 ASLP。
    /// 官方仓库无 Gradio(WebUI 是 TODO),推理靠 CLI 脚本;依赖系统 espeak-ng。</summary>
    public static TemplateConfig DiffRhythm(string projectRoot) => new()
    {
        Name = "DiffRhythm",
        Kind = "DiffRhythm",
        LocalSourceDir = "DiffRhythm",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/ASLP-lab/DiffRhythm.git",
        EntryScript = "",
        EntryArgs = "",
        ModelsSubdir = "ckpt",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        RequirementsFile = "requirements.txt",
        Meta = new()
        {
            ["category"] = "音乐生成",
            ["description"] = "DiffRhythm (谛韵) v1 — 西北工业大学 ASLP 端到端整首歌曲生成;官方无 Gradio,CLI 推理",
            ["author"] = "ASLP-lab, 西北工业大学",
            ["repo"] = "https://github.com/ASLP-lab/DiffRhythm",
            ["deploy"] = "⚠ 官方无 Web UI(Gradio 在 TODO);推理用 scripts/infer_prompt_ref.bat (Win) / infer_wav_ref.sh (Linux)。需系统 espeak-ng(Windows 装 .msi + 设 PHONEMIZER_ESPEAK_LIBRARY/PATH 环境变量);Python 3.10;权重首启自动下 HF。--chunked 满足 8GB 显存",
            ["vram"] = "8GB(--chunked), 更高需更多",
            ["python"] = "3.10",
            ["webui"] = "无官方 WebUI(CLI 推理)",
        },
    };

    /// <summary>DiffRhythm 2 (ASLP-lab/DiffRhythm2) — block flow matching,v1 升级版。
    /// 同样官方无 Gradio,CLI inference.py;依赖 espeak-ng。</summary>
    public static TemplateConfig DiffRhythm2(string projectRoot) => new()
    {
        Name = "DiffRhythm-2",
        Kind = "DiffRhythm-2",
        LocalSourceDir = "DiffRhythm-2",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/ASLP-lab/DiffRhythm2.git",
        EntryScript = "",
        EntryArgs = "",
        ModelsSubdir = "ckpt",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        RequirementsFile = "requirements.txt",
        Meta = new()
        {
            ["category"] = "音乐生成",
            ["description"] = "DiffRhythm 2 (谛韵 2) — ASLP block flow matching 高保真歌曲生成;官方无 Gradio,CLI 推理",
            ["author"] = "ASLP-lab, 西北工业大学 (× 小米 MiLM Plus)",
            ["repo"] = "https://github.com/ASLP-lab/DiffRhythm2",
            ["deploy"] = "⚠ 官方无 Web UI(Gradio 在 TODO);推理用 inference.py(--input-jsonl 歌词配置 + --repo-id ASLP-lab/DiffRhythm2)。需系统 espeak-ng(Windows .msi + PHONEMIZER_ESPEAK_* 环境变量);权重首启自动下 HF;默认 210s,--steps 16",
            ["vram"] = "8GB+ (未官方标称,依赖参考音与时长)",
            ["python"] = "3.8+",
            ["webui"] = "无官方 WebUI(CLI 推理)",
        },
    };

    /// <summary>YuE (YuE2, multimodal-art-projection/YuE) — 香港科技大学 × M-A-P。
    /// 当前 main 是 YuE2(API 式 Python / yue2 CLI),原 YuE 在 YuE-v1 分支;
    /// 无官方 Gradio(第三方 UI 在别的仓库);Python 3.12 + 24GB(BF16)。</summary>
    public static TemplateConfig YuE(string projectRoot) => new()
    {
        Name = "YuE",
        Kind = "YuE",
        LocalSourceDir = "YuE",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/multimodal-art-projection/YuE.git",
        EntryScript = "",
        EntryArgs = "",
        ModelsSubdir = "models",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        Meta = new()
        {
            ["category"] = "音乐生成",
            ["description"] = "YuE (乐 / YuE2) — 香港科技大学 × M-A-P 团队歌曲生成;当前 main=YuE2(原版在 YuE-v1 分支)",
            ["author"] = "M-A-P / HKUST (multimodal-art-projection)",
            ["repo"] = "https://github.com/multimodal-art-projection/YuE",
            ["deploy"] = "⚠ 需 Python 3.12 + uv(随包 venv 是 3.10,需自备);官方 console:yue2 generate --request examples/song.json(无官方 Gradio,第三方 UI 在别的仓库);权重 m-a-p/YuE2-3B + YuE2-Vae 首用下 HF。本机 8GB 仅实验性 --low-vram",
            ["vram"] = "官方 24GB(BF16);8GB 仅 low_vram 实验性",
            ["python"] = "3.12 + uv",
            ["webui"] = "无官方 WebUI(Python API / yue2 CLI)",
        },
    };
}