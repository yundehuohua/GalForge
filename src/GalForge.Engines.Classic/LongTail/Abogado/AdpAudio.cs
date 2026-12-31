// Format references (MIT): GARbro-Mod ArcFormats/Abogado/AudioADP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AbogadoAdpAudio()
    : LongTailAudio("Abogado", "ADP", ".adp")
{
    private static readonly ushort[] QuantizeTable =
    [
        0x0007, 0x0008, 0x0009, 0x000A, 0x000B, 0x000C, 0x000D, 0x000E,
        0x0010, 0x0011, 0x0013, 0x0015, 0x0017, 0x0019, 0x001C, 0x001F,
        0x0022, 0x0025, 0x0029, 0x002D, 0x0032, 0x0037, 0x003C, 0x0042,
        0x0049, 0x0050, 0x0058, 0x0061, 0x006B, 0x0076, 0x0082, 0x008F,
        0x009D, 0x00AD, 0x00BE, 0x00D1, 0x00E6, 0x00FD, 0x0117, 0x0133,
        0x0151, 0x0173, 0x0198, 0x01C1, 0x01EE, 0x0220, 0x0256, 0x0292,
        0x02D4, 0x031C, 0x036C, 0x03C3, 0x0424, 0x048E, 0x0502, 0x0583,
        0x0610, 0x06AB, 0x0756, 0x0812, 0x08E0, 0x09C3, 0x0ABD, 0x0BD0,
        0x0CFF, 0x0E4C, 0x0FBA, 0x114C, 0x1307, 0x14EE, 0x1706, 0x1954,
        0x1BDC, 0x1EA5, 0x21B6, 0x2515, 0x28CA, 0x2CDF, 0x315B, 0x364B,
        0x3BB9, 0x41B2, 0x4844, 0x4F7E, 0x5771, 0x602F, 0x69CE, 0x7462,
        0x7FFF,
    ];

    private static readonly int[] IncrementTable =
        [-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length <= 0xC4 || l.MaxProbeBytes < 0xC4) return false;
        uint rate = s.ReadUInt32LE(0);
        int channels = s.ReadUInt16LE(4);
        int frames = s.ReadInt32LE(0xBC);
        int startPos = s.ReadInt32LE(0xC0);
        if (rate is < 8000 or > 96000 || channels is not (1 or 2)) return false;
        if (frames <= 0 || startPos < 0xC4 || startPos >= s.Length) return false;
        long samples = (long)frames * channels;
        return startPos + (samples + 1) / 2 <= s.Length;
    }

    protected override DecodedAudio Decode(IBinarySource source, OperationContext context)
    {
        byte[] hdr = Bytes(source, 0, 0xC4, 0xC4);
        uint rate = U32(hdr, 0);
        int channels = U16(hdr, 4);
        int frames = I32(hdr, 0xBC);
        int startPos = I32(hdr, 0xC0);
        long samples = checked((long)frames * channels);
        int pcmLen = Size(checked(samples * 2), context.Limits.MaxMemoryCacheBytes);
        int packedLen = (int)((samples + 1) / 2);
        byte[] packed = Bytes(source, startPos, packedLen, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);

        byte[] pcm = new byte[pcmLen];
        var first = new AdpState();
        var second = channels > 1 ? new AdpState() : first;
        int dst = 0;
        long remaining = samples;
        for (int i = 0; i < packed.Length && remaining > 0; i++)
        {
            if ((i & 0x7FFF) == 0) context.CancellationToken.ThrowIfCancellationRequested();
            byte v = packed[i];
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(dst, 2), first.Decode(v >> 4));
            dst += 2;
            if (--remaining == 0) break;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(dst, 2), second.Decode(v));
            dst += 2;
            remaining--;
        }
        return Pcm(pcm, rate, channels, 16, context);
    }

    private sealed class AdpState
    {
        private int _prev;
        private int _quantIdx;

        public short Decode(int sample)
        {
            sample &= 0x0F;
            int quant = QuantizeTable[_quantIdx];
            _quantIdx = Math.Clamp(_quantIdx + IncrementTable[sample], 0, 0x58);
            int step = ((2 * (sample & 7) + 1) * quant) >> 3;
            _prev = sample < 8
                ? Math.Min(0x7FFF, _prev + step)
                : Math.Max(-32768, _prev - step);
            return (short)_prev;
        }
    }
}
