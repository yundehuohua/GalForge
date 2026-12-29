using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ArchiveRepackService _repackService;
    public IReadOnlyList<IArchiveWriter> ArchiveWriters => _registry.ArchiveWriters;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RepackCommand))]
    private string _repackInputDirectory = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RepackCommand))]
    private string _repackOutputPath = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RepackCommand))]
    [NotifyPropertyChangedFor(nameof(RepackVariantHint), nameof(HasRepackVariant))]
    private IArchiveWriter? _selectedRepackWriter;

    [ObservableProperty] private bool _repackCompress = true;
    [ObservableProperty] private bool _repackOverwrite;
    [ObservableProperty] private string _repackVariant = string.Empty;
    [ObservableProperty] private string _repackMessage = string.Empty;

    public bool HasRepackVariant => RepackVariantHint.Length > 0;
    public string RepackVariantHint => SelectedRepackWriter?.FormatId switch
    {
        "archive.artemis.pfs" => "默认 v8，可填 v6",
        "archive.bgi.arc" => "默认 v1，可填 arc20",
        _ => string.Empty
    };

    partial void OnSelectedRepackWriterChanged(IArchiveWriter? value)
    {
        RepackVariant = string.Empty;
        RepackCompress = value?.SupportsCompression == true;
        RepackOverwrite = false;
        if (value is not null && !string.IsNullOrWhiteSpace(RepackOutputPath))
            RepackOutputPath = Path.ChangeExtension(RepackOutputPath, value.DefaultExtension);
    }

    partial void OnRepackOutputPathChanged(string value) => RepackOverwrite = false;

    private bool CanRepack() => CanOpenRoot && SelectedRepackWriter is not null &&
        !string.IsNullOrWhiteSpace(RepackInputDirectory) && !string.IsNullOrWhiteSpace(RepackOutputPath);

    [RelayCommand(CanExecute = nameof(CanRepack))]
    private async Task RepackAsync()
    {
        if (!CanRepack() || SelectedRepackWriter is not { } writer) return;
        string source = RepackInputDirectory, output = RepackOutputPath;
        bool overwrite = RepackOverwrite;
        var options = new ArchiveWriteOptions(RepackCompress && writer.SupportsCompression, RepackVariant.Trim());
        long seq = BeginBusyOperation(true, out var cts);
        var progress = new ThrottledProgress(p =>
        {
            if (seq != Volatile.Read(ref _busyOpSeq)) return;
            IsProgressIndeterminate = p.Fraction is null;
            ProgressValue = (p.Fraction ?? 0) * 100;
            RepackMessage = p.Stage == "pack.scan"
                ? $"正在扫描目录，已找到 {p.Completed:N0} 个文件"
                : $"正在写入 {FormatSize(p.Completed)} / {FormatSize(p.Total)} · {p.CurrentItem}";
        });

        try
        {
            StatusText = RepackMessage = "正在准备打包…";
            var context = new OperationContext { CancellationToken = cts.Token, Progress = progress, Diagnostics = _diagSink };
            var result = await Task.Run(() => _repackService.RepackAsync(source, output, writer.FormatId,
                options, overwrite, context), cts.Token);
            if (seq != Volatile.Read(ref _busyOpSeq)) return;
            if (!result.IsSuccess)
            {
                AddDiagnostic(result.Error!);
                StatusText = RepackMessage = $"打包失败 · {result.Error!.Message}";
                return;
            }

            ProgressValue = 100;
            var summary = result.Value;
            StatusText = RepackMessage = $"打包完成 · {summary.EntryCount:N0} 个文件 · {FormatSize(summary.OutputBytes)}\n{summary.OutputPath}";
        }
        catch (OperationCanceledException)
        {
            StatusText = RepackMessage = "打包已取消";
        }
        catch (Exception ex)
        {
            ReportError(RepackMessage = $"打包失败 · {ex.Message}");
        }
        finally
        {
            progress.Complete();
            RepackOverwrite = false;
            EndBusyOperation(seq, cts);
        }
    }
}
