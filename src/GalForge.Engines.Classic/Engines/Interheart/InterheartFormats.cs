// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Interheart/ImageBMP.cs, ImageCandy.cs, ImageHMP.cs, ImageKG.cs
namespace GalForge.Engines.Classic;

// Interheart FPK 2.00
public sealed class InterheartFpk2ArchiveFormat() : ClassicArchive("archive.interheart.fpk2", "Interheart FPK 2.00", "Interheart / CandySoft", ".fpk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FPK 2.00"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x20 || !Magic(s, "FPK 2.00"u8)) return false;
        int count = s.ReadInt32LE(0x1C);
        return count > 0 && count <= l.MaxEntryCount && 0x20L + (long)count * 0x20L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x1C), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0x20, (long)count * 0x20, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = NameLenient(table.AsSpan(p + 8, 0x18));
            if (entryName.StartsWith('/')) continue;
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FPK 2.00 entry name.");
            long off = U32(table, p), size = U32(table, p + 4);
            Bounds(off, size, s.Length);
            if (size >= 8 && Magic(s, "ZLC2"u8, off))
            {
                long unpacked = s.ReadUInt32LE(off + 4);
                long capturedOff = off, capturedSize = size;
                yield return new(entryName, capturedOff, capturedSize, unpacked, ctx =>
                    InterheartFpkArchiveFormat.DecompressZlc2(s, capturedOff, capturedSize, ctx.Limits, ctx.CancellationToken));
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

// Interheart / Candy Soft images
public sealed class InterheartBmpRleImageDecoder()
    : ClassicImage("image.interheart.bmprle", "BMP RLE", "Interheart / Candy Soft", ".bmp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("BMP24RLE"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 0x26 || s.Length < 0x26) return false;
        if (!Magic(s, "BMP24RLE"u8)) return false;
        if (s.ReadUInt16LE(8) != 0x4D42) return false; // embedded "BM"
        int unpackedSize = s.ReadInt32LE(0x0A);
        int headerSize = s.ReadInt32LE(0x12);
        uint w = s.ReadUInt32LE(0x1A);
        uint h = s.ReadUInt32LE(0x1E);
        int bpp = s.ReadUInt16LE(0x24);
        if (bpp != 24 || headerSize < 54 || unpackedSize <= headerSize) return false;
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        return unpackedSize <= l.MaxMemoryCacheBytes && 8L + headerSize <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int unpackedSize = Size(s.ReadInt32LE(0x0A), c.Limits.MaxMemoryCacheBytes);
        int headerSize = Size(s.ReadInt32LE(0x12), unpackedSize);
        int w = Size(s.ReadUInt32LE(0x1A), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x1E), c.Limits.MaxImageDimension);
        Pixels(w, h, c.Limits);

        byte[] output = new byte[unpackedSize];
        byte[] hdr = Bytes(s, 8, headerSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Buffer.BlockCopy(hdr, 0, output, 0, headerSize);

        byte[] compressed = Bytes(s, 8L + headerSize, s.Length - (8L + headerSize), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int src = 0;
        int dst = headerSize;
        if (dst + 3 <= output.Length)
        {
            Require(src + 3 <= compressed.Length, "Truncated BMP24RLE pixel stream.");
            byte r = compressed[src++], g = compressed[src++], b = compressed[src++];
            while (dst + 3 <= output.Length)
            {
                if ((dst & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                output[dst++] = b;
                output[dst++] = g;
                output[dst++] = r;
                if (src + 3 > compressed.Length) break;
                byte nr = compressed[src++], ng = compressed[src++], nb = compressed[src++];
                if (nr == r && ng == g && nb == b)
                {
                    if (dst + 3 > output.Length) break;
                    output[dst++] = b;
                    output[dst++] = g;
                    output[dst++] = r;
                    Require(src + 2 <= compressed.Length, "Truncated BMP24RLE run count.");
                    int count = U16(compressed, src);
                    src += 2;
                    for (int i = 0; i < count && dst + 3 <= output.Length; i++)
                    {
                        output[dst++] = b;
                        output[dst++] = g;
                        output[dst++] = r;
                    }
                    if (src + 3 > compressed.Length) break;
                    nr = compressed[src++];
                    ng = compressed[src++];
                    nb = compressed[src++];
                }
                r = nr;
                g = ng;
                b = nb;
            }
        }

        var (dw, dh, rgba) = SkiaImageRgba.Decode(output, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(dw, dh, rgba)]));
    }
}

public sealed class InterheartEpfImageDecoder()
    : ClassicImage("image.interheart.epf", "Candy Soft EPF", "Interheart / Candy Soft", ".epf")
{
    private readonly record struct EpfHeader(int HeaderSize, int OffsetX, int OffsetY, int Width, int Height, int Bpp, int Version, int Colors);

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l, out EpfHeader hdr)
    {
        hdr = default;
        if (l.MaxProbeBytes < 14 || s.Length < 14) return false;
        int headerSize = s.ReadUInt16BE(0);
        if (headerSize == 14)
        {
            hdr = new EpfHeader(
                14,
                unchecked((short)s.ReadUInt16BE(2)),
                unchecked((short)s.ReadUInt16BE(4)),
                s.ReadUInt16BE(6),
                s.ReadUInt16BE(8),
                s.ReadUInt8(0x0A),
                s.ReadUInt8(0x0B),
                s.ReadUInt16BE(0x0C));
        }
        else if (headerSize == 10)
        {
            hdr = new EpfHeader(
                10,
                0,
                0,
                s.ReadUInt16BE(2),
                s.ReadUInt16BE(4),
                s.ReadUInt8(6),
                s.ReadUInt8(7),
                s.ReadUInt16BE(8));
        }
        else
        {
            return false;
        }
        if (hdr.Version is not (1 or 2)) return false;
        if (hdr.Bpp is not (1 or 8 or 24 or 32)) return false;
        int maxDim = Math.Min(0x4000, l.MaxImageDimension);
        if (hdr.Width == 0 || hdr.Height == 0 || hdr.Width > maxDim || hdr.Height > maxDim) return false;
        if (hdr.Colors > 256 || (hdr.Bpp >= 24 && hdr.Colors != 0)) return false;
        return hdr.HeaderSize + (long)hdr.Colors * 4 + 1 <= s.Length;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name)) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        return TryParseHeader(s, l, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out var hdr), "Invalid EPF header.");
        int rgbaSize = Pixels(hdr.Width, hdr.Height, c.Limits);

        byte[]? palette = null;
        long pos = hdr.HeaderSize;
        if (hdr.Colors > 0)
        {
            palette = Bytes(s, pos, hdr.Colors * 4L, 1024, c.CancellationToken);
            pos += palette.Length;
        }

        int pixelSize;
        int stride;
        if (hdr.Bpp == 24 || (hdr.Bpp == 32 && hdr.Version == 1))
        {
            pixelSize = 3;
            stride = checked(hdr.Width * 3);
        }
        else if (hdr.Bpp == 32)
        {
            pixelSize = 4;
            stride = checked(hdr.Width * 4);
        }
        else if (hdr.Bpp == 1)
        {
            pixelSize = 1;
            stride = (hdr.Width + 7) / 8;
        }
        else
        {
            pixelSize = 1;
            stride = hdr.Width;
        }

        int unpackedLen = Size(checked((long)stride * hdr.Height), c.Limits.MaxMemoryCacheBytes);
        byte[] compressed = Bytes(s, pos, s.Length - pos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] unpacked = UnpackEpfLz(compressed, unpackedLen, c.CancellationToken);

        byte[] rgba = new byte[rgbaSize];
        if (hdr.Bpp == 1)
        {
            for (int y = 0; y < hdr.Height; y++)
            {
                if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                for (int x = 0; x < hdr.Width; x++)
                {
                    int bit = (unpacked[y * stride + (x >> 3)] >> (7 - (x & 7))) & 1;
                    int d = (y * hdr.Width + x) * 4;
                    if (palette is not null && bit < hdr.Colors)
                    {
                        rgba[d] = palette[bit * 4 + 1];
                        rgba[d + 1] = palette[bit * 4 + 2];
                        rgba[d + 2] = palette[bit * 4 + 3];
                    }
                    else
                    {
                        byte v = bit != 0 ? (byte)255 : (byte)0;
                        rgba[d] = v;
                        rgba[d + 1] = v;
                        rgba[d + 2] = v;
                    }
                    rgba[d + 3] = 255;
                }
            }
        }
        else
        {
            int dstStride = checked(hdr.Width * 4);
            int src = 0;
            int blockSize = hdr.Bpp == 8 ? 144 : 80;
            for (int by = 0; by < hdr.Height; by += blockSize)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int bh = Math.Min(blockSize, hdr.Height - by);
                for (int bx = 0; bx < hdr.Width; bx += blockSize)
                {
                    int bw = Math.Min(blockSize, hdr.Width - bx);
                    int dstCol = by * dstStride + bx * 4;
                    for (int x = 0; x < bw; x++)
                    {
                        int dst = dstCol;
                        for (int y = 0; y < bh; y++)
                        {
                            if (pixelSize == 4)
                            {
                                rgba[dst + 3] = unpacked[src];
                                rgba[dst] = unpacked[src + 1];
                                rgba[dst + 1] = unpacked[src + 2];
                                rgba[dst + 2] = unpacked[src + 3];
                            }
                            else if (pixelSize == 3)
                            {
                                rgba[dst] = unpacked[src];
                                rgba[dst + 1] = unpacked[src + 1];
                                rgba[dst + 2] = unpacked[src + 2];
                                rgba[dst + 3] = 255;
                            }
                            else
                            {
                                byte idx = unpacked[src];
                                if (palette is not null)
                                {
                                    Require(idx < hdr.Colors, "EPF palette index out of range.");
                                    rgba[dst] = palette[idx * 4 + 1];
                                    rgba[dst + 1] = palette[idx * 4 + 2];
                                    rgba[dst + 2] = palette[idx * 4 + 3];
                                }
                                else
                                {
                                    rgba[dst] = idx;
                                    rgba[dst + 1] = idx;
                                    rgba[dst + 2] = idx;
                                }
                                rgba[dst + 3] = 255;
                            }
                            dst += dstStride;
                            src += pixelSize;
                        }
                        dstCol += 4;
                    }
                }
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(hdr.Width, hdr.Height, rgba) { OffsetX = hdr.OffsetX, OffsetY = hdr.OffsetY }
        ]));
    }

    private static byte[] UnpackEpfLz(byte[] input, int outLen, CancellationToken ct)
    {
        byte[] output = new byte[outLen];
        byte[] frame = new byte[0x1000];
        byte[] bits = new byte[16];
        int framePos = 0;
        int src = 0;
        int dst = 0;

        while (dst < outLen)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (src >= input.Length) break;
            int ctl = input[src++];
            bits[0] = (byte)(ctl & 1);
            bits[1] = 1;
            int runs = 0;
            for (int i = 1; i < 8; i++)
            {
                ctl >>= 1;
                if (bits[runs * 2] == (ctl & 1))
                    bits[runs * 2 + 1]++;
                else
                {
                    runs++;
                    bits[runs * 2] = (byte)(ctl & 1);
                    bits[runs * 2 + 1] = 1;
                }
            }
            for (int i = 0; i <= runs && dst < outLen; i++)
            {
                byte isLiteral = bits[i * 2];
                int runLen = bits[i * 2 + 1];
                if (isLiteral != 0)
                {
                    for (int j = 0; j < runLen && dst < outLen; j++)
                    {
                        Require(src < input.Length, "Truncated EPF literal.");
                        byte b = input[src++];
                        output[dst++] = b;
                        frame[framePos++ & 0xFFF] = b;
                    }
                }
                else
                {
                    for (int j = 0; j < runLen && dst < outLen; j++)
                    {
                        Require(src + 2 <= input.Length, "Truncated EPF backref.");
                        int word = U16(input, src);
                        src += 2;
                        int zcount = Math.Min((word & 0x0F) + 3, outLen - dst);
                        int off = word >> 4;
                        for (int k = 0; k < zcount; k++)
                        {
                            byte b = frame[off++ & 0xFFF];
                            output[dst++] = b;
                            frame[framePos++ & 0xFFF] = b;
                        }
                    }
                }
            }
        }
        Require(dst == outLen, "Truncated EPF image stream.");
        return output;
    }
}

