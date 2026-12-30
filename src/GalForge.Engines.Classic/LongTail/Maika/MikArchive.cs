namespace GalForge.Engines.Classic;

// Bell-Da's BLD family shares the MIK directory and contiguous data layout.
internal sealed class MaikaMik(bool bld) : LongTailArchive(bld ? "BellDa" : "Maika",
    bld ? "BLD" : "MIK01", bld ? [".dat"] : [".mik", ".dat"])
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 16 || s.Length < 16) return false;
        if (bld)
        {
            if (!Magic(s, "BLD0"u8) || Name(s.ReadBytesAt(4, 4)).TrimEnd('\x1a') is not ("0" or "1" or "12" or "3"))
                return false;
        }
        else if (!Magic(s, "MIK01\x1a\0"u8) && !Magic(s, "USG01\x1a\0"u8)) return false;
        long index = s.ReadUInt32LE(10);
        return index > 16 && Table(s, l, index, s.ReadInt16LE(8), 16) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long start = s.ReadUInt32LE(10), offset = 16;
        int minimumPacked = Magic(s, "USG01"u8) ? 15 : 14;
        int count = s.ReadInt16LE(8);
        for (int i = 0; i < count; i++)
        {
            long p = start + i * 16L;
            long length = s.ReadUInt32LE(p + 12);
            var item = FileAt(PathAt(s, p, 12), offset, length, 16, start);
            long packed = length >= 10 ? s.ReadUInt32LE(offset + 2) : 0;
            if (packed >= minimumPacked && packed <= length - 10 &&
                s.ReadUInt16LE(offset) is 0x3143 or 0x3144 or 0x3145 or 0x3146)
            {
                long payload = offset + 10;
                if (s.ReadUInt16LE(offset) == 0x3145)
                    item = item with { UnavailableReason = "Scrambled Maika E1 entry." };
                else
                    item = item with { Decode = ctx => DecodeEntry(s, payload, packed, ctx) };
            }
            yield return item;
            offset += length;
        }
    }

    private static byte[] DecodeEntry(IBinarySource s, long offset, long size, OperationContext c) =>
        DecodeBpr(ExpandLzss(s, offset, size, c), c);

    internal static byte[] DecodeBpr(byte[] data, OperationContext c)
    {
        int repeat = data.AsSpan().StartsWith("BPR01"u8) ? 1 : data.AsSpan().StartsWith("BPR02"u8) ? 3 : 0;
        if (repeat == 0) return data;

        long max = Math.Min(c.Limits.MaxExtractionBytes, c.Limits.MaxMemoryCacheBytes - data.Length);
        int Walk(byte[]? output)
        {
            int dst = 0;
            for (int p = 5; p < data.Length;)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int code = data[p++];
                if (code == 255) break;
                int count = I32(data, p);
                p += 4;
                Require(count > 0);
                int next = Size(dst + (long)count, max);
                int stored = code == repeat ? 1 : count;
                Bounds(p, stored, data.Length);
                if (output != null)
                {
                    for (int i = 0; i < count;)
                    {
                        c.CancellationToken.ThrowIfCancellationRequested();
                        int n = Math.Min(65536, count - i);
                        if (code == repeat) output.AsSpan(dst + i, n).Fill(data[p]);
                        else data.AsSpan(p + i, n).CopyTo(output.AsSpan(dst + i));
                        i += n;
                    }
                }
                dst = next;
                p += stored;
            }
            return dst;
        }

        byte[] result = new byte[Walk(null)];
        Walk(result);
        return result;
    }
}
