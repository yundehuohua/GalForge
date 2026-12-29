// Format references (MIT): GARbro / GARbro-Mod ArcFormats for Silky's AI6WIN/AWF, SoftPal PAC v1,
// Interheart FPK 2.00, Palette FilePack, Nitroplus NPP, MAGI PAK, NSystem FJSYS, Noesis IGA,
// Astronauts GXP, NEKO WORKs EXFS, LightVN MCDAT/VNDAT, Suika ARC, MOONSTONE PAK,
// NekoNovel NKPACK, and MangaGamer SHA/MGPK.
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

// 21. Silky's AI6WIN
public sealed class SilkysAi6WinArchiveFormat() : ClassicArchive("archive.silkys.ai6win", "Silky's AI6WIN", "Silky's", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 4 + 0x110 || l.MaxProbeBytes < 0x114) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x110;
        if (4 + indexSize > s.Length || indexSize > l.MaxIndexBytes) return false;
        byte[] first = Bytes(s, 4, 0x110, 0x110);
        if (!TryDecryptName(first.AsSpan(0, 0x104), out _)) return false;
        uint packed = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(0x104, 4));
        uint unpacked = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(0x108, 4));
        uint off = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(0x10C, 4));
        return off >= 4 + indexSize && (long)off + packed <= s.Length && unpacked <= l.MaxExtractionBytes;
    }

    private static bool TryDecryptName(ReadOnlySpan<byte> raw, out string entryName)
    {
        entryName = string.Empty;
        int len = raw.IndexOf((byte)0);
        if (len == 0) return false;
        if (len < 0) len = raw.Length;
        byte[] buf = raw[..len].ToArray();
        byte key = unchecked((byte)(len + 1));
        for (int j = 0; j < len; j++)
        {
            buf[j] = unchecked((byte)(buf[j] - key--));
            if (buf[j] < 0x20 || buf[j] == 0x7F) return false;
        }
        entryName = NameLenient(buf);
        return Wave5Shared.IsCleanRelativeName(entryName);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long indexSize = checked((long)count * 0x110);
        byte[] table = Bytes(s, 4, indexSize, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x110;
            Require(TryDecryptName(table.AsSpan(p, 0x104), out string entryName), "Invalid AI6WIN entry name.");
            long packed = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 0x104, 4));
            long unpacked = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 0x108, 4));
            long off = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 0x10C, 4));
            Require(off >= 4 + indexSize, "AI6WIN entry overlaps index.");
            Bounds(off, packed, s.Length);
            if (packed != unpacked)
            {
                long capturedOff = off, capturedPacked = packed, capturedUnpacked = unpacked;
                yield return new(entryName, capturedOff, capturedPacked, capturedUnpacked, ctx =>
                {
                    byte[] raw = Bytes(s, capturedOff, capturedPacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return ClassicWave4Helper.UnpackLzss(raw, (int)capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, off, packed);
            }
        }
    }
}

// 22. Silky's AWF
public sealed class SilkysAwfArchiveFormat() : ClassicArchive("archive.silkys.awf", "Silky's AWF", "Silky's", ".awf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 4 + 0x34 || l.MaxProbeBytes < 0x38) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x34;
        if (4 + indexSize > s.Length || indexSize > l.MaxIndexBytes) return false;
        long off = s.ReadUInt32LE(4 + 0x20), size = s.ReadUInt32LE(4 + 0x24);
        return off >= 4 + indexSize && off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long indexSize = checked((long)count * 0x34);
        byte[] table = Bytes(s, 4, indexSize, c.Limits.MaxIndexBytes);
        bool isMp3 = string.Equals(Path.GetFileName(name), "voice.awf", StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x34;
            string entryName = NameLenient(table.AsSpan(p, 0x20));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid AWF entry name.");
            long off = U32(table, p + 0x20), size = U32(table, p + 0x24);
            Bounds(off, size, s.Length);
            if (isMp3)
            {
                yield return new(Path.ChangeExtension(entryName, ".mp3"), off, size);
            }
            else
            {
                long capturedOff = off, capturedSize = size;
                yield return new(entryName, capturedOff, capturedSize, checked(44 + capturedSize), ctx =>
                {
                    int pcmLen = Size(capturedSize, ctx.Limits.MaxMemoryCacheBytes - 44);
                    byte[] wav = new byte[44 + pcmLen];
                    ClassicWavHelper.WritePcm16WavHeader(wav, 22050, 2, pcmLen);
                    s.ReadExactlyAt(capturedOff, wav.AsSpan(44, pcmLen));
                    return wav;
                });
            }
        }
    }
}

