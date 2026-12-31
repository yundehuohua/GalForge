// Format references (MIT): GARbro-Mod ArcFormats/Lambda/ImageCLS.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class LambdaClsImage()
    : ClassicImage("image.lambda.cls", "Lambda CLS Image", "Lambda", ".cls")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CLS_TEXFILE"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x70 || l.MaxProbeBytes < 0x18 || !Magic(s, "CLS_TEXFILE"u8)) return false;
        return TryParseHeader(s, l, out _, out _, out _, out _, out _, out _, out _);
    }

    private static bool TryParseHeader(
        IBinarySource s,
        ResourceLimits l,
        out int frameOffset,
        out int width,
        out int height,
        out int offsetX,
        out int offsetY,
        out bool compressed,
        out int channels)
    {
        frameOffset = width = height = offsetX = offsetY = channels = 0;
        compressed = false;
        uint fo = s.ReadUInt32LE(0x14);
        if (fo > int.MaxValue || fo + 0x70L > s.Length) return false;
        frameOffset = (int)fo;
        if (s.ReadUInt16LE(frameOffset + 4) != 1) return false;
        uint w = s.ReadUInt32LE(frameOffset + 0x1C);
        uint h = s.ReadUInt32LE(frameOffset + 0x20);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        offsetX = s.ReadInt32LE(frameOffset + 0x24);
        offsetY = s.ReadInt32LE(frameOffset + 0x28);
        compressed = s.ReadUInt8(frameOffset + 0x30) != 0;
        int format = s.ReadUInt8(frameOffset + 0x31);
        if (format is not (2 or 4 or 5)) return false;
        width = (int)w;
        height = (int)h;
        channels = format - 1;
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out int frameOffset, out int width, out int height,
            out int offsetX, out int offsetY, out bool compressed, out int channels), "Invalid CLS header.");
        int rgbaLen = Pixels(width, height, c.Limits);

        int[] offsets = new int[channels];
        int[] sizes = new int[channels];
        Bounds(frameOffset + 0x48L, channels * 4L, s.Length);
        Bounds(frameOffset + 0x58L, channels * 4L, s.Length);
        for (int i = 0; i < channels; i++)
        {
            offsets[i] = s.ReadInt32LE(frameOffset + 0x48L + i * 4L);
            sizes[i] = s.ReadInt32LE(frameOffset + 0x58L + i * 4L);
        }

        byte[] rgba = new byte[rgbaLen];
        if (channels == 1)
        {
            Bounds(frameOffset + 0x68L, 8, s.Length);
            int palOff = s.ReadInt32LE(frameOffset + 0x68L);
            int palSize = s.ReadInt32LE(frameOffset + 0x6CL);
            Require(palOff >= 0 && palSize >= 4 && palSize <= 1024, "Invalid CLS palette.");
            byte[] palette = Bytes(s, checked(frameOffset + palOff), palSize, 1024);
            int palCount = palSize / 4;
            byte[] ch = UnpackChannel(s, frameOffset + offsets[0], sizes[0], width, height, compressed, c);
            int pxCount = width * height;
            for (int i = 0; i < pxCount; i++)
            {
                int idx = ch[i];
                int d = i * 4;
                if (idx < palCount)
                {
                    int p = idx * 4;
                    rgba[d] = palette[p + 2];
                    rgba[d + 1] = palette[p + 1];
                    rgba[d + 2] = palette[p];
                    rgba[d + 3] = palette[p + 3];
                }
            }
        }
        else if (!compressed)
        {
            long need = checked((long)width * height * channels);
            Require(offsets[0] >= 0 && sizes[0] >= need, "CLS raw pixel buffer too small.");
            byte[] raw = Bytes(s, checked(frameOffset + offsets[0]), need, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            rgba = Wave7Batch4Helper.PixelsToRgba(raw, width, height, channels * 8, width * channels, hasAlpha: channels == 4, flipped: false);
        }
        else
        {
            // Upstream ChannelOrder = { 2, 1, 0, 3 } in BGRA -> channel 0=R, 1=G, 2=B, 3=A.
            int pxCount = width * height;
            if (channels == 3)
            {
                for (int i = 3; i < rgba.Length; i += 4)
                    rgba[i] = 255;
            }
            for (int chIdx = 0; chIdx < channels; chIdx++)
            {
                byte[] plane = UnpackChannel(s, frameOffset + offsets[chIdx], sizes[chIdx], width, height, true, c);
                for (int p = 0; p < pxCount; p++)
                    rgba[p * 4 + chIdx] = plane[p];
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(width, height, rgba) { OffsetX = offsetX, OffsetY = offsetY }
        ]));
    }

    private static byte[] UnpackChannel(
        IBinarySource s, long offset, int size, int width, int height, bool compressed, OperationContext c)
    {
        Require(offset >= 0 && size >= 0, "Invalid CLS channel bounds.");
        byte[] src = Bytes(s, offset, size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] channel = new byte[checked(width * height)];
        if (!compressed)
        {
            ReadV0(src, 0, src.Length, channel, width, height, c.CancellationToken);
            return channel;
        }
        Require(src.Length >= 2, "Truncated CLS channel header.");
        int method = BinaryPrimitives.ReadUInt16BigEndian(src);
        if (method == 0)
        {
            ReadV0(src, 2, src.Length - 2, channel, width, height, c.CancellationToken);
        }
        else if (method == 1)
        {
            ReadV1(src, 2, src.Length - 2, channel, width, height, c.CancellationToken);
        }
        else
        {
            throw new InvalidDataException($"Unsupported CLS channel method {method}.");
        }
        return channel;
    }

    private static void ReadV0(byte[] src, int pos, int size, byte[] channel, int width, int height, CancellationToken ct)
    {
        int rowWidth = size / height;
        Require(rowWidth >= 0 && rowWidth <= width && rowWidth * height <= size, "Invalid CLS raw channel size.");
        if (rowWidth == width)
        {
            Buffer.BlockCopy(src, pos, channel, 0, channel.Length);
            return;
        }
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            Buffer.BlockCopy(src, pos + y * rowWidth, channel, y * width, rowWidth);
        }
    }

    private static void ReadV1(byte[] src, int pos, int size, byte[] channel, int width, int height, CancellationToken ct)
    {
        int[] rowSizes = new int[height];
        int rowCount = 0;
        int remaining = size;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            Require(remaining >= 2 && pos + 2 <= src.Length, "Truncated CLS RLE row header.");
            int chunkSize = BinaryPrimitives.ReadUInt16BigEndian(src.AsSpan(pos, 2));
            pos += 2;
            if (rowCount < height)
                rowSizes[rowCount++] = chunkSize;
            remaining -= chunkSize + 2;
        }
        Require(remaining == 0, "Invalid CLS RLE channel size.");

        // Row sizes are stored as a contiguous BE uint16 table before the RLE row bytes.
        int dst = 0;
        for (int y = 0; y < rowCount; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int remW = width;
            int chunkRem = rowSizes[y];
            while (chunkRem > 0)
            {
                Require(pos < src.Length, "Truncated CLS RLE stream.");
                byte rle = src[pos++];
                chunkRem--;
                if (rle < 0x81)
                {
                    int count = rle + 1;
                    Require(count <= chunkRem && count <= remW && pos + count <= src.Length, "Invalid CLS RLE literal run.");
                    Buffer.BlockCopy(src, pos, channel, dst, count);
                    pos += count;
                    dst += count;
                    remW -= count;
                    chunkRem -= count;
                }
                else
                {
                    int count = 0x101 - rle;
                    Require(chunkRem >= 1 && count <= remW && pos < src.Length, "Invalid CLS RLE repeat run.");
                    byte v = src[pos++];
                    chunkRem--;
                    channel.AsSpan(dst, count).Fill(v);
                    dst += count;
                    remW -= count;
                }
            }
            if (remW > 0)
            {
                channel.AsSpan(dst, remW).Clear();
                dst += remW;
            }
        }
    }
}
