using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using GalForge.App.Interaction;
using GalForge.App.ViewModels;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App;

public sealed partial class MainWindow
{
    private void CaptureExplorerTreeSplit()
    {
        if (_boundVm is { } vm)
        {
            Dispatcher.UIThread.Post(() => _layout.CaptureExplorerTreePreferred(ExplorerGrid, vm.ShowTreePane),
                DispatcherPriority.Loaded);
        }
    }

    private void CaptureExplorerInspectorSplit()
    {
        if (_boundVm is { } vm)
        {
            Dispatcher.UIThread.Post(() => _layout.CaptureExplorerInspectorPreferred(ExplorerGrid, vm.ShowInspectorPane),
                DispatcherPriority.Loaded);
        }
    }

    private void CaptureStudioLayersSplit()
    {
        if (_boundVm is { } vm)
        {
            Dispatcher.UIThread.Post(() => _layout.CaptureStudioLayersPreferred(StudioGrid, vm.ShowStudioLayersPane, vm.ShowStudioPropertiesPane),
                DispatcherPriority.Loaded);
        }
    }

    private void CaptureStudioPropertiesSplit()
    {
        if (_boundVm is { } vm)
        {
            Dispatcher.UIThread.Post(() => _layout.CaptureStudioPropertiesPreferred(StudioGrid, vm.ShowStudioLayersPane, vm.ShowStudioPropertiesPane),
                DispatcherPriority.Loaded);
        }
    }

    private void CaptureSchemesSplit()
    {
        Dispatcher.UIThread.Post(() => _layout.CaptureSchemesPreferred(SchemesGrid), DispatcherPriority.Loaded);
    }

