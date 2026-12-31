// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Pajamas Adventure System EPA
public sealed class PajamasEpaImageDecoder() : ClassicImage("image.pajamas.epa", "Pajamas EPA", "Pajamas", ".epa")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x01015045u, 0x02015045u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x01015045u or 0x02015045u)) return false;
        byte colorType = s.ReadUInt8(4);
        if (colorType > 4) return false;
        uint w = s.ReadUInt32LE(8), h = s.ReadUInt32LE(12);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte mode = s.ReadUInt8(3);
        byte colorType = s.ReadUInt8(4);
        int w = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int offX = 0, offY = 0;
        long pos = mode == 2 ? 0x18 : 0x10;
        if (mode == 2)
        {
            Bounds(0x10, 8, s.Length);
            offX = s.ReadInt32LE(0x10);
            offY = s.ReadInt32LE(0x14);
        }

        int pixelSize = colorType switch
        {
            0 or 4 => 1,
            1 => 3,
            2 => 4,
            3 => 2,
            _ => throw new NotSupportedException($"Unsupported EPA color type {colorType}.")
        };
        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] raw = Bytes(s, pos, s.Length - pos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int src = 0;
        byte[]? palette = null;
        if (pixelSize == 1)
        {
            Require(raw.Length >= 0x300, "Truncated EPA palette.");
            palette = raw[..0x300];
            src = 0x300;
        }

        int[] offsets = BuildOffsets(w);
        int planeLen = checked(w * h * pixelSize);
        Require(planeLen <= c.Limits.MaxDecodedImageBytes, "EPA image exceeds decoded budget.");
        byte[] unpacked = new byte[planeLen];
        UnpackChannel(raw, ref src, unpacked, offsets, c.CancellationToken);

        byte[] rgba = new byte[rgbaLen];
        if (colorType == 0)
        {
            for (int i = 0; i < w * h; i++)
            {
                int pi = unpacked[i] * 3, di = i * 4;
                rgba[di] = palette![pi + 2];
                rgba[di + 1] = palette[pi + 1];
                rgba[di + 2] = palette[pi];
                rgba[di + 3] = 255;
            }
        }
        else if (colorType == 4)
        {
            byte[] alpha = new byte[planeLen];
            UnpackChannel(raw, ref src, alpha, offsets, c.CancellationToken);
            for (int i = 0; i < w * h; i++)
            {
                int pi = unpacked[i] * 3, di = i * 4;
                rgba[di] = palette![pi + 2];
                rgba[di + 1] = palette[pi + 1];
                rgba[di + 2] = palette[pi];
                rgba[di + 3] = alpha[i];
            }
        }
        else if (colorType == 3)
        {
            int channelSize = w * h;
            for (int i = 0; i < channelSize; i++)
            {
                byte c1 = unpacked[i];
                byte c2 = unpacked[i + channelSize];
                byte lo = unchecked((byte)((c2 & 3) | ((c1 & 7) | ((c2 & 0xFC) << 1)) << 2));
                byte hi = unchecked((byte)((c1 & 0xC0) | (((c2 & 0xE3) | ((c1 >> 1) & 0x1C)) >> 2)));
                ushort val = (ushort)(lo | (hi << 8));
                int r = (val >> 11) & 0x1F;
                int g = (val >> 5) & 0x3F;
                int b = val & 0x1F;
                int di = i * 4;
                rgba[di] = (byte)((r << 3) | (r >> 2));
                rgba[di + 1] = (byte)((g << 2) | (g >> 4));
                rgba[di + 2] = (byte)((b << 3) | (b >> 2));
                rgba[di + 3] = 255;
            }
        }
        else
        {
            int plane = w * h;
            for (int i = 0; i < plane; i++)
            {
                int di = i * 4;
                rgba[di] = unpacked[plane * 2 + i];
                rgba[di + 1] = unpacked[plane + i];
                rgba[di + 2] = unpacked[i];
                rgba[di + 3] = pixelSize == 4 ? unpacked[plane * 3 + i] : (byte)255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = offX, OffsetY = offY }]));
    }

    private static int[] BuildOffsets(int w) =>
    [
        0, 1, w, w + 1, 2, w - 1, w * 2, 3,
        (w + 1) * 2, w + 2, w * 2 + 1, w * 2 - 1,
        (w - 1) * 2, w - 2, w * 3, 4
    ];

    private static void UnpackChannel(byte[] input, ref int src, byte[] output, int[] offsets, CancellationToken ct)
    {
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated EPA stream.");
            int flag = input[src++];
            if ((flag & 0xF0) == 0)
            {
                int count = Math.Min(flag, output.Length - dst);
                Require(src + count <= input.Length, "Truncated EPA literal run.");
                input.AsSpan(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
            }
            else
            {
                int count;
                if ((flag & 8) != 0)
                {
                    Require(src < input.Length, "Truncated EPA match length.");
                    count = input[src++] + ((flag & 7) << 8);
                }
                else
                {
                    count = flag & 7;
                }
                int back = offsets[flag >> 4];
                Require(back > 0 && back <= dst, "Invalid EPA back-reference offset.");
                count = Math.Min(count, output.Length - dst);
                for (int i = 0; i < count; i++)
                {
                    output[dst] = output[dst - back];
                    dst++;
                }
            }
        }
    }
}
