using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.Media;
using GalForge.Core.Operations;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ImageConversionService _imageConversionService;
    public IReadOnlyList<IImageEncoder> ImageEncoders => _registry.ImageEncoders;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConvertImageCommand))]
    private string _convertImageInputPath = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConvertImageCommand))]
    private string _convertImageOutputPath = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConvertImageCommand))]
    [NotifyPropertyChangedFor(nameof(ConvertImageVariantHint), nameof(HasConvertImageVariant), nameof(CanConvertImageMultiFrame))]
    private IImageEncoder? _selectedImageEncoder;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanConvertImageMultiFrame), nameof(ConvertImageOutputIsFile))]
    private bool _convertImageIsDirectoryMode;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ConvertImageOutputIsFile))]
    private bool _convertImageMultiFrame;

    [ObservableProperty] private bool _convertImageCompress = true;
    [ObservableProperty] private bool _convertImageOverwrite;
    [ObservableProperty] private string _convertImageVariant = string.Empty;
    [ObservableProperty] private string _convertImageOffsetX = string.Empty;
    [ObservableProperty] private string _convertImageOffsetY = string.Empty;
    [ObservableProperty] private string _convertImageMessage = string.Empty;

    public bool HasConvertImageVariant => ConvertImageVariantHint.Length > 0;
    public bool CanConvertImageMultiFrame => ConvertImageIsDirectoryMode && SelectedImageEncoder?.SupportsMultiFrame == true;
    public bool ConvertImageOutputIsFile => !ConvertImageIsDirectoryMode || ConvertImageMultiFrame;

    public string ConvertImageVariantHint => SelectedImageEncoder?.FormatId switch
    {
        "image.tlg" => "默认 tlg5，可填 tlg0",
        "image.catsystem2.hg3" => "默认 std，可填 png",
        "image.bgi" => "默认 cbg1，可填 raw / raw-delta",
        "image.g00" => "自动，可填 type0 / type2",
        _ => string.Empty
    };

    partial void OnConvertImageInputPathChanged(string value)
    {
        ConvertImageOverwrite = false;
        if (string.IsNullOrWhiteSpace(value)) return;
        if (Directory.Exists(value)) ConvertImageIsDirectoryMode = true;
        else if (File.Exists(value)) ConvertImageIsDirectoryMode = false;
    }

    private string _imageFileOutput = string.Empty;
    private string _imageDirectoryOutput = string.Empty;

    public string ConvertImageOutputHint => ConvertImageOutputIsFile ? "选择输出文件" : "选择批量输出目录";

    partial void OnConvertImageIsDirectoryModeChanged(bool value)
    {
        if (!ConvertImageMultiFrame) RestoreOutputPath();
        else ConvertImageOverwrite = false;
    }

    partial void OnConvertImageMultiFrameChanged(bool value)
    {
        if (ConvertImageIsDirectoryMode) RestoreOutputPath();
    }

    private void RestoreOutputPath()
    {
        ConvertImageOverwrite = false;
        ConvertImageOutputPath = ConvertImageOutputIsFile ? _imageFileOutput : _imageDirectoryOutput;
        OnPropertyChanged(nameof(ConvertImageOutputHint));
    }

    partial void OnSelectedImageEncoderChanged(IImageEncoder? value)
    {
        ConvertImageVariant = string.Empty;
        ConvertImageCompress = value?.SupportsCompression == true;
        ConvertImageOverwrite = false;
        if (value?.SupportsMultiFrame != true)
            ConvertImageMultiFrame = false;
        if (value is not null && !string.IsNullOrWhiteSpace(_imageFileOutput))
        {
            _imageFileOutput = Path.ChangeExtension(_imageFileOutput, value.DefaultExtension);
            if (ConvertImageOutputIsFile) ConvertImageOutputPath = _imageFileOutput;
        }
    }

    partial void OnConvertImageOutputPathChanged(string value)
    {
        ConvertImageOverwrite = false;
        if (ConvertImageOutputIsFile) _imageFileOutput = value;
        else _imageDirectoryOutput = value;
    }

    private bool CanConvertImage() => CanOpenRoot && SelectedImageEncoder is not null &&
        !string.IsNullOrWhiteSpace(ConvertImageInputPath) && !string.IsNullOrWhiteSpace(ConvertImageOutputPath);

    private bool TryReadOffset(string input, string axis, out int? offset)
    {
        offset = null;
        if (string.IsNullOrWhiteSpace(input)) return true;
        if (int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            offset = value;
            return true;
        }

        ConvertImageMessage = $"偏移 {axis} 必须是整数。";
        return false;
    }

    [RelayCommand(CanExecute = nameof(CanConvertImage))]
    private async Task ConvertImageAsync()
    {
        if (!CanConvertImage() || SelectedImageEncoder is not { } encoder) return;

        if (!TryReadOffset(ConvertImageOffsetX, "X", out var offsetX) ||
            !TryReadOffset(ConvertImageOffsetY, "Y", out var offsetY)) return;

        string source = ConvertImageInputPath;
        string output = ConvertImageOutputPath;
        bool overwrite = ConvertImageOverwrite;
        bool isDir = ConvertImageIsDirectoryMode || Directory.Exists(source);
        bool multiFrame = isDir && ConvertImageMultiFrame;
        var options = new ImageEncodeOptions(
            Compress: ConvertImageCompress && encoder.SupportsCompression,
            Variant: string.IsNullOrWhiteSpace(ConvertImageVariant) ? null : ConvertImageVariant.Trim(),
            OffsetX: offsetX,
            OffsetY: offsetY);

        long seq = BeginBusyOperation(true, out var cts);
        var progress = new ThrottledProgress(p =>
        {
            if (seq != Volatile.Read(ref _busyOpSeq)) return;
            IsProgressIndeterminate = p.Fraction is null;
            ProgressValue = (p.Fraction ?? 0) * 100;
            ConvertImageMessage = p.Stage switch
            {
                "convert.scan" => $"正在扫描目录，已找到 {p.Completed:N0} 张图像",
                "convert.batch" when p.Completed < p.Total =>
                    $"正在转换第 {p.Completed + 1:N0}/{p.Total:N0} 张 · {p.CurrentItem}",
                "convert.decode" => $"正在解码 · {p.CurrentItem}",
                "convert.encode" => $"正在编码为 {encoder.DisplayName}…",
                "convert.write" => $"正在写入 {FormatSize(p.Completed)} / {FormatSize(p.Total)}",
                _ => $"正在转换 ({p.Completed:N0}/{p.Total ?? 0:N0}) · {p.CurrentItem}"
            };
        });

        try
        {
            StatusText = ConvertImageMessage = "正在准备图像转换…";
            var context = new OperationContext { CancellationToken = cts.Token, Progress = progress, Diagnostics = _diagSink };

            var result = await Task.Run(async () =>
            {
                if (isDir)
                    return await _imageConversionService.ConvertDirectoryAsync(
                        source, output, encoder.FormatId, options, multiFrame, overwrite, context);

                var file = await _imageConversionService.ConvertFileAsync(
                    source, output, encoder.FormatId, options, overwrite, context);
                return file.IsSuccess
                    ? Result<IReadOnlyList<ImageConvertSummary>>.Ok([file.Value])
                    : file.MapFailure<IReadOnlyList<ImageConvertSummary>>();
            }, cts.Token);

            if (seq != Volatile.Read(ref _busyOpSeq)) return;
            if (!result.IsSuccess)
            {
                AddDiagnostic(result.Error!);
                StatusText = ConvertImageMessage = $"转换失败 · {result.Error!.Message}";
                return;
            }

            ProgressValue = 100;
            var summaries = result.Value;
            if (isDir && !multiFrame)
            {
                long totalBytes = summaries.Sum(static item => item.OutputBytes);
                StatusText = ConvertImageMessage = $"批量转换完成 · {summaries.Count:N0} 张图像 · {FormatSize(totalBytes)}\n{output}";
            }
            else
            {
                var item = summaries[0];
                StatusText = ConvertImageMessage =
                    $"转换完成 · {item.FrameCount:N0} 帧 · {item.Width}×{item.Height} · {FormatSize(item.OutputBytes)}\n{item.OutputPath}";
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = ConvertImageMessage = "图像转换已取消";
        }
        catch (Exception ex)
        {
            ReportError(ConvertImageMessage = $"转换失败 · {ex.Message}");
        }
        finally
        {
            progress.Complete();
            ConvertImageOverwrite = false;
            EndBusyOperation(seq, cts);
        }
    }
}
