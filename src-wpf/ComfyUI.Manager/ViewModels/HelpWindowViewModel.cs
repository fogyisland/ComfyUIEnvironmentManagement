using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace ComfyUI.Manager.ViewModels;

/// <summary>
/// 「帮助」窗口的 VM —— v1.0.0.x (2026-12-09)。
///
/// 布局:左侧功能域导航,右侧该功能域下的**全部功能**卡片。
/// 每条功能带一个「打开 / 操作」按钮,直接跳到对应页面或执行对应命令 ——
/// 帮助页不是说明书,而是可操作的功能索引。
///
/// 路由键约定:
///   - 主页面:section 名(Dashboard / Environments / Nodelist / Workflows / Models /
///     Templates / Downloads / LocalNodes / BulkUpdate / Settings / SystemStatus)
///   - 独立窗口:<c>window:About|Courses|Group|Donate</c>
///   - 菜单命令:<c>cmd:OpenProjectFolder|OpenLogFolder|OpenComfySettingsJson|OpenExtraModelPathsYaml</c>
///   - 全局搜索:<c>cmd:Spotlight</c>
/// 未知 key 静默忽略(帮助数据与代码不同步时不应崩)。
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
        public ObservableCollection<HelpItem> Items { get; } = new();
        public string CountText => $"{Items.Count} 项";
    }

    public sealed class HelpItem
    {
        public HelpItem(
            string title,
            string description,
            string? routeKey = null,
            string? shortcut = null,
            string actionText = "打开")
        {
            Title = title;
            Description = description;
            RouteKey = routeKey;
            Shortcut = shortcut;
            ActionText = actionText;
        }

        public string Title { get; }
        public string Description { get; }
        public string? RouteKey { get; }
        public string? Shortcut { get; }
        public string ActionText { get; }
        public bool CanOpen => RouteKey is not null;
    }

    private readonly Action<string>? _openTarget;

    public HelpWindowViewModel(Action<string>? openTarget = null)
    {
        _openTarget = openTarget;
        Categories = new ObservableCollection<HelpCategory>(BuildCategories());
        SelectedCategory = Categories.Count > 0 ? Categories[0] : null;
        OpenCommand = new RelayCommand(
            p => { if (p is HelpItem { RouteKey: { } key }) _openTarget?.Invoke(key); },
            p => p is HelpItem { CanOpen: true });
        CloseCommand = new RelayCommand(_ => Close());
    }

    public string Title => "帮助 · 功能总览";
    public string Subtitle => "软件全部功能按业务域分组;点「打开」直接跳转,点即可用的快捷入口。";
    public ObservableCollection<HelpCategory> Categories { get; }

    private HelpCategory? _selectedCategory;
    public HelpCategory? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetField(ref _selectedCategory, value))
            {
                RaisePropertyChanged(nameof(SelectedItems));
                RaisePropertyChanged(nameof(SelectedSummary));
            }
        }
    }

    public ObservableCollection<HelpItem> SelectedItems =>
        _selectedCategory?.Items ?? new ObservableCollection<HelpItem>();

    public string SelectedSummary => _selectedCategory?.Summary ?? "";

    public RelayCommand OpenCommand { get; }
    public RelayCommand CloseCommand { get; }
    public event EventHandler? RequestClose;
    public void Close() => RequestClose?.Invoke(this, EventArgs.Empty);

    private static IReadOnlyList<HelpCategory> BuildCategories()
    {
        var list = new List<HelpCategory>();

        // ============ 工作区 ============
        var work = new HelpCategory("workspace", "工作区",
            "主流程:总览、环境、节点、工作流与模型。");
        work.Items.Add(new HelpItem("应用总览",
            "环境统计(运行/停止/未装/总数)、本地资源计数(节点/模型/工作流)、最近操作日志、最新版本与更新说明。右上「刷新」重新拉取快照。",
            "Dashboard"));
        work.Items.Add(new HelpItem("环境管理",
            "创建独立 ComfyUI 环境(独立 venv + 独立端口)。行内操作:启动/停止、打开日志、安装节点、安装依赖、卸载基础环境、卸载依赖、报告组件信息、浏览器打开、打开 venv 目录、切换 ComfyUI Manager、装本地常用节点、节点管理、更新模板、扫描导入已有环境、删除。",
            "Environments"));
        work.Items.Add(new HelpItem("节点市场",
            "浏览 6000+ 节点仓库。搜索、分页(首页/上页/下页/末页)、重新下载目录、增量入库到本地库、一键安装到指定环境、浏览器打开仓库、复制链接、下载到本地节点目录、查看原始 JSON。",
            "Nodelist"));
        work.Items.Add(new HelpItem("工作流库",
            "聚合多来源工作流(CommunityJson / CivitAI / OpenArt)。来源筛选、排序(最新/下载量/名称)、搜索、全选、批量下载、单条下载、打开目录、重试 JSON 预览、清空控制台。",
            "Workflows"));
        work.Items.Add(new HelpItem("模型市场",
            "按站点浏览模型(CivitAI / HuggingFace / ModelScope)。类型筛选(Checkpoint/LoRA/VAE/Controlnet/…)、基础模型筛选、排序、时间窗、NSFW 开关、搜索、勾选批量下载、分页、清空控制台。",
            "Models"));

        // ============ 资源 ============
        var res = new HelpCategory("resources", "资源",
            "模板、模型下载队列与本地文件。");
        res.Items.Add(new HelpItem("模板管理",
            "查看全部环境模板(ComfyUI / Forge / OpenVoice / HunyuanVideo / CogVideoX / HivisionIDPhotos / 6 个 AI 音乐模板等)。添加自定义模板、下载与更新源码、更新源、编辑模板、删除自定义模板。「已验证可运行」为项目方实测通过的模板。",
            "Templates"));
        res.Items.Add(new HelpItem("模型下载",
            "从剪贴板读入 CivitAI 链接或 JSON 再解析入库;下载队列支持暂停/继续/取消、打开文件、打开目录、重新下载;分「下载中 / 已完成 / 失败」三态。",
            "Downloads"));
        res.Items.Add(new HelpItem("本地节点",
            "管理已下载到本地的节点源码。刷新列表、复制到指定 env、删除节点。",
            "LocalNodes"));
        res.Items.Add(new HelpItem("批量更新",
            "批量更新多个环境:左栏选环境、中栏选更新项、右栏执行;全选/反选环境与更新项、开始、取消。仅列出 ComfyUI 模板环境。",
            "BulkUpdate"));

        // ============ 设置与系统 ============
        var sys = new HelpCategory("system", "设置与系统",
            "全局配置、运行状态与环境诊断。");
        sys.Items.Add(new HelpItem("应用设置",
            "基础(语言 / Catalog 缓存 TTL / ComfyUI 启动超时 / 界面语言 / 外部冲突 API URL / 全局 Models 目录 / 日志目录)、MCP 服务(端口 / 地址 / 访问令牌 / 客户端配置 JSON)、Python 解释器管理、Python 版本下载、环境与工具(git 路径 / 代理)、查询源与下载源管理、常用节点、额外路径。支持保存 / 放弃 / 检查更新。",
            "Settings"));
        sys.Items.Add(new HelpItem("系统状态",
            "查看操作系统、CPU、内存、磁盘分区、GPU、CUDA 版本,并给出推荐的 PyTorch CUDA 版本档位。",
            "SystemStatus"));
        sys.Items.Add(new HelpItem("全局搜索",
            "跨环境 / 节点 / 工作流 / 模板的快速搜索,输入关键词回车直接跳转。任何页面都可唤出。",
            "cmd:Spotlight",
            "Ctrl+K"));

        // ============ 工具与窗口 ============
        var tools = new HelpCategory("tools", "工具与窗口",
            "项目文件、独立窗口与关于信息。");
        tools.Items.Add(new HelpItem("打开项目文件夹",
            "在资源管理器中打开当前项目根目录。", "cmd:OpenProjectFolder"));
        tools.Items.Add(new HelpItem("打开日志目录",
            "打开运行日志目录,排查启动/安装失败。", "cmd:OpenLogFolder"));
        tools.Items.Add(new HelpItem("打开 ComfyUI 设置",
            "打开 comfy.settings.json(ComfyUI 用户级设置)。", "cmd:OpenComfySettingsJson"));
        tools.Items.Add(new HelpItem("打开 Models 配置",
            "打开 extra_model_paths.yaml(ComfyUI 额外模型路径)。", "cmd:OpenExtraModelPathsYaml"));
        tools.Items.Add(new HelpItem("保存 / 加载界面环境",
            "把当前窗口尺寸、侧栏宽度、上次页面等 UI 偏好导出为 JSON,或从 JSON 恢复。",
            null, "文件菜单"));
        tools.Items.Add(new HelpItem("关于系统",
            "版本、作者、仓库地址与问题反馈入口。", "window:About"));
        tools.Items.Add(new HelpItem("ComfyUI 课程",
            "作者主讲的 ComfyUI 系列课程列表。", "window:Courses"));
        tools.Items.Add(new HelpItem("ComfyUI 群组",
            "扫码加入 ComfyUI 交流群。", "window:Group"));
        tools.Items.Add(new HelpItem("赞助作者",
            "扫码支持作者持续维护本项目。", "window:Donate"));

        list.Add(work);
        list.Add(res);
        list.Add(sys);
        list.Add(tools);
        return list;
    }
}

/// <summary>帮助页「打开」按钮的路由键前缀约定。</summary>
public static class HelpRouteTarget
{
    public const string WindowPrefix = "window:";
    public const string CommandPrefix = "cmd:";
}
