// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

// FrontWing ADV System VAV (v100/200/201)
public sealed class FrontWingVavArchiveFormat() : ClassicArchive("archive.frontwing.vav", "FrontWing VAV", "FrontWing", ".pak")
{
    private struct HuffmanNode
    {
        public int Weight;
        public ushort Left;
        public ushort Right;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("vav\0"u8);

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

// FrontWing FLT (LIB_PACKDATA0000)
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

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LIB_PACKDATA0000"u8);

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

// FrontWing TLP (TLP_DAT)
public sealed class FrontWingTlpArchiveFormat() : ClassicArchive("archive.frontwing.tlp", "FrontWing TLP", "FrontWing", ".pac", ".dat")
{
    private const string SentinelName = "data/ajfkur3h45n56d7u78a7nh9u7iI8ny0fau6i4al27we4hfuelnrg";

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("TLP_DAT"u8);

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

// FrontWing DAT (tail-indexed structural .dat, optional nibble-swap + XOR/negate decryption)
public sealed class FrontWingDatArchiveFormat()
    : ClassicArchive("archive.frontwing.dat", "FrontWing DAT", "FrontWing", ".dat")
{
    private static readonly byte[] KeyTable =
    [
        0xFF, 0xFF, 0xFF, 0x01,
        0x9C, 0xAA, 0xA5, 0x00,
        0x30, 0xFF, 0x77, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 4 + 0x50 || limits.MaxProbeBytes < 0x54) return false;
        if (Wave6Batch2.IsAllZeroOrStandardMagic(s, limits)) return false;
        int count = s.ReadInt32LE(s.Length - 4);
        long indexBytes = count * 0x50L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes || indexBytes + 4L > s.Length)
            return false;
        long indexOff = s.Length - 4L - indexBytes;
        int sampleCount = (int)Math.Min(count, Math.Max(1, Math.Min(16, limits.MaxProbeBytes / 0x50)));
        byte[] sample = s.ReadBytesAt(indexOff, sampleCount * 0x50);
        bool encrypted = !Wave6Batch2.IsCleanAsciiCString(sample.AsSpan(0, 0x40), true);
        if (encrypted)
        {
            Wave6Batch2.NibbleSwap(sample);
            if (!Wave6Batch2.IsCleanAsciiCString(sample.AsSpan(0, 0x40), true)) return false;
        }
        for (int i = 0; i < sampleCount; i++)
        {
            int p = i * 0x50;
            if (!Wave6Batch2.IsCleanAsciiCString(sample.AsSpan(p, 0x40), true)) return false;
            long off = U32(sample, p + 0x40);
            long size = U32(sample, p + 0x48);
            if (checked(off + size) > indexOff) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(s.Length - 4), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 0x50L, c.Limits.MaxIndexBytes);
        long indexOff = s.Length - 4L - indexBytes;
        byte[] index = Bytes(s, indexOff, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        bool encrypted = !Wave6Batch2.IsCleanAsciiCString(index.AsSpan(0, 0x40), true);
        if (encrypted) Wave6Batch2.NibbleSwap(index);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x50)
        {
            Require(Wave6Batch2.IsCleanAsciiCString(index.AsSpan(p, 0x40), true), "Invalid FrontWing DAT entry name.");
            string entryName = Name(index.AsSpan(p, 0x40));
            long off = U32(index, p + 0x40);
            long size = U32(index, p + 0x48);
            Bounds(off, size, indexOff);
            items.Add(encrypted
                ? new Item(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                    for (int j = 1; j < data.Length; j += 4)
                        data[j] = unchecked((byte)-data[j]);
                    for (int j = 0; j < data.Length; j += 3)
                        data[j] ^= KeyTable[j / 5 % 5 + j % 6];
                    Wave6Batch2.NibbleSwap(data, 2, 6);
                    return data;
                })
                : new Item(entryName, off, size));
        }
        return items;
    }
}

