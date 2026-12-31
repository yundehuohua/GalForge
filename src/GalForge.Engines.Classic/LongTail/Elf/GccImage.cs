// Format references (MIT): GARbro-Mod ArcFormats/elf/ImageGCC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ElfGccImage()
    : ClassicImage("image.elf.gcc", "elf AI5WIN GCC", "elf", ".gcc")
{
    private const uint SigR24m = 0x6D343252u;
    private const uint SigR24n = 0x6E343252u;
    private const uint SigG24m = 0x6D343247u;
    private const uint SigG24n = 0x6E343247u;

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [SigR24m, SigR24n, SigG24m, SigG24n]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 12) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (SigR24m or SigR24n or SigG24m or SigG24n)) return false;
        bool masked = sig is SigR24m or SigG24m;
        if (s.Length < (masked ? 0x20 : 0x14)) return false;
        int w = s.ReadUInt16LE(8);
        int h = s.ReadUInt16LE(10);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] input = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        uint sig = U32(input, 0);
        int ox = (short)U16(input, 4);
        int oy = (short)U16(input, 6);
        int w = U16(input, 8);
        int h = U16(input, 10);
        int rgbaLen = Pixels(w, h, c.Limits);
        var reader = new GccReader(input, sig, ox, oy, w, h, rgbaLen, c.Limits, c.CancellationToken);
        byte[] rgba = reader.Unpack();
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
    }

    private sealed class GccReader(
        byte[] input,
        uint sig,
        int offsetX,
        int offsetY,
        int width,
        int height,
        int rgbaLen,
        ResourceLimits limits,
        CancellationToken ct)
    {
        private readonly ushort[] _counts = new ushort[0x100];
        private readonly ushort[] _bases = new ushort[0x100];
        private readonly ushort[] _links = new ushort[0x10000];
        private byte[] _bgr = [];
        private int _bitIndex;
        private int _bitCurrent;
        private int _bitMask;
        private int _dst;
        private int _alphaW;
        private int _alphaH;

        public byte[] Unpack()
        {
            bool masked = sig is SigR24m or SigG24m;
            bool alt = sig is SigR24m or SigR24n;
            int dataOff = masked ? 0x20 : 0x14;
            Require(dataOff <= input.Length, "Truncated GCC header.");

            if (alt) AltUnpack(dataOff);
            else LzssUnpack(dataOff);

            if (!masked)
                return BgrBottomUpToRgba(null);

            byte[] alpha = UnpackAlpha();
            if (offsetX < 0 || offsetY < 0 ||
                _alphaW < checked(offsetX + width) ||
                _alphaH < checked(offsetY + height))
            {
                return BgrBottomUpToRgba(null);
            }
            return BgrBottomUpToRgba(alpha);
        }

        private byte[] BgrBottomUpToRgba(byte[]? alpha)
        {
            byte[] rgba = new byte[rgbaLen];
            int dst = 0;
            int alphaRow = alpha is null ? 0 : _alphaW * (_alphaH - offsetY - 1);
            for (int row = height - 1; row >= 0; row--)
            {
                if ((row & 63) == 0) ct.ThrowIfCancellationRequested();
                int src = row * width * 3;
                for (int x = 0; x < width; x++)
                {
                    rgba[dst++] = _bgr[src + 2];
                    rgba[dst++] = _bgr[src + 1];
                    rgba[dst++] = _bgr[src];
                    rgba[dst++] = alpha is null ? (byte)255 : alpha[alphaRow + offsetX + x];
                    src += 3;
                }
                alphaRow -= _alphaW;
            }
            return rgba;
        }

        private void LzssUnpack(int offset)
        {
            int outLen = Size(checked((long)width * height * 3), limits.MaxMemoryCacheBytes);
            _bgr = ClassicWave4Helper.UnpackLzss(input.AsSpan(offset), outLen, limits.MaxMemoryCacheBytes, ct);
        }

        private void ResetBitInput(int idx)
        {
            Require(idx >= 0 && idx <= input.Length, "Invalid GCC bitstream offset.");
            _bitIndex = idx;
            _bitMask = 0x80;
        }

        private bool NextBit()
        {
            _bitMask <<= 1;
            if (_bitMask == 0x100)
            {
                Require(_bitIndex < input.Length, "Truncated GCC bitstream.");
                _bitCurrent = input[_bitIndex++];
                _bitMask = 1;
            }
            return (_bitCurrent & _bitMask) != 0;
        }

        private int ReadCount()
        {
            int bitCount = 0;
            while (!NextBit())
            {
                bitCount++;
                Require(bitCount < 30, "Invalid GCC gamma length.");
            }
            int result = 1;
            for (int i = 0; i < bitCount; i++)
            {
                result <<= 1;
                if (NextBit()) result |= 1;
            }
            return result;
        }

        private byte[] UnpackAlpha()
        {
            _alphaW = U16(input, 0x18);
            _alphaH = U16(input, 0x1A);
            Require(_alphaW > 0 && _alphaH > 0, "Invalid GCC alpha dimensions.");
            Pixels(_alphaW, _alphaH, limits);
            int total = Size(checked((long)_alphaW * _alphaH), limits.MaxMemoryCacheBytes);
            byte[] alpha = new byte[total];
            int offset = checked(0x20 + I32(input, 0x0C));
            ResetBitInput(offset);
            int src = checked(offset + I32(input, 0x1C));
            Require(src >= 0 && src <= input.Length, "Invalid GCC alpha data offset.");
            int dst = 0;
            while (dst < total)
            {
                if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                if (NextBit())
                {
                    int count = ReadCount();
                    Require(src < input.Length && count > 0 && count <= total - dst, "Invalid GCC alpha run.");
                    byte v = input[src++];
                    alpha.AsSpan(dst, count).Fill(v);
                    dst += count;
                }
                else
                {
                    Require(src < input.Length, "Truncated GCC alpha literal.");
                    alpha[dst++] = input[src++];
                }
            }
            return alpha;
        }

        private void AltUnpack(int offset)
        {
            int total = Size(checked((long)width * height * 3), limits.MaxMemoryCacheBytes);
            _bgr = new byte[total];
            byte[] chunk = new byte[0x10001];
            int src = checked(offset + I32(input, 0x10));
            Require(src >= 0 && src <= input.Length, "Invalid GCC data offset.");
            ResetBitInput(offset);
            _dst = 0;
            int done = 0;
            while (done < total)
            {
                ct.ThrowIfCancellationRequested();
                int chunkSize = Math.Min(total - done, 0xFFFF);
                if (NextBit())
                {
                    src = ReadCompressedChunk(src, chunk, chunkSize + 2);
                    DecodeChunk(chunk, chunkSize);
                }
                else
                {
                    src = ReadRawChunk(src, chunkSize);
                }
                done += chunkSize;
            }
        }

        private void DecodeChunk(byte[] chunk, int chunkSize)
        {
            Array.Clear(_counts);
            for (int i = 0; i < chunkSize; i++)
                _counts[chunk[2 + i]]++;
            ushort acc = 0;
            for (int r = 0; r < 0x100; r++)
            {
                _bases[r] = acc;
                acc += _counts[r];
                _counts[r] = 0;
            }
            for (int i = 0; i < chunkSize; i++)
            {
                int sym = chunk[2 + i];
                int pos = _counts[sym] + _bases[sym];
                _links[pos] = (ushort)i;
                _counts[sym]++;
            }
            int seed = U16(chunk, 0);
            Require(seed < chunkSize, "Invalid GCC BWT seed index.");
            int next = _links[seed];
            Require(_dst + chunkSize <= _bgr.Length, "GCC output overflow.");
            for (int i = 0; i < chunkSize; i++)
            {
                _bgr[_dst++] = chunk[2 + next];
                next = _links[next];
            }
        }

        private int ReadCompressedChunk(int src, byte[] chunk, int chunkSize)
        {
            Span<byte> mtfRun = stackalloc byte[0x10];
            Span<byte> mtfLit = stackalloc byte[0x10];
            for (byte i = 0; i < 0x10; i++)
            {
                mtfRun[i] = i;
                mtfLit[i] = i;
            }

            int outPos = 0;
            int prev = -1;
            while (outPos < chunkSize)
            {
                if ((outPos & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                int sym;
                int litIdx;
                if (!NextBit())
                {
                    if (NextBit())
                    {
                        litIdx = ReadCount();
                        Require(litIdx >= 0 && litIdx < 0x10, "Invalid GCC MTF index.");
                        sym = mtfLit[litIdx];
                        chunk[outPos++] = (byte)sym;
                    }
                    else
                    {
                        if (NextBit())
                        {
                            int delta = ReadCount();
                            sym = NextBit() ? (prev - delta) & 0xFF : (prev + delta) & 0xFF;
                        }
                        else
                        {
                            Require(src < input.Length, "Truncated GCC chunk literal.");
                            sym = input[src++];
                        }
                        chunk[outPos++] = (byte)sym;
                        litIdx = FindMtf(mtfLit, (byte)sym);
                    }
                }
                else
                {
                    int runIdx;
                    int count = ReadCount();
                    Require(count > 0 && count <= chunkSize - outPos, "Invalid GCC chunk run length.");
                    if (NextBit())
                    {
                        runIdx = 0;
                        sym = mtfRun[0];
                    }
                    else if (NextBit())
                    {
                        runIdx = ReadCount();
                        Require(runIdx >= 0 && runIdx < 0x10, "Invalid GCC run MTF index.");
                        sym = mtfRun[runIdx];
                    }
                    else
                    {
                        if (NextBit())
                        {
                            int delta = ReadCount();
                            sym = NextBit() ? (prev - delta) & 0xFF : (prev + delta) & 0xFF;
                        }
                        else
                        {
                            Require(src < input.Length, "Truncated GCC run literal.");
                            sym = input[src++];
                        }
                        runIdx = FindMtf(mtfRun, (byte)sym);
                    }
                    if (runIdx != 0)
                    {
                        for (int i = runIdx & 0xF; i != 0; i--)
                            mtfRun[i] = mtfRun[i - 1];
                        mtfRun[0] = (byte)sym;
                    }
                    chunk.AsSpan(outPos, count).Fill((byte)sym);
                    outPos += count;
                    litIdx = FindMtf(mtfLit, (byte)sym);
                }

                if ((byte)litIdx != 0)
                {
                    for (int k = litIdx & 0xF; k != 0; k--)
                        mtfLit[k] = mtfLit[k - 1];
                    mtfLit[0] = (byte)sym;
                }
                prev = (sbyte)sym;
            }
            return src;
        }

        private static int FindMtf(ReadOnlySpan<byte> table, byte value)
        {
            for (int i = 0; i < 0x10; i++)
                if (table[i] == value) return i;
            return 0xFF;
        }

        private int ReadRawChunk(int src, int chunkSize)
        {
            int n = 0;
            while (n < chunkSize)
            {
                if (!NextBit())
                {
                    Bounds(src, 3, input.Length);
                    Require(_dst + 3 <= _bgr.Length, "GCC raw output overflow.");
                    _bgr[_dst++] = input[src++];
                    _bgr[_dst++] = input[src++];
                    _bgr[_dst++] = input[src++];
                    n += 3;
                }
                else
                {
                    int count = ReadCount();
                    Bounds(src, 3, input.Length);
                    Require(count > 0 && (long)count * 3 <= _bgr.Length - _dst, "GCC raw run overflow.");
                    byte b = input[src++];
                    byte g = input[src++];
                    byte r = input[src++];
                    for (int i = 0; i < count; i++)
                    {
                        _bgr[_dst++] = b;
                        _bgr[_dst++] = g;
                        _bgr[_dst++] = r;
                    }
                    n += 3 * count;
                }
            }
            return src;
        }
    }
}
