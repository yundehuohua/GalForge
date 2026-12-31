// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// FAVORITE ACPXPK ('ACPXPK01' / 'ACP_PK.1', optional 'acp\0' MSB LZW)
public sealed class FavoriteAcpxpkArchiveFormat()
    : ClassicArchive("archive.fvp.acpxpk", "FAVORITE ACPXPK", "FAVORITE / FVP", ".bin")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("ACPX"u8, 0), U32("ACP_"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 12 + 0x28 || limits.MaxProbeBytes < 12 + 0x28) return false;
        if (!Magic(s, "ACPXPK01"u8) && !Magic(s, "ACP_PK.1"u8)) return false;
        int count = s.ReadInt32LE(8);
        long indexBytes = count * 0x28L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        if (12L + indexBytes > s.Length) return false;
        byte[] first = s.ReadBytesAt(12, 0x28);
        if (!Wave6Batch2.IsCleanCString(first.AsSpan(0, 0x20), false, out _)) return false;
        long off = U32(first, 0x20);
        long size = U32(first, 0x24);
        return checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 0x28L, c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 12, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x28)
        {
            Require(Wave6Batch2.IsCleanCString(index.AsSpan(p, 0x20), false, out string entryName), "Invalid ACPXPK entry name.");
            long off = U32(index, p + 0x20);
            long size = U32(index, p + 0x24);
            Bounds(off, size, s.Length);
            if (size > 8 && Magic(s, "acp\0"u8, off))
            {
                byte[] lenBuf = Bytes(s, off + 4, 4, 4, c.CancellationToken);
                int unpacked = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
                Require(unpacked >= 0, "Invalid ACPXPK unpacked size.");
                items.Add(new Item(entryName, off, size, unpacked, ctx =>
                {
                    int outLen = Size(unpacked, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, off + 8, size - 8, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return UnpackLzw(packed, outLen, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new Item(entryName, off, size));
            }
        }
        return items;
    }

    private static byte[] UnpackLzw(byte[] input, int unpackedSize, CancellationToken ct)
    {
        byte[] output = new byte[unpackedSize];
        int[] dict = new int[0x8900];
        int tokenWidth = 9;
        int dictPos = 0;
        int dst = 0;
        int srcPos = 0;
        ulong bitBuf = 0;
        int bitCount = 0;

        int ReadBits(int width)
        {
            while (bitCount < width)
            {
                if (srcPos >= input.Length) return -1;
                bitBuf = (bitBuf << 8) | input[srcPos++];
                bitCount += 8;
            }
            bitCount -= width;
            ulong mask = (1UL << width) - 1UL;
            return (int)((bitBuf >> bitCount) & mask);
        }

        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int token = ReadBits(tokenWidth);
            Require(token >= 0, "Unexpected end of ACPXPK LZW stream.");
            if (token == 0x100) break;
            if (token == 0x101)
            {
                tokenWidth++;
                Require(tokenWidth <= 24, "Invalid ACPXPK LZW code width.");
            }
            else if (token == 0x102)
            {
                tokenWidth = 9;
                dictPos = 0;
            }
            else
            {
                Require(dictPos < dict.Length, "ACPXPK LZW dictionary overflow.");
                dict[dictPos++] = dst;
                if (token < 0x100)
                {
                    output[dst++] = (byte)token;
                }
                else
                {
                    int idx = token - 0x103;
                    Require(idx >= 0 && idx < dictPos && idx + 1 < dict.Length, "Invalid ACPXPK LZW code.");
                    int src = dict[idx];
                    int count = Math.Min(output.Length - dst, dict[idx + 1] - src + 1);
                    Require(count >= 0 && src >= 0 && src < dst, "Invalid ACPXPK LZW copy range.");
                    for (int k = 0; k < count; k++)
                        output[dst + k] = output[src + k];
                    dst += count;
                }
            }
        }
        return output;
    }
}
