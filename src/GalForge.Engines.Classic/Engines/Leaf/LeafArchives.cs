// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Leaf A (ref ArcFormats/Leaf/ArcA.cs) — 2-byte 0xAF1E header (STRUCTURAL)
public sealed class LeafAArchiveFormat()
    : ClassicArchive("archive.leaf.a", "Leaf A", "Leaf", ".a")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 4 + 0x20 || l.MaxProbeBytes < 4 + 0x20) return false;
        if (s.ReadUInt16LE(0) != 0xAF1E) return false;
        int count = s.ReadUInt16LE(2);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x20;
        if (indexBytes > l.MaxIndexBytes || 4L + indexBytes > s.Length) return false;

        byte[] first = Bytes(s, 4, 0x20, 0x20);
        if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(first.AsSpan(0, 0x17))) return false;
        byte key = first[0x17];
        long size = U32(first, 0x18);
        long off = 4L + indexBytes + U32(first, 0x1C);
        if (key != 0 && size < 4) return false;
        return off >= 4L + indexBytes && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(2), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x20, c.Limits.MaxIndexBytes);
        long baseOff = 4L + indexBytes;
        byte[] table = Bytes(s, 4, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = Wave6Batch4Helper.ReadCString(table, p, 0x17);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Leaf A entry name.");
            byte key = table[p + 0x17];
            long size = U32(table, p + 0x18);
            long off = checked(baseOff + U32(table, p + 0x1C));
            Bounds(off, size, s.Length);
            if (key == 0)
            {
                yield return new(safeName, off, size);
                continue;
            }
            Require(size >= 4, "Truncated Leaf A packed entry.");
            long unpacked = s.ReadUInt32LE(off);
            yield return new(safeName, off, size, unpacked, ctx =>
            {
                long budget = ctx.Limits.MaxMemoryCacheBytes;
                Size(checked(size - 4 + unpacked), budget);
                byte[] packed = Bytes(s, off + 4, size - 4, budget, ctx.CancellationToken);
                byte[] data = Wave2.Lzss(packed, (int)unpacked, cancellationToken: ctx.CancellationToken);
                if (key is >= 0x7F and <= 0x89 && data.Length > 0x20)
                {
                    uint width = U32(data, 0);
                    uint height = U32(data, 4);
                    ulong imageSize = (ulong)width * height;
                    int type = U16(data, 0x10);
                    int bits = U16(data, 0x12);
                    if (type == 1 && bits == 0x20 && imageSize > 0 && imageSize <= (ulong)((data.Length - 0x20) / 4))
                    {
                        byte k = (byte)(key & 0xF);
                        byte r = 0, g = 0, b = 0;
                        int dst = 0x20;
                        for (ulong px = 0; px < imageSize; px++)
                        {
                            byte a = data[dst + 3];
                            b = unchecked((byte)(b + data[dst] + a - k));
                            g = unchecked((byte)(g + data[dst + 1] + a - k));
                            r = unchecked((byte)(r + data[dst + 2] + a - k));
                            data[dst++] = b;
                            data[dst++] = g;
                            data[dst++] = r;
                            data[dst++] = 0;
                        }
                    }
                }
                return data;
            });
        }
    }
}

// Leaf AM (ref ArcFormats/Leaf/ArcAM.cs, Wave6Schemes "AM/Leaf")
public sealed class LeafAmArchiveFormat()
    : ClassicArchive("archive.leaf.am", "Leaf AM", "Leaf", ".am")
{
    private static readonly Wave6Schemes.SchemeCache<byte[]?> DecryptTable = Wave6Schemes.CreateCache(() =>
        Wave6Schemes.GetBytesProperty("AM/Leaf", "DecryptTable"));

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("am00"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 18 || l.MaxProbeBytes < 9 || !Magic(s, "am00"u8)) return false;
        long indexSize = s.ReadUInt32LE(4);
        return indexSize >= 10 && indexSize <= l.MaxIndexBytes && checked(9L + indexSize) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int indexSize = Size(s.ReadUInt32LE(4), c.Limits.MaxIndexBytes);
        byte key = s.ReadUInt8(8);
        byte[] index = Bytes(s, 9, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++)
            index[i] ^= key;

        long baseOff = 9L + indexSize;
        int pos = 0;
        byte[]? table = DecryptTable.Value;
        bool useTable = table is { Length: >= 0x10000 };
        while (pos < index.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int end = Array.IndexOf<byte>(index, 0, pos);
            Require(end > pos, "Invalid Leaf AM entry name.");
            string entryName = Sjis.GetString(index, pos, end - pos);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Leaf AM entry path.");
            pos = end + 1;
            Require(pos + 8 <= index.Length, "Truncated Leaf AM entry metadata.");
            long off = checked(baseOff + U32(index, pos));
            long size = U32(index, pos + 4);
            pos += 8;
            Bounds(off, size, s.Length);
            if (!useTable)
            {
                yield return new(safeName, off, size);
            }
            else
            {
                byte[] capturedTable = table!;
                yield return new(safeName, off, size, size,
                    OpenSource: _ => new Wave6Batch4Helper.XorBinarySource(
                        s.Slice(off, size), capturedTable, Wave6Batch4Helper.XorMode.Mask64K));
            }
        }
    }
}

