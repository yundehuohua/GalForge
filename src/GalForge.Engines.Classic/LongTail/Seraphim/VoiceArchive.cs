namespace GalForge.Engines.Classic;

internal sealed class SeraphVoice() : LongTailArchive("Seraphim", "Voice", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 6) ||
            !(stem.Equals("Voicepac", StringComparison.OrdinalIgnoreCase) ||
              stem.Length == 6 && stem.StartsWith("Voice", StringComparison.OrdinalIgnoreCase) &&
              char.IsAsciiDigit(stem[5]))) return false;
        int count = s.ReadInt16LE(0);
        long first = s.ReadUInt32LE(2);
        if (first >= Table(s, l, 2, count, 4) && first < s.Length)
            return l.MaxProbeBytes >= 10 && Magic(s, "RIFF"u8, first);
        return l.MaxProbeBytes >= 14 && Table(s, l, 6, count, 12) <= s.ReadUInt32LE(6) &&
            Magic(s, "OggS"u8, s.ReadUInt32LE(6));
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt16LE(0);
        long first = s.ReadUInt32LE(2);
        bool ogg = first < 2 + 4L * count || first >= s.Length;
        long floor = ogg ? 6 + count * 12L : 2 + count * 4L;
        for (int i = 0; i < count; i++)
        {
            long p = ogg ? 6 + i * 12L : 2 + i * 4L;
            long offset = s.ReadUInt32LE(p);
            long length = ogg ? s.ReadUInt32LE(p + 4) :
                (i + 1 == count ? s.Length : s.ReadUInt32LE(p + 4)) - offset;
            yield return FileAt($"{i:D5}." + (ogg ? "ogg" : "wav"), offset, length, floor, s.Length);
        }
    }
}
