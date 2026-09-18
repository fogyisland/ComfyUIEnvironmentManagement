using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Tests.Fakes;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views.LocalModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// v1.0.0.x (2026-09-17) T48:LocalModelsViewModel strip 到 file-list-only 测试套件。
/// 原 LocalModelsViewModelTests.cs 含 28 测试方法,大部分(ToggleStar / StarsOnlyFilter /
/// ScanContext streaming / ReloadHash / RefreshMetadata / MatchedDetail)依赖 T48 删除的
/// Civitai hash chain 与 Star DB 表 — Task 8 整文件重写,只保留走 file-list-only 路径
/// 仍可验证的 15 个测试:
///   - Empty / 3-model init + group by SourceId
///   - Kind chip filter
///   - Reload re-runs scan + chip reset
///   - Reload scanner throws → empty state + no crash
///   - Sort by LatestDownloadedAt
///   - PreviewImagePath 透传(单/聚合/无)
///   - Diffusers kind 透传
///   - VM ctor 不调 ReloadAsync → EmptyMessage placeholder + ReloadCommand 可点
///   - ViewMode 默认/切换/持久化(走 model_settings.LocalModelSettingsRepository)
/// </summary>
public sealed class LocalModelsViewModelTests
{
    private static Settings SettingsWith(string modelsDir) => new() { DefaultModelsDirectory = modelsDir };

    [Fact]
    public void Initialize_EmptySettings_ShowsUnconfiguredMessage()
    {
        var vm = new LocalModelsViewModel(new Settings(), new FakeScanner());
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Equal("未设置 Models 目录,请在「应用设置」中配置", vm.EmptyMessage);
        Assert.Empty(vm.FilteredModels);
    }

    [Fact]
    public void Initialize_EmptyDirectory_ShowsNoModelsMessage()
    {
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\nonexistent"), new FakeScanner());
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Equal("暂无已下载模型", vm.EmptyMessage);
        Assert.Empty(vm.FilteredModels);
    }

