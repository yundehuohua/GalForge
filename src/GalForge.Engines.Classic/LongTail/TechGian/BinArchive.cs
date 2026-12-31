// Format references (MIT): GARbro-Mod ArcFormats/TechGian/ArcBIN.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TechGianBinArchive()
    : ClassicArchive("archive.techgian.rfil", "Tech Gian RFIL Archive", "TechGian", ".bin")
{
    private const uint RfilMagic = 0x4C494652u; // "RFIL"
    private const int RecordSize = 0x40;

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [RfilMagic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 + RecordSize || l.MaxProbeBytes < 0x10 || s.ReadUInt32LE(0) != RfilMagic) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * RecordSize;
        return indexBytes <= l.MaxIndexBytes && 0x10L + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        bool encrypted = s.ReadInt32LE(12) == 1234;
        long indexBytes = Size((long)count * RecordSize, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 0x10, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        uint state = 0;
        byte NextRand()
        {
            state = unchecked(state * 214013u + 2531011u);
            return (byte)((state >> 16) & 0x7FFF);
        }

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * RecordSize;
            if (encrypted)
            {
                for (int j = 0; j < RecordSize; j++)
                    table[p + j] ^= NextRand();
            }
            string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x30));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                "Invalid RFIL entry name.");
            long offset = U32(table, p + 0x34);
            uint size = U32(table, p + 0x38);
            int method = I32(table, p + 0x3C);
            Bounds(offset, size, s.Length);

            Func<OperationContext, byte[]>? decode = method is not (1 or 2 or 4)
                ? null
                : ctx =>
                {
                    byte[] data = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    int xorLen = method switch
                    {
                        1 => data.Length,
                        2 => data.Length > 0 ? (data.Length - 1) / 100 + 1 : 0,
                        4 => Math.Min(1024, data.Length),
                        _ => 0
                    };
                    for (int k = 0; k < xorLen; k++)
                    {
                        if ((k & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        data[k] ^= 0x7F;
                    }
                    return data;
                };
            items.Add(new Item(safeName, offset, size, size, decode));
        }
        return items;
    }
}
