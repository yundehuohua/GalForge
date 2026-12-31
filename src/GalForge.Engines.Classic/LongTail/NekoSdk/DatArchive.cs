// Format references (MIT): GARbro-Mod ArcFormats/NekoSDK/ArcDAT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class NekoSdkDatArchive()
    : ClassicArchive("archive.nekosdk.dat", "NekoSDK DAT", "NekoSDK", ".dat")
{
    private const int RecordSize = 0x8C;
    private const uint EntryXorKey = 0xCACACAu;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, RecordSize * 2)) return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid NekoSDK DAT index.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        uint firstOffset = s.ReadUInt32LE(0x88) ^ EntryXorKey;
        if (firstOffset < RecordSize * 2 || firstOffset >= s.Length || firstOffset > l.MaxIndexBytes)
            return false;
        if (firstOffset % RecordSize != 0) return false;
        int count = (int)(firstOffset / RecordSize) - 1;
        if (count <= 0 || count > l.MaxEntryCount) return false;

        byte[] table = Bytes(s, 0, (long)count * RecordSize, l.MaxIndexBytes, ct);
        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int pos = i * RecordSize;
            if (table[pos] == 0) return false;
            string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(pos, 0x80));
            if (!Wave7Batch1Helper.IsStrictFileName(rawName)) return false;
            uint unpacked = U32(table, pos + 0x80) ^ EntryXorKey;
            uint size = U32(table, pos + 0x84) ^ EntryXorKey;
            uint offset = U32(table, pos + 0x88) ^ EntryXorKey;
            if (offset < firstOffset || (long)offset + size > s.Length) return false;
            bool isPacked = unpacked != 0;
            if (isPacked)
            {
                long capOff = offset;
                uint capSize = size;
                uint capUnpacked = unpacked;
                list.Add(new Item(rawName, capOff, capSize, capUnpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(capUnpacked, max);
                    byte[] packed = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    return Wave2.Lzss(packed, outLen, fill: 0, initPos: 0xFEE, ctx.CancellationToken);
                }));
            }
            else
            {
                list.Add(new Item(rawName, offset, size, size));
            }
        }
        items = list;
        return list.Count > 0;
    }
}
