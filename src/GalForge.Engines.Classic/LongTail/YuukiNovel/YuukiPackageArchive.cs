// Format references (MIT): GARbro-Mod ArcFormats/YuukiNovel/ArcYuuki.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class YuukiPackageArchive()
    : LongTailArchive("YuukiNovel", "PackageFile2", ".exe")
{
    private static ReadOnlySpan<byte> OverlayMagic => "\x0cPackageFile2"u8;
    private static readonly byte[] V1Key =
        [0x1F, 0x53, 0x58, 0x60, 0x86, 0x27, 0x11, 0xD5, 0x8B, 0xCA, 0x00, 0x33, 0x54, 0xC1, 0x08, 0x01];

    private static bool TryFindBase(IBinarySource s, ResourceLimits l, out long baseOffset)
    {
        baseOffset = -1;
        if (s.Length < 0x40 || l.MaxProbeBytes < 2 || s.ReadUInt16LE(0) != 0x5A4D) return false;
        if (!Wave7Batch4Helper.TryReadPeInfo(s, out long overlay, out _)) return false;

        foreach (long candidate in new[] { overlay, (overlay + 0xFL) & ~0xFL }.Distinct())
        {
            if (candidate + 0x0F > s.Length) continue;
            if (!Magic(s, OverlayMagic, candidate)) continue;
            int count = s.ReadUInt16LE(candidate + 0x0D);
            if (count <= 0 || count > l.MaxEntryCount) continue;
            long indexBytes = (long)count * 0x108L;
            if (indexBytes > l.MaxIndexBytes || candidate + 0x0F + indexBytes > s.Length) continue;
            baseOffset = candidate;
            return true;
        }
        return false;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryFindBase(s, l, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryFindBase(s, c.Limits, out long baseOffset), "Invalid YuukiNovel PackageFile2 header.");
        int count = Size(s.ReadUInt16LE(baseOffset + 0x0D), c.Limits.MaxEntryCount);
        long indexOff = baseOffset + 0x0FL;
        long dataOff = Table(s, c.Limits, indexOff, count, 0x108);
        byte[] index = Bytes(s, indexOff, (long)count * 0x108L, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x108;
            int nameLen = index[p];
            Require(nameLen is > 0 and <= 0xFF, "Invalid YuukiNovel entry name length.");
            string entryName = Sjis.GetString(index, p + 1, nameLen);
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid YuukiNovel entry name.");
            long offset = checked(dataOff + U32(index, p + 0x100));
            uint size = U32(index, p + 0x104);
            Bounds(offset, size, s.Length);

            if (Wave7Batch1Helper.BaseFileName(entryName).Equals("autorun.yne", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new Item(entryName, offset, size, Decode: ctx => DecryptAutorun(s, offset, size, ctx)));
            }
            else
            {
                items.Add(new Item(entryName, offset, size));
            }
        }
        return items;
    }

    private static byte[] DecryptAutorun(IBinarySource s, long offset, uint size, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] raw = Bytes(s, offset, size, max, ctx.CancellationToken);
        if (raw.Length >= 20)
        {
            byte[] v1 = (byte[])raw.Clone();
            for (int i = 0; i < v1.Length; i++) v1[i] ^= V1Key[i % V1Key.Length];
            if (v1.AsSpan(1, 19).SequenceEqual("YuukiNovel WorkFile"u8))
                return v1;
        }
        if (raw.Length >= 24)
        {
            uint seed = U32(raw, 0);
            byte[] v2 = new byte[raw.Length - 4];
            for (int i = 0; i < v2.Length; i++)
            {
                seed = unchecked(seed * 0x6C078965u + 1u);
                v2[i] = (byte)(raw[i + 4] ^ (byte)(seed >> 24));
            }
            if (v2.AsSpan(1, 19).SequenceEqual("YuukiNovel WorkFile"u8))
                return v2;
        }
        return raw;
    }
}
