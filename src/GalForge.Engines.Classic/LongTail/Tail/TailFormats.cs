// Format references (MIT): GARbro-Mod ArcFormats/Tail/ArcCAF.cs & ImageCFP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TailCafArchive()
    : LongTailArchive("Tail", "CAF", ".caf")
{
    private const uint PrenSig = 0x4E455250u; // "PREN"
    private const uint Cfp0Sig = 0x30504643u; // "CFP0"
    private const uint HpSig = 0x00005048u;   // "HP"
    private const uint RpSig = 0x00005052u;   // "RP"

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CAF0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 0x1C || !Magic(s, "CAF0"u8)) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint indexOff = s.ReadUInt32LE(0x0C);
        uint indexSize = s.ReadUInt32LE(0x10);
        uint namesOff = s.ReadUInt32LE(0x14);
        uint namesSize = s.ReadUInt32LE(0x18);
        if (indexSize < (long)count * 0x14L || indexSize > l.MaxIndexBytes || namesSize > l.MaxIndexBytes) return false;
        return (long)indexOff + indexSize <= s.Length && (long)namesOff + namesSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        uint indexOff = s.ReadUInt32LE(0x0C);
        uint indexSize = s.ReadUInt32LE(0x10);
        uint namesOff = s.ReadUInt32LE(0x14);
        uint namesSize = s.ReadUInt32LE(0x18);
        Require(count > 0 && indexSize >= (long)count * 0x14L, "Invalid Tail CAF index.");
        Size(indexSize, c.Limits.MaxIndexBytes);
        Size(namesSize, c.Limits.MaxIndexBytes);
        Bounds(indexOff, indexSize, s.Length);
        Bounds(namesOff, namesSize, s.Length);

        byte[] index = Bytes(s, indexOff, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] names = Bytes(s, namesOff, namesSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        long dataOffset = checked((long)namesOff + namesSize);
        var dirMap = new Dictionary<int, string>();
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x14;
            int dirNameOff = I32(index, p + 4);
            int nameOff = I32(index, p + 8);
            Require(nameOff >= 0 && nameOff < names.Length, "Invalid Tail CAF name offset.");
            string entryName = Name(names.AsSpan(nameOff));
            if (dirNameOff >= 0)
            {
                Require(dirNameOff < names.Length, "Invalid Tail CAF directory offset.");
                if (!dirMap.TryGetValue(dirNameOff, out string? dirName))
                {
                    dirName = Name(names.AsSpan(dirNameOff)).Replace('\\', '/').Trim('/');
                    dirMap[dirNameOff] = dirName;
                }
                if (dirName.Length > 0)
                    entryName = $"{dirName}/{entryName}";
            }
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid Tail CAF entry name.");
            long offset = checked(dataOffset + U32(index, p + 0x0C));
            long size = U32(index, p + 0x10);
            Bounds(offset, size, s.Length);

            items.Add(new Item(entryName, offset, size, Decode: ctx => DecodeEntry(s, offset, size, ctx)));
        }
        return items;
    }

    private static byte[] DecodeEntry(IBinarySource s, long offset, long size, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
        for (int layer = 0; layer < 8 && data.Length >= 4; layer++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            uint sig = U32(data, 0);
            byte[]? next = sig switch
            {
                RpSig or PrenSig => UnpackPren(data, max, ctx.CancellationToken),
                Cfp0Sig => UnpackCfp0(data, max, ctx.CancellationToken),
                HpSig => UnpackHp(data, max, ctx.CancellationToken),
                _ => null
            };
            if (next is null) break;
            data = next;
        }
        return data;
    }

    private static byte[] UnpackPren(byte[] input, long max, CancellationToken ct)
    {
        Require(input.Length >= 16, "Truncated Tail PREN header.");
        int unpackedSize = Size(I32(input, 8), max);
        byte rleCode = input[12];
        byte[] output = new byte[unpackedSize];
        int src = 16;
        int dst = 0;
        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte v = input[src++];
            if (v == rleCode)
            {
                Require(src < input.Length, "Truncated Tail PREN run count.");
                int count = input[src++];
                byte fill = rleCode;
                if (count > 2)
                {
                    Require(src < input.Length, "Truncated Tail PREN run value.");
                    fill = input[src++];
                }
                Require((long)dst + count <= output.Length, "Tail PREN output overflow.");
                output.AsSpan(dst, count).Fill(fill);
                dst += count;
            }
            else
            {
                output[dst++] = v;
            }
        }
        return output;
    }

    private static byte[] UnpackCfp0(byte[] input, long max, CancellationToken ct)
    {
        Require(input.Length >= 12, "Truncated Tail CFP0 header.");
        int unpackedSize = Size(I32(input, 8), max);
        byte[] output = new byte[unpackedSize];
        int src = 12;
        int dst = 0;
        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int cmd = input[src++];
            int count;
            switch (cmd)
            {
                case 0:
                    Require(src < input.Length, "Truncated Tail CFP0 literal count.");
                    count = input[src++];
                    Require(src + count <= input.Length && dst + count <= output.Length, "Tail CFP0 literal overflow.");
                    Buffer.BlockCopy(input, src, output, dst, count);
                    src += count;
                    break;
                case 1:
                    Require(src + 4 <= input.Length, "Truncated Tail CFP0 long literal count.");
                    count = I32(input, src);
                    src += 4;
                    Require(count >= 0 && (long)src + count <= input.Length && (long)dst + count <= output.Length,
                        "Tail CFP0 long literal overflow.");
                    Buffer.BlockCopy(input, src, output, dst, count);
                    src += count;
                    break;
                case 2:
                {
                    Require(src + 2 <= input.Length, "Truncated Tail CFP0 fill.");
                    count = input[src++];
                    byte v = input[src++];
                    Require(dst + count <= output.Length, "Tail CFP0 fill overflow.");
                    output.AsSpan(dst, count).Fill(v);
                    break;
                }
                case 3:
                {
                    Require(src + 5 <= input.Length, "Truncated Tail CFP0 long fill.");
                    count = I32(input, src);
                    src += 4;
                    byte v = input[src++];
                    Require(count >= 0 && (long)dst + count <= output.Length, "Tail CFP0 long fill overflow.");
                    output.AsSpan(dst, count).Fill(v);
                    break;
                }
                case 6:
                    Require(src + 4 <= input.Length, "Truncated Tail CFP0 back-reference.");
                    int backOff = U16(input, src);
                    count = U16(input, src + 2);
                    src += 4;
                    Require(backOff > 0 && dst - backOff >= 0 && (long)dst + count <= output.Length,
                        "Invalid Tail CFP0 back-reference.");
                    Wave7Batch1Helper.CopyOverlapped(output, dst - backOff, dst, count);
                    break;
                case 15:
                    return output;
                default:
                    throw new InvalidDataException($"Unknown Tail CFP0 opcode {cmd}.");
            }
            dst += count;
        }
        return output;
    }

    private static byte[] UnpackHp(byte[] input, long max, CancellationToken ct)
    {
        Require(input.Length >= 24, "Truncated Tail HP header.");
        int unpackedSize = Size(I32(input, 8), max);
        int rootToken = I32(input, 12);
        int nodeCount = I32(input, 16);
        int packedCount = I32(input, 20);
        Require(rootToken is >= 0 and < 0x200 && packedCount >= 0 && packedCount <= unpackedSize,
            "Invalid Tail HP header parameters.");
        int totalNodes = checked(nodeCount + rootToken - 0xFF);
        Require(totalNodes is >= 0 and <= 0x200, "Invalid Tail HP node count.");

        int[] treeNodes = new int[0x400];
        Array.Fill(treeNodes, -1);
        int src = 24;
        for (int i = 0; i < totalNodes; i++)
        {
            Require(src + 12 <= input.Length, "Truncated Tail HP tree.");
            int node = I32(input, src);
            int left = I32(input, src + 4);
            int right = I32(input, src + 8);
            src += 12;
            Require(node is >= 0 and < 0x200, "Tail HP node index out of range.");
            Require(left is >= -1 and < 0x200 && right is >= -1 and < 0x200, "Tail HP child index out of range.");
            treeNodes[node * 2] = left;
            treeNodes[node * 2 + 1] = right;
        }

        byte[] output = new byte[unpackedSize];
        byte bits = 0;
        byte bitMask = 0;
        for (int i = 0; i < packedCount; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int symbol = rootToken;
            int depth = 0;
            while (symbol is >= 0 and < 0x200 && treeNodes[symbol * 2] != -1)
            {
                Require(++depth <= 512, "Tail HP Huffman depth exceeded.");
                if (bitMask == 0)
                {
                    Require(src < input.Length, "Truncated Tail HP bitstream.");
                    bits = input[src++];
                    bitMask = 0x80;
                }
                int branch = (bits & bitMask) != 0 ? 1 : 0;
                symbol = treeNodes[symbol * 2 + branch];
                bitMask >>= 1;
            }
            Require(symbol is >= 0 and <= 0xFF, "Invalid Tail HP decoded symbol.");
            output[i] = (byte)symbol;
        }
        return output;
    }
}

