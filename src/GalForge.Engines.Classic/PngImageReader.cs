namespace GalForge.Engines.Classic;

/// <summary>
/// Self-contained PNG reader for embedded PNG streams (PNA layers, Malie MGF wrappers).
/// Supports 1/2/4/8/16-bit depths, grayscale / RGB / palette / gray+alpha / RGBA,
/// PLTE + tRNS transparency and all five standard scanline filters. Never handles interlaced PNGs.
/// </summary>
internal static class PngImageReader
{
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    public static (int Width, int Height, byte[] Rgba) Decode(
        byte[] file, bool unpremultiply, ResourceLimits limits, CancellationToken ct)
    {
        Require(file.Length >= 8 && file.AsSpan(0, 8).SequenceEqual(Signature), "Invalid PNG signature.");
        using var packed = new MemoryStream();
        byte[]? palette = null, trns = null;
        int width = 0, height = 0, depth = 0, colorType = 0, channels = 0;
        bool seenHeader = false;
        for (int p = 8; ; )
        {
            Require(p + 12 <= file.Length, "PNG chunk header is truncated.");
            int n = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(p));
            Bounds(p, 12L + n, file.Length);
            Require(n >= 0, "PNG chunk length is negative.");
            string tag = Encoding.ASCII.GetString(file, p + 4, 4);
            var block = file.AsSpan(p + 8, n);
            uint crc = uint.MaxValue;
            foreach (byte v in file.AsSpan(p + 4, n + 4))
            {
                crc ^= v;
                for (int t = 0; t < 8; t++) crc = (crc >> 1) ^ (0xedb88320u * (crc & 1));
            }
            Require(~crc == BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(p + n + 8)), "PNG chunk CRC mismatch.");
            if (tag == "IHDR")
            {
                Require(p == 8 && n == 13 && !seenHeader);
                seenHeader = true;
                width = BinaryPrimitives.ReadInt32BigEndian(block);
                height = BinaryPrimitives.ReadInt32BigEndian(block[4..]);
                depth = block[8];
                colorType = block[9];
                channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
                bool validDepth = colorType switch
                {
                    0 => depth is 1 or 2 or 4 or 8 or 16,
                    2 or 4 or 6 => depth is 8 or 16,
                    3 => depth is 1 or 2 or 4 or 8,
                    _ => false
                };
                if (channels == 0 || !validDepth || !block[10..].SequenceEqual("\0\0\0"u8))
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                        $"Unsupported PNG variant (depth={depth}, colorType={colorType}).");
                Require(width > 0 && height > 0, "Invalid PNG dimensions.");
                Size(Math.Max(width, height), limits.MaxImageDimension);
                Pixels(width, height, limits);
            }
            else if (tag == "PLTE") palette = block.ToArray();
            else if (tag == "tRNS") trns = block.ToArray();
            else if (tag == "IDAT") packed.Write(block);
            else if (tag == "IEND") { Require(n == 0 && seenHeader); break; }
            p += n + 12;
        }

        int rgbaSize = Pixels(width, height, limits);
        int bitsPerPixel = checked(channels * depth);
        int bpp = Math.Max(1, bitsPerPixel / 8);
        int stride = checked((width * bitsPerPixel + 7) / 8) + 1;
        var rows = Inflate(packed.ToArray(), checked((long)stride * height), Array.MaxLength);
        var pixels = new byte[rgbaSize];
        for (int y = 0; y < height; y++)
        {
            if ((y & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            int start = y * stride;
            for (int j = 1; j < stride; j++)
            {
                int i = start + j;
                int a = j > bpp ? rows[i - bpp] : 0, b = y > 0 ? rows[i - stride] : 0;
                int d = y > 0 && j > bpp ? rows[i - bpp - stride] : 0;
                int prediction = rows[start] switch
                {
                    0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, d),
                    _ => throw new InvalidDataException("Unknown PNG scanline filter.")
                };
                rows[i] = (byte)(rows[i] + prediction);
            }

            var row = rows.AsSpan(start + 1, stride - 1);
            for (int x = 0; x < width; x++)
            {
                int dst = 4 * (y * width + x);
                int r, g, b, alpha = 255;
                int bitPos = x * bitsPerPixel;
                if (colorType == 3)
                {
                    Require(palette is not null, "Palette PNG is missing PLTE.");
                    int index = Sample(row, bitPos, depth);
                    Require(index * 3 + 2 < palette!.Length, "Palette PNG index is out of range.");
                    r = palette[index * 3];
                    g = palette[index * 3 + 1];
                    b = palette[index * 3 + 2];
                    if (trns is not null && index < trns.Length) alpha = trns[index];
                }
                else if (colorType is 0 or 4)
                {
                    int gray = Sample(row, bitPos, depth);
                    r = g = b = ScaleSample(gray, depth);
                    if (colorType == 4)
                    {
                        alpha = ScaleSample(Sample(row, (x + 1) * bitsPerPixel - depth, depth), depth);
                    }
                    else if (TransparentGray(trns, gray, depth))
                    {
                        alpha = 0;
                    }
                }
                else
                {
                    int rs = Sample(row, bitPos, depth);
                    int gs = Sample(row, bitPos + depth, depth);
                    int bs = Sample(row, bitPos + depth * 2, depth);
                    r = ScaleSample(rs, depth);
                    g = ScaleSample(gs, depth);
                    b = ScaleSample(bs, depth);
                    if (colorType == 6)
                    {
                        alpha = ScaleSample(Sample(row, bitPos + depth * 3, depth), depth);
                    }
                    else if (TransparentRgb(trns, rs, gs, bs, depth))
                    {
                        alpha = 0;
                    }
                }
                pixels[dst + 3] = (byte)alpha;
                pixels[dst] = unpremultiply ? Unpremultiply(r, alpha) : (byte)r;
                pixels[dst + 1] = unpremultiply ? Unpremultiply(g, alpha) : (byte)g;
                pixels[dst + 2] = unpremultiply ? Unpremultiply(b, alpha) : (byte)b;
            }
        }
        return (width, height, pixels);
    }

    private static bool TransparentGray(byte[]? trns, int gray, int depth) =>
        trns is { Length: >= 2 } &&
        (depth == 16 ? ((trns[0] << 8) | trns[1]) == gray : trns[1] == gray);

    private static bool TransparentRgb(byte[]? trns, int r, int g, int b, int depth) =>
        trns is { Length: >= 6 } &&
        (depth == 16
            ? (((trns[0] << 8) | trns[1]) == r && ((trns[2] << 8) | trns[3]) == g && ((trns[4] << 8) | trns[5]) == b)
            : (trns[1] == r && trns[3] == g && trns[5] == b));

    private static int Sample(ReadOnlySpan<byte> row, int bitPos, int depth)
    {
        int bytePos = bitPos >> 3;
        if (depth == 8) return row[bytePos];
        if (depth == 16) return (row[bytePos] << 8) | row[bytePos + 1];
        int shift = 8 - depth - (bitPos & 7);
        return (row[bytePos] >> shift) & ((1 << depth) - 1);
    }

    private static int ScaleSample(int value, int depth) => depth switch
    {
        8 => value,
        16 => value >> 8,
        1 => value * 255,
        2 => value * 85,
        4 => value * 17,
        _ => value
    };

    private static byte Unpremultiply(int value, int alpha) =>
        alpha == 0 ? (byte)0 : (byte)Math.Min(255, value * 255 / alpha);

    private static int Paeth(int a, int b, int c)
    {
        int da = Math.Abs(b - c), db = Math.Abs(a - c), dc = Math.Abs(a + b - 2 * c);
        return da <= db && da <= dc ? a : db <= dc ? b : c;
    }
}