// FrontWing FG multi-layer BMP archive ('FWGI')
public sealed class FrontWingFgArchiveFormat()
    : ClassicArchive("archive.frontwing.fg", "FrontWing FG", "FrontWing", ".fg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FWGI"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 4 + 0x1AC || limits.MaxProbeBytes < 0x130 || !Magic(s, "FWGI"u8))
            return false;
        if (s.ReadInt32LE(4) != 1) return false;
        byte[] first = s.ReadBytesAt(4, 0x12C);
        if (!Wave6Batch2.IsCleanCString(first.AsSpan(0x20, 0x104), false, out _)) return false;
        long off = U32(first, 0x124) + 4L;
        long size = U32(first, 0x128);
        return checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        long indexOff = 4;
        while (indexOff + 0x1AC <= s.Length && s.ReadInt32LE(indexOff) == 1)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            Size(indexOff - 4 + 0x1AC, c.Limits.MaxIndexBytes);
            byte[] rec = Bytes(s, indexOff, 0x1AC, 0x1AC, c.CancellationToken);
            int offX = I32(rec, 8);
            int offY = I32(rec, 0x0C);
            uint w = U32(rec, 0x18);
            uint h = U32(rec, 0x1C);
            Require(Wave6Batch2.IsCleanCString(rec.AsSpan(0x20, 0x104), false, out string rawName), "Invalid FG layer name.");
            string entryName = Wave6Batch2.BaseFileName(rawName);
            Require(Wave2.IsCleanName(entryName), "Invalid FG layer basename.");
            long dataOff = U32(rec, 0x124) + 4L;
            long size = U32(rec, 0x128);
            Bounds(dataOff, size, s.Length);
            var meta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["offsetX"] = offX.ToString(CultureInfo.InvariantCulture),
                ["offsetY"] = offY.ToString(CultureInfo.InvariantCulture),
                ["width"] = w.ToString(CultureInfo.InvariantCulture),
                ["height"] = h.ToString(CultureInfo.InvariantCulture)
            };
            items.Add(new Item(entryName, dataOff, size, Metadata: meta));
            indexOff += 0x1AC;
        }
        Require(items.Count > 0, "Empty FG archive.");
        return items;
    }
}

// FrontWing FWGI / FWEI (+ companion .fge)
public sealed class FrontWingFwgiImageDecoder() : ClassicImage("image.frontwing.fwgi", "FrontWing FWGI", "FrontWing", ".fg", ".fwgi", ".fwei")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 8) return false;
        if (s.Length >= 0x1B0 && Magic(s, "FWGI"u8) && s.ReadInt32LE(4) == 1) return true;
        return s.Length >= 16 && Magic(s, "FWEI"u8);
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] fwgi;
        if (Magic(s, "FWEI"u8))
        {
            Require(c.CompanionResolver is not null, "FWEI image requires companion .fge metadata.");
            string fgeName = Path.ChangeExtension(name, ".fge").Replace('\\', '/');
            var opened = await c.CompanionResolver!.TryOpenCompanionAsync(fgeName, c).ConfigureAwait(false);
            Require(opened.IsSuccess, $"Required companion file '{Path.GetFileName(fgeName)}' not found.");
            await using var fgeSrc = opened.Value;
            Require(fgeSrc.Length == 0x818, "Invalid FrontWing .fge metadata size.");
            byte[] fge = Bytes(fgeSrc, 0, 0x818, 0x818);
            int chunk1Size = I32(fge, 0);
            int chunk2Off = I32(fge, 0x404);
            int chunk2Size = I32(fge, 0x408);
            bool compressed = I32(fge, 0x810) != 0;
            Require(chunk1Size >= 0 && chunk2Off >= chunk1Size && chunk2Size >= 0 &&
                    4 + chunk1Size <= fge.Length && 0x40C + chunk2Size <= fge.Length,
                "Invalid FrontWing .fge chunk bounds.");
            int midLen = chunk2Off - chunk1Size;
            Bounds(5, midLen, s.Length);
            long tailOff = 5L + midLen;
            long tailLen = s.Length - tailOff;
            byte[] combined = new byte[checked((int)(chunk2Off + chunk2Size + tailLen))];
            fge.AsSpan(4, chunk1Size).CopyTo(combined);
            Bytes(s, 5, midLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken).CopyTo(combined.AsSpan(chunk1Size));
            fge.AsSpan(0x40C, chunk2Size).CopyTo(combined.AsSpan(chunk2Off));
            Bytes(s, tailOff, tailLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken)
                .CopyTo(combined.AsSpan(chunk2Off + chunk2Size));
            fwgi = compressed
                ? InflateUnbounded(combined, c.Limits.MaxDecodedImageBytes, c.CancellationToken)
                : combined;
        }
        else
        {
            fwgi = Bytes(s, 0, s.Length, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }

        Require(fwgi.Length >= 0x1B0 && fwgi.AsSpan(0, 4).SequenceEqual("FWGI"u8) && I32(fwgi, 4) == 1,
            "Invalid FWGI header.");
        int offX = I32(fwgi, 0x0C);
        int offY = I32(fwgi, 0x10);
        long dataOff = U32(fwgi, 0x128) + 4L;
        long dataLen = U32(fwgi, 0x12C);
        Bounds(dataOff, dataLen, fwgi.Length);
        byte[] bmp = fwgi.AsSpan((int)dataOff, (int)dataLen).ToArray();
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = offX, OffsetY = offY }]);
    }

    private static byte[] InflateUnbounded(byte[] packed, long maxBytes, CancellationToken ct)
    {
        using var input = new MemoryStream(packed, false);
        using var zlib = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream(Math.Min((int)maxBytes, Math.Max(4096, packed.Length * 2)));
        byte[] buf = new byte[16384];
        int read;
        while ((read = zlib.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            Require(output.Length + read <= maxBytes, "Decompressed FWEI payload exceeds limit.");
            output.Write(buf, 0, read);
        }
        return output.ToArray();
    }
}
