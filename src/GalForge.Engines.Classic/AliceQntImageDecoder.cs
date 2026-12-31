namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for AliceSoft <c>QNT\0</c> images (versions 0, 1, and 2).
/// Validates bounded zlib streams with EOF and trailing Adler-32 checksum checks.
/// </summary>
public sealed class AliceQntImageDecoder() : ClassicImage("image.alicesoft.qnt", "AliceSoft QNT", "AliceSoft", ".qnt")
{
    private const int MinHeaderSize = 0x30;
    private static ReadOnlySpan<byte> QntMagic => "QNT\0"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < MinHeaderSize || s.Length < MinHeaderSize || !Magic(s, QntMagic))
        {
            return false;
        }

        int version = s.ReadInt32LE(4);
        if (version is < 0 or > 2)
        {
            return false;
        }

        if (version == 0)
        {
            return s.ReadUInt32LE(0x10) > 0 && s.ReadUInt32LE(0x14) > 0;
        }

        int headerSize = s.ReadInt32LE(8);
        return headerSize >= MinHeaderSize
               && headerSize <= s.Length
               && s.ReadUInt32LE(0x14) > 0
               && s.ReadUInt32LE(0x18) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = Bytes(s, 0, MinHeaderSize, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int version = I32(header, 4);
        Require(version is >= 0 and <= 2, $"Unsupported QNT version {version}.");

        int headerSize;
        int offsetX;
        int offsetY;
        uint rawWidth;
        uint rawHeight;
        uint rgbSizeRaw;
        uint alphaSizeRaw;
        int declaredBpp;

        if (version == 0)
        {
            headerSize = MinHeaderSize;
            offsetX = I32(header, 0x08);
            offsetY = I32(header, 0x0C);
            rawWidth = U32(header, 0x10);
            rawHeight = U32(header, 0x14);
            declaredBpp = I32(header, 0x18);
            rgbSizeRaw = U32(header, 0x20);
            alphaSizeRaw = U32(header, 0x24);
        }
        else
        {
            headerSize = I32(header, 0x08);
            offsetX = I32(header, 0x0C);
            offsetY = I32(header, 0x10);
            rawWidth = U32(header, 0x14);
            rawHeight = U32(header, 0x18);
            declaredBpp = I32(header, 0x1C);
            rgbSizeRaw = U32(header, 0x24);
            alphaSizeRaw = U32(header, 0x28);
        }

        Require(headerSize >= MinHeaderSize, "Invalid QNT header size.");
        int width = Size(rawWidth, c.Limits.MaxImageDimension);
        int height = Size(rawHeight, c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(width, height, c.Limits);

        int rgbPackedSize = Size(rgbSizeRaw, c.Limits.MaxMemoryCacheBytes);
        int alphaPackedSize = Size(alphaSizeRaw, c.Limits.MaxMemoryCacheBytes);
        Bounds(headerSize, rgbPackedSize, s.Length);
        if (alphaPackedSize > 0)
        {
            Bounds(checked((long)headerSize + rgbPackedSize), alphaPackedSize, s.Length);
        }

        int alignedWidth = checked((width + 1) & ~1);
        int alignedHeight = checked((height + 1) & ~1);
        int rgbUnpackedSize = Size(checked((long)alignedWidth * alignedHeight * 3), c.Limits.MaxDecodedImageBytes);
        int alignedAlphaRowSize = alphaPackedSize > 0 ? Size(checked((long)alignedWidth * height), c.Limits.MaxDecodedImageBytes) : 0;
        int maxAlphaUnpackedSize = alphaPackedSize > 0
            ? Size(checked((long)alignedWidth * alignedHeight), c.Limits.MaxDecodedImageBytes)
            : 0;
        int exactAlphaSize = alphaPackedSize > 0 ? Size(checked((long)width * height), c.Limits.MaxDecodedImageBytes) : 0;

        Size(checked((long)rgbPackedSize + rgbUnpackedSize + alphaPackedSize + maxAlphaUnpackedSize),
            c.Limits.MaxMemoryCacheBytes);

        byte[] rgbPacked = Bytes(s, headerSize, rgbPackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgbPlane = Inflate(rgbPacked, rgbUnpackedSize, c.Limits.MaxDecodedImageBytes);
        c.CancellationToken.ThrowIfCancellationRequested();

        byte[]? alphaPlane = null;
        int alphaStride = alignedWidth;
        if (alphaPackedSize > 0)
        {
            byte[] alphaPacked = Bytes(s, checked((long)headerSize + rgbPackedSize), alphaPackedSize,
                c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            alphaPlane = InflateBounded(alphaPacked, maxAlphaUnpackedSize, c.CancellationToken);
            c.CancellationToken.ThrowIfCancellationRequested();
            if (alphaPlane.Length == maxAlphaUnpackedSize || alphaPlane.Length == alignedAlphaRowSize)
            {
                alphaStride = alignedWidth;
            }
            else if (alphaPlane.Length == exactAlphaSize)
            {
                alphaStride = width;
            }
            else
            {
                Require(false, "Invalid QNT alpha plane length.");
            }
        }

        int channels = alphaPlane is not null ? 4 : 3;
        byte[] rgba = new byte[rgbaSize];
        int stride = checked(width * 4);
        int src = 0;

        for (int channel = 0; channel < 3; channel++)
        {
            int dst = channel;
            for (int y = height >> 1; y > 0; y--)
            {
                if ((y & 0x3F) == 0)
                    c.CancellationToken.ThrowIfCancellationRequested();
                for (int x = 0; x < width; x++)
                {
                    rgba[dst] = rgbPlane[src++];
                    rgba[dst + stride] = rgbPlane[src++];
                    dst += 4;
                }

                dst += stride;
                src += 2 * (width & 1);
            }

            if ((height & 1) != 0)
            {
                for (int x = 0; x < width; x++)
                {
                    rgba[dst] = rgbPlane[src];
                    src += 2;
                    dst += 4;
                }

                src += 2 * (width & 1);
            }
        }

        if (alphaPlane is not null)
        {
            int dst = 3;
            for (int y = 0; y < height; y++)
            {
                if ((y & 0x7F) == 0 && y > 0)
                    c.CancellationToken.ThrowIfCancellationRequested();
                int rowSrc = y * alphaStride;
                for (int x = 0; x < width; x++)
                {
                    rgba[dst] = alphaPlane[rowSrc + x];
                    dst += 4;
                }
            }
        }

        // Reverse QNT spatial delta filter in-place inside the 4-channel output buffer.
        // For 3-channel images, alpha bytes remain 0 throughout delta reversal and are set to 255 during the B/R swap.
        int filterDst = 4;
        for (int i = stride - 4; i > 0; i--)
        {
            rgba[filterDst] = unchecked((byte)(rgba[filterDst - 4] - rgba[filterDst]));
            filterDst++;
        }

        for (int y = height - 1; y > 0; y--)
        {
            if ((y & 0x7F) == 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < 4; i++)
            {
                rgba[filterDst] = unchecked((byte)(rgba[filterDst - stride] - rgba[filterDst]));
                filterDst++;
            }

            for (int i = stride - 4; i > 0; i--)
            {
                int avg = (rgba[filterDst - stride] + rgba[filterDst - 4]) >> 1;
                rgba[filterDst] = unchecked((byte)(avg - rgba[filterDst]));
                filterDst++;
            }
        }

        for (int i = 0; i < rgba.Length; i += 4)
        {
            if ((i & 0xFFFF) == 0 && i > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
            if (channels == 3)
            {
                rgba[i + 3] = 255;
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba,
            metadata: new Dictionary<string, string>
            {
                ["qnt.version"] = version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["qnt.bpp"] = (declaredBpp > 0 ? declaredBpp : channels * 8)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture)
            })
        {
            OffsetX = offsetX,
            OffsetY = offsetY
        }]));
    }

    private static byte[] InflateBounded(byte[] packed, int maxLength, CancellationToken cancellationToken)
    {
        Require(packed.Length >= 6, "Invalid zlib length or checksum.");
        using var input = new MemoryStream(packed, writable: false);
        using var z = new System.IO.Compression.ZLibStream(
            input,
            System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream(Math.Min(maxLength, 65536));
        byte[] chunk = new byte[Math.Min(Math.Max(maxLength, 1), 65536)];
        int total = 0;
        while (total < maxLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = z.Read(chunk, 0, Math.Min(chunk.Length, maxLength - total));
            if (read <= 0)
                break;
            output.Write(chunk, 0, read);
            total += read;
        }

        if (total == maxLength)
            Require(z.ReadByte() == -1, "Invalid zlib length or checksum.");

        byte[] data = output.ToArray();
        Require(
            BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(^4)) == Adler(data),
            "Invalid zlib length or checksum.");
        return data;
    }
}
