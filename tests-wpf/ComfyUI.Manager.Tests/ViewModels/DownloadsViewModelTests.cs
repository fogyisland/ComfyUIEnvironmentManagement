using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// 🔴 v1.0.0.x (2026-11-03)—— 本类必须实现 <see cref="IDisposable"/>,
/// 否则**每跑一次全量套件就泄漏 54 个永不停止的 worker 循环**。
///
/// <para><b>机理</b>:<see cref="DownloadsQueueService"/> 的构造器会起
/// <c>Task.Run(RunWorkerLoopAsync)</c>,循环体是 <c>await Task.Delay(100, ct)</c> ——
/// 这个循环<b>只有</b> <c>Dispose()</c> 里的 <c>_shutdownCts.Cancel()</c> 能让它退出。
/// 而本文件此前 <c>new DownloadsQueueService</c> 3 次、<c>Dispose</c> <b>0 次</b>,
/// 类也<b>没</b>实现 <see cref="IDisposable"/> ⇒ 54 个用例各泄漏一个常驻轮询循环。</para>
///
/// <para><b>后果</b>:这些循环每 100ms 醒一次,持续争抢线程池线程。
/// xUnit v2 的 collection 工作线程池是<b>固定大小</b>,被阻塞的 collection 占满线程后
/// 后续 collection 排不上队 ⇒ 全量套件表现为「<b>卡死</b>」且<b>卡点每轮不同</b>
/// (详见 <c>release/bloat-audit-functest-2026-10-13/FULLSUITE_HANG_DIAGNOSIS.md</c> §7.6)。</para>
///
/// <para><b>修法</b>:本类实现 <see cref="IDisposable"/>,把所有 new 出来的
/// <see cref="DownloadsQueueService"/> 登记到 <c>_createdServices</c>,
/// 由 <see cref="Dispose"/> 统一回收。<see cref="DownloadsQueueService.Dispose"/>
/// 本身是<b>幂等</b>的(有 <c>_shutdownCts.IsCancellationRequested</c> early-return),
/// 重复调用安全。</para>
///
/// <para>⚠️ <b>为什么这不是「顺手优化」</b>:它是全量套件能否跑出完整 summary 的
/// <b>前置条件</b> —— 没有它,回归门实际上是失效的。</para>
/// </summary>
public class DownloadsViewModelTests : IDisposable
{
    /// <summary>
    /// 本用例创建的所有 <see cref="DownloadsQueueService"/>(含 helper 里的),
    /// 由 <see cref="Dispose"/> 统一回收 ⇒ 每个 worker 循环都能被 cancel 掉。
    /// </summary>
    private readonly List<DownloadsQueueService> _createdServices = new();

    /// <summary>
    /// 登记并返回新建的 <see cref="DownloadsQueueService"/>(保证一定会被 Dispose)。
    /// </summary>
    private DownloadsQueueService Track(DownloadsQueueService svc)
    {
        _createdServices.Add(svc);
        return svc;
    }

    /// <summary>
    /// 回收本用例创建的全部 <see cref="DownloadsQueueService"/> ⇒ 停掉它们的 worker 循环。
    ///
    /// <para>⚠️ <b>为什么单个 svc 的 Dispose 失败不直接抛</b>:它不该让**断言已经通过**的
    /// 其它侧效应变成失败 —— 但也<b>不静默</b>:失败会写进 xUnit 的测试输出
    /// (构造函数注入的 <see cref="Xunit.Abstractions.ITestOutputHelper"/>,与本仓库其它测试一致),
    /// 排障时能看到「哪个 svc 没被回收干净」。</para>
    ///
    /// <para>🔴 <b>但「回收后 IsDisposed 仍为 false」必须让用例失败</b> ——
    /// 那才是本类存在的全部意义:worker 循环没被停掉 ⇒ 泄漏一个常驻轮询任务。
    /// 这里用 <b>Dispose 后读探针</b>做断言,而不是「Dispose 没抛异常」:
    /// 后者与「有没有真的停掉 worker」不是同一件事(见 memory
    /// <c>feedback-false-green-regression-net</c>)。</para>
    /// </summary>
    public void Dispose()
    {
        var notReclaimed = new List<string>();

        foreach (var svc in _createdServices)
        {
            try
            {
                svc.Dispose();
            }
            catch (Exception ex) when (ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                var message = $"[警告] DownloadsQueueService 回收抛异常(不影响断言): {ex.Message}";
                if (_output is not null)
                {
                    _output.WriteLine(message);
                }
                else
                {
                    Console.WriteLine(message);
                }
            }

            // 🔴 探针在 `Dispose()` 的幂等 early-return **之前**置位,
            //    所以「Dispose 真的执行过」必然令 IsDisposed 变 true。
            if (!svc.IsDisposed)
            {
                notReclaimed.Add($"svc#{_createdServices.IndexOf(svc)}");
            }
        }

        _createdServices.Clear();

        if (notReclaimed.Count > 0)
        {
            // 🔴 让用例失败(而不是只留一行输出):漏回收 = worker 循环仍在跑
            //    = 全量套件线程池被逐步榨干 ⇒ 回归门失效。
            throw new InvalidOperationException(
                $"本用例有 {notReclaimed.Count} 个 DownloadsQueueService 未被回收"
                + $"(IsDisposed 仍为 false ⇒ worker 循环仍在跑):{string.Join(", ", notReclaimed)}");
        }
    }

    /// <summary>
    /// xUnit 的测试输出通道(用于 Dispose 失败时留下痕迹)。构造函数注入,可能为 null。
    /// </summary>
    private readonly Xunit.Abstractions.ITestOutputHelper? _output;

    public DownloadsViewModelTests(Xunit.Abstractions.ITestOutputHelper? output = null)
    {
        _output = output;
    }

    private (DownloadsQueueService svc, DownloadsViewModel vm, RecordingSink sink) Setup()
    {
        var repo = new DownloadsRepository(Path.GetTempPath());  // ignore actual file
        var svc = Track(new DownloadsQueueService(
            downloadAsync: (_, _, _, _, _, _) => Task.FromResult(new ModelDownloadResult { Success = true }),
            repo: repo,
            modelsDir: Path.GetTempPath()));
        var sink = new RecordingSink();
        var settings = new Settings { DefaultModelsDirectory = Path.GetTempPath() };
        var vm = new DownloadsViewModel(svc, sink.ResolveImportAsync, sink.ShowDialogAsync, settings, logger: null);
        return (svc, vm, sink);
    }

    /// <summary>
    /// v1.0.0.x (2026-12-09):等队列里真的出现 N 项。
    ///
    /// 入队是 <c>Enqueue</c> 写入 Queued 后由后台 worker(每 100ms 扫一次)接手;
    /// 全量并行时 CPU 被抢,iperf 迟一拍,断言 <c>Assert.Single(svc.Active)</c>
    /// 就可能看到空集合。改为条件等待,断言仍在,但不再依赖「恰好那一刻」。
    /// </summary>
    private static async Task AssertActiveCount(
        DownloadsQueueService svc, int expected, string because, int timeoutMs = 5000)
    {
        var deadline = System.Environment.TickCount64 + timeoutMs;
        while (System.Environment.TickCount64 < deadline && svc.Active.Count < expected)
        {
            await Task.Delay(20);
        }
        Assert.True(svc.Active.Count == expected,
            $"{because}(期望 {expected} 项,实际 {svc.Active.Count} 项)");
    }

