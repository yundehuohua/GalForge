using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using GalForge.App.Presentation;
using GalForge.Core.Archives;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class GalleryTileViewModel : ObservableObject
{
    public GalleryTileViewModel(VfsNode node, string cacheKey)
    {
        Node = node;
        CacheKey = cacheKey;
        SizeText = UiFormat.Size(node.Size);
        KindText = UiFormat.KindLabel(node);
        IsImageCandidate = !UiFormat.IsContainer(node) && !UiFormat.IsUnavailable(node) &&
            !UiFormat.IsProtected(node) && (node.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage) ||
                Path.GetExtension(node.Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif");
    }

    public VfsNode Node { get; }
    public string CacheKey { get; }
    public bool IsImageCandidate { get; }
    public string SizeText { get; }
    public string KindText { get; }
    public bool HasThumbnail => Thumbnail is not null;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasThumbnail))] private Bitmap? _thumbnail;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isThumbnailLoading;
    [ObservableProperty] private bool _thumbnailFailed;

    partial void OnThumbnailChanged(Bitmap? oldValue, Bitmap? newValue)
    {
        oldValue?.Dispose();
        if (newValue is not null) ThumbnailFailed = false;
    }

    public void SetThumbnail(Bitmap? bitmap) => Thumbnail = bitmap;

    public void ReleaseThumbnail()
    {
        SetThumbnail(null);
        IsThumbnailLoading = false;
    }
}

public sealed class GalleryRowViewModel(IReadOnlyList<GalleryTileViewModel> tiles)
{
    public IReadOnlyList<GalleryTileViewModel> Tiles { get; } = tiles;
}

public static class GalleryRowGrouper
{
    public static int ComputeColumns(double viewportWidth, double tileWidth = 152, double gap = 8) =>
        Math.Max(2, (int)Math.Floor((Math.Max(tileWidth, viewportWidth - 20) + gap) / (tileWidth + gap)));

    public static List<GalleryRowViewModel> BuildRows(IReadOnlyList<GalleryTileViewModel> tiles, int columns)
    {
        columns = Math.Max(1, columns);
        var rows = new List<GalleryRowViewModel>();
        for (int start = 0; start < tiles.Count;)
        {
            var row = new GalleryTileViewModel[Math.Min(columns, tiles.Count - start)];
            for (int i = 0; i < row.Length; i++) row[i] = tiles[start++];
            rows.Add(new GalleryRowViewModel(row));
        }
        return rows;
    }
}
