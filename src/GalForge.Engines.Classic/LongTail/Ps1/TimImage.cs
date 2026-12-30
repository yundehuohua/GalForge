// Format references (MIT): GARbro-Mod ArcFormats/Ps1/ImageTIM.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class Ps1TimImage()
    : ClassicImage("image.ps1.tim", "PlayStation TIM Image", "Ps1", ".tim")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 20 || l.MaxProbeBytes < 8) return false;
        return TryParseHeader(s, l, out _, out _, out _, out _, out _, out _, out _);
    }

    private static bool TryParseHeader(
        IBinarySource s,
        ResourceLimits l,
        out uint mode,
        out bool hasClut,
        out long clutOff,
        out int clutColors,
        out long imgOff,
        out int width,
        out int height)
    {
        mode = 0; hasClut = false; clutOff = 0; clutColors = 0; imgOff = 0; width = height = 0;
        if (s.ReadUInt32LE(0) != 0x00000010u) return false;
        uint flag = s.ReadUInt32LE(4);
        if ((flag & ~0x0Bu) != 0) return false;
        mode = flag & 3u;
        hasClut = (flag & 8u) != 0;

        long pos = 8;
        if (hasClut)
        {
            if (pos + 12 > s.Length) return false;
            clutOff = pos;
            uint clutSize = s.ReadUInt32LE(pos);
            int cw = s.ReadUInt16LE(pos + 8);
            int ch = s.ReadUInt16LE(pos + 10);
            long totalColors = (long)cw * ch;
            if (clutSize < 12 || totalColors is < 1 or > 256 || clutSize < 12 + totalColors * 2)
                return false;
            if (pos + clutSize + 12 > s.Length) return false;
            clutColors = (int)totalColors;
            pos += clutSize;
        }

        imgOff = pos;
        if (imgOff + 12 > s.Length) return false;
        uint imgBlockSize = s.ReadUInt32LE(imgOff);
        int wordWidth = s.ReadUInt16LE(imgOff + 8);
        height = s.ReadUInt16LE(imgOff + 10);
        width = mode switch
        {
            0 => wordWidth * 4,
            1 => wordWidth * 2,
            2 => wordWidth,
            3 => wordWidth * 2 / 3,
            _ => 0
        };
        if (width <= 0 || height <= 0 || width > l.MaxImageDimension || height > l.MaxImageDimension)
            return false;
        if ((long)width * height * 4 > l.MaxDecodedImageBytes) return false;

        long rowBytes = wordWidth * 2L;
        long needed = 12L + rowBytes * height;
        return needed <= imgBlockSize && imgOff + needed <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out uint mode, out bool hasClut, out long clutOff,
            out int clutColors, out long imgOff, out int width, out int height), "Invalid PS1 TIM header.");
        int rgbaLen = Pixels(width, height, c.Limits);

        ushort[] clut = new ushort[256];
        if (hasClut)
        {
            byte[] clutBytes = Bytes(s, clutOff + 12, clutColors * 2L, 512);
            for (int i = 0; i < clutColors; i++)
                clut[i] = (ushort)U16(clutBytes, i * 2);
        }

        int rowSize = s.ReadUInt16LE(imgOff + 8) * 2;
        byte[] imgData = Bytes(s, imgOff + 12, checked((long)rowSize * height), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaLen];
        int dst = 0;

        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = imgData.AsSpan(y * rowSize, rowSize);
            switch (mode)
            {
                case 0:
                    for (int x = 0; x < width; x++)
                    {
                        byte b = row[x >> 1];
                        int idx = (x & 1) == 0 ? b & 0x0F : (b >> 4) & 0x0F;
                        WritePs1Rgba(rgba, ref dst, clut[idx]);
                    }
                    break;
                case 1:
                    for (int x = 0; x < width; x++)
                        WritePs1Rgba(rgba, ref dst, clut[row[x]]);
                    break;
                case 2:
                    for (int x = 0; x < width; x++)
                        WritePs1Rgba(rgba, ref dst, (ushort)U16(row, x * 2));
                    break;
                default:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = x * 3;
                        rgba[dst++] = row[sp];
                        rgba[dst++] = row[sp + 1];
                        rgba[dst++] = row[sp + 2];
                        rgba[dst++] = 255;
                    }
                    break;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static void WritePs1Rgba(byte[] dst, ref int pos, ushort c)
    {
        // PS1 ABGR1555: bits 0-4 = R, 5-9 = G, 10-14 = B, 0x0000 = transparent.
        dst[pos++] = Expand5To8(c & 0x1F);
        dst[pos++] = Expand5To8((c >> 5) & 0x1F);
        dst[pos++] = Expand5To8((c >> 10) & 0x1F);
        dst[pos++] = c == 0 ? (byte)0 : (byte)255;
    }

    private static byte Expand5To8(int v) => (byte)((v << 3) | (v >> 2));
}
