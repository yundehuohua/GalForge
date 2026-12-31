// Format references (MIT): GARbro-Mod ArcFormats/Hypatia/AudioADP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class HypatiaAdpAudio() : LongTailAudio("Hypatia", "ADP", ".adp")
{
    private static readonly ushort[] QuantizeTable =
    [
        0x0010, 0x0011, 0x0013, 0x0015, 0x0017, 0x0019, 0x001C, 0x001F, 0x0022, 0x0025, 0x0029, 0x002D,
        0x0032, 0x0037, 0x003C, 0x0042, 0x0049, 0x0050, 0x0058, 0x0061, 0x006B, 0x0076, 0x0082, 0x008F,
        0x009D, 0x00AD, 0x00BE, 0x00D1, 0x00E6, 0x00FD, 0x0117, 0x0133, 0x0151, 0x0173, 0x0198, 0x01C1,
        0x01EE, 0x0220, 0x0256, 0x0292, 0x02D4, 0x031C, 0x036C, 0x03C3, 0x0424, 0x048E, 0x0502, 0x0583,
        0x0610,
    ];

    private static readonly short[] ScaleTable =
    [
        2, 6, 0x0A, 0x0E, 0x12, 0x16, 0x1A, 0x1E,
        -2, -6, -0x0A, -0x0E, -0x12, -0x16, -0x1A, -0x1E,
    ];

    private static readonly sbyte[] IncrementTable =
    [
        -1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8,
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ADP1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x11 || l.MaxProbeBytes < 0x10 || !Magic(s, "ADP1"u8)) return false;
        int samples = s.ReadInt32LE(4);
        uint rate = s.ReadUInt32LE(8);
        ushort channels = s.ReadUInt16LE(12);
        return samples > 0 && rate is >= 8000 and <= 96000 && channels is 1 or 2;
    }

    protected override DecodedAudio Decode(IBinarySource source, OperationContext context)
    {
        byte[] hdr = Bytes(source, 0, 0x10, 0x10);
        int samplesPerCh = I32(hdr, 4);
        uint rate = U32(hdr, 8);
        int channels = U16(hdr, 12);
        Require(samplesPerCh > 0 && rate is >= 8000 and <= 96000 && channels is 1 or 2, "Invalid Hypatia ADP header.");

        long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        long totalSamples = checked((long)samplesPerCh * channels);
        int pcmLen = Size(checked(totalSamples * 2L), max);
        byte[] output = new byte[pcmLen];
        byte[] packed = Bytes(source, 0x10, source.Length - 0x10, max, context.CancellationToken);

        var ch0 = new AdpState();
        var ch1 = channels > 1 ? new AdpState() : ch0;
        long remaining = totalSamples;
        int dst = 0;
        for (int i = 0; i < packed.Length && remaining > 0; i++)
        {
            if ((i & 0x7FFF) == 0) context.CancellationToken.ThrowIfCancellationRequested();
            byte v = packed[i];
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), ch0.Decode(v));
            dst += 2;
            remaining--;
            if (remaining == 0) break;
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), ch1.Decode(v >> 4));
            dst += 2;
            remaining--;
        }
        return Pcm(output, rate, channels, 16, context);
    }

    private sealed class AdpState
    {
        private int _prev;
        private int _quant;

        public short Decode(int nibble)
        {
            nibble &= 0x0F;
            int sample = ScaleTable[nibble] * QuantizeTable[_quant] + _prev;
            sample = Math.Clamp(sample, -32768, 32767);
            _prev = sample;
            _quant = Math.Clamp(_quant + IncrementTable[nibble], 0, 48);
            return (short)sample;
        }
    }
}
