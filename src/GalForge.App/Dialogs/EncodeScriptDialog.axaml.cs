using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using GalForge.App.ViewModels;

namespace GalForge.App.Dialogs;

public sealed partial class EncodeScriptDialog : Window
{
    public EncodeScriptDialog() => InitializeComponent();

    private async void OnPickInputFile(object? sender, RoutedEventArgs e) =>
        await PickAsync("选择输入脚本文件", false, (vm, path) => vm.EncodeScriptInputPath = path);

    private async void OnPickInputFolder(object? sender, RoutedEventArgs e) =>
        await PickAsync("选择输入脚本目录", true, (vm, path) => vm.EncodeScriptInputPath = path);

    private async void OnPickOriginal(object? sender, RoutedEventArgs e) =>
        await PickAsync("选择原始模板", DataContext is MainWindowViewModel { EncodeScriptIsDirectoryMode: true },
            (vm, path) => vm.EncodeScriptOriginalPath = path);

    private async void OnPickTable(object? sender, RoutedEventArgs e) =>
        await PickAsync("选择 CHS.TBL", false, (vm, path) => vm.EncodeScriptChsTable = path);

    private async Task PickAsync(string title, bool folder, Action<MainWindowViewModel, string> setPath)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        try
        {
            IStorageItem? item = folder
                ? (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title })).FirstOrDefault()
                : (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title })).FirstOrDefault();
            if (item?.TryGetLocalPath() is { } path) setPath(vm, path);
        }
        catch (Exception ex) { vm.EncodeScriptMessage = $"无法选择路径 · {ex.Message}"; }
    }

    private async void OnPickOutput(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || vm.SelectedScriptEncoder is not { } encoder) return;
        if (vm.EncodeScriptIsDirectoryMode)
        {
            await PickAsync("选择批量输出目录", true, (model, path) => model.EncodeScriptOutputPath = path);
            return;
        }
        try
        {
            string stem = Path.GetFileNameWithoutExtension(vm.EncodeScriptInputPath);
            if (encoder.SupportedExtensions.Contains(Path.GetExtension(stem), StringComparer.OrdinalIgnoreCase))
                stem = Path.GetFileNameWithoutExtension(stem);
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存回写脚本",
                DefaultExtension = vm.ScriptOutputExtension.TrimStart('.'),
                SuggestedFileName = (string.IsNullOrEmpty(stem) ? "output" : stem) + vm.ScriptOutputExtension,
                FileTypeChoices = [new FilePickerFileType(encoder.DisplayName)
                {
                    Patterns = encoder.SupportedExtensions.Select(ext => "*" + ext).ToArray()
                }]
            });
            if (file?.TryGetLocalPath() is { } path) vm.EncodeScriptOutputPath = path;
        }
        catch (Exception ex) { vm.EncodeScriptMessage = $"无法选择输出位置 · {ex.Message}"; }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is MainWindowViewModel { IsBusy: true } vm)
        {
            e.Cancel = true;
            vm.CancelActiveOperationCommand.Execute(null);
        }
        else if (DataContext is MainWindowViewModel idle) idle.EncodeScriptOverwrite = false;
        base.OnClosing(e);
    }
}
