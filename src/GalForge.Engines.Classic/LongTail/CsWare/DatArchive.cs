namespace GalForge.Engines.Classic;

internal sealed class CsWareDat() : LongTailArchive("CsWare", "DAT", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 10)) return false;
        int count = s.ReadInt32LE(0);
        long size = s.ReadUInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount && count * 32L <= l.MaxIndexBytes &&
            size >= 6 && size <= l.MaxIndexBytes && size + 8 < s.Length &&
            s.ReadUInt8(8) == 0x78 && s.ReadUInt16BE(8) % 31 == 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long packed = s.ReadUInt32LE(4), start = 8 + packed;
        byte[] table = Zlib(s, 8, packed, s.ReadInt32LE(0) * 32L, c, c.Limits.MaxIndexBytes);
        using var index = new MemoryBinarySource(table);
        for (int p = 0; p < table.Length; p += 32)
            yield return FileAt(PathAt(index, p, 24), start + U32(table, p + 24), U32(table, p + 28), start, s.Length);
    }
}