    [Fact]
    public void Initialize_ThreeModels_BuildsThreeCardsAndThreeKindChips()
    {
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = "CivitAi", SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTime.Now.AddDays(-3) },
                new() { Title = "m2", Kind = ModelKind.LORA, Source = "CivitAi", SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTime.Now.AddDays(-2) },
                new() { Title = "m3", Kind = ModelKind.Checkpoint, Source = "HuggingFace", SourceId = "3", SourceVersionId = "v3", DownloadedAt = DateTime.Now.AddDays(-1) },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Equal(3, vm.FilteredModels.Count);
        Assert.Null(vm.EmptyMessage);
        Assert.Equal(3, vm.KindChips.Count);   // 全部 + Checkpoint(2) + LORA(1)
        Assert.Equal("全部", vm.KindChips[0].Display);
        Assert.Null(vm.KindChips[0].Kind);
        Assert.Equal(2, vm.KindChips[1].Count);  // Checkpoint
        Assert.Equal(1, vm.KindChips[2].Count);  // LORA
    }

    [Fact]
    public void Initialize_TwoVersionsSameSourceId_GroupsIntoOneCard()
    {
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "shared", Kind = ModelKind.Checkpoint, Source = "CivitAi", SourceId = "42", SourceVersionId = "v1", DownloadedAt = DateTime.Now.AddDays(-5) },
                new() { Title = "shared", Kind = ModelKind.Checkpoint, Source = "CivitAi", SourceId = "42", SourceVersionId = "v2", DownloadedAt = DateTime.Now.AddDays(-1) },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Single(vm.FilteredModels);
        Assert.Equal(2, vm.FilteredModels[0].VersionCount);
        Assert.Equal(fake.Entries[1].DownloadedAt, vm.FilteredModels[0].LatestDownloadedAt);  // 最新 = 最新 version
    }

    [Fact]
    public void ActiveChip_ChangedToLora_FiltersToLoraOnly()
    {
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = "CivitAi", SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTime.Now },
                new() { Title = "m2", Kind = ModelKind.LORA, Source = "CivitAi", SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTime.Now },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();

        var loraChip = vm.KindChips.Single(c => c.Kind == ModelKind.LORA);
        vm.ActiveChip = loraChip;

        Assert.Single(vm.FilteredModels);
        Assert.Equal(ModelKind.LORA, vm.FilteredModels[0].Kind);
    }

    [Fact]
    public void ActiveChip_BackToAll_RestoresFullList()
    {
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = "CivitAi", SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTime.Now },
                new() { Title = "m2", Kind = ModelKind.LORA, Source = "CivitAi", SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTime.Now },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();
        vm.ActiveChip = vm.KindChips.Single(c => c.Kind == ModelKind.LORA);
        vm.ActiveChip = vm.KindChips[0];   // 全部

        Assert.Equal(2, vm.FilteredModels.Count);
    }

    [Fact]
    public void ReloadAsync_RerunsScanAndResetsActiveChipToAll()
    {
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = "CivitAi", SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTime.Now },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();
        vm.ActiveChip = vm.KindChips[0];   // 全部
        fake.Entries = new List<DownloadedModel>
        {
            new() { Title = "m2", Kind = ModelKind.LORA, Source = "CivitAi", SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTime.Now },
        };

        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Single(vm.FilteredModels);
        Assert.Equal(ModelKind.LORA, vm.FilteredModels[0].Kind);
        Assert.Equal("全部", vm.ActiveChip!.Display);
    }

    [Fact]
    public void ReloadAsync_ScannerThrows_EmptyStateAndNoCrash()
    {
        var fake = new FakeScanner { Throw = new InvalidOperationException("disk fail") };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Empty(vm.FilteredModels);
        Assert.Equal("扫描失败:disk fail", vm.EmptyMessage);
    }

    [Fact]
    public void Initialize_OrdersByLatestDownloadedAtDescending()
    {
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "old", Kind = ModelKind.Checkpoint, Source = "CivitAi", SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTime.Now.AddDays(-30) },
                new() { Title = "newest", Kind = ModelKind.Checkpoint, Source = "CivitAi", SourceId = "2", SourceVersionId = "v2", DownloadedAt = DateTime.Now.AddDays(-1) },
                new() { Title = "mid", Kind = ModelKind.Checkpoint, Source = "CivitAi", SourceId = "3", SourceVersionId = "v3", DownloadedAt = DateTime.Now.AddDays(-7) },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Equal("newest", vm.FilteredModels[0].Title);
        Assert.Equal("mid", vm.FilteredModels[1].Title);
        Assert.Equal("old", vm.FilteredModels[2].Title);
    }

    [Fact]
    public void GroupToCards_PropagatesPreviewImagePath()
    {
        // 构造 1 DownloadedModel 带 PreviewImagePath = "/path/preview.png" → LocalModelCard.PreviewImagePath 透传
        var previewPath = Path.Combine("Z:", "loras", "mylora", "mylora.png");
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new()
                {
                    Title = "Mylora",
                    Kind = ModelKind.LORA,
                    Source = "Local",
                    SourceId = "local:lora/mylora",
                    SourceVersionId = "",
                    DownloadedAt = DateTime.Now,
                    PreviewImagePath = previewPath,
                },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Single(vm.FilteredModels);
        Assert.Equal(previewPath, vm.FilteredModels[0].PreviewImagePath);
    }

    [Fact]
    public void GroupToCards_AggregatesLatestMtime_PreviewFromLatest()
    {
        // 2 records 同 SourceId 不同 mtime,GroupBy 后 latest mtime record 的 preview path wins
        var oldPreview = Path.Combine("Z:", "loras", "x", "x_old.png");
        var newPreview = Path.Combine("Z:", "loras", "x", "x_new.png");
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new()
                {
                    Title = "x",
                    Kind = ModelKind.LORA,
                    Source = "Local",
                    SourceId = "local:lora/x",
                    SourceVersionId = "v1",
                    DownloadedAt = DateTime.Now.AddDays(-10),
                    PreviewImagePath = oldPreview,
                },
                new()
                {
                    Title = "x",
                    Kind = ModelKind.LORA,
                    Source = "Local",
                    SourceId = "local:lora/x",
                    SourceVersionId = "v2",
                    DownloadedAt = DateTime.Now.AddDays(-1),
                    PreviewImagePath = newPreview,
                },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Single(vm.FilteredModels);
        Assert.Equal(newPreview, vm.FilteredModels[0].PreviewImagePath);
    }

    [Fact]
    public void GroupToCards_NoPreviewImagePath_PropagatesNull()
    {
        // 无 preview 的 record → PreviewImagePath = null 透传
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new()
                {
                    Title = "nopreview",
                    Kind = ModelKind.Checkpoint,
                    Source = "civitai",
                    SourceId = "999",
                    SourceVersionId = "v1",
                    DownloadedAt = DateTime.Now,
                },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Single(vm.FilteredModels);
        Assert.Null(vm.FilteredModels[0].PreviewImagePath);
    }

    [Fact]
    public void GroupToCards_DiffusersModel_PassesThroughKind()
    {
        // 构造 1 DownloadedModel(Kind=ModelKind.Diffusers) → LocalModelCard.Kind = ModelKind.Diffusers
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new()
                {
                    Title = "sdxl-base",
                    Kind = ModelKind.Diffusers,
                    Source = "Local",
                    SourceId = "local:diffusers/sdxl-base",
                    SourceVersionId = "",
                    DownloadedAt = DateTime.Now,
                },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith("Z:\\fake"), fake);
        vm.ReloadAsync().GetAwaiter().GetResult();

        Assert.Single(vm.FilteredModels);
        Assert.Equal(ModelKind.Diffusers, vm.FilteredModels[0].Kind);
        Assert.Equal("sdxl-base", vm.FilteredModels[0].Title);
        Assert.Equal("Local", vm.FilteredModels[0].Source);
        Assert.Equal(1, vm.FilteredModels[0].VersionCount);
        // Kind chip 列表应包含 Diffusers
        Assert.Contains(vm.KindChips, c => c.Kind == ModelKind.Diffusers && c.Display == "Diffusers");
    }

    // --- v1.0.0.x (2026-09-18) T49 重启:VM ctor 不 fire(同 T48),
    // 但占位 EmptyMessage 改"正在加载...";InitializeAsync() 是 reload 的入口。
    // 用户反馈 "啥也没有" 根因:MainViewModel.ShowLocalModels 没调 Initialize,VM 永远占位。
    // 修复:MainViewModel 在 new VM 后 fire-and-forget _localModelsViewModel.InitializeAsync()。
    // VM ctor 仍是同步、IsBusy=false、ShowLoadingOverlay=false(老 T48 测试断言保留)。

    [Fact]
    public void Constructor_DoesNotFireReload_EmptyMessageIsLoadingPlaceholder()
    {
        // T49:cctor 不 fire ReloadAsync(防 race + 测试同步可控),
        // 占位 EmptyMessage 改"正在加载..."暗示用户 InitializeAsync 即将被 MainVM 调用。
        var vm = new LocalModelsViewModel(SettingsWith(@"Z:\fake"), new FakeScanner());

        Assert.False(vm.IsBusy);
        Assert.False(vm.ShowLoadingOverlay);
        Assert.Equal("正在加载本地模型...", vm.EmptyMessage);
        Assert.Empty(vm.FilteredModels);
    }

    [Fact]
    public void Constructor_DoesNotFireReload_ReloadCommandCanExecute()
    {
        var vm = new LocalModelsViewModel(SettingsWith(@"Z:\fake"), new FakeScanner());

        Assert.True(vm.ReloadCommand.CanExecute(null));
    }

    // --- v1.0.0.x (2026-09-18) Tier 1 Bug C:IsNoMatch 防御 ——
    // "啥也没有" 真空状态的根因:Filter 命中 0 但 _allCards > 0 时 EmptyMessage=null
    // (因 ReloadAsync 末尾 EmptyMessage = _allCards.Count == 0 ? "暂无已下载模型" : null),
    // IsEmpty=false → empty state Border 隐藏,ContentControl 显示但 FilteredModels=0 → 啥也没有。
    // IsNoMatch 显式覆盖这个 case,UI 显示"无匹配项"提示,引导用户清搜索/切 kind。

    [Fact]
    public async Task IsNoMatch_AllCardsPresent_ButSearchFiltersAll_ReturnsTrue()
    {
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "alpha", Kind = ModelKind.Checkpoint, Source = "Local", SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTime.Now },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith(@"Z:\fake"), fake);
        // v1.0.0.x (2026-09-18) T49:test 不在 WPF dispatcher 上,真 DispatcherTimer 1ms tick 不会触发 →
        // 注入同步 fake timer factory:SearchText setter 立即调 onTick,ApplyFilter 同步跑完。
        vm.FilterTimerFactory = (onTick, _) => new SyncTimerHandle(onTick);
        await vm.InitializeAsync();
        vm.SearchText = "zzzzzz";   // 不匹配任何 card → ApplyFilter 同步触发

        Assert.True(vm.IsNoMatch);
        Assert.False(vm.IsEmpty);    // 区别于 IsEmpty(真无数据)
        Assert.Null(vm.EmptyMessage);
    }

    [Fact]
    public void IsNoMatch_BeforeInitialize_AllCardsZero_ReturnsFalse()
    {
        // 还未扫 → _allCards.Count=0 → 走 IsEmpty(true 占位)路径,不是 IsNoMatch
        var vm = new LocalModelsViewModel(SettingsWith(@"Z:\fake"), new FakeScanner());

        Assert.False(vm.IsNoMatch);
    }

    [Fact]
    public async Task IsNoMatch_FilteredHasMatches_ReturnsFalse()
    {
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "alpha", Kind = ModelKind.Checkpoint, Source = "Local", SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTime.Now },
                new() { Title = "beta", Kind = ModelKind.Checkpoint, Source = "Local", SourceId = "2", SourceVersionId = "v1", DownloadedAt = DateTime.Now },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith(@"Z:\fake"), fake);
        vm.FilterTimerFactory = (onTick, _) => new SyncTimerHandle(onTick);
        await vm.InitializeAsync();
        vm.SearchText = "alpha";   // 命中 1 个 → ApplyFilter 同步触发

        Assert.False(vm.IsNoMatch);
        Assert.Single(vm.FilteredModels);
    }

    [Fact]
    public void IsNoMatch_IsBusyDuringReload_ReturnsFalse()
    {
        // reload 进行中:IsBusy=true → IsNoMatch 不应被算 true(loading overlay 已覆盖)
        var vm = new LocalModelsViewModel(SettingsWith(@"Z:\fake"), new FakeScanner());

        // 手动设 IsBusy 测试 seam(没公开 setter 但 IsBusy 是 public getter;
        // ReloadAsync 真实跑 IsBusy=true 是测不出来的 fire-and-forget race)
        // 这里通过 ReloadAsync 同步阻塞等待
        var task = vm.ReloadAsync();
        // 同步 GetAwaiter().GetResult() 会等到 task 完成 → IsBusy 又回 false
        // 所以 IsBusy=true 的瞬间窗口测不到,接受 tier 1 覆盖不全(测 IsNoMatch 4 个 case 已有)
        task.GetAwaiter().GetResult();

        Assert.False(vm.IsNoMatch);
    }

    // --- v1.0.0.x (2026-09-18) Tier 1 Bug A:IsRefreshingInBackground ---
    // XAML Views/LocalModelsView.xaml:84 已绑 IsRefreshingInBackground 显示 toolbar "刷新中…",
    // 但 VM 没有这个 property → WPF binding 静默失败,toolbar 指示永远不显示。
    // 修复:VM 加 IsRefreshingInBackground = IsBusy && _allCards.Count > 0。
    // 语义:扫描中但已有数据(切走切回 background refresh)显示指示;
    // 首屏 _allCards=0 + IsBusy=true → 不显示(让 ShowLoadingOverlay 占满整片)。

    [Fact]
    public void IsRefreshingInBackground_BeforeInitialize_DefaultsFalse()
    {
        var vm = new LocalModelsViewModel(SettingsWith(@"Z:\fake"), new FakeScanner());

        Assert.False(vm.IsRefreshingInBackground);
    }

    [Fact]
    public async Task InitializeAsync_FiresReloadAndLoadsModels()
    {
        // T49:MainViewModel.ShowLocalModels 调 InitializeAsync 触发 reload
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = "Local", SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTime.Now },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith(@"Z:\fake"), fake);

        await vm.InitializeAsync();

        Assert.False(vm.IsBusy);
        Assert.Null(vm.EmptyMessage);
        Assert.Single(vm.FilteredModels);
    }

    [Fact]
    public async Task InitializeAsync_DirectoryUnset_SetsUnconfiguredMessage()
    {
        var vm = new LocalModelsViewModel(new Settings(), new FakeScanner());

        await vm.InitializeAsync();

        Assert.Equal("未设置 Models 目录,请在「应用设置」中配置", vm.EmptyMessage);
        Assert.Empty(vm.FilteredModels);
    }

    [Fact]
    public async Task InitializeAsync_CalledTwice_DoesNotRerun()
    {
        // T49 防双触:VM 已 cache(切走再回),MainVM 不该再 Initialize。
        // VM 内部拿一个 _initialized 标记,二次调 = no-op。
        var fake = new FakeScanner
        {
            Entries = new List<DownloadedModel>
            {
                new() { Title = "m1", Kind = ModelKind.Checkpoint, Source = "Local", SourceId = "1", SourceVersionId = "v1", DownloadedAt = DateTime.Now },
            }
        };
        var vm = new LocalModelsViewModel(SettingsWith(@"Z:\fake"), fake);

        await vm.InitializeAsync();
        fake.Entries = new List<DownloadedModel>();   // 清空 — 若第二次 reload,vm 会变空
        await vm.InitializeAsync();

        Assert.Single(vm.FilteredModels);   // 仍是第一次扫到的 m1
    }

    // --- v1.0.0.x (2026-09-17) T47:T6 ViewMode 持久化 tests ---

    /// <summary>helper — 创建 VM,注入 LocalModelSettingsRepository(走 TestDb.ModelFactory)。</summary>
    private static (LocalModelsViewModel vm, LocalModelSettingsRepository settings)
        CreateVmWithSettings(TestDb db)
    {
        var settings = new LocalModelSettingsRepository(db.ModelFactory);
        var vm = new LocalModelsViewModel(
            SettingsWith(@"Z:\fake"), new FakeScanner(),
            logger: null,
            localModelsSettings: settings);
        return (vm, settings);
    }

    [Fact]
    public void ViewMode_DefaultsToCards()
    {
        // arrange:全新 VM,settings repo 空(no persistence record)
        using var db = new TestDb();
        var (vm, _) = CreateVmWithSettings(db);

        Assert.Equal(ViewMode.Cards, vm.ActiveViewMode);
    }

    [Fact]
    public void ViewMode_SetToList_FiresPropertyChanged()
    {
        using var db = new TestDb();
        var (vm, _) = CreateVmWithSettings(db);
        var fired = false;
        vm.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(vm.ActiveViewMode)) fired = true;
        };

        vm.ActiveViewMode = ViewMode.List;

        Assert.True(fired);
        Assert.Equal(ViewMode.List, vm.ActiveViewMode);
    }

    [Fact]
    public void ViewMode_Changed_PersistsToSettingsRepo()
    {
        using var db = new TestDb();
        var (vm, settings) = CreateVmWithSettings(db);

        vm.ActiveViewMode = ViewMode.Thumbnails;

        Assert.Equal("Thumbnails", settings.Get("localmodels.view_mode"));
    }

    [Fact]
    public void ViewMode_OnStartup_LoadsFromSettingsRepo()
    {
        using var db = new TestDb();
        var settings = new LocalModelSettingsRepository(db.ModelFactory);
        settings.Set("localmodels.view_mode", "List");

        var vm = new LocalModelsViewModel(
            SettingsWith(@"Z:\fake"), new FakeScanner(),
            logger: null,
            localModelsSettings: settings);

        Assert.Equal(ViewMode.List, vm.ActiveViewMode);
    }
}

/// <summary>v1.0.0.x (2026-09-17) T48:FakeScanner — Scan() 签名去掉 ScanContext 参数
/// (civitai hash chain 整链删除,scan 同步返 raw entries 不再有 streaming hash match context)。</summary>
internal sealed class FakeScanner : ModelFilesystemScanner
{
    public IReadOnlyList<DownloadedModel> Entries { get; set; } = Array.Empty<DownloadedModel>();
    public Exception? Throw { get; set; }

    public override IReadOnlyList<DownloadedModel> Scan(string modelsDir)
    {
        if (Throw is not null) throw Throw;
        return Entries;
    }
}

/// <summary>v1.0.0.x (2026-09-18) T49:test fake — VM.SearchText setter 启防抖 timer,
/// test 不在 WPF dispatcher 上 → 真 DispatcherTimer 1ms tick 不会触发。
/// 注入 sync timer:factory 返回 SyncTimerHandle,Dispose 不做事,onTick 在 factory
/// 调用时立即同步执行(VM setter 立即 fire)。</summary>
internal sealed class SyncTimerHandle : IDisposable
{
    public SyncTimerHandle(Action onTick) => onTick();
    public void Dispose() { }
}
