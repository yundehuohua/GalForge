// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.IO.Compression;

namespace GalForge.Engines.Classic;

// MOONSTONE PAK (DATA$TOP)
public sealed class MoonstonePakArchiveFormat() : ClassicArchive("archive.moonstone.pak", "MOONSTONE PAK", "MOONSTONE", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("DATA$TOP"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x80 || l.MaxProbeBytes < 0x3C || !Magic(s, "DATA$TOP"u8)) return false;
        int count = s.ReadInt32LE(0x38) - 1;
        return count > 0 && count <= l.MaxEntryCount && 0x40L * (count + 1) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x38) - 1, c.Limits.MaxEntryCount);
        long baseOff = 0x40L * (count + 1);
        byte[] table = Bytes(s, 0x40, (long)count * 0x40, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x40;
            string entryName = NameLenient(table.AsSpan(p, 0x30));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid MOONSTONE PAK name.");
            long off = checked(baseOff + U32(table, p + 0x34));
            long size = U32(table, p + 0x38);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// Active Soft ADPACK32
public sealed class ActiveSoftAdpack32ArchiveFormat() : ClassicArchive("archive.activesoft.adpack32", "ActiveSoft ADPACK32", "ActiveSoft", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ADPACK32"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x50 || l.MaxProbeBytes < 16 || !Magic(s, "ADPACK32"u8)) return false;
        int count = s.ReadInt32LE(12) - 1;
        return count > 0 && count <= l.MaxEntryCount && 0x10L + (long)(count + 1) * 0x20L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(12) - 1, c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0x10, (long)(count + 1) * 0x20L, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = NameLenient(table.AsSpan(p, 0x18));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid ADPACK32 entry name.");
            long off = U32(table, p + 0x1C);
            long next = U32(table, p + 0x20 + 0x1C);
            Require(next >= off, "Invalid ADPACK32 entry offset order.");
            long size = next - off;
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// Debonosu Works PAK
public sealed class DebonosuPakArchiveFormat() : ClassicArchive("archive.debonosu.pak", "Debonosu Works PAK", "Debonosu", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PAK\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x24 || l.MaxProbeBytes < 12 || !Magic(s, "PAK\0"u8)) return false;
        if (s.ReadUInt16LE(10) != 0) return false;
        long idxOff = s.ReadUInt16LE(4);
        if (idxOff < 12 || idxOff + 0x14 > s.Length) return false;
        long infoSize = s.ReadUInt32LE(idxOff);
        int rootCount = s.ReadInt32LE(idxOff + 8);
        long packed = s.ReadUInt32LE(idxOff + 0x10);
        return rootCount >= 0 && rootCount <= l.MaxEntryCount && idxOff + infoSize + packed <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long idxOff = s.ReadUInt16LE(4);
        long infoSize = s.ReadUInt32LE(idxOff);
        int rootCount = Size(s.ReadInt32LE(idxOff + 8), c.Limits.MaxEntryCount);
        long unpackedSize = s.ReadUInt32LE(idxOff + 0xC);
        long packedSize = s.ReadUInt32LE(idxOff + 0x10);
        long dataBase = checked(idxOff + infoSize + packedSize);
        Bounds(idxOff + infoSize, packedSize, s.Length);
        byte[] packedIdx = Bytes(s, idxOff + infoSize, packedSize, c.Limits.MaxIndexBytes);
        byte[] idxData = InflateRawDeflate(packedIdx, unpackedSize, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>();
        int pos = 0;
        void ReadDir(string dir, int count, int depth)
        {
            Require(depth <= 32, "Debonosu PAK directory nesting exceeds limit.");
            for (int i = 0; i < count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Require(pos + 52 <= idxData.Length, "Truncated Debonosu PAK index record.");
                long relOff = Wave2.I64(idxData, pos);
                long unpacked = Wave2.I64(idxData, pos + 8);
                long packed = Wave2.I64(idxData, pos + 16);
                uint flags = U32(idxData, pos + 24);
                pos += 52; // 3*8 + 4 + 3*8 (ctime/atime/mtime)
                int len = Wave5Shared.ReadCStringLength(idxData, pos, idxData.Length - pos);
                Require(pos + len < idxData.Length, "Unterminated Debonosu PAK entry name.");
                string entryName = NameLenient(idxData.AsSpan(pos, len));
                pos += len + 1;
                string full = string.IsNullOrEmpty(dir) ? entryName : $"{dir}/{entryName}";
                if ((flags & 0x10) != 0)
                {
                    ReadDir(full, Size(unpacked, c.Limits.MaxEntryCount), depth + 1);
                }
                else
                {
                    Require(Wave5Shared.IsCleanRelativeName(full), "Invalid Debonosu PAK entry name.");
                    Require(items.Count < c.Limits.MaxEntryCount, "Debonosu PAK entry count exceeds limit.");
                    long off = checked(dataBase + relOff);
                    Bounds(off, packed, s.Length);
                    items.Add(new(full, off, packed, unpacked, ctx =>
                        InflateRawDeflate(Bytes(s, off, packed, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken),
                            unpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken)));
                }
            }
        }
        ReadDir(string.Empty, rootCount, 0);
        return items;
    }

    private static byte[] InflateRawDeflate(byte[] input, long expected, long maxBytes, CancellationToken ct)
    {
        int cap = Size(expected, maxBytes);
        using var ms = new MemoryStream(input);
        using var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionMode.Decompress);
        using var outMs = new MemoryStream(cap);
        byte[] buf = new byte[Math.Min(65536, Math.Max(4096, cap))];
        int read;
        while ((read = ds.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            Require(outMs.Length + read <= maxBytes, "Debonosu PAK deflate output exceeds limit.");
            outMs.Write(buf, 0, read);
        }
        return outMs.ToArray();
    }
}

// Kitsunemimi PAK archive (MAGIC: 'FOXPAK_0' / 'FOXPAK00')
public sealed class KitsunemimiPakArchiveFormat()
    : ClassicArchive("archive.kitsunemimi.pak", "Kitsunemimi PAK", "Kitsunemimi", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FOXP"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0xC || l.MaxProbeBytes < 0xC) return false;
        if (!Magic(s, "FOXPAK_0"u8) && !Magic(s, "FOXPAK00"u8)) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long pos = 0xC;
        Require(count * 14L <= Math.Min(s.Length - pos, c.Limits.MaxIndexBytes));
        long firstData = s.Length;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 0xD <= s.Length, "Truncated Kitsunemimi PAK index.");
            // byte priority = s.ReadUInt8(pos);
            uint offset = s.ReadUInt32LE(pos + 1);
            uint size = s.ReadUInt32LE(pos + 5);
            int nameLen = Size(s.ReadUInt32LE(pos + 9), 4096);
            pos += 0xD;
            firstData = Math.Min(firstData, offset);
            Size(pos + nameLen - 12, c.Limits.MaxIndexBytes);
            Require(pos + nameLen <= firstData);
            Require(nameLen > 0 && pos + nameLen <= s.Length, "Invalid Kitsunemimi PAK entry name length.");
            string entryName = Utf8.GetString(s.ReadBytesAt(pos, nameLen));
            pos += nameLen;
            Require(Wave7Batch1Helper.IsCleanName(entryName), "Invalid Kitsunemimi PAK entry name.");
            Bounds(offset, size, s.Length);
            items.Add(new Item(entryName, offset, size));
        }
        return items;
    }
}
