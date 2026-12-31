// Format references (MIT): GARbro-Mod ArcFormats/Marble/AudioWADY.cs, ImagePRS.cs & ImageYP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MarbleWadyAudio()
    : LongTailAudio("Marble", "WADY", ".way", ".wady", ".wav")
{
    private static ReadOnlySpan<int> SizeTable => [3, 4, 5, 6, 8, 0x10, 0x20, 0x100];

    private static ReadOnlySpan<ushort> SampleTable =>
    [
        0x0000, 0x0002, 0x0004, 0x0006, 0x0008, 0x000A, 0x000C, 0x000F,
        0x0012, 0x0015, 0x0018, 0x001C, 0x0020, 0x0024, 0x0028, 0x002C,
        0x0031, 0x0036, 0x003B, 0x0040, 0x0046, 0x004C, 0x0052, 0x0058,
        0x005F, 0x0066, 0x006D, 0x0074, 0x007C, 0x0084, 0x008C, 0x0094,
        0x00A0, 0x00AA, 0x00B4, 0x00BE, 0x00C8, 0x00D2, 0x00DC, 0x00E6,
        0x00F0, 0x00FF, 0x010E, 0x011D, 0x012C, 0x0140, 0x0154, 0x0168,
        0x017C, 0x0190, 0x01A9, 0x01C2, 0x01DB, 0x01F4, 0x020D, 0x0226,
        0x0244, 0x0262, 0x028A, 0x02BC, 0x02EE, 0x0320, 0x0384, 0x03E8,
        0x0000, 0xFFFE, 0xFFFC, 0xFFFA, 0xFFF8, 0xFFF6, 0xFFF4, 0xFFF1,
        0xFFEE, 0xFFEB, 0xFFE8, 0xFFE4, 0xFFE0, 0xFFDC, 0xFFD8, 0xFFD4,
        0xFFCF, 0xFFCA, 0xFFC5, 0xFFC0, 0xFFBA, 0xFFB4, 0xFFAE, 0xFFA8,
        0xFFA1, 0xFF9A, 0xFF93, 0xFF8C, 0xFF84, 0xFF7C, 0xFF74, 0xFF6C,
        0xFF60, 0xFF56, 0xFF4C, 0xFF42, 0xFF38, 0xFF2E, 0xFF24, 0xFF1A,
        0xFF10, 0xFF01, 0xFEF2, 0xFEE3, 0xFED4, 0xFEC0, 0xFEAC, 0xFE98,
        0xFE84, 0xFE70, 0xFE57, 0xFE3E, 0xFE25, 0xFE0C, 0xFDF3, 0xFDDA,
        0xFDBC, 0xFD9E, 0xFD76, 0xFD44, 0xFD12, 0xFCE0, 0xFC7C, 0xFC18,
    ];

    private static ReadOnlySpan<ushort> SampleTable2 =>
    [
        0x0000, 0x0004, 0x0008, 0x000C, 0x0013, 0x0018, 0x001E, 0x0026,
        0x002F, 0x003B, 0x004A, 0x005C, 0x0073, 0x0090, 0x00B4, 0x00E1,
        0x0119, 0x0160, 0x01B8, 0x0226, 0x02AF, 0x035B, 0x0431, 0x053E,
        0x068E, 0x0831, 0x0A3D, 0x0CCD, 0x1000, 0x1400, 0x1900, 0x1F40,
        0x0000, 0xFFFC, 0xFFF8, 0xFFF4, 0xFFED, 0xFFE8, 0xFFE2, 0xFFDA,
        0xFFD1, 0xFFC5, 0xFFB6, 0xFFA4, 0xFF8D, 0xFF70, 0xFF4C, 0xFF1F,
        0xFEE7, 0xFEA0, 0xFE48, 0xFDDA, 0xFD51, 0xFCA5, 0xFBCF, 0xFAC2,
        0xF972, 0xF7CF, 0xF5C3, 0xF333, 0xF000, 0xEC00, 0xE700, 0xE0C0,
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WADY"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x30 || !Magic(s, "WADY"u8)) return false;
        int channels = s.ReadUInt16LE(0x22);
        uint rate = s.ReadUInt32LE(0x24);
        return channels is 1 or 2 && rate is > 0 and <= 768000;
    }

    protected override DecodedAudio Decode(IBinarySource s, OperationContext c)
    {
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte mulValue = s.ReadUInt8(5);
        int srcSize = s.ReadInt32LE(0x0C);
        int channels = s.ReadUInt16LE(0x22);
        uint sampleRate = s.ReadUInt32LE(0x24);
        Require(channels is 1 or 2 && sampleRate is > 0 and <= 768000, "Invalid WADY format.");

        long remaining = s.Length - 0x30L;
        byte[] pcm;
        if (remaining == srcSize)
        {
            Require(srcSize > 0 && srcSize % channels == 0, "Invalid WADY mode-1 payload size.");
            byte[] input = Bytes(s, 0x30, srcSize, max, c.CancellationToken);
            int pcmLen = Size((long)srcSize * 2L, max);
            pcm = new byte[pcmLen];
            ushort sampleL = 0, sampleR = 0;
            int dst = 0;
            for (int i = 0; i < input.Length; i++)
            {
                if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                byte v = input[i];
                if ((v & 0x80) != 0) sampleL = (ushort)(v << 9);
                else sampleL = unchecked((ushort)(sampleL + mulValue * SampleTable[v]));
                BinaryPrimitives.WriteUInt16LittleEndian(pcm.AsSpan(dst, 2), sampleL);
                dst += 2;
                if (channels == 2)
                {
                    v = input[++i];
                    if ((v & 0x80) != 0) sampleR = (ushort)(v << 9);
                    else sampleR = unchecked((ushort)(sampleR + mulValue * SampleTable[v]));
                    BinaryPrimitives.WriteUInt16LittleEndian(pcm.AsSpan(dst, 2), sampleR);
                    dst += 2;
                }
            }
        }
        else
        {
            byte[] payload = Bytes(s, 0x30, remaining, max, c.CancellationToken);
            if (channels == 2)
            {
                Require(payload.Length >= 0x12, "Truncated WADY stereo header.");
                int channelSize = I32(payload, 0);
                int rOffset = checked(8 + channelSize);
                Require(channelSize >= 10 && rOffset + 10 <= payload.Length, "Invalid WADY channel offset.");
                using var ms = new MemoryStream();
                DecodeChannel(payload, 4, payload.Length, ms, strideBytes: 4, max, c.CancellationToken);
                DecodeChannel(payload, rOffset, payload.Length, ms, strideBytes: 4, max, c.CancellationToken, startByte: 2);
                pcm = ms.ToArray();
            }
            else
            {
                Require(payload.Length >= 10, "Truncated WADY mono header.");
                using var ms = new MemoryStream();
                DecodeChannel(payload, 0, payload.Length, ms, strideBytes: 2, max, c.CancellationToken);
                pcm = ms.ToArray();
            }
        }
        return Pcm(pcm, sampleRate, channels, 16, c);
    }

    private static void DecodeChannel(
        byte[] src, int offset, int end, MemoryStream output, int strideBytes, long max, CancellationToken ct, int startByte = 0)
    {
        Require(offset + 10 <= end, "Truncated WADY channel stream.");
        int count = I32(src, offset + 4);
        Require(count >= 0, "Invalid WADY channel count.");
        int pos = offset + 10;
        short sample = BinaryPrimitives.ReadInt16LittleEndian(src.AsSpan(offset + 8, 2));

        long dst = startByte;
        void WriteSample(short value)
        {
            long needed = dst + 2;
            if (needed > max) throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "WADY PCM output exceeds limit.");
            if (needed > output.Length) output.SetLength(needed);
            output.Position = dst;
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(b, value);
            output.Write(b);
            dst += strideBytes;
        }

        WriteSample(sample);
        for (int i = 0; i < count; i++)
        {
            if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (count - 300 == i) sample = 0;
            Require(pos < end, "Truncated WADY compressed audio.");
            ushort v = src[pos++];
            if ((v & 1) != 0)
            {
                int idx = (v >> 1) & 0x7F;
                if ((idx & 0x40) != 0) sample = unchecked((short)(idx << 10));
                else sample = unchecked((short)(sample + SampleTable2[idx]));
                WriteSample(sample);
            }
            else
            {
                Require(pos < end, "Truncated WADY run audio.");
                v |= (ushort)(src[pos++] << 8);
                int repeat = SizeTable[(v >> 1) & 7];
                short target = unchecked((short)(v & 0xFFF0));
                double inc = (target - sample) / (double)repeat;
                double cur = sample;
                for (int j = 0; j < repeat; j++)
                {
                    cur += inc;
                    WriteSample((short)cur);
                }
                sample = target;
            }
        }
    }
}

