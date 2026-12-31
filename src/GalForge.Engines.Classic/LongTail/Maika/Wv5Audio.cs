namespace GalForge.Engines.Classic;

internal sealed class MaikaWv5() : LongTailAudio("Maika", "WV5", ".wv5", ".wav")
{
    // Magnitudes from GARbro-Mod ArcFormats/Maika/AudioWV5.cs (MIT).
    private static ReadOnlySpan<short> Magnitudes =>
    [
        0x0000, 0x0001, 0x0002, 0x0003, 0x0004, 0x0005, 0x0007, 0x0008,
        0x0009, 0x000B, 0x000D, 0x000E, 0x0010, 0x0012, 0x0014, 0x0016,
        0x0019, 0x001B, 0x001E, 0x0021, 0x0024, 0x0027, 0x002A, 0x002E,
        0x0031, 0x0035, 0x003A, 0x003E, 0x0043, 0x0048, 0x004E, 0x0053,
        0x005A, 0x0060, 0x0067, 0x006E, 0x0076, 0x007F, 0x0087, 0x0091,
        0x009B, 0x00A5, 0x00B1, 0x00BC, 0x00C9, 0x00D7, 0x00E5, 0x00F4,
        0x0104, 0x0116, 0x0128, 0x013B, 0x0150, 0x0166, 0x017D, 0x0196,
        0x01B0, 0x01CC, 0x01E9, 0x0209, 0x022A, 0x024E, 0x0273, 0x029B,
        0x02C6, 0x02F3, 0x0323, 0x0356, 0x038C, 0x03C6, 0x0403, 0x0444,
        0x0489, 0x04D3, 0x0521, 0x0573, 0x05CB, 0x0629, 0x068C, 0x06F6,
        0x0766, 0x07DD, 0x085B, 0x08E1, 0x0970, 0x0A08, 0x0AA9, 0x0B54,
        0x0C0A, 0x0CCB, 0x0D98, 0x0E72, 0x0F5A, 0x1050, 0x1155, 0x126B,
        0x1392, 0x14CB, 0x1618, 0x177A, 0x18F2, 0x1A81, 0x1C29, 0x1DEB,
        0x1FCA, 0x21C7, 0x23E3, 0x2621, 0x2882, 0x2B0A, 0x2DBA, 0x3095,
        0x339E, 0x36D7, 0x3A43, 0x3DE6, 0x41C4, 0x45DE, 0x4A3B, 0x4EDD,
        0x53C9, 0x5904, 0x5E92, 0x6479, 0x6ABE, 0x7167, 0x787A, 0x7FFF,
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WV5A"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 18 && s.Length >= 20 && Magic(s, "WV5A"u8) &&
        s.ReadUInt16LE(4) is 1 or 2 && s.ReadUInt32LE(6) is >= 4000 and <= 192000 &&
        s.ReadInt32LE(10) > 0 && s.ReadInt32LE(14) is > 0 and var chunks && chunks * 2L <= s.Length - 18;

    protected override DecodedAudio Decode(IBinarySource s, OperationContext c)
    {
        int channels = s.ReadUInt16LE(4), chunks = s.ReadInt32LE(14);
        long max = c.Limits.MaxMemoryCacheBytes;
        int samples = Size((long)s.ReadInt32LE(10) * channels, max);
        Size(samples * 4L + 44 + s.Length - 18, max);
        var input = Bytes(s, 18, s.Length - 18, max, c.CancellationToken);
        var output = new byte[checked(samples * 2)];
        var history = new short[channels];
        int src = 0, dst = 0;
        for (int i = 0; i < chunks; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int code = input[src++];
            int n = code switch { 0 => input[src++], 1 => 256, 3 => U16(input, src), _ => code };
            if (code == 3) src += 2;
            Require(n > 0 && n <= samples - dst);
            int repeated = code >= 2 ? input[src++] : 0;
            for (int j = 0; j < n; j++, dst++)
            {
                int v = code >= 2 ? repeated : input[src++];
                int delta = Magnitudes[v & 127] * (v < 128 ? 1 : -1);
                int channel = dst % channels;
                history[channel] = unchecked((short)(history[channel] + delta));
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst * 2), history[channel]);
            }
        }
        Require(dst == samples);
        return Pcm(output, s.ReadUInt32LE(6), channels, 16, c);
    }
}