// 23. SoftPal PAC v1
public sealed class SoftPalPacV1ArchiveFormat() : ClassicArchive("archive.softpal.pac1", "SoftPal PAC v1", "SoftPal", ".pac")
{
    private const int IndexOffset = 0x3FE;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < IndexOffset + 24 || l.MaxProbeBytes < IndexOffset + 40) return false;
        return TryDetectNameLength(s, l, out _, out _);
    }

    private static bool TryDetectNameLength(IBinarySource s, ResourceLimits l, out int count, out int nameLen)
    {
        count = 0;
        nameLen = 0;
        int c = s.ReadInt32LE(0);
        if (c <= 0 || c > l.MaxEntryCount) return false;
        foreach (int candidateLen in (ReadOnlySpan<int>)[0x20, 0x10])
        {
            long tableSize = (long)c * (candidateLen + 8);
            long firstOffPos = IndexOffset + candidateLen + 4;
            if (firstOffPos + 4 > s.Length || tableSize > l.MaxIndexBytes) continue;
            long expectedFirst = IndexOffset + tableSize;
            if (expectedFirst < s.Length && s.ReadUInt32LE(firstOffPos) == expectedFirst)
            {
                count = c;
                nameLen = candidateLen;
                return true;
            }
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryDetectNameLength(s, c.Limits, out int count, out int nameLen), "Invalid SoftPal PAC v1 header.");
        int stride = nameLen + 8;
        byte[] table = Bytes(s, IndexOffset, (long)count * stride, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * stride;
            string entryName = NameLenient(table.AsSpan(p, nameLen));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid SoftPal PAC v1 entry name.");
            long size = U32(table, p + nameLen);
            long off = U32(table, p + nameLen + 4);
            Bounds(off, size, s.Length);
            if (SoftPalPacArchiveFormat.ShouldDecryptScript(entryName, size, s, off))
            {
                yield return new(entryName, off, size, size, ctx =>
                    SoftPalPacArchiveFormat.DecryptSoftpalScript(
                        Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken)));
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

// 24. Interheart FPK 2.00
public sealed class InterheartFpk2ArchiveFormat() : ClassicArchive("archive.interheart.fpk2", "Interheart FPK 2.00", "Interheart / CandySoft", ".fpk")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x20 || !Magic(s, "FPK 2.00"u8)) return false;
        int count = s.ReadInt32LE(0x1C);
        return count > 0 && count <= l.MaxEntryCount && 0x20L + (long)count * 0x20L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x1C), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0x20, (long)count * 0x20, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = NameLenient(table.AsSpan(p + 8, 0x18));
            if (entryName.StartsWith('/')) continue;
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FPK 2.00 entry name.");
            long off = U32(table, p), size = U32(table, p + 4);
            Bounds(off, size, s.Length);
            if (size >= 8 && Magic(s, "ZLC2"u8, off))
            {
                long unpacked = s.ReadUInt32LE(off + 4);
                long capturedOff = off, capturedSize = size;
                yield return new(entryName, capturedOff, capturedSize, unpacked, ctx =>
                    InterheartFpkArchiveFormat.DecompressZlc2(s, capturedOff, capturedSize, ctx.Limits, ctx.CancellationToken));
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

// 25. Palette FilePack
public sealed class PaletteFilePackArchiveFormat() : ClassicArchive("archive.palette.filepack", "Palette FilePack", "Palette", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x34 || l.MaxProbeBytes < 12 || !Magic(s, "FilePack"u8)) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && 0xCL + (long)count * 0x28L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0xC, (long)count * 0x28, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x28;
            byte[] nameBuf = table.AsSpan(p, 0x20).ToArray();
            for (int j = 0; j < nameBuf.Length; j++) nameBuf[j] ^= 0xFF;
            string entryName = NameLenient(nameBuf);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FilePack entry name.");
            long size = U32(table, p + 0x20), off = U32(table, p + 0x24);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// 26. Nitro+ NPP
public sealed class NitroPlusNppArchiveFormat() : ClassicArchive("archive.nitroplus.npp", "Nitro+ NPP", "Nitroplus", ".npp")
{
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

// 27. MAGI / Nitro+ unencrypted PAK (v3/v4)
public sealed class MagiPakArchiveFormat() : ClassicArchive("archive.magi.pak", "MAGI / Nitro+ PAK", "Nitroplus", ".pak")
{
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

// 28. NSystem FJSYS
public sealed class NSystemFjsysArchiveFormat() : ClassicArchive("archive.nsystem.fjsys", "NSystem FJSYS", "NSystem", ".bin", ".dat", ".fjsys")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x64 || l.MaxProbeBytes < 0x14 || !Magic(s, "FJSYS"u8)) return false;
        long namesSize = s.ReadUInt32LE(0xC);
        int count = s.ReadInt32LE(0x10);
        return count > 0 && count <= l.MaxEntryCount &&
               namesSize <= l.MaxIndexBytes &&
               0x54L + (long)count * 0x10L + namesSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int namesSize = Size(s.ReadUInt32LE(0xC), c.Limits.MaxIndexBytes);
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        long tableSize = checked((long)count * 0x10);
        byte[] table = Bytes(s, 0x54, tableSize, c.Limits.MaxIndexBytes);
        byte[] names = Bytes(s, 0x54 + tableSize, namesSize, c.Limits.MaxIndexBytes);
        string? password = Key(c, "fjsys_password");
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x10;
            int nameOff = I32(table, p);
            Require(nameOff >= 0 && nameOff < names.Length, "Invalid FJSYS name offset.");
            string entryName = NameLenient(names.AsSpan(nameOff));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FJSYS entry name.");
            long size = U32(table, p + 4);
            long off = Wave2.I64(table, p + 8);
            Bounds(off, size, s.Length);
            bool isEncryptedMsd = entryName.EndsWith(".msd", StringComparison.OrdinalIgnoreCase) &&
                                  size >= 16 && !Magic(s, "MSCENARIO FILE  "u8, off);
            if (isEncryptedMsd)
            {
                if (string.IsNullOrEmpty(password))
                {
                    yield return new(entryName, off, size,
                        UnavailableReason: "Encrypted FJSYS .msd script requires caller-supplied fjsys_password.");
                }
                else
                {
                    string capturedPwd = password;
                    long capturedOff = off, capturedSize = size;
                    yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
                    {
                        byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        DecryptMsd(data, capturedPwd, ctx.CancellationToken);
                        return data;
                    });
                }
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }

    private static void DecryptMsd(byte[] data, string password, CancellationToken ct)
    {
        for (int block = 0, pos = 0; pos < data.Length; block++, pos += 32)
        {
            if ((block & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            byte[] keyBytes = Sjis.GetBytes(password + block.ToString(System.Globalization.CultureInfo.InvariantCulture));
            byte[] hash = MD5.HashData(keyBytes);
            string hex = Convert.ToHexStringLower(hash);
            int take = Math.Min(hex.Length, data.Length - pos);
            for (int k = 0; k < take; k++)
                data[pos + k] ^= (byte)hex[k];
        }
    }
}

// 29. Noesis IGA0
public sealed class NoesisIgaArchiveFormat() : ClassicArchive("archive.noesis.iga", "Noesis IGA", "Noesis", ".iga")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length >= 0x18 && l.MaxProbeBytes >= 4 && Magic(s, "IGA0"u8);

    private static uint ReadPackedUInt(IBinarySource s, ref long pos)
    {
        uint val = 0;
        for (int i = 0; i < 5; i++)
        {
            Require(pos < s.Length, "Truncated IGA0 packed integer.");
            byte b = s.ReadUInt8(pos++);
            val = (val << 7) | b;
            if ((val & 1) != 0) return val >> 1;
        }
        throw new InvalidDataException("Oversized IGA0 packed integer.");
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = 0x10;
        uint indexLen = ReadPackedUInt(s, ref pos);
        long endPos = checked(pos + indexLen);
        Require(endPos <= s.Length, "IGA0 index exceeds archive length.");
        var rawEntries = new List<(uint NameOff, uint RelOff, uint Size)>();
        while (pos < endPos)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint nameOff = ReadPackedUInt(s, ref pos);
            uint relOff = ReadPackedUInt(s, ref pos);
            uint size = ReadPackedUInt(s, ref pos);
            rawEntries.Add((nameOff, relOff, size));
            Size(rawEntries.Count, c.Limits.MaxEntryCount);
        }
        uint namesLen = ReadPackedUInt(s, ref pos);
        long dataOff = checked(pos + namesLen);
        Require(dataOff <= s.Length, "IGA0 name table exceeds archive length.");
        for (int i = 0; i < rawEntries.Count; i++)
        {
            var e = rawEntries[i];
            uint nameLen = i + 1 < rawEntries.Count ? rawEntries[i + 1].NameOff - e.NameOff : namesLen - e.NameOff;
            Require(nameLen > 0 && nameLen <= 512, "Invalid IGA0 name length.");
            byte[] nameBytes = new byte[nameLen];
            for (int k = 0; k < nameBytes.Length; k++)
                nameBytes[k] = (byte)ReadPackedUInt(s, ref pos);
            string entryName = NameLenient(nameBytes);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid IGA0 entry name.");
            long abs = checked(dataOff + e.RelOff);
            Bounds(abs, e.Size, s.Length);
            byte scriptKey = entryName.EndsWith(".s", StringComparison.OrdinalIgnoreCase) ? (byte)0xFF : (byte)0;
            long capturedAbs = abs, capturedSize = e.Size;
            yield return new(entryName, capturedAbs, capturedSize, capturedSize, ctx =>
            {
                byte[] data = Bytes(s, capturedAbs, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                for (int k = 0; k < data.Length; k++)
                    data[k] ^= unchecked((byte)((k + 2) ^ scriptKey));
                return data;
            });
        }
    }
}

// 30. Astronauts GXP
public sealed class AstronautsGxpArchiveFormat() : ClassicArchive("archive.astronauts.gxp", "Astronauts GXP", "Astronauts", ".gxp")
{
    private static readonly byte[] KnownKey =
    [
        0x40, 0x21, 0x28, 0x38, 0xA6, 0x6E, 0x43, 0xA5, 0x40, 0x21, 0x28, 0x38, 0xA6, 0x43, 0xA5, 0x64,
        0x3E, 0x65, 0x24, 0x20, 0x46, 0x6E, 0x74
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x20 || !Magic(s, "GXP\0"u8)) return false;
        int count = s.ReadInt32LE(0x18);
        return count > 0 && count <= l.MaxEntryCount;
    }

    private static void Decrypt(byte[] data, byte[]? arcNameKey)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte k = unchecked((byte)(i ^ KnownKey[i % KnownKey.Length]));
            if (arcNameKey is { Length: > 0 })
                k ^= arcNameKey[i % arcNameKey.Length];
            data[i] ^= k;
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (TryReadIndex(s, c, null, out var items)) return items;
        byte[] nameKey = Encoding.ASCII.GetBytes(Path.GetFileName(name));
        Require(nameKey.Length > 0 && TryReadIndex(s, c, nameKey, out items), "Invalid GXP index or key.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, OperationContext c, byte[]? arcNameKey, out List<Item> items)
    {
        items = [];
        try
        {
            int count = Size(s.ReadInt32LE(0x18), c.Limits.MaxEntryCount);
            long baseOff = Wave2.I64At(s, 0x28);
            if (baseOff < 0x30 || baseOff > s.Length) return false;
            uint entryKey = KnownKey[0] | ((uint)(1 ^ KnownKey[1]) << 8) | ((uint)(2 ^ KnownKey[2]) << 16) | ((uint)(3 ^ KnownKey[3]) << 24);
            if (arcNameKey is { Length: > 0 })
            {
                uint nameWord = (uint)(arcNameKey[0]
                    | (arcNameKey[1 % arcNameKey.Length] << 8)
                    | (arcNameKey[2 % arcNameKey.Length] << 16)
                    | (arcNameKey[3 % arcNameKey.Length] << 24));
                entryKey ^= nameWord;
            }
            long pos = 0x30;
            for (int i = 0; i < count; i++)
            {
                if (pos + 4 > s.Length) return false;
                uint entryLen = s.ReadUInt32LE(pos) ^ entryKey;
                if (entryLen < 0x20 || entryLen > 0x1000 || pos + entryLen > s.Length) return false;
                byte[] buf = Bytes(s, pos, entryLen, 0x1000);
                Decrypt(buf, arcNameKey);
                int nameByteLen = checked(I32(buf, 0xC) * 2);
                if (nameByteLen <= 0 || 0x20 + nameByteLen > buf.Length) return false;
                string entryName = Wide.GetString(buf, 0x20, nameByteLen);
                if (!Wave5Shared.IsCleanRelativeName(entryName)) return false;
                long off = checked(baseOff + Wave2.I64(buf, 0x18));
                long size = U32(buf, 4);
                if (off < 0 || size < 0 || off + size > s.Length) return false;
                byte[]? capturedKey = arcNameKey;
                items.Add(new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    Decrypt(data, capturedKey);
                    return data;
                }));
                pos += entryLen;
            }
            return items.Count > 0;
        }
        catch (Exception ex) when (BadInput(ex))
        {
            return false;
        }
    }
}

