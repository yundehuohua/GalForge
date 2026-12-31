// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.IO.Compression;
using System.Numerics;

namespace GalForge.Engines.Classic;

// Nitro+ NPP
public sealed class NitroPlusNppArchiveFormat() : ClassicArchive("archive.nitroplus.npp", "Nitro+ NPP", "Nitroplus", ".npp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("nitP"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + 0x90 || l.MaxProbeBytes < 8 || !Magic(s, "nitP"u8)) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount && 8L + (long)count * 0x90L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 0x90, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x90;
            long off = U32(table, p), size = U32(table, p + 4), unpacked = U32(table, p + 8);
            bool packed = BinaryPrimitives.ReadInt16LittleEndian(table.AsSpan(p + 12, 2)) != 0;
            string subdir = NameLenient(table.AsSpan(p + 0x10, 0x40)).Trim('\\', '/');
            string leaf = NameLenient(table.AsSpan(p + 0x50, 0x40));
            string entryName = string.IsNullOrEmpty(subdir) ? leaf : $"{subdir}/{leaf}";
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid NPP entry name.");
            Bounds(off, size, s.Length);
            if (packed)
            {
                long capturedOff = off, capturedSize = size, capturedUnpacked = unpacked;
                yield return new(entryName, capturedOff, capturedSize, capturedUnpacked, ctx =>
                {
                    byte[] raw = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return ClassicWave4Helper.UnpackLzss(raw, (int)capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

// MAGI / Nitro+ unencrypted PAK (v3/v4)
public sealed class MagiPakArchiveFormat() : ClassicArchive("archive.magi.pak", "MAGI / Nitro+ PAK", "Nitroplus", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x11A || l.MaxProbeBytes < 0x11A) return false;
        int version = s.ReadInt32LE(0);
        int count = s.ReadInt32LE(4);
        long indexSize = s.ReadUInt32LE(0xC);
        if (version is not (3 or 4) || count <= 0 || count > l.MaxEntryCount) return false;
        if (indexSize < 2 || indexSize > l.MaxIndexBytes || 0x118L + indexSize > s.Length) return false;
        byte cmf = s.ReadUInt8(0x118), flg = s.ReadUInt8(0x119);
        return (cmf & 0x0F) == 8 && ((cmf << 8 | flg) % 31) == 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadInt32LE(0);
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(0xC), c.Limits.MaxIndexBytes);
        long baseOff = 0x118L + indexSize;
        byte[] packedIndex = Bytes(s, 0x118, indexSize, c.Limits.MaxIndexBytes);
        byte[] index = InflateBounded(packedIndex, c.Limits.MaxIndexBytes, c.CancellationToken);

        int p = 0;
        string curDir = string.Empty;
        for (int i = 0; i < count; i++)
        {
            Require(p + 4 <= index.Length, "Truncated MAGI PAK index.");
            int nameLen = I32(index, p);
            p += 4;
            Require(nameLen > 0 && nameLen <= 1024 && p + nameLen <= index.Length, "Invalid MAGI PAK entry name length.");
            string entryName = NameLenient(index.AsSpan(p, nameLen));
            p += nameLen;
            if (version > 3)
            {
                Require(p + 4 <= index.Length, "Truncated MAGI PAK directory flag.");
                bool isDir = I32(index, p) != 0;
                p += 4;
                if (isDir)
                {
                    Require(p + 20 <= index.Length, "Truncated MAGI PAK directory record.");
                    curDir = entryName.Trim('\\', '/');
                    p += 20;
                    continue;
                }
                if (!string.IsNullOrEmpty(curDir))
                    entryName = $"{curDir}/{entryName}";
            }
            Require(p + 20 <= index.Length, "Truncated MAGI PAK entry record.");
            long off = checked(baseOff + U32(index, p));
            long unpacked = U32(index, p + 4);
            bool isPacked = U32(index, p + 12) != 0;
            long packed = U32(index, p + 16);
            p += 20;
            bool usePacked = isPacked && packed != 0;
            long size = usePacked ? packed : unpacked;
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid MAGI PAK entry name.");
            Bounds(off, size, s.Length);
            if (usePacked)
            {
                long capturedOff = off, capturedSize = size, capturedUnpacked = unpacked;
                yield return new(entryName, capturedOff, capturedSize, capturedUnpacked, ctx =>
                    Inflate(Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken),
                        capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true));
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }

    private static byte[] InflateBounded(byte[] packed, long maxBytes, CancellationToken ct)
    {
        using var z = new ZLibStream(new MemoryStream(packed, false), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        byte[] chunk = new byte[16384];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = z.Read(chunk, 0, chunk.Length);
            if (read <= 0) break;
            Require(ms.Length + read <= maxBytes, "Decompressed MAGI PAK index exceeds limit.");
            ms.Write(chunk, 0, read);
        }
        return ms.ToArray();
    }
}

// Nitroplus PAK v2/v3 (ref ArcFormats/NitroPlus/ArcNitro.cs) — STRUCTURAL
public sealed class NitroPlusPakArchiveFormat()
    : ClassicArchive("archive.nitroplus.pak", "Nitro+ PAK", "Nitroplus", ".pak")
{
    private static uint GetKey(ReadOnlySpan<byte> name)
    {
        int key = 0;
        foreach (byte b in name)
            key = unchecked(key * 0x89 + (sbyte)b);
        return unchecked((uint)key);
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x11A || l.MaxProbeBytes < 0x14) return false;
        int version = s.ReadInt32LE(0);
        if (version == 2)
        {
            int count = s.ReadInt32LE(4);
            int unpacked = s.ReadInt32LE(8);
            uint packed = s.ReadUInt32LE(0x0C);
            if (count <= 0 || count > l.MaxEntryCount || unpacked <= 0 || unpacked > l.MaxIndexBytes) return false;
            if (packed < 6 || packed > l.MaxIndexBytes || 0x114L + packed > s.Length) return false;
            return l.MaxProbeBytes < 0x11A || NonColorFileMap.LooksLikeZlibHeader(Bytes(s, 0x114, 6, 6));
        }
        if (version == 3)
        {
            if (l.MaxProbeBytes < 0x11A) return false;
            uint sizeXor = s.ReadUInt32LE(0x104);
            if (sizeXor != 0x64) return false;
            byte[] nameBuf = Bytes(s, 4, 0x100, 0x100);
            int nameLen = 0;
            for (int i = 0; i < nameBuf.Length; i++)
            {
                if (nameBuf[i] == 0) break;
                if (nameBuf[i] is < 0x20 or >= 0x80) return false;
                nameLen++;
            }
            if (nameLen == 0 || nameLen > 0x10) return false;
            uint headerKey = GetKey(nameBuf.AsSpan(0, nameLen));
            uint unpacked = s.ReadUInt32LE(0x108) ^ headerKey;
            int count = unchecked((int)(s.ReadUInt32LE(0x10C) ^ headerKey));
            uint headerSize = s.ReadUInt32LE(0x110) ^ sizeXor;
            if (count <= 0 || count > l.MaxEntryCount || unpacked == 0 || unpacked > l.MaxIndexBytes) return false;
            if (headerSize < 6 || headerSize > l.MaxIndexBytes || 0x114L + headerSize > s.Length) return false;
            return NonColorFileMap.LooksLikeZlibHeader(Bytes(s, 0x114, 6, 6));
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadInt32LE(0);
        if (version == 2) return ReadV2(s, c);
        if (version == 3) return ReadV3(s, c);
        throw new InvalidDataException($"Unsupported Nitro+ PAK version {version}.");
    }

    private static List<Item> ReadV2(IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int unpacked = Size(s.ReadInt32LE(8), c.Limits.MaxIndexBytes);
        uint packed = (uint)Size(s.ReadUInt32LE(0x0C), c.Limits.MaxIndexBytes);
        long baseOff = 0x114L + packed;
        byte[] index = Inflate(Bytes(s, 0x114, packed, c.Limits.MaxIndexBytes, c.CancellationToken), unpacked, c.Limits.MaxIndexBytes, allowTrailingPadding: true);

        var items = new List<Item>(count);
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 4 <= index.Length, "Truncated Nitro+ PAK v2 entry.");
            int nameLen = I32(index, pos);
            pos += 4;
            Require(nameLen > 0 && pos + nameLen + 20 <= index.Length, "Invalid Nitro+ PAK v2 name length.");
            string entryName = Sjis.GetString(index, pos, nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Nitro+ PAK v2 entry name.");
            pos += nameLen;
            long off = checked(baseOff + U32(index, pos));
            long unpSize = U32(index, pos + 4);
            long size = U32(index, pos + 8);
            bool isPacked = I32(index, pos + 12) != 0;
            long pSize = U32(index, pos + 16);
            pos += 20;
            if (isPacked) size = pSize;
            Bounds(off, size, s.Length);
            items.Add(isPacked
                ? new(safeName, off, size, unpSize, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpSize), budget);
                    return Inflate(Bytes(s, off, size, budget, ctx.CancellationToken), unpSize, budget, allowTrailingPadding: true);
                })
                : new(safeName, off, size));
        }
        return items;
    }

    private static List<Item> ReadV3(IBinarySource s, OperationContext c)
    {
        byte[] hdrName = Bytes(s, 4, 0x100, 0x100);
        int hdrNameLen = Array.IndexOf<byte>(hdrName, 0);
        if (hdrNameLen < 0) hdrNameLen = hdrName.Length;
        uint sizeXor = s.ReadUInt32LE(0x104);
        uint headerKey = GetKey(hdrName.AsSpan(0, hdrNameLen));
        int unpacked = Size(s.ReadUInt32LE(0x108) ^ headerKey, c.Limits.MaxIndexBytes);
        int count = Size(unchecked((int)(s.ReadUInt32LE(0x10C) ^ headerKey)), c.Limits.MaxEntryCount);
        uint headerSize = (uint)Size(s.ReadUInt32LE(0x110) ^ sizeXor, c.Limits.MaxIndexBytes);
        long baseOff = 0x114L + headerSize;
        byte[] index = Inflate(Bytes(s, 0x114, headerSize, c.Limits.MaxIndexBytes, c.CancellationToken), unpacked, c.Limits.MaxIndexBytes, allowTrailingPadding: true);

        var items = new List<Item>(count);
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 4 <= index.Length, "Truncated Nitro+ PAK v3 entry.");
            int nameLen = I32(index, pos);
            pos += 4;
            Require(nameLen > 0 && pos + nameLen + 20 <= index.Length, "Invalid Nitro+ PAK v3 name length.");
            uint key = GetKey(index.AsSpan(pos, nameLen));
            string entryName = Sjis.GetString(index, pos, nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Nitro+ PAK v3 entry name.");
            pos += nameLen;
            long off = checked(baseOff + (U32(index, pos) ^ key));
            long unpSize = U32(index, pos + 4) ^ key;
            bool isPacked = (U32(index, pos + 12) ^ key) != 0;
            long pSize = U32(index, pos + 16) ^ key;
            pos += 20;
            long size = isPacked ? pSize : unpSize;
            Bounds(off, size, s.Length);
            if (isPacked)
            {
                items.Add(new(safeName, off, size, unpSize, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpSize), budget);
                    return Inflate(Bytes(s, off, size, budget, ctx.CancellationToken), unpSize, budget, allowTrailingPadding: true);
                }));
            }
            else
            {
                uint entryKey = key;
                items.Add(new(safeName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    int encLen = Math.Min(data.Length, 0x10);
                    uint k = entryKey;
                    for (int j = 0; j < encLen; j++)
                    {
                        data[j] ^= (byte)k;
                        k = BitOperations.RotateRight(k, 8);
                    }
                    return data;
                }));
            }
        }
        return items;
    }
}

