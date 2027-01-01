namespace GalForge.Engines.Classic;

internal sealed class BitInput(byte[] data, long length)
{
    private long _position;

    public int Take(int count)
    {
        Require(count is >= 0 and <= 30 && _position + count <= length, "Truncated bit stream.");
        int value = 0;
        for (int i = 0; i < count; i++, _position++)
            value |= ((data[_position >> 3] >> (int)(_position & 7)) & 1) << i;
        return value;
    }

    public int Gamma(bool highFirst = false)
    {
        int zeros = 0;
        while (Take(1) == 0) Require(++zeros <= 30);
        if (!highFirst) return (1 << zeros) | Take(zeros);
        int n = 1;
        while (zeros-- > 0) n = n * 2 + Take(1);
        return n;
    }

    public int Quotient()
    {
        long end = (_position & ~7L) + 32;
        int zeros = 0;
        while (_position < end)
        {
            if (Take(1) != 0) return zeros;
            zeros++;
        }
        return Take(8);
    }
}

public sealed class TlgImageDecoder() : ClassicImage("image.tlg", "TLG", "Kirikiri", ".tlg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        Magic(s, "TLG0.0\0sds\x1a"u8) || Raw(s) || XorKey(s) is not null;

    private static bool Raw(IBinarySource s) => Magic(s, "TLG5.0\0raw\x1a"u8) || Magic(s, "TLG6.0\0raw\x1a"u8);

    private static ReadOnlySpan<byte> XorMagic => "TLG0.0\0sds\x1a"u8;
    private static ReadOnlySpan<byte> XorRaw5Magic => "TLG5.0\0raw\x1a"u8;
    private static ReadOnlySpan<byte> XorRaw6Magic => "TLG6.0\0raw\x1a"u8;

    private static int? XorKey(IBinarySource s)
    {
        if (s.Length < 15) return null;
        int key = s.ReadUInt8(0) ^ (byte)'T';
        if (key == 0) return null;
        Span<byte> header = stackalloc byte[11];
        s.ReadExactlyAt(0, header);
        for (int index = 0; index < header.Length; index++)
            header[index] ^= (byte)key;
        return header.SequenceEqual(XorMagic) || header.SequenceEqual(XorRaw5Magic) ||
               header.SequenceEqual(XorRaw6Magic)
            ? key
            : null;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var image = DecodeOne(name, s, c);
        return ValueTask.FromResult(new DecodedImageSet([image], image.Metadata));
    }

    internal static DecodedImage DecodeOne(string name, IBinarySource s, OperationContext c)
    {
        if (XorKey(s) is int xorKey)
        {
            int decodedLength = Size(s.Length, c.Limits.MaxMemoryCacheBytes);
            byte[] decoded = new byte[decodedLength];
            s.ReadExactlyAt(0, decoded);
            for (int index = 0; index < decoded.Length; index++)
                decoded[index] ^= (byte)xorKey;
            using var plain = new MemoryBinarySource(decoded);
            return DecodeOne(name, plain, c);
        }

        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool wrapper = s.ReadUInt8(3) == '0';
        long length = wrapper ? s.ReadUInt32LE(11) : s.Length;
        using var raw = s.Slice(wrapper ? 15 : 0, length);
        Require(Raw(raw));
        bool six = raw.ReadUInt8(3) == '6';
        int n = raw.ReadUInt8(11), offset = six ? 15 : 12;
        Require(n is 3 or 4 || (six && n == 1));
        int w = raw.ReadInt32LE(offset), h = raw.ReadInt32LE(offset + 4);
        int size = Pixels(w, h, c.Limits);
        if (wrapper)
        {
            Size(s.Length - 15 - length, c.Limits.MaxMetadataBytes);
            for (long p = 15 + length; p < s.Length;)
            {
                uint count = s.ReadUInt32LE(p + 4);
                Bounds(p + 8, count, s.Length);
                if (Magic(s, "tags"u8, p)) ReadTags(s.ReadBytesAt(p + 8, (int)count), tags);
                p += 8L + count;
            }
        }
        var pixels = new byte[size];
        if (six) Decode6(raw, w, h, n, pixels, c);
        else Decode5(raw, w, h, n, pixels, c);
        int Tag(params ReadOnlySpan<string> keys)
        {
            foreach (string key in keys)
            {
                if (tags.TryGetValue(key, out string? raw) && int.TryParse(raw, out int value))
                    return value;
            }
            return 0;
        }
        var image = new DecodedImage(w, h, pixels, metadata: tags)
        {
            OffsetX = Tag("left", "offs_x", "offsetx", "offset_x", "x"),
            OffsetY = Tag("top", "offs_y", "offsety", "offset_y", "y"),
            Name = name
        };
        return image;
    }

    private static void ReadTags(byte[] bytes, Dictionary<string, string> tags)
    {
        int p = 0;
        string? Field()
        {
            if (p >= bytes.Length) return null;
            int length = 0, start = p;
            while (p < bytes.Length && bytes[p] is >= 48 and <= 57)
                length = checked(length * 10 + bytes[p++] - 48);
            if (p == start || p >= bytes.Length || bytes[p++] != ':') return null;
            if (length < 0 || length > bytes.Length - p) return null;
            string text = DecodeTag(bytes.AsSpan(p, length));
            p += length;
            return text;
        }
        while (p < bytes.Length)
        {
            string? key = Field();
            if (key is null || p >= bytes.Length || bytes[p++] != '=') return;
            string? value = Field();
            if (value is null) return;
            tags[key] = value;
            if (p >= bytes.Length || bytes[p++] != ',') return;
        }
    }

    private static string DecodeTag(ReadOnlySpan<byte> raw)
    {
        try { return Utf8.GetString(raw); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(raw); }
    }

    private static byte[] Slide(byte[] src, int count, byte[] window, ref int cursor)
    {
        var dst = new byte[count];
        int p = 0, q = 0;
        while (q < count)
        {
            int flags = src[p++];
            for (int bit = 1; bit <= 128 && q < count; bit <<= 1)
            {
                bool literal = (flags & bit) == 0;
                int index = 0, run = 1;
                if (!literal)
                {
                    int token = U16(src, p);
                    p += 2;
                    index = token & 4095;
                    run = 3 + (token >> 12);
                    if (run == 18) run += src[p++];
                }
                Bounds(q, run, count);
                while (run-- > 0)
                {
                    byte b = literal ? src[p++] : window[index++ & 4095];
                    dst[q++] = window[cursor++ & 4095] = b;
                }
            }
        }
        Require(p == src.Length);
        return dst;
    }

    private static void Decode5(IBinarySource s, int w, int h, int n, byte[] pixels, OperationContext c)
    {
        int rows = s.ReadInt32LE(20);
        Require(rows > 0);
        long p = 24 + 4L * (1 + (h - 1) / rows);
        var window = new byte[4096];
        int cursor = 0;
        var planes = new byte[n][];
        for (int y = 0; y < h; y += Math.Min(rows, h - y))
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(rows, h - y) * w;
            for (int k = 0; k < n; k++)
            {
                int mode = s.ReadUInt8(p);
                var input = Bytes(s, p + 5, s.ReadUInt32LE(p + 1), c.Limits.MaxMemoryCacheBytes);
                p += 5L + input.Length;
                Require(mode == 0 || mode == 1 && input.Length == count);
                planes[k] = mode == 1 ? input : Slide(input, count, window, ref cursor);
            }
            for (int k = 0; k < n; k++)
            {
                int sum = 0;
                for (int i = 0; i < count; i++)
                {
                    if (i % w == 0) sum = 0;
                    sum += planes[k][i] + (k is 0 or 2 ? planes[1][i] : 0);
                    int d = (y * w + i) * 4 + (k is 0 or 2 ? 2 - k : k);
                    pixels[d] = (byte)(sum + (d >= w * 4 ? pixels[d - w * 4] : 0));
                }
            }
        }
        if (n == 3) for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
    }

    private static void Decode6(IBinarySource s, int w, int h, int n, byte[] pixels, OperationContext c)
    {
        if (s.ReadUInt16LE(12) != 0 || s.ReadUInt8(14) != 0)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported TLG6 table or color mode.");
        uint maxBits = s.ReadUInt32LE(23);
        int columns = (w + 7) / 8;
        var window = new byte[4096];
        for (int i = 0; i < window.Length; i++)
            window[i] = (byte)((i & 4) == 0 ? i / 128 : i / 8 % 16);
        int cursor = 0;
        var packed = Bytes(s, 31, s.ReadUInt32LE(27), c.Limits.MaxMemoryCacheBytes);
        var filters = Slide(packed, columns * ((h + 7) / 8), window, ref cursor);
        long p = 31L + packed.Length;
        var channels = new byte[4][];
        for (int k = 0; k < 4; k++) channels[k] = new byte[w * Math.Min(h, 8)];
        for (int y = 0; y < h; y += 8)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int rows = Math.Min(8, h - y);
            for (int k = 0; k < n; k++)
            {
                uint bits = s.ReadUInt32LE(p);
                Require(bits <= maxBits && bits < 1u << 30);
                var bytes = Bytes(s, p + 4, (bits + 7L) / 8, c.Limits.MaxMemoryCacheBytes);
                p += 4L + bytes.Length;
                Residuals(new(bytes, bits), channels[k].AsSpan(0, w * rows));
            }
            for (int row = 0; row < rows; row++)
            for (int x = 0; x < w; x++)
            {
                int block = x / 8, width = Math.Min(8, w - block * 8);
                int index = block * 8 * rows + ((block & 1) == 0 ? row : rows - 1 - row) * width
                    + ((row & 1) == 0 ? x % 8 : width - 1 - x % 8);
                int filter = filters[y / 8 * columns + block];
                var (b, g, r) = Color(filter / 2, channels[0][index], channels[1][index], channels[2][index]);
                int start = ((y + row) * w + x) * 4;
                for (int k = 0; k < n; k++)
                {
                    int d = start + k;
                    int left = x > 0 ? pixels[d - 4] : 0;
                    int up = d >= w * 4 ? pixels[d - 4 * w] : 0;
                    int diag = x > 0 && d >= w * 4 ? pixels[d - 4 * w - 4] : 0;
                    int predicted = (filter & 1) != 0 ? (left + up + 1) / 2 :
                        Math.Clamp(left + up - diag, Math.Min(left, up), Math.Max(left, up));
                    int value = n == 1 ? b : k switch { 0 => r, 1 => g, 2 => b, _ => channels[3][index] };
                    pixels[d] = (byte)(predicted + value);
                }
                if (n == 1) pixels[start + 1] = pixels[start + 2] = pixels[start];
                if (n < 4) pixels[start + 3] = 255;
            }
        }
    }

    // Counts of accumulator values for each Rice parameter, per adaptation phase.
    private static readonly int[][] Runs = [
        [3,7,15,27,63,108,223,448,130], [3,5,13,24,51,95,192,384,257],
        [2,5,12,21,39,86,155,320,384], [2,3,9,18,33,61,129,258,511]
    ];

    private static void Residuals(BitInput input, Span<byte> dest)
    {
        bool nonzero = input.Take(1) != 0;
        int sum = 0, phase = 3;
        while (!dest.IsEmpty)
        {
            int length = input.Gamma();
            var run = dest[..length];
            if (!nonzero) run.Clear();
            else foreach (ref byte value in run)
            {
                int k = 0, remaining = sum;
                while (remaining >= Runs[phase][k]) remaining -= Runs[phase][k++];
                int symbol = (input.Quotient() << k) | input.Take(k);
                Require(symbol <= 255);
                int magnitude = (symbol >> 1) + 1;
                value = (byte)((symbol & 1) != 0 ? magnitude : -magnitude);
                sum += magnitude - 1;
                if (--phase < 0) { sum >>= 1; phase = 3; }
            }
            nonzero = !nonzero;
            dest = dest[length..];
        }
    }

    private static (int, int, int) Color(int filter, int b, int g, int r) => filter switch
    {
        0 => (b, g, r), 1 => (b + g, g, r + g), 2 => (b, g + b, r + b + g),
        3 => (b + r + g, g + r, r), 4 => (b + r, g + b + r, 2 * r + b + g),
        5 => (b + r, g + b + r, r), 6 => (b + g, g, r), 7 => (b, g + b, r),
        8 => (b, g, r + g), 9 => (2 * b + g + r, g + r + b, r + b),
        10 => (b + r, g + r, r), 11 => (b, g + b, r + b), 12 => (b, g + r + b, r + b),
        13 => (b + g, 2 * g + r + b, r + b + g), 14 => (b + g + r, g + r, 2 * r + b + g),
        15 => (b, g + 2 * b, r + 2 * b), _ => throw new InvalidDataException("Invalid TLG6 filter.")
    };
}
