// Format references (MIT): GARbro-Mod ArcFormats/CsWare/ImageB5.cs, ImageBPC.cs & ImageGDT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class CsWareB5Image()
    : ClassicImage("image.csware.b5", "C's ware B5 Image", "CsWare", ".b5")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 10 || l.MaxProbeBytes < 8) return false;
        byte b0 = s.ReadUInt8(0), b1 = s.ReadUInt8(1), b2 = s.ReadUInt8(2), b3 = s.ReadUInt8(3);
        if (b0 != (byte)'b' || b1 != (byte)'5' || b3 != 0) return false;
        if (b2 != (byte)'w' && (!Extension(name) || b2 is not (0 or (byte)'m' or (byte)'c')))
            return false;
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(Matches(name, s, c.Limits), "Invalid B5 header.");
        bool swap = s.ReadUInt8(2) != (byte)'w';
        int width = s.ReadUInt16LE(4);
        int height = s.ReadUInt16LE(6);
        int rgbaLen = Pixels(width, height, c.Limits);

        int[] offsets = new int[128];
        int oi = 0;
        for (int x = -1; x >= -8; x--) offsets[oi++] = x;
        int rowOff = -width;
        for (int y = 8; y > 0; y--)
        {
            for (int x = 6; x >= -8; x--) offsets[oi++] = rowOff + x;
            rowOff -= width;
        }

        byte[] data = Bytes(s, 8, s.Length - 8, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        ushort[] pixels = new ushort[checked(width * height)];
        int src = 0;
        int dstRow = 0;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int dst = dstRow;
            for (int rem = width; rem > 0;)
            {
                Require(src + 1 < data.Length, "Truncated B5 image stream.");
                ushort v = (ushort)U16(data, src);
                src += 2;
                if ((v & 0x8000) != 0)
                {
                    if (swap)
                        v = (ushort)(((v | 0xFFE0) << 10) | ((v >> 10) & 0x1F) | (v & 0x3E0));
                    else
                        v &= 0x7FFF;
                    pixels[dst++] = v;
                    rem--;
                }
                else
                {
                    int count = v & 0xFF;
                    int delta = offsets[v >> 8];
                    Require(count > 0 && count <= rem && dst + delta >= 0 && dst + delta < pixels.Length,
                        "Invalid B5 backref.");
                    for (int i = 0; i < count; i++)
                    {
                        pixels[dst] = pixels[dst + delta];
                        dst++;
                    }
                    rem -= count;
                }
            }
            dstRow += width;
        }

        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < pixels.Length; i++)
        {
            ushort v = pixels[i];
            int d = i * 4;
            rgba[d] = (byte)(((v >> 10) & 0x1F) * 255 / 31);
            rgba[d + 1] = (byte)(((v >> 5) & 0x1F) * 255 / 31);
            rgba[d + 2] = (byte)((v & 0x1F) * 255 / 31);
            rgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}

