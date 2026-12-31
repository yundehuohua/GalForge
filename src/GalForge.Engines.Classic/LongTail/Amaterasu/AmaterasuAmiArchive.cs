// Format references (MIT): GARbro-Mod ArcFormats/Amaterasu/ArcAMI.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AmaterasuAmiArchive()
    : LongTailArchive("Amaterasu", "AMI", ".ami", ".amr")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AMI\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 32 || l.MaxProbeBytes < 16 || !Magic(s, "AMI\0"u8)) return false;
        int count = s.ReadInt32LE(4);
        uint baseOff = s.ReadUInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 16L;
        return indexBytes <= l.MaxIndexBytes && baseOff >= 16L + indexBytes && baseOff < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        uint baseOff = s.ReadUInt32LE(8);
        long indexEnd = Table(s, c.Limits, 16, count, 16);
        Require(baseOff >= indexEnd && baseOff < s.Length, "Invalid Amaterasu AMI base offset.");
        byte[] index = Bytes(s, 16, (long)count * 16L, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 16;
            uint id = U32(index, p);
            uint offset = U32(index, p + 4);
            uint unpacked = U32(index, p + 8);
            uint packed = U32(index, p + 12);
            bool isPacked = packed != 0;
            uint stored = isPacked ? packed : unpacked;
            Bounds(offset, stored, s.Length);

            uint sig = stored >= 4 ? s.ReadUInt32LE(offset) : 0;
            string ext = sig == 0x00524353u ? "scr" : (isPacked || sig == 0x00505247u ? "grp" : "dat");
            string entryName = $"{id:x8}.{ext}";

            if (isPacked)
            {
                items.Add(new Item(entryName, offset, stored, unpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] zdata = Bytes(s, offset, stored, max, ctx.CancellationToken);
                    return Wave7Batch4Helper.UnpackZlibBounded(zdata, max, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new Item(entryName, offset, stored));
            }
        }
        return items;
    }
}
