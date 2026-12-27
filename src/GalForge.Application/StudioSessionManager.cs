using System.Collections.Concurrent;
using GalForge.Core.Catalog;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Infrastructure.Security;
using GalForge.Studio;

namespace GalForge.Application;

/// <summary>
/// Manages Studio layer asset caching with session-unique keys (preventing cross-VFS collisions),
/// bounded file reading, and non-overwriting portable project Save / Save As persistence.
/// </summary>
public sealed record StudioSaveSnapshot(SpriteCompositionDefinition Composition, string SavedBaseDir);

public sealed class StudioSessionManager
{
    private long _revision;
    private readonly object _cacheGate = new();
    // Batch workers often request the same source simultaneously. Bound the number
    // of locks independently of project size and never decode under the LRU lock.
    private readonly object[] _decodeGates = Enumerable.Range(0, 16).Select(_ => new object()).ToArray();
    private readonly Dictionary<string, LinkedListNode<CachedLayer>> _decoded = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CachedLayer> _recent = new();
    private long _decodedBytes;
    private long _cacheGeneration;

    private sealed record CachedLayer(string Key, byte[] Encoded, DecodedImage Image, long Cost);

    public ConcurrentDictionary<string, byte[]> ImageCache { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? AuthorizedBaseDir { get; set; }
    public long Revision => Volatile.Read(ref _revision);

    public long BumpRevision() => Interlocked.Increment(ref _revision);

    public static string MakeVfsKey(string vfsSessionId, string nodeId, int? subImageIndex = null)
        => subImageIndex.HasValue
            ? $"vfs:{vfsSessionId}:{nodeId}#{subImageIndex.Value}"
            : $"vfs:{vfsSessionId}:{nodeId}";

    public static string MakeVfsCompanionKey(string vfsSessionId, string nodeId, string normalizedRef, int subImageIndex)
        => $"vfs:{vfsSessionId}:{nodeId}:comp:{normalizedRef}#{subImageIndex}";

    public static string MakeLocalKey(string fileName)
        => $"local:{Guid.NewGuid():N}:{Path.GetFileName(fileName)}";

    public void Clear()
    {
        lock (_cacheGate)
        {
            BumpRevision();
            _cacheGeneration++;
            ImageCache.Clear();
            _decoded.Clear();
            _recent.Clear();
            _decodedBytes = 0;
            AuthorizedBaseDir = null;
        }
    }

    /// <summary>Remove an asset after its last referencing layer has been removed.</summary>
    public bool RemoveAsset(string sourceRef)
    {
        lock (_cacheGate)
        {
            bool removed = ImageCache.TryRemove(sourceRef, out _);
            if (_decoded.TryGetValue(sourceRef, out var node))
            {
                Evict(node);
                removed = true;
            }
            _cacheGeneration++;
            BumpRevision();
            return removed;
        }
    }

    private void Evict(LinkedListNode<CachedLayer> node)
    {
        // The pixels are managed memory. Drop our reference without disposing an
        // image that an in-flight render may still be borrowing.
        _decoded.Remove(node.Value.Key);
        _recent.Remove(node);
        _decodedBytes -= node.Value.Cost;
    }

    private void TrimCache(long budget)
    {
        while (_decodedBytes > budget && _recent.Last is { } last)
            Evict(last);
    }

    /// <summary>
    /// Returns a borrowed, read-only image. Do not dispose it. Snapshot assets are
    /// immutable once published. Disk assets are revalidated by content on each use.
    /// </summary>
    public async ValueTask<Result<DecodedImage>> ResolveLayerCachedAsync(
        SpriteLayerDefinition layer, IReadOnlyDictionary<string, byte[]> cacheSnapshot,
        string? authorizedBaseDir, ResourceLimits limits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long generation;
        long budget = Math.Max(0, limits.MaxMemoryCacheBytes);
        lock (_cacheGate)
        {
            generation = _cacheGeneration;
            TrimCache(budget);
        }

        string key = layer.SourceRef;
        var read = await ReadLayerBytesBoundedCoreAsync(key, cacheSnapshot, authorizedBaseDir, limits, ct)
            .ConfigureAwait(false);
        if (!read.IsSuccess) return read.MapFailure<DecodedImage>();
        int bucket = (int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key) % _decodeGates.Length);
        lock (_decodeGates[bucket])
            return DecodeLayer(layer, read.Value, generation, limits, ct);
    }

