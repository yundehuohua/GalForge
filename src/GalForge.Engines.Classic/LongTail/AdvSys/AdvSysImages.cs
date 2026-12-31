// Format references (MIT): GARbro-Mod ArcFormats/AdvSys/ImageGR2.cs & ImageGWD.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AdvSysGr2Image() : ClassicImage("image.advsys.gr2", "AdvSys GR2", "AdvSys", ".gr2")
{
    internal static bool TryReadHeader(ReadOnlySpan<byte> h, ResourceLimits l, out int width, out int height, out int bpp)
    {
        width = height = bpp = 0;
        if (h.Length < 0x10 || !h[..4].SequenceEqual("GR2_"u8)) return false;
        width = U16(h, 4);
        height = U16(h, 6);
        int bytesPerPx = (short)U16(h, 12);
        if (bytesPerPx is not (2 or 3 or 4)) return false;
        bpp = bytesPerPx * 8;
        if (width <= 0 || height <= 0 || width > l.MaxImageDimension || height > l.MaxImageDimension) return false;
        return (long)width * height * 4 <= l.MaxDecodedImageBytes;
    }

    internal static byte[] DecodePixels(ReadOnlySpan<byte> raw, int width, int height, int bpp, ResourceLimits l, CancellationToken ct)
    {
        int rgbaLen = Pixels(width, height, l);
        int stride = (checked(width * (bpp / 8)) + 3) & ~3;
        Require(raw.Length >= checked((long)stride * height), "Truncated GR2 pixel data.");
        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int sr = y * stride;
            int dr = y * width * 4;
            switch (bpp)
            {
                case 16:
                    for (int x = 0; x < width; x++)
                    {
                        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(sr + x * 2, 2));
                        int r = (v >> 10) & 0x1F, g = (v >> 5) & 0x1F, b = v & 0x1F;
                        rgba[dr] = (byte)((r << 3) | (r >> 2));
                        rgba[dr + 1] = (byte)((g << 3) | (g >> 2));
                        rgba[dr + 2] = (byte)((b << 3) | (b >> 2));
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 24:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = sr + x * 3;
                        rgba[dr] = raw[sp + 2];
                        rgba[dr + 1] = raw[sp + 1];
                        rgba[dr + 2] = raw[sp];
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 32:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = sr + x * 4;
                        rgba[dr] = raw[sp + 2];
                        rgba[dr + 1] = raw[sp + 1];
                        rgba[dr + 2] = raw[sp];
                        rgba[dr + 3] = raw[sp + 3];
                        dr += 4;
                    }
                    break;
            }
        }
        return rgba;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x10) return false;
        Span<byte> h = stackalloc byte[0x10];
        s.ReadExactlyAt(0, h);
        if (!TryReadHeader(h, l, out int w, out int hPx, out int bpp)) return false;
        int stride = (w * (bpp / 8) + 3) & ~3;
        return 0x10L + (long)stride * hPx <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x10, 0x10);
        Require(TryReadHeader(h, c.Limits, out int w, out int hPx, out int bpp), "Invalid AdvSys GR2 header.");
        int stride = (w * (bpp / 8) + 3) & ~3;
        byte[] raw = Bytes(s, 0x10, checked((long)stride * hPx), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = DecodePixels(raw, w, hPx, bpp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, hPx, rgba)]));
    }
}

