using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Views;

/// <summary>
/// NotBoolConverter:把 bool 取反(true → false, false → true)。
/// </summary>
public sealed class NotBoolConverter : IValueConverter
{
    public static readonly NotBoolConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is bool b ? !b : DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is bool b ? !b : DependencyProperty.UnsetValue;
    }
}

/// <summary>
/// NullToVisibilityConverter:null → Collapsed,非 null → Visible(用于显示 ErrorMessage)。
/// </summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public static readonly NullToVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// v1.0.0 T10:NullToVisibilityConverter 的反向版本 — null → Visible,非 null → Collapsed。
/// 用于 "有预览图时显示 Image,无时显示 fallback badge" 模式。
/// 必须独立 converter — NullToVisibilityConverter 不支持 ConverterParameter=invert
/// (见 progress.md pre-flight ruling + Views/Converters.cs:32-44 实现)。
/// </summary>
public sealed class InverseNullToVisibilityConverter : IValueConverter
{
    public static readonly InverseNullToVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is null ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// v0.6.19.x UI polish:WorkflowSourceKind → Brush,工作流卡片 source pill badge。
/// CommunityJson → PrimaryBrush / CivitAi → SecondaryBrush / OpenArt → SuccessBrush。
/// 🔴 v1.0.0.x (2026-12-03):映射与 fallback 已收敛到 <see cref="BadgePalette"/> —— 背景与前景
/// 转换器共用同一份语义映射,前景由 <see cref="BadgePalette.PickForeground"/> 按对比度决定。
/// </summary>
public sealed class WorkflowSourceBadgeBrushConverter : IValueConverter
{
    public static readonly WorkflowSourceBadgeBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var spec = BadgePalette.ForWorkflowSource(
            value is WorkflowSourceKind kind ? kind : (WorkflowSourceKind)(-1));
        return BadgePalette.ResolveBackground(spec);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// v0.6.19.x UI polish:WorkflowSourceKind → string,工作流卡片 source pill 文案。
/// CommunityJson → "社区" / CivitAi → "CivitAI" / OpenArt → "OpenArt"。
/// </summary>
public sealed class WorkflowSourceBadgeTextConverter : IValueConverter
{
    public static readonly WorkflowSourceBadgeTextConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            WorkflowSourceKind.CommunityJson => "社区",
            WorkflowSourceKind.CivitAi => "CivitAI",
            WorkflowSourceKind.OpenArt => "OpenArt",
            _ => "?",
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// v0.6.20 T7:ModelNsfwKind → Brush。SFW=OutlineBrush(中灰),Mature=WarningBrush(橙),NSFW=ErrorBrush(红)。
/// 🔴 v1.0.0.x (2026-12-03):映射与 fallback 已收敛到 <see cref="BadgePalette"/>。
/// </summary>
public sealed class ModelNsfwBadgeBrushConverter : IValueConverter
{
    public static readonly ModelNsfwBadgeBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var spec = BadgePalette.ForModelNsfw(
            value is ModelNsfwKind kind ? kind : (ModelNsfwKind)(-1));
        return BadgePalette.ResolveBackground(spec);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// v0.6.20 T7:ModelNsfwKind → string,NSFW badge pill 文案。SFW="SFW",Mature="Mature",NSFW="NSFW"。
/// </summary>
public sealed class ModelNsfwBadgeTextConverter : IValueConverter
{
    public static readonly ModelNsfwBadgeTextConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            ModelNsfwKind.SFW => "SFW",
            ModelNsfwKind.Mature => "Mature",
            ModelNsfwKind.NSFW => "NSFW",
            _ => "?",
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// v0.6.20 T7:ModelKind → Brush(9 kind 各自的 palette 颜色)。
/// Checkpoint=PrimaryBrush,LORA=SecondaryBrush,VAE=TertiaryBrush,Controlnet=SuccessBrush,
/// TextualInversion=WarningBrush,Upscaler=InfoBrush,Hypernetwork=ErrorBrush,Other/Unknown=OutlineBrush,
/// Diffusers=WarningContainerBrush。
/// 🔴 v1.0.0.x (2026-12-03):映射与 fallback 已收敛到 <see cref="BadgePalette"/>;
/// <c>TertiaryBrush</c> 此前在两套调色板里都<b>没有定义</b>,VAE 一直静默走 fallback 橄榄绿,现已补齐。
/// </summary>
public sealed class ModelKindBadgeBrushConverter : IValueConverter
{
    public static readonly ModelKindBadgeBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var spec = BadgePalette.ForModelKind(value is ModelKind kind ? kind : (ModelKind)(-1));
        return BadgePalette.ResolveBackground(spec);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
/// <summary>
/// BoolToBrushConverter:bool → Brush(active/inactive),用于视图切换按钮高亮。
/// </summary>
public sealed class BoolToBrushConverter : IValueConverter
{
    public static readonly BoolToBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var active = value is bool b && b;
        if (active)
        {
            return new SolidColorBrush(Color.FromRgb(0x67, 0x50, 0xA4));
        }
        return new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// SeverityToBrushConverter:ErrorSeverity → Brush(按 palette 资源键解析)。
/// Info → PrimaryBrush(主题色,light/dark 自动跟随)
/// Warn → WarningBrush(橙)
/// Error → ErrorBrush(红)
/// Critical → ErrorVariantBrush(深红)
/// 🔴 v1.0.0.x (2026-12-03):映射与 fallback 已收敛到 <see cref="BadgePalette"/>;
/// 横幅前景改用 <see cref="SeverityToForegroundConverter"/>(写死 White 在暗色主题下只有 1.9:1)。
/// </summary>
public sealed class SeverityToBrushConverter : IValueConverter
{
    public static readonly SeverityToBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var spec = BadgePalette.ForSeverity(
            value is ErrorSeverity severity ? severity : (ErrorSeverity)(-1));
        return BadgePalette.ResolveBackground(spec);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

// ── 前景转换器(v1.0.0.x 2026-12-03)──────────────────────────────────────
// 背景走 palette 随主题换色,前景必须跟着算 —— 写死 White 在单侧主题下对比度
// 只有 1.1~2.6:1(见 BadgePalette 的类注释)。这五个转换器与上面的背景转换器
// 共用同一份语义映射,前景由 BadgePalette.PickForeground 按 WCAG 相对亮度决定。

/// <summary>WorkflowSourceKind → 徽章前景色(白 / 近黑,按背景亮度自动选)。</summary>
public sealed class WorkflowSourceBadgeForegroundConverter : IValueConverter
{
    public static readonly WorkflowSourceBadgeForegroundConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BadgePalette.ResolveForeground(BadgePalette.ForWorkflowSource(
            value is WorkflowSourceKind kind ? kind : (WorkflowSourceKind)(-1)));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>ModelKind → 徽章前景色。</summary>
public sealed class ModelKindBadgeForegroundConverter : IValueConverter
{
    public static readonly ModelKindBadgeForegroundConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BadgePalette.ResolveForeground(BadgePalette.ForModelKind(
            value is ModelKind kind ? kind : (ModelKind)(-1)));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>ModelNsfwKind → 徽章前景色。</summary>
public sealed class ModelNsfwBadgeForegroundConverter : IValueConverter
{
    public static readonly ModelNsfwBadgeForegroundConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BadgePalette.ResolveForeground(BadgePalette.ForModelNsfw(
            value is ModelNsfwKind kind ? kind : (ModelNsfwKind)(-1)));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>ErrorSeverity → 横幅前景色。</summary>
public sealed class SeverityToForegroundConverter : IValueConverter
{
    public static readonly SeverityToForegroundConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BadgePalette.ResolveForeground(BadgePalette.ForSeverity(
            value is ErrorSeverity severity ? severity : (ErrorSeverity)(-1)));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>BaseEnvStatus → 状态条背景色(补上 BaseEnvProgressDialog 注释里写了却没实现的 G6 状态条)。</summary>
public sealed class BaseEnvStatusBrushConverter : IValueConverter
{
    public static readonly BaseEnvStatusBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BadgePalette.ResolveBackground(BadgePalette.ForBaseEnvStatus(
            value is BaseEnvStatus status ? status : BaseEnvStatus.Pending));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>BaseEnvStatus → 状态条前景色。</summary>
public sealed class BaseEnvStatusForegroundConverter : IValueConverter
{
    public static readonly BaseEnvStatusForegroundConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BadgePalette.ResolveForeground(BadgePalette.ForBaseEnvStatus(
            value is BaseEnvStatus status ? status : BaseEnvStatus.Pending));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// InverseBoolToVisibilityConverter:bool → Visibility(true → Collapsed,false → Visible)。
/// 用于 "空状态" 提示文本(没有数据时显示)。
/// </summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public static readonly InverseBoolToVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return (value is bool b && b) ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// BoolToVisibilityConverter:bool → Visibility(true → Visible,false → Collapsed)。
/// 用于 "忙时显示" 类面板(如 CreateEnvDialog 进度面板 IsBusy=true → 显示)。
/// </summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public static readonly BoolToVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return (value is bool b && b) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && !b;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && !b;
}

/// <summary>
/// ZeroCountToVisibilityConverter:int → Visibility(0 → Visible,>0 → Collapsed)。
/// 用于 "列表为空时显示提示" 模式(Gpus.Count == 0 时显示 "未检测到 Nvidia GPU")。
/// </summary>
public sealed class ZeroCountToVisibilityConverter : IValueConverter
{
    public static readonly ZeroCountToVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var count = value is int n ? n : 0;
        return count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// InverseZeroCountToVisibilityConverter:int → Visibility(0 → Collapsed,>0 → Visible)。
/// ZeroCountToVisibility 的反向版本,用于 "列表有数据时显示内容区"。
/// </summary>
public sealed class InverseZeroCountToVisibilityConverter : IValueConverter
{
    public static readonly InverseZeroCountToVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var count = value is int n ? n : 0;
        return count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// StringNotEmptyToVisibilityConverter:string → Visibility(null/空 → Collapsed,其它 → Visible)。
/// v0.6.15.1 hotfix:LocalNodeListView URL 行 — 没 URL 时整个 TextBlock 隐藏,有 URL 时显示。
/// 跟 NullToVisibilityConverter 不同:这个判 null + empty string。
/// </summary>
public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public static readonly StringNotEmptyToVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is string s && !string.IsNullOrEmpty(s) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// BoolToEntryCountTextConverter:bool HasEntries + int Count → 字符串。
/// values[0]=true + values[1]=N → "共 {N} 个节点";values[0]=false → "加载中…"。
/// v0.6.11+ CatalogUI polish:替换裸 "HasEntries" 的 BoolToVisibility,显示具体计数。
/// 必须用 IMultiValueConverter — ConverterParameter 不是 DependencyProperty,无法接受 {Binding ...},
/// 即使能接受字面量 ConverterParameter=X 也以 string 到达,int test 永远 false。
/// XAML 绑定(MultiBinding pattern):
///   &lt;TextBlock&gt;
///       &lt;TextBlock.Text&gt;
///           &lt;MultiBinding Converter="{StaticResource BoolToEntryCountText}"&gt;
///               &lt;Binding Path="HasEntries" /&gt;
///               &lt;Binding Path="PagedEntries.Count" /&gt;
///           &lt;/MultiBinding&gt;
///       &lt;/TextBlock.Text&gt;
///   &lt;/TextBlock&gt;
/// </summary>
public sealed class BoolToEntryCountTextConverter : IMultiValueConverter
{
    public static readonly BoolToEntryCountTextConverter Instance = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var hasEntries = values.Length > 0 && values[0] is bool b && b;
        if (!hasEntries) return "加载中…";
        var count = values.Length > 1 && values[1] is int n ? n : 0;
        return $"共 {count} 个节点";
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// RelativeTimeConverter:string (ISO-8601) → string (相对时间 "刚刚"/"N 分钟前"/etc)。
/// 用于 DataGrid 列直接绑 LastScannedAt — DataGrid 没法绑到 static method,
/// 需要 IValueConverter。null/空/解析失败 → "未知"。
/// 阈值:&lt;60s=刚刚, &lt;60min=N 分钟前, &lt;24h=N 小时前, &lt;30d=N 天前, else=yyyy-MM-dd。
/// v0.6.15.7 T8:env-detail 加载时间列显示「相对时间」而非裸 ISO-8601。
/// </summary>
public sealed class RelativeTimeConverter : IValueConverter
{
    public static readonly RelativeTimeConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string s || string.IsNullOrEmpty(s)) return "未知";
        if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            return "未知";
        var delta = DateTime.UtcNow - dt;
        if (delta.TotalSeconds < 0) return "刚刚";
        if (delta.TotalSeconds < 60) return "刚刚";
        if (delta.TotalMinutes < 60) return $"{(int)delta.TotalMinutes} 分钟前";
        if (delta.TotalHours < 24) return $"{(int)delta.TotalHours} 小时前";
        if (delta.TotalDays < 30) return $"{(int)delta.TotalDays} 天前";
        return dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>v1.0.0.x (2026-09-22):模型市场 Description 渲染 —
/// CivitAI 的 description 字段是 HTML(含 `<p>` `<br>` `<a>` `<strong>` `&amp;` `&#039;` 等),
/// 直接 bind TextBlock 会显示原始 HTML tags + 实体字符,看起来"像网页源码"而非文字。
/// 这里做最轻量的 HTML strip:把 tags 替换成空格 / 实体 `&xxx;` 还原 / 合并连续空白 + 200 字截断。
/// 不做 Markdown 解析或样式渲染(避免引入新依赖)。
/// null / 空字符串 → ""(UI TextBlock MaxHeight=30 自然空)。
/// parameter 是可选 int 表示截断长度,默认 200。</summary>
public sealed class DescriptionPreviewConverter : IValueConverter
{
    public static readonly DescriptionPreviewConverter Instance = new();

