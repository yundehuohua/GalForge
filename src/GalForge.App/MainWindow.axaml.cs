using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using GalForge.App.ViewModels;
using GalForge.Core.Vfs;

namespace GalForge.App;

public sealed partial class MainWindow : Window
{
    private MainWindowViewModel? _boundVm;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, OnDropAsync);
        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        KeyDown += OnWindowKeyDownAsync;
        EntryList.AddHandler(KeyDownEvent, OnEntryListKeyDownAsync, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
            _boundVm.KeyEntryFocusRequested -= OnKeyEntryFocusRequested;
            _boundVm.Breadcrumbs.CollectionChanged -= OnBreadcrumbsChanged;
        }
        _boundVm = Vm;
        if (_boundVm is null) return;
        _boundVm.PropertyChanged += OnVmPropertyChanged;
        _boundVm.KeyEntryFocusRequested += OnKeyEntryFocusRequested;
        _boundVm.Breadcrumbs.CollectionChanged += OnBreadcrumbsChanged;
        ApplyTheme(_boundVm.IsDarkTheme);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsDarkTheme) && _boundVm is not null)
        {
            ApplyTheme(_boundVm.IsDarkTheme);
        }
    }

    private static void ApplyTheme(bool dark)
    {
        if (global::Avalonia.Application.Current is { } app)
        {
            app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        }
    }

    private void OnKeyEntryFocusRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => KeyValueBox.Focus(), DispatcherPriority.Background);

    private void OnBreadcrumbsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() => BreadcrumbScroller.ScrollToEnd(), DispatcherPriority.Background);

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

    private async void OnExtractSelectedClick(object? sender, RoutedEventArgs e)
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
                await Vm.ExtractSelectedAsync(local);
            }
        }, "解包选中项");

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

    private async void OnExportDecodedAudioClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            string ext = Vm.CurrentAudioSuggestedExtension.TrimStart('.');
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存解码后的音频",
                DefaultExtension = ext,
                SuggestedFileName = $"{Vm.CurrentAudioBaseName}.{ext}"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await Vm.ExportCurrentAudioAsync(local, convertToWav: false);
            }
        }, "保存音频");

    private async void OnExportAudioAsWavClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "将音频转换为 WAV 保存",
                DefaultExtension = "wav",
                SuggestedFileName = $"{Vm.CurrentAudioBaseName}.wav"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await Vm.ExportCurrentAudioAsync(local, convertToWav: true);
            }
        }, "转换 WAV");

    private async void OnImportSystemJsonClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 RPG Maker MV/MZ 的 System.json",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("System.json") { Patterns = ["System.json", "*.json"] }]
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } local)
            {
                await Vm.ImportSystemJsonAsync(local);
            }
        }, "导入 System.json");

    private async void OnImportKeyOverridesJsonClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入密钥方案 JSON",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } local)
            {
                await Vm.ImportKeyOverridesJsonAsync(local);
            }
        }, "导入密钥 JSON");

    private async void OnExportKeyOverridesJsonClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出本地密钥方案 JSON",
                DefaultExtension = "json",
                SuggestedFileName = "schemes.user.json"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await Vm.ExportKeyOverridesJsonAsync(local);
            }
        }, "导出密钥 JSON");

    private async void OnBrowseVgmstreamClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 vgmstream-cli.exe",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Executable") { Patterns = ["*.exe"] }]
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } local)
            {
                Vm.VgmstreamPath = local;
            }
        }, "选择外部工具");

    private void OnDragEnter(object? sender, DragEventArgs e) => UpdateDrag(e);
    private void OnDragOver(object? sender, DragEventArgs e) => UpdateDrag(e);

    private void UpdateDrag(DragEventArgs e)
    {
        bool files = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = files ? DragDropEffects.Copy : DragDropEffects.None;
        if (Vm is not null) Vm.IsDragOver = files;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        var p = e.GetPosition(this);
        if (Vm is not null && (p.X <= 0 || p.Y <= 0 || p.X >= Bounds.Width || p.Y >= Bounds.Height))
        {
            Vm.IsDragOver = false;
        }
    }

    private async void OnDropAsync(object? sender, DragEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            Vm.IsDragOver = false;
            Vm.SelectedTabIndex = 0;
            var items = e.DataTransfer.TryGetFiles();
            if (items is null) return;
            var first = items.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrEmpty(first))
            {
                await Vm.OpenPathAsync(first);
            }
        }, "拖放打开");

    private async void OnEntryDoubleTapped(object? sender, TappedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is VfsNode node)
            {
                e.Handled = true;
                await Vm.OpenEntryAsync(node);
            }
        }, "打开");

    private async void OnEntryListKeyDownAsync(object? sender, KeyEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            if (e.Key == Key.Enter && Vm.SelectedFileNode is { } n)
            {
                e.Handled = true;
                await Vm.OpenEntryAsync(n);
            }
            else if (e.Key == Key.Back)
            {
                e.Handled = true;
                Vm.NavigateUpCommand.Execute(null);
            }
            else if (e.Key == Key.Left && e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            {
                e.Handled = true;
                Vm.NavigateBackCommand.Execute(null);
            }
        }, "键盘导航");

    private async void OnWindowKeyDownAsync(object? sender, KeyEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (ctrl && e.Key == Key.O)
            {
                e.Handled = true;
                if (shift) OnOpenArchiveClick(this, new RoutedEventArgs());
                else OnOpenFolderClick(this, new RoutedEventArgs());
                return;
            }
            if (FocusManager?.GetFocusedElement() is TextBox) return;

            if (Vm.SelectedTabIndex == 0)
            {
                if (e.Key == Key.Back)
                {
                    e.Handled = true;
                    Vm.NavigateUpCommand.Execute(null);
                }
                else if (e.Key == Key.Left && e.KeyModifiers.HasFlag(KeyModifiers.Alt))
                {
                    e.Handled = true;
                    Vm.NavigateBackCommand.Execute(null);
                }
                return;
            }

            if (Vm.SelectedTabIndex != 1 || Vm.SelectedStudioLayer is null) return;

            int step = shift ? 10 : 1;
            switch (e.Key)
            {
                case Key.Left: await Vm.NudgeSelectedLayerAsync(-step, 0); e.Handled = true; break;
                case Key.Right: await Vm.NudgeSelectedLayerAsync(step, 0); e.Handled = true; break;
                case Key.Up: await Vm.NudgeSelectedLayerAsync(0, -step); e.Handled = true; break;
                case Key.Down: await Vm.NudgeSelectedLayerAsync(0, step); e.Handled = true; break;
            }
        }, "快捷键");
}
