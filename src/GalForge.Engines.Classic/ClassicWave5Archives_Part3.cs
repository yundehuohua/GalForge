// Format references (MIT): GARbro / GARbro-Mod ArcFormats for FrontWing VAV/FLT/TLP,
// Key PAK, Bishop BSA/BSC, ActiveSoft ADPACK32, LiLiM AOS v1, Riddle Soft PAC1, Rit's SAF,
// DDSystem DDP2/DDP3, SHSystem HIM4/HIM5/SHS, Debonosu PAK, GPK2, Yatagarasu PKG,
// Kogado ARCW, and NekoPack v2/v3.
namespace GalForge.Engines.Classic;

// 39. FrontWing ADV System VAV (v100/200/201)
public sealed class FrontWingVavArchiveFormat() : ClassicArchive("archive.frontwing.vav", "FrontWing VAV", "FrontWing", ".pak")
{
    private struct HuffmanNode
    {
        public int Weight;
        public ushort Left;
        public ushort Right;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !Magic(s, "vav\0"u8)) return false;
        int version = s.ReadInt32LE(4);
        if (version is not (100 or 200 or 201)) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long idxOff = s.ReadUInt32LE(0xC);
        long recSize = (version < 200 ? 0x10 : 0x20) + 0x18;
        return idxOff >= 16 && idxOff + (long)count * recSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadInt32LE(4);
        bool oldVersion = version < 200;
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long idxOff = s.ReadUInt32LE(0xC);
        int nameSize = oldVersion ? 0x10 : 0x20;
        int recSize = nameSize + 0x18;
        byte[] table = Bytes(s, idxOff, (long)count * recSize, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * recSize;
            string entryName = NameLenient(table.AsSpan(p, nameSize));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FrontWing VAV entry name.");
            int m = p + nameSize;
            long packed = U32(table, m);
            long unpacked = U32(table, m + 4);
            long off = U32(table, m + 8);
            int compression = I32(table, m + 0xC);
            Bounds(off, packed, s.Length);
            bool isPacked = (compression & 0x90) != 0;
            yield return new(entryName, off, packed, isPacked ? unpacked : packed, ctx =>
            {
                byte[] data = Bytes(s, off, packed, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                if ((compression & 0x80) != 0)
                    data = UnpackHuffman(data, unpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                if ((compression & 0x10) != 0)
                    data = UnpackRle(data, unpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data, compression & 0xF, oldVersion);
                return data;
            });
        }
    }

    private static void Decrypt(byte[] data, int start, bool oldVersion)
    {
        if (start > 0)
        {
            for (int i = start; i < data.Length; i++)
                data[i] ^= data[i - start];
            return;
        }
        int len = oldVersion ? Math.Min(1, data.Length) : data.Length;
        for (int i = 0; i < len; i++)
            data[i] ^= 0x55;
    }

    private static byte[] UnpackRle(byte[] input, long unpackedSize, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(unpackedSize, maxBytes);
        byte[] output = new byte[outLen];
        int src = 0, dst = 0;
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated FrontWing VAV RLE stream.");
            byte rle = input[src++];
            int count = Math.Min(rle & 0x7F, outLen - dst);
            if ((rle & 0x80) != 0)
            {
                Require(src < input.Length, "Truncated FrontWing VAV RLE value.");
                byte v = input[src++];
                output.AsSpan(dst, count).Fill(v);
                dst += count;
            }
            else
            {
                Require(src + count <= input.Length, "Truncated FrontWing VAV RLE literal.");
                input.AsSpan(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
            }
        }
        return output;
    }

    private static byte[] UnpackHuffman(byte[] input, long unpackedSize, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(unpackedSize, maxBytes);
        Require(input.Length >= 0x100, "Truncated FrontWing VAV Huffman table.");
        var tree = new HuffmanNode[0x201];
        for (int i = 0; i < 0x100; i++)
            tree[i].Weight = input[i] ^ 0x55;
        ushort root = 0x100;
        tree[root].Weight = 1;
        ushort lhs = 0x200, rhs = 0x200;
        while (root + 1 < tree.Length)
        {
            int lmin = 0x10000, rmin = 0x10000;
            for (ushort i = 0; i < 0x201; i++)
            {
                int w = tree[i].Weight;
                if (w != 0 && w < rmin)
                {
                    rmin = lmin;
                    lmin = w;
                    rhs = lhs;
                    lhs = i;
                }
            }
            if (rmin == 0x10000 || lmin == 0x10000 || lmin == 0 || rmin == 0)
                break;
            root++;
            tree[root].Left = lhs;
            tree[root].Right = rhs;
            tree[root].Weight = rmin + lmin;
            tree[lhs].Weight = 0;
            tree[rhs].Weight = 0;
        }
        var bits = new Wave5Shared.MsbBitReader(input, 0x100);
        byte[] output = new byte[outLen];
        int dst = 0;
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            ushort symbol = root;
            while (symbol > 0x100)
            {
                int bit = bits.ReadBits(1);
                if (bit < 0) return output[..dst];
                symbol = bit != 0 ? tree[symbol].Right : tree[symbol].Left;
            }
            if (symbol == 0x100) return output[..dst];
            output[dst++] = (byte)symbol;
        }
        return output;
    }
}

