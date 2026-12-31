// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Silky/ImageMMO.cs, ImageGRD.cs, ImageIGF.cs, ImageMFG.cs, ImageMSK.cs, ImageZIT.cs
namespace GalForge.Engines.Classic;

public sealed class SilkyMmoImageDecoder() : ClassicImage("image.silky.mmo", "Silky's MMO", "Silky's", ".mmo")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MMO "u8);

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
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CMP_"u8);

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
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ZEUS"u8);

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
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x5F47464Du, 0x4147464Du, 0x4347464Du]);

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

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("Rmsk"u8);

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
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x1803545Au, 0x2084545Au, 0x8803545Au]);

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