    private Result<DecodedImage> DecodeLayer(SpriteLayerDefinition layer, byte[] encoded,
        long generation, ResourceLimits limits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string key = layer.SourceRef;
        long budget = Math.Max(0, limits.MaxMemoryCacheBytes);
        LinkedListNode<CachedLayer>? hit;
        lock (_cacheGate) _decoded.TryGetValue(key, out hit);
        if (hit is not null &&
            (ReferenceEquals(hit.Value.Encoded, encoded) || encoded.AsSpan().SequenceEqual(hit.Value.Encoded)))
        {
            var image = hit.Value.Image;
            if (image.Width > limits.MaxImageDimension || image.Height > limits.MaxImageDimension ||
                image.Pixels.LongLength > limits.MaxDecodedImageBytes)
                return Result<DecodedImage>.Fail(DiagnosticCode.ResourceLimitExceeded,
                    "Cached layer exceeds image limits.", layer.LayerId);
            lock (_cacheGate)
            {
                if (hit.List is not null)
                {
                    _recent.Remove(hit);
                    _recent.AddFirst(hit);
                }
            }
            return Result<DecodedImage>.Ok(image);
        }

        var result = StraightAlphaImageDecoder.DecodeBytes(encoded, limits, layer.LayerId);
        ct.ThrowIfCancellationRequested();
        if (!result.IsSuccess) return result;
        long cost = result.Value.Pixels.LongLength + encoded.LongLength;
        lock (_cacheGate)
        {
            if (generation != _cacheGeneration || cost > budget) return result;
            if (_decoded.TryGetValue(key, out var old)) Evict(old);
            TrimCache(budget - cost);
            _decoded[key] = _recent.AddFirst(new CachedLayer(key, encoded, result.Value, cost));
            _decodedBytes += cost;
        }
        return result;
    }

    public Dictionary<string, byte[]> CreateSnapshot()
        => new(ImageCache, StringComparer.OrdinalIgnoreCase);

    public async ValueTask<Result<SpriteCompositionDefinition>> SaveProjectPortableAsync(
        string projectOutputPath,
        SpriteCompositionDefinition composition,
        IExtractionService extractionService,
        OperationContext context,
        long? expectedRevision = null)
    {
        long expectedRev = expectedRevision ?? Revision;
        var cacheSnapshot = CreateSnapshot();
        string? sourceBaseDirSnapshot = AuthorizedBaseDir;

        var saved = await SaveProjectSnapshotAsync(
            projectOutputPath,
            composition,
            extractionService,
            context,
            cacheSnapshot,
            sourceBaseDirSnapshot).ConfigureAwait(false);
        if (!saved.IsSuccess)
        {
            return saved.MapFailure<SpriteCompositionDefinition>();
        }

        // Only update AuthorizedBaseDir if no concurrent edit invalidated the saved snapshot.
        if (Revision == expectedRev)
        {
            AuthorizedBaseDir = saved.Value.SavedBaseDir;
        }

        return Result<SpriteCompositionDefinition>.Ok(saved.Value.Composition);
    }

