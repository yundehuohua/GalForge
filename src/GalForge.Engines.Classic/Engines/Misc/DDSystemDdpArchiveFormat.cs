// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// DDSystem DDP2/DDP3
public sealed class DDSystemDdpArchiveFormat() : ClassicArchive("archive.ddsystem.ddp", "DDSystem DDP", "DDSystem", ".dat", ".ddp")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("DDP2"u8, 0), U32("DDP3"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "DDP2"u8) && !Magic(s, "DDP3"u8)) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool isV3 = Magic(s, "DDP3"u8);
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "entry";
        var items = new List<Item>(count);

        if (!isV3)
        {
            byte[] table = Bytes(s, 0x20, (long)count * 0x10L, c.Limits.MaxIndexBytes);
            for (int i = 0; i < count; i++)
            {
                int p = i * 0x10;
                long off = U32(table, p);
                long unpacked = U32(table, p + 4);
                long packed = U32(table, p + 8);
                bool isPacked = packed != 0;
                long size = isPacked ? packed : unpacked;
                Bounds(off, size, s.Length);
                items.Add(BuildItem(s, $"{baseName}#{i:D5}", off, size, unpacked, isPacked));
            }
        }
        else
        {
            byte[] sections = Bytes(s, 0x20, (long)count * 8L, c.Limits.MaxIndexBytes);
            for (int i = 0; i < count; i++)
            {
                int secSize = I32(sections, i * 8);
                long secOff = U32(sections, i * 8 + 4);
                if (secSize <= 0) continue;
                Bounds(secOff, secSize, s.Length);
                byte[] sec = Bytes(s, secOff, secSize, c.Limits.MaxIndexBytes);
                int p = 0;
                while (p < sec.Length)
                {
                    int recSize = sec[p];
                    if (recSize < 17 || p + recSize > sec.Length) break;
                    long off = U32(sec, p + 1);
                    long unpacked = U32(sec, p + 5);
                    long packed = U32(sec, p + 9);
                    string entryName = NameLenient(sec.AsSpan(p + 17, recSize - 17));
                    bool isPacked = packed != 0;
                    long size = isPacked ? packed : unpacked;
                    Bounds(off, size, s.Length);
                    items.Add(BuildItem(s, Wave5Shared.SafeNameOrFallback(entryName, $"entry_{items.Count:D5}"), off, size, unpacked, isPacked));
                    p += recSize;
                }
            }
        }
        return items;
    }

    private static Item BuildItem(IBinarySource s, string entryName, long off, long size, long unpacked, bool isPacked)
    {
        if (string.IsNullOrEmpty(Path.GetExtension(entryName)))
        {
            try
            {
                byte[] sig = isPacked
                    ? Wave5Shared.UnpackShs(Bytes(s, off, Math.Min(size, 0x20), 0x20), 4, 4, CancellationToken.None)
                    : Wave5Shared.ReadRawPrefixOrSniff(s, off, size);
                if (sig.Length >= 4 && sig.AsSpan(0, 4).SequenceEqual("DDSx"u8))
                    entryName += ".hxb";
                else if (sig.Length >= 4)
                    entryName += Wave2.DetectExt(sig);
            }
            catch { }
        }
        if (!isPacked) return new(entryName, off, size);
        return new(entryName, off, size, unpacked, ctx =>
        {
            byte[] raw = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            byte[] data = Wave5Shared.UnpackShs(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            if (data.Length > 16 && data.AsSpan(0, 7).SequenceEqual("DDSxHXB"u8))
                DecryptHxb(data);
            return data;
        });
    }

    private static void DecryptHxb(byte[] data)
    {
        int length = (data[8] << 16) | (data[9] << 8) | data[10];
        if (length != data.Length) return;
        int key = unchecked((((length << 5) ^ 0xA5) * (length + 0x6F349)) ^ 0x34A9B129);
        Span<byte> keyBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(keyBytes, key);
        for (int i = 0x10; i < data.Length; i++)
            data[i] ^= keyBytes[i & 3];
    }
}