// Nitroplus NPA-SG — STRUCTURAL
public sealed class NitroPlusNpaSgArchiveFormat()
    : ClassicArchive("archive.nitroplus.npasg", "Nitro+ NPA-SG", "Nitroplus", ".npa")
{
    private static readonly byte[] KeyBytes =
    [
        (byte)'B' ^ 0xFF, (byte)'U' ^ 0xFF, (byte)'C' ^ 0xFF, (byte)'K' ^ 0xFF,
        (byte)'T' ^ 0xFF, (byte)'I' ^ 0xFF, (byte)'C' ^ 0xFF, (byte)'K' ^ 0xFF
    ];

    private static Encoding GuessEncoding(ReadOnlySpan<byte> raw)
    {
        bool hasZero = false, hasHigh = false;
        foreach (byte b in raw)
        {
            if (b == 0) { hasZero = true; break; }
            if (b > 0x7F) hasHigh = true;
        }
        if (hasZero) return Encoding.Unicode;
        return hasHigh ? Sjis : Encoding.ASCII;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x18 || l.MaxProbeBytes < 8 || Magic(s, "NPA\x01"u8)) return false;
        int indexSize = s.ReadInt32LE(0);
        if (indexSize < 0x14 || 4L + indexSize > s.Length || indexSize > 0xFFFFFF || indexSize > l.MaxIndexBytes) return false;
        byte[] head = Bytes(s, 4, Math.Min(8, indexSize), 8);
        for (int i = 0; i < head.Length; i++) head[i] ^= KeyBytes[i & 7];
        int count = I32(head, 0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int rem = indexSize - 4;
        if (rem / count < 0x11) return false;
        if (head.Length >= 8)
        {
            int firstNameLen = I32(head, 4);
            if (firstNameLen <= 0 || firstNameLen + 0x10 > rem) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int indexSize = Size(s.ReadInt32LE(0), c.Limits.MaxIndexBytes);
        byte[] idx = Bytes(s, 4, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < idx.Length; i++) idx[i] ^= KeyBytes[i & 7];

        int count = Size(I32(idx, 0), c.Limits.MaxEntryCount);
        int rem = idx.Length - 4;
        int pos = 4;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(rem >= 0x10 && pos + 4 <= idx.Length, "Truncated NPA-SG entry.");
            int nameLen = I32(idx, pos);
            Require(nameLen > 0 && nameLen + 0x10 <= rem && pos + 4 + nameLen + 12 <= idx.Length, "Invalid NPA-SG name length.");
            var rawName = idx.AsSpan(pos + 4, nameLen);
            string entryName = GuessEncoding(rawName).GetString(rawName);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid NPA-SG entry name.");
            pos += 4 + nameLen;
            long size = U32(idx, pos);
            long off = Wave2.I64(idx, pos + 4);
            pos += 12;
            rem -= nameLen + 0x10;
            Bounds(off, size, s.Length);
            yield return new(safeName, off, size, size,
                OpenSource: _ => new Wave6Batch4Helper.XorBinarySource(
                    s.Slice(off, size), KeyBytes, Wave6Batch4Helper.XorMode.Repeating));
        }
    }
}
