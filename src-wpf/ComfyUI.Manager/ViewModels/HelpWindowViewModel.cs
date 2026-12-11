using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace ComfyUI.Manager.ViewModels;

/// <summary>
/// 「帮助」窗口的 VM —— v1.0.0.x (2026-12-09)。
///
/// 定位:**操作手册**,不是功能清单。
/// 每个功能讲清楚「怎么用」:前置条件 → 操作步骤(编号) → 执行中会看到什么 →
/// 完成后的结果 → 常见问题。左侧按业务域分组,右侧逐条展开说明。
///
/// 每条功能可选带一个 routeKey,提供「前往」按钮直接跳到对应页面,方便边看边做。
/// 路由键约定:
///   - 主页面:section 名(Dashboard / Environments / Nodelist / Workflows / Models /
///     Templates / Downloads / LocalNodes / BulkUpdate / Settings / SystemStatus)
///   - 独立窗口:<c>window:About|Courses|Group|Donate</c>
///   - 菜单命令:<c>cmd:OpenProjectFolder|OpenLogFolder|OpenComfySettingsJson|OpenExtraModelPathsYaml|Spotlight</c>
/// </summary>
public sealed class HelpWindowViewModel : ViewModelBase
{
    public sealed class HelpCategory
    {
        public HelpCategory(string key, string title, string summary)
        {
            Key = key;
            Title = title;
            Summary = summary;
        }

        public string Key { get; }
        public string Title { get; }
        public string Summary { get; }
        public ObservableCollection<HelpGuide> Guides { get; } = new();
        public string CountText => $"{Guides.Count} 项";
    }

    /// <summary>一个功能的完整操作说明。</summary>
    public sealed class HelpGuide
    {
        public HelpGuide(
            string title,
            string purpose,
            IEnumerable<string> steps,
            string? result = null,
            IEnumerable<string>? notes = null,
            string? prerequisite = null,
            string? routeKey = null)
        {
            Title = title;
            Purpose = purpose;
            Prerequisite = prerequisite;
            Steps = new ObservableCollection<string>(steps);
            Result = result;
            Notes = new ObservableCollection<string>(notes ?? Array.Empty<string>());
            RouteKey = routeKey;
        }

        /// <summary>功能名。</summary>
        public string Title { get; }
        /// <summary>这个功能解决什么问题(一句话)。</summary>
        public string Purpose { get; }
        /// <summary>前置条件(可空)。</summary>
        public string? Prerequisite { get; }
        /// <summary>操作步骤,已带序号。</summary>
        public ObservableCollection<string> Steps { get; }
        /// <summary>完成后的结果(可空)。</summary>
        public string? Result { get; }
        /// <summary>注意事项 / 常见问题。</summary>
        public ObservableCollection<string> Notes { get; }
        public string? RouteKey { get; }
        public bool CanOpen => RouteKey is not null;
        public bool HasPrerequisite => !string.IsNullOrWhiteSpace(Prerequisite);
        public bool HasResult => !string.IsNullOrWhiteSpace(Result);
        public bool HasNotes => Notes.Count > 0;
    }

    private readonly Action<string>? _openTarget;

    public HelpWindowViewModel(Action<string>? openTarget = null)
    {
        _openTarget = openTarget;
        Categories = new ObservableCollection<HelpCategory>(BuildCategories());
        SelectedCategory = Categories.Count > 0 ? Categories[0] : null;
        OpenCommand = new RelayCommand(
            p => { if (p is HelpGuide { RouteKey: { } key }) _openTarget?.Invoke(key); },
            p => p is HelpGuide { CanOpen: true });
        CloseCommand = new RelayCommand(_ => Close());
    }

    public string Title => "帮助 · 操作手册";
    public string Subtitle => "每个功能怎么用:前置条件 → 操作步骤 → 结果与注意事项。";
    public ObservableCollection<HelpCategory> Categories { get; }

