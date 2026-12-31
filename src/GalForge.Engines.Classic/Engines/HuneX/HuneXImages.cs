// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// HuneX/ImageCBG.cs, ArcMZP.cs, Decoder.cs
namespace GalForge.Engines.Classic;

public sealed class HuneXCbgImageDecoder() : ClassicImage("image.hunex.cbg", "HuneX CBG", "HuneX", ".cbg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CompressedBG_MT\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x30 && s.Length >= 0x30 && Magic(s, "CompressedBG_MT\0"u8)
        && s.ReadUInt32LE(0x10) > 0 && s.ReadUInt32LE(0x14) > 0 && s.ReadUInt32LE(0x18) > 0
        && s.ReadInt32LE(0x1C) is 8 or 24 or 32;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int w = (int)U32(data, 0x10), ht = (int)U32(data, 0x14), stripeH = (int)U32(data, 0x18), bpp = I32(data, 0x1C);
        Pixels(w, ht, c.Limits);
        int pxSize = bpp / 8;
        int stride = w * pxSize;
        Require(stripeH > 0);
        int count = checked((ht + stripeH - 1) / stripeH);
        Bounds(0x30, checked((long)count * 4), data.Length);
        byte[] output = new byte[checked(stride * ht)];

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = checked((int)U32(data, 0x30 + i * 4));
            Bounds(pos, 4, data.Length);
            int sh = Math.Min(stripeH, ht - stripeH * i);
            int packedLen = Size(U32(data, pos), c.Limits.MaxMemoryCacheBytes);
            Require(packedLen > 0 && packedLen <= (long)stride * sh * 3 + 8);
            pos += 4;
            int[] weights = new int[256];
            for (int k = 0; k < 256; k++)
            {
                int val = 0, shift = 0;
                while (true)
                {
                    Bounds(pos, 1, data.Length);
                    byte b = data[pos++];
                    val |= (b & 0x7F) << shift;
                    shift += 7;
                    if ((b & 0x80) == 0 || shift >= 35) break;
                }
                Require(val >= 0);
                weights[k] = val;
            }
            byte[] packed = DecodeHuffman(weights, data, pos, packedLen);
            byte[] stripe = new byte[checked(stride * sh)];
            UnpackZeros(packed, stripe);
            for (int y = 0; y < sh; y++)
            for (int x = 0; x < w; x++)
            for (int p = 0; p < pxSize; p++)
            {
                int idx = y * stride + x * pxSize + p;
                int avg = 0;
                if (x > 0) avg += stripe[idx - pxSize];
                if (y > 0) avg += stripe[idx - stride];
                if (x > 0 && y > 0) avg /= 2;
                stripe[idx] += (byte)avg;
            }
            Buffer.BlockCopy(stripe, 0, output, i * stripeH * stride, stripe.Length);
        }
        byte[] rgba = pxSize switch
        {
            4 => ClassicWave4Helper.BgraToRgba(output, w, ht, stride),
            3 => ClassicWave4Helper.Bgr24ToRgba(output, w, ht, stride),
            _ => ClassicWave4Helper.Gray8ToRgba(output, w, ht, stride),
        };
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }

    private static byte[] DecodeHuffman(int[] weights, byte[] data, int pos, int outLen)
    {
        int[] w = new int[512];
        int[] c0 = new int[512];
        int[] c1 = new int[512];
        bool[] used = new bool[512];
        Array.Fill(c0, -1); Array.Fill(c1, -1);
        long totalWeight = 0;
        for (int i = 0; i < 256; i++) { w[i] = weights[i]; totalWeight += weights[i]; }
        Require(totalWeight is > 0 and <= int.MaxValue);
        int root = 255;
        for (int i = 256; i < 511 && totalWeight > 0; i++)
        {
            int m0 = -1, m1 = -1;
            for (int j = 0; j < i; j++)
            {
                if (w[j] == 0 || used[j]) continue;
                if (m0 < 0 || w[j] < w[m0]) { m1 = m0; m0 = j; }
                else if (m1 < 0 || w[j] < w[m1]) m1 = j;
            }
            if (m0 < 0) break;
            c0[i] = m0; used[m0] = true; w[i] = w[m0];
            if (m1 >= 0) { c1[i] = m1; used[m1] = true; w[i] += w[m1]; }
            root = i;
            if (w[i] >= totalWeight) break;
        }
        byte[] output = new byte[outLen];
        int bitBuf = 0, bitCnt = 0;
        for (int d = 0; d < outLen; d++)
        {
            int node = root;
            while (c0[node] >= 0 || c1[node] >= 0)
            {
                if (bitCnt == 0)
                {
                    Require(pos < data.Length, "Truncated CBG bitstream.");
                    bitBuf = data[pos++];
                    bitCnt = 8;
                }
                int bit = bitBuf & 1; bitBuf >>= 1; bitCnt--;
                node = bit > 0 ? c1[node] : c0[node];
                Require(node >= 0, "Invalid CBG Huffman code.");
            }
            output[d] = (byte)node;
        }
        return output;
    }

    private static void UnpackZeros(byte[] src, byte[] dst)
    {
        int si = 0, di = 0, zeroFlag = 0;
        while (di < dst.Length && si < src.Length)
        {
            int count = 0, shift = 0;
            while (si < src.Length)
            {
                byte b = src[si++];
                count |= (b & 0x7F) << shift;
                shift += 7;
                if ((b & 0x80) == 0 || shift >= 35) break;
            }
            Bounds(di, count, dst.Length);
            if (zeroFlag == 0)
            {
                Bounds(si, count, src.Length);
                Buffer.BlockCopy(src, si, dst, di, count);
                si += count;
            }
            zeroFlag ^= 1;
            di += count;
        }
        Require(di == dst.Length, "Truncated CBG stripe.");
    }
}

