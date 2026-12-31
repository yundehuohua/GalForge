using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using GalForge.App.ViewModels;

namespace GalForge.App.Dialogs;

public sealed partial class ConvertImageDialog : Window
{
    public ConvertImageDialog() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (DataContext is MainWindowViewModel main)
        {
            DataContext = main.ConvertImageDialogVm;
            RunButton.SetCurrentValue(Button.CommandProperty, main.ConvertImageCommand);
            return;
        }
        base.OnDataContextChanged(e);
    }

    private async void OnPickInputFile(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ConvertImageDialogViewModel vm) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择要转换的图像",
                AllowMultiple = false
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            {
                vm.ConvertImageIsDirectoryMode = false;
                vm.ConvertImageInputPath = path;
            }
        }
        catch (Exception ex) { vm.SetStatus($"无法选择文件 · {ex.Message}", DialogStatusKind.Danger); }
    }

    private async void OnPickInputFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ConvertImageDialogViewModel vm) return;
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择包含图像的目录",
                AllowMultiple = false
            });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
            {
                vm.ConvertImageIsDirectoryMode = true;
                vm.ConvertImageInputPath = path;
            }
        }
        catch (Exception ex) { vm.SetStatus($"无法选择目录 · {ex.Message}", DialogStatusKind.Danger); }
    }

    private async void OnPickOutput(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ConvertImageDialogViewModel vm || vm.SelectedImageEncoder is not { } encoder) return;
        try
        {
            if (vm.ConvertImageOutputIsFile)
            {
                string stem = Path.GetFileNameWithoutExtension(vm.ConvertImageInputPath);
                if (string.IsNullOrEmpty(stem))
                    stem = Path.GetFileName(Path.TrimEndingDirectorySeparator(vm.ConvertImageInputPath));
                var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "保存转换后的图像",
                    DefaultExtension = encoder.DefaultExtension.TrimStart('.'),
                    SuggestedFileName = (string.IsNullOrEmpty(stem) ? "output" : stem) + encoder.DefaultExtension,
                    FileTypeChoices = [new FilePickerFileType(encoder.DisplayName)
                    {
                        Patterns = encoder.SupportedExtensions.Select(ext => "*" + ext).ToArray()
                    }]
                });
                if (file?.TryGetLocalPath() is { } path)
                    vm.ConvertImageOutputPath = path;
            }
            else
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "选择批量输出目录",
                    AllowMultiple = false
                });
                if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
                    vm.ConvertImageOutputPath = path;
            }
        }
        catch (Exception ex) { vm.SetStatus($"无法选择输出位置 · {ex.Message}", DialogStatusKind.Danger); }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is ConvertImageDialogViewModel { IsBusy: true } vm)
        {
            e.Cancel = true;
            vm.CancelCommand.Execute(null);
        }
        else if (DataContext is ConvertImageDialogViewModel idle)
        {
            idle.ConvertImageOverwrite = false;
        }
        base.OnClosing(e);
    }
}
