using System;
using System.Windows.Media;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Views;

/// <summary>
/// 徽章 / 状态条共用的「调色板 key → 画刷」解析与对比度计算。
///
/// <para>🔴 v1.0.0.x (2026-12-03) 由三个真实缺陷反向固化而来:</para>
/// <list type="number">
///   <item><b>白字硬编码</b>:徽章背景走 palette(随主题换色),前景却写死 <c>Foreground="White"</c>。
///     Light 主题下 <c>OutlineBrush</c> = #D3CFC8、<c>WarningContainerBrush</c> = #FBF0DC,
///     白字对比度只有 1.5:1 / 1.1:1 —— 「SFW」「Other」「Diffusers」徽章在浅色主题下基本看不见;
///     Dark 主题下 <c>WarningBrush</c> / <c>InfoBrush</c> / <c>PrimaryBrush</c> 配白字也只有 1.9~2.6:1。</item>
///   <item><b>静默 fallback</b>:<c>ModelKindBadgeBrushConverter</c> 映射 VAE → <c>"TertiaryBrush"</c>,
///     而两套调色板里<b>都没有这个 key</b> ⇒ <c>TryFindResource</c> 返回 null,悄悄退化成硬编码橄榄绿。
///     XAML 侧的「引用必须有定义」守卫扫不到 C# 里的字符串 key,所以这类缺陷以前无人发现。</item>
///   <item><b>前景色靠人记</b>:同一个语义色在不同主题下需要不同前景,靠人工逐处判断必然漏。</item>
/// </list>
///
/// <para>修法:背景与前景都从这里解析,前景由 <see cref="PickForeground"/> 按 WCAG 相对亮度
/// 在「白 / 近黑」里选对比度更高的那个,并由测试钉住 <see cref="MinimumContrastRatio"/>。</para>
/// </summary>
public static class BadgePalette
{
    /// <summary>正文级最低对比度(WCAG AA)。所有徽章 / 状态条的前景都必须达到。</summary>
    public const double MinimumContrastRatio = 4.5;

    /// <summary>浅色前景(纯白)。</summary>
    public static readonly Color WhiteForeground = Color.FromRgb(0xFF, 0xFF, 0xFF);

    /// <summary>
    /// 深色前景(纯黑)。
    ///
    /// <para>🔴 为什么不是界面正文色 <c>OnSurfaceColor</c>(#1A1917,相对亮度 ≈0.0101):
    /// 两个候选要覆盖所有背景亮度,必须满足「白字不达标」与「深字不达标」两个区间不重叠 ——
    /// 白字达标 ⟺ L ≤ 0.1833;近黑达标 ⟺ L ≥ 0.2205 ⇒ 中间 <b>(0.1833, 0.2205) 是死角</b>,
    /// 实测 Light 的 <c>WarningBrush</c>(#B4700A,L≈0.217)正好落在里面:白字 3.93:1、近黑 4.44:1,
    /// 两个都不达标。换成纯黑(L=0)后深字达标 ⟺ L ≥ 0.175,与白字的失败区间不再重叠,
    /// 任意背景色都至少有一个候选 ≥ 4.5:1(最差点在 L≈0.179,约 4.58:1)。</para>
    /// </summary>
    public static readonly Color DarkForeground = Color.FromRgb(0x00, 0x00, 0x00);

    /// <summary>一个语义色 = palette 资源 key + 无 Application 时的兜底色。</summary>
    public readonly record struct Spec(string Key, Color Fallback);

    // ── 语义 → key 映射(唯一真源,背景与前景转换器共用) ───────────────────────

    public static Spec ForWorkflowSource(WorkflowSourceKind kind) => kind switch
    {
        WorkflowSourceKind.CommunityJson => new Spec("PrimaryBrush", Color.FromRgb(0xCC, 0xCC, 0xCC)),
        WorkflowSourceKind.CivitAi => new Spec("SecondaryBrush", Color.FromRgb(0xCC, 0xCC, 0xCC)),
        WorkflowSourceKind.OpenArt => new Spec("SuccessBrush", Color.FromRgb(0xCC, 0xCC, 0xCC)),
        _ => new Spec("OutlineBrush", Color.FromRgb(0xCC, 0xCC, 0xCC)),
    };

