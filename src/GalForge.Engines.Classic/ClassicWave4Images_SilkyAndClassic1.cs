// Format references: GARbro-Mod (MIT, morkt) ArcFormats/Silky/ImageMMO.cs, ImageGRD.cs, ImageIGF.cs,
// ImageMFG.cs, ImageMSK.cs, ImageZIT.cs, Basil/ImageBCF.cs, Basil/ImageNG3.cs,
// BlackRainbow/ImageBMD.cs, BlackRainbow/ImageBMZ.cs, Cadath/ImageCGF.cs, Eushully/ImageGP.cs.

namespace GalForge.Engines.Classic;

public sealed class SilkyMmoImageDecoder() : ClassicImage("image.silky.mmo", "Silky's MMO", "Silky's", ".mmo")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x2C || s.Length < 0x2C || !Magic(s, "MMO "u8)) return false;
        int x0 = s.ReadInt32LE(4), y0 = s.ReadInt32LE(8);
        int x1 = s.ReadInt32LE(0xC), y1 = s.ReadInt32LE(0x10);
        uint cw = s.ReadUInt32LE(0x1C), ch = s.ReadUInt32LE(0x20);
        return x1 > x0 && y1 > y0 && cw > 0 && ch > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x28, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int ox = I32(h, 4), oy = I32(h, 8);
        int innerW = I32(h, 0xC) - ox, innerH = I32(h, 0x10) - oy;
        int canvasW = (int)U32(h, 0x1C), canvasH = (int)U32(h, 0x20);
        Pixels(innerW, innerH, c.Limits);
        Pixels(canvasW, canvasH, c.Limits);
        byte[] packed = Bytes(s, 0x28, Size(s.Length - 0x28, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bgr = SilkyAkbImageDecoder.DecodeTopDownRaw(packed, innerW, innerH, 3, c.CancellationToken);
        byte[] rgba = ClassicWave4Helper.Bgr24ToRgba(bgr, innerW, innerH, innerW * 3);
        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(innerW, innerH, rgba) { OffsetX = ox, OffsetY = oy, CanvasWidth = canvasW, CanvasHeight = canvasH }
        ]));
    }
}

public sealed class SilkyGrdImageDecoder() : ClassicImage("image.silky.grd", "Silky's GRD", "Silky's", ".grd")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 16 || s.Length < 16 || !Magic(s, "CMP_"u8)) return false;
        int take = (int)Math.Min(s.Length - 12, Math.Min(limits.MaxProbeBytes - 12, 64));
        byte[] sample = new byte[take];
        s.ReadExactlyAt(12, sample);
        byte[] head = ClassicWave4Helper.UnpackLzss(sample, 4, 64, CancellationToken.None, frameFill: 0x20);
        return head.Length >= 2 && head[0] == (byte)'B' && head[1] == (byte)'M';
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] packed = Bytes(s, 12, Size(s.Length - 12, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        uint expected = s.ReadUInt32LE(8);
        int outLen = expected > 0 && expected <= c.Limits.MaxDecodedImageBytes
            ? (int)expected
            : UnpackSize(packed, c.Limits.MaxDecodedImageBytes);
        byte[] bmp = ClassicWave4Helper.UnpackLzss(packed, outLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken, frameFill: 0x20);
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static int UnpackSize(byte[] packed, long maxBytes)
    {
        byte[] head = ClassicWave4Helper.UnpackLzss(packed, 6, 64, CancellationToken.None, frameFill: 0x20);
        Require(head.Length >= 6 && head[0] == (byte)'B' && head[1] == (byte)'M', "GRD payload is not BMP.");
        return Size(BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(2, 4)), maxBytes);
    }
}

