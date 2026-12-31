// Format references (MIT): GARbro-Mod ArcFormats/CsWare/ArcARC2.cs & ArcPCS.cs (morkt).
using System.Numerics;
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

internal sealed class CsWareArc2Archive()
    : ClassicArchive("archive.csware.arc2", "C's ware ARC2", "CsWare", ".dat", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("arc2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x0C || !Magic(s, "arc2"u8)) return false;
        int count = s.ReadInt32LE(4);
        long indexOff = s.ReadUInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x20L;
        return indexBytes <= l.MaxIndexBytes && indexOff >= 0x0C && indexOff + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long indexOff = s.ReadUInt32LE(8);
        long indexBytes = Size((long)count * 0x20L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, indexOff, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        var names = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x20;
            string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            if (!names.Add(rawName)) continue;
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath),
                "Invalid CsWare ARC2 entry name.");
            long off = U32(table, p + 0x10);
            long size = U32(table, p + 0x14);
            uint key1 = U32(table, p + 0x18);
            uint key2 = U32(table, p + 0x1C);
            Bounds(off, size, s.Length);

            if ((key1 | key2) == 0)
            {
                items.Add(new Item(safePath, off, size, size));
            }
            else
            {
                long capOff = off, capSize = size;
                uint ck1 = key1, ck2 = key2;
                items.Add(new Item(safePath, capOff, capSize, capSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(capSize, max);
                    int aligned = (outLen + 3) & ~3;
                    byte[] data = new byte[aligned];
                    s.ReadExactlyAt(capOff, data.AsSpan(0, outLen));
                    uint k1 = ck1, k2 = ck2;
                    for (int pos = 0; pos < aligned; pos += 4)
                    {
                        if ((pos & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        uint sum = unchecked(k1 + k2);
                        uint val = unchecked(U32(data, pos) - sum);
                        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), val);
                        k1 = k2;
                        k2 = sum;
                    }
                    return aligned == outLen ? data : data.AsSpan(0, outLen).ToArray();
                }));
            }
        }
        return items;
    }
}

internal sealed class CsWarePcsArchive()
    : ClassicArchive("archive.csware.pcs", "C's ware PCS", "CsWare", ".pcs")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PCCS"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10 || !Magic(s, "PCCS"u8)) return false;
        int version = s.ReadUInt16LE(4);
        int count = s.ReadInt32LE(8);
        uint dataOff = s.ReadUInt32LE(12);
        return version is >= 1 and <= 6 &&
               count > 0 && count <= l.MaxEntryCount &&
               dataOff > 0x10 && dataOff <= s.Length &&
               dataOff - 0x10 <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt16LE(4);
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        uint dataOff = s.ReadUInt32LE(12);
        int indexSize = Size(dataOff - 0x10L, c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        if (version == 6)
            index = ShuffleBlocks(index, s.ReadUInt16LE(6));

        var items = new List<Item>(count);
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            if (pos + 4 > index.Length) break;
            if (version > 1)
            {
                int skipLen = I32(index, pos);
                if (skipLen == 0) break;
                Require(skipLen > 0 && skipLen <= indexSize && pos + 5L + skipLen <= index.Length,
                    "Invalid PCS skipped name.");
                pos += 5 + skipLen;
                if (pos + 4 > index.Length) break;
            }
            int nameLen = I32(index, pos);
            if (nameLen == 0) break;
            Require(nameLen > 0 && nameLen <= indexSize && pos + 5L + nameLen <= index.Length,
                "Invalid PCS name length.");
            pos += 5;

            int rawNamePos = pos;
            string rawName = DecryptName(index, pos, nameLen, out byte checksum);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath),
                "Invalid PCS entry path.");
            pos += nameLen;
            Require(pos + 0x10 <= index.Length, "Truncated PCS entry record.");

            uint nameHash = 0;
            if (version >= 4)
            {
                if (version == 6)
                {
                    int hashLen = Math.Max(0, nameLen - 1);
                    byte[] hash = SHA1.HashData(index.AsSpan(rawNamePos, hashLen));
                    nameHash = BinaryPrimitives.ReadUInt32BigEndian(hash);
                }
                int baseC = -1 - checksum;
                for (int j = 0; j < 4; j++)
                {
                    byte k = (byte)((checksum + (17 << j)) & 0x33);
                    index[pos + j] = unchecked((byte)(baseC + k - index[pos + j]));
                    index[pos + j + 4] = unchecked((byte)(baseC + k - index[pos + j + 4]));
                }
            }

            long entOff = checked(dataOff + U32(index, pos));
            long entSize = U32(index, pos + 4);
            Bounds(entOff, entSize, s.Length);
            pos += 0x10;

            if (version >= 4)
            {
                byte capKey = checksum;
                uint capHash = nameHash;
                int capVer = version;
                items.Add(new Item(safePath, entOff, entSize, entSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, entOff, entSize, max, ctx.CancellationToken);
                    int headLen = Math.Min(data.Length, 512);
                    byte[] header = data.AsSpan(0, headLen).ToArray();
                    if (capVer == 6)
                        header = ShuffleBlocks(header, capHash);
                    for (int k = 0; k < header.Length; k++)
                        header[k] = unchecked((byte)(capKey - header[k] - 1));
                    Buffer.BlockCopy(header, 0, data, 0, headLen);
                    return data;
                }));
            }
            else
            {
                items.Add(new Item(safePath, entOff, entSize, entSize));
            }
        }
        Require(items.Count > 0, "Empty PCS archive.");
        return items;
    }

    private static string DecryptName(byte[] buf, int offset, int length, out byte checksum)
    {
        checksum = 0;
        int count = 0;
        for (; count < length; count++)
        {
            if (buf[offset + count] == 0) break;
            byte b = Wave2.RotL8(buf[offset + count], 4);
            buf[offset + count] = b;
            checksum = unchecked((byte)(checksum + b));
        }
        return Sjis.GetString(buf, offset, count);
    }

    private static byte[] ShuffleBlocks(byte[] input, uint key)
    {
        int blockSize = input.Length >> 5;
        byte[] output = new byte[input.Length];
        var mt = new ClassicMt19937(key);
        int usedMask = 0;
        for (int i = 0; i < 32; i++)
        {
            int j = (int)(mt.Rand() & 31);
            while ((usedMask & (1 << j)) != 0)
                j = (j + 1) & 31;
            usedMask |= 1 << j;
            Buffer.BlockCopy(input, j * blockSize, output, i * blockSize, blockSize);
        }
        int shuffled = blockSize << 5;
        if (shuffled < input.Length)
            Buffer.BlockCopy(input, shuffled, output, shuffled, input.Length - shuffled);
        return output;
    }
}
