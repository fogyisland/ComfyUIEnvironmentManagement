using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

/// <summary>
/// v1.0.0.x (2026-11-01):锁死 ModelKind 的两个**不同**标签契约。
///
/// bloat audit T3.2(<c>f823fc304</c>)把 <c>ModelKindToFriendlyNameConverter</c> 里的
/// 7-case map 删掉,改委托 <c>ModelKindExtensions.ToFriendlyName()</c>,并在注释里断言
/// 「ModelKind enum 当前无 Unknown value, 实际无差异」—— **该断言是错的**:
/// <see cref="ModelKind.Unknown"/> 是 enum 的**默认值 0**
/// (<c>new ImportedModel()</c> / 反序列化缺字段的默认 Kind 都落在它上面,生产路径真实可达)。
/// 结果 T53 的 chip 显示从 "Unknown" 变成 "Other",违反 T53 契约。
///
/// 两个标签各有各的语义,**不能合并**:
/// - <c>ToFriendlyName()</c> = **分类回环**标签(写进剪贴板 / 落库,需要能被下游回解析)。
///   Unknown 必须塌成 "Other",让 Downloads sink 认不出来、走 Dialog 让用户补选
///   (T54 + T52 v5 spec §4.7 ruling 2)。
/// - <c>ToDisplayLabel()</c> = **纯展示**标签(给用户看「我们对这个模型知道什么」)。
///   Unknown 就该老实显示 "Unknown",不该被伪装成已分类的 "Other"。
/// </summary>
public sealed class ModelKindExtensionsTests
{
    [Fact]
    public void ToFriendlyName_Unknown_ReturnsOther()
    {
        // 分类回环契约:Unknown 必须塌成 "Other"(下游 sink 靠它走 Dialog 路径)
        Assert.Equal("Other", ModelKind.Unknown.ToFriendlyName());
    }

    [Fact]
    public void ToDisplayLabel_Unknown_ReturnsUnknown()
    {
        // 展示契约:chip 要如实告诉用户"这个模型类型没识别出来"
        Assert.Equal("Unknown", ModelKind.Unknown.ToDisplayLabel());
    }

    [Fact]
    public void ToDisplayLabel_Other_ReturnsOther()
    {
        // Other 是"已分类为其它",不是"未知" —— 展示与回环两个标签都是 "Other"
        Assert.Equal("Other", ModelKind.Other.ToDisplayLabel());
        Assert.Equal("Other", ModelKind.Other.ToFriendlyName());
    }

    [Theory]
    [InlineData(ModelKind.Checkpoint, "Checkpoint")]
    [InlineData(ModelKind.LORA, "Lora")]
    [InlineData(ModelKind.VAE, "VAE")]
    [InlineData(ModelKind.Controlnet, "Controlnet")]
    [InlineData(ModelKind.TextualInversion, "TextualInversion")]
    [InlineData(ModelKind.Upscaler, "Upscaler")]
    [InlineData(ModelKind.Hypernetwork, "Hypernetwork")]
    [InlineData(ModelKind.Diffusers, "Diffusers")]
    public void KnownKinds_TwoLabels_Agree(ModelKind kind, string expected)
    {
        // 7 个已知 kind:展示标签与回环标签必须一致(分流只发生在 Unknown 上)
        Assert.Equal(expected, kind.ToFriendlyName());
        Assert.Equal(expected, kind.ToDisplayLabel());
    }

    [Fact]
    public void Unknown_IsEnumDefault_AndReachableInProduction()
    {
        // 钉死"Unknown 存在且是默认值"这个前提 —— T3.2 的错误注释就是漏了这一条。
        // 一旦哪天 ModelKind.Unknown 被移除,本测试会红,提醒同步修 T3.2 的注释。
        Assert.Equal(0, (int)ModelKind.Unknown);
        Assert.Equal(ModelKind.Unknown, default(ModelKind));
        // ModelMetaSidecar 是 Downloads ImportPreview 卡背后那个模型(DownloadsView.xaml
        // 绑 ImportedModel.Kind),其 Kind 缺省就是 Unknown —— chip 会显示它。
        Assert.Equal(ModelKind.Unknown, new ModelMetaSidecar().Kind);
    }
}