    private HelpCategory? _selectedCategory;
    public HelpCategory? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetField(ref _selectedCategory, value))
            {
                RaisePropertyChanged(nameof(SelectedGuides));
                RaisePropertyChanged(nameof(SelectedSummary));
            }
        }
    }

    public ObservableCollection<HelpGuide> SelectedGuides =>
        _selectedCategory?.Guides ?? new ObservableCollection<HelpGuide>();

    public string SelectedSummary => _selectedCategory?.Summary ?? "";

    public RelayCommand OpenCommand { get; }
    public RelayCommand CloseCommand { get; }
    public event EventHandler? RequestClose;
    public void Close() => RequestClose?.Invoke(this, EventArgs.Empty);

    private static IReadOnlyList<HelpCategory> BuildCategories()
    {
        var list = new List<HelpCategory>();

        // ==================== 环境 ====================
        var env = new HelpCategory("env", "环境",
            "创建、启动、维护 ComfyUI 运行环境。");
        env.Guides.Add(new HelpGuide(
            "创建环境",
            "新建一个独立的 ComfyUI 环境(独立 venv、独立端口、独立依赖)。",
            new[]
            {
                "1. 左侧「环境管理」→ 右上角「+ 新建环境」。",
                "2. 模板下拉只会列出**源码已下载**的模板;选中后「模板源」自动填充(只读)。",
                "3. 「名称」必填且不能与已有环境重名。",
                "4. 「端口」默认已填(历史最大端口 +1,空库从 8188 起);创建时不会检查端口是否被别的程序占用,冲突要到启动时才报。",
                "5. 「Python 解释器」自动填当前默认;模板要求特定版本时(如 ACE-Step 1.5 要 3.11-3.12),先到设置页下载对应版本。可点「浏览...」自选,或点「应用模板」重新套用默认值。",
                "6. 「备注」选填。",
                "7. 点「创建」。字段与按钮全部禁用,下方出现「创建进度」面板,逐条显示待办 / 进行中 / 完成 / 失败。",
                "8. 可见步骤依次是:校验输入 → 分配端口 → 创建 env 根目录 → 复制模板源码 → 链接 Models 目录 → 创建 venv → 升级 venv 内 pip。",
                "9. 有一个隐藏步骤「安装 wheel 包」会在最后执行(失败会整套回滚),进度面板上看不到它。"
            },
            result: "对话框关闭,环境列表新增一行,状态「已停止」;Forge 模板还会额外弹提示问是否去配模型目录。",
            notes: new[]
            {
                "常见失败:环境名重复 / 模板源码目录不存在 / 目标路径非空 / 没配「虚拟环境目录」/ Python 解释器不存在。",
                "失败会回滚并删掉整个 env 目录,不留半成品。"
            },
            prerequisite: "已在「环境模板库」下载好模板源码;已配置「虚拟环境目录」;有可用的 Python 解释器。",
            routeKey: "Environments"));

        env.Guides.Add(new HelpGuide(
            "启动 / 停止环境",
            "把环境跑起来(启动 ComfyUI 服务),或用完关掉释放显存。",
            new[]
            {
                "1. 「环境管理」找到目标环境,点该行「启动」。",
                "2. 列表下方出现「启动状态」面板,三阶段:激活本地环境 → 在环境中启用 → 完成,下面是实时日志。",
                "3. 启动前会检查:端口是否被占用(占用直接失败)、基础环境是否已装(未装时按钮禁用,失败状态例外)。",
                "4. 进程起来后等就绪:端口能连上,或日志出现 `To see the GUI go to` / `Uvicorn running on` 等标志。",
                "5. 就绪后阶段走到「完成」,状态变「运行中」,可用「浏览器打开」访问 http://127.0.0.1:<端口>。",
                "6. 停止:点「停止」,先优雅关闭,3 秒内没退就强杀整棵进程树。"
            },
            result: "环境状态「运行中」,日志写入 Logs/env/<环境名>/<日期>.log。",
            notes: new[]
            {
                "首次启动要编译 kernel / 加载大模型,可能几分钟。超时阈值在「应用设置 → ComfyUI 启动就绪超时」(默认 600 秒)。",
                "启动面板不会自动关;关掉后可用行内 ⌨ 按钮再打开同一份日志。",
                "端口冲突、入口脚本缺失、模板已被删除都会给出明确红字原因。"
            },
            routeKey: "Environments"));

        env.Guides.Add(new HelpGuide(
            "安装依赖 / 基础环境",
            "为环境装上 ComfyUI 运行所需的 pip 依赖,以及 PyTorch 等基础环境。",
            new[]
            {
                "【装依赖】1. 点行内「装依赖」。",
                "2. 程序按优先级找 requirements.txt(ComfyUI 源码目录 → env/ComfyUI → env 根 → 模板指定文件),自动**过滤掉 torch 系行**(torch 交给基础环境)。",
                "3. 用该 env 的 venv python 执行 pip install;底部「装依赖状态」面板显示进度。",
                "4. 成功后还会自动装 ComfyUI Manager 和设置里勾选的常用节点(失败只警告)。",
                "5. 完成后按钮变「卸依赖」,2 秒后面板自动收起。",
                "【装基础环境】1. 点行内「安装基础环境」,弹「选择基础环境组合」。",
                "2. 先选 torch 版本(CUDA 档位列表会给出推荐/备选),再点「确定」。",
                "3. 弹「基础环境部署」进度窗:整体进度条 + 当前 env 进度 + 日志尾部,运行中可点「取消」。",
                "4. 装的是 torch / torchvision / torchaudio(可选 xformers),按 CUDA 版本走对应 pytorch.org 索引。",
                "5. Forge 模板不弹对话框,直接在列表下方跑 0-5 全套预置流程。"
            },
            result: "环境可以正常导入节点与模型;行内会显示探测到的 torch 版本(如 torch 2.5.1+cu121)。",
            notes: new[]
            {
                "卸载基础环境只清数据库标记,不动 venv 和已装文件,可重新部署。",
                "卸载前必须先停止环境。",
                "同一环境同时只能跑一个长操作(所有按钮互斥变灰)。",
                "pip 镜像源在「应用设置」里配置,装不动时换源。"
            },
            routeKey: "Environments"));

        env.Guides.Add(new HelpGuide(
            "扫描导入已有环境",
            "把硬盘上已有的 ComfyUI 目录纳入管理,不用重新创建。",
            new[]
            {
                "1. 「环境管理」右上角点「扫描」。",
                "2. 选择要扫描的目录。",
                "3. 程序识别带标记的 ComfyUI 环境并导入列表。",
                "4. 导入后同样可以启动 / 装依赖。"
            },
            result: "已有环境出现在列表中。",
            routeKey: "Environments"));

        // ==================== 节点 ====================
        var node = new HelpCategory("node", "节点",
            "找节点、装节点、管理本地节点源码。");
        node.Guides.Add(new HelpGuide(
            "从节点市场安装节点",
            "把 ComfyUI 社区节点装进指定环境的 custom_nodes。",
            new[]
            {
                "1. 左侧「节点市场」,等目录加载完(顶部显示仓库数,如 6241 / 6241)。",
                "2. 左侧列表点选某个仓库,右侧显示详情(版本、说明、原始 JSON 可展开)。",
                "3. 点详情上方「📥 一键安装」,弹出「选择环境」对话框。",
                "4. 选目标环境 → 确定。顶部状态栏显示 `正在安装 author/repo → env...`。",
                "5. 第一步 git clone 到 `<env>/custom_nodes/<repo>`(有 tag 会自动 checkout)。",
                "6. 第二步用该 env 的 venv python 执行 `pip install -r requirements.txt`(自动过滤 torch 行)。",
                "7. 完成后状态栏显示 `安装完成: ... (已装 N 个包, sha=xxxxxxxx)`。"
            },
            result: "节点出现在该环境的 custom_nodes,并登记进节点列表;重启环境后可在 ComfyUI 里使用。",
            notes: new[]
            {
                "目标目录已存在会直接失败,不会覆盖。",
                "pip 失败会弹框问是否回滚:选「否」保留目录,可手动进去跑 pip 修复。",
                "「💾 下载到本地」是另一条路 —— 只把源码存到本地节点目录,不装进环境,别混淆。"
            },
            prerequisite: "已有一个可用的环境(没环境时会提示先创建)。",
            routeKey: "Nodelist"));

        node.Guides.Add(new HelpGuide(
            "管理本地节点",
            "查看已下载的节点源码,复制到某个环境或删除。",
            new[]
            {
                "1. 左侧「本地节点」。",
                "2. 列表显示已下载的节点源码及其 URL。",
                "3. 点「复制到 env」选择目标环境,把源码复制进 custom_nodes。",
                "4. 点「删除」移除本地源码。",
                "5. 「刷新」重新扫描本地目录。"
            },
            result: "节点源码在目标环境的 custom_nodes 中可用。",
            routeKey: "LocalNodes"));

        // ==================== 资源 ====================
        var res = new HelpCategory("res", "资源",
            "模板、模型下载。");
        res.Guides.Add(new HelpGuide(
            "下载 / 更新模板源码",
            "把模板对应的上游仓库 clone 到本地,供创建环境使用。",
            new[]
            {
                "1. 左侧「环境模板库」。",
                "2. 找到目标模板卡片,点右下角「下载与更新」。",
                "3. 目标目录不存在 → `git clone --depth=1`;已存在 → 先清空再 clone(等价重新拉取)。",
                "4. 底部弹出 Console,逐行显示 `[src] $ git clone ...`、走的代理、耗时与体积。",
                "5. 成功后卡片刷新,可正常用于创建环境。",
                "6. 只想同步代码时用「更新源码」——注意它要求目录已存在,首次请用「下载与更新」。"
            },
            result: "模板源码落在模板库目录;卡片状态更新。",
            notes: new[]
            {
                "「已验证可运行」表示项目方实测通过;「未验证」是需要自己确认的模板。",
                "整个操作没有忙碌锁,可以同时点多个模板(Console 用 [Kind] 前缀区分)。",
                "git clone 超时 5 分钟;失败原因在 Console 里(exit code + stderr 首行)。"
            },
            routeKey: "Templates"));

        res.Guides.Add(new HelpGuide(
            "下载模型",
            "把模型下载到全局 Models 目录,并按 env 链接。",
            new[]
            {
                "1. 左侧「模型下载」。",
                "2. 在输入框粘贴内容,或点「📋 读入剪贴板」(只把文本填进框,不解析)。粘贴后下方会显示格式识别预览。",
                "3. 点「🔍 分析」才真正解析。支持:单行 URL(CivitAI 模型页/下载直链、HF 仓库/直链、JSON)、双行「标题+URL」、三行「类型+名称+URL」、多行纯 URL。",
                "4. 解析出模型后出现候选卡片与版本列表。",
                "5. 点某个版本的「📥」,弹「下载配置」对话框:选目标子目录(按类型自动变)、文件名,预览完整路径。",
                "6. 选「加入队列」或「立即下载」→ 确定入队。",
                "7. 队列分三个页签:下载中(进度/速度/ETA + 暂停/继续/取消)、已完成(打开文件夹)、失败(原因 + 重试)。"
            },
            result: "文件落在 <全局 Models 目录>/<子目录>/<文件名>;环境启动时通过 models 链接自动可见。",
            notes: new[]
            {
                "需先在「应用设置」配好「全局默认 Models 目录」,否则拼路径失败。",
                "CivitAI 受限模型要在设置里配 API Key。",
                "并发上限在设置里改(1-4,默认 2)。",
                "队列持久化在 config/downloads.json,重开程序会恢复;上次正在下的会重置为排队。"
            },
            routeKey: "Downloads"));

        res.Guides.Add(new HelpGuide(
            "浏览模型市场",
            "按站点、类型、基础模型筛选并批量下载模型。",
            new[]
            {
                "1. 左侧「模型市场」。",
                "2. 顶部切换数据源(CivitAI / HuggingFace / ModelScope)。",
                "3. 用类型、基础模型、排序、时间窗、NSFW 开关缩小范围。",
                "4. 勾选卡片上的版本,点「下载选中」。",
                "5. 下载进入统一队列,可在「模型下载」页查看。"
            },
            result: "选中的模型版本加入下载队列。",
            routeKey: "Models"));

        res.Guides.Add(new HelpGuide(
            "批量更新",
            "对多个环境一次性执行 git 更新(只 pull,不跑 pip)。",
            new[]
            {
                "1. 左侧「批量更新」(只列出 ComfyUI 模板环境)。",
                "2. 左栏勾选要处理的环境(默认全选);建议先停止运行中的环境,运行中的会在顶部给红色警告。",
                "3. 中栏自动列出更新项:每个环境贡献「基础环境」和「ComfyUI-Manager」两条,外加已装节点;默认全选。",
                "4. 顶部可「全选/反选」;点「开始」执行。",
                "5. 右栏表格逐行显示 pending → 执行中(带进度)→ 成功/跳过/失败,底部 Console 有详细日志。",
                "6. 跑完显示统计:完成 N / 成功 N / 跳过 N / 失败 N;运行中可点「取消」。"
            },
            result: "所选目录都执行了 `git pull --ff-only`。",
            notes: new[]
            {
                "只做 git pull,**不装依赖**;更新完通常要重新「装依赖」并重启环境。",
                "每项 30 秒超时;跳过原因包括:目录不存在、节点未注册、Manager 未安装等。",
                "完整日志另存 Logs/bulk-update-<id>.log。"
            },
            routeKey: "BulkUpdate"));

        // ==================== 设置与系统 ====================
        var sys = new HelpCategory("sys", "设置与系统",
            "全局配置、Python 解释器、MCP 与系统信息。");
        sys.Guides.Add(new HelpGuide(
            "配置应用设置",
            "调整语言、超时、目录、代理、git 路径等全局选项。",
            new[]
            {
                "1. 左侧「应用设置」(或右上角齿轮)。",
                "2. 「基础」:语言、Catalog 缓存 TTL、ComfyUI 启动超时、界面语言、全局 Models 目录、日志目录。",
                "3. 「MCP」:开关、监听端口、访问令牌、客户端配置 JSON。",
                "4. 「Python 解释器」:管理多个解释器,选一个作为新建环境的默认。",
                "5. 「Python 版本下载」:下载 3.11 / 3.12 / 3.13 到 PythonEnv/<版本>。",
                "6. 「环境 / 工具」:git 路径、代理、额外路径。",
                "7. 改完点右上「保存」;不想留改动点「放弃」。"
            },
            result: "设置写入 config/settings.inf,部分项需重启生效(界面会提示)。",
            notes: new[]
            {
                "带 ⚠ 标记的字段表示尚未保存。",
                "审计类设置(如代理)保存后立即生效。"
            },
            routeKey: "Settings"));

        sys.Guides.Add(new HelpGuide(
            "下载 Python 版本",
            "为需要特定 Python 版本的模板准备解释器。",
            new[]
            {
                "1. 「应用设置」→ 滚到「Python 版本下载」。",
                "2. 列表固定 4 行:3.10 / 3.11 / 3.12 / 3.13,右侧显示「未下载」或「✓ 已下载」+「下载」按钮。",
                "3. 点某版本「下载」,顶部会出现「取消下载」按钮(下载期间可用)。",
                "4. 状态行会依次显示:从哪个镜像下载安装器 → 安装到 PythonEnv/<版本> → 完成。",
                "5. 安装器依次尝试 python.org / 阿里云 / 华为云 / 清华镜像,小于 10MB 视为不完整自动换源。",
                "6. 静默安装到 PythonEnv/<版本>(不改系统 PATH、不需要管理员)。",
                "7. 成功后自动登记为解释器条目 `python-<版本>`,并设为当前默认。"
            },
            result: "PythonEnv/<版本> 下有一套完整 Python(含 ensurepip),可直接用来建 venv。",
            notes: new[]
            {
                "下载的是官方完整版(约 150MB),不是精简 embeddable 版 —— 后者没有 ensurepip,不能建 venv。",
                "PythonEnv 不入库;换机器要重新下载。",
                "同名解释器已存在时不会覆盖你改过的路径。"
            },
            routeKey: "Settings"));

        sys.Guides.Add(new HelpGuide(
            "启用 MCP 服务",
            "让 AI 客户端(Claude / Cursor 等)通过 MCP 协议访问本工具。",
            new[]
            {
                "1. 「应用设置」→「MCP」段。",
                "2. 勾选「启用 MCP 服务」。开关与端口**立即生效并落盘**,不用点保存。",
                "3. 端口不合法(不在 1024-65535)会被忽略并提示;令牌为空会自动生成 64 位 hex。",
                "4. 「监听端口」默认 17890,改端口并在框外失焦后生效,已启用时会自动重建 server。",
                "5. 「服务地址」固定为 http://127.0.0.1:<端口>/mcp。",
                "6. 点「复制配置 JSON」,粘贴到 AI 客户端的 MCP 配置里(里面含真 token)。",
                "7. 界面上的「访问令牌」是掩码,需要真值请用「复制访问令牌」。"
            },
            result: "AI 客户端可调用本工具的环境 / 节点 / 模型等能力。",
            notes: new[]
            {
                "只监听 127.0.0.1,不对外网开放;请求必须带 Authorization: Bearer <token>。",
                "启动失败会自动把开关回滚为关闭,并在状态行显示原因。",
                "程序下次启动会自动恢复启用状态;退出时最多等 5 秒停服务。"
            },
            routeKey: "Settings"));

        sys.Guides.Add(new HelpGuide(
            "查看系统状态",
            "了解本机硬件与推荐的 PyTorch 版本。",
            new[]
            {
                "1. 左侧「系统状态」。",
                "2. 页面列出操作系统、CPU、内存、磁盘、GPU、CUDA 版本。",
                "3. 底部给出推荐的 PyTorch CUDA 档位(推荐 / 备选)。",
                "4. 装基础环境时按这个档位选。"
            },
            result: "据此选择匹配显存与驱动的 PyTorch 版本。",
            routeKey: "SystemStatus"));

        // ==================== 工具 ====================
        var tools = new HelpCategory("tools", "工具与快捷入口",
            "常用文件、搜索与关于。");
        tools.Guides.Add(new HelpGuide(
            "全局搜索",
            "跨环境 / 节点 / 设置章节 / 命令快速定位并跳转。",
            new[]
            {
                "1. 任意页面按 Ctrl+K,弹出居中搜索面板(焦点自动进入输入框)。",
                "2. 首次打开会显示「正在建立索引…」,建好后后续即时返回。",
                "3. 输入关键词,结果按匹配度排序(精确 > 前缀 > 子串 > 子序列)。",
                "4. ↑ / ↓ 选择(到头会循环到另一端),回车执行当前项。",
                "5. Esc 或点遮罩关闭;点面板内部不会关。"
            },
            result: "环境 → 切到环境管理并选中;节点 → 切到节点市场;设置章节 → 切到设置并滚动到锚点;命令 → 直接执行。",
            notes: new[]
            {
                "当前可搜 4 类:环境、节点、设置章节、命令(不含工作流与模板实体)。",
                "节点搜到后只跳到节点市场页,不会定位到具体那一行。"
            },
            routeKey: "cmd:Spotlight"));

        tools.Guides.Add(new HelpGuide(
            "打开项目文件与目录",
            "快速定位到配置文件、日志与项目根目录。",
            new[]
            {
                "1. 「文件」菜单 →「打开项目文件夹」:打开项目根目录。",
                "2. 「工具」菜单 →「打开日志目录」:打开运行日志。",
                "3. 「工具」菜单 →「打开 ComfyUI 设置」:编辑 comfy.settings.json。",
                "4. 「工具」菜单 →「打开 Models 配置」:编辑 extra_model_paths.yaml。"
            },
            result: "对应的文件夹或配置文件在系统默认程序中打开。",
            routeKey: "cmd:OpenLogFolder"));

        tools.Guides.Add(new HelpGuide(
            "保存 / 加载界面环境",
            "把窗口与侧栏布局导出,或从别的机器导入。",
            new[]
            {
                "1. 「文件」菜单 →「保存环境...」,选一个 JSON 路径保存。",
                "2. 「文件」菜单 →「加载环境...」,选之前保存的 JSON 恢复。",
                "3. 内容包含窗口尺寸、位置、侧栏宽度、上次停留页面。"
            },
            result: "界面布局随 JSON 迁移。",
            notes: new[] { "退出时也会自动把当前布局写回 config/ui-preferences.inf。" }));

        tools.Guides.Add(new HelpGuide(
            "查看关于与赞助",
            "版本信息、课程、交流群与赞助入口。",
            new[]
            {
                "1. 「关于」菜单 →「关于系统」:版本、作者、仓库、问题反馈。",
                "2. 「关于」菜单 →「ComfyUI 课程」:作者主讲的课程列表。",
                "3. 「关于」菜单 →「ComfyUI 群组」:扫码加群。",
                "4. 「关于」菜单 →「赞助作者」:扫码支持。"
            },
            result: "弹出对应窗口。",
            routeKey: "window:About"));

        list.Add(env);
        list.Add(node);
        list.Add(res);
        list.Add(sys);
        list.Add(tools);
        return list;
    }
}

/// <summary>帮助页「前往」按钮的路由键前缀约定。</summary>
public static class HelpRouteTarget
{
    public const string WindowPrefix = "window:";
    public const string CommandPrefix = "cmd:";
}