// Leaf AR2 (ref ArcFormats/Leaf/ArcAR2.cs)
public sealed class LeafAr2ArchiveFormat()
    : ClassicArchive("archive.leaf.ar2", "Leaf AR2", "Leaf", ".ar2")
{
    private static readonly byte[] DefaultKey =
    [
        0x1D, 0x4F, 0xA2, 0x33, 0x2D, 0x17, 0x56, 0xBB, 0xCE, 0xF2, 0xC6, 0xDD, 0x01, 0x62, 0x88, 0x51,
        0x21, 0xF2, 0xD3, 0x2C, 0xC7, 0xF3, 0xC4, 0x36, 0x01, 0xC3, 0x43, 0x39, 0x00, 0x91, 0x35, 0x7E,
        0x9B, 0x00, 0x21, 0xE9, 0x7F, 0x46, 0x61, 0xC8, 0x5B, 0x75, 0x15, 0x55, 0x45, 0xC9, 0x67, 0x98,
        0xF8, 0x0B, 0x1C, 0x8F, 0x6C, 0x40, 0x4F, 0x4B, 0xA4, 0xF5, 0xB3, 0x5E, 0xEF, 0x08, 0x42, 0x7C,
        0xDE, 0x9E, 0xCE, 0x13, 0xE2, 0xE2, 0xD4, 0x91, 0x7A, 0xC6, 0x9A, 0x40, 0x52, 0xDB, 0x7A, 0x2E,
        0x5F, 0xBA, 0x64, 0xC9, 0xB4, 0x61, 0x38, 0xBC, 0x0D, 0xFF, 0x31, 0x56, 0x2D, 0xAA, 0x38, 0xBD,
        0x44, 0xF8, 0xAD, 0x6A, 0x40, 0xD7, 0x58, 0x23, 0x36, 0xF9, 0x23, 0xFC, 0x07, 0x33, 0xA5, 0xDD,
        0xA7, 0x10, 0xFA, 0x32, 0x73, 0x23, 0x99, 0x7A, 0xBB, 0x24, 0xEF, 0x92, 0xDE, 0x51, 0x6E, 0x7C,
        0x91, 0x8B, 0x8E, 0x7A, 0x66, 0x2A, 0x06, 0x39, 0x60, 0x48, 0x9B, 0x6B, 0x03, 0x3D, 0xFF, 0x8F,
        0xC6, 0x48, 0x8F, 0x70, 0xB1, 0xCA, 0x34, 0x72, 0xF7, 0xF8, 0xFA, 0xB6, 0x49, 0xE3, 0x63, 0x52,
        0x00, 0x73, 0xFF, 0xE7, 0xD5, 0x90, 0x32, 0x1B, 0x87, 0xF1, 0xA0, 0xF8, 0xF1, 0xE2, 0x76, 0x46,
        0xFE, 0x32, 0x15, 0x7E, 0x1A, 0x7D, 0x60, 0x75, 0x0A, 0xF6, 0x54, 0xE3, 0x02, 0xCC, 0x48, 0x19,
        0xF6, 0x5F, 0xDD, 0xB9, 0x56, 0x05, 0xA2, 0xEE, 0x98, 0x50, 0x4C, 0x43, 0x23, 0x48, 0xBD, 0xD8,
        0xF0, 0xA5, 0x11, 0x7F, 0x52, 0xDE, 0x07, 0xC5, 0x93, 0x82, 0x0D, 0x9A, 0xCC, 0x64, 0x7E, 0x7E,
        0x63, 0x04, 0x1B, 0x54, 0xE1, 0xCE, 0x59, 0x79, 0x6E, 0xB3, 0x79, 0x31, 0xC9, 0xC6, 0x79, 0x01,
        0xBD, 0xCE, 0xF4, 0x5F, 0x0E, 0xDE, 0x9D, 0x82, 0x2A, 0x8D, 0xAC, 0x74, 0x35, 0x58, 0x69, 0x5D,
        0x61, 0x7A, 0x1C, 0x3B, 0x16, 0x3E, 0xE4, 0x8E, 0x83, 0xE6, 0xDB, 0x89, 0x08, 0x1D, 0x93, 0xF6,
        0x95, 0x39, 0xE0, 0xB7, 0x13, 0x81, 0x17, 0xAB, 0xF8, 0x8D, 0x17, 0x05, 0x4C, 0x4E, 0x1F, 0xC7,
        0x4D, 0xCC, 0xB1, 0xC1, 0x61, 0x40, 0xB7, 0x69, 0xEF, 0xE7, 0x33, 0x56, 0xF8, 0x0B, 0x71, 0x3F,
        0xBB, 0x2D, 0xB9, 0xB5, 0xC5, 0x99, 0xE4, 0x78, 0x5C, 0x41, 0xB0, 0x9B, 0x1B, 0xFD, 0xD0, 0x37,
        0x11, 0xBB, 0xE3, 0x7B, 0x76, 0x81, 0x66, 0xD7, 0x03, 0xC9, 0xCC, 0x59, 0x0E, 0x01, 0x03, 0xF7,
        0x7C, 0x53, 0xD8, 0x9C, 0x3E, 0xB2, 0xE2, 0x04, 0xDA, 0x69, 0x1D, 0xFE, 0xDD, 0xB0, 0x02, 0x90,
        0x57, 0x6B, 0x42, 0x35, 0x38, 0xDF, 0x33, 0xA2, 0x10, 0xA5, 0x94, 0x49, 0x2D, 0x3C, 0x33, 0x70,
        0x33, 0x22, 0x2A, 0x12, 0x3B, 0x29, 0xF6, 0xD2, 0x40, 0x53, 0x09, 0x93, 0x8A, 0x9A, 0x8C, 0x2B,
        0xAA, 0x5C, 0xB3, 0x3F, 0x4B, 0x3D, 0x85, 0xC5, 0x8D, 0x69, 0xF1, 0x37, 0x8A, 0x64, 0xD5, 0x30,
        0x94, 0xFD, 0xDF, 0x9E, 0x5B, 0x34, 0x3C, 0x44, 0xD0, 0x74, 0x13, 0xA2, 0x43, 0xEC, 0xF8, 0x6D,
        0xE0, 0xBE, 0xB7, 0x9E, 0x5E, 0x67, 0x70, 0x76, 0x85, 0x90, 0xFE, 0x66, 0x0E, 0xCC, 0x94, 0x7B,
        0xE3, 0x07, 0x63, 0xBC, 0x6D, 0x13, 0x27, 0xFA, 0xC1, 0xAB, 0x65, 0x01, 0xA2, 0xB9, 0xD6, 0x40,
        0x11, 0x95, 0xAB, 0x97, 0xCE, 0x3A, 0x57, 0xC0, 0x82, 0x84, 0xC9, 0xC5, 0x45, 0xE0, 0x82, 0xCB,
        0x5B, 0xD9, 0xF3, 0x02, 0x4E, 0x99, 0xA0, 0x7F, 0xBF, 0xF1, 0x25, 0x85, 0xEF, 0x88, 0xA7, 0xA9,
        0x38, 0x25, 0xAC, 0xD0, 0x04, 0x8A, 0x15, 0x9E, 0x82, 0x12, 0x79, 0xD3, 0x20, 0xB2, 0x11, 0x13,
        0xF3, 0x17, 0x14, 0x34, 0x67, 0x8D, 0xF1, 0xD3, 0x22, 0x1F, 0xC8, 0xC5, 0x51, 0x25, 0xD9, 0x27
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ar21"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + 15 || l.MaxProbeBytes < 9 || !Magic(s, "ar21"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount || 8L + (long)count * 13L > s.Length) return false;
        int nameLen = s.ReadUInt8(8);
        return nameLen > 0 && 9L + (long)nameLen * 2L + 12L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long pos = 8;
        var rawEntries = new List<(string Name, long RelOff, long Size, byte Key)>(Math.Min(count, 4096));
        byte[] nameBuf = new byte[510];
        byte[] metaBuf = new byte[12];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 1, s.Length);
            byte nameLen = s.ReadUInt8(pos++);
            Require(nameLen > 0, "Empty Leaf AR2 entry name.");
            int byteLen = nameLen * 2;
            Size(pos + byteLen + 12L - 8L, c.Limits.MaxIndexBytes);
            Bounds(pos, byteLen + 12L, s.Length);
            s.ReadExactlyAt(pos, nameBuf.AsSpan(0, byteLen));
            for (int j = 0; j < byteLen; j += 2)
                nameBuf[j] ^= nameLen;
            string entryName = Encoding.Unicode.GetString(nameBuf, 0, byteLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Leaf AR2 entry path.");
            pos += byteLen;
            s.ReadExactlyAt(pos, metaBuf);
            rawEntries.Add((safeName, U32(metaBuf, 0), U32(metaBuf, 4), metaBuf[8]));
            pos += 12;
        }
        long baseOff = pos;
        foreach (var e in rawEntries)
        {
            long absOff = checked(baseOff + e.RelOff);
            Bounds(absOff, e.Size, s.Length);
            byte keyPos = e.Key;
            yield return new(e.Name, absOff, e.Size, e.Size,
                OpenSource: _ => new Wave6Batch4Helper.XorBinarySource(
                    s.Slice(absOff, e.Size), DefaultKey, Wave6Batch4Helper.XorMode.Offset256, keyPos));
        }
    }
}