    private static readonly System.Text.RegularExpressions.Regex TagsRegex =
        new(@"<[^>]+>", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex EntitiesRegex =
        new(@"&(nbsp|amp|lt|gt|quot|apos|#39|#x27);", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex WhitespaceRegex =
        new(@"\s+", System.Text.RegularExpressions.RegexOptions.Compiled);

    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
    {
        if (value is not string html || string.IsNullOrWhiteSpace(html)) return "";

        // 1) strip HTML tags → 空格(避免 "abc<b>def" 拼成 "abcdef")
        var text = TagsRegex.Replace(html, " ");
        // 2) 解码常见 HTML 实体
        text = EntitiesRegex.Replace(text, m => m.Value switch
        {
            "&nbsp;" => " ",
            "&amp;" => "&",
            "&lt;" => "<",
            "&gt;" => ">",
            "&quot;" => "\"",
            "&apos;" => "'",
            "&#39;" => "'",
            "&#x27;" => "'",
            _ => m.Value,
        });
        // 3) 合并连续空白
        text = WhitespaceRegex.Replace(text, " ").Trim();

        // v1.0.0.x (2026-09-22):用户反馈"干脆不要悬浮出来结果"——
        // 即使 main textblock 走 converter 走干净了,某些边缘场景(超长 description
        // 经 word-boundary 截断 + 后段溢出)仍会显示 HTML-like 残留。
        // 直接 return 短固定预览:120 字 word-boundary + ellipsis,
        // 绝不出 "<p>" "<br />" "&amp;" 之类的字符(截断发生在已 clean 的 text 上)。
        var maxLen = 120;
        if (parameter is string s && int.TryParse(s, out var n) && n > 0) maxLen = n;
        else if (parameter is int i && i > 0) maxLen = i;
        if (text.Length <= maxLen) return text;
        var cut = text.Substring(0, maxLen);
        var lastIdx = cut.LastIndexOf(' ');
        if (lastIdx > maxLen / 2) cut = cut.Substring(0, lastIdx);
        return cut.TrimEnd() + "…";
    }

    public object ConvertBack(object value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>v1.0.0 T11:LocalModelCard.Source(string) == ConverterParameter(string) → Visible,
/// 不等 → Collapsed。EnumEqualsVisibilityConverter 跟 string 不匹配 — Source 是从
/// scanner 来的字符串(Local / CivitAi / HuggingFace 等)不是 enum,需要专门的 string 版本。
/// 用途:Local-source 卡片显示 [🔍 查询 CivitAI] 按钮,meta.json / civitai / hf 卡片隐藏。</summary>
public sealed class CardSourceVisibilityConverter : IValueConverter
{
    public static readonly CardSourceVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null) return Visibility.Collapsed;
        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}