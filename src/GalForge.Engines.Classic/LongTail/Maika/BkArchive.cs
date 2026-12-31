// Format references (MIT): GARbro-Mod ArcFormats/Maika/ArcBK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MaikaBkArchive()
    : ClassicArchive("archive.maika.bk", "Maika BK Archive", "Maika", ".dat", ".bk")
{
    private const int EntrySize = 0x110;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 16 || l.MaxProbeBytes < 8) return false;
        long indexOff = s.ReadUInt32LE(0);
        long indexSize = s.ReadUInt32LE(4);
        if (indexOff < 8 || indexSize < 4 || indexOff + indexSize != s.Length || indexSize > l.MaxIndexBytes)
            return false;

        try
        {
            int take = (int)Math.Min(indexSize, Math.Min(512, l.MaxIndexBytes));
            byte[] packedPrefix = Bytes(s, indexOff, take, 512);
            byte[] prefix = UnpackLzBits(packedPrefix, 4 + EntrySize, CancellationToken.None, allowTruncated: true);
            if (prefix.Length < 4 + EntrySize) return false;
            int count = I32(prefix, 0);
            if (count <= 0 || count > l.MaxEntryCount) return false;
            uint off = U32(prefix, 4);
            uint sz = U32(prefix, 8);
            if (off < 8 || (long)off + sz > indexOff) return false;
            string firstName = Wave7Batch4Helper.ReadCString(prefix.AsSpan(16, 0x104));
            return Wave7Batch1Helper.IsStrictFileName(firstName);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = s.ReadUInt32LE(0);
        long indexSize = s.ReadUInt32LE(4);
        Require(indexOff >= 8 && indexSize >= 4 && indexOff + indexSize == s.Length, "Invalid Maika BK header.");
        byte[] packed = Bytes(s, indexOff, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] index = UnpackLzBits(packed, c.Limits.MaxIndexBytes, c.CancellationToken, allowTruncated: false);
        Require(index.Length >= 4, "Truncated Maika BK index.");
        int count = Size(I32(index, 0), c.Limits.MaxEntryCount);
        Require(4L + (long)count * EntrySize <= index.Length, "Truncated Maika BK entries.");

        var items = new List<Item>(count);
        int pos = 4;
        for (int i = 0; i < count; i++, pos += EntrySize)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            long offset = U32(index, pos);
            uint size = U32(index, pos + 4);
            uint unpacked = U32(index, pos + 8);
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos + 12, 0x104));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                "Invalid Maika BK entry name.");
            Bounds(offset, size, s.Length);
            bool packedEntry = size != unpacked;
            bool isGpa = Path.GetExtension(safeName).Equals(".gpa", StringComparison.OrdinalIgnoreCase);
            Func<OperationContext, byte[]>? decode = !packedEntry
                ? null
                : ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(unpacked, max);
                    byte[] raw = Bytes(s, offset, size, max, ctx.CancellationToken);
                    byte[] data = UnpackLzBits(raw, outLen, ctx.CancellationToken, allowTruncated: false, exactSize: outLen);
                    if (isGpa)
                    {
                        for (int j = 0; j < data.Length; j++) data[j] ^= 0xFF;
                    }
                    return data;
                };
            items.Add(new Item(safeName, offset, size, unpacked, decode));
        }
        return items;
    }

    internal static byte[] UnpackLzBits(
        ReadOnlySpan<byte> input, long maxBytes, CancellationToken ct, bool allowTruncated, int exactSize = -1)
    {
        byte[] frame = new byte[0x400];
        int framePos = 1;
        int bitPos = 0;
        long totalBits = (long)input.Length * 8;
        static int ReadBits(ReadOnlySpan<byte> src, ref int pos, long limit, int count)
        {
            if (pos + count > limit) return -1;
            int val = 0;
            for (int i = 0; i < count; i++, pos++)
                val = (val << 1) | ((src[pos >> 3] >> (7 - (pos & 7))) & 1);
            return val;
        }

        using var ms = exactSize > 0 ? new MemoryStream(exactSize) : new MemoryStream();
        long written = 0;
        while (exactSize < 0 || written < exactSize)
        {
            if ((written & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int flag = ReadBits(input, ref bitPos, totalBits, 1);
            if (flag < 0) break;
            if (flag != 0)
            {
                int b = ReadBits(input, ref bitPos, totalBits, 8);
                if (b < 0) break;
                if (++written > maxBytes || written > Array.MaxLength)
                {
                    if (allowTruncated) return ms.ToArray();
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Maika BK output exceeds limit.");
                }
                frame[framePos++ & 0x3FF] = (byte)b;
                ms.WriteByte((byte)b);
            }
            else
            {
                int offset = ReadBits(input, ref bitPos, totalBits, 10);
                if (offset < 0) break;
                int count = ReadBits(input, ref bitPos, totalBits, 5);
                if (count < 0) break;
                count += 2;
                for (int i = 0; i < count && (exactSize < 0 || written < exactSize); i++)
                {
                    byte v = frame[offset++ & 0x3FF];
                    if (++written > maxBytes || written > Array.MaxLength)
                    {
                        if (allowTruncated) return ms.ToArray();
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Maika BK output exceeds limit.");
                    }
                    frame[framePos++ & 0x3FF] = v;
                    ms.WriteByte(v);
                }
            }
        }
        return ms.ToArray();
    }
}