// HuneX MZP / MZX0 multi-frame image container
public sealed class HuneXMzpImageDecoder()
    : ClassicImage("image.hunex.mzp", "HuneX MZP", "HuneX", ".mzp")
{
    private readonly record struct MzpSlice(long Offset, long Size);

    private sealed class MzpHeader(
        int width,
        int height,
        int tileWidth,
        int tileHeight,
        int tileXCount,
        int tileYCount,
        int characteristics,
        int depth,
        int bpp,
        byte[]? paletteRgba,
        List<MzpSlice> tiles)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int TileWidth { get; } = tileWidth;
        public int TileHeight { get; } = tileHeight;
        public int TileXCount { get; } = tileXCount;
        public int TileYCount { get; } = tileYCount;
        public int Characteristics { get; } = characteristics;
        public int Depth { get; } = depth;
        public int Bpp { get; } = bpp;
        public byte[]? PaletteRgba { get; } = paletteRgba;
        public List<MzpSlice> Tiles { get; } = tiles;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("mrgd00"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 16 || s.Length < 24) return false;
        if (!Magic(s, "mrgd00"u8)) return false;
        int count = s.ReadInt16LE(6);
        if (count < 2 || count > l.MaxEntryCount) return false;
        long tableEnd = checked(8L * (count + 1));
        if (tableEnd > s.Length || tableEnd > l.MaxIndexBytes) return false;
        if (!TryReadSlice(s, 8, tableEnd, s.Length, out var infoSlice)) return false;
        if (infoSlice.Size < 16 || infoSlice.Offset + 16 > l.MaxProbeBytes) return false;
        int w = s.ReadUInt16LE(infoSlice.Offset);
        int h = s.ReadUInt16LE(infoSlice.Offset + 2);
        int tw = s.ReadUInt16LE(infoSlice.Offset + 4);
        int th = s.ReadUInt16LE(infoSlice.Offset + 6);
        int characteristics = s.ReadUInt16LE(infoSlice.Offset + 12);
        int depth = s.ReadUInt8(infoSlice.Offset + 14);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if (characteristics != 0x0C && (tw == 0 || th == 0 || tw > l.MaxImageDimension || th > l.MaxImageDimension))
            return false;
        return ResolveBpp(characteristics, depth) > 0;
    }

    private static bool TryReadSlice(IBinarySource s, long entryPos, long dataBase, long fileLength, out MzpSlice slice)
    {
        slice = default;
        if (entryPos + 8 > fileLength) return false;
        uint sectionOffset = s.ReadUInt16LE(entryPos);
        uint fileOffset = s.ReadUInt16LE(entryPos + 2);
        uint sizeBoundary = s.ReadUInt16LE(entryPos + 4);
        uint sizeLow = s.ReadUInt16LE(entryPos + 6);
        if (sizeBoundary == 0) return false;
        long off = checked(dataBase + (long)sectionOffset * 0x800L + fileOffset);
        long size = checked(((long)sizeBoundary - 1L) / 0x20L * 0x10000L + sizeLow);
        if (off < 0 || size < 0 || checked(off + size) > fileLength) return false;
        slice = new MzpSlice(off, size);
        return true;
    }

    private static int ResolveBpp(int characteristics, int depth)
    {
        if (characteristics == 1 && (depth & 0x0F) == 0) return 4;
        if (characteristics == 1 && (depth & 0x0F) == 1) return 8;
        if (characteristics == 8 && depth == 0x14) return 24;
        if ((characteristics == 0x0B && depth == 0x14) || (characteristics == 0x0C && depth == 0x11)) return 32;
        return 0;
    }

    private static MzpHeader ParseHeader(IBinarySource s, ResourceLimits l, CancellationToken ct)
    {
        int count = Size(s.ReadInt16LE(6), l.MaxEntryCount);
        Require(count >= 2, "MZP archive must contain metadata and at least one frame.");
        long tableEnd = checked(8L * (count + 1));
        Bounds(0, tableEnd, s.Length);
        Size(tableEnd, l.MaxIndexBytes);

        Require(TryReadSlice(s, 8, tableEnd, s.Length, out var infoSlice) && infoSlice.Size >= 16,
            "Invalid MZP metadata entry.");
        int width = s.ReadUInt16LE(infoSlice.Offset);
        int height = s.ReadUInt16LE(infoSlice.Offset + 2);
        int tileWidth = s.ReadUInt16LE(infoSlice.Offset + 4);
        int tileHeight = s.ReadUInt16LE(infoSlice.Offset + 6);
        int tileXCount = s.ReadUInt16LE(infoSlice.Offset + 8);
        int tileYCount = s.ReadUInt16LE(infoSlice.Offset + 10);
        int characteristics = s.ReadUInt16LE(infoSlice.Offset + 12);
        int depth = s.ReadUInt8(infoSlice.Offset + 14);
        int bpp = ResolveBpp(characteristics, depth);
        Require(bpp > 0, "Unsupported MZP pixel format.");
        Require(width > 0 && height > 0 && width <= l.MaxImageDimension && height <= l.MaxImageDimension,
            "Invalid MZP dimensions.");
        if (characteristics != 0x0C)
            Require(tileWidth > 0 && tileHeight > 0 && tileWidth <= l.MaxImageDimension && tileHeight <= l.MaxImageDimension,
                "Invalid MZP tile dimensions.");

        byte[]? paletteRgba = null;
        if (characteristics == 1)
        {
            int paletteEntries = (depth & 0x0F) == 1 ? 256 : 16;
            int paletteBytes = paletteEntries * 4;
            Require(16 + paletteBytes <= infoSlice.Size, "Truncated MZP palette.");
            byte[] rawPalette = new byte[0x400];
            byte[] readPal = Bytes(s, infoSlice.Offset + 16, paletteBytes, 0x400, ct);
            Buffer.BlockCopy(readPal, 0, rawPalette, 0, paletteBytes);
            if (depth is 0x11 or 0x91)
            {
                byte[] block = new byte[32];
                for (int i = 0; i < paletteEntries; i += 32)
                {
                    Buffer.BlockCopy(rawPalette, (i + 8) * 4, block, 0, 32);
                    Buffer.BlockCopy(rawPalette, (i + 16) * 4, rawPalette, (i + 8) * 4, 32);
                    Buffer.BlockCopy(block, 0, rawPalette, (i + 16) * 4, 32);
                }
            }
            for (int i = paletteEntries; i < 256; i++)
                rawPalette[i * 4 + 3] = 0xFF;
            paletteRgba = ConvertPaletteRgba(rawPalette);
        }

        var tiles = new List<MzpSlice>(count - 1);
        for (int i = 1; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Require(TryReadSlice(s, 8L * (i + 1), tableEnd, s.Length, out var tile),
                "MZP tile range outside container.");
            tiles.Add(tile);
        }

        return new MzpHeader(width, height, tileWidth, tileHeight, tileXCount, tileYCount,
            characteristics, depth, bpp, paletteRgba, tiles);
    }

    private static byte[] ConvertPaletteRgba(byte[] rawPalette)
    {
        byte[] rgba = new byte[rawPalette.Length];
        for (int i = 0; i < rawPalette.Length; i += 4)
        {
            rgba[i] = rawPalette[i];
            rgba[i + 1] = rawPalette[i + 1];
            rgba[i + 2] = rawPalette[i + 2];
            byte a = rawPalette[i + 3];
            rgba[i + 3] = (a & 0x80) == 0 ? (byte)(((a << 1) | (a >> 6)) & 0xFF) : (byte)0xFF;
        }
        return rgba;
    }

    private static byte[] UnpackMzx0(byte[] input, long maxBytes, CancellationToken ct)
    {
        Require(input.Length >= 4, "Truncated MZX0 header.");
        int outLen = Size(U32(input, 0), maxBytes);
        byte[] output = new byte[outLen];
        byte[] ring = new byte[128];
        int ringHead = 0;
        int src = 4;
        int dst = 0;
        int counter = 0;

        while (dst < outLen)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (counter <= 0) counter = 0x1000;
            Require(src < input.Length, "Truncated MZX0 stream.");
            byte flag = input[src++];
            int len = flag >> 2;
            switch (flag & 3)
            {
                case 0:
                {
                    byte b0 = 0, b1 = 0;
                    if (counter != 0x1000)
                    {
                        Require(dst >= 2, "Invalid MZX0 RLE state.");
                        b0 = output[dst - 2];
                        b1 = output[dst - 1];
                    }
                    int pairs = len + 1;
                    for (int i = 0; i < pairs && dst < outLen; i++)
                    {
                        output[dst++] = b0;
                        if (dst < outLen) output[dst++] = b1;
                    }
                    break;
                }
                case 1:
                {
                    Require(src < input.Length, "Truncated MZX0 backref.");
                    int dist = input[src++] * 2 + 2;
                    int byteLen = len * 2 + 2;
                    int refPos = dst - dist;
                    Require(refPos >= 0, "Invalid MZX0 backref offset.");
                    int copyLen = Math.Min(byteLen, outLen - dst);
                    for (int i = 0; i < copyLen; i++)
                        output[dst + i] = output[refPos + i];
                    dst += copyLen;
                    break;
                }
                case 2:
                {
                    int ringIdx = len * 2;
                    byte b0 = ring[ringIdx];
                    byte b1 = ring[ringIdx + 1];
                    output[dst++] = b0;
                    if (dst < outLen) output[dst++] = b1;
                    counter += len;
                    break;
                }
                default:
                {
                    int byteLen = len * 2 + 2;
                    Require(src + byteLen <= input.Length, "Truncated MZX0 literal.");
                    int copyLen = Math.Min(byteLen, outLen - dst);
                    Buffer.BlockCopy(input, src, output, dst, copyLen);
                    dst += copyLen;
                    for (int i = 0; i < byteLen; i++)
                    {
                        ring[ringHead] = input[src + i];
                        ringHead = (ringHead + 1) & 127;
                    }
                    src += byteLen;
                    break;
                }
            }
            counter -= len + 1;
        }
        return output;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var header = ParseHeader(s, c.Limits, c.CancellationToken);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "mzp";

        var images = new List<DecodedImage>(header.Tiles.Count);
        long usedBytes = 0;
        try
        {
            for (int i = 0; i < header.Tiles.Count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                var tile = header.Tiles[i];
                byte[] buffer;
                if (tile.Size >= 4 && Magic(s, "MZX0"u8, tile.Offset))
                {
                    byte[] packed = Bytes(s, tile.Offset + 4, tile.Size - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                    buffer = UnpackMzx0(packed, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                }
                else
                {
                    buffer = Bytes(s, tile.Offset, tile.Size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                }

                int w, h;
                byte[] rgba;
                if (header.Characteristics == 0x0C)
                {
                    Require(buffer.Length >= 0x20 + 0x400 && buffer.AsSpan(0, 4).SequenceEqual("HEP\0"u8),
                        "Invalid MZP HEP tile.");
                    w = Size(U32(buffer, 0x14), c.Limits.MaxImageDimension);
                    h = Size(U32(buffer, 0x18), c.Limits.MaxImageDimension);
                    int rgbaBytes = Pixels(w, h, c.Limits, usedBytes);
                    int indexBytes = checked(w * h);
                    Require(buffer.Length >= 0x20 + indexBytes + 0x400, "Truncated MZP HEP payload.");
                    byte[] rawPal = new byte[0x400];
                    Buffer.BlockCopy(buffer, 0x20 + indexBytes, rawPal, 0, 0x400);
                    byte[] pal = ConvertPaletteRgba(rawPal);
                    rgba = new byte[rgbaBytes];
                    for (int p = 0; p < indexBytes; p++)
                    {
                        int po = buffer[0x20 + p] * 4;
                        int d = p * 4;
                        rgba[d] = pal[po];
                        rgba[d + 1] = pal[po + 1];
                        rgba[d + 2] = pal[po + 2];
                        rgba[d + 3] = pal[po + 3];
                    }
                    usedBytes = checked(usedBytes + rgbaBytes);
                }
                else
                {
                    w = header.TileWidth;
                    h = header.TileHeight;
                    int rgbaBytes = Pixels(w, h, c.Limits, usedBytes);
                    int tilePixels = checked(w * h);
                    rgba = new byte[rgbaBytes];
                    switch (header.Bpp)
                    {
                        case 4:
                        {
                            int srcLen = (tilePixels + 1) / 2;
                            Require(buffer.Length >= srcLen, "Truncated 4bpp MZP tile.");
                            byte[] pal = header.PaletteRgba!;
                            int px = 0;
                            for (int k = 0; k < srcLen && px < tilePixels; k++)
                            {
                                byte v = buffer[k];
                                int po0 = (v & 0x0F) * 4;
                                int d0 = px++ * 4;
                                rgba[d0] = pal[po0];
                                rgba[d0 + 1] = pal[po0 + 1];
                                rgba[d0 + 2] = pal[po0 + 2];
                                rgba[d0 + 3] = pal[po0 + 3];
                                if (px < tilePixels)
                                {
                                    int po1 = (v >> 4) * 4;
                                    int d1 = px++ * 4;
                                    rgba[d1] = pal[po1];
                                    rgba[d1 + 1] = pal[po1 + 1];
                                    rgba[d1 + 2] = pal[po1 + 2];
                                    rgba[d1 + 3] = pal[po1 + 3];
                                }
                            }
                            break;
                        }
                        case 8:
                        {
                            Require(buffer.Length >= tilePixels, "Truncated 8bpp MZP tile.");
                            byte[] pal = header.PaletteRgba!;
                            for (int p = 0; p < tilePixels; p++)
                            {
                                int po = buffer[p] * 4;
                                int d = p * 4;
                                rgba[d] = pal[po];
                                rgba[d + 1] = pal[po + 1];
                                rgba[d + 2] = pal[po + 2];
                                rgba[d + 3] = pal[po + 3];
                            }
                            break;
                        }
                        case 24:
                        case 32:
                        {
                            int offStart = checked(tilePixels * 2);
                            int alphaStart = checked(tilePixels * 3);
                            int need = header.Bpp == 32 ? checked(tilePixels * 4) : alphaStart;
                            Require(buffer.Length >= need, "Truncated truecolor MZP tile.");
                            for (int p = 0; p < tilePixels; p++)
                            {
                                int pq = U16(buffer, p * 2);
                                byte offByte = buffer[offStart + p];
                                int d = p * 4;
                                rgba[d] = (byte)(((pq & 0xF800) >> 8) | ((offByte >> 5) & 7));
                                rgba[d + 1] = (byte)(((pq & 0x07E0) >> 3) | ((offByte >> 3) & 3));
                                rgba[d + 2] = (byte)(((pq & 0x001F) << 3) | (offByte & 7));
                                rgba[d + 3] = header.Bpp == 32 ? buffer[alphaStart + p] : (byte)255;
                            }
                            break;
                        }
                    }
                    usedBytes = checked(usedBytes + rgbaBytes);
                }

                int ox = 0, oy = 0;
                if (header.Characteristics != 0x0C && header.TileXCount > 0 && header.TileYCount > 0)
                {
                    ox = (i % header.TileXCount) * header.TileWidth;
                    oy = (i / header.TileXCount) * header.TileHeight;
                }
                images.Add(new DecodedImage(w, h, rgba)
                {
                    Name = $"{stem}#{i + 1:D3}",
                    OffsetX = ox,
                    OffsetY = oy,
                    CanvasWidth = header.Width,
                    CanvasHeight = header.Height
                });
            }
        }
        catch
        {
            foreach (var img in images) img.Dispose();
            throw;
        }

        return ValueTask.FromResult(new DecodedImageSet(images)
        {
            CanvasWidth = header.Width,
            CanvasHeight = header.Height
        });
    }
}