    public static Spec ForModelKind(ModelKind kind) => kind switch
    {
        ModelKind.Checkpoint => new Spec("PrimaryBrush", Color.FromRgb(0x67, 0x50, 0xA4)),
        ModelKind.LORA => new Spec("SecondaryBrush", Color.FromRgb(0x4F, 0x6D, 0x8C)),
        ModelKind.VAE => new Spec("TertiaryBrush", Color.FromRgb(0x6B, 0x8E, 0x23)),
        ModelKind.Controlnet => new Spec("SuccessBrush", Color.FromRgb(0x38, 0x8E, 0x3C)),
        ModelKind.TextualInversion => new Spec("WarningBrush", Color.FromRgb(0xE6, 0x7E, 0x22)),
        ModelKind.Upscaler => new Spec("InfoBrush", Color.FromRgb(0x19, 0x76, 0xD2)),
        ModelKind.Hypernetwork => new Spec("ErrorBrush", Color.FromRgb(0xBA, 0x1A, 0x1A)),
        ModelKind.Diffusers => new Spec("WarningContainerBrush", Color.FromRgb(0xFF, 0xB3, 0x00)),
        ModelKind.Other => new Spec("OutlineBrush", Color.FromRgb(0x75, 0x75, 0x75)),
        _ => new Spec("OutlineBrush", Color.FromRgb(0xCC, 0xCC, 0xCC)),
    };

    public static Spec ForModelNsfw(ModelNsfwKind kind) => kind switch
    {
        ModelNsfwKind.Mature => new Spec("WarningBrush", Color.FromRgb(0xE6, 0x7E, 0x22)),
        ModelNsfwKind.NSFW => new Spec("ErrorBrush", Color.FromRgb(0xBA, 0x1A, 0x1A)),
        _ => new Spec("OutlineBrush", Color.FromRgb(0xCC, 0xCC, 0xCC)),
    };

    public static Spec ForSeverity(ErrorSeverity severity) => severity switch
    {
        ErrorSeverity.Info => new Spec("PrimaryBrush", Color.FromRgb(0xBA, 0x1A, 0x1A)),
        ErrorSeverity.Warn => new Spec("WarningBrush", Color.FromRgb(0xBA, 0x1A, 0x1A)),
        ErrorSeverity.Error => new Spec("ErrorBrush", Color.FromRgb(0xBA, 0x1A, 0x1A)),
        ErrorSeverity.Critical => new Spec("ErrorVariantBrush", Color.FromRgb(0xBA, 0x1A, 0x1A)),
        _ => new Spec("ErrorBrush", Color.FromRgb(0xBA, 0x1A, 0x1A)),
    };

    /// <summary>
    /// 基础环境部署进度条的状态色。Pending / Cancelled 用中性面,Running 用「黄」容器,
    /// Succeeded 绿、Failed 红 —— 对应 <c>BaseEnvProgressDialog.xaml</c> 注释里写明却一直没实现的
    /// 「G6 红色 / 绿色 / 黄色 状态条」。
    /// </summary>
    public static Spec ForBaseEnvStatus(BaseEnvStatus status) => status switch
    {
        BaseEnvStatus.Running => new Spec("WarningContainerBrush", Color.FromRgb(0xFB, 0xF0, 0xDC)),
        BaseEnvStatus.Succeeded => new Spec("SuccessBrush", Color.FromRgb(0x2F, 0x7D, 0x4F)),
        BaseEnvStatus.Failed => new Spec("ErrorBrush", Color.FromRgb(0xBA, 0x1A, 0x1A)),
        _ => new Spec("SurfaceVariantBrush", Color.FromRgb(0xE9, 0xE7, 0xE3)),
    };

    // ── 解析 ────────────────────────────────────────────────────────────────

    /// <summary>背景画刷:优先 palette(随主题切换),没有 Application 时用兜底色。</summary>
    public static Brush ResolveBackground(Spec spec)
    {
        if (System.Windows.Application.Current?.TryFindResource(spec.Key) is Brush brush)
        {
            return brush;
        }
        return new SolidColorBrush(spec.Fallback);
    }

    /// <summary>背景颜色(给对比度计算用)。非 SolidColorBrush 时退回兜底色。</summary>
    public static Color ResolveBackgroundColor(Spec spec)
    {
        if (System.Windows.Application.Current?.TryFindResource(spec.Key) is SolidColorBrush brush)
        {
            return brush.Color;
        }
        return spec.Fallback;
    }

    /// <summary>前景画刷:按背景亮度在白 / 纯黑里选对比度更高的那个。</summary>
    public static Brush ResolveForeground(Spec spec)
        => new SolidColorBrush(PickForeground(ResolveBackgroundColor(spec)));

    // ── 对比度(WCAG 2.x 相对亮度) ──────────────────────────────────────────

    public static double RelativeLuminance(Color c)
    {
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
    }

    public static double ContrastRatio(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>在白 / 纯黑里挑对比度更高的前景色(为什么深色候选必须是纯黑见 <see cref="DarkForeground"/>)。</summary>
    public static Color PickForeground(Color background)
    {
        var white = ContrastRatio(background, WhiteForeground);
        var dark = ContrastRatio(background, DarkForeground);
        return white >= dark ? WhiteForeground : DarkForeground;
    }
}
