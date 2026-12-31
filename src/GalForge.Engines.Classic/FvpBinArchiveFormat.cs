namespace GalForge.Engines.Classic;

/// <summary>
/// FAVORITE / FVP <c>.bin</c> archive reader.
/// Headerless layout: <c>uint32 count</c>, <c>uint32 namesSize</c>, <c>count * 12</c>-byte
/// <c>(nameOffset, dataOffset, size)</c> table, and CP932 NUL-terminated string table.
/// </summary>
public sealed class FvpBinArchiveFormat()
    : ClassicArchive("archive.fvp.bin", "FAVORITE / FVP BIN", "FAVORITE / FVP", ".bin")
{
    private const int HeaderSize = 8;
    private const int EntrySize = 12;
    private const int MaxProbeSamples = 32;
    private const int MaxProbeNameBytes = 512;
    private const int MaxEntryNameBytes = 1024;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        long probeRemaining = limits.MaxProbeBytes;
        if (!Extension(name) || probeRemaining < HeaderSize + 5 || s.Length < HeaderSize + EntrySize + 2)
        {
            return false;
        }

        if (!TryConsumeProbe(ref probeRemaining, HeaderSize))
        {
            return false;
        }

        uint count = s.ReadUInt32LE(0);
        uint namesSize = s.ReadUInt32LE(4);
        if (count == 0 || count > limits.MaxEntryCount || namesSize < 2 || namesSize > limits.MaxIndexBytes)
        {
            return false;
        }

        long indexBytes = count * (long)EntrySize;
        if (indexBytes > limits.MaxIndexBytes)
        {
            return false;
        }

        long namesStart;
        long dataStart;
        try
        {
            if (checked(indexBytes + namesSize) > limits.MaxIndexBytes)
            {
                return false;
            }

            namesStart = checked(HeaderSize + indexBytes);
            dataStart = checked(namesStart + namesSize);
        }
        catch (OverflowException)
        {
            return false;
        }

        if (dataStart > s.Length)
        {
            return false;
        }

        if (!TryConsumeProbe(ref probeRemaining, 5))
        {
            return false;
        }

        // Across real FVP archives, entry[0].offset equals dataStart (entry[0].nameOffset may be non-zero).
        uint firstOffset = s.ReadUInt32LE(HeaderSize + 4);
        if (firstOffset != dataStart)
        {
            return false;
        }

        // The CP932 string table always ends with a NUL terminator.
        if (s.ReadUInt8(dataStart - 1) != 0)
        {
            return false;
        }

        int headSamples = (int)Math.Min(count, MaxProbeSamples / 2);
        int tailStart = (int)Math.Max(headSamples, count - (MaxProbeSamples - headSamples));

        for (int i = 0; i < headSamples; i++)
        {
            if (!ValidateProbeEntry(s, HeaderSize + i * (long)EntrySize, namesStart, namesSize, dataStart, ref probeRemaining))
            {
                return false;
            }
        }

        for (int i = tailStart; i < count; i++)
        {
            if (!ValidateProbeEntry(s, HeaderSize + i * (long)EntrySize, namesStart, namesSize, dataStart, ref probeRemaining))
            {
                return false;
            }
        }

        return true;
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

    private static bool ValidateProbeEntry(
        IBinarySource s,
        long entryPos,
        long namesStart,
        uint namesSize,
        long dataStart,
        ref long probeRemaining)
    {
        if (!TryConsumeProbe(ref probeRemaining, EntrySize))
        {
            return false;
        }

        Span<byte> entryBuf = stackalloc byte[EntrySize];
        s.ReadExactlyAt(entryPos, entryBuf);
        uint nameOff = U32(entryBuf, 0);
        uint offset = U32(entryBuf, 4);
        uint size = U32(entryBuf, 8);
        if (nameOff >= namesSize || offset < dataStart)
        {
            return false;
        }

        if (checked((long)offset + size) > s.Length)
        {
            return false;
        }

        int maxRead = (int)Math.Min(Math.Min(namesSize - nameOff, MaxProbeNameBytes), probeRemaining);
        if (maxRead <= 0)
        {
            return false;
        }

        probeRemaining -= maxRead;
        Span<byte> buf = maxRead <= 512 ? stackalloc byte[maxRead] : new byte[maxRead];
        s.ReadExactlyAt(namesStart + nameOff, buf);
        int nul = buf.IndexOf((byte)0);
        if (nul <= 0)
        {
            return false;
        }

        string entryName;
        try
        {
            entryName = Sjis.GetString(buf[..nul]);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        return entryName.Length > 0 && !HasControlChars(entryName);
    }

    private static bool HasControlChars(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(0), c.Limits.MaxEntryCount);
        Require(count > 0, "Empty FVP BIN archive.");
        int namesSize = Size(s.ReadUInt32LE(4), c.Limits.MaxIndexBytes);
        long indexBytes = checked((long)count * EntrySize);
        Size(checked(indexBytes + namesSize), c.Limits.MaxIndexBytes);

        long namesStart = checked(HeaderSize + indexBytes);
        long dataStart = checked(namesStart + namesSize);
        Bounds(0, dataStart, s.Length);

        byte[] table = Bytes(s, HeaderSize, indexBytes, c.Limits.MaxIndexBytes);
        byte[] names = Bytes(s, namesStart, namesSize, c.Limits.MaxIndexBytes);
        long metadataBytes = 0;
        var nameCache = new Dictionary<uint, (string Name, int ByteLength)>();

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            uint nameOff = U32(table, pos);
            uint offset = U32(table, pos + 4);
            uint size = U32(table, pos + 8);

            Require(nameOff < (uint)names.Length, "FVP name offset out of range.");
            string entryName;
            if (nameCache.TryGetValue(nameOff, out var cached))
            {
                ChargeMetadata(ref metadataBytes, cached.ByteLength, c.Limits.MaxMetadataBytes);
                entryName = cached.Name;
            }
            else
            {
                ReadOnlySpan<byte> tail = names.AsSpan((int)nameOff);
                int scanLen = Math.Min(tail.Length, MaxEntryNameBytes + 1);
                int nul = tail[..scanLen].IndexOf((byte)0);
                if (nul < 0)
                {
                    if (tail.Length > MaxEntryNameBytes)
                    {
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "FVP entry name exceeds maximum length.");
                    }

                    throw new InvalidDataException("FVP entry name is unterminated.");
                }

                Require(nul > 0, "FVP entry name is empty.");
                ChargeMetadata(ref metadataBytes, nul, c.Limits.MaxMetadataBytes);

                entryName = Sjis.GetString(tail[..nul]);
                Require(entryName.Length > 0 && !HasControlChars(entryName), "Invalid characters in FVP entry name.");
                nameCache[nameOff] = (entryName, nul);
            }

            Require(offset >= dataStart, "FVP entry offset overlaps index table.");
            Bounds(offset, size, s.Length);

            yield return new Item(entryName, offset, size);
        }
    }

    private static void ChargeMetadata(ref long used, long bytes, long limit)
    {
        long next = checked(used + bytes);
        if (next > limit)
        {
            throw new FormatFailure(
                DiagnosticCode.ResourceLimitExceeded,
                $"Metadata size {next} exceeds the configured limit {limit}.");
        }

        used = next;
    }
}

