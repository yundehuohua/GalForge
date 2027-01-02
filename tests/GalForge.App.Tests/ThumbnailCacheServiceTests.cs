using Avalonia.Media.Imaging;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class ThumbnailCacheServiceTests(HeadlessAppFixture fixture)
{
    [Theory]
    [InlineData(2, 4096)]
    [InlineData(20, 256)]
    public async Task EvictionUsesRecencyAndBothBudgets(int entries, long bytes)
    {
        await WithPngAsync(8, 4, async (registry, vfs) =>
        {
            using var cache = new ThumbnailCacheService(registry, maxEntries: entries, maxBytes: bytes);
            await DecodeAsync(cache, "a", vfs);
            await DecodeAsync(cache, "b", vfs);
            Assert.True(cache.TryGetCached("a", out _));
            await DecodeAsync(cache, "c", vfs);
            Assert.Equal(2, cache.Count);
            Assert.Equal(256, cache.TotalBytes);
            Assert.False(cache.TryGetCached("b", out _));
            Assert.True(cache.TryGetCached("a", out _));
            Assert.True(cache.TryGetCached("c", out _));
            cache.Clear();
            Assert.Equal(0, cache.Count);
            Assert.Equal(0, cache.TotalBytes);
            Assert.False(cache.TryGetCached("a", out _));
        });
    }

    [Theory]
    [InlineData(400, 200, 80, 40)]
    [InlineData(200, 400, 40, 80)]
    [InlineData(7, 3, 7, 3)]
    public async Task StandardPngProducesTightBgraWithoutUpscaling(int width, int height, int targetWidth, int targetHeight)
    {
        await WithPngAsync(width, height, async (registry, vfs) =>
        {
            using var cache = new ThumbnailCacheService(registry, maxEdgePx: 80);
            var frame = await DecodeAsync(cache, "preview", vfs);
            Assert.Equal(targetWidth, frame.Width);
            Assert.Equal(targetHeight, frame.Height);
            Assert.Equal(targetWidth * targetHeight * 4, frame.Pixels.Length);
            Assert.Equal(new byte[] { 0x99, 0x66, 0x33, 0xFF }, frame.Pixels[..4]);
            frame.Pixels[0] = 0;
            Assert.True(cache.TryGetCached("preview", out var stored));
            Assert.Equal(0x99, stored.Pixels[0]);
            Assert.Equal(stored.Pixels.LongLength, cache.TotalBytes);

            using var tiny = new ThumbnailCacheService(registry, maxBytes: 1);
            await DecodeAsync(tiny, "preview", vfs);
            Assert.Equal(0, tiny.Count);
            Assert.Equal(0, tiny.TotalBytes);
        });
    }

    [Fact]
    public async Task CancellationBeforeAndDuringDecodeDoesNotCacheOrLoseSlots()
    {
        await WithPngAsync(8, 4, async (registry, vfs) =>
        {
            using var cancellation = new CancellationTokenSource();
            var decoder = new TestImageDecoder { OnDecode = cancellation.Cancel };
            registry.AddImageDecoder(decoder);
            using var cache = new ThumbnailCacheService(registry, maxConcurrency: 1);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                cache.GetOrDecodeAsync("active", vfs, vfs.Root, Context, cancellation.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                cache.GetOrDecodeAsync("cancelled", vfs, vfs.Root, Context, cancellation.Token));
            Assert.Equal(0, cache.Count);
            Assert.Equal(0, cache.TotalBytes);
            Assert.Equal(1, decoder.Calls);
            decoder.OnDecode = null;
            var frame = await DecodeAsync(cache, "active", vfs);
            Assert.Equal(new byte[] { 16, 32, 64, 128 }, frame.Pixels);
            Assert.Equal(2, decoder.Calls);
            Assert.Equal(1, cache.Count);
        });
    }

    [Fact]
    public async Task ClearDuringDecodeCannotRepopulateThePreviousDirectory()
    {
        await WithPngAsync(8, 4, async (registry, vfs) =>
        {
            using var cache = new ThumbnailCacheService(registry);
            registry.AddImageDecoder(new TestImageDecoder { OnDecode = cache.Clear });
            await cache.GetOrDecodeAsync("old", vfs, vfs.Root, Context, CancellationToken.None);
            Assert.False(cache.TryGetCached("old", out _));
            Assert.Equal(0, cache.TotalBytes);
        });
    }

    [Fact]
    public void RowGroupingKeepsOrderAndPartialRows()
    {
        Assert.Equal(2, GalleryRowGrouper.ComputeColumns(-50));
        Assert.Equal(2, GalleryRowGrouper.ComputeColumns(491));
        Assert.Equal(3, GalleryRowGrouper.ComputeColumns(492));
        Assert.Equal(4, GalleryRowGrouper.ComputeColumns(450, 100, 10));
        Assert.Empty(GalleryRowGrouper.BuildRows([], 0));

        var tiles = Enumerable.Range(0, 5).Select(Tile).ToArray();
        var rows = GalleryRowGrouper.BuildRows(tiles, 2);
        Assert.Equal([2, 2, 1], rows.Select(r => r.Tiles.Count));
        Assert.Equal(tiles, rows.SelectMany(r => r.Tiles));
        Assert.Single(GalleryRowGrouper.BuildRows(tiles, int.MaxValue));
        Assert.Equal(5, GalleryRowGrouper.BuildRows(tiles, 0).Count);
    }

    [Fact]
    public Task ReleaseThumbnailDisposesOnlyOwnedBitmapsAndPreservesSelection() => fixture.DispatchAsync(() =>
    {
        using var input = new MemoryStream(StandardImagePreviewTests.CreatePngBytes(2, 1));
        var first = new TrackingBitmap(input);
        using var replacement = new MemoryStream(StandardImagePreviewTests.CreatePngBytes(1, 2));
        var second = new TrackingBitmap(replacement);
        var tile = Tile(1);
        tile.IsThumbnailLoading = true;
        tile.IsSelected = true;
        tile.SetThumbnail(first);
        tile.SetThumbnail(first);
        Assert.True(tile.IsImageCandidate);
        Assert.True(tile.HasThumbnail);
        Assert.Equal(0, first.Disposals);
        tile.SetThumbnail(second);
        Assert.Equal(1, first.Disposals);
        Assert.Equal(0, second.Disposals);
        tile.ReleaseThumbnail();
        tile.ReleaseThumbnail();
        Assert.Equal(1, second.Disposals);
        Assert.False(tile.IsThumbnailLoading);
        Assert.False(tile.HasThumbnail);
        Assert.Null(tile.Thumbnail);
        Assert.True(tile.IsSelected);
        return Task.CompletedTask;
    });

    private static GalleryTileViewModel Tile(int index)
    {
        string name = $"tile-{index}.png";
        var node = new VfsNode(new(name), null, name, name, VfsNodeKind.File, 128, ArchiveEntryCapabilities.PreviewImage);
        return new GalleryTileViewModel(node, name);
    }

    private static OperationContext Context(CancellationToken token) => new() { CancellationToken = token };

    private static async Task<GalForge.App.Presentation.BitmapInterop.PremulBgraFrame> DecodeAsync(
        ThumbnailCacheService cache, string key, IVirtualFileSystem vfs)
    {
        var result = await cache.GetOrDecodeAsync(key, vfs, vfs.Root, Context, CancellationToken.None);
        Assert.NotNull(result);
        return result.Value;
    }

    private static async Task WithPngAsync(int width, int height, Func<FormatRegistry, IVirtualFileSystem, Task> run)
    {
        var folder = Directory.CreateTempSubdirectory("galforge-thumbnail-");
        try
        {
            string path = Path.Combine(folder.FullName, "sample.png");
            File.WriteAllBytes(path, StandardImagePreviewTests.CreatePngBytes(width, height));
            var registry = new FormatRegistry();
            var opened = await VirtualFileSystem.OpenPathAsync(path, registry, OperationContext.Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var vfs = opened.Value;
            await run(registry, vfs);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private sealed class TrackingBitmap(Stream source) : Bitmap(source)
    {
        public int Disposals { get; private set; }

        public override void Dispose()
        {
            Disposals++;
            base.Dispose();
        }
    }

    private sealed class TestImageDecoder : IImageDecoder
    {
        public string FormatId => "image.test";
        public string DisplayName => "Test";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".png"];
        public Action? OnDecode { get; set; }
        public int Calls { get; private set; }

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            new(FormatId, 1, []);

        public ValueTask<Result<DecodedImageSet>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
        {
            Calls++;
            OnDecode?.Invoke();
            return ValueTask.FromResult(Result<DecodedImageSet>.Ok(new DecodedImageSet(
                [new DecodedImage(1, 1, [128, 64, 32, 128]), new DecodedImage(1, 1, [0, 0, 0, 0])])));
        }
    }
}
