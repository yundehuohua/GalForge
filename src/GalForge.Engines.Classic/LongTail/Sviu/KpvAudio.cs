namespace GalForge.Engines.Classic;

internal sealed class SviuKpv() : LongTailAudio("Sviu", "KPV", ".kpv")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("KPV0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 36 && s.Length >= 58 && Magic(s, "KPV0"u8) && s.ReadInt32LE(8) == 4 &&
        s.ReadUInt32LE(4) is >= 58 and var p && p < s.Length && s.ReadUInt16LE(22) is 1 or 2 &&
        s.ReadUInt32LE(24) is >= 4000 and <= 192000 && s.ReadUInt16LE(34) == 16 &&
        s.ReadInt32LE(16) is > 0 and var bytes && bytes % (2 * s.ReadUInt16LE(22)) == 0 && bytes / 2 <= s.Length - p;

    protected override DecodedAudio Decode(IBinarySource s, OperationContext c)
    {
        int channels = s.ReadUInt16LE(22), n = s.ReadInt32LE(16);
        Size(2L * n + n / 2 + 44, c.Limits.MaxMemoryCacheBytes);
        var input = Bytes(s, s.ReadUInt32LE(4), n / 2, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var output = new byte[n];
        var coefficients = new short[4];
        for (int i = 0; i < 4; i++) coefficients[i] = s.ReadInt16LE(42 + 4 * i);
        var predictors = new int[channels];
        for (int i = 0; i < input.Length; i++)
        {
            if ((i & 0x3fff) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int b = input[i], diff = (b & 31) - (b & 32);
            int prediction = predictors[i % channels] += diff * coefficients[b >> 6];
            short sample = (short)Math.Clamp(prediction * 4, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2), sample);
        }
        return Pcm(output, s.ReadUInt32LE(24), channels, 16, c);
    }
}
