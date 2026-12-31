namespace GalForge.Engines.Classic;

internal sealed class SlgVoi() : LongTailAudio("Slg", "VOI", ".voi")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 37)) return false;
        int n = s.ReadUInt8(30);
        return n > 0 && n + 59 <= s.Length && Magic(s, "OggS"u8, n + 32) && s.ReadUInt8(n + 36) == 0;
    }

    protected override DecodedAudio Decode(IBinarySource s, OperationContext c)
    {
        int p = 32 + s.ReadUInt8(30);
        return new(Bytes(s, p, s.Length - p, c.Limits.MaxMemoryCacheBytes, c.CancellationToken),
            "ogg", SuggestedExtension: ".ogg");
    }
}
