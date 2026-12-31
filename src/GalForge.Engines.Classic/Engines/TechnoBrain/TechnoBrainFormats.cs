// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// TechnoBrain IPQ animation archive (STRUCTURAL: RIFF / 'IPQ fmt ')
public sealed class TechnoBrainIpqArchiveFormat()
    : ClassicArchive("archive.technobrain.ipq", "TechnoBrain IPQ", "TechnoBrain", ".ipq")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("RIFF"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x38 || l.MaxProbeBytes < 0x14) return false;
        if (!Magic(s, "RIFF"u8) || !Magic(s, "IPQ fmt "u8, 8)) return false;
        if (!Wave7Batch1Helper.TryReadIpfHeader(s, l, out string fmt, out _, out _, out _, out _, out _, out _, out long dataOff))
            return false;
        if (fmt != "IPQ fmt " || dataOff + 12 > s.Length) return false;
        if (!Magic(s, "anim"u8, dataOff)) return false;
        int count = s.ReadInt32LE(dataOff + 8);
        return count > 0 && count <= l.MaxEntryCount && dataOff + 12L + count * 4L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(Wave7Batch1Helper.TryReadIpfHeader(s, c.Limits, out string fmt, out bool hasPal, out _, out _,
            out int fmtSize, out long palOffset, out int palSize, out long dataOffset) && fmt == "IPQ fmt ",
            "Invalid IPQ header.");
        Require(Magic(s, "anim"u8, dataOffset), "Missing IPQ 'anim' section.");
        int count = Size(s.ReadInt32LE(dataOffset + 8), c.Limits.MaxEntryCount);
        Bounds(dataOffset + 12, Size(count * 4L, c.Limits.MaxIndexBytes), s.Length);

        byte[] headerPrefix = Bytes(s, 0, dataOffset, c.Limits.MaxMetadataBytes, c.CancellationToken);
        // Rewrite standalone frame header as "IPF fmt " with hasBitmap = 1.
        byte[] ipfPrefix = (byte[])headerPrefix.Clone();
        "IPF fmt "u8.CopyTo(ipfPrefix.AsSpan(8, 8));
        BinaryPrimitives.WriteInt32LittleEndian(ipfPrefix.AsSpan(0x28, 4), 1);

        var offsets = new uint[count];
        for (int i = 0; i < count; i++)
            offsets[i] = s.ReadUInt32LE(dataOffset + 12L + i * 4L);

        string baseName = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        var items = new List<Item>(count);
        long lastOffset = s.Length;
        var sizes = new long[count];
        for (int i = count - 1; i >= 0; i--)
        {
            Require(offsets[i] >= dataOffset + 12L + count * 4L && offsets[i] < lastOffset && Magic(s, "bmp "u8, offsets[i]), "Invalid IPQ frame offset ordering.");
            sizes[i] = lastOffset - offsets[i];
            lastOffset = offsets[i];
        }

        for (int i = 0; i < count; i++)
        {
            long frameOff = offsets[i];
            long frameSize = sizes[i];
            Bounds(frameOff, frameSize, s.Length);
            long unpacked = checked(ipfPrefix.Length + frameSize);
            items.Add(new Item($"{baseName}#{i:D3}.ipf", frameOff, frameSize, unpacked, ctx =>
            {
                int total = Size(unpacked, Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes));
                byte[] ipf = new byte[total];
                ipfPrefix.CopyTo(ipf.AsSpan(0));
                BinaryPrimitives.WriteUInt32LittleEndian(ipf.AsSpan(4, 4), checked((uint)(total - 8)));
                byte[] bmp = Bytes(s, frameOff, frameSize, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                bmp.CopyTo(ipf.AsSpan(ipfPrefix.Length));
                return ipf;
            }));
        }
        return items;
    }
}