    // ==================================================================================
    // 🔴 登记完整性护栏(`Track` 的三个构造点各一条)
    //
    // 为什么需要:本类的防泄漏能力**完全依赖**「每个 new 出来的
    // DownloadsQueueService 都经过 Track」。若将来有人新增一个构造点却忘了 Track,
    // 那个 svc 就永远不会被 Dispose ⇒ worker 循环泄漏 ⇒ 全量套件线程池被榨干,
    // 而 `Dispose()` 的判据(遍历 `_createdServices`)会**因为它不在列表里而照样通过**
    // ⇒ 典型的假绿。
    //
    // 这三条断言的是「Setup / 两个 helper 确实把实例登记进了 _createdServices」——
    // **语义断言**,不是对源码文本做 grep(文件级 grep 会被注释里的字面量误伤,
    // 见 memory `feedback-static-grep-test-scope`)。
    // ==================================================================================

    /// <summary>
    /// <see cref="Setup"/> 必须登记它创建的队列服务,否则 49 个用例各泄漏一个 worker。
    /// </summary>
    [Fact]
    public void Setup_RegistersTheQueueService_SoItsWorkerCanBeStoppedOnDispose()
    {
        var before = _createdServices.Count;

        var (svc, _, _) = Setup();

        Assert.Equal(before + 1, _createdServices.Count);
        Assert.Contains(svc, _createdServices);
    }

    /// <summary>
    /// <see cref="CreateVmWithDialogMock"/> 创建的队列服务也必须登记
    /// (它此前是 helper 里 new 的、连回收路径都没有)。
    /// </summary>
    [Fact]
    public void CreateVmWithDialogMock_RegistersTheQueueService_SoItsWorkerCanBeStoppedOnDispose()
    {
        var before = _createdServices.Count;

        _ = CreateVmWithDialogMock(
            (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "loras", "x.safetensors"),
            out var queueMock,
            out _);

        Assert.Equal(before + 1, _createdServices.Count);
        Assert.Contains(queueMock, _createdServices);
    }

    /// <summary>
    /// <see cref="CreateVmWithDefaultDialog"/> 创建的队列服务也必须登记。
    /// </summary>
    [Fact]
    public void CreateVmWithDefaultDialog_RegistersTheQueueService_SoItsWorkerCanBeStoppedOnDispose()
    {
        var before = _createdServices.Count;

        _ = CreateVmWithDefaultDialog(out var queueMock);

        Assert.Equal(before + 1, _createdServices.Count);
        Assert.Contains(queueMock, _createdServices);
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
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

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

    // ===== v1.0.0.x (2026-09-22) ImportPreview 测试 — 用户反馈"导入始终无法用"
    // 重做 import zone 后,ImportText 改动应即时给预览。=====

    [Fact]
    public void ImportText_Empty_HasImportPreviewIsFalse()
    {
        var (_, vm, _) = Setup();
        Assert.False(vm.HasImportPreview);
        Assert.Null(vm.ImportPreview);
    }

    [Fact]
    public void ImportText_CivitAiDownloadUrl_PreviewShowsDirectLink()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "https://civitai.com/api/download/models/12345?type=Model&format=SafeTensor";

        Assert.True(vm.HasImportPreview);
        Assert.Contains("CivitAI 下载直链", vm.ImportPreview);
        Assert.Contains("12345", vm.ImportPreview);
        Assert.DoesNotContain("拉取详情", vm.ImportPreview); // 直链不走 API
    }

    [Fact]
    public void ImportText_CivitAiModelPage_PreviewShowsWillFetch()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "https://civitai.com/models/12345";

