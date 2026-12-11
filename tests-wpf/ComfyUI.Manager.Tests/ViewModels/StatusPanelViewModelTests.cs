using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;
using EnvModel = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// 4 个 inline 状态面板 / 系统状态 VM 的状态机测试。
///
/// <para>背景(2026-12-06 覆盖盘点):这几个类型此前在测试目录里<b>零引用</b> ——
/// <c>ComfyUIManagerStatusViewModel</c> / <c>LocalNodeInstallStatusViewModel</c> /
/// <c>CommonNodeDownloadStatusViewModel</c> / <c>SystemStatusViewModel</c>。
/// 而它们正是第一阶段 UI 优化(状态面板改 SurfaceBrush/OutlineBrush、G6 红绿黄状态条、
/// 系统状态页「备选」徽章)所依赖的状态机 —— 面板写错不会抛异常,只会让界面
/// 「显示了但状态不对」「失败也自动收起了」,这类缺陷只有跑起来才看得见。</para>
///
/// <para>三块 inline 面板 VM 结构几乎相同但有两处真实差异,本文件逐条钉住:</para>
/// <list type="bullet">
///   <item><b>StatusText 是否带 env 前缀</b>:<c>ComfyUIManagerStatus</c> /
///         <c>LocalNodeInstallStatus</c> 有 env 上下文,前缀 <c>"&lt;env&gt; — "</c>;
///         <c>CommonNodeDownloadStatus</c>(Settings 里下载到本地节点目录)没有 env 上下文,
///         StatusText 就是原始行 —— 两者混用会让用户分不清是哪个环境的进度。</item>
///   <item><b>日志上限不同</b>:<c>ComfyUIManagerStatus</c> 200 行,
///         <c>LocalNodeInstallStatus</c> / <c>CommonNodeDownloadStatus</c> 300 行。
///         批量安装要刷几百行,上限太低会截掉用户最关心的失败行。</item>
/// </list>
///
/// <para>失败语义同样重要:<c>Fail()</c> 必须让面板<b>留在原地</b>等用户手动关
/// (EnvironmentListViewModel 里是 <c>if (result.Success) { … Hide(); }</c>,
/// 失败分支不收面板),所以 <c>Fail()</c> 之后 <c>IsVisible</c> 必须是 true。</para>
/// </summary>
public class StatusPanelViewModelTests
{
    private static EnvModel MakeEnv(string name = "测试环境") => new() { Name = name };

    // ── ComfyUIManagerStatusViewModel ──────────────────────────────────────

    [Fact]
    public void ComfyUiManager_Begin_ShowsPanelAndClearsPreviousState()
    {
        var vm = new ComfyUIManagerStatusViewModel(MakeEnv());
        vm.Begin();
        vm.Report("第一行日志");
        vm.Fail("装失败了");

        // 重跑一次:Begin 必须把上一次的错误 / 日志 / 完成标记全部清干净,
        // 否则上一次的失败提示会挂在新一轮进度上。
        vm.Begin();

        Assert.True(vm.IsVisible);
        Assert.False(vm.IsComplete);
        Assert.Null(vm.Error);
        Assert.False(vm.HasError);
        Assert.Empty(vm.LogLines);
        Assert.Equal("准备开始...", vm.StatusText);
    }

    [Fact]
    public void ComfyUiManager_Report_PrefixesEnvNameAndAppendsLogLine()
    {
        var env = MakeEnv("SDXL 环境");
        var vm = new ComfyUIManagerStatusViewModel(env);
        vm.Begin();

        vm.Report("正在 clone 仓库");

        Assert.Single(vm.LogLines);
        Assert.Equal("正在 clone 仓库", vm.LogLines[0]);
        Assert.Contains(env.Name, vm.StatusText);
        Assert.Contains("正在 clone 仓库", vm.StatusText);
        // 带前缀 ⇒ 不等于原始行(与无 env 上下文的 CommonNodeDownload 形成对照)。
        Assert.NotEqual("正在 clone 仓库", vm.StatusText);
    }

    [Fact]
    public void ComfyUiManager_Report_KeepsOnlyLast200Lines()
    {
        var vm = new ComfyUIManagerStatusViewModel(MakeEnv());
        vm.Begin();

        for (var i = 1; i <= 201; i++) vm.Report($"line-{i}");

        Assert.Equal(200, vm.LogLines.Count);
        // 丢的是**最早**的那一行(RemoveAt(0)),不是最新的一行。
        Assert.Equal("line-2", vm.LogLines[0]);
        Assert.Equal("line-201", vm.LogLines[^1]);
    }

