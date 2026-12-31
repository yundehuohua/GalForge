// Format references: GARbro-Mod ArcFormats/Leaf/ImageLFB, ImageLGF, ImagePX and Eagls/ImageGR (MIT).
namespace GalForge.Engines.Classic;

public sealed class LeafLgfImageDecoder() : ClassicImage("image.leaf.lgf", "Leaf LGF", "Leaf", ".lgf")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("lgf"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length >= 12 && l.MaxProbeBytes >= 8 && Magic(s, "lgf"u8) && s.ReadUInt8(3) is 9 or 24 or 32
        && s.ReadUInt16LE(4) > 0 && s.ReadUInt16LE(6) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(4), h = s.ReadUInt16LE(6), unit = s.ReadUInt8(3) / 8;
        int n = Pixels(w, h, c.Limits) / 4;
        byte[] raw = Bytes(s, 12, n * unit + (unit == 1 ? 1024L : 0), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba;
        if (unit == 1)
        {
            var palette = raw.AsSpan(0, 1024);
            for (int p = 0; p < palette.Length; p += 4) (palette[p], palette[p + 2]) = (palette[p + 2], palette[p]);
            rgba = ClassicWave4Helper.Indexed8ToRgba(raw.AsSpan(1024), palette, w, h, w);
        }
        else rgba = unit == 3 ? ClassicWave4Helper.Bgr24ToRgba(raw, w, h, w * 3)
            : ClassicWave4Helper.BgraToRgba(raw, w, h, w * 4, opaque: true);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class LeafLfbImageDecoder() : ClassicImage("image.leaf.lfb", "Leaf LFB", "Leaf", ".lfb")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 10 || l.MaxProbeBytes < 10 || s.ReadInt32LE(0) < 54 || s.ReadInt32LE(0) > l.MaxMemoryCacheBytes
            || (s.ReadUInt8(4) & 192) != 0 || s.ReadUInt8(5) != 0xBD || s.ReadUInt8(6) != 0xB2) return false;
        byte[] header = LeafLzs.Read(s, 4, 54, new OperationContext { Limits = l }, true);
        return PackedBitmap.Valid(header);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] bmp = LeafLzs.Read(s, 4, s.ReadInt32LE(0), c);
        return ValueTask.FromResult(new DecodedImageSet([PackedBitmap.Decode(bmp, true, c)]));
    }
}

