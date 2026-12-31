// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Flying Shine / S.M.L. PackOnly & PackPlus (tail-indexed CARNIVAL variant + ArcPD.cs header-indexed variant)
public sealed class SmlPackOnlyArchiveFormat()
    : ClassicArchive("archive.flyingshine.pd", "Flying Shine PD", "Flying Shine / S.M.L.", ".pd")
{
    private static bool IsTail(IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x34 + 48) return false;
        long count = s.ReadUInt32LE(0x2C), indexOff = s.ReadUInt32LE(0x30);
        return count > 0 && count <= limits.MaxEntryCount &&
               indexOff >= 0x34 && checked(indexOff + count * 48L) == s.Length;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("Pack"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x48 || (!Magic(s, "PackOnly"u8) && !Magic(s, "PackPlus"u8))) return false;
        if (IsTail(s, limits)) return true;
        long count = s.ReadUInt32LE(0x40);
        return count > 0 && count <= limits.MaxEntryCount && checked(0x48L + count * 0x90L) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool plus = Magic(s, "PackPlus"u8);
        if (IsTail(s, c.Limits))
        {
            int count = Size(s.ReadUInt32LE(0x2C), c.Limits.MaxEntryCount);
            long indexOff = s.ReadUInt32LE(0x30);
            byte[] table = Bytes(s, indexOff, count * 48L, c.Limits.MaxIndexBytes);
            for (int i = 0, p = 0; i < count; i++, p += 48)
            {
                string entryName = Name(table.AsSpan(p, 39));
                int shift = unchecked((sbyte)table[p + 39]);
                long off = unchecked((uint)(I32(table, p + 40) - shift));
                long size = unchecked((uint)(I32(table, p + 44) - shift));
                Require(off >= 0x34);
                Bounds(off, size, indexOff);
                yield return new(entryName, off, size);
            }
            yield break;
        }
        int hdrCount = Size(s.ReadUInt32LE(0x40), c.Limits.MaxEntryCount);
        byte[] hdrTable = Bytes(s, 0x48, hdrCount * 0x90L, c.Limits.MaxIndexBytes);
        for (int i = 0, p = 0; i < hdrCount; i++, p += 0x90)
        {
            string entryName = Name(hdrTable.AsSpan(p, 0x80));
            long off = Wave2.I64(hdrTable, p + 0x80);
            long size = U32(hdrTable, p + 0x88);
            Require(off >= 0x48L + hdrTable.Length);
            Bounds(off, size, s.Length);
            yield return plus
                ? new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
                    for (int j = 0; j < data.Length; j++) data[j] ^= 0xFF;
                    return data;
                })
                : new(entryName, off, size);
        }
    }
}

// NEKO WORKs EXFS
public sealed class NekoWorksExfsArchiveFormat() : ClassicArchive("archive.nekoworks.exfs", "NEKO WORKs EXFS", "NEKO WORKs", ".pack", ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("EXFS"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x50 || l.MaxProbeBytes < 0x50 || !Magic(s, "EXFS"u8)) return false;
        uint readerVer = s.ReadUInt32LE(4);
        uint count = s.ReadUInt32LE(0x0C);
        long hdrSize = Wave2.I64At(s, 0x10);
        long entrySize = Wave2.I64At(s, 0x18);
        long pathSize = Wave2.I64At(s, 0x20);
        return readerVer > 0 && count > 0 && count <= l.MaxEntryCount &&
               hdrSize >= 0x50 && entrySize == (long)count * 0x20L &&
               pathSize >= 0 && hdrSize + entrySize + pathSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxEntryCount);
        long hdrSize = Wave2.I64At(s, 0x10);
        int entryTableSize = Size(Wave2.I64At(s, 0x18), c.Limits.MaxIndexBytes);
        int pathTableSize = Size(Wave2.I64At(s, 0x20), c.Limits.MaxIndexBytes);
        long resourceOff = Wave2.I64At(s, 0x28);
        Require(entryTableSize >= (long)count * 0x20, "Truncated EXFS entry table.");
        byte[] entries = Bytes(s, hdrSize, entryTableSize, c.Limits.MaxIndexBytes);
        byte[] paths = Bytes(s, hdrSize + entryTableSize, pathTableSize, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            int pathOff = checked((int)Wave2.I64(entries, p));
            int pathLen = checked((int)Wave2.I64(entries, p + 8));
            Require(pathOff >= 0 && pathLen > 0 && pathOff + pathLen <= paths.Length, "Invalid EXFS path slice.");
            string entryName = Utf8.GetString(paths, pathOff, pathLen);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid EXFS entry name.");
            long off = checked(resourceOff + Wave2.I64(entries, p + 0x10));
            long size = Wave2.I64(entries, p + 0x18);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// NekoNovel NKPACK
public sealed class NekoNovelNkpackArchiveFormat() : ClassicArchive("archive.nekonovel.nkpack", "NekoNovel NKPACK", "NekoNovel", ".nkpack")
{
    private static ReadOnlySpan<byte> HeaderMagic =>
        [0x0F, 0x00, 0x00, 0x00, (byte)'N', (byte)'K', (byte)'N', (byte)'O', (byte)'E', (byte)'V', (byte)'L', (byte)' ',
         (byte)'P', (byte)'A', (byte)'C', (byte)'K', (byte)'A', (byte)'G', (byte)'E'];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(HeaderMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 28 || l.MaxProbeBytes < 19 || !Magic(s, HeaderMagic)) return false;
        long entryOff = ~s.ReadUInt32LE(s.Length - 4);
        return entryOff >= 19 && entryOff < s.Length - 4;
    }

    private static string ReadLenString(IBinarySource s, ref long pos, long limit)
    {
        Bounds(pos, 4, limit);
        int len = checked((int)s.ReadUInt32LE(pos));
        pos += 4;
        Require(len >= 0 && len <= 1024, "Invalid NKPACK string length.");
        if (len == 0) return string.Empty;
        byte[] buf = Bytes(s, pos, len, 1024);
        pos += len;
        return Utf8.GetString(buf);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long limit = s.Length - 4;
        long pos = ~s.ReadUInt32LE(limit);
        _ = ReadLenString(s, ref pos, limit);
        Bounds(pos, 4, limit);
        int count = Size(s.ReadInt32LE(pos), c.Limits.MaxEntryCount);
        pos += 4;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = ReadLenString(s, ref pos, limit);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid NKPACK entry name.");
            Bounds(pos, 12, limit);
            long off = ~s.ReadUInt32LE(pos);
            long unpacked = s.ReadUInt32LE(pos + 4);
            long packed = ~s.ReadUInt32LE(pos + 8);
            pos += 12;
            Bounds(off, packed, limit);
            long capturedOff = off, capturedPacked = packed, capturedUnpacked = unpacked;
            yield return new(entryName, capturedOff, capturedPacked, capturedUnpacked, ctx =>
                Inflate(Bytes(s, capturedOff, capturedPacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken),
                    capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true));
        }
    }
}

