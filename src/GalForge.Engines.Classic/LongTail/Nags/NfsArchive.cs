// Format references (MIT): GARbro-Mod ArcFormats/Nags/ArcNFS.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class NagsNfsArchive() : LongTailArchive("Nags", "NFS", ".nfs")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 0x24)) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount || count > 0xFFFF) return false;
        long indexSize = (long)count * 0x20L;
        if (indexSize > l.MaxIndexBytes || 4L + indexSize > s.Length) return false;

        byte key = (byte)count;
        uint key32 = (uint)(key | (key << 8) | (key << 16) | (key << 24));
        if ((s.ReadUInt32LE(0x1C) ^ key32) != 0) return false;

        byte[] index = s.ReadBytesAt(4, (int)indexSize);
        for (int i = 0; i < index.Length; i++) index[i] ^= key;
        long baseOff = 4L + indexSize;
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = NameLenient(index.AsSpan(p, 0x18));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out _)) return false;
            long off = baseOff + U32(index, p + 0x18);
            long size = U32(index, p + 0x1C);
            if (off < baseOff || size < 0 || off + size > s.Length) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(0);
        long baseOff = Table(s, c.Limits, 4, count, 0x20);
        byte key = (byte)count;
        byte[] index = Bytes(s, 4, (long)count * 0x20L, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++) index[i] ^= key;

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x20;
            string rawName = NameLenient(index.AsSpan(p, 0x18));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName), "Invalid Nags NFS entry name.");
            long off = checked(baseOff + U32(index, p + 0x18));
            long size = U32(index, p + 0x1C);
            Bounds(off, size, s.Length);
            if (safeName.EndsWith(".scb", StringComparison.OrdinalIgnoreCase))
            {
                long capOff = off, capSize = size;
                yield return new Item(safeName, capOff, capSize, capSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    for (int j = 0; j < data.Length; j++) data[j] ^= 0xFF;
                    return data;
                });
            }
            else
            {
                yield return new Item(safeName, off, size, size);
            }
        }
    }
}
