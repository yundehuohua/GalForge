// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Numerics;

namespace GalForge.Engines.Classic;

// CMVS CPZ1
public sealed class CmvsCpz1ArchiveFormat() : ClassicArchive("archive.cmvs.cpz1", "CMVS CPZ1", "CMVS / Purple Software", ".cpz")
{
    private static readonly byte[] DefaultKey =
    [
        0x92, 0xCD, 0x97, 0x90, 0x8C, 0xD7, 0x8C, 0xD5, 0x8B, 0x4B, 0x93, 0xFA, 0x9A, 0xD7, 0x8C, 0xBF,
        0x8C, 0xC9, 0x8C, 0xEB, 0x8D, 0x69, 0x8D, 0x8B, 0x8C, 0xD2, 0x8C, 0xD6, 0x8B, 0x6D, 0x8C, 0xE3,
        0x8C, 0xFB, 0x8C, 0xD0, 0x8C, 0xC8, 0x8C, 0xF0, 0x8B, 0xFE, 0x8C, 0xAA, 0x8C, 0xF4, 0x8B, 0x4B,
        0x9C, 0x58, 0x8C, 0xD3, 0x96, 0xC8, 0x8C, 0xCB, 0x8C, 0xCE, 0x8C, 0xF3, 0x8C, 0xD6, 0x8B, 0x52
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CPZ1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 12 || !Magic(s, "CPZ1"u8)) return false;
        int count = s.ReadInt32LE(4);
        long indexSize = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && indexSize >= 0x1C && 0x10L + indexSize <= s.Length;
    }

    private static void Decrypt(byte[] data)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = unchecked((byte)((data[i] ^ DefaultKey[i & 0x3F]) - 0x6C));
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(8), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes);
        Decrypt(index);
        long baseOff = 0x10L + indexSize;
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 0x19 <= index.Length, "Truncated CPZ1 index.");
            int entrySize = I32(index, p);
            Require(entrySize > 0x18 && p + entrySize <= index.Length, "Invalid CPZ1 entry size.");
            long size = U32(index, p + 4);
            long off = checked(baseOff + U32(index, p + 8));
            Bounds(off, size, s.Length);
            string entryName = NameLenient(index.AsSpan(p + 0x18, entrySize - 0x18));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid CPZ1 entry name.");
            long capturedOff = off, capturedSize = size;
            yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
            {
                byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data);
                return data.Length >= 0x30 && data.AsSpan(0, 4).SequenceEqual("PSS0"u8)
                    ? CmvsCpzArchiveFormat.UnpackPss0Lzss(data, ctx.Limits.MaxMemoryCacheBytes)
                    : data;
            });
            p += entrySize;
        }
    }
}

// CMVS CPZ2
public sealed class CmvsCpz2ArchiveFormat() : ClassicArchive("archive.cmvs.cpz2", "CMVS CPZ2", "CMVS / Purple Software", ".cpz")
{
    private static readonly uint[] EncryptionTable =
    [
        0x3A68CDBFu, 0xD3C3A711u, 0x8414876Eu, 0x657BEFDBu, 0xCDD7C125u, 0x09328580u, 0x288FFEDDu, 0x99EBF13Au,
        0x5A471F95u, 0x1EA3F4F1u, 0xF4FF524Eu, 0xD358E8A9u, 0xC5B71015u, 0xA913046Fu, 0x2D6FD2BDu, 0x68C8BE19u
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CPZ2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x14 || !Magic(s, "CPZ2"u8)) return false;
        int count = (int)(s.ReadUInt32LE(4) ^ 0xE47C59F3u);
        long indexSize = s.ReadUInt32LE(8) ^ 0x3F71DE2Au;
        return count > 0 && count <= l.MaxEntryCount && indexSize >= 0x1C && 0x14L + indexSize <= s.Length;
    }

    private static void Decrypt(byte[] data, uint key)
    {
        int shift = 5;
        uint k = key;
        for (int i = 0; i < 8; i++)
        {
            shift ^= (int)(k & 0xF);
            k >>= 4;
        }
        shift += 8;
        int tp = 0;
        int pos = 0;
        for (int words = data.Length >> 2; words > 0; words--, pos += 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            uint t = unchecked((v ^ (EncryptionTable[tp++ & 0xF] + key)) - 0x15C3E7u);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), BitOperations.RotateRight(t, shift));
        }
        int byteShift = 0;
        for (int rem = data.Length & 3; rem > 0; rem--, pos++)
        {
            data[pos] = unchecked((byte)((data[pos] ^ ((EncryptionTable[tp++ & 0xF] + key) >> byteShift)) + 0x37));
            byteShift += 4;
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size((int)(s.ReadUInt32LE(4) ^ 0xE47C59F3u), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(8) ^ 0x3F71DE2Au, c.Limits.MaxIndexBytes);
        uint key = s.ReadUInt32LE(0x10) ^ 0x40DE832Cu;
        byte[] index = Bytes(s, 0x14, indexSize, c.Limits.MaxIndexBytes);
        Decrypt(index, key);
        long baseOff = 0x14L + indexSize;
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 0x19 <= index.Length, "Truncated CPZ2 index.");
            int entrySize = I32(index, p);
            Require(entrySize > 0x18 && p + entrySize <= index.Length, "Invalid CPZ2 entry size.");
            long size = U32(index, p + 4);
            long off = checked(baseOff + U32(index, p + 8));
            uint entryKey = U32(index, p + 0x14) ^ 0x796C3AFDu;
            Bounds(off, size, s.Length);
            string entryName = NameLenient(index.AsSpan(p + 0x18, entrySize - 0x18));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid CPZ2 entry name.");
            long capturedOff = off, capturedSize = size;
            yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
            {
                byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data, entryKey);
                return data.Length >= 0x30 && data.AsSpan(0, 4).SequenceEqual("PSS0"u8)
                    ? CmvsCpzArchiveFormat.UnpackPss0Lzss(data, ctx.Limits.MaxMemoryCacheBytes)
                    : data;
            });
            p += entrySize;
        }
    }
}

