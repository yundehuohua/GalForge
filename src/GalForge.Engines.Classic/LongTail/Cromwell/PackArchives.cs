namespace GalForge.Engines.Classic;

internal sealed class CromwellPack() : LongTailArchive("Cromwell", "PAK", ".pak")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("Grap"u8, 0), U32("Voic"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 20 && s.Length >= 20 &&
        (Magic(s, "Graphic PackData"u8) || Magic(s, "Voice PackData. "u8)) &&
        Table(s, l, 20, s.ReadInt32LE(16), 20) < s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long end = Table(s, c.Limits, 20, s.ReadInt32LE(16), 20);
        for (long p = 20; p < end; p += 20)
        {
            long offset = s.ReadUInt32LE(p + 12), raw = s.ReadUInt32LE(p + 16);
            long next = p + 20 == end ? s.Length : s.ReadUInt32LE(p + 32);
            Require(raw > 0);
            yield return FileAt(PathAt(s, p, 12), offset, next - offset, end, s.Length) with
            {
                Unpacked = raw,
                Decode = ctx => Zlib(s, offset, next - offset, raw, ctx, ctx.Limits.MaxExtractionBytes)
            };
        }
    }
}

internal sealed class CromwellOpk() : LongTailArchive("Cromwell", "OPK", ".opk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("VoiceOggPackFile"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 24 || s.Length < 24 || !Magic(s, "VoiceOggPackFile"u8)) return false;
        int count = s.ReadInt32LE(16);
        return Table(s, l, 24, count, 4) <= s.ReadUInt32LE(20) && 4 + count * 12L <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(16);
        long names = s.ReadUInt32LE(20 + 4L * count);
        Bounds(names, count * 8L, s.Length);
        for (int i = 0; i < count; i++)
        {
            long p = 20 + i * 4L, offset = s.ReadUInt32LE(p);
            yield return FileAt(PathAt(s, names + i * 8L, 8) + ".ogg", offset,
                s.ReadUInt32LE(p + 4) - offset, 24 + count * 4L, names);
        }
    }
}