/// <summary>
/// Clean-room decoder for FAVORITE / FVP <c>hzc1</c> + zlib-compressed <c>NVSG</c> images (types 0–4).
/// Matches purely on header magic so extensionless files inside <c>graph/</c> are detected and decoded.
/// Outputs straight-alpha RGBA8888 pixels.
/// </summary>
public sealed class FvpHzcImageDecoder()
    : ClassicImage("image.fvp.hzc", "FAVORITE / FVP HZC/NVSG Image", "FAVORITE / FVP", ".hzc", ".nvsg")
{
    private const int HzcHeaderSize = 12;
    private const int MinNvsgHeaderSize = 32;
    private const int MaxNvsgHeaderSize = 4096;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("hzc1"u8);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < HzcHeaderSize + MinNvsgHeaderSize || !Magic(source, "hzc1"u8))
        {
            return false;
        }

        uint unpackedLen = source.ReadUInt32LE(4);
        uint nvsgHeaderLen = source.ReadUInt32LE(8);
        if (unpackedLen == 0 || nvsgHeaderLen < MinNvsgHeaderSize || nvsgHeaderLen > MaxNvsgHeaderSize)
        {
            return false;
        }

        long payloadStart = HzcHeaderSize + (long)nvsgHeaderLen;
        if (payloadStart > source.Length || !Magic(source, "NVSG"u8, HzcHeaderSize))
        {
            return false;
        }

        ushort type = source.ReadUInt16LE(HzcHeaderSize + 6);
        ushort width = source.ReadUInt16LE(HzcHeaderSize + 8);
        ushort height = source.ReadUInt16LE(HzcHeaderSize + 10);
        return type <= 4 && width > 0 && height > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        uint unpackedLen = s.ReadUInt32LE(4);
        int nvsgHeaderLen = Size(s.ReadUInt32LE(8), MaxNvsgHeaderSize);
        Require(nvsgHeaderLen >= MinNvsgHeaderSize, "Invalid NVSG header length.");

        long payloadOffset = HzcHeaderSize + (long)nvsgHeaderLen;
        Require(payloadOffset < s.Length, "Truncated HZC/NVSG payload.");

        byte[] nvsg = Bytes(s, HzcHeaderSize, nvsgHeaderLen, MaxNvsgHeaderSize);
        Require(nvsg.AsSpan(0, 4).SequenceEqual("NVSG"u8), "Missing NVSG signature.");

        int version = U16(nvsg, 4);
        int type = U16(nvsg, 6);
        int width = U16(nvsg, 8);
        int height = U16(nvsg, 10);
        int offsetX = BinaryPrimitives.ReadInt16LittleEndian(nvsg.AsSpan(12));
        int offsetY = BinaryPrimitives.ReadInt16LittleEndian(nvsg.AsSpan(14));
        uint rawFrameCount = U32(nvsg, 20);

        int frameCount = 1;
        int bytesPerPixel;
        switch (type)
        {
            case 0:
                bytesPerPixel = 3;
                break;
            case 1:
                bytesPerPixel = 4;
                break;
            case 2:
                bytesPerPixel = 4;
                frameCount = rawFrameCount == 0 ? 1 : Size(rawFrameCount, c.Limits.MaxEntryCount);
                break;
            case 3:
            case 4:
                bytesPerPixel = 1;
                break;
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported NVSG image type {type}.");
        }

        long pixelCount = checked((long)width * height);
        long totalUsedBytes = 0;
        for (int f = 0; f < frameCount; f++)
        {
            int frameRgbaBytes = Pixels(width, height, c.Limits, totalUsedBytes);
            totalUsedBytes = checked(totalUsedBytes + frameRgbaBytes);
        }

        long expectedUnpacked = checked(pixelCount * bytesPerPixel * frameCount);
        // NVSG/HZC streams in several FAVORITE releases carry a few zero padding bytes
        // after the pixel planes (commonly 2 bytes). Keep a tight bound, but accept that
        // alignment padding instead of rejecting otherwise valid images.
        long padding = unpackedLen - expectedUnpacked;
        Require(padding is >= 0 and <= 16, "HZC unpacked size does not match NVSG dimensions and type.");

        byte[] packed = Bytes(s, payloadOffset, s.Length - payloadOffset, c.Limits.MaxMemoryCacheBytes);
        byte[] raw = Inflate(packed, unpackedLen, c.Limits.MaxDecodedImageBytes);

        var metadata = new Dictionary<string, string>
        {
            ["nvsg.type"] = type.ToString(),
            ["nvsg.version"] = $"0x{version:X}",
            ["nvsg.frameCount"] = frameCount.ToString()
        };

        var images = new List<DecodedImage>(frameCount);
        int singleFrameRgba = checked((int)(pixelCount * 4));
        int singleFrameRaw = checked((int)(pixelCount * bytesPerPixel));

        for (int f = 0; f < frameCount; f++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] rgba = new byte[singleFrameRgba];
            ReadOnlySpan<byte> src = raw.AsSpan(f * singleFrameRaw, singleFrameRaw);
            Span<byte> dst = rgba;

            switch (type)
            {
                case 0:
                    for (int i = 0; i < pixelCount; i++)
                    {
                        Bgra(src.Slice(i * 3, 3), dst.Slice(i * 4, 4), 3);
                    }
                    break;
                case 1:
                case 2:
                    for (int i = 0; i < pixelCount; i++)
                    {
                        Bgra(src.Slice(i * 4, 4), dst.Slice(i * 4, 4), 4);
                    }
                    break;
                case 3:
                    for (int i = 0; i < pixelCount; i++)
                    {
                        byte v = src[i];
                        int o = i * 4;
                        dst[o] = v;
                        dst[o + 1] = v;
                        dst[o + 2] = v;
                        dst[o + 3] = 255;
                    }
                    break;
                case 4:
                    for (int i = 0; i < pixelCount; i++)
                    {
                        byte v = src[i] == 0 ? (byte)0 : (byte)255;
                        int o = i * 4;
                        dst[o] = v;
                        dst[o + 1] = v;
                        dst[o + 2] = v;
                        dst[o + 3] = 255;
                    }
                    break;
            }

            images.Add(new DecodedImage(width, height, rgba, metadata: metadata)
            {
                OffsetX = offsetX,
                OffsetY = offsetY
            });
        }

        return ValueTask.FromResult(new DecodedImageSet(images, metadata));
    }
}
