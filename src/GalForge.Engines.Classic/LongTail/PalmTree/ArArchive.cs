// Format references (MIT): GARbro-Mod ArcFormats/PalmTree/ArcAR.cs (morkt).
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal sealed class PalmTreeArArchive()
    : ClassicArchive("archive.palmtree.ar", "PalmTree AR ZIP", "PalmTree", ".arc")
{
    private const uint EocdSig = 0x06055241u;  // "AR\x05\x06"
    private const uint CdSig = 0x02015241u;    // "AR\x01\x02"
    private const uint LocalSig = 0x04035241u; // "AR\x03\x04"

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 22 || l.MaxProbeBytes < 22) return false;
        if (Magic(s, "PK"u8)) return false; // Never hijack standard PKZIP.
        return TryFindEocd(s, l, out long cdOffset, out long cdSize, out int count) &&
               cdSize > 0 && count > 0 && cdOffset + cdSize <= s.Length &&
               s.ReadUInt32LE(cdOffset) == CdSig;
    }

    private static bool TryFindEocd(
        IBinarySource s, ResourceLimits l, out long cdOffset, out long cdSize, out int count)
    {
        cdOffset = cdSize = 0;
        count = 0;
        int searchLen = (int)Math.Min(Math.Min(65557L, l.MaxMemoryCacheBytes), s.Length);
        if (searchLen < 22) return false;
        byte[] tail = Bytes(s, s.Length - searchLen, searchLen, l.MaxMemoryCacheBytes);
        for (int i = searchLen - 22; i >= 0; i--)
        {
            if (tail[i] != (byte)'A' || U32(tail, i) != EocdSig) continue;
            int commentLen = U16(tail, i + 20);
            if (i + 22 + commentLen != searchLen) continue;
            int entryCount = U16(tail, i + 10);
            long dirSize = U32(tail, i + 12);
            long dirOff = U32(tail, i + 16);
            long eocdPos = s.Length - searchLen + i;
            if (entryCount <= 0 || entryCount > l.MaxEntryCount) continue;
            if (dirSize <= 0 || dirSize > l.MaxIndexBytes || dirOff + dirSize > eocdPos) continue;
            cdOffset = dirOff;
            cdSize = dirSize;
            count = entryCount;
            return true;
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryFindEocd(s, c.Limits, out long cdOffset, out long cdSize, out int count),
            "Invalid PalmTree AR archive.");
        byte[] cd = Bytes(s, cdOffset, cdSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        int pos = 0;

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 46 <= cd.Length && U32(cd, pos) == CdSig, "Invalid AR central directory record.");
            int flags = U16(cd, pos + 8);
            int method = U16(cd, pos + 10);
            long packed = U32(cd, pos + 20);
            long unpacked = U32(cd, pos + 24);
            int nameLen = U16(cd, pos + 28);
            int extraLen = U16(cd, pos + 30);
            int commentLen = U16(cd, pos + 32);
            long localOff = U32(cd, pos + 42);
            Require(pos + 46 + nameLen + extraLen + commentLen <= cd.Length, "Truncated AR central directory entry.");

            ReadOnlySpan<byte> nameBytes = cd.AsSpan(pos + 46, nameLen);
            string rawName = (flags & 0x0800) != 0 ? Utf8.GetString(nameBytes) : NameLenient(nameBytes);
            pos += 46 + nameLen + extraLen + commentLen;

            if (rawName.EndsWith('/') && unpacked == 0) continue;
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath),
                "Invalid AR entry path.");
            Bounds(localOff, 30, s.Length);
            Require(s.ReadUInt32LE(localOff) == LocalSig, "Invalid AR local file header.");
            int localNameLen = s.ReadUInt16LE(localOff + 26);
            int localExtraLen = s.ReadUInt16LE(localOff + 28);
            long dataOff = checked(localOff + 30 + localNameLen + localExtraLen);
            Bounds(dataOff, packed, s.Length);

            if (method == 0)
            {
                items.Add(new Item(safePath, dataOff, packed, unpacked));
            }
            else if (method == 8)
            {
                long capOff = dataOff, capPacked = packed, capUnpacked = unpacked;
                items.Add(new Item(safePath, capOff, capPacked, capUnpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(capUnpacked, max);
                    byte[] raw = Bytes(s, capOff, capPacked, max, ctx.CancellationToken);
                    using var deflate = new DeflateStream(new MemoryStream(raw, false), CompressionMode.Decompress);
                    byte[] output = new byte[outLen];
                    int readTotal = 0;
                    while (readTotal < outLen)
                    {
                        ctx.CancellationToken.ThrowIfCancellationRequested();
                        int got = deflate.Read(output, readTotal, Math.Min(65536, outLen - readTotal));
                        if (got == 0) break;
                        readTotal += got;
                    }
                    Require(readTotal == outLen, "Truncated AR deflate stream.");
                    return output;
                }));
            }
            else
            {
                items.Add(new Item(safePath, dataOff, packed, unpacked,
                    UnavailableReason: $"Unsupported AR compression method {method}."));
            }
        }
        return items;
    }
}
