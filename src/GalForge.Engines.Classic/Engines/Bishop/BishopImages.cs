// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

// Bishop BSG
public sealed class BishopBsgImageDecoder() : ClassicImage("image.bishop.bsg", "Bishop BSG", "Bishop", ".bsg", ".bsc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x40) return false;
        byte[] h = Bytes(s, 0, Math.Min(0x60, s.Length), 0x60);
        int baseOff = h.Length >= 0x60 && h.AsSpan(0, 16).SequenceEqual("BSS-Composition\0"u8) ? 0x20 : 0;
        if (baseOff + 0x40 > h.Length || !h.AsSpan(baseOff, 13).SequenceEqual("BSS-Graphics\0"u8)) return false;
        byte type = h[baseOff + 0x30];
        byte comp = h[baseOff + 0x31];
        int w = U16(h, baseOff + 0x16), hgt = U16(h, baseOff + 0x18);
        return type <= 2 && comp <= 2 && w > 0 && hgt > 0 && w <= l.MaxImageDimension && hgt <= l.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, Math.Min(0x60, s.Length), 0x60);
        int baseOff = h.Length >= 0x60 && h.AsSpan(0, 16).SequenceEqual("BSS-Composition\0"u8) ? 0x20 : 0;
        int unpackedSize = Size(I32(h, baseOff + 0x12), c.Limits.MaxDecodedImageBytes);
        int w = Size(U16(h, baseOff + 0x16), c.Limits.MaxImageDimension);
        int hgt = Size(U16(h, baseOff + 0x18), c.Limits.MaxImageDimension);
        int offX = BinaryPrimitives.ReadInt16LittleEndian(h.AsSpan(baseOff + 0x20, 2));
        int offY = BinaryPrimitives.ReadInt16LittleEndian(h.AsSpan(baseOff + 0x22, 2));
        int colorMode = h[baseOff + 0x30];
        int compMode = h[baseOff + 0x31];
        long dataOff = baseOff + I32(h, baseOff + 0x32);
        int dataSize = Size(I32(h, baseOff + 0x36), c.Limits.MaxMemoryCacheBytes);
        int palRel = I32(h, baseOff + 0x3A);
        Bounds(dataOff, dataSize, s.Length);

        byte[]? palette = null;
        if (colorMode == 2 && palRel != 0)
        {
            long palOff = baseOff + palRel;
            Bounds(palOff, 0x400, s.Length);
            palette = Bytes(s, palOff, 0x400, 0x400);
        }

        byte[] packed = Bytes(s, dataOff, dataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] raw = new byte[unpackedSize];
        int p = 0;
        if (compMode == 0)
        {
            if (colorMode == 1)
            {
                int dst = 0;
                for (int i = 0; i < dataSize / 3 && dst + 2 < raw.Length; i++)
                {
                    raw[dst] = packed[p++];
                    raw[dst + 1] = packed[p++];
                    raw[dst + 2] = packed[p++];
                    dst += 4;
                }
            }
            else
            {
                packed.AsSpan(0, Math.Min(packed.Length, raw.Length)).CopyTo(raw);
            }
        }
        else if (colorMode == 0)
        {
            for (int ch = 0; ch < 4; ch++) UnpackPlane(packed, ref p, raw, ch, 4, compMode == 1);
        }
        else if (colorMode == 1)
        {
            for (int ch = 0; ch < 3; ch++) UnpackPlane(packed, ref p, raw, ch, 4, compMode == 1);
        }
        else
        {
            UnpackPlane(packed, ref p, raw, 0, 1, compMode == 1);
        }

        int rgbaLen = Pixels(w, hgt, c.Limits);
        byte[] rgba = new byte[rgbaLen];
        int srcStride = colorMode == 2 ? w : w * 4;
        Require(raw.Length >= checked(hgt * srcStride), "BSG unpacked buffer smaller than image dimensions.");
        for (int y = 0; y < hgt; y++)
        {
            int sy = (hgt - 1 - y) * srcStride;
            int dy = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int di = dy + x * 4;
                if (colorMode == 2)
                {
                    byte idx = raw[sy + x];
                    if (palette is not null)
                    {
                        rgba[di] = palette[idx * 4 + 2];
                        rgba[di + 1] = palette[idx * 4 + 1];
                        rgba[di + 2] = palette[idx * 4];
                    }
                    else
                    {
                        rgba[di] = rgba[di + 1] = rgba[di + 2] = idx;
                    }
                    rgba[di + 3] = 255;
                }
                else
                {
                    int si = sy + x * 4;
                    rgba[di] = raw[si + 2];
                    rgba[di + 1] = raw[si + 1];
                    rgba[di + 2] = raw[si];
                    rgba[di + 3] = colorMode == 0 ? raw[si + 3] : (byte)255;
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, hgt, rgba) { OffsetX = offX, OffsetY = offY }]));
    }

    private static void UnpackPlane(byte[] input, ref int p, byte[] output, int plane, int pixelSize, bool rle)
    {
        if (rle)
        {
            Require(p + 4 <= input.Length, "Truncated BSG RLE length.");
            int remaining = I32(input, p);
            p += 4;
            int dst = plane;
            while (remaining > 0)
            {
                Require(p < input.Length, "Truncated BSG RLE control.");
                sbyte count = unchecked((sbyte)input[p++]);
                remaining--;
                if (count >= 0)
                {
                    for (int i = 0; i <= count; i++)
                    {
                        Require(p < input.Length && dst < output.Length, "BSG RLE literal out of bounds.");
                        output[dst] = input[p++];
                        remaining--;
                        dst += pixelSize;
                    }
                }
                else
                {
                    int run = 1 - count;
                    Require(p < input.Length, "Truncated BSG RLE repeat byte.");
                    byte v = input[p++];
                    remaining--;
                    for (int i = 0; i < run; i++)
                    {
                        Require(dst < output.Length, "BSG RLE repeat out of bounds.");
                        output[dst] = v;
                        dst += pixelSize;
                    }
                }
            }
            return;
        }

        Require(p + 5 <= input.Length, "Truncated BSG LZ header.");
        byte control = input[p++];
        int lzRemain = I32(input, p) - 5;
        p += 4;
        int lzDst = plane;
        while (lzRemain > 0)
        {
            Require(p < input.Length, "Truncated BSG LZ stream.");
            byte val = input[p++];
            lzRemain--;
            if (val == control)
            {
                Require(p < input.Length, "Truncated BSG LZ offset.");
                int offset = input[p++];
                lzRemain--;
                if (offset != control)
                {
                    Require(p < input.Length, "Truncated BSG LZ count.");
                    int count = input[p++];
                    lzRemain--;
                    if (offset > control) offset--;
                    offset *= pixelSize;
                    Require(offset > 0 && lzDst - offset >= 0, "Invalid BSG LZ back-reference.");
                    while (count-- > 0)
                    {
                        Require(lzDst < output.Length, "BSG LZ output overflow.");
                        output[lzDst] = output[lzDst - offset];
                        lzDst += pixelSize;
                    }
                    continue;
                }
            }
            Require(lzDst < output.Length, "BSG LZ output overflow.");
            output[lzDst] = val;
            lzDst += pixelSize;
        }
        for (int i = plane + pixelSize; i < output.Length; i += pixelSize)
            output[i] = unchecked((byte)(output[i] + output[i - pixelSize]));
    }
}