// Leaf LEAFPACK (ref ArcFormats/Leaf/ArcLEAF.cs, Wave6Schemes "PAK/LEAF")
public sealed class LeafPackArchiveFormat()
    : ClassicArchive("archive.leaf.pak", "Leaf LEAFPACK", "Leaf", ".pak")
{
    private static readonly byte[] DefaultKey =
        [0x71, 0x48, 0x6A, 0x55, 0x9F, 0x13, 0x58, 0xF7, 0xD1, 0x7C, 0x3E];

    private static readonly Wave6Schemes.SchemeCache<List<byte[]>> BuiltInKeys = Wave6Schemes.CreateCache(LoadKeys);

    private static List<byte[]> LoadKeys()
    {
        var keys = new List<byte[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement el in Wave6Schemes.GetObjectValues("PAK/LEAF", "KnownSchemes"))
        {
            byte[]? key = Wave6Schemes.DecodeBase64(el);
            if (key is { Length: > 0 } && seen.Add(Convert.ToHexString(key)))
                keys.Add(key);
        }
        if (seen.Add(Convert.ToHexString(DefaultKey)))
            keys.Add(DefaultKey);
        return keys;
    }

    private static void SubtractKey(byte[] data, byte[] key)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = unchecked((byte)(data[i] - key[i % key.Length]));
    }

    private static bool TryParseEmbedded(IBinarySource s, ResourceLimits l, out List<(string Name, long Off, long Size)> entries, out byte[] key)
    {
        entries = [];
        key = [];
        long size = s.Length;
        if (size < 0x1C) return false;
        int keyLen = s.ReadUInt8(size - 1);
        int count = s.ReadInt16LE(size - 3);
        if (keyLen <= 0 || count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x18;
        long indexOffset = size - 3 - indexSize;
        long keyEnd = 8L + keyLen;
        if (indexSize > l.MaxIndexBytes || indexOffset < keyEnd) return false;

        byte[] candidateKey = Bytes(s, 8, keyLen, 255);
        byte[] index = Bytes(s, indexOffset, indexSize, l.MaxIndexBytes);
        SubtractKey(index, candidateKey);

        var list = new List<(string, long, long)>(count);
        long prevEnd = keyEnd;
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(index.AsSpan(p, 8))) return false;
            string baseName = Wave6Batch4Helper.ReadCString(index, p, 8).TrimEnd();
            string ext = Wave6Batch4Helper.ReadCString(index, p + 8, 3).TrimEnd();
            string fullName = string.IsNullOrWhiteSpace(ext) ? baseName : Path.ChangeExtension(baseName, ext);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(fullName, out string safeName)) return false;

            uint off = U32(index, p + 0x0C);
            uint entrySize = U32(index, p + 0x10);
            uint end = U32(index, p + 0x14);
            if (off < prevEnd || (long)off + entrySize != end || end > indexOffset) return false;
            prevEnd = end;
            list.Add((safeName, off, entrySize));
        }
        if (list.Count == 0) return false;
        entries = list;
        key = candidateKey;
        return true;
    }

    private static bool TryParseClassicWithKey(byte[] rawIndex, int count, long dataEnd, byte[] candidateKey, out List<(string Name, long Off, long Size)> entries)
    {
        entries = [];
        byte[] index = (byte[])rawIndex.Clone();
        SubtractKey(index, candidateKey);

        var list = new List<(string, long, long)>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(index.AsSpan(p, 8))) return false;
            string baseName = Wave6Batch4Helper.ReadCString(index, p, 8).TrimEnd();
            string ext = Wave6Batch4Helper.ReadCString(index, p + 8, 3).TrimEnd();
            if (ext.Length > 0 && !Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(index.AsSpan(p + 8, 3))) return false;
            string fullName = string.IsNullOrWhiteSpace(ext) ? baseName : Path.ChangeExtension(baseName, ext);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(fullName, out string safeName)) return false;

            long off = U32(index, p + 0x0C);
            long entrySize = U32(index, p + 0x10);
            if (off < 10 || checked(off + entrySize) > dataEnd) return false;
            list.Add((safeName, off, entrySize));
        }
        if (list.Count == 0) return false;
        entries = list;
        return true;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LEAFPACK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 10 || !Magic(s, "LEAFPACK"u8)) return false;
        if (TryParseEmbedded(s, l, out _, out _)) return true;
        int count = s.ReadInt16LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x18;
        return indexSize <= l.MaxIndexBytes && indexSize + 10 <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (TryParseEmbedded(s, c.Limits, out var embEntries, out byte[] embKey))
        {
            foreach (var e in embEntries)
            {
                long off = e.Off, sz = e.Size;
                byte[] k = embKey;
                yield return new(e.Name, off, sz, sz, ctx =>
                {
                    byte[] data = Bytes(s, off, sz, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    SubtractKey(data, k);
                    return data;
                });
            }
            yield break;
        }

        int count = Size(s.ReadInt16LE(8), c.Limits.MaxEntryCount);
        long indexSize = Size((long)count * 0x18, c.Limits.MaxIndexBytes);
        long dataEnd = s.Length - indexSize;
        Require(dataEnd >= 10, "Invalid Leaf LEAFPACK index.");
        byte[] rawIndex = Bytes(s, dataEnd, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);

        List<(string Name, long Off, long Size)>? entries = null;
        byte[]? resolvedKey = null;
        string? callerKeyText = Key(c, "leaf_key");
        if (callerKeyText is not null)
        {
            Require(Wave6Batch4Helper.TryParseHexBytes(callerKeyText, out byte[] callerKey), "Invalid leaf_key (expected hex bytes).");
            if (TryParseClassicWithKey(rawIndex, count, dataEnd, callerKey, out var parsed))
            {
                entries = parsed;
                resolvedKey = callerKey;
            }
            else
            {
                throw Protected(false, "leaf_key");
            }
        }
        else
        {
            foreach (byte[] candidate in BuiltInKeys.Value)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                if (TryParseClassicWithKey(rawIndex, count, dataEnd, candidate, out var parsed))
                {
                    entries = parsed;
                    resolvedKey = candidate;
                    break;
                }
            }
            if (entries is null || resolvedKey is null)
                throw Protected(true, "leaf_key");
        }

        foreach (var e in entries)
        {
            long off = e.Off, sz = e.Size;
            byte[] k = resolvedKey;
            yield return new(e.Name, off, sz, sz, ctx =>
            {
                byte[] data = Bytes(s, off, sz, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                SubtractKey(data, k);
                return data;
            });
        }
    }
}

