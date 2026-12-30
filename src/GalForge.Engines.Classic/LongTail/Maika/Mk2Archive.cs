// Format references (MIT): GARbro-Mod ArcFormats/Maika/ArcMK2.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MaikaMk2Archive()
    : ClassicArchive("archive.maika.mk2", "Maika MK2 Archive", "Maika", ".dat", ".mk2")
{
    private static readonly byte[][] Signatures =
    [
        "MK2.0\0"u8.ToArray(),
        "BL2.0\0"u8.ToArray(),
        "SL1.0\0"u8.ToArray(),
        "LS2.0\0"u8.ToArray(),
        "AR2.0\0"u8.ToArray(),
        "MP2.0\0"u8.ToArray(),
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 6) return false;
        bool sigOk = false;
        foreach (byte[] sig in Signatures)
        {
            if (Magic(s, sig)) { sigOk = true; break; }
        }
        if (!sigOk) return false;
        int count = s.ReadInt32LE(0x12);
        long indexSize = s.ReadUInt32LE(0x0A);
        long indexOffset = s.ReadUInt32LE(0x0E);
        return count > 0 && count <= l.MaxEntryCount &&
               indexSize >= 6 && indexSize <= l.MaxIndexBytes &&
               indexOffset >= 0x16 && indexOffset < s.Length &&
               indexOffset + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x12), c.Limits.MaxEntryCount);
        long baseOffset = s.ReadUInt16LE(8);
        int indexSize = Size(s.ReadUInt32LE(0x0A), c.Limits.MaxIndexBytes);
        long indexOffset = s.ReadUInt32LE(0x0E);
        Require(indexOffset >= 0x16 && indexOffset + indexSize <= s.Length, "Invalid MK2 index range.");

        string arcId = Encoding.ASCII.GetString(Bytes(s, 0, 5, 5));
        bool isAr = string.Equals(arcId, "AR2.0", StringComparison.Ordinal) ||
                    string.Equals(arcId, "USG01", StringComparison.Ordinal);
        int scrambleSize = isAr ? 15 : 14;
        (int A, int B)[] scrambleMap = isAr ? [(7, 13), (9, 14)] : [(7, 11), (9, 12)];

        byte[] index = Bytes(s, indexOffset, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        int cur = 0;
        for (int i = 0; i < 512 && cur + 6 <= index.Length; i++, cur += 6)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint entryRel = U32(index, cur);
            int n = U16(index, cur + 4);
            if (n > 0)
            {
                long p = entryRel;
                for (int j = 0; j < n; j++)
                {
                    Bounds(p, 9, index.Length);
                    long offset = checked(U32(index, (int)p) + baseOffset);
                    uint size = U32(index, (int)p + 4);
                    int nameLen = index[(int)p + 8];
                    Require(nameLen > 0, "Empty MK2 entry name.");
                    Bounds(p + 9, nameLen, index.Length);
                    string rawName = Sjis.GetString(index, (int)p + 9, nameLen);
                    p += 9 + nameLen;
                    Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                        "Invalid MK2 entry name.");
                    Bounds(offset, size, indexOffset);

                    ushort entrySig = size >= 10 ? s.ReadUInt16LE(offset) : (ushort)0;
                    uint packed = size >= 10 ? s.ReadUInt32LE(offset + 2) : 0;
                    bool isCompressed = entrySig is 0x3143 or 0x3144 or 0x3145 or 0x3146 &&
                                        packed >= scrambleSize &&
                                        packed <= size - 10;
                    Func<OperationContext, byte[]>? decode = !isCompressed
                        ? null
                        : ctx =>
                        {
                            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                            byte[] raw = Bytes(s, offset + 10, packed, max, ctx.CancellationToken);
                            if (entrySig == 0x3145)
                            {
                                foreach (var (a, b) in scrambleMap)
                                    (raw[a], raw[b]) = (raw[b], raw[a]);
                            }
                            byte[] lz = Wave7Batch1Helper.UnpackLzssToEnd(raw, max, ctx.CancellationToken, frameFill: 0, initPos: 0xFEE);
                            return MaikaMik.DecodeBpr(lz, ctx);
                        };
                    items.Add(new Item(safeName, offset, size, isCompressed ? null : size, decode));
                    Size(items.Count, c.Limits.MaxEntryCount);
                }
            }
            else if (entryRel + 4L <= index.Length && I32(index, (int)entryRel) == -1)
            {
                break;
            }
        }
        Require(items.Count > 0, "Empty MK2 archive.");
        return items;
    }
}
