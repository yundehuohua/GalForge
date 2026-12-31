namespace GalForge.Engines.Classic;

internal sealed class FfaM2() : LongTailArchive("Ffa", "M2", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("M2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 32 || s.Length < 52 ||
            !(Magic(s, "M2TYPE_WAV"u8) || Magic(s, "M2T_BMP"u8) || Magic(s, "M2T_WORD"u8))) return false;
        int count = s.ReadInt32LE(s.Length - 8);
        long size = s.ReadUInt32LE(s.Length - 12);
        return count is > 0 and <= 0xfffff && count <= l.MaxEntryCount &&
            size >= count * 24L && size <= l.MaxIndexBytes && s.Length - size - 20 > 7;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long start = s.Length - 20 - s.ReadUInt32LE(s.Length - 12);
        int count = s.ReadInt32LE(s.Length - 8);
        int floor = Magic(s, "M2TYPE_WAV"u8) ? 10 : Magic(s, "M2T_WORD"u8) ? 8 : 7;
        for (int i = 0; i < count; i++)
        {
            long p = start + i * 24L;
            yield return FileAt(PathAt(s, p, 16), s.ReadUInt32LE(p + 16), s.ReadUInt32LE(p + 20), floor, start);
        }
    }
}