// 31. NEKO WORKs EXFS
public sealed class NekoWorksExfsArchiveFormat() : ClassicArchive("archive.nekoworks.exfs", "NEKO WORKs EXFS", "NEKO WORKs", ".pack", ".pac")
{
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

// 32. LightVN MCDAT
public sealed class LightVnMcdatArchiveFormat() : ClassicArchive("archive.lightvn.mcdat", "LightVN MCDAT", "LightVN", ".mcdat")
{
    internal static readonly byte[] DefaultKey =
        "d6c5fKI3GgBWpZF3Tz6ia3kF0"u8.ToArray();

    internal static void Decrypt(byte[] data, byte[] key, int length)
    {
        if (data.Length == 0 || key.Length == 0) return;
        int decLen = length < 0 ? data.Length : Math.Min(data.Length, length);
        for (int i = 1; i < decLen; i++)
            data[data.Length - i] ^= key[i % key.Length];
        for (int i = 0; i < decLen; i++)
            data[i] ^= key[i % key.Length];
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 2 || s.Length > l.MaxIndexBytes) return false;
        try
        {
            byte[] raw = Bytes(s, 0, Math.Min(s.Length, l.MaxIndexBytes), l.MaxIndexBytes);
            Decrypt(raw, DefaultKey, -1);
            if (raw[0] != (byte)'{' || raw[^1] != (byte)'}') return false;
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch { return false; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] key = ParseKey(Key(c, "lightvn_key")) ?? DefaultKey;
        byte[] raw = Bytes(s, 0, s.Length, c.Limits.MaxIndexBytes, c.CancellationToken);
        Decrypt(raw, key, -1);
        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(raw)
            ?? throw new InvalidDataException("Invalid MCDAT JSON index.");
        Require(map.Count > 0 && map.Count <= c.Limits.MaxEntryCount, "Invalid MCDAT entry count.");
        foreach (var (entryName, relPath) in map)
        {
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid MCDAT entry name.");
            if (c.CompanionResolver is null)
            {
                yield return new(entryName, 0, 0, UnavailableReason: "Companion resolver required for MCDAT external file.");
                continue;
            }
            string capturedRel = relPath;
            byte[] capturedKey = key;
            yield return new(entryName, 0, 0, Decode: ctx =>
            {
                var resolver = ctx.CompanionResolver ?? throw new InvalidDataException("Companion resolver unavailable.");
                var open = resolver.TryOpenCompanionAsync(capturedRel, ctx).GetAwaiter().GetResult();
                if (!open.IsSuccess) throw new FileNotFoundException($"Missing MCDAT companion: {capturedRel}");
                using var companion = open.Value;
                byte[] data = Bytes(companion, 0, companion.Length, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data, capturedKey, 100);
                return data;
            });
        }
    }