internal sealed class MarblePrsImage()
    : ClassicImage("image.marble.prs", "Marble PRS", "Marble", ".prs", ".yb")
{
    private static readonly int[] LengthTable = BuildLengthTable();

    private static int[] BuildLengthTable()
    {
        int[] table = new int[256];
        for (int i = 0; i < 0xFE; i++) table[i] = i + 3;
        table[0xFE] = 0x400;
        table[0xFF] = 0x1000;
        return table;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("YB"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 0x10) return false;
        if (!Magic(s, "YB"u8)) return false;
        int depth = s.ReadUInt8(3);
        if (depth is not (3 or 4)) return false;
        uint packed = s.ReadUInt32LE(4);
        int w = s.ReadUInt16LE(12);
        int h = s.ReadUInt16LE(14);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        return packed > 0 && 0x10L + packed <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte flag = s.ReadUInt8(2);
        int depth = s.ReadUInt8(3);
        uint packedSize = s.ReadUInt32LE(4);
        int width = Size(s.ReadUInt16LE(12), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt16LE(14), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(width, height, c.Limits);
        Bounds(0x10, packedSize, s.Length);

        byte[] input = Bytes(s, 0x10, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] output = new byte[checked(width * height * depth)];

        int src = 0, dst = 0, remaining = input.Length, bit = 0, ctl = 0;
        while (remaining > 0 && dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            bit >>= 1;
            if (bit == 0)
            {
                ctl = input[src++];
                remaining--;
                bit = 0x80;
            }
            if (remaining <= 0) break;
            if ((ctl & bit) == 0)
            {
                output[dst++] = input[src++];
                remaining--;
                continue;
            }
            int b = input[src++];
            remaining--;
            int length;
            int shift;
            if ((b & 0x80) != 0)
            {
                if (remaining <= 0) break;
                shift = input[src++];
                remaining--;
                shift |= (b & 0x3F) << 8;
                if ((b & 0x40) != 0)
                {
                    if (remaining <= 0) break;
                    length = LengthTable[input[src++]];
                    remaining--;
                }
                else
                {
                    length = (shift & 0x0F) + 3;
                    shift >>= 4;
                }
            }
            else
            {
                length = b >> 2;
                int mode = b & 3;
                if (mode == 3)
                {
                    int litLen = Math.Min(length + 9, Math.Min(output.Length - dst, remaining));
                    Buffer.BlockCopy(input, src, output, dst, litLen);
                    src += litLen;
                    remaining -= litLen;
                    dst += litLen;
                    continue;
                }
                shift = length;
                length = mode + 2;
            }
            shift++;
            Require(shift > 0 && dst >= shift, "Invalid Marble PRS back-reference.");
            length = Math.Min(length, output.Length - dst);
            Wave7Batch1Helper.CopyOverlapped(output, dst - shift, dst, length);
            dst += length;
        }

        if ((flag & 0x80) != 0)
        {
            for (int i = depth; i < output.Length; i++)
                output[i] = unchecked((byte)(output[i] + output[i - depth]));
        }

        byte[] rgba;
        if (depth == 3)
        {
            rgba = Wave6Batch4Helper.Bgr24ToRgba(output, width, height);
        }
        else
        {
            bool dummyAlpha = output.Length >= 4 && output[3] != 0xFF;
            if (dummyAlpha)
            {
                byte firstA = output[3];
                for (int i = 7; i < output.Length; i += 4)
                {
                    if (output[i] != firstA)
                    {
                        dummyAlpha = false;
                        break;
                    }
                }
            }
            rgba = new byte[rgbaLen];
            for (int i = 0; i < rgbaLen; i += 4)
            {
                rgba[i] = output[i + 2];
                rgba[i + 1] = output[i + 1];
                rgba[i + 2] = output[i];
                rgba[i + 3] = dummyAlpha ? (byte)0xFF : output[i + 3];
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}

internal sealed class MarbleYpImage()
    : ClassicImage("image.marble.yp", "Marble YP", "Marble", ".yp", ".prs")
{
    private static ReadOnlySpan<byte> CountTable => [3, 4, 5, 6, 7, 8, 9, 0xA, 0xB, 0xC, 0xE, 0x10, 0x18, 0x20, 0x40, 0x80];

    private static int ReadInt24LE(IBinarySource s, long offset)
    {
        Span<byte> b = stackalloc byte[3];
        s.ReadExactlyAt(offset, b);
        return b[0] | (b[1] << 8) | (b[2] << 16);
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("YP"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 10 || l.MaxProbeBytes < 10 || !Magic(s, "YP"u8)) return false;
        int unpacked = ReadInt24LE(s, 2);
        int packed = ReadInt24LE(s, 5);
        if (unpacked < 0x36 || packed <= 0 || 8L + packed > s.Length) return false;
        byte[] sample = Bytes(s, 8, Math.Min(packed, Math.Min(256, (int)l.MaxProbeBytes)), 256);
        byte[] bmpHead = UnpackYp(sample, Math.Min(unpacked, 0x36), CancellationToken.None);
        return Wave7Batch1Helper.IsValidBmpHeader(bmpHead, unpacked, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int unpacked = Size(ReadInt24LE(s, 2), c.Limits.MaxMemoryCacheBytes);
        int packed = Size(ReadInt24LE(s, 5), c.Limits.MaxMemoryCacheBytes);
        Bounds(8, packed, s.Length);
        byte[] input = Bytes(s, 8, packed, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = UnpackYp(input, unpacked, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] UnpackYp(byte[] input, int unpackedSize, CancellationToken ct)
    {
        byte[] output = new byte[unpackedSize];
        byte[] frame = new byte[0x4000];
        int src = 0, dst = 0, framePos = 0, ctl = 0, mask = 0;
        while (dst < unpackedSize)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (mask == 0)
            {
                if (src >= input.Length) break;
                ctl = input[src++];
                mask = 0x80;
            }
            if ((ctl & mask) != 0)
            {
                if (src + 1 >= input.Length) break;
                byte lo = input[src++];
                byte hi = input[src++];
                int count = Math.Min(CountTable[lo & 0x0F], unpackedSize - dst);
                int offset = (hi << 4) | (lo >> 4);
                int refPos = framePos - offset;
                for (int i = 0; i < count; i++)
                {
                    byte v = frame[refPos++ & 0x3FFF];
                    output[dst++] = v;
                    frame[framePos++ & 0x3FFF] = v;
                }
            }
            else
            {
                if (src >= input.Length) break;
                byte v = input[src++];
                output[dst++] = v;
                frame[framePos++ & 0x3FFF] = v;
            }
            mask >>= 1;
        }
        return output;
    }
}