public sealed class SilkyIgfImageDecoder() : ClassicImage("image.silky.igf", "Silky's IGF", "Silky's", ".igf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x14 || s.Length < 0x14 || !Magic(s, "ZEUS"u8)) return false;
        uint w = s.ReadUInt32LE(4), h = s.ReadUInt32LE(8);
        int bpp = s.ReadUInt8(0x10);
        if (bpp == 0) bpp = 32;
        return w > 0 && h > 0 && bpp is 8 or 24 or 32;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x14, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int w = (int)U32(h, 4), ht = (int)U32(h, 8);
        int unpackedSize = I32(h, 0x0C);
        int flags = I32(h, 0x10);
        int bpp = flags & 0xFF;
        if (bpp == 0) bpp = 32;
        Require(bpp is 8 or 24 or 32, $"Unsupported IGF bit depth {bpp}.");
        Pixels(w, ht, c.Limits);
        int stride = checked(w * (bpp / 8));
        int expected = checked(stride * ht);
        byte[] raw;
        if ((flags & unchecked((int)0x80000000)) != 0)
        {
            byte[] packed = Bytes(s, 0x14, Size(s.Length - 0x14, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            raw = ClassicWave4Helper.UnpackLzss(packed, Math.Max(unpackedSize, expected), c.Limits.MaxDecodedImageBytes, c.CancellationToken, frameFill: 0x20);
        }
        else
        {
            raw = Bytes(s, 0x14, expected, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }
        byte[] rgba = bpp switch
        {
            24 => ClassicWave4Helper.Bgr24ToRgba(raw, w, ht, stride, flipVertical: true),
            32 => ClassicWave4Helper.BgraToRgba(raw, w, ht, stride, flipVertical: true),
            _ => ClassicWave4Helper.Gray8ToRgba(raw, w, ht, stride, flipVertical: true),
        };
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}

public sealed class SilkyMfgImageDecoder() : ClassicImage("image.silky.mfg", "Silky's MFG", "Silky's", ".mfp", ".mfg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x14 || s.Length < 0x14) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x5F47464Du or 0x4147464Du or 0x4347464Du)) return false; // "MFG_", "MFGA", "MFGC"
        uint dataSize = s.ReadUInt32LE(4), w = s.ReadUInt32LE(8), h = s.ReadUInt32LE(0xC), stride = s.ReadUInt32LE(0x10);
        return w > 0 && h > 0 && stride >= w && (long)stride * h == dataSize;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x14, c.Limits.MaxMetadataBytes, c.CancellationToken);
        byte id = hdr[3];
        int w = (int)U32(hdr, 8), h = (int)U32(hdr, 0xC), stride = (int)U32(hdr, 0x10);
        Pixels(w, h, c.Limits);
        int bpp = checked((int)((long)stride * 8 / w));
        Require(bpp is 24 or 32, $"Unsupported MFG bit depth {bpp}.");
        long pos = 0x14;
        if (id != (byte)'_')
        {
            for (int y = 0; y < h; y++)
            {
                Bounds(pos, 4, s.Length);
                uint n = s.ReadUInt32LE(pos);
                pos = checked(pos + 4L + n * 8L);
            }
        }
        byte[] raw = Bytes(s, pos, Size((long)stride * h, c.Limits.MaxDecodedImageBytes), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        byte[] rgba = bpp == 24
            ? ClassicWave4Helper.Bgr24ToRgba(raw, w, h, stride)
            : ClassicWave4Helper.BgraToRgba(raw, w, h, stride);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class SilkyRmskImageDecoder() : ClassicImage("image.silky.rmsk", "Silky's RMSK", "Silky's", ".msk")
{
    private static readonly int[] Offset8 = [-1, -2, -4, -6, -8, -12, -16, -20];
    private static readonly int[] Offset16 = [-20, -16, -12, -8, -6, -4, -2, -1, 0, 1, 2, 4, 6, 8, 12, 16];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x0E && s.Length >= 0x0E && Magic(s, "Rmsk"u8)
        && s.ReadUInt16LE(8) > 0 && s.ReadUInt16LE(10) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x0E, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int ox = BinaryPrimitives.ReadInt16LittleEndian(h.AsSpan(4, 2));
        int oy = BinaryPrimitives.ReadInt16LittleEndian(h.AsSpan(6, 2));
        int w = U16(h, 8), ht = U16(h, 10), flag = h[0x0C];
        Pixels(w, ht, c.Limits);
        byte[] data = Bytes(s, 0x0E, Size(s.Length - 0x0E, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] output = new byte[checked(w * ht)];
        long bitPos = 0, totalBits = data.LongLength * 8;

        int NextBit()
        {
            Require(bitPos < totalBits, "Truncated RMSK stream.");
            int b = (data[bitPos >> 3] >> (7 - (int)(bitPos & 7))) & 1;
            bitPos++;
            return b;
        }
        int GetBits(int count)
        {
            int v = 0;
            for (int i = 0; i < count; i++) v = (v << 1) | NextBit();
            return v;
        }
        int ReadCount()
        {
            if (NextBit() == 1) return NextBit() + 2;
            if (NextBit() == 1) return GetBits(2) + 4;
            if (NextBit() == 1) return GetBits(3) + 8;
            if (NextBit() == 1) return GetBits(6) + 16;
            if (NextBit() == 1) return GetBits(8) + 80;
            return GetBits(10) + 336;
        }

        if ((flag & 1) == 0)
        {
            int line = w * (ht - 1);
            for (int y = 0; y < ht; y++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int dst = line, col = w;
                while (col > 0)
                {
                    if (NextBit() == 0)
                    {
                        int src;
                        if (NextBit() == 1)
                            src = NextBit() == 0 ? dst + Offset8[GetBits(3)] : w + dst + Offset16[GetBits(4)];
                        else
                        {
                            src = dst + w * (NextBit() == 1 ? NextBit() + 2 : GetBits(2) + 4) + Offset16[GetBits(4)];
                        }
                        int count = ReadCount();
                        Require(count <= col, "RMSK v0 run overflow.");
                        for (int i = 0; i < count; i++)
                        {
                            output[dst++] = (uint)src < (uint)output.Length ? output[src] : (byte)0;
                            src++;
                        }
                        col -= count;
                    }
                    else
                    {
                        output[dst++] = (byte)GetBits(8);
                        col--;
                    }
                }
                line -= w;
            }
        }
        else
        {
            int colStart = w * (ht - 1);
            for (int x = 0; x < w; x++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int dst = colStart, rem = ht;
                while (rem > 0)
                {
                    if (NextBit() != 0)
                    {
                        output[dst] = (byte)GetBits(8);
                        dst -= w;
                        rem--;
                    }
                    else
                    {
                        int src;
                        if (NextBit() == 1)
                            src = NextBit() == 0 ? dst - w * Offset8[GetBits(3)] : dst - 1 - w * Offset16[GetBits(4)];
                        else if (NextBit() == 1)
                            src = dst - 2 - NextBit() - w * Offset16[GetBits(4)];
                        else
                            src = dst - 4 - GetBits(2) - w * Offset16[GetBits(4)];
                        int count = ReadCount();
                        Require(count <= rem, "RMSK v1 run overflow.");
                        for (int i = 0; i < count; i++)
                        {
                            output[dst] = (uint)src < (uint)output.Length ? output[src] : (byte)0;
                            src -= w;
                            dst -= w;
                        }
                        rem -= count;
                    }
                }
                colStart++;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, ht, ClassicWave4Helper.Gray8ToRgba(output, w, ht, w, flipVertical: true)) { OffsetX = ox, OffsetY = oy }
        ]));
    }
}

public sealed class SilkyZitImageDecoder() : ClassicImage("image.silky.zit", "Silky's ZIT", "Silky's", ".zit")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x10 || s.Length < 0x10) return false;
        uint sig = s.ReadUInt32LE(0);
        return sig is 0x1803545Au or 0x2084545Au or 0x8803545Au
            && s.ReadUInt16LE(8) > 0 && s.ReadUInt16LE(10) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x10, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int type = U16(h, 2), colors = U16(h, 4), w = U16(h, 8), ht = U16(h, 10);
        int outLen = Pixels(w, ht, c.Limits);
        int pixelCount = checked(w * ht);
        byte[] rgba = new byte[outLen];
        if (type == 0x1803)
        {
            byte[] raw = Bytes(s, 0x10, checked(pixelCount * 3), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            for (int i = 0; i < pixelCount; i++)
            {
                byte b = raw[i * 3], g = raw[i * 3 + 1], r = raw[i * 3 + 2];
                if (b == 0 && g == 0xFF && r == 0) { rgba[i * 4] = 0; rgba[i * 4 + 1] = 0xFF; rgba[i * 4 + 2] = 0; rgba[i * 4 + 3] = 0; }
                else { rgba[i * 4] = r; rgba[i * 4 + 1] = g; rgba[i * 4 + 2] = b; rgba[i * 4 + 3] = 0xFF; }
            }
        }
        else if (type == 0x2084)
        {
            byte[] raw = Bytes(s, 0x10, outLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            rgba = ClassicWave4Helper.BgraToRgba(raw, w, ht, w * 4);
        }
        else if (type == 0x8803)
        {
            Require(colors > 0 && colors <= 256, "Invalid ZIT palette count.");
            byte[] pal = Bytes(s, 0x10, colors * 3, c.Limits.MaxMetadataBytes, c.CancellationToken);
            byte[] idx = Bytes(s, 0x10L + colors * 3, pixelCount, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            for (int i = 0; i < pixelCount; i++)
            {
                int ci = idx[i];
                Require(ci < colors, "ZIT palette index out of range.");
                byte b = pal[ci * 3], g = pal[ci * 3 + 1], r = pal[ci * 3 + 2];
                if (b == 0 && g == 0xFF && r == 0) { rgba[i * 4] = 0; rgba[i * 4 + 1] = 0xFF; rgba[i * 4 + 2] = 0; rgba[i * 4 + 3] = 0; }
                else { rgba[i * 4] = r; rgba[i * 4 + 1] = g; rgba[i * 4 + 2] = b; rgba[i * 4 + 3] = 0xFF; }
            }
        }
        else throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported ZIT type 0x{type:X4}.");
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}

public sealed class BasilBcfImageDecoder() : ClassicImage("image.basil.bcf", "BasiL BCF", "BasiL", ".bcf")
{
    private static readonly byte[] ShiftTable = [3, 4, 5, 6, 7];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x20 && s.Length >= 0x20 && Magic(s, "BCF\0"u8)
        && s.ReadUInt16LE(4) > 0 && s.ReadUInt16LE(6) > 0 && s.ReadUInt8(0xC) < 5 && s.ReadUInt8(0xD) < 5;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x20, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int w = U16(h, 4), ht = U16(h, 6), stride = I32(h, 8);
        int dShift = h[0xC], aShift = h[0xD];
        uint dOff = U32(h, 0x10), dbOff = U32(h, 0x14), aOff = U32(h, 0x18), abOff = U32(h, 0x1C);
        Require(dShift < 5 && aShift < 5 && stride >= w * 3);
        Pixels(w, ht, c.Limits);
        uint dataEnd = aOff == 0 ? (uint)s.Length : aOff;
        Require(dbOff < dataEnd && dOff < dbOff);
        byte[] dBits = Bytes(s, dbOff, Size(dataEnd - dbOff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] dData = Bytes(s, dOff, Size(dbOff - dOff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bgr = new byte[Size((long)stride * ht, c.Limits.MaxDecodedImageBytes)];
        UnpackLz(dData, dBits, ShiftTable[dShift], bgr);

        if (aOff == 0)
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, ClassicWave4Helper.Bgr24ToRgba(bgr, w, ht, stride, flipVertical: true))]));

        Require(abOff < s.Length && aOff < abOff);
        byte[] aBits = Bytes(s, abOff, Size(s.Length - abOff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] aData = Bytes(s, aOff, Size(abOff - aOff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] alpha = new byte[checked(w * ht)];
        UnpackLz(aData, aBits, ShiftTable[aShift], alpha);
        byte[] rgba = ClassicWave4Helper.Bgr24ToRgba(bgr, w, ht, stride, flipVertical: true);
        for (int y = 0; y < ht; y++)
        for (int x = 0; x < w; x++)
            rgba[(y * w + x) * 4 + 3] = alpha[(ht - 1 - y) * w + x];
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }

    private static void UnpackLz(byte[] data, byte[] bits, int shift, byte[] output)
    {
        int src = 0, dst = 0, bitSrc = 0;
        byte mask = 1;
        int lenMask = ~(-1 << shift);
        while (dst < output.Length)
        {
            Bounds(bitSrc, 1, bits.Length);
            if ((mask & bits[bitSrc]) != 0)
            {
                Bounds(src, 2, data.Length);
                ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(src, 2));
                src += 2;
                int count = (v & lenMask) + 3;
                int offset = (v >> shift) + 1;
                Require(offset <= dst, "BCF back-reference out of range.");
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    output[dst] = output[dst - offset];
                    dst++;
                }
            }
            else
            {
                Bounds(src, 1, data.Length);
                output[dst++] = data[src++];
            }
            mask <<= 1;
            if (mask == 0) { bitSrc++; mask = 1; }
        }
    }
}

public sealed class BasilNg3ImageDecoder() : ClassicImage("image.basil.ng3", "BasiL NG3", "BasiL", ".ng3")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0xC && s.Length >= 0xC + 768 && Magic(s, "NG3\0"u8)
        && s.ReadUInt32LE(4) > 0 && s.ReadUInt32LE(8) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0xC, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int w = (int)U32(h, 4), ht = (int)U32(h, 8);
        Pixels(w, ht, c.Limits);
        byte[] pal = Bytes(s, 0xC, 768, c.Limits.MaxMetadataBytes, c.CancellationToken);
        byte[] data = Bytes(s, 0xC + 768, Size(s.Length - (0xC + 768), c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int stride = checked(w * 3);
        byte[] bgr = new byte[Size((long)stride * ht, c.Limits.MaxDecodedImageBytes)];
        int src = 0, dst = 0;
        while (dst < bgr.Length && src < data.Length)
        {
            byte ctl = data[src++];
            if (ctl == 1 && src < data.Length)
            {
                int ci = data[src++] * 3;
                if (dst + 3 <= bgr.Length) { bgr[dst++] = pal[ci]; bgr[dst++] = pal[ci + 1]; bgr[dst++] = pal[ci + 2]; }
            }
            else if (ctl == 2 && src + 1 < data.Length)
            {
                int ci = data[src++] * 3;
                int count = data[src++];
                for (int i = 0; i < count && dst + 3 <= bgr.Length; i++)
                { bgr[dst++] = pal[ci]; bgr[dst++] = pal[ci + 1]; bgr[dst++] = pal[ci + 2]; }
            }
            else
            {
                bgr[dst++] = ctl;
                for (int i = 0; i < 2 && src < data.Length && dst < bgr.Length; i++) bgr[dst++] = data[src++];
            }
        }
        Require(dst == bgr.Length, "Truncated NG3 image.");
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, ClassicWave4Helper.Bgr24ToRgba(bgr, w, ht, stride, flipVertical: true))]));
    }
}

