// Format references (MIT): GARbro-Mod ArcFormats/uGOS/ImageBMP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class UGosBmpImage()
    : ClassicImage("image.ugos.bmp", "uGOS Compressed BMP", "uGOS", ".bmp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length <= 0x10 || l.MaxProbeBytes < 0x10) return false;
        Span<byte> hdr = stackalloc byte[0x10];
        s.ReadExactlyAt(0, hdr);
        if (hdr[0] != (byte)'F' || (hdr[1] & 0x5F) != (byte)'E') return false;
        int bpp = hdr[2];
        if (bpp is not (8 or 24 or 32) || hdr[3] != 0) return false;
        int w = U16(hdr, 4);
        int h = U16(hdr, 6);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var (w, h, bgrxBottomUp, bpp) = DecodeRaw(s, c);
        byte[] rgba = new byte[Pixels(w, h, c.Limits)];
        int stride = checked(w * 4);
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int sr = (h - 1 - y) * stride;
            int dr = y * stride;
            if (bpp == 8)
            {
                for (int x = 0; x < w; x++)
                {
                    byte v = bgrxBottomUp[sr + x * 4];
                    rgba[dr] = v;
                    rgba[dr + 1] = v;
                    rgba[dr + 2] = v;
                    rgba[dr + 3] = 255;
                    dr += 4;
                }
            }
            else
            {
                for (int x = 0; x < w; x++)
                {
                    int sp = sr + x * 4;
                    rgba[dr] = bgrxBottomUp[sp + 2];
                    rgba[dr + 1] = bgrxBottomUp[sp + 1];
                    rgba[dr + 2] = bgrxBottomUp[sp];
                    rgba[dr + 3] = bpp == 32 ? bgrxBottomUp[sp + 3] : (byte)255;
                    dr += 4;
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    internal static (int Width, int Height, byte[] BgrxBottomUp, int Bpp) DecodeRaw(IBinarySource s, OperationContext c)
    {
        Bounds(0, 0x10, s.Length);
        byte[] hdr = Bytes(s, 0, 0x10, 0x10);
        Require(hdr[0] == (byte)'F' && (hdr[1] & 0x5F) == (byte)'E', "Invalid uGOS BMP signature.");
        int bpp = hdr[2];
        Require(bpp is 8 or 24 or 32 && hdr[3] == 0, "Invalid uGOS BMP bit depth.");
        int w = U16(hdr, 4);
        int h = U16(hdr, 6);
        int outLen = Pixels(w, h, c.Limits);
        byte[] payload = Bytes(s, 0x10, s.Length - 0x10, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var reader = new DetBmpReader(payload, w, h, bpp, outLen, c.CancellationToken);
        reader.Unpack();
        return (w, h, reader.Output, bpp);
    }

    private sealed class DetBmpReader
    {
        private static readonly sbyte[] OffsetsX =
        [
            -1,  0,  1, -1, -2, -2, -2,
            -1,  0,  1,  2,  2, -3, -3, -3, -3, -2,
            -1,  0,  1,  2,  3,  3,  3, -4, -4, -4, -4, -4, -3, -2,
            -1,  0,  1,  2,  3,  4,  4,  4,  4
        ];

        private static readonly sbyte[] OffsetsY =
        [
             0, -1, -1, -1,
             0, -1, -2, -2, -2, -2, -2, -1,
             0, -1, -2, -3, -3, -3, -3, -3, -3, -3, -2, -1,
             0, -1, -2, -3, -4, -4, -4, -4, -4, -4, -4, -4, -4, -3, -2, -1
        ];

        private readonly byte[] _input;
        private readonly int _width;
        private readonly int _bpp;
        private readonly CancellationToken _ct;
        private readonly byte[] _t1 = new byte[512];
        private readonly byte[] _t2 = new byte[512];
        private readonly byte[] _leadZeros = new byte[256];
        private readonly int[] _symKind = new int[163];
        private readonly int[] _neighborOff = new int[40];
        private readonly int[] _mtf = new int[163];
        private int _pos;
        private uint _bits = 0x80;

        public byte[] Output { get; }

        public DetBmpReader(byte[] input, int width, int height, int bpp, int outLen, CancellationToken ct)
        {
            _input = input;
            _width = width;
            _bpp = bpp;
            _ct = ct;
            Output = new byte[outLen];
            InitTables();
        }

        private byte NextByte()
        {
            Require(_pos < _input.Length, "Truncated uGOS BMP stream.");
            return _input[_pos++];
        }

        public void Unpack()
        {
            int dst = 0;
            int step = 0;
            while (dst < Output.Length)
            {
                if ((step++ & 0x3FFF) == 0) _ct.ThrowIfCancellationRequested();
                int v32 = ReadNext();
                int v33 = v32 - 2;
                Require(v33 >= 0 && v33 < _mtf.Length, "Invalid uGOS MTF index.");
                int v34 = _mtf[v33];
                int v35 = _symKind[v34];
                int v36 = v33;
                int v37 = Math.Max(v32 - 4, 0);
                for (int i = v33 - v37; i > 0; i--)
                {
                    _mtf[v36] = _mtf[v36 - 1];
                    v36--;
                }
                _mtf[v36] = v34;

                if (v35 == 2)
                {
                    int v49 = ReadNext();
                    int v57 = ReadNext();
                    int off = (((v49 & 1) - 1) ^ (v57 - 2)) - _width * ((v49 & 1) - 1 + v49 / 2);
                    int src = dst + 4 * off;
                    Require(src >= 0 && src + 4 <= Output.Length && dst + 4 <= Output.Length, "Invalid uGOS pixel copy.");
                    Buffer.BlockCopy(Output, src, Output, dst, 4);
                    dst += 4;
                    continue;
                }

                if (v35 >= 43)
                {
                    int pred;
                    if (v35 >= 123)
                    {
                        int n = _neighborOff[v35 - 123];
                        pred = ReadPx(dst - 4 * _width) + ReadPx(dst + 4 * n) - ReadPx(dst + 4 * (n - _width));
                    }
                    else if (v35 >= 83)
                    {
                        int n = _neighborOff[v35 - 83];
                        pred = ReadPx(dst + 4 * n) + ReadPx(dst - 4) - ReadPx(dst + 4 * n - 4);
                    }
                    else
                    {
                        pred = ReadPx(dst + 4 * _neighborOff[v35 - 43]);
                    }

                    int c1 = ReadNext();
                    int d1 = (c1 - 2) ^ -(c1 & 1);
                    pred += d1 << 15;

                    int c2 = ReadNext();
                    int d2 = (c2 - 2) ^ -(c2 & 1);
                    pred += d2 << 7;

                    int c3 = ReadNext();
                    int d3 = (c3 - 2) ^ -(c3 & 1);
                    d3 -= d3 >> 31;
                    BinaryPrimitives.WriteInt32LittleEndian(Output.AsSpan(dst, 4), pred + (d3 >> 1));
                    dst += 4;
                    continue;
                }

                if (v35 == 0)
                {
                    uint v60 = (uint)NextByte() << 16;
                    uint v38 = _bits & 0xFF;
                    v60 |= (uint)NextByte() << 8;
                    v60 |= NextByte();
                    v60 <<= 8;
                    v60 = (v60 ^ 0x80000080u) >> _leadZeros[v38];
                    _bits = v60;
                    BinaryPrimitives.WriteUInt32LittleEndian(Output.AsSpan(dst, 4), (v38 << 16) ^ (v60 >> 8));
                    dst += 4;
                    continue;
                }

                int r1 = ReadNext();
                int r2 = ReadNext();
                int rel = (((r1 & 1) - 1) ^ (r2 - 2)) - _width * ((r1 & 1) - 1 + (r1 >> 1));
                int src2 = dst + 4 * rel;
                if (v35 == 1)
                {
                    int count = ReadNext() * 4;
                    Require(count >= 0, "Invalid uGOS run length.");
                    Wave7Batch1Helper.CopyOverlapped(Output, src2, dst, count);
                    dst += count;
                    continue;
                }

                int dFlag;
                if ((_bits & 0xFF) == 0x80)
                {
                    byte n = NextByte();
                    dFlag = n >> 7;
                    _bits = (uint)((n << 1) | 1);
                }
                else
                {
                    dFlag = (int)((_bits & 0xFF) >> 7);
                    _bits <<= 1;
                }

                int v90 = _neighborOff[v35 - 3];
                WritePredicted(src2, dst, v90);
                dst += 4;
                if (dFlag != 0 && dst + 4 <= Output.Length)
                {
                    WritePredicted(src2 + 4, dst, v90);
                    dst += 4;
                }
            }

            if (_bpp == 32)
            {
                dst = 3;
                while (dst < Output.Length)
                {
                    if ((dst & 0xFFFF) == 3) _ct.ThrowIfCancellationRequested();
                    byte alpha = ReadBits(8);
                    int count = ReadCount() + 1;
                    Require(count > 0, "Invalid uGOS alpha run.");
                    for (int i = 0; i < count && dst < Output.Length; i++, dst += 4)
                        Output[dst] = alpha;
                }
            }
        }

        private int ReadPx(int index)
        {
            Require(index >= 0 && index + 4 <= Output.Length, "Invalid uGOS predictor offset.");
            return BinaryPrimitives.ReadInt32LittleEndian(Output.AsSpan(index, 4));
        }

        private void WritePredicted(int src2, int dst, int neighbor)
        {
            int a = ReadPx(src2);
            int b = ReadPx(dst + 4 * neighbor);
            int c = ReadPx(src2 + 4 * neighbor);
            int rb = (a & 0xFF00FF) + (b & 0xFF00FF) - (c & 0xFF00FF);
            int val = (rb & 0xFF00FF) + (((a & 0xFF00) + (b & 0xFF00) - (c & 0xFF00)) & 0xFF00);
            BinaryPrimitives.WriteInt32LittleEndian(Output.AsSpan(dst, 4), val);
        }

        private int ReadNext()
        {
            _bits &= 0xFF;
            int v26 = _t1[2 * _bits];
            int v23 = _t1[2 * _bits + 1];
            while (v23 == 0)
            {
                int b = NextByte();
                v26 += _t2[2 * b];
                v23 = _t2[2 * b + 1];
                Require(v26 < 128, "Invalid uGOS symbol length.");
            }
            int v27 = _leadZeros[v23];
            int v28 = v23 + 256;
            if (v26 - v27 > 0)
            {
                uint v29 = (uint)(v26 - v27 - 1);
                int v30 = NextByte() + (int)((v28 << v27) & 0xFFFFFF00);
                if ((int)v29 >= 8)
                {
                    for (uint cnt = v29 >> 3; cnt != 0; cnt--)
                        v30 = (v30 << 8) | NextByte();
                    v29 -= 8 * (v29 >> 3);
                }
                v28 = (v30 << 1) | 1;
                v26 = (int)v29;
            }
            _bits = (uint)(v28 << v26);
            return (int)(_bits >> 8);
        }

        private byte ReadBits(int count)
        {
            _bits &= 0xFF;
            int v4 = _leadZeros[_bits];
            int v5 = count - v4;
            uint result;
            if (v5 <= 0)
            {
                result = _bits >> (8 - count);
                _bits = (_bits << count) & 0xFF;
            }
            else
            {
                int v6 = (int)(_bits >> (8 - v4));
                if (v5 > 8)
                {
                    int n = ((v5 - 9) >> 3) + 1;
                    while (n-- > 0)
                    {
                        v6 = NextByte() + (v6 << 8);
                        v5 -= 8;
                    }
                }
                _bits = NextByte();
                result = (uint)((v6 << v5) + (_bits >> (8 - v5)));
                _bits = ((_bits << v5) + (1u << (v5 - 1))) & 0xFFu;
            }
            return (byte)result;
        }

        private int ReadCount()
        {
            _bits &= 0xFF;
            int idx = (int)_bits;
            int i = _t1[2 * idx];
            uint v4 = _t1[2 * idx + 1];
            while (v4 == 0)
            {
                idx = NextByte();
                i += _t2[2 * idx];
                v4 = _t2[2 * idx + 1];
                Require(i < 128, "Invalid uGOS alpha count length.");
            }
            _bits = v4;
            int v5 = _leadZeros[v4];
            if (i - v5 <= 0)
            {
                _bits = v4 << i;
                return (int)((v4 + 256) >> (8 - i)) - 2;
            }
            int v6 = i - v5;
            uint v7 = (v4 + 256) >> (8 - v5);
            if (v6 > 8)
            {
                int loops = ((v6 - 9) >> 3) + 1;
                for (int k = 0; k < loops; k++)
                    v7 = (v7 << 8) | NextByte();
                v6 -= 8 * loops;
            }
            _bits = NextByte();
            uint n = (v7 << v6) + (_bits >> (8 - v6));
            _bits = (_bits << v6) + (1u << (v6 - 1));
            return (int)n - 2;
        }

        private void InitTables()
        {
            for (int i = 0; i < 256; i++)
            {
                byte v1 = 0;
                sbyte v2 = (sbyte)i;
                if (i != 0)
                {
                    while (v2 < 0)
                    {
                        v2 <<= 1;
                        v1++;
                    }
                    v2 <<= 1;
                    if (v2 == 0) v1--;
                }
                _t1[2 * i] = (byte)(v1 + 1);
                _t1[2 * i + 1] = (byte)v2;

                byte v4 = 0;
                sbyte v3 = (sbyte)i;
                if (i != 0)
                {
                    while (v3 < 0)
                    {
                        v3 <<= 1;
                        v4++;
                    }
                    v3 <<= 1;
                }
                _t2[2 * i] = v4;
                _t2[2 * i + 1] = (byte)(v3 + (1 << v4));

                byte v5 = 0;
                for (int j = i; (j & 0x7F) != 0; j <<= 1)
                    v5++;
                _leadZeros[i] = v5;
            }

            Span<int> map = stackalloc int[163];
            map[0] = 0;
            map[1] = 1;
            map[2] = 2;
            int v = 44;
            for (int i = 3; i < 43; i++)
            {
                map[i] = i + 120;
                map[i + 40] = i;
                map[i + 80] = v - 1;
                map[i + 120] = v;
                v += 2;
            }
            for (int i = 0; i < 163; i++)
            {
                _symKind[map[i]] = i;
                _mtf[i] = i;
            }
            for (int i = 0; i < 40; i++)
                _neighborOff[i] = OffsetsX[i] + _width * OffsetsY[i];
        }
    }
}