    [Fact]
    public void ComfyUiManager_Fail_KeepsPanelVisibleAndRecordsReason()
    {
        var vm = new ComfyUIManagerStatusViewModel(MakeEnv());
        vm.Begin();

        vm.Fail("git clone 失败:网络不通");

        Assert.Equal("git clone 失败:网络不通", vm.Error);
        Assert.True(vm.HasError);
        // 失败后面板必须留在原地等用户手动关(EnvironmentListViewModel 只在
        // result.Success 分支里 Hide)。
        Assert.True(vm.IsVisible);
        Assert.True(vm.IsComplete);
        Assert.Contains("git clone 失败:网络不通", vm.StatusText);
    }

    [Fact]
    public void ComfyUiManager_Complete_ClearsErrorAndMarksComplete()
    {
        var vm = new ComfyUIManagerStatusViewModel(MakeEnv());
        vm.Begin();
        vm.Fail("先失败一次");

        vm.Complete("ComfyUI Manager 安装完成");

        Assert.True(vm.IsComplete);
        Assert.Null(vm.Error);
        Assert.False(vm.HasError);
        Assert.Contains("ComfyUI Manager 安装完成", vm.StatusText);
    }

    [Fact]
    public void ComfyUiManager_Hide_ResetsEverything()
    {
        var vm = new ComfyUIManagerStatusViewModel(MakeEnv());
        vm.Begin();
        vm.Report("日志");
        vm.Complete("完成");

        vm.Hide();

        Assert.False(vm.IsVisible);
        Assert.False(vm.IsComplete);
        Assert.Null(vm.Error);
        Assert.False(vm.HasError);
        Assert.Empty(vm.LogLines);
        Assert.Equal("准备开始...", vm.StatusText);
    }

    [Fact]
    public void ComfyUiManager_Report_RaisesStatusTextChanged()
    {
        var vm = new ComfyUIManagerStatusViewModel(MakeEnv());
        vm.Begin();
        var raised = new List<string>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        vm.Report("一行");

        Assert.Contains(nameof(ComfyUIManagerStatusViewModel.StatusText), raised);
    }

    // ── LocalNodeInstallStatusViewModel ────────────────────────────────────

    [Fact]
    public void LocalNodeInstall_Report_KeepsOnlyLast300Lines()
    {
        var vm = new LocalNodeInstallStatusViewModel(MakeEnv());
        vm.Begin();

        for (var i = 1; i <= 301; i++) vm.Report($"line-{i}");

        Assert.Equal(300, vm.LogLines.Count);
        Assert.Equal("line-2", vm.LogLines[0]);
        Assert.Equal("line-301", vm.LogLines[^1]);
    }

    [Fact]
    public void LocalNodeInstall_Begin_AfterFailure_ClearsError()
    {
        var vm = new LocalNodeInstallStatusViewModel(MakeEnv());
        vm.Begin();
        vm.Fail("3 个节点装失败");

        vm.Begin();

        Assert.Null(vm.Error);
        Assert.False(vm.HasError);
        Assert.False(vm.IsComplete);
        Assert.True(vm.IsVisible);
    }

    [Fact]
    public void LocalNodeInstall_Fail_KeepsPanelVisibleForManualDismiss()
    {
        var vm = new LocalNodeInstallStatusViewModel(MakeEnv());
        vm.Begin();

        vm.Fail("2/5 个节点失败");

        Assert.True(vm.IsVisible);
        Assert.True(vm.HasError);
        Assert.Equal("2/5 个节点失败", vm.Error);
    }

    // ── CommonNodeDownloadStatusViewModel(无 env 上下文)─────────────────────

    [Fact]
    public void CommonNodeDownload_Report_DoesNotPrefixEnvName()
    {
        var vm = new CommonNodeDownloadStatusViewModel();
        vm.Begin();

        vm.Report("已下载 ryanfoo 节点");

        // 与另两个面板的关键差异:StatusText 就是原始行,不加任何前缀。
        Assert.Equal("已下载 ryanfoo 节点", vm.StatusText);
        Assert.Single(vm.LogLines);
        Assert.Equal("已下载 ryanfoo 节点", vm.LogLines[0]);
    }

    [Fact]
    public void CommonNodeDownload_Report_KeepsOnlyLast300Lines()
    {
        var vm = new CommonNodeDownloadStatusViewModel();
        vm.Begin();

        for (var i = 1; i <= 301; i++) vm.Report($"line-{i}");

        Assert.Equal(300, vm.LogLines.Count);
        Assert.Equal("line-2", vm.LogLines[0]);
        Assert.Equal("line-301", vm.LogLines[^1]);
    }

