using System.Globalization;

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
    private const int ModeLzss = 0x0400;
    private const int ModeBitstream = 0x0800;
    private const uint UnencryptedKey = 0xFFFF_FFFFu;
    private const string OptionalSchemeResource = "GalForge.Wave2Schemes.json";
    private const string KeyParamName = "gyu_key";

    private static readonly Lazy<IReadOnlyDictionary<string, uint>> OptionalBuiltInKeys = new(LoadOptionalKeys);

    protected override bool HasProtection(string name, IBinarySource source)
        => source.Length >= 12 && source.ReadUInt32LE(8) == 0;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || source.Length < HeaderSize || !Magic(source, "GYU\x1a"u8))
        {
            return false;
        }

        ushort mode = source.ReadUInt16LE(6);
        if (mode is not (ModeRaw or ModeLzss or ModeBitstream))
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

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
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

        byte[] payload = Bytes(s, dataOffset, dataSize, c.Limits.MaxMemoryCacheBytes);
        uint effectiveKey = ResolveKey(key, name, c);
        if (effectiveKey != UnencryptedKey)
        {
            UnscrambleMt19937Legacy(payload, effectiveKey);
        }

        int stride = checked(((width * (bpp / 8)) + 3) & ~3);
        int rawSize = Size(checked((long)stride * height), c.Limits.MaxDecodedImageBytes);

        byte[] pixels = mode switch
        {
            ModeRaw => DecodeRaw(payload, rawSize),
            ModeLzss => DecodeLzss(payload, rawSize, c.CancellationToken),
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
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba, metadata: metadata)], metadata));
    }

    private uint ResolveKey(uint headerKey, string virtualName, OperationContext context)
    {
        if (headerKey != 0)
        {
            return headerKey;
        }

        string? supplied = Key(context, KeyParamName);
        if (supplied is not null)
        {
            return ParseKeyValue(supplied);
        }

        if (TryLookupOptionalKey(virtualName, out uint builtInKey))
        {
            return builtInKey;
        }

        throw ProtectedVariant(
            missing: true,
            "GYU header key is zero; supply gyu_key (uint32 decimal or 0x hex) to unscramble this image.",
            KeyParamName);
    }

    private static uint ParseKeyValue(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.Parse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return uint.Parse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    private static bool TryLookupOptionalKey(string virtualName, out uint key)
    {
        var map = OptionalBuiltInKeys.Value;
        string fileName = Path.GetFileName(virtualName);
        if (map.TryGetValue(fileName, out key) || map.TryGetValue(virtualName, out key))
        {
            return true;
        }

        key = 0;
        return false;
    }

    private static IReadOnlyDictionary<string, uint> LoadOptionalKeys()
    {
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using Stream? stream = typeof(RetouchGyuImageDecoder).Assembly
                .GetManifestResourceStream(OptionalSchemeResource);
            if (stream is null)
            {
                return map;
            }

            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return map;
            }

            if (doc.RootElement.TryGetProperty("gyuKeys", out var section) &&
                section.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in section.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetUInt32(out uint num))
                    {
                        map[prop.Name] = num;
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.String &&
                             prop.Value.GetString() is { Length: > 0 } str)
                    {
                        try
                        {
                            map[prop.Name] = ParseKeyValue(str);
                        }
                        catch (FormatException)
                        {
                        }
                        catch (OverflowException)
                        {
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // Optional scheme table must never break decoding of self-keyed or unencrypted GYU images.
        }

        return map;
    }

    private static byte[] DecodeRaw(byte[] payload, int rawSize)
    {
        Require(payload.Length == rawSize, "Raw GYU payload size does not match expected bitmap size.");
        return payload;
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

        var mt = new Mt19937Legacy(seed);
        uint n = (uint)buffer.Length;
        for (int k = 0; k < 10; k++)
        {
            int a = (int)(mt.NextUInt32() % n);
            int b = (int)(mt.NextUInt32() % n);
            (buffer[a], buffer[b]) = (buffer[b], buffer[a]);
        }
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
