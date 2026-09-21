using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

public class DownloadsViewModelTests
{
    private static (DownloadsQueueService svc, DownloadsViewModel vm, RecordingSink sink) Setup()
    {
        var repo = new DownloadsRepository(Path.GetTempPath());  // ignore actual file
        var svc = new DownloadsQueueService(
            downloadAsync: (_, _, _, _, _, _) => Task.FromResult(new ModelDownloadResult { Success = true }),
            repo: repo,
            modelsDir: Path.GetTempPath());
        var sink = new RecordingSink();
        var settings = new Settings { DefaultModelsDirectory = Path.GetTempPath() };
        var vm = new DownloadsViewModel(svc, sink.ResolveImportAsync, sink.ShowDialogAsync, settings, logger: null);
        return (svc, vm, sink);
    }

    [Fact]
    public async Task ImportFromTextCommand_WithUrl_DelegatesToResolveImportAsync()
    {
        var (svc, vm, sink) = Setup();
        var model = new ModelEntry { Title = "Test", Source = ModelSourceKind.CivitAi, SourceId = "1" };
        sink.ResolveResult = model;

        vm.ImportText = "https://civitai.com/models/12345";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Equal(1, sink.ResolveCallCount);
        Assert.Same(model, vm.ImportedModel);
        Assert.Null(vm.ImportError);
    }

    [Fact]
    public async Task ImportFromTextCommand_WithJson_DelegatesToJsonDeserialize()
    {
        var (svc, vm, sink) = Setup();
        var json = "{\"source\":\"CivitAi\",\"source_id\":\"1\",\"title\":\"Test\",\"versions\":[{\"id\":\"v1\",\"name\":\"v1\",\"primary_download_url\":\"https://x\",\"size_bytes\":1024}]}";

        vm.ImportText = json;
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Null(vm.ImportError);  // sanity — if not null, JSON parse failed
        Assert.NotNull(vm.ImportedModel);
        Assert.Equal("Test", vm.ImportedModel!.Title);
        Assert.Equal(0, sink.ResolveCallCount);  // 没走 URL 路径
    }

    [Fact]
    public async Task ImportFromTextCommand_UnrecognizedText_SetsImportError()
    {
        var (svc, vm, _) = Setup();
        vm.ImportText = "random text";

        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ImportError);
        Assert.Null(vm.ImportedModel);
    }

    [Fact]
    public async Task EnqueueVersionCommand_EnqueuesViaQueueService()
    {
        var (svc, vm, sink) = Setup();
        var version = new ModelVersionEntry { Id = "v1", Name = "v1", SizeBytes = 1024, PrimaryDownloadUrl = "https://x" };
        // ModelEntry.Versions is init-only; use reflection to set (T51 Ruling 11 precedent).
        var model = new ModelEntry { Title = "Test", Source = ModelSourceKind.CivitAi, SourceId = "1" };
        typeof(ModelEntry).GetProperty(nameof(ModelEntry.Versions))!
            .SetValue(model, new[] { version });
        typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.Parent))!
            .SetValue(version, model);

        vm.ImportedModel = model;
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue);

        await vm.EnqueueVersionCommand.ExecuteAsync(version);

        Assert.Single(svc.Active);
        Assert.Equal("Test", svc.Active[0].Title);
    }

    [Fact]
    public void ResetImportCommand_ClearsImportedModel()
    {
        var (svc, vm, _) = Setup();
        vm.ImportedModel = new ModelEntry { Title = "X" };

        vm.ResetImportCommand.Execute(null);

        Assert.Null(vm.ImportedModel);
        Assert.Null(vm.ImportError);
        Assert.Equal("", vm.ImportText);
    }

    private class RecordingSink
    {
        public int ResolveCallCount;
        public ModelEntry? ResolveResult;
        public (ModelKind, DownloadToModelsDialogViewModel.DownloadMode) DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Cancel);

        public Task<ModelEntry?> ResolveImportAsync(string text)
        {
            ResolveCallCount++;
            return Task.FromResult(ResolveResult);
        }

        public Task<(ModelKind, DownloadToModelsDialogViewModel.DownloadMode)> ShowDialogAsync(ModelEntry m, ModelVersionEntry v)
            => Task.FromResult(DialogResult);
    }
}
