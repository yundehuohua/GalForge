namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for Softpal / Amuse Craft .pgd images:
/// supports <c>GE \0</c> (methods 1, 2, 3; 24/32-bit) and incremental <c>PGD3</c>/<c>PGD2</c> XOR overlays.
/// </summary>
public sealed class SoftpalPgdImageDecoder() : ClassicImage("image.softpal.pgd", "Softpal PGD", "Softpal / Amuse Craft", ".pgd")
{
    private const int GeHeaderSize = 0x20;
    private const int IncHeaderSize = 0x30;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name))
        {
            return false;
        }

        if (IsGe(s))
        {
            return true;
        }

        return IsIncremental(s, out _);
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        if (IsGe(s))
        {
            return new([DecodeGe(s, c, used: 0)]);
        }

        Require(IsIncremental(s, out string baseName), "Invalid PGD header.");
        return new([await DecodeIncrementalAsync(s, baseName, c).ConfigureAwait(false)]);
    }

    private static bool IsGe(IBinarySource s) =>
        s.Length >= GeHeaderSize + 8
        && Magic(s, "GE \0"u8)
        && s.ReadUInt16LE(0x1C) is 1 or 2 or 3
        && s.ReadUInt32LE(0x0C) > 0
        && s.ReadUInt32LE(0x10) > 0
        && s.ReadInt32LE(0x20) > 0
        && s.ReadInt32LE(0x24) >= 0;

    private static bool IsIncremental(IBinarySource s, out string baseName)
    {
        baseName = string.Empty;
        if (s.Length < IncHeaderSize + 8
            || (!Magic(s, "PGD3"u8) && !Magic(s, "PGD2"u8)))
        {
            return false;
        }

        if (s.ReadUInt16LE(0x08) == 0
            || s.ReadUInt16LE(0x0A) == 0
            || s.ReadUInt16LE(0x0C) is not (24 or 32)
            || s.ReadInt32LE(IncHeaderSize) <= 0
            || s.ReadInt32LE(IncHeaderSize + 4) < 0)
        {
            return false;
        }

        Span<byte> nameBytes = stackalloc byte[0x22];
        s.ReadExactlyAt(0x0E, nameBytes);
        int end = nameBytes.IndexOf((byte)0);
        if (end == 0)
        {
            return false;
        }

        string candidate = Name(end < 0 ? nameBytes : nameBytes[..end]);
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        baseName = candidate;
        return true;
    }

    private static async ValueTask<DecodedImage> DecodeIncrementalAsync(
        IBinarySource s,
        string baseName,
        OperationContext c)
    {
        Require(baseName.IndexOfAny(['/', '\\', ':']) < 0 && !baseName.Contains("..", StringComparison.Ordinal),
            "Invalid PGD base image name.");

        if (c.CompanionResolver is null)
        {
            throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing PGD base image {baseName}.");
        }

        var companion = await c.CompanionResolver.TryOpenCompanionAsync(baseName, c).ConfigureAwait(false);
        if (!companion.IsSuccess)
        {
            throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing PGD base image {baseName}.");
        }

        using var baseSource = companion.Value;
        Require(IsGe(baseSource), $"Invalid PGD base image header: {baseName}.");

        int ox = s.ReadUInt16LE(0x04);
        int oy = s.ReadUInt16LE(0x06);
        int width = s.ReadUInt16LE(0x08);
        int height = s.ReadUInt16LE(0x0A);
        int bpp = s.ReadUInt16LE(0x0C);
        int overlayBytes = Pixels(width, height, c.Limits);

        DecodedImage baseImage = DecodeGe(baseSource, c, used: overlayBytes);
        try
        {
            Require(checked(ox + width) <= baseImage.Width && checked(oy + height) <= baseImage.Height,
                "PGD overlay exceeds base image bounds.");

            int unpackedSize = Size(s.ReadInt32LE(IncHeaderSize), c.Limits.MaxDecodedImageBytes);
            int packedSize = s.ReadInt32LE(IncHeaderSize + 4);
            long dataStart = IncHeaderSize + 8L;
            long dataLength = packedSize > 0 ? packedSize : s.Length - dataStart;
            byte[] packed = Bytes(s, dataStart, dataLength, c.Limits.MaxMemoryCacheBytes);
            byte[] unpacked = UnpackGeLz(packed, unpackedSize, c.CancellationToken);
            int overlayChannels = bpp / 8;
            byte[] overlay = PostProcessDelta(unpacked, 0, width, height, overlayChannels, c.CancellationToken);

            bool baseHasAlpha = baseImage.Metadata.TryGetValue("pgd.bpp", out string? bppText) && bppText == "32";
            bool applyAlpha = overlayChannels == 4 && baseHasAlpha;
            byte[] pixels = baseImage.Pixels;
            int src = 0;

            for (int y = 0; y < height; y++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int dst = checked(((oy + y) * baseImage.Width + ox) * 4);
                for (int x = 0; x < width; x++)
                {
                    // Overlay pixels are BGR(A); XOR per channel matches base RGBA.
                    pixels[dst] ^= overlay[src + 2];
                    pixels[dst + 1] ^= overlay[src + 1];
                    pixels[dst + 2] ^= overlay[src];
                    if (applyAlpha)
                    {
                        pixels[dst + 3] ^= overlay[src + 3];
                    }

                    dst += 4;
                    src += overlayChannels;
                }
            }

            return baseImage;
        }
        catch
        {
            baseImage.Dispose();
            throw;
        }
    }

    private static DecodedImage DecodeGe(IBinarySource s, OperationContext c, long used)
    {
        int offsetX = s.ReadInt32LE(0x04);
        int offsetY = s.ReadInt32LE(0x08);
        int width = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(0x10), c.Limits.MaxImageDimension);
        int method = s.ReadUInt16LE(0x1C);
        int rgbaSize = Pixels(width, height, c.Limits, used);

        int unpackedSize = Size(s.ReadInt32LE(GeHeaderSize), c.Limits.MaxDecodedImageBytes);
        int packedSize = s.ReadInt32LE(GeHeaderSize + 4);
        long dataStart = GeHeaderSize + 8L;
        long dataLength = packedSize > 0 ? packedSize : s.Length - dataStart;
        byte[] packed = Bytes(s, dataStart, dataLength, c.Limits.MaxMemoryCacheBytes);
        byte[] unpacked = UnpackGeLz(packed, unpackedSize, c.CancellationToken);

        return method switch
        {
            1 => DecodeMethod1(unpacked, width, height, offsetX, offsetY, rgbaSize),
            2 => DecodeMethod2(unpacked, width, height, offsetX, offsetY, rgbaSize, c.CancellationToken),
            3 => DecodeMethod3(unpacked, offsetX, offsetY, c, used),
            _ => throw new InvalidDataException($"Unsupported PGD GE compression method {method}.")
        };
    }

    private static DecodedImage DecodeMethod1(byte[] input, int width, int height, int offsetX, int offsetY, int rgbaSize)
    {
        int planeSize = checked(width * height);
        Require(input.Length >= checked(planeSize * 4), "Truncated PGD method 1 planes.");

        byte[] rgba = new byte[rgbaSize];
        int aSrc = 0;
        int rSrc = planeSize;
        int gSrc = planeSize * 2;
        int bSrc = planeSize * 3;
        int dst = 0;
        for (int i = 0; i < planeSize; i++)
        {
            rgba[dst++] = input[rSrc + i];
            rgba[dst++] = input[gSrc + i];
            rgba[dst++] = input[bSrc + i];
            rgba[dst++] = input[aSrc + i];
        }

        return new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string> { ["pgd.method"] = "1", ["pgd.bpp"] = "32" })
        {
            OffsetX = offsetX,
            OffsetY = offsetY
        };
    }

    private static DecodedImage DecodeMethod2(
        byte[] input,
        int width,
        int height,
        int offsetX,
        int offsetY,
        int rgbaSize,
        CancellationToken ct)
    {
        Require((width & 1) == 0 && (height & 1) == 0, "PGD method 2 requires even dimensions.");
        int segmentSize = checked(width * height / 4);
        Require(input.Length >= checked(segmentSize * 6), "Truncated PGD method 2 planes.");

        byte[] rgba = new byte[rgbaSize];
        int src0 = 0;
        int src1 = segmentSize;
        int src2 = segmentSize * 2;
        int dstRow = 0;
        int rowStride = width * 4;
        ReadOnlySpan<int> points = [0, 1, width, width + 1];

        for (int y = height / 2; y > 0; y--)
        {
            ct.ThrowIfCancellationRequested();
            int dst = dstRow;
            int yPos = src2;
            for (int x = width / 2; x > 0; x--)
            {
                int i0 = unchecked((sbyte)input[src0++]);
                int i1 = unchecked((sbyte)input[src1++]);
                int b = 226 * i0;
                int g = -43 * i0 - 89 * i1;
                int r = 179 * i1;

                for (int i = 0; i < points.Length; i++)
                {
                    int p = points[i];
                    int baseValue = input[yPos + p] << 7;
                    int pxOffset = dst + p * 4;
                    rgba[pxOffset] = ClampByte((baseValue + r) >> 7);
                    rgba[pxOffset + 1] = ClampByte((baseValue + g) >> 7);
                    rgba[pxOffset + 2] = ClampByte((baseValue + b) >> 7);
                    rgba[pxOffset + 3] = 255;
                }

                yPos += 2;
                dst += 8;
            }

            src2 += width * 2;
            dstRow += rowStride * 2;
        }

        return new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string> { ["pgd.method"] = "2", ["pgd.bpp"] = "24" })
        {
            OffsetX = offsetX,
            OffsetY = offsetY
        };
    }

    private static DecodedImage DecodeMethod3(byte[] input, int offsetX, int offsetY, OperationContext c, long used)
    {
        Require(input.Length >= 8, "Truncated PGD method 3 inner header.");
        int bpp = U16(input, 2);
        Require(bpp is 24 or 32, $"Unsupported PGD method 3 bit depth {bpp}.");
        int width = U16(input, 4);
        int height = U16(input, 6);
        int rgbaSize = Pixels(width, height, c.Limits, used);

        int channels = bpp / 8;
        byte[] raw = PostProcessDelta(input, 8, width, height, channels, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];
        int pixelCount = checked(width * height);
        for (int i = 0; i < pixelCount; i++)
        {
            Bgra(raw.AsSpan(i * channels, channels), rgba.AsSpan(i * 4, 4), channels);
        }

        return new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string> { ["pgd.method"] = "3", ["pgd.bpp"] = bpp.ToString() })
        {
            OffsetX = offsetX,
            OffsetY = offsetY
        };
    }

    private static byte[] UnpackGeLz(byte[] input, int unpackedSize, CancellationToken ct)
    {
        byte[] output = new byte[unpackedSize];
        int src = 0;
        int dst = 0;
        int ctl = 2;

        while (dst < unpackedSize)
        {
            ct.ThrowIfCancellationRequested();
            ctl >>= 1;
            if (ctl == 1)
            {
                Require(src < input.Length, "Truncated PGD LZ control byte.");
                ctl = input[src++] | 0x100;
            }

            if ((ctl & 1) != 0)
            {
                Bounds(src, 2, input.Length);
                int token = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src, 2));
                src += 2;
                int count = token & 7;
                if ((token & 8) == 0)
                {
                    Require(src < input.Length, "Truncated PGD LZ extended length.");
                    count = (count << 8) | input[src++];
                }

                count += 4;
                int offset = token >> 4;
                Require(offset > 0 && offset <= dst, "Invalid PGD LZ back-reference.");
                Bounds(dst, count, unpackedSize);
                int copyFrom = dst - offset;
                for (int i = 0; i < count; i++)
                {
                    output[dst++] = output[copyFrom++];
                }
            }
            else
            {
                Require(src < input.Length, "Truncated PGD LZ literal count.");
                int count = input[src++];
                Bounds(src, count, input.Length);
                Bounds(dst, count, unpackedSize);
                input.AsSpan(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
            }
        }

        return output;
    }

    private static byte[] PostProcessDelta(byte[] input, int start, int width, int height, int pixelSize, CancellationToken ct)
    {
        int stride = checked(width * pixelSize);
        long needed = checked((long)start + height + (long)height * stride);
        Require(needed <= input.Length, "Truncated PGD delta-filtered pixel stream.");

        byte[] output = new byte[checked(height * stride)];
        int ctl = start;
        int src = start + height;
        int dst = 0;

        for (int row = 0; row < height; row++)
        {
            ct.ThrowIfCancellationRequested();
            byte filter = input[ctl++];
            if ((filter & 1) != 0)
            {
                int prev = dst;
                input.AsSpan(src, pixelSize).CopyTo(output.AsSpan(dst, pixelSize));
                src += pixelSize;
                dst += pixelSize;
                for (int i = pixelSize; i < stride; i++)
                {
                    output[dst++] = unchecked((byte)(output[prev++] - input[src++]));
                }
            }
            else if ((filter & 2) != 0)
            {
                Require(dst >= stride, "Invalid PGD vertical delta filter on first row.");
                int prev = dst - stride;
                for (int i = 0; i < stride; i++)
                {
                    output[dst++] = unchecked((byte)(output[prev++] - input[src++]));
                }
            }
            else
            {
                Require(dst >= stride, "Invalid PGD average delta filter on first row.");
                input.AsSpan(src, pixelSize).CopyTo(output.AsSpan(dst, pixelSize));
                src += pixelSize;
                dst += pixelSize;
                int prev = dst - stride;
                for (int i = pixelSize; i < stride; i++)
                {
                    int avg = (output[prev++] + output[dst - pixelSize]) / 2;
                    output[dst++] = unchecked((byte)(avg - input[src++]));
                }
            }
        }

        return output;
    }

    private static byte ClampByte(int value) => value switch
    {
        < 0 => 0,
        > 255 => 255,
        _ => (byte)value
    };
}
