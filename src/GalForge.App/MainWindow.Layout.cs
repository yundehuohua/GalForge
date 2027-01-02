using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace GalForge.App;

public sealed partial class MainWindow
{
    private void ApplyRailWidth()
    {
        if (_boundVm is null) return;
        ShellGrid.ColumnDefinitions[0].Width = new GridLength(_boundVm.IsRailExpanded ? 168 : 48);
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateExplorerPanes();
        UpdateStudioPanes();
        UpdateSchemesPanes();
        UpdatePreviewFitScale();
        UpdateStudioFitScale();
    }

    private void OnExplorerGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_boundVm is { } vm)
        {
            _layout.ClampExplorerTree(ExplorerGrid, vm.ShowTreePane, vm.ShowInspectorPane);
        }
    }

    private void OnStudioGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_boundVm is { } vm)
        {
            _layout.ApplyStudioLayout(StudioGrid, vm.ShowStudioLayersPane, vm.ShowStudioPropertiesPane);
        }
    }

    private void OnSchemesGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _layout.ApplySchemesLayout(SchemesGrid);
    }

    private void UpdateExplorerPanes()
    {
        if (_boundVm is not { } vm) return;
        _layout.ApplyExplorerLayout(ExplorerGrid, vm.ShowTreePane, vm.ShowInspectorPane);
        SetPreviewExpanded(_previewExpanded && vm.ShowInspectorPane);
    }

    private void UpdateStudioPanes()
    {
        if (_boundVm is not { } vm) return;
        StudioLayersPane.IsVisible = vm.ShowStudioLayersPane;
        StudioLayersSplitter.IsVisible = vm.ShowStudioLayersPane;
        StudioPropertiesPane.IsVisible = vm.ShowStudioPropertiesPane;
        StudioPropertiesSplitter.IsVisible = vm.ShowStudioPropertiesPane;
        _layout.ApplyStudioLayout(StudioGrid, vm.ShowStudioLayersPane, vm.ShowStudioPropertiesPane);
    }

    private void UpdateSchemesPanes()
    {
        _layout.ApplySchemesLayout(SchemesGrid);
    }

    private void OnResetTreeSplit(object? sender, TappedEventArgs e)
    {
        _layout.ResetExplorerTree(ExplorerGrid);
        e.Handled = true;
    }

    private void OnResetPreviewSplit(object? sender, TappedEventArgs e)
    {
        _layout.ResetExplorerSplit(ExplorerGrid);
        e.Handled = true;
    }

    private void OnResetStudioLayersSplit(object? sender, TappedEventArgs e)
    {
        if (_boundVm is { } vm)
        {
            _layout.ResetStudioLayers(StudioGrid, vm.ShowStudioLayersPane, vm.ShowStudioPropertiesPane);
        }
        e.Handled = true;
    }

    private void OnResetStudioPropertiesSplit(object? sender, TappedEventArgs e)
    {
        if (_boundVm is { } vm)
        {
            _layout.ResetStudioProperties(StudioGrid, vm.ShowStudioLayersPane, vm.ShowStudioPropertiesPane);
        }
        e.Handled = true;
    }

    private void OnResetSchemesSplit(object? sender, TappedEventArgs e)
    {
        _layout.ResetSchemesSplit(SchemesGrid);
        e.Handled = true;
    }

    private void SetPreviewExpanded(bool expanded)
    {
        _previewExpanded = expanded;
        Grid.SetColumn(InspectorPane, expanded ? 0 : 4);
        Grid.SetColumnSpan(InspectorPane, expanded ? 5 : 1);
        EngineStripBar.IsVisible = !expanded;
        ExplorerTreePane.IsVisible = TreeSplitter.IsVisible = !expanded && _boundVm?.ShowTreePane == true;
        FileBrowserPane.IsVisible = !expanded;
        InspectorSplitter.IsVisible = !expanded && _boundVm?.ShowInspectorPane == true;
        ExpandPreviewLabel.Text = expanded ? "还原" : "展开";
    }

    private void TogglePreviewExpanded()
    {
        if (_boundVm is not { HasOpenedRoot: true, SelectedTabIndex: 0, ShowInspectorPane: true } vm) return;
        SetPreviewExpanded(!_previewExpanded);
        if (vm.PreviewBitmap != null) vm.PreviewFitToPane = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (_previewExpanded)
            {
                if (PreviewFocusHost.IsVisible) PreviewFocusHost.Focus();
                else ExpandPreviewButton.Focus();
            }
            else
            {
                if (vm.IsExplorerGalleryView)
                {
                    GalleryRowList.Focus();
                    if (vm.SelectedFileNode is { } selected && vm.FindGalleryRowForNode(selected) is { } row)
                        GalleryRowList.ScrollIntoView(row);
                }
                else
                {
                    EntryList.Focus();
                    if (vm.SelectedFileNode is { } selected)
                    {
                        EntryList.ScrollIntoView(selected);
                    }
                }
            }
            UpdatePreviewFitScale();
        }, DispatcherPriority.Input);
    }

    private void OnExpandPreviewClick(object? sender, RoutedEventArgs e) => TogglePreviewExpanded();

    internal static double FitScale(Size viewport, Size image)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0 || image.Width <= 0 || image.Height <= 0) return 1;
        return Math.Min(1, Math.Min(viewport.Width / image.Width, viewport.Height / image.Height));
    }

    private void OnPreviewFitSizeChanged(object? sender, SizeChangedEventArgs e) => UpdatePreviewFitScale();
    private void OnStudioFitSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateStudioFitScale();

    private void UpdatePreviewFitScale()
    {
        if (_boundVm is not { PreviewBitmap: { } bmp } vm || PreviewFitBox.Bounds.Size is not { Width: > 0, Height: > 0 } box) return;
        vm.PreviewFitScale = FitScale(box, bmp.Size);
    }

    private void UpdateStudioFitScale()
    {
        if (_boundVm is not { StudioPreviewBitmap: { } bmp } vm || StudioFitBox.Bounds.Size is not { Width: > 0, Height: > 0 } box) return;
        vm.StudioFitScale = FitScale(box, bmp.Size);
    }
}
