// Format reference (MIT): GARbro-Mod ArcFormats/Mixwill/ArcARC0.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MixwillArc0Archive()
    : ClassicArchive("archive.mixwill.arc0", "Mixwill ARC0", "Mixwill", ".arc")
{
    private const long CountOffset = 0x10004;
    private const long IndexOffset = 0x10008;
    private const int RecordSize = 0x108;

    private static bool TryReadItems(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (s.Length < IndexOffset + RecordSize || l.MaxProbeBytes < 4 || !Magic(s, "ARC0"u8))
            return false;
        // Mutually exclusive with Tanaka ARC0, which stores total file length at offset 4.
        if (s.ReadUInt32LE(4) == s.Length)
            return false;
        int count = s.ReadInt32LE(CountOffset);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * RecordSize;
        if (indexBytes > l.MaxIndexBytes || IndexOffset + indexBytes > s.Length)
            return false;

        var list = new List<Item>(count);
        byte[] nameBuf = new byte[0x100];
        long pos = IndexOffset;
        for (int i = 0; i < count; i++, pos += RecordSize)
        {
            ct.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, nameBuf);
            int n = 0;
            for (; n < 0x100; n++)
            {
                nameBuf[n] ^= (byte)n;
                if (nameBuf[n] == 0) break;
            }
            if (n == 0) return false;
            string rawName;
            try { rawName = Sjis.GetString(nameBuf.AsSpan(0, n)); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path))
                return false;

            long size = s.ReadUInt32LE(pos + 0x100);
            long offset = s.ReadUInt32LE(pos + 0x104);
            if (offset > s.Length - size) return false;
            long encSize = path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? size : Math.Min(size, 0x100L);
            if (encSize == 0)
            {
                list.Add(new Item(path, offset, size, size));
            }
            else
            {
                list.Add(new Item(path, offset, size, size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                    int countXor = (int)Math.Min(encSize, data.Length);
                    for (int j = 0; j < countXor; j++)
                    {
                        if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        data[j] ^= (byte)j;
                    }
                    return data;
                }));
            }
        }
        items = list;
        return items.Count > 0;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadItems(s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadItems(s, c.Limits, c.CancellationToken, out var items), "Invalid Mixwill ARC0 archive.");
        return items;
    }
}