// Bishop GSA image (MAGIC, optional .GSA base companion blending for part overlays)
public sealed class BishopGsaImageDecoder()
    : ClassicImage("image.bishop.gsa", "Bishop GSA", "Bishop",
        ".gsa", ".g01", ".g02", ".g03", ".g04", ".g05", ".g06", ".g07", ".g08", ".g09", ".g10", ".g11", ".g12",
        ".gs1", ".gs2", ".gs3", ".gs4", ".gs5", ".gs6", ".gs7", ".gs8", ".gs9")
{
    private static readonly Regex PartFileNameRe = new(@"\.G[01S]\d$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x4D428E8Cu]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0xD8 || l.MaxProbeBytes < 0xD4 || s.ReadUInt32LE(0) != 0x4D428E8Cu) return false;
        int type = s.ReadInt32LE(0xC0);
        int w = s.ReadInt32LE(0xC4);
        int h = s.ReadInt32LE(0xC8);
        if ((type & 0x7F) is not (3 or 4)) return false;
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var overlay = DecodeSingle(data, c.Limits, c.CancellationToken);

        if (PartFileNameRe.IsMatch(name) && c.CompanionResolver is not null)
        {
            string baseName = Path.ChangeExtension(name, ".gsa");
            var opened = await c.CompanionResolver.TryOpenCompanionAsync(baseName, c).ConfigureAwait(false);
            if (opened.IsSuccess)
            {
                using var baseSrc = opened.Value;
                if (Matches(baseName, baseSrc, c.Limits))
                {
                    try
                    {
                        byte[] baseData = Bytes(baseSrc, 0, baseSrc.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                        var baseImg = DecodeSingle(baseData, c.Limits, c.CancellationToken);
                        BlendOnto(baseImg, overlay);
                        return new DecodedImageSet([baseImg]);
                    }
                    catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
                    {
                        // Return overlay standalone if companion blend fails.
                    }
                }
            }
        }
        return new DecodedImageSet([overlay]);
    }

    private static DecodedImage DecodeSingle(byte[] file, ResourceLimits limits, CancellationToken ct)
    {
        Require(file.Length >= 0xD8 && U32(file, 0) == 0x4D428E8Cu, "Invalid GSA header.");
        int type = I32(file, 0xC0);
        int width = Size(I32(file, 0xC4), limits.MaxImageDimension);
        int height = Size(I32(file, 0xC8), limits.MaxImageDimension);
        int offX = I32(file, 0xCC);
        int offY = I32(file, 0xD0);
        int rgbaLen = Pixels(width, height, limits);

        bool isV3 = type is 3 or 0x83;
        int bpp = isV3 ? 3 : 4;
        int stride = isV3 ? ((width * 3 + 3) & ~3) : (width * 4);
        int reservedLines = (height + 1) & ~1;
        byte[] output = new byte[Size(checked((long)stride * reservedLines), limits.MaxDecodedImageBytes)];
        var reader = new LsbBitReader(file, 0xD8);

        if (!isV3) ReadPlane(ref reader, output, 3, width, height, stride, bpp, ct);
        for (int plane = 0; plane < 3; plane++)
            ReadPlane(ref reader, output, plane, width, height, stride, bpp, ct);

        if ((type & 0x80) != 0)
        {
            for (int y = 0; y < height; y++)
            {
                int dst = y * stride;
                for (int x = 0; x < width; x++, dst += bpp)
                {
                    output[dst] <<= 3;
                    output[dst + 1] <<= 2;
                    output[dst + 2] <<= 2;
                }
            }
        }

        // Convert bottom-up BGR/BGRA to top-down straight-alpha RGBA8888.
        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < height; y++)
        {
            int srcRow = (height - 1 - y) * stride;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int sp = srcRow + x * bpp;
                int dp = dstRow + x * 4;
                rgba[dp] = output[sp + 2];
                rgba[dp + 1] = output[sp + 1];
                rgba[dp + 2] = output[sp];
                rgba[dp + 3] = isV3 ? (byte)255 : output[sp + 3];
            }
        }
        return new DecodedImage(width, height, rgba) { OffsetX = offX, OffsetY = offY };
    }

    private static void BlendOnto(DecodedImage baseImg, DecodedImage ovl)
    {
        int ox = ovl.OffsetX, oy = ovl.OffsetY;
        int ow = ovl.Width, oh = ovl.Height;
        int sx0 = 0, sy0 = 0;
        if (ox < 0) { sx0 = -ox; ow += ox; ox = 0; }
        if (oy < 0) { sy0 = -oy; oh += oy; oy = 0; }
        if (ox + ow > baseImg.Width) ow = baseImg.Width - ox;
        if (oy + oh > baseImg.Height) oh = baseImg.Height - oy;
        if (ow <= 0 || oh <= 0) return;

        for (int y = 0; y < oh; y++)
        {
            int sp = ((sy0 + y) * ovl.Width + sx0) * 4;
            int dp = ((oy + y) * baseImg.Width + ox) * 4;
            for (int x = 0; x < ow; x++, sp += 4, dp += 4)
            {
                int a = ovl.Pixels[sp + 3];
                if (a == 0) continue;
                if (a == 255)
                {
                    baseImg.Pixels[dp] = ovl.Pixels[sp];
                    baseImg.Pixels[dp + 1] = ovl.Pixels[sp + 1];
                    baseImg.Pixels[dp + 2] = ovl.Pixels[sp + 2];
                }
                else
                {
                    int inv = 255 - a;
                    baseImg.Pixels[dp] = (byte)((ovl.Pixels[sp] * a + baseImg.Pixels[dp] * inv) / 255);
                    baseImg.Pixels[dp + 1] = (byte)((ovl.Pixels[sp + 1] * a + baseImg.Pixels[dp + 1] * inv) / 255);
                    baseImg.Pixels[dp + 2] = (byte)((ovl.Pixels[sp + 2] * a + baseImg.Pixels[dp + 2] * inv) / 255);
                }
            }
        }
    }

    private static byte SafeGet(byte[] buf, int idx) => idx >= 0 && idx < buf.Length ? buf[idx] : (byte)0;

    private static void SafeSet(byte[] buf, int idx, byte value)
    {
        if (idx >= 0 && idx < buf.Length) buf[idx] = value;
    }

    private static void ReadPlane(ref LsbBitReader r, byte[] buf, int dstRow, int w, int h, int stride, int bpp,
        CancellationToken ct)
    {
        for (int y = 0; y < h; y += 2)
        {
            if ((y & 0x3E) == 0) ct.ThrowIfCancellationRequested();
            int dst = dstRow;
            dstRow += 2 * stride;
            for (int x = 0; x < w; x += 2)
            {
                int op = r.ReadBits(3);
                Require(op >= 0, "Truncated GSA bitstream.");
                switch (op)
                {
                    case 0:
                        SafeSet(buf, dst, SafeGet(buf, dst - bpp * 2));
                        SafeSet(buf, dst + bpp, SafeGet(buf, dst - bpp));
                        SafeSet(buf, dst + stride, SafeGet(buf, dst + stride - bpp * 2));
                        SafeSet(buf, dst + stride + bpp, SafeGet(buf, dst + stride - bpp));
                        break;
                    case 1: ReadDeltaLeft(ref r, buf, dst, stride, bpp, 1, 0); break;
                    case 2: ReadDeltaLeft(ref r, buf, dst, stride, bpp, 2, 0xFF); break;
                    case 3: ReadDeltaLeft(ref r, buf, dst, stride, bpp, 3, 0xFD); break;
                    case 4: ReadDeltaUp(ref r, buf, dst, stride, bpp, 4, 0xF9); break;
                    case 5: ReadRaw(ref r, buf, dst, stride, bpp, 6); break;
                    case 6: ReadRaw(ref r, buf, dst, stride, bpp, 7); break;
                    case 7: ReadRaw(ref r, buf, dst, stride, bpp, 8); break;
                }
                dst += bpp * 2;
            }
        }
    }

    private static void ReadDeltaLeft(ref LsbBitReader r, byte[] buf, int dst, int stride, int bpp, int count, byte bias)
    {
        int b0 = r.ReadBits(count), b1 = r.ReadBits(count), b2 = r.ReadBits(count), b3 = r.ReadBits(count);
        Require((b0 | b1 | b2 | b3) >= 0, "Truncated GSA delta block.");
        SafeSet(buf, dst, unchecked((byte)(bias + b0 + SafeGet(buf, dst - bpp * 2))));
        SafeSet(buf, dst + bpp, unchecked((byte)(bias + b1 + SafeGet(buf, dst - bpp))));
        SafeSet(buf, dst + stride, unchecked((byte)(bias + b2 + SafeGet(buf, dst + stride - bpp * 2))));
        SafeSet(buf, dst + stride + bpp, unchecked((byte)(bias + b3 + SafeGet(buf, dst + stride - bpp))));
    }

    private static void ReadDeltaUp(ref LsbBitReader r, byte[] buf, int dst, int stride, int bpp, int count, byte bias)
    {
        int b0 = r.ReadBits(count), b1 = r.ReadBits(count), b2 = r.ReadBits(count), b3 = r.ReadBits(count);
        Require((b0 | b1 | b2 | b3) >= 0, "Truncated GSA vertical delta block.");
        int prev = dst - 2 * stride;
        SafeSet(buf, dst, unchecked((byte)(bias + b0 + SafeGet(buf, prev))));
        SafeSet(buf, dst + bpp, unchecked((byte)(bias + b1 + SafeGet(buf, prev + bpp))));
        SafeSet(buf, dst + stride, unchecked((byte)(bias + b2 + SafeGet(buf, dst - stride))));
        SafeSet(buf, dst + stride + bpp, unchecked((byte)(bias + b3 + SafeGet(buf, dst - stride + bpp))));
    }

    private static void ReadRaw(ref LsbBitReader r, byte[] buf, int dst, int stride, int bpp, int count)
    {
        int b0 = r.ReadBits(count), b1 = r.ReadBits(count), b2 = r.ReadBits(count), b3 = r.ReadBits(count);
        Require((b0 | b1 | b2 | b3) >= 0, "Truncated GSA raw block.");
        SafeSet(buf, dst, (byte)b0);
        SafeSet(buf, dst + bpp, (byte)b1);
        SafeSet(buf, dst + stride, (byte)b2);
        SafeSet(buf, dst + stride + bpp, (byte)b3);
    }

    private struct LsbBitReader(byte[] data, int pos)
    {
        private int _pos = pos;
        private int _bits;
        private int _cached;

        internal int ReadBits(int count)
        {
            while (_cached < count)
            {
                if (_pos >= data.Length) return -1;
                _bits |= data[_pos++] << _cached;
                _cached += 8;
            }
            int value = _bits & ((1 << count) - 1);
            _bits >>= count;
            _cached -= count;
            return value;
        }
    }
}
