using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using GalForge.App.ViewModels;

namespace GalForge.App.Dialogs;

public sealed partial class RepackDialog : Window
{
    public RepackDialog() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (DataContext is MainWindowViewModel main)
        {
            DataContext = main.RepackDialogVm;
            RunButton.SetCurrentValue(Button.CommandProperty, main.RepackCommand);
            return;
        }
        base.OnDataContextChanged(e);
    }

    private async void OnPickSource(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RepackDialogViewModel vm) return;
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择要打包的目录", AllowMultiple = false
            });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
                vm.RepackInputDirectory = path;
        }
        catch (Exception ex) { vm.SetStatus($"无法选择目录 · {ex.Message}", DialogStatusKind.Danger); }
    }

    private async void OnPickOutput(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RepackDialogViewModel vm || vm.SelectedRepackWriter is not { } writer) return;
        try
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(vm.RepackInputDirectory));
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存封包",
                DefaultExtension = writer.DefaultExtension.TrimStart('.'),
                SuggestedFileName = (string.IsNullOrEmpty(name) ? "data" : name) + writer.DefaultExtension,
                FileTypeChoices = [new FilePickerFileType(writer.DisplayName)
                {
                    Patterns = writer.SupportedExtensions.Select(ext => "*" + ext).ToArray()
                }]
            });
            if (file?.TryGetLocalPath() is { } path)
                vm.RepackOutputPath = path;
        }
        catch (Exception ex) { vm.SetStatus($"无法选择输出文件 · {ex.Message}", DialogStatusKind.Danger); }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is RepackDialogViewModel { IsBusy: true } vm)
        {
            e.Cancel = true;
            vm.CancelCommand.Execute(null);
        }
        else if (DataContext is RepackDialogViewModel idle)
        {
            idle.RepackOverwrite = false;
            idle.RevealRepackKey = false;
        }
        base.OnClosing(e);
    }
}
