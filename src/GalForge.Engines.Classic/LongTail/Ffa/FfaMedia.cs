// Format references (MIT): GARbro-Mod ArcFormats/Ffa/AudioWA1.cs, AudioWA2.cs & ImagePT1.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class FfaTables
{
    internal static readonly ushort[] WaSampleTable =
    [
        0x39, 0x39, 0x39, 0x39, 0x4D, 0x66, 0x80, 0x99,
        0x39, 0x39, 0x39, 0x39, 0x4D, 0x66, 0x80, 0x99,
    ];
}

internal sealed class FfaWa1Audio() : LongTailAudio("Ffa", "WA1", ".wa1")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x10) return false;
        int packed = s.ReadInt32LE(0);
        if (packed < 0) return false;
        if (packed <= 12)
        {
            if (packed is not (0 or 4 or 8 or 12)) return false;
            if (!Magic(s, "RIFF"u8, 4) || !Magic(s, "WAVEfmt "u8, 12) || !Magic(s, "data"u8, 0x28))
                return false;
            int dataSize = s.ReadInt32LE(0x2C);
            return dataSize > 0 && dataSize <= l.MaxMemoryCacheBytes;
        }
        if (packed + 8L != s.Length) return false;
        int unpacked = s.ReadInt32LE(4);
        if (unpacked < 0x30 || unpacked > l.MaxMemoryCacheBytes) return false;
        try
        {
            int readLen = (int)Math.Min(packed, Math.Max(64L, l.MaxProbeBytes - 8L));
            byte[] src = s.ReadBytesAt(8, readLen);
            byte[] prefix = UnpackLzssPrefix(src, Math.Min(unpacked, 0x30));
            return (prefix.Length >= 12 && prefix.AsSpan(0, 4).SequenceEqual("RIFF"u8) && prefix.AsSpan(8, 4).SequenceEqual("WAVE"u8))
                   || (prefix.Length >= 0x30 && I32(prefix, 0) is (0 or 4 or 8 or 12) &&
                       prefix.AsSpan(4, 4).SequenceEqual("RIFF"u8) && prefix.AsSpan(0x28, 4).SequenceEqual("data"u8));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override DecodedAudio Decode(IBinarySource source, OperationContext context)
    {
        long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        int packed = source.ReadInt32LE(0);
        byte[] input;
        if (packed > 12)
        {
            Require(packed + 8L == source.Length, "Invalid WA1 LZSS size.");
            int unpacked = Size(source.ReadInt32LE(4), max);
            byte[] lz = Bytes(source, 8, packed, max, context.CancellationToken);
            byte[] data = Wave2.Lzss(lz, unpacked, 0, 0xFEE, context.CancellationToken);
            if (data.Length >= 12 && data.AsSpan(0, 4).SequenceEqual("RIFF"u8))
                return BuildWavResult(data);
            input = data;
        }
        else
        {
            input = Bytes(source, 0, source.Length, max, context.CancellationToken);
        }

        byte[] wav = UnpackWa1(input, max, context.CancellationToken);
        return BuildWavResult(wav);
    }

    private static DecodedAudio BuildWavResult(byte[] wav)
    {
        Require(wav.Length >= 0x2C, "Truncated WA1 WAV header.");
        int channels = U16(wav, 22);
        int rate = I32(wav, 24);
        int bits = U16(wav, 34);
        return new DecodedAudio(wav, "wav", rate > 0 ? rate : null, channels > 0 ? channels : null, bits > 0 ? bits : null, ".wav");
    }

    private static byte[] UnpackLzssPrefix(byte[] src, int target)
    {
        byte[] frame = new byte[4096];
        byte[] output = new byte[target];
        int p = 0, dst = 0, fp = 0xFEE;
        while (p < src.Length && dst < target)
        {
            int flags = src[p++];
            for (int bit = 1; bit < 256 && p < src.Length && dst < target; bit <<= 1)
            {
                if ((flags & bit) != 0)
                {
                    byte b = src[p++];
                    frame[fp] = b;
                    fp = (fp + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    if (p + 1 >= src.Length) return output.AsSpan(0, dst).ToArray();
                    int lo = src[p++], hi = src[p++];
                    int off = lo | ((hi & 0xF0) << 4);
                    int cnt = (hi & 0x0F) + 3;
                    for (int k = 0; k < cnt && dst < target; k++)
                    {
                        byte b = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[fp] = b;
                        fp = (fp + 1) & 0xFFF;
                        output[dst++] = b;
                    }
                }
            }
        }
        return output.AsSpan(0, dst).ToArray();
    }

    private static byte[] UnpackWa1(byte[] input, long maxBytes, CancellationToken ct)
    {
        Require(input.Length >= 0x30 && input.AsSpan(4, 4).SequenceEqual("RIFF"u8) &&
                input.AsSpan(0x28, 4).SequenceEqual("data"u8), "Invalid WA1 stream header.");
        int type = I32(input, 0);
        int dataSize = Size(I32(input, 0x2C), maxBytes - 0x2C);
        Require(dataSize > 0, "Empty WA1 audio stream.");
        byte[] output = new byte[checked(dataSize + 0x2C)];
        Buffer.BlockCopy(input, 4, output, 0, 0x2C);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4, 4), output.Length - 8);

        switch (type)
        {
            case 0: UnpackNibble(input, output, dataSize >> 1, 1, 0, 0, ct); break;
            case 4: UnpackHuffman(input, output, dataSize >> 1, 1, 0, ct); break;
            case 8:
                UnpackNibble(input, output, dataSize >> 2, 2, 0, 0, ct);
                break;
            case 12:
                UnpackHuffman(input, output, dataSize >> 2, 2, 0, ct);
                break;
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported WA1 type {type}.");
        }
        return output;
    }

    private static void UnpackNibble(byte[] input, byte[] output, int samplesPerChannel, int channels, int initSrc, int initDst, CancellationToken ct)
    {
        int src = 0x30 + initSrc;
        int stride = channels * 2;
        for (int ch = 0; ch < channels; ch++)
        {
            int dst = 0x2C + initDst + ch * 2;
            uint step = 127;
            int sample = 0;
            int state = ch;
            for (int j = 0; j < samplesPerChannel; j++)
            {
                if ((j & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                if ((state >> 8) == 1)
                {
                    Require(src < input.Length, "Truncated WA1 nibble stream.");
                    state = input[src++];
                }
                else
                {
                    Require(src < input.Length, "Truncated WA1 nibble stream.");
                    state = 0x100 | (input[src] >> 4);
                }
                int code = state & 0x0F;
                uint diff = (step * (uint)((2 * (code & 7) + 1) & 0xFF)) >> 3;
                sample = (code & 8) != 0 ? sample - (int)(diff & 0xFFFF) : sample + (int)(diff & 0xFFFF);
                sample = Math.Clamp(sample, -32768, 32767);
                step = (uint)(FfaTables.WaSampleTable[code] * step) >> 6;
                step = Math.Clamp(step & 0xFFFF, 0x7Fu, 0x6000u);
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), (short)sample);
                dst += stride;
            }
        }
    }

    private static void UnpackHuffman(byte[] input, byte[] output, int samplesPerChannel, int channels, int initDst, CancellationToken ct)
    {
        int src = 0x30;
        int stride = channels * 2;
        int bitBuf = 0;
        int bitCount = 0;
        for (int ch = 0; ch < channels; ch++)
        {
            int dst = 0x2C + initDst + ch * 2;
            uint step = 127;
            int sample = 0;
            for (int j = 0; j < samplesPerChannel; j++)
            {
                if ((j & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                if (bitCount < 8)
                {
                    Require(src < input.Length, "Truncated WA1 Huffman stream.");
                    bitBuf |= input[src++] << bitCount;
                    bitCount += 8;
                }
                int code = DecodeHuffmanSymbol(ref bitBuf, ref bitCount);
                uint diff = (step * (uint)(((code & 7) << 1) + 1)) >> 3;
                sample = (code & 8) != 0 ? sample - (int)(diff & 0xFFFF) : sample + (int)(diff & 0xFFFF);
                sample = Math.Clamp(sample, -32768, 32767);
                step = (uint)(FfaTables.WaSampleTable[code] * step) >> 6;
                step = Math.Clamp(step & 0xFFFF, 0x7Fu, 0x6000u);
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), (short)sample);
                dst += stride;
            }
        }
    }

    private static int DecodeHuffmanSymbol(ref int buf, ref int count)
    {
        int low = buf & 0xFFFF;
        int sym;
        int used;
        if ((low & 3) == 2) { sym = 0; used = 2; }
        else if ((low & 3) == 0) { sym = 8; used = 2; }
        else if ((low & 7) == 5) { sym = 1; used = 3; }
        else if ((low & 7) == 1) { sym = 9; used = 3; }
        else if ((low & 0x0F) == 11) { sym = 2; used = 4; }
        else if ((low & 0x0F) == 3) { sym = 10; used = 4; }
        else if ((low & 0x1F) == 23) { sym = 3; used = 5; }
        else if ((low & 0x1F) == 7) { sym = 11; used = 5; }
        else if ((low & 0x3F) == 47) { sym = 4; used = 6; }
        else if ((low & 0x3F) == 15) { sym = 12; used = 6; }
        else if ((low & 0x7F) == 95) { sym = 5; used = 7; }
        else if ((low & 0x7F) == 31) { sym = 13; used = 7; }
        else
        {
            sym = (low & 0xFF) switch
            {
                0x7F => 6,
                0xFF => 14,
                0xBF => 7,
                _ => 15,
            };
            used = 8;
        }
        buf = low >> used;
        count = (count - used) & 0xFF;
        return sym;
    }
}

