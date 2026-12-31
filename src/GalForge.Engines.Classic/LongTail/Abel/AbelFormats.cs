// Format references (MIT): GARbro-Mod ArcFormats/Abel/ArcARC.cs, ImageCBF.cs & ImageGPS.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AbelArcArchive()
    : LongTailArchive("Abel", "ARC", ".arc")
{
    private const int IndexEntrySize = 0x26;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("arc\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x18 || !Magic(s, "arc\0"u8)) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint baseOff = s.ReadUInt32LE(0x0C);
        uint packedSize = s.ReadUInt32LE(0x10);
        int indexSize = s.ReadInt32LE(0x14);
        if (baseOff <= 0x18 || baseOff >= s.Length) return false;
        if (0x18L + packedSize > s.Length || indexSize <= 0 || indexSize > l.MaxIndexBytes) return false;
        return indexSize == (long)count * IndexEntrySize;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        uint baseOff = s.ReadUInt32LE(0x0C);
        uint packedSize = s.ReadUInt32LE(0x10);
        int indexSize = Size(s.ReadInt32LE(0x14), c.Limits.MaxIndexBytes);
        Require(indexSize == count * IndexEntrySize && baseOff > 0x18 && baseOff < s.Length, "Invalid Abel ARC header.");

        byte[] packed = Bytes(s, 0x18, packedSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] index = Wave2.Lzss(packed, indexSize, 0, 0xFEE, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * IndexEntrySize;
            string entryName = Name(index.AsSpan(p, 30));
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid Abel ARC entry name.");
            long offset = checked((long)baseOff + U32(index, p + 30));
            uint size = U32(index, p + 34);
            Bounds(offset, size, s.Length);

            if (size > 12 && entryName.EndsWith(".cmp", StringComparison.OrdinalIgnoreCase) && Magic(s, "CMP\0"u8, offset))
            {
                items.Add(new Item(entryName, offset, size, Decode: ctx => OpenCmp(s, offset, size, ctx)));
            }
            else if (size > 8 && entryName.EndsWith(".acd", StringComparison.OrdinalIgnoreCase) && Magic(s, "ACD\0"u8, offset))
            {
                items.Add(new Item(entryName, offset, size, size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                    for (int j = 8; j < data.Length; j++)
                    {
                        if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        data[j] = (byte)(0xFF - data[j]);
                    }
                    return data;
                }));
            }
            else
            {
                items.Add(new Item(entryName, offset, size));
            }
        }
        return items;
    }

    private static byte[] OpenCmp(IBinarySource s, long offset, uint size, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        uint subOff = s.ReadUInt32LE(offset + 8);
        if (subOff >= size)
            return Bytes(s, offset, size, max, ctx.CancellationToken);
        long cmpOff = offset + subOff;
        long remain = size - subOff;
        if (remain >= 0x11 && s.ReadUInt8(cmpOff) == 0)
        {
            uint packedSize = s.ReadUInt32LE(cmpOff + 5);
            if (packedSize == remain - 0x11)
            {
                byte[] packed = Bytes(s, cmpOff + 0x11, packedSize, max, ctx.CancellationToken);
                return Wave7Batch1Helper.UnpackLzssToEnd(packed, max, ctx.CancellationToken);
            }
        }
        return Bytes(s, cmpOff, remain, max, ctx.CancellationToken);
    }
}

