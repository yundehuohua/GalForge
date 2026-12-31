// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Bishop BSA (v1-v3)
public sealed class BishopBsaArchiveFormat() : ClassicArchive("archive.bishop.bsa", "Bishop BSA", "Bishop", ".bsa")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("BSArc\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !Magic(s, "BSArc\0"u8)) return false;
        int version = s.ReadInt16LE(8);
        int count = s.ReadInt16LE(0xA);
        long idxOff = s.ReadUInt32LE(0xC);
        return version is >= 1 and <= 3 && count > 0 && count <= l.MaxEntryCount && idxOff < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadInt16LE(8);
        int count = Size(s.ReadInt16LE(0xA), c.Limits.MaxEntryCount);
        long idxOff = s.ReadUInt32LE(0xC);
        List<Item>? items = null;
        if (version > 1) items = TryReadV2(s, count, idxOff, c.Limits);
        items ??= TryReadV1(s, count, idxOff, c.Limits);
        Require(items is not null, "Invalid Bishop BSA index.");
        return items!;
    }

    private static List<Item>? TryReadV1(IBinarySource s, int count, long idxOff, ResourceLimits limits)
    {
        long tableLen = (long)count * 0x28L;
        if (idxOff + tableLen > s.Length || tableLen > limits.MaxIndexBytes) return null;
        byte[] table = Bytes(s, idxOff, tableLen, limits.MaxIndexBytes);
        var path = new List<string>();
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x28;
            string entryName = NameLenient(table.AsSpan(p, 0x20));
            if (entryName.Length == 0) return null;
            if (entryName[0] == '>') path.Add(entryName[1..]);
            else if (entryName[0] == '<') { if (path.Count > 0) path.RemoveAt(path.Count - 1); }
            else
            {
                string full = path.Count > 0 ? string.Join("/", [.. path, entryName]) : entryName;
                if (!Wave5Shared.IsCleanRelativeName(full)) return null;
                long off = U32(table, p + 0x20), size = U32(table, p + 0x24);
                if (off < 0 || size < 0 || off + size > s.Length) return null;
                items.Add(new(full, off, size));
            }
        }
        return items;
    }

    private static List<Item>? TryReadV2(IBinarySource s, int count, long idxOff, ResourceLimits limits)
    {
        long tableLen = (long)count * 12L;
        long namesOff = idxOff + tableLen;
        if (namesOff > s.Length || tableLen > limits.MaxIndexBytes) return null;
        long namesLen = s.Length - namesOff;
        if (namesLen > limits.MaxIndexBytes) return null;
        byte[] table = Bytes(s, idxOff, tableLen, limits.MaxIndexBytes);
        byte[] namesBuf = Bytes(s, namesOff, namesLen, limits.MaxIndexBytes);
        var path = new List<string>();
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 12;
            int nameOff = I32(table, p);
            if (nameOff < 0 || nameOff >= namesBuf.Length) return null;
            int len = Wave5Shared.ReadCStringLength(namesBuf, nameOff, namesBuf.Length - nameOff);
            if (len == 0) return null;
            string entryName = NameLenient(namesBuf.AsSpan(nameOff, len));
            if (entryName[0] == '>') path.Add(entryName[1..]);
            else if (entryName[0] == '<') { if (path.Count > 0) path.RemoveAt(path.Count - 1); }
            else
            {
                string full = path.Count > 0 ? string.Join("/", [.. path, entryName]) : entryName;
                if (!Wave5Shared.IsCleanRelativeName(full)) return null;
                long off = U32(table, p + 4), size = U32(table, p + 8);
                if (off < 0 || size < 0 || off + size > s.Length) return null;
                items.Add(new(full, off, size));
            }
        }
        return items;
    }
}

// Bishop BSC (BSS-Composition)
public sealed class BishopBscArchiveFormat() : ClassicArchive("archive.bishop.bsc", "Bishop BSC", "Bishop", ".bsc", ".bsg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("BSS-Composition\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x60 || l.MaxProbeBytes < 0x20 || !Magic(s, "BSS-Composition\0"u8)) return false;
        int count = s.ReadUInt8(0x11);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt8(0x11), c.Limits.MaxEntryCount);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "frame";
        long off = 0x20;
        for (int i = 0; i < count; i++)
        {
            Bounds(off, 0x40, s.Length);
            long size = 0x40L + s.ReadUInt32LE(off + 0x36);
            Bounds(off, size, s.Length);
            yield return new($"{baseName}#{i:D3}.bsg", off, size);
            off += size;
        }
    }
}

// Bishop PK archive (MAGIC)
public sealed class BishopPkArchiveFormat()
    : ClassicArchive("archive.bishop.pk", "Bishop PK", "Bishop", ".pk")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x4B508E8Cu]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x23C || l.MaxProbeBytes < 8 || s.ReadUInt32LE(0) != 0x4B508E8Cu) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x230;
        return indexSize <= l.MaxIndexBytes && 0xCL + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * 0x230), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0xC, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0, p = 0; i < count; i++, p += 0x230)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, 0x200));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid Bishop PK entry name.");
            long off = U32(index, p + 0x204);
            long size = U32(index, p + 0x208);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}
