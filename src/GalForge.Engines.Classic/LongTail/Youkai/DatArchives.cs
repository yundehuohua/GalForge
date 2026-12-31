namespace GalForge.Engines.Classic;

// Group and PR3 directories use the same records. Keep one probe for both.
internal sealed class YoukaiDat(bool voice) : LongTailArchive("Youkai", voice ? "Voice" : "Group", ".dat")
{
    private (long Start, int Stride, long Floor) Layout(IBinarySource s, ResourceLimits l)
    {
        int start = voice ? 8 : 32, stride = voice ? 264 : 272;
        long end = Table(s, l, start, s.ReadInt32LE(voice ? 4 : 0), stride);
        long floor = voice ? s.ReadUInt32LE(0) : end;
        Require(floor >= end && floor < s.Length);
        return (start, stride, floor);
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, voice ? 272 : 296)) return false;
        var (p, _, floor) = Layout(s, l);
        _ = FileAt(PathAt(s, p, 256), s.ReadUInt32LE(p + 260), s.ReadUInt32LE(p + 256), floor, s.Length);
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var (start, stride, floor) = Layout(s, c.Limits);
        int count = s.ReadInt32LE(voice ? 4 : 0);
        for (int i = 0; i < count; i++)
        {
            long p = start + i * (long)stride;
            long offset = s.ReadUInt32LE(p + 260), size = s.ReadUInt32LE(p + 256);
            string path = PathAt(s, p, 256);
            if (!voice && path.EndsWith(".pr3", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
            var item = FileAt(path, offset, size, floor, s.Length);
            if (!voice && size >= 8 && (Magic(s, "ACMPRS03"u8, offset) || Magic(s, "PRS06X"u8, offset)))
            {
                Require(size >= 36);
                long packed = s.ReadUInt32LE(offset + 20);
                Require(packed > 0 && packed <= size - 36);
                if ((s.ReadUInt32LE(offset + 24) & 1) == 0)
                    item = item with { Decode = ctx => ExpandLzss(s, offset + 36, packed, ctx) };
                else item = item with { Offset = offset + 36, Size = packed };
            }
            yield return item;
        }
    }
}

internal sealed class YoukaiSound() : LongTailArchive("Youkai", "Sound", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 264)) return false;
        int count = s.ReadInt32LE(0);
        long firstEnd = 264L + s.ReadUInt32LE(260);
        return Table(s, l, 4, count, 260) < s.Length && firstEnd > 264 &&
            (count == 1 ? firstEnd == s.Length : firstEnd + (count - 1) * 261L <= s.Length) &&
            PathAt(s, 4, 256).Length != 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long p = 4;
        int count = s.ReadInt32LE(0);
        for (int i = 0; i < count; i++)
        {
            long length = s.ReadUInt32LE(p + 256);
            yield return FileAt(PathAt(s, p, 256), p + 260, length, p + 260, s.Length);
            p += 260 + length;
        }
        Require(p == s.Length);
    }
}
