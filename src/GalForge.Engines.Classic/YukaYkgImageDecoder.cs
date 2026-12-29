using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for YukaSystem <c>YKG000</c> image containers (<c>.ykg</c>).
/// Supports obfuscated GNP (<c>\x89GNP</c>), standard PNG, and Windows BMP payloads,
/// inverted separate alpha masks, standalone mask-only files, and optional 32-byte region tables.
/// </summary>
public sealed class YukaYkgImageDecoder()
    : ClassicImage("image.yuka.ykg", "Yuka YKG", "Yuka", ".ykg")
{
    private const int MinHeaderSize = 64;
    private const int RegionRecordSize = 32;
    private static ReadOnlySpan<byte> MagicBytes => "YKG000\0\0"u8;
    private static ReadOnlySpan<byte> GnpSignature => [0x89, (byte)'G', (byte)'N', (byte)'P', 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly record struct YkgHeader(
        long HeaderSize,
        long DataOffset,
        long DataSize,
        long AlphaOffset,
        long AlphaSize,
        long RegionOffset,
        long RegionSize);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        TryParseHeader(s, limits, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out YkgHeader header), "Invalid Yuka YKG header.");

        int width;
        int height;
        byte[] rgba;

        if (header.DataSize > 0 && header.AlphaSize == 0)
        {
            byte[] colorBytes = ReadNormalizedSection(s, header.DataOffset, header.DataSize, c.Limits);
            (width, height, rgba) = SkiaImageRgba.Decode(colorBytes, c.Limits, c.CancellationToken);
        }
        else if (header.DataSize == 0 && header.AlphaSize > 0)
        {
            // Standalone mask-only .ykg files must stay visible rather than being inverted to transparent.
            byte[] maskBytes = ReadNormalizedSection(s, header.AlphaOffset, header.AlphaSize, c.Limits);
            (width, height, rgba) = SkiaImageRgba.Decode(maskBytes, c.Limits, c.CancellationToken);
        }
        else
        {
            Size(checked(header.DataSize + header.AlphaSize), c.Limits.MaxMemoryCacheBytes);
            byte[] colorBytes = ReadNormalizedSection(s, header.DataOffset, header.DataSize, c.Limits);
            byte[] alphaBytes = ReadNormalizedSection(s, header.AlphaOffset, header.AlphaSize, c.Limits);

            (width, height, rgba) = SkiaImageRgba.Decode(colorBytes, c.Limits, c.CancellationToken);
            var (alphaW, alphaH, alphaRgba) = SkiaImageRgba.Decode(alphaBytes, c.Limits, c.CancellationToken);
            Require(alphaW == width && alphaH == height && alphaRgba.Length == rgba.Length,
                "YKG alpha mask dimensions do not match color image dimensions.");

            for (int i = 0; i < rgba.Length; i += 4)
            {
                if ((i & 0x3FFF) == 0)
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                }

                rgba[i + 3] = (byte)(255 - alphaRgba[i]);
            }
        }

        var metadata = new Dictionary<string, string>
        {
            ["ykg.kind"] = header.DataSize == 0 ? "mask" : (header.AlphaSize > 0 ? "color+alpha" : "color"),
            ["ykg.hasAlpha"] = header.AlphaSize > 0 ? "true" : "false"
        };
        if (header.RegionSize > 0 && header.RegionSize % RegionRecordSize == 0)
        {
            metadata["ykg.regions"] = (header.RegionSize / RegionRecordSize).ToString(CultureInfo.InvariantCulture);
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba, metadata: metadata)], metadata));
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits limits, out YkgHeader header)
    {
        header = default;
        if (limits.MaxProbeBytes < MinHeaderSize || s.Length < MinHeaderSize)
        {
            return false;
        }

        Span<byte> head = stackalloc byte[MinHeaderSize];
        s.ReadExactlyAt(0, head);
        if (!head[..8].SequenceEqual(MagicBytes))
        {
            return false;
        }

        long headerSize = U32(head, 8);
        if (headerSize < MinHeaderSize || headerSize > s.Length)
        {
            return false;
        }

        long dataOffset = U32(head, 0x28);
        long dataSize = U32(head, 0x2C);
        long alphaOffset = U32(head, 0x30);
        long alphaSize = U32(head, 0x34);
        long regionOffset = U32(head, 0x38);
        long regionSize = U32(head, 0x3C);

        if (dataSize == 0 && alphaSize == 0)
        {
            return false;
        }

        if (!ValidSection(dataOffset, dataSize, headerSize, s.Length) ||
            !ValidSection(alphaOffset, alphaSize, headerSize, s.Length) ||
            !ValidSection(regionOffset, regionSize, headerSize, s.Length))
        {
            return false;
        }

        header = new YkgHeader(headerSize, dataOffset, dataSize, alphaOffset, alphaSize, regionOffset, regionSize);
        return true;
    }

    private static bool ValidSection(long offset, long size, long headerSize, long totalLength) =>
        size == 0 || (offset >= headerSize && offset <= totalLength && size <= totalLength - offset);

    private static byte[] ReadNormalizedSection(IBinarySource s, long offset, long size, ResourceLimits limits)
    {
        byte[] payload = Bytes(s, offset, size, limits.MaxMemoryCacheBytes);
        if (payload.Length >= 8 && payload.AsSpan(0, 8).SequenceEqual(GnpSignature))
        {
            payload[1] = (byte)'P';
            payload[3] = (byte)'G';
        }

        return payload;
    }
}
