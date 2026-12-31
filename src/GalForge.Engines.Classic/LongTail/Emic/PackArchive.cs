// Format references (MIT): GARbro-Mod ArcFormats/Emic/ArcPACK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class EmicPackArchive()
    : ClassicArchive("archive.emic.pack", "Emic PACK", "Emic", ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x38 || l.MaxProbeBytes < 0x38 || !Magic(s, "PACK"u8))
            return false;
        return TryReadIndex(s, l, CancellationToken.None, out _, out _, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items, out _, out _),
            "Invalid Emic PACK archive.");
        return items;
    }

    private static bool TryReadIndex(
        IBinarySource s,
        ResourceLimits limits,
        CancellationToken ct,
        out List<Item> items,
        out byte[] key,
        out bool isEncrypted)
    {
        items = [];
        key = [];
        isEncrypted = false;

        int countA = s.ReadInt32LE(0x28);
        uint encA = s.ReadUInt32LE(4);
        if (countA > 0 && countA <= limits.MaxEntryCount && encA <= 1)
        {
            byte[] keyA = s.ReadBytesAt(8, 0x20);
            for (int i = 0; i < keyA.Length; i++) keyA[i] ^= 0xAA;
            if (TryParseEntries(s, limits, ct, countA, encA == 1, keyA, out items))
            {
                key = keyA;
                isEncrypted = encA == 1;
                return true;
            }
        }

        int countB = s.ReadInt32LE(4);
        uint encB = s.ReadUInt32LE(8);
        if (countB > 0 && countB <= limits.MaxEntryCount && encB <= 1)
        {
            byte[] keyB = s.ReadBytesAt(0x0C, 0x20);
            for (int i = 0; i < keyB.Length; i++) keyB[i] ^= 0xAB;
            if (TryParseEntries(s, limits, ct, countB, encB == 1, keyB, out items))
            {
                key = keyB;
                isEncrypted = encB == 1;
                return true;
            }
        }

        return false;
    }

    private static bool TryParseEntries(
        IBinarySource s,
        ResourceLimits limits,
        CancellationToken ct,
        int count,
        bool encrypted,
        byte[] key,
        out List<Item> items)
    {
        items = [];
        long pos = 0x2C;
        long indexBytes = 0;
        byte[] tmp4 = new byte[4];
        byte[] nameBuf = new byte[0x108];
        var rawList = new List<(string Name, long Offset, long Size)>(count);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (!ReadBytes(s, pos, tmp4, encrypted, key)) return false;
            int nameLen = I32(tmp4, 0);
            if (nameLen <= 0 || nameLen > nameBuf.Length) return false;
            pos += 4;
            indexBytes += 4 + nameLen + 8;
            if (indexBytes > limits.MaxIndexBytes || pos + nameLen + 8 > s.Length) return false;

            if (!ReadBytes(s, pos, nameBuf.AsSpan(0, nameLen), encrypted, key)) return false;
            pos += nameLen;

            int end = nameBuf.AsSpan(0, nameLen).IndexOf((byte)0);
            if (end == 0) return false;
            string rawName;
            try { rawName = Sjis.GetString(nameBuf, 0, end < 0 ? nameLen : end); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName))
                return false;

            if (!ReadBytes(s, pos, tmp4, encrypted, key)) return false;
            long size = U32(tmp4, 0);
            pos += 4;
            if (!ReadBytes(s, pos, tmp4, encrypted, key)) return false;
            long offset = U32(tmp4, 0);
            pos += 4;
            if (offset + size > s.Length) return false;
            rawList.Add((safeName, offset, size));
        }

        if (rawList.Count == 0) return false;
        var list = new List<Item>(rawList.Count);
        foreach (var (entryName, offset, size) in rawList)
        {
            if (offset < pos) return false;
            if (encrypted)
            {
                byte[] capKey = key;
                long capOff = offset, capSize = size;
                list.Add(new Item(entryName, capOff, capSize, capSize,
                    OpenSource: _ => new Wave6Batch4Helper.XorBinarySource(
                        s.Slice(0, s.Length), capKey, Wave6Batch4Helper.XorMode.Repeating, start: capOff, length: capSize)));
            }
            else
            {
                list.Add(new Item(entryName, offset, size, size));
            }
        }
        items = list;
        return true;
    }

    private static bool ReadBytes(IBinarySource s, long offset, Span<byte> dst, bool encrypted, byte[] key)
    {
        if (offset < 0 || offset + dst.Length > s.Length) return false;
        s.ReadExactlyAt(offset, dst);
        if (encrypted && key.Length > 0)
        {
            for (int i = 0; i < dst.Length; i++)
                dst[i] ^= key[(int)((offset + i) % key.Length)];
        }
        return true;
    }
}
