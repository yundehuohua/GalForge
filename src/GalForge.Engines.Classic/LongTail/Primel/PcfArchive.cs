// Format references (MIT): GARbro-Mod ArcFormats/Primel/ArcPCF.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class PrimelPcfArchive()
    : ClassicArchive("archive.primel.pcf", "Primel ADV PCF", "Primel", ".pcf")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PackCode"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x60 || l.MaxProbeBytes < 0x3C || !Magic(s, "PackCode"u8)) return false;
        int count = s.ReadInt32LE(8);
        long dataSize = Wave2.I64At(s, 0x10);
        long indexOff = Wave2.I64At(s, 0x28);
        uint indexSize = s.ReadUInt32LE(0x30);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (dataSize <= 0 || dataSize >= s.Length || indexOff < 0 || indexOff >= s.Length) return false;
        long baseOff = s.Length - dataSize;
        return indexSize > 0 && indexSize <= l.MaxIndexBytes &&
               baseOff + indexOff + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long dataSize = Wave2.I64At(s, 0x10);
        long indexOff = Wave2.I64At(s, 0x28);
        uint indexSize = s.ReadUInt32LE(0x30);
        uint flags = s.ReadUInt32LE(0x38);
        byte[] key = Bytes(s, 0x58, 8, 8);
        long baseOff = checked(s.Length - dataSize);
        long absIndexOff = checked(baseOff + indexOff);
        Bounds(absIndexOff, indexSize, s.Length);
        byte[] rawIndex = Bytes(s, absIndexOff, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);

        foreach (bool standardSha in new[] { false, true })
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                long expectedIndexBytes = checked((long)count * 0x80L);
                byte[] decIndex = TransformData(rawIndex, key, flags, standardSha, expectedIndexBytes,
                    c.Limits.MaxIndexBytes, c.CancellationToken);
                if (TryParseIndex(s, decIndex, count, baseOff, standardSha, out var items))
                    return items;
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
            {
                // Try alternate SHA256 variant.
            }
        }
        throw new InvalidDataException("Invalid Primel PCF archive index.");
    }

    private static bool TryParseIndex(
        IBinarySource s, byte[] index, int count, long baseOff, bool standardSha, out List<Item> items)
    {
        items = [];
        if (index.Length < (long)count * 0x80L) return false;
        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x80;
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(p, 0x50));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName))
                return false;
            long offset = baseOff + Wave2.I64(index, p + 0x50);
            uint unpacked = U32(index, p + 0x58);
            uint size = U32(index, p + 0x60);
            uint entryFlags = U32(index, p + 0x68);
            byte[] entryKey = index.AsSpan(p + 0x78, 8).ToArray();
            if (offset < 0 || offset + size > s.Length) return false;

            bool needsTransform = (entryFlags & 0xF0000) != 0;
            long capOff = offset;
            uint capSize = size, capUnpacked = unpacked, capFlags = entryFlags;
            Func<OperationContext, byte[]>? decode = !needsTransform
                ? null
                : ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] raw = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    byte[] outData = TransformData(raw, entryKey, capFlags, standardSha, capUnpacked, max, ctx.CancellationToken);
                    return capUnpacked != capSize && capUnpacked <= outData.Length ? outData[..(int)capUnpacked] : outData;
                };
            list.Add(new Item(safeName, capOff, capSize, unpacked, decode));
        }
        items = list;
        return list.Count > 0;
    }

    private static byte[] TransformData(
        byte[] input, byte[] seed, uint flags, bool standardSha, long expectedUnpacked, long maxBytes, CancellationToken ct)
    {
        uint cipher = flags & 0xF0000u;
        if (cipher == 0) return input;

        byte[] key1 = PrimelCrypto.GenerateKey(seed, standardSha);
        byte[] iv = PrimelCrypto.GenerateKey(key1, standardSha);
        byte[] data = cipher switch
        {
            0x10000u => PrimelCrypto.DecryptPrimel1(input, key1, iv),
            0x20000u => PrimelCrypto.DecryptPrimel2(input, key1, iv),
            0x30000u => PrimelCrypto.DecryptPrimel3(input, key1, iv),
            0x80000u => PrimelCrypto.DecryptRc6Cfb(input, key1, iv),
            0xA0000u => PrimelCrypto.DecryptAesCfb128(input, key1, iv),
            _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported Primel cipher 0x{cipher:X}.")
        };

        if ((flags & 0xFFu) != 0)
            data = PrimelCompression.UnpackRange(data, maxBytes, ct);

        switch (flags & 0xF00u)
        {
            case 0x400u:
                data = PrimelCompression.UnpackMtfBwt(data, Size(expectedUnpacked + 8, maxBytes), maxBytes, ct);
                data = PrimelCompression.UnpackRle(data, maxBytes, ct);
                break;
            case 0x700u:
                data = PrimelCompression.UnpackLzss(data, maxBytes, ct);
                break;
        }
        return data;
    }
}
