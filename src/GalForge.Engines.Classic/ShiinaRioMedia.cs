namespace GalForge.Engines.Classic;

/// <summary>
/// ShiinaRio S25 multi-frame image format ("S25\0" header, frame offset table, per-frame
/// dimensions/offset/incremental flag, row offset table and 16-bit chunk-coded pixel rows).
/// Reference: GARbro / GARbro-Mod (MIT) ArcFormats/ShiinaRio/ImageS25.cs and ArcS25.cs.
/// </summary>
public sealed class ShiinaRioS25ImageDecoder()
    : ClassicImage("image.shiinario.s25", "ShiinaRio S25 Image", "ShiinaRio", ".s25")
{
    private const int FrameHeaderSize = 0x14;
    private const int MaxFrames = 0xFFFFF;
    private const uint IncrementalFlag = 0x80000000u;

    private readonly record struct FrameHeader(
        uint Width,
        uint Height,
        int OffsetX,
        int OffsetY,
        bool Incremental,
        uint RowsBase);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("S25\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x20 || !Magic(s, "S25\0"u8))
            return false;

        uint count = s.ReadUInt32LE(4);
        if (count == 0 || count > MaxFrames || 8L + (long)count * 4L > s.Length)
            return false;

        for (uint i = 0; i < count; i++)
        {
            uint offset = s.ReadUInt32LE(8 + i * 4L);
            if (offset == 0)
                continue;
            if (!TryReadFrameHeader(s, offset, limits, out FrameHeader header, out _))
                continue;
            long rowsEnd = checked((long)header.RowsBase + (long)header.Height * 4L);
            if (rowsEnd > s.Length)
                continue;
            uint firstRow = s.ReadUInt32LE(header.RowsBase);
            if (firstRow == 0 || firstRow + 2L > s.Length)
                continue;
            return true;
        }
        return false;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        uint count = s.ReadUInt32LE(4);
        Require(count > 0 && count <= MaxFrames && 8L + (long)count * 4L <= s.Length,
            "Invalid S25 frame table.");

        var headers = new List<FrameHeader>();
        for (uint i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint offset = s.ReadUInt32LE(8 + i * 4L);
            if (offset == 0)
                continue;
            if (offset < 8 || (long)offset + FrameHeaderSize > s.Length)
                continue;
            uint width = s.ReadUInt32LE(offset);
            uint height = s.ReadUInt32LE(offset + 4);
            if (width == 0 || height == 0)
                continue;
            if (!TryReadFrameHeader(s, offset, c.Limits, out FrameHeader header, out string? error))
                throw new InvalidDataException(error ?? "Invalid S25 frame header.");
            long rowsEnd = checked((long)header.RowsBase + (long)header.Height * 4L);
            Require(rowsEnd <= s.Length, "S25 row table is outside the file.");
            headers.Add(header);
        }
        Require(headers.Count > 0, "S25 image has no frames.");

        long canvasWidth = 0, canvasHeight = 0;
        foreach (FrameHeader header in headers)
        {
            long right = (long)header.OffsetX + header.Width;
            long bottom = (long)header.OffsetY + header.Height;
            canvasWidth = Math.Max(canvasWidth, Math.Max(header.Width, right));
            canvasHeight = Math.Max(canvasHeight, Math.Max(header.Height, bottom));
        }
        Require(canvasWidth > 0 && canvasHeight > 0 &&
                canvasWidth <= c.Limits.MaxImageDimension && canvasHeight <= c.Limits.MaxImageDimension,
            "S25 canvas dimensions are outside the configured limit.");
        int canvasW = (int)canvasWidth, canvasH = (int)canvasHeight;

        Dictionary<uint, int>? rowReferenceCounts = null;
        if (headers.Any(static h => h.Incremental))
            rowReferenceCounts = BuildRowReferenceCounts(s, headers);

        var images = new List<DecodedImage>(headers.Count);
        long used = 0;
        for (int frameIndex = 0; frameIndex < headers.Count; frameIndex++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            FrameHeader header = headers[frameIndex];
            int size = Pixels((int)header.Width, (int)header.Height, c.Limits, used);
            used += size;
            byte[] pixels = new byte[size];
            if (header.Incremental)
                DecodeIncrementalFrame(s, header, rowReferenceCounts!, pixels, c);
            else
                DecodePlainFrame(s, header, pixels, c);
            images.Add(new DecodedImage((int)header.Width, (int)header.Height, pixels)
            {
                Name = $"frame-{frameIndex}",
                OffsetX = header.OffsetX,
                OffsetY = header.OffsetY,
                CanvasWidth = canvasW,
                CanvasHeight = canvasH
            });
        }

        return ValueTask.FromResult(new DecodedImageSet(images)
        {
            CanvasWidth = canvasW,
            CanvasHeight = canvasH
        });
    }

    private static bool TryReadFrameHeader(
        IBinarySource s, uint offset, ResourceLimits limits, out FrameHeader header, out string? error)
    {
        header = default;
        error = null;
        if (offset < 8 || (long)offset + FrameHeaderSize > s.Length)
        {
            error = "S25 frame header is outside the file.";
            return false;
        }
        uint width = s.ReadUInt32LE(offset);
        uint height = s.ReadUInt32LE(offset + 4);
        if (width == 0 || height == 0 ||
            width > limits.MaxImageDimension || height > limits.MaxImageDimension ||
            (ulong)width * (ulong)height * 4UL > (ulong)limits.MaxDecodedImageBytes)
        {
            error = "S25 frame dimensions are invalid.";
            return false;
        }
        int offsetX = s.ReadInt32LE(offset + 8);
        int offsetY = s.ReadInt32LE(offset + 12);
        uint flags = s.ReadUInt32LE(offset + 16);
        header = new FrameHeader(width, height, offsetX, offsetY,
            (flags & IncrementalFlag) != 0, checked(offset + FrameHeaderSize));
        return true;
    }

    private static Dictionary<uint, int> BuildRowReferenceCounts(
        IBinarySource s, List<FrameHeader> headers)
    {
        var counts = new Dictionary<uint, int>();
        foreach (FrameHeader header in headers)
        {
            for (uint y = 0; y < header.Height; y++)
            {
                uint rowOffset = s.ReadUInt32LE(header.RowsBase + y * 4L);
                counts[rowOffset] = counts.TryGetValue(rowOffset, out int current) ? current + 1 : 1;
            }
        }
        return counts;
    }

    private static void DecodePlainFrame(
        IBinarySource s, FrameHeader header, byte[] pixels, OperationContext c)
    {
        for (uint y = 0; y < header.Height; y++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint rowOffset = s.ReadUInt32LE(header.RowsBase + y * 4L);
            if (rowOffset == 0)
                continue;
            (long dataOffset, int rowLength) = ReadRowRange(s, rowOffset, oddAligned: (rowOffset & 1) != 0);
            byte[] line = Bytes(s, dataOffset, rowLength, c.Limits.MaxMemoryCacheBytes);
            int rowStart = checked((int)y * (int)header.Width * 4);
            UnpackLine(line, pixels, rowStart, (int)header.Width);
        }
    }

    private static void DecodeIncrementalFrame(
        IBinarySource s,
        FrameHeader header,
        Dictionary<uint, int> rowReferenceCounts,
        byte[] pixels,
        OperationContext c)
    {
        var cache = new Dictionary<uint, byte[]>();
        for (uint y = 0; y < header.Height; y++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint rowOffset = s.ReadUInt32LE(header.RowsBase + y * 4L);
            if (rowOffset == 0)
                continue;
            if (!cache.TryGetValue(rowOffset, out byte[]? line))
            {
                int repeat = rowReferenceCounts.TryGetValue(rowOffset, out int count) ? count : 1;
                line = ReadIncrementalLine(s, rowOffset, repeat, (int)header.Width, c);
                cache[rowOffset] = line;
            }
            int rowStart = checked((int)y * (int)header.Width * 4);
            UnpackLine(line, pixels, rowStart, (int)header.Width);
        }
    }

    private static (long DataOffset, int Length) ReadRowRange(
        IBinarySource s, uint rowOffset, bool oddAligned)
    {
        Bounds(rowOffset, 2, s.Length);
        int rowLength = s.ReadUInt16LE(rowOffset);
        long dataOffset = rowOffset + 2L;
        if (oddAligned)
        {
            dataOffset++;
            rowLength--;
        }
        Require(rowLength >= 0 && dataOffset + rowLength <= s.Length, "S25 row data is outside the file.");
        return (dataOffset, rowLength);
    }

    private static byte[] ReadIncrementalLine(
        IBinarySource s, uint rowOffset, int repeat, int width, OperationContext c)
    {
        (long dataOffset, int rowLength) = ReadRowRange(s, rowOffset, oddAligned: (rowOffset & 1) != 0);
        byte[] row = Bytes(s, dataOffset, rowLength, c.Limits.MaxMemoryCacheBytes);
        int pos = 0;
        for (int x = width; x > 0;)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if ((pos & 1) != 0)
                pos++;
            Require(pos + 2 <= row.Length, "S25 incremental row chunk is truncated.");
            int chunk = row[pos] | (row[pos + 1] << 8);
            pos += 2;
            int method = chunk >> 13;
            int skip = (chunk >> 11) & 3;
            pos += skip;
            int count = chunk & 0x7FF;
            if (count == 0)
            {
                Require(pos + 4 <= row.Length, "S25 incremental run length is truncated.");
                count = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(pos, 4));
                pos += 4;
            }
            if (count <= 0 || count > x)
                count = x;
            x -= count;
            switch (method)
            {
                case 2:
                    for (int run = 0; run < repeat; run++)
                    {
                        for (int i = 3; i < count * 3 && pos + i < row.Length; i++)
                            row[pos + i] = unchecked((byte)(row[pos + i] + row[pos + i - 3]));
                    }
                    pos += count * 3;
                    break;
                case 3:
                    pos += 3;
                    break;
                case 4:
                    for (int run = 0; run < repeat; run++)
                    {
                        for (int i = 4; i < count * 4 && pos + i < row.Length; i++)
                            row[pos + i] = unchecked((byte)(row[pos + i] + row[pos + i - 4]));
                    }
                    pos += count * 4;
                    break;
                case 5:
                    pos += 4;
                    break;
            }
        }
        return row;
    }

    private static int UnpackLine(ReadOnlySpan<byte> line, byte[] output, int dst, int width)
    {
        int pos = 0;
        for (int x = width; x > 0 && dst < output.Length && pos < line.Length;)
        {
            if ((pos & 1) != 0)
                pos++;
            if (pos + 2 > line.Length)
                break;
            int chunk = line[pos] | (line[pos + 1] << 8);
            pos += 2;
            int method = chunk >> 13;
            int skip = (chunk >> 11) & 3;
            pos += skip;
            int count = chunk & 0x7FF;
            if (count == 0)
            {
                Require(pos + 4 <= line.Length, "S25 run length is truncated.");
                count = BinaryPrimitives.ReadInt32LittleEndian(line.Slice(pos, 4));
                pos += 4;
            }
            if (count <= 0)
                count = x;
            if (count > x)
                count = x;
            x -= count;
            switch (method)
            {
                case 2:
                    for (int i = 0; i < count; i++)
                    {
                        Require(pos + 3 <= line.Length && dst + 4 <= output.Length, "S25 literal pixel is truncated.");
                        byte lb = line[pos++], lg = line[pos++], lr = line[pos++];
                        output[dst++] = lr;
                        output[dst++] = lg;
                        output[dst++] = lb;
                        output[dst++] = 0xFF;
                    }
                    break;
                case 3:
                    Require(pos + 3 <= line.Length, "S25 solid pixel is truncated.");
                    byte b = line[pos++], g = line[pos++], r = line[pos++];
                    Require(dst + count * 4 <= output.Length, "S25 solid run exceeds the row.");
                    for (int i = 0; i < count; i++)
                    {
                        output[dst++] = r;
                        output[dst++] = g;
                        output[dst++] = b;
                        output[dst++] = 0xFF;
                    }
                    break;
                case 4:
                    for (int i = 0; i < count; i++)
                    {
                        Require(pos + 4 <= line.Length && dst + 4 <= output.Length, "S25 RGBA pixel is truncated.");
                        byte a = line[pos++];
                        byte pb = line[pos++], pg = line[pos++], pr = line[pos++];
                        output[dst++] = pr;
                        output[dst++] = pg;
                        output[dst++] = pb;
                        output[dst++] = a;
                    }
                    break;
                case 5:
                    Require(pos + 4 <= line.Length && dst + count * 4 <= output.Length, "S25 solid RGBA run is truncated.");
                    byte sa = line[pos++], sb = line[pos++], sg = line[pos++], sr = line[pos++];
                    for (int i = 0; i < count; i++)
                    {
                        output[dst++] = sr;
                        output[dst++] = sg;
                        output[dst++] = sb;
                        output[dst++] = sa;
                    }
                    break;
                default:
                    dst = Math.Min(output.Length, checked(dst + count * 4));
                    break;
            }
        }
        return dst;
    }
}

