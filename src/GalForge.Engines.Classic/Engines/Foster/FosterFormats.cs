// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Foster/ArcC24.cs::C24Opener (C24, MAGIC)
public sealed class FosterC24ArchiveFormat()
    : ClassicArchive("archive.foster.c24", "Foster C24 Multi-Image", "Foster", ".c24")
{
    private const uint C24Magic = 0x00343243u; // "C24\0"

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [C24Magic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != C24Magic) return false;
        int count = s.ReadInt32LE(4);
        return count > 1 && count <= l.MaxEntryCount && 8L + (long)count * 4L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c) =>
        IndexFrames(name, s, C24Magic, ".c24", c);

    internal static IEnumerable<Item> IndexFrames(string name, IBinarySource s, uint magic, string ext, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long tableBytes = Size((long)count * 4L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 8, tableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "frame";
        var entries = new List<(string Name, long Offset)>(count);
        for (int i = 0; i < count; i++)
        {
            uint off = U32(table, i * 4);
            if (off == 0) continue;
            Require(off >= 8 + tableBytes && off + 16L <= s.Length);
            entries.Add(($"{baseName}@{i:D4}{ext}", off));
        }
        Require(entries.Count > 0, "Foster container has no valid frames.");
        entries.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        var items = new List<Item>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            long off = entries[i].Offset;
            long end = i + 1 < entries.Count ? entries[i + 1].Offset : s.Length;
            Require(end - off >= 16);
            long size = end - off;
            long capEnd = end;
            items.Add(new Item(entries[i].Name, off, size, null,
                ctx => Wave7Batch4Helper.BuildSingleFrameFoster(s, magic, off, capEnd, ctx)));
        }
        return items;
    }
}

// Foster/ArcC24.cs::C25Opener (C25, MAGIC)
public sealed class FosterC25ArchiveFormat()
    : ClassicArchive("archive.foster.c25", "Foster C25 Multi-Image", "Foster", ".c25")
{
    private const uint C25Magic = 0x00353243u; // "C25\0"

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [C25Magic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != C25Magic) return false;
        int count = s.ReadInt32LE(4);
        return count > 1 && count <= l.MaxEntryCount && 8L + (long)count * 4L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c) =>
        FosterC24ArchiveFormat.IndexFrames(name, s, C25Magic, ".c25", c);
}

// Foster/ArcFA2.cs::Fa2Opener (FA2, MAGIC)
public sealed class FosterFa2ArchiveFormat()
    : ClassicArchive("archive.foster.fa2", "Foster FA2 Archive", "Foster", ".fa2")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x00324146u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 0x10) return false;
        if (s.ReadUInt32LE(0) != 0x00324146u) return false; // "FA2\0"
        uint indexOff = s.ReadUInt32LE(8);
        int count = s.ReadInt32LE(0xC);
        return count > 0 && count <= l.MaxEntryCount && indexOff >= 0x10 && indexOff < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool isPacked = (s.ReadUInt8(4) & 1) != 0;
        uint indexOff = s.ReadUInt32LE(8);
        int count = Size(s.ReadInt32LE(0xC), c.Limits.MaxEntryCount);
        int indexLen = Size((long)count * 0x20L, c.Limits.MaxIndexBytes);
        byte[] index;
        if (isPacked)
        {
            byte[] packed = Bytes(s, indexOff, s.Length - indexOff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            index = Wave7Batch4Helper.Fa2Unpack(packed, indexLen, c.CancellationToken);
        }
        else
        {
            index = Bytes(s, indexOff, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        }

        long dataOff = 0x10;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = Wave7Batch4Helper.ReadCString(index.AsSpan(p, 0x0F));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid FA2 entry name.");
            bool packed = (index[p + 0x0F] & 2) != 0;
            uint unpacked = U32(index, p + 0x18);
            uint size = U32(index, p + 0x1C);
            Bounds(dataOff, size, indexOff);
            long entryOff = dataOff;
            Func<OperationContext, byte[]>? decode = packed
                ? ctx =>
                {
                    int outLen = Size(unpacked, ctx.Limits.MaxMemoryCacheBytes);
                    byte[] raw = Bytes(s, entryOff, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave7Batch4Helper.Fa2Unpack(raw, outLen, ctx.CancellationToken);
                }
                : null;
            items.Add(new Item(entryName, entryOff, size, unpacked, decode));
            dataOff += (size + 0xFL) & ~0xFL;
        }
        return items;
    }
}

// Foster/ImageC24.cs::C24Format (C24, IMAGE)
public sealed class FosterC24ImageDecoder()
    : ClassicImage("image.foster.c24", "Foster C24 Image", "Foster", ".c24")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x00343243u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != 0x00343243u) return false;
        int count = s.ReadInt32LE(4);
        uint frameOff = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && frameOff >= 8 + count * 4L && frameOff + 16L <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c) =>
        ValueTask.FromResult(Wave7Batch4Helper.DecodeFosterFrame(s, s.ReadUInt32LE(8), 24, c));
}

// Foster/ImageC25.cs::C25Format (C25, IMAGE)
public sealed class FosterC25ImageDecoder()
    : ClassicImage("image.foster.c25", "Foster C25 Image", "Foster", ".c25")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x00353243u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != 0x00353243u) return false;
        int count = s.ReadInt32LE(4);
        uint frameOff = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && frameOff >= 8 + count * 4L && frameOff + 16L <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c) =>
        ValueTask.FromResult(Wave7Batch4Helper.DecodeFosterFrame(s, s.ReadUInt32LE(8), 32, c));
}