public sealed class InterheartHmpImageDecoder()
    : ClassicImage("image.interheart.hmp", "Interheart HMP", "Interheart / Candy Soft", ".hmp")
{
    private static readonly byte[] DefaultPaletteRgb = BuildDefaultPalette();

    private static byte[] BuildDefaultPalette()
    {
        byte[] rgb = new byte[256 * 3];
        for (int i = 0; i < 256; i++)
        {
            rgb[i * 3] = (byte)i;
            rgb[i * 3 + 1] = (byte)i;
            rgb[i * 3 + 2] = (byte)i;
        }
        ReadOnlySpan<(int Index, byte R, byte G, byte B)> overrides =
        [
            (0, 0x00, 0x00, 0x00),
            (1, 0x00, 0x00, 0x7F),
            (2, 0x00, 0x7F, 0x00),
            (3, 0x00, 0x7F, 0x7F),
            (4, 0x7F, 0x00, 0x00),
            (5, 0x7F, 0x00, 0x7F),
            (6, 0x7F, 0x7F, 0x00),
            (7, 0x7F, 0x7F, 0x7F),
            (8, 0x00, 0x00, 0xFF),
            (9, 0x00, 0xFF, 0x00),
            (10, 0x00, 0xFF, 0xFF),
            (11, 0xFF, 0x00, 0x00),
            (12, 0xFF, 0x00, 0xFF),
            (13, 0xFF, 0xFF, 0x00),
            (14, 0xFF, 0xFF, 0xFF),
            (15, 0xFF, 0x00, 0x7F),
            (16, 0xFF, 0x7F, 0x7F),
            (17, 0x7F, 0x00, 0xFF),
            (18, 0xFF, 0xFF, 0x7F)
        ];
        foreach (var (idx, r, g, b) in overrides)
        {
            rgb[idx * 3] = r;
            rgb[idx * 3 + 1] = g;
            rgb[idx * 3 + 2] = b;
        }
        return rgb;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 8 || s.Length < 9) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        uint w = s.ReadUInt32LE(0);
        uint h = s.ReadUInt32LE(4);
        uint maxDim = (uint)Math.Min(0x7FFF, l.MaxImageDimension);
        if (w == 0 || w > maxDim || h == 0 || h > maxDim) return false;
        return s.Length == 8L + (long)w * h;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(0), Math.Min(0x7FFF, c.Limits.MaxImageDimension));
        int h = Size(s.ReadUInt32LE(4), Math.Min(0x7FFF, c.Limits.MaxImageDimension));
        int rgbaSize = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);
        byte[] indices = Bytes(s, 8, pixelCount, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];
        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = indices[i] * 3;
            int d = i * 4;
            rgba[d] = DefaultPaletteRgb[p];
            rgba[d + 1] = DefaultPaletteRgb[p + 1];
            rgba[d + 2] = DefaultPaletteRgb[p + 2];
            rgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class InterheartKgImageDecoder()
    : ClassicImage("image.interheart.kg", "Interheart KG", "Interheart / Candy Soft", ".kg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GCGK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 12 || s.Length < 16) return false;
        if (!Magic(s, "GCGK"u8)) return false;
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int packedSize = s.ReadInt32LE(8);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension || packedSize <= 0) return false;
        return checked(12L + (long)h * 4L + packedSize) <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int packedSize = Size(s.ReadInt32LE(8), c.Limits.MaxMemoryCacheBytes);
        int rgbaSize = Pixels(w, h, c.Limits);
        long tableBytes = checked((long)h * 4L);
        byte[] table = Bytes(s, 12, tableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] data = Bytes(s, 12L + tableBytes, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];

        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = Size(U32(table, y * 4), data.Length);
            int dst = y * w * 4;
            for (int x = 0; x < w;)
            {
                Require(p + 2 <= data.Length, "Truncated KG row run.");
                byte alpha = data[p++];
                int count = data[p++];
                if (count == 0) count = 0x100;
                Require(x + count <= w, "KG row run exceeds width.");
                if (alpha == 0)
                {
                    dst += count * 4;
                }
                else
                {
                    Require(p + count * 3 <= data.Length, "Truncated KG pixel run.");
                    for (int n = 0; n < count; n++)
                    {
                        rgba[dst] = data[p++];
                        rgba[dst + 1] = data[p++];
                        rgba[dst + 2] = data[p++];
                        rgba[dst + 3] = alpha;
                        dst += 4;
                    }
                }
                x += count;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
