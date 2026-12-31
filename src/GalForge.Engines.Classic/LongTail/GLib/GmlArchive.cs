// Format references (MIT): GARbro-Mod ArcFormats/GLib/ArcG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class GLibGmlArchive()
    : ClassicArchive("archive.glib.gml", "GLib GML", "GLib", ".g", ".xp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GML_ARC\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x14 || !Magic(s, "GML_ARC\0"u8))
            return false;
        long dataOffset = s.ReadUInt32LE(8);
        long unpackedSize = s.ReadUInt32LE(0x0C);
        long packedSize = s.ReadUInt32LE(0x10);
        return dataOffset >= 0x14 && dataOffset <= s.Length &&
               unpackedSize >= 260 && unpackedSize <= l.MaxIndexBytes &&
               packedSize > 0 && packedSize <= l.MaxIndexBytes &&
               0x14L + packedSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataOffset = s.ReadUInt32LE(8);
        int unpackedSize = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxIndexBytes);
        int packedSize = Size(s.ReadUInt32LE(0x10), c.Limits.MaxIndexBytes);
        Require(unpackedSize >= 260, "Invalid GLib GML index size.");
        byte[] packed = Bytes(s, 0x14, packedSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < packed.Length; i++) packed[i] ^= 0xFF;
        byte[] index = LzssUnpack(packed, unpackedSize, c.CancellationToken);

        byte[] key = index.AsSpan(0, 256).ToArray();
        int count = Size(I32(index, 256), c.Limits.MaxEntryCount);
        Require(count > 0, "Empty GLib GML archive.");

        int pos = 260;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, index.Length);
            int nameLen = I32(index, pos);
            pos += 4;
            Require(nameLen > 0 && nameLen <= 4096, "Invalid GLib GML entry name length.");
            Bounds(pos, nameLen + 12L, index.Length);
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos, nameLen));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                "Invalid GLib GML entry name.");
            pos += nameLen;
            long offset = checked(dataOffset + U32(index, pos));
            long size = U32(index, pos + 4);
            pos += 8;
            byte[] header = index.AsSpan(pos, 4).ToArray();
            pos += 4;
            Bounds(offset, size, s.Length);

            items.Add(new Item(safeName, offset, size, size, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                for (int j = header.Length; j < data.Length; j++)
                {
                    if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    data[j] = key[data[j]];
                }
                int copyLen = Math.Min(header.Length, data.Length);
                Buffer.BlockCopy(header, 0, data, 0, copyLen);
                return data;
            }));
        }
        return items;
    }

    private static byte[] LzssUnpack(ReadOnlySpan<byte> input, int unpackedSize, CancellationToken ct)
    {
        byte[] frame = new byte[0x1000];
        byte[] output = new byte[unpackedSize];
        int framePos = 0xFEE;
        int src = 0;
        int dst = 0;
        int ctl = 2;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            ctl >>= 1;
            if (ctl == 1)
            {
                if (src >= input.Length) break;
                ctl = input[src++] | 0x100;
            }
            if ((ctl & 1) != 0)
            {
                if (src >= input.Length) break;
                byte b = input[src++];
                output[dst++] = frame[framePos++ & 0xFFF] = b;
            }
            else
            {
                if (src + 2 > input.Length) break;
                int lo = input[src++];
                int hi = input[src++];
                int offset = ((hi & 0xF0) << 4) | lo;
                int count = Math.Min((~hi & 0xF) + 3, output.Length - dst);
                for (int i = 0; i < count; i++)
                {
                    byte v = frame[offset++ & 0xFFF];
                    frame[framePos++ & 0xFFF] = v;
                    output[dst++] = v;
                }
            }
        }
        return output;
    }
}
