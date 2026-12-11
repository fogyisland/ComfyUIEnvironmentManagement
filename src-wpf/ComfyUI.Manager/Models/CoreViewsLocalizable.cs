using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Models;

/// <summary>
/// 系统状态、应用管理、环境管理等核心视图的本地化文案集中入口。
/// </summary>
public static class CoreViewsLocalizable
{
    private static string Get(string key, string fallback) => LocalizationService.GetString(key, fallback);

    // SystemStatusView
    public static string SysStatusTitle => Get("SysStatus_Title", "系统状态");
    public static string SysStatusRefresh => Get("SysStatus_Refresh", "刷新");
    public static string SysStatusLoading => Get("SysStatus_Loading", "加载中...");
    public static string SysStatusOs => Get("SysStatus_Os", "操作系统");
    public static string SysStatusMemory => Get("SysStatus_Memory", "内存");
    public static string SysStatusDisks => Get("SysStatus_Disks", "磁盘");
    public static string SysStatusGpuNotFound => Get("SysStatus_GpuNotFound", "未检测到 Nvidia GPU(需要 nvidia-smi 在 PATH)");
    public static string SysStatusCudaRecommend => Get("SysStatus_CudaRecommend", "建议安装的基础环境");
    public static string SysStatusRecommended => Get("SysStatus_Recommended", "推荐");
    public static string SysStatusAlternative => Get("SysStatus_Alternative", "备选");

    // TemplateManagementView
    public static string AppMgmtTitle => Get("AppMgmt_Title", "环境模板库");
    public static string AppMgmtAdd => Get("AppMgmt_Add", "+ 添加模板");
    public static string AppMgmtEmptyTitle => Get("AppMgmt_EmptyTitle", "还没有任何应用模板");
    public static string AppMgmtEmptyHint => Get("AppMgmt_EmptyHint", "点击右上角「+ 添加模板」添加本地或 GitHub 模板");
    public static string AppMgmtDownloadOrUpdate => Get("AppMgmt_DownloadOrUpdate", "下载与更新");
    public static string AppMgmtUpdateSource => Get("AppMgmt_UpdateSource", "更新源码");
    public static string AppMgmtEdit => Get("AppMgmt_Edit", "编辑");
    public static string AppMgmtDelete => Get("AppMgmt_Delete", "删除");

    // EnvironmentListView
    public static string EnvListTitle => Get("EnvList_Title", "环境管理");
    public static string EnvListOnlyRunning => Get("EnvList_OnlyRunning", "仅运行中");
    public static string EnvListRefresh => Get("EnvList_Refresh", "刷新");
    public static string EnvListCreate => Get("EnvList_Create", "+ 新建环境");
    public static string EnvListEmptyTitle => Get("EnvList_EmptyTitle", "还没有任何环境");
    public static string EnvListEmptyHint => Get("EnvList_EmptyHint", "点右上角「+ 新建环境」开始");
}
