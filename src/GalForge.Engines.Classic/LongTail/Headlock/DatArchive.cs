// Format references (MIT): GARbro-Mod ArcFormats/Headlock/ArcDAT.cs (morkt).
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal sealed partial class HeadlockDatArchive()
    : ClassicArchive("archive.headlock.dat", "HEADLOCK DAT", "Headlock", ".dat")
{
    private const uint XorUncomp = 0x1F84C9AFu;
    private const uint XorComp = 0x9ED835ABu;

    [GeneratedRegex(@"^data[0-9]+\.dat$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatNameRegex();

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!DatNameRegex().IsMatch(Wave7Batch1Helper.BaseFileName(name))) return false;
        if (!LongTailProbe.Possible(s, l, 24)) return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid HEADLOCK DAT archive.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (!TryReadBlock(s, 0, l.MaxIndexBytes, ct, out byte[] index, out long indexPhysSize))
            return false;
        long dataStart = indexPhysSize;
        if (TryParseLayout(index, s, dataStart, 8, 4, l, ct, out items)) return true;
        return TryParseLayout(index, s, dataStart, 12, 8, l, ct, out items);
    }

    private static bool TryParseLayout(
        byte[] index, IBinarySource s, long dataStart, int headerSize, int addrOffset,
        ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        var list = new List<Item>();
        int pos = 0;
        while (pos + headerSize <= index.Length)
        {
            if ((list.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            uint nameLen = U32(index, pos);
            long addr = U32(index, pos + addrOffset);
            int namePos = pos + headerSize;
            if (nameLen == 0 || nameLen > 1024 || namePos + nameLen + 1 > index.Length) return false;

            long blockOff = checked(dataStart + addr);
            if (!TryReadBlockHeader(s, blockOff, out uint unpacked, out uint packed, out _)) return false;
            long payloadSize = packed != 0 ? packed : unpacked;
            if (blockOff + 12 + payloadSize > s.Length) return false;

            string rawName;
            try { rawName = Sjis.GetString(index, namePos, (int)nameLen); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath)) return false;

            long capOff = blockOff;
            long capPhys = 12L + payloadSize;
            uint capUnpacked = unpacked;
            list.Add(new Item(safePath, capOff, capPhys, capUnpacked, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                Require(TryReadBlock(s, capOff, max, ctx.CancellationToken, out byte[] data, out _),
                    "Malformed HEADLOCK data block.");
                return data;
            }));
            if (list.Count > l.MaxEntryCount) return false;
            pos = namePos + (int)nameLen + 1;
        }
        if (list.Count == 0 || pos != index.Length) return false;
        items = list;
        return true;
    }

    private static bool TryReadBlockHeader(
        IBinarySource s, long offset, out uint unpacked, out uint packed, out uint checksum)
    {
        unpacked = packed = checksum = 0;
        if (offset < 0 || offset + 12 > s.Length) return false;
        unpacked = s.ReadUInt32LE(offset) ^ XorUncomp;
        packed = s.ReadUInt32LE(offset + 4) ^ XorComp;
        checksum = s.ReadUInt32LE(offset + 8);
        if (unpacked > int.MaxValue || packed > int.MaxValue) return false;
        if (packed != 0 && checksum == 0) return false;
        return true;
    }

    private static bool TryReadBlock(
        IBinarySource s, long offset, long maxBytes, CancellationToken ct, out byte[] data, out long blockSize)
    {
        data = [];
        blockSize = 0;
        if (!TryReadBlockHeader(s, offset, out uint unpacked, out uint packed, out uint checksum))
            return false;
        long payloadSize = packed != 0 ? packed : unpacked;
        if (offset + 12 + payloadSize > s.Length) return false;
        if (payloadSize > maxBytes || unpacked > maxBytes) return false;
        blockSize = 12 + payloadSize;

        byte[] buf = Bytes(s, offset + 12, payloadSize, maxBytes, ct);
        if (checksum != 0)
        {
            byte key = CalcKey(checksum);
            for (int i = 0; i < buf.Length; i++)
            {
                if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                buf[i] ^= key;
            }
        }
        data = packed != 0
            ? Wave2.Lzss(buf, (int)unpacked, fill: 0, initPos: 0xFEE, ct)
            : buf;
        return true;
    }

    private static byte CalcKey(uint checksum)
    {
        int sum = (int)((checksum & 0xFF) + ((checksum >> 8) & 0xFF) + ((checksum >> 16) & 0xFF) + ((checksum >> 24) & 0xFF));
        byte key = (byte)(sum & 0xFF);
        return key == 0 ? (byte)0xAA : key;
    }
}
