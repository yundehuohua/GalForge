using System.Runtime.InteropServices;
using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using SkiaSharp;
using Frame = GalForge.App.Presentation.BitmapInterop.PremulBgraFrame;

namespace GalForge.App.Services;

public sealed class ThumbnailCacheService : IDisposable
{
    private const long MaxSourceBytes = 24L * 1024 * 1024;
    private readonly FormatRegistry _registry;
    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private readonly int _maxEdgePx;
    private readonly SemaphoreSlim _slots;
    private readonly Lock _gate = new();
    private readonly LinkedList<(string Key, Frame Frame)> _lru = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, Frame Frame)>> _index = new(StringComparer.Ordinal);
    private long _bytes;
    private long _generation;
    private int _pending;
    private bool _disposed;

    public ThumbnailCacheService(FormatRegistry registry, int maxEntries = 240, long maxBytes = 32L * 1024 * 1024,
        int maxEdgePx = 160, int maxConcurrency = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEdgePx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrency);
        _registry = registry;
        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
        _maxEdgePx = maxEdgePx;
        _slots = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    public int Count { get { lock (_gate) return _index.Count; } }
    public long TotalBytes { get { lock (_gate) return _bytes; } }

    // PremulBgraFrame wraps a mutable array. Only hand out caller-owned copies of cached pixels.
    private static Frame Copy(Frame frame) => frame with { Pixels = (byte[])frame.Pixels.Clone() };

    public bool TryGetCached(string cacheKey, out Frame frame)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(cacheKey, out var node))
            {
                frame = default;
                return false;
            }
            _lru.Remove(node);
            _lru.AddFirst(node);
            frame = node.Value.Frame;
        }
        frame = Copy(frame);
        return true;
    }

    public async Task<Frame?> GetOrDecodeAsync(string cacheKey, IVirtualFileSystem vfs, VfsNode node,
        Func<CancellationToken, OperationContext> buildContext, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetCached(cacheKey, out var cached)) return cached;
        if (node.Size is > MaxSourceBytes or <= 0 || node.Kind == VfsNodeKind.Directory) return null;
        long generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = _generation;
            _pending++;
        }

        bool acquired = false;
        try
        {
            var context = buildContext(cancellationToken);
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed || _generation != generation) return null;
            }
            if (TryGetCached(cacheKey, out cached)) return cached;

            var frame = await Task.Run(() => DecodeAsync(vfs, node, context, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (frame is not { } decoded || _maxEntries == 0 || decoded.Pixels.LongLength > _maxBytes) return frame;
            var owned = Copy(decoded);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed || _generation != generation) return null;
                if (_index.ContainsKey(cacheKey)) return decoded;
                _index.Add(cacheKey, _lru.AddFirst((cacheKey, owned)));
                _bytes += owned.Pixels.LongLength;
                while (_index.Count > _maxEntries || _bytes > _maxBytes)
                {
                    var oldest = _lru.Last!.Value;
                    _bytes -= oldest.Frame.Pixels.LongLength;
                    _index.Remove(oldest.Key);
                    _lru.RemoveLast();
                }
            }
            return decoded;
        }
        finally
        {
            if (acquired) _slots.Release();
            lock (_gate)
            {
                // Dispose may race with a directory change while requests are waiting for a slot.
                if (--_pending == 0 && _disposed) _slots.Dispose();
            }
        }
    }

    private async Task<Frame?> DecodeAsync(IVirtualFileSystem vfs, VfsNode node, OperationContext context,
        CancellationToken token)
    {
        try
        {
            var opened = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
            if (!opened.IsSuccess) return null;
            await using var source = opened.Value;
            token.ThrowIfCancellationRequested();
            if (source.Length is <= 0 or > MaxSourceBytes) return null;
            if (_registry.MatchImage(node.Name, source, context.Limits) is { } match)
            {
                var ctx = context.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));
                var decoded = await match.Decoder.DecodeAsync(node.Name, source, ctx).ConfigureAwait(false);
                if (!decoded.IsSuccess) return null;
                using var set = decoded.Value;
                token.ThrowIfCancellationRequested();
                if (set.Images.Count == 0) return null;
                var image = set.Images[0];
                if (!Fits(image.Width, image.Height, context.Limits)) return null;
                var frame = BitmapInterop.PreparePremulBgra(image, token);
                if (Math.Max(frame.Width, frame.Height) <= _maxEdgePx) return frame;
                using var bitmap = new SKBitmap(Info(frame.Width, frame.Height));
                Marshal.Copy(frame.Pixels, 0, bitmap.GetPixels(), frame.Pixels.Length);
                return Resize(bitmap, token);
            }

            if (Path.GetExtension(node.Name).ToLowerInvariant() is not
                (".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif")) return null;
            using var stream = source.OpenRead();
            using var codec = SKCodec.Create(stream);
            if (codec is null || !Fits(codec.Info.Width, codec.Info.Height, context.Limits)) return null;
            token.ThrowIfCancellationRequested();
            using var standard = SKBitmap.Decode(codec, Info(codec.Info.Width, codec.Info.Height));
            return standard is null ? null : Resize(standard, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool Fits(int width, int height, ResourceLimits limits) =>
        width > 0 && height > 0 && width <= limits.MaxImageDimension && height <= limits.MaxImageDimension &&
        (long)width * height <= Math.Min(limits.MaxDecodedImageBytes, Array.MaxLength) / 4;

    private static SKImageInfo Info(int width, int height) =>
        new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);

    private Frame? Resize(SKBitmap bitmap, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        double ratio = Math.Min(1, (double)_maxEdgePx / Math.Max(bitmap.Width, bitmap.Height));
        int width = Math.Max(1, (int)Math.Round(bitmap.Width * ratio));
        int height = Math.Max(1, (int)Math.Round(bitmap.Height * ratio));
        using var dst = new SKBitmap(Info(width, height));
        if (!bitmap.ScalePixels(dst, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))) return null;
        token.ThrowIfCancellationRequested();
        byte[] pixels = new byte[checked(width * height * 4)];
        Marshal.Copy(dst.GetPixels(), pixels, 0, pixels.Length);
        return new Frame(width, height, pixels);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _generation++;
            _index.Clear();
            _lru.Clear();
            _bytes = 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Clear();
            if (_pending == 0) _slots.Dispose();
        }
    }
}
