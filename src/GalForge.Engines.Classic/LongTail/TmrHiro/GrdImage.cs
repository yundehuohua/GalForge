// Format reference (MIT): GARbro-Mod ArcFormats/Tmr-Hiro/ImageGRD.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TmrHiroGrdImage()
    : ClassicImage("image.tmrhiro.grd", "Tmr-Hiro GRD Image", "TmrHiro", ".grd")
{
    private const int HeaderSize = 0x20;

    private readonly record struct GrdMeta(
        int PackType, int Width, int Height, int Bpp, int OffsetX, int OffsetY,
        int AlphaSize, int RSize, int GSize, int BSize);

    private static bool TryReadMeta(IBinarySource s, ResourceLimits l, out GrdMeta meta)
    {
        meta = default;
        if (s.Length < HeaderSize || l.MaxProbeBytes < HeaderSize) return false;
        byte[] hdr = s.ReadBytesAt(0, HeaderSize);
        if (hdr[0] is not (1 or 2)) return false;
        if (hdr[1] is not (1 or 0xA1 or 0xA2)) return false;
        int bpp = U16(hdr, 6);
        if (bpp is not (24 or 32)) return false;
        int screenH = U16(hdr, 4);
        int left = U16(hdr, 8);
        int right = U16(hdr, 0x0A);
        int top = U16(hdr, 0x0C);
        int bottom = U16(hdr, 0x0E);
        int w = Math.Abs(right - left);
        int h = Math.Abs(bottom - top);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension ||
            (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        int alphaSize = I32(hdr, 0x10);
        int rSize = I32(hdr, 0x14);
        int gSize = I32(hdr, 0x18);
        int bSize = I32(hdr, 0x1C);
        if (alphaSize < 0 || rSize <= 0 || gSize <= 0 || bSize <= 0) return false;
        if (HeaderSize + (long)alphaSize + rSize + gSize + bSize != s.Length)
            return false;
        meta = new GrdMeta(hdr[1], w, h, bpp, left, screenH - bottom, alphaSize, rSize, gSize, bSize);
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadMeta(s, l, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadMeta(s, c.Limits, out var meta), "Invalid Tmr-Hiro GRD header.");
        int rgbaLen = Pixels(meta.Width, meta.Height, c.Limits);
        int channelSize = checked(meta.Width * meta.Height);
        long maxMem = c.Limits.MaxMemoryCacheBytes;

        byte[] rgba = new byte[rgbaLen];
        for (int i = 3; i < rgba.Length; i += 4)
            rgba[i] = 255;

        byte[] channel = new byte[channelSize];
        long pos = HeaderSize;
        if (meta.Bpp == 32 && meta.AlphaSize > 0)
        {
            UnpackChannel(s, pos, meta.AlphaSize, meta, channel, rgba, 3, maxMem, c.CancellationToken);
            pos += meta.AlphaSize;
        }
        UnpackChannel(s, pos, meta.RSize, meta, channel, rgba, 0, maxMem, c.CancellationToken);
        pos += meta.RSize;
        UnpackChannel(s, pos, meta.GSize, meta, channel, rgba, 1, maxMem, c.CancellationToken);
        pos += meta.GSize;
        UnpackChannel(s, pos, meta.BSize, meta, channel, rgba, 2, maxMem, c.CancellationToken);

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(meta.Width, meta.Height, rgba) { OffsetX = meta.OffsetX, OffsetY = meta.OffsetY }
        ]));
    }

    private static void UnpackChannel(
        IBinarySource s, long srcPos, int srcSize, GrdMeta meta,
        byte[] channel, byte[] rgba, int rgbaOffset, long maxMem, CancellationToken ct)
    {
        byte[] packed = Bytes(s, srcPos, srcSize, maxMem, ct);
        Array.Clear(channel);
        if (meta.PackType == 1)
        {
            UnpackRle(packed, channel, ct);
        }
        else
        {
            long maxHuff = Math.Min(maxMem, Math.Max(channel.LongLength * 2L + 1024L, 0x100000L));
            byte[] huffData = UnpackHuffman(packed, maxHuff, ct);
            if (meta.PackType == 0xA2)
                UnpackLz77(huffData, channel, ct);
            else
                UnpackRle(huffData, channel, ct);
        }

        int w = meta.Width;
        int h = meta.Height;
        int dst = rgbaOffset;
        for (int y = h - 1; y >= 0; y--)
        {
            int src = y * w;
            for (int x = 0; x < w; x++)
            {
                rgba[dst] = channel[src++];
                dst += 4;
            }
        }
    }

    private static void UnpackRle(ReadOnlySpan<byte> input, byte[] output, CancellationToken ct)
    {
        int src = 0, dst = 0;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int count = input[src++];
            if (count > 0x7F)
            {
                count &= 0x7F;
                Require(src < input.Length, "Truncated Tmr-Hiro GRD RLE value.");
                byte v = input[src++];
                Require(dst + count <= output.Length, "Tmr-Hiro GRD RLE overflow.");
                output.AsSpan(dst, count).Fill(v);
                dst += count;
            }
            else if (count > 0)
            {
                Require(src + count <= input.Length && dst + count <= output.Length, "Invalid Tmr-Hiro GRD RLE run.");
                input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
            }
        }
    }

    private static void UnpackLz77(ReadOnlySpan<byte> input, byte[] output, CancellationToken ct)
    {
        Require(input.Length >= 12, "Truncated Tmr-Hiro GRD LZ77 header.");
        byte special = input[8];
        int src = 12, dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated Tmr-Hiro GRD LZ77 stream.");
            byte b = input[src++];
            if (b == special)
            {
                Require(src < input.Length, "Truncated Tmr-Hiro GRD LZ77 offset.");
                byte offset = input[src++];
                if (offset != special)
                {
                    Require(src < input.Length, "Truncated Tmr-Hiro GRD LZ77 count.");
                    byte count = input[src++];
                    int dist = offset > special ? offset - 1 : offset;
                    Require(dist > 0, "Invalid Tmr-Hiro GRD LZ77 distance.");
                    Wave7Batch1Helper.CopyOverlapped(output, dst - dist, dst, count);
                    dst += count;
                }
                else
                {
                    output[dst++] = offset;
                }
            }
            else
            {
                output[dst++] = b;
            }
        }
    }

    private static byte[] UnpackHuffman(byte[] input, long maxBytes, CancellationToken ct)
    {
        Require(input.Length >= 8 + 256 * 4, "Truncated Tmr-Hiro GRD Huffman table.");
        int unpackedSize = Size(I32(input, 0), maxBytes);

        var nodes = new HuffmanNode[0x200];
        var tree = new List<int>(0x100);
        for (int i = 0; i < 0x100; i++)
        {
            nodes[i].Freq = U32(input, 8 + i * 4);
            AddNode(tree, nodes, i);
        }

        int lastNode = 0x100;
        while (tree.Count > 1)
        {
            int l = tree[0];
            tree.RemoveAt(0);
            int r = tree[0];
            tree.RemoveAt(0);
            nodes[lastNode].Freq = unchecked(nodes[l].Freq + nodes[r].Freq);
            nodes[lastNode].Left = l;
            nodes[lastNode].Right = r;
            AddNode(tree, nodes, lastNode++);
        }

        int pos = 8 + 256 * 4;
        int bitBuf = 0, bitCount = 0;
        int ReadBit()
        {
            if (bitCount == 0)
            {
                if (pos >= input.Length)
                    throw new EndOfStreamException("Truncated Tmr-Hiro GRD Huffman bitstream.");
                bitBuf = input[pos++];
                bitCount = 8;
            }
            int bit = bitBuf & 1;
            bitBuf >>= 1;
            bitCount--;
            return bit;
        }

        byte[] output = new byte[unpackedSize];
        for (int dst = 0; dst < unpackedSize; dst++)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int node = 0x1FE;
            while (node > 0xFF)
                node = ReadBit() != 0 ? nodes[node].Right : nodes[node].Left;
            output[dst] = (byte)node;
        }
        return output;
    }

    private static void AddNode(List<int> tree, HuffmanNode[] nodes, int index)
    {
        uint freq = nodes[index].Freq;
        int i = 0;
        for (; i < tree.Count; i++)
        {
            if (nodes[tree[i]].Freq > freq)
                break;
        }
        tree.Insert(i, index);
    }

    private struct HuffmanNode
    {
        public uint Freq;
        public int Left;
        public int Right;
    }
}
