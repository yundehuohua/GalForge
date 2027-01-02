using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using GalForge.App.Dialogs;
using GalForge.App.Interaction;
using GalForge.App.ViewModels;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.IO;

namespace GalForge.App;

public sealed partial class MainWindow : Window
{
    private readonly PaneLayoutController _layout = new();
    private readonly ImagePanController _previewPan;
    private readonly ImagePanController _studioPan;

    private MainWindowViewModel? _boundVm;
    private GlobalSearchDialog? _globalSearchDialog;
    private bool _disposeCompleted;
    private bool _closingFlowActive;
    private bool _previewExpanded;
    private int _previousTabIndex;

    // Context menu hit-testing flags
    private bool _lastEntryContextClickOnItem = true;
    private bool _lastStudioLayerContextClickOnItem = true;
    private bool _lastDiagnosticsContextClickOnItem = true;

    // Studio canvas drag state
    private bool _spaceHeldForPan;
    private bool _isDraggingStudioLayer;
    private int? _studioDragPointerId;
    private IPointer? _studioDragPointer;
    private StudioLayerViewModel? _studioDragLayer;
    private Point _studioDragStartImagePoint;
    private int _studioDragStartOffsetX;
    private int _studioDragStartOffsetY;
    private Image? _studioDragTargetImage;

    public MainWindow()
    {
        InitializeComponent();

        _previewPan = new ImagePanController(
            PreviewScroller,
            () => Vm is { InspectorState: InspectorState.Image, PreviewFitToPane: false });
        _studioPan = new ImagePanController(
            StudioScroller,
            () => _spaceHeldForPan && Vm is { StudioFitToView: false },
            requireMiddleOrPredicate: true);

        AddHandler(DragDrop.DropEvent, OnDropAsync);
        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);

