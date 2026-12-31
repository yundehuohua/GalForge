namespace GalForge.Engines.Classic;

internal sealed class UmeMgx() : LongTailArchive("UMeSoft", "MGX", ".grx", ".mgx")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MGX\x1a"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 12 && s.Length >= 12 && Magic(s, "MGX\x1a"u8) &&
        Table(s, l, 8, s.ReadInt32LE(4), 4) <= s.ReadUInt32LE(8) && s.ReadUInt32LE(8) < s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long end = Table(s, c.Limits, 8, s.ReadInt32LE(4), 4);
        string stem = Path.GetFileNameWithoutExtension(name);
        for (long p = 8; p < end; p += 4)
        {
            long offset = s.ReadUInt32LE(p), next = p + 4 == end ? s.Length : s.ReadUInt32LE(p + 4);
            yield return FileAt($"{stem}#{(p - 8) / 4:D4}.GRX", offset, next - offset, end, s.Length);
        }
    }
}