    private void OnWindowPointerReleasedCaptureSplitters(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<GridSplitter>(includeSelf: true) is { } splitter)
        {
            if (ReferenceEquals(splitter, TreeSplitter)) CaptureExplorerTreeSplit();
            else if (ReferenceEquals(splitter, InspectorSplitter)) CaptureExplorerInspectorSplit();
            else if (ReferenceEquals(splitter, StudioLayersSplitter)) CaptureStudioLayersSplit();
            else if (ReferenceEquals(splitter, StudioPropertiesSplitter)) CaptureStudioPropertiesSplit();
            else if (ReferenceEquals(splitter, SchemesSplitter)) CaptureSchemesSplit();
        }
    }

    private void OnEntryListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Vm is null) return;
        var selected = EntryList.SelectedItems?.OfType<VfsNode>().ToArray() ?? [];
        Vm.UpdateSelectedFileNodes(selected);
    }

    private void OnEntryListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(EntryList).Properties.IsRightButtonPressed) return;
        var src = e.Source as Visual;
        var item = src?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        _lastEntryContextClickOnItem = item is not null;
        if (item?.DataContext is VfsNode node && EntryList.SelectedItems is { } items)
        {
            if (!items.Contains(node))
            {
                EntryList.SelectedItems.Clear();
                EntryList.SelectedItem = node;
            }
        }
        else if (item is null)
        {
            EntryList.SelectedItems?.Clear();
            EntryList.SelectedItem = null;
        }
    }

    private void OnGalleryListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(GalleryRowList).Properties.IsRightButtonPressed) return;
        var src = e.Source as Visual;
        var hitTile = src?.GetVisualAncestors().Append(src).OfType<Border>()
            .FirstOrDefault(b => b.DataContext is GalleryTileViewModel);
        _lastEntryContextClickOnItem = hitTile is not null;
        if (hitTile is null && Vm is { } vm)
        {
            vm.SelectedFileNode = null;
            vm.UpdateSelectedFileNodes([]);
            vm.SyncGalleryTileSelection();
        }
    }

    private void OnGalleryTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { DataContext: GalleryTileViewModel tile }) return;
        var pt = e.GetCurrentPoint(sender as Visual);
        bool right = pt.Properties.IsRightButtonPressed;
        if (!pt.Properties.IsLeftButtonPressed && !right) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _lastEntryContextClickOnItem = true;
        vm.SelectGalleryTile(tile, ctrl, shift, right);
        if (!right) e.Handled = true;
    }

    private async void OnGalleryTileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { DataContext: GalleryTileViewModel tile }) return;
        e.Handled = true;
        await RunSafeAsync(() => vm.OpenEntryAsync(tile.Node), "打开条目");
    }

    private void OnGalleryRowContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (Vm is { } vm && e.Container.DataContext is GalleryRowViewModel row)
            vm.RequestGalleryRowThumbnails(row);
    }

    private void OnGalleryRowContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (Vm is { } vm && e.Container.DataContext is GalleryRowViewModel row)
            vm.ReleaseGalleryRowThumbnails(row);
    }

    private void OnPreviewTextSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                if (vm.PrevPreviewTextMatchCommand.CanExecute(null))
                    vm.PrevPreviewTextMatchCommand.Execute(null);
            }
            else if (vm.NextPreviewTextMatchCommand.CanExecute(null))
            {
                vm.NextPreviewTextMatchCommand.Execute(null);
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.ClosePreviewTextSearchCommand.Execute(null);
            PreviewTextBox.Focus();
        }
    }

    private void OnStudioLayersKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && Vm is { SelectedTabIndex: 1 } vm &&
            !IsTextInputFocused(FocusManager?.GetFocusedElement()) &&
            vm.RemoveSelectedLayerCommand.CanExecute(null))
        {
            vm.RemoveSelectedLayerCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnStudioLayersPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(StudioLayersList).Properties.IsRightButtonPressed) return;
        var src = e.Source as Visual;
        var item = src?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        _lastStudioLayerContextClickOnItem = item is not null;
        if (item?.DataContext is StudioLayerViewModel layer)
        {
            StudioLayersList.SelectedItem = layer;
        }
    }

    private void OnDiagnosticsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(DiagnosticsList).Properties.IsRightButtonPressed) return;
        var src = e.Source as Visual;
        var item = src?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        _lastDiagnosticsContextClickOnItem = item is not null;
        if (item?.DataContext is DiagnosticMessage msg)
        {
            DiagnosticsList.SelectedItem = msg;
        }
    }

    private void OnEntryContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (!_lastEntryContextClickOnItem || Vm is null || !Vm.HasSelection) e.Cancel = true;
        _lastEntryContextClickOnItem = true;
    }

    private void OnStudioLayerContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (!_lastStudioLayerContextClickOnItem || Vm?.SelectedStudioLayer is null) e.Cancel = true;
        _lastStudioLayerContextClickOnItem = true;
    }

    private void OnDiagnosticsContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (!_lastDiagnosticsContextClickOnItem || Vm?.SelectedDiagnostic is null) e.Cancel = true;
        _lastDiagnosticsContextClickOnItem = true;
    }

    private async void OnEntryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null) return;
        if (e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is VfsNode node)
        {
            await RunSafeAsync(() => Vm.OpenEntryAsync(node), "打开条目");
        }
    }

    private async void OnEntryListKeyDownAsync(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        if (e.Key == Key.Enter && Vm.SelectedFileNode is { } node && !Vm.IsMultiSelection)
        {
            e.Handled = true;
            await RunSafeAsync(() => Vm.OpenEntryAsync(node), "打开条目");
        }
        else if (e.Key == Key.Back)
        {
            if (Vm.NavigateUpCommand.CanExecute(null))
            {
                e.Handled = true;
                Vm.NavigateUpCommand.Execute(null);
            }
        }
        else if (e.Key == Key.Left && e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            if (Vm.NavigateBackCommand.CanExecute(null))
            {
                e.Handled = true;
                Vm.NavigateBackCommand.Execute(null);
            }
        }
        else if (e.Key == Key.Right && e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            if (Vm.NavigateForwardCommand.CanExecute(null))
            {
                e.Handled = true;
                Vm.NavigateForwardCommand.Execute(null);
            }
        }
    }

    private void OnPreviewDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_previewPan.IsDragging) return;
        if (ImagePanController.IsInteractiveChrome(e.Source as Visual)) return;
        TogglePreviewExpanded();
        e.Handled = true;
    }

    private void OnPreviewSurfacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _previewPan.OnPointerPressed(PreviewSurface, e);
    }

    private void OnPreviewSurfacePointerMoved(object? sender, PointerEventArgs e)
    {
        _previewPan.OnPointerMoved(PreviewSurface, e);
    }

    private void OnPreviewSurfacePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _previewPan.OnPointerReleased(PreviewSurface, e);
    }

    private void OnPreviewSurfacePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Vm?.PreviewBitmap is null || Math.Abs(e.Delta.Y) < 1e-6) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || Vm.PreviewFitToPane)
        {
            ZoomPreview(e.Delta.Y > 0 ? 1.15 : 1.0 / 1.15);
            e.Handled = true;
        }
    }

    private void ZoomPreview(double factor)
    {
        if (Vm is not { PreviewBitmap: { } bmp } vm) return;
        bool wasFit = vm.PreviewFitToPane;
        if (wasFit)
        {
            vm.PreviewFitScale = FitScale(PreviewFitBox.Bounds.Size, bmp.Size);
        }
        Vector oldCenter = wasFit
            ? new Vector(0.5, 0.5)
            : ComputeNormalizedCenter(PreviewScroller);

        vm.AdjustPreviewZoom(factor);
        RestoreNormalizedCenter(PreviewScroller, oldCenter);
    }

    private void ZoomStudio(double factor)
    {
        if (Vm is not { StudioPreviewBitmap: { } bmp } vm) return;
        bool wasFit = vm.StudioFitToView;
        if (wasFit)
        {
            vm.StudioFitScale = FitScale(StudioFitBox.Bounds.Size, bmp.Size);
        }
        Vector oldCenter = wasFit
            ? new Vector(0.5, 0.5)
            : ComputeNormalizedCenter(StudioScroller);

        vm.AdjustStudioZoom(factor);
        RestoreNormalizedCenter(StudioScroller, oldCenter);
    }

    private static Vector ComputeNormalizedCenter(ScrollViewer scroller)
    {
        if (scroller.Extent.Width <= 0 || scroller.Extent.Height <= 0) return new Vector(0.5, 0.5);
        return new Vector(
            (scroller.Offset.X + scroller.Viewport.Width / 2) / scroller.Extent.Width,
            (scroller.Offset.Y + scroller.Viewport.Height / 2) / scroller.Extent.Height);
    }

    private static void RestoreNormalizedCenter(ScrollViewer scroller, Vector normCenter) =>
        Dispatcher.UIThread.Post(() =>
        {
            double maxX = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
            double maxY = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
            if (maxX <= 0 && maxY <= 0) return;
            double x = Math.Clamp(normCenter.X * scroller.Extent.Width - scroller.Viewport.Width / 2, 0, maxX);
            double y = Math.Clamp(normCenter.Y * scroller.Extent.Height - scroller.Viewport.Height / 2, 0, maxY);
            scroller.Offset = new Vector(x, y);
        }, DispatcherPriority.Loaded);

    private void OnStudioCanvasPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Vm?.StudioPreviewBitmap is null || Math.Abs(e.Delta.Y) < 1e-6) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || Vm.StudioFitToView)
        {
            ZoomStudio(e.Delta.Y > 0 ? 1.15 : 1.0 / 1.15);
            e.Handled = true;
        }
    }

    private void OnStudioCanvasPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is null) return;
        var props = e.GetCurrentPoint(StudioCanvasSurface).Properties;
        bool wantsPan = props.IsMiddleButtonPressed || (props.IsLeftButtonPressed && _spaceHeldForPan);
        if (wantsPan)
        {
            _studioPan.OnPointerPressed(StudioCanvasSurface, e);
            // Always swallow pan-intent presses so Fit/small images never fall through into moving a layer.
            e.Handled = true;
            return;
        }

        if (!Vm.HasStudioLayers || Vm.SelectedStudioLayer is not { } layer) return;
        if (!props.IsLeftButtonPressed) return;
        if (ImagePanController.IsInteractiveChrome(e.Source as Visual)) return;

        var target = Vm.StudioFitToView ? StudioFitImage : StudioZoomImage;
        if (target.Source is null || target.Bounds.Width <= 0 || target.Bounds.Height <= 0) return;

        _isDraggingStudioLayer = true;
        _studioDragPointerId = e.Pointer.Id;
        _studioDragPointer = e.Pointer;
        _studioDragLayer = layer;
        _studioDragTargetImage = target;
        _studioDragStartImagePoint = e.GetPosition(target);
        _studioDragStartOffsetX = layer.OffsetX;
        _studioDragStartOffsetY = layer.OffsetY;
        e.Pointer.Capture(StudioCanvasSurface);
        StudioCanvasSurface.Cursor = new Cursor(StandardCursorType.SizeAll);
        e.Handled = true;
    }

    private void OnStudioCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_studioPan.OnPointerMoved(StudioCanvasSurface, e)) return;
        if (!_isDraggingStudioLayer || e.Pointer.Id != _studioDragPointerId ||
            _studioDragTargetImage is null || Vm is null || _studioDragLayer is null)
        {
            return;
        }
        if (!ReferenceEquals(Vm.SelectedStudioLayer, _studioDragLayer))
        {
            EndStudioLayerDrag(commitOffset: false);
            return;
        }

        var current = e.GetPosition(_studioDragTargetImage);
        int dx = (int)Math.Round(current.X - _studioDragStartImagePoint.X);
        int dy = (int)Math.Round(current.Y - _studioDragStartImagePoint.Y);
        Vm.SetSelectedLayerOffset(_studioDragStartOffsetX + dx, _studioDragStartOffsetY + dy);
        e.Handled = true;
    }

    private void OnStudioCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_studioPan.OnPointerReleased(StudioCanvasSurface, e)) return;
        if (_isDraggingStudioLayer && e.Pointer.Id == _studioDragPointerId)
        {
            EndStudioLayerDrag(commitOffset: true);
            e.Handled = true;
        }
    }

    private void OnStudioCanvasPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _studioPan.Cancel(StudioCanvasSurface);
        EndStudioLayerDrag(commitOffset: true);
    }

    private void EndStudioLayerDrag(bool commitOffset)
    {
        if (!_isDraggingStudioLayer) return;
        var layer = _studioDragLayer;
        var pointer = _studioDragPointer;
        _isDraggingStudioLayer = false;
        _studioDragPointerId = null;
        _studioDragPointer = null;
        _studioDragLayer = null;
        _studioDragTargetImage = null;
        try { pointer?.Capture(null); } catch { }
        StudioCanvasSurface.Cursor = Cursor.Default;

        if (layer is not null && Vm is { } vm && ReferenceEquals(vm.SelectedStudioLayer, layer))
        {
            // Always finish the VM drag gesture so _dragLayer never merges subsequent edits into an interrupted drag.
            vm.CommitStudioDragOffset(layer.OffsetX, layer.OffsetY);
        }
        _ = commitOffset;
    }

    private static bool IsNavigationProtectedControl(IInputElement? focused)
    {
        if (focused is not Visual visual) return false;
        return visual.GetVisualAncestors().Append(visual).Any(static v =>
            v is TextBox or NumericUpDown or ComboBox or ComboBoxItem or Slider or ListBoxItem or TreeViewItem);
    }

    private static bool IsTextInputFocused(IInputElement? focused)
    {
        if (focused is not Visual visual) return false;
        return visual.GetVisualAncestors().Append(visual).Any(static v => v is TextBox or NumericUpDown);
    }

    private static bool IsInteractiveSpaceControl(IInputElement? focused)
    {
        if (focused is not Visual visual) return false;
        return visual.GetVisualAncestors().Append(visual).Any(static v =>
            v is TextBox or NumericUpDown or Button or ToggleButton or CheckBox or RadioButton or ComboBox or Slider or TreeViewItem or ListBoxItem);
    }

    private void OnPreviewFocusHostKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_previewExpanded || Vm is not { SelectedTabIndex: 0, HasOpenedRoot: true } vm) return;
        if (e.KeyModifiers != KeyModifiers.None || IsNavigationProtectedControl(FocusManager?.GetFocusedElement())) return;

        if (e.Key is Key.Left or Key.Up)
        {
            if (vm.PreviousEntryCommand.CanExecute(null))
            {
                vm.PreviousEntryCommand.Execute(null);
                e.Handled = true;
            }
        }
        else if (e.Key is Key.Right or Key.Down)
        {
            if (vm.NextEntryCommand.CanExecute(null))
            {
                vm.NextEntryCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void OnWindowKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        var focused = FocusManager?.GetFocusedElement();
        if (e.Key == Key.Space && Vm.SelectedTabIndex == 1 && !IsInteractiveSpaceControl(focused))
        {
            _spaceHeldForPan = true;
        }
        if (e.Key == Key.Space && Vm.SelectedTabIndex == 0 &&
            (ReferenceEquals(focused, AudioSeekSlider) || !IsInteractiveSpaceControl(focused)))
        {
            if (Vm.InspectorState == InspectorState.Audio && Vm.ToggleAudioPlaybackCommand.CanExecute(null))
            {
                Vm.ToggleAudioPlaybackCommand.Execute(null);
                e.Handled = true;
            }
            else if (Vm.HasAnimationPreview && Vm.HasAnimationDuration)
            {
                Vm.ToggleAnimationPlaybackCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            _spaceHeldForPan = false;
        }
    }

    private async void OnWindowKeyDownAsync(object? sender, KeyEventArgs e)
    {
        if (Vm is null || Vm.IsInitializing) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var focused = FocusManager?.GetFocusedElement();
        bool inText = IsTextInputFocused(focused);

        // Ctrl+1..5 switches workspace tabs
        if (ctrl && !shift && e.Key is >= Key.D1 and <= Key.D5)
        {
            Vm.SelectedTabIndex = e.Key - Key.D1;
            e.Handled = true;
            return;
        }

        // Ctrl+O / Ctrl+Shift+O open folder / archive
        if (ctrl && e.Key == Key.O)
        {
            if (Vm.CanOpenRoot)
            {
                e.Handled = true;
                if (shift) OnOpenArchiveClick(sender, e);
                else OnOpenFolderClick(sender, e);
            }
            return;
        }

        if (e.Key == Key.Escape && Vm.BrowseStatus != null)
        {
            Vm.CancelReads();
            e.Handled = true;
            return;
        }

        // Expanded preview toggle (F11) & Escape restore
        if (Vm.SelectedTabIndex == 0 && Vm.HasOpenedRoot && Vm.ShowInspectorPane &&
            (e.Key == Key.F11 || (_previewExpanded && e.Key == Key.Escape)))
        {
            e.Handled = true;
            TogglePreviewExpanded();
            return;
        }

        // Expanded preview stepping fallback when focus stayed on window or expand button
        if (_previewExpanded && Vm.SelectedTabIndex == 0 && e.KeyModifiers == KeyModifiers.None && !IsNavigationProtectedControl(focused))
        {
            if (e.Key is Key.Left or Key.Up && Vm.PreviousEntryCommand.CanExecute(null))
            {
                Vm.PreviousEntryCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Right or Key.Down && Vm.NextEntryCommand.CanExecute(null))
            {
                Vm.NextEntryCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        // Ctrl+Shift+F opens Global Search dialog on Explorer
        if (ctrl && shift && e.Key == Key.F && Vm.SelectedTabIndex == 0 && Vm.HasOpenedRoot)
        {
            e.Handled = true;
            OnGlobalSearchClick(sender, new RoutedEventArgs());
            return;
        }

        // F3 / Shift+F3 steps text preview search matches
        if (e.Key == Key.F3 && Vm.SelectedTabIndex == 0 &&
            Vm.InspectorState == InspectorState.Text && Vm.IsPreviewTextSearchOpen)
        {
            if (shift)
            {
                if (Vm.PrevPreviewTextMatchCommand.CanExecute(null))
                {
                    Vm.PrevPreviewTextMatchCommand.Execute(null);
                    e.Handled = true;
                }
            }
            else if (Vm.NextPreviewTextMatchCommand.CanExecute(null))
            {
                Vm.NextPreviewTextMatchCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        // Ctrl+F focuses current page's search box (or Inspector text find bar when focused inside Inspector)
        if (ctrl && e.Key == Key.F)
        {
            if (Vm.SelectedTabIndex == 0 && Vm.HasOpenedRoot)
            {
                bool focusInInspector = focused is Visual focusedVisual &&
                    focusedVisual.GetVisualAncestors().Append(focusedVisual).Any(v => ReferenceEquals(v, InspectorPane));
                if (Vm.InspectorState == InspectorState.Text && (_previewExpanded || focusInInspector))
                {
                    Vm.OpenPreviewTextSearchCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
                if (_previewExpanded) SetPreviewExpanded(false);
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
            else if (Vm.SelectedTabIndex == 1 && Vm.HasStudioLayers)
            {
                StudioLayerSearchBox.Focus();
                StudioLayerSearchBox.SelectAll();
                e.Handled = true;
            }
            else if (Vm.SelectedTabIndex == 2)
            {
                SchemeSearchBox.Focus();
                SchemeSearchBox.SelectAll();
                e.Handled = true;
            }
            else if (Vm.SelectedTabIndex == 4)
            {
                DiagnosticsSearchBox.Focus();
                DiagnosticsSearchBox.SelectAll();
                e.Handled = true;
            }
            return;
        }

        // Esc clears active search boxes
        if (e.Key == Key.Escape)
        {
            if (ReferenceEquals(focused, SearchBox) && Vm.HasSearchQuery)
            {
                Vm.ClearSearchCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (ReferenceEquals(focused, StudioLayerSearchBox) && Vm.HasStudioLayerFilter)
            {
                Vm.StudioLayerSearchQuery = string.Empty;
                e.Handled = true;
                return;
            }
            if (ReferenceEquals(focused, SchemeSearchBox) && Vm.HasSchemeSearchQuery)
            {
                Vm.ClearSchemeSearchCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (ReferenceEquals(focused, DiagnosticsSearchBox) && Vm.HasDiagnosticsSearchQuery)
            {
                Vm.ClearDiagnosticsSearchCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        // F5 refreshes Explorer
        if (e.Key == Key.F5 && Vm.SelectedTabIndex == 0 && Vm.HasOpenedRoot)
        {
            e.Handled = true;
            if (Vm.RefreshCurrentFolderCommand.CanExecute(null))
            {
                await RunSafeAsync(() => Vm.RefreshCurrentFolderCommand.ExecuteAsync(null), "刷新目录");
            }
            return;
        }

        // Ctrl+0 / Ctrl++ / Ctrl+- zoom on both Explorer & Studio
        if (ctrl && !inText)
        {
            bool isZero = e.Key is Key.D0 or Key.NumPad0;
            bool isPlus = e.Key is Key.OemPlus or Key.Add;
            bool isMinus = e.Key is Key.OemMinus or Key.Subtract;
            if (Vm.SelectedTabIndex == 0 && Vm.PreviewBitmap is not null)
            {
                if (isZero) { Vm.PreviewZoomResetCommand.Execute(null); e.Handled = true; return; }
                if (isPlus) { ZoomPreview(1.25); e.Handled = true; return; }
                if (isMinus) { ZoomPreview(0.8); e.Handled = true; return; }
            }
            else if (Vm.SelectedTabIndex == 1 && Vm.StudioPreviewBitmap is not null)
            {
                if (isZero) { Vm.StudioZoomResetCommand.Execute(null); e.Handled = true; return; }
                if (isPlus) { ZoomStudio(1.25); e.Handled = true; return; }
                if (isMinus) { ZoomStudio(0.8); e.Handled = true; return; }
            }
        }

        // Ctrl+Z undo and Ctrl+Y / Ctrl+Shift+Z redo in Studio (outside text inputs)
        if (ctrl && e.Key == Key.Z && Vm.SelectedTabIndex == 1 && !inText)
        {
            if (shift)
            {
                if (Vm.RedoStudioCommand.CanExecute(null))
                {
                    Vm.RedoStudioCommand.Execute(null);
                    e.Handled = true;
                }
            }
            else if (Vm.UndoStudioCommand.CanExecute(null))
            {
                Vm.UndoStudioCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }
        if (ctrl && !shift && e.Key == Key.Y && Vm.SelectedTabIndex == 1 && !inText)
        {
            if (Vm.RedoStudioCommand.CanExecute(null))
            {
                Vm.RedoStudioCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        // Delete removes selected Studio layer ONLY when focus is inside StudioLayersList
        if (e.Key == Key.Delete && Vm.SelectedTabIndex == 1 && focused is Visual fv &&
            fv.GetVisualAncestors().Append(fv).Any(v => ReferenceEquals(v, StudioLayersList)))
        {
            if (Vm.RemoveSelectedLayerCommand.CanExecute(null))
            {
                Vm.RemoveSelectedLayerCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        // Arrow-key 1px / 10px layer nudge in Studio (outside interactive inputs)
        if (Vm.SelectedTabIndex == 1 && Vm.SelectedStudioLayer is not null)
        {
            if (focused is Visual f && f.GetVisualAncestors().Append(f).Any(static v =>
                    v is TextBox or NumericUpDown or Slider or ComboBox or ListBoxItem))
            {
                return;
            }
            int step = shift ? 10 : 1;
            int dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
            int dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
            if (dx != 0 || dy != 0)
            {
                e.Handled = true;
                await RunSafeAsync(() => Vm.NudgeSelectedLayerAsync(dx, dy), "微调图层");
            }
        }
    }
}
