// Format references (MIT): GARbro-Mod ArcFormats/Triangle/ArcCGF.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TriangleCgfArchive()
    : ClassicArchive("archive.triangle.cgf", "Triangle route2 CGF", "Triangle", ".cgf", ".dat")
{
    private const uint FlagMask = 0xC0000000u;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 0x24 || s.Length >= 0x40000000L || l.MaxProbeBytes < 0x24) return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid Triangle CGF archive.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint offset1 = s.ReadUInt32LE(0x14);
        uint offset2 = s.ReadUInt32LE(0x20);

        uint entrySize, nextOffset;
        if (4L + (long)count * 0x14L == (offset1 & ~FlagMask))
        {
            entrySize = 0x14;
            nextOffset = offset1;
        }
        else if (4L + (long)count * 0x20L == (offset2 & ~FlagMask))
        {
            entrySize = 0x20;
            nextOffset = offset2;
        }
        else
        {
            return false;
        }

        long indexSize = (long)count * entrySize;
        if (indexSize > l.MaxIndexBytes || 4L + indexSize > s.Length) return false;
        byte[] table = Bytes(s, 4, indexSize, l.MaxIndexBytes, ct);

        if (count >= 2)
        {
            uint sizeCheck = U32(table, (int)entrySize - 8);
            uint secondOff = U32(table, (int)(entrySize * 2) - 4);
            if (sizeCheck == unchecked(secondOff - nextOffset))
                return false;
        }

        var list = new List<Item>(count);
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(pos, (int)entrySize - 4));
            if (!Wave7Batch1Helper.IsStrictFileName(entryName)) return false;
            uint flags = nextOffset >> 30;
            long offset = nextOffset & ~FlagMask;

            pos += (int)entrySize;
            nextOffset = i + 1 == count ? (uint)s.Length : U32(table, pos - 4);
            long endOffset = nextOffset & ~FlagMask;
            if (endOffset < offset || endOffset > s.Length) return false;
            long size = endOffset - offset;

            bool rawIaf = flags == 1 || Path.GetExtension(entryName).Equals(".iaf", StringComparison.OrdinalIgnoreCase);
            Func<OperationContext, byte[]>? decode = rawIaf
                ? null
                : ctx =>
                {
                    long cur = offset;
                    byte[] header = new byte[12];
                    if (flags == 2)
                    {
                        Bounds(cur, 8, s.Length);
                        s.ReadExactlyAt(cur, header.AsSpan(0, 8));
                        cur += 0x10;
                    }
                    Bounds(cur, 8, s.Length);
                    uint packedSize = s.ReadUInt32LE(cur);
                    s.ReadExactlyAt(cur + 4, header.AsSpan(8, 4));
                    Bounds(cur + 8, packedSize, s.Length);
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] result = new byte[Size(12L + packedSize, max)];
                    Buffer.BlockCopy(header, 0, result, 0, 12);
                    if (packedSize > 0)
                        s.ReadExactlyAt(cur + 8, result.AsSpan(12, (int)packedSize));
                    return result;
                };
            list.Add(new Item(entryName, offset, size, rawIaf ? size : null, decode));
        }
        items = list;
        return list.Count > 0;
    }
}
