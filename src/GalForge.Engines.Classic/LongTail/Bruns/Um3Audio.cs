// Format reference (MIT): GARbro-Mod ArcFormats/Bruns/AudioUM3.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class BrunsUm3Audio()
    : LongTailAudio("Bruns", "UM3", ".um3")
{
    private static ReadOnlySpan<byte> InvertedOggMagic => [0xB0, 0x98, 0x98, 0xAC, 0xFF];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 27 || l.MaxProbeBytes < 27 || !Magic(s, InvertedOggMagic))
            return false;
        int segments = s.ReadUInt8(26) ^ 0xFF;
        if (segments == 0 || 27 + segments > l.MaxProbeBytes || s.Length < 27 + segments)
            return false;
        long pageLen = 27 + segments;
        foreach (byte seg in s.ReadBytesAt(27, segments))
            pageLen += seg ^ 0xFF;
        return pageLen <= s.Length;
    }

    protected override DecodedAudio Decode(IBinarySource source, OperationContext context)
    {
        long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        byte[] data = Bytes(source, 0, source.Length, max, context.CancellationToken);
        int xorLen = Math.Min(0x800, data.Length);
        for (int i = 0; i < xorLen; i++)
            data[i] ^= 0xFF;
        return new DecodedAudio(data, "ogg", SuggestedExtension: ".ogg");
    }
}