// Leaf SDAT (ref ArcFormats/Leaf/ArcSDAT.cs)
public sealed class LeafSdatArchiveFormat()
    : ClassicArchive("archive.leaf.sdat", "Leaf SDAT", "Leaf", ".sdat", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("Filename "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x14 || !Magic(s, "Filename    "u8)) return false;
        long fnSize = s.ReadUInt32LE(0x0C);
        if (fnSize < 0x16 || fnSize > l.MaxIndexBytes || fnSize >= s.Length) return false;
        long packStart = (fnSize + 7L) & ~7L;
        if (packStart + 0x14 > s.Length || !Magic(s, "Pack        "u8, packStart)) return false;
        long firstNameOff = 0x10L + s.ReadUInt32LE(0x10);
        if (firstNameOff <= 0x10 || firstNameOff >= fnSize || ((firstNameOff - 0x10) & 3) != 0) return false;
        long fnCount = (firstNameOff - 0x10) / 4;
        long packCount = s.ReadUInt32LE(packStart + 0x10);
        return fnCount > 0 && fnCount == packCount && fnCount <= l.MaxEntryCount &&
               checked(packStart + 0x14L + packCount * 8L) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int fnSize = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxIndexBytes);
        byte[] fnBuf = Bytes(s, 0, fnSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        long firstNameOff = 0x10L + U32(fnBuf, 0x10);
        Require(firstNameOff > 0x10 && firstNameOff < fnSize && ((firstNameOff - 0x10) & 3) == 0, "Invalid SDAT filename section.");
        int count = Size((firstNameOff - 0x10) / 4, c.Limits.MaxEntryCount);

        long packStart = (fnSize + 7L) & ~7L;
        Require(packStart + 0x14L <= s.Length && Magic(s, "Pack        "u8, packStart), "Missing SDAT Pack section.");
        Require(s.ReadUInt32LE(packStart + 0x10) == count, "Mismatched SDAT entry count.");
        long packTableBytes = Size((long)count * 8L, checked(c.Limits.MaxIndexBytes - fnSize));
        byte[] packBuf = Bytes(s, packStart + 0x14, packTableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            long nameOff = 0x10L + U32(fnBuf, 0x10 + i * 4);
            Require(nameOff >= firstNameOff && nameOff < fnSize, "Invalid SDAT filename offset.");
            int end = Array.IndexOf<byte>(fnBuf, 0, (int)nameOff, fnSize - (int)nameOff);
            int nameLen = end < 0 ? fnSize - (int)nameOff : end - (int)nameOff;
            string entryName = Utf8.GetString(fnBuf, (int)nameOff, nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid SDAT entry path.");
            long off = U32(packBuf, i * 8);
            long size = U32(packBuf, i * 8 + 4);
            Bounds(off, size, s.Length);
            yield return new(safeName, off, size);
        }
    }
}

