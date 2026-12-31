// Format references (MIT): GARbro-Mod ArcFormats/NekoSDK/ArcPAK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class NekoSdkPakArchive()
    : ClassicArchive("archive.nekosdk.pak", "NekoSDK NEKOPACK4", "NekoSDK", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("NEKOPACK4"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x16 || l.MaxProbeBytes < 0x0E || !Magic(s, "NEKOPACK4"u8)) return false;
        byte ver = s.ReadUInt8(9);
        long indexOff, indexEnd;
        if (ver == (byte)'A')
        {
            indexOff = 0x0E;
            indexEnd = indexOff + s.ReadUInt32LE(0x0A);
        }
        else if (ver == (byte)'S')
        {
            indexOff = 0x0A;
            indexEnd = indexOff + s.ReadUInt32LE(0x0A) + 12L;
        }
        else
        {
            return false;
        }
        return indexEnd > indexOff && indexEnd <= s.Length && indexEnd - indexOff <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte ver = s.ReadUInt8(9);
        long indexOff, indexEnd;
        if (ver == (byte)'A')
        {
            indexOff = 0x0E;
            indexEnd = checked(indexOff + s.ReadUInt32LE(0x0A));
        }
        else if (ver == (byte)'S')
        {
            indexOff = 0x0A;
            indexEnd = checked(indexOff + s.ReadUInt32LE(0x0A) + 12L);
        }
        else
        {
            throw new InvalidDataException("Unsupported NEKOPACK4 variant.");
        }
        Size(indexEnd - indexOff, c.Limits.MaxIndexBytes);
        Bounds(indexOff, indexEnd - indexOff, s.Length);

        var items = new List<Item>();
        byte[] nameBuf = new byte[0x100];
        long pos = indexOff;
        while (pos + 4 <= indexEnd)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint nameLen = s.ReadUInt32LE(pos);
            pos += 4;
            if (nameLen == 0) break;
            Require(nameLen <= nameBuf.Length && pos + nameLen + 8 <= indexEnd, "Invalid NEKOPACK4 entry name.");
            s.ReadExactlyAt(pos, nameBuf.AsSpan(0, (int)nameLen));
            pos += nameLen;

            int key = 0;
            for (int i = 0; i < nameLen; i++)
                key = unchecked(key + unchecked((sbyte)nameBuf[i]));
            string rawName = Wave7Batch4Helper.ReadCString(nameBuf.AsSpan(0, (int)nameLen));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                "Invalid NEKOPACK4 entry path.");

            long offset = s.ReadUInt32LE(pos) ^ unchecked((uint)key);
            uint size = s.ReadUInt32LE(pos + 4) ^ unchecked((uint)key);
            pos += 8;
            Bounds(offset, size, s.Length);
            long? unpacked = size >= 8 ? s.ReadUInt32LE(offset + size - 4) : null;

            long capOff = offset;
            uint capSize = size;
            items.Add(new Item(safeName, capOff, capSize, unpacked, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                uint eKey = capSize / 8 + 0x22;
                int headLen = (int)Math.Min(4, capSize);
                int bodyLen = capSize >= 8 ? (int)(capSize - 8) : 0;
                byte[] packed = new byte[Size(headLen + bodyLen, max)];
                s.ReadExactlyAt(capOff, packed.AsSpan(0, headLen));
                for (int i = 0; i < headLen; i++)
                {
                    packed[i] ^= (byte)eKey;
                    eKey <<= 3;
                }
                if (bodyLen > 0)
                    s.ReadExactlyAt(capOff + 4, packed.AsSpan(headLen, bodyLen));
                return Wave7Batch4Helper.UnpackZlibBounded(packed, max, ctx.CancellationToken);
            }));
            Size(items.Count, c.Limits.MaxEntryCount);
        }
        Require(items.Count > 0, "Empty NEKOPACK4 archive.");
        return items;
    }
}
