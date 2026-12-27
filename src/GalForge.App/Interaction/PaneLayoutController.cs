using Avalonia.Controls;

namespace GalForge.App.Interaction;

/// <summary>
/// Tracks user-preferred pane widths separately from narrow-window clamped widths
/// so shrinking to 960px and maximizing back to 2560px restores the user's exact split.
/// </summary>
internal sealed class PaneLayoutController
{
    public const double DefaultExplorerTreeWidth = 220;
    public const double DefaultExplorerListStar = 13;
    public const double DefaultExplorerInspectorStar = 12;

    public const double DefaultStudioLayersWidth = 240;
    public const double DefaultStudioPropertiesWidth = 276;

    public const double DefaultSchemesEditorWidth = 380;

    public const double SplitterColumnWidth = 1;

    private GridLength _preferredExplorerTree = new(DefaultExplorerTreeWidth);
    private GridLength _preferredExplorerList = new(DefaultExplorerListStar, GridUnitType.Star);
    private GridLength _preferredExplorerInspector = new(DefaultExplorerInspectorStar, GridUnitType.Star);

    private double _preferredStudioLayers = DefaultStudioLayersWidth;
    private double _preferredStudioProperties = DefaultStudioPropertiesWidth;

    private double _preferredSchemesEditor = DefaultSchemesEditorWidth;

    public void CaptureExplorerTreePreferred(Grid grid, bool showTree)
    {
        if (grid.ColumnDefinitions.Count < 5 || !showTree) return;
        if (grid.Bounds.Width <= 0 || grid.Bounds.Width < 740) return;
        var tree = grid.ColumnDefinitions[0].Width;
        if (tree.IsAbsolute && tree.Value >= 150) _preferredExplorerTree = tree;
    }

    public void CaptureExplorerInspectorPreferred(Grid grid, bool showInspector)
    {
        if (grid.ColumnDefinitions.Count < 5 || !showInspector) return;
        if (grid.Bounds.Width <= 0 || grid.Bounds.Width < 740) return;
        var list = grid.ColumnDefinitions[2].Width;
        var insp = grid.ColumnDefinitions[4].Width;
        if (insp.IsStar && insp.Value > 0 && list.IsStar && list.Value > 0)
        {
            _preferredExplorerList = list;
            _preferredExplorerInspector = insp;
        }
    }

    public void ApplyExplorerLayout(Grid grid, bool showTree, bool showInspector)
    {
        if (grid.ColumnDefinitions.Count < 5) return;
        var cols = grid.ColumnDefinitions;
        var tree = cols[0];
        var treeSplit = cols[1];
        var list = cols[2];
        var inspSplit = cols[3];
        var insp = cols[4];

        if (!showTree && tree.Width.Value > 0) _preferredExplorerTree = tree.Width;
        if (!showInspector && insp.Width.IsStar && insp.Width.Value > 0)
        {
            _preferredExplorerInspector = insp.Width;
            if (list.Width.IsStar && list.Width.Value > 0) _preferredExplorerList = list.Width;
        }

        tree.MinWidth = showTree ? 150 : 0;
        tree.Width = showTree ? _preferredExplorerTree : new GridLength(0);
        treeSplit.Width = new GridLength(showTree ? SplitterColumnWidth : 0);

        insp.MinWidth = showInspector ? 260 : 0;
        if (showInspector)
        {
            list.Width = _preferredExplorerList;
            insp.Width = _preferredExplorerInspector;
        }
        else
        {
            insp.Width = new GridLength(0);
        }
        inspSplit.Width = new GridLength(showInspector ? SplitterColumnWidth : 0);

        ClampExplorerTree(grid, showTree, showInspector);
    }

    public void ClampExplorerTree(Grid grid, bool showTree, bool showInspector)
    {
        if (grid.ColumnDefinitions.Count < 5 || grid.Bounds.Width <= 0) return;
        var cols = grid.ColumnDefinitions;
        if (!showTree)
        {
            cols[0].MaxWidth = double.PositiveInfinity;
            return;
        }
        double reserved = cols[1].Width.Value + cols[2].MinWidth + cols[3].Width.Value + (showInspector ? cols[4].MinWidth : 0);
        cols[0].MaxWidth = Math.Max(150, grid.Bounds.Width - reserved);
    }

    public void ResetExplorerSplit(Grid grid)
    {
        if (grid.ColumnDefinitions.Count < 5) return;
        _preferredExplorerList = new GridLength(DefaultExplorerListStar, GridUnitType.Star);
        _preferredExplorerInspector = new GridLength(DefaultExplorerInspectorStar, GridUnitType.Star);
        grid.ColumnDefinitions[2].Width = _preferredExplorerList;
        grid.ColumnDefinitions[4].Width = _preferredExplorerInspector;
    }

    public void ResetExplorerTree(Grid grid)
    {
        if (grid.ColumnDefinitions.Count < 5) return;
        _preferredExplorerTree = new GridLength(DefaultExplorerTreeWidth);
        grid.ColumnDefinitions[0].Width = _preferredExplorerTree;
    }