// CMVS CPZ3
public sealed class CmvsCpz3ArchiveFormat() : ClassicArchive("archive.cmvs.cpz3", "CMVS CPZ3", "CMVS / Purple Software", ".cpz")
{
    private static readonly uint[] EncryptionTable =
    [
        0x4D0D4A5Eu, 0xB3ABF3E1u, 0x3C37336Du, 0x86C3F5F3u, 0x7D4F9B89u, 0x58D7DE11u, 0x6367778Du, 0xA5F34629u,
        0x067FA4B5u, 0xED0AE742u, 0xB19450CCu, 0xE7204A5Au, 0xD9AF04F5u, 0x5D3B687Fu, 0xC1C7A6FDu, 0xFC502289u
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CPZ3"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x14 || !Magic(s, "CPZ3"u8)) return false;
        int count = (int)(s.ReadUInt32LE(4) ^ 0x5E9C4F37u);
        long indexSize = s.ReadUInt32LE(8) ^ 0xF32AED17u;
        return count > 0 && count <= l.MaxEntryCount && indexSize >= 0x1C && 0x14L + indexSize <= s.Length;
    }

    private static void Decrypt(byte[] data, uint key)
    {
        int shift = 0;
        uint k = key;
        for (int i = 0; i < 8; i++)
        {
            shift ^= (int)(k & 0xF);
            k >>= 4;
        }
        shift ^= 0xD;
        shift += 8;
        int tp = 3;
        int pos = 0;
        for (int words = data.Length >> 2; words > 0; words--, pos += 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            uint t = unchecked((v ^ (EncryptionTable[tp++ & 0xF] + key)) + 0x6E58A5C2u);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), BitOperations.RotateLeft(t, shift));
        }
        for (int rem = data.Length & 3; rem > 0; rem--, pos++)
            data[pos] = unchecked((byte)((data[pos] ^ ((EncryptionTable[tp++ & 0xF] + key) >> (rem * 4))) + 0x52));
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size((int)(s.ReadUInt32LE(4) ^ 0x5E9C4F37u), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(8) ^ 0xF32AED17u, c.Limits.MaxIndexBytes);
        uint key = s.ReadUInt32LE(0x10) ^ 0xA62978E4u;
        byte[] index = Bytes(s, 0x14, indexSize, c.Limits.MaxIndexBytes);
        Decrypt(index, key);
        long baseOff = 0x14L + indexSize;
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 0x19 <= index.Length, "Truncated CPZ3 index.");
            int entrySize = I32(index, p);
            Require(entrySize > 0x18 && p + entrySize <= index.Length, "Invalid CPZ3 entry size.");
            long size = U32(index, p + 4);
            long off = checked(baseOff + U32(index, p + 8));
            uint entryKey = U32(index, p + 0x14) ^ 0xC7F5DA63u;
            Bounds(off, size, s.Length);
            string entryName = NameLenient(index.AsSpan(p + 0x18, entrySize - 0x18));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid CPZ3 entry name.");
            long capturedOff = off, capturedSize = size;
            yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
            {
                byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data, entryKey);
                if (data.Length > 0x30 && data.AsSpan(0, 4).SequenceEqual("PS2A"u8))
                    return CmvsCpzArchiveFormat.UnpackPs2(data, ctx.Limits.MaxMemoryCacheBytes);
                if (data.Length > 0x40 && data.AsSpan(0, 4).SequenceEqual("PB3B"u8))
                    CmvsCpzArchiveFormat.DecryptPb3(data);
                return data;
            });
            p += entrySize;
        }
    }
}
