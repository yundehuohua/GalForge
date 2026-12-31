// Format references (MIT): GARbro-Mod ArcFormats/ScrPlayer/ImageI.cs & ImageIMG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ScrPlayerImg2Image()
    : ClassicImage("image.scrplayer.img2", "ScrPlayer IMG2 Image", "ScrPlayer", ".i")
{
    private static readonly byte[] PosTable24 =
    [
        0x01, 0x00, 0x06, 0x07, 0x01, 0x00, 0x06, 0x09, 0x01, 0x00, 0x03, 0x01, 0x01, 0x00, 0x03, 0x02,
        0x01, 0x00, 0x04, 0x03, 0x01, 0x00, 0x04, 0x04, 0x01, 0x00, 0x03, 0x01, 0x01, 0x00, 0x03, 0x02,
        0x01, 0x00, 0x05, 0x05, 0x01, 0x00, 0x05, 0x06, 0x01, 0x00, 0x03, 0x01, 0x01, 0x00, 0x03, 0x02,
        0x01, 0x00, 0x04, 0x03, 0x01, 0x00, 0x04, 0x04, 0x01, 0x00, 0x03, 0x01, 0x01, 0x00, 0x03, 0x02,
        0x01, 0x00, 0x06, 0x08, 0x01, 0x00, 0x06, 0x0A, 0x01, 0x00, 0x03, 0x01, 0x01, 0x00, 0x03, 0x02,
        0x01, 0x00, 0x04, 0x03, 0x01, 0x00, 0x04, 0x04, 0x01, 0x00, 0x03, 0x01, 0x01, 0x00, 0x03, 0x02,
        0x01, 0x00, 0x05, 0x05, 0x01, 0x00, 0x05, 0x06, 0x01, 0x00, 0x03, 0x01, 0x01, 0x00, 0x03, 0x02,
        0x01, 0x00, 0x04, 0x03, 0x01, 0x00, 0x04, 0x04, 0x01, 0x00, 0x03, 0x01, 0x01, 0x00, 0x03, 0x02
    ];

    private static readonly int[] PosTable32 =
    [
        0, 0, 1, 0, 2, 0, 3, 0, 4, 0, 5, 0, 6, 0, 7, 0, 8, 0, 9, 0, 10, 0,
        0, 1, 1, 1, 2, 1, 3, 1, 4, 1, 5, 1, 6, 1, 7, 1, 8, 1, 9, 1, 10, 1
    ];

    internal static readonly int[] OffsetTable =
    [
        -1, 0, 0, 1, 1, 1, -1, 1, 2, 1, -2, 1, -2, 0, 0, 2, 1, 2, -1, 2, -3, 0
    ];

    private static byte DeltaValue(int idx) => idx switch
    {
        < 0 or >= 253 => 0,
        _ => (idx & 1) == 0 ? (byte)(3 + (idx >> 1)) : unchecked((byte)-(3 + (idx >> 1)))
    };

    private static byte AlphaDeltaValue(int idx) => idx switch
    {
        < 0 or >= 255 => 0,
        _ => (idx & 1) == 0 ? (byte)(1 + (idx >> 1)) : unchecked((byte)-(1 + (idx >> 1)))
    };

    private static byte RgbBit(int channel, int ctl)
    {
        // Exact equivalent of ImageI.cs RgbBits[channel, ctl] (222 entries, base-6 digits over [0xFD,0xFE,0xFF,0,1,2]).
        int d = channel switch
        {
            0 => ctl % 6,
            1 => (ctl / 6) % 6,
            _ => (ctl / 36) % 6
        };
        return unchecked((byte)(0xFD + d));
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("IMG2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x12 || !Magic(s, "IMG2"u8)) return false;
        int w = s.ReadUInt16LE(0x0C);
        int h = s.ReadUInt16LE(0x0E);
        int bpp = s.ReadUInt16LE(0x10);
        return bpp is 24 or 32 && w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(Matches(name, s, c.Limits), "Invalid IMG2 header.");
        int w = s.ReadUInt16LE(0x0C);
        int h = s.ReadUInt16LE(0x0E);
        int bpp = s.ReadUInt16LE(0x10);
        int rgbaLen = Pixels(w, h, c.Limits);
        bool hasAlpha = bpp == 32;

        byte[] data = Bytes(s, 0x20, s.Length - 0x20, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var bits = new BitReader(data);
        int stride = checked(w * 4);
        byte[] bgra = new byte[checked(stride * (h + 1))];
        int extraRow = bgra.Length - stride;
        if (hasAlpha)
        {
            for (int i = 3; i < stride; i += 4)
            {
                bgra[i] = 0xFF;
                bgra[extraRow + i] = 0xFF;
            }
        }

        int[] rows = [0, extraRow, extraRow];
        int[] offsets = (int[])OffsetTable.Clone();
        byte[] ctl1 = ScrPlayerTables.IControlTable1;
        byte[] ctl2 = ScrPlayerTables.IControlTable2;
        byte[] ctl32 = ScrPlayerTables.IControlTable32;
        byte[] cb1 = ScrPlayerTables.IColorBitsTable1;
        byte[] cb2 = ScrPlayerTables.IColorBitsTable2;

        for (int y = 0; y < h; y++)
        {
            if ((y & 31) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int dst = rows[0];
            for (int x = 0; x < w;)
            {
                int ctl = bits.GetBits(ctl1, 13);
                if (ctl == 0xB8)
                    ctl += bits.GetBits(ctl2, 13);

                int pos;
                bool diffAlpha = false;
                if (hasAlpha)
                {
                    int t = bits.GetBits(ctl32, 9) * 2;
                    Require(t + 1 < PosTable32.Length, "Invalid IMG2 32bpp control index.");
                    pos = PosTable32[t] * 2;
                    diffAlpha = PosTable32[t + 1] != 0;
                }
                else
                {
                    pos = bits.GetBits(PosTable24, 6) * 2;
                }

                Require(pos >= 0 && pos + 1 < offsets.Length, "Invalid IMG2 offset index.");
                int xOff = offsets[pos];
                int yOff = offsets[pos + 1];
                if (pos > 0)
                {
                    offsets[pos] = offsets[pos - 2];
                    offsets[pos + 1] = offsets[pos - 1];
                    offsets[pos - 2] = xOff;
                    offsets[pos - 1] = yOff;
                }

                int src = rows[yOff] + (x + xOff) * 4;
                if (ctl >= 0xD8)
                {
                    int count = ctl - 0xD6;
                    Require(x + count <= w, "IMG2 run overflow.");
                    Wave7Batch1Helper.CopyOverlapped(bgra, src, dst, count * 4);
                    dst += count * 4;
                    x += count;
                }
                else
                {
                    Require(src >= 0 && src + 4 <= bgra.Length && dst + 4 <= bgra.Length, "IMG2 pixel offset out of range.");
                    for (int j = 2; j >= 0; j--)
                    {
                        byte r = RgbBit(j, ctl);
                        if (r == 0xFD)
                        {
                            int delta = bits.GetBits(cb1, 10);
                            if (delta == 0x41) delta += bits.GetBits(cb2, 10);
                            r = DeltaValue(delta);
                        }
                        bgra[dst + j] = unchecked((byte)(bgra[src + j] - r));
                    }
                    if (hasAlpha)
                    {
                        byte aDelta = 0;
                        if (diffAlpha)
                        {
                            int delta = bits.GetBits(cb1, 10);
                            if (delta == 0x41) delta += bits.GetBits(cb2, 10);
                            aDelta = AlphaDeltaValue(delta);
                        }
                        bgra[dst + 3] = unchecked((byte)(bgra[src + 3] - aDelta));
                    }
                    else
                    {
                        bgra[dst + 3] = 255;
                    }
                    dst += 4;
                    x++;
                }
            }
            rows[2] = rows[1];
            rows[1] = rows[0];
            rows[0] += stride;
        }

        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < rgbaLen; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = hasAlpha ? bgra[i + 3] : (byte)255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private sealed class BitReader(byte[] data)
    {
        private int _pos;
        private int _bits;
        private int _cached;

        public int GetBits(byte[] table, int count)
        {
            while (_cached < count)
            {
                if (_pos >= data.Length)
                    break;
                _bits |= data[_pos++] << _cached;
                _cached += 8;
            }
            Require(_cached > 0, "Unexpected end of IMG2 bitstream.");
            int n = (_bits & ((1 << count) - 1)) * 2;
            Require(n + 1 < table.Length, "Invalid IMG2 Huffman table index.");
            int consume = table[n];
            Require(_cached >= consume, "Unexpected end of IMG2 bitstream.");
            _bits >>= consume;
            _cached -= consume;
            return table[n + 1];
        }
    }
}

internal sealed class ScrPlayerImgImage()
    : ClassicImage("image.scrplayer.img", "ScrPlayer IMG Image", "ScrPlayer", ".img")
{
    private static readonly byte[] PosTable24 =
    [
        4, 2, 1, 0, 4, 3, 1, 0, 3, 1, 1, 0, 4, 4, 1, 0, 5, 5, 1, 0, 5, 7, 1, 0, 3, 1, 1, 0, 5, 9, 1, 0,
        4, 2, 1, 0, 4, 3, 1, 0, 3, 1, 1, 0, 4, 4, 1, 0, 5, 6, 1, 0, 5, 8, 1, 0, 3, 1, 1, 0, 5, 10, 1, 0
    ];

    private static readonly sbyte[] PosTable32 =
    [
        0, 0, 1, 0, 2, 0, 3, 0, 4, 0, 5, 0, 6, 0, 7, 0, 8, 0, 9, 0, 10, 0,
        0, -3, 1, -3, 2, -3, 3, -3, 4, -3, 5, -3, 6, -3, 7, -3, 8, -3, 9, -3, 10, -3,
        0, -1, 1, -1, 2, -1, 3, -1, 4, -1, 5, -1, 6, -1, 7, -1, 8, -1, 9, -1, 10, -1,
        0, 1, 1, 1, 2, 1, 3, 1, 4, 1, 5, 1, 6, 1, 7, 1, 8, 1, 9, 1, 10, 1,
        0, -2, 1, -2, 2, -2, 3, -2, 4, -2, 5, -2, 6, -2, 7, -2, 8, -2, 9, -2, 10, -2,
        0, 2, 1, 2, 2, 2, 3, 2, 4, 2, 5, 2, 6, 2, 7, 2, 8, 2, 9, 2, 10, 2
    ];

    private static readonly byte[] DeltaTable1 =
    [
        7, 0x13, 3, 0, 6, 0x0D, 4, 4, 5, 7, 3, 1, 5, 8, 4, 5, 4, 2, 3, 0, 4, 0x2B, 6, 0x10, 4, 3, 3, 1, 5,
        9, 5, 0x0B, 5, 6, 3, 0, 6, 0x0F, 4, 4, 6, 0x0C, 3, 1, 8, 0x23, 4, 5, 4, 2, 3, 0, 4, 0x2B, 6, 0x11,
        4, 3, 3, 1, 5, 0x0A, 8, 0x27, 7, 0x15, 3, 0, 6, 0x0E, 4, 4, 5, 7, 3, 1, 5, 8, 4, 5, 4, 2, 3, 0, 4,
        0x2B, 7, 0x1B, 4, 3, 3, 1, 5, 9, 5, 0x0B, 5, 6, 3, 0, 7, 0x18, 4, 4, 8, 0x22, 3, 1, 7, 0x19, 4, 5,
        4, 2, 3, 0, 4, 0x2B, 6, 0x12, 4, 3, 3, 1, 5, 0x0A, 6, 0x14, 8, 0x1D, 3, 0, 6, 0x0D, 4, 4, 5, 7, 3,
        1, 5, 8, 4, 5, 4, 2, 3, 0, 4, 0x2B, 6, 0x10, 4, 3, 3, 1, 5, 9, 5, 0x0B, 5, 6, 3, 0, 6, 0x0F, 4, 4,
        6, 0x0C, 3, 1, 7, 0x1A, 4, 5, 4, 2, 3, 0, 4, 0x2B, 6, 0x11, 4, 3, 3, 1, 5, 0x0A, 7, 0x1C, 8, 0x20,
        3, 0, 6, 0x0E, 4, 4, 5, 7, 3, 1, 5, 8, 4, 5, 4, 2, 3, 0, 4, 0x2B, 8, 0x28, 4, 3, 3, 1, 5, 9, 5,
        0x0B, 5, 6, 3, 0, 7, 0x17, 4, 4, 7, 0x16, 3, 1, 8, 0x26, 4, 5, 4, 2, 3, 0, 4, 0x2B, 6, 0x12, 4, 3,
        3, 1, 5, 0x0A, 6, 0x14, 7, 0x13, 3, 0, 6, 0x0D, 4, 4, 5, 7, 3, 1, 5, 8, 4, 5, 4, 2, 3, 0, 4, 0x2B,
        6, 0x10, 4, 3, 3, 1, 5, 9, 5, 0x0B, 5, 6, 3, 0, 6, 0x0F, 4, 4, 6, 0x0C, 3, 1, 8, 0x24, 4, 5, 4, 2,
        3, 0, 4, 0x2B, 6, 0x11, 4, 3, 3, 1, 5, 0x0A, 8, 0x29, 7, 0x15, 3, 0, 6, 0x0E, 4, 4, 5, 7, 3, 1, 5,
        8, 4, 5, 4, 2, 3, 0, 4, 0x2B, 7, 0x1B, 4, 3, 3, 1, 5, 9, 5, 0x0B, 5, 6, 3, 0, 7, 0x18, 4, 4, 8,
        0x21, 3, 1, 7, 0x19, 4, 5, 4, 2, 3, 0, 4, 0x2B, 6, 0x12, 4, 3, 3, 1, 5, 0x0A, 6, 0x14, 8, 0x1E, 3,
        0, 6, 0x0D, 4, 4, 5, 7, 3, 1, 5, 8, 4, 5, 4, 2, 3, 0, 4, 0x2B, 6, 0x10, 4, 3, 3, 1, 5, 9, 5, 0x0B,
        5, 6, 3, 0, 6, 0x0F, 4, 4, 6, 0x0C, 3, 1, 7, 0x1A, 4, 5, 4, 2, 3, 0, 4, 0x2B, 6, 0x11, 4, 3, 3, 1,
        5, 0x0A, 7, 0x1C, 8, 0x1F, 3, 0, 6, 0x0E, 4, 4, 5, 7, 3, 1, 5, 8, 4, 5, 4, 2, 3, 0, 4, 0x2B, 8,
        0x2A, 4, 3, 3, 1, 5, 9, 5, 0x0B, 5, 6, 3, 0, 7, 0x17, 4, 4, 7, 0x16, 3, 1, 8, 0x25, 4, 5, 4, 2, 3,
        0, 4, 0x2B, 6, 0x12, 4, 3, 3, 1, 5, 0x0A, 6, 0x14
    ];

    private static readonly byte[] ReverseByteMap = BuildReverseMap();

    private static byte[] BuildReverseMap()
    {
        byte[] map = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int r = 0;
            for (int b = 0; b < 8; b++)
                if (((i >> b) & 1) != 0) r |= 1 << (7 - b);
            map[i] = (byte)r;
        }
        return map;
    }

    private static byte Delta3(int idx) => idx switch
    {
        < 0 or >= 255 => 0,
        _ => (idx & 1) == 0 ? (byte)(3 + (idx >> 1)) : unchecked((byte)-(3 + (idx >> 1)))
    };

    private static byte MapChannel(int channel, int ctl)
    {
        // Exact equivalent of ImageIMG.cs MapBlue (0), MapGreen (1), MapRed (2).
        int d = channel switch
        {
            0 => ctl % 6,
            1 => (ctl / 6) % 6,
            _ => (ctl / 36) % 6
        };
        return unchecked((byte)(0xFD + d));
    }

    private static int ColorCode(int ctl)
    {
        int r = MapChannel(2, ctl) == 0xFD ? 1 : 0;
        int g = MapChannel(1, ctl) == 0xFD ? 2 : 0;
        int b = MapChannel(0, ctl) == 0xFD ? 4 : 0;
        return r | g | b;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("IMG "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x12 || !Magic(s, "IMG "u8)) return false;
        int w = s.ReadUInt16LE(0x0C);
        int h = s.ReadUInt16LE(0x0E);
        int bpp = s.ReadUInt16LE(0x10);
        return bpp is 24 or 32 && w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(Matches(name, s, c.Limits), "Invalid IMG header.");
        int w = s.ReadUInt16LE(0x0C);
        int h = s.ReadUInt16LE(0x0E);
        int bpp = s.ReadUInt16LE(0x10);
        int rgbaLen = Pixels(w, h, c.Limits);
        bool hasAlpha = bpp == 32;

        byte[] data = Bytes(s, 0x18, s.Length - 0x18, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var bits = new RevBitReader(data);
        int stride = checked(w * 4);
        int rowBufStride = Math.Max(0xC80, stride);
        byte[] rowBuf = new byte[checked(rowBufStride * 3)];
        if (hasAlpha)
        {
            for (int i = 3; i < rowBuf.Length; i += 4)
                rowBuf[i] = 0xFF;
        }

        int[] rowPtrs = [0, rowBufStride, rowBufStride * 2];
        int[] offsets = (int[])ScrPlayerImg2Image.OffsetTable.Clone();
        byte[] ctl1 = ScrPlayerTables.ImgControlTable1;
        byte[] ctl2 = ScrPlayerTables.ImgControlTable2;
        byte[] ctl32 = ScrPlayerTables.ImgControlTable32;
        byte[] dt2 = ScrPlayerTables.ImgDeltaTable2;
        byte[] rgba = new byte[rgbaLen];

        int GetDelta()
        {
            int d = bits.GetBits(DeltaTable1, 8);
            if (d == 0x2B) d += bits.GetBits(dt2, 13);
            return Delta3(d);
        }

        for (int y = 0; y < h; y++)
        {
            if ((y & 31) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int rowPos = rowPtrs[2];
            rowPtrs[2] = rowPtrs[1];
            rowPtrs[1] = rowPtrs[0];
            rowPtrs[0] = rowPos;

            for (int x = 0; x < w;)
            {
                int ctl = bits.GetBits(ctl1, 13);
                if (ctl == 0xEF)
                    ctl += bits.GetBits(ctl2, 11);

                int pos;
                int alphaDelta = 0;
                if (hasAlpha)
                {
                    int t = bits.GetBits(ctl32, 13) * 2;
                    Require(t >= 0 && t + 1 < PosTable32.Length, "Invalid IMG 32bpp control index.");
                    pos = PosTable32[t] * 2;
                    alphaDelta = PosTable32[t + 1];
                }
                else
                {
                    pos = bits.GetBits(PosTable24, 5) * 2;
                }

                Require(pos >= 0 && pos + 1 < offsets.Length, "Invalid IMG offset index.");
                int xOff = offsets[pos];
                int yOff = offsets[pos + 1];
                if (pos > 0)
                {
                    offsets[pos] = offsets[pos - 2];
                    offsets[pos + 1] = offsets[pos - 1];
                    offsets[pos - 2] = xOff;
                    offsets[pos - 1] = yOff;
                }

                int src = rowPtrs[yOff] + (x + xOff) * 4;
                if (ctl >= 0xD8)
                {
                    int count = ctl - 0xD6;
                    Require(x + count <= w, "IMG run overflow.");
                    Wave7Batch1Helper.CopyOverlapped(rowBuf, src, rowPos, count * 4);
                    rowPos += count * 4;
                    x += count;
                }
                else
                {
                    Require(src >= 0 && src + 4 <= rowBuf.Length && rowPos + 4 <= rowBuf.Length, "IMG pixel offset out of range.");
                    int code = ColorCode(ctl);
                    byte rOff = (code & 1) != 0 ? (byte)GetDelta() : MapChannel(2, ctl);
                    byte gOff = (code & 2) != 0 ? (byte)GetDelta() : MapChannel(1, ctl);
                    byte bOff = (code & 4) != 0 ? (byte)GetDelta() : MapChannel(0, ctl);
                    rowBuf[rowPos + 2] = unchecked((byte)(rowBuf[src + 2] - rOff));
                    rowBuf[rowPos + 1] = unchecked((byte)(rowBuf[src + 1] - gOff));
                    rowBuf[rowPos] = unchecked((byte)(rowBuf[src] - bOff));
                    if (hasAlpha)
                    {
                        if (alphaDelta == -3) alphaDelta = GetDelta();
                        rowBuf[rowPos + 3] = unchecked((byte)(rowBuf[src + 3] - alphaDelta));
                    }
                    else
                    {
                        rowBuf[rowPos + 3] = 255;
                    }
                    rowPos += 4;
                    x++;
                }
            }

            int rStart = rowPtrs[0];
            int dstRow = y * stride;
            for (int x = 0; x < w; x++)
            {
                int sp = rStart + x * 4;
                int dp = dstRow + x * 4;
                rgba[dp] = rowBuf[sp + 2];
                rgba[dp + 1] = rowBuf[sp + 1];
                rgba[dp + 2] = rowBuf[sp];
                rgba[dp + 3] = hasAlpha ? rowBuf[sp + 3] : (byte)255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private sealed class RevBitReader(byte[] data)
    {
        private int _pos;
        private int _bits;
        private int _cached;

        public int GetBits(byte[] table, int count)
        {
            while (_cached < count)
            {
                int b = _pos < data.Length ? data[_pos++] : 0;
                _bits |= ReverseByteMap[b] << _cached;
                _cached += 8;
            }
            int n = (_bits & ((1 << count) - 1)) * 2;
            Require(n + 1 < table.Length, "Invalid IMG Huffman table index.");
            int consume = table[n];
            _bits >>= consume;
            _cached -= consume;
            return table[n + 1];
        }
    }
}
