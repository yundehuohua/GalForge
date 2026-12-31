// Format references (MIT): GARbro-Mod ArcFormats/C4/AudioVMD.cs & ImageGD.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class C4VmdAudio() : LongTailAudio("C4", "VMD", ".vmd")
{
    private const byte XorKey = 0xE5;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 4 || l.MaxProbeBytes < 3) return false;
        Span<byte> h = stackalloc byte[3];
        s.ReadExactlyAt(0, h);
        return (h[0] ^ XorKey) == 0xFF
               && ((h[1] ^ XorKey) & 0xE6) == 0xE2
               && ((h[2] ^ XorKey) & 0xF0) != 0xF0
               && ((h[2] ^ XorKey) & 0x0C) != 0x0C;
    }

    protected override DecodedAudio Decode(IBinarySource source, OperationContext context)
    {
        long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        byte[] data = Bytes(source, 0, source.Length, max, context.CancellationToken);
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) context.CancellationToken.ThrowIfCancellationRequested();
            data[i] ^= XorKey;
        }
        return new DecodedAudio(data, "mp3", SuggestedExtension: ".mp3");
    }
}

internal static class C4GdUnpacker
{
    internal static byte[] Decode(
        IBinarySource s, long dataOffset, int width, int height, int compression,
        ResourceLimits limits, CancellationToken ct)
    {
        Pixels(width, height, limits);
        int stride = checked(width * 3);
        int pixelBytes = checked(stride * height);
        byte[] output = new byte[pixelBytes];
        byte[] payload = Bytes(s, dataOffset, s.Length - dataOffset, limits.MaxMemoryCacheBytes, ct);

        switch (compression)
        {
            case 'b':
                Require(payload.Length >= pixelBytes, "Truncated uncompressed GD image.");
                Buffer.BlockCopy(payload, 0, output, 0, pixelBytes);
                break;
            case 'l':
                UnpackL(payload, output, ct);
                break;
            case 'p':
                UnpackP(payload, output, width, ct);
                break;
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported GD compression '{(char)compression}'.");
        }
        return ClassicWave4Helper.Bgr24ToRgba(output, width, height, stride, flipVertical: true);
    }

    private static void UnpackL(byte[] input, byte[] output, CancellationToken ct)
    {
        var bits = new MsbBitReader(input);
        byte[] frame = new byte[0x10000];
        int framePos = 1;
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int flag = bits.ReadBit();
            if (flag < 0) break;
            if (flag != 0)
            {
                int v = bits.ReadBits(8);
                if (v < 0) break;
                output[dst++] = frame[framePos++ & 0xFFFF] = (byte)v;
            }
            else
            {
                int off = bits.ReadBits(16);
                int count = bits.ReadBits(4);
                if (off < 0 || count < 0) break;
                count += 3;
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte v = frame[off++ & 0xFFFF];
                    output[dst++] = frame[framePos++ & 0xFFFF] = v;
                }
            }
        }
    }

    private static void UnpackP(byte[] input, byte[] output, int width, CancellationToken ct)
    {
        Array.Fill(output, (byte)0xFF);
        var bits = new MsbBitReader(input);
        int dst = 0;
        while (dst + 3 <= output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int count = bits.ReadBits(2);
            if (count < 0) break;
            if (count == 2)
            {
                int extra = bits.ReadBits(2);
                if (extra < 0) break;
                count = extra + 2;
            }
            else if (count == 3)
            {
                int n = 3;
                while (bits.ReadBit() > 0)
                {
                    n++;
                    if (n >= 24) return;
                }
                int extra = bits.ReadBits(n);
                if (extra < 0) break;
                count = ((1 << n) | extra) - 2;
            }
            long next = (long)dst + (long)count * 3L;
            if (next + 3 > output.Length) break;
            dst = (int)next;

            int b0 = bits.ReadBits(8), b1 = bits.ReadBits(8), b2 = bits.ReadBits(8);
            if (b0 < 0 || b1 < 0 || b2 < 0) break;
            output[dst] = (byte)b0;
            output[dst + 1] = (byte)b1;
            output[dst + 2] = (byte)b2;

            if (bits.ReadBit() > 0)
            {
                int copyDst = dst;
                while (true)
                {
                    int ctl = bits.ReadBits(2);
                    if (ctl < 0) break;
                    if (ctl == 0)
                    {
                        if (bits.ReadBit() <= 0) break;
                        copyDst += bits.ReadBit() > 0 ? (width + 2) * 3 : (width - 2) * 3;
                    }
                    else if (ctl == 1) copyDst += (width - 1) * 3;
                    else if (ctl == 2) copyDst += width * 3;
                    else copyDst += (width + 1) * 3;

                    if (copyDst < 0 || copyDst + 3 > output.Length) break;
                    output[copyDst] = output[dst];
                    output[copyDst + 1] = output[dst + 1];
                    output[copyDst + 2] = output[dst + 2];
                }
            }
            dst += 3;
        }

        byte r = 0, g = 0, b = 0;
        for (int i = 0; i + 2 < output.Length; i += 3)
        {
            if (output[i] == 0xFF && output[i + 1] == 0xFF && output[i + 2] == 0xFF)
            {
                output[i] = b;
                output[i + 1] = g;
                output[i + 2] = r;
            }
            else
            {
                b = output[i];
                g = output[i + 1];
                r = output[i + 2];
            }
        }
    }

    private struct MsbBitReader(byte[] data)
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
            int val = 0;
            for (int i = 0; i < count; i++)
            {
                int bit = ReadBit();
                if (bit < 0) return -1;
                val = (val << 1) | bit;
            }
            return val;
        }
    }
}

internal sealed class C4GdImage() : ClassicImage("image.c4.gd", "C4 GD Image", "C4", ".gd")
{
    private static bool TryReadHeader(IBinarySource s, out int width, out int height, out int comp, out long dataOff)
    {
        width = height = comp = 0;
        dataOff = 0;
        if (s.Length < 4) return false;
        Span<byte> sig = stackalloc byte[4];
        s.ReadExactlyAt(0, sig);
        if (sig.SequenceEqual("GD2\x1A"u8)) { width = 640; height = 480; }
        else if (sig.SequenceEqual("GD3\x1A"u8)) { width = 800; height = 600; }
        else return false;
        long compOff = 4L + 3L * (width / 10) * (height / 10 - 1);
        if (compOff + 2 > s.Length) return false;
        comp = s.ReadUInt8(compOff);
        if (comp is not ('b' or 'l' or 'p')) return false;
        dataOff = compOff + 2;
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 4) return false;
        return TryReadHeader(s, out _, out _, out _, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(s, out int w, out int h, out int comp, out long dataOff), "Invalid C4 GD header.");
        byte[] rgba = C4GdUnpacker.Decode(s, dataOff, w, h, comp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class C4XexGdImage() : ClassicImage("image.c4.xexgd", "Complets XEX GD Image", "C4", ".gd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 8 || l.MaxProbeBytes < 2) return false;
        Span<byte> h = stackalloc byte[2];
        s.ReadExactlyAt(0, h);
        return h[0] is (byte)'l' or (byte)'p' && h[1] == 0x1A;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte comp = s.ReadUInt8(0);
        byte[] rgba = C4GdUnpacker.Decode(s, 2, 640, 480, comp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(640, 480, rgba)]));
    }
}
