// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Numerics;

namespace GalForge.Engines.Classic;

// CRI Middleware GXT texture (MAGIC, supports UBC3 / DXT5 swizzled + linear)
public sealed class CriGxtImageDecoder()
    : ClassicImage("image.cri.gxt", "CRI GXT Texture", "CRIWARE", ".gxt")
{
    private const uint FormatUbc3 = 0x87000000u;
    private const uint TypeLinear = 0x60000000u;

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x00545847u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x40) return false;
        if (s.ReadUInt32LE(0) != 0x00545847u || s.ReadInt32LE(4) != 0x10000003) return false;
        uint texFormat = s.ReadUInt32LE(0x34);
        if (texFormat != FormatUbc3) return false;
        int w = s.ReadUInt16LE(0x38), h = s.ReadUInt16LE(0x3A);
        long texOff = s.ReadUInt32LE(0x20), texLen = s.ReadUInt32LE(0x24);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes &&
               texLen >= 16 && texOff + texLen <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x40, 0x40, c.CancellationToken);
        uint texOff = U32(hdr, 0x20);
        int texLen = Size(U32(hdr, 0x24), c.Limits.MaxMemoryCacheBytes);
        uint texType = U32(hdr, 0x30);
        uint texFormat = U32(hdr, 0x34);
        int width = U16(hdr, 0x38);
        int height = U16(hdr, 0x3A);
        if (texFormat != FormatUbc3)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported GXT format 0x{texFormat:X8}.");
        int rgbaLen = Pixels(width, height, c.Limits);
        byte[] tex = Bytes(s, texOff, texLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int blocksX = (width + 3) / 4;
        int blocksY = (height + 3) / 4;
        byte[] linearBlocks;
        if (texType == TypeLinear)
        {
            linearBlocks = tex;
        }
        else
        {
            linearBlocks = new byte[checked(blocksX * blocksY * 16)];
            int src = 0;
            for (int by = 0; by < blocksY; by++)
            {
                if ((by & 0x1F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                for (int bx = 0; bx < blocksX; bx++)
                {
                    Require(src + 16 <= tex.Length, "Truncated GXT swizzled texture.");
                    GetSwizzledCoords(bx, by, blocksX, blocksY, out int px, out int py);
                    if (px < blocksX && py < blocksY)
                        Buffer.BlockCopy(tex, src, linearBlocks, (py * blocksX + px) * 16, 16);
                    src += 16;
                }
            }
        }
        byte[] rgba = new byte[rgbaLen];
        DdsImageDecoder.DecodeDxtBlocksInternal(linearBlocks, 0, width, height, 0x35545844u, rgba, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static void GetSwizzledCoords(int origX, int origY, int width, int height, out int trX, out int trY)
    {
        if (width == 0) width = 16;
        if (height == 0) height = 16;
        int i = origY * width + origX;
        int min = Math.Min(width, height);
        int k = BitOperations.Log2((uint)min);
        if (height < width)
        {
            int j = ((i >> (2 * k)) << (2 * k))
                  | ((Compact1By1(i >> 1) & (min - 1)) << k)
                  | (Compact1By1(i) & (min - 1));
            trX = j / height;
            trY = j % height;
        }
        else
        {
            int j = ((i >> (2 * k)) << (2 * k))
                  | ((Compact1By1(i) & (min - 1)) << k)
                  | (Compact1By1(i >> 1) & (min - 1));
            trX = j % width;
            trY = j / width;
        }
    }

    private static int Compact1By1(int x)
    {
        x &= 0x55555555;
        x = (x ^ (x >> 1)) & 0x33333333;
        x = (x ^ (x >> 2)) & 0x0F0F0F0F;
        x = (x ^ (x >> 4)) & 0x00FF00FF;
        x = (x ^ (x >> 8)) & 0x0000FFFF;
        return x;
    }
}

// CRI / console XTX tiled texture (MAGIC, supports ARGB8888, RGB565, DXT5)
public sealed class CriXtxImageDecoder()
    : ClassicImage("image.cri.xtx", "CRI XTX Texture", "CRIWARE", ".xtx")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20) return false;
        return TryParseHeader(s, l, out _, out _, out _, out _, out _, out _, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out byte format, out int alignedW, out int alignedH,
            out int width, out int height, out int offX, out int offY), "Invalid XTX header.");
        long dataOff = Magic(s, "xtx\0"u8) ? 0x20L : checked((long)s.ReadUInt32LE(0) + 0x20L);
        int rgbaLen = Pixels(width, height, c.Limits);
        byte[] rgba;

        if (format == 0)
        {
            int total = checked(alignedW * alignedH);
            byte[] tex = Bytes(s, dataOff, checked((long)total * 4), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            rgba = new byte[rgbaLen];
            for (int i = 0, src = 0; i < total; i++, src += 4)
            {
                if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int x = GetX(i, alignedW, 4);
                int y = GetY(i, alignedW, 4);
                if (x >= 0 && x < width && y >= 0 && y < height)
                {
                    int dst = (y * width + x) * 4;
                    rgba[dst] = tex[src + 1];
                    rgba[dst + 1] = tex[src + 2];
                    rgba[dst + 2] = tex[src + 3];
                    rgba[dst + 3] = tex[src];
                }
            }
        }
        else if (format == 1)
        {
            int total = checked(alignedW * alignedH);
            byte[] tex = Bytes(s, dataOff, checked((long)total * 2), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            rgba = new byte[rgbaLen];
            for (int i = 0, src = 0; i < total; i++, src += 2)
            {
                if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int x = GetX(i, alignedW, 2);
                int y = GetY(i, alignedW, 2);
                if (x >= 0 && x < width && y >= 0 && y < height)
                {
                    int rgb565 = (tex[src] << 8) | tex[src + 1];
                    int r = (rgb565 >> 11) & 0x1F;
                    int g = (rgb565 >> 5) & 0x3F;
                    int b = rgb565 & 0x1F;
                    int dst = (y * width + x) * 4;
                    rgba[dst] = (byte)((r << 3) | (r >> 2));
                    rgba[dst + 1] = (byte)((g << 2) | (g >> 4));
                    rgba[dst + 2] = (byte)((b << 3) | (b >> 2));
                    rgba[dst + 3] = 255;
                }
            }
        }
        else if (format == 2)
        {
            int texW = alignedW >> 2;
            int texH = alignedH >> 2;
            int total = checked(texW * texH);
            int byteLen = checked(total * 16);
            byte[] tex = Bytes(s, dataOff, byteLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] linear = new byte[byteLen];
            for (int i = 0, src = 0; i < total; i++)
            {
                if ((i & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int x = GetX(i, texW, 0x10);
                int y = GetY(i, texW, 0x10);
                if (x >= 0 && x < texW && y >= 0 && y < texH)
                {
                    int dst = (y * texW + x) * 16;
                    for (int j = 0; j < 8; j++, src += 2, dst += 2)
                    {
                        linear[dst] = tex[src + 1];
                        linear[dst + 1] = tex[src];
                    }
                }
                else
                {
                    src += 16;
                }
            }
            if (alignedW == width && alignedH == height)
            {
                rgba = new byte[rgbaLen];
                DdsImageDecoder.DecodeDxtBlocksInternal(linear, 0, width, height, 0x35545844u, rgba, c.CancellationToken);
            }
            else
            {
                byte[] fullRgba = new byte[Pixels(alignedW, alignedH, c.Limits)];
                DdsImageDecoder.DecodeDxtBlocksInternal(linear, 0, alignedW, alignedH, 0x35545844u, fullRgba, c.CancellationToken);
                rgba = new byte[rgbaLen];
                for (int y = 0; y < height; y++)
                    Buffer.BlockCopy(fullRgba, y * alignedW * 4, rgba, y * width * 4, width * 4);
            }
        }
        else
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported XTX format {format}.");
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba) { OffsetX = offX, OffsetY = offY }]));
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l,
        out byte format, out int alignedW, out int alignedH, out int width, out int height, out int offX, out int offY)
    {
        format = 0; alignedW = 0; alignedH = 0; width = 0; height = 0; offX = 0; offY = 0;
        long hdrOff = 0;
        if (!Magic(s, "xtx\0"u8))
        {
            uint prefixLen = s.ReadUInt32LE(0);
            if (prefixLen is < 4 or >= 0x1000 || prefixLen + 0x20L > s.Length) return false;
            hdrOff = prefixLen;
            if (!Magic(s, "xtx\0"u8, hdrOff)) return false;
        }
        byte[] hdr = s.ReadBytesAt(hdrOff, 0x20);
        format = hdr[4];
        if (format > 2) return false;
        alignedW = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(8, 4));
        alignedH = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(12, 4));
        width = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(20, 4));
        offX = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(24, 4));
        offY = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(28, 4));
        if (alignedW <= 0 || alignedH <= 0 || width <= 0 || height <= 0 || width > alignedW || height > alignedH)
            return false;
        if (alignedW > l.MaxImageDimension || alignedH > l.MaxImageDimension) return false;
        if ((long)alignedW * alignedH * 4 > l.MaxDecodedImageBytes) return false;
        long needed = format switch
        {
            0 => (long)alignedW * alignedH * 4,
            1 => (long)alignedW * alignedH * 2,
            2 when alignedW >= 4 && alignedH >= 4 && (alignedW & 3) == 0 && (alignedH & 3) == 0 =>
                (long)(alignedW >> 2) * (alignedH >> 2) * 16,
            _ => long.MaxValue
        };
        return hdrOff + 0x20L + needed <= s.Length;
    }

    private static int GetY(int i, int width, byte level)
    {
        int v1 = (level >> 2) + (level >> 1 >> (level >> 2));
        int v2 = i << v1;
        int v3 = (v2 & 0x3F) + ((v2 >> 2) & 0x1C0) + ((v2 >> 3) & 0x1FFFFE00);
        return ((v3 >> 4) & 1)
             + ((((v3 & ((level << 6) - 1) & -0x20)
                  + ((((v2 & 0x3F) + ((v2 >> 2) & 0xC0)) & 0xF) << 1)) >> (v1 + 3)) & -2)
             + ((((v2 >> 10) & 2) + ((v3 >> (v1 + 6)) & 1)
                 + (((v3 >> (v1 + 7)) / ((width + 31) >> 5)) << 2)) << 3);
    }

    private static int GetX(int i, int width, byte level)
    {
        int v1 = (level >> 2) + (level >> 1 >> (level >> 2));
        int v2 = i << v1;
        int v3 = (v2 & 0x3F) + ((v2 >> 2) & 0x1C0) + ((v2 >> 3) & 0x1FFFFE00);
        return ((((level << 3) - 1) & ((v3 >> 1) ^ (v3 ^ (v3 >> 1)) & 0xF)) >> v1)
             + ((((((v2 >> 6) & 0xFF) + ((v3 >> (v1 + 5)) & 0xFE)) & 3)
                 + (((v3 >> (v1 + 7)) % ((width + 31) >> 5)) << 2)) << 3);
    }
}
