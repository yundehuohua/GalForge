namespace GalForge.Engines.Classic;

internal sealed class NipponCasn() : LongTailArchive("NipponIchi", "CASN", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CASN"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 8 && s.Length >= 8 && Magic(s, "CASN"u8) &&
        Table(s, l, 30, s.ReadUInt16BE(6), 22) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadUInt16BE(6);
        long p = 30 + 10L * count, first = s.Length;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long offset = s.ReadUInt32BE(p), length = s.ReadUInt32BE(p + 4);
            first = Math.Min(first, offset);
            p += 8;
            int n = 0;
            while (p + n < first && n < 4096 && s.ReadUInt8(p + n) != 0) n++;
            Require(n is > 0 and < 4096 && p + n + 3 <= first);
            Size(p + n + 3, c.Limits.MaxIndexBytes);
            items.Add(FileAt(PathAt(s, p, n), offset, length, 0, s.Length));
            p += n + 3;
        }
        return items;
    }
}

internal sealed class NipponPsfs() : LongTailArchive("NipponIchi", "PSFS", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PS_FS_V1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 12 && s.Length >= 12 && Magic(s, "PS_FS_V1"u8) &&
        Table(s, l, 16, s.ReadInt32BE(8), 64) < s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long end = Table(s, c.Limits, 16, s.ReadInt32BE(8), 64);
        for (long p = 16; p < end; p += 64)
        {
            long offset = s.ReadUInt32BE(p + 60), length = s.ReadUInt32BE(p + 52);
            var item = FileAt(PathAt(s, p, 48), offset, length, end, s.Length);
            if (s.ReadUInt8(offset) == 0)
            {
                Require(length > 16);
                item = item with { Offset = offset + 16, Size = length - 16 };
            }
            yield return item;
        }
    }
}
