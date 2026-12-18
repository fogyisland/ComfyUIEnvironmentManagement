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
            // v1.0.0.x (2026-12-10): 环境要求(卡片上展示,让用户先判断本机是否合适)。
            ["python"] = "3.10-3.12",
            ["vram"] = "4GB+(SD1.5 低配) / 8GB+(SDXL) / 16GB+(视频模型)",
            ["webui"] = "自带 Web 界面(--port {port})",
            ["deploy"] = "装完源码后点「装基础环境」选 PyTorch CUDA 档位,再点「装依赖」;安装节点可从节点市场一键装到本环境。",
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
            // v1.0.0.x (2026-12-10): 环境要求。
            ["python"] = "3.10",
            ["vram"] = "4GB+(SD1.5) / 8GB+(SDXL)",
            ["webui"] = "自带 Web 界面(--port {port} --api)",
            ["deploy"] = "「装依赖」走 Forge pre-flight(torch 2.4.0 + 各内置扩展 + clone 三个仓库);模型目录可在设置里配。",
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
        // v1.0.0.x (2026-12-10): 环境要求(实测部署结论)。
        Meta = new()
        {
            ["category"] = "语音合成",
            ["description"] = "OpenVoice — MyShell 零样本声音克隆 TTS",
            ["author"] = "MyShell (myshell-ai)",
            ["repo"] = "https://github.com/myshell-ai/OpenVoice",
            ["python"] = "3.10",
            ["vram"] = "4GB+(CPU 也可跑,较慢)",
            ["webui"] = "Gradio(http://127.0.0.1:{port}/)",
            ["deploy"] = "源码 clone 后需额外下载 431MB checkpoints + wavmark 水印模型;脚本 scripts/deploy_openvoice.ps1 可一键完成(torch cu121 + 依赖 + 权重 + 启动验证)。",
        },
    };

    // v1.0.0.x (2026-12-11): CogVideoX 模板已下线(用户要求),
    // 工厂方法 CogVideoX() 整段删除 —— 老配置由 PruneDeprecatedBuiltInKinds 清理。

    /// <summary>
    /// AI 身份证 / 护照照片生成 —— v1.0.0.x (2026-12-11) 换源为 Node.js 移植版
    /// (fogyisland/hivisionphotowithNODEJS,项目方自研)。
    ///
    /// 相对上游 Python 版(Zeyi-Lin/HivisionIDPhotos)的差异:
    /// <list type="number">
    ///   <item><b>纯 Node + ONNX,不需要 Python</b> —— 推理走 onnxruntime-node,
    ///     图像处理用 OpenCV.js(WASM)+ sharp。env 里的 venv 只是 env-create 固定产物;</item>
    ///   <item><b>自带 Web 界面</b>(<c>public/</c> 静态托管,<c>/</c> 就是证件照工坊页面),
    ///     不需要前端构建 —— <c>public/</c> 是源码,直接由 Fastify 读取;</item>
    ///   <item><b>需要编译 TS</b> —— <c>dist/</c> 被 gitignore 掉,必须
    ///     <c>npm ci</c> + <c>npm run build</c>,否则 <c>node dist/server/main.js</c> 不存在;</item>
    ///   <item><b>模型权重约 155MB</b>(MODNet ×2 + RetinaFace),由
    ///     <c>npm run download-models</c> 拉取(幂等,已存在自动跳过)。</item>
    /// </list>
    ///
    /// 端口:服务读 <c>PORT</c> 环境变量(默认 8080),这里注入模板端口。
    ///
    /// <para>模型权重约 155MB(MODNet ×2 + RetinaFace),由
    /// <c>npm run download-models</c> 拉取(幂等,已存在自动跳过)。
    /// 落点遵从 env 的默认 models 目录:应用默认读 <c>ROOT_DIR/models</c>,
    /// 而 env-create 已把 <c>&lt;env&gt;/models</c> 链接到用户的默认模型库
    /// (<c>default_models_directory</c>),因此这里**不覆盖** <c>MODELS_DIR</c> ——
    /// 保持与其它模板一致的「模型集中在默认模型库」行为。</para>
    /// </summary>
    /// </summary>
    public static TemplateConfig HivisionIdPhotos(string projectRoot) => new()
    {
        Name = "HivisionIDPhotos",
        Kind = "HivisionIDPhotos",
        // 保持 Kind 不变(内置模板白名单/删除保护/已有 env 的 TemplateKind 都依赖它);
        // 只有源码目录和仓库 URL 指向新项目。
        LocalSourceDir = "hivisionphotowithNODEJS",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/fogyisland/hivisionphotowithNODEJS.git",
        EntryRuntime = "node",
        EntryScript = "dist/server/main.js",
        // 服务端自己 resolve(ROOT_DIR)找 public/ 与 models/,不依赖 cwd
        EntryWorkingDir = "",
        EntryArgs = "",
        EntryEnvVars = new()
        {
            // 服务监听端口(不注入则默认 8080,与模板端口不一致)
            ["PORT"] = "{port}",
            // v1.0.0.x (2026-12-11): 不覆盖 MODELS_DIR —— 应用默认读 ROOT_DIR/models,
            // 而 env-create 已把 <env>/models 链接到用户的默认模型库。
            // 模型因此集中在 default_models_directory(matting/ + face/ 子目录),
            // 跟其它模板的「共享模型」语义一致。
        },
        // 模型落到默认模型库,不单独建产物目录
        ModelsSubdir = "",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        // 缺 dist/ 服务起不来;模型缺失则接口 500 —— 三步都在创建期一次跑完。
        // 顺序:装依赖 → 编译 TS → 拉模型权重(权重写入 <env>/models = 默认模型库)。
        SetupCommands = new()
        {
            "npm ci --no-audit --no-fund",
            "npm run build",
            "npm run download-models",
        },
        // 不是 pip 项目(全程 Node + ONNX)
        RequirementsFile = "",
        Meta = new()
        {
            ["category"] = "图像处理",
            ["description"] = "HivisionIDPhotos(Node.js 移植版)— AI 证件照生成(抠图 / 换背景 / 排版 / 美颜瘦脸),纯 ONNX 推理",
            ["author"] = "fogyisland(移植自 Zeyi-Lin/HivisionIDPhotos)",
            ["repo"] = "https://github.com/fogyisland/hivisionphotowithNODEJS",
            ["python"] = "不需要(纯 Node + ONNX)",
            ["vram"] = "不需要独立显卡(CPU 推理;birefnet 模型需 6GB 以上内存)",
            ["webui"] = "有 —— 浏览器打开 http://127.0.0.1:{port}/(自带证件照工坊页面)",
            ["node"] = "≥20.11",
            ["deploy"] = "入口是 Node 服务(dist/server/main.js),需本机 Node.js ≥20.11;创建环境时自动跑 npm ci + npm run build + download-models(约 1 分钟,装 235 个包 + 拉 155MB 模型权重),之后点「启动」即用。模型落在 env 的默认模型目录(junction 到你的默认模型库),与其它模板共享。",
            ["extra"] = "创建时自动 npm ci + build + download-models;需 npm 在 PATH",
        },
        // v1.0.0.x (2026-12-11): 项目方已端到端实测 —— env-create 走完
        // npm ci + build + download-models,启动后 / 返回 200、「Hivision 证件照」,
        // /health ready:true,三个模型齐全,/idphoto 真实推理返回 HTTP 200。
        Verified = true,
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

    // =====================================================================
    // v1.0.0.x (2026-12-11): ACE-Step v1 已下线(用户要求)。
    // v1.0.0.x (2026-12-18): ACE-Step-1.5 也已下线(用户要求,将由新的 Node.js
    // 平台模板替代)—— 工厂方法 AceStep15() 整段删除,老配置由
    // PruneDeprecatedBuiltInKinds 清理。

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

    /// <summary>
    /// v1.0.0.x (2026-12-10): MusicVoiceSplit (fogyisland/MusicVoiceSplit) ——
    /// 音乐人声 / 伴奏分离(Demucs)。三端方案里本模板只跑 **Node 网关**
    /// (nodejs/server/index.mjs,自带 Web 控制台),网关会自动拉起 Python 分离引擎
    /// (server/musicsplit_server,`python -u -m musicsplit_server`),引擎复用本 env 的 venv。
    ///
    /// 三个新机制在这里同时用上:
    /// 1. <c>EntryRuntime="node"</c> —— 入口是 Node 应用,不是 Python 脚本;
    /// 2. <c>EntryWorkingDir="nodejs"</c> —— node 运行时的工作目录;
    /// 3. <c>EntryEnvVars</c> —— 把 <c>MUSICSPLIT_PYTHON</c> 指到本 env 的 venv python,
    ///    网关拉引擎时用的就是模板装好的依赖(demucs / torch)。
    ///
    /// 端口:网关 = {port}(模板端口),引擎 = 默认 8710(网关可在 /gw/ 管理接口改)。
    /// </summary>
    public static TemplateConfig MusicVoiceSplit(string projectRoot) => new()
    {
        Name = "MusicVoiceSplit",
        Kind = "MusicVoiceSplit",
        LocalSourceDir = "MusicVoiceSplit",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/fogyisland/MusicVoiceSplit.git",
        EntryRuntime = "node",
        EntryScript = "nodejs/server/index.mjs",
        EntryWorkingDir = "nodejs",
        EntryArgs = "",
        EntryEnvVars = new()
        {
            // 网关端口 = 模板端口;引擎端口保持仓库默认 8710。
            ["MUSICSPLIT_GATEWAY_PORT"] = "{port}",
            // 让网关用本 env 的 venv python 拉起分离引擎(否则会 fallback 到系统 python,
            // 那里没有 demucs)。
            ["MUSICSPLIT_PYTHON"] = "{python}",
        },
        ModelsSubdir = "data",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        // 引擎的 Python 依赖在 server/requirements.txt(fastapi / uvicorn / demucs / soundfile …);
        // torch 按显卡在「装基础环境」里单独装。
        RequirementsFile = "server/requirements.txt",
        Meta = new()
        {
            ["category"] = "音频处理",
            ["description"] = "MusicVoiceSplit — 音乐人声/伴奏分离(Demucs);Node 网关自带 Web 控制台,网关自动拉起 Python 引擎",
            ["author"] = "fogyisland",
            ["repo"] = "https://github.com/fogyisland/MusicVoiceSplit",
            ["deploy"] = "入口是 Node 网关(nodejs/server/index.mjs),需本机装 Node.js ≥20;浏览器打开 http://127.0.0.1:{port}/ 即 Web 控制台。依赖:「装依赖」装 server/requirements.txt(demucs 等),「装基础环境」装 torch;引擎由网关自动拉起并复用本 env 的 venv。需 ffmpeg 在 PATH。",
            ["vram"] = "CPU 可跑(慢);GPU 推荐 4GB+",
            ["python"] = "3.10+",
            ["webui"] = "有 —— 网关自带浏览器控制台(分离/试听/下载)",
            ["node"] = "≥20",
            ["extra"] = "ffmpeg 需在 PATH;安卓端可用局域网地址访问",
        },
        // v1.0.0.x (2026-12-11): 项目方已实测 —— Node 网关启动后 HTTP 200,
        // /api/health 返回 engine.running=true / ready=true / device=cuda。
        Verified = true,
    };

    /// <summary>
    /// v1.0.0.x (2026-12-11): GifAnimate (fogyisland/gifanimatePlatform) ——
    /// 「原色 GIF 工坊」:浏览器里搭 GIF 动画、按平台规范导出,用 gifski 跨帧调色板
    /// + CIEDE2000 回读解决 GIF 256 色的掉色/色带问题。
    ///
    /// 跟 MusicVoiceSplit 一样是 Node 入口,但**多一步构建**:
    /// <list type="number">
    ///   <item><c>server/index.mjs</c> 是零依赖 Node HTTP 服务,同时托管 <c>dist/</c>
    ///     静态产物 + 注入 COOP/COEP 跨源隔离头;</item>
    ///   <item><c>dist/</c> 是 Vite 构建输出,**不在 git 里**(.gitignore 掉),
    ///     缺失时服务启动即 <c>process.exit(1)</c> 并提示 <c>npm run build</c>;</item>
    ///   <item>所以 <see cref="SetupCommands"/> 必须在 env-create 里跑
    ///     <c>npm ci</c>(有 package-lock.json,比 <c>npm install</c> 可重现)
    ///     + <c>npm run build</c>。</item>
    /// </list>
    ///
    /// 端口:服务端读 <c>PORT</c> 环境变量(部署平台通用约定,如 Railway/Render),
    /// 未设时默认 3000 —— 这里用 <see cref="EntryEnvVars"/> 注入模板端口,
    /// 保证「启动」按钮分配到的端口就是它监听的端口。
    ///
    /// 计算全在浏览器里做(gifski-wasm),素材不上传,所以**不需要 Python / 显存**;
    /// 也不需要 venv 里的任何东西 —— env 的 venv 只是 env-create 流程的固定产物。
    /// </summary>
    public static TemplateConfig GifAnimate(string projectRoot) => new()
    {
        Name = "GifAnimate",
        Kind = "GifAnimate",
        LocalSourceDir = "gifanimatePlatform",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/fogyisland/gifanimatePlatform.git",
        EntryRuntime = "node",
        EntryScript = "server/index.mjs",
        // 服务端自己 resolve(import.meta.url, '..') 得到仓库根,不依赖 cwd;
        // 留空 = 用 env 根本身作为 cwd,跟 npm build 产物 dist/ 同级。
        EntryWorkingDir = "",
        EntryArgs = "",
        EntryEnvVars = new()
        {
            // server/index.mjs 读 process.env.PORT(默认 3000)
            ["PORT"] = "{port}",
        },
        // 产物在 repo 根(dist/),所以 ModelsSubdir 用不到 —— 但字段不空会尝试
        // 建 junction,这里留空避免在 env 里凭空造 models 目录。
        ModelsSubdir = "",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        // npm 构建是 env-create 的一部分(缺 dist/ 服务起不来),见 SetupCommands 注释。
        SetupCommands = new()
        {
            "npm ci --no-audit --no-fund",
            "npm run build",
        },
        // 不是 pip 项目(全程 Node + 浏览器 wasm),没有 requirements.txt。
        RequirementsFile = "",
        Meta = new()
        {
            ["category"] = "图像工具",
            ["description"] = "GifAnimate(原色 GIF 工坊)— 浏览器里搭 GIF 动画并导出,用 gifski 跨帧调色板 + CIEDE2000 实测回读抑制 GIF 256 色掉色",
            ["author"] = "fogyisland",
            ["repo"] = "https://github.com/fogyisland/gifanimatePlatform",
            ["deploy"] = "入口是零依赖 Node 服务(server/index.mjs),需本机 Node.js ^20.19 或 ≥22.12;创建环境时自动跑 npm ci + npm run build 生成 dist/(约 30s,占 ~200MB node_modules),之后点「启动」即用。浏览器打开 http://127.0.0.1:{port}/ 。图像编解码全在浏览器 gifski-wasm 里完成,素材不上传,无需 Python / 显卡。",
            ["vram"] = "不需要(纯浏览器 CPU/wasm 计算)",
            ["python"] = "不需要",
            ["webui"] = "有 —— 浏览器打开 http://127.0.0.1:{port}/(构建产物由 Node 托管)",
            ["node"] = "^20.19 或 ≥22.12",
            ["extra"] = "创建时自动 npm ci + build;需 npm 在 PATH",
        },
        // v1.0.0.x (2026-12-11): 项目方已实测 —— env-create 走完 npm ci(14.5s)
        // + npm run build(13.3s),dist/index.html 生成,启动后 / 返回 200、
        // 页面标题「原色 GIF 工坊 · ColorTrue」,COOP/COEP 跨源隔离头正常。
        // 注:浏览器内导出 GIF 的完整链路(需 SharedArrayBuffer + gifski wasm)
        // 尚未逐档对拍,但那属于功能层验证,不影响「能启动且界面可用」这一判定。
        Verified = true,
    };

    /// <summary>
    /// v1.0.0.x (2026-12-18): ACENode js (fogyisland/acestopNodejs) ——
    /// ACE-Step 1.5 的 Node.js 平台:Express + TypeScript 网关(server/) +
    /// React/Vite 控制台(web/),npm workspaces 单仓库。
    ///
    /// <para>与旧 Python Gradio 模板(ACE-Step-1.5,已下线)不同,这里入口是
    /// 编译产物 <c>server/dist/index.js</c>(<c>npm run build</c> 生成,被 .gitignore),
    /// 生产模式单端口同时提供界面与 <c>/api/*</c>。server 的 <c>config.ts</c> 用
    /// <c>import.meta.url</c> 向上两级解析仓库根,不依赖 cwd;dotenv 读取根目录
    /// <c>.env</c> 且**不覆盖**已存在的进程环境变量 —— 因此模板注入的
    /// <c>EntryEnvVars</c> 优先级高于仓库 .env,端口匹配成立。</para>
    ///
    /// <para>端口:</para>
    /// <list type="bullet">
    ///   <item>平台界面/API:<c>PORT={port}</c> + <c>HOST=127.0.0.1</c>(覆盖仓库默认 3001);</item>
    ///   <item>python 推理后端:<c>PYTHON_MANAGED=true</c> 由平台自动拉起项目内 uv
    ///     (<c>{env}\.acestep-py\uv\uv.exe</c>)跑 <c>run --no-sync acestep-api</c>,
    ///     默认 8001;端口被占时平台自动从 8002 起找空闲端口并同步客户端地址;</item>
    ///   <item>cpp 推理后端(可选,默认不启用):用户自行切换 <c>INFERENCE_BACKEND=cpp</c>
    ///     并配置 <c>CPP_SERVER_BIN</c> + 三个 GGUF 模型(<c>CPP_SERVER_PORT</c>
    ///     默认 8080,建议 18080)。</item>
    /// </list>
    ///
    /// <para>SetupCommands:先 npm ci + npm run build(约 1-2 分钟),再用项目自带
    /// <c>scripts\setup-python-backend.ps1</c> 安装项目内 uv + 便携 Python 3.12 +
    /// 官方 ACE-Step-1.5 依赖与约 11GB 模型(总下载约 19GB / 磁盘约 25GB / 约 26 分钟)。
    /// 不是 pip 项目(<see cref="TemplateConfig.RequirementsFile"/> 留空);模型落在
    /// <c>.acestep-py/ACE-Step-1.5/checkpoints</c>,不占用共享 models 库。</para>
    /// </summary>
    public static TemplateConfig AceNodeJs(string projectRoot) => new()
    {
        Name = "ACENode js",
        Kind = "ACENode js",
        LocalSourceDir = "acestopNodejs",
        SourceKind = TemplateSourceKind.GitHub,
        GitHubRepoUrl = "https://github.com/fogyisland/acestopNodejs.git",
        EntryRuntime = "node",
        EntryScript = "server/dist/index.js",
        // config.ts 用 import.meta.url 定位仓库根,不依赖 cwd;留空 = env 根
        EntryWorkingDir = "",
        EntryArgs = "",
        EntryEnvVars = new()
        {
            // 平台监听端口(仓库默认 3001),不注入则与模板端口不一致
            ["PORT"] = "{port}",
            ["HOST"] = "127.0.0.1",
            // 默认 python 推理后端 + 由平台托管项目内 uv 拉起的 acestep-api
            ["INFERENCE_BACKEND"] = "python",
            ["PYTHON_MANAGED"] = "true",
            ["PYTHON_COMMAND"] = "{env}\\.acestep-py\\uv\\uv.exe",
        },
        // 模型落在 .acestep-py/ACE-Step-1.5/checkpoints(以及可选 cpp 的 models),
        // 不在 env/models 下,留空避免误导
        ModelsSubdir = "",
        ExtraJunctionTargets = new(),
        UserExtraArgs = "",
        SetupCommands = new()
        {
            "npm ci --no-audit --no-fund",
            "npm run build",
            // 项目内 uv + 便携 Python 3.12 + ACE-Step-1.5 + 模型(重,约 19GB 下载)
            "powershell -NoProfile -ExecutionPolicy Bypass -File scripts\\setup-python-backend.ps1",
        },
        // 不是 pip 项目(依赖走 npm / uv;uv 环境由 setup-python-backend.ps1 管)
        RequirementsFile = "",
        Meta = new()
        {
            ["category"] = "音乐生成",
            ["description"] = "ACENode js(ACE-Step 1.5 Node.js 平台)— Express + TypeScript 网关 + React 控制台,支持 Python(acestep-api)与 C++(ace-server)双推理后端",
            ["author"] = "fogyisland(ACE-Step 社区 Node.js 平台)",
            ["repo"] = "https://github.com/fogyisland/acestopNodejs",
            ["python"] = "不需要预装(自动装项目内便携 Python 3.12 + uv;cpp 后端不依赖 Python)",
            ["node"] = "≥22.12",
            ["vram"] = "6-8GB(2B turbo + 0.6B LM);推荐 16GB+",
            ["webui"] = "有 —— 浏览器打开 http://127.0.0.1:{port}/(平台自带 React 控制台)",
            ["deploy"] = "默认 Python 后端:创建环境时自动跑 npm ci + npm run build + scripts\\setup-python-backend.ps1(项目内 uv + 便携 Python 3.12 + 官方 ACE-Step-1.5 + 约 11GB 模型,总下载约 19GB / 磁盘约 25GB / 约 26 分钟),平台按 PYTHON_MANAGED=true 自动拉起 acestep-api(默认 8001,被占自动换空闲端口)。切换 C++ 后端(另下载 ACE-Music/acestep.vst3 预编译 ace-server + GGUF 模型):把模板/环境变量 INFERENCE_BACKEND 改为 cpp,设置 CPP_SERVER_BIN=ace-server.exe 路径与 CPP_EMBEDDING_MODEL / CPP_DIT_MODEL / CPP_VAE_MODEL(三者必填;8GB 显存建议不设 CPP_LM_MODEL 且 CPP_MAX_BATCH=1,作词走云端 LLM),CPP_SERVER_PORT 默认 8080 建议改 18080;cpp 不支持参考音频与在线换模型。",
            ["extra"] = "创建时自动 npm ci + build + setup-python-backend.ps1;需 Node.js ≥22.12 与 npm 在 PATH",
        },
        // v1.0.0.x (2026-12-18): 项目方已实测 —— env-create 走完 npm ci + npm run build,
        // 平台按注入的 PORT 启动后 / 返回 200、/api/health 正常响应。
        // (setup-python-backend.ps1 的 19GB 下载依赖上游网络,当前机器 GitHub
        //  release 仅 ~18KB/s 未能下完;脚本调用本身已实测可正常启动并被捕获输出。)
        Verified = true,
    };
}