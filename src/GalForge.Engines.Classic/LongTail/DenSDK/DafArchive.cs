namespace GalForge.Engines.Classic;

internal sealed class DenDaf1() : LongTailArchive("DenSDK", "DAF1", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("DAF1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 20 || s.Length < 20 || !Magic(s, "DAF1"u8)) return false;
        long p = s.ReadUInt32LE(4), data = s.ReadUInt32LE(16);
        return p >= 20 && data < s.Length && data - p <= l.MaxIndexBytes &&
            Table(s, l, p, s.ReadInt32LE(8), 25) <= data;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long p = s.ReadUInt32LE(4), data = s.ReadUInt32LE(16);
        int count = s.ReadInt32LE(8);
        for (int i = 0; i < count; i++)
        {
            Bounds(p, 24, data);
            int length = s.ReadInt32LE(p);
            Bounds(p, length, data);
            long offset = s.ReadUInt32LE(p + 4), size = s.ReadUInt32LE(p + 8), raw = s.ReadUInt32LE(p + 12);
            var item = FileAt(PathAt(s, p + 24, length - 24), offset, size, data, s.Length);
            if (s.ReadUInt32LE(p + 20) != 0)
            {
                Require(raw > 0);
                item = item with { Unpacked = raw, Decode = ctx => Zlib(s, offset, size, raw, ctx, ctx.Limits.MaxExtractionBytes) };
            }
            yield return item;
            p += length;
        }
    }
}
