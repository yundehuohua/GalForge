// Format references (MIT): GARbro-Mod ArcFormats/Pandora/ImageXL24.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class PandoraXl24Image()
    : ClassicImage("image.pandora.xl24", "Pandora.box XL24 Image", "Pandora", ".xl24", ".bmp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("XL24"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x12 || l.MaxProbeBytes < 0x10 || !Magic(s, "XL24"u8)) return false;
        uint w = s.ReadUInt32LE(8);
        uint h = s.ReadUInt32LE(0x0C);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(Matches(name, s, c.Limits), "Invalid XL24 header.");
        int width = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxImageDimension);
        Pixels(width, height, c.Limits);

        int stride = checked(width * 3);
        byte[] bgr = new byte[checked(height * stride)];
        byte[] data = Bytes(s, 0x10, s.Length - 0x10, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int src = 0;
        int prevLine = -1;
        int curLine = bgr.Length - stride;

        while (curLine >= 0)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int dst = curLine;
            int x = width;
            while (x > 0)
            {
                Require(src < data.Length, "Truncated XL24 stream.");
                byte ctl = data[src++];
                switch (ctl)
                {
                    case 0:
                    {
                        Require(src < data.Length, "Truncated XL24 skip count.");
                        int count = data[src++] + 2;
                        Require(count <= x, "XL24 skip overflow.");
                        dst += count * 3;
                        x -= count;
                        break;
                    }
                    case 1:
                        dst += 3;
                        x--;
                        break;
                    case 0x80:
                        x = 0;
                        break;
                    case 0xFF:
                    {
                        Require(src + 3 <= data.Length, "Truncated XL24 fill pixel.");
                        byte b = data[src++], g = data[src++], r = data[src++];
                        for (int i = 0; i < x; i++)
                        {
                            bgr[dst++] = b;
                            bgr[dst++] = g;
                            bgr[dst++] = r;
                        }
                        x = 0;
                        break;
                    }
                    default:
                        if (ctl > 0x80)
                        {
                            int count = ctl - 0x80;
                            Require(count <= x && src + 3 <= data.Length, "Invalid XL24 repeat run.");
                            byte b = data[src++], g = data[src++], r = data[src++];
                            for (int i = 0; i < count; i++)
                            {
                                bgr[dst++] = b;
                                bgr[dst++] = g;
                                bgr[dst++] = r;
                            }
                            x -= count;
                        }
                        else
                        {
                            int count = ctl;
                            int bytes = count * 3;
                            Require(count <= x && src + bytes <= data.Length, "Invalid XL24 literal run.");
                            Buffer.BlockCopy(data, src, bgr, dst, bytes);
                            src += bytes;
                            dst += bytes;
                            x -= count;
                        }
                        break;
                }
            }
            if (prevLine >= 0)
            {
                for (int i = 0; i < stride; i++)
                    bgr[curLine + i] ^= bgr[prevLine + i];
            }
            prevLine = curLine;
            curLine -= stride;
        }

        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(bgr, width, height, 24, stride, hasAlpha: false, flipped: false);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}
