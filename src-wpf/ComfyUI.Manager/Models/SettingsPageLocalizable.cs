using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Models;

/// <summary>
/// 设置页本地化文案集中入口，基于 <see cref="LocalizationService"/> 读取 Strings.resx / Strings.en-US.resx。
/// </summary>
public static class SettingsPageLocalizable
{
    private static string Get(string key, string fallback) => LocalizationService.GetString(key, fallback);

    public static string Title => Get("SettingsPage_设置", "设置");
    public static string Discard => Get("SettingsPage_放弃", "↩ 放弃");
    public static string Save => Get("SettingsPage_保存", "💾 保存");
    public static string Directory => Get("SettingsPage_目录", "目录");

    public static string SectionGeneral => Get("SettingsPage_Section_General", "基础");
    public static string SectionMcp => Get("SettingsPage_Section_Mcp", "MCP 服务");
    public static string SectionDownloads => Get("SettingsPage_Section_Downloads", "下载并发");
    public static string SectionNodelistDirectory => Get("SettingsPage_Section_NodelistDirectory", "节点列表目录");
    public static string SectionForgePaths => Get("SettingsPage_Section_ForgePaths", "Forge 模型目录");
    public static string SectionPaths => Get("SettingsPage_Section_Paths", "路径");
    public static string SectionPipMirror => Get("SettingsPage_Section_PipMirror", "Pip 镜像");
    public static string SectionCommonNodes => Get("SettingsPage_Section_CommonNodes", "常规节点");
    public static string SectionWorkflows => Get("SettingsPage_Section_Workflows", "工作流市场");
    public static string SectionModels => Get("SettingsPage_Section_Models", "模型市场");
    public static string SectionPythonInterpreters => Get("SettingsPage_Section_PythonInterpreters", "Python 解释器");
    public static string SectionPythonDownload => Get("SettingsPage_Section_PythonDownload", "Python 下载");
    public static string SectionEnvTools => Get("SettingsPage_Section_EnvTools", "环境 / 工具");
    public static string SectionExtraPaths => Get("SettingsPage_Section_ExtraPaths", "额外路径");

    public static string Language => Get("SettingsPage_语言", "语言");
    public static string LanguageRestartHint => Get("SettingsPage_语言重启提示", "保存后重启应用生效");
    public static string CacheTtl => Get("SettingsPage_缓存TTL", "Catalog 缓存 TTL(分钟)");
    public static string StartupTimeout => Get("SettingsPage_启动超时", "ComfyUI 启动就绪超时(秒)");
    public static string CheckUpdate => Get("SettingsPage_检查更新", "检查更新");
}
