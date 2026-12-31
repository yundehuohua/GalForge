// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

// CatSystem2 ZT
public sealed class CatSystemZtArchiveFormat() : ClassicArchive("archive.catsystem2.zt", "CatSystem2 ZT", "CatSystem2", ".zt")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x11C || l.MaxProbeBytes < 0x11C) return false;
        uint entrySize = s.ReadUInt32LE(8);
        uint attr = s.ReadUInt32LE(0xC);
        return entrySize >= 0x110 && attr <= 1 && s.ReadUInt8(0x10) != 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        var queue = new Queue<(string Prefix, long Offset)>();
        var visited = new HashSet<long>();
        long offset = 0;
        string parent = string.Empty;
        Span<byte> hdr = stackalloc byte[0x11C];
        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(visited.Add(offset), "Cyclic ZT directory structure.");
            Bounds(offset, 0x11C, s.Length);
            s.ReadExactlyAt(offset, hdr);
            uint nextOff = U32(hdr, 0);
            uint childOff = U32(hdr, 4);
            uint entrySize = U32(hdr, 8);
            uint attr = U32(hdr, 0xC);
            Require(attr <= 1, "Invalid ZT node attribute.");
            Require(nextOff == 0 || 0xC + entrySize <= nextOff, "Invalid ZT node stride.");
            string nodeName = NameLenient(hdr.Slice(0x10, 0x104));
            Require(Wave5Shared.IsCleanRelativeName(nodeName), "Invalid ZT node name.");

            if (attr == 0)
            {
                uint packed = U32(hdr, 0x114);
                uint unpacked = U32(hdr, 0x118);
                Require(0x110u + packed == entrySize, "Invalid ZT entry payload size.");
                long dataOff = offset + 0x11C;
                Bounds(dataOff, packed, s.Length);
                string fullPath = string.IsNullOrEmpty(parent) ? nodeName : $"{parent}/{nodeName}";
                if (unpacked == 0)
                {
                    items.Add(new(fullPath, dataOff, packed, 0, _ => []));
                }
                else
                {
                    long capturedOff = dataOff, capturedPacked = packed, capturedUnpacked = unpacked;
                    items.Add(new(fullPath, capturedOff, capturedPacked, capturedUnpacked, ctx =>
                        Inflate(Bytes(s, capturedOff, capturedPacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken),
                            capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true)));
                }
                Size(items.Count, c.Limits.MaxEntryCount);
            }
            else if (childOff != 0)
            {
                queue.Enqueue((string.IsNullOrEmpty(parent) ? nodeName : $"{parent}/{nodeName}", offset));
            }

            if (nextOff == 0)
            {
                if (queue.Count == 0) break;
                var (subName, dirOff) = queue.Dequeue();
                parent = subName;
                offset = dirOff;
                nextOff = s.ReadUInt32LE(offset + 4);
                Require(nextOff >= 0xC + s.ReadUInt32LE(offset + 8), "Invalid ZT child offset.");
            }
            offset = checked(offset + nextOff);
        }
        return items;
    }
}

// CatSystem BinV1 archive (MAGIC)
public sealed class CatSystemBinV1ArchiveFormat()
    : ClassicArchive("archive.catsystem.binv1", "CatSystem BinV1", "CatSystem", ".bin")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x40674461u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 10 || s.ReadUInt32LE(0) != 0x40674461u) return false;
        long pos = 8;
        try
        {
            string first = Wave6Batch1Helper.ReadUtf16LengthPrefixed(s, ref pos, Math.Min(s.Length, 8L + l.MaxIndexBytes));
            return first.Length > 0 && Wave6Batch1Helper.IsCleanName(first) && pos + 4 <= s.Length;
        }
        catch (Exception ex) when (BadInput(ex)) { return false; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = 8;
        long indexLimit = Math.Min(s.Length, 8L + c.Limits.MaxIndexBytes);
        var entries = new List<(string Name, long Offset)>();
        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.ReadUtf16LengthPrefixed(s, ref pos, indexLimit);
            if (entryName.Length == 0) break;
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid BinV1 entry name.");
            Bounds(pos, 4, indexLimit);
            long off = s.ReadUInt32LE(pos);
            pos += 4;
            entries.Add((entryName, off));
            Size(entries.Count, c.Limits.MaxEntryCount);
        }
        for (int i = 0; i < entries.Count; i++)
        {
            long off = entries[i].Offset;
            long next = i + 1 < entries.Count ? entries[i + 1].Offset : s.Length;
            Require(next >= off, "Non-monotonic BinV1 entry offset.");
            long size = next - off;
            Bounds(off, size, s.Length);
            long capOff = off, capSize = size;
            yield return new(entries[i].Name, capOff, capSize, capSize, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++)
                {
                    byte key = unchecked((byte)((capOff + j) * 0x9D + j * 0x773));
                    data[j] = unchecked((byte)(data[j] - key));
                }
                return data;
            });
        }
    }
}