internal sealed class FfaWa2Audio() : LongTailAudio("Ffa", "WA2", ".wa2")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("APCM"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x2D || l.MaxProbeBytes < 0x2C) return false;
        if (!Magic(s, "APCM"u8) || !Magic(s, "WAVEfmt "u8, 8)) return false;
        uint rate = s.ReadUInt32LE(0x18);
        int channels = s.ReadUInt16LE(0x16);
        uint pcmSize = s.ReadUInt32LE(0x28);
        return rate > 0 && channels is 1 or 2 && pcmSize > 0 && (pcmSize & 1) == 0;
    }

    protected override DecodedAudio Decode(IBinarySource source, OperationContext context)
    {
        byte[] hdr = Bytes(source, 0, 0x2C, 0x2C);
        int channels = U16(hdr, 0x16);
        uint rate = U32(hdr, 0x18);
        int bits = U16(hdr, 0x22);
        if (bits == 0) bits = 16;
        uint pcmSize = U32(hdr, 0x28);
        long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        int outLen = Size(pcmSize, max);
        byte[] packed = Bytes(source, 0x2C, source.Length - 0x2C, max, context.CancellationToken);
        byte[] pcm = new byte[outLen];

        int sample = 0;
        int step = 0x7F;
        bool secondNibble = false;
        int src = 0, cur = 0;
        for (int dst = 0; dst + 1 < pcm.Length; dst += 2)
        {
            if ((dst & 0xFFFF) == 0) context.CancellationToken.ThrowIfCancellationRequested();
            byte nibble;
            if (!secondNibble)
            {
                if (src >= packed.Length) break;
                cur = packed[src++];
                nibble = (byte)(cur >> 4);
            }
            else
            {
                nibble = (byte)(cur & 0x0F);
            }
            secondNibble = !secondNibble;
            int diff = (short)((step * (2 * (nibble & 7) + 1)) >> 3);
            sample = (nibble & 8) != 0 ? sample - diff : sample + diff;
            sample = Math.Clamp(sample, -32768, 32767);
            int nextStep = (step * FfaTables.WaSampleTable[nibble]) >> 6;
            step = Math.Clamp(nextStep, 0x7F, 0x6000);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(dst, 2), (short)sample);
        }
        return Pcm(pcm, rate, channels, bits, context);
    }
}

