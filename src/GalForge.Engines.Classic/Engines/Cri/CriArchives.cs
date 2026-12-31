// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

// CRIWARE AFS
public sealed class CriAfsArchiveFormat() : ClassicArchive("archive.cri.afs", "CRIWARE AFS", "CRIWARE", ".afs")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("AFS\0"u8, 0), U32("AFS "u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "AFS\0"u8) && !Magic(s, "AFS "u8)) return false;
        long count = s.ReadUInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount || 8L + count * 8L > s.Length) return false;
        long off = s.ReadUInt32LE(8), size = s.ReadUInt32LE(12);
        return off >= 8L + count * 8L && off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 8, c.Limits.MaxIndexBytes);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(stem)) stem = "afs";
        var entries = new (long Offset, long Size)[count];
        for (int i = 0; i < count; i++)
        {
            long off = U32(table, i * 8);
            long size = U32(table, i * 8 + 4);
            Bounds(off, size, s.Length);
            entries[i] = (off, size);
        }

        string[]? names = TryReadNameTable(s, entries[^1].Offset + entries[^1].Size, count, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            var (off, size) = entries[i];
            string entryName;
            if (names is not null)
            {
                entryName = names[i];
            }
            else
            {
                string ext = size >= 2 ? Wave2.DetectExt(Wave5Shared.ReadRawPrefixOrSniff(s, off, size)) : ".bin";
                entryName = $"{stem}#{i:D4}{ext}";
            }
            yield return new(entryName, off, size);
        }
    }

    private static string[]? TryReadNameTable(IBinarySource s, long lastEnd, int count, long maxIndexBytes)
    {
        long aligned = (lastEnd + 0x7FFL) & ~0x7FFL;
        long tableSize = (long)count * 0x30L;
        if (aligned < 0 || tableSize > maxIndexBytes || aligned + tableSize > s.Length) return null;
        byte[] data = Bytes(s, aligned, tableSize, maxIndexBytes);
        var names = new string[count];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string entryName = NameLenient(data.AsSpan(i * 0x30, 0x20));
            if (!Wave5Shared.IsCleanRelativeName(entryName)) return null;
            if (!used.Add(entryName)) entryName = $"{i:D4}_{entryName}";
            names[i] = entryName;
        }
        return names;
    }
}

// CRI MiddleWare SPC/BIP XTX container (STRUCTURAL)
public sealed class CriSpcArchiveFormat()
    : ClassicArchive("archive.cri.spc", "CRI SPC Texture Pack", "CRIWARE", ".spc", ".bip")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 16 || l.MaxProbeBytes < 8) return false;
        long unpackedSize = s.ReadUInt32LE(0);
        if (unpackedSize <= 0x20 || unpackedSize > Math.Min(0x5000000L, l.MaxMemoryCacheBytes)) return false;
        // Require valid LZSS-packed XTX index tree (rejects arbitrary .spc/.bip files).
        try
        {
            int packedRead = (int)Math.Min(s.Length - 4, Math.Min(l.MaxMemoryCacheBytes, 1024 * 1024));
            byte[] packed = s.ReadBytesAt(4, packedRead);
            byte[] unpacked = Wave6Batch1Helper.UnpackLzssPrefix(packed, (int)unpackedSize);
            if (unpacked.Length < 0x30) return false;
            var entries = new List<Item>();
            var visited = new HashSet<long>();
            BuildXtxIndex(unpacked, 0, "", "probe", l.MaxEntryCount, entries, visited, 0, out _, default);
            return entries.Count > 0;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure) { return false; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int unpackedSize = Size(s.ReadUInt32LE(0), Math.Min(0x5000000L, c.Limits.MaxMemoryCacheBytes));
        byte[] packed = Bytes(s, 4, s.Length - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] unpacked = Wave6Batch1Helper.UnpackLzssFlexible(packed, unpackedSize, 0, 0xFEE, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "tex";
        var rawEntries = new List<Item>();
        var visited = new HashSet<long>();
        BuildXtxIndex(unpacked, 0, "", baseName, c.Limits.MaxEntryCount, rawEntries, visited, 0, out _, c.CancellationToken);
        Require(rawEntries.Count > 0, "Empty CRI SPC XTX index.");
        var result = new List<Item>(rawEntries.Count);
        foreach (var e in rawEntries)
        {
            int off = (int)e.Offset, size = (int)e.Size;
            result.Add(new(e.Path, 0, 0, size, _ =>
            {
                byte[] slice = new byte[size];
                Buffer.BlockCopy(unpacked, off, slice, 0, size);
                return slice;
            }));
        }
        return result;
    }

    private static void BuildXtxIndex(byte[] data, long baseOffset, string dirName, string baseName, int maxEntries,
        List<Item> dir, HashSet<long> visited, int depth, out int subDirCounter, CancellationToken ct)
    {
        subDirCounter = 0;
        Require(depth <= 16 && visited.Add(baseOffset), "Cyclic or overly deep SPC index.");
        Bounds(baseOffset, 16, data.Length);
        uint firstOffset = U32(data, (int)baseOffset);
        Require(firstOffset >= 16 && (firstOffset & 0xF) == 0 && baseOffset + firstOffset <= data.Length,
            "Invalid SPC index offset.");
        int count = (int)(firstOffset / 16u);
        var children = new List<(long Offset, long Size)>(count);
        for (int i = 0; i < count; i++)
        {
            int p = (int)(baseOffset + i * 16L);
            uint relOff = U32(data, p);
            uint size = U32(data, p + 4);
            Require(relOff >= firstOffset && size >= 0x20, "Invalid SPC entry range.");
            long absOff = checked(baseOffset + relOff);
            Bounds(absOff, size, data.Length);
            children.Add((absOff, size));
        }
        int localSub = 0;
        foreach (var (off, size) in children)
        {
            ct.ThrowIfCancellationRequested();
            if (U32(data, (int)off) == 0x00787478u) // "xtx\0"
            {
                Size(dir.Count + 1L, maxEntries);
                string fileName = $"{baseName}#{dir.Count:D4}.xtx";
                string fullPath = string.IsNullOrEmpty(dirName) ? fileName : $"{dirName}/{fileName}";
                dir.Add(new(fullPath, off, size));
            }
            else
            {
                string subName = localSub++.ToString("D4", CultureInfo.InvariantCulture);
                string nextDir = string.IsNullOrEmpty(dirName) ? subName : $"{dirName}/{subName}";
                BuildXtxIndex(data, off, nextDir, baseName, maxEntries, dir, visited, depth + 1, out _, ct);
            }
        }
        subDirCounter = localSub;
    }
}
