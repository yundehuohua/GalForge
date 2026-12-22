using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using GalForge.App.ViewModels;

namespace GalForge.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, OnDropAsync);
        KeyDown += OnWindowKeyDownAsync;
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private async Task RunSafeAsync(Func<Task> action, string contextLabel)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            Vm?.ReportError($"{contextLabel}: 操作已取消", isWarning: true);
        }
        catch (Exception ex)
        {
            Vm?.ReportError($"{contextLabel} 失败: {ex.Message}");
        }
    }

    private async void OnOpenFolderClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择游戏目录",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await Vm.OpenPathAsync(local);
            }
        }, "打开游戏目录");

    private async void OnOpenArchiveClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择资源包或元数据文件",
                AllowMultiple = false
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } local)
            {
                await Vm.OpenPathAsync(local);
            }
        }, "打开资源包");

    private async void OnExtractListClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择解包输出目录",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await Vm.ExtractCurrentListAsync(local);
            }
        }, "批量解包");

    private async void OnSendToStudioClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            await Vm.SendSelectedToStudioAsync();
        }, "送入立绘合成");

    private async void OnImportStudioImagesClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入立绘 PNG/WebP 图层",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("Images") { Patterns = ["*.png", "*.webp", "*.bmp", "*.jpg"] }
                ]
            });
            var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrEmpty(p)).Cast<string>().ToArray();
            await Vm.ImportStudioImagesAsync(paths);
        }, "导入图层");

    private async void OnImportStudioFolderClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择散图立绘目录（自动智能分组）",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await Vm.ImportStudioFolderAsync(local);
            }
        }, "智能分组导入");

    private async void OnOpenStudioProjectClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "打开立绘项目 JSON",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("GalForge Project") { Patterns = ["*.json"] }]
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } local)
            {
                await Vm.LoadStudioProjectAsync(local);
            }
        }, "打开项目");

    private async void OnSaveStudioProjectClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存立绘项目 JSON",
                DefaultExtension = "json",
                SuggestedFileName = "sprite.galproj.json"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await Vm.SaveStudioProjectAsync(local);
            }
        }, "保存项目");

    private async void OnExportStudioPsdClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出分层 PSD (PackBits RLE)",
                DefaultExtension = "psd",
                SuggestedFileName = "sprite.psd"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await Vm.ExportStudioPsdAsync(local);
            }
        }, "导出 PSD");

    private async void OnBatchExportStudioClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择批量差分导出目录",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await Vm.BatchExportStudioAsync(local, webp: false);
            }
        }, "批量导出");

    private async void OnExportStudioPngClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出合成 PNG",
                DefaultExtension = "png",
                SuggestedFileName = "sprite.png"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await Vm.ExportStudioImageAsync(local, webp: false);
            }
        }, "导出 PNG");

    private async void OnExportStudioWebpClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出合成 WebP",
                DefaultExtension = "webp",
                SuggestedFileName = "sprite.webp"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await Vm.ExportStudioImageAsync(local, webp: true);
            }
        }, "导出 WebP");

    private void OnToggleThemeClick(object? sender, RoutedEventArgs e)
    {
        if (global::Avalonia.Application.Current is null) return;
        bool currentlyDark = global::Avalonia.Application.Current.ActualThemeVariant == ThemeVariant.Dark;
        global::Avalonia.Application.Current.RequestedThemeVariant = currentlyDark ? ThemeVariant.Light : ThemeVariant.Dark;
    }

    private async void OnDropAsync(object? sender, DragEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var items = e.DataTransfer.TryGetFiles();
            if (items is null) return;
            var first = items.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrEmpty(first))
            {
                await Vm.OpenPathAsync(first);
            }
        }, "拖放打开");

    private async void OnWindowKeyDownAsync(object? sender, KeyEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null || Vm.SelectedTabIndex != 1 || Vm.SelectedStudioLayer is null) return;
            if (FocusManager?.GetFocusedElement() is TextBox) return;

            int step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
            switch (e.Key)
            {
                case Key.Left: await Vm.NudgeSelectedLayerAsync(-step, 0); e.Handled = true; break;
                case Key.Right: await Vm.NudgeSelectedLayerAsync(step, 0); e.Handled = true; break;
                case Key.Up: await Vm.NudgeSelectedLayerAsync(0, -step); e.Handled = true; break;
                case Key.Down: await Vm.NudgeSelectedLayerAsync(0, step); e.Handled = true; break;
            }
        }, "微调图层");
}
