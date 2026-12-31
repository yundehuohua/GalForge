// Format reference (MIT): GARbro-Mod ArcFormats/Sviu/ArcKLZ.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SviuKlzArchive()
    : ClassicArchive("archive.sviu.klz", "SVIU KLZ5", "Sviu", ".klz")
{
    private const int HeaderSize = 0x10;
    private const int RecordSize = 0x34;

    private static bool TryReadItems(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (s.Length < HeaderSize + RecordSize || l.MaxProbeBytes < HeaderSize || !Magic(s, "KLZ5"u8))
            return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * RecordSize;
        if (indexBytes > l.MaxIndexBytes) return false;
        long dataOffset = HeaderSize + indexBytes;
        if (dataOffset > s.Length) return false;

        var list = new List<Item>(count);
        byte[] nameBuf = new byte[0x20];
        long pos = HeaderSize;
        for (int i = 0; i < count; i++, pos += RecordSize)
        {
            ct.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, nameBuf);
            string rawName = Name(nameBuf);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path))
                return false;
            long size = s.ReadUInt32LE(pos + 0x20);
            long unpacked = s.ReadUInt32LE(pos + 0x24);
            long offset = dataOffset + s.ReadUInt32LE(pos + 0x2C);
            if (offset > s.Length - size) return false;
            bool isPacked = size != unpacked;
            if (!isPacked)
            {
                list.Add(new Item(path, offset, size, size));
            }
            else
            {
                list.Add(new Item(path, offset, size, unpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(unpacked, max);
                    byte[] raw = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    byte[] data = new byte[outLen];
                    SviuCompression.LzUnpack(raw, data, 0, ctx.CancellationToken);
                    return SviuCompression.UnpackScriptIfNeeded(data, max, ctx.CancellationToken);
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
        Require(TryReadItems(s, c.Limits, c.CancellationToken, out var items), "Invalid KLZ5 archive.");
        return items;
    }
}