// 40. FrontWing FLT (LIB_PACKDATA0000)
public sealed class FrontWingFltArchiveFormat() : ClassicArchive("archive.frontwing.flt", "FrontWing FLT", "FrontWing", ".flt", ".pak")
{
    private static readonly byte[] DefaultNameKey =
    [
        0x00, 0x16, 0xC9, 0x4A, 0x91, 0x04, 0x5E, 0x20, 0x33, 0x14, 0x4B, 0x8A, 0x0A, 0x70, 0x9F, 0x36,
        0xAF, 0x0D, 0x93, 0xB0, 0x2B, 0xFE, 0x29, 0x72, 0x94, 0x99, 0x9B, 0xED, 0xCE, 0xC4, 0xF1, 0xF4,
        0x9C, 0x1B, 0xE0, 0x02, 0x87, 0x82, 0x47, 0xDF, 0xF3, 0xA9, 0xDC, 0xEF, 0x3B, 0xB9, 0xC5, 0x83,
        0xD8, 0x0F, 0x9A, 0xE2, 0xBD, 0x28, 0x9E, 0xAB, 0xB7, 0x3F, 0x75, 0x63, 0x2A, 0x5D, 0x05, 0x4E,
        0x1F, 0xCF, 0x61, 0xAA, 0x10, 0x77, 0xCC, 0x90, 0xD5, 0x43, 0xA6, 0xEC, 0x88, 0x08, 0x97, 0x7A,
        0xF5, 0x42, 0xBA, 0x3A, 0xF6, 0x7D, 0x8F, 0xB5, 0x18, 0x76, 0x40, 0x6D, 0xAC, 0x19, 0x1D, 0x4D,
        0x38, 0x03, 0x8C, 0x01, 0x7B, 0xE7, 0xB3, 0x2F, 0x67, 0xF8, 0x6A, 0x13, 0xAD, 0xF0, 0x5B, 0x7C,
        0x24, 0x6B, 0xC6, 0xC0, 0x06, 0x89, 0x71, 0xDD, 0x23, 0x11, 0x09, 0x1A, 0xF9, 0xC2, 0x31, 0xB1,
        0xBE, 0x8B, 0x6E, 0xFA, 0x48, 0x52, 0xDA, 0x17, 0x21, 0xD9, 0x60, 0x78, 0xA4, 0xA8, 0x26, 0x79,
        0x5C, 0x41, 0xBF, 0xD4, 0x3C, 0x1E, 0x86, 0xA7, 0x6F, 0xB8, 0x2C, 0xD2, 0x57, 0x56, 0x58, 0x66,
        0xE4, 0xCA, 0x55, 0x44, 0xE8, 0x85, 0x53, 0x96, 0x7F, 0x68, 0xC7, 0x73, 0x4C, 0xE6, 0x12, 0xB6,
        0x98, 0xBC, 0xAE, 0xEE, 0xA0, 0xFC, 0x69, 0x62, 0xC1, 0xE3, 0xB2, 0x95, 0xE9, 0x46, 0xCD, 0xD0,
        0x50, 0x15, 0x9D, 0x51, 0x30, 0x5A, 0x64, 0xF7, 0x8E, 0x07, 0xBB, 0xC8, 0xA2, 0x3E, 0xD3, 0x39,
        0xA5, 0x49, 0x5F, 0x3D, 0xD1, 0xCB, 0x0E, 0x54, 0xC3, 0x4F, 0x8D, 0x84, 0xDB, 0x2D, 0x0B, 0xD7,
        0x92, 0x7E, 0xE1, 0xEB, 0x81, 0xFD, 0x25, 0xEA, 0x2E, 0xB4, 0xD6, 0x37, 0xA1, 0xE5, 0x6C, 0x1C,
        0x22, 0x45, 0xF2, 0x65, 0x74, 0x34, 0x35, 0xDE, 0x59, 0x27, 0xA3, 0xFB, 0x0C, 0x80, 0x32, 0xFF
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x200 || l.MaxProbeBytes < 0x18 || !Magic(s, "LIB_PACKDATA0000"u8)) return false;
        int count = s.ReadInt32LE(0x14);
        return count > 0 && count <= l.MaxEntryCount && 0x100L + (long)count * 0x100L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x14), c.Limits.MaxEntryCount);
        bool encryptedIndex = s.ReadInt32LE(0x1C) == 1;
        byte[] index = Bytes(s, 0x100, (long)count * 0x100L, c.Limits.MaxIndexBytes);
        if (encryptedIndex)
        {
            for (int i = 0; i < index.Length; i++)
                index[i] = DefaultNameKey[index[i]];
        }
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x100;
            int nameLen = 0;
            while (nameLen < 0xE8 && !(index[p + nameLen] == 0 && index[p + nameLen + 1] == 0))
                nameLen += 2;
            Require(nameLen > 0, "Empty FrontWing FLT entry name.");
            string entryName = Encoding.Unicode.GetString(index, p, nameLen);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FrontWing FLT entry name.");
            bool isPacked = index[p + 0xEA] == 1;
            bool isEncrypted = index[p + 0xEB] == 1;
            long packed = U32(index, p + 0xF0);
            long unpacked = U32(index, p + 0xF4);
            long off = Wave2.I64(index, p + 0xF8);
            Bounds(off, packed, s.Length);
            byte xorKey = (byte)(off ^ (off >> 8) ^ (off >> 16) ^ (off >> 24)
                                 ^ (off >> 32) ^ (off >> 40) ^ (off >> 48) ^ (off >> 56));
            yield return new(entryName, off, packed, isPacked ? unpacked : packed, ctx =>
            {
                byte[] data = Bytes(s, off, packed, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                if (isEncrypted)
                {
                    for (int k = 0; k < data.Length; k++) data[k] ^= xorKey;
                }
                return isPacked ? Inflate(data, unpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true) : data;
            });
        }
    }
}

// 41. FrontWing TLP (TLP_DAT)
public sealed class FrontWingTlpArchiveFormat() : ClassicArchive("archive.frontwing.tlp", "FrontWing TLP", "FrontWing", ".pac", ".dat")
{
    private const string SentinelName = "data/ajfkur3h45n56d7u78a7nh9u7iI8ny0fau6i4al27we4hfuelnrg";

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 + 0x110 || l.MaxProbeBytes < 0x1C || !Magic(s, "TLP_DAT"u8)) return false;
        int count = s.ReadInt32LE(0x10);
        if (count <= 0 || count > l.MaxEntryCount || 0x20L + (long)count * 0x110L > s.Length) return false;
        return s.ReadUInt8(0x18) == 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        byte type = s.ReadUInt8(0x18);
        Require(type == 0, $"Unsupported FrontWing TLP decryption type {type}.");
        int prefixLen = s.ReadUInt8(0x19) >> 1;
        byte[] index = Bytes(s, 0x20, (long)count * 0x110L, c.Limits.MaxIndexBytes);
        Decrypt(index, index.Length);
        int firstLen = Wave5Shared.ReadCStringLength(index, 0, 0x104);
        string firstName = Encoding.Latin1.GetString(index, 0, firstLen);
        Require(firstName == SentinelName, "Invalid FrontWing TLP sentinel entry.");
        for (int i = 1; i < count; i++)
        {
            int p = i * 0x110;
            int len = Wave5Shared.ReadCStringLength(index, p, 0x104);
            Require(len > 0, "Empty FrontWing TLP entry name.");
            string entryName = NameLenient(index.AsSpan(p, len));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FrontWing TLP entry name.");
            long off = U32(index, p + 0x104);
            long unpacked = U32(index, p + 0x108);
            long packed = U32(index, p + 0x10C);
            Bounds(off, packed, s.Length);
            yield return new(entryName, off, packed, unpacked, ctx =>
            {
                byte[] data = Bytes(s, off, packed, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data, Math.Min(prefixLen, data.Length));
                return Inflate(data, unpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true);
            });
        }
    }

    private static void Decrypt(byte[] buffer, int length)
    {
        byte key = 0xCB;
        for (int i = 0; i < length; i++)
        {
            buffer[i] = Wave2.RotR8((byte)(buffer[i] ^ key), 1);
            key = 1;
        }
    }
}

