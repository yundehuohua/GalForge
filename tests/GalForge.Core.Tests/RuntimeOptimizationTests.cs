using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Infrastructure.Extraction;
using GalForge.Infrastructure.IO;
using GalForge.Studio;

namespace GalForge.Core.Tests;

public sealed class RuntimeOptimizationTests
{
    private static byte[] Png(byte red)
    {
        using var image = new DecodedImage(1, 1, [red, 53, 80, 255]);
        return new SkiaSpriteCompositor().EncodePng(image).Value;
    }

    [Fact]
    public async Task CacheIsByteBoundedAndDoesNotInvalidateBorrowedPixelsOrUnsavedLayers()
    {
        var studio = new StudioSessionManager();
        var bytes = Png(11);
        foreach (string key in new[] { "a", "b", "c" }) studio.ImageCache[key] = bytes;
        var snapshot = studio.CreateSnapshot();
        var limits = ResourceLimits.Default with { MaxMemoryCacheBytes = 2 * (bytes.Length + 4) };
        async Task<DecodedImage> Resolve(string key) =>
            (await studio.ResolveLayerCachedAsync(new(key, key, key), snapshot, null, limits, default)).Value;

        var a = await Resolve("a");
        var b = await Resolve("b");
        Assert.Same(a, await Resolve("a"));
        await Resolve("c");
        Assert.Same(a, await Resolve("a"));
        Assert.NotSame(b, await Resolve("b"));
        Assert.Equal(3, studio.ImageCache.Count);
        long revision = studio.Revision;
        Assert.True(studio.RemoveAsset("A"));
        Assert.False(studio.ImageCache.ContainsKey("a"));
        Assert.Equal(revision + 1, studio.Revision);
        Assert.NotSame(a, await Resolve("a"));
        studio.Clear();
        Assert.Empty(studio.ImageCache);
        Assert.Equal(11, a.Pixels[0]);
        Assert.Equal(11, b.Pixels[0]);
    }

    [Fact]
    public async Task CacheRechecksSnapshotContentAndDecodeLimits()
    {
        var studio = new StudioSessionManager();
        var layer = new SpriteLayerDefinition("x", "x", "a.png");
        studio.ImageCache[layer.SourceRef] = Png(10);
        var old = studio.CreateSnapshot();
        studio.ImageCache[layer.SourceRef] = Png(20);
        var current = studio.CreateSnapshot();
        var limits = ResourceLimits.Default;
        Assert.Equal(10, (await studio.ResolveLayerCachedAsync(layer, old, null, limits, default)).Value.Pixels[0]);
        Assert.Equal(20, (await studio.ResolveLayerCachedAsync(layer, current, null, limits, default)).Value.Pixels[0]);
        var denied = await studio.ResolveLayerCachedAsync(layer, current, null, limits with { MaxImageDimension = 0 }, default);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, denied.Error!.Code);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await studio.ResolveLayerCachedAsync(layer, current, null, limits, new CancellationToken(true)));
    }

    [Fact]
    public async Task ParallelResolvesSharePixelsAndDiskAssetsAreValidatedAgainstCurrentBase()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var studio = new StudioSessionManager();
            var layer = new SpriteLayerDefinition("id", "label", "layer.png");
            var snapshot = studio.CreateSnapshot();
            var path = Path.Combine(dir.FullName, layer.SourceRef);
            await File.WriteAllBytesAsync(path, Png(81));
            async Task<DecodedImage> Resolve() =>
                (await studio.ResolveLayerCachedAsync(layer, snapshot, dir.FullName, ResourceLimits.Default, default)).Value;
            var images = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(Resolve)));
            Assert.All(images, image => Assert.Same(images[0], image));
            await File.WriteAllBytesAsync(path, Png(82));
            Assert.Equal(82, (await Resolve()).Pixels[0]);
            Assert.Equal(81, images[0].Pixels[0]);
            var missing = await studio.ResolveLayerCachedAsync(layer, snapshot, null, ResourceLimits.Default, default);
            Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error!.Code);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task DirectWritesRespectMemorySlicesAndStreamLimitFailureIsAtomic()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var service = new AtomicFileExtractionService();
            var context = new OperationContext { Limits = ResourceLimits.Default with { MaxExtractionBytes = 65536 } };
            var saved = await service.WriteBytesAtomicAsync(dir.FullName, "out.bin", new byte[] { 1, 2, 3, 4 }.AsMemory(1, 2), context);
            using var stream = new MemoryStream(new byte[65537]);
            var failed = await service.WriteStreamAtomicAsync(dir.FullName, "out.bin", stream, context);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, failed.Error!.Code);
            Assert.Equal(new byte[] { 2, 3 }, await File.ReadAllBytesAsync(saved.Value));
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ProbePassSharesOnePrefixAndPreservesFirstMatchAndSourceOwnership()
    {
        using var source = new CountingSource();
        var registry = new FormatRegistry();
        for (int i = 0; i < 100; i++) registry.AddTextDecoder(new TestDecoder($"decoder{i}"));
        Assert.Equal("decoder0", registry.MatchText("unnamed", source, ResourceLimits.Default)!.Value.Decoder.FormatId);
        Assert.Equal(1, source.Reads);
        Assert.Equal(100, registry.ProbeAll("unnamed", source, ResourceLimits.Default).Count);
        Assert.Equal(2, source.Reads);
        Assert.Equal(1, source.ReadUInt8(0));
        Assert.Equal(3, source.Reads);
    }

    [Fact]
    public void ShortFileProbesReusePrefixWithoutCopyingBeyondEof()
    {
        using var source = new CountingSource();
        var registry = new FormatRegistry()
            .AddTextDecoder(new TestDecoder("first", oversizedRead: true))
            .AddTextDecoder(new TestDecoder("second", oversizedRead: true));
        var matches = registry.ProbeAll("short", source, ResourceLimits.Default with { MaxProbeBytes = 4 });
        Assert.Equal(2, matches.Count);
        Assert.Equal(1, source.Reads);
    }

    private sealed class CountingSource : IBinarySource
    {
        private readonly MemoryBinarySource _source = new(new byte[] { 1, 2, 3, 4 });
        public int Reads { get; private set; }
        public long Length => _source.Length;
        public int ReadAt(long offset, Span<byte> destination)
        {
            Reads++;
            return _source.ReadAt(offset, destination);
        }
        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
            => _source.ReadAtAsync(offset, destination, cancellationToken);
        public IBinarySource Slice(long offset, long length) => _source.Slice(offset, length);
        public Stream OpenRead() => _source.OpenRead();
        public void Dispose() => _source.Dispose();
        public ValueTask DisposeAsync() => _source.DisposeAsync();
    }

    private sealed class TestDecoder(string id, bool oversizedRead = false) : ITextDecoder
    {
        public string FormatId => id;
        public string DisplayName => id;
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [];
        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        {
            if (oversizedRead)
            {
                Span<byte> buffer = stackalloc byte[256];
                buffer.Fill(99);
                if (source.ReadAt(0, buffer) != 4 || buffer[4] != 99 ||
                    source.ReadAt(2, buffer) != 2 || buffer[0] != 3 || buffer[1] != 4 ||
                    source.ReadAt(4, buffer) != 0 || source.ReadAt(5, buffer) != 0)
                    return FormatProbeResult.NoMatch(id);
            }
            return source.ReadUInt8(0) == 1 && source.ReadUInt8(3) == 4 ? new(id, 0.95, []) : FormatProbeResult.NoMatch(id);
        }
        public ValueTask<Result<DecodedText>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
            => throw new NotSupportedException();
    }
}