public sealed class BlackRainbowBmdImageDecoder() : ClassicImage("image.blackrainbow.bmd", "BlackRainbow BMD", "BlackRainbow", ".bmd")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x14 && s.Length >= 0x14 && Magic(s, "_BMD"u8)
        && s.ReadUInt32LE(8) > 0 && s.ReadUInt32LE(12) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x14, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int packedLen = Size(U32(h, 4), c.Limits.MaxMemoryCacheBytes);
        int w = (int)U32(h, 8), ht = (int)U32(h, 12);
        bool hasAlpha = I32(h, 0x10) != 0;
        int outLen = Pixels(w, ht, c.Limits);
        byte[] packed = Bytes(s, 0x14, packedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bgra = ClassicWave4Helper.UnpackLzss(packed, outLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, ht, ClassicWave4Helper.BgraToRgba(bgra, w, ht, w * 4, opaque: !hasAlpha))
        ]));
    }
}

public sealed class BlackRainbowBmzImageDecoder() : ClassicImage("image.blackrainbow.bmz", "BlackRainbow BMZ", "BlackRainbow", ".bmz")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 12 && s.Length >= 12 && Magic(s, "ZLC3"u8) && s.ReadUInt32LE(4) >= 14;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int expected = Size(s.ReadUInt32LE(4), c.Limits.MaxDecodedImageBytes);
        byte[] packed = Bytes(s, 8, Size(s.Length - 8, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = ClassicWave4Helper.ReadZlibBounded(packed, 0, packed.Length, expected, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        var (w, ht, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}

public sealed class CadathCgfImageDecoder() : ClassicImage("image.cadath.cgf", "Cadath CGF", "Cadath", ".cgf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 10 || s.Length < 10 || !Magic(s, "CGF\x1A"u8)) return false;
        int method = s.ReadUInt8(4), bpp = s.ReadUInt8(5);
        return method is >= 1 and <= 3 && bpp is 24 or 32 && s.ReadUInt16LE(6) > 0 && s.ReadUInt16LE(8) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 10, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int method = h[4], bpp = h[5], w = U16(h, 6), ht = U16(h, 8);
        Pixels(w, ht, c.Limits);
        int pxSize = bpp / 8;
        int planeLen = checked(w * ht);
        byte[] output = new byte[checked(planeLen * pxSize)];
        long pos = 10;
        for (int ch = 0; ch < pxSize; ch++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, s.Length);
            int chLen = I32(Bytes(s, pos, 4, 4, c.CancellationToken), 0);
            Require(chLen >= 4, "Invalid CGF channel length.");
            byte[] buf = Bytes(s, pos + 4, Size(chLen, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pos = checked(pos + 4L + chLen);
            byte[] plane;
            if (method == 1)
            {
                CadathCrypto.Decrypt(buf, 0, buf.Length);
                plane = ClassicWave4Helper.ReadZlibBounded(buf, 4, buf.Length - 4, planeLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            }
            else if (method == 2)
            {
                int unpLen = I32(buf, 0);
                Require(unpLen >= 0 && unpLen <= planeLen);
                plane = new byte[planeLen];
                int sr = 4, ds = 0; byte last = 0;
                while (ds < unpLen && sr < buf.Length)
                {
                    byte b = buf[sr++];
                    plane[ds++] = b;
                    if (b == last && sr < buf.Length)
                    {
                        int count = buf[sr++];
                        for (int i = 0; i < count && ds < unpLen; i++) plane[ds++] = b;
                    }
                    last = b;
                }
                Require(ds == unpLen, "Truncated CGF plane.");
            }
            else
            {
                plane = ClassicWave4Helper.ReadZlibBounded(buf, 4, buf.Length - 4, planeLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
                byte px = 0;
                for (int i = 0; i < plane.Length; i++) { px ^= plane[i]; plane[i] = px; }
            }
            for (int i = 0; i < planeLen; i++) output[i * pxSize + ch] = plane[i];
        }
        byte[] rgba = pxSize == 4
            ? ClassicWave4Helper.BgraToRgba(output, w, ht, w * 4)
            : ClassicWave4Helper.Bgr24ToRgba(output, w, ht, w * 3);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}

public sealed class EushullyGpImageDecoder() : ClassicImage("image.eushully.gp", "Eushully GP", "Eushully", ".gpcf", ".gp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x0D || s.Length < 0x0D) return false;
        Span<byte> h = stackalloc byte[0x0D];
        s.ReadExactlyAt(0, h);
        int alpha = h[0], method = h[1], a1 = h[2], a2 = h[3], bpp = h[4];
        if (alpha > 1 || method > 2 || a1 > 4 || a2 > 4 || !(bpp <= 16 || bpp is 24 or 32)) return false;
        int palSize = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(5, 4));
        int w = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(9, 2));
        int ht = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(11, 2));
        if (palSize <= 0 || w == 0 || ht == 0 || palSize >= s.Length) return false;
        if (bpp is > 0 and <= 8 && palSize > 0x100) return false;
        return method == 0 ? 0x0DL + (long)w * ht * 3 <= s.Length : 0x0DL + (long)palSize * 3 <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        bool hasAlpha = data[0] != 0;
        int method = data[1], elSize = data[2], pxPerEl = data[3];
        int bpp = data[4] == 0 ? 24 : data[4];
        int palSize = I32(data, 5), w = U16(data, 9), ht = U16(data, 11);
        byte[] rgba = new byte[Pixels(w, ht, c.Limits)];
        int pos = 0x0D;
        if (method == 0)
        {
            int srcLen = checked(w * ht * 3);
            Bounds(pos, srcLen, data.Length);
            for (int i = 0; i < w * ht; i++)
            {
                rgba[i * 4] = data[pos + i * 3];
                rgba[i * 4 + 1] = data[pos + i * 3 + 1];
                rgba[i * 4 + 2] = data[pos + i * 3 + 2];
                rgba[i * 4 + 3] = 255;
            }
            pos += srcLen;
        }
        else if (method == 1)
        {
            Require(palSize > 0 && elSize is > 0 and <= 4 && pxPerEl > 0);
            Bounds(pos, palSize * 3, data.Length);
            int palOff = pos; pos += palSize * 3;
            int mask = (1 << bpp) - 1;
            if (bpp == 8 && !hasAlpha && elSize == 1 && pxPerEl == 1)
            {
                Bounds(pos, checked(w * ht), data.Length);
                for (int i = 0; i < w * ht; i++)
                {
                    int ci = data[pos + i] * 3;
                    Require(ci + 3 <= palSize * 3);
                    rgba[i * 4] = data[palOff + ci];
                    rgba[i * 4 + 1] = data[palOff + ci + 1];
                    rgba[i * 4 + 2] = data[palOff + ci + 2];
                    rgba[i * 4 + 3] = 255;
                }
                pos += w * ht;
            }
            else
            {
                int dst = 0;
                Span<byte> chunk = stackalloc byte[4];
                for (int y = 0; y < ht; y++)
                {
                    int x = 0;
                    while (x < w)
                    {
                        chunk.Clear();
                        Bounds(pos, elSize, data.Length);
                        data.AsSpan(pos, elSize).CopyTo(chunk); pos += elSize;
                        int val = BinaryPrimitives.ReadInt32LittleEndian(chunk);
                        for (int i = 0; i < pxPerEl && x < w; i++, x++)
                        {
                            int ci = (val & mask) * 3;
                            Require(ci >= 0 && ci + 3 <= palSize * 3);
                            val >>= bpp;
                            rgba[dst++] = data[palOff + ci];
                            rgba[dst++] = data[palOff + ci + 1];
                            rgba[dst++] = data[palOff + ci + 2];
                            rgba[dst++] = 255;
                        }
                    }
                }
            }
        }
        else if (method == 2)
        {
            Require(palSize > 0 && elSize is > 0 and <= 4 && pxPerEl > 0);
            Bounds(pos, palSize * 3 + 12, data.Length);
            int palOff = pos; pos += palSize * 3;
            int back1 = I32(data, pos) * 3;
            int back2Raw = I32(data, pos + 4);
            int back2 = (back2Raw < 0 ? back2Raw + palSize : back2Raw) * 3;
            pos += 12;
            int mask = (1 << bpp) - 1;
            int dst = 0;
            Span<byte> chunk = stackalloc byte[4];
            for (int y = 0; y < ht; y++)
            {
                int x = 0;
                while (x < w)
                {
                    Bounds(pos, 4, data.Length);
                    ushort bgLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos, 2));
                    ushort fgLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 2, 2));
                    pos += 4;
                    int bg = (bgLen & 0x8000) == 0 ? back1 : back2;
                    bgLen &= 0x7FFF;
                    Require(bgLen + fgLen > 0 && bgLen + fgLen <= w - x);
                    Require(bg >= 0 && bg + 3 <= palSize * 3);
                    for (int i = 0; i < bgLen && x < w; i++, x++)
                    {
                        rgba[dst++] = data[palOff + bg];
                        rgba[dst++] = data[palOff + bg + 1];
                        rgba[dst++] = data[palOff + bg + 2];
                        rgba[dst++] = 255;
                    }
                    int fg = 0;
                    while (fg < fgLen && x < w)
                    {
                        chunk.Clear();
                        Bounds(pos, elSize, data.Length);
                        data.AsSpan(pos, elSize).CopyTo(chunk); pos += elSize;
                        int val = BinaryPrimitives.ReadInt32LittleEndian(chunk);
                        for (int j = 0; j < pxPerEl && x < w && fg < fgLen; j++, x++, fg++)
                        {
                            int ci = (val & mask) * 3;
                            Require(ci >= 0 && ci + 3 <= palSize * 3);
                            val >>= bpp;
                            rgba[dst++] = data[palOff + ci];
                            rgba[dst++] = data[palOff + ci + 1];
                            rgba[dst++] = data[palOff + ci + 2];
                            rgba[dst++] = 255;
                        }
                    }
                }
            }
        }
        else throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported GP method {method}.");

        if (hasAlpha && pos + 8 <= data.Length)
        {
            int aw = I32(data, pos), ah = I32(data, pos + 4); pos += 8;
            if (aw == w && ah == ht)
            {
                int idx = 3;
                while (idx < rgba.Length && pos + 2 <= data.Length)
                {
                    byte a = data[pos++];
                    int cnt = data[pos++];
                    for (int j = 0; j < cnt && idx < rgba.Length; j++, idx += 4) rgba[idx] = a;
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}
