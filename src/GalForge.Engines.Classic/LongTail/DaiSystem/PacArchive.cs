// Format references (MIT): GARbro-Mod ArcFormats/DaiSystem/ArcPAC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class DaiSystemPacArchive()
    : ClassicArchive("archive.daisystem.pac", "DAI System PAC", "DaiSystem", ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("DAI_SYSTEM_01000"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x16 || !Magic(s, "DAI_SYSTEM_01000"u8)) return false;
        int count = Wave7Batch4Helper.ReadUInt16BE(s, 0x10);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint indexSize = Wave7Batch4Helper.ReadUInt32BE(s, 0x12);
        return indexSize >= 6 && indexSize <= l.MaxIndexBytes && 0x16L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(Wave7Batch4Helper.ReadUInt16BE(s, 0x10), c.Limits.MaxEntryCount);
        int indexSize = Size(Wave7Batch4Helper.ReadUInt32BE(s, 0x12), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x16, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++)
            index[i] = unchecked((byte)(index[i] - (i + 0x28)));

        var raw = new List<(string Name, long Offset)>(count);
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int comma = Array.IndexOf(index, (byte)',', pos);
            Require(comma > pos && comma + 6 <= index.Length, "Malformed DAI System index entry.");
            string rawName = Sjis.GetString(index, pos, comma - pos);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath),
                "Invalid DAI System entry name.");
            long offset = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(comma + 1, 4));
            pos = comma + 6;
            raw.Add((safePath, offset));
        }

        var items = new List<Item>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            long off = raw[i].Offset;
            long end = i + 1 < raw.Count ? raw[i + 1].Offset : s.Length;
            Require(off >= 0x16L + indexSize && end >= off && end <= s.Length, "Invalid DAI System entry placement.");
            long size = end - off;
            long? unpacked = size;
            Func<OperationContext, byte[]>? decode = null;

            if (size >= 0x10 && Magic(s, "HA0"u8, off))
            {
                byte hdrLen = s.ReadUInt8(off + 3);
                long ha0Len = 0x10L + hdrLen;
                if (ha0Len < size)
                {
                    unpacked = Wave7Batch4Helper.ReadUInt32BE(s, off + 4);
                    long capOff = off;
                    long capSize = size;
                    decode = ctx => DecodeHa0(s, capOff, capSize, ctx);
                }
            }
            items.Add(new Item(raw[i].Name, off, size, unpacked, decode));
        }
        return items;
    }

    private static byte[] DecodeHa0(IBinarySource s, long offset, long size, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte hdrLen = s.ReadUInt8(offset + 3);
        long ha0Len = 0x10L + hdrLen;
        Require(ha0Len < size, "Invalid HA0 header length.");
        uint pattern = s.ReadUInt32LE(offset + 8);
        byte[] data = Bytes(s, offset + ha0Len, size - ha0Len, max, ctx.CancellationToken);

        while (pattern != 0)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            uint code = pattern >> 24;
            switch (code)
            {
                case 0:
                    break;
                case 2:
                    data = Decrypt2(data, ctx.CancellationToken);
                    break;
                case 3:
                    Decrypt3(data, ctx.CancellationToken);
                    break;
                case 4:
                    data = Unpack4(data, max, ctx.CancellationToken);
                    break;
                default:
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported HA0 cipher code {code}.");
            }
            pattern <<= 8;
        }
        return data;
    }

    private static byte[] Decrypt2(byte[] input, CancellationToken ct)
    {
        byte[] output = new byte[input.Length];
        int src = 0;
        for (int i = 0; i < 3; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (int dst = i; dst < output.Length; dst += 3)
                output[dst] = input[src++];
        }
        return output;
    }

    private static void Decrypt3(byte[] input, CancellationToken ct)
    {
        for (int i = 1; i < input.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            input[i] = unchecked((byte)(input[i] + input[i - 1]));
        }
    }

    private static byte[] Unpack4(byte[] input, long maxBytes, CancellationToken ct)
    {
        Require(input.Length >= 12, "Truncated HA0 LZ header.");
        int unpackedSize = Size(BinaryPrimitives.ReadInt32BigEndian(input.AsSpan(0, 4)), maxBytes);
        int ctlBytes = BinaryPrimitives.ReadInt32BigEndian(input.AsSpan(8, 4));
        Require(ctlBytes >= 0 && 12L + ctlBytes <= input.Length, "Invalid HA0 LZ control stream length.");

        byte[] output = new byte[unpackedSize];
        int ctl = 12;
        int ctlEnd = 12 + ctlBytes;
        int src = ctlEnd;
        int dst = 0;
        int bits = 2;
        while (dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            bits >>= 1;
            if (bits == 1)
            {
                Require(ctl < ctlEnd, "Truncated HA0 LZ control bytes.");
                bits = input[ctl++] | 0x100;
            }
            if ((bits & 1) == 0)
            {
                Require(src < input.Length, "Truncated HA0 LZ literal byte.");
                output[dst++] = input[src++];
            }
            else
            {
                Require(src + 1 < input.Length, "Truncated HA0 LZ backref.");
                int offset = input[src++];
                int count = Math.Min(input[src++], output.Length - dst);
                Require(offset > 0 && count > 0, "Invalid HA0 LZ match.");
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
        }
        return output;
    }
}