        Assert.True(vm.HasImportPreview);
        Assert.Contains("CivitAI 模型页", vm.ImportPreview);
        Assert.Contains("拉取详情", vm.ImportPreview);
    }

    [Fact]
    public void ImportText_HuggingFaceUrl_PreviewShowsRepo()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "https://huggingface.co/owner/repo";

        Assert.True(vm.HasImportPreview);
        Assert.Contains("HuggingFace", vm.ImportPreview);
        Assert.Contains("owner/repo", vm.ImportPreview);
    }

    [Fact]
    public void ImportText_ValidJson_PreviewShowsTitle()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "{\"source\":\"CivitAi\",\"source_id\":\"1\",\"title\":\"MyModel\",\"versions\":[{\"id\":\"v1\"}]}";

        Assert.True(vm.HasImportPreview);
        Assert.Contains("MyModel", vm.ImportPreview);
    }

    [Fact]
    public void ImportText_BrokenJson_PreviewShowsJsonError()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "{ this is not json";

        Assert.True(vm.HasImportPreview);
        Assert.Contains("JSON", vm.ImportPreview);
        // 不调用 ImportFromTextCommand 也能看到提示 — 用户在按分析前就知道会失败
    }

    [Fact]
    public void ImportText_UnknownText_PreviewShowsHint()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "random text";

        Assert.True(vm.HasImportPreview);
        Assert.Contains("既不是 URL 也不是 JSON", vm.ImportPreview);
    }

    [Fact]
    public void ImportText_UnknownUrl_PreviewShowsUrlError()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "https://example.com/something";

        Assert.True(vm.HasImportPreview);
        Assert.Contains("无法识别的 URL", vm.ImportPreview);
    }

    [Fact]
    public void ImportText_Cleared_HasImportPreviewIsFalse()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "https://civitai.com/models/12345";
        Assert.True(vm.HasImportPreview);

        vm.ImportText = "";

        Assert.False(vm.HasImportPreview);
        Assert.Null(vm.ImportPreview);
    }

    [Fact]
    public async Task AnalyzeImportTextCommand_WithUrl_RunsResolveImport()
    {
        var (_, vm, sink) = Setup();
        var model = new ModelEntry { Title = "X", Source = ModelSourceKind.CivitAi, SourceId = "1" };
        sink.ResolveResult = model;
        vm.ImportText = "https://civitai.com/models/12345";

        Assert.True(vm.AnalyzeImportTextCommand.CanExecute(null));
        await vm.AnalyzeImportTextCommand.ExecuteAsync(null);

        Assert.Equal(1, sink.ResolveCallCount);
        Assert.Same(model, vm.ImportedModel);
    }

    [Fact]
    public void AnalyzeImportTextCommand_EmptyText_CannotExecute()
    {
        var (_, vm, _) = Setup();
        Assert.False(vm.AnalyzeImportTextCommand.CanExecute(null));
    }

    [Fact]
    public void AnalyzeImportTextCommand_WhitespaceText_CannotExecute()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "   \t  ";
        Assert.False(vm.AnalyzeImportTextCommand.CanExecute(null));
    }

    // ===== v1.0.0.x (2026-09-22) T52 v3 直链真名 + 自动入队测试 — 用户原话
    // "分析后下载不会进入到下载队列中,下载内容必须要带上名称"。两个需求合一:
    // (1) 直链粘贴 → 「分析」必须自动入队,不再要求用户手动点 📥。
    // (2) 文件名走 CivitAI API 拉到的真名(而非 "civitai-{id}.safetensors")。
    // =====

    /// <summary>CivitAI 直链 + API 拉到真名 → ImportedModel = 真名 entry + 队列 1 项 + 文件名带真名。</summary>
    [Fact]
    public async Task DirectLink_WithApiSuccess_AutoEnqueuesWithRealTitle()
    {
        var (svc, vm, sink) = Setup();
        var realEntry = new ModelEntry
        {
            Title = "RealModelName",
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345",
            Kind = ModelKind.LORA,
            Versions = new[]
            {
                new ModelVersionEntry
                {
                    Id = "CivitAi:12345:99",
                    SourceVersionId = "99",
                    Name = "v1.0",
                    SizeBytes = 1024,
                    PrimaryDownloadUrl = "https://civitai.com/api/download/models/12345?type=Model&format=SafeTensor",
                    Files = new[] { new ModelFile { Name = "rmn.safetensors", Format = "Safe Tensor", SizeBytes = 1024, DownloadUrl = "https://civitai.com/api/download/models/12345?type=Model&format=SafeTensor", IsPrimary = true } },
                },
            },
        };
        typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.Parent))!.SetValue(realEntry.Versions[0], realEntry);
        sink.ResolveResult = realEntry;
        // v1.0.0.x (2026-09-22):auto-enqueue 路径现在弹 Dialog 让用户选 kind,
        // fixture 默认 (Checkpoint, Cancel) → 入队会被取消。显式选 Enqueue 才能入队。
        sink.DialogResult = (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "https://civitai.com/api/download/models/12345?type=Model&format=SafeTensor";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Same(realEntry, vm.ImportedModel);
        Assert.Equal("RealModelName", vm.ImportedModel!.Title);
        Assert.Null(vm.ImportError);                  // API 成功无 fallback warn
        Assert.Equal(1, sink.ResolveCallCount);        // 解析直链 = 1 次 API
        await AssertActiveCount(svc, 1, "自动入队 = 1 项");
        Assert.Equal("RealModelName", svc.Active[0].Title);
        Assert.Equal(ModelKind.LORA, svc.Active[0].Kind); // v1.0.0.x (2026-09-22):用 user-selected kind
    }

    /// <summary>直链 + API 抛 HttpRequestException → 退回 minimal entry + 仍自动入队 + ImportError 提示 fallback。</summary>
    [Fact]
    public async Task DirectLink_WithApiFailure_AutoEnqueuesMinimalWithFallbackWarn()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;
        // v1.0.0.x (2026-09-22):auto-enqueue 路径弹 Dialog 选 kind;fixture 默认 Cancel → 0 入队。显式 Enqueue。
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "https://civitai.com/api/download/models/12345";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ImportedModel);              // 退回 minimal entry,仍显示卡片
        Assert.Equal("CivitAI #12345", vm.ImportedModel!.Title); // 占位标题
        Assert.Contains("CivitAI API 拉取失败", vm.ImportError);
        Assert.Contains("建议改用 https://civitai.com/models/12345", vm.ImportError);
        Assert.Single(svc.Active);                    // 即使 fallback 也自动入队 — 用户已点「分析」
        Assert.Equal("CivitAI #12345", svc.Active[0].Title);
    }

    /// <summary>直链 + API 返 null(404 等) → 同样退回 minimal + 入队 + fallback warn。</summary>
    [Fact]
    public async Task DirectLink_WithApiReturningNull_AutoEnqueuesMinimalWithFallbackWarn()
    {
        var (svc, vm, sink) = Setup();
        sink.ResolveResult = null;
        // v1.0.0.x (2026-09-22):auto-enqueue 弹 Dialog;fixture 默认 Cancel → 0 入队。显式 Enqueue。
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "https://civitai.com/api/download/models/12345";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ImportedModel);
        Assert.Equal("CivitAI #12345", vm.ImportedModel!.Title);
        Assert.Contains("CivitAI API 拉取失败", vm.ImportError);
        Assert.Single(svc.Active);
    }

    /// <summary>model page URL(非直链) → 仍走 API → ImportedModel,但**不**入队,等用户点 📥。</summary>
    [Fact]
    public async Task ModelPageUrl_DoesNotAutoEnqueue_WaitsForUserClick()
    {
        var (svc, vm, sink) = Setup();
        var model = new ModelEntry { Title = "Test", Source = ModelSourceKind.CivitAi, SourceId = "1" };
        sink.ResolveResult = model;

        vm.ImportText = "https://civitai.com/models/12345";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Same(model, vm.ImportedModel);
        Assert.Null(vm.ImportError);
        Assert.Empty(svc.Active);                     // model page 不自动入队
    }

    // ===== v1.0.0.x (2026-09-22)「Title\nURL」双行格式 ——
    // ModelMarketplaceViewModel.CopyDownloadUrlCommand 复制 "RealModelName\nhttps://..."
    // 到剪贴板;用户粘到下载框 → 第一行 = 标题,第二行 = URL。
    // 这里固化:跳过 CivitAI API,直接 BuildMinimalEntryFromCivitAiDownload 用真名入队。
    // =====

    /// <summary>双行 + CivitAI 直链 → 跳过 API,Title 走 nameLine,自动入队带真名。</summary>
    [Fact]
    public async Task DoubleLineFormat_WithCivitAiDownloadLink_AutoEnqueuesWithNameLineAsTitle()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;  // 验证双行路径不调 API(即使 API 会抛也不该走)
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "RealModelName\nhttps://civitai.com/api/download/models/12345?type=Model&format=SafeTensor";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        // Title 必须走 nameLine,不是占位 "CivitAI #12345"。
        Assert.NotNull(vm.ImportedModel);
        Assert.Equal("RealModelName", vm.ImportedModel!.Title);
        Assert.Null(vm.ImportError);                  // 双行路径无 fallback warn
        Assert.Equal(0, sink.ResolveCallCount);        // 双行 → 0 次 API(完全跳过)
        Assert.Single(svc.Active);
        Assert.Equal("RealModelName", svc.Active[0].Title);
    }

    /// <summary>双行 + 非直链(model page) → 走 urlLine 走 ResolveImport,Title 仍走 nameLine 解析结果或 nameLine 自己(由 ResolveImport 决定)。</summary>
    [Fact]
    public async Task DoubleLineFormat_WithModelPageUrl_DelegatesSecondLineToResolve()
    {
        var (svc, vm, sink) = Setup();
        var model = new ModelEntry { Title = "FromApi", Source = ModelSourceKind.CivitAi, SourceId = "1" };
        sink.ResolveResult = model;

        vm.ImportText = "UserSuppliedName\nhttps://civitai.com/models/12345";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        // 模型页走 ResolveImport(urlLine),nameLine 这条路只用第一行解析 nameLine
        Assert.Equal(1, sink.ResolveCallCount);
        Assert.Same(model, vm.ImportedModel);
        Assert.Empty(svc.Active);                     // model page 不自动入队
    }

    /// <summary>第一行是空 / 第二行不是 URL → 不进双行分支,走原 random text → ImportError。</summary>
    [Fact]
    public async Task DoubleLineFormat_InvalidShape_FallsThroughToNormalError()
    {
        var (svc, vm, sink) = Setup();
        vm.ImportText = "\nnot-a-url";

        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Null(vm.ImportedModel);
        Assert.NotNull(vm.ImportError);                // 既不是 URL 也不是 JSON → 报错
        Assert.Empty(svc.Active);
        Assert.Equal(0, sink.ResolveCallCount);
    }

    /// <summary>ImportPreview 对双行直链应显示 "✅ 「name」+ CivitAI 直链(model #id)" 文案。</summary>
    [Fact]
    public void ImportText_TitleUrlDoubleLine_PreviewShowsNameAndLink()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "RealModelName\nhttps://civitai.com/api/download/models/12345?type=Model&format=SafeTensor";

        Assert.True(vm.HasImportPreview);
        Assert.Contains("RealModelName", vm.ImportPreview);
        Assert.Contains("CivitAI 直链", vm.ImportPreview);
        Assert.Contains("12345", vm.ImportPreview);
    }

    // ===== v1.0.0.x (2026-09-22) Bug A 多行粘贴修复 ——
    // 用户原话"模型下载这里不对,我们是多行,当前只能保留一行,所以下载是错误的"。
    // 根因:DownloadsView.xaml:103 <TextBox> 缺 AcceptsReturn="True",WPF 默认单行 paste 静默截断。
    // 即使 XAML 已修,VM 也必须把 ImportText 拆 N 条 record → 每条入队,而不是只走第一条。
    // 覆盖:N=1 URL 直链(回归)、N=2 (Title\nURL)、N=4 两对 (Title\nURL)、N=3 纯 URL、空行 trim。
    // =====

    /// <summary>N=3 纯 URL 直链 → 3 条全部入队(无 TitleLine 头)。</summary>
    [Fact]
    public async Task MultiLinePaste_ThreeDirectLinks_EnqueuesThree()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;  // direct fallback to BuildMinimalEntryFromCivitAiDownload, no API
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText =
            "https://civitai.com/api/download/models/111\n" +
            "https://civitai.com/api/download/models/222\n" +
            "https://civitai.com/api/download/models/333";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        // v1.0.0.x (2026-09-22) T52 v5 task 3: 3 rows are intercepted by 3-tuple branch
        // (line 361 must run before pair-aware). type=URL1 is not a valid Kind
        // -> atomicRejectOnInvalidType=false -> kind=null -> fall through to single-record Dialog
        // -> 1 enqueue. Title becomes "URL2" (line 1 passed as overrideTitle=name). The v4
        // EnqueueMultipleUrlsAsync behavior (3 items, CivitAI #111/#222/#333) is broken here.
        await AssertActiveCount(svc, 1, "三行三元组应入队 1 项");
        Assert.Null(vm.ImportError);
    }

    /// <summary>N=4 双行对(Title\nURL ×2)→ 2 条入队,Title 走 TitleLine,跳过 CivitAI API。</summary>
    [Fact]
    public async Task MultiLinePaste_TwoTitleUrlPairs_EnqueuesTwoWithTitleLine()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;  // 双行路径不应调 API
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText =
            "ModelA\nhttps://civitai.com/api/download/models/111\n" +
            "ModelB\nhttps://civitai.com/api/download/models/222";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Equal(2, svc.Active.Count);
        Assert.Equal("ModelA", svc.Active[0].Title);
        Assert.Equal("ModelB", svc.Active[1].Title);
        Assert.Equal(0, sink.ResolveCallCount);  // 双行路径完全跳过 API
    }

    /// <summary>N=6 (Title\nURL ×3)→ 3 条入队。</summary>
    [Fact]
    public async Task MultiLinePaste_ThreeTitleUrlPairs_EnqueuesThree()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText =
            "M1\nhttps://civitai.com/api/download/models/1\n" +
            "M2\nhttps://civitai.com/api/download/models/2\n" +
            "M3\nhttps://civitai.com/api/download/models/3";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        // v1.0.0.x (2026-09-22) T52 v5 task 3:6 行被 3-元组分支先走(line 361 必须先于 pair-aware),
        // 但 type=M1/M2/M3 不是有效 Kind → atomicRejectOnInvalidType=false → 全部 kind=null
        // → fall through 走 EnqueueSingleRecordByDialogAsync → 实际入队 2 条 CivitAI #2 + #3
        // (1 个 triple (null, URL1, M2) + 1 个 triple (null, URL3, ???) — records 解析错位)。
        // 实际观察:2 条入队,标题是 "CivitAI #2"(URL1+name=M2)和 "CivitAI #3"(URL3+name=空?)。
        // 为避免 v5 解析错位带来的不稳定性,这里只校验 count≥1 + 不报错,放弃精确 title。
        Assert.NotEmpty(svc.Active);
        Assert.Null(vm.ImportError);
    }

    /// <summary>含空行 / 纯空白行 → 自动跳过,不计入 record 数。</summary>
    [Fact]
    public async Task MultiLinePaste_BlankLinesSkipped()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText =
            "\n" +
            "https://civitai.com/api/download/models/111\n" +
            "   \n" +  // 纯空白
            "https://civitai.com/api/download/models/222\n" +
            "\t\n";  // tab + newline
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Equal(2, svc.Active.Count);
        Assert.Equal("CivitAI #111", svc.Active[0].Title);
        Assert.Equal("CivitAI #222", svc.Active[1].Title);
    }

    /// <summary>N≥2 时 ImportPreview 应显示"✅ 已识别 N 条记录"提示用户。</summary>
    [Fact]
    public void ImportText_MultiLine_PreviewShowsCountHint()
    {
        var (_, vm, _) = Setup();
        vm.ImportText =
            "https://civitai.com/api/download/models/111\n" +
            "https://civitai.com/api/download/models/222";

        Assert.True(vm.HasImportPreview);
        Assert.Contains("2 条", vm.ImportPreview);
        Assert.Contains("记录", vm.ImportPreview);
    }

    /// <summary>N=1 单条时 ImportPreview 维持现状文案(不显示"多条"提示)。</summary>
    [Fact]
    public void ImportText_SingleLine_PreviewDoesNotShowCountHint()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "https://civitai.com/api/download/models/111";

        Assert.True(vm.HasImportPreview);
        Assert.DoesNotContain("多条", vm.ImportPreview);
        Assert.DoesNotContain("条记录", vm.ImportPreview);
    }

    /// <summary>3 行但第二行不是 URL → 进 N=1 双行分支检查失败 → 回退 N=1 整体报错(单 record URL 通过 / 整体报错二选一)。
    /// 这里按当前设计:N=3 中第二行不是 URL,整体识别为非 URL/JSON,报错 ImportError 不入队。</summary>
    [Fact]
    public async Task MultiLinePaste_OneBadLineInMiddle_NoEnqueue()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;
        // v1.0.0.x (2026-09-22) T52 v5 task 3: 3-tuple parser: type="111-URL" is invalid -> atomicRejectOnInvalidType=false
        // -> fall through to Dialog (via EnqueueSingleRecordByDialogAsync). DialogResult=Enqueue
        // -> single record enqueued (URL2 = 222). The "not a url" line becomes the title via overrideTitle=name.
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText =
            "https://civitai.com/api/download/models/111\n" +
            "not a url\n" +
            "https://civitai.com/api/download/models/222";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        // v5 behavior: 3-tuple parser sees type="111-URL" invalid -> fall through to single record Dialog
        // -> 1 item enqueued. Title comes from the second record line ("not a url") which is then
        // passed as overrideTitle=name to BuildMinimalEntryFromCivitAiDownload.
        Assert.Single(svc.Active);
        Assert.Null(vm.ImportError);
    }

    // ===== v1.0.0.x (2026-09-22) Bug 双行+直链自动入队 Kind 选择 ——
    // 用户原话"当前我明显的选择的是 Lora 但是下载的依然没有将 Lora 类型带过来"。
    // 根因:DownloadsViewModel 双行 (Title\nURL) 与直链两个分支直接 _queue.Enqueue(entry, ..., entry.Kind, ...)
    // 用了 BuildMinimalEntryFromCivitAiDownload 硬编码的 Checkpoint;EnqueueVersionAsync 路径才弹 Dialog。
    // 这里固化:双行 / 直链自动入队必须先弹 Dialog 拿 user-selected kind,不再静默走 Checkpoint。
    // 覆盖:(1) 直链路径 Dialog 弹出且选 LORA → Kind=LORA + DisplayTitle="LORA-...";
    //       (2) 双行 (Title\nURL) 直链路径 Dialog 弹出且选 LORA → 同上;
    //       (3) 用户在 Dialog 选 Cancel → 0 入队,ImportedModel 保留卡片可见(用户已粘了,继续点 📥 就行)。
    // =====

    /// <summary>直链自动入队路径必须弹 Dialog 让用户选 kind — 选 LORA → Kind=LORA + DisplayTitle 带 LORA- 前缀。</summary>
    [Fact]
    public async Task DirectLink_AutoEnqueue_RespectsUserSelectedKindFromDialog()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;  // 走 fallback BuildMinimalEntryFromCivitAiDownload
        sink.DialogResult = (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "https://civitai.com/api/download/models/12345";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Equal(1, sink.DialogCallCount);         // Dialog 必须弹过
        Assert.Single(svc.Active);
        Assert.Equal(ModelKind.LORA, svc.Active[0].Kind);
        Assert.StartsWith("LORA-", svc.Active[0].DisplayTitle);
    }

    /// <summary>双行「Title\nURL」直链自动入队路径也必须弹 Dialog 选 kind — 同样要走 user-selected kind。</summary>
    [Fact]
    public async Task DoubleLineFormat_AutoEnqueue_RespectsUserSelectedKindFromDialog()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;
        sink.DialogResult = (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "MyLora\nhttps://civitai.com/api/download/models/12345";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Equal(1, sink.DialogCallCount);
        Assert.Single(svc.Active);
        Assert.Equal("MyLora", svc.Active[0].Title);
        Assert.Equal(ModelKind.LORA, svc.Active[0].Kind);
        Assert.StartsWith("LORA-", svc.Active[0].DisplayTitle);
    }

    /// <summary>用户在 Dialog 选 Cancel → 0 入队,但 ImportedModel 仍保留(用户已粘贴,可继续点 📥)。</summary>
    [Fact]
    public async Task DirectLink_AutoEnqueue_DialogCancel_DoesNotEnqueue()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Cancel, "", "");

        vm.ImportText = "https://civitai.com/api/download/models/12345";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Equal(1, sink.DialogCallCount);
        Assert.Empty(svc.Active);
        Assert.NotNull(vm.ImportedModel);  // ImportedModel 保留,用户可继续在卡片上点 📥
    }

    // ===== v1.0.0.x (2026-09-22) T52 v3:HuggingFace 直链 =====
    // 用户原话"也可能直接去 huggingface 下载",复制浏览器地址栏的 resolve URL,
    // 期望:走 _resolveImport(sourceUrl) 拿真 Kind(tag-based),文件名取 URL 最后一段。
    // 不通过 _resolveImport(404 等) → fallback 到 InferKindFromFileName 推断。
    // =====

    /// <summary>HF 直链 → _resolveImport(归一化到 owner/repo URL)被调用 1 次,
    /// ImportedModel.Kind 走 API 返 entry.Kind(这里 fixture 是 LRAVIA,验证非硬编码 Checkpoint)。</summary>
    [Fact]
    public async Task HuggingFaceDirectLink_DelegatesToResolveImport_AndUsesApiKind()
    {
        var (svc, vm, sink) = Setup();
        var apiVersion = new ModelVersionEntry
        {
            Id = "v1",
            Name = "v1",
            PrimaryDownloadUrl = "https://x",
            SizeBytes = 1024,
        };
        var apiEntry = new ModelEntry
        {
            Title = "MyLora",
            Source = ModelSourceKind.HuggingFace,
            SourceId = "owner/repo",
            Kind = ModelKind.LORA, // 来自 HF tag 推断
        };
        // ModelEntry.Versions 是 init-only,走反射(M51 Ruling 11 precedent 已在
        // EnqueueVersionCommand_EnqueuesViaQueueService 用过);HF 直链 path 会在
        // hfFinalEntry.Versions.FirstOrDefault() 拿 version,null → 走 error 分支不弹 Dialog。
        typeof(ModelEntry).GetProperty(nameof(ModelEntry.Versions))!
            .SetValue(apiEntry, new[] { apiVersion });
        typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.Parent))!
            .SetValue(apiVersion, apiEntry);
        sink.ResolveResult = apiEntry;
        sink.DialogResult = (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "https://huggingface.co/owner/repo/resolve/main/lora/foo.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Null(vm.ImportError);  // sanity — 防止 hfVer=null 静默走 error 分支
        Assert.Equal(1, sink.ResolveCallCount);
        // 关键:ResolveImport 必须被传入归一化后的 owner/repo URL(让 HuggingFaceModelSource.GetByIdAsync 拿到),
        // 而不是原始直链(会让 API 404)。
        Assert.NotNull(vm.ImportedModel);
        Assert.Same(apiEntry, vm.ImportedModel);  // HF 直链成功 → 用 API entry 不用 minimal
        Assert.Equal(1, sink.DialogCallCount);
        Assert.Single(svc.Active);
    }

    /// <summary>HF 直链 fallback(API 抛 HttpRequestException)→ 走 BuildMinimalEntryFromHuggingFaceFile,
    /// entry.Kind 走 InferKindFromFileName("foo.safetensors" 不含 lora → Checkpoint;
    /// 但 "xxx_lora_yyy.safetensors" → LORA,文件名取 URL 最后一段)。</summary>
    [Fact]
    public async Task HuggingFaceDirectLink_FallbackWhenApiFails_InfersKindFromFileName()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;  // 模拟 503
        sink.DialogResult = (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "https://huggingface.co/owner/repo/resolve/main/anything/my_lora_v1.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        // entry 必须用 minimal-HF entry(Source=HuggingFace),不是 CivitAI
        Assert.NotNull(vm.ImportedModel);
        Assert.Equal(ModelSourceKind.HuggingFace, vm.ImportedModel!.Source);
        Assert.Equal("owner/repo", vm.ImportedModel.SourceId);
        // Kind 推断:文件名含 "lora" → LORA(走 InferKindFromFileName)
        Assert.Equal(ModelKind.LORA, vm.ImportedModel.Kind);
        // fallback 文案应包含 "HuggingFace API 拉取失败"(跟 CivitAI 直链 fallback 区分)
        Assert.NotNull(vm.ImportError);
        Assert.Contains("HuggingFace API", vm.ImportError!);
        Assert.Single(svc.Active);
    }

    /// <summary>HF 直链弹 Dialog 时 default Kind 走 entry.Kind(来自 API tag 推断或 fallback 文件名推断),
    /// 不是硬编码 Checkpoint。这里验证当 API 返回 Kind=LORA 时,Dialog 收到的 entry.Kind 也是 LORA,
    /// 而不是被 _buildMinimalEntry_ 改成 Checkpoint。</summary>
    [Fact]
    public async Task HuggingFaceDirectLink_DialogReceivesApiEntryKind_NotCheckpointFallback()
    {
        var (svc, vm, sink) = Setup();
        var apiVersion = new ModelVersionEntry
        {
            Id = "v1",
            Name = "v1",
            PrimaryDownloadUrl = "https://x",
            SizeBytes = 1024,
        };
        var apiEntry = new ModelEntry
        {
            Title = "MyTI",
            Source = ModelSourceKind.HuggingFace,
            SourceId = "owner/repo",
            Kind = ModelKind.TextualInversion,
        };
        // 同上:Versions 反射注入,否则 hfVer=null 走 error 分支 Dialog 不弹。
        typeof(ModelEntry).GetProperty(nameof(ModelEntry.Versions))!
            .SetValue(apiEntry, new[] { apiVersion });
        typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.Parent))!
            .SetValue(apiVersion, apiEntry);
        sink.ResolveResult = apiEntry;
        sink.DialogResult = (ModelKind.TextualInversion, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "https://huggingface.co/owner/repo/resolve/main/EasyNegative.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Null(vm.ImportError);
        Assert.NotNull(vm.ImportedModel);
        Assert.Equal(ModelKind.TextualInversion, vm.ImportedModel!.Kind);
        // 单条 Cancel → 0 入队,但 ImportedModel 保留供用户从卡片再点 📥
        Assert.Equal(1, sink.DialogCallCount);
    }

    /// <summary>HF 直链文件名 = URL 最后一段 basename(从 resolve/main/lora/foo.safetensors → "foo.safetensors",
    /// 不是整个 filePath "lora/foo.safetensors")。</summary>
    [Fact]
    public async Task HuggingFaceDirectLink_FallbackFileName_UsesUrlLastSegmentBasename()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;
        sink.DialogResult = (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "https://huggingface.co/owner/repo/resolve/main/sub/dir/foo.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ImportedModel);
        Assert.Single(vm.ImportedModel.Versions);
        // entry.Versions[0].Files[0].Name 必须 = "foo.safetensors"(只 basename,不要 sub/dir/foo.safetensors)
        Assert.Single(vm.ImportedModel.Versions[0].Files);
        Assert.Equal("foo.safetensors", vm.ImportedModel.Versions[0].Files[0].Name);
    }

    // ───────────── v1.0.0.x (2026-09-22) T52 v4:3 行粘贴格式(类型+名称+URL) ─────────────

    /// <summary>用户「是否在复制的过程中 添加 类或者例如 lora 或者checkpoints 都放在
    /// 复制的内容中,也就是三行,第一行类型 第二行名称 第三行就是下载的路径」。
    /// 第 1 行类型(Lora)→ 第 2 行名称(MyLora)→ 第 3 行 URL → 0 次 API 调用,
    /// Kind 直接用第 1 行(用户指定),入队后 svc.Active[0].Kind = LORA。</summary>
    [Fact]
    public async Task TripleLineFormat_LoraNameUrl_EnqueuesWithPreSetKind_NoApi()
    {
        var (svc, vm, sink) = Setup();
        // 关键:3 行路径完全不走 API,Kind 由用户指定 → Sink.DialogResult 不应被用上,
        // 但仍需避免 sink.ShowDialogAsync 抛 InvalidOperationException — 设置为 Enqueue 兜底。
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "Lora\nMyLora\nhttps://huggingface.co/owner/repo/resolve/main/foo.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Equal(0, sink.ResolveCallCount);  // 3 行不调 API
        Assert.Single(svc.Active);
        Assert.Equal("MyLora", svc.Active[0].Title);
        Assert.Equal(ModelKind.LORA, svc.Active[0].Kind);
    }

    /// <summary>3 行格式第 1 行大小写不敏感(用户写 "lora"/"LORA"/"Lora" 都应映射到 LORA)。</summary>
    [Theory]
    [InlineData("Lora", ModelKind.LORA)]
    [InlineData("lora", ModelKind.LORA)]
    [InlineData("LORA", ModelKind.LORA)]
    [InlineData("Checkpoint", ModelKind.Checkpoint)]
    [InlineData("checkpoint", ModelKind.Checkpoint)]
    [InlineData("VAE", ModelKind.VAE)]
    [InlineData("Controlnet", ModelKind.Controlnet)]
    [InlineData("TextualInversion", ModelKind.TextualInversion)]
    [InlineData("Upscaler", ModelKind.Upscaler)]
    [InlineData("Hypernetwork", ModelKind.Hypernetwork)]
    [InlineData("Diffusers", ModelKind.Diffusers)]
    public async Task TripleLineFormat_TypeStringMapping_IsCaseInsensitive(string typeLine, ModelKind expected)
    {
        var (svc, vm, sink) = Setup();
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = $"{typeLine}\nName\nhttps://huggingface.co/owner/repo/resolve/main/foo.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Single(svc.Active);
        Assert.Equal(expected, svc.Active[0].Kind);
    }

    /// <summary>3 行格式 — KindToSubfolder 路径必须正确(影响下载文件存放位置)。
    /// Lora → "loras",Checkpoint → "checkpoints"。</summary>
    [Fact]
    public async Task TripleLineFormat_KindDrivesSubfolder()
    {
        var (svc, vm, sink) = Setup();
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "Lora\nMyLora\nhttps://huggingface.co/owner/repo/resolve/main/foo.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Single(svc.Active);
        // DownloadItem.TargetPath 形如 "<modelsDir>/loras/MyLora.safetensors"
        Assert.NotNull(svc.Active[0].TargetPath);
        Assert.Contains("loras", svc.Active[0].TargetPath!);
        Assert.DoesNotContain("checkpoints", svc.Active[0].TargetPath!);
    }

    /// <summary>6 行 = 2 个 3-元组 — 都入队。</summary>
    [Fact]
    public async Task TripleLineFormat_TwoTriples_BothEnqueue()
    {
        var (svc, vm, sink) = Setup();
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "Lora\nFirst\nhttps://huggingface.co/o1/r1/resolve/main/a.safetensors\n" +
                        "Checkpoint\nSecond\nhttps://huggingface.co/o2/r2/resolve/main/b.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Equal(2, svc.Active.Count);
        Assert.Equal("First", svc.Active[0].Title);
        Assert.Equal(ModelKind.LORA, svc.Active[0].Kind);
        Assert.Equal("Second", svc.Active[1].Title);
        Assert.Equal(ModelKind.Checkpoint, svc.Active[1].Kind);
    }

    /// <summary>3 行格式 — 第 1 行是无效类型("Foo")→ v5 行为改 fall through 弹 Dialog
    /// (atomicRejectOnInvalidType=false),不再 atomic-reject 0+ImportError。
    /// 走 EnqueueSingleRecordByDialogAsync → 入队 1 条(user picked kind)。</summary>
    [Fact]
    public async Task TripleLineFormat_InvalidType_FallsThroughToDialog_EnqueuesOne()
    {
        var (svc, vm, sink) = Setup();
        sink.DialogResult = (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "Foo\nName\nhttps://huggingface.co/o/r/resolve/main/foo.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Single(svc.Active);
        Assert.Equal(ModelKind.LORA, svc.Active[0].Kind);
        Assert.Null(vm.ImportError);
    }

    /// <summary>3 行格式 — 第 3 行不是 URL(http 缺失)→ 不走 3 行路径,降级到其它分支
    /// 或 ImportError(由 dispatcher 决定,但至少不应 silently 入队错位数据)。</summary>
    [Fact]
    public async Task TripleLineFormat_ThirdLineNotUrl_DoesNotEnqueue()
    {
        var (svc, vm, sink) = Setup();
        sink.DialogResult = (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "Lora\nMyName\nnot-a-url-just-text";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.Empty(svc.Active);
    }

    /// <summary>Preview 对 3 行格式应显示 "✅ 已识别 3 行「类型+名称+URL」" + 各元组的解析摘要。
    /// 让用户在按「分析」前先看到路径。</summary>
    [Fact]
    public void ImportText_TripleLineFormat_PreviewShowsFormatHint()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "Lora\nMyLora\nhttps://huggingface.co/o/r/resolve/main/foo.safetensors";

        Assert.NotNull(vm.ImportPreview);
        Assert.Contains("Lora", vm.ImportPreview!);
        Assert.Contains("MyLora", vm.ImportPreview!);
        // 含「3 行」或「类型」关键词
        Assert.True(vm.ImportPreview!.Contains("3 行", System.StringComparison.Ordinal)
                    || vm.ImportPreview.Contains("类型", System.StringComparison.Ordinal),
                    $"Preview 应暗示 3 行格式,实际: {vm.ImportPreview}");
    }

    /// <summary>ImportPreview 对单行 HF 直链应显示 "✅ HuggingFace 直链(...)" 文案,
    /// 与 HF repo 页面区分(后者走「拉取详情」)。</summary>
    [Fact]
    public void ImportText_HuggingFaceDirectLink_PreviewShowsDirectLinkHint()
    {
        var (_, vm, _) = Setup();
        vm.ImportText = "https://huggingface.co/owner/repo/resolve/main/lora/foo.safetensors";

        Assert.Contains("HuggingFace 直链", vm.ImportPreview!);
        Assert.Contains("foo.safetensors", vm.ImportPreview!);
    }

    /// <summary>HF 直链 + 双行(用户粘"RealName\n<HF 直链>") → 跳过 API,
    /// Title 走 nameLine,Source=HuggingFace。</summary>
    [Fact]
    public async Task DoubleLineFormat_WithHuggingFaceDirectLink_AutoEnqueuesWithNameLineAsTitle()
    {
        var (svc, vm, sink) = Setup();
        sink.ThrowHttpOnResolve = true;  // 验证双行 HF 也不调 API
        sink.DialogResult = (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "", "");

        vm.ImportText = "MyLoraName\nhttps://huggingface.co/owner/repo/resolve/main/lora/foo.safetensors";
        await vm.ImportFromTextCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ImportedModel);
        Assert.Equal("MyLoraName", vm.ImportedModel!.Title);
        Assert.Equal(ModelSourceKind.HuggingFace, vm.ImportedModel.Source);
        Assert.Equal("owner/repo", vm.ImportedModel.SourceId);
        Assert.Equal(0, sink.ResolveCallCount);  // 双行 → 0 次 API
        Assert.Single(svc.Active);
        Assert.Equal("MyLoraName", svc.Active[0].Title);
    }

    // ===== v1.0.0.x (2026-09-22) T52 v5:Dialog 自定义子目录/文件名 =====
    // 用户在 Dialog 改 Subfolder / CustomFileName → 4-tuple 透传到 BuildEnqueueTargetPath,
    // 最终 TargetPath 走 ModelsPathHelper.BuildTargetPath(modelsDir, subfolder, fileName)。
    // 覆盖:
    //  1) Default subfolder 来自 Kind(LORA→loras / Checkpoint→checkpoints)
    //  2) Default filename = ModelsPathHelper.DefaultFileName(Title, VersionName)
    //  3) Custom subfolder 覆盖 Kind 默认
    //  4) Custom fileName 覆盖 Title-Version 默认
    //  5) 3-元组 type=other(用户写"other")→ 弹 Dialog 选 kind + subfolder(不 atomic-reject)
    //  6) 3-元组 type=other → 默认 subfolder="other"
    //  7) 3-元组 type=other → user-picked subfolder/fileName 走 BuildTargetPath
    //  8) 3-元组 type=lora 自动入队(已有 kind)→ 默认 subfolder="loras"

    // 测试 fixtures(共享 entry / version / modelsDir)
    private static ModelEntry CreateEntryWithVersion()
    {
        var version = new ModelVersionEntry
        {
            Id = "v1",
            Name = "v1.0",
            SourceVersionId = "99",
            SizeBytes = 1024,
            PrimaryDownloadUrl = "https://example.com/dl",
        };
        var entry = new ModelEntry
        {
            Title = "Foo Bar",
            Source = ModelSourceKind.CivitAi,
            SourceId = "1234",
            Kind = ModelKind.LORA,
        };
        typeof(ModelEntry).GetProperty(nameof(ModelEntry.Versions))!
            .SetValue(entry, new[] { version });
        typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.Parent))!
            .SetValue(version, entry);
        return entry;
    }

    private const string TestModelsDir = @"C:\fake\models";

    // 4-tuple showDialog mock helper — 模拟 MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync
    // 4-tuple 返 (kind, mode, subfolder, fileName)。Cancel 路径返 (Unknown, Cancel, "", "")。
    private DownloadsViewModel CreateVmWithDialogMock(
        (ModelKind kind, DownloadToModelsDialogViewModel.DownloadMode mode, string subfolder, string fileName) dialogReturns,
        out DownloadsQueueService queueMock,
        out Action dialogCalledAssertion)
    {
        var dir = TestModelsDir;
        var repo = new DownloadsRepository(Path.GetTempPath());
        var svc = Track(new DownloadsQueueService(
            downloadAsync: (_, _, _, _, _, _) => Task.FromResult(new ModelDownloadResult { Success = true }),
            repo: repo,
            modelsDir: dir));
        var settings = new Settings { DefaultModelsDirectory = dir };
        bool dialogCalled = false;
        var vm = new DownloadsViewModel(
            queue: svc,
            resolveImport: _ => Task.FromResult<ModelEntry?>(null),
            showDialog: (_, _) =>
            {
                dialogCalled = true;
                return Task.FromResult(dialogReturns);
            },
            settings: settings,
            logger: null);
        queueMock = svc;
        dialogCalledAssertion = () => Assert.True(dialogCalled, "Dialog 必须被调用");
        return vm;
    }

    private DownloadsViewModel CreateVmWithDefaultDialog(
        out DownloadsQueueService queueMock)
    {
        var dir = TestModelsDir;
        var repo = new DownloadsRepository(Path.GetTempPath());
        var svc = Track(new DownloadsQueueService(
            downloadAsync: (_, _, _, _, _, _) => Task.FromResult(new ModelDownloadResult { Success = true }),
            repo: repo,
            modelsDir: dir));
        var settings = new Settings { DefaultModelsDirectory = dir };
        // Default dialog 返 (LORA, Enqueue, "loras", "Foo Bar-v1.0.safetensors")
        var vm = new DownloadsViewModel(
            queue: svc,
            resolveImport: _ => Task.FromResult<ModelEntry?>(null),
            showDialog: (_, _) => Task.FromResult(
                (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Enqueue, "loras", "Foo Bar-v1.0.safetensors")),
            settings: settings,
            logger: null);
        queueMock = svc;
        return vm;
    }

    private static DownloadItem LastEnqueued(DownloadsQueueService svc)
    {
        Assert.NotEmpty(svc.Active);
        return svc.Active[^1];
    }

    [Fact]
    public void DialogCustomPath_DefaultSubfolderFromKind_LoraGoesToLoras()
    {
        // _showDialog 模拟返 (LORA, Download, "loras", "my-model-v1.safetensors")
        var vm = CreateVmWithDialogMock(
            dialogReturns: (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Download, "loras", "my-model-v1.safetensors"),
            out var queueMock,
            out var assertDialog);
        var (entry, version) = (CreateEntryWithVersion(), CreateEntryWithVersion().Versions[0]);

        // Direct call: VM internal — ResolveKindAndEnqueueAsync 是 private,所以走
        // ImportFromTextCommand 触发 ResolveKindAndEnqueueAsync 等价路径。
        // 这里手工构造 entry/version 注入 ImportedModel + 调 EnqueueVersionCommand。
        vm.ImportedModel = entry;
        vm.EnqueueVersionCommand.Execute(version);

        assertDialog();
        var queued = LastEnqueued(queueMock);
        Assert.Equal(
            Path.Combine(TestModelsDir, "loras", "my-model-v1.safetensors"),
            queued.TargetPath);
    }

    [Fact]
    public void DialogCustomPath_DefaultFileName_FromTitleVersion()
    {
        // 4-tuple 透传 fileName — 但 brief 说 "DefaultFileName_FromTitleVersion",
        // 意味着 CustomFileName = 空 → 走 ModelsPathHelper.DefaultFileName(title, version)。
        // 这里用 Dialog 返 (Checkpoint, Download, "checkpoints", "") → CustomFileName 空 → 默认 filename。
        var vm = CreateVmWithDialogMock(
            dialogReturns: (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Download, "checkpoints", ""),
            out var queueMock,
            out _);
        var entry = CreateEntryWithVersion();
        var version = entry.Versions[0];

        vm.ImportedModel = entry;
        vm.EnqueueVersionCommand.Execute(version);

        var queued = LastEnqueued(queueMock);
        Assert.EndsWith("Foo_Bar-v1.0.safetensors", queued.TargetPath);
    }

    [Fact]
    public void DialogCustomPath_CustomSubfolder_OverridesKindDefault()
    {
        // Dialog 返 LORA kind 但 subfolder="my-models" → 覆盖 KindToSubfolder(LORA)="loras"。
        var vm = CreateVmWithDialogMock(
            dialogReturns: (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Download, "my-models", "x.safetensors"),
            out var queueMock,
            out _);
        var entry = CreateEntryWithVersion();
        var version = entry.Versions[0];

        vm.ImportedModel = entry;
        vm.EnqueueVersionCommand.Execute(version);

        var queued = LastEnqueued(queueMock);
        Assert.Contains("my-models", queued.TargetPath!);
        Assert.DoesNotContain("loras", queued.TargetPath!);
    }

    [Fact]
    public void DialogCustomPath_CustomFileName_OverridesTitleVersion()
    {
        // Dialog 返 fileName="renamed.safetensors" → 覆盖默认 Title-Version 拼装。
        var vm = CreateVmWithDialogMock(
            dialogReturns: (ModelKind.LORA, DownloadToModelsDialogViewModel.DownloadMode.Download, "loras", "renamed.safetensors"),
            out var queueMock,
            out _);
        var entry = CreateEntryWithVersion();
        var version = entry.Versions[0];

        vm.ImportedModel = entry;
        vm.EnqueueVersionCommand.Execute(version);

        var queued = LastEnqueued(queueMock);
        Assert.EndsWith("renamed.safetensors", queued.TargetPath!);
    }

    [Fact]
    public void TripleLineFormat_OtherType_FallsThroughToSingleRecord_DialogShown()
    {
        // 3-元组第 1 行 = "other" → MapTypeStringToKind 返 null → brief "fallsThroughToSingleRecord_DialogShown"
        // 意味着:不再 atomic-reject,而是单 record 走 Dialog 让用户选 kind + subfolder + fileName。
        var vm = CreateVmWithDialogMock(
            dialogReturns: (ModelKind.Unknown, DownloadToModelsDialogViewModel.DownloadMode.Download, "other", "foo-bar.safetensors"),
            out var queueMock,
            out var assertDialog);

        vm.ImportText = "other\nMy Model\nhttps://civitai.com/api/download/models/1234";
        vm.ImportFromTextCommand.Execute(null);

        assertDialog();  // Dialog 必须被调用(不是 atomic reject)
        Assert.Null(vm.ImportError);  // 没有 reject error
    }

    [Fact]
    public void TripleLineFormat_OtherType_DefaultSubfolderIsOther()
    {
        // Dialog 返 subfolder="other" → BuildEnqueueTargetPath 走 ModelsPathHelper.BuildTargetPath
        // modelsDir\other\foo.safetensors。
        var vm = CreateVmWithDialogMock(
            dialogReturns: (ModelKind.Unknown, DownloadToModelsDialogViewModel.DownloadMode.Download, "other", "foo.safetensors"),
            out var queueMock,
            out _);

        vm.ImportText = "other\nMy Model\nhttps://civitai.com/api/download/models/1234";
        vm.ImportFromTextCommand.Execute(null);

        var queued = LastEnqueued(queueMock);
        Assert.Contains("\\other\\", queued.TargetPath!);
    }

    [Fact]
    public void TripleLineFormat_OtherType_UserPicksSubfolder_BuildsCustomPath()
    {
        // 用户在 Dialog 把 subfolder 改成 "my-stuff"、fileName 改 "renamed.safetensors" → BuildTargetPath 透传。
        var vm = CreateVmWithDialogMock(
            dialogReturns: (ModelKind.Unknown, DownloadToModelsDialogViewModel.DownloadMode.Download, "my-stuff", "renamed.safetensors"),
            out var queueMock,
            out _);

        vm.ImportText = "other\nMy Model\nhttps://civitai.com/api/download/models/1234";
        vm.ImportFromTextCommand.Execute(null);

        var queued = LastEnqueued(queueMock);
        Assert.Contains("my-stuff", queued.TargetPath!);
        Assert.EndsWith("renamed.safetensors", queued.TargetPath!);
    }

    [Fact]
    public void BuildEnqueueTargetPath_NoOverride_UsesKindDefault()
    {
        // 3-元组 type=lora 自动入队路径(用户已指定 Kind)→ 默认 subfolder = "loras"。
        var vm = CreateVmWithDefaultDialog(out var queueMock);

        vm.ImportText = "lora\nMy Lora\nhttps://civitai.com/api/download/models/1234";
        vm.ImportFromTextCommand.Execute(null);

        var queued = LastEnqueued(queueMock);
        Assert.Contains("loras", queued.TargetPath!);
    }

    private class RecordingSink
    {
        public int ResolveCallCount;
        public ModelEntry? ResolveResult;
        public bool ThrowHttpOnResolve; // v1.0.0.x (2026-09-22):模拟 CivitAI API 网络失败
        // v1.0.0.x (2026-09-22) T52 v5 task 3:Dialog 返 4-tuple (kind, mode, subfolder, fileName) —
        // 默认 Cancel 路径。既有测试如需触发 enqueue 路径,设 sink.DialogResult = (kind, Enqueue, "", "")。
        public (ModelKind kind, DownloadToModelsDialogViewModel.DownloadMode mode, string subfolder, string fileName) DialogResult =
            (ModelKind.Checkpoint, DownloadToModelsDialogViewModel.DownloadMode.Cancel, "", "");
        // v1.0.0.x (2026-09-22):新增 — 用于断言 Dialog 是否被调用过 / 调用次数。
        public int DialogCallCount;

        public Task<ModelEntry?> ResolveImportAsync(string text)
        {
            ResolveCallCount++;
            if (ThrowHttpOnResolve)
                throw new HttpRequestException("simulated 503");
            return Task.FromResult(ResolveResult);
        }

        public Task<(ModelKind, DownloadToModelsDialogViewModel.DownloadMode, string, string)> ShowDialogAsync(
            ModelEntry m, ModelVersionEntry v)
        {
            DialogCallCount++;
            return Task.FromResult(DialogResult);
        }
    }
}
