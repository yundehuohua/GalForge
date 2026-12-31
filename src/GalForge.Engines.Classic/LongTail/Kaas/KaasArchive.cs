// Format references (MIT): GARbro-Mod ArcFormats/Kaas/ArcKAAS.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class KaasPdArchive()
    : ClassicArchive("archive.kaas.pd", "KAAS PD Archive", "Kaas", ".pd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 32 || l.MaxProbeBytes < 16) return false;
        if (Magic(s, "PackOnly"u8) || Magic(s, "PackPlus"u8)) return false;
        return TryResolveIndex(name, s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryResolveIndex(name, s, c.Limits, c.CancellationToken, out var items),
            "Invalid KAAS PD archive index.");
        return items;
    }

    private static bool TryResolveIndex(
        string name, IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        int indexOff = s.ReadUInt8(0);
        if (indexOff <= 2 || indexOff + 16L >= s.Length) return false;
        byte key = s.ReadUInt8(1);
        int count = s.ReadUInt16LE(indexOff) & 0x0FFF;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 8L;
        if (indexBytes > l.MaxIndexBytes) return false;
        long tableStart = indexOff + 16L;
        long dataStart = tableStart + indexBytes;
        if (dataStart > s.Length) return false;

        byte[] raw = Bytes(s, tableStart, indexBytes, l.MaxIndexBytes, ct);
        string stem = Path.GetFileNameWithoutExtension(name);
        foreach (bool useDiscovery in new[] { true, false })
        {
            byte[] dec = (byte[])raw.Clone();
            if (useDiscovery) DecryptDiscovery(dec, key);
            else DecryptOld(dec, key);

            if (TryBuildItems(s, dec, stem, dataStart, out items))
                return true;
        }
        return false;
    }

    private static bool TryBuildItems(IBinarySource s, byte[] index, string stem, long dataStart, out List<Item> items)
    {
        items = [];
        int count = index.Length / 8;
        var rawEntries = new List<(long Offset, long Size)>(count);
        for (int i = 0; i < count; i++)
        {
            long off = U32(index, i * 8);
            long size = U32(index, i * 8 + 4);
            if (off < dataStart || off >= s.Length || off + size > s.Length)
                return false;
            if (size > 0) rawEntries.Add((off, size));
        }
        if (rawEntries.Count == 0) return false;

        var list = new List<Item>(rawEntries.Count);
        for (int i = 0; i < rawEntries.Count; i++)
        {
            var (off, size) = rawEntries[i];
            byte method = s.ReadUInt8(off);
            if (method is 1 or 2 && size >= 8)
            {
                int baseIdx = -1;
                for (int j = i - 1; j >= 0; j--)
                {
                    byte m = s.ReadUInt8(rawEntries[j].Offset);
                    if (m is not (1 or 2))
                    {
                        baseIdx = j;
                        break;
                    }
                }
                if (baseIdx >= 0)
                {
                    var (baseOff, baseSize) = rawEntries[baseIdx];
                    long capOff = off, capSize = size;
                    byte capMethod = method;
                    list.Add(new Item($"{stem}#{i:D4}.png", off, size, Decode: ctx =>
                    {
                        using var baseSlice = s.Slice(baseOff, baseSize);
                        var (bw, bh, bgr) = KaasPicImage.DecodeRawBgr24(baseSlice, ctx);
                        byte[] patch = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        int chunkCount = I32(patch, 4);
                        Require(chunkCount >= 0, "Invalid KAAS overlay chunk count.");
                        int src = 8;
                        if (capMethod == 1)
                        {
                            for (int k = 0; k < chunkCount; k++)
                            {
                                Bounds(src, 6, patch.Length);
                                int dst = (patch[src] | (patch[src + 1] << 8) | (patch[src + 2] << 16)) * 3;
                                Bounds(dst, 3, bgr.Length);
                                bgr[dst] = patch[src + 3];
                                bgr[dst + 1] = patch[src + 4];
                                bgr[dst + 2] = patch[src + 5];
                                src += 6;
                            }
                        }
                        else
                        {
                            for (int k = 0; k < chunkCount; k++)
                            {
                                Bounds(src, 3, patch.Length);
                                int code = patch[src] | (patch[src + 1] << 8) | (patch[src + 2] << 16);
                                src += 3;
                                int dst = (code & 0x7FFFF) * 3;
                                int runBytes = ((code >> 19) + 1) * 3;
                                Bounds(src, runBytes, patch.Length);
                                Bounds(dst, runBytes, bgr.Length);
                                Buffer.BlockCopy(patch, src, bgr, dst, runBytes);
                                src += runBytes;
                            }
                        }
                        byte[] rgba = ClassicWave4Helper.Bgr24ToRgba(bgr, bw, bh, checked(bw * 3));
                        return Wave6Batch4Helper.EncodeRgbaPng(rgba, bw, bh, ctx.CancellationToken);
                    }));
                    continue;
                }
            }
            list.Add(new Item($"{stem}#{i:D4}.pic", off, size, size));
        }

        items = list;
        return true;
    }

    private static void DecryptOld(byte[] data, byte key)
    {
        for (int i = 0; i < data.Length; i++)
        {
            int k = i + 14;
            int r = 9 - (k & 7) * (k + 5) * key * 0x77;
            data[i] = unchecked((byte)(data[i] - r));
        }
    }

    private static void DecryptDiscovery(byte[] data, byte key)
    {
        for (int i = 0; i < data.Length; i++)
        {
            int k = i + 14;
            int r = ((k * 0x6B) % (k / 2 + 1)) + key * 0x3B * (k + 11) * (k % (k + 17));
            data[i] = unchecked((byte)(data[i] - r));
        }
    }
}