internal sealed class TailCfpImage()
    : ClassicImage("image.tail.cfp", "Tail CFP", "Tail", ".cfp")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x20424552u], MagicWordsLE: [0x5242]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 0x1C) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig != 0x20424552u && (sig & 0xFFFFu) != 0x5242u) return false;
        uint w = s.ReadUInt32LE(0x14);
        uint h = s.ReadUInt32LE(0x18);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        long alignedW = ((long)w + 1) & ~1L;
        long packed = alignedW * h * 3L;
        return 0x1CL + packed <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int width = Size(s.ReadUInt32LE(0x14), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(0x18), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(width, height, c.Limits);
        int alignedW = (width + 1) & ~1;
        int total = checked(alignedW * height);
        int packedSize = checked(total * 3);
        Require(0x1CL + packedSize <= s.Length, "Truncated Tail CFP image.");
        byte[] input = Bytes(s, s.Length - packedSize, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaLen];

        int src1 = 0;
        int src2 = total / 2;
        int src3 = total;
        int src4 = src2 + total;
        int src5 = total * 2;
        int src6 = src5 + total / 2;
        for (int y = height - 1; y >= 0; y--)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int dstRow = y * width * 4;
            for (int x = 0; x < alignedW; x += 2)
            {
                byte b0 = (byte)((input[src2] & 0x0F) | (input[src1] << 4));
                byte b1 = (byte)((input[src1++] & 0xF0) | (input[src2++] >> 4));
                byte g0 = (byte)((input[src4] & 0x0F) | (input[src3] << 4));
                byte g1 = (byte)((input[src3++] & 0xF0) | (input[src4++] >> 4));
                byte r0 = (byte)((input[src6] & 0x0F) | (input[src5] << 4));
                byte r1 = (byte)((input[src5++] & 0xF0) | (input[src6++] >> 4));

                int d0 = dstRow + x * 4;
                rgba[d0] = r0;
                rgba[d0 + 1] = g0;
                rgba[d0 + 2] = b0;
                rgba[d0 + 3] = 255;
                if (x + 1 < width)
                {
                    int d1 = d0 + 4;
                    rgba[d1] = r1;
                    rgba[d1 + 1] = g1;
                    rgba[d1 + 2] = b1;
                    rgba[d1 + 3] = 255;
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}

internal sealed class TailCfp2Image()
    : ClassicImage("image.tail.cfp2", "Tail CFP REB2", "Tail", ".cfp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("REB2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20 || !Magic(s, "REB2"u8)) return false;
        int startPos = s.ReadInt32LE(0x10);
        if (startPos < 0x36) return false;
        int w = s.ReadInt32LE(0x14);
        int h = s.ReadInt32LE(0x18);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        long dataLen = (long)w * h * 4L;
        if (dataLen > l.MaxDecodedImageBytes) return false;
        long dataOff = 0x20L + dataLen > s.Length ? 0x1CL : 0x20L + s.ReadInt32LE(0x1C);
        return dataOff >= 0x1C && dataOff + dataLen <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int width = Size(s.ReadInt32LE(0x14), c.Limits.MaxImageDimension);
        int height = Size(s.ReadInt32LE(0x18), c.Limits.MaxImageDimension);
        int dataLen = Pixels(width, height, c.Limits);
        long dataOff = 0x20L + dataLen > s.Length ? 0x1CL : checked(0x20L + s.ReadInt32LE(0x1C));
        Require(dataOff >= 0x1C, "Invalid Tail REB2 data offset.");
        Bounds(dataOff, dataLen, s.Length);
        byte[] input = Bytes(s, dataOff, dataLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[dataLen];

        int total = width * height;
        int b = 0, g = total, r = total * 2, a = total * 3;
        for (int y = height - 1; y >= 0; y--)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int dst = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                rgba[dst++] = input[r++];
                rgba[dst++] = input[g++];
                rgba[dst++] = input[b++];
                rgba[dst++] = input[a++];
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}
