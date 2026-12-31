// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Numerics;

namespace GalForge.Engines.Classic;

// Suika ARC
public sealed class SuikaArcArchiveFormat() : ClassicArchive("archive.suika.arc", "Suika ARC", "Suika", ".arc")
{
    private static readonly ulong[] KnownKeys = [0xABADCAFEDEADBEEFu, 0xCAFEF00DABADBEEFu];

    private struct SuikaRandom
    {
        private ulong _seed;
        private readonly ulong _key;

        public SuikaRandom(int index, ulong key)
        {
            _key = key;
            _seed = key;
            int n = index & 63;
            for (int i = 0; i < n; i++)
                _seed = BitOperations.RotateLeft(_seed ^ 0xAFCB8F2FF4FFF33Fu, 1);
        }

        public byte Next()
        {
            byte ret = (byte)_seed;
            _seed = (((_key & 0xFF00u) * _seed + (_key & 0xFFu)) % _key) ^ 0xFCBFAFF8F2F4F3F0u;
            return ret;
        }
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 8 + 0x110 || l.MaxProbeBytes < 0x118) return false;
        ulong count = (ulong)Wave2.I64At(s, 0);
        if (count == 0 || (count >> 32) != 0 || count > (ulong)l.MaxEntryCount) return false;
        long indexEnd = 8L + (long)count * 0x110L;
        if (indexEnd > s.Length || indexEnd > l.MaxIndexBytes) return false;
        if (s.ReadUInt8(0x107) == 0)
        {
            long size = Wave2.I64At(s, 0x108);
            long off = Wave2.I64At(s, 0x110);
            return off >= indexEnd && size >= 0 && off + size <= s.Length && s.ReadUInt8(8) != 0;
        }
        return TryOpenEncrypted(s, (int)count, l, out _, out _);
    }

    private static bool TryOpenEncrypted(IBinarySource s, int count, ResourceLimits l, out ulong matchedKey, out List<Item> items)
    {
        items = [];
        matchedKey = 0;
        foreach (ulong key in KnownKeys)
        {
            items = [];
            try
            {
                long indexEnd = 8L + (long)count * 0x110L;
                byte[] table = Bytes(s, 8, (long)count * 0x110L, l.MaxIndexBytes);
                bool ok = true;
                for (int i = 0; i < count; i++)
                {
                    int p = i * 0x110;
                    byte[] nameBuf = table.AsSpan(p, 0x100).ToArray();
                    var rnd = new SuikaRandom(i, key);
                    for (int j = 0; j < nameBuf.Length; j++) nameBuf[j] ^= rnd.Next();
                    int nul = Array.IndexOf<byte>(nameBuf, 0);
                    if (nul <= 0) { ok = false; break; }
                    string entryName = Utf8.GetString(nameBuf, 0, nul);
                    if (!Wave5Shared.IsCleanRelativeName(entryName)) { ok = false; break; }
                    long size = Wave2.I64(table, p + 0x100);
                    long off = Wave2.I64(table, p + 0x108);
                    if (off < indexEnd || size < 0 || off + size > s.Length) { ok = false; break; }
                    int order = i;
                    ulong capturedKey = key;
                    items.Add(new(entryName, off, size, size, ctx =>
                    {
                        byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        var prng = new SuikaRandom(order, capturedKey);
                        for (int k = 0; k < data.Length; k++) data[k] ^= prng.Next();
                        return data;
                    }));
                }
                if (ok && items.Count == count)
                {
                    matchedKey = key;
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size((int)Wave2.I64At(s, 0), c.Limits.MaxEntryCount);
        if (s.ReadUInt8(0x107) != 0)
        {
            Require(TryOpenEncrypted(s, count, c.Limits, out _, out var encItems), "Unknown Suika ARC key.");
            return encItems;
        }
        long indexEnd = 8L + (long)count * 0x110L;
        byte[] table = Bytes(s, 8, (long)count * 0x110L, c.Limits.MaxIndexBytes);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x110;
            int nul = Wave5Shared.ReadCStringLength(table, p, 0x100);
            Require(nul > 0, "Empty Suika ARC entry name.");
            string entryName = Utf8.GetString(table, p, nul);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid Suika ARC entry name.");
            long size = Wave2.I64(table, p + 0x100);
            long off = Wave2.I64(table, p + 0x108);
            Require(off >= indexEnd, "Suika ARC entry overlaps index.");
            Bounds(off, size, s.Length);
            items.Add(new(entryName, off, size));
        }
        return items;
    }
}

// AST script engine ARC1 / ARC2 (MAGIC)
public sealed class AstArcArchiveFormat()
    : ClassicArchive("archive.ast.arc", "AST Engine ARC", "AST")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("ARC1"u8, 0), U32("ARC2"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 17 || l.MaxProbeBytes < 17) return false;
        if (!Magic(s, "ARC1"u8) && !Magic(s, "ARC2"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint firstOffset = s.ReadUInt32LE(8);
        int firstNameLen = s.ReadUInt8(16);
        if (firstNameLen == 0 || 17L + firstNameLen > s.Length) return false;
        return firstOffset == 0 || firstOffset < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(3) - '0';
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long indexOffset = 8;
        Bounds(indexOffset, 4, s.Length);
        long nextOffset = s.ReadUInt32LE(indexOffset);
        byte[] nameBuf = new byte[32];
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(indexOffset, 9, s.Length);
            Require(indexOffset + 9 - 8 <= c.Limits.MaxIndexBytes, "AST index exceeds configured limit.");
            long offset = nextOffset;
            uint unpackedSize = s.ReadUInt32LE(indexOffset + 4);
            int nameLen = s.ReadUInt8(indexOffset + 8);
            Bounds(indexOffset + 9, nameLen, s.Length);
            if (nameLen > nameBuf.Length) nameBuf = new byte[nameLen];
            s.ReadExactlyAt(indexOffset + 9, nameBuf.AsSpan(0, nameLen));
            indexOffset += 9 + nameLen;
            if (i + 1 == count)
            {
                nextOffset = s.Length;
            }
            else
            {
                Bounds(indexOffset, 4, s.Length);
                nextOffset = s.ReadUInt32LE(indexOffset);
            }
            if (offset != 0 && offset != s.Length)
            {
                if (version == 2)
                {
                    for (int j = 0; j < nameLen; j++)
                        nameBuf[j] ^= 0xFF;
                }
                long packedSize;
                if (nextOffset == 0)
                    packedSize = unpackedSize;
                else
                {
                    Require(nextOffset >= offset, "Non-monotonic AST entry offset.");
                    packedSize = nextOffset - offset;
                }
                Bounds(offset, packedSize, s.Length);
                string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(nameBuf.AsSpan(0, nameLen));
                Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid AST entry name.");
                bool isPacked = packedSize != unpackedSize;
                if (version == 2)
                {
                    long capOff = offset, capSize = packedSize;
                    uint capUnpacked = unpackedSize;
                    yield return new(entryName, capOff, capSize, capUnpacked, ctx =>
                    {
                        byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        if (!isPacked)
                        {
                            if (data.Length >= 4 && U32(data, 0) == 0xB8B1AF76u)
                            {
                                for (int j = 0; j < data.Length; j++) data[j] ^= 0xFF;
                            }
                            return data;
                        }
                        int target = Size(capUnpacked, ctx.Limits.MaxMemoryCacheBytes);
                        byte[] output = Wave6Batch1Helper.UnpackLzssFlexible(data, target, 0xFF, 0xFEE, ctx.CancellationToken);
                        for (int j = 0; j < output.Length; j++) output[j] ^= 0xFF;
                        return output;
                    });
                }
                else
                {
                    yield return new(entryName, offset, packedSize, unpackedSize);
                }
            }
        }
    }
}