    public async ValueTask<Result<StudioSaveSnapshot>> SaveProjectSnapshotAsync(
        string projectOutputPath,
        SpriteCompositionDefinition composition,
        IExtractionService extractionService,
        OperationContext context,
        IReadOnlyDictionary<string, byte[]>? cacheSnapshot = null,
        string? sourceBaseDirOverride = null,
        bool copyRelativeAssets = false)
    {
        IReadOnlyDictionary<string, byte[]> activeCache = cacheSnapshot ?? ImageCache;
        string? activeSourceBaseDir = sourceBaseDirOverride ?? AuthorizedBaseDir;

        string fullOut = Path.GetFullPath(projectOutputPath);
        string outDir = Path.GetDirectoryName(fullOut) ?? Path.GetPathRoot(fullOut)!;
        var outRootCheck = SafePathValidator.ValidateRootPath(outDir);
        if (!outRootCheck.IsSuccess)
        {
            return outRootCheck.MapFailure<StudioSaveSnapshot>();
        }

        string safeOutDir = outRootCheck.Value;
        string assetsFolderName = Path.GetFileNameWithoutExtension(fullOut) + "_layers";
        string assetsDir = Path.Combine(safeOutDir, assetsFolderName);

        bool sameBaseDir = !copyRelativeAssets && !string.IsNullOrEmpty(activeSourceBaseDir) &&
                           string.Equals(Path.GetFullPath(activeSourceBaseDir), safeOutDir, StringComparison.OrdinalIgnoreCase);

        // Reserve ALL existing files inside <stem>_layers/ AND all kept layer references so nothing is ever overwritten!
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(assetsDir))
        {
            foreach (string existing in Directory.EnumerateFiles(assetsDir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                reserved.Add(Path.GetFullPath(existing));
            }
        }

        var updatedLayers = new List<SpriteLayerDefinition>(composition.Layers.Count);
        foreach (var layer in composition.Layers)
        {
            if (!IsVirtualKey(layer.SourceRef) && sameBaseDir)
            {
                var safeExisting = SafePathValidator.ResolveSafeFullPath(safeOutDir, layer.SourceRef);
                if (safeExisting.IsSuccess && File.Exists(safeExisting.Value))
                {
                    reserved.Add(safeExisting.Value);
                }
            }
        }

        int nextIdx = 0;
        var pendingWrites = new List<(string RelPath, byte[] Bytes)>();

        foreach (var layer in composition.Layers)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            // Keep existing relative layer file intact when saving in place.
            if (!IsVirtualKey(layer.SourceRef) && sameBaseDir)
            {
                var safeExisting = SafePathValidator.ResolveSafeFullPath(safeOutDir, layer.SourceRef);
                if (!safeExisting.IsSuccess)
                {
                    return safeExisting.MapFailure<StudioSaveSnapshot>();
                }
                if (!File.Exists(safeExisting.Value))
                {
                    return Result<StudioSaveSnapshot>.Fail(
                        DiagnosticCode.MissingCompanion,
                        $"Layer asset not found during save: {layer.SourceRef}",
                        layer.LayerId);
                }
                updatedLayers.Add(layer);
                continue;
            }

            // Otherwise materialize cached bytes or copy from activeSourceBaseDir (Save As) to a fresh non-colliding file.
            var bytesRes = await ReadLayerBytesBoundedCoreAsync(layer.SourceRef, activeCache, activeSourceBaseDir, context.Limits, context.CancellationToken).ConfigureAwait(false);
            if (!bytesRes.IsSuccess)
            {
                return bytesRes.MapFailure<StudioSaveSnapshot>();
            }

            string relAsset;
            while (true)
            {
                relAsset = $"{assetsFolderName}/layer_{nextIdx++:D3}.png";
                var destCheck = SafePathValidator.ResolveSafeFullPath(safeOutDir, relAsset);
                if (!destCheck.IsSuccess)
                {
                    return destCheck.MapFailure<StudioSaveSnapshot>();
                }

                if (reserved.Add(destCheck.Value) && !File.Exists(destCheck.Value))
                {
                    break;
                }
            }

            pendingWrites.Add((relAsset, bytesRes.Value));
            updatedLayers.Add(layer with { SourceRef = relAsset });
        }

        // Write every new layer asset atomically with overwrite: false. Abort before touching JSON if ANY write fails!
        foreach (var (relPath, bytes) in pendingWrites)
        {
            var wr = await extractionService.WriteBytesAtomicAsync(safeOutDir, relPath, bytes, context, overwrite: false)
                .ConfigureAwait(false);
            if (!wr.IsSuccess)
            {
                return wr.MapFailure<StudioSaveSnapshot>();
            }
        }