// 42. Key PAK
public sealed class KeyPakArchiveFormat() : ClassicArchive("archive.key.pak", "Key PAK", "Key", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x28) return false;
        long dataOff = s.ReadUInt32LE(0);
        int count = s.ReadInt32LE(4);
        uint blockSize = s.ReadUInt32LE(0xC);
        if (count <= 0 || count > l.MaxEntryCount || blockSize == 0) return false;
        if (dataOff <= 0x24 || dataOff >= s.Length || dataOff > l.MaxIndexBytes) return false;
        long firstOff = dataOff / blockSize;
        if (firstOff * blockSize != dataOff || firstOff > uint.MaxValue) return false;
        long idx = FindIndexOffset(s, dataOff, (uint)firstOff);
        if (idx < 0 || idx + (long)count * 8L > dataOff) return false;
        long off = (long)s.ReadUInt32LE(idx) * blockSize;
        long size = s.ReadUInt32LE(idx + 4);
        return off == dataOff && size >= 0 && off + size <= s.Length;
    }

    private static long FindIndexOffset(IBinarySource s, long dataOff, uint firstOff)
    {
        byte[] header = Bytes(s, 0x24, dataOff - 0x24, dataOff);
        for (int pos = 0; pos + 4 <= header.Length; pos += 4)
        {
            if (U32(header, pos) == firstOff)
                return 0x24 + pos;
        }
        return -1;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataOff = s.ReadUInt32LE(0);
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        uint blockSize = s.ReadUInt32LE(0xC);
        Require(blockSize > 0, "Invalid Key PAK block size.");
        uint firstOff = checked((uint)(dataOff / blockSize));
        byte flags = s.ReadUInt8(0x21);
        long idxOff = FindIndexOffset(s, dataOff, firstOff);
        Require(idxOff >= 0x24 && idxOff + (long)count * 8L <= dataOff, "Invalid Key PAK index offset.");

        string[] names = new string[count];
        if ((flags & 2) != 0)
        {
            long namesOff = s.ReadUInt32LE(idxOff - 4);
            Require(namesOff >= 0 && namesOff < dataOff, "Invalid Key PAK names offset.");
            byte[] namesBuf = Bytes(s, namesOff, dataOff - namesOff, c.Limits.MaxIndexBytes);
            int p = 0;
            for (int i = 0; i < count; i++)
            {
                Require(p < namesBuf.Length, "Truncated Key PAK name table.");
                int len = Wave5Shared.ReadCStringLength(namesBuf, p, namesBuf.Length - p);
                string raw = Utf8.GetString(namesBuf, p, len);
                names[i] = Wave5Shared.SafeNameOrFallback(raw, $"{i:D5}");
                p += len + 1;
            }
        }
        else
        {
            for (int i = 0; i < count; i++) names[i] = $"{i:D5}";
        }

        byte[] table = Bytes(s, idxOff, (long)count * 8L, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            long off = (long)U32(table, i * 8) * blockSize;
            long size = U32(table, i * 8 + 4);
            Bounds(off, size, s.Length);
            string entryName = names[i];
            if (string.IsNullOrEmpty(Path.GetExtension(entryName)) && size >= 4)
            {
                byte[] sig = Wave5Shared.ReadRawPrefixOrSniff(s, off, size);
                string ext = SniffKeyExt(sig);
                if (!string.IsNullOrEmpty(ext)) entryName += ext;
            }
            yield return new(entryName, off, size);
        }
    }

    private static string SniffKeyExt(ReadOnlySpan<byte> sig)
    {
        if (sig.Length >= 6 && sig[..6].SequenceEqual("OGGPAK"u8)) return ".oggpak";
        if (sig.Length >= 3 && sig[0] == 'C' && sig[1] == 'Z' && sig[2] is >= (byte)'0' and <= (byte)'4')
            return $".cz{(char)sig[2]}";
        return sig.Length >= 4 ? Wave2.DetectExt(sig) : string.Empty;
    }
}

// 43. Bishop BSA (v1-v3)
public sealed class BishopBsaArchiveFormat() : ClassicArchive("archive.bishop.bsa", "Bishop BSA", "Bishop", ".bsa")
{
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

// 44. Bishop BSC (BSS-Composition)
public sealed class BishopBscArchiveFormat() : ClassicArchive("archive.bishop.bsc", "Bishop BSC", "Bishop", ".bsc", ".bsg")
{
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

// 45. Active Soft ADPACK32
public sealed class ActiveSoftAdpack32ArchiveFormat() : ClassicArchive("archive.activesoft.adpack32", "ActiveSoft ADPACK32", "ActiveSoft", ".pak")
{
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

// 46. LiLiM AOS v1 (linked-block structural archive)
public sealed class LilimAosV1ArchiveFormat() : ClassicArchive("archive.lilim.aos1", "LiLiM AOS v1", "LiLiM", ".aos")
{
    private static bool AllEqual(ReadOnlySpan<byte> span, byte val)
    {
        foreach (byte b in span) if (b != val) return false;
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x20 || s.ReadUInt8(0) == 0) return false;
        long firstOff = s.ReadUInt32LE(0x10);
        if (firstOff < 0x20 || firstOff + 0x10 > s.Length || (firstOff & 0x1F) != 0) return false;
        byte[] marker = Bytes(s, firstOff, 0x10, 0x10);
        if (!AllEqual(marker, 0xFF) && !AllEqual(marker, 0x00)) return false;
        byte[] firstName = Bytes(s, 0, 0x10, 0x10);
        int len = Wave5Shared.ReadCStringLength(firstName, 0, 0x10);
        if (len <= 0) return false;
        long size = s.ReadUInt32LE(0x14);
        return 0x20L + firstOff + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        var visited = new HashSet<long>();
        long pos = 0;
        string? lastName = null;
        while (pos + 0x20 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(visited.Add(pos), "Cycle detected in LiLiM AOS v1 index.");
            byte[] entryBuf = Bytes(s, pos, 0x20, 0x20);
            var nameSpan = entryBuf.AsSpan(0, 0x10);
            if (AllEqual(nameSpan, 0xFF))
            {
                long skip = U32(entryBuf, 0x10);
                pos = checked(pos + 0x20 + skip);
                continue;
            }
            int len = Wave5Shared.ReadCStringLength(nameSpan, 0, 0x10);
            if (len == 0) break;
            string entryName = NameLenient(nameSpan[..len]);
            Require(entryName != lastName && Wave5Shared.IsCleanRelativeName(entryName), "Invalid LiLiM AOS v1 entry name.");
            lastName = entryName;
            long relOff = U32(entryBuf, 0x10);
            long size = U32(entryBuf, 0x14);
            pos += 0x20;
            long off = checked(pos + relOff);
            Bounds(off, size, s.Length);
            Require(items.Count < c.Limits.MaxEntryCount, "LiLiM AOS v1 entry count exceeds limit.");
            bool isScript = entryName.EndsWith(".scr", StringComparison.OrdinalIgnoreCase);
            if (isScript && size >= 4)
            {
                long unpacked = s.ReadUInt32LE(off);
                items.Add(new(entryName, off, size, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, off + 4, size - 4, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave5Shared.UnpackHuffman(raw, 0, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new(entryName, off, size));
            }
        }
        return items;
    }
}

// 47. Riddle Soft PAC1
public sealed class RiddleSoftPac1ArchiveFormat() : ClassicArchive("archive.riddlesoft.pac1", "Riddle Soft PAC1", "RiddleSoft", ".pac")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 8 || !Magic(s, "PAC1"u8)) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount && 8L + (long)count * 0x20L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 0x20L, c.Limits.MaxIndexBytes);
        long off = 8L + (long)count * 0x20L;
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = NameLenient(table.AsSpan(p, 0x10));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid Riddle Soft PAC1 entry name.");
            long size = U32(table, p + 0x10);
            Bounds(off, size, s.Length);
            bool isCmpScript = entryName.EndsWith(".scp", StringComparison.OrdinalIgnoreCase) &&
                               size > 12 &&
                               table.AsSpan(p + 0x14, 4).SequenceEqual("CMP1"u8);
            long entryOff = off;
            if (isCmpScript)
            {
                long unpacked = U32(table, p + 0x18);
                yield return new(entryName, entryOff, size, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, entryOff + 12, size - 12, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave5Shared.UnpackRiddleCmp(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, entryOff, size);
            }
            off += size;
        }
    }
}

