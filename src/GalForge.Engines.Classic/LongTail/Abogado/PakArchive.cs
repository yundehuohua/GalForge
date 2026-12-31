namespace GalForge.Engines.Classic;

internal sealed class AbogadoPak() : LongTailArchive("Abogado", "PAK", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 76) || s.ReadInt16LE(2) != 0) return false;
        long end = Table(s, l, 4, s.ReadInt16LE(0), 72);
        _ = FileAt(PathAt(s, 4, 64), s.ReadUInt32LE(68), s.ReadUInt32LE(72), end, s.Length);
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long end = Table(s, c.Limits, 4, s.ReadInt16LE(0), 72);
        for (long p = 4; p < end; p += 72)
            yield return FileAt(PathAt(s, p, 64), s.ReadUInt32LE(p + 64), s.ReadUInt32LE(p + 68), end, s.Length);
    }
}