// CatSystem CsPack1 / CsPack2 DAT (MAGIC)
public sealed class CatSystemDatArchiveFormat()
    : ClassicArchive("archive.catsystem.dat", "CatSystem CsPack", "CatSystem", ".dat")
{
    private const string Alphabet = "_0123456789abcdefghijklmnopqrstuvwxyz_";

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CsPack"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || l.MaxProbeBytes < 12 || !Magic(s, "CsPack"u8)) return false;
        int version = s.ReadUInt8(6) - '0';
        if (version is not (1 or 2)) return false;
        long dataOffset = s.ReadUInt32LE(8);
        int entrySize = 12 * version;
        if (dataOffset < 12 + entrySize || dataOffset > s.Length || dataOffset - 12 > l.MaxIndexBytes) return false;
        long count = (dataOffset - 12) / entrySize;
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(6) - '0';
        long dataOffset = s.ReadUInt32LE(8);
        int entrySize = 12 * version;
        int nameLength = version == 1 ? 0x0C : 0x1E;
        int extPos = version == 1 ? 0x08 : 0x10;
        int count = Size((dataOffset - 12) / entrySize, c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * entrySize), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 12, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] decoded = new byte[nameLength];
        long nextOffset = dataOffset;
        for (int i = 0, p = 0; i < count; i++, p += entrySize)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = DecryptName(index.AsSpan(p, entrySize), nameLength, extPos, decoded);
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid CsPack entry name.");
            long off = nextOffset;
            nextOffset = U32(index, p) ^ U32(index, p + 4) ^ U32(index, p + entrySize - 4);
            Require(nextOffset >= off, "Non-monotonic CsPack entry offset.");
            long size = nextOffset - off;
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }

    private static string DecryptName(ReadOnlySpan<byte> entry, int nameLength, int extPos, byte[] buf)
    {
        int length = nameLength / 6 * 4;
        int dst = 0;
        for (int pos = 0; pos < length; pos += 4)
        {
            uint num = U32(entry, pos);
            for (int i = 5; i >= 0; i--)
            {
                uint val = num % 40;
                num /= 40;
                buf[dst + i] = (byte)val;
            }
            dst += 6;
        }
        var sb = new StringBuilder(nameLength);
        AppendChars(sb, buf, 0, nameLength - 4);
        if (buf[extPos] != 0)
        {
            sb.Append('.');
            AppendChars(sb, buf, extPos, 3);
        }
        return sb.ToString();
    }

    private static void AppendChars(StringBuilder sb, byte[] buf, int pos, int length)
    {
        for (int i = 0; i < length; i++)
        {
            byte idx = buf[pos + i];
            if (idx == 0) break;
            Require(idx < Alphabet.Length, "Invalid CsPack name character index.");
            sb.Append(Alphabet[idx]);
        }
    }
}

// CatSystem PidaV1 multi-image container (MAGIC)
public sealed class CatSystemPidaV1ArchiveFormat()
    : ClassicArchive("archive.catsystem.pidav1", "CatSystem PidaV1", "CatSystem")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x6DF22373u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || l.MaxProbeBytes < 10 || s.ReadUInt32LE(0) != 0x6DF22373u) return false;
        long pos = 8;
        try
        {
            string first = Wave6Batch1Helper.ReadUtf16LengthPrefixed(s, ref pos, Math.Min(s.Length, 8L + l.MaxIndexBytes));
            return first.Length > 0 && Wave6Batch1Helper.IsCleanName(first) && pos + 12 <= s.Length;
        }
        catch (Exception ex) when (BadInput(ex)) { return false; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = 8;
        long indexLimit = Math.Min(s.Length, 8L + c.Limits.MaxIndexBytes);
        var entries = new List<(string Name, long RelOffset, ushort W, ushort H, short Ox, short Oy)>();
        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.ReadUtf16LengthPrefixed(s, ref pos, indexLimit);
            if (entryName.Length == 0) break;
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid PidaV1 entry name.");
            Bounds(pos, 12, indexLimit);
            byte[] rec = s.ReadBytesAt(pos, 12);
            pos += 12;
            entries.Add((entryName, U32(rec, 0), (ushort)U16(rec, 4), (ushort)U16(rec, 6),
                BinaryPrimitives.ReadInt16LittleEndian(rec.AsSpan(8, 2)),
                BinaryPrimitives.ReadInt16LittleEndian(rec.AsSpan(10, 2))));
            Size(entries.Count, c.Limits.MaxEntryCount);
        }
        long dataBase = pos;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            long off = checked(dataBase + e.RelOffset);
            long next = i + 1 < entries.Count ? checked(dataBase + entries[i + 1].RelOffset) : s.Length;
            Require(next >= off, "Non-monotonic PidaV1 entry offset.");
            long size = next - off;
            Bounds(off, size, s.Length);
            var meta = new Dictionary<string, string>
            {
                ["width"] = e.W.ToString(CultureInfo.InvariantCulture),
                ["height"] = e.H.ToString(CultureInfo.InvariantCulture),
                ["offsetX"] = e.Ox.ToString(CultureInfo.InvariantCulture),
                ["offsetY"] = e.Oy.ToString(CultureInfo.InvariantCulture)
            };
            yield return new(e.Name, off, size, Metadata: meta);
        }
    }
}