// AdvDx PKD archive (MAGIC: 'PACK')
public sealed class AdvDxPkdArchiveFormat()
    : ClassicArchive("archive.advdx.pkd", "AdvDX PKD", "AdvDX", ".pkd")
{
    private const int EntrySize = 0x88;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PACK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + EntrySize || l.MaxProbeBytes < 8 + EntrySize) return false;
        if (!Magic(s, "PACK"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexEnd = 8L + (long)count * EntrySize;
        if (indexEnd - 8 > l.MaxIndexBytes || indexEnd > s.Length) return false;

        byte key = s.ReadUInt8(0x87);
        byte[] first = s.ReadBytesAt(8, EntrySize);
        for (int i = 0; i < first.Length; i++) first[i] ^= key;
        string firstName = Wave7Batch1Helper.DecodeSjisOrLenient(first.AsSpan(0, 0x80));
        if (!Wave7Batch1Helper.IsStrictFileName(firstName)) return false;
        uint size = U32(first, 0x80);
        uint offset = U32(first, 0x84);
        if (offset < indexEnd || (long)offset + size > s.Length) return false;

        int checkCount = Math.Min(count, 4);
        for (int i = 1; i < checkCount; i++)
        {
            long recOff = 8L + (long)i * EntrySize;
            if (recOff + EntrySize > l.MaxProbeBytes) break;
            byte[] rec = s.ReadBytesAt(recOff, EntrySize);
            for (int j = 0; j < rec.Length; j++) rec[j] ^= key;
            string entryName = Wave7Batch1Helper.DecodeSjisOrLenient(rec.AsSpan(0, 0x80));
            if (!Wave7Batch1Helper.IsStrictFileName(entryName)) return false;
            uint sz = U32(rec, 0x80);
            uint off = U32(rec, 0x84);
            if (off < indexEnd || (long)off + sz > s.Length) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long indexSize = checked((long)count * EntrySize);
        long indexEnd = checked(8L + indexSize);
        Bounds(8, indexSize, s.Length);
        byte key = s.ReadUInt8(0x87);
        byte[] table = Bytes(s, 8, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        if (key != 0)
            for (int i = 0; i < table.Length; i++) table[i] ^= key;

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            string entryName = Wave7Batch1Helper.DecodeSjisOrLenient(table.AsSpan(pos, 0x80));
            Require(Wave7Batch1Helper.IsStrictFileName(entryName), "Invalid PKD entry name.");
            uint size = U32(table, pos + 0x80);
            uint offset = U32(table, pos + 0x84);
            Require(offset >= indexEnd, "Invalid PKD entry offset.");
            Bounds(offset, size, s.Length);
            items.Add(key == 0
                ? new Item(entryName, offset, size)
                : new Item(entryName, offset, size, Decode: ctx =>
                {
                    byte[] raw = Bytes(s, offset, size, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                    for (int k = 0; k < raw.Length; k++) raw[k] ^= key;
                    return raw;
                }));
        }
        return items;
    }
}