    [Fact]
    public void CommonNodeDownload_Fail_KeepsPanelVisibleAndRecordsReason()
    {
        var vm = new CommonNodeDownloadStatusViewModel();
        vm.Begin();

        vm.Fail("下载失败:磁盘空间不足");

        Assert.True(vm.IsVisible);
        Assert.True(vm.HasError);
        Assert.Equal("下载失败:磁盘空间不足", vm.Error);
        Assert.Equal("下载失败:磁盘空间不足", vm.StatusText);
    }

    // ── SystemStatusViewModel ──────────────────────────────────────────────

    /// <summary>立刻返回固定 GPU/CUDA 的采集器(不依赖本机是否装了 nvidia-smi)。</summary>
    private sealed class FakeCollector : SystemInfoCollector
    {
        protected override Task<IReadOnlyList<GpuInfo>> TryParseNvidiaSmiAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<GpuInfo>>(
                new[] { new GpuInfo(0, "FakeGPU", "999.99", 8L << 30) });

        protected override Task<string?> TryParseCudaFromNvidiaSmiAsync(CancellationToken ct)
            => Task.FromResult<string?>("13.2");

        protected override Task<string?> TryParseNvccVersionAsync(CancellationToken ct)
            => Task.FromResult<string?>(null);
    }

    /// <summary>采集直接失败的采集器(模拟 nvidia-smi 抽风)。</summary>
    private sealed class ThrowingCollector : SystemInfoCollector
    {
        protected override Task<IReadOnlyList<GpuInfo>> TryParseNvidiaSmiAsync(CancellationToken ct)
            => Task.FromException<IReadOnlyList<GpuInfo>>(new InvalidOperationException("boom"));
    }

    [Fact]
    public async Task SystemStatus_Constructor_CollectsOnceAndFillsInfo()
    {
        var vm = new SystemStatusViewModel(new FakeCollector());

        await WaitUntilAsync(() => !vm.IsLoading && vm.Info is not null, "构造时的自动采集结束");

        Assert.NotNull(vm.Info);
        Assert.Single(vm.Info!.Gpus);
        Assert.Equal("FakeGPU", vm.Info.Gpus[0].Name);
        Assert.Equal("13.2", vm.Info.CudaVersion);
        // 采集到 CUDA 版本后必须重算推荐档(driver 13.2 → cu128)。
        Assert.Equal("13.2", vm.Recommendation.DriverCudaVersion);
        Assert.Equal("cu128", vm.Recommendation.RecommendedTag);
    }

    [Fact]
    public async Task SystemStatus_CollectorThrows_RecordsErrorAndDoesNotThrow()
    {
        var vm = new SystemStatusViewModel(new ThrowingCollector());

        await WaitUntilAsync(() => vm.LastError is not null, "错误被记录");

        // 采集失败**不能**把异常抛给调用方(系统状态页崩掉没有意义),
        // 也不能把 IsLoading 卡在 true(刷新按钮会永远禁用)。
        Assert.Contains("boom", vm.LastError!);
        Assert.Null(vm.Info);
        Assert.False(vm.IsLoading);
        Assert.True(vm.RefreshCommand.CanExecute(null));
    }

    [Fact]
    public async Task SystemStatus_RefreshAsync_WhileLoading_DoesNotStartSecondCollection()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new GatedCollector(gate.Task);

        var vm = new SystemStatusViewModel(collector);
        await WaitUntilAsync(() => collector.Calls > 0, "第一次采集进入");

        // 正在采集时再调一次 RefreshAsync:必须立刻返回,不能并发跑第二次。
        await vm.RefreshAsync();
        Assert.Equal(1, collector.Calls);

        gate.SetResult(true);
        await WaitUntilAsync(() => !vm.IsLoading, "第一次采集结束");
    }

    /// <summary>被 gate 卡住的采集器:用来观察「采集进行中」这个中间态。</summary>
    private sealed class GatedCollector : SystemInfoCollector
    {
        private readonly Task _gate;

        public GatedCollector(Task gate) => _gate = gate;

        public int Calls { get; private set; }

        protected override async Task<IReadOnlyList<GpuInfo>> TryParseNvidiaSmiAsync(CancellationToken ct)
        {
            Calls++;
            await _gate.ConfigureAwait(false);
            return new[] { new GpuInfo(0, "FakeGPU", "999.99", 8L << 30) };
        }

        protected override Task<string?> TryParseCudaFromNvidiaSmiAsync(CancellationToken ct)
            => Task.FromResult<string?>("13.2");

        protected override Task<string?> TryParseNvccVersionAsync(CancellationToken ct)
            => Task.FromResult<string?>(null);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition()) return;
            await Task.Delay(25);
        }

        Assert.Fail($"等待超时:{what}");
    }
}