// 48. Rit's SAF (v5/v6)
public sealed class RitsSafArchiveFormat() : ClassicArchive("archive.rits.saf", "Rit's SAF", "Rits", ".saf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 36 || l.MaxProbeBytes < 8) return false;
        int id = s.ReadInt16LE(0);
        int count = s.ReadInt16LE(2);
        if ((id & 0xFF00) is not (0x500 or 0x600) || (id & 0xFF) > 3) return false;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if ((id & 0xFF00) == 0x500)
            return 4L + (long)count * 32L <= s.Length && 4L + (long)count * 32L <= l.MaxIndexBytes;
        int namesLen = s.ReadInt32LE(4);
        return namesLen > 0 && 8L + (long)count * 16L + namesLen <= s.Length &&
               8L + (long)count * 16L + namesLen <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int id = s.ReadInt16LE(0);
        int count = Size(s.ReadInt16LE(2), c.Limits.MaxEntryCount);
        bool isV6 = (id & 0xFF00) == 0x600;
        bool encrypted = (id & 1) != 0;
        bool lzss = (id & 2) != 0;

        byte[] index;
        byte[]? namesBuf = null;
        if (!isV6)
        {
            index = Bytes(s, 4, (long)count * 32L, c.Limits.MaxIndexBytes);
            if (encrypted) DecryptIndex(index, count, 0x20, 0xDF);
        }
        else
        {
            int namesLen = Size(s.ReadInt32LE(4), c.Limits.MaxIndexBytes);
            index = Bytes(s, 8, (long)count * 16L, c.Limits.MaxIndexBytes);
            namesBuf = Bytes(s, 8L + (long)count * 16L, namesLen, c.Limits.MaxIndexBytes);
            if (encrypted)
            {
                DecryptIndex(index, count, 0x10, 0xEF);
                byte key = 0xFF;
                for (int i = 0; i < namesBuf.Length; i++) namesBuf[i] ^= key--;
            }
        }

        int entrySize = isV6 ? 16 : 32;
        int offPos = isV6 ? 4 : 0x14;
        int sizePos = isV6 ? 8 : 0x18;
        int unpackedPos = isV6 ? 12 : 0x1C;
        int dirIdxPos = isV6 ? 4 : 0x14;
        int dirCntPos = isV6 ? 12 : 0x1C;

        bool IsDir(int pos) => isV6 ? index[pos + 3] > 0x7F : index[pos] > 0x7F;
        string ReadEntryName(int pos)
        {
            if (isV6)
            {
                int nameOff = I32(index, pos) & 0x7FFFFFFF;
                Require(namesBuf is not null && nameOff >= 0 && nameOff < namesBuf.Length, "Invalid SAF v6 name offset.");
                int len = Wave5Shared.ReadCStringLength(namesBuf!, nameOff, namesBuf!.Length - nameOff);
                return NameLenient(namesBuf!.AsSpan(nameOff, len));
            }
            index[pos] &= 0x7F;
            return NameLenient(index.AsSpan(pos, 0x14)).TrimEnd();
        }

        var items = new List<Item>(count);
        bool ignoreDirs = !IsDir(0);
        void ReadDir(string dirName, int startIdx, int entryCount, int depth)
        {
            Require(depth <= 32, "SAF directory nesting exceeds limit.");
            Require(startIdx >= 0 && entryCount >= 0 && startIdx + entryCount <= count, "SAF directory bounds out of range.");
            for (int i = 0; i < entryCount; i++)
            {
                int pos = (startIdx + i) * entrySize;
                if (IsDir(pos))
                {
                    if (ignoreDirs) continue;
                    int subIdx = I32(index, pos + dirIdxPos);
                    if (subIdx < startIdx + entryCount) continue;
                    string subName = ReadEntryName(pos);
                    int subCount = I32(index, pos + dirCntPos);
                    ReadDir(string.IsNullOrEmpty(dirName) ? subName : $"{dirName}/{subName}", subIdx, subCount, depth + 1);
                }
                else
                {
                    string entryName = ReadEntryName(pos);
                    string full = string.IsNullOrEmpty(dirName) ? entryName : $"{dirName}/{entryName}";
                    Require(Wave5Shared.IsCleanRelativeName(full), "Invalid SAF entry name.");
                    long off = (long)U32(index, pos + offPos) << 11;
                    long size = U32(index, pos + sizePos);
                    long unpacked = U32(index, pos + unpackedPos);
                    Bounds(off, size, s.Length);
                    if (unpacked != 0)
                    {
                        items.Add(new(full, off, size, unpacked, ctx =>
                        {
                            byte[] raw = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                            return lzss
                                ? ClassicWave4Helper.UnpackLzss(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                                    ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken)
                                : Inflate(raw, unpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true);
                        }));
                    }
                    else
                    {
                        items.Add(new(full, off, size));
                    }
                }
            }
        }

        if (ignoreDirs)
            ReadDir(string.Empty, 0, count, 0);
        else
        {
            string root = ReadEntryName(0);
            if (root == "root") root = string.Empty;
            ReadDir(root, I32(index, dirIdxPos), I32(index, dirCntPos), 0);
        }
        Require(items.Count > 0, "Empty SAF archive.");
        return items;
    }

    private static void DecryptIndex(byte[] index, int count, int stride, byte startKey)
    {
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            byte key = startKey;
            for (int j = 0; j < stride; j++) index[offset++] ^= key++;
        }
    }
}

