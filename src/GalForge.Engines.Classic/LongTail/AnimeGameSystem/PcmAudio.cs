namespace GalForge.Engines.Classic;

internal sealed class AnimePcm() : LongTailAudio("AnimeGameSystem", "PCM", ".pcm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WAV"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length > 4 && l.MaxProbeBytes >= 4 && Magic(s, "WAV"u8) && (s.ReadUInt8(3) & 0xfe) is 4 or 6 or 10;

    protected override DecodedAudio Decode(IBinarySource s, OperationContext c)
    {
        int type = s.ReadUInt8(3);
        var bytes = Bytes(s, 4, s.Length - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        return Pcm(bytes, type >= 10 ? 44100u : 22050u, 1 + (type & 1), type < 6 ? 8 : 16, c);
    }
}
