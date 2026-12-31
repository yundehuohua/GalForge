// Format references (MIT): GARbro-Mod ArcFormats/MicroVision/ArcARC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MicroVisionArc1Archive()
    : ClassicArchive("archive.microvision.arc1", "MicroVision ARC1", "MicroVision", ".arc")
{
    private const uint HeaderStep = 0x0C;
    private const uint IndexStep = 7;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARC1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x32 || !Magic(s, "ARC1"u8)) return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid MicroVision ARC1 archive.");
        return items;
    }

    private static bool TryReadObfuscated(IBinarySource s, long offset, uint step, out uint value)
    {
        value = 0;
        if (offset < 0 || offset + 3L * step >= s.Length) return false;
        value = (uint)s.ReadUInt8(offset)
              | ((uint)s.ReadUInt8(offset + step) << 8)
              | ((uint)s.ReadUInt8(offset + step * 2) << 16)
              | ((uint)s.ReadUInt8(offset + step * 3) << 24);
        return true;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (!TryReadObfuscated(s, 0x0D, HeaderStep, out uint rawCount)) return false;
        if (rawCount == 0 || rawCount > l.MaxEntryCount) return false;
        int count = (int)rawCount;

        if (!TryReadObfuscated(s, 8, HeaderStep, out uint namesOff)) return false;
        uint namesLen;
        if (namesOff != 0)
        {
            if (!TryReadObfuscated(s, 9, HeaderStep, out namesLen)) return false;
        }
        else
        {
            if (!TryReadObfuscated(s, 7, HeaderStep, out namesOff) ||
                !TryReadObfuscated(s, 6, HeaderStep, out namesLen))
                return false;
        }
        long indexSize = ((long)namesOff + namesLen + 0x7FL) & ~0x7FL;
        if (indexSize < 0x40 || indexSize >= s.Length || indexSize > l.MaxIndexBytes) return false;
        if (!TryReadObfuscated(s, 4, HeaderStep, out uint rawIndexOff)) return false;
        long indexOffset = rawIndexOff;
        if (indexOffset < 0x40 || indexOffset + (long)count * 0x20L > s.Length) return false;

        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (!TryReadObfuscated(s, indexOffset + 2, IndexStep, out uint nameOff) ||
                !TryReadObfuscated(s, indexOffset + 3, IndexStep, out uint nameLen) ||
                !TryReadObfuscated(s, indexOffset + 4, IndexStep, out uint entOff) ||
                !TryReadObfuscated(s, indexOffset + 5, IndexStep, out uint entSize) ||
                !TryReadObfuscated(s, indexOffset + 6, IndexStep, out uint entUnpacked))
                return false;

            if (nameLen == 0 || nameLen > 1024 || (long)nameOff + nameLen > s.Length) return false;
            if ((long)entOff + entSize > s.Length) return false;

            byte[] nameBytes = s.ReadBytesAt(nameOff, (int)nameLen);
            string rawName = Wave7Batch4Helper.ReadCString(nameBytes);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath)) return false;

            bool isPacked = entUnpacked != entSize;
            if (isPacked)
            {
                long capOff = entOff;
                uint capSize = entSize, capUnpacked = entUnpacked;
                list.Add(new Item(safePath, capOff, capSize, capUnpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    byte[] output = new byte[Size(capUnpacked, max)];
                    LzUnpack(packed, output, ctx.CancellationToken);
                    return output;
                }));
            }
            else
            {
                list.Add(new Item(safePath, entOff, entSize, entSize));
            }
            indexOffset += 0x20;
        }
        items = list;
        return list.Count > 0;
    }

    private static void LzUnpack(byte[] input, byte[] output, CancellationToken ct)
    {
        byte[] frame = new byte[0x1000];
        int framePos = 1;
        int src = 0;
        int dst = 0;
        int bit = 0;
        int ctl = 0;
        while (dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (bit == 0)
            {
                if (src >= input.Length) break;
                ctl = input[src++];
                bit = 0x80;
            }
            if ((ctl & bit) != 0)
            {
                if (src >= input.Length) break;
                byte b = input[src++];
                frame[framePos++ & 0xFFF] = b;
                output[dst++] = b;
            }
            else
            {
                if (src + 1 >= input.Length) break;
                int lo = input[src++];
                int hi = input[src++];
                int off = (hi >> 4) | (lo << 4);
                int count = Math.Min(2 + (hi & 0x0F), output.Length - dst);
                for (int i = 0; i < count; i++)
                {
                    byte v = frame[off++ & 0xFFF];
                    frame[framePos++ & 0xFFF] = v;
                    output[dst++] = v;
                }
            }
            bit >>= 1;
        }
        Require(dst == output.Length, "Truncated MicroVision ARC1 LZ stream.");
    }
}
