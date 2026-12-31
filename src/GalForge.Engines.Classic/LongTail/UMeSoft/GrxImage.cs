namespace GalForge.Engines.Classic;

// ImageGRX.cs and ArcMGX.cs share one raster codec. MGX exposes the first
// image for preview and every contained GRX through the archive reader.
internal sealed class UmeGrx(string tag) : ClassicImage("image.umesoft." + tag.ToLowerInvariant(),
    "U-Me Soft " + tag, "UMeSoft", tag == "GRX" ? [".grx"] : [".grx", "." + tag.ToLowerInvariant()])
{
    private readonly byte[] _magic = Encoding.ASCII.GetBytes(tag + "\x1a");

    private (long Start, long End) Region(IBinarySource s, ResourceLimits l)
    {
        long p = 0, end = s.Length;
        if (tag == "MGX")
        {
            int count = s.ReadInt32LE(4);
            Require(count > 0 && count <= l.MaxEntryCount && count * 4L <= l.MaxIndexBytes);
            p = s.ReadUInt32LE(8);
            Require(p >= 8 + count * 4L);
            if (count > 1) end = s.ReadUInt32LE(12);
        }
        if (tag == "SGX")
        {
            p = s.ReadUInt32LE(4);
            Require(p > 8);
        }
        Require(p + 16 < end && end <= s.Length);
        return (p, end);
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(_magic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 32 || s.Length < 16 || !Magic(s, _magic)) return false;
        var (p, _) = Region(s, l);
        return Magic(s, "GRX\x1a"u8, p) && s.ReadUInt16LE(p + 6) is 8 or 15 or 16 or 24 or 32 &&
            s.ReadUInt16LE(p + 8) > 0 && s.ReadUInt16LE(p + 10) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var (p, end) = Region(s, c.Limits);
        int bits = s.ReadUInt16LE(p + 6), w = s.ReadUInt16LE(p + 8), h = s.ReadUInt16LE(p + 10);
        int length = Pixels(w, h, c.Limits);
        int bytes = bits >= 24 ? 4 : (bits + 7) / 8;
        bool packed = s.ReadUInt8(p + 4) != 0, alpha = s.ReadUInt8(p + 5) != 0;
        int alphaOffset = s.ReadInt32LE(p + 12);
        p += 16;
        if (alpha) Require(alphaOffset > 0 && alphaOffset < end - p && bits is 16 or 24 or 32);
        long colorSize = alpha ? alphaOffset : end - p;
        int stride = packed ? (w * bytes + 3) & ~3 : ((w + 3) & ~3) * bytes;
        int alphaStride = (w + 3) & ~3;
        long max = c.Limits.MaxMemoryCacheBytes;
        Size(end - p + (long)h * (stride + (alpha ? alphaStride : 0)) + length, max);
        var token = c.CancellationToken;
        byte[] colors = packed
            ? Expand(Bytes(s, p, colorSize, max, token), w, h, stride, (bits + 7) / 8, bytes, token)
            : Bytes(s, p, checked(stride * h), colorSize, token);
        byte[]? mask = alpha ? Expand(Bytes(s, p + alphaOffset, end - p - alphaOffset, max, token),
            w, h, alphaStride, 1, 1, token) : null;
        var rgba = new byte[length];
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int src = y * stride + x * bytes, dst = (y * w + x) * 4;
                if (bits == 8) rgba.AsSpan(dst, 3).Fill(colors[src]);
                else if (bits is 15 or 16)
                {
                    int v = U16(colors, src), green = bits == 16 ? 63 : 31;
                    rgba[dst] = (byte)(((v >> (bits - 5)) & 31) * 255 / 31);
                    rgba[dst + 1] = (byte)(((v >> 5) & green) * 255 / green);
                    rgba[dst + 2] = (byte)((v & 31) * 255 / 31);
                }
                else Bgra(colors.AsSpan(src), rgba.AsSpan(dst), 3);
                rgba[dst + 3] = mask?[y * alphaStride + x] ?? 255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] Expand(byte[] input, int width, int height, int stride, int srcBytes, int dstBytes,
        CancellationToken token)
    {
        ReadOnlySpan<int> dy = [0,-1,-1,-1, 0,-2,-2,-2, 0,-4,-4,-4,-2,-2,-4,-4];
        ReadOnlySpan<int> dx = [0, 0,-1, 1,-2, 0,-2, 2,-4, 0,-4, 4,-4, 4,-2, 2];
        var output = new byte[checked(height * stride)];
        int src = 0;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int dst = y * stride;
            for (int x = 0; x < width;)
            {
                int flag = input[src++], code = flag >> 4;
                int count = 1 + (flag & 3) + ((flag & 4) == 0 ? 0 : input[src++] << 2);
                Require(count <= width - x);
                x += count;
                bool advance = (flag & 8) != 0;
                int from = dst + dy[code] * stride + dx[code] * dstBytes;
                if (code != 0) Require(from >= 0 && from < dst);
                for (int i = 0; i < count; i++, dst += dstBytes)
                {
                    if (code == 0)
                    {
                        input.AsSpan(src, srcBytes).CopyTo(output.AsSpan(dst));
                        if (advance || i == count - 1) src += srcBytes;
                    }
                    else
                    {
                        output.AsSpan(from, dstBytes).CopyTo(output.AsSpan(dst));
                        if (advance) from += dstBytes;
                    }
                }
            }
        }
        return output;
    }
}
