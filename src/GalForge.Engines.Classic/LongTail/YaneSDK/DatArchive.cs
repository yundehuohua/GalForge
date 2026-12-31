// Format reference (MIT): GARbro-Mod ArcFormats/YaneSDK/ArcDAT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class YaneSdkDatArchive()
    : ClassicArchive("archive.yanesdk.dat", "YaneSDK DAT", "YaneSDK", ".dat")
{
    private const int RecordSize = 0x2C;

    private static bool TryReadItems(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (!LongTailProbe.Possible(s, l, 2 + RecordSize)) return false;
        int count = unchecked((short)(s.ReadUInt16LE(0) ^ 0x8080));
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * RecordSize;
        if (indexBytes > l.MaxIndexBytes) return false;
        long dataOffset = 2L + indexBytes;
        if (dataOffset > s.Length) return false;

        byte[] index = s.ReadBytesAt(2, (int)indexBytes);
        for (int i = 0; i < index.Length; i++)
            index[i] ^= 0x80;

        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            int p = i * RecordSize;
            string rawName;
            try { rawName = Name(index.AsSpan(p, 0x22)); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path))
                return false;
            int encSize = U16(index, p + 0x22);
            long size = U32(index, p + 0x24);
            long offset = U32(index, p + 0x28);
            if (offset < dataOffset || offset > s.Length - size)
                return false;

            if (encSize == 0 || size == 0)
            {
                list.Add(new Item(path, offset, size, size));
            }
            else
            {
                list.Add(new Item(path, offset, size, size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                    int xorLen = (int)Math.Min(encSize, data.Length);
                    for (int j = 0; j < xorLen; j++)
                    {
                        if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        data[j] ^= 0x80;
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
        Require(TryReadItems(s, c.Limits, c.CancellationToken, out var items), "Invalid YaneSDK DAT archive.");
        return items;
    }
}
