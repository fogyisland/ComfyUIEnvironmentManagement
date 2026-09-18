using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

public class DownloadsViewModelTests
{
    private static ModelEntry MakeValidModel() => new ModelEntry
    {
        Source = ModelSourceKind.CivitAi,
        SourceId = "12345678",
        SourceUrl = "https://civitai.com/models/12345678",
        Title = "TestModel",
        Kind = ModelKind.Checkpoint,
        NsfwKind = ModelNsfwKind.None,
        Versions = new List<ModelVersionEntry>
        {
            new ModelVersionEntry
            {
                SourceVersionId = "v1",
                Name = "v1.0",
                PrimaryDownloadUrl = "https://civitai.com/api/download/models/123",
                SizeBytes = 100L * 1024 * 1024,
            },
        },
    };

    private static string ValidJson() => JsonSerializer.Serialize(MakeValidModel());

    [Fact]
    public void Ctor_StartsEmpty()
    {
        var vm = new DownloadsViewModel();
        Assert.Null(vm.ImportedModel);
        Assert.Null(vm.ImportError);
        Assert.Equal("", vm.ImportText);
        Assert.False(vm.IsImporting);
        Assert.False(vm.HasError);
    }

    [Fact]
    public void ImportFromText_ValidJson_PopulatesImportedModel()
    {
        var vm = new DownloadsViewModel();
        vm.ImportText = ValidJson();
        vm.ImportFromTextCommand.Execute(null);

        Assert.NotNull(vm.ImportedModel);
        Assert.Equal("TestModel", vm.ImportedModel!.Title);
        Assert.Single(vm.ImportedModel.Versions);
        Assert.Null(vm.ImportError);
        Assert.True(vm.IsImporting);
        Assert.False(vm.ImportFromTextCommand.CanExecute(null));
        // 成功 ImportFromText 后 ImportText 清空(spec §3.1)
        Assert.Equal("", vm.ImportText);
    }

    [Fact]
    public void ImportFromText_InvalidJson_SetsImportErrorAndKeepsText()
    {
        var vm = new DownloadsViewModel();
        vm.ImportText = "{ not json at all";
        vm.ImportFromTextCommand.Execute(null);

        Assert.Null(vm.ImportedModel);
        Assert.NotNull(vm.ImportError);
        Assert.Contains("JSON 解析失败", vm.ImportError);
        Assert.Equal("{ not json at all", vm.ImportText);  // 错误时文本保留
        Assert.True(vm.HasError);
        Assert.False(vm.IsImporting);
    }

    [Fact]
    public void ImportFromText_MissingPrimaryDownloadUrl_SetsImportError()
    {
        // version.SourceVersionId 缺 → 触发 "version[0] (v1.0) 缺少 PrimaryDownloadUrl" 或 SourceVersionId 缺
        var model = MakeValidModel();
        // mutate version[0] to have empty PrimaryDownloadUrl (init-only via reflection like T51 Ruling 11)
        var version = model.Versions[0];
        typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.PrimaryDownloadUrl))!
            .SetValue(version, "");

        var vm = new DownloadsViewModel();
        vm.ImportText = JsonSerializer.Serialize(model);
        vm.ImportFromTextCommand.Execute(null);

        Assert.Null(vm.ImportedModel);
        Assert.NotNull(vm.ImportError);
        Assert.Contains("缺少 PrimaryDownloadUrl", vm.ImportError);
    }

    [Fact]
    public void DownloadVersionCommand_ParamVersion_CallsCallback()
    {
        // 用 reflection patch init-only Parent(Ruling 11 pattern,T51 precedent)
        var model = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "1",
            SourceUrl = "u",
            Title = "T",
            Kind = ModelKind.Checkpoint,
            NsfwKind = ModelNsfwKind.None,
            Versions = new List<ModelVersionEntry>
            {
                new ModelVersionEntry { SourceVersionId = "v1", Name = "v1", PrimaryDownloadUrl = "https://x" },
            },
        };
        var version = model.Versions[0];

        ModelEntry? capturedModel = null;
        ModelVersionEntry? capturedVersion = null;
        var vm = new DownloadsViewModel(onDownloadVersion: (m, v) =>
        {
            capturedModel = m;
            capturedVersion = v;
        });

        // 序列化在 patch Parent 前(避免 Versions → Parent → Versions 自循环)
        vm.ImportText = JsonSerializer.Serialize(model);
        vm.ImportFromTextCommand.Execute(null);
        Assert.NotNull(vm.ImportedModel);

        // init-only Parent: 通过 reflection patch(导入成功后用于 callback 验证)
        var parentProp = typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.Parent));
        parentProp!.SetValue(version, vm.ImportedModel);

        vm.DownloadVersionCommand.Execute(version);

        // 回调收到的是 vm.ImportedModel(JSON 反序列化后的新实例)而非原 model,比 Title 而非 Same
        Assert.NotNull(capturedModel);
        Assert.Equal(model.Title, capturedModel!.Title);
        Assert.Same(version, capturedVersion);
    }
}