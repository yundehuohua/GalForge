namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for DirectDraw Surface (DDS) textures: DXT1/DXT3/DXT5 (BC1/BC2/BC3)
/// and uncompressed 8/16/24/32-bit masked pixel formats. Outputs straight-alpha RGBA8888.
/// </summary>
public sealed class DdsImageDecoder()
    : ClassicImage("image.dds", "DirectDraw Surface Image", "DirectDraw", ".dds")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("DDS "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 132 || !Magic(s, "DDS "u8) || s.ReadUInt32LE(4) != 124) return false;
        int height = s.ReadInt32LE(12), width = s.ReadInt32LE(16);
        if (width <= 0 || height <= 0 || width > limits.MaxImageDimension || height > limits.MaxImageDimension)
            return false;
        if ((ulong)width * (ulong)height * 4UL > (ulong)limits.MaxDecodedImageBytes) return false;
        if (s.ReadUInt32LE(76) != 32) return false;
        uint flags = s.ReadUInt32LE(80);
        if ((flags & 0x04) != 0)
            return Magic(s, "DXT1"u8, 84) || Magic(s, "DXT3"u8, 84) || Magic(s, "DXT5"u8, 84);
        if ((flags & 0x40) == 0) return false;
        int bpp = s.ReadInt32LE(88);
        return bpp is 8 or 16 or 24 or 32 && (s.ReadUInt32LE(92) | s.ReadUInt32LE(96) | s.ReadUInt32LE(100)) != 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] src = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int height = I32(src, 12), width = I32(src, 16);
        int size = Pixels(width, height, c.Limits);
        uint flags = U32(src, 80);
        uint fourCc = U32(src, 84);
        var rgba = new byte[size];

        if ((flags & 0x04) != 0)
        {
            DecodeBlocks(src, 128, width, height, fourCc, rgba, c.CancellationToken);
        }
        else
        {
            int bpp = I32(src, 88);
            Require(src.Length >= 128L + (long)width * height * ((bpp + 7) / 8), "DDS pixel data is truncated.");
            int rMask = (int)U32(src, 92), gMask = (int)U32(src, 96), bMask = (int)U32(src, 100), aMask = (int)U32(src, 104);
            int step = (bpp + 7) / 8;
            long pos = 128;
            for (int y = 0; y < height; y++)
            {
                if ((y & 0x3F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                for (int x = 0; x < width; x++)
                {
                    uint pixel = step switch
                    {
                        1 => src[pos],
                        2 => BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan((int)pos, 2)),
                        3 => (uint)(src[pos] | src[pos + 1] << 8 | src[pos + 2] << 16),
                        _ => BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan((int)pos, 4))
                    };
                    pos += step;
                    int dst = (y * width + x) * 4;
                    rgba[dst] = Channel(pixel, (uint)rMask);
                    rgba[dst + 1] = Channel(pixel, (uint)gMask);
                    rgba[dst + 2] = Channel(pixel, (uint)bMask);
                    rgba[dst + 3] = aMask == 0 ? (byte)255 : Channel(pixel, (uint)aMask);
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    internal static void DecodeDxtBlocksInternal(byte[] src, long pos, int width, int height, uint fourCc, byte[] rgba,
        CancellationToken ct) => DecodeBlocks(src, pos, width, height, fourCc, rgba, ct);

    private static void DecodeBlocks(byte[] src, long pos, int width, int height, uint fourCc, byte[] rgba,
        CancellationToken ct)
    {
        int blockBytes = fourCc == 0x31545844u ? 8 : 16; // 'DXT1' / 'DXT3' / 'DXT5'
        int blocksX = (width + 3) / 4, blocksY = (height + 3) / 4;
        long required = pos + (long)blocksX * blocksY * blockBytes;
        Require(required <= src.Length, "DDS compressed texture data is truncated.");
        Span<byte> block = stackalloc byte[16];
        Span<byte> palette = stackalloc byte[16];
        Span<byte> alphas = stackalloc byte[16];
        for (int by = 0; by < blocksY; by++)
        {
            if ((by & 0x1F) == 0) ct.ThrowIfCancellationRequested();
            for (int bx = 0; bx < blocksX; bx++)
            {
                src.AsSpan((int)pos, blockBytes).CopyTo(block);
                pos += blockBytes;
                int colorOffset;
                if (fourCc == 0x31545844u) // DXT1
                {
                    DecodeColorBlock(block, 0, palette, allowTransparent: true);
                    DecodeIndices(block, 4, palette, rgba, width, height, bx * 4, by * 4, default);
                }
                else if (fourCc == 0x33545844u) // DXT3
                {
                    for (int i = 0; i < 8; i++)
                    {
                        alphas[i * 2] = (byte)((block[i] & 0x0F) * 17);
                        alphas[i * 2 + 1] = (byte)((block[i] >> 4) * 17);
                    }
                    colorOffset = 8;
                    DecodeColorBlock(block, colorOffset, palette, allowTransparent: false);
                    DecodeIndices(block, colorOffset + 4, palette, rgba, width, height, bx * 4, by * 4, alphas);
                }
                else if (fourCc == 0x35545844u) // DXT5
                {
                    DecodeAlphaBlock(block, alphas);
                    colorOffset = 8;
                    DecodeColorBlock(block, colorOffset, palette, allowTransparent: false);
                    DecodeIndices(block, colorOffset + 4, palette, rgba, width, height, bx * 4, by * 4, alphas);
                }
            }
        }
    }

    private static void DecodeColorBlock(ReadOnlySpan<byte> block, int offset, Span<byte> palette, bool allowTransparent)
    {
        int c0 = block[offset] | block[offset + 1] << 8;
        int c1 = block[offset + 2] | block[offset + 3] << 8;
        Expand565(c0, palette.Slice(0, 4));
        Expand565(c1, palette.Slice(4, 4));
        bool fourColor = c0 > c1 || !allowTransparent;
        for (int i = 0; i < 3; i++)
        {
            palette[8 + i] = fourColor
                ? (byte)((2 * palette[i] + palette[4 + i]) / 3)
                : (byte)((palette[i] + palette[4 + i]) / 2);
            palette[12 + i] = fourColor
                ? (byte)((palette[i] + 2 * palette[4 + i]) / 3)
                : (byte)0;
        }
        palette[11] = 255;
        palette[15] = allowTransparent && !fourColor ? (byte)0 : (byte)255;
    }

    private static void DecodeIndices(ReadOnlySpan<byte> block, int offset, ReadOnlySpan<byte> palette, byte[] rgba,
        int width, int height, int originX, int originY, ReadOnlySpan<byte> alphas)
    {
        uint map = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(offset, 4));
        for (int y = 0; y < 4; y++)
        {
            int py = originY + y;
            if (py >= height) break;
            for (int x = 0; x < 4; x++)
            {
                int code = (int)((map >> ((y * 4 + x) * 2)) & 3);
                int px = originX + x;
                if (px >= width) continue;
                int dst = (py * width + px) * 4;
                rgba[dst] = palette[code * 4];
                rgba[dst + 1] = palette[code * 4 + 1];
                rgba[dst + 2] = palette[code * 4 + 2];
                rgba[dst + 3] = alphas.Length == 16 ? alphas[y * 4 + x] : palette[code * 4 + 3];
            }
        }
    }

    private static void DecodeAlphaBlock(ReadOnlySpan<byte> block, Span<byte> alphas)
    {
        int a0 = block[0], a1 = block[1];
        var lut = new int[8];
        lut[0] = a0;
        lut[1] = a1;
        if (a0 > a1)
        {
            for (int i = 2; i < 8; i++) lut[i] = ((8 - i) * a0 + (i - 1) * a1) / 7;
        }
        else
        {
            for (int i = 2; i < 6; i++) lut[i] = ((6 - i) * a0 + (i - 1) * a1) / 5;
            lut[6] = 0;
            lut[7] = 255;
        }
        ulong bits = 0;
        for (int i = 0; i < 6; i++) bits |= (ulong)block[2 + i] << (i * 8);
        for (int i = 0; i < 16; i++) alphas[i] = (byte)lut[(bits >> (i * 3)) & 7];
    }

    private static void Expand565(int color, Span<byte> dst)
    {
        int r = (color >> 11) & 0x1F, g = (color >> 5) & 0x3F, b = color & 0x1F;
        dst[0] = (byte)((r << 3) | (r >> 2));
        dst[1] = (byte)((g << 2) | (g >> 4));
        dst[2] = (byte)((b << 3) | (b >> 2));
        dst[3] = 255;
    }

    private static byte Channel(uint pixel, uint mask)
    {
        if (mask == 0) return 0;
        int shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
        uint max = mask >> shift;
        uint value = (pixel & mask) >> shift;
        return (byte)((value * 255 + max / 2) / max);
    }

    private static int I32(byte[] b, int p) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p, 4));
    private static uint U32(byte[] b, int p) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p, 4));
}
