using System.Collections.Concurrent;
using System.Globalization;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room reader for Retouch / ExHIBIT <c>AiFS</c> multi-volume resource indexes (<c>res2000.grp</c>).
/// Opens referenced sibling volumes (<c>res2001.grp</c>, <c>res2002.grp</c>, ...) via
/// <see cref="OperationContext.CompanionResolver"/> and disposes all opened handles deterministically.
/// </summary>
public sealed class RetouchGrpArchiveFormat()
    : ClassicFormat("archive.retouch.aifs", "Retouch / ExHIBIT AiFS GRP", "Retouch / ExHIBIT", ".grp"), IArchiveFormat
{
    private const uint MultiVolumeSeparator = 0x01000000u;
    private const int HeaderMinSize = 0x20;
    private const int MaxHeaderSize = 0x1000;
    private const int MaxVolumes = 256;

    private readonly record struct GrpEntry(string Path, int VolumeId, long Offset, long Size);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        long probeRemaining = limits.MaxProbeBytes;
        if (!Extension(name) || s.Length < HeaderMinSize || !TryConsumeProbe(ref probeRemaining, 4) || !Magic(s, "AiFS"u8))
        {
            return false;
        }

        if (!TryConsumeProbe(ref probeRemaining, 8))
        {
            return false;
        }

        uint headerSize = s.ReadUInt32LE(8);
        uint volumeCount = s.ReadUInt32LE(12);
        if (headerSize < HeaderMinSize || headerSize > MaxHeaderSize || volumeCount == 0 || volumeCount > MaxVolumes)
        {
            return false;
        }

        long pos = 0x10;
        if (volumeCount > 1)
        {
            if (pos + 4 > s.Length || !TryConsumeProbe(ref probeRemaining, 4) || s.ReadUInt32LE(pos) != MultiVolumeSeparator)
            {
                return false;
            }

            pos += 4;
        }

        if (pos + 16 > s.Length || !TryConsumeProbe(ref probeRemaining, 16))
        {
            return false;
        }

        uint volId = s.ReadUInt32LE(pos);
        uint firstId = s.ReadUInt32LE(pos + 4);
        uint lastId = s.ReadUInt32LE(pos + 8);
        uint count = s.ReadUInt32LE(pos + 12);
        if (volId is 0 or > 999 || lastId < firstId || count == 0)
        {
            return false;
        }

        long span = (long)lastId - firstId + 1;
        return span == count && count <= limits.MaxEntryCount && pos + 16 + count * 8L <= s.Length;
    }

    private static bool TryConsumeProbe(ref long remaining, long count)
    {
        if (count > remaining)
        {
            return false;
        }

        remaining -= count;
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        var openedVolumes = new Dictionary<int, IBinarySource>();
        bool ownershipTransferred = false;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid AiFS GRP header.");

            if (context.CompanionResolver is null)
            {
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.IoError,
                    "AiFS GRP index requires CompanionResolver to open sibling res200x.grp volumes.",
                    virtualName);
            }

            uint volumeCount = source.ReadUInt32LE(12);
            Require(volumeCount is >= 1 and <= MaxVolumes, "Invalid AiFS volume count.");

            byte[] indexBytes = Bytes(source, 0, source.Length, context.Limits.MaxIndexBytes);
            int pos = 0x10;
            var entries = new List<GrpEntry>();
            var volumeExtCache = new Dictionary<int, string>();
            long totalSlotsChecked = 0;

            for (uint v = 0; v < volumeCount; v++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (volumeCount > 1)
                {
                    Require(pos + 4 <= indexBytes.Length, "Truncated AiFS volume separator.");
                    uint sep = U32(indexBytes, pos);
                    Require(sep == MultiVolumeSeparator, "Invalid AiFS multi-volume separator.");
                    pos += 4;
                }

                Require(pos + 16 <= indexBytes.Length, "Truncated AiFS volume descriptor.");
                int volId = checked((int)U32(indexBytes, pos));
                uint firstId = U32(indexBytes, pos + 4);
                uint lastId = U32(indexBytes, pos + 8);
                uint count = U32(indexBytes, pos + 12);
                pos += 16;

                Require(volId is >= 1 and <= 999, "AiFS volume ID out of range.");
                Require(lastId >= firstId && (long)lastId - firstId + 1 == count, "Invalid AiFS entry ID range.");
                long tableBytes = checked((long)count * 8);
                Bounds(pos, tableBytes, indexBytes.Length);
                totalSlotsChecked = checked(totalSlotsChecked + count);
                Size(totalSlotsChecked, Math.Max((long)context.Limits.MaxEntryCount * 16L, 2_000_000L));

                if (!openedVolumes.TryGetValue(volId, out var volumeSource))
                {
                    string siblingName = $"res{2000 + volId}.grp";
                    var openResult = await context.CompanionResolver
                        .TryOpenCompanionAsync(siblingName, context)
                        .ConfigureAwait(false);
                    if (!openResult.IsSuccess)
                    {
                        return openResult.MapFailure<IArchiveSession>();
                    }

                    volumeSource = openResult.Value;
                    openedVolumes[volId] = volumeSource;
                }

                string ext = volumeExtCache.GetValueOrDefault(volId, string.Empty);
                var pending = new List<(uint Id, uint Offset, uint Size)>();

                for (uint i = 0; i < count; i++)
                {
                    if ((i & 0x3FFF) == 0)
                    {
                        context.CancellationToken.ThrowIfCancellationRequested();
                    }

                    int recPos = pos + (int)(i * 8);
                    uint offset = U32(indexBytes, recPos);
                    uint size = U32(indexBytes, recPos + 4);
                    if (size == 0)
                    {
                        continue;
                    }

                    Bounds(offset, size, volumeSource.Length);
                    if (ext.Length == 0)
                    {
                        ext = SniffExtension(volumeSource, offset, size);
                        volumeExtCache[volId] = ext;
                    }

                    pending.Add((firstId + i, offset, size));
                    Size(entries.Count + pending.Count, context.Limits.MaxEntryCount);
                }

                if (ext.Length == 0)
                {
                    ext = ".bin";
                }

                string volFolder = $"res{2000 + volId}";
                foreach (var (id, offset, size) in pending)
                {
                    entries.Add(new GrpEntry($"{volFolder}/{id:D5}{ext}", volId, offset, size));
                }

                pos += (int)tableBytes;
            }

            Require(pos == indexBytes.Length, "Trailing unparsed bytes in AiFS index.");
            Require(entries.Count > 0, "Empty AiFS GRP archive.");

            var session = new Session(this, virtualName, source, openedVolumes, entries);
            ownershipTransferred = true;
            return Result<IArchiveSession>.Ok(session);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                await DisposeVolumesAsync(openedVolumes.Values).ConfigureAwait(false);
            }
        }
    }

    private static string SniffExtension(IBinarySource volumeSource, long offset, long size)
    {
        if (size >= 4 && Magic(volumeSource, "OggS"u8, offset))
        {
            return ".ogg";
        }

        if (size >= 12 && Magic(volumeSource, "RIFF"u8, offset) && Magic(volumeSource, "WAVE"u8, offset + 8))
        {
            return ".wav";
        }

        if (size >= 4 && Magic(volumeSource, "GYU\x1a"u8, offset))
        {
            return ".gyu";
        }

        return ".bin";
    }

    private static async ValueTask DisposeVolumesAsync(IEnumerable<IBinarySource> volumes)
    {
        foreach (var volume in volumes)
        {
            try
            {
                await volume.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ensure every companion handle gets disposed even if one fails.
            }
        }
    }

    private sealed class Session(
        RetouchGrpArchiveFormat format,
        string sourceName,
        IBinarySource indexSource,
        Dictionary<int, IBinarySource> volumes,
        List<GrpEntry> entries) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["aifs.volumeCount"] = volumes.Count.ToString(CultureInfo.InvariantCulture)
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var entry = entries[i];
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    entry.Path,
                    entry.Path,
                    entry.Size,
                    entry.Size,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count, "Entry ID out of range.");
                var entry = entries[(int)entryId.Value];
                if (entry.Size > context.Limits.MaxExtractionBytes)
                {
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                }

                IBinarySource volumeSource = volumes[entry.VolumeId];
                return ValueTask.FromResult(Result<IBinarySource>.Ok(volumeSource.Slice(entry.Offset, entry.Size)));
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(e, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return result.MapFailure<Stream>();
            }

            using var entrySource = result.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entrySource));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await DisposeVolumesAsync(volumes.Values).ConfigureAwait(false);
            await indexSource.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Clean-room decoder for Retouch / ExHIBIT <c>GYU\x1a</c> images.
