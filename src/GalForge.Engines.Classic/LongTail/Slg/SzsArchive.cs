// Format references (MIT): GARbro-Mod ArcFormats/Slg/ArcSZS.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SlgSzsArchive()
    : ClassicArchive("archive.slg.szs", "SLG SZS1", "Slg", ".szs")
{
    private const int EntrySize = 0x110;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SZS1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 + EntrySize || l.MaxProbeBytes < 0x10) return false;
        if (!Magic(s, "SZS1"u8)) return false;
        byte ver = s.ReadUInt8(4);
        if (ver < (byte)'0' || ver > (byte)'9' || !Magic(s, "0__"u8, 5)) return false;
        int count = s.ReadInt32LE(0x0C);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * EntrySize;
        return indexBytes <= l.MaxIndexBytes && 0x10L + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x0C), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * EntrySize, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 0x10, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(pos, 0x100)).Replace(';', '/');
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath),
                "Invalid SZS entry path.");
            long offset = Wave2.I64(table, pos + 0x100);
            long size = U32(table, pos + 0x108);
            Bounds(offset, size, s.Length);

            long capOff = offset;
            long capSize = size;
            items.Add(new Item(safePath, capOff, capSize, capSize, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                for (int k = 0; k < data.Length; k++)
                    data[k] ^= 0x90;
                return data;
            }));
        }
        return items;
    }
}