// Edoire ARC archive (MAGIC: '@ARCH000')
public sealed class EdoireArcArchiveFormat()
    : ClassicArchive("archive.edoire.arc", "Edoire ARC", "Edoire", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("@ARCH000"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 20 || l.MaxProbeBytes < 8 || !Magic(s, "@ARCH000"u8)) return false;
        long indexOffset = s.ReadInt64LE(s.Length - 8);
        if (indexOffset < 8 || indexOffset > s.Length - 12) return false;
        int count = s.ReadInt32LE(indexOffset);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOffset = s.ReadInt64LE(s.Length - 8);
        long indexLimit = s.Length - 8;
        Size(indexLimit - indexOffset, c.Limits.MaxIndexBytes);
        Require(indexOffset >= 8 && indexOffset + 4 <= indexLimit, "Invalid Edoire ARC index offset.");
        int count = Size(s.ReadInt32LE(indexOffset), c.Limits.MaxEntryCount);
        long pos = indexOffset + 4;
        Require(count * 20L <= indexLimit - pos);
        var items = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 1 <= indexLimit, "Truncated Edoire ARC index.");
            int nameLen = s.ReadUInt8(pos++);
            Require(pos + nameLen + 18 <= indexLimit, "Truncated Edoire ARC entry.");
            string entryName = Utf8.GetString(s.ReadBytesAt(pos, nameLen));
            pos += nameLen;
            long offset = s.ReadInt64LE(pos);
            pos += 8;
            long size = s.ReadInt64LE(pos);
            pos += 9; // 8-byte size + 1-byte flag
            int pathLen = s.ReadUInt8(pos++);
            Require(pos + pathLen <= indexLimit, "Truncated Edoire ARC entry path.");
            string path = pathLen > 0 ? Utf8.GetString(s.ReadBytesAt(pos, pathLen)) : string.Empty;
            pos += pathLen;
            if (path.StartsWith('/')) path = path[1..];
            if (!string.IsNullOrEmpty(path) && !path.EndsWith('/')) path += "/";
            string fullName = path + entryName;
            Require(Wave7Batch1Helper.IsCleanName(fullName), "Invalid Edoire ARC entry name.");
            Bounds(offset, size, s.Length);
            items.Add(new Item(fullName, offset, size));
        }
        return items;
    }
}