internal sealed class AdvSysPolaImage() : ClassicImage("image.advsys.pola", "AdvSys Pola GR2", "AdvSys", ".gr2")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("*Pola"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 20 || l.MaxProbeBytes < 20 || !Magic(s, "*Pola"u8)) return false;
        bool newVer = Magic(s, "*  "u8, 5);
        long dataOff = newVer ? 20L : 13L;
        if (dataOff >= s.Length) return false;
        try
        {
            int readLen = (int)Math.Min(s.Length - dataOff, Math.Max(64L, l.MaxProbeBytes - dataOff));
            byte[] packed = s.ReadBytesAt(dataOff, readLen);
            byte[] prefix = Unpack(packed, 64, default, allowPartial: true);
            return AdvSysGr2Image.TryReadHeader(prefix, l, out _, out _, out _);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 20, 20);
        Require(hdr.AsSpan(0, 5).SequenceEqual("*Pola"u8), "Invalid AdvSys Pola header.");
        bool newVer = hdr.AsSpan(5, 3).SequenceEqual("*  "u8);
        long dataOff = newVer ? 20L : 13L;
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] packed = Bytes(s, dataOff, s.Length - dataOff, max, c.CancellationToken);

        byte[] prefix = Unpack(packed, 64, c.CancellationToken, allowPartial: true);
        Require(AdvSysGr2Image.TryReadHeader(prefix, c.Limits, out int w, out int hPx, out int bpp),
            "Invalid GR2 header inside Pola stream.");
        int stride = (w * (bpp / 8) + 3) & ~3;
        int unpackedSize = newVer ? Size(I32(hdr, 8), max) : Size(checked(0x10L + (long)stride * hPx), max);
        byte[] raw = Unpack(packed, unpackedSize, c.CancellationToken, allowPartial: false);
        byte[] rgba = AdvSysGr2Image.DecodePixels(raw.AsSpan(0x10), w, hPx, bpp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, hPx, rgba)]));
    }

    private static byte[] Unpack(byte[] input, int unpackedSize, CancellationToken ct, bool allowPartial)
    {
        byte[] output = new byte[unpackedSize + 2];
        var bits = new PolaBits(input);
        int dst = 0;
        bits.NextBit();
        while (dst < unpackedSize)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int flag = bits.NextBit();
            if (flag < 0)
            {
                if (allowPartial) break;
                throw new EndOfStreamException("Truncated Pola bitstream.");
            }
            if (flag != 0)
            {
                if (bits.Position >= input.Length)
                {
                    if (allowPartial) break;
                    throw new EndOfStreamException("Truncated Pola literal byte.");
                }
                output[dst++] = input[bits.Position++];
                continue;
            }

            int b1 = bits.NextBit();
            if (b1 < 0) break;
            if (b1 != 0)
            {
                if (bits.Position >= input.Length) break;
                int offset = input[bits.Position++] - 256;
                int adj = 0;
                if (bits.NextBit() == 0) adj += 256;
                if (bits.NextBit() == 0)
                {
                    offset -= 512;
                    if (bits.NextBit() == 0)
                    {
                        adj *= 2;
                        if (bits.NextBit() == 0) adj += 256;
                        offset -= 512;
                        if (bits.NextBit() == 0)
                        {
                            adj *= 2;
                            if (bits.NextBit() == 0) adj += 256;
                            offset -= 1024;
                            if (bits.NextBit() == 0)
                            {
                                offset -= 2048;
                                adj *= 2;
                                if (bits.NextBit() == 0) adj += 256;
                            }
                        }
                    }
                }
                offset -= adj;
                int count;
                if (bits.NextBit() != 0) count = 3;
                else if (bits.NextBit() != 0) count = 4;
                else if (bits.NextBit() != 0) count = 5;
                else if (bits.NextBit() != 0) count = 6;
                else if (bits.NextBit() != 0) count = bits.NextBit() != 0 ? 8 : 7;
                else if (bits.NextBit() == 0)
                {
                    count = 9;
                    if (bits.NextBit() != 0) count += 4;
                    if (bits.NextBit() != 0) count += 2;
                    if (bits.NextBit() != 0) count++;
                }
                else
                {
                    if (bits.Position >= input.Length) break;
                    count = input[bits.Position++] + 17;
                }
                int src = dst + offset;
                if (src < 0)
                {
                    if (allowPartial) break;
                    throw new InvalidDataException("Invalid Pola back-reference offset.");
                }
                count = Math.Min(count, output.Length - dst);
                Wave7Batch1Helper.CopyOverlapped(output, src, dst, count);
                dst += count;
            }
            else
            {
                if (bits.Position >= input.Length) break;
                int offset = input[bits.Position++] - 256;
                if (bits.NextBit() == 0)
                {
                    if (offset != -1)
                    {
                        int src = dst + offset;
                        if (src < 0 || src + 1 >= output.Length)
                        {
                            if (allowPartial) break;
                            throw new InvalidDataException("Invalid Pola short back-reference.");
                        }
                        output[dst++] = output[src++];
                        output[dst++] = output[src];
                    }
                    else if (bits.NextBit() == 0)
                    {
                        break;
                    }
                }
                else
                {
                    offset -= 256;
                    if (bits.NextBit() == 0) offset -= 1024;
                    if (bits.NextBit() == 0) offset -= 512;
                    if (bits.NextBit() == 0) offset -= 256;
                    int src = dst + offset;
                    if (src < 0 || src + 1 >= output.Length)
                    {
                        if (allowPartial) break;
                        throw new InvalidDataException("Invalid Pola long pair back-reference.");
                    }
                    output[dst++] = output[src++];
                    output[dst++] = output[src];
                }
            }
        }
        return output.AsSpan(0, unpackedSize).ToArray();
    }

    private struct PolaBits(byte[] data)
    {
        public int Position;
        private int _bits = 2;

        public int NextBit()
        {
            int bit = _bits & 1;
            _bits >>= 1;
            if (_bits == 1)
            {
                if (Position + 2 > data.Length)
                {
                    _bits = 2;
                    return -1;
                }
                _bits = U16(data, Position) | 0x10000;
                Position += 2;
            }
            return bit;
        }
    }
}

