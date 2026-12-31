namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes DPNG images whose visible surface is stored as PNG tiles in a flat container.
/// Header: "DPNG", version, tile count, canvas width/height.
/// Each tile: x, y, width, height, PNG byte length, flags, reserved, followed by a PNG stream.
/// </summary>
public sealed class DpngImageDecoder()
    : ClassicImage("image.dpng", "DPNG tiled PNG", "DPNG", ".dpng", ".png")
{
    private const uint SupportedVersion = 1;
    private const int HeaderSize = 20;
    private const int TileHeaderSize = 28;
    private const int MaxTiles = 4096;
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("DPNG"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderSize + TileHeaderSize + PngSignature.Length ||
            !Magic(s, "DPNG"u8) ||
            s.ReadUInt32LE(4) != SupportedVersion)
        {
            return false;
        }

        uint tileCount = s.ReadUInt32LE(8);
        int width = s.ReadInt32LE(12);
        int height = s.ReadInt32LE(16);
        if (tileCount is < 1 or > MaxTiles || width <= 0 || height <= 0 ||
            width > limits.MaxImageDimension || height > limits.MaxImageDimension ||
            (ulong)width * (ulong)height * 4UL > (ulong)limits.MaxDecodedImageBytes)
        {
            return false;
        }

        uint firstLength = s.ReadUInt32LE(HeaderSize + 16);
        long firstDataOffset = HeaderSize + TileHeaderSize;
        return firstLength >= PngSignature.Length &&
               firstDataOffset + firstLength <= s.Length &&
               Magic(s, PngSignature, firstDataOffset);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        uint tileCount = s.ReadUInt32LE(8);
        int width = s.ReadInt32LE(12);
        int height = s.ReadInt32LE(16);
        int canvasBytes = Pixels(width, height, c.Limits);
        var canvas = new byte[canvasBytes];
        long position = HeaderSize;
        int decodedTiles = 0;

        for (uint index = 1; index <= tileCount; index++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(position, TileHeaderSize, s.Length);
            int x = s.ReadInt32LE(position);
            int y = s.ReadInt32LE(position + 4);
            int tileWidth = s.ReadInt32LE(position + 8);
            int tileHeight = s.ReadInt32LE(position + 12);
            uint dataLength = s.ReadUInt32LE(position + 16);
            uint flags = s.ReadUInt32LE(position + 20);
            uint reserved = s.ReadUInt32LE(position + 24);
            position += TileHeaderSize;

            if (x < 0 || y < 0 || tileWidth <= 0 || tileHeight <= 0 ||
                x + tileWidth > width || y + tileHeight > height)
            {
                throw new InvalidDataException("DPNG tile is outside the canvas.");
            }

            if ((flags & ~1u) != 0 || reserved != 0)
            {
                throw new FormatFailure(
                    DiagnosticCode.UnsupportedVariant,
                    $"Unsupported DPNG tile flags (flags={flags}, reserved={reserved}).");
            }

            int tileDataLength = Size(dataLength, c.Limits.MaxMemoryCacheBytes);
            Bounds(position, tileDataLength, s.Length);
            byte[] tileData = s.ReadBytesAt(position, tileDataLength);
            position += tileDataLength;

            long remaining = c.Limits.MaxDecodedImageBytes - canvasBytes;
            if (remaining <= 0)
            {
                throw new FormatFailure(
                    DiagnosticCode.ResourceLimitExceeded,
                    "DPNG tile decoding exceeds the configured image memory limit.");
            }

            var tile = PngImageReader.Decode(
                tileData,
                unpremultiply: false,
                c.Limits with { MaxDecodedImageBytes = remaining },
                c.CancellationToken);
            Require(tile.Width == tileWidth && tile.Height == tileHeight,
                "DPNG tile dimensions do not match its header.");

            Blit(canvas, width, height, x, y, tile.Width, tile.Height, tile.Rgba);
            decodedTiles++;
        }

        Require(decodedTiles > 0, "DPNG contains no tiles.");
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["dpng.version"] = SupportedVersion.ToString(),
            ["dpng.tiles"] = decodedTiles.ToString()
        };
        var image = new DecodedImage(width, height, canvas, metadata: metadata) { Name = name };
        return ValueTask.FromResult(new DecodedImageSet([image], metadata));
    }

    private static void Blit(
        byte[] canvas,
        int canvasWidth,
        int canvasHeight,
        int x,
        int y,
        int width,
        int height,
        byte[] tile)
    {
        for (int row = 0; row < height; row++)
        {
            int sourceRow = row * width * 4;
            int destinationRow = ((y + row) * canvasWidth + x) * 4;
            for (int column = 0; column < width; column++)
            {
                int source = sourceRow + column * 4;
                int destination = destinationRow + column * 4;
                int sourceAlpha = tile[source + 3];
                if (sourceAlpha == 0)
                    continue;
                if (sourceAlpha == 255 || canvas[destination + 3] == 0)
                {
                    canvas[destination] = tile[source];
                    canvas[destination + 1] = tile[source + 1];
                    canvas[destination + 2] = tile[source + 2];
                    canvas[destination + 3] = (byte)sourceAlpha;
                    continue;
                }

                int destinationAlpha = canvas[destination + 3];
                int inverseSourceAlpha = 255 - sourceAlpha;
                int weightedDestinationAlpha = destinationAlpha * inverseSourceAlpha / 255;
                int outputAlpha = sourceAlpha + weightedDestinationAlpha;
                int denominator = Math.Max(1, outputAlpha);
                for (int channel = 0; channel < 3; channel++)
                {
                    int value = (tile[source + channel] * sourceAlpha * 255
                        + canvas[destination + channel] * weightedDestinationAlpha * 255)
                        / denominator / 255;
                    canvas[destination + channel] = (byte)Math.Clamp(value, 0, 255);
                }

                canvas[destination + 3] = (byte)Math.Clamp(outputAlpha, 0, 255);
            }
        }
    }
}