    private static byte[]? ParseKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Encoding.UTF8.GetBytes(value.Trim());
    }
}

// 33. LightVN VNDAT (ZIP + head/tail XOR)
public sealed class LightVnVndatArchiveFormat() : ClassicArchive("archive.lightvn.vndat", "LightVN VNDAT", "LightVN", ".vndat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 22 || l.MaxProbeBytes < 4) return false;
        return Magic(s, [0x50, 0x4B, 0x03, 0x04]) || Magic(s, [0x50, 0x4B, 0x05, 0x06]);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] zipBytes = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        using var ms = new MemoryStream(zipBytes, false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        var items = new List<Item>();
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/')) continue;
            Require(!entry.IsEncrypted, "Encrypted VNDAT ZIP entries are unsupported.");
            string entryName = entry.FullName.Replace('\\', '/');
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid VNDAT entry name.");
            long unpacked = entry.Length;
            string capturedFull = entry.FullName;
            items.Add(new(entryName, 0, 0, unpacked, ctx =>
            {
                using var ms2 = new MemoryStream(zipBytes, false);
                using var zip2 = new ZipArchive(ms2, ZipArchiveMode.Read, leaveOpen: false);
                ZipArchiveEntry? target = zip2.GetEntry(capturedFull);
                Require(target is not null, "VNDAT entry missing.");
                using Stream stream = target!.Open();
                int len = Size(target.Length, ctx.Limits.MaxMemoryCacheBytes);
                byte[] data = new byte[len];
                stream.ReadExactly(data);
                LightVnMcdatArchiveFormat.Decrypt(data, LightVnMcdatArchiveFormat.DefaultKey, 100);
                return data;
            }));
            Size(items.Count, c.Limits.MaxEntryCount);
        }
        return items;
    }
}

