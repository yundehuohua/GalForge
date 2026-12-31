namespace GalForge.Engines.Classic;

internal sealed class AdsPog() : LongTailArchive("Ads", "POG", ".pog")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("POG\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 20 || s.Length < 20 || !Magic(s, "POG\0"u8)) return false;
        int count = s.ReadInt32LE(8);
        long names = s.ReadUInt32LE(4);
        return Table(s, l, 20, count, 4) <= s.ReadUInt32LE(16) &&
            names + 4 + count * 9L <= s.Length && s.Length - names + count * 4L + 4 <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(8);
        long names = s.ReadUInt32LE(4), start = 20 + count * 4L;
        string[] paths = new string[count];
        for (long p = names + 4; p < s.Length;)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int length = s.ReadInt32LE(p), i = s.ReadInt32LE(p + 4);
            Require(length > 4 && (uint)i < count && paths[i] is null);
            paths[i] = PathAt(s, p + 8, length - 4);
            p += length + 4L;
        }
        for (int i = 0; i < count; i++)
        {
            Require(paths[i] != null);
            long offset = s.ReadUInt32LE(16 + 4L * i);
            yield return FileAt(paths[i], offset, s.ReadUInt32LE(20 + 4L * i) - offset, start, names);
        }
    }
}
