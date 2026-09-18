using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// v1.0.0.x (2026-09-18) T49:用户反馈 "啥也没有" 根因 ——
/// 旧设计:ShowLocalModels 不 fire ReloadAsync,VM ctor 设 placeholder,等用户点「🔄 刷新」。
/// 用户不点 → 永远占位 → "啥也没有"。
/// T49 修复:ShowLocalModels 在 new VM 后 fire-and-forget _localModelsViewModel.InitializeAsync()
/// 触发**首次**后台扫描;VM 内部 _initialized 防重入,后续切走切回 sidebar **不重扫**
/// (纯 cache 显示)。用户点 toolbar「🔄 刷新」按钮 → ReloadCommand 强制重扫。
/// 测试反映新行为:首访 1 次扫描,后续 0 次。
/// </summary>
public sealed class MainViewModelLocalModelsBackgroundRefreshTests : IDisposable
{
    private readonly string _projectRoot;

    public MainViewModelLocalModelsBackgroundRefreshTests()
    {
        _projectRoot = Path.Combine(Path.GetTempPath(),
            "main-vm-local-models-bg-refresh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_projectRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_projectRoot, recursive: true); } catch { }
    }

    private MainViewModel NewVm(Settings? settings = null)
    {
        // DefaultModelsDirectory 必须非空,否则 LocalModelsViewModel.ReloadAsync 走
        // "未配置 Models 目录" 早返路径(scanner 不被调用),counter 永远 0。
        // 测试给个 tmp 路径(目录存在与否无所谓 — scanner 在目录不存在时返空列表,
        // 仍会调用 Scan() 一次让 counter +1)。
        var s = settings ?? new Settings { DefaultModelsDirectory = _projectRoot };
        return new MainViewModel(
            null!, null!, null!, null!, null!, null!, null!, null!,
            s, null!, null!, null!, null!, null!, null!,
            null!, "", _projectRoot, null!, null!, new UiPreferencesService(_projectRoot));
    }

    [Fact]
    public async Task ShowLocalModels_FirstVisit_TriggersOneReload()
    {
        // v1.0.0.x T49:首访 fire-and-forget InitializeAsync → ScanCount=1(后台 task 有时序,
        // 50ms 内完成 — FakeScanner/Scan() 是同步,只等 InitializeAsync 路径调一次)。
        var vm = NewVm();
        var scanner = new CountingScanner();
        vm.LocalModelsScannerFactoryOverride = () => scanner;
        vm.LocalModelsViewFactory = _ => new StubLocalModelsView();

        vm.ShowLocalModelsCommand.Execute(null);
        await Task.Delay(100);
        Assert.Equal(1, scanner.ScanCount);
    }

    [Fact]
    public async Task ShowLocalModels_SubsequentVisits_DoNotTriggerAdditionalReload()
    {
        // v1.0.0.x T49:VM 已 cache,_initialized=true 防重入 → 后续 ShowLocalModels no-op,
        // 扫描总数仍是 1(首访那 1 次)。
        var vm = NewVm();
        var scanner = new CountingScanner();
        vm.LocalModelsScannerFactoryOverride = () => scanner;
        vm.LocalModelsViewFactory = _ => new StubLocalModelsView();

        vm.ShowLocalModelsCommand.Execute(null);
        await Task.Delay(100);
        Assert.Equal(1, scanner.ScanCount);

        vm.ShowLocalModelsCommand.Execute(null);   // 再次
        await Task.Delay(50);
        Assert.Equal(1, scanner.ScanCount);        // 仍 1 — VM 已 cache,InitializeAsync 防重入
    }

    [Fact]
    public async Task ShowLocalModels_ManyVisits_OnlyOneReloadTotal()
    {
        // v1.0.0.x T49:连点 5 次本地模型 tab,scanner 只跑 1 次。防回归:有开发者
        // 把 InitializeAsync 防重入去掉,这里立刻 fail。
        var vm = NewVm();
        var scanner = new CountingScanner();
        vm.LocalModelsScannerFactoryOverride = () => scanner;
        vm.LocalModelsViewFactory = _ => new StubLocalModelsView();

        for (int i = 0; i < 5; i++)
        {
            vm.ShowLocalModelsCommand.Execute(null);
            await Task.Delay(30);
        }
        await Task.Delay(100);   // 等最后那次 fire-and-forget 跑完

        Assert.Equal(1, scanner.ScanCount);
    }

    /// <summary>非阻塞 counting scanner — 每次 Scan() 增加 count 后返空列表;
    /// 测试本地模型 sidebar 首次/后续 click 触发 ReloadAsync 的次数差异。
    /// v1.0.0.x (2026-09-17) T48:ModelFilesystemScanner.Scan() 签名去掉 ScanContext 参数
    /// (civitai hash chain 整链删除,scan 同步返 raw entries 不再有 streaming hash match context)。</summary>
    private sealed class CountingScanner : ModelFilesystemScanner
    {
        public int ScanCount;
        public override IReadOnlyList<DownloadedModel> Scan(string modelsDir)
        {
            ScanCount++;
            return Array.Empty<DownloadedModel>();
        }
    }

    /// <summary>镜像 MainViewModelLocalModelsSectionTests 的 stub View — 用纯对象代替
    /// 真实 UserControl(后者需要 STA,单测在 MTA 下抛)。</summary>
    private sealed class StubLocalModelsView
    {
        public object DataContext { get; set; } = new object();
        public StubLocalModelsView() { }
    }
}