// 34. Suika ARC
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

// 35. MOONSTONE PAK (DATA$TOP)
public sealed class MoonstonePakArchiveFormat() : ClassicArchive("archive.moonstone.pak", "MOONSTONE PAK", "MOONSTONE", ".pak")
{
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

// 36. NekoNovel NKPACK
public sealed class NekoNovelNkpackArchiveFormat() : ClassicArchive("archive.nekonovel.nkpack", "NekoNovel NKPACK", "NekoNovel", ".nkpack")
{
    private static ReadOnlySpan<byte> HeaderMagic =>
        [0x0F, 0x00, 0x00, 0x00, (byte)'N', (byte)'K', (byte)'N', (byte)'O', (byte)'E', (byte)'V', (byte)'L', (byte)' ',
         (byte)'P', (byte)'A', (byte)'C', (byte)'K', (byte)'A', (byte)'G', (byte)'E'];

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

// 37. MangaGamer SHA_
public sealed class MangaGamerShaArchiveFormat() : ClassicArchive("archive.mangagamer.sha", "MangaGamer SHA", "MangaGamer", ".pac")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x5C || l.MaxProbeBytes < 12 || !Magic(s, "SHA_"u8)) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && 0xCL + (long)count * 0x50L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0xC, (long)count * 0x50, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x50;
            int nameLen = table[p];
            Require(nameLen is > 0 and <= 63, "Invalid SHA entry name length.");
            string entryName = Utf8.GetString(table, p + 1, nameLen);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid SHA entry name.");
            long off = U32(table, p + 0x40), size = U32(table, p + 0x44);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// 38. MangaGamer MGPK (v0 and v1+)
public sealed class MangaGamerMgpkArchiveFormat() : ClassicArchive("archive.mangagamer.mgpk", "MangaGamer MGPK", "MangaGamer", ".pac")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x3C || l.MaxProbeBytes < 12 || !Magic(s, "MGPK"u8)) return false;
        int version = s.ReadInt32LE(4);
        int count = s.ReadInt32LE(8);
        return version >= 0 && count > 0 && count <= l.MaxEntryCount && 0xCL + (long)count * 0x30L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadInt32LE(4);
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0xC, (long)count * 0x30, c.Limits.MaxIndexBytes);
        byte[]? key = ParseKey(Key(c, "mgpk_key"));
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x30;
            string entryName;
            long off, size;
            if (version == 0)
            {
                int nul = Wave5Shared.ReadCStringLength(table, p, 0x20);
                Require(nul > 0, "Invalid MGPK0 entry name.");
                entryName = Utf8.GetString(table, p, nul);
                off = U32(table, p + 0x20);
                size = U32(table, p + 0x2C);
            }
            else
            {
                int nameLen = table[p];
                Require(nameLen is > 0 and <= 31, "Invalid MGPK entry name length.");
                entryName = Utf8.GetString(table, p + 1, nameLen);
                off = U32(table, p + 0x20);
                size = U32(table, p + 0x24);
            }
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid MGPK entry name.");
            Bounds(off, size, s.Length);
            bool isText = entryName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
            bool needsKey = isText || entryName.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            if (key is not null && needsKey)
            {
                byte[] capturedKey = key;
                long capturedOff = off, capturedSize = size;
                yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
                {
                    byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    byte[] rolling = (byte[])capturedKey.Clone();
                    for (int k = 0; k < data.Length; k++)
                    {
                        data[k] ^= rolling[k % rolling.Length];
                        if (version != 0) rolling[k % rolling.Length] = unchecked((byte)(rolling[k % rolling.Length] + 27));
                    }
                    return isText ? UnpackLzf(data, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken) : data;
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }

    private static byte[] UnpackLzf(byte[] input, long maxBytes, CancellationToken ct)
    {
        int src = 0, dst = 0;
        byte[] result = new byte[Math.Min((int)maxBytes, Math.Max(64, input.Length * 2))];
        while (src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int count = input[src++];
            if (count < 32)
            {
                count++;
                Require(src + count <= input.Length, "Truncated LZF literal.");
                EnsureCapacity(ref result, dst + count, maxBytes);
                input.AsSpan(src, count).CopyTo(result.AsSpan(dst, count));
                src += count;
                dst += count;
            }
            else
            {
                int offset = (count & 31) << 8;
                count >>= 5;
                if (count == 7)
                {
                    Require(src < input.Length, "Truncated LZF extended length.");
                    count += input[src++];
                }
                count += 2;
                Require(src < input.Length, "Truncated LZF offset.");
                offset += input[src++] + 1;
                Require(offset <= dst, "Invalid LZF back-reference.");
                EnsureCapacity(ref result, dst + count, maxBytes);
                for (int k = 0; k < count; k++)
                {
                    result[dst] = result[dst - offset];
                    dst++;
                }
            }
        }
        return result[..dst];
    }

    private static void EnsureCapacity(ref byte[] buffer, int needed, long maxBytes)
    {
        Require(needed <= maxBytes, "MGPK LZF output exceeds limit.");
        if (needed <= buffer.Length) return;
        int next = (int)Math.Min(maxBytes, Math.Max((long)buffer.Length * 2, needed));
        Array.Resize(ref buffer, next);
    }

    private static byte[]? ParseKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 2 &&
            (trimmed.Length - 2) % 2 == 0)
        {
            try { return Convert.FromHexString(trimmed[2..]); }
            catch (FormatException) { }
        }
        return Encoding.UTF8.GetBytes(trimmed);
    }
}
