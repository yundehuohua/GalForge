using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using GalForge.App.ViewModels;

namespace GalForge.App.Dialogs;

public sealed partial class EncodeScriptDialog : Window
{
    public EncodeScriptDialog() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (DataContext is MainWindowViewModel main)
        {
            DataContext = main.EncodeScriptDialogVm;
            return;
        }
        base.OnDataContextChanged(e);
    }

    private async void OnPickInputFile(object? sender, RoutedEventArgs e) =>
        await PickAsync("选择输入脚本文件", false, (vm, path) => vm.EncodeScriptInputPath = path);

    private async void OnPickInputFolder(object? sender, RoutedEventArgs e) =>
        await PickAsync("选择输入脚本目录", true, (vm, path) => vm.EncodeScriptInputPath = path);

    private async void OnPickOriginal(object? sender, RoutedEventArgs e) =>
        await PickAsync("选择原始模板", DataContext is EncodeScriptDialogViewModel { EncodeScriptIsDirectoryMode: true },
            (vm, path) => vm.EncodeScriptOriginalPath = path);

    private async void OnPickTable(object? sender, RoutedEventArgs e) =>
        await PickAsync("选择 CHS.TBL", false, (vm, path) => vm.EncodeScriptChsTable = path);

    private async Task PickAsync(string title, bool folder, Action<EncodeScriptDialogViewModel, string> setPath)
    {
        if (DataContext is not EncodeScriptDialogViewModel vm) return;
        try
        {
            IStorageItem? item = folder
                ? (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title })).FirstOrDefault()
                : (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title })).FirstOrDefault();
            if (item?.TryGetLocalPath() is { } path) setPath(vm, path);
        }
        catch (Exception ex) { vm.SetStatus($"无法选择路径 · {ex.Message}", DialogStatusKind.Danger); }
    }

    private async void OnPickOutput(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not EncodeScriptDialogViewModel vm || vm.SelectedScriptEncoder is not { } encoder) return;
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
        catch (Exception ex) { vm.SetStatus($"无法选择输出位置 · {ex.Message}", DialogStatusKind.Danger); }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is EncodeScriptDialogViewModel { IsBusy: true } vm)
        {
            e.Cancel = true;
            vm.CancelCommand.Execute(null);
        }
        else if (DataContext is EncodeScriptDialogViewModel idle) idle.EncodeScriptOverwrite = false;
        base.OnClosing(e);
    }
}