internal sealed class AdvSysGwdImage() : ClassicImage("image.advsys.gwd", "AdvSys3 GWD", "AdvSys", ".gwd")
{
    private static readonly Lazy<byte[]> DeltaTable = new(BuildDeltaTable);

    private static byte[] BuildDeltaTable()
    {
        byte[] table = new byte[256 * 256];
        for (int j = 0; j < 256; j++)
        {
            for (int i = 0; i < 256; i++)
            {
                int prev = i >= 0x80 ? 0xFF - i : i;
                int v;
                if (2 * prev < j) v = j;
                else if ((j & 1) != 0) v = prev + ((j + 1) >> 1);
                else v = prev - (j >> 1);
                table[(j << 8) | i] = (byte)(i >= 0x80 ? 0xFF - v : v);
            }
        }
        return table;
    }

    private static bool TryReadHeader(IBinarySource s, long offset, ResourceLimits l, out int w, out int h, out int bpp, out uint dataSize)
    {
        w = h = bpp = 0;
        dataSize = 0;
        if (offset < 0 || offset + 12 > s.Length) return false;
        Span<byte> hdr = stackalloc byte[12];
        s.ReadExactlyAt(offset, hdr);
        if (!hdr.Slice(4, 3).SequenceEqual("GWD"u8)) return false;
        dataSize = U32(hdr, 0);
        w = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(7, 2));
        h = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(9, 2));
        bpp = hdr[11];
        if (bpp is not (8 or 24) || w <= 0 || h <= 0) return false;
        if (dataSize < 8 || offset + 4L + dataSize > s.Length) return false;
        return w <= l.MaxImageDimension && h <= l.MaxImageDimension && (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 13 || l.MaxProbeBytes < 12) return false;
        return TryReadHeader(s, 0, l, out _, out _, out _, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(s, 0, c.Limits, out int w, out int h, out int bpp, out uint dataSize), "Invalid AdvSys GWD header.");
        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] mainRaw = Bytes(s, 12, dataSize - 8, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] image = Unpack(mainRaw, w, h, bpp, c.CancellationToken);
        byte[] rgba = new byte[rgbaLen];

        if (bpp == 8)
        {
            for (int i = 0; i < w * h; i++)
            {
                byte v = image[i];
                int d = i * 4;
                rgba[d] = v; rgba[d + 1] = v; rgba[d + 2] = v; rgba[d + 3] = 255;
            }
        }
        else
        {
            byte[]? alpha = null;
            long alphaFlagOff = 4L + dataSize;
            if (alphaFlagOff + 1 < s.Length && s.ReadUInt8(alphaFlagOff) == 1 &&
                TryReadHeader(s, alphaFlagOff + 1, c.Limits, out int aw, out int ah, out int abpp, out uint aSize) &&
                abpp == 8 && aw == w && ah == h)
            {
                byte[] alphaRaw = Bytes(s, alphaFlagOff + 13, aSize - 8, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                alpha = Unpack(alphaRaw, w, h, 8, c.CancellationToken);
            }

            int count = w * h;
            for (int i = 0; i < count; i++)
            {
                if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int sp = i * 3;
                int dp = i * 4;
                rgba[dp] = image[sp + 2];
                rgba[dp + 1] = image[sp + 1];
                rgba[dp + 2] = image[sp];
                rgba[dp + 3] = alpha is not null ? (byte)~alpha[i] : (byte)255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] Unpack(byte[] input, int width, int height, int bpp, CancellationToken ct)
    {
        int stride = checked(width * (bpp / 8));
        byte[] output = new byte[checked(stride * height)];
        byte[] line = new byte[width];
        byte[] table = DeltaTable.Value;
        var bits = new GwdBits(input);
        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            if (bpp == 8)
            {
                FillLine(ref bits, line, width, table);
                Buffer.BlockCopy(line, 0, output, dst, width);
            }
            else
            {
                for (int ch = 0; ch < 3; ch++)
                {
                    FillLine(ref bits, line, width, table);
                    int p = dst + ch;
                    for (int x = 0; x < width; x++)
                    {
                        output[p] = line[x];
                        p += 3;
                    }
                }
            }
            dst += stride;
        }
        return output;
    }

    private static void FillLine(ref GwdBits bits, byte[] line, int width, byte[] table)
    {
        for (int dst = 0; dst < width;)
        {
            int len = bits.ReadBits(3);
            Require(len >= 0, "Truncated GWD bitstream.");
            int n = 1;
            while (true)
            {
                int b = bits.ReadBit();
                Require(b >= 0, "Truncated GWD run length.");
                if (b != 0) break;
                n++;
                Require(n < 24, "Invalid GWD run length.");
            }
            int extra = bits.ReadBits(n);
            Require(extra >= 0, "Truncated GWD run extra bits.");
            int count = extra + (1 << n) - 1;
            Require(count > 0 && dst + count <= width, "GWD line overflow.");
            if (len != 0)
            {
                for (int j = 0; j < count; j++)
                {
                    int val = bits.ReadBits(len + 1);
                    Require(val >= 0, "Truncated GWD pixel value.");
                    line[dst++] = (byte)val;
                }
            }
            else
            {
                line.AsSpan(dst, count).Clear();
                dst += count;
            }
        }
        for (int i = 1; i < width; i++)
            line[i] = table[(line[i] << 8) | line[i - 1]];
    }

    private struct GwdBits(byte[] data)
    {
        private int _pos;
        private int _buf;
        private int _count;

        public int ReadBit()
        {
            if (_count == 0)
            {
                if (_pos >= data.Length) return -1;
                _buf = data[_pos++];
                _count = 8;
            }
            _count--;
            return (_buf >> _count) & 1;
        }

        public int ReadBits(int count)
        {
            int v = 0;
            for (int i = 0; i < count; i++)
            {
                int b = ReadBit();
                if (b < 0) return -1;
                v = (v << 1) | b;
            }
            return v;
        }
    }
}