/// Supports raw (<c>0x0100</c>), Okumura LZSS (<c>0x0400</c>), and ExHIBIT bitstream LZ77 (<c>0x0800</c>),
/// MT19937-1999 10-pair byte unscrambling, 8/24/32 bpp bottom-up BMP layout, and 4-bit/8-bit alpha planes.
/// </summary>
public sealed class RetouchGyuImageDecoder()
    : ClassicImage("image.retouch.gyu", "Retouch / ExHIBIT GYU Image", "Retouch / ExHIBIT", ".gyu")
{
    private const int HeaderSize = 36;
    private const int ModeRaw = 0x0100;
    private const int ModeLzssLegacy = 0x0200;
    private const int ModeLzss = 0x0400;
    private const int ModeBitstream = 0x0800;
    private const uint UnencryptedKey = 0xFFFF_FFFFu;
    private const string OptionalSchemeResource = "GalForge.Wave2Schemes.json";
    private const string KeyParamName = "gyu_key";
    private const string SchemeParamName = "gyu_scheme";
    private const int MaxCachedEntries = 256;
    private const int MaxExhibitIniBytes = 64 * 1024;
    private const int MaxAncestorDepth = 5;
    private const int MaxSiblingProbes = 3;
    private const int MaxSiblingScanCount = 24;

    private static readonly Encoding SjisLossy = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly Lazy<GyuKeyCatalog> BuiltInCatalog = new(LoadCatalog);
    private static readonly ConcurrentDictionary<string, HintDiscovery> DirectoryHintCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> VerifiedTitleCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct HintDiscovery(string? CacheRootKey, string[] NormalizedHints);

    private sealed class GyuKeyCatalog(
        Dictionary<string, Dictionary<int, uint>> numericByTitle,
        Dictionary<string, Dictionary<string, uint>> stringByTitle,
        Dictionary<string, string[]> byNormalizedTitle,
        Dictionary<int, (string Title, uint Key)[]> byNumericId,
        Dictionary<string, (string Title, uint Key)[]> byStringStem)
    {
        public static readonly GyuKeyCatalog Empty = new(
            new(StringComparer.OrdinalIgnoreCase),
            new(StringComparer.OrdinalIgnoreCase),
            new(StringComparer.Ordinal),
            new(),
            new(StringComparer.OrdinalIgnoreCase));

        public Dictionary<string, Dictionary<int, uint>> NumericByTitle { get; } = numericByTitle;
        public Dictionary<string, Dictionary<string, uint>> StringByTitle { get; } = stringByTitle;
        public Dictionary<string, string[]> ByNormalizedTitle { get; } = byNormalizedTitle;
        public Dictionary<int, (string Title, uint Key)[]> ByNumericId { get; } = byNumericId;
        public Dictionary<string, (string Title, uint Key)[]> ByStringStem { get; } = byStringStem;

        public bool TryResolveTitle(string supplied, out string canonicalTitle)
        {
            string trimmed = supplied.Trim();
            if (NumericByTitle.TryGetValue(trimmed, out _) || StringByTitle.TryGetValue(trimmed, out _))
            {
                canonicalTitle = FindCanonicalTitle(trimmed);
                return true;
            }

            string normalized = NormalizeTitle(trimmed);
            if (normalized.Length > 0 && ByNormalizedTitle.TryGetValue(normalized, out var titles) && titles.Length == 1)
            {
                canonicalTitle = titles[0];
                return true;
            }

            canonicalTitle = string.Empty;
            return false;
        }

        private string FindCanonicalTitle(string name)
        {
            foreach (string key in NumericByTitle.Keys)
            {
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return key;
                }
            }

            foreach (string key in StringByTitle.Keys)
            {
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return key;
                }
            }

            return name;
        }

        public bool TryGetKeyForTitle(string title, string fileName, out uint key)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            if (TryParseNumericStem(stem, out int id) &&
                NumericByTitle.TryGetValue(title, out var numMap) &&
                numMap.TryGetValue(id, out key))
            {
                return true;
            }

            if (stem.Length > 0 &&
                StringByTitle.TryGetValue(title, out var strMap) &&
                strMap.TryGetValue(stem, out key))
            {
                return true;
            }

            key = 0;
            return false;
        }

        public List<(string Title, uint Key)> GetCandidates(string fileName)
        {
            var result = new List<(string Title, uint Key)>();
            var seen = new HashSet<(string Title, uint Key)>(TitleKeyComparer.Instance);
            string stem = Path.GetFileNameWithoutExtension(fileName);

            if (TryParseNumericStem(stem, out int id) && ByNumericId.TryGetValue(id, out var numMatches))
            {
                foreach (var entry in numMatches)
                {
                    if (seen.Add(entry))
                    {
                        result.Add(entry);
                    }
                }
            }

            if (stem.Length > 0 && ByStringStem.TryGetValue(stem, out var strMatches))
            {
                foreach (var entry in strMatches)
                {
                    if (seen.Add(entry))
                    {
                        result.Add(entry);
                    }
                }
            }

            return result;
        }
    }

    private sealed class TitleKeyComparer : IEqualityComparer<(string Title, uint Key)>
    {
        public static readonly TitleKeyComparer Instance = new();
        public bool Equals((string Title, uint Key) x, (string Title, uint Key) y)
            => x.Key == y.Key && string.Equals(x.Title, y.Title, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Title, uint Key) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Title), obj.Key);
    }

    private sealed class KeyCandidateGroup(uint key)
    {
        public uint Key { get; } = key;
        public List<string> Titles { get; } = [];
        public List<string> Tier1Titles { get; } = [];
        public bool IsTier1 => Tier1Titles.Count > 0;
    }

    protected override bool HasProtection(string name, IBinarySource source)
        => source.Length >= 12 && source.ReadUInt32LE(8) == 0;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < HeaderSize || !Extension(name) || source.Length < HeaderSize || !Magic(source, "GYU\x1a"u8))
        {
            return false;
        }

        ushort mode = source.ReadUInt16LE(6);
        if (mode is not (ModeRaw or ModeLzssLegacy or ModeLzss or ModeBitstream))
        {
            return false;
        }

        uint bpp = source.ReadUInt32LE(12);
        uint width = source.ReadUInt32LE(16);
        uint height = source.ReadUInt32LE(20);
        uint dataSize = source.ReadUInt32LE(24);
        uint alphaSize = source.ReadUInt32LE(28);
        uint paletteCount = source.ReadUInt32LE(32);

        if (bpp is not (8 or 24 or 32) || width == 0 || height == 0 || paletteCount > 256)
        {
            return false;
        }

        long total = HeaderSize + paletteCount * 4L + dataSize + alphaSize;
        return total <= source.Length;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, HeaderSize, HeaderSize);
        int flags = U16(hdr, 4);
        int mode = U16(hdr, 6);
        uint key = U32(hdr, 8);
        int bpp = checked((int)U32(hdr, 12));
        int width = Size(U32(hdr, 16), c.Limits.MaxImageDimension);
        int height = Size(U32(hdr, 20), c.Limits.MaxImageDimension);
        int dataSize = Size(U32(hdr, 24), c.Limits.MaxMemoryCacheBytes);
        int alphaSize = Size(U32(hdr, 28), c.Limits.MaxMemoryCacheBytes);
        int paletteCount = Size(U32(hdr, 32), 256);

        int rgbaBytes = Pixels(width, height, c.Limits);
        long paletteOffset = HeaderSize;
        long paletteBytes = checked(paletteCount * 4L);
        long dataOffset = checked(paletteOffset + paletteBytes);
        long alphaOffset = checked(dataOffset + dataSize);
        Bounds(0, checked(alphaOffset + alphaSize), s.Length);

        byte[] palette = paletteCount > 0 ? Bytes(s, paletteOffset, paletteBytes, 1024) : [];
        if (bpp == 8)
        {
            Require(paletteCount > 0, "8bpp GYU image is missing its palette.");
        }

        int stride = checked(((width * (bpp / 8)) + 3) & ~3);
        int rawSize = Size(checked((long)stride * height), c.Limits.MaxDecodedImageBytes);

        byte[] payload = Bytes(s, dataOffset, dataSize, c.Limits.MaxMemoryCacheBytes);
        string? matchedScheme = null;
        if (key != 0)
        {
            if (key != UnencryptedKey)
            {
                UnscrambleMt19937Legacy(payload, key);
            }
        }
        else
        {
            var (resolvedKey, schemeName) = await ResolveZeroKeyAsync(name, mode, payload, rawSize, c)
                .ConfigureAwait(false);
            matchedScheme = schemeName;
            if (resolvedKey != UnencryptedKey)
            {
                UnscrambleMt19937Legacy(payload, resolvedKey);
            }
        }

        byte[] pixels = mode switch
        {
            ModeRaw => DecodeRaw(payload, rawSize),
            ModeLzssLegacy or ModeLzss => DecodeLzss(payload, rawSize, c.CancellationToken),
            ModeBitstream => DecodeBitstream(payload, rawSize, c.CancellationToken),
            _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported GYU mode 0x{mode:X4}.")
        };

        byte[]? alpha = null;
        int alphaStride = 0;
        if (alphaSize > 0)
        {
            alphaStride = checked((width + 3) & ~3);
            int alphaRawSize = Size(checked((long)alphaStride * height), c.Limits.MaxDecodedImageBytes);
            byte[] alphaPayload = Bytes(s, alphaOffset, alphaSize, c.Limits.MaxMemoryCacheBytes);
            alpha = mode == ModeRaw && alphaSize == alphaRawSize
                ? DecodeRaw(alphaPayload, alphaRawSize)
                : DecodeLzss(alphaPayload, alphaRawSize, c.CancellationToken);
        }

        byte[] rgba = new byte[rgbaBytes];
        int alphaMode = flags & 3;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
            }

            // GYU stores rows in bottom-up BMP scanline order.
            int srcRow = (height - 1 - y) * stride;
            int alphaRow = (height - 1 - y) * alphaStride;
            int dstRow = y * width * 4;

            for (int x = 0; x < width; x++)
            {
                Span<byte> dst = rgba.AsSpan(dstRow + x * 4, 4);
                if (bpp == 8)
                {
                    int idx = pixels[srcRow + x];
                    Require(idx < paletteCount, "GYU palette index out of range.");
                    Bgra(palette.AsSpan(idx * 4, 4), dst, 3);
                }
                else if (bpp == 24)
                {
                    Bgra(pixels.AsSpan(srcRow + x * 3, 3), dst, 3);
                }
                else
                {
                    Bgra(pixels.AsSpan(srcRow + x * 4, 4), dst, 4);
                }

                if (alpha is not null)
                {
                    byte a = alpha[alphaRow + x];
                    dst[3] = alphaMode == 1
                        ? (byte)Math.Clamp((a * 255 + 8) / 16, 0, 255)
                        : a;
                }
            }
        }

        var metadata = new Dictionary<string, string>
        {
            ["gyu.mode"] = $"0x{mode:X4}",
            ["gyu.bpp"] = bpp.ToString(CultureInfo.InvariantCulture),
            ["gyu.flags"] = flags.ToString(CultureInfo.InvariantCulture)
        };
        if (matchedScheme is not null)
        {
            metadata["gyu.scheme"] = matchedScheme;
        }

        return new DecodedImageSet([new DecodedImage(width, height, rgba, metadata: metadata)], metadata);
    }

    private async ValueTask<(uint Key, string? Scheme)> ResolveZeroKeyAsync(
        string virtualName,
        int mode,
        byte[] payload,
        int rawSize,
        OperationContext context)
    {
        // Priority 1: explicit gyu_key override.
        string? suppliedKey = Key(context, KeyParamName);
        if (suppliedKey is not null)
        {
            if (!TryParseKeyValue(suppliedKey, out uint explicitKey))
            {
                throw ProtectedVariant(
                    missing: false,
                    "Invalid gyu_key value; expected uint32 decimal or 0x hex.",
                    KeyParamName);
            }

            return (explicitKey, null);
        }

        string fileName = Path.GetFileName(virtualName);
        GyuKeyCatalog catalog = BuiltInCatalog.Value;

        // Priority 2: explicit gyu_scheme override.
        string? suppliedScheme = Key(context, SchemeParamName);
        if (suppliedScheme is not null)
        {
            if (!catalog.TryResolveTitle(suppliedScheme, out string canonicalTitle) ||
                !catalog.TryGetKeyForTitle(canonicalTitle, fileName, out uint schemeKey))
            {
                throw ProtectedVariant(
                    missing: false,
                    $"GYU scheme '{suppliedScheme}' does not contain a key for '{fileName}'.",
                    SchemeParamName,
                    KeyParamName);
            }

            return (schemeKey, canonicalTitle);
        }

        // Priority 3: automatic lookup in embedded Wave2Schemes.json GYU tables.
        if (mode == ModeRaw)
        {
            Require(payload.Length == rawSize, "Raw GYU payload size does not match expected bitmap size.");
        }

        List<(string Title, uint Key)> candidates = catalog.GetCandidates(fileName);
        if (candidates.Count == 0)
        {
            throw ProtectedVariant(
                missing: true,
                "GYU header key is zero; supply gyu_key (uint32 decimal or 0x hex) or gyu_scheme to unscramble this image.",
                KeyParamName,
                SchemeParamName);
        }

        var (cacheRootKey, hintedTitles) = DiscoverHints(virtualName, context, catalog);
        var hintedSet = new HashSet<string>(hintedTitles, StringComparer.OrdinalIgnoreCase);

        var groups = new List<KeyCandidateGroup>();
        var groupByKey = new Dictionary<uint, KeyCandidateGroup>();
        foreach (var (title, candidateKey) in candidates)
        {
            if (!groupByKey.TryGetValue(candidateKey, out var group))
            {
                group = new KeyCandidateGroup(candidateKey);
                groupByKey[candidateKey] = group;
                groups.Add(group);
            }

            group.Titles.Add(title);
            if (hintedSet.Contains(title))
            {
                group.Tier1Titles.Add(title);
            }
        }

        if (mode == ModeRaw)
        {
            var tier1Groups = groups.Where(static g => g.IsTier1).ToList();
            if (tier1Groups.Count == 1)
            {
                string? title = tier1Groups[0].Tier1Titles.Count == 1 ? tier1Groups[0].Tier1Titles[0] : null;
                CacheVerifiedTitle(cacheRootKey, title);
                return (tier1Groups[0].Key, title);
            }

            if (groups.Count == 1)
            {
                string? title = groups[0].Titles.Count == 1 ? groups[0].Titles[0] : null;
                CacheVerifiedTitle(cacheRootKey, title);
                return (groups[0].Key, title);
            }

            var candidateTitles = candidates.Select(static c => c.Title).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var scores = await ProbeSiblingTitlesAsync(context.CompanionResolver, fileName, candidateTitles, context)
                .ConfigureAwait(false);
            if (TrySelectUniqueTopTitle(scores, hintedSet, out string? winningTitle) &&
                catalog.TryGetKeyForTitle(winningTitle, fileName, out uint rawKey))
            {
                CacheVerifiedTitle(cacheRootKey, winningTitle);
                return (rawKey, winningTitle);
            }

            throw ProtectedVariant(
                missing: true,
                "GYU header key is zero and multiple built-in schemes match this raw image; supply gyu_scheme or gyu_key.",
                KeyParamName,
                SchemeParamName);
        }

        var tier1Passing = new List<KeyCandidateGroup>();
        foreach (var group in groups)
        {
            if (!group.IsTier1)
            {
                continue;
            }

            if (TryCandidateKeyInPlace(payload, group.Key, mode, rawSize, context.CancellationToken))
            {
                tier1Passing.Add(group);
            }
        }

        if (tier1Passing.Count == 1)
        {
            var selected = tier1Passing[0];
            string? title = selected.Tier1Titles.Count == 1
                ? selected.Tier1Titles[0]
                : (selected.Titles.Count == 1 ? selected.Titles[0] : null);
            CacheVerifiedTitle(cacheRootKey, title);
            return (selected.Key, title);
        }

        var passing = new List<KeyCandidateGroup>(tier1Passing);
        foreach (var group in groups)
        {
            if (group.IsTier1)
            {
                continue;
            }

            if (TryCandidateKeyInPlace(payload, group.Key, mode, rawSize, context.CancellationToken))
            {
                passing.Add(group);
            }
        }

        if (passing.Count == 0)
        {
            throw ProtectedVariant(
                missing: true,
                "GYU header key is zero and no built-in GYU key matched this image; supply gyu_key (uint32 decimal or 0x hex) or gyu_scheme to unscramble this image.",
                KeyParamName,
                SchemeParamName);
        }

        if (passing.Count == 1)
        {
            var selected = passing[0];
            string? title = selected.Tier1Titles.Count == 1
                ? selected.Tier1Titles[0]
                : (selected.Titles.Count == 1 ? selected.Titles[0] : null);
            CacheVerifiedTitle(cacheRootKey, title);
            return (selected.Key, title);
        }

        var tiedTitles = passing
            .SelectMany(static g => g.Titles)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var siblingScores = await ProbeSiblingTitlesAsync(context.CompanionResolver, fileName, tiedTitles, context)
            .ConfigureAwait(false);

        KeyCandidateGroup bestGroup = passing[0];
        int bestScore = -1;
        bool bestIsTier1 = false;
        string? bestTitle = null;
        bool bestTitleUnique = false;

        foreach (var group in passing)
        {
            int groupScore = 0;
            string? topTitle = null;
            bool uniqueTop = false;
            foreach (string title in group.Titles)
            {
                int score = siblingScores.GetValueOrDefault(title, 0);
                if (score > groupScore)
                {
                    groupScore = score;
                    topTitle = title;
                    uniqueTop = true;
                }
                else if (score > 0 && score == groupScore)
                {
                    uniqueTop = false;
                }
            }

            bool isBetter = groupScore > bestScore ||
                            (groupScore == bestScore && group.IsTier1 && !bestIsTier1);
            if (isBetter)
            {
                bestGroup = group;
                bestScore = groupScore;
                bestIsTier1 = group.IsTier1;
                if (uniqueTop && groupScore > 0)
                {
                    bestTitle = topTitle;
                    bestTitleUnique = true;
                }
                else if (group.Tier1Titles.Count == 1)
                {
                    bestTitle = group.Tier1Titles[0];
                    bestTitleUnique = true;
                }
                else if (group.Titles.Count == 1)
                {
                    bestTitle = group.Titles[0];
                    bestTitleUnique = true;
                }
                else
                {
                    bestTitle = null;
                    bestTitleUnique = false;
                }
            }
        }

        if (bestTitleUnique)
        {
            CacheVerifiedTitle(cacheRootKey, bestTitle);
        }

        return (bestGroup.Key, bestTitleUnique ? bestTitle : null);
    }

    private static bool TrySelectUniqueTopTitle(
        Dictionary<string, int> scores,
        HashSet<string> hintedSet,
        out string winningTitle)
    {
        int bestScore = 0;
        bool bestHinted = false;
        bool tied = false;
        string? winner = null;

        foreach (var (title, score) in scores)
        {
            if (score <= 0)
            {
                continue;
            }

            bool hinted = hintedSet.Contains(title);
            if (score > bestScore || (score == bestScore && hinted && !bestHinted))
            {
                bestScore = score;
                bestHinted = hinted;
                winner = title;
                tied = false;
            }
            else if (score == bestScore && hinted == bestHinted)
            {
                tied = true;
            }
        }

        if (winner is not null && !tied)
        {
            winningTitle = winner;
            return true;
        }

        winningTitle = string.Empty;
        return false;
    }

    private static async ValueTask<Dictionary<string, int>> ProbeSiblingTitlesAsync(
        ICompanionResolver? resolver,
        string currentFileName,
        IReadOnlyList<string> candidateTitles,
        OperationContext context)
    {
        var scores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (resolver is null || candidateTitles.Count == 0)
        {
            return scores;
        }

        IReadOnlyList<string> siblings;
        try
        {
            siblings = await resolver.ListSiblingsAsync(string.Empty, context.CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return scores;
        }

        GyuKeyCatalog catalog = BuiltInCatalog.Value;
        int probed = 0;
        int scanned = 0;

        foreach (string sibling in siblings)
        {
            if (probed >= MaxSiblingProbes || scanned >= MaxSiblingScanCount)
            {
                break;
            }

            context.CancellationToken.ThrowIfCancellationRequested();
            string siblingName = Path.GetFileName(sibling);
            if (!siblingName.EndsWith(".gyu", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(siblingName, currentFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            scanned++;
            IBinarySource? siblingSource = null;
            try
            {
                var opened = await resolver.TryOpenCompanionAsync(sibling, context).ConfigureAwait(false);
                if (!opened.IsSuccess)
                {
                    continue;
                }

                siblingSource = opened.Value;
                if (siblingSource.Length < HeaderSize || !Magic(siblingSource, "GYU\x1a"u8))
                {
                    continue;
                }

                byte[] hdr = Bytes(siblingSource, 0, HeaderSize, HeaderSize);
                int sibMode = U16(hdr, 6);
                uint sibKey = U32(hdr, 8);
                int sibBpp = checked((int)U32(hdr, 12));
                uint sibW = U32(hdr, 16);
                uint sibH = U32(hdr, 20);
                uint sibDataSize = U32(hdr, 24);
                uint sibAlphaSize = U32(hdr, 28);
                uint sibPaletteCount = U32(hdr, 32);

                if (sibKey != 0 ||
                    sibMode is not (ModeLzssLegacy or ModeLzss or ModeBitstream) ||
                    sibBpp is not (8 or 24 or 32) ||
                    sibW == 0 || sibH == 0 ||
                    sibW > context.Limits.MaxImageDimension || sibH > context.Limits.MaxImageDimension ||
                    sibPaletteCount > 256 ||
                    sibDataSize > context.Limits.MaxMemoryCacheBytes)
                {
                    continue;
                }

                long sibDataOffset = HeaderSize + sibPaletteCount * 4L;
                long sibTotal = sibDataOffset + sibDataSize + sibAlphaSize;
                if (sibTotal > siblingSource.Length)
                {
                    continue;
                }

                long sibStride = ((long)sibW * (sibBpp / 8) + 3) & ~3;
                long sibRawSizeLong = checked(sibStride * sibH);
                if (sibRawSizeLong <= 0 || sibRawSizeLong > context.Limits.MaxDecodedImageBytes || sibRawSizeLong > int.MaxValue)
                {
                    continue;
                }

                // Only open and test if at least one candidate title has a key for this sibling.
                var titleKeys = new List<(string Title, uint Key)>();
                foreach (string title in candidateTitles)
                {
                    if (catalog.TryGetKeyForTitle(title, siblingName, out uint k))
                    {
                        titleKeys.Add((title, k));
                    }
                }

                if (titleKeys.Count == 0)
                {
                    continue;
                }

                int sibRawSize = (int)sibRawSizeLong;
                byte[] sibPayload = Bytes(siblingSource, sibDataOffset, sibDataSize, context.Limits.MaxMemoryCacheBytes);
                var testedResults = new Dictionary<uint, bool>();
                foreach (var (title, k) in titleKeys)
                {
                    if (!testedResults.TryGetValue(k, out bool ok))
                    {
                        ok = TryCandidateKeyInPlace(sibPayload, k, sibMode, sibRawSize, context.CancellationToken);
                        testedResults[k] = ok;
                    }

                    if (ok)
                    {
                        scores[title] = scores.GetValueOrDefault(title, 0) + 1;
                    }
                }

                probed++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException or UnauthorizedAccessException)
            {
            }
            finally
            {
                if (siblingSource is not null)
                {
                    await siblingSource.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        return scores;
    }

    private static (string? CacheRootKey, List<string> HintedTitles) DiscoverHints(
        string virtualName,
        OperationContext context,
        GyuKeyCatalog catalog)
    {
        var normalizedHints = new List<string>();
        var seenHints = new HashSet<string>(StringComparer.Ordinal);

        void AddHint(string? raw)
        {
            string norm = NormalizeTitle(raw);
            if (norm.Length > 0 && seenHints.Add(norm))
            {
                normalizedHints.Add(norm);
            }
        }

        string? cacheRootKey = null;
        if (context.CompanionResolver is IHostCompanionDirectory { HostDirectory: { } hostDir } &&
            !string.IsNullOrWhiteSpace(hostDir) &&
            Directory.Exists(hostDir) &&
            !SafePathValidator.IsReparsePoint(hostDir))
        {
            if (!DirectoryHintCache.TryGetValue(hostDir, out HintDiscovery cached))
            {
                var dirHints = new List<string>();
                var seenDirHints = new HashSet<string>(StringComparer.Ordinal);
                void AddDirHint(string? raw)
                {
                    string norm = NormalizeTitle(raw);
                    if (norm.Length > 0 && seenDirHints.Add(norm))
                    {
                        dirHints.Add(norm);
                    }
                }

                string? foundRoot = null;
                string? dir = hostDir;
                for (int depth = 0; depth < MaxAncestorDepth && !string.IsNullOrEmpty(dir); depth++)
                {
                    try
                    {
                        if (!Directory.Exists(dir) || SafePathValidator.IsReparsePoint(dir))
                        {
                            break;
                        }

                        AddDirHint(Path.GetFileName(dir));

                        string iniPath = Path.Combine(dir, "ExHIBIT.ini");
                        if (File.Exists(iniPath) && !SafePathValidator.IsReparsePoint(iniPath))
                        {
                            foreach (string iniHint in ReadExhibitIniHints(iniPath))
                            {
                                AddDirHint(iniHint);
                            }

                            foundRoot = dir;
                            break;
                        }

                        dir = Path.GetDirectoryName(dir);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        break;
                    }
                }

                cached = new HintDiscovery(foundRoot ?? hostDir, dirHints.ToArray());
                CacheSet(DirectoryHintCache, hostDir, cached);
            }

            cacheRootKey = cached.CacheRootKey;
            foreach (string h in cached.NormalizedHints)
            {
                if (seenHints.Add(h))
                {
                    normalizedHints.Add(h);
                }
            }
        }

        string? vdir = Path.GetDirectoryName(virtualName.Replace('/', Path.DirectorySeparatorChar));
        if (!string.IsNullOrEmpty(vdir))
        {
            foreach (string segment in vdir.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                AddHint(segment);
            }
        }

        var hintedTitles = new List<string>();
        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (cacheRootKey is not null &&
            VerifiedTitleCache.TryGetValue(cacheRootKey, out string? cachedTitle) &&
            seenTitles.Add(cachedTitle))
        {
            hintedTitles.Add(cachedTitle);
        }

        foreach (string hint in normalizedHints)
        {
            if (catalog.ByNormalizedTitle.TryGetValue(hint, out var matched))
            {
                foreach (string title in matched)
                {
                    if (seenTitles.Add(title))
                    {
                        hintedTitles.Add(title);
                    }
                }
            }
        }

        return (cacheRootKey, hintedTitles);
    }

    private static List<string> ReadExhibitIniHints(string iniPath)
    {
        var hints = new List<string>(2);
        try
        {
            using var fs = new FileStream(iniPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int toRead = (int)Math.Min(fs.Length, MaxExhibitIniBytes);
            if (toRead <= 0)
            {
                return hints;
            }

            byte[] raw = new byte[toRead];
            int totalRead = 0;
            while (totalRead < toRead)
            {
                int read = fs.Read(raw, totalRead, toRead - totalRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            ReadOnlySpan<byte> span = raw.AsSpan(0, totalRead);
            string text;
            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            {
                text = Encoding.UTF8.GetString(span[3..]);
            }
            else
            {
                text = SjisLossy.GetString(span);
            }

            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] is ';' or '#' or '[')
                {
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                ReadOnlySpan<char> key = line.AsSpan(0, eq).Trim();
                if (key.Equals("TITLE", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("CLASS", StringComparison.OrdinalIgnoreCase))
                {
                    string value = line[(eq + 1)..].Trim().Trim('"', '\'');
                    if (value.Length > 0)
                    {
                        hints.Add(value);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return hints;
    }

    private static void CacheVerifiedTitle(string? cacheRootKey, string? title)
    {
        if (!string.IsNullOrEmpty(cacheRootKey) && !string.IsNullOrEmpty(title))
        {
            CacheSet(VerifiedTitleCache, cacheRootKey, title);
        }
    }

    private static void CacheSet<T>(ConcurrentDictionary<string, T> cache, string key, T value)
    {
        if (cache.Count >= MaxCachedEntries && !cache.ContainsKey(key))
        {
            cache.Clear();
        }

        cache[key] = value;
    }

    private static string NormalizeTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    private static bool TryParseNumericStem(string stem, out int id)
    {
        if (stem.Length == 0)
        {
            id = 0;
            return false;
        }

        foreach (char ch in stem)
        {
            if (ch is < '0' or > '9')
            {
                id = 0;
                return false;
            }
        }

        return int.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    private static bool TryParseKeyValue(string text, out uint value)
    {
        string trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        return uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadJsonUInt32(JsonElement element, out uint value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetUInt32(out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String &&
            element.GetString() is { Length: > 0 } str &&
            TryParseKeyValue(str, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static GyuKeyCatalog LoadCatalog()
    {
        try
        {
            using var doc = Wave2.TryLoadEmbeddedJson(OptionalSchemeResource);
            if (doc is null ||
                doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("GYU", out var gyu) ||
                gyu.ValueKind != JsonValueKind.Object)
            {
                return GyuKeyCatalog.Empty;
            }

            var numericByTitle = new Dictionary<string, Dictionary<int, uint>>(StringComparer.OrdinalIgnoreCase);
            var stringByTitle = new Dictionary<string, Dictionary<string, uint>>(StringComparer.OrdinalIgnoreCase);
            var byNormTitleLists = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var byNumericLists = new Dictionary<int, List<(string Title, uint Key)>>();
            var byStringLists = new Dictionary<string, List<(string Title, uint Key)>>(StringComparer.OrdinalIgnoreCase);
            var registeredNormTitles = new HashSet<(string Norm, string Title)>();

            void RegisterTitle(string title)
            {
                string norm = NormalizeTitle(title);
                if (norm.Length == 0 || !registeredNormTitles.Add((norm, title)))
                {
                    return;
                }

                if (!byNormTitleLists.TryGetValue(norm, out var list))
                {
                    list = [];
                    byNormTitleLists[norm] = list;
                }

                list.Add(title);
            }

            if (gyu.TryGetProperty("NumericKeys", out var numericSection) &&
                numericSection.ValueKind == JsonValueKind.Object)
            {
                foreach (var titleProp in numericSection.EnumerateObject())
                {
                    if (titleProp.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var inner = new Dictionary<int, uint>();
                    foreach (var kv in titleProp.Value.EnumerateObject())
                    {
                        if (int.TryParse(kv.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int id) &&
                            TryReadJsonUInt32(kv.Value, out uint keyVal))
                        {
                            inner[id] = keyVal;
                            if (!byNumericLists.TryGetValue(id, out var list))
                            {
                                list = [];
                                byNumericLists[id] = list;
                            }

                            list.Add((titleProp.Name, keyVal));
                        }
                    }

                    if (inner.Count > 0)
                    {
                        numericByTitle[titleProp.Name] = inner;
                        RegisterTitle(titleProp.Name);
                    }
                }
            }

            if (gyu.TryGetProperty("StringKeys", out var stringSection) &&
                stringSection.ValueKind == JsonValueKind.Object)
            {
                foreach (var titleProp in stringSection.EnumerateObject())
                {
                    if (titleProp.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var inner = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in titleProp.Value.EnumerateObject())
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Name) &&
                            TryReadJsonUInt32(kv.Value, out uint keyVal))
                        {
                            inner[kv.Name] = keyVal;
                            if (!byStringLists.TryGetValue(kv.Name, out var list))
                            {
                                list = [];
                                byStringLists[kv.Name] = list;
                            }

                            list.Add((titleProp.Name, keyVal));
                        }
                    }

                    if (inner.Count > 0)
                    {
                        stringByTitle[titleProp.Name] = inner;
                        RegisterTitle(titleProp.Name);
                    }
                }
            }

            var byNormalizedTitle = byNormTitleLists.ToDictionary(static kv => kv.Key, static kv => kv.Value.ToArray(), StringComparer.Ordinal);
            var byNumericId = byNumericLists.ToDictionary(static kv => kv.Key, static kv => kv.Value.ToArray());
            var byStringStem = byStringLists.ToDictionary(static kv => kv.Key, static kv => kv.Value.ToArray(), StringComparer.OrdinalIgnoreCase);

            return new GyuKeyCatalog(numericByTitle, stringByTitle, byNormalizedTitle, byNumericId, byStringStem);
        }
        catch (Exception)
        {
            // Optional scheme table must never break decoding of self-keyed or unencrypted GYU images.
            return GyuKeyCatalog.Empty;
        }
    }

    private static byte[] DecodeRaw(byte[] payload, int rawSize)
    {
        Require(payload.Length == rawSize, "Raw GYU payload size does not match expected bitmap size.");
        return payload;
    }

    private static void ComputeMt19937SwapPairs(uint seed, int length, Span<(int A, int B)> pairs)
    {
        var mt = new Mt19937Legacy(seed);
        uint n = (uint)length;
        for (int k = 0; k < pairs.Length; k++)
        {
            pairs[k] = ((int)(mt.NextUInt32() % n), (int)(mt.NextUInt32() % n));
        }
    }

    private static void ApplySwapsForward(byte[] buffer, ReadOnlySpan<(int A, int B)> pairs)
    {
        for (int k = 0; k < pairs.Length; k++)
        {
            var (a, b) = pairs[k];
            (buffer[a], buffer[b]) = (buffer[b], buffer[a]);
        }
    }

    private static void ApplySwapsReverse(byte[] buffer, ReadOnlySpan<(int A, int B)> pairs)
    {
        for (int k = pairs.Length - 1; k >= 0; k--)
        {
            var (a, b) = pairs[k];
            (buffer[a], buffer[b]) = (buffer[b], buffer[a]);
        }
    }

    /// <summary>
    /// Unscrambles a GYU payload by performing 10 forward byte swaps using legacy MT19937-1999 (69069*s+1).
    /// </summary>
    private static void UnscrambleMt19937Legacy(byte[] buffer, uint seed)
    {
        if (buffer.Length < 2)
        {
            return;
        }

        Span<(int A, int B)> pairs = stackalloc (int A, int B)[10];
        ComputeMt19937SwapPairs(seed, buffer.Length, pairs);
        ApplySwapsForward(buffer, pairs);
    }

    private static bool TryCandidateKeyInPlace(byte[] payload, uint key, int mode, int rawSize, CancellationToken ct)
    {
        if (key == UnencryptedKey || payload.Length < 2)
        {
            return TryValidateCompressedExact(mode, payload, rawSize, ct);
        }

        Span<(int A, int B)> pairs = stackalloc (int A, int B)[10];
        ComputeMt19937SwapPairs(key, payload.Length, pairs);
        ApplySwapsForward(payload, pairs);
        try
        {
            return TryValidateCompressedExact(mode, payload, rawSize, ct);
        }
        finally
        {
            ApplySwapsReverse(payload, pairs);
        }
    }

    private static bool TryValidateCompressedExact(int mode, ReadOnlySpan<byte> payload, int rawSize, CancellationToken ct)
        => mode switch
        {
            ModeLzssLegacy or ModeLzss => TryValidateLzssExact(payload, rawSize, ct),
            ModeBitstream => TryValidateBitstreamExact(payload, rawSize, ct),
            _ => false
        };

    private static bool TryValidateLzssExact(ReadOnlySpan<byte> src, int dstLength, CancellationToken ct)
    {
        int srcPos = 0;
        int dstPos = 0;
        int bits = 0;
        int bitCount = 0;
        int iter = 0;

        while (dstPos < dstLength)
        {
            if ((++iter & 0x3FFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (bitCount == 0)
            {
                if (srcPos >= src.Length)
                {
                    return false;
                }

                bits = src[srcPos++];
                bitCount = 8;
            }

            if ((bits & 1) != 0)
            {
                if (srcPos >= src.Length)
                {
                    return false;
                }

                srcPos++;
                dstPos++;
            }
            else
            {
                if (src.Length - srcPos < 2)
                {
                    return false;
                }

                int count = (src[srcPos + 1] & 0x0F) + 3;
                srcPos += 2;
                if (count > dstLength - dstPos)
                {
                    return false;
                }

                dstPos += count;
            }

            bits >>= 1;
            bitCount--;
        }

        return srcPos == src.Length && dstPos == dstLength;
    }

    private static bool TryNextBit(ReadOnlySpan<byte> src, ref int srcPos, ref int bits, ref int bitCount, out int bit)
    {
        if (bitCount == 0)
        {
            if (srcPos >= src.Length)
            {
                bit = 0;
                return false;
            }

            bits = src[srcPos++];
            bitCount = 8;
        }

        bit = (bits >> 7) & 1;
        bits = (bits << 1) & 0xFF;
        bitCount--;
        return true;
    }

    private static bool TryValidateBitstreamExact(ReadOnlySpan<byte> src, int dstLength, CancellationToken ct)
    {
        if (src.Length < 5 || dstLength <= 0)
        {
            return false;
        }

        uint unpackedSize = BinaryPrimitives.ReadUInt32BigEndian(src[..4]);
        if (unpackedSize != (uint)dstLength)
        {
            return false;
        }

        int dstPos = 1;
        int srcPos = 5;
        int bits = 0;
        int bitCount = 0;
        int iter = 0;

        while (true)
        {
            if ((++iter & 0x3FFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (!TryNextBit(src, ref srcPos, ref bits, ref bitCount, out int isLiteral))
            {
                return false;
            }

            if (isLiteral == 1)
            {
                if (dstPos >= dstLength || srcPos >= src.Length)
                {
                    return false;
                }

                srcPos++;
                dstPos++;
            }
            else
            {
                if (!TryNextBit(src, ref srcPos, ref bits, ref bitCount, out int isLong))
                {
                    return false;
                }

                int count;
                int offset;
                if (isLong == 0)
                {
                    if (!TryNextBit(src, ref srcPos, ref bits, ref bitCount, out int hi) ||
                        !TryNextBit(src, ref srcPos, ref bits, ref bitCount, out int lo) ||
                        srcPos >= src.Length)
                    {
                        return false;
                    }

                    count = (hi << 1) + lo + 2;
                    offset = src[srcPos++] - 256;
                }
                else
                {
                    if (src.Length - srcPos < 2)
                    {
                        return false;
                    }

                    int word = (src[srcPos] << 8) | src[srcPos + 1];
                    srcPos += 2;
                    count = word & 7;
                    offset = (word >> 3) - 0x2000;
                    if (count == 0)
                    {
                        if (srcPos >= src.Length)
                        {
                            return false;
                        }

                        int ext = src[srcPos++];
                        if (ext == 0)
                        {
                            break;
                        }

                        count = ext + 1;
                    }
                    else
                    {
                        count += 2;
                    }
                }

                int copySrc = dstPos + offset;
                if (copySrc < 0 || count <= 0 || count > dstLength - dstPos)
                {
                    return false;
                }

                dstPos += count;
            }
        }

        return srcPos == src.Length && dstPos == dstLength;
    }

    private static byte[] DecodeLzss(byte[] src, int dstLength, CancellationToken ct)
    {
        var frame = new byte[0x1000];
        int framePos = 0x0FEE;
        var dst = new byte[dstLength];
        int srcPos = 0;
        int dstPos = 0;
        int bits = 0;
        int bitCount = 0;
        int iter = 0;

        while (dstPos < dstLength)
        {
            if ((++iter & 0x3FFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (bitCount == 0)
            {
                Require(srcPos < src.Length, "Unexpected EOF in GYU LZSS stream.");
                bits = src[srcPos++];
                bitCount = 8;
            }

            if ((bits & 1) != 0)
            {
                Require(srcPos < src.Length, "Unexpected EOF in GYU LZSS literal.");
                byte value = src[srcPos++];
                dst[dstPos++] = value;
                frame[framePos] = value;
                framePos = (framePos + 1) & 0x0FFF;
            }
            else
            {
                Require(src.Length - srcPos >= 2, "Unexpected EOF in GYU LZSS match.");
                int lo = src[srcPos++];
                int hi = src[srcPos++];
                int offset = ((hi & 0xF0) << 4) | lo;
                int count = (hi & 0x0F) + 3;
                for (int i = 0; i < count && dstPos < dstLength; i++)
                {
                    byte value = frame[offset];
                    offset = (offset + 1) & 0x0FFF;
                    dst[dstPos++] = value;
                    frame[framePos] = value;
                    framePos = (framePos + 1) & 0x0FFF;
                }
            }

            bits >>= 1;
            bitCount--;
        }

        return dst;
    }

    private static byte[] DecodeBitstream(byte[] src, int dstLength, CancellationToken ct)
    {
        Require(src.Length >= 5, "Truncated GYU 0x0800 bitstream.");
        uint unpackedSize = BinaryPrimitives.ReadUInt32BigEndian(src.AsSpan(0, 4));
        Require(unpackedSize == (uint)dstLength, "GYU 0x0800 unpacked size mismatch.");

        var dst = new byte[dstLength];
        dst[0] = src[4];
        int dstPos = 1;
        int srcPos = 5;
        int bits = 0;
        int bitCount = 0;
        int iter = 0;

        int NextBit()
        {
            if (bitCount == 0)
            {
                Require(srcPos < src.Length, "Unexpected EOF in GYU 0x0800 bitstream.");
                bits = src[srcPos++];
                bitCount = 8;
            }

            int bit = (bits >> 7) & 1;
            bits = (bits << 1) & 0xFF;
            bitCount--;
            return bit;
        }

        byte NextByte()
        {
            Require(srcPos < src.Length, "Unexpected EOF in GYU 0x0800 stream.");
            return src[srcPos++];
        }

        while (true)
        {
            if ((++iter & 0x3FFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (NextBit() == 1)
            {
                Require(dstPos < dstLength, "GYU 0x0800 literal overflow.");
                dst[dstPos++] = NextByte();
            }
            else
            {
                int count;
                int offset;
                if (NextBit() == 0)
                {
                    int hi = NextBit();
                    int lo = NextBit();
                    count = (hi << 1) + lo + 2;
                    offset = NextByte() - 256;
                }
                else
                {
                    int a = NextByte();
                    int c = NextByte();
                    int word = (a << 8) | c;
                    count = word & 7;
                    offset = (word >> 3) - 0x2000;
                    if (count == 0)
                    {
                        int ext = NextByte();
                        if (ext == 0)
                        {
                            break;
                        }

                        count = ext + 1;
                    }
                    else
                    {
                        count += 2;
                    }
                }

                int copySrc = dstPos + offset;
                Require(copySrc >= 0 && count > 0 && count <= dstLength - dstPos,
                    "GYU 0x0800 back-reference out of range.");
                for (int i = 0; i < count; i++)
                {
                    dst[dstPos++] = dst[copySrc++];
                }
            }
        }

        Require(dstPos == dstLength, "GYU 0x0800 decoded length mismatch.");
        return dst;
    }

    private sealed class Mt19937Legacy
    {
        private const int N = 624;
        private const int M = 397;
        private const uint MatrixA = 0x9908_B0DFu;
        private const uint UpperMask = 0x8000_0000u;
        private const uint LowerMask = 0x7FFF_FFFFu;

        private readonly uint[] _mt = new uint[N];
        private int _index = N;

        public Mt19937Legacy(uint seed)
        {
            uint s = seed;
            for (int i = 0; i < N; i++)
            {
                _mt[i] = s & 0xFFFF_0000u;
                s = unchecked(69069u * s + 1u);
                _mt[i] |= (s & 0xFFFF_0000u) >> 16;
                s = unchecked(69069u * s + 1u);
            }
        }

        public uint NextUInt32()
        {
            if (_index >= N)
            {
                for (int kk = 0; kk < N; kk++)
                {
                    uint y = (_mt[kk] & UpperMask) | (_mt[(kk + 1) % N] & LowerMask);
                    _mt[kk] = _mt[(kk + M) % N] ^ (y >> 1) ^ ((y & 1u) != 0 ? MatrixA : 0u);
                }

                _index = 0;
            }

            uint result = _mt[_index++];
            result ^= result >> 11;
            result ^= (result << 7) & 0x9D2C_5680u;
            result ^= (result << 15) & 0xEFC6_0000u;
            result ^= result >> 18;
            return result;
        }
    }
}
