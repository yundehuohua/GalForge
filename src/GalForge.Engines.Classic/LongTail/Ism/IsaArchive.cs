namespace GalForge.Engines.Classic;

internal sealed class IsmIsa() : LongTailArchive("Ism", "ISA", ".isa")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ISM "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 16 && s.Length >= 16 &&
        (Magic(s, "ISM ARCHIVED"u8) || Magic(s, "ISM ENGLISH "u8)) &&
        s.ReadUInt16LE(14) < 0x8000 && Table(s, l, 16, s.ReadInt16LE(12), 32) < s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (s.ReadUInt16LE(14) != 1)
        {
            try { return Read(12, 32).ToArray(); }
            catch (Exception e) when (BadInput(e)) { }
        }
        return Read(48, 64);

        IEnumerable<Item> Read(int width, int stride)
        {
            long end = Table(s, c.Limits, 16, s.ReadInt16LE(12), stride);
            for (long p = 16; p < end; p += stride)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                yield return FileAt(PathAt(s, p, width), s.ReadUInt32LE(p + width + 4),
                    s.ReadUInt32LE(p + width + 8), end, s.Length);
            }
        }
    }
}
