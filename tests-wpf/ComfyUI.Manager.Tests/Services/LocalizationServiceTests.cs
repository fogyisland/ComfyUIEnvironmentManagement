using System.Globalization;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

public class LocalizationServiceTests
{
    [Theory]
    [InlineData("zh_CN", "zh-CN")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("en_US", "en-US")]
    [InlineData("en-US", "en-US")]
    [InlineData("", "zh-CN")]
    [InlineData(null, "zh-CN")]
    public void ResolveCulture_MapsLanguageSettings(string? input, string expectedName)
    {
        var culture = LocalizationService.ResolveCulture(input);
        Assert.Equal(expectedName, culture.Name);
    }

    [Fact]
    public void Apply_EnUs_SwitchesDashboardLocalizableToEnglish()
    {
        var prev = CultureInfo.CurrentUICulture;
        try
        {
            LocalizationService.Apply("en_US");
            Assert.Equal("Dashboard", DashboardPageLocalizable.Title);
            Assert.Equal("Settings", MainWindowLocalizable.GearButtonTooltip);
        }
        finally
        {
            CultureInfo.CurrentUICulture = prev;
            CultureInfo.DefaultThreadCurrentUICulture = prev;
        }
    }
}