internal sealed class AbelCbfImage()
    : ClassicImage("image.abel.cbf", "Abel CBF", "Abel", ".cbf")
{
    private static ReadOnlySpan<byte> ZigzagOrder =>
    [
        0x00, 0x01, 0x08, 0x10, 0x09, 0x02, 0x03, 0x0A,
        0x11, 0x18, 0x20, 0x19, 0x12, 0x0B, 0x04, 0x05,
        0x0C, 0x13, 0x1A, 0x21, 0x28, 0x30, 0x29, 0x22,
        0x1B, 0x14, 0x0D, 0x06, 0x07, 0x0E, 0x15, 0x1C,
        0x23, 0x2A, 0x31, 0x38, 0x39, 0x32, 0x2B, 0x24,
        0x1D, 0x16, 0x0F, 0x17, 0x1E, 0x25, 0x2C, 0x33,
        0x3A, 0x3B, 0x34, 0x2D, 0x26, 0x1F, 0x27, 0x2E,
        0x35, 0x3C, 0x3D, 0x36, 0x2F, 0x37, 0x3E, 0x3F,
    ];

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x30464243u, 0x31464243u, 0x32464243u, 0x33464243u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x18) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x30464243u or 0x31464243u or 0x32464243u or 0x33464243u)) return false;
        if (s.ReadInt32LE(0x10) != 1 || s.ReadInt32LE(12) != 24) return false;
        uint w = s.ReadUInt32LE(4);
        uint h = s.ReadUInt32LE(8);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int comp = s.ReadUInt8(3) - '0';
        int width = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(width, height, c.Limits);
        int stride = checked(width * 3);
        int totalBgr = checked(stride * height);
        Size(totalBgr, c.Limits.MaxMemoryCacheBytes);

        byte[] bgr;
        switch (comp)
        {
            case 0:
                bgr = Bytes(s, 0x18, totalBgr, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                break;
            case 1:
            {
                byte[] packed = Bytes(s, 0x18, s.Length - 0x18, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                byte[] raw = Wave2.Lzss(packed, totalBgr, 0, 0xFEE, c.CancellationToken);
                for (int i = 3; i < raw.Length; i++)
                    raw[i] = unchecked((byte)(raw[i] + raw[i - 3]));
                bgr = new byte[totalBgr];
                int src = 0;
                for (int y = 0; y < height; y += 8)
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                    for (int x = 0; x < width; x += 8)
                    {
                        for (int k = 0; k < 64 && src + 2 < raw.Length; k++)
                        {
                            int zx = x + (ZigzagOrder[k] & 7);
                            int zy = y + (ZigzagOrder[k] >> 3);
                            if (zx < width && zy < height)
                            {
                                int dp = zy * stride + zx * 3;
                                bgr[dp] = raw[src];
                                bgr[dp + 1] = raw[src + 1];
                                bgr[dp + 2] = raw[src + 2];
                            }
                            src += 3;
                        }
                    }
                }
                break;
            }
            case 2:
            {
                byte[] rle = Bytes(s, 0x18, s.Length - 0x18, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                bgr = DecodeRle(rle, totalBgr, c.CancellationToken);
                break;
            }
            case 3:
            {
                Require(s.Length >= 0x1C, "Truncated CBF3 header.");
                byte[] packed = Bytes(s, 0x1C, s.Length - 0x1C, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                byte[] rle = Wave7Batch1Helper.UnpackLzssToEnd(packed, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                bgr = DecodeRle(rle, totalBgr, c.CancellationToken);
                break;
            }
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported CBF compression {comp}.");
        }

        byte[] rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, width, height);
        if (c.CompanionResolver is not null)
        {
            string baseName = Wave7Batch1Helper.BaseFileName(name);
            string alpName = Path.ChangeExtension(baseName, ".alp");
            using IBinarySource? alp = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(c.CompanionResolver, alpName, c)
                .ConfigureAwait(false);
            if (alp is not null)
                TryApplyAlpha(alp, rgba, width * height, c);
        }
        return new DecodedImageSet([new DecodedImage(width, height, rgba)]);
    }

    private static byte[] DecodeRle(byte[] input, int expectedBytes, CancellationToken ct)
    {
        byte[] output = new byte[expectedBytes];
        int src = 0, dst = 0;
        while (dst + 3 <= output.Length && src + 4 <= input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            output[dst] = input[src++];
            output[dst + 1] = input[src++];
            output[dst + 2] = input[src++];
            int count = input[src++];
            if (count > 0)
            {
                int bytes = Math.Min(count * 3, output.Length - dst);
                if (bytes > 3)
                    Wave7Batch1Helper.CopyOverlapped(output, dst, dst + 3, bytes - 3);
                dst += bytes;
            }
        }
        return output;
    }

    private static void TryApplyAlpha(IBinarySource alp, byte[] rgba, int pixelCount, OperationContext c)
    {
        try
        {
            if (alp.Length < 0x10 || !Magic(alp, "ALP1"u8)) return;
            int unpacked = alp.ReadInt32LE(8);
            if (unpacked != pixelCount) return;
            byte[] stream = Bytes(alp, 0x10, alp.Length - 0x10, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            int src = 0, dst = 0;
            while (dst < pixelCount && src + 2 <= stream.Length)
            {
                byte a = stream[src++];
                int count = stream[src++];
                for (int i = 0; i < count && dst < pixelCount; i++, dst++)
                    rgba[dst * 4 + 3] = a;
            }
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            // Ignore malformed optional alpha companion.
        }
    }
}

internal sealed class AbelGpsImage()
    : ClassicImage("image.abel.gps", "Abel GPS", "Abel", ".gps", ".gp2", ".cmp")
{
    private static bool TryParseHeader(IBinarySource s, ResourceLimits l, out int headerSize, out byte comp, out int unpacked)
    {
        headerSize = 0;
        comp = 0;
        unpacked = 0;
        if (s.Length < 0x19 || l.MaxProbeBytes < 0x19) return false;
        uint sig = s.ReadUInt32LE(0);
        bool isGp2 = sig == 0x00325047u;
        if (!isGp2 && sig != 0x00535047u) return false;

        if (!isGp2 && s.ReadUInt32LE(4) == 0xCCCCCCCCu)
        {
            headerSize = 0x19;
            comp = 2;
            unpacked = s.ReadInt32LE(9);
        }
        else
        {
            if (s.Length < 0x29 || l.MaxProbeBytes < 0x29) return false;
            headerSize = 0x29;
            comp = s.ReadUInt8(0x10);
            unpacked = s.ReadInt32LE(0x11);
            if (isGp2) unpacked = unchecked(-1 - unpacked);
        }
        return comp <= 3 && unpacked >= 0x36 && unpacked <= l.MaxMemoryCacheBytes && headerSize < s.Length;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!TryParseHeader(s, l, out int headerSize, out byte comp, out int unpacked)) return false;
        byte[] sample = Bytes(s, headerSize, Math.Min(s.Length - headerSize, Math.Min(512, l.MaxProbeBytes)), 512);
        byte[] bmpHead = UnpackStream(sample, comp, Math.Min(unpacked, 0x54), CancellationToken.None);
        return Wave7Batch1Helper.IsValidBmpHeader(bmpHead, unpacked, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out int headerSize, out byte comp, out int unpacked), "Invalid Abel GPS header.");
        byte[] packed = Bytes(s, headerSize, s.Length - headerSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = UnpackStream(packed, comp, unpacked, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] UnpackStream(byte[] input, byte comp, int unpackedSize, CancellationToken ct) => comp switch
    {
        0 => input.Length > unpackedSize ? input[..unpackedSize] : input,
        1 => UnpackRle(input, unpackedSize, ct),
        2 => UnpackLzssPartial(input, unpackedSize, ct),
        3 => UnpackRle(UnpackLzssPartial(input, unpackedSize, ct), unpackedSize, ct),
        _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported GPS compression {comp}.")
    };

    private static byte[] UnpackLzssPartial(byte[] input, int maxOut, CancellationToken ct)
    {
        byte[] frame = new byte[4096];
        byte[] output = new byte[maxOut];
        int src = 0, dst = 0, framePos = 0xFEE;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < output.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    if (src + 1 >= input.Length) return dst == output.Length ? output : output[..dst];
                    int lo = input[src++], hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = Math.Min((hi & 0x0F) + 3, output.Length - dst);
                    for (int k = 0; k < count; k++)
                    {
                        byte v = frame[(off + k) & 0xFFF];
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        return dst == output.Length ? output : output[..dst];
    }

    private static byte[] UnpackRle(byte[] input, int outputSize, CancellationToken ct)
    {
        byte[] output = new byte[outputSize];
        int src = 0, dst = 0;
        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int take = Math.Min(3, Math.Min(output.Length - dst, input.Length - src));
            if (take < 3) break;
            output[dst] = input[src++];
            output[dst + 1] = input[src++];
            output[dst + 2] = input[src++];
            if (src >= input.Length) break;
            int count = input[src++];
            dst += 3;
            if (count > 1)
            {
                int copy = Math.Min((count - 1) * 3, output.Length - dst);
                if (copy > 0)
                {
                    Wave7Batch1Helper.CopyOverlapped(output, dst - 3, dst, copy);
                    dst += copy;
                }
            }
        }
        return output;
    }
}