// TechnoBrain IPF image (STRUCTURAL: RIFF / 'IPF fmt ')
public sealed class TechnoBrainIpfImageDecoder()
    : ClassicImage("image.technobrain.ipf", "TechnoBrain IPF", "TechnoBrain", ".ipf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Wave7Batch1Helper.TryReadIpfHeader(s, l, out string fmt, out _, out bool hasBmp, out _, out _, out _, out _, out long dataOff))
            return false;
        if (fmt != "IPF fmt " || !hasBmp) return false;
        return Wave7Batch1Helper.TryReadIpfBmpInfo(s, dataOff, l, out _, out _, out _, out _, out _, out _, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(Wave7Batch1Helper.TryReadIpfHeader(s, c.Limits, out string fmt, out bool hasPal, out bool hasBmp,
            out _, out _, out long palOffset, out int palSize, out long dataOffset) && fmt == "IPF fmt " && hasBmp,
            "Invalid IPF header.");
        Require(Wave7Batch1Helper.TryReadIpfBmpInfo(s, dataOffset, c.Limits, out int w, out int h,
            out int ox, out int oy, out bool isCompressed, out long bmpOffset, out _),
            "Invalid IPF 'bmp ' section.");
        Pixels(w, h, c.Limits);

        byte[]? paletteBgrx = null;
        if (hasPal)
        {
            byte[] mask = Bytes(s, palOffset + 4, 0x20, c.Limits.MaxMetadataBytes, c.CancellationToken);
            byte[] palData = Bytes(s, palOffset + 0x24, palSize - 0x24, c.Limits.MaxMetadataBytes, c.CancellationToken);
            paletteBgrx = new byte[0x400];
            int src = 0;
            const int minIdx = 0x0A, maxIdx = 0xF6;
            for (int i = 0; i < 0x20; i++)
            {
                byte bits = mask[i];
                for (int j = 0; j < 8; j++)
                {
                    int dst = (i << 3) + j;
                    if (dst >= minIdx && (bits & 0x80) != 0)
                    {
                        Require(src + 3 <= palData.Length, "Truncated IPF palette data.");
                        if (dst <= maxIdx)
                        {
                            int p = dst * 4;
                            paletteBgrx[p] = palData[src + 2];     // B
                            paletteBgrx[p + 1] = palData[src + 1]; // G
                            paletteBgrx[p + 2] = palData[src];     // R
                            paletteBgrx[p + 3] = 255;
                        }
                        src += 3;
                    }
                    bits <<= 1;
                }
            }
        }

        int total = checked(w * h);
        byte[] indices;
        if (isCompressed)
        {
            byte[] comp = Bytes(s, bmpOffset, s.Length - bmpOffset, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            indices = UnpackIpf12(comp, total, c.CancellationToken);
        }
        else
        {
            indices = Bytes(s, bmpOffset, total, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }

        byte[] rgba = hasPal
            ? ClassicWave4Helper.Indexed8ToRgba(indices, paletteBgrx!, w, h, w)
            : ClassicWave4Helper.Gray8ToRgba(indices, w, h, w);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
    }

    private static byte[] UnpackIpf12(byte[] comp, int outLen, CancellationToken ct)
    {
        byte[] output = new byte[outLen];
        int src = 0, dst = 0;
        while (dst < outLen)
        {
            Require(src < comp.Length, "Truncated IPF pixel stream.");
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte ctl = comp[src++];
            if (ctl == 0x0F)
                break;
            if (ctl == 0x0E)
            {
                output[dst++] = ctl;
            }
            else if (ctl < 0x10)
            {
                Require(src + 2 <= comp.Length, "Truncated IPF RLE token.");
                int count = ((ctl << 8) | comp[src++]) + 1;
                byte val = comp[src++];
                Require((long)dst + count <= outLen, "IPF RLE overflows image buffer.");
                output.AsSpan(dst, count).Fill(val);
                dst += count;
            }
            else if (ctl < 0x20)
            {
                Require(src + 2 <= comp.Length, "Truncated IPF LZ token.");
                int offset = (((ctl - 0x10) << 8) | comp[src++]) + 1;
                int count = comp[src++] + 1;
                Require(dst - offset >= 0 && (long)dst + count <= outLen, "Invalid IPF LZ back-reference.");
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                output[dst++] = (byte)(ctl - 0x10);
            }
        }
        return output;
    }
}

// TechnoBrain IPH image (STRUCTURAL: RIFF / 'IPH ' / 'IPH\0')
public sealed class TechnoBrainIphImageDecoder()
    : ClassicImage("image.technobrain.iph", "TechnoBrain IPH", "TechnoBrain", ".iph")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("RIFF"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x58 || l.MaxProbeBytes < 0x54) return false;
        if (!Magic(s, "RIFF"u8)) return false;
        if (s.ReadInt32LE(4) != 0x38) return false;
        uint sig = s.ReadUInt32LE(8);
        if (sig is not (0x20485049u or 0x00485049u)) return false; // 'IPH ' or 'IPH\0'
        if (!Magic(s, "fmt "u8, 12)) return false;
        if (!Magic(s, "bmp "u8, 0x38)) return false;
        int w = s.ReadUInt16LE(0x40);
        int h = s.ReadUInt16LE(0x42);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt16LE(0x40), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt16LE(0x42), c.Limits.MaxImageDimension);
        int bpp = s.ReadUInt16LE(0x50);
        bool isCompressed = s.ReadInt16LE(0x52) != 0;
        Pixels(w, h, c.Limits);
        if (bpp != 16)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported IPH color depth {bpp}.");

        int stride = checked(w * 2);
        int outLen = checked(stride * h);
        byte[] output = new byte[outLen];

        if (!isCompressed)
        {
            byte[] raw = Bytes(s, 0x58, outLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            raw.CopyTo(output.AsSpan());
        }
        else
        {
            byte[] comp = Bytes(s, 0x58, s.Length - 0x58, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            UnpackIph(comp, output, w, h, stride, c.CancellationToken);
        }

        byte[] rgba = Wave7Batch1Helper.Bgr555ToRgba(output, w, h, stride);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static void UnpackIph(byte[] input, byte[] output, int width, int height, int stride, CancellationToken ct)
    {
        int src = 0;
        byte[] extraLine = new byte[Math.Max(stride, (width + 5) / 6 + 1)];
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int row = y * stride;
            Require(src < input.Length, "Truncated IPH scanline control.");
            byte ctl = input[src++];
            if (ctl != 0)
            {
                int dst = row;
                int pixel = 0;
                while (dst < output.Length)
                {
                    Require(src < input.Length, "Truncated IPH pixel stream.");
                    ctl = input[src++];
                    if (ctl == 0xFF) break;
                    if (ctl == 0xFE)
                    {
                        Require(src + 3 <= input.Length, "Truncated IPH RLE token.");
                        int count = input[src++] + 1;
                        pixel = U16(input, src);
                        src += 2;
                        Require((long)dst + count * 2L <= output.Length, "IPH RLE overflows buffer.");
                        for (int j = 0; j < count; j++)
                        {
                            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(dst, 2), (ushort)pixel);
                            dst += 2;
                        }
                    }
                    else if (ctl < 0x80)
                    {
                        Require(src < input.Length && dst + 2 <= output.Length, "Truncated IPH literal pixel.");
                        byte lo = input[src++];
                        output[dst++] = lo;
                        output[dst++] = ctl;
                        pixel = (ctl << 8) | lo;
                    }
                    else
                    {
                        Require(dst + 2 <= output.Length, "IPH delta overflows buffer.");
                        int code = ctl & 0x7F;
                        int r = (pixel & 0x7C00) >> 10;
                        int g = (pixel & 0x03E0) >> 5;
                        int b = pixel & 0x1F;
                        pixel = (b + code / 25 % 5 - 2)
                              | ((g + code / 5 % 5 - 2) << 5)
                              | ((r + code % 5 - 2) << 10);
                        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(dst, 2), (ushort)pixel);
                        dst += 2;
                    }
                }
            }
            else
            {
                Require(src + stride + 1 <= input.Length, "Truncated IPH raw scanline.");
                input.AsSpan(src, stride).CopyTo(output.AsSpan(row, stride));
                src += stride + 1;
            }

            Require(src < input.Length, "Truncated IPH extra line control.");
            ctl = input[src++];
            if (ctl != 0)
            {
                int dst = 0;
                while (true)
                {
                    Require(src < input.Length, "Truncated IPH extra line stream.");
                    ctl = input[src++];
                    if (ctl == 0xFF) break;
                    if (ctl >= 0x80)
                    {
                        byte b = (byte)(ctl & 0x7F);
                        Require(src < input.Length, "Truncated IPH extra RLE.");
                        int count = input[src++] + 1;
                        Require(dst + count <= extraLine.Length, "IPH extra line overflow.");
                        extraLine.AsSpan(dst, count).Fill(b);
                        dst += count;
                    }
                    else
                    {
                        Require(dst < extraLine.Length, "IPH extra line overflow.");
                        extraLine[dst++] = ctl;
                    }
                }
                int outIdx = row + 1;
                for (int i = 0; i < width; i++)
                {
                    int bits = extraLine[i / 6];
                    if (((32 >> (i % 6)) & bits) != 0)
                        output[outIdx] |= 0x80;
                    outIdx += 2;
                }
            }
            else
            {
                Require(src < input.Length, "Truncated IPH extra terminator.");
                src++;
            }
        }
    }
}

