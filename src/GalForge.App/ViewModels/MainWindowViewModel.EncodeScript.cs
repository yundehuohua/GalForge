using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.Media;
using GalForge.Core.Operations;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private ScriptWritebackService? _scriptWritebackService;
    private string _scriptFileOutput = string.Empty;
    private string _scriptDirectoryOutput = string.Empty;
    private string _scriptFileTemplate = string.Empty;
    private string _scriptDirectoryTemplate = string.Empty;

    public IReadOnlyList<ITextEncoder> ScriptEncoders => _scriptWritebackService?.Encoders ?? [];
    public IReadOnlyList<string> ScriptVariants => SelectedScriptEncoder?.SupportedVariants ?? [];
    public IReadOnlyList<string> ScriptEncodings => SelectedScriptEncoder?.SupportedEncodings ?? [];

    public void AttachScriptWritebackService(ScriptWritebackService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (_scriptWritebackService is null)
            PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(CanOpenRoot)) EncodeScriptCommand.NotifyCanExecuteChanged();
            };
        _scriptWritebackService = service;
        OnPropertyChanged(nameof(ScriptEncoders));
        SelectedScriptEncoder = ScriptEncoders.FirstOrDefault();
    }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(EncodeScriptCommand))]
    private string _encodeScriptInputPath = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(EncodeScriptCommand))]
    private string _encodeScriptOutputPath = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(EncodeScriptCommand))]
    private string _encodeScriptOriginalPath = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(EncodeScriptCommand))]
    [NotifyPropertyChangedFor(nameof(EncodeScriptTemplateHint), nameof(IsNexasScript))]
    private ITextEncoder? _selectedScriptEncoder;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(EncodeScriptOutputHint))]
    [NotifyCanExecuteChangedFor(nameof(EncodeScriptCommand))]
    private bool _encodeScriptIsDirectoryMode;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(EncodeScriptCommand))]
    [NotifyPropertyChangedFor(nameof(EncodeScriptTemplateHint), nameof(CanChooseScriptEncoding))]
    private string? _encodeScriptVariant;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(EncodeScriptCommand))]
    private string? _encodeScriptEncoding;

    [ObservableProperty] private bool _encodeScriptCompress;
    [ObservableProperty] private bool _encodeScriptOverwrite;
    [ObservableProperty] private string _encodeScriptMessage = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChooseScriptEncoding))]
    private string _encodeScriptChsTable = string.Empty;

    public bool IsNexasScript => SelectedScriptEncoder?.FormatId == "text.nexas.bin";
    private bool ScriptTemplateRequired => SelectedScriptEncoder?.RequiresOriginalTemplate == true || EncodeScriptVariant == "v1";
    public bool CanChooseScriptEncoding => EncodeScriptVariant != "bsi" && string.IsNullOrWhiteSpace(EncodeScriptChsTable);
    public string EncodeScriptOutputHint => EncodeScriptIsDirectoryMode ? "选择批量输出目录" : "选择输出文件";
    public string EncodeScriptTemplateHint => ScriptTemplateRequired ? "必填，请选择导出文本时使用的原始脚本" :
        SelectedScriptEncoder?.FormatId == "text.bgi" ? "v1 字节码需要原始模板，BSI 始终使用 UTF-8" : "可选，批量回写时按相对路径匹配";

    public string ScriptOutputExtension => EncodeScriptVariant switch
    {
        "bitmap-db" => ".gdb",
        "scenario-db" => ".sdb",
        "bsi" => ".bsi",
        "auto" when SelectedScriptEncoder?.FormatId == "text.bgi" &&
            EncodeScriptInputPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) =>
            EncodeScriptInputPath.EndsWith("._bsi.json", StringComparison.OrdinalIgnoreCase) ? "._bsi" : ".bsi",
        _ => SelectedScriptEncoder?.DefaultExtension ?? string.Empty
    };

    partial void OnEncodeScriptInputPathChanged(string value)
    {
        EncodeScriptOverwrite = false;
        if (Directory.Exists(value)) EncodeScriptIsDirectoryMode = true;
        else if (File.Exists(value)) EncodeScriptIsDirectoryMode = false;
        OnPropertyChanged(nameof(ScriptOutputExtension));
        EncodeScriptMessage = ScriptPathError();
    }

    partial void OnEncodeScriptIsDirectoryModeChanged(bool value)
    {
        EncodeScriptOverwrite = false;
        EncodeScriptOutputPath = value ? _scriptDirectoryOutput : _scriptFileOutput;
        EncodeScriptOriginalPath = value ? _scriptDirectoryTemplate : _scriptFileTemplate;
        EncodeScriptMessage = ScriptPathError();
    }

    partial void OnEncodeScriptOutputPathChanged(string value)
    {
        EncodeScriptOverwrite = false;
        if (EncodeScriptIsDirectoryMode) _scriptDirectoryOutput = value;
        else _scriptFileOutput = value;
        EncodeScriptMessage = ScriptPathError();
    }

    partial void OnEncodeScriptOriginalPathChanged(string value)
    {
        EncodeScriptOverwrite = false;
        if (EncodeScriptIsDirectoryMode) _scriptDirectoryTemplate = value;
        else _scriptFileTemplate = value;
        EncodeScriptMessage = ScriptPathError();
    }

    partial void OnSelectedScriptEncoderChanged(ITextEncoder? value)
    {
        EncodeScriptOverwrite = false;
        _scriptFileTemplate = _scriptDirectoryTemplate = string.Empty;
        EncodeScriptOriginalPath = EncodeScriptChsTable = string.Empty;
        // Refresh the two item sources before selecting defaults on a format change.
        OnPropertyChanged(nameof(ScriptVariants));
        OnPropertyChanged(nameof(ScriptEncodings));
        EncodeScriptVariant = ScriptVariants.FirstOrDefault();
        EncodeScriptEncoding = ScriptEncodings.FirstOrDefault();
        EncodeScriptCompress = value?.FormatId == "text.catsystem2.cst";
        RefreshScriptExtension();
    }

    partial void OnEncodeScriptVariantChanged(string? value)
    {
        EncodeScriptOverwrite = false;
        if (value == "bsi") EncodeScriptEncoding = "utf-8";
        RefreshScriptExtension();
    }

    private void RefreshScriptExtension()
    {
        OnPropertyChanged(nameof(ScriptOutputExtension));
        if (SelectedScriptEncoder is null || string.IsNullOrWhiteSpace(_scriptFileOutput) ||
            Directory.Exists(_scriptFileOutput)) return;
        _scriptFileOutput = Path.ChangeExtension(_scriptFileOutput, ScriptOutputExtension);
        if (!EncodeScriptIsDirectoryMode) EncodeScriptOutputPath = _scriptFileOutput;
    }

    partial void OnEncodeScriptChsTableChanged(string value)
    {
        EncodeScriptOverwrite = false;
        if (!string.IsNullOrWhiteSpace(value)) EncodeScriptEncoding = "gbk";
    }

    partial void OnEncodeScriptEncodingChanged(string? value) => EncodeScriptOverwrite = false;
    partial void OnEncodeScriptCompressChanged(bool value) => EncodeScriptOverwrite = false;

    private string ScriptPathError()
    {
        bool directory = EncodeScriptIsDirectoryMode;
        if (!string.IsNullOrWhiteSpace(EncodeScriptInputPath) &&
            !(directory ? Directory.Exists(EncodeScriptInputPath) : File.Exists(EncodeScriptInputPath)))
            return directory ? "请选择已有的输入目录。" : "请选择已有的输入脚本文件。";
        if (directory && File.Exists(EncodeScriptOutputPath))
            return "批量回写需要输出目录，当前路径是文件。";
        if (!directory && (Directory.Exists(EncodeScriptOutputPath) || Path.EndsInDirectorySeparator(EncodeScriptOutputPath)))
            return "单文件回写需要输出文件，请指定完整文件名。";
        if (!string.IsNullOrWhiteSpace(EncodeScriptOriginalPath) &&
            !(directory ? Directory.Exists(EncodeScriptOriginalPath) : File.Exists(EncodeScriptOriginalPath)))
            return directory ? "批量回写需要已有的原始模板目录。" : "单文件回写需要已有的原始模板文件。";
        return string.Empty;
    }

    private bool CanEncodeScript() => CanOpenRoot && SelectedScriptEncoder is not null &&
        !string.IsNullOrWhiteSpace(EncodeScriptInputPath) && !string.IsNullOrWhiteSpace(EncodeScriptOutputPath) &&
        (!ScriptTemplateRequired || !string.IsNullOrWhiteSpace(EncodeScriptOriginalPath)) &&
        EncodeScriptVariant is not null && EncodeScriptEncoding is not null && ScriptPathError().Length == 0;

    [RelayCommand(CanExecute = nameof(CanEncodeScript))]
    private async Task EncodeScriptAsync()
    {
        if (ScriptPathError() is { Length: > 0 } error)
        {
            EncodeScriptMessage = error;
            return;
        }
        if (!CanEncodeScript() || _scriptWritebackService is not { } service || SelectedScriptEncoder is not { } encoder) return;
        string source = EncodeScriptInputPath;
        string target = EncodeScriptOutputPath;
        string? template = string.IsNullOrWhiteSpace(EncodeScriptOriginalPath) ? null : EncodeScriptOriginalPath;
        bool overwrite = EncodeScriptOverwrite;
        bool directory = EncodeScriptIsDirectoryMode;
        var options = new ScriptEncodeOptions(EncodeScriptVariant, EncodeScriptEncoding,
            EncodeScriptCompress && encoder.SupportsCompression,
            IsNexasScript && !string.IsNullOrWhiteSpace(EncodeScriptChsTable)
                ? new Dictionary<string, string> { ["chs_tbl"] = EncodeScriptChsTable } : null);

        long seq = BeginBusyOperation(true, out var cts);
        var progress = new ThrottledProgress(p =>
        {
            if (seq != Volatile.Read(ref _busyOpSeq)) return;
            IsProgressIndeterminate = p.Fraction is null;
            ProgressValue = (p.Fraction ?? 0) * 100;
            EncodeScriptMessage = p.Stage switch
            {
                "script.scan" => $"正在扫描目录，已找到 {p.Completed:N0} 个脚本",
                "script.batch" => $"已回写 {p.Completed:N0}/{p.Total:N0} 个脚本 · {p.CurrentItem}",
                "script.read" => $"正在读取 · {p.CurrentItem}",
                "script.encode" => $"正在编码 · {encoder.DisplayName}",
                _ => $"正在写入 {FormatSize(p.Completed)} / {FormatSize(p.Total)}"
            };
        });

        try
        {
            StatusText = EncodeScriptMessage = "正在准备脚本回写…";
            var context = new OperationContext { CancellationToken = cts.Token, Progress = progress, Diagnostics = _diagSink };
            var result = await Task.Run(async () =>
            {
                if (directory)
                    return await service.EncodeDirectoryAsync(source, target, encoder.FormatId, template, options, overwrite, context);
                var file = await service.EncodeFileAsync(source, target, encoder.FormatId, template, options, overwrite, context);
                return file.IsSuccess
                    ? Result<IReadOnlyList<ScriptEncodeSummary>>.Ok([file.Value])
                    : file.MapFailure<IReadOnlyList<ScriptEncodeSummary>>();
            }, cts.Token);
            if (seq != Volatile.Read(ref _busyOpSeq)) return;
            if (!result.IsSuccess)
            {
                AddDiagnostic(result.Error!);
                StatusText = EncodeScriptMessage = $"回写失败 · {result.Error!.Message}\n{result.Error.Source}";
                return;
            }
            ProgressValue = 100;
            var items = result.Value;
            StatusText = EncodeScriptMessage = $"回写完成 · {items.Count:N0} 个脚本 · {items.Sum(s => (long)s.EntryCount):N0} 条文本 · " +
                $"{FormatSize(items.Sum(s => s.OutputBytes))}\n{target}";
        }
        catch (OperationCanceledException) { StatusText = EncodeScriptMessage = "脚本回写已取消"; }
        catch (Exception ex) { ReportError(EncodeScriptMessage = $"回写失败 · {ex.Message}"); }
        finally
        {
            progress.Complete();
            EncodeScriptOverwrite = false;
            EndBusyOperation(seq, cts);
        }
    }
}
