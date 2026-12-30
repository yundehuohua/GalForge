// Format references (MIT): GARbro-Mod ArcFormats/Triangle/ImageIAF.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TriangleIafImage()
    : ClassicImage("image.triangle.iaf", "Triangle IAF Bitmap", "Triangle", ".iaf", "")
{
    private readonly record struct IafHeader(
        int DataOffset, int PackedSize, int UnpackedSize, int PackType, int OffsetX, int OffsetY);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string ext = Path.GetExtension(name);
        if (!ext.Equals(".iaf", StringComparison.OrdinalIgnoreCase) && !ext.Equals("", StringComparison.Ordinal))
            return false;
        if (s.Length < 16 || l.MaxProbeBytes < 12 || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        if (!TryParseHeader(s, l, out var h)) return false;
        try
        {
            byte[] probe = Unpack(s, h.DataOffset, h.PackedSize, h.PackType, Math.Min(h.UnpackedSize, 0x36),
                Math.Min(l.MaxMemoryCacheBytes, 4096), CancellationToken.None);
            if (probe.Length < 0x26 || (probe[0] != (byte)'B' && probe[0] != (byte)'C') || probe[1] != (byte)'M')
                return false;
            probe[0] = (byte)'B';
            return Wave7Batch1Helper.IsValidBmpHeader(probe, h.UnpackedSize, l);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l, out IafHeader header)
    {
        header = default;
        byte[] buf = new byte[0x14];
        s.ReadExactlyAt(0, buf.AsSpan(0, 12));
        int packed0 = I32(buf, 0);
        int packed1 = I32(buf, 1);

        int dataOff, packedSize, unpackedPos, tailSize = 0;
        if (5L + packed1 + 0x14 == s.Length)
        {
            packedSize = packed1; dataOff = 5; tailSize = 0x14; unpackedPos = 0x10;
        }
        else if (5L + packed1 + 0x0C == s.Length)
        {
            packedSize = packed1; dataOff = 5; tailSize = 0x0C; unpackedPos = 8;
        }
        else if (4L + packed0 + 0x0C == s.Length)
        {
            packedSize = packed0; dataOff = 4; tailSize = 0x0C; unpackedPos = 8;
        }
        else
        {
            packedSize = (int)Math.Min(int.MaxValue, s.Length - 12);
            dataOff = 12; unpackedPos = 8;
        }

        if (packedSize <= 0 || dataOff + (long)packedSize > s.Length) return false;
        if (tailSize > 0)
        {
            if (tailSize > s.Length) return false;
            s.ReadExactlyAt(s.Length - tailSize, buf.AsSpan(0, tailSize));
        }
        int ox = I32(buf, 0);
        int oy = I32(buf, 4);
        if (Math.Abs(ox) > 4096 || Math.Abs(oy) > 4096) return false;
        int rawUnpacked = I32(buf, unpackedPos);
        int packType = (rawUnpacked >> 30) & 3;
        if (packType == 3) return false;
        int unpackedSize = rawUnpacked & 0x3FFFFFFF;
        if (unpackedSize < 0x36 || unpackedSize > l.MaxMemoryCacheBytes) return false;
        header = new IafHeader(dataOff, packedSize, unpackedSize, packType, ox, oy);
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out var h), "Invalid Triangle IAF header.");
        byte[] bitmap = Unpack(s, h.DataOffset, h.PackedSize, h.PackType, h.UnpackedSize,
            c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(bitmap.Length >= 0x36 && (bitmap[0] is (byte)'B' or (byte)'C') && bitmap[1] == (byte)'M',
            "Invalid unpacked IAF bitmap.");

        int w = I32(bitmap, 0x12);
        int ht = Math.Abs(I32(bitmap, 0x16));
        int bpp = U16(bitmap, 0x1C);
        Pixels(w, ht, c.Limits);

        if (bitmap[0] == (byte)'C')
        {
            bitmap[0] = (byte)'B';
            if (bpp > 8) ConvertCm(bitmap, w, ht, bpp);
        }

        if (bpp >= 24)
        {
            int bmpSize = I32(bitmap, 2);
            if (bmpSize >= 0x36 && bitmap.Length - bmpSize > 0x36 &&
                bitmap[bmpSize] == (byte)'B' && bitmap[bmpSize + 1] == (byte)'M' &&
                bitmap[bmpSize + 0x1C] == 8)
            {
                int aw = I32(bitmap, bmpSize + 0x12);
                int ah = Math.Abs(I32(bitmap, bmpSize + 0x16));
                if (aw == w && ah == ht && TryApplyAlpha(bitmap, w, ht, bpp, bmpSize, c.Limits, c.CancellationToken, out byte[] rgbaAlpha))
                {
                    return ValueTask.FromResult(new DecodedImageSet(
                        [new DecodedImage(w, ht, rgbaAlpha) { OffsetX = h.OffsetX, OffsetY = h.OffsetY }]));
                }
            }
        }

        var (dw, dh, rgba) = SkiaImageRgba.Decode(bitmap, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet(
            [new DecodedImage(dw, dh, rgba) { OffsetX = h.OffsetX, OffsetY = h.OffsetY }]));
    }

    private static bool TryApplyAlpha(
        byte[] bitmap, int w, int h, int bpp, int alphaOffset, ResourceLimits limits, CancellationToken ct, out byte[] rgba)
    {
        rgba = [];
        int infoOff = alphaOffset + 0x0E;
        if (infoOff + 4 > bitmap.Length) return false;
        int palOff = infoOff + I32(bitmap, infoOff);
        int srcPixels = I32(bitmap, 0x0A);
        int srcAlpha = alphaOffset + I32(bitmap, alphaOffset + 0x0A);
        int colors = (srcAlpha - palOff) / 4;
        if (palOff < 0 || srcPixels < 0 || srcAlpha < 0 || colors < 0 || colors > 256) return false;

        int pixelSize = bpp / 8;
        int stride = checked(w * pixelSize);
        if ((long)srcPixels + (long)h * stride > bitmap.Length ||
            (long)srcAlpha + (long)h * w > bitmap.Length)
            return false;

        Span<byte> alphaMap = stackalloc byte[256];
        if (colors > 0)
        {
            for (int i = 0; i < colors; i++)
                alphaMap[i] = (byte)((bitmap[palOff + i * 4] + bitmap[palOff + i * 4 + 1] + bitmap[palOff + i * 4 + 2]) / 3);
        }
        else
        {
            for (int i = 0; i < 256; i++) alphaMap[i] = (byte)i;
        }

        rgba = new byte[Pixels(w, h, limits)];
        int dst = 0;
        for (int y = h - 1; y >= 0; y--)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int src = srcPixels + y * stride;
            int aPos = srcAlpha + y * w;
            for (int x = 0; x < w; x++)
            {
                rgba[dst++] = bitmap[src + 2];
                rgba[dst++] = bitmap[src + 1];
                rgba[dst++] = bitmap[src];
                rgba[dst++] = (byte)~alphaMap[bitmap[aPos++]];
                src += pixelSize;
            }
        }
        return true;
    }

    private static void ConvertCm(byte[] input, int w, int h, int bpp)
    {
        int src = I32(input, 0x0A);
        int pixelSize = bpp / 8;
        int stride = checked(w * pixelSize);
        long total = checked((long)stride * h);
        Require(src >= 0x36 && src + total <= input.Length, "Invalid IAF CM planar bitmap.");
        byte[] copy = (byte[])input.Clone();
        int i = src;
        for (int p = 0; p < pixelSize; p++)
        {
            for (int y = 0; y < h; y++)
            {
                int dst = src + y * stride + p;
                for (int x = 0; x < w; x++)
                {
                    input[dst] = copy[i++];
                    dst += pixelSize;
                }
            }
        }
    }

    private static byte[] Unpack(
        IBinarySource s, int dataOff, int packedSize, int packType, int outLen, long maxBytes, CancellationToken ct)
    {
        int target = Size(outLen, maxBytes);
        byte[] packed = Bytes(s, dataOff, packedSize, maxBytes, ct);
        if (packType == 1)
        {
            Require(packed.Length >= target, "Truncated uncompressed IAF bitmap.");
            return packed.Length == target ? packed : packed[..target];
        }
        if (packType == 0)
            return Wave7Batch1Helper.UnpackLzssToEnd(packed, target, ct, frameFill: 0, initPos: 0xFEE);

        bool rleV2 = packed.Length >= 4 && U32(packed, 0) == 0x014D0142u;
        byte[] output = new byte[target];
        int src = 0, dst = 0;
        while (dst < target && src < packed.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (rleV2)
            {
                Bounds(src, 2, packed.Length);
                byte v = packed[src++];
                int count = Math.Min(packed[src++], target - dst);
                output.AsSpan(dst, count).Fill(v);
                dst += count;
            }
            else
            {
                byte ctl = packed[src++];
                if (ctl == 0)
                {
                    Require(src < packed.Length, "Truncated IAF RLE literal count.");
                    int count = Math.Min(packed[src++], target - dst);
                    Bounds(src, count, packed.Length);
                    Buffer.BlockCopy(packed, src, output, dst, count);
                    src += count;
                    dst += count;
                }
                else
                {
                    Require(src < packed.Length, "Truncated IAF RLE run byte.");
                    byte v = packed[src++];
                    int count = Math.Min(ctl, target - dst);
                    output.AsSpan(dst, count).Fill(v);
                    dst += count;
                }
            }
        }
        return output;
    }
}
