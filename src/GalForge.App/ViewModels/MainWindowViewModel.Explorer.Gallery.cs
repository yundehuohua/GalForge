using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Collections;
using GalForge.App.Presentation;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly List<GalleryTileViewModel> _galleryTiles = [];
    private readonly Dictionary<string, CancellationTokenSource> _galleryTileCts = new(StringComparer.Ordinal);
    private CancellationTokenSource? _galleryThumbCts;
    private int _galleryColumns = 4;
    private int _galleryAnchorIndex = -1;
    private long _galleryGeneration;

    public BulkObservableCollection<GalleryRowViewModel> GalleryRows { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsExplorerListView))]
    private bool _isExplorerGalleryView;

    public bool IsExplorerListView => !IsExplorerGalleryView;

    partial void OnIsExplorerGalleryViewChanged(bool value)
    {
        SaveSettings();
        if (value)
        {
            RebuildGalleryRows();
        }
        else
        {
            CancelGalleryThumbnails(clearCache: false, clearRows: true);
        }
    }

    [RelayCommand]
    private void SetExplorerListView() => IsExplorerGalleryView = false;

    [RelayCommand]
    private void SetExplorerGalleryView() => IsExplorerGalleryView = true;

    public void UpdateGalleryViewportWidth(double width)
    {
        if (!double.IsFinite(width) || width <= 0) return;
        int cols = GalleryRowGrouper.ComputeColumns(width);
        if (cols == _galleryColumns) return;
        _galleryColumns = cols;
        if (!IsExplorerGalleryView) return;
        if (_galleryTiles.Count == 0)
        {
            RebuildGalleryRows();
            return;
        }
        // Re-grouping recycles row containers, so release live bitmaps cleanly while keeping managed LRU cache intact.
        CancelGalleryThumbnails(clearCache: false, clearRows: false);
        GalleryRows.ReplaceAll(GalleryRowGrouper.BuildRows(_galleryTiles, _galleryColumns));
    }

    internal void RebuildGalleryRows()
    {
        CancelGalleryThumbnails(clearCache: false, clearRows: false);
        _galleryTiles.Clear();

        string sessionKey = _vfs?.SessionId ?? string.Empty;
        var selectedIds = GetEffectiveSelectedNodes().Select(static n => n.Id).ToHashSet();
        for (int i = 0; i < VisibleEntries.Count; i++)
        {
            var node = VisibleEntries[i];
            string cacheKey = $"{sessionKey}:{node.Id.Value}:{node.Size ?? -1}";
            var tile = new GalleryTileViewModel(node, cacheKey)
            {
                IsSelected = selectedIds.Contains(node.Id)
            };
            _galleryTiles.Add(tile);
        }

        _galleryAnchorIndex = SelectedFileNode is { } sel ? VisibleEntries.IndexOf(sel) : -1;
        GalleryRows.ReplaceAll(GalleryRowGrouper.BuildRows(_galleryTiles, _galleryColumns));
    }

    internal void SyncGalleryTileSelection()
    {
        if (_galleryTiles.Count == 0) return;
        var selectedIds = GetEffectiveSelectedNodes().Select(static n => n.Id).ToHashSet();
        for (int i = 0; i < _galleryTiles.Count; i++)
        {
            var tile = _galleryTiles[i];
            tile.IsSelected = selectedIds.Contains(tile.Node.Id);
        }
    }

    internal void RequestGalleryRowThumbnails(GalleryRowViewModel row)
    {
        if (!IsExplorerGalleryView || IsClosing || _vfs is not { } vfs) return;
        var dirCts = _galleryThumbCts ??= new CancellationTokenSource();
        long gen = Volatile.Read(ref _galleryGeneration);
        string? root = _lastOpenedRoot;

        foreach (var tile in row.Tiles)
        {
            if (!tile.IsImageCandidate || tile.HasThumbnail || tile.ThumbnailFailed) continue;

            if (_thumbnailCache.TryGetCached(tile.CacheKey, out var cached))
            {
                tile.SetThumbnail(BitmapInterop.CreateBitmap(cached));
                tile.IsThumbnailLoading = false;
                continue;
            }

            if (_galleryTileCts.ContainsKey(tile.CacheKey)) continue;
            var linked = CancellationTokenSource.CreateLinkedTokenSource(dirCts.Token, _lifetime.Token);
            _galleryTileCts[tile.CacheKey] = linked;
            tile.IsThumbnailLoading = true;
            _ = Track(LoadGalleryTileThumbnailAsync(tile, vfs, root, gen, linked));
        }
    }

    private async Task LoadGalleryTileThumbnailAsync(
        GalleryTileViewModel tile,
        GalForge.Core.Vfs.IVirtualFileSystem vfs,
        string? root,
        long gen,
        CancellationTokenSource linked)
    {
        try
        {
            var frame = await _thumbnailCache.GetOrDecodeAsync(
                tile.CacheKey, vfs, tile.Node, ct => BuildContext(root, ct), linked.Token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                bool current = IsCurrentGalleryThumbnailRequest(tile, gen, linked);
                try
                {
                    if (!current) return;
                    if (frame is { } f)
                        tile.SetThumbnail(BitmapInterop.CreateBitmap(f));
                    else
                        tile.ThumbnailFailed = true;
                }
                finally
                {
                    if (current)
                        tile.IsThumbnailLoading = false;
                }
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
            // Cancelled due to scroll/navigation/shutdown.
        }
        catch (Exception)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsCurrentGalleryThumbnailRequest(tile, gen, linked)) return;
                tile.ThumbnailFailed = true;
                tile.IsThumbnailLoading = false;
            }, DispatcherPriority.Background);
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_galleryTileCts.TryGetValue(tile.CacheKey, out var current) && ReferenceEquals(current, linked))
                {
                    _galleryTileCts.Remove(tile.CacheKey);
                }
                linked.Dispose();
            }, DispatcherPriority.Background);
        }
    }

    private bool IsCurrentGalleryThumbnailRequest(GalleryTileViewModel tile, long gen, CancellationTokenSource linked) =>
        !IsClosing && gen == Volatile.Read(ref _galleryGeneration) && !linked.IsCancellationRequested &&
        _galleryTileCts.TryGetValue(tile.CacheKey, out var current) && ReferenceEquals(current, linked);

    internal void ReleaseGalleryRowThumbnails(GalleryRowViewModel row)
    {
        foreach (var tile in row.Tiles)
        {
            if (_galleryTileCts.Remove(tile.CacheKey, out var cts))
            {
                cts.Cancel();
            }
            tile.ReleaseThumbnail();
        }
    }

    internal void SelectGalleryTile(GalleryTileViewModel tile, bool ctrl, bool shift, bool rightClick)
    {
        int idx = VisibleEntries.IndexOf(tile.Node);
        if (idx < 0) return;

        if (rightClick)
        {
            if (GetEffectiveSelectedNodes().Any(n => n.Id == tile.Node.Id))
            {
                SyncGalleryTileSelection();
                return;
            }
            ctrl = false;
            shift = false;
        }

        if (shift && _galleryAnchorIndex >= 0 && _galleryAnchorIndex < VisibleEntries.Count)
        {
            int start = Math.Min(_galleryAnchorIndex, idx);
            int end = Math.Max(_galleryAnchorIndex, idx);
            var previous = SelectedFileNode;
            _suppressFileSelectionPreview = true;
            try
            {
                _selectedFileNodes.Clear();
                for (int i = start; i <= end; i++)
                    _selectedFileNodes.Add(VisibleEntries[i]);
                SelectedFileNode = tile.Node;
            }
            finally { _suppressFileSelectionPreview = false; }
            if (previous?.Id != tile.Node.Id) TriggerPreviewForSelection(tile.Node);
            SyncGalleryTileSelection();
            NotifySelectionChanged();
            return;
        }

        if (ctrl)
        {
            var previous = SelectedFileNode;
            int existing = _selectedFileNodes.FindIndex(n => n.Id == tile.Node.Id);
            _suppressFileSelectionPreview = true;
            try
            {
                if (_selectedFileNodes.Count == 0 && previous is not null)
                    _selectedFileNodes.Add(previous);
                existing = _selectedFileNodes.FindIndex(n => n.Id == tile.Node.Id);
                if (existing >= 0) _selectedFileNodes.RemoveAt(existing);
                else _selectedFileNodes.Add(tile.Node);
                _galleryAnchorIndex = idx;
                SelectedFileNode = existing >= 0
                    ? _selectedFileNodes.LastOrDefault()
                    : tile.Node;
            }
            finally { _suppressFileSelectionPreview = false; }
            if (previous?.Id != SelectedFileNode?.Id)
            {
                if (SelectedFileNode is { } next) TriggerPreviewForSelection(next);
                else OnSelectedFileNodeChanged(null);
            }
            SyncGalleryTileSelection();
            NotifySelectionChanged();
            return;
        }

        _galleryAnchorIndex = idx;
        _selectedFileNodes.Clear();
        _selectedFileNodes.Add(tile.Node);
        if (SelectedFileNode?.Id == tile.Node.Id)
        {
            SyncGalleryTileSelection();
            NotifySelectionChanged();
        }
        else
        {
            SelectedFileNode = tile.Node;
        }
    }

    private void TriggerPreviewForSelection(VfsNode node)
    {
        InvalidateActivePreview();
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        long seq = Volatile.Read(ref _previewSeq);
        _ = Track(PreviewNodeGuardedAsync(node, seq, cts.Token));
    }

    internal void CancelGalleryThumbnails(bool clearCache, bool clearRows = false)
    {
        Interlocked.Increment(ref _galleryGeneration);
        if (_galleryThumbCts is { } dirCts)
        {
            _galleryThumbCts = null;
            dirCts.Cancel();
            dirCts.Dispose();
        }
        foreach (var (_, cts) in _galleryTileCts)
            cts.Cancel();
        _galleryTileCts.Clear();

        for (int i = 0; i < _galleryTiles.Count; i++)
            _galleryTiles[i].ReleaseThumbnail();

        if (clearRows)
        {
            _galleryTiles.Clear();
            GalleryRows.Clear();
        }
        if (clearCache)
            _thumbnailCache.Clear();
    }

    internal GalleryRowViewModel? FindGalleryRowForNode(VfsNode node)
    {
        for (int i = 0; i < GalleryRows.Count; i++)
        {
            var row = GalleryRows[i];
            for (int j = 0; j < row.Tiles.Count; j++)
            {
                if (row.Tiles[j].Node.Id == node.Id) return row;
            }
        }
        return null;
    }
}
