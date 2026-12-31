namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for Truevision TGA images: uncompressed and RLE true-color (16/24/32-bit),
/// grayscale (8-bit) and color-mapped images. Outputs straight-alpha RGBA8888.
/// </summary>
public sealed class TgaImageDecoder()
    : ClassicImage("image.tga", "Truevision TGA Image", "Truevision", ".tga")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 18) return false;
        int idLength = s.ReadUInt8(0);
        int colorMapType = s.ReadUInt8(1);
        int imageType = s.ReadUInt8(2);
        if (colorMapType > 1 || imageType is not (1 or 2 or 3 or 9 or 10 or 11)) return false;
        int width = s.ReadUInt16LE(12), height = s.ReadUInt16LE(14);
        int depth = s.ReadUInt8(16);
        if (width == 0 || height == 0 || width > limits.MaxImageDimension || height > limits.MaxImageDimension)
            return false;
        if (depth is not (8 or 16 or 24 or 32)) return false;
        if (imageType is 1 or 9 && (colorMapType != 1 || depth != 8)) return false;
        if (imageType is 2 or 10 && colorMapType != 0) return false;
        if (imageType is 3 or 11 && colorMapType != 0) return false;
        long headerSize = 18L + idLength;
        return headerSize <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] src = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int idLength = src[0], colorMapType = src[1], imageType = src[2];
        int mapFirst = U16(src, 3), mapLength = U16(src, 5), mapDepth = src[7];
        int width = U16(src, 12), height = U16(src, 14);
        int depth = src[16], descriptor = src[17];
        int size = Pixels(width, height, c.Limits);
        int pixelBytes = (depth + 7) / 8;
        bool rle = imageType is 9 or 10 or 11;
        bool gray = imageType is 3 or 11;
        bool mapped = imageType is 1 or 9;

        int pixelCount = checked(width * height);
        bool hasFooter = HasTga2Footer(src);
        bool stdOk = TryDecodeBody(
            src,
            18L + idLength,
            colorMapType,
            mapFirst,
            mapLength,
            mapDepth,
            pixelCount,
            depth,
            pixelBytes,
            rle,
            gray,
            mapped,
            c.CancellationToken,
            out byte[]? raw,
            out long endPos,
            out Exception? stdError);

        if (idLength > 0)
        {
            if (!stdOk)
            {
                if (TryDecodeBody(
                        src,
                        18L,
                        colorMapType,
                        mapFirst,
                        mapLength,
                        mapDepth,
                        pixelCount,
                        depth,
                        pixelBytes,
                        rle,
                        gray,
                        mapped,
                        c.CancellationToken,
                        out byte[]? fallbackRaw,
                        out long fallbackEndPos,
                        out _) &&
                    (fallbackEndPos == src.Length || (hasFooter && fallbackEndPos == src.Length - 26)))
                {
                    raw = fallbackRaw;
                    stdOk = true;
                }
            }
            else if (rle && endPos < src.Length && !hasFooter)
            {
                if (TryDecodeBody(
                        src,
                        18L,
                        colorMapType,
                        mapFirst,
                        mapLength,
                        mapDepth,
                        pixelCount,
                        depth,
                        pixelBytes,
                        rle,
                        gray,
                        mapped,
                        c.CancellationToken,
                        out byte[]? fallbackRaw,
                        out long fallbackEndPos,
                        out _) &&
                    fallbackEndPos == src.Length)
                {
                    raw = fallbackRaw;
                }
            }
        }

        if (!stdOk || raw is null)
            throw stdError ?? new InvalidDataException("Invalid TGA image data.");

        bool topDown = (descriptor & 0x20) != 0;
        bool rightToLeft = (descriptor & 0x10) != 0;
        var rgba = new byte[size];
        for (int y = 0; y < height; y++)
        {
            int srcY = topDown ? y : height - 1 - y;
            for (int x = 0; x < width; x++)
            {
                int srcX = rightToLeft ? width - 1 - x : x;
                raw.AsSpan((srcY * width + srcX) * 4, 4).CopyTo(rgba.AsSpan((y * width + x) * 4, 4));
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static bool HasTga2Footer(ReadOnlySpan<byte> src) =>
        src.Length >= 26 && src[^18..].SequenceEqual("TRUEVISION-XFILE.\0"u8);

    private static bool TryDecodeBody(
        byte[] src,
        long startPos,
        int colorMapType,
        int mapFirst,
        int mapLength,
        int mapDepth,
        int pixelCount,
        int depth,
        int pixelBytes,
        bool rle,
        bool gray,
        bool mapped,
        CancellationToken ct,
        out byte[]? raw,
        out long endPos,
        out Exception? error)
    {
        raw = null;
        endPos = startPos;
        error = null;
        try
        {
            long pos = startPos;
            byte[]? palette = null;
            if (colorMapType == 1)
            {
                int entryBytes = (mapDepth + 7) / 8;
                long mapBytes = checked((long)mapLength * entryBytes);
                Bounds(pos, mapBytes, src.Length);
                palette = DecodePalette(src.AsSpan((int)pos, (int)mapBytes), mapFirst, mapLength, mapDepth);
                pos += mapBytes;
            }

            byte[] buffer = new byte[checked(pixelCount * 4)];
            int pixel = 0;
            while (pixel < pixelCount)
            {
                if ((pixel & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                if (pos >= src.Length) throw new EndOfStreamException("TGA pixel data is truncated.");
                int count = 1;
                bool run = false;
                if (rle)
                {
                    int packet = src[pos++];
                    count = (packet & 0x7F) + 1;
                    run = (packet & 0x80) != 0;
                }
                Require(pixel + count <= pixelCount, "TGA RLE packet exceeds image size.");
                if (run)
                {
                    Require(pos + pixelBytes <= src.Length, "TGA RLE pixel is truncated.");
                    WritePixel(src.AsSpan((int)pos, pixelBytes), buffer.AsSpan(pixel * 4), depth, gray, mapped, palette);
                    pos += pixelBytes;
                    for (int i = 1; i < count; i++)
                        buffer.AsSpan(pixel * 4, 4).CopyTo(buffer.AsSpan((pixel + i) * 4, 4));
                    pixel += count;
                }
                else
                {
                    long bytes = checked((long)count * pixelBytes);
                    Require(pos + bytes <= src.Length, "TGA raw pixel data is truncated.");
                    for (int i = 0; i < count; i++)
                    {
                        WritePixel(src.AsSpan((int)pos, pixelBytes), buffer.AsSpan((pixel + i) * 4), depth, gray, mapped, palette);
                        pos += pixelBytes;
                    }
                    pixel += count;
                }
            }

            raw = buffer;
            endPos = pos;
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
        {
            error = ex;
            return false;
        }
    }

    private static void WritePixel(ReadOnlySpan<byte> pixel, Span<byte> dst, int depth, bool gray, bool mapped,
        byte[]? palette)
    {
        if (mapped)
        {
            int index = pixel[0];
            Require(palette is not null && index * 4 + 3 < palette.Length, "TGA color-map index is out of range.");
            palette.AsSpan(index * 4, 4).CopyTo(dst);
        }
        else if (gray)
        {
            dst[0] = dst[1] = dst[2] = pixel[0];
            dst[3] = 255;
        }
        else if (depth == 16)
        {
            int value = pixel[0] | pixel[1] << 8;
            byte r = Scale5((value >> 10) & 0x1F), g = Scale5((value >> 5) & 0x1F), b = Scale5(value & 0x1F);
            dst[0] = r;
            dst[1] = g;
            dst[2] = b;
            dst[3] = 255;
        }
        else
        {
            dst[0] = pixel[2];
            dst[1] = pixel[1];
            dst[2] = pixel[0];
            dst[3] = depth == 32 ? pixel[3] : (byte)255;
        }
    }

    private static byte[] DecodePalette(ReadOnlySpan<byte> data, int firstIndex, int length, int depth)
    {
        int entryBytes = (depth + 7) / 8;
        int total = checked(firstIndex + length);
        var palette = new byte[checked(total * 4)];
        for (int i = 0; i < length; i++)
        {
            var entry = data.Slice(i * entryBytes, entryBytes);
            var dst = palette.AsSpan((firstIndex + i) * 4, 4);
            if (depth == 16)
            {
                int value = entry[0] | entry[1] << 8;
                dst[0] = Scale5((value >> 10) & 0x1F);
                dst[1] = Scale5((value >> 5) & 0x1F);
                dst[2] = Scale5(value & 0x1F);
                dst[3] = 255;
            }
            else if (depth == 8)
            {
                dst[0] = dst[1] = dst[2] = entry[0];
                dst[3] = 255;
            }
            else
            {
                dst[0] = entry[2];
                dst[1] = entry[1];
                dst[2] = entry[0];
                dst[3] = depth == 32 ? entry[3] : (byte)255;
            }
        }
        return palette;
    }

    private static byte Scale5(int value) => (byte)((value << 3) | (value >> 2));
    private static int U16(byte[] b, int p) => b[p] | b[p + 1] << 8;
}
