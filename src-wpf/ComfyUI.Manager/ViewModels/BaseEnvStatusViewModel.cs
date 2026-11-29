using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.ViewModels;

/// <summary>
/// BaseEnvStatusViewModel:v1.0.0.x Forge env 行「安装基础环境」按钮
/// 触发后的 inline 状态面板 VM。v1.0.0.x (2026-09-01) 重构成通用版本 —
/// 接受任意 <see cref="IBedInstallResult"/> installer(Forge),不再
/// hardcode Forge 字符串。
///
/// 用户原话 2026-08-29:
/// "forge 不会弹框 直接点击按照上面的方式来进行安装,以log方式显示进度"
/// → Forge env 不弹 BaseEnvProfilePickerDialog + BaseEnvProgressDialog,
/// 直接 dispatch ForgeBaseEnvInstaller 跑 0-5 全套,进度通过本面板镜像
/// RequirementsStatusViewModel 模式显示。
///
/// 行为:
/// - RunAsync() 后 IsVisible=true,挂 Progress&lt;string&gt; 自动 marshal 回 UI 线程
/// - 成功 → StatusText 设"BED 完成",延迟 2s 自动 Hide
/// - 失败/取消 → Error 设原因,IsVisible 保持,等用户手动关(由 UI 提供关闭按钮)
///
/// ComfyUI / HunyuanVideo / CogVideoX env 仍走老 OpenBaseEnvProgressForSingleEnvAsync
/// 路径(走 BaseEnvProfilePickerDialog + BaseEnvProgressDialog),只有 Forge 才走这里。
/// </summary>
public sealed class BaseEnvStatusViewModel : ViewModelBase
{
    private const int MaxLogLines = 200;
    private readonly object _logGate = new();
    private readonly Environment _env;
    private readonly string _kindLabel;
    private readonly string _installSummary;
    private readonly Func<Environment, IProgress<string>?, CancellationToken, Task<IBedInstallResult>> _installFn;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// v1.0.0.x (2026-09-01):通用 ctor —— 接受任意 IBedInstallResult installer
    /// + kindLabel(Forge)+ installSummary(成功后状态文案)。
    /// 镜像原 Forge ctor 行为,只是把硬编码字符串换成参数。
    /// </summary>
    public BaseEnvStatusViewModel(
        Environment env,
        string kindLabel,
        string installSummary,
        Func<Environment, IProgress<string>?, CancellationToken, Task<IBedInstallResult>> installFn)
    {
        _env = env;
        _kindLabel = kindLabel;
        _installSummary = installSummary;
        _installFn = installFn;
        StatusText = "准备开始...";
        CancelCommand = new RelayCommand(
            _ => _cts?.Cancel(),
            _ => _cts is { IsCancellationRequested: false });
    }

    /// <summary>
    /// v1.0.0.x (2026-09-01) 兼容 overload:旧 <see cref="ForgeBaseEnvInstaller"/>
    /// 单一 ctor 签名,BaseEnvStatusViewModelTests 用旧 stub 直接传
    /// ForgeBaseEnvInstaller。新 ctor 已支持 IBedInstallResult,但保留旧
    /// overload 避免大改 20+ 现有 test callsite。
    /// </summary>
    public BaseEnvStatusViewModel(Environment env, ForgeBaseEnvInstaller installer)
        : this(env, "Forge", "Forge 基础环境安装完成(1 torch + 2 zip + 1 xformers + 1 requirements + 3 repos)",
              async (e, p, ct) => await installer.InstallAsync(e, p, ct))
    {
    }

    public string EnvName => _env.Name;
    public string StatusText { get; private set; }
    public ObservableCollection<string> LogLines { get; } = new();
    public string? Error { get; private set; }
    public bool IsVisible { get; private set; }
    public bool IsComplete { get; private set; }
    public bool HasError => !string.IsNullOrEmpty(Error);
    public RelayCommand CancelCommand { get; }

    /// <summary>
    /// 重置面板为"开始..."状态(清空 LogLines + Error + IsComplete,设 IsVisible=true,
    /// StatusText="准备开始...")。RunAsync 内部自动调一次。
    /// </summary>
    public void Begin()
    {
        Error = null;
        IsComplete = false;
        LogLines.Clear();
        StatusText = "准备开始...";
        IsVisible = true;
        RaisePropertyChanged(nameof(Error));
        RaisePropertyChanged(nameof(IsComplete));
        RaisePropertyChanged(nameof(StatusText));
        RaisePropertyChanged(nameof(IsVisible));
    }