internal sealed class CsWareBpcImage()
    : ClassicImage("image.csware.bpc", "C's ware BPC Bitmap", "CsWare", ".bpc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x30 || l.MaxProbeBytes < 0x10) return false;
        if (s.ReadUInt32LE(0) != 0x28u) return false;
        uint w = s.ReadUInt32LE(4);
        uint h = s.ReadUInt32LE(8);
        int bpp = s.ReadUInt16LE(0x0E);
        if (bpp is not (1 or 8 or 24)) return false;
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (bpp == 1)
        {
            long stride = (w + 7) / 8;
            return 0x28L + 8L + stride * h <= s.Length;
        }
        if (bpp == 8)
        {
            long pos = 0x28L + 1024L;
            if (pos + 6 > s.Length) return false;
            int packed = s.ReadInt32LE(pos);
            return packed >= 0 && pos + 5L + packed <= s.Length;
        }
        else
        {
            long pos = 0x28L;
            if (pos + 18 > s.Length) return false;
            long sum = (long)s.ReadInt32LE(pos) + s.ReadInt32LE(pos + 4) + s.ReadInt32LE(pos + 8);
            return sum >= 0 && pos + 18L + sum <= s.Length;
        }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(Matches(name, s, c.Limits), "Invalid BPC header.");
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int bpp = s.ReadUInt16LE(0x0E);
        int rgbaLen = Pixels(w, h, c.Limits);

        long pos = 0x28;
        byte[] palette = [];
        if (bpp <= 8)
        {
            int colors = 1 << bpp;
            palette = Bytes(s, pos, colors * 4L, 1024);
            pos += colors * 4L;
        }

        byte[] rgba = new byte[rgbaLen];
        if (bpp == 1)
        {
            int stride = w / 8;
            Require(stride > 0, "Invalid 1bpp BPC width.");
            byte[] raw = Bytes(s, pos, (long)stride * h, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int y = 0; y < h; y++)
            {
                int sr = (h - 1 - y) * stride;
                int dr = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int bit = (raw[sr + (x >> 3)] >> (7 - (x & 7))) & 1;
                    int po = bit * 4;
                    rgba[dr++] = palette[po + 2];
                    rgba[dr++] = palette[po + 1];
                    rgba[dr++] = palette[po];
                    rgba[dr++] = 255;
                }
            }
        }
        else if (bpp == 8)
        {
            int packedSize = Size(s.ReadInt32LE(pos), c.Limits.MaxMemoryCacheBytes);
            pos += 4;
            byte ctl = s.ReadUInt8(pos++);
            byte escIndex = ctl == 0xF5 ? s.ReadUInt8(pos++) : (byte)0;
            byte[] input = Bytes(s, pos, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] pixels = new byte[checked(w * h)];
            int src = 0, dst = 0;
            while (src < input.Length && dst < pixels.Length)
            {
                if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                byte v = input[src];
                if (v != ctl)
                {
                    pixels[dst++] = input[src++];
                }
                else if (ctl != 0xF5)
                {
                    Require(src + 1 < input.Length && src > 0, "Invalid BPC RLE token.");
                    int count = Math.Min(input[src + 1], pixels.Length - dst);
                    pixels.AsSpan(dst, count).Fill(input[src - 1]);
                    dst += count;
                    src += 2;
                }
                else if (src + 2 < input.Length && input[src + 1] == escIndex)
                {
                    Require(src > 0, "Invalid BPC escape RLE token.");
                    int count = Math.Min(input[src + 2], pixels.Length - dst);
                    pixels.AsSpan(dst, count).Fill(input[src - 1]);
                    dst += count;
                    src += 3;
                }
                else
                {
                    pixels[dst++] = input[src++];
                }
            }
            rgba = Wave7Batch4Helper.PixelsToRgba(pixels, w, h, 8, w, hasAlpha: false, flipped: true, palette);
        }
        else
        {
            int[] planeSize = [s.ReadInt32LE(pos), s.ReadInt32LE(pos + 4), s.ReadInt32LE(pos + 8)];
            pos += 12;
            byte[] ctl = Bytes(s, pos, 3, 3); pos += 3;
            byte[] esc = Bytes(s, pos, 3, 3); pos += 3;
            long totalPacked = checked((long)planeSize[0] + planeSize[1] + planeSize[2]);
            byte[] input = Bytes(s, pos, totalPacked, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            int stride = checked(w * 3);
            byte[] bgr = new byte[checked(h * stride)];
            int src = 0;
            for (int plane = 0; plane < 3; plane++)
            {
                int dst = plane;
                int pLen = planeSize[plane];
                for (int p = 0; p < pLen && dst < bgr.Length;)
                {
                    if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                    byte v = input[src];
                    if (v != ctl[plane])
                    {
                        bgr[dst] = input[src++];
                        dst += 3;
                        p++;
                    }
                    else if (ctl[plane] != 0xF5)
                    {
                        Require(src + 1 < input.Length && src > 0, "Invalid BPC 24bpp RLE token.");
                        int count = input[src + 1];
                        byte prev = input[src - 1];
                        for (int i = 0; i < count && dst < bgr.Length; i++, dst += 3)
                            bgr[dst] = prev;
                        p += 2;
                        src += 2;
                    }
                    else if (src + 2 < input.Length && input[src + 1] == esc[plane])
                    {
                        Require(src > 0, "Invalid BPC 24bpp escape RLE token.");
                        int count = input[src + 2];
                        byte prev = input[src - 1];
                        for (int i = 0; i < count && dst < bgr.Length; i++, dst += 3)
                            bgr[dst] = prev;
                        p += 3;
                        src += 3;
                    }
                    else
                    {
                        bgr[dst] = input[src++];
                        dst += 3;
                        p++;
                    }
                }
            }
            rgba = Wave7Batch4Helper.PixelsToRgba(bgr, w, h, 24, stride, hasAlpha: false, flipped: true);
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class CsWareGdtImage()
    : ClassicImage("image.csware.gdt", "AGS / C's ware GDT Image", "CsWare", ".gdt")
{
    private const uint Da1Magic = 0x00314144u; // "DA1\0"

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [Da1Magic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x10 || s.ReadUInt32LE(0) != Da1Magic) return false;
        int w = s.ReadUInt8(9) << 3;
        int h = s.ReadUInt16LE(0x0C);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(Matches(name, s, c.Limits), "Invalid GDT header.");
        byte[] hdr = Bytes(s, 0, 0x10, 0x10);
        int ox = hdr[8] << 3;
        int w = hdr[9] << 3;
        int oy = U16(hdr, 0x0A);
        int h = U16(hdr, 0x0C);
        byte flags = hdr[0x0F];
        bool hasPalette = (flags & 0x80) != 0;
        bool isDouble = (flags & 0x40) == 0;
        int rgbaLen = Pixels(w, h, c.Limits);

        byte[] data = Bytes(s, 0x10, s.Length - 0x10, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int pos = 0;
        byte[] paletteRgb = new byte[16 * 3];
        if (hasPalette)
        {
            // 16 colors * 12 bits (4B, 4R, 4G MSB-first) = 24 bytes.
            Bounds(pos, 24, data.Length);
            int bitBuf = 0, bitCount = 0;
            int Next4()
            {
                while (bitCount < 4)
                {
                    bitBuf = (bitBuf << 8) | data[pos++];
                    bitCount += 8;
                }
                bitCount -= 4;
                return (bitBuf >> bitCount) & 0x0F;
            }
            for (int i = 0; i < 16; i++)
            {
                byte b = (byte)(Next4() * 0x11);
                byte r = (byte)(Next4() * 0x11);
                byte g = (byte)(Next4() * 0x11);
                paletteRgb[i * 3] = r;
                paletteRgb[i * 3 + 1] = g;
                paletteRgb[i * 3 + 2] = b;
            }
        }
        else
        {
            for (int i = 0; i < 16; i++)
            {
                byte g = (byte)(i * 0x11);
                paletteRgb[i * 3] = g;
                paletteRgb[i * 3 + 1] = g;
                paletteRgb[i * 3 + 2] = g;
            }
        }

        Bounds(pos, 8, data.Length);
        ushort[] packedSizes = [(ushort)U16(data, pos), (ushort)U16(data, pos + 2), (ushort)U16(data, pos + 4), (ushort)U16(data, pos + 6)];
        pos += 8;

        int planeStride = w >> 3;
        int planeSize = checked(planeStride * h);
        byte[][] planes = [new byte[planeSize], new byte[planeSize], new byte[planeSize], new byte[planeSize]];
        int planeStart = pos;

        for (int p = 0; p < 4; p++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int curEnd = Math.Min(data.Length, planeStart + packedSizes[p]);
            int cur = planeStart;
            planeStart += packedSizes[p];
            if (isDouble)
                UnpackDouble(data, ref cur, curEnd, planes, p, planeStride, h, ox, c.CancellationToken);
            else
                UnpackSingle(data, ref cur, curEnd, planes, p, planeStride, h, c.CancellationToken);
        }

        int outStride = w >> 1;
        byte[] indexed = new byte[checked(outStride * h)];
        int src = 0;
        for (int x = 0; x < outStride; x += 4)
        {
            int dst = x;
            for (int y = 0; y < h; y++)
            {
                byte b0 = planes[0][src];
                byte b1 = planes[1][src];
                byte b2 = planes[2][src];
                byte b3 = planes[3][src];
                src++;
                for (int j = 0; j < 8; j += 2)
                {
                    byte px = (byte)((((b0 << j) & 0x80) >> 3)
                                   | (((b1 << j) & 0x80) >> 2)
                                   | (((b2 << j) & 0x80) >> 1)
                                   | (((b3 << j) & 0x80) >> 0));
                    px |= (byte)((((b0 << j) & 0x40) >> 6)
                               | (((b1 << j) & 0x40) >> 5)
                               | (((b2 << j) & 0x40) >> 4)
                               | (((b3 << j) & 0x40) >> 3));
                    indexed[dst + (j >> 1)] = px;
                }
                dst += outStride;
            }
        }

        byte[] rgba = Wave7Batch1Helper.Indexed4ToRgba(indexed, paletteRgb, w, h, outStride);
        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }
        ]));
    }

    private static void UnpackSingle(
        byte[] data, ref int cur, int end, byte[][] planes, int planeIdx, int width, int h, CancellationToken ct)
    {
        int dst = 0;
        while (width-- > 0)
        {
            ct.ThrowIfCancellationRequested();
            Unpack8Line(data, ref cur, end, planes, planeIdx, dst, h);
            dst += h;
        }
    }

    private static void UnpackDouble(
        byte[] data, ref int cur, int end, byte[][] planes, int planeIdx, int width, int h, int ox, CancellationToken ct)
    {
        byte[] output = planes[planeIdx];
        int dst = 0;
        if ((ox & 8) != 0)
        {
            Unpack8Line(data, ref cur, end, planes, planeIdx, dst, h);
            width--;
            dst += h;
        }
        if ((cur & 1) != 0 && cur < end) cur++;
        if (width == 1)
        {
            Unpack8Line(data, ref cur, end, planes, planeIdx, dst, h);
            return;
        }
        while (cur + 1 < end && width > 0)
        {
            ct.ThrowIfCancellationRequested();
            byte op = data[cur++];
            byte ctl = data[cur++];
            if (ctl < 0x80)
            {
                if (ctl == 0) continue;
                ushort w = (ushort)((((op & 0x0F) << 8) | ((op & 0xF0) >> 4)) * 0x11);
                FillU16(output, dst, ctl, w);
                FillU16(output, dst + h, ctl, w);
                dst += ctl * 2;
            }
            else if (ctl < 0xC0)
            {
                int count = ctl & 0x3F;
                int w = (op & 0x0F) | ((op & 0xF0) << 4);
                uint d = (uint)(w | ((w & 0x0303) << 18) | ((w & 0x0C0C) << 14));
                d = BinaryPrimitives.ReverseEndianness(d | (d << 4));
                FillU32(output, dst, count, d);
                FillU32(output, dst + h, count, d);
                dst += count * 4;
            }
            else if (ctl < 0xD0)
            {
                byte b = (byte)((ctl & 0x0F) | (ctl << 4));
                FillU8(output, dst, op, b);
                FillU8(output, dst + h, op, b);
                dst += op;
            }
            else if (ctl < 0xD2)
            {
                int count = ((ctl & 1) << 8) | op;
                while (count-- > 0 && cur + 1 < end)
                {
                    if (dst < output.Length) output[dst] = data[cur];
                    cur++;
                    if (dst + h < output.Length) output[dst + h] = data[cur];
                    cur++;
                }
            }
            else if (ctl == 0xD2)
            {
                dst += op;
            }
            else if (ctl < 0xF3)
            {
                int off = ctl switch
                {
                    0xD3 => 16, 0xD4 => 12, 0xD5 => 8, 0xD6 => 4, 0xD7 => 2, 0xD8 => 1,
                    0xD9 => h * 2 + 8, 0xDA => h * 2 + 4, 0xDB => h * 2 + 2, 0xDC => h * 2 + 1,
                    0xDD => h * 2, 0xDE => h * 2 - 1, 0xDF => h * 2 - 2, 0xE0 => h * 2 - 4, 0xE1 => h * 2 - 8,
                    0xE2 => h * 4 + 8, 0xE3 => h * 4 + 4, 0xE4 => h * 4 + 2, 0xE5 => h * 4 + 1,
                    0xE6 => h * 4, 0xE7 => h * 4 - 1, 0xE8 => h * 4 - 2, 0xE9 => h * 4 - 4, 0xEA => h * 4 - 8,
                    0xEB => h * 6 + 4, 0xEC => h * 6 + 2, 0xED => h * 6 + 1, 0xEE => h * 6,
                    0xEF => h * 6 - 1, 0xF0 => h * 6 - 2, 0xF1 => h * 6 - 4, _ => h * 8
                };
                CopySafe(output, dst - off, dst, op);
                CopySafe(output, dst - off + h, dst + h, op);
                dst += op;
            }
            else if (ctl < 0xFC)
            {
                int count = op;
                byte[] source = planes[(ctl - 0xF3) % 3];
                if (ctl < 0xF6)
                {
                    for (int i = 0; i < count; i++, dst++)
                    {
                        if (dst < output.Length) output[dst] = source[dst];
                        if (dst + h < output.Length) output[dst + h] = source[dst + h];
                    }
                }
                else if (ctl > 0xF8)
                {
                    byte[] s1 = planes[ctl & 1];
                    byte[] s2 = planes[ctl & 2];
                    for (int i = 0; i < count; i++, dst++)
                    {
                        if (dst < output.Length) output[dst] = (byte)(s1[dst] & s2[dst]);
                        if (dst + h < output.Length) output[dst + h] = (byte)(s1[dst + h] & s2[dst + h]);
                    }
                }
                else
                {
                    for (int i = 0; i < count; i++, dst++)
                    {
                        if (dst < output.Length) output[dst] = (byte)~source[dst];
                        if (dst + h < output.Length) output[dst + h] = (byte)~source[dst + h];
                    }
                }
            }
            else if (ctl == 0xFC)
            {
                Require(cur < end, "Truncated GDT FC.");
                byte b = data[cur++];
                FillU8(output, dst, op, b);
                FillU8(output, dst + h, op, b);
                dst += op;
            }
            else if (ctl == 0xFD)
            {
                if (op < 0x80)
                {
                    Require(cur + 1 < end, "Truncated GDT FD.");
                    ushort w = (ushort)U16(data, cur); cur += 2;
                    FillU16(output, dst, op, w);
                    FillU16(output, dst + h, op, w);
                    dst += op * 2;
                }
                else
                {
                    int count = op & 0x7F;
                    Require(cur + 3 < end, "Truncated GDT FD2.");
                    ushort w1 = (ushort)U16(data, cur); ushort w2 = (ushort)U16(data, cur + 2); cur += 4;
                    FillU16(output, dst, count, (ushort)((w1 << 8) | (w2 & 0xFF)));
                    FillU16(output, dst + h, count, (ushort)((w1 & 0xFF) | (w2 >> 8)));
                    dst += count * 2;
                }
            }
            else if (ctl == 0xFE)
            {
                int count = op & 0x3F;
                if (op < 0x80)
                {
                    Require(cur + 1 < end, "Truncated GDT FE.");
                    byte b0 = data[cur++], b1 = data[cur++];
                    int d = b1 | (b0 << 16);
                    d = (d & 0x0F000F) | ((d & 0xF000F0) << 4);
                    d *= 0x11;
                    uint du = BinaryPrimitives.ReverseEndianness((uint)d);
                    FillU32(output, dst, count, du);
                    FillU32(output, dst + h, count, du);
                }
                else
                {
                    Require(cur + 7 < end, "Truncated GDT FE2.");
                    uint d0 = U32(data, cur); uint d1 = U32(data, cur + 4); cur += 8;
                    uint p0 = (d0 << 24) | (d0 & 0xFF0000) | ((d1 & 0xFF) << 8) | ((d1 & 0xFF0000) >> 16);
                    uint p1 = ((d0 & 0xFF00) << 16) | ((d0 & 0xFF000000) >> 8) | (d1 & 0xFF00) | ((d1 & 0xFF000000) >> 24);
                    FillU32(output, dst, count, p0);
                    FillU32(output, dst + h, count, p1);
                }
                dst += count * 4;
            }
            else
            {
                dst += h;
                width -= 2;
                if (width <= 0) break;
                if (width == 1)
                {
                    Unpack8Line(data, ref cur, end, planes, planeIdx, dst, h);
                    break;
                }
            }
        }
    }

    private static void Unpack8Line(
        byte[] data, ref int cur, int end, byte[][] planes, int planeIdx, int dst, int h)
    {
        byte[] output = planes[planeIdx];
        while (cur < end)
        {
            byte ctl = data[cur++];
            if (ctl < 0x40)
            {
                byte b = ctl >= 0x20 ? (byte)0xFF : (byte)0;
                int count = ctl & 0x1F;
                if (count == 0) { Require(cur < end, "Truncated GDT line count."); count = data[cur++]; }
                FillU8(output, dst, count, b);
                dst += count;
            }
            else if (ctl < 0xA0)
            {
                int count = ctl & 0x1F;
                if (count == 0) { Require(cur < end, "Truncated GDT plane copy."); count = data[cur++]; }
                byte[] src = planes[(ctl - 0x40) >> 5];
                for (int i = 0; i < count && dst < output.Length; i++, dst++)
                    output[dst] = src[dst];
            }
            else if (ctl < 0xF0)
            {
                int count = ctl & 0x0F;
                if (count == 0) { Require(cur < end, "Truncated GDT backref."); count = data[cur++]; }
                int off = (ctl & 0xF0) switch
                {
                    0xA0 => 16, 0xB0 => 8, 0xC0 => 4, 0xD0 => 2, _ => h * 2
                };
                CopySafe(output, dst - off, dst, count);
                dst += count;
            }
            else if (ctl < 0xF9)
            {
                int count = ctl & 0x0F;
                if (count == 0) { Require(cur < end, "Truncated GDT literal."); count = data[cur++]; }
                Require(cur + count <= end, "Truncated GDT literal bytes.");
                for (int i = 0; i < count && dst < output.Length; i++)
                    output[dst++] = data[cur++];
            }
            else if (ctl == 0xF9)
            {
                Require(cur < end, "Truncated GDT skip.");
                dst += data[cur++];
            }
            else if (ctl == 0xFA)
            {
                Require(cur + 1 < end, "Truncated GDT FA.");
                int count = data[cur++];
                byte b = data[cur++];
                FillU8(output, dst, count, b);
                dst += count;
            }
            else if (ctl == 0xFB)
            {
                Require(cur < end, "Truncated GDT FB.");
                int count = data[cur++];
                byte[] src = planes[count >> 7];
                count &= 0x7F;
                for (int i = 0; i < count && dst < output.Length; i++, dst++)
                    output[dst] = (byte)~src[dst];
            }
            else if (ctl == 0xFC)
            {
                Require(cur < end, "Truncated GDT FC.");
                int count = data[cur++];
                if ((count & 0x80) != 0)
                {
                    count &= 0x7F;
                    Require(cur < end, "Truncated GDT FC2.");
                    byte b = data[cur++];
                    ushort d = (ushort)((b & 0x0F) | ((b & 0xF0) << 4));
                    d |= (ushort)(d << 4);
                    FillU16(output, dst, count, d);
                    dst += count * 2;
                }
                else
                {
                    byte[] src = planes[2];
                    for (int i = 0; i < count && dst < output.Length; i++, dst++)
                        output[dst] = (byte)~src[dst];
                }
            }
            else if (ctl == 0xFD)
            {
                Require(cur < end, "Truncated GDT FD.");
                int count = data[cur++];
                if ((count & 0x80) != 0)
                {
                    Require(cur < end, "Truncated GDT FD2.");
                    byte b = data[cur++];
                    uint d = (uint)((b & 0x0F) | (b << 4) | ((b & 0xF0) << 8));
                    if ((count & 0x40) != 0)
                    {
                        Require(cur < end, "Truncated GDT FD3.");
                        b = data[cur++];
                        d |= (uint)(((b & 0x0F) << 16) | (b << 20) | ((b & 0xF0) << 24));
                    }
                    else
                    {
                        d |= ((d & 0x3F3F) << 18) | ((d & 0xC0C0) << 10);
                    }
                    count &= 0x3F;
                    FillU32(output, dst, count, d);
                    dst += count * 4;
                }
                else
                {
                    Require(cur + 1 < end, "Truncated GDT FD4.");
                    ushort w = (ushort)U16(data, cur); cur += 2;
                    FillU16(output, dst, count, w);
                    dst += count * 2;
                }
            }
            else if (ctl == 0xFE)
            {
                Require(cur < end, "Truncated GDT FE.");
                int count = data[cur++];
                int b = count & 0xC0;
                if (b != 0)
                {
                    count &= 0x3F;
                    b >>= 6;
                    byte[] s1 = planes[b & 1];
                    byte[] s2 = planes[b & 2];
                    for (int i = 0; i < count && dst < output.Length; i++, dst++)
                        output[dst] = (byte)(s1[dst] & s2[dst]);
                }
                else
                {
                    Require(cur + 3 < end, "Truncated GDT FE2.");
                    uint u = U32(data, cur); cur += 4;
                    FillU32(output, dst, count, u);
                    dst += count * 4;
                }
            }
            else
            {
                break;
            }
        }
    }

    private static void CopySafe(byte[] output, int src, int dst, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (dst + i >= 0 && dst + i < output.Length && src + i >= 0 && src + i < output.Length)
                output[dst + i] = output[src + i];
        }
    }

    private static void FillU8(byte[] output, int dst, int count, byte val)
    {
        for (int i = 0; i < count; i++)
            if (dst + i >= 0 && dst + i < output.Length) output[dst + i] = val;
    }

    private static void FillU16(byte[] output, int dst, int count, ushort val)
    {
        for (int i = 0; i < count; i++)
        {
            int p = dst + i * 2;
            if (p >= 0 && p + 1 < output.Length)
                BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(p, 2), val);
        }
    }

    private static void FillU32(byte[] output, int dst, int count, uint val)
    {
        for (int i = 0; i < count; i++)
        {
            int p = dst + i * 4;
            if (p >= 0 && p + 3 < output.Length)
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(p, 4), val);
        }
    }
}