// 49. DDSystem DDP2/DDP3
public sealed class DDSystemDdpArchiveFormat() : ClassicArchive("archive.ddsystem.ddp", "DDSystem DDP", "DDSystem", ".dat", ".ddp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "DDP2"u8) && !Magic(s, "DDP3"u8)) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool isV3 = Magic(s, "DDP3"u8);
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "entry";
        var items = new List<Item>(count);

        if (!isV3)
        {
            byte[] table = Bytes(s, 0x20, (long)count * 0x10L, c.Limits.MaxIndexBytes);
            for (int i = 0; i < count; i++)
            {
                int p = i * 0x10;
                long off = U32(table, p);
                long unpacked = U32(table, p + 4);
                long packed = U32(table, p + 8);
                bool isPacked = packed != 0;
                long size = isPacked ? packed : unpacked;
                Bounds(off, size, s.Length);
                items.Add(BuildItem(s, $"{baseName}#{i:D5}", off, size, unpacked, isPacked));
            }
        }
        else
        {
            byte[] sections = Bytes(s, 0x20, (long)count * 8L, c.Limits.MaxIndexBytes);
            for (int i = 0; i < count; i++)
            {
                int secSize = I32(sections, i * 8);
                long secOff = U32(sections, i * 8 + 4);
                if (secSize <= 0) continue;
                Bounds(secOff, secSize, s.Length);
                byte[] sec = Bytes(s, secOff, secSize, c.Limits.MaxIndexBytes);
                int p = 0;
                while (p < sec.Length)
                {
                    int recSize = sec[p];
                    if (recSize < 17 || p + recSize > sec.Length) break;
                    long off = U32(sec, p + 1);
                    long unpacked = U32(sec, p + 5);
                    long packed = U32(sec, p + 9);
                    string entryName = NameLenient(sec.AsSpan(p + 17, recSize - 17));
                    bool isPacked = packed != 0;
                    long size = isPacked ? packed : unpacked;
                    Bounds(off, size, s.Length);
                    items.Add(BuildItem(s, Wave5Shared.SafeNameOrFallback(entryName, $"entry_{items.Count:D5}"), off, size, unpacked, isPacked));
                    p += recSize;
                }
            }
        }
        return items;
    }

    private static Item BuildItem(IBinarySource s, string entryName, long off, long size, long unpacked, bool isPacked)
    {
        if (string.IsNullOrEmpty(Path.GetExtension(entryName)))
        {
            try
            {
                byte[] sig = isPacked
                    ? Wave5Shared.UnpackShs(Bytes(s, off, Math.Min(size, 0x20), 0x20), 4, 4, CancellationToken.None)
                    : Wave5Shared.ReadRawPrefixOrSniff(s, off, size);
                if (sig.Length >= 4 && sig.AsSpan(0, 4).SequenceEqual("DDSx"u8))
                    entryName += ".hxb";
                else if (sig.Length >= 4)
                    entryName += Wave2.DetectExt(sig);
            }
            catch { }
        }
        if (!isPacked) return new(entryName, off, size);
        return new(entryName, off, size, unpacked, ctx =>
        {
            byte[] raw = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            byte[] data = Wave5Shared.UnpackShs(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            if (data.Length > 16 && data.AsSpan(0, 7).SequenceEqual("DDSxHXB"u8))
                DecryptHxb(data);
            return data;
        });
    }

    private static void DecryptHxb(byte[] data)
    {
        int length = (data[8] << 16) | (data[9] << 8) | data[10];
        if (length != data.Length) return;
        int key = unchecked((((length << 5) ^ 0xA5) * (length + 0x6F349)) ^ 0x34A9B129);
        Span<byte> keyBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(keyBytes, key);
        for (int i = 0x10; i < data.Length; i++)
            data[i] ^= keyBytes[i & 3];
    }
}

// 50. SH System HXP (Him4/SHS6/Him5/SHS7)
public sealed class SHSystemHxpArchiveFormat() : ClassicArchive("archive.shsystem.hxp", "SH System HXP", "SHSystem", ".hxp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "Him4"u8) && !Magic(s, "SHS6"u8) && !Magic(s, "Him5"u8) && !Magic(s, "SHS7"u8)) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool isV5 = Magic(s, "Him5"u8) || Magic(s, "SHS7"u8);
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        var rawEntries = new List<(string Name, long Offset)>(count);
        if (!isV5)
        {
            byte[] offsets = Bytes(s, 8, (long)count * 4L, c.Limits.MaxIndexBytes);
            for (int i = 0; i < count; i++)
            {
                long off = U32(offsets, i * 4);
                Require(off + 8 <= s.Length, "Invalid HXP entry offset.");
                rawEntries.Add(($"{i:D5}", off));
            }
        }
        else
        {
            byte[] sections = Bytes(s, 8, (long)count * 8L, c.Limits.MaxIndexBytes);
            for (int i = 0; i < count; i++)
            {
                int secSize = I32(sections, i * 8);
                long secOff = U32(sections, i * 8 + 4);
                if (secSize <= 0) continue;
                Bounds(secOff, secSize, s.Length);
                byte[] sec = Bytes(s, secOff, secSize, c.Limits.MaxIndexBytes);
                int p = 0;
                while (p < sec.Length)
                {
                    int recSize = sec[p];
                    if (recSize < 5 || p + recSize > sec.Length) break;
                    long off = BinaryPrimitives.ReadUInt32BigEndian(sec.AsSpan(p + 1, 4));
                    Require(off + 8 <= s.Length, "Invalid HXP5 entry offset.");
                    string entryName = NameLenient(sec.AsSpan(p + 5, recSize - 5));
                    rawEntries.Add((Wave5Shared.SafeNameOrFallback(entryName, $"{rawEntries.Count:D5}"), off));
                    p += recSize;
                }
            }
        }

        foreach (var (rawName, off) in rawEntries)
        {
            long packed = s.ReadUInt32LE(off);
            long unpacked = s.ReadUInt32LE(off + 4);
            bool isPacked = packed != 0;
            long size = isPacked ? packed : unpacked;
            long dataOff = off + 8;
            Bounds(dataOff, size, s.Length);
            string entryName = rawName;
            if (string.IsNullOrEmpty(Path.GetExtension(entryName)))
            {
                try
                {
                    byte[] sig = isPacked
                        ? Wave5Shared.UnpackShs(Bytes(s, dataOff, Math.Min(size, 0x20), 0x20), 4, 4, CancellationToken.None)
                        : Wave5Shared.ReadRawPrefixOrSniff(s, dataOff, size);
                    if (sig.Length >= 4) entryName += Wave2.DetectExt(sig);
                }
                catch { }
            }
            if (!isPacked)
                yield return new(entryName, dataOff, size);
            else
                yield return new(entryName, dataOff, size, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, dataOff, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave5Shared.UnpackShs(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
        }
    }
}

// 51. Debonosu Works PAK
public sealed class DebonosuPakArchiveFormat() : ClassicArchive("archive.debonosu.pak", "Debonosu Works PAK", "Debonosu", ".pak")
{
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

// 52. GPK2
public sealed class Gpk2ArchiveFormat() : ClassicArchive("archive.gpk2", "GPK2", "GPK2", ".gpk2")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 8 || !Magic(s, "GPK2"u8)) return false;
        long idxOff = s.ReadUInt32LE(4);
        if (idxOff < 8 || idxOff + 4 > s.Length) return false;
        int count = s.ReadInt32LE(idxOff);
        return count > 0 && count <= l.MaxEntryCount && idxOff + 4 + (long)count * 0x88L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long idxOff = s.ReadUInt32LE(4);
        int count = Size(s.ReadInt32LE(idxOff), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, idxOff + 4, (long)count * 0x88L, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x88;
            long off = U32(table, p);
            long size = U32(table, p + 4);
            string entryName = NameLenient(table.AsSpan(p + 8, 0x80));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid GPK2 entry name.");
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// 53. Yatagarasu PKG
public sealed class YatagarasuPkgArchiveFormat() : ClassicArchive("archive.yatagarasu.pkg", "Yatagarasu PKG", "Yatagarasu", ".pkg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x110 || l.MaxProbeBytes < 0x110) return false;
        uint key = s.ReadUInt32LE(0x84);
        if (key != s.ReadUInt32LE(0x10C)) return false;
        uint count = s.ReadUInt32LE(4) ^ key;
        if (count == 0 || count > (uint)l.MaxEntryCount) return false;
        long idxEnd = 8L + (long)count * 0x88L;
        if (idxEnd > s.Length || idxEnd > l.MaxIndexBytes) return false;
        byte[] keyBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, key);
        byte[] first = Bytes(s, 8, 0x88, 0x88);
        XorRepeating(first, keyBytes);
        int nul = Wave5Shared.ReadCStringLength(first, 0, 0x80);
        if (nul <= 0) return false;
        long size = U32(first, 0x80);
        long off = U32(first, 0x84);
        return off >= idxEnd && off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint key = s.ReadUInt32LE(0x84);
        byte[] keyBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, key);
        int count = Size(s.ReadUInt32LE(4) ^ key, c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 0x88L, c.Limits.MaxIndexBytes);
        XorRepeating(table, keyBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x88;
            string entryName = NameLenient(table.AsSpan(p, 0x80));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid Yatagarasu PKG entry name.");
            long size = U32(table, p + 0x80);
            long off = U32(table, p + 0x84);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size, size, ctx =>
            {
                byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                XorRepeating(data, keyBytes);
                return data;
            });
        }
    }

    private static void XorRepeating(byte[] data, byte[] key)
    {
        for (int i = 0; i < data.Length; i++) data[i] ^= key[i & 3];
    }
}