// TechnoBrain WAPE compressed audio (STRUCTURAL: RIFF / 'WAPEfmt ')
public sealed class TechnoBrainWapeAudioDecoder : IAudioDecoder
{
    private static readonly byte[] MaskTable = [1, 2, 4, 8, 0x10, 0x20, 0x40, 0x80];

    public string FormatId => "audio.technobrain.wape";
    public string DisplayName => "TechnoBrain WAPE Audio";
    public string EngineFamily => "TechnoBrain";
    public IReadOnlyList<string> KnownExtensions => [".wav"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 0x30 || limits.MaxProbeBytes < 0x2C)
                return FormatProbeResult.NoMatch(FormatId);
            byte[] h = source.ReadBytesAt(0, 0x2C);
            if (!h.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
                !h.AsSpan(8, 8).SequenceEqual("WAPEfmt "u8) ||
                !h.AsSpan(0x24, 4).SequenceEqual("data"u8))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["TechnoBrain WAPE audio"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!Probe(virtualName, source, context.Limits).IsMatch)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid WAPE header.", virtualName);
            byte[] h = new byte[0x30];
            await source.ReadExactlyAtAsync(0, h, context.CancellationToken).ConfigureAwait(false);
            int pcmSize = Size(I32(h, 0x2C), Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes) - 44);
            int compLen = Size(source.Length - 0x30, context.Limits.MaxMemoryCacheBytes);
            byte[] comp = new byte[compLen];
            await source.ReadExactlyAtAsync(0x30, comp, context.CancellationToken).ConfigureAwait(false);

            byte[] pcm = DecodeWape(comp, pcmSize, context.CancellationToken);
            int wavLen = Size(checked(44L + pcm.Length), context.Limits.MaxExtractionBytes);
            byte[] wav = new byte[wavLen];
            "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(pcm.Length + 36)));
            "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16);
            h.AsSpan(0x14, 16).CopyTo(wav.AsSpan(20, 16));
            "data"u8.CopyTo(wav.AsSpan(36, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), checked((uint)pcm.Length));
            pcm.CopyTo(wav.AsSpan(44));
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", SuggestedExtension: ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }

    private static byte[] DecodeWape(byte[] input, int pcmSize, CancellationToken ct)
    {
        byte[] pcm = new byte[pcmSize];
        int src = 0, curBit = 0;
        byte curByte = 0;

        int GetBits(int count)
        {
            int v = 0;
            for (int i = 0; i < count; i++)
            {
                if (--curBit < 0)
                {
                    Require(src < input.Length, "Unexpected end of WAPE bitstream.");
                    curByte = input[src++];
                    curBit = 7;
                }
                if ((curByte & MaskTable[curBit]) != 0)
                    v |= MaskTable[7 - i];
            }
            return v;
        }

        int dst = 0;
        while (dst < pcmSize)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (GetBits(1) == 0)
            {
                pcm[dst++] = (byte)GetBits(7);
            }
            else if (GetBits(1) == 0)
            {
                Require(dst > 0, "Invalid WAPE delta at start of stream.");
                int code = GetBits(2);
                int sample = code switch
                {
                    0xC0 => pcm[dst - 1] + 4,
                    0x80 => pcm[dst - 1] + 2,
                    0x40 => pcm[dst - 1] - 2,
                    _ => pcm[dst - 1] - 4
                };
                pcm[dst++] = (byte)sample;
            }
            else if (GetBits(1) == 0)
            {
                Require(dst > 0, "Invalid WAPE delta at start of stream.");
                int code = GetBits(2);
                int sample = code switch
                {
                    0xC0 => pcm[dst - 1] + 8,
                    0x80 => pcm[dst - 1] + 6,
                    0x40 => pcm[dst - 1] - 6,
                    _ => pcm[dst - 1] - 8
                };
                pcm[dst++] = (byte)sample;
            }
            else
            {
                Require(dst > 0, "Invalid WAPE repeat at start of stream.");
                int count = GetBits(5) >> 3;
                if (count == 0x1F)
                    count = GetBits(8) + 0x1F;
                count++;
                Require((long)dst + count <= pcmSize, "WAPE repeat overflows PCM buffer.");
                Wave7Batch1Helper.CopyOverlapped(pcm, dst - 1, dst, count);
                dst += count;
            }
            if (pcm[dst - 1] == 0xFE)
                pcm[dst - 1] = 0xFF;
        }
        return pcm;
    }
}
