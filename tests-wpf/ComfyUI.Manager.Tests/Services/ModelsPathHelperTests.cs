using System;
using System.IO;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

public class ModelsPathHelperTests
{
    [Fact]
    public void BuildTargetPath_CombinesThreeSegments()
    {
        var result = ModelsPathHelper.BuildTargetPath(@"C:\models", "loras", "foo.safetensors");
        Assert.Equal(Path.Combine(@"C:\models", "loras", "foo.safetensors"), result);
    }

    [Fact]
    public void BuildTargetPath_EmptyModelsDir_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            ModelsPathHelper.BuildTargetPath("", "loras", "foo.safetensors"));
    }

    [Fact]
    public void BuildTargetPath_EmptySubfolder_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            ModelsPathHelper.BuildTargetPath(@"C:\models", "", "foo.safetensors"));
    }

    [Fact]
    public void BuildTargetPath_EmptyFileName_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            ModelsPathHelper.BuildTargetPath(@"C:\models", "loras", ""));
    }

    [Fact]
    public void DefaultFileName_CombinesAndSanitizes()
    {
        var result = ModelsPathHelper.DefaultFileName("My Model", "v1.0");
        // 空格替成 _;点保留(1.0 → 1.0,合法文件名字符)
        Assert.Equal("My_Model-v1.0.safetensors", result);
    }

    [Fact]
    public void DefaultFileName_StripsInvalidFileNameChars()
    {
        var result = ModelsPathHelper.DefaultFileName("foo:bar?", "ver/sion");
        Assert.Equal("foobar-version.safetensors", result);
    }

    [Fact]
    public void DefaultFileName_AppendsDotSafetensors()
    {
        var result = ModelsPathHelper.DefaultFileName("title", "ver");
        Assert.EndsWith(".safetensors", result);
    }
}
