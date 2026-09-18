using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.ViewModels;

/// <summary>v1.0.0 T52:模型下载菜单的 ViewModel。三态 (空/主/错误) + 4 命令。
/// 不持久化(spec §1 — 已下载文件 ComfyUI 自己读 Settings.DefaultModelsDirectory)。
/// 复用 T51 <see cref="MainViewModel.ShowDownloadToModelsDialogAsync"/> 通过 ctor callback 注入。</summary>
public sealed class DownloadsViewModel : INotifyPropertyChanged
{
    private readonly Action<ModelEntry, ModelVersionEntry>? _onDownloadVersion;

    public DownloadsViewModel(Action<ModelEntry, ModelVersionEntry>? onDownloadVersion = null)
    {
        _onDownloadVersion = onDownloadVersion;

        ImportFromClipboardCommand = new RelayCommand(_ => ImportText = TryGetClipboard());
        ImportFromTextCommand = new RelayCommand(
            _ => TryImportFromText(),
            _ => !string.IsNullOrWhiteSpace(ImportText) && ImportedModel is null);
        DownloadVersionCommand = new RelayCommand(p =>
        {
            if (p is ModelVersionEntry v && ImportedModel is { } m && _onDownloadVersion is not null)
                _onDownloadVersion(m, v);
        });
        ResetCommand = new RelayCommand(_ =>
        {
            ImportText = "";
            ImportedModel = null;
            ImportError = null;
        });
    }

    private string _importText = "";
    public string ImportText
    {
        get => _importText;
        set { if (_importText == value) return; _importText = value; OnPropertyChanged(); }
    }

    private ModelEntry? _importedModel;
    public ModelEntry? ImportedModel
    {
        get => _importedModel;
        private set
        {
            if (_importedModel == value) return;
            _importedModel = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsImporting));
            RaiseCanExecuteChanged();
        }
    }

    private string? _importError;
    public string? ImportError
    {
        get => _importError;
        private set
        {
            if (_importError == value) return;
            _importError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool IsImporting => ImportedModel is not null;
    public bool HasError => ImportError is not null;

    public ICommand ImportFromClipboardCommand { get; }
    public ICommand ImportFromTextCommand { get; }
    public ICommand DownloadVersionCommand { get; }
    public ICommand ResetCommand { get; }

    private void TryImportFromText()
    {
        ImportError = null;
        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            };
            var model = JsonSerializer.Deserialize<ModelEntry>(ImportText, options);
            if (model is null)
            {
                ImportError = "JSON 解析失败: 反序列化结果为 null";
                return;
            }
            // 字段验证(spec §5)
            if (model.Source == ModelSourceKind.Unknown)
            {
                ImportError = "字段 Source 不能为 Unknown";
                return;
            }
            if (string.IsNullOrWhiteSpace(model.SourceId))
            {
                ImportError = "字段 SourceId 不能为空";
                return;
            }
            if (model.Versions.Count == 0)
            {
                ImportError = "至少需要 1 个 version";
                return;
            }
            for (int i = 0; i < model.Versions.Count; i++)
            {
                var v = model.Versions[i];
                if (string.IsNullOrWhiteSpace(v.SourceVersionId))
                {
                    ImportError = $"version[{i}] 缺少 SourceVersionId";
                    return;
                }
                if (string.IsNullOrWhiteSpace(v.PrimaryDownloadUrl))
                {
                    ImportError = $"version[{i}] ({v.Name}) 缺少 PrimaryDownloadUrl";
                    return;
                }
            }
            // 成功
            ImportedModel = model;
            ImportText = "";  // 清空,进入主界面
        }
        catch (JsonException ex)
        {
            ImportError = $"JSON 解析失败: {ex.Message}";
        }
    }

    private void RaiseCanExecuteChanged()
    {
        (ImportFromTextCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private static string TryGetClipboard()
    {
        try
        {
            // STA-only — VM 在 UI 线程安全
            return Clipboard.GetText();
        }
        catch
        {
            // spec §5 + §10 R1:STA 异常(测试环境)静默返空
            return "";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}