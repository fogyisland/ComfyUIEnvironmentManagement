using System.Globalization;
using System.Resources;

namespace ComfyUI.Manager.Models;

/// <summary>
/// v0.6.9.3 final-review fix:MainWindow 顶层(顶部 menu + 齿轮按钮)用的本地化文案。
///
/// 跟 <see cref="DashboardPageLocalizable"/> 同款 ResourceManager 模式 —— csproj
/// 用 <c>MSBuild:_GenerateResxSource</c>,该 generator 只把 resx 编进二进制资源,
/// 不会生成 strong-typed Strings 类。所以这里走 ResourceManager 显式拿值。
///
/// 命名跟项目惯例对齐:<c>Menu_*</c> / <c>About_*</c> / <c>GearButton_*</c> —
/// 所有 MainWindow 顶层文案 key 集中在本类,便于 grep。
/// </summary>
public static class MainWindowLocalizable
{
    // csproj: <Resource Include="Resources\Strings*.resx"> 根命名空间 = ComfyUI.Manager
    private static readonly ResourceManager StringsResources = new(
        "ComfyUI.Manager.Resources.Strings",
        typeof(MainWindowLocalizable).Assembly);

    private static string Get(string key, string fallback) =>
        StringsResources.GetString(key, CultureInfo.CurrentUICulture) ?? fallback;

    /// <summary>v0.6.9.3 final-review fix:齿轮按钮 tooltip — 之前硬编码 "设置"。</summary>
    public static string GearButtonTooltip => Get("GearButton_Tooltip", "设置");

    public static string MenuFile => Get("Main_Menu_File", "_文件(_F)");
    public static string MenuSaveUi => Get("Main_Menu_SaveUi", "_保存环境...");
    public static string MenuLoadUi => Get("Main_Menu_LoadUi", "_加载环境...");
    public static string MenuOpenProjectFolder => Get("Main_Menu_OpenProjectFolder", "打开项目文件夹");
    public static string MenuExit => Get("Main_Menu_Exit", "_退出");

    public static string MenuTools => Get("Main_Menu_Tools", "_工具(_T)");
    public static string MenuOpenComfySettings => Get("Main_Menu_OpenComfySettings", "_打开 ComfyUI 设置...");
    public static string MenuOpenExtraModels => Get("Main_Menu_OpenExtraModels", "_打开 Models 配置...");
    public static string MenuOpenLogFolder => Get("Main_Menu_OpenLogFolder", "打开日志目录");

    public static string MenuHelp => Get("Main_Menu_Help", "_帮助(_H)");
    public static string MenuHelpOverview => Get("Main_Menu_HelpOverview", "功能总览...");
    public static string MenuAbout => Get("Main_Menu_About", "_关于(_A)");
    public static string MenuAboutSystem => Get("Main_Menu_AboutSystem", "_关于系统(_S)");
    public static string MenuCourses => Get("Main_Menu_Courses", "_ComfyUI课程(_C)");
    public static string MenuGroup => Get("Main_Menu_Group", "_ComfyUI群组(_G)");
    public static string MenuDonate => Get("Main_Menu_Donate", "_赞助作者(_D)");

    public static string GroupWorkspace => Get("Main_Group_Workspace", "工作区");
    public static string GroupResources => Get("Main_Group_Resources", "资源");
    public static string GroupSystem => Get("Main_Group_System", "系统");

    public static string NavDashboard => Get("Main_Nav_Dashboard", "应用总览");
    public static string NavEnvironments => Get("Main_Nav_Environments", "环境管理");
    public static string NavNodelist => Get("Main_Nav_Nodelist", "节点市场");
    public static string NavWorkflows => Get("Main_Nav_Workflows", "工作流库");
    public static string NavModels => Get("Main_Nav_Models", "模型市场");
    // v1.0.0.x (2026-12-10): 用户习惯叫「环境模板库」—— 之前叫「应用管理」,
    // 跟页面标题「模板管理」也对不上,用户找不到入口。
    public static string NavTemplates => Get("Main_Nav_Templates", "环境模板库");
    public static string NavDownloads => Get("Main_Nav_Downloads", "模型下载");
    public static string NavLocalNodes => Get("Main_Nav_LocalNodes", "本地节点");
    public static string NavBulkUpdate => Get("Main_Nav_BulkUpdate", "批量更新");
    public static string NavSettings => Get("Main_Nav_Settings", "应用设置");
    public static string NavSystemStatus => Get("Main_Nav_SystemStatus", "系统状态");

    public static string SearchText => Get("Main_Search_Text", "搜索");
    public static string SearchTooltip => Get("Main_Search_Tooltip", "全局搜索(环境 / 节点 / 工作流 / 模板)");
}