        var updatedComp = composition with { Layers = updatedLayers };
        await SpriteProjectSerializer.SaveToFileAsync(fullOut, updatedComp, context.CancellationToken).ConfigureAwait(false);
        return Result<StudioSaveSnapshot>.Ok(new StudioSaveSnapshot(updatedComp, safeOutDir));
    }

    public ValueTask<Result<byte[]>> ReadLayerBytesBoundedAsync(
        string sourceRef,
        ResourceLimits limits,
        CancellationToken cancellationToken = default)
        => ReadLayerBytesBoundedCoreAsync(sourceRef, ImageCache, AuthorizedBaseDir, limits, cancellationToken);

    private static async ValueTask<Result<byte[]>> ReadLayerBytesBoundedCoreAsync(
        string sourceRef,
        IReadOnlyDictionary<string, byte[]> cache,
        string? authorizedBaseDir,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (cache.TryGetValue(sourceRef, out var cached))
        {
            if (cached.LongLength > limits.MaxDecodedImageBytes)
            {
                return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, $"Cached layer exceeds byte limit: {sourceRef}");
            }
            return Result<byte[]>.Ok(cached);
        }

        if (string.IsNullOrEmpty(authorizedBaseDir))
        {
            return Result<byte[]>.Fail(DiagnosticCode.MissingCompanion, $"Layer asset not found in cache and no project directory is active: {sourceRef}", sourceRef);
        }

        var safe = SafePathValidator.ResolveSafeFullPath(authorizedBaseDir, sourceRef);
        if (!safe.IsSuccess)
        {
            return safe.MapFailure<byte[]>();
        }

        return await ReadFileBoundedAsync(safe.Value, limits.MaxDecodedImageBytes, cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask<Result<byte[]>> ReadFileBoundedAsync(
        string path,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            long effectiveCap = Math.Min(maxBytes, int.MaxValue);
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (fs.Length > effectiveCap)
            {
                return Result<byte[]>.Fail(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"File ({fs.Length} bytes) exceeds limit ({effectiveCap}).",
                    path);
            }

            using var ms = new MemoryStream((int)Math.Max(0, fs.Length));
            byte[] buf = new byte[81920];
            long total = 0;
            while (true)
            {
                int remaining = (int)Math.Min(buf.Length, effectiveCap - total + 1);
                int n = await fs.ReadAsync(buf.AsMemory(0, remaining), cancellationToken).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
                if (total > effectiveCap)
                {
                    return Result<byte[]>.Fail(
                        DiagnosticCode.ResourceLimitExceeded,
                        $"File grew beyond limit ({effectiveCap} bytes) while reading.",
                        path);
                }
                ms.Write(buf, 0, n);
            }

            return Result<byte[]>.Ok(ms.Length == ms.Capacity ? ms.GetBuffer() : ms.ToArray());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Result<byte[]>.Fail(DiagnosticCode.MissingCompanion, $"Layer image file not found: {path}", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<byte[]>.Fail(DiagnosticCode.IoError, ex.Message, path);
        }
    }

    public static Result<byte[]> ReadFileBounded(
        string path,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            long effectiveCap = Math.Min(maxBytes, int.MaxValue);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            if (fs.Length > effectiveCap)
            {
                return Result<byte[]>.Fail(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"File ({fs.Length} bytes) exceeds limit ({effectiveCap}).",
                    path);
            }

            using var ms = new MemoryStream((int)Math.Max(0, fs.Length));
            byte[] buf = new byte[81920];
            long total = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int remaining = (int)Math.Min(buf.Length, effectiveCap - total + 1);
                int n = fs.Read(buf, 0, remaining);
                if (n == 0) break;
                total += n;
                if (total > effectiveCap)
                {
                    return Result<byte[]>.Fail(
                        DiagnosticCode.ResourceLimitExceeded,
                        $"File grew beyond limit ({effectiveCap} bytes) while reading.",
                        path);
                }
                ms.Write(buf, 0, n);
            }

            return Result<byte[]>.Ok(ms.Length == ms.Capacity ? ms.GetBuffer() : ms.ToArray());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Result<byte[]>.Fail(DiagnosticCode.MissingCompanion, $"Layer image file not found: {path}", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<byte[]>.Fail(DiagnosticCode.IoError, ex.Message, path);
        }
    }

    public static ValueTask<Result<DecodedImage>> ResolveLayerFromSnapshotAsync(
        SpriteLayerDefinition layer,
        IReadOnlyDictionary<string, byte[]> cacheSnapshot,
        string? authorizedBaseDir,
        ResourceLimits limits,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        byte[]? bytes = null;
        if (cacheSnapshot.TryGetValue(layer.SourceRef, out var cached))
        {
            bytes = cached;
        }
        else if (!string.IsNullOrEmpty(authorizedBaseDir))
        {
            var safe = SafePathValidator.ResolveSafeFullPath(authorizedBaseDir, layer.SourceRef);
            if (!safe.IsSuccess)
            {
                return ValueTask.FromResult(safe.MapFailure<DecodedImage>());
            }

            var readRes = ReadFileBounded(safe.Value, limits.MaxDecodedImageBytes, ct);
            if (!readRes.IsSuccess)
            {
                if (readRes.Error!.Code != DiagnosticCode.MissingCompanion)
                {
                    return ValueTask.FromResult(readRes.MapFailure<DecodedImage>());
                }
            }
            else
            {
                bytes = readRes.Value;
            }
        }

        if (bytes is null)
        {
            return ValueTask.FromResult(Result<DecodedImage>.Fail(
                DiagnosticCode.MissingCompanion, $"找不到图层图像: {layer.SourceRef}", layer.LayerId));
        }

        return ValueTask.FromResult(StraightAlphaImageDecoder.DecodeBytes(bytes, limits, layer.LayerId));
    }

    public static bool IsVirtualKey(string sourceRef)
        => sourceRef.StartsWith("vfs:", StringComparison.OrdinalIgnoreCase) ||
           sourceRef.StartsWith("local:", StringComparison.OrdinalIgnoreCase);
}