internal sealed class FfaPt1Image() : ClassicImage("image.ffa.pt1", "FFA System PT1", "Ffa", ".pt1")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x21 || l.MaxProbeBytes < 0x20) return false;
        Span<byte> h = stackalloc byte[0x20];
        s.ReadExactlyAt(0, h);
        int type = I32(h, 0);
        if (type is < 0 or > 3) return false;
        if (I32(h, 4) != -1) return false;
        uint w = U32(h, 16);
        uint hPx = U32(h, 20);
        int compSize = I32(h, 24);
        int uncompSize = I32(h, 28);
        if (w == 0 || hPx == 0 || w > l.MaxImageDimension || hPx > l.MaxImageDimension) return false;
        if ((long)w * hPx * 4 > l.MaxDecodedImageBytes) return false;
        if (uncompSize != (long)w * hPx * 3) return false;
        if (compSize <= 0 || 0x20L + compSize > s.Length) return false;
        if (type == 3 && 0x20L + compSize + 4L > s.Length) return false;
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x20, 0x20);
        int type = I32(h, 0);
        int ox = I32(h, 8);
        int oy = I32(h, 12);
        int w = Size(U32(h, 16), c.Limits.MaxImageDimension);
        int hPx = Size(U32(h, 20), c.Limits.MaxImageDimension);
        int compSize = Size(I32(h, 24), c.Limits.MaxMemoryCacheBytes);
        int uncompSize = Size(I32(h, 28), c.Limits.MaxMemoryCacheBytes);
        int rgbaLen = Pixels(w, hPx, c.Limits);
        Require(uncompSize == checked(w * hPx * 3), "Invalid PT1 unpacked size.");

        byte[] input = new byte[compSize + 8];
        Bounds(0x20, compSize, s.Length);
        s.ReadExactlyAt(0x20, input.AsSpan(0, compSize));
        byte[] output = new byte[uncompSize];
        byte[]? alphaPacked = null;
        if (type == 3)
        {
            long aPos = 0x20L + compSize;
            Bounds(aPos, 4, s.Length);
            int aSize = Size(s.ReadInt32LE(aPos), c.Limits.MaxMemoryCacheBytes);
            alphaPacked = Bytes(s, aPos + 4, aSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }

        switch (type)
        {
            case 0:
                UnpackLzss(input, output, 1, c.CancellationToken);
                break;
            case 1:
                UnpackLzss(input, output, 3, c.CancellationToken);
                break;
            case 2:
                new Pt1V2Decoder(input, output, w, hPx).Unpack(c.CancellationToken);
                break;
            case 3:
                new Pt1V2Decoder(input, output, w, hPx).Unpack(c.CancellationToken);
                break;
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported PT1 type {type}.");
        }

        byte[]? alpha = null;
        if (type == 3)
        {
            alpha = new byte[checked(w * hPx)];
            UnpackLzss(alphaPacked!, alpha, 1, c.CancellationToken);
        }

        byte[] rgba = new byte[rgbaLen];
        int pixels = w * hPx;
        for (int i = 0; i < pixels; i++)
        {
            int sp = i * 3;
            int dp = i * 4;
            rgba[dp] = output[sp + 2];
            rgba[dp + 1] = output[sp + 1];
            rgba[dp + 2] = output[sp];
            rgba[dp + 3] = alpha is not null ? alpha[i] : (byte)255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, hPx, rgba) { OffsetX = ox, OffsetY = oy }]));
    }

    private static void UnpackLzss(byte[] input, byte[] output, int repeat, CancellationToken ct)
    {
        byte[] frame = PopulateFrame();
        int src = 0, dst = 0, fp = 0xFEE;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte flags = input[src++];
            for (int mask = 1; mask != 0x100 && dst < output.Length; mask <<= 1)
            {
                if ((flags & mask) != 0)
                {
                    Require(src < input.Length, "Truncated PT1 LZSS literal.");
                    byte al = input[src++];
                    frame[fp] = al;
                    fp = (fp + 1) & 0xFFF;
                    for (int r = 0; r < repeat && dst < output.Length; r++) output[dst++] = al;
                }
                else
                {
                    Require(src + 1 < input.Length, "Truncated PT1 LZSS match.");
                    int off = input[src++];
                    int cnt = input[src++];
                    off |= (cnt & 0xF0) << 4;
                    cnt = (cnt & 0x0F) + 3;
                    for (int k = 0; k < cnt && dst < output.Length; k++)
                    {
                        byte al = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[fp] = al;
                        fp = (fp + 1) & 0xFFF;
                        for (int r = 0; r < repeat && dst < output.Length; r++) output[dst++] = al;
                    }
                }
            }
        }
    }

    private static byte[] PopulateFrame()
    {
        byte[] frame = new byte[0x1000];
        int p = 0;
        for (int al = 0; al < 0x100; al++)
            for (int k = 0; k < 0x0D; k++)
                frame[p++] = (byte)al;
        for (int al = 0; al < 0x100; al++) frame[p++] = (byte)al;
        for (int al = 0xFF; al >= 0; al--) frame[p++] = (byte)al;
        for (int k = 0; k < 0x80; k++) frame[p++] = 0;
        for (int k = 0; k < 0x6E; k++) frame[p++] = 0x20;
        for (int k = 0; k < 0x12; k++) frame[p++] = 0;
        return frame;
    }

    private sealed class Pt1V2Decoder(byte[] input, byte[] output, int width, int height)
    {
        private readonly int _stride = width * 3;
        private uint _edx;
        private byte _ch;
        private int _src;

        private void ReadNext()
        {
            byte cl = (byte)(32 - _ch);
            _edx &= cl >= 32 ? 0u : (0xFFFFFFFFu >> cl);
            uint next = _src + 4 <= input.Length ? U32(input, _src) : 0u;
            _edx += _ch >= 32 ? 0u : (next << _ch);
            _src += cl >> 3;
            _ch += (byte)(cl & 0xF8);
        }

        private sbyte ReadDelta()
        {
            if ((_edx & 1) != 0) { _edx >>= 1; _ch--; return 0; }
            _edx >>= 1;
            uint b2 = _edx & 3;
            if (b2 == 2) { _edx >>= 2; _ch -= 3; return -1; }
            if (b2 == 1) { _edx >>= 2; _ch -= 3; return 1; }
            switch (_edx & 7)
            {
                case 7: _edx >>= 3; _ch -= 4; return -2;
                case 3: _edx >>= 3; _ch -= 4; return 2;
                case 4: _edx >>= 3; _ch -= 4; return -3;
            }
            switch (_edx & 0x3F)
            {
                case 0x38: _edx >>= 6; _ch -= 7; return 3;
                case 0x18: _edx >>= 6; _ch -= 7; return -4;
                case 0x28: _edx >>= 6; _ch -= 7; return 4;
                case 0x08: _edx >>= 6; _ch -= 7; return -5;
                case 0x30: _edx >>= 6; _ch -= 7; return 5;
                case 0x10: _edx >>= 6; _ch -= 7; return -6;
                case 0x20: _edx >>= 6; _ch -= 7; return 6;
            }
            switch (_edx & 0xFF)
            {
                case 0xC0: _edx >>= 8; _ch -= 9; return -7;
                case 0x40: _edx >>= 8; _ch -= 9; return 7;
                case 0x80: _edx >>= 8; _ch -= 9; return -8;
            }
            switch (_edx & 0x3FF)
            {
                case 0x300: _edx >>= 10; _ch -= 11; return 8;
                case 0x100: _edx >>= 10; _ch -= 11; return -9;
                case 0x200: _edx >>= 10; _ch -= 11; return 9;
            }
            switch (_edx & 0xFFF)
            {
                case 0xC00: _edx >>= 12; _ch -= 13; return -10;
                case 0x400: _edx >>= 12; _ch -= 13; return 10;
                case 0x800: _edx >>= 12; _ch -= 13; return -11;
            }
            switch (_edx & 0x3FFF)
            {
                case 0x3000: _edx >>= 14; _ch -= 15; return 11;
                case 0x1000: _edx >>= 14; _ch -= 15; return -12;
                case 0x2000: _edx >>= 14; _ch -= 15; return 12;
                default: _edx >>= 14; _ch -= 15; return -13;
            }
        }

        public void Unpack(CancellationToken ct)
        {
            Require(input.Length >= 6 && output.Length >= 3, "Truncated PT1 V2 input.");
            int dst = 0;
            Buffer.BlockCopy(input, 0, output, 0, 3);
            _src = 3;
            dst = 3;
            _edx = U32(input, _src);
            _src += 3;
            _ch = 0x18;

            for (int x = 1; x < width; x++)
            {
                ReadNext();
                uint cf = _edx & 1;
                _edx >>= 1;
                if (cf != 0)
                {
                    _ch--;
                    Buffer.BlockCopy(output, dst - 3, output, dst, 3);
                    dst += 3;
                }
                else
                {
                    _ch -= 2;
                    cf = _edx & 1;
                    _edx >>= 1;
                    if (cf != 0)
                    {
                        output[dst] = (byte)(ReadDelta() + output[dst - 3]); dst++;
                        ReadNext();
                        output[dst] = (byte)(ReadDelta() + output[dst - 3]); dst++;
                        ReadNext();
                        output[dst] = (byte)(ReadDelta() + output[dst - 3]); dst++;
                    }
                    else
                    {
                        ReadNext();
                        output[dst++] = (byte)_edx; _edx >>= 8;
                        output[dst++] = (byte)_edx; _edx >>= 8;
                        output[dst++] = (byte)_edx; _edx >>= 8;
                        _ch -= 24;
                    }
                }
            }

            for (int y = 1; y < height; y++)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                ReadNext();
                uint cf = _edx & 1;
                _edx >>= 1;
                if (cf != 0)
                {
                    _ch--;
                    Buffer.BlockCopy(output, dst - _stride, output, dst, 3);
                    dst += 3;
                }
                else
                {
                    _ch -= 2;
                    cf = _edx & 1;
                    _edx >>= 1;
                    if (cf != 0)
                    {
                        output[dst] = (byte)(ReadDelta() + output[dst - _stride]); dst++;
                        ReadNext();
                        output[dst] = (byte)(ReadDelta() + output[dst - _stride]); dst++;
                        ReadNext();
                        output[dst] = (byte)(ReadDelta() + output[dst - _stride]); dst++;
                    }
                    else
                    {
                        ReadNext();
                        output[dst++] = (byte)_edx; _edx >>= 8;
                        output[dst++] = (byte)_edx; _edx >>= 8;
                        output[dst++] = (byte)_edx; _edx >>= 8;
                        _ch -= 24;
                    }
                }

                for (int x = 1; x < width; x++)
                {
                    ReadNext();
                    cf = _edx & 1;
                    _edx >>= 1;
                    if (cf != 0)
                    {
                        _ch--;
                        int up = dst - _stride;
                        output[dst] = (byte)(output[dst - 3] - output[up - 3] + output[up] + ReadDelta()); dst++;
                        ReadNext();
                        output[dst] = (byte)(output[dst - 3] - output[up - 2] + output[up + 1] + ReadDelta()); dst++;
                        ReadNext();
                        output[dst] = (byte)(output[dst - 3] - output[up - 1] + output[up + 2] + ReadDelta()); dst++;
                    }
                    else
                    {
                        cf = _edx & 1;
                        _edx >>= 1;
                        if (cf != 0)
                        {
                            _ch -= 2;
                            int up = dst - _stride;
                            output[dst] = (byte)(output[dst - 3] - output[up - 3] + output[up]); dst++;
                            output[dst] = (byte)(output[dst - 3] - output[up - 2] + output[up + 1]); dst++;
                            output[dst] = (byte)(output[dst - 3] - output[up - 1] + output[up + 2]); dst++;
                        }
                        else
                        {
                            uint sel = _edx & 3;
                            if (sel == 3)
                            {
                                _edx >>= 2; _ch -= 4;
                                Buffer.BlockCopy(output, dst - 3, output, dst, 3);
                                dst += 3;
                            }
                            else if (sel == 2)
                            {
                                _edx >>= 2; _ch -= 4;
                                ReadNext();
                                output[dst++] = (byte)_edx; _edx >>= 8;
                                output[dst++] = (byte)_edx; _edx >>= 8;
                                output[dst++] = (byte)_edx; _edx >>= 8;
                                _ch -= 24;
                            }
                            else if (sel == 1)
                            {
                                _edx >>= 2; _ch -= 4;
                                output[dst] = (byte)(ReadDelta() + output[dst - 3]); dst++;
                                ReadNext();
                                output[dst] = (byte)(ReadDelta() + output[dst - 3]); dst++;
                                ReadNext();
                                output[dst] = (byte)(ReadDelta() + output[dst - 3]); dst++;
                            }
                            else
                            {
                                uint code = _edx & 0x0F;
                                _edx >>= 4; _ch -= 6;
                                if (code == 0)
                                {
                                    Buffer.BlockCopy(output, dst - _stride - 3, output, dst, 3);
                                    dst += 3;
                                }
                                else if (code == 8)
                                {
                                    Buffer.BlockCopy(output, dst - _stride, output, dst, 3);
                                    dst += 3;
                                }
                                else
                                {
                                    int off = dst - _stride - (code == 4 ? 3 : 0);
                                    output[dst++] = (byte)(ReadDelta() + output[off++]);
                                    ReadNext();
                                    output[dst++] = (byte)(ReadDelta() + output[off++]);
                                    ReadNext();
                                    output[dst++] = (byte)(ReadDelta() + output[off]);
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