    /// <summary>
    /// 触发整个 BED install 流程。失败 / 取消 / 成功都通过返回值 / Error 反映,
    /// 不抛异常给调用方。
    /// </summary>
    public async Task RunAsync()
    {
        Begin();

        _cts = new CancellationTokenSource();
        // Progress<T> 构造时捕获 UI 线程 SynchronizationContext,后台线程 Report 自动
        // marshal 回 UI — 不然 LogLines 在后台线程改会触发 WPF "某个 itemscontrol 与
        // 它的项源不一致"(v0.6.5.11 hotfix 学到的)。
        // v1.0.0.x:换成可排空的实现 —— Progress<T> 的 Post 是"投递后即返回",
        // RunAsync await 完成时可能还有回调排在队列里,调用方(尤其是测试)随后枚举
        // LogLines 会撞 "Collection was modified"。DrainPendingReports 在返回前等回调跑完。
        var progress = new DrainableProgress<string>(OnLogLine);
        try
        {
            var result = await _installFn(_env, progress, _cts.Token);
            ApplyResult(result);
        }
        catch (Exception ex)
        {
            Fail($"BED安装异常:{ex.Message}");
        }
        finally
        {
            await progress.DrainAsync(TimeSpan.FromSeconds(5));
            // CancelCommand 状态变化 → 通知 UI 重新 query CanExecute
            RaisePropertyChanged(nameof(CancelCommand));
        }
    }

    private void OnLogLine(string line)
    {
        // v1.0.0.x:并发兜底。生产路径上 Progress<T> 在 UI 线程构造 → 回调 marshal 回 UI,
        // 单线程串行;但测试 / 没有 SynchronizationContext 的环境下(以及未来任何从后台线程
        // 直接 Report 的调用点)回调会落在多个线程池线程上,ObservableCollection 的
        // Add + RemoveAt 并发执行会让"滚出最早行"的裁剪失效(实测偶发 201 行 > 上限 200)。
        // 全部写入走同一把锁:UI 线程上锁无竞争,开销可忽略。
        lock (_logGate)
        {
            LogLines.Add(line);
            while (LogLines.Count > MaxLogLines) LogLines.RemoveAt(0);
        }
        StatusText = $"{_env.Name} — {line}";
        RaisePropertyChanged(nameof(StatusText));
    }

    private void ApplyResult(IBedInstallResult result)
    {
        IsComplete = true;
        if (result.Cancelled)
        {
            Error = "用户取消";
            StatusText = $"{_env.Name} — 用户取消";
        }
        else if (result.Success)
        {
            StatusText = $"{_env.Name} — {_installSummary}";
        }
        else
        {
            Error = result.Reason ?? "未知错误";
            StatusText = $"{_env.Name} — {Error}";
        }
        RaisePropertyChanged(nameof(StatusText));
        RaisePropertyChanged(nameof(Error));
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(IsComplete));
    }

    public void Fail(string reason)
    {
        IsComplete = true;
        Error = reason;
        StatusText = $"{_env.Name} — {reason}";
        RaisePropertyChanged(nameof(StatusText));
        RaisePropertyChanged(nameof(Error));
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(IsComplete));
    }

    public void Hide()
    {
        IsVisible = false;
        IsComplete = false;
        Error = null;
        LogLines.Clear();
        StatusText = "准备开始...";
        RaisePropertyChanged(nameof(IsVisible));
        RaisePropertyChanged(nameof(IsComplete));
        RaisePropertyChanged(nameof(Error));
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(StatusText));
    }

    /// <summary>
    /// 已装过(marker 文件存在)→ 直接显示"已安装 {kindLabel} 基础环境(timestamp)"
    /// 状态,不重跑 pip。镜像 RequirementsStatusViewModel.MarkAlreadyInstalled pattern。
    /// </summary>
    public void MarkAlreadyInstalled(string timestamp)
    {
        IsVisible = true;
        IsComplete = true;
        Error = null;
        StatusText = $"{_env.Name} — 已安装 {_kindLabel} 基础环境({timestamp})";
        RaisePropertyChanged(nameof(IsVisible));
        RaisePropertyChanged(nameof(IsComplete));
        RaisePropertyChanged(nameof(Error));
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(StatusText));
    }
}
