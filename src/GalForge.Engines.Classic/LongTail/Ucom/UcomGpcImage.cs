// Format references (MIT): GARbro-Mod ArcFormats/Ucom/ImageGPC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class UcomGpcImage() : ClassicImage("image.ucom.gpc", "For/Ucom GPC", "Ucom", ".gpc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x2A || l.MaxProbeBytes < 0x26) return false;
        Span<byte> h = stackalloc byte[0x26];
        s.ReadExactlyAt(0, h);
        // Distinct from MicroVision GPC ("GPC0"): Ucom starts with "GP" + 40-byte BITMAPINFOHEADER size (0x28).
        if (h[0] != (byte)'G' || h[1] != (byte)'P' || I32(h, 2) != 0x28) return false;
        uint w = U32(h, 6);
        uint hPx = U32(h, 0x0A);
        int bpp = U16(h, 0x10);
        if (w == 0 || hPx == 0 || bpp is not (8 or 24 or 32)) return false;
        return w <= l.MaxImageDimension && hPx <= l.MaxImageDimension && (long)w * hPx * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x26, 0x26);
        int width = Size(U32(hdr, 6), c.Limits.MaxImageDimension);
        int height = Size(U32(hdr, 0x0A), c.Limits.MaxImageDimension);
        int bpp = U16(hdr, 0x10);
        Require(bpp is 8 or 24 or 32, $"Unsupported Ucom GPC bit depth {bpp}.");
        int rgbaLen = Pixels(width, height, c.Limits);

        int colors = 0;
        if (bpp == 8)
        {
            colors = I32(hdr, 0x22);
            if (colors <= 0) colors = 256;
            Require(colors <= 256, "Invalid Ucom GPC palette size.");
        }

        long pos = 0x2A;
        byte[] palette = [];
        if (bpp == 8)
        {
            int palBytes = colors * 4;
            palette = Bytes(s, pos, palBytes, palBytes, c.CancellationToken);
            pos += palBytes;
        }

        int pixelSize = bpp / 8;
        int stride = (checked(width * pixelSize) + 3) & ~3;
        int outputLen = Size(checked((long)stride * height), c.Limits.MaxMemoryCacheBytes);
        byte[] output = new byte[outputLen];
        byte[] input = Bytes(s, pos, s.Length - pos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int src = 0;
        int gap = stride - width * pixelSize;

        for (int dstRow = output.Length - stride; dstRow >= 0; dstRow -= stride)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int dst = dstRow;
            int x = 0;
            while (x < width)
            {
                Require(src < input.Length, "Truncated Ucom GPC RLE stream.");
                byte ctl = input[src++];
                int count = (ctl >> 1) + 1;
                Require(x + count <= width, "Ucom GPC RLE row overflow.");
                int byteCount = count * pixelSize;
                if ((ctl & 1) == 0)
                {
                    Require(src + byteCount <= input.Length, "Truncated Ucom GPC literal run.");
                    Buffer.BlockCopy(input, src, output, dst, byteCount);
                    src += byteCount;
                }
                else
                {
                    Require(src + pixelSize <= input.Length, "Truncated Ucom GPC repeat pixel.");
                    Buffer.BlockCopy(input, src, output, dst, pixelSize);
                    src += pixelSize;
                    if (byteCount > pixelSize)
                        Wave7Batch1Helper.CopyOverlapped(output, dst, dst + pixelSize, byteCount - pixelSize);
                }
                dst += byteCount;
                x += count;
            }
            if (gap != 0)
            {
                Require(src + gap <= input.Length, "Truncated Ucom GPC row padding.");
                src += gap;
            }
        }

        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int sr = y * stride;
            int dr = y * width * 4;
            switch (bpp)
            {
                case 8:
                    for (int x = 0; x < width; x++)
                    {
                        int idx = output[sr + x];
                        if (idx * 4 + 2 < palette.Length)
                        {
                            int p = idx * 4;
                            rgba[dr] = palette[p + 2];
                            rgba[dr + 1] = palette[p + 1];
                            rgba[dr + 2] = palette[p];
                        }
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 24:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = sr + x * 3;
                        rgba[dr] = output[sp + 2];
                        rgba[dr + 1] = output[sp + 1];
                        rgba[dr + 2] = output[sp];
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 32:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = sr + x * 4;
                        rgba[dr] = output[sp + 2];
                        rgba[dr + 1] = output[sp + 1];
                        rgba[dr + 2] = output[sp];
                        rgba[dr + 3] = output[sp + 3];
                        dr += 4;
                    }
                    break;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}
