using System;
using ComfyUI.Manager.Mcp.Tools;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// <see cref="McpEnvIdValidator"/> —— MCP 全部 tool 共用的 envId 校验器(铁律 F:唯一一份实现)。
///
/// <para>盘点(2026-12-03)显示它此前<b>零测试引用</b>。它的契约很小但被 14 处调用点依赖:
/// 「trim + 判空,失败抛带 <c>ParamName</c> 的 <see cref="ArgumentException"/>」。
/// <c>McpErrorMapper</c> 靠 <c>ParamName</c> 把错误映射成 <c>INVALID_ARGUMENT</c> +
/// <c>detail.parameter</c> —— 一旦 <c>ParamName</c> 写错或改成抛别的异常类型,
/// 所有 tool 的报错会一起变形,而不会有任何编译错误。</para>
/// </summary>
public class McpEnvIdValidatorTests
{
    [Theory]
    [InlineData("env-abc", "env-abc")]
    [InlineData("  env-abc  ", "env-abc")]
    [InlineData("\tenv-abc\r\n", "env-abc")]
    [InlineData("a", "a")]
    public void Require_TrimsAndReturns(string input, string expected)
    {
        Assert.Equal(expected, McpEnvIdValidator.Require(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void Require_Blank_ThrowsWithParamName(string input)
    {
        var ex = Assert.Throws<ArgumentException>(() => McpEnvIdValidator.Require(input));
        Assert.Equal("envId", ex.ParamName);
        Assert.Contains("envId", ex.Message);
    }

    [Fact]
    public void Require_Null_ThrowsWithParamName()
    {
        // 签名是非可空 string,但实现显式兜了 null —— 契约要钉住。
        var ex = Assert.Throws<ArgumentException>(() => McpEnvIdValidator.Require(null!));
        Assert.Equal("envId", ex.ParamName);
    }

    [Fact]
    public void Require_DoesNotMutateInnerWhitespace()
    {
        // 只去首尾,中间空白保留(envId 是库主键,不做规范化)。
        Assert.Equal("a b", McpEnvIdValidator.Require("  a b  "));
    }
}
