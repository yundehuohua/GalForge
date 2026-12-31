// Format reference (MIT): GARbro-Mod ArcFormats/Dogenzaka/ArcBIN.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class DogenzakaBinArchive()
    : ClassicArchive("archive.dogenzaka.bin", "Dogenzaka BIN", "Dogenzaka", ".bin")
{
    private readonly record struct BinRecord(string Path, long Offset, long Size, bool IsPacked);

    private static bool TryReadRecords(string name, IBinarySource s, ResourceLimits l, CancellationToken ct, out List<BinRecord> records)
    {
        records = [];
        if (!LongTailProbe.Possible(s, l, 24)) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 8L;
        if (indexBytes > l.MaxIndexBytes) return false;
        long indexEnd = 4L + indexBytes;
        if (indexEnd >= s.Length) return false;

        long firstOuterOff = s.ReadUInt32LE(4);
        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        var list = new List<BinRecord>(count);
        long pos = 4;

        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long outerOff = s.ReadUInt32LE(pos);
            long outerSize = s.ReadUInt32LE(pos + 4);
            pos += 8;
            if (outerOff < indexEnd || outerSize < 12 || outerOff > s.Length - outerSize)
                return false;

            int n = s.ReadInt32LE(outerOff);
            long innerOff = s.ReadUInt32LE(outerOff + 4);
            uint rawSize = s.ReadUInt32LE(outerOff + 8);
            long innerSize = rawSize & 0x3FFFFFFFu;
            uint flags = rawSize >> 30;
            if (n <= 0 || innerOff < 12 || innerSize == 0 || innerOff > outerSize - innerSize)
                return false;

            // Avoid colliding with Misc BIN archives whose inner payload begins with a 4-byte packed size.
            if (i == 0 && firstOuterOff == indexEnd && flags == 0 && innerOff + 4 <= outerSize)
            {
                long miscPacked = s.ReadUInt32LE(outerOff + innerOff);
                if (miscPacked > 0 && innerOff + 4 + miscPacked <= outerSize &&
                    outerSize - (innerOff + 4 + miscPacked) < 16 && innerSize != miscPacked)
                    return false;
            }

            long absOff = outerOff + innerOff;
            bool isPacked = flags != 2;
            string entryName = $"{stem}#{i:D5}";
            if (!isPacked && innerSize >= 4)
            {
                int headLen = (int)Math.Min(12, innerSize);
                string ext = Wave2.DetectExt(s.ReadBytesAt(absOff, headLen));
                if (ext != ".bin") entryName += ext;
            }
            list.Add(new BinRecord(entryName, absOff, innerSize, isPacked));
        }

        records = list;
        return records.Count > 0;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        Extension(name) && TryReadRecords(name, s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadRecords(name, s, c.Limits, c.CancellationToken, out var records), "Invalid Dogenzaka BIN archive.");
        foreach (var rec in records)
        {
            if (!rec.IsPacked)
            {
                yield return new Item(rec.Path, rec.Offset, rec.Size, rec.Size);
            }
            else
            {
                yield return new Item(rec.Path, rec.Offset, rec.Size, rec.Size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, rec.Offset, rec.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave7Batch1Helper.UnpackLzssToEnd(packed, max, ctx.CancellationToken);
                }, SkipOpenIntegrityCheck: true);
            }
        }
    }
}

internal sealed class DogenzakaGamedatArchive()
    : ClassicArchive("archive.dogenzaka.gamedat", "Dogenzaka Gamedat BIN", "Dogenzaka", ".bin")
{
    private static bool TryReadItems(string name, IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (!LongTailProbe.Possible(s, l, 16)) return false;
        int rawCount = s.ReadInt32LE(0);
        if (rawCount < 2 || rawCount - 1 > l.MaxEntryCount) return false;
        long indexBytes = (long)rawCount * 4L;
        if (indexBytes > l.MaxIndexBytes) return false;
        long baseOffset = 4L + indexBytes;
        if (baseOffset >= s.Length) return false;
        if (s.ReadUInt32LE(4) != 0) return false;

        int count = rawCount - 1;
        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        var list = new List<Item>(count);
        long prevRel = 0;
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long nextRel = s.ReadUInt32LE(8L + i * 4L);
            if (nextRel <= prevRel) return false;
            long absOff = baseOffset + prevRel;
            long size = nextRel - prevRel;
            if (absOff > s.Length - size) return false;
            string entryName = $"{stem}#{i:D4}";
            if (size >= 4)
            {
                string ext = Wave2.DetectExt(s.ReadBytesAt(absOff, (int)Math.Min(12, size)));
                if (ext != ".bin") entryName += ext;
            }
            list.Add(new Item(entryName, absOff, size, size));
            prevRel = nextRel;
        }
        if (s.Length - (baseOffset + prevRel) > 0x100)
            return false;

        items = list;
        return items.Count > 0;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        Extension(name) && TryReadItems(name, s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadItems(name, s, c.Limits, c.CancellationToken, out var items), "Invalid Dogenzaka Gamedat BIN archive.");
        return items;
    }
}
