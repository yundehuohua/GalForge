// Format reference (MIT): GARbro-Mod ArcFormats/Seraphim/ArcArchAngel.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SeraphimArchAngelArchive()
    : ClassicArchive("archive.seraphim.archangel", "Seraphim ArchAngel DAT", "Seraphim", ".dat")
{
    private const int MaxSections = 0x1000;

    internal static bool TryReadIndex(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (s.Length > uint.MaxValue || !LongTailProbe.Possible(s, l, 12))
            return false;
        int fileCount = s.ReadInt16LE(0);
        if (fileCount <= 0 || fileCount > l.MaxEntryCount) return false;
        long indexPos = 2L + 4L * fileCount;
        if (indexPos > l.MaxIndexBytes || indexPos + 6 > s.Length) return false;

        var sectionTable = new SortedDictionary<int, uint>();
        uint minOffset = (uint)s.Length;
        while (indexPos + 6 <= minOffset)
        {
            ct.ThrowIfCancellationRequested();
            if (sectionTable.Count >= MaxSections || indexPos > l.MaxIndexBytes) return false;
            uint offset = s.ReadUInt32LE(indexPos);
            int index = s.ReadInt16LE(indexPos + 4);
            if (index < 0 || index >= fileCount || offset > s.Length) return false;
            if (offset < minOffset) minOffset = offset;
            sectionTable[index] = offset;
            indexPos += 6;
        }
        if (sectionTable.Count == 0 || minOffset < indexPos) return false;

        var dir = new List<Item>(fileCount);
        int sectionNum = 0;
        bool hasDefaultTypes = sectionTable.Count == 3;
        foreach (var section in sectionTable)
        {
            ct.ThrowIfCancellationRequested();
            int i = section.Key;
            long baseOffset = section.Value;
            bool isScript = hasDefaultTypes && sectionNum == 1;
            do
            {
                if (dir.Count >= l.MaxEntryCount) return false;
                uint size = s.ReadUInt32LE(2L + i * 4L);
                if (size > 0)
                {
                    if (baseOffset > s.Length - size) return false;
                    long entryOff = baseOffset;
                    long entrySize = size;
                    string entryName = $"{sectionNum}-{i:D6}";
                    if (isScript && entrySize > 4)
                    {
                        dir.Add(new Item(entryName, entryOff, entrySize, entrySize, ctx =>
                        {
                            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                            byte[] raw = Bytes(s, entryOff, entrySize, max, ctx.CancellationToken);
                            try
                            {
                                return SeraphimLz.Decompress(raw, max, ctx.CancellationToken);
                            }
                            catch (Exception ex) when (BadInput(ex))
                            {
                                return raw;
                            }
                        }, SkipOpenIntegrityCheck: true));
                    }
                    else
                    {
                        dir.Add(new Item(entryName, entryOff, entrySize, entrySize));
                    }
                    baseOffset += size;
                }
                i++;
            }
            while (i < fileCount && !sectionTable.ContainsKey(i));
            sectionNum++;
        }

        if (dir.Count == 0) return false;
        items = dir;
        return true;
    }

    internal static bool IsValidArchAngel(IBinarySource s, ResourceLimits l) =>
        TryReadIndex(s, l, CancellationToken.None, out _);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length > uint.MaxValue ||
            !Wave7Batch1Helper.BaseFileName(name).Equals("ARCHPAC.DAT", StringComparison.OrdinalIgnoreCase))
            return false;
        if (SeraphimArchPacArchive.MatchesKnownScheme(s, l))
            return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid ArchAngel ARCHPAC.DAT index.");
        return items;
    }
}
