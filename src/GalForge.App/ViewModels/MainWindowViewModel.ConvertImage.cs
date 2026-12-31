using CommunityToolkit.Mvvm.Input;
using GalForge.Application;
using GalForge.Core.Media;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ImageConversionService _imageConversionService;
    public ConvertImageDialogViewModel ConvertImageDialogVm => field ??= ForwardDialog(
        new ConvertImageDialogViewModel(_registry, _imageConversionService, _diagSink, _lifetime.Token),
        nameof(ConvertImageMessage));

    public IReadOnlyList<IImageEncoder> ImageEncoders => ConvertImageDialogVm.ImageEncoders;
    public bool HasConvertImageVariant => ConvertImageDialogVm.HasConvertImageVariant;
    public bool CanConvertImageMultiFrame => ConvertImageDialogVm.CanConvertImageMultiFrame;
    public bool ConvertImageOutputIsFile => ConvertImageDialogVm.ConvertImageOutputIsFile;
    public string ConvertImageVariantHint => ConvertImageDialogVm.ConvertImageVariantHint;
    public string ConvertImageOutputHint => ConvertImageDialogVm.ConvertImageOutputHint;

    public string ConvertImageInputPath
    {
        get => ConvertImageDialogVm.ConvertImageInputPath;
        set => ConvertImageDialogVm.ConvertImageInputPath = value;
    }

    public string ConvertImageOutputPath
    {
        get => ConvertImageDialogVm.ConvertImageOutputPath;
        set => ConvertImageDialogVm.ConvertImageOutputPath = value;
    }

    public IImageEncoder? SelectedImageEncoder
    {
        get => ConvertImageDialogVm.SelectedImageEncoder;
        set => ConvertImageDialogVm.SelectedImageEncoder = value;
    }

    public bool ConvertImageIsDirectoryMode
    {
        get => ConvertImageDialogVm.ConvertImageIsDirectoryMode;
        set => ConvertImageDialogVm.ConvertImageIsDirectoryMode = value;
    }

    public bool ConvertImageMultiFrame
    {
        get => ConvertImageDialogVm.ConvertImageMultiFrame;
        set => ConvertImageDialogVm.ConvertImageMultiFrame = value;
    }

    public bool ConvertImageCompress
    {
        get => ConvertImageDialogVm.ConvertImageCompress;
        set => ConvertImageDialogVm.ConvertImageCompress = value;
    }

    public bool ConvertImageOverwrite
    {
        get => ConvertImageDialogVm.ConvertImageOverwrite;
        set => ConvertImageDialogVm.ConvertImageOverwrite = value;
    }

    public string ConvertImageVariant
    {
        get => ConvertImageDialogVm.ConvertImageVariant;
        set => ConvertImageDialogVm.ConvertImageVariant = value;
    }

    public string ConvertImageOffsetX
    {
        get => ConvertImageDialogVm.ConvertImageOffsetX;
        set => ConvertImageDialogVm.ConvertImageOffsetX = value;
    }

    public string ConvertImageOffsetY
    {
        get => ConvertImageDialogVm.ConvertImageOffsetY;
        set => ConvertImageDialogVm.ConvertImageOffsetY = value;
    }

    public string ConvertImageMessage
    {
        get => ConvertImageDialogVm.StatusMessage;
        set => ConvertImageDialogVm.SetStatus(value);
    }

    public IAsyncRelayCommand ConvertImageCommand => field ??=
        CreateMainOperationCommand(ConvertImageDialogVm, ConvertImageDialogVm.ConvertImageCommand);
}