// 54. Kogado ARCW
public sealed class KogadoArcwArchiveFormat() : ClassicArchive("archive.kogado.arcw", "Kogado ARCW", "Kogado", ".arc")
{
    private const uint ArcwMagic = 0xA8BCADBEu; // ~"ARCW"

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length >= 0x28 && l.MaxProbeBytes >= 0x10 && s.ReadUInt32LE(0) == ArcwMagic;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOff = s.ReadUInt32LE(0xC);
        long pos = 0x10;
        byte[] filenames = ReadChunk(s, ref pos, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] index = ReadChunk(s, ref pos, c.Limits.MaxIndexBytes, c.CancellationToken);
        Require(index.Length >= 4, "Truncated Kogado ARCW index.");
        int sectionCount = Size(I32(index, 0), c.Limits.MaxEntryCount);
        int sp = 4;
        var items = new List<Item>();

        string ReadUtf16Name(int off)
        {
            Require(off >= 0 && off < filenames.Length, "Invalid Kogado ARCW filename offset.");
            int end = off;
            while (end + 1 < filenames.Length && !(filenames[end] == 0 && filenames[end + 1] == 0))
                end += 2;
            return Encoding.Unicode.GetString(filenames, off, end - off);
        }

        for (int sec = 0; sec < sectionCount; sec++)
        {
            Require(sp + 0x10 <= index.Length, "Truncated Kogado ARCW section header.");
            var tag = index.AsSpan(sp, 4);
            int count = Size(I32(index, sp + 8), c.Limits.MaxEntryCount);
            int secSize = Size(I32(index, sp + 0xC), c.Limits.MaxIndexBytes);
            Require(sp + 0x10 + secSize <= index.Length, "Truncated Kogado ARCW section payload.");
            int namePos = sp + 0x10;
            int layoutPos = namePos + 4 * count;

            if (tag.SequenceEqual("DDS\0"u8))
            {
                Require(layoutPos + 4 <= index.Length, "Truncated ARCW DDS header table.");
                int hdrCount = Size(I32(index, layoutPos), c.Limits.MaxEntryCount);
                layoutPos += 4;
                var headers = new byte[hdrCount][];
                for (int h = 0; h < hdrCount; h++)
                {
                    Require(layoutPos + 0xC <= index.Length, "Truncated ARCW DDS header.");
                    uint pfFlags = U32(index, layoutPos);
                    uint width = U32(index, layoutPos + 4);
                    uint height = U32(index, layoutPos + 8);
                    headers[h] = BuildDdsHeader(width, height, pfFlags);
                    layoutPos += 0xC;
                }
                for (int j = 0; j < count; j++)
                {
                    Require(namePos + 4 <= index.Length && layoutPos + 0x14 <= index.Length, "Truncated ARCW DDS entry.");
                    string entryName = ReadUtf16Name(I32(index, namePos));
                    long off = baseOff + U32(index, layoutPos);
                    long rawSize = U32(index, layoutPos + 4);
                    long unpacked = U32(index, layoutPos + 0xC);
                    int hdrId = I32(index, layoutPos + 0x10);
                    Require(hdrId >= 0 && hdrId < headers.Length, "Invalid ARCW DDS header id.");
                    Require(off >= 0 && off <= s.Length && rawSize <= (s.Length - off) + 0x14, "Kogado ARCW entry exceeds archive bounds.");
                    long clampedSize = Math.Min(rawSize, Math.Max(0, s.Length - off));
                    Bounds(off, clampedSize, s.Length);
                    byte[] ddsHdr = headers[hdrId];
                    items.Add(new(entryName, off, clampedSize, ddsHdr.Length + unpacked, ctx =>
                    {
                        byte[] raw = Bytes(s, off, clampedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Invert(raw);
                        byte[] pixels = ClassicWave4Helper.UnpackLzss(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                            ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        byte[] dds = new byte[ddsHdr.Length + pixels.Length];
                        ddsHdr.CopyTo(dds, 0);
                        pixels.CopyTo(dds, ddsHdr.Length);
                        return dds;
                    }));
                    namePos += 4;
                    layoutPos += 0x14;
                }
            }
            else if (tag.SequenceEqual("OVA\0"u8))
            {
                Require(layoutPos + 8 <= index.Length, "Truncated ARCW OVA header table.");
                int hdrCount = Size(I32(index, layoutPos + 4), c.Limits.MaxEntryCount);
                layoutPos += 8;
                var headers = new byte[hdrCount][];
                for (int h = 0; h < hdrCount; h++)
                {
                    Require(layoutPos + 12 <= index.Length, "Truncated ARCW OVA header.");
                    int hdrLen = Size(I32(index, layoutPos + 8), c.Limits.MaxIndexBytes);
                    layoutPos += 12;
                    Require(layoutPos + hdrLen <= index.Length, "Truncated ARCW OVA header bytes.");
                    headers[h] = index.AsSpan(layoutPos, hdrLen).ToArray();
                    layoutPos += hdrLen;
                }
                for (int j = 0; j < count; j++)
                {
                    Require(namePos + 4 <= index.Length && layoutPos + 0xC <= index.Length, "Truncated ARCW OVA entry.");
                    string entryName = ReadUtf16Name(I32(index, namePos));
                    long off = baseOff + U32(index, layoutPos);
                    long unpacked = U32(index, layoutPos + 4);
                    int hdrId = I32(index, layoutPos + 8);
                    Require(hdrId >= 0 && hdrId < headers.Length, "Invalid ARCW OVA header id.");
                    byte[] hdr = headers[hdrId];
                    long size = unpacked - hdr.Length;
                    Bounds(off, size, s.Length);
                    items.Add(new(entryName, off, size, unpacked, ctx =>
                    {
                        byte[] raw = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Invert(raw);
                        byte[] combined = new byte[hdr.Length + raw.Length];
                        hdr.CopyTo(combined, 0);
                        raw.CopyTo(combined, hdr.Length);
                        return combined;
                    }));
                    namePos += 4;
                    layoutPos += 0xC;
                }
            }
            else
            {
                for (int j = 0; j < count; j++)
                {
                    Require(namePos + 4 <= index.Length && layoutPos + 0x10 <= index.Length, "Truncated ARCW entry.");
                    string entryName = ReadUtf16Name(I32(index, namePos));
                    long off = baseOff + U32(index, layoutPos);
                    long rawSize = U32(index, layoutPos + 4);
                    long unpacked = U32(index, layoutPos + 0xC);
                    Require(off >= 0 && off <= s.Length && rawSize <= (s.Length - off) + 0x14, "Kogado ARCW entry exceeds archive bounds.");
                    long clampedSize = Math.Min(rawSize, Math.Max(0, s.Length - off));
                    Bounds(off, clampedSize, s.Length);
                    items.Add(new(entryName, off, clampedSize, unpacked, ctx =>
                    {
                        byte[] raw = Bytes(s, off, clampedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Invert(raw);
                        return ClassicWave4Helper.UnpackLzss(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                            ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    }));
                    namePos += 4;
                    layoutPos += 0x10;
                }
            }
            sp += 0x10 + secSize;
        }
        return items;
    }

    private static byte[] ReadChunk(IBinarySource s, ref long pos, long maxBytes, CancellationToken ct)
    {
        Bounds(pos, 12, s.Length);
        int size = s.ReadInt32LE(pos);
        int unpacked = s.ReadInt32LE(pos + 8);
        Require(size > 12 && unpacked > 0, "Invalid Kogado ARCW chunk header.");
        Bounds(pos, size, s.Length);
        byte[] raw = Bytes(s, pos + 12, size - 12, maxBytes, ct);
        Invert(raw);
        pos += size;
        return ClassicWave4Helper.UnpackLzss(raw, Size(unpacked, maxBytes), maxBytes, ct);
    }

    private static void Invert(byte[] data)
    {
        for (int i = 0; i < data.Length; i++) data[i] ^= 0xFF;
    }

    private static byte[] BuildDdsHeader(uint width, uint height, uint pfFlags)
    {
        byte[] h = new byte[128];
        "DDS "u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), 124);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8), 0x1 | 0x2 | 0x4 | 0x8 | 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), height);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(20), checked(width * 4));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(76), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(80), (pfFlags & 1u) | 0x40u); // DDPF_RGB (+ optional DDPF_ALPHAPIXELS)
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(88), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(92), 0x00FF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(96), 0x0000FF00);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(100), 0x000000FF);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(104), (pfFlags & 1) != 0 ? 0xFF000000u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(108), 0x1000);
        return h;
    }
}

