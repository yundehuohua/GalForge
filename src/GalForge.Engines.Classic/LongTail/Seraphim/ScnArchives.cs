// Format reference (MIT): GARbro-Mod ArcFormats/Seraphim/ArcSCN.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class SeraphimLz
{
    internal static byte[] Decompress(ReadOnlySpan<byte> input, long maxBytes, CancellationToken ct)
    {
        Require(input.Length >= 4, "Truncated Seraphim LZ header.");
        int unpackedSize = Size(I32(input, 0), maxBytes);
        byte[] data = new byte[unpackedSize];
        int src = 4;
        int dst = 0;

        while (dst < unpackedSize)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Unexpected end of Seraphim LZ stream.");
            int ctl = input[src++];
            if ((ctl & 0x80) != 0)
            {
                Require(src < input.Length, "Truncated Seraphim LZ match.");
                byte lo = input[src++];
                int offset = (((ctl << 3) | (lo >> 5)) & 0x3FF) + 1;
                int count = (lo & 0x1F) + 1;
                Wave7Batch1Helper.CopyOverlapped(data, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                int count = ctl + 1;
                Require(src + count <= input.Length && dst + count <= unpackedSize, "Invalid Seraphim LZ literal run.");
                input.Slice(src, count).CopyTo(data.AsSpan(dst, count));
                src += count;
                dst += count;
            }
        }
        return data;
    }
}

internal sealed class SeraphimScnArchive()
    : LongTailArchive("Seraphim", "SCN", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Wave7Batch1Helper.BaseFileName(name).Equals("SCNPAC.DAT", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!LongTailProbe.Possible(s, l, 12))
            return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (count + 1L) * 4L;
        if (indexBytes > l.MaxIndexBytes || 4L + indexBytes > s.Length) return false;

        long prev = s.ReadUInt32LE(4);
        if (prev < 4L + indexBytes || prev > s.Length) return false;
        for (int i = 1; i <= count; i++)
        {
            long next = s.ReadUInt32LE(4L + i * 4L);
            if (next < prev || next > s.Length) return false;
            prev = next;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long tableEnd = Table(s, c.Limits, 4, count + 1, 4);
        long prev = s.ReadUInt32LE(4);
        Require(prev >= tableEnd && prev <= s.Length, "Invalid SCNPAC base offset.");
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long next = s.ReadUInt32LE(8L + i * 4L);
            Require(next >= prev && next <= s.Length, "Invalid SCNPAC entry range.");
            long offset = prev;
            long size = next - prev;
            prev = next;
            yield return new Item($"{i:D5}", offset, size, size, ctx => DecodeEntry(s, offset, size, ctx),
                SkipOpenIntegrityCheck: true);
        }
    }

    private static byte[] DecodeEntry(IBinarySource s, long offset, long size, OperationContext ctx)
    {
        if (size == 0) return [];
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] raw = Bytes(s, offset, size, max, ctx.CancellationToken);
        if (raw.Length < 4) return raw;
        uint sig = U32(raw, 0);
        if (sig == 1 && raw.Length >= 5 && raw[4] == 0x78)
            return Wave7Batch4Helper.UnpackZlibBounded(raw.AsSpan(4), max, ctx.CancellationToken);

        ReadOnlySpan<byte> lzInput = raw;
        if (sig < 4 || (sig & 0xFF000000u) != 0)
        {
            if ((sig & 0xFF) == 0x78)
                lzInput = Wave7Batch4Helper.UnpackZlibBounded(raw, max, ctx.CancellationToken);
            else
                return raw;
        }
        try
        {
            return SeraphimLz.Decompress(lzInput, max, ctx.CancellationToken);
        }
        catch (Exception ex) when (BadInput(ex))
        {
            return raw;
        }
    }
}

internal sealed class SeraphimScn95Archive()
    : LongTailArchive("Seraphim", "SCN95", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Wave7Batch1Helper.BaseFileName(name).Equals("SCNPAC.DAT", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!LongTailProbe.Possible(s, l, 12))
            return false;
        long offset = s.ReadUInt32LE(0);
        if (offset < 4 || (offset & 3) != 0 || offset >= s.Length) return false;
        int count = (int)(offset / 4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (4L * count > l.MaxIndexBytes || 4L + offset > s.Length) return false;

        long cur = offset + 4L;
        for (int i = 0; i < count; i++)
        {
            long size = s.ReadUInt32LE(4L + i * 4L);
            if (size == 0 || cur > s.Length - size) return false;
            cur += size;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long offset = s.ReadUInt32LE(0);
        int count = Size(offset / 4, c.Limits.MaxEntryCount);
        Table(s, c.Limits, 4, count, 4);
        long cur = offset + 4L;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long size = s.ReadUInt32LE(4L + i * 4L);
            Require(size > 0, "Zero-sized SCN95 entry.");
            Bounds(cur, size, s.Length);
            long entryOff = cur;
            cur += size;
            yield return new Item($"{i:D5}", entryOff, size, size, ctx => DecodeEntry(s, entryOff, size, ctx),
                SkipOpenIntegrityCheck: true);
        }
    }

    private static byte[] DecodeEntry(IBinarySource s, long offset, long size, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] raw = Bytes(s, offset, size, max, ctx.CancellationToken);
        if (raw.Length < 4) return raw;
        uint sig = U32(raw, 0);
        if (sig < 4 || (sig & 0xFF000000u) != 0)
            return raw;
        try
        {
            return SeraphimLz.Decompress(raw, max, ctx.CancellationToken);
        }
        catch (Exception ex) when (BadInput(ex))
        {
            return raw;
        }
    }
}
