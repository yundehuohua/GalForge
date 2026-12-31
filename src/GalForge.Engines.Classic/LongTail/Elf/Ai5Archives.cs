// Format references (MIT): GARbro-Mod ArcFormats/elf/ArcAi5DAT.cs & ArcAi5Win.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ElfAi5DatArchive()
    : ClassicArchive("archive.elf.ai5dat", "elf AI5WIN DAT", "elf", ".dat")
{
    private const int DefaultNameLength = 0x14;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 8 + DefaultNameLength + 8 || l.MaxProbeBytes < 0x24) return false;
        uint key = s.ReadUInt32LE(4);
        int count = unchecked((int)(s.ReadUInt32LE(0) ^ key));
        if (count <= 0 || count > l.MaxEntryCount) return false;
        return TryResolveScheme(s, l, CancellationToken.None, out _, out _, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryResolveScheme(s, c.Limits, c.CancellationToken, out var items, out _, out _),
            "Invalid AI5WIN DAT index.");
        return items;
    }

    private static bool TryResolveScheme(
        IBinarySource s,
        ResourceLimits l,
        CancellationToken ct,
        out List<Item> items,
        out (int NameLength, byte NameKey, uint SizeKey, uint OffsetKey) matched,
        out int count)
    {
        items = [];
        matched = default;
        count = 0;

        uint key = s.ReadUInt32LE(4);
        int dynCount = unchecked((int)(s.ReadUInt32LE(0) ^ key));
        if (dynCount > 0 && dynCount <= l.MaxEntryCount && s.Length > 0x23)
        {
            var dyn = (DefaultNameLength, s.ReadUInt8(0x23), key, key);
            if (TryReadEntries(s, l, dynCount, dyn, ct, out items))
            {
                matched = dyn;
                count = dynCount;
                return true;
            }
        }

        foreach (var scheme in Wave7Batch1Helper.LoadAi5Schemes("DAT/AI5WIN"))
        {
            ct.ThrowIfCancellationRequested();
            int scCount = unchecked((int)(s.ReadUInt32LE(0) ^ scheme.SizeKey));
            if (scCount <= 0 || scCount > l.MaxEntryCount) continue;
            if (TryReadEntries(s, l, scCount, scheme, ct, out items))
            {
                matched = scheme;
                count = scCount;
                return true;
            }
        }

        return false;
    }

    private static bool TryReadEntries(
        IBinarySource s,
        ResourceLimits l,
        int count,
        (int NameLength, byte NameKey, uint SizeKey, uint OffsetKey) scheme,
        CancellationToken ct,
        out List<Item> items)
    {
        items = [];
        int stride = scheme.NameLength + 8;
        long indexSize = (long)count * stride;
        if (indexSize <= 0 || indexSize > l.MaxIndexBytes || 8L + indexSize > s.Length)
            return false;

        byte[] table = Bytes(s, 8, indexSize, l.MaxIndexBytes, ct);
        var list = new List<Item>(count);
        long dataStart = 8L + indexSize;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * stride;
            uint size = U32(table, p) ^ scheme.SizeKey;
            uint offset = U32(table, p + 4) ^ scheme.OffsetKey;
            if (offset < dataStart || (long)offset + size > s.Length)
                return false;
            string? entryName = Wave7Batch1Helper.DecryptAi5Name(
                table.AsSpan(p + 8, scheme.NameLength), scheme.NameKey);
            if (entryName is null || !Wave7Batch1Helper.IsStrictFileName(entryName))
                return false;
            list.Add(new Item(entryName, offset, size));
        }

        items = list;
        return list.Count > 0;
    }
}

internal sealed class ElfAi5ArcArchive()
    : ClassicArchive("archive.elf.ai5arc", "elf AI5WIN ARC", "elf", ".arc")
{
    private static readonly int[] GuessNameLengths = [0x14, 0x1E, 0x20, 0x100];
    private static readonly string[] PackedExtensions = [".mes", ".lib", ".a", ".a6", ".msk", ".x"];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 4 + 0x1C || l.MaxProbeBytes < 0x20) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        return TryResolve(s, l, count, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        Require(TryResolve(s, c.Limits, count, c.CancellationToken, out var items),
            "Invalid AI5WIN ARC index.");
        return items;
    }

    private static bool TryResolve(
        IBinarySource s,
        ResourceLimits l,
        int count,
        CancellationToken ct,
        out List<Item> items)
    {
        items = [];
        foreach (var scheme in Wave7Batch1Helper.LoadAi5Schemes("ARC/AI5WIN"))
        {
            ct.ThrowIfCancellationRequested();
            if (TryReadEntries(s, l, count, scheme, ct, out items))
                return true;
        }

        if (count >= 2)
        {
            foreach (int nameLen in GuessNameLengths)
            {
                ct.ThrowIfCancellationRequested();
                long indexSize = (long)count * (nameLen + 8);
                if (indexSize <= 0 || indexSize > l.MaxIndexBytes || 4L + indexSize > s.Length)
                    continue;
                uint dataOffset = unchecked((uint)(indexSize + 4));
                byte nameKey = s.ReadUInt8(3 + nameLen);
                uint firstSize = s.ReadUInt32LE(4 + nameLen);
                uint firstOffset = s.ReadUInt32LE(8 + nameLen);
                uint offsetKey = dataOffset ^ firstOffset;
                long secondOffPos = (long)(nameLen + 8) * 2;
                if (secondOffPos + 4 > s.Length) continue;
                uint secondOffset = s.ReadUInt32LE(secondOffPos) ^ offsetKey;
                if (secondOffset < dataOffset || secondOffset >= s.Length)
                    continue;
                uint sizeKey = (secondOffset - dataOffset) ^ firstSize;
                if (offsetKey == 0 || sizeKey == 0)
                    continue;
                var guessed = (nameLen, nameKey, sizeKey, offsetKey);
                if (TryReadEntries(s, l, count, guessed, ct, out items))
                    return true;
            }
        }

        return false;
    }

    private static bool TryReadEntries(
        IBinarySource s,
        ResourceLimits l,
        int count,
        (int NameLength, byte NameKey, uint SizeKey, uint OffsetKey) scheme,
        CancellationToken ct,
        out List<Item> items)
    {
        items = [];
        int stride = scheme.NameLength + 8;
        long indexSize = (long)count * stride;
        if (indexSize <= 0 || indexSize > l.MaxIndexBytes || 4L + indexSize > s.Length)
            return false;

        byte[] table = Bytes(s, 4, indexSize, l.MaxIndexBytes, ct);
        long dataStart = 4L + indexSize;
        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * stride;
            string? entryName = Wave7Batch1Helper.DecryptAi5Name(
                table.AsSpan(p, scheme.NameLength), scheme.NameKey);
            if (entryName is null || !Wave7Batch1Helper.IsStrictFileName(entryName))
                return false;
            uint size = U32(table, p + scheme.NameLength) ^ scheme.SizeKey;
            uint offset = U32(table, p + scheme.NameLength + 4) ^ scheme.OffsetKey;
            if (offset < dataStart || (long)offset + size > s.Length)
                return false;

            string ext = Path.GetExtension(entryName);
            bool packed = PackedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
            Func<OperationContext, byte[]>? decode = packed
                ? ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] raw = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave7Batch1Helper.UnpackLzssToEnd(raw, max, ctx.CancellationToken, frameFill: 0, initPos: 0xFEE);
                }
                : null;
            list.Add(new Item(entryName, offset, size, packed ? null : size, decode));
        }

        items = list;
        return list.Count > 0;
    }
}
