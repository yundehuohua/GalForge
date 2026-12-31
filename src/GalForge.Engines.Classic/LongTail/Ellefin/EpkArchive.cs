// Format reference (MIT): GARbro-Mod ArcFormats/Ellefin/ArcEPK.cs (morkt).
using System.Numerics;

namespace GalForge.Engines.Classic;

internal sealed class EllefinEpkArchive()
    : ClassicArchive("archive.ellefin.epk", "Ellefin EPK", "Ellefin", ".epk")
{
    private const uint BaseKey1 = 0xA6BD375Eu;
    private const uint BaseKey2 = 0x375D916Bu;
    private const byte ContentXor = 0xD9;
    private const uint RotatePattern = 0x17236351u;

    private readonly record struct EpkHeader(
        bool AlignedOffset,
        bool WholeCrypt,
        bool IsEncrypted,
        bool IndexEncrypted,
        uint ArcKey,
        uint IndexKey,
        long IndexSize);

    private static bool TryReadHeader(string name, IBinarySource s, ResourceLimits l, out EpkHeader header)
    {
        header = default;
        if (s.Length < 12 || l.MaxProbeBytes < 8 || !Magic(s, "EPK"u8))
            return false;
        byte flags = s.ReadUInt8(3);
        if ((flags & 2) == 0)
            return false;

        bool alignedOffset = (flags & 1) != 0;
        bool wholeCrypt = (flags & 4) != 0;
        bool isEncrypted = (flags & 8) != 0;
        bool indexEncrypted = (flags & 0xF0) != 0;

        uint arcKey = BaseKey1;
        uint indexKey = BaseKey2;
        uint rawSize = s.ReadUInt32LE(4);
        if (indexEncrypted)
        {
            string baseName = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name)).ToUpperInvariant();
            byte[] nameBytes;
            try { nameBytes = Sjis.GetBytes(baseName); }
            catch (EncoderFallbackException) { return false; }
            int back = nameBytes.Length - 1;
            for (int i = 0; i < nameBytes.Length; i++)
            {
                arcKey ^= nameBytes[back - i];
                indexKey ^= nameBytes[i];
                arcKey = BitOperations.RotateRight(arcKey, 8);
                indexKey = BitOperations.RotateLeft(indexKey, 8);
            }
            rawSize ^= indexKey;
        }

        long indexSize = alignedOffset ? (long)rawSize << 11 : rawSize;
        if (!indexEncrypted || alignedOffset)
            indexSize -= 8;
        if (indexSize < 4 || indexSize > l.MaxIndexBytes || 8L + indexSize > s.Length)
            return false;

        header = new EpkHeader(alignedOffset, wholeCrypt, isEncrypted, indexEncrypted, arcKey, indexKey, indexSize);
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!TryReadHeader(name, s, l, out var hdr))
            return false;
        if (l.MaxProbeBytes >= 12)
        {
            uint countWord = s.ReadUInt32LE(8);
            if (hdr.IndexEncrypted)
                countWord ^= hdr.IndexKey;
            int count = unchecked((int)countWord);
            if (count <= 0 || count > l.MaxEntryCount)
                return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(name, s, c.Limits, out var hdr), "Invalid EPK header.");
        byte[] index = Bytes(s, 8, hdr.IndexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        if (hdr.IndexEncrypted)
            DecryptIndex(index, hdr.IndexKey);

        int count = Size(I32(index, 0), c.Limits.MaxEntryCount);
        Require(count > 0, "Empty EPK archive.");

        byte[]? prefix = null;
        var items = new List<Item>(count);

        if (hdr.IndexEncrypted)
        {
            int pos = 4;
            Require(pos < index.Length, "Truncated EPK prefix length.");
            int headerLen = index[pos++];
            if (headerLen > 0)
            {
                Bounds(pos, headerLen, index.Length);
                prefix = index.AsSpan(pos, headerLen).ToArray();
                pos += headerLen;
            }
            Require(pos + 5 <= index.Length, "Truncated EPK trie header.");
            bool wideOffset = index[pos++] != 0;
            int nameTreeLen = I32(index, pos);
            pos += 4;
            Require(nameTreeLen > 0 && nameTreeLen <= index.Length - pos, "Invalid EPK name tree length.");
            int treeStart = pos;
            int entryTableOff = pos + nameTreeLen;
            Bounds(entryTableOff, checked((long)count * 12), index.Length);

            var leaves = new List<(string Path, int DirIndex)>(count);
            byte[] nameBuf = new byte[0x110];
            int visitBudget = Math.Min(2_000_000, checked(count * 260 + 256));
            TraverseTrie(index, treeStart, entryTableOff, treeStart, 0, wideOffset, nameBuf, leaves, ref visitBudget, c.CancellationToken);
            Require(leaves.Count == count, "EPK trie entry count mismatch.");

            foreach (var (rawPath, dirIndex) in leaves)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Require((uint)dirIndex < (uint)count, "EPK directory index out of range.");
                int recPos = checked(entryTableOff + dirIndex * 12);
                items.Add(BuildItem(s, hdr, prefix, rawPath, U32(index, recPos), U32(index, recPos + 4), U32(index, recPos + 8)));
            }
        }
        else
        {
            int pos = 4;
            for (int i = 0; i < count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Require(pos < index.Length, "Truncated EPK entry record.");
                int nameLen = index[pos++];
                Require(nameLen > 0 && pos + nameLen + 12 <= index.Length, "Invalid EPK entry name length.");
                string rawPath = Name(index.AsSpan(pos, nameLen));
                pos += nameLen;
                uint off = U32(index, pos);
                uint size = U32(index, pos + 4);
                uint unpacked = U32(index, pos + 8);
                pos += 12;
                items.Add(BuildItem(s, hdr, prefix: null, rawPath, off, size, unpacked));
            }
        }

        return items;
    }

    private static Item BuildItem(
        IBinarySource s, EpkHeader hdr, byte[]? prefix, string rawPath, uint rawOff, uint rawSize, uint rawUnpacked)
    {
        Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawPath, out string path), "Invalid EPK entry name.");
        long offset = hdr.AlignedOffset ? (long)rawOff << 11 : rawOff;
        long size = hdr.AlignedOffset ? (long)rawSize << 11 : rawSize;
        Bounds(offset, size, s.Length);
        bool isPacked = rawUnpacked != 0;
        long unpackedSize = isPacked ? rawUnpacked : size;
        bool needDecrypt = hdr.IndexEncrypted && (hdr.WholeCrypt || hdr.IsEncrypted || prefix is { Length: > 0 });

        if (!isPacked && !needDecrypt)
            return new Item(path, offset, size, size);

        return new Item(path, offset, size, unpackedSize, ctx =>
        {
            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
            int outLen = Size(unpackedSize, max);
            byte[] raw = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            byte[] data = isPacked ? Wave2.Lzss(raw, outLen, 0, 0xFEE, ctx.CancellationToken) : raw;
            if (hdr.IndexEncrypted)
            {
                if (hdr.WholeCrypt)
                    DecryptContent(data, ctx.CancellationToken);
                if (hdr.IsEncrypted)
                    DecryptEntry(data, Math.Min(data.Length, 0x10), hdr.ArcKey);
                if (prefix is { Length: > 0 } && prefix.Length <= data.Length)
                    prefix.CopyTo(data, 0);
            }
            return data;
        });
    }

    private static void TraverseTrie(
        byte[] index,
        int treeStart,
        int entryTableOff,
        int pos,
        int nameLen,
        bool wideOffset,
        byte[] nameBuf,
        List<(string Path, int DirIndex)> leaves,
        ref int visitBudget,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(--visitBudget >= 0, "EPK trie traversal budget exceeded.");
        Require(nameLen < nameBuf.Length, "EPK entry filename is too long.");
        Require(pos >= treeStart && pos < entryTableOff, "EPK trie pointer out of range.");
        int nodeCount = index[pos++];
        int offWidth = wideOffset ? 4 : 2;
        for (int i = 0; i < nodeCount; i++)
        {
            Require(pos + 1 + offWidth <= entryTableOff, "Truncated EPK trie node.");
            byte nextLetter = index[pos++];
            int nextOffset = wideOffset ? I32(index, pos) : U16(index, pos);
            pos += offWidth;
            if (nextLetter == 0)
            {
                Require(nameLen > 0, "Empty EPK entry name.");
                leaves.Add((Name(nameBuf.AsSpan(0, nameLen)), nextOffset));
            }
            else
            {
                nameBuf[nameLen] = nextLetter;
                TraverseTrie(index, treeStart, entryTableOff, checked(pos + nextOffset), nameLen + 1, wideOffset, nameBuf, leaves, ref visitBudget, ct);
            }
        }
    }

    internal static void DecryptContent(byte[] data, CancellationToken ct)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            data[i] = Wave2.RotR8((byte)(data[i] ^ ContentXor), 4);
        }
    }

    internal static void DecryptEntry(Span<byte> data, int length, uint key)
    {
        uint pattern = RotatePattern;
        int dwords = length / 4;
        for (int i = 0; i < dwords; i++)
        {
            int p = i * 4;
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p, 4)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(p, 4), v);
            pattern = BitOperations.RotateRight(pattern, 4);
            key = BitOperations.RotateLeft(key, (int)(pattern & 31));
        }
    }

    internal static void DecryptIndex(Span<byte> data, uint key)
    {
        uint pattern = RotatePattern;
        int dwords = data.Length / 4;
        for (int i = 0; i < dwords; i++)
        {
            int p = i * 4;
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p, 4)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(p, 4), v);
            pattern = BitOperations.RotateLeft(pattern, 4);
            key = BitOperations.RotateRight(key, (int)(pattern & 31));
        }
    }
}
