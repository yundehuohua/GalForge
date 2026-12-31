// Format references (MIT): GARbro-Mod ArcFormats/Speed/ArcARC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SpeedRecArchive()
    : ClassicArchive("archive.speed.rec", "Speed REC", "Speed", ".arc", ".rec")
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bmp", ".png", ".jpg", ".jpeg", ".tga", ".gif"
    };

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 0x34) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid Speed REC archive.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits limits, CancellationToken ct, out List<Item> items)
    {
        items = [];
        uint recLen = s.ReadUInt32LE(0);
        int recCount = s.ReadInt32LE(4);
        int count = s.ReadInt32LE(8);
        if (recLen is < 0x10 or > 0x200) return false;
        if (count <= 0 || count > limits.MaxEntryCount || recCount < count) return false;
        long nameTableBytes = (long)recLen * (recCount + 2L);
        if (nameTableBytes > limits.MaxIndexBytes || 0x10L + nameTableBytes + 0x10L > s.Length)
            return false;

        long offsetTableHdr = 0x10L + nameTableBytes;
        uint recLen2 = s.ReadUInt32LE(offsetTableHdr);
        int recCount2 = s.ReadInt32LE(offsetTableHdr + 4);
        int count2 = s.ReadInt32LE(offsetTableHdr + 8);
        if (recLen2 != 4 || count2 != count || recCount2 < count) return false;
        long offTableBytes = (long)recLen2 * (recCount2 + 2L);
        if (nameTableBytes + offTableBytes > limits.MaxIndexBytes) return false;
        long dataOffset = offsetTableHdr + 0x10L + offTableBytes + 4L;
        if (dataOffset > s.Length) return false;

        byte[] nameTable = Bytes(s, 0x10, (long)count * recLen, limits.MaxIndexBytes, ct);
        byte[] offTable = Bytes(s, offsetTableHdr + 0x10L, (long)count * 4L, limits.MaxIndexBytes, ct);

        var rawList = new List<(string Name, long RawOff, bool IsImage)>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            string rawName = Wave7Batch4Helper.ReadCString(nameTable.AsSpan(i * (int)recLen, (int)recLen));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName))
                return false;
            long rawOff = dataOffset + U32(offTable, i * 4);
            bool isImage = ImageExtensions.Contains(Path.GetExtension(safeName));
            long headerSize = isImage ? 16 : 4;
            if (rawOff < dataOffset || rawOff + headerSize > s.Length)
                return false;
            rawList.Add((safeName, rawOff, isImage));
        }

        var list = new List<Item>(count);
        foreach (var (safeName, rawOff, isImage) in rawList)
        {
            if (isImage)
            {
                int w = s.ReadInt32LE(rawOff);
                int h = s.ReadInt32LE(rawOff + 4);
                long unpacked = s.ReadUInt32LE(rawOff + 8);
                long packed = s.ReadUInt32LE(rawOff + 12);
                long payloadOff = rawOff + 16;
                if (w <= 0 || h <= 0 || w > limits.MaxImageDimension || h > limits.MaxImageDimension)
                    return false;
                if ((long)w * h * 4 > limits.MaxDecodedImageBytes || unpacked < (long)w * h * 4)
                    return false;
                if (payloadOff + packed > s.Length)
                    return false;

                string outName = Path.ChangeExtension(safeName, ".png");
                list.Add(new Item(outName, payloadOff, packed, unpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] raw = Bytes(s, payloadOff, packed, max, ctx.CancellationToken);
                    int outLen = Size(unpacked, max);
                    byte[] pixels = LzUnpack(raw, outLen, ctx.CancellationToken);
                    int needed = Pixels(w, h, ctx.Limits);
                    Require(pixels.Length >= needed, "Speed REC image payload is truncated.");
                    byte[] rgba = new byte[needed];
                    Buffer.BlockCopy(pixels, 0, rgba, 0, needed);
                    ClassicWave4Helper.BgraToRgbaInPlace(rgba);
                    return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                }));
            }
            else
            {
                long size = s.ReadUInt32LE(rawOff);
                long payloadOff = rawOff + 4;
                if (payloadOff + size > s.Length) return false;
                list.Add(new Item(safeName, payloadOff, size, size));
            }
        }
        items = list;
        return list.Count > 0;
    }

    private static byte[] LzUnpack(ReadOnlySpan<byte> input, int unpackedSize, CancellationToken ct)
    {
        byte[] output = new byte[unpackedSize];
        int src = 0;
        int dst = 0;
        int bitBuf = 0;
        int bitCount = 0;

        static int GetBits(ReadOnlySpan<byte> data, ref int src, ref int bitBuf, ref int bitCount, int n)
        {
            while (bitCount < n)
            {
                if (src >= data.Length) return -1;
                bitBuf = (bitBuf << 8) | data[src++];
                bitCount += 8;
            }
            bitCount -= n;
            return (bitBuf >> bitCount) & ((1 << n) - 1);
        }

        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = GetBits(input, ref src, ref bitBuf, ref bitCount, 1);
            if (ctl < 0) break;
            if (ctl == 0)
            {
                int b = GetBits(input, ref src, ref bitBuf, ref bitCount, 8);
                if (b < 0) break;
                output[dst++] = (byte)b;
            }
            else
            {
                int offset = GetBits(input, ref src, ref bitBuf, ref bitCount, 8);
                int count = GetBits(input, ref src, ref bitBuf, ref bitCount, 8);
                if (offset <= 0 || count < 0) break;
                count = Math.Min(count, output.Length - dst);
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
        }
        return output;
    }
}