        AddHandler(KeyDownEvent, OnWindowKeyDownTunnel, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWindowKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        KeyDown += OnWindowKeyDownAsync;
        Deactivated += OnWindowDeactivated;
        SizeChanged += OnWindowSizeChanged;

        ExplorerGrid.SizeChanged += OnExplorerGridSizeChanged;
        StudioGrid.SizeChanged += OnStudioGridSizeChanged;
        SchemesGrid.SizeChanged += OnSchemesGridSizeChanged;

        EntryList.AddHandler(KeyDownEvent, OnEntryListKeyDownAsync, RoutingStrategies.Tunnel);
        EntryList.AddHandler(PointerPressedEvent, OnEntryListPointerPressed, RoutingStrategies.Tunnel);
        GalleryRowList.AddHandler(KeyDownEvent, OnEntryListKeyDownAsync, RoutingStrategies.Tunnel);
        GalleryRowList.AddHandler(PointerPressedEvent, OnGalleryListPointerPressed, RoutingStrategies.Tunnel);
        GalleryRowList.ContainerPrepared += OnGalleryRowContainerPrepared;
        GalleryRowList.ContainerClearing += OnGalleryRowContainerClearing;
        GalleryRowList.SizeChanged += (_, e) => Vm?.UpdateGalleryViewportWidth(e.NewSize.Width);
        PreviewTextSearchBox.AddHandler(KeyDownEvent, OnPreviewTextSearchBoxKeyDown, RoutingStrategies.Tunnel);
        StudioLayersList.AddHandler(KeyDownEvent, OnStudioLayersKeyDown, RoutingStrategies.Tunnel);
        StudioLayersList.AddHandler(PointerPressedEvent, OnStudioLayersPointerPressed, RoutingStrategies.Tunnel);
        DiagnosticsList.AddHandler(PointerPressedEvent, OnDiagnosticsPointerPressed, RoutingStrategies.Tunnel);

        AudioSeekSlider.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(AudioSeekSlider).Properties.IsLeftButtonPressed) Vm?.BeginAudioScrub();
        }, RoutingStrategies.Tunnel);
        AudioSeekSlider.AddHandler(PointerReleasedEvent, (_, _) => Vm?.EndAudioScrub(),
            RoutingStrategies.Bubble, handledEventsToo: true);
        AudioSeekSlider.PointerCaptureLost += (_, _) => Vm?.EndAudioScrub();
        PreviewFocusHost.AddHandler(KeyDownEvent, OnPreviewFocusHostKeyDown, RoutingStrategies.Tunnel);
        PreviewSurface.AddHandler(PointerWheelChangedEvent, OnPreviewSurfacePointerWheelChanged, RoutingStrategies.Tunnel);
        PreviewSurface.AddHandler(PointerPressedEvent, OnPreviewSurfacePointerPressed, RoutingStrategies.Tunnel);
        PreviewSurface.AddHandler(PointerMovedEvent, OnPreviewSurfacePointerMoved, RoutingStrategies.Tunnel);
        PreviewSurface.AddHandler(PointerReleasedEvent, OnPreviewSurfacePointerReleased, RoutingStrategies.Tunnel);
        PreviewSurface.PointerCaptureLost += (_, _) => _previewPan.Cancel(PreviewSurface);

        PreviewFitBox.SizeChanged += OnPreviewFitSizeChanged;
        PreviewFitImage.SizeChanged += OnPreviewFitSizeChanged;
        StudioFitBox.SizeChanged += OnStudioFitSizeChanged;
        StudioFitImage.SizeChanged += OnStudioFitSizeChanged;

        StudioCanvasSurface.AddHandler(PointerWheelChangedEvent, OnStudioCanvasPointerWheelChanged, RoutingStrategies.Tunnel);

        AddHandler(PointerReleasedEvent, OnWindowPointerReleasedCaptureSplitters, RoutingStrategies.Tunnel, handledEventsToo: true);
        TreeSplitter.AddHandler(PointerReleasedEvent, (_, _) => CaptureExplorerTreeSplit(), RoutingStrategies.Bubble, handledEventsToo: true);
        TreeSplitter.AddHandler(KeyUpEvent, (_, _) => CaptureExplorerTreeSplit(), RoutingStrategies.Tunnel, handledEventsToo: true);
        InspectorSplitter.AddHandler(PointerReleasedEvent, (_, _) => CaptureExplorerInspectorSplit(), RoutingStrategies.Bubble, handledEventsToo: true);
        InspectorSplitter.AddHandler(KeyUpEvent, (_, _) => CaptureExplorerInspectorSplit(), RoutingStrategies.Tunnel, handledEventsToo: true);
        StudioLayersSplitter.AddHandler(PointerReleasedEvent, (_, _) => CaptureStudioLayersSplit(), RoutingStrategies.Bubble, handledEventsToo: true);
        StudioLayersSplitter.AddHandler(KeyUpEvent, (_, _) => CaptureStudioLayersSplit(), RoutingStrategies.Tunnel, handledEventsToo: true);
        StudioPropertiesSplitter.AddHandler(PointerReleasedEvent, (_, _) => CaptureStudioPropertiesSplit(), RoutingStrategies.Bubble, handledEventsToo: true);
        StudioPropertiesSplitter.AddHandler(KeyUpEvent, (_, _) => CaptureStudioPropertiesSplit(), RoutingStrategies.Tunnel, handledEventsToo: true);
        SchemesSplitter.AddHandler(PointerReleasedEvent, (_, _) => CaptureSchemesSplit(), RoutingStrategies.Bubble, handledEventsToo: true);
        SchemesSplitter.AddHandler(KeyUpEvent, (_, _) => CaptureSchemesSplit(), RoutingStrategies.Tunnel, handledEventsToo: true);

        DataContextChanged += OnDataContextChanged;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_disposeCompleted || _boundVm is null) return;
        e.Cancel = true;
        if (_closingFlowActive) return;
        _closingFlowActive = true;
        var vm = _boundVm;
        _ = ConfirmDisposeAndCloseAsync(vm);
    }

    private async Task ConfirmDisposeAndCloseAsync(MainWindowViewModel vm)
    {
        bool confirmed;
        try
        {
            confirmed = await vm.ConfirmCanCloseWindowAsync();
        }
        catch (Exception ex)
        {
            _closingFlowActive = false;
            try { vm.ReportError($"关闭确认失败: {ex.Message}", isWarning: true); } catch { }
            return;
        }

        if (!confirmed)
        {
            _closingFlowActive = false;
            return;
        }

        try
        {
            await vm.DisposeAsync();
        }
        catch (Exception ex)
        {
            try { vm.ReportError($"关闭清理失败: {ex.Message}", isWarning: true); } catch { }
        }
        finally
        {
            _disposeCompleted = true;
            Dispatcher.UIThread.Post(Close);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_globalSearchDialog is { } searchDialog)
        {
            _globalSearchDialog = null;
            searchDialog.Close();
        }
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
            _boundVm.KeyEntryFocusRequested -= OnKeyEntryFocusRequested;
            _boundVm.EntryListResetRequested -= OnEntryListResetRequested;
            _boundVm.PreviewTextSelectionRequested -= OnPreviewTextSelectionRequested;
            _boundVm.PreviewTextSearchFocusRequested -= OnPreviewTextSearchFocusRequested;
            _boundVm.Breadcrumbs.CollectionChanged -= OnBreadcrumbsChanged;
            _boundVm.RestartForUpdateRequested -= OnRestartForUpdateRequested;
            _boundVm = null;
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        _spaceHeldForPan = false;
        _previewPan.Cancel(PreviewSurface);
        _studioPan.Cancel(StudioCanvasSurface);
        EndStudioLayerDrag(commitOffset: false);
        ClearDragOverlay();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
            _boundVm.KeyEntryFocusRequested -= OnKeyEntryFocusRequested;
            _boundVm.EntryListResetRequested -= OnEntryListResetRequested;
            _boundVm.PreviewTextSelectionRequested -= OnPreviewTextSelectionRequested;
            _boundVm.PreviewTextSearchFocusRequested -= OnPreviewTextSearchFocusRequested;
            _boundVm.Breadcrumbs.CollectionChanged -= OnBreadcrumbsChanged;
            _boundVm.RestartForUpdateRequested -= OnRestartForUpdateRequested;
        }

        _boundVm = Vm;
        if (_boundVm is null) return;

        _boundVm.InteractionService ??= new WindowInteractionService(this);
        _previousTabIndex = _boundVm.SelectedTabIndex;
        _boundVm.PropertyChanged += OnVmPropertyChanged;
        _boundVm.KeyEntryFocusRequested += OnKeyEntryFocusRequested;
        _boundVm.EntryListResetRequested += OnEntryListResetRequested;
        _boundVm.PreviewTextSelectionRequested += OnPreviewTextSelectionRequested;
        _boundVm.PreviewTextSearchFocusRequested += OnPreviewTextSearchFocusRequested;
        _boundVm.Breadcrumbs.CollectionChanged += OnBreadcrumbsChanged;
        _boundVm.RestartForUpdateRequested += OnRestartForUpdateRequested;

        ApplyTheme(_boundVm.IsDarkTheme);
        ApplyRailWidth();
        UpdateExplorerPanes();
        UpdateStudioPanes();
        UpdateSchemesPanes();
        UpdatePreviewFitScale();
        UpdateStudioFitScale();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is null) return;

        if (e.PropertyName == nameof(MainWindowViewModel.IsDarkTheme))
        {
            ApplyTheme(_boundVm.IsDarkTheme);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsRailExpanded))
        {
            ApplyRailWidth();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.SelectedTabIndex))
        {
            int next = _boundVm.SelectedTabIndex;
            if (_previousTabIndex != next)
            {
                if (_previousTabIndex == 0 && next != 0)
                {
                    _boundVm.PauseActiveMediaOnBackground();
                }
                if (_previewExpanded && next != 0)
                {
                    SetPreviewExpanded(false);
                }
                _spaceHeldForPan = false;
                _previewPan.Cancel(PreviewSurface);
                _studioPan.Cancel(StudioCanvasSurface);
                EndStudioLayerDrag(commitOffset: false);
                _previousTabIndex = next;
            }
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.ShowTreePane) or nameof(MainWindowViewModel.ShowInspectorPane))
        {
            UpdateExplorerPanes();
            if (!_boundVm.ShowInspectorPane) _boundVm.PauseActiveMediaOnBackground();
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.ShowStudioLayersPane) or nameof(MainWindowViewModel.ShowStudioPropertiesPane))
        {
            UpdateStudioPanes();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.HasOpenedRoot))
        {
            if (!_boundVm.HasOpenedRoot)
            {
                if (_previewExpanded) SetPreviewExpanded(false);
                if (_globalSearchDialog is { } searchDialog)
                {
                    _globalSearchDialog = null;
                    searchDialog.Close();
                }
            }
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.PreviewBitmap))
        {
            _previewPan.Cancel(PreviewSurface);
            Dispatcher.UIThread.Post(UpdatePreviewFitScale, DispatcherPriority.Loaded);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.StudioPreviewBitmap))
        {
            _studioPan.Cancel(StudioCanvasSurface);
            Dispatcher.UIThread.Post(UpdateStudioFitScale, DispatcherPriority.Loaded);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.PreviewFitToPane))
        {
            if (_boundVm.PreviewFitToPane) _previewPan.Cancel(PreviewSurface);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.StudioFitToView))
        {
            if (_boundVm.StudioFitToView) _studioPan.Cancel(StudioCanvasSurface);
        }
    }

    private static void ApplyTheme(bool dark)
    {
        if (global::Avalonia.Application.Current is { } app)
        {
            app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        }
    }

    private void OnKeyEntryFocusRequested(object? sender, EventArgs e)
    {
        var vm = _boundVm;
        if (vm is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(vm, _boundVm) || vm.SelectedTabIndex != 2) return;
            vm.SchemesRightTabIndex = 0;
            KeyValueBox.Focus();
            KeyValueBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnEntryListResetRequested(object? sender, VfsNode? scrollTarget) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (Vm is { IsExplorerGalleryView: true } vm)
            {
                if (scrollTarget is not null && vm.FindGalleryRowForNode(scrollTarget) is { } row)
                {
                    GalleryRowList.ScrollIntoView(row);
                }
                else if (GalleryRowList.Scroll is ScrollViewer gsv)
                {
                    gsv.Offset = new Vector(0, 0);
                }
                return;
            }
            if (scrollTarget is not null)
            {
                EntryList.ScrollIntoView(scrollTarget);
            }
            else if (EntryList.Scroll is ScrollViewer sv)
            {
                sv.Offset = new Vector(0, 0);
            }
        }, DispatcherPriority.Loaded);

    private void OnPreviewTextSelectionRequested(object? sender, (int Start, int Length) range) =>
        Dispatcher.UIThread.Post(() =>
        {
            int textLen = PreviewTextBox.Text?.Length ?? 0;
            int start = Math.Clamp(range.Start, 0, textLen);
            int end = Math.Clamp(range.Start + range.Length, start, textLen);
            PreviewTextBox.SelectionStart = start;
            PreviewTextBox.SelectionEnd = end;
            PreviewTextBox.CaretIndex = end;
        }, DispatcherPriority.Background);

    private void OnPreviewTextSearchFocusRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            PreviewTextSearchBox.Focus();
            PreviewTextSearchBox.SelectAll();
        }, DispatcherPriority.Input);

    private void OnGlobalSearchClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { HasOpenedRoot: true } vm) return;
        vm.GlobalSearchDialogVm.RefreshLocationContext();
        if (_globalSearchDialog is { } existing)
        {
            existing.Activate();
            return;
        }
        var dialog = new GlobalSearchDialog { DataContext = vm.GlobalSearchDialogVm };
        _globalSearchDialog = dialog;
        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_globalSearchDialog, dialog))
                _globalSearchDialog = null;
        };
        dialog.Show(this);
    }

    private void OnBreadcrumbsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            double maxX = Math.Max(0, BreadcrumbScroller.Extent.Width - BreadcrumbScroller.Viewport.Width);
            BreadcrumbScroller.Offset = new Vector(maxX, 0);
        }, DispatcherPriority.Loaded);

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

    private static void RevealInFileManager(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (OperatingSystem.IsWindows())
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
            else if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
        }
    }

    private async void OnOpenFolderClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanOpenRoot: true } vm) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择游戏目录",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await vm.OpenPathAsync(local, switchToExplorer: true);
            }
        }, "打开游戏目录");

    private async void OnOpenArchiveClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanOpenRoot: true } vm) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择资源包、图像或元数据文件",
                AllowMultiple = false
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } local)
            {
                await vm.OpenPathAsync(local, switchToExplorer: true);
            }
        }, "打开资源包");

    private async void OnRepackClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanOpenRoot: true } vm) return;
            vm.RepackDialogVm.RepackOverwrite = false;
            vm.RepackDialogVm.SetStatus(string.Empty);
            vm.RefreshRepackSchemeOptions();
            await new RepackDialog { DataContext = vm.RepackDialogVm }.ShowDialog(this);
        }, "打包封包");

    private async void OnConvertImageClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanOpenRoot: true } vm) return;
            vm.ConvertImageDialogVm.ConvertImageOverwrite = false;
            vm.ConvertImageDialogVm.SetStatus(string.Empty);
            await new ConvertImageDialog { DataContext = vm.ConvertImageDialogVm }.ShowDialog(this);
        }, "转为游戏图像");

    private async void OnEncodeScriptClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanOpenRoot: true } vm) return;
            vm.EncodeScriptDialogVm.EncodeScriptOverwrite = false;
            vm.EncodeScriptDialogVm.SetStatus(string.Empty);
            await new EncodeScriptDialog { DataContext = vm.EncodeScriptDialogVm }.ShowDialog(this);
        }, "脚本回写");

    private async void OnOpenUpdateDialogClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { } vm) return;
            var dialog = new UpdateDialog { DataContext = vm };
            if (!vm.IsUpdateBusy && !vm.HasUpdateCandidate && !vm.IsUpdateReadyToInstall)
                vm.CheckForUpdatesCommand.Execute(null);
            await dialog.ShowDialog(this);
        }, "检查更新");

    private void OnRestartForUpdateRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(Close);

    private async void OnPastePathOpenClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanOpenRoot: true } vm || Clipboard is null) return;
            string? text = await Clipboard.TryGetTextAsync();
            if (string.IsNullOrWhiteSpace(text))
            {
                vm.StatusText = "剪贴板为空，请先复制游戏目录或封包路径";
                return;
            }
            string candidate = text.Trim().Trim('"', '\'');
            await vm.OpenPathAsync(candidate, switchToExplorer: true);
        }, "粘贴路径打开");

    private async void OnOpenUserDataClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(() => Task.Run(() =>
        {
            var directory = Directory.CreateDirectory(GalForgePaths.UserDataDirectory);
            RevealInFileManager(directory.FullName);
        }), "打开用户数据文件夹");

    private void OnRevealRootInExplorerClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || string.IsNullOrWhiteSpace(vm.OpenedRootPath)) return;
        try { RevealInFileManager(vm.OpenedRootPath); }
        catch (Exception ex) { vm.ReportError($"打开资源管理器失败: {ex.Message}", isWarning: true); }
    }

    private void OnRevealRecentInExplorerClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { DataContext: RecentPathEntry entry }) return;
        if (!vm.TryGetRecentHostPath(entry, out string hostPath))
        {
            vm.StatusText = "该路径当前无法在资源管理器中访问";
            return;
        }
        try { RevealInFileManager(hostPath); }
        catch (Exception ex) { vm.ReportError($"打开资源管理器失败: {ex.Message}", isWarning: true); }
    }

    private void OnRevealSelectedInExplorerClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || !vm.TryGetSelectedHostPath(out string hostPath)) return;
        try { RevealInFileManager(hostPath); }
        catch (Exception ex) { vm.ReportError($"打开资源管理器失败: {ex.Message}", isWarning: true); }
    }

    private async void OnExtractSelectedClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExtractSelected: true } vm) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择解包输出目录",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await vm.ExtractSelectedAsync(local);
            }
        }, "解包选中项");

    private async void OnExtractListClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExtractCurrentList: true } vm) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择解包输出目录",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await vm.ExtractCurrentListAsync(local);
            }
        }, "批量解包");

    private async void OnSendToStudioClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanSendSelectedToStudio: true } vm) return;
            await vm.SendSelectedToStudioAsync();
        }, "送入立绘合成");

    private async void OnComposeSiblingDiffsClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanComposeSiblingDiffs: true } vm) return;
            await vm.ComposeSiblingDiffsForSelectedAsync();
        }, "自动拼合同组差分");

    private async void OnBatchComposeSelectedPngClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanBatchComposeSelectedMetadata: true } vm) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择整批立绘合成输出目录 (PNG)",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
                await vm.BatchComposeSelectedMetadataAsync(local, webp: false);
        }, "批量合成立绘");

    private async void OnBatchComposeSelectedWebpClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanBatchComposeSelectedMetadata: true } vm) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择整批立绘合成输出目录 (WebP)",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
                await vm.BatchComposeSelectedMetadataAsync(local, webp: true);
        }, "批量合成立绘 WebP");

    private async void OnImportStudioImagesClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanImportStudio: true } vm) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入立绘 PNG/WebP 图层",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("Images") { Patterns = ["*.png", "*.webp", "*.bmp", "*.jpg", "*.jpeg"] }
                ]
            });
            var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrEmpty(p)).Cast<string>().ToArray();
            if (paths.Length > 0) await vm.ImportStudioImagesAsync(paths);
        }, "导入图层");

    private async void OnImportStudioFolderClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanImportStudio: true } vm) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择散图立绘目录（自动智能分组）",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await vm.ImportStudioFolderAsync(local);
            }
        }, "智能分组导入");

    private async void OnOpenStudioProjectClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanImportStudio: true } vm) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "打开立绘项目 JSON",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("GalForge Project") { Patterns = ["*.json"] }]
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } local)
            {
                await vm.LoadStudioProjectAsync(local);
            }
        }, "打开项目");

    private async void OnSaveStudioProjectClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExportStudio: true } vm) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存立绘项目 JSON",
                DefaultExtension = "json",
                SuggestedFileName = "sprite.galproj.json"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await vm.SaveStudioProjectAsync(local);
            }
        }, "保存项目");

    private async void OnExportStudioPsdClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExportStudio: true } vm) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出分层 PSD (PackBits RLE)",
                DefaultExtension = "psd",
                SuggestedFileName = "sprite.psd"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await vm.ExportStudioPsdAsync(local);
            }
        }, "导出 PSD");

    private async void OnBatchExportStudioPngClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExportStudio: true } vm) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择批量差分 PNG 导出目录",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await vm.BatchExportStudioAsync(local, webp: false);
            }
        }, "批量导出 PNG");

    private async void OnBatchExportStudioWebpClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExportStudio: true } vm) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择批量差分 WebP 导出目录",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } local)
            {
                await vm.BatchExportStudioAsync(local, webp: true);
            }
        }, "批量导出 WebP");

    private async void OnExportStudioPngClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExportStudio: true } vm) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出合成 PNG",
                DefaultExtension = "png",
                SuggestedFileName = "sprite.png"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await vm.ExportStudioImageAsync(local, webp: false);
            }
        }, "导出 PNG");

    private async void OnExportStudioWebpClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExportStudio: true } vm) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出合成 WebP",
                DefaultExtension = "webp",
                SuggestedFileName = "sprite.webp"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await vm.ExportStudioImageAsync(local, webp: true);
            }
        }, "导出 WebP");

    private async void OnExportDecodedAudioClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExportAudio: true } vm) return;
            string ext = vm.CurrentAudioSuggestedExtension.TrimStart('.');
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存解码后的音频",
                DefaultExtension = ext,
                SuggestedFileName = $"{vm.CurrentAudioBaseName}.{ext}"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await vm.ExportCurrentAudioAsync(local, convertToWav: false);
            }
        }, "保存音频");

    private async void OnExportAudioAsWavClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { CanExportAudio: true } vm) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "将音频转换为 WAV 保存",
                DefaultExtension = "wav",
                SuggestedFileName = $"{vm.CurrentAudioBaseName}.wav"
            });
            if (file?.TryGetLocalPath() is { } local)
            {
                await vm.ExportCurrentAudioAsync(local, convertToWav: true);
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

    private async void OnImportSchemePackClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入社区方案包 JSON",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } local)
            {
                await Vm.ImportSchemePackAsync(local, overwrite: false);
            }
        }, "导入社区方案包");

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

    private async void OnExtractRuntimeKeyFromHintClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            string? exe = await PickGameExecutableAsync();
            if (exe is null) return;
            await Vm.ExtractRuntimeKeyAsync(exe, Vm.ActiveProtectionHint);
        }, "运行时密钥提取");

    private async void OnExtractRuntimeKeyClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            string? exe = await PickGameExecutableAsync();
            if (exe is null) return;
            await Vm.ExtractRuntimeKeyAsync(exe);
        }, "运行时密钥提取");

    private async Task<string?> PickGameExecutableAsync()
    {
        string? folder = null;
        if (Vm is not null && !string.IsNullOrWhiteSpace(Vm.OpenedRootPath))
        {
            folder = Directory.Exists(Vm.OpenedRootPath)
                ? Vm.OpenedRootPath
                : Path.GetDirectoryName(Vm.OpenedRootPath);
        }

        var options = new FilePickerOpenOptions
        {
            Title = "选择要启动并扫描的游戏主程序（.exe）",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Executable") { Patterns = ["*.exe"] }]
        };
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
        {
            try
            {
                options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(folder);
            }
            catch
            {
                // Fall back to the default picker location.
            }
        }

        var files = await StorageProvider.OpenFilePickerAsync(options);
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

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

    private async void OnCopySelectedPathClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null || Clipboard is null) return;
            var paths = Vm.GetSelectedDisplayPaths();
            if (paths.Count == 0) return;
            await Clipboard.SetTextAsync(string.Join(Environment.NewLine, paths));
            Vm.StatusText = paths.Count == 1 ? $"已复制路径: {paths[0]}" : $"已复制 {paths.Count} 条路径";
        }, "复制路径");

    private async void OnCopyPreviewTextClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null || string.IsNullOrEmpty(Vm.PreviewText) || Clipboard is null) return;
            await Clipboard.SetTextAsync(Vm.PreviewText);
            Vm.StatusText = "已复制预览文本";
        }, "复制预览文本");

    private async void OnCopyDiagnosticsClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is null || Clipboard is null) return;
            string dump = Vm.BuildDiagnosticsDumpText();
            if (string.IsNullOrEmpty(dump)) return;
            await Clipboard.SetTextAsync(dump);
            Vm.StatusText = "已复制诊断日志到剪贴板";
        }, "复制日志");

    private async void OnCopySelectedDiagnosticClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { SelectedDiagnostic: { } item } vm || Clipboard is null) return;
            string text = vm.BuildDiagnosticText(item);
            if (string.IsNullOrEmpty(text)) return;
            await Clipboard.SetTextAsync(text);
            vm.StatusText = "已复制选中诊断日志";
        }, "复制日志");

    private async void OnCopySanitizedDiagnosticReportClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(async () =>
        {
            if (Vm is not { } vm) return;
            if (Clipboard is null)
            {
                vm.StatusText = "当前环境无法访问剪贴板，未能复制诊断报告";
                return;
            }
            string report = await vm.BuildSanitizedDiagnosticReportAsync();
            if (string.IsNullOrEmpty(report)) return;
            await Clipboard.SetTextAsync(report);
            vm.StatusText = "已复制脱敏诊断报告到剪贴板";
        }, "复制脱敏报告");
}
