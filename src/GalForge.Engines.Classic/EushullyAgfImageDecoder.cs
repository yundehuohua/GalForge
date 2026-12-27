namespace GalForge.Engines.Classic;

/// <summary>ACGF bitmap sections, with a separate top-down ACIF opacity plane.</summary>
public sealed class EushullyAgfImageDecoder() : ClassicImage("image.eushully.agf", "Eushully AGF", "Eushully", ".agf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 24 || s.Length < 36 || s.ReadUInt32LE(4) is not (1 or 2)) return false;
        uint id = s.ReadUInt32LE(0);
        if (id != 0x46474341 && (id != 0 || !Extension(name))) return false;
        uint header = s.ReadUInt32LE(12), stored = s.ReadUInt32LE(20);
        return header is >= 56 and <= 65536 && stored > 0 && stored <= s.Length - 36;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var limits = c.Limits;
        long headerSize = s.ReadUInt32LE(12), headerPacked = s.ReadUInt32LE(20);
        var header = Section(s, 24, headerPacked, Size(headerSize, limits.MaxMetadataBytes), 0, c);
        int width = I32(header, 20), height = I32(header, 24), depth = U16(header, 30);
        Require(U32(header, 16) == 40 && U16(header, 28) == 1 && U32(header, 32) == 0,
            "Invalid AGF bitmap header.");
        if (depth is not (4 or 8 or 24 or 32))
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported {depth}-bit AGF.");
        int bytes = Pixels(width, height, limits);
        int stride = checked((width * depth + 31) / 32 * 4);
        long data = 24 + headerPacked;
        int expected = checked(stride * height);
        Require(s.ReadUInt32LE(data + 4) == expected, "AGF pixel dimensions do not match the section.");
        long length = s.ReadUInt32LE(data + 8);
        var colors = Section(s, data + 12, length, expected, headerSize, c);
        long tail = data + 12 + length;
        byte[]? alpha = null;
        if (s.ReadUInt32LE(4) == 2 && tail < s.Length)
        {
            Bounds(tail, 36, s.Length);
            Require(Magic(s, "ACIF"u8, tail) && s.ReadInt32LE(tail + 16) == width &&
                s.ReadInt32LE(tail + 20) == height && s.ReadInt32LE(tail + 28) == bytes / 4,
                "Invalid AGF alpha section.");
            alpha = Section(s, tail + 36, s.ReadUInt32LE(tail + 32), bytes / 4, headerSize + expected, c);
        }

        var pixels = new byte[bytes];
        for (int y = 0; y < height; y++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int row = (height - 1 - y) * stride;
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                if (depth <= 8)
                {
                    int index = depth == 8 ? colors[row + x] : (colors[row + x / 2] >> ((1 - (x & 1)) * 4)) & 15;
                    int palette = 56 + index * 4;
                    Require(palette <= header.Length - 4, "AGF palette index out of range.");
                    Bgra(header.AsSpan(palette), pixels.AsSpan(i * 4), 3);
                }
                else Bgra(colors.AsSpan(row + x * (depth / 8)), pixels.AsSpan(i * 4), 3);
                if (alpha != null) pixels[i * 4 + 3] = alpha[i];
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new(width, height, pixels)]));
    }

    private static byte[] Section(IBinarySource s, long pos, long packed, int size, long held, OperationContext c)
    {
        Require(packed > 0);
        Size(checked(held + packed + (packed == size ? 0 : size + 4096L)), c.Limits.MaxMemoryCacheBytes);
        var data = Bytes(s, pos, packed, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        return packed == size ? data : Wave2.Lzss(data, size, cancellationToken: c.CancellationToken);
    }
}