// OneUp

// OneUp/ArcARC.cs::ArcOpener (ARC/ONE-UP, MAGIC)
public sealed class OneUpArcArchiveFormat()
    : ClassicArchive("archive.oneup.arc", "One-up Archive", "OneUp", ".arc")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x43524100u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 0xC) return false;
        if (s.ReadUInt32LE(0) != 0x43524100u) return false; // "\0ARC"
        uint dataOff = s.ReadUInt32LE(4);
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && dataOff >= 0xC && dataOff < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataOff = s.ReadUInt32LE(4);
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long indexEnd = dataOff;
        Size(indexEnd - 12, c.Limits.MaxIndexBytes);
        Require(count * 10L <= indexEnd - 12);
        long pos = 0xC;
        byte[] nameBuf = new byte[0x100];
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, s.Length);
            uint nameLen = s.ReadUInt32LE(pos);
            pos += 4;
            Require(nameLen > 0 && nameLen <= 0x400 && (nameLen & 1) == 0, "Invalid One-up entry name length.");
            if (nameLen > nameBuf.Length) nameBuf = new byte[nameLen];
            Bounds(pos, nameLen + 4L, indexEnd);
            s.ReadExactlyAt(pos, nameBuf.AsSpan(0, (int)nameLen));
            string entryName = Wide.GetString(nameBuf.AsSpan(0, (int)nameLen));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid One-up entry name.");
            pos += nameLen;
            uint size = s.ReadUInt32LE(pos);
            pos += 4;
            Bounds(dataOff, size, s.Length);
            items.Add(new Item(entryName, dataOff, size));
            dataOff += size;
        }
        return items;
    }
}