    public void CaptureStudioLayersPreferred(Grid grid, bool showLayers, bool showProperties)
    {
        if (grid.ColumnDefinitions.Count < 5 || !showLayers) return;
        if (IsStudioClamped(grid, showLayers, showProperties)) return;
        var w = grid.ColumnDefinitions[0].Width;
        if (w.IsAbsolute && w.Value >= 180) _preferredStudioLayers = w.Value;
    }

    public void CaptureStudioPropertiesPreferred(Grid grid, bool showLayers, bool showProperties)
    {
        if (grid.ColumnDefinitions.Count < 5 || !showProperties) return;
        if (IsStudioClamped(grid, showLayers, showProperties)) return;
        var w = grid.ColumnDefinitions[4].Width;
        if (w.IsAbsolute && w.Value >= 210) _preferredStudioProperties = w.Value;
    }

    private bool IsStudioClamped(Grid grid, bool showLayers, bool showProperties)
    {
        if (grid.Bounds.Width <= 0) return true;
        double minSides = (showLayers ? 180 + SplitterColumnWidth : 0) + (showProperties ? 210 + SplitterColumnWidth : 0) + 240;
        return grid.Bounds.Width <= minSides + 1;
    }

    public void ApplyStudioLayout(Grid grid, bool showLayers, bool showProperties)
    {
        if (grid.ColumnDefinitions.Count < 5) return;
        var cols = grid.ColumnDefinitions;
        double available = grid.Bounds.Width;

        double left = showLayers ? _preferredStudioLayers : 0;
        double right = showProperties ? _preferredStudioProperties : 0;
        double splitters = (showLayers ? SplitterColumnWidth : 0) + (showProperties ? SplitterColumnWidth : 0);
        double centerMin = 240;

        if (available > 0)
        {
            double maxSides = Math.Max(0, available - centerMin - splitters);
            double desiredSides = left + right;
            if (desiredSides > maxSides && desiredSides > 0)
            {
                double minLeft = showLayers ? Math.Min(180, maxSides * 0.48) : 0;
                double minRight = showProperties ? Math.Min(210, maxSides - minLeft) : 0;
                double scale = maxSides / desiredSides;
                left = showLayers ? Math.Max(minLeft, left * scale) : 0;
                right = showProperties ? Math.Max(minRight, right * scale) : 0;
                if (left + right > maxSides)
                {
                    double excess = (left + right) - maxSides;
                    if (showProperties)
                    {
                        double take = Math.Min(excess, Math.Max(0, right - minRight));
                        right -= take;
                        excess -= take;
                    }
                    if (showLayers && excess > 0)
                    {
                        left = Math.Max(0, left - excess);
                    }
                }
            }
        }

        cols[0].MinWidth = showLayers ? 180 : 0;
        cols[0].Width = new GridLength(left);
        cols[1].Width = new GridLength(showLayers ? SplitterColumnWidth : 0);

        cols[4].MinWidth = showProperties ? 210 : 0;
        cols[4].Width = new GridLength(right);
        cols[3].Width = new GridLength(showProperties ? SplitterColumnWidth : 0);
    }

    public void ResetStudioLayers(Grid grid, bool showLayers, bool showProperties)
    {
        _preferredStudioLayers = DefaultStudioLayersWidth;
        ApplyStudioLayout(grid, showLayers, showProperties);
    }

    public void ResetStudioProperties(Grid grid, bool showLayers, bool showProperties)
    {
        _preferredStudioProperties = DefaultStudioPropertiesWidth;
        ApplyStudioLayout(grid, showLayers, showProperties);
    }

    public void CaptureSchemesPreferred(Grid grid)
    {
        if (grid.ColumnDefinitions.Count < 3) return;
        if (grid.Bounds.Width <= 0 || grid.Bounds.Width <= 622) return;
        if (grid.ColumnDefinitions[2].Width.IsAbsolute && grid.ColumnDefinitions[2].Width.Value >= 300)
        {
            _preferredSchemesEditor = grid.ColumnDefinitions[2].Width.Value;
        }
    }

    public void ApplySchemesLayout(Grid grid)
    {
        if (grid.ColumnDefinitions.Count < 3) return;
        var cols = grid.ColumnDefinitions;
        double available = grid.Bounds.Width;
        double editor = _preferredSchemesEditor;
        if (available > 0)
        {
            double maxEditor = Math.Max(300, available - 320 - SplitterColumnWidth);
            editor = Math.Clamp(editor, 300, maxEditor);
        }
        cols[2].Width = new GridLength(editor);
        cols[1].Width = new GridLength(SplitterColumnWidth);
    }

    public void ResetSchemesSplit(Grid grid)
    {
        _preferredSchemesEditor = DefaultSchemesEditorWidth;
        ApplySchemesLayout(grid);
    }
}