// Leaf TEX (ref ArcFormats/Leaf/ArcTEX.cs)
public sealed class LeafTexArchiveFormat()
    : ClassicArchive("archive.leaf.tex", "Leaf TEX", "Leaf", ".tex")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("TEX PACK0.02"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x48 || l.MaxProbeBytes < 0x10 || !Magic(s, "TEX PACK0.02"u8)) return false;
        int count = s.ReadInt32LE(12);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x28;
        if (indexBytes > l.MaxIndexBytes || 0x20L + indexBytes > s.Length) return false;
        byte[] first = Bytes(s, 0x20, 0x28, 0x28);
        if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(first.AsSpan(0, 0x20))) return false;
        long off = 0x20L + indexBytes + U32(first, 0x20);
        long size = U32(first, 0x24);
        return checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(12), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x28, c.Limits.MaxIndexBytes);
        long baseOff = 0x20L + indexBytes;
        byte[] table = Bytes(s, 0x20, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x28;
            string entryName = Wave6Batch4Helper.ReadCString(table, p, 0x20);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Leaf TEX entry name.");
            long off = checked(baseOff + U32(table, p + 0x20));
            long size = U32(table, p + 0x24);
            Bounds(off, size, s.Length);
            yield return new(safeName, off, size);
        }
    }
}
