// Format reference (MIT): GARbro-Mod ArcFormats/SuperNekoX/ArcGPC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SuperNekoXGpcArchive()
    : ClassicArchive("archive.supernekox.gpc", "SuperNekoX GPC7", "SuperNekoX", ".gpc")
{
    private readonly record struct GpcRecord(string Path, long Offset, long Size, long UnpackedSize, bool IsPacked);

    private static bool TryReadRecords(string name, IBinarySource s, ResourceLimits l, CancellationToken ct, out List<GpcRecord> records)
    {
        records = [];
        if (s.Length < 16 || l.MaxProbeBytes < 12 || !Magic(s, "Gpc7"u8))
            return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 4L;
        if (indexBytes > l.MaxIndexBytes) return false;
        long dataOffset = 8L + indexBytes;
        if (dataOffset > s.Length) return false;

        string baseName = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        var list = new List<GpcRecord>(count);
        long nextOff = s.ReadUInt32LE(8);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long entryOff = nextOff;
            nextOff = i + 1 < count ? s.ReadUInt32LE(12L + i * 4L) : s.Length;
            if (entryOff < dataOffset || nextOff < entryOff + 8 || nextOff > s.Length)
                return false;

            long packedSize = s.ReadUInt32LE(entryOff);
            long unpackedSize = s.ReadUInt32LE(entryOff + 4);
            long payloadOff = entryOff + 8;
            bool isPacked = packedSize != 0;
            long payloadSize = isPacked ? packedSize : unpackedSize;
            if (payloadOff > nextOff - payloadSize) return false;

            string entryName = $"{baseName}#{i:D4}";
            if (!isPacked && payloadSize >= 4)
            {
                byte[] head = s.ReadBytesAt(payloadOff, (int)Math.Min(12, payloadSize));
                uint sig = U32(head, 0);
                string ext = sig is 0x020000u or 0x0A0000u ? ".tga" : Wave2.DetectExt(head);
                if (ext != ".bin") entryName += ext;
            }
            list.Add(new GpcRecord(entryName, payloadOff, payloadSize, unpackedSize, isPacked));
        }
        records = list;
        return records.Count > 0;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadRecords(name, s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadRecords(name, s, c.Limits, c.CancellationToken, out var records), "Invalid GPC7 archive.");
        foreach (var rec in records)
        {
            yield return new Item(rec.Path, rec.Offset, rec.Size, rec.UnpackedSize, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, rec.Offset, rec.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                if (rec.IsPacked)
                {
                    int outLen = Size(rec.UnpackedSize, max);
                    byte[] unpacked = new byte[outLen];
                    UnpackEntry(data, unpacked, ctx.CancellationToken);
                    data = unpacked;
                }
                if (data.Length > 4 && data.Length < 0x10000)
                {
                    int stage2Unpacked = U16(data, 0);
                    int stage2Packed = U16(data, 2);
                    if (stage2Packed == data.Length - 4 && stage2Unpacked > 0)
                    {
                        int out2Len = Size(stage2Unpacked, max);
                        byte[] out2 = new byte[out2Len];
                        UnpackLz77(data.AsSpan(4, stage2Packed), out2, ctx.CancellationToken);
                        data = out2;
                    }
                }
                return data;
            }, SkipOpenIntegrityCheck: true);
        }
    }

    private static void UnpackEntry(ReadOnlySpan<byte> input, byte[] output, CancellationToken ct)
    {
        int src = 0;
        int dst = 0;
        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            if (ctl >= 0x20)
            {
                int count, offset;
                if (ctl >= 0x80)
                {
                    Require(src < input.Length, "Truncated GPC7 match.");
                    count = (ctl >> 5) & 3;
                    offset = ((ctl & 0x1F) << 8) | input[src++];
                }
                else if ((ctl & 0x60) == 0x20)
                {
                    offset = (ctl >> 2) & 7;
                    count = ctl & 3;
                }
                else if ((ctl & 0x60) == 0x40)
                {
                    Require(src + 1 < input.Length, "Truncated GPC7 extended match.");
                    offset = ((ctl & 0x1F) << 8) | input[src++];
                    count = input[src++] + 4;
                }
                else
                {
                    Require(src + 4 < input.Length, "Truncated GPC7 long match.");
                    offset = ((ctl & 0x1F) << 8) | input[src++];
                    count = (input[src] << 24) | (input[src + 1] << 16) | (input[src + 2] << 8) | input[src + 3];
                    src += 4;
                    Require(count >= 0, "Invalid GPC7 long match count.");
                }
                count = Math.Min(count + 3, output.Length - dst);
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset - 1, dst, count);
                dst += count;
            }
            else
            {
                int count;
                if (ctl < 0x1D)
                {
                    count = ctl + 1;
                }
                else if (ctl == 0x1D)
                {
                    Require(src < input.Length, "Truncated GPC7 literal length.");
                    count = input[src++] + 0x1E;
                }
                else if (ctl == 0x1E)
                {
                    Require(src + 1 < input.Length, "Truncated GPC7 literal length.");
                    count = ((input[src] << 8) | input[src + 1]) + 286;
                    src += 2;
                }
                else
                {
                    Require(src + 3 < input.Length, "Truncated GPC7 literal length.");
                    count = (input[src] << 24) | (input[src + 1] << 16) | (input[src + 2] << 8) | input[src + 3];
                    src += 4;
                    Require(count >= 0, "Invalid GPC7 literal length.");
                }
                count = Math.Min(count, output.Length - dst);
                Require(src + count <= input.Length, "Truncated GPC7 literal run.");
                input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
            }
        }
    }

    private static void UnpackLz77(ReadOnlySpan<byte> input, byte[] output, CancellationToken ct)
    {
        int src = 0, dst = 0, mask = 0, bits = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            mask >>= 1;
            if (mask == 0)
            {
                if (src >= input.Length) break;
                bits = input[src++];
                mask = 0x80;
            }
            if ((bits & mask) != 0)
            {
                Require(src + 1 < input.Length, "Truncated GPC7 secondary LZ77 match.");
                int count = input[src++];
                int offset = (input[src++] << 4) | (count >> 4);
                count = Math.Min((count & 0x0F) + 3, output.Length - dst);
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset - 1, dst, count);
                dst += count;
            }
            else
            {
                Require(src < input.Length, "Truncated GPC7 secondary LZ77 literal.");
                output[dst++] = input[src++];
            }
        }
    }
}