// 55. NekoPack v2 & v3 (safe managed MMX-lane cipher)
public sealed class NekoPackV2V3ArchiveFormat() : ClassicArchive("archive.nekopack.v2", "NekoPack v2/v3", "NekoPack", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x24 || l.MaxProbeBytes < 0x1C || !Magic(s, "NEKOPACK"u8)) return false;
        if (s.ReadUInt32LE(0x0C) == 0) return false; // Disjoint from v1
        return TryOpenV2(s, l, out _) || TryOpenV3(s, l, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (TryOpenV2(s, c.Limits, out var v2)) return v2;
        if (TryOpenV3(s, c.Limits, out var v3)) return v3;
        throw new InvalidDataException("Invalid NekoPack v2/v3 archive.");
    }

    private static bool TryOpenV2(IBinarySource s, ResourceLimits l, out List<Item> items)
    {
        items = [];
        try
        {
            if (s.Length < 0x20) return false;
            uint initKey = s.ReadUInt32LE(0x0C);
            var xcode = new NekoXCode(initKey);
            uint seed = s.ReadUInt32LE(0x10);
            byte[] info = Bytes(s, 0x14, 8, 8);
            xcode.Decrypt(seed, info, 0, 8);
            uint idxSize = U32(info, 0);
            if (idxSize < 0x14 || idxSize != U32(info, 4) || idxSize > l.MaxIndexBytes) return false;
            int aligned = checked((int)((idxSize + 7u) & ~7u));
            if (0x1CL + aligned > s.Length) return false;
            byte[] index = new byte[aligned];
            s.ReadExactlyAt(0x1C, index.AsSpan(0, (int)idxSize));
            xcode.Decrypt(seed, index, 0, aligned);

            var list = new List<Item>();
            long dataPos = 0x1CL + aligned;
            int p = 0;
            while (p + 12 <= idxSize)
            {
                uint dirHash = U32(index, p);
                int count = I32(index, p + 4);
                int countCheck = I32(index, p + 8);
                p += 12;
                if (count < 0 || count != countCheck || count > l.MaxEntryCount) return false;
                for (int i = 0; i < count; i++)
                {
                    if (p + 8 > idxSize) return false;
                    uint fileHash = U32(index, p);
                    long rawSize = U32(index, p + 4);
                    p += 8;
                    if (dataPos + rawSize > s.Length || list.Count >= l.MaxEntryCount) return false;
                    string entryName = $"{dirHash:X8}/{fileHash:X8}";
                    if (rawSize > 12)
                    {
                        uint entryKey = s.ReadUInt32LE(dataPos);
                        byte[] probe = Bytes(s, dataPos + 12, Math.Min(8, (int)(rawSize - 12)), 8);
                        if (probe.Length == 8)
                        {
                            xcode.Decrypt(entryKey, probe, 0, 8);
                            string ext = Wave2.DetectExt(probe);
                            if (!string.IsNullOrEmpty(ext)) entryName += ext;
                        }
                    }
                    long capturedOff = dataPos, capturedSize = rawSize;
                    list.Add(new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
                    {
                        if (capturedSize <= 12) return Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        uint eKey = s.ReadUInt32LE(capturedOff);
                        byte[] hdr = Bytes(s, capturedOff + 4, 8, 8);
                        xcode.Decrypt(eKey, hdr, 0, 8);
                        int unpacked = I32(hdr, 0);
                        Require(unpacked >= 0 && unpacked == I32(hdr, 4), "NekoPack v2 entry decryption failed.");
                        int alignedLen = checked((unpacked + 7) & ~7);
                        Require(alignedLen <= ctx.Limits.MaxMemoryCacheBytes, "NekoPack v2 entry exceeds limit.");
                        byte[] data = new byte[alignedLen];
                        int readLen = Math.Min(unpacked, (int)(capturedSize - 12));
                        s.ReadBytesAt(capturedOff + 12, readLen).CopyTo(data, 0);
                        xcode.Decrypt(eKey, data, 0, alignedLen);
                        return data[..unpacked];
                    }));
                    dataPos += rawSize;
                }
            }
            if (list.Count == 0) return false;
            items = list;
            return true;
        }
        catch { return false; }
    }

    private static bool TryOpenV3(IBinarySource s, ResourceLimits l, out List<Item> items)
    {
        items = [];
        try
        {
            if (s.Length <= 0x41C) return false;
            uint initSeed = s.ReadUInt32LE(0x0C);
            int rounds = (int)(initSeed % 7u) + 3;
            byte[] key = Bytes(s, 0x10, 0x400, 0x400);
            for (int r = 0; r < rounds; r++)
                DecryptV3(key, 0x400, key, unchecked((ushort)initSeed), init: true);

            ushort seed = s.ReadUInt16LE(0x410);
            byte[] idxInfo = Bytes(s, 0x414, 8, 8);
            DecryptV3(idxInfo, 8, key, seed, init: false);
            uint idxSize = U32(idxInfo, 0);
            long dataOff = 0x41CL + idxSize;
            if (idxSize < 8 || idxSize > l.MaxIndexBytes || dataOff >= s.Length) return false;
            byte[] index = Bytes(s, 0x41C, idxSize, l.MaxIndexBytes);
            DecryptV3(index, index.Length, key, seed, init: false);

            var list = new List<Item>();
            int p = 0;
            int dirCount = I32(index, p);
            p += 4;
            if (dirCount <= 0 || dirCount > l.MaxEntryCount) return false;
            for (int d = 0; d < dirCount; d++)
            {
                if (p >= index.Length) return false;
                int dirLen = index[p++];
                if (dirLen <= 0 || p + dirLen + 4 > index.Length) return false;
                string dirName = NameLenient(index.AsSpan(p, dirLen));
                p += dirLen;
                int fileCount = I32(index, p);
                p += 4;
                if (fileCount < 0 || fileCount > l.MaxEntryCount) return false;
                for (int i = 0; i < fileCount; i++)
                {
                    if (p + 2 > index.Length) return false;
                    p++; // flag byte
                    int nameLen = index[p++];
                    if (p + nameLen + 4 > index.Length) return false;
                    string fileName = NameLenient(index.AsSpan(p, nameLen));
                    p += nameLen;
                    long entryOff = dataOff + U32(index, p);
                    p += 4;
                    if (entryOff + 12 > s.Length || list.Count >= l.MaxEntryCount) return false;
                    ushort eSeed = s.ReadUInt16LE(entryOff);
                    byte[] eHdr = Bytes(s, entryOff + 4, 8, 8);
                    DecryptV3(eHdr, 8, key, eSeed, init: false);
                    long eSize = U32(eHdr, 0);
                    long payloadOff = entryOff + 12;
                    if (payloadOff + eSize > s.Length) return false;
                    string full = $"{dirName}/{fileName}";
                    if (!Wave5Shared.IsCleanRelativeName(full)) return false;
                    byte[] capturedKey = key;
                    list.Add(new(full, payloadOff, eSize, eSize, ctx =>
                    {
                        byte[] data = Bytes(s, payloadOff, eSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        DecryptV3(data, data.Length, capturedKey, eSeed, init: false);
                        return data;
                    }));
                }
            }
            if (list.Count == 0) return false;
            items = list;
            return true;
        }
        catch { return false; }
    }

    private static void DecryptV3(byte[] data, int length, byte[] key, ushort seed, bool init)
    {
        int count = Math.Min(length, data.Length) / 4;
        for (int i = 0; i < count; i++)
        {
            int pos = i * 4;
            uint s = U32(data, pos);
            seed = unchecked((ushort)((seed + 0xC3) & 0x1FF));
            uint d = s ^ U32(key, seed);
            seed = unchecked((ushort)(seed + (ushort)(init ? s : d)));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), d);
        }
    }

    private sealed class NekoXCode
    {
        private readonly uint[] _random;
        private readonly int[] _cmd = new int[4];
        private readonly int[] _arg = new int[4];
        private readonly int[] _shuffle = new int[6];

        public NekoXCode(uint initKey)
        {
            _random = InitTable(initKey);
            int t1 = 7 + (int)(initKey >> 28);
            int cmdBase = (int)initKey & 0xFFFF;
            int argBase = (int)(initKey >> 16) & 0xFFF;
            for (int i = 3; i >= 0; i--)
            {
                _cmd[3 - i] = ((cmdBase >> (4 * i)) + t1) % 14;
                _arg[3 - i] = (argBase >> (3 * i)) % 6 + 1;
            }
            for (uint i = 0; i < 6; i++)
                _shuffle[i] = (int)((i + initKey) % 6u);
        }

        public void Decrypt(uint key, byte[] input, int offset, int length)
        {
            Span<ulong> mm = stackalloc ulong[7];
            for (int i = 1; i < 7; i++)
            {
                uint src = key % 0x28u * 2u;
                mm[i] = _random[src] | ((ulong)_random[src + 1] << 32);
                key /= 0x28u;
            }
            int count = Math.Min(length, input.Length - offset) / 8;
            for (int blk = 0; blk < count; blk++)
            {
                int pos = offset + blk * 8;
                mm[0] = BinaryPrimitives.ReadUInt64LittleEndian(input.AsSpan(pos, 8));
                for (int s = 0; s < 4; s++)
                {
                    ulong b = mm[_arg[s]];
                    mm[0] = _cmd[s] switch
                    {
                        0 or 7 => mm[0] ^ b,
                        1 or 11 => PAddB(mm[0], b),
                        2 or 12 => PAddW(mm[0], b),
                        3 or 13 => PAddD(mm[0], b),
                        4 or 8 => PSubB(mm[0], b),
                        5 or 9 => PSubW(mm[0], b),
                        6 or 10 => PSubD(mm[0], b),
                        _ => mm[0]
                    };
                }
                BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(pos, 8), mm[0]);
                if (blk + 1 < count)
                {
                    for (int s = 0; s < 6; s++)
                    {
                        switch (_shuffle[s])
                        {
                            case 0: mm[1] = unchecked(mm[1] + mm[2]); break;
                            case 1: mm[2] = unchecked(mm[2] + mm[3]); break;
                            case 2: mm[3] = unchecked(mm[3] + mm[4]); break;
                            case 3: mm[4] = unchecked(mm[4] + mm[5]); break;
                            case 4: mm[5] = unchecked(mm[5] + mm[6]); break;
                            case 5: mm[6] = unchecked(mm[6] + mm[1]); break;
                        }
                    }
                }
            }
        }

        private static ulong PAddB(ulong a, ulong b)
        {
            ulong r = 0;
            for (int i = 0; i < 64; i += 8) r |= ((ulong)(byte)((a >> i) + (b >> i))) << i;
            return r;
        }
        private static ulong PSubB(ulong a, ulong b)
        {
            ulong r = 0;
            for (int i = 0; i < 64; i += 8) r |= ((ulong)(byte)((a >> i) - (b >> i))) << i;
            return r;
        }
        private static ulong PAddW(ulong a, ulong b)
        {
            ulong r = 0;
            for (int i = 0; i < 64; i += 16) r |= ((ulong)(ushort)((a >> i) + (b >> i))) << i;
            return r;
        }
        private static ulong PSubW(ulong a, ulong b)
        {
            ulong r = 0;
            for (int i = 0; i < 64; i += 16) r |= ((ulong)(ushort)((a >> i) - (b >> i))) << i;
            return r;
        }
        private static ulong PAddD(ulong a, ulong b) =>
            (uint)a + (uint)b | ((ulong)((uint)(a >> 32) + (uint)(b >> 32)) << 32);
        private static ulong PSubD(ulong a, ulong b) =>
            (uint)a - (uint)b | ((ulong)((uint)(a >> 32) - (uint)(b >> 32)) << 32);

        private static uint[] InitTable(uint key)
        {
            uint a = 0, b = 0;
            do
            {
                a <<= 1;
                b ^= 1;
                a = ((a | b) << (int)(key & 1)) | b;
                key >>= 1;
            }
            while ((a & 0x80000000u) == 0);
            key = a << 1;
            a = unchecked(key + BinaryPrimitives.ReverseEndianness(key));
            byte count = (byte)key;
            do
            {
                b = key ^ a;
                a = (b << 4) ^ (b >> 4) ^ (b << 3) ^ (b >> 3) ^ b;
            }
            while (--count != 0);
            var table = new uint[154];
            for (int i = 0; i < table.Length; i++)
            {
                b = key ^ a;
                a = (b << 4) ^ (b >> 4) ^ (b << 3) ^ (b >> 3) ^ b;
                table[i] = a;
            }
            return table;
        }
    }
}
