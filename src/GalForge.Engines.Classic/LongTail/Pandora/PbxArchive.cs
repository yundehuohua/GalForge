// Format references (MIT): GARbro-Mod ArcFormats/Pandora/ArcPBX.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class PandoraPbxArchive()
    : ClassicArchive("archive.pandora.pbx", "Pandora.box PBX", "Pandora", ".pbx")
{
    private const uint MvDcMagic = 0x6344764Du; // "MvDc"

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("Pandora.box\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10 || !Magic(s, "Pandora.box\0"u8)) return false;
        uint firstOffset = s.ReadUInt32LE(0x0C);
        if (firstOffset < 0x20 || firstOffset > s.Length || (firstOffset - 0x10) % 0x10 != 0)
            return false;
        long indexBytes = firstOffset - 0x10;
        int count = (int)(indexBytes / 0x10);
        return indexBytes <= l.MaxIndexBytes && count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint firstOffset = s.ReadUInt32LE(0x0C);
        long indexBytes = Size(firstOffset - 0x10L, c.Limits.MaxIndexBytes);
        Require(indexBytes % 0x10 == 0, "Invalid PBX index size.");
        int count = Size(indexBytes / 0x10, c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0x10, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        long curOffset = firstOffset;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x10;
            string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x0C));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath),
                "Invalid PBX entry name.");
            long nextOffset = U32(table, p + 0x0C);
            Require(nextOffset >= curOffset && nextOffset <= s.Length, "Invalid PBX entry bounds.");
            long size = nextOffset - curOffset;

            if (size > 0x10 && s.ReadUInt32LE(curOffset) == MvDcMagic)
            {
                long capOff = curOffset, capSize = size;
                int capUnpacked = Size(s.ReadInt32LE(curOffset + 8), c.Limits.MaxExtractionBytes);
                items.Add(new Item(safePath, capOff, capSize, capUnpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, capOff + 0x10, capSize - 0x10, max, ctx.CancellationToken);
                    return UnpackMvDc(packed, capUnpacked, max, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new Item(safePath, curOffset, size, size));
            }
            curOffset = nextOffset;
        }
        return items;
    }

    private static byte[] UnpackMvDc(byte[] input, int unpackedSize, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(unpackedSize, maxBytes);
        byte[] output = new byte[outLen];
        if (outLen == 0) return output;
        int src = 0;
        int dst = 0;
        Require(src < input.Length, "Truncated MvDc stream.");
        output[dst++] = input[src++];

        while (dst < outLen)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated MvDc control byte.");
            int ctl = input[src++];
            if (ctl >= 0xC0)
            {
                Require(src < input.Length, "Truncated MvDc short backref.");
                int offset = input[src++] + 0x101 + ((ctl & 0x3F) << 8);
                int count = Math.Min(3, outLen - dst);
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else if (ctl >= 0x80)
            {
                int count;
                if (ctl >= 0xB0)
                {
                    Require(src + 1 < input.Length, "Truncated MvDc long count.");
                    count = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(src, 2)) + 0x813 + ((ctl & 7) << 16);
                    src += 2;
                    ctl &= 8;
                }
                else if (ctl >= 0xA0)
                {
                    Require(src < input.Length, "Truncated MvDc mid count.");
                    count = input[src++] + ((ctl & 7) << 8) + 19;
                    ctl &= 8;
                }
                else
                {
                    count = (ctl & 0x0F) + 3;
                    ctl &= 0x10;
                }

                int offset;
                if (ctl != 0)
                {
                    Require(src + 1 < input.Length, "Truncated MvDc wide offset.");
                    offset = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(src, 2)) + 0x101;
                    src += 2;
                }
                else
                {
                    Require(src < input.Length, "Truncated MvDc byte offset.");
                    offset = input[src++] + 1;
                }
                count = Math.Min(count, outLen - dst);
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                int count;
                if (ctl >= 0x60)
                {
                    Require(src + 1 < input.Length, "Truncated MvDc long literal.");
                    count = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(src, 2)) + 0x2041 + ((ctl & 0x1F) << 16);
                    src += 2;
                }
                else if (ctl >= 0x40)
                {
                    Require(src < input.Length, "Truncated MvDc mid literal.");
                    count = input[src++] + ((ctl & 0x1F) << 8) + 0x41;
                }
                else
                {
                    count = ctl + 1;
                }
                count = Math.Min(count, outLen - dst);
                Require(src + count <= input.Length, "Truncated MvDc literal payload.");
                Buffer.BlockCopy(input, src, output, dst, count);
                src += count;
                dst += count;
            }
        }
        return output;
    }
}