public sealed class LeafCflImageDecoder() : ClassicImage("image.leaf.cfl", "Leaf LCF / LFF", "Leaf", ".lcf", ".lff")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length > 20 && l.MaxProbeBytes >= 20 && s.ReadUInt16LE(12) > 0 && s.ReadUInt16LE(14) > 0
        && ((Magic(s, "LEAFCFL"u8) && s.ReadUInt32LE(16) == 24 && s.Length > 24)
        || (Magic(s, "LEAFFUL"u8) && s.ReadUInt32LE(8) == 0 && s.ReadUInt32LE(16) >= 20 && s.ReadUInt32LE(16) < s.Length));

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(12), h = s.ReadUInt16LE(14), size = Pixels(w, h, c.Limits);
        bool alpha = s.ReadUInt8(4) == 'C';
        int n = alpha ? s.ReadInt32LE(20) : w * h * 3;
        Require(n >= size / 4 && n <= size);
        var raw = LeafLzs.Read(s, s.ReadUInt32LE(16), n, c);
        var rgba = new byte[size];
        int p = 0;
        for (int y = h - 1; y >= 0; y--)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                byte a = alpha ? raw[p++] : (byte)255;
                if (a == 0) continue;
                int d = (y * w + x) * 4;
                Bgra(raw.AsSpan(p), rgba.AsSpan(d), 3);
                rgba[d + 3] = a;
                p += 3;
            }
        }
        Require(p == n);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class LeafBjrImageDecoder() : ClassicImage("image.leaf.bjr", "Leaf BJR", "Leaf", ".bjr")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    // leaf obfuscated bitmap. Format reference: GARbro-Mod ArcFormats/Leaf/ImageBJR.cs (MIT).
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name)) return false;
        if (s.Length < 0x36 || l.MaxProbeBytes < 0x36 || !Magic(s, "BM"u8)) return false;
        uint width = s.ReadUInt32LE(0x12);
        int height = s.ReadInt32LE(0x16);
        int bpp = s.ReadUInt16LE(0x1C);
        long offset = s.ReadUInt32LE(0x0A);
        if (s.ReadUInt32LE(0x1E) != 0) return false;
        if (width == 0 || width > (uint)l.MaxImageDimension || height == 0 ||
            Math.Abs((long)height) > l.MaxImageDimension) return false;
        if (bpp is not (8 or 24 or 32) || offset < 0x36 || offset > s.Length) return false;
        long stride = ((long)width * (bpp / 8) + 3) & ~3L;
        long size;
        try { size = checked(stride * Math.Abs((long)height)); }
        catch (OverflowException) { return false; }
        return size > 0 && size <= l.MaxDecodedImageBytes && size <= l.MaxMemoryCacheBytes &&
               offset + size <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = Bytes(s, 0, 0x36, c.Limits.MaxMetadataBytes, c.CancellationToken);
        Require(header.AsSpan(0, 2).SequenceEqual("BM"u8), "Invalid BJR header.");
        int width = checked((int)U32(header, 0x12));
        int signedHeight = I32(header, 0x16);
        int height = Math.Abs(signedHeight);
        int bpp = U16(header, 0x1C);
        Require(width > 0 && height > 0 && bpp is 8 or 24 or 32, "Invalid BJR header.");
        int imageSize = Pixels(width, height, c.Limits);
        int stride = ((width * (bpp / 8)) + 3) & ~3;
        int count = Size(checked((long)stride * height), c.Limits.MaxMemoryCacheBytes);
        Require(count <= imageSize, "Invalid BJR pixel size.");
        long offset = U32(header, 0x0A);
        Bounds(offset, count, s.Length);
        byte[] source = Bytes(s, offset, count, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        string fileName = name.Replace('\\', '/');
        int slash = fileName.LastIndexOf('/');
        if (slash >= 0) fileName = fileName[(slash + 1)..];
        byte[] nameBytes = Sjis.GetBytes(fileName);
        byte[] rows = new byte[count];
        unchecked
        {
            int lineKey = 0, evenKey = 0xFF, oddKey = 0;
            foreach (byte value in nameBytes)
            {
                lineKey ^= value;
                evenKey += value;
                oddKey -= value;
            }
            int dst = 0;
            for (int y = 0; y < height; y++)
            {
                if ((y & 0x3F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                lineKey += 7;
                int row = (lineKey % height) * stride;
                for (int x = 0; x < stride; x++)
                {
                    rows[dst + x] = (x & 1) == 0
                        ? (byte)(evenKey - source[row + x])
                        : (byte)(oddKey + source[row + x]);
                }
                dst += stride;
            }
        }

        bool flipVertical = signedHeight > 0;
        byte[] rgba;
        if (bpp == 24)
        {
            rgba = ClassicWave4Helper.Bgr24ToRgba(rows, width, height, stride, flipVertical);
        }
        else if (bpp == 32)
        {
            rgba = ClassicWave4Helper.BgraToRgba(rows, width, height, stride, flipVertical, opaque: true);
        }
        else if (offset >= 0x36 + 4)
        {
            int paletteEntries = (int)Math.Min(256, (offset - 0x36) / 4);
            byte[] rawPalette = Bytes(s, 0x36, paletteEntries * 4, c.Limits.MaxMetadataBytes, c.CancellationToken);
            byte[] palette = new byte[1024];
            rawPalette.CopyTo(palette, 0);
            rgba = ClassicWave4Helper.Indexed8ToRgba(rows, palette, width, height, stride, flipVertical, useAlpha: false);
        }
        else
        {
            rgba = ClassicWave4Helper.Gray8ToRgba(rows, width, height, stride, flipVertical);
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}

internal static class LeafLzs
{
    internal static byte[] Read(IBinarySource s, long offset, int length, OperationContext c, bool probe = false)
    {
        long remaining = s.Length - offset;
        if (probe) remaining = Math.Min(remaining, Math.Min(96, c.Limits.MaxProbeBytes - offset));
        var src = Bytes(s, offset, remaining, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var output = new byte[Size(length, c.Limits.MaxMemoryCacheBytes - remaining)];
        var ring = new byte[4096];
        int p = 0, dst = 0;
        void Put(byte b)
        {
            ring[(0xFEE + dst) & 4095] = b;
            output[dst++] = b;
        }
        while (dst < length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int flags = src[p++];
            for (int bit = 128; bit > 0 && dst < length; bit >>= 1)
            {
                if ((flags & bit) == 0) Put((byte)~src[p++]);
                else
                {
                    int pair = U16(src, p) ^ 65535;
                    p += 2;
                    for (int k = 0; k < 3 + (pair & 15) && dst < length; k++) Put(ring[((pair >> 4) + k) & 4095]);
                }
            }
        }
        return output;
    }
}

public sealed class EaglsGrImageDecoder() : ClassicImage("image.eagls.gr", "EAGLS GR", "EAGLS", ".gr")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 3 || l.MaxProbeBytes < 3 || (s.ReadUInt8(0) & 3) != 3 || !Magic(s, "BM"u8, 1)) return false;
        byte[] prefix = Bytes(s, 0, Math.Min(96, Math.Min(l.MaxProbeBytes, s.Length)), l.MaxMemoryCacheBytes);
        return PackedBitmap.Valid(ClassicWave4Helper.UnpackLzss(prefix, 54, 54, CancellationToken.None));
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var raw = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var header = ClassicWave4Helper.UnpackLzss(raw, 54, 54, c.CancellationToken);
        int w = I32(header, 18), h = Math.Abs(I32(header, 22));
        int size = Pixels(w, h, c.Limits);
        int length = U16(header, 28) == 32 ? checked(I32(header, 10) + size) : I32(header, 2);
        Require(length >= 54);
        byte[] bmp = ClassicWave4Helper.UnpackLzss(raw, length, c.Limits.MaxMemoryCacheBytes - raw.Length, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([PackedBitmap.Decode(bmp, false, c)]));
    }
}

internal static class PackedBitmap
{
    internal static bool Valid(byte[] h) => h.AsSpan().StartsWith("BM"u8) && I32(h, 10) >= 54 && I32(h, 14) >= 40
        && I32(h, 18) > 0 && I32(h, 22) != 0 && U16(h, 26) == 1 && U16(h, 28) is 1 or 4 or 8 or 16 or 24 or 32;

    internal static DecodedImage Decode(byte[] bmp, bool leaf, OperationContext c)
    {
        Require(Valid(bmp));
        int w = I32(bmp, 18), h = Math.Abs(I32(bmp, 22)), pos = I32(bmp, 10), bpp = U16(bmp, 28);
        int size = Pixels(w, h, c.Limits);
        bool indexedAlpha = leaf && bpp == 16 && pos == 1078;
        if ((!indexedAlpha && bpp != 32) || I32(bmp, 30) != 0)
        {
            var (width, height, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
            return new(width, height, rgba);
        }
        Bounds(pos, indexedAlpha ? size / 2 : size, bmp.Length);
        byte[] pixels = new byte[size];
        for (int y = 0; y < h; y++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int dst = (I32(bmp, 22) > 0 ? h - 1 - y : y) * w * 4;
            for (int x = 0; x < w; x++, dst += 4)
            {
                int color = indexedAlpha ? 54 + bmp[pos + 1] * 4 : pos + (leaf ? 1 : 0);
                Bgra(bmp.AsSpan(color), pixels.AsSpan(dst), 3);
                pixels[dst + 3] = bmp[leaf ? pos : pos + 3];
                pos += indexedAlpha ? 2 : 4;
            }
        }
        return new(w, h, pixels);
    }
}
