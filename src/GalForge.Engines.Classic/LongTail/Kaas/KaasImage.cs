// Format references (MIT): GARbro-Mod ArcFormats/Kaas/ImageKAAS.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class KaasPicImage()
    : ClassicImage("image.kaas.pic", "KAAS PIC Image", "Kaas", ".pic", "")
{
    private static readonly byte[] ScrambleTable =
    [
        0x29, 0x23, 0xBE, 0x84, 0xE1, 0x6C, 0xD6, 0xAE, 0x52, 0x90, 0x49, 0xF1, 0xF1, 0xBB, 0xE9, 0xEB,
        0xB3, 0xA6, 0xDB, 0x3C, 0x87, 0x0C, 0x3E, 0x99, 0x24, 0x5E, 0x0D, 0x1C, 0x06, 0xB7, 0x47, 0xDE,
        0xB3, 0x12, 0x4D, 0xC8, 0x43, 0xBB, 0x8B, 0xA6, 0x1F, 0x03, 0x5A, 0x7D, 0x09, 0x38, 0x25, 0x1F,
        0x5D, 0xD4, 0xCB, 0xFC, 0x96, 0xF5, 0x45, 0x3B, 0x13, 0x0D, 0x89, 0x0A, 0x1C, 0xDB, 0xAE, 0x32,
        0x20, 0x9A, 0x50, 0xEE, 0x40, 0x78, 0x36, 0xFD, 0x12, 0x49, 0x32, 0xF6, 0x9E, 0x7D, 0x49, 0xDC,
        0xAD, 0x4F, 0x14, 0xF2, 0x44, 0x40, 0x66, 0xD0, 0x6B, 0xC4, 0x30, 0xB7, 0x32, 0x3B, 0xA1, 0x22,
        0xF6, 0x22, 0x91, 0x9D, 0xE1, 0x8B, 0x1F, 0xDA, 0xB0, 0xCA, 0x99, 0x02, 0xB9, 0x72, 0x9D, 0x49,
        0x2C, 0x80, 0x7E, 0xC5, 0x99, 0xD5, 0xE9, 0x80, 0xB2, 0xEA, 0xC9, 0xCC, 0x53, 0xBF, 0x67, 0xD6,
        0xBF, 0x14, 0xD6, 0x7E, 0x2D, 0xDC, 0x8E, 0x66, 0x83, 0xEF, 0x57, 0x49, 0x61, 0xFF, 0x69, 0x8F,
        0x61, 0xCD, 0xD1, 0x1E, 0x9D, 0x9C, 0x16, 0x72, 0x72, 0xE6, 0x1D, 0xF0, 0x84, 0x4F, 0x4A, 0x77,
        0x02, 0xD7, 0xE8, 0x39, 0x2C, 0x53, 0xCB, 0xC9, 0x12, 0x1E, 0x33, 0x74, 0x9E, 0x0C, 0xF4, 0xD5,
        0xD4, 0x9F, 0xD4, 0xA4, 0x59, 0x7E, 0x35, 0xCF, 0x32, 0x22, 0xF4, 0xCC, 0xCF, 0xD3, 0x90, 0x2D,
        0x48, 0xD3, 0x8F, 0x75, 0xE6, 0xD9, 0x1D, 0x2A, 0xE5, 0xC0, 0xF7, 0x2B, 0x78, 0x81, 0x87, 0x44,
        0x0E, 0x5F, 0x50, 0x00, 0xD4, 0x61, 0x8D, 0xBE, 0x7B, 0x05, 0x15, 0x07, 0x3B, 0x33, 0x82, 0x1F,
        0x18, 0x70, 0x92, 0xDA, 0x64, 0x54, 0xCE, 0xB1, 0x85, 0x3E, 0x69, 0x15, 0xF8, 0x46, 0x6A, 0x04,
        0x96, 0x73, 0x0E, 0xD9, 0x16, 0x2F, 0x67, 0x68, 0xD4, 0xF7, 0x4A, 0x4A, 0xD0, 0x57, 0x68, 0x76,
        0xFA, 0x16, 0xBB, 0x11, 0xAD, 0xAE, 0x24, 0x88, 0x79, 0xFE, 0x52, 0xDB, 0x25, 0x43, 0xE5, 0x3C,
        0xF4, 0x45, 0xD3, 0xD8, 0x28, 0xCE, 0x0B, 0xF5, 0xC5, 0x60, 0x59, 0x3D, 0x97, 0x27, 0x8A, 0x59,
        0x76, 0x2D, 0xD0, 0xC2, 0xC9, 0xCD, 0x68, 0xD4, 0x49, 0x6A, 0x79, 0x25, 0x08, 0x61, 0x40, 0x14,
        0xB1, 0x3B, 0x6A, 0xA5, 0x11, 0x28, 0xC1, 0x8C, 0xD6, 0xA9, 0x0B, 0x87, 0x97, 0x8C, 0x2F, 0xF1,
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string ext = Path.GetExtension(name);
        if (!ext.Equals("", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".pic", StringComparison.OrdinalIgnoreCase))
            return false;
        if (Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 0x12 || l.MaxProbeBytes < 0x12) return false;
        return TryParseHeader(s, l, out _, out _, out _, out _, out _, out _, out _);
    }

    private static bool TryParseHeader(
        IBinarySource s,
        ResourceLimits l,
        out int mode,
        out int key,
        out int width,
        out int height,
        out long comp1,
        out long comp2,
        out long comp3)
    {
        mode = key = width = height = 0;
        comp1 = comp2 = comp3 = 0;
        byte[] hdr = s.ReadBytesAt(0, 0x12);
        mode = hdr[0];
        if (mode is not (5 or 6 or 8 or 9)) return false;
        key = hdr[1];
        width = U16(hdr, 2);
        height = U16(hdr, 4);
        if (U16(hdr, 6) != 0) return false;
        if (width is <= 0 or > 4096 || height is <= 0 or > 4096) return false;
        if (width > l.MaxImageDimension || height > l.MaxImageDimension) return false;
        if ((long)width * height * 4 > l.MaxDecodedImageBytes) return false;

        if (mode == 6)
            return s.Length == 0x12L + (long)width * height * 3L;

        comp1 = U32(hdr, 8);
        comp2 = U32(hdr, 12);
        if (comp1 <= 0 || comp2 <= 0 || 0x12L + comp1 + comp2 >= s.Length) return false;
        comp3 = s.Length - (0x12L + comp1 + comp2);
        return comp3 > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var (w, h, bgr) = DecodeRawBgr24(s, c);
        byte[] rgba = ClassicWave4Helper.Bgr24ToRgba(bgr, w, h, checked(w * 3));
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    internal static (int Width, int Height, byte[] Bgr24) DecodeRawBgr24(IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out int mode, out int key, out int w, out int h,
            out long comp1, out long comp2, out long comp3), "Invalid KAAS PIC header.");
        Pixels(w, h, c.Limits);
        int bgrLen = Size(checked((long)w * h * 3), c.Limits.MaxMemoryCacheBytes);

        if (mode == 6)
        {
            byte[] output = Bytes(s, 0x12, bgrLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            int convBase = key & 0x3F;
            for (int i = 0; i < output.Length; i++)
                output[i] = unchecked((byte)(output[i] - ScrambleTable[convBase + (i & 0xFF)]));
            return (w, h, output);
        }

        byte[] c0 = Bytes(s, 0x12, comp1, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] c1 = Bytes(s, 0x12 + comp1, comp2, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] c2 = Bytes(s, 0x12 + comp1 + comp2, comp3, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int workLen = Size(checked(((long)w * h + 96) * 3), c.Limits.MaxMemoryCacheBytes);
        byte[] work = new byte[workLen];

        switch (mode)
        {
            case 5: Unpack5(c0, c1, c2, work, c.CancellationToken); break;
            case 8: Unpack8(c0, c1, c2, work, c.CancellationToken); break;
            case 9: Unpack9(c0, c1, c2, work, c.CancellationToken); break;
        }
        return (w, h, work.Length == bgrLen ? work : work[..bgrLen]);
    }

    private static void Unpack5(byte[] c0, byte[] c1, byte[] c2, byte[] dstBuf, CancellationToken ct)
    {
        int src0 = 0, src1 = 0, src2 = 0, dst = 0, ctl = 1;
        while (dst < dstBuf.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (ctl == 1)
            {
                if (src0 == c0.Length) break;
                ctl = c0[src0++] | 0x100;
            }
            int type = ctl & 3;
            ctl >>= 2;
            switch (type)
            {
                case 0:
                    Require(src1 < c1.Length, "Truncated KAAS mode5 literal.");
                    dstBuf[dst++] = c1[src1++];
                    break;
                case 1:
                {
                    Bounds(src2 / 2, 1, c2.Length);
                    Require(src1 < c1.Length, "Truncated KAAS mode5 match1.");
                    int count = ((c2[src2 / 2] >> (4 * (src2 & 1))) & 0xF) + 2;
                    src2++;
                    int offset = c1[src1++] + 2;
                    Wave7Batch1Helper.CopyOverlapped(dstBuf, dst - offset, dst, count);
                    dst += count;
                    break;
                }
                case 2:
                {
                    Bounds(src1, 2, c1.Length);
                    int code = U16(c1, src1);
                    if (code == 0) return;
                    src1 += 2;
                    int offset = (code & 0xFFF) + 2;
                    int count = (code >> 12) + 2;
                    Wave7Batch1Helper.CopyOverlapped(dstBuf, dst - offset, dst, count);
                    dst += count;
                    break;
                }
                default:
                {
                    Bounds(src2 / 2, 1, c2.Length);
                    Bounds(src1, 2, c1.Length);
                    int offset = (((c2[src2 / 2] << (4 * (2 - (src2 & 1)))) & 0xF00) | c1[src1]) + 2;
                    int count = c1[src1 + 1] + 18;
                    src2++;
                    src1 += 2;
                    Wave7Batch1Helper.CopyOverlapped(dstBuf, dst - offset, dst, count);
                    dst += count;
                    break;
                }
            }
        }
    }

    private static void Unpack8(byte[] c0, byte[] c1, byte[] c2, byte[] dstBuf, CancellationToken ct)
    {
        int src0 = 0, src1 = 0, src2 = 0, dst = 0;
        while (dst < dstBuf.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Bounds(src0 / 8, 1, c0.Length);
            int type = (c0[src0 / 8] >> (src0 & 6)) & 3;
            src0 += 2;
            if (type == 0)
            {
                Bounds(src1, 3, c1.Length);
                Bounds(dst, 3, dstBuf.Length);
                dstBuf[dst++] = c1[src1++];
                dstBuf[dst++] = c1[src1++];
                dstBuf[dst++] = c1[src1++];
                continue;
            }
            int count, offset;
            if (type == 1)
            {
                Bounds(src1, 1, c1.Length);
                Bounds(src2 / 2, 1, c2.Length);
                int code = c1[src1++] + ((c2[src2 / 2] << (4 * (2 - (src2 & 1)))) & 0xF00);
                src2++;
                count = ((code >> 10) + 1) * 3;
                offset = ((code & 0x3FF) + 1) * 3;
            }
            else if (type == 2)
            {
                Bounds(src1, 2, c1.Length);
                int code = U16(c1, src1);
                src1 += 2;
                count = ((code >> 14) + 1) * 3;
                offset = ((code & 0x3FFF) + 1) * 3;
            }
            else
            {
                Bounds(src2 / 2, 1, c2.Length);
                Bounds(src1, 2, c1.Length);
                int code = ((c2[src2 / 2] << (4 * (4 - (src2 & 1)))) & 0xF0000) | U16(c1, src1);
                if (code == 0) break;
                src1 += 2;
                src2++;
                count = ((code >> 14) + 5) * 3;
                offset = ((code & 0x3FFF) + 1) * 3;
            }
            Wave7Batch1Helper.CopyOverlapped(dstBuf, dst - offset, dst, count);
            dst += count;
        }
    }

    private static void Unpack9(byte[] c0, byte[] c1, byte[] c2, byte[] dstBuf, CancellationToken ct)
    {
        int src0 = 0, src1 = 0, src2 = 0, dst = 0;
        while (dst < dstBuf.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Bounds(src0 / 8, 1, c0.Length);
            int type = (c0[src0 / 8] >> (src0 & 6)) & 3;
            src0 += 2;
            if (type == 0)
            {
                Bounds(src0 / 8, 1, c0.Length);
                int count = (((c0[src0 / 8] >> (src0 & 6)) & 3) + 1) * 3;
                src0 += 2;
                Bounds(src1, count, c1.Length);
                Bounds(dst, count, dstBuf.Length);
                Buffer.BlockCopy(c1, src1, dstBuf, dst, count);
                dst += count;
                src1 += count;
                continue;
            }
            int count2, offset;
            if (type == 1)
            {
                Bounds(src1, 1, c1.Length);
                Bounds(src2 / 2, 1, c2.Length);
                int code = c1[src1++] + ((c2[src2 / 2] << (4 * (2 - (src2 & 1)))) & 0xF00);
                src2++;
                count2 = ((code >> 10) + 1) * 3;
                offset = ((code & 0x3FF) + 1) * 3;
            }
            else if (type == 2)
            {
                Bounds(src1, 2, c1.Length);
                int code = U16(c1, src1);
                src1 += 2;
                count2 = ((code >> 14) + 1) * 3;
                offset = ((code & 0x3FFF) + 1) * 3;
            }
            else
            {
                Bounds(src2 / 2, 1, c2.Length);
                Bounds(src1, 2, c1.Length);
                int code = ((c2[src2 / 2] << (4 * (4 - (src2 & 1)))) & 0xF0000) | U16(c1, src1);
                if (code == 0) break;
                src1 += 2;
                src2++;
                count2 = ((code >> 14) + 5) * 3;
                offset = ((code & 0x3FFF) + 1) * 3;
            }
            Wave7Batch1Helper.CopyOverlapped(dstBuf, dst - offset, dst, count2);
            dst += count2;
        }
    }
}