/// <summary>
/// ShiinaRio "OGV" audio container: despite the extension it stores Ogg Vorbis audio.
/// Header: "OGV\0" + two u32 (original/data sizes) + "fmt " chunk (PCM format) + "data" chunk
/// whose payload begins with an Ogg stream (usually at 0x2C). Decodes to the raw Ogg stream.
/// Reference: GARbro / GARbro-Mod (MIT) ArcFormats/ShiinaRio/AudioOGV.cs.
/// </summary>
public sealed class ShiinaRioOgvAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.shiinario.ogv";
    public string DisplayName => "ShiinaRio OGV Audio (Ogg Vorbis)";
    public string EngineFamily => "ShiinaRio";
    public IReadOnlyList<string> KnownExtensions => [".ogv"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!TryLocatePayload(source, out long payloadOffset, out _, out _))
            return FormatProbeResult.NoMatch(FormatId);
        return new FormatProbeResult(
            FormatId,
            0.97,
            [$"ShiinaRio OGV wrapper (Ogg Vorbis payload at 0x{payloadOffset:X})"],
            VariantHint: $"payload:0x{payloadOffset:X}");
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!TryLocatePayload(source, out long payloadOffset, out int formatRate, out int formatChannels))
                throw new InvalidDataException("Invalid ShiinaRio OGV audio header.");

            long length = source.Length - payloadOffset;
            if (length < 4)
                throw new InvalidDataException("ShiinaRio OGV audio payload is truncated.");
            if (length > context.Limits.MaxMemoryCacheBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "ShiinaRio OGV audio exceeds the decode budget.");

            byte[] data = source.ReadBytesAt(payloadOffset, (int)length);
            if (!data.AsSpan(0, 4).SequenceEqual("OggS"u8))
                throw new InvalidDataException("ShiinaRio OGV audio does not contain an Ogg stream.");

            (int? vorbisRate, int? vorbisChannels) = TryReadVorbisIdentification(data);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(
                    data,
                    "ogg",
                    SampleRate: vorbisRate ?? formatRate,
                    Channels: vorbisChannels ?? formatChannels,
                    SuggestedExtension: ".ogg")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private static bool TryLocatePayload(
        IBinarySource s, out long payloadOffset, out int formatRate, out int formatChannels)
    {
        payloadOffset = 0;
        formatRate = 0;
        formatChannels = 0;
        try
        {
            if (s.Length < 0x20 || !Magic(s, "OGV\0"u8) || !Magic(s, "fmt "u8, 0x0C))
                return false;

            uint formatChunkSize = s.ReadUInt32LE(0x10);
            long formatBody = 0x14;
            long dataHeader = formatBody + formatChunkSize;
            if (formatChunkSize < 8 || formatChunkSize > 0x10000 || dataHeader + 8 > s.Length)
                return false;
            if (formatChunkSize >= 16 && formatBody + 16 <= s.Length)
            {
                int tag = s.ReadUInt16LE(formatBody);
                int channels = s.ReadUInt16LE(formatBody + 2);
                int rate = s.ReadInt32LE(formatBody + 4);
                if (tag is >= 1 and <= 0xFFFF && channels is >= 1 and <= 8 && rate is >= 8000 and <= 192000)
                {
                    formatChannels = channels;
                    formatRate = rate;
                }
            }
            if (!Magic(s, "data"u8, dataHeader))
                return false;
            long payload = dataHeader + 8;
            if (payload + 4 > s.Length || !Magic(s, "OggS"u8, payload))
                return false;
            payloadOffset = payload;
            return true;
        }
        catch (Exception ex) when (BadInput(ex) || ex is IOException)
        {
            return false;
        }
    }

    private static (int? Rate, int? Channels) TryReadVorbisIdentification(ReadOnlySpan<byte> ogg)
    {
        // Minimal Ogg page + Vorbis identification header parse: page_segments at byte 26,
        // payload at 27 + segments, followed by 0x01 'vorbis', version u32, channels u8, rate u32.
        if (ogg.Length < 28)
            return (null, null);
        int segments = ogg[26];
        int payload = 27 + segments;
        if (payload + 16 > ogg.Length)
            return (null, null);
        ReadOnlySpan<byte> header = ogg.Slice(payload);
        if (header[0] != 1 || !header.Slice(1, 6).SequenceEqual("vorbis"u8))
            return (null, null);
        int channels = header[11];
        int rate = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(12, 4));
        return (rate is >= 8000 and <= 192000 ? rate : null,
                channels is >= 1 and <= 8 ? channels : null);
    }
}
