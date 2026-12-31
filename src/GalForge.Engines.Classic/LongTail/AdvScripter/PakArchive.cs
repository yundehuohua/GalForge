// Format references (MIT): GARbro-Mod ArcFormats/AdvScripter/ArcPAK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AdvScripterPakArchive()
    : ClassicArchive("archive.advscripter.md002", "ADVScripter MD002", "AdvScripter", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MD002"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x58 || l.MaxProbeBytes < 0x28 || !Magic(s, "MD002"u8) || !Magic(s, "00V"u8, 0x21))
            return false;
        int version = s.ReadUInt8(0x20) - '0';
        if (version is < 1 or > 9) return false;
        int count = s.ReadInt32LE(0x24);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x30L;
        return indexBytes <= l.MaxIndexBytes && 0x28L + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(0x20) - '0';
        Require(version is >= 1 and <= 9, "Unsupported ADVScripter MD002 version.");
        int count = Size(s.ReadInt32LE(0x24), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x30L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 0x28, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        uint key = version switch
        {
            1 or 5 => 0u,
            2 or 6 => uint.MaxValue,
            _ => s.ReadUInt32LE(0x1C)
        };
        byte[] keyBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, key);
        bool decryptName = version is 4 or 8 or 9;
        bool xorData = version is >= 5 and <= 8;

        var items = new List<Item>(count);
        byte[] buf = new byte[0x30];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Buffer.BlockCopy(table, i * 0x30, buf, 0, 0x30);

            uint offset;
            uint unpacked;
            uint packed;
            if (version is 1 or 5)
            {
                offset = U32(buf, 0x24);
                unpacked = U32(buf, 0x28);
                packed = U32(buf, 0x2C);
            }
            else
            {
                offset = U32(buf, 0x24) ^ key;
                unpacked = U32(buf, 0x28) ^ key;
                packed = U32(buf, 0x2C) ^ key;
                if (version == 9)
                {
                    offset = ((offset & 0xFFFF) << 15) | (offset >> 17);
                    unpacked = ((unpacked & 0xFFFF) << 14) | (unpacked >> 18);
                    packed = ((packed & 0xFFFF) << 13) | (packed >> 19);
                }
                else
                {
                    offset >>= 1;
                    unpacked >>= 2;
                    packed >>= 3;
                }
            }

            if (decryptName)
            {
                for (int j = 0; j < 28; j++)
                    buf[j] ^= keyBytes[j & 3];
            }

            string rawName = Wave7Batch4Helper.ReadCString(buf.AsSpan(0, 0x20));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                "Invalid ADVScripter entry name.");
            bool isPacked = I32(buf, 0x20) != 0;
            Bounds(offset, packed, s.Length);

            if (!xorData && !isPacked)
            {
                items.Add(new Item(safeName, offset, packed, unpacked));
            }
            else
            {
                long capOff = offset, capSize = packed, capUnpacked = unpacked;
                items.Add(new Item(safeName, capOff, capSize, isPacked ? capUnpacked : capSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    if (xorData)
                    {
                        for (int k = 0; k < data.Length; k++)
                        {
                            if ((k & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                            data[k] ^= 0xFF;
                        }
                    }
                    if (!isPacked) return data;
                    int outLen = Size(capUnpacked, max);
                    return Wave2.Lzss(data, outLen, 0, 0xFEE, ctx.CancellationToken);
                }));
            }
        }
        return items;
    }
}
