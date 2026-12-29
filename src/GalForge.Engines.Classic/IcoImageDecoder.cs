namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Windows ICO files. Both embedded PNG frames and BMP/DIB frames are supported.
/// The largest frame is selected for preview; palette and bit-mask DIB variants are handled.
/// </summary>
public sealed class IcoImageDecoder()
    : ClassicImage("image.ico", "Windows Icon / Cursor", "Windows", ".ico", ".cur")
{
    private const int DirectoryHeaderSize = 6;
    private const int DirectoryEntrySize = 16;
    private const int MaxFrames = 1024;
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    private sealed record IconFrame(int Width, int Height, int ReportedBits, uint Offset, uint Length, int HotX, int HotY);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < DirectoryHeaderSize + DirectoryEntrySize ||
            s.ReadUInt16LE(0) != 0 ||
            s.ReadUInt16LE(2) is not (1 or 2))
        {
            return false;
        }

        int count = s.ReadUInt16LE(4);
        if (count is < 1 or > MaxFrames)
            return false;
        long directoryEnd = DirectoryHeaderSize + (long)count * DirectoryEntrySize;
        if (directoryEnd > s.Length)
            return false;

        for (int index = 0; index < count; index++)
        {
            long entry = DirectoryHeaderSize + (long)index * DirectoryEntrySize;
            uint length = s.ReadUInt32LE(entry + 8);
            uint offset = s.ReadUInt32LE(entry + 12);
            if (length == 0 || offset < directoryEnd || (long)offset + length > s.Length)
                return false;
        }

        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        bool isCursor = s.ReadUInt16LE(2) == 2;
        int count = s.ReadUInt16LE(4);
        var frames = new List<IconFrame>(count);
        long directoryEnd = DirectoryHeaderSize + (long)count * DirectoryEntrySize;
        for (int index = 0; index < count; index++)
        {
            long entry = DirectoryHeaderSize + (long)index * DirectoryEntrySize;
            int frameWidth = s.ReadUInt8(entry);
            int frameHeight = s.ReadUInt8(entry + 1);
            if (frameWidth == 0) frameWidth = 256;
            if (frameHeight == 0) frameHeight = 256;
            int hotX = isCursor ? s.ReadUInt16LE(entry + 4) : 0;
            int hotY = isCursor ? s.ReadUInt16LE(entry + 6) : 0;
            int reportedBits = isCursor ? 0 : s.ReadUInt16LE(entry + 6);
            uint length = s.ReadUInt32LE(entry + 8);
            uint offset = s.ReadUInt32LE(entry + 12);
            if (length == 0 || offset < directoryEnd || (long)offset + length > s.Length)
            {
                throw new InvalidDataException("ICO frame is outside the file.");
            }

            frames.Add(new(frameWidth, frameHeight, reportedBits, offset, length, hotX, hotY));
        }

        IconFrame selected = frames
            .OrderByDescending(frame => (long)frame.Width * frame.Height)
            .ThenByDescending(frame => frame.ReportedBits is > 0 and <= 32 ? frame.ReportedBits : 0)
            .ThenByDescending(frame => frame.Length)
            .First();
        int payloadLength = Size(selected.Length, c.Limits.MaxMemoryCacheBytes);
        byte[] payload = s.ReadBytesAt(selected.Offset, payloadLength);

        int width, height;
        byte[] pixels;
        if (payload.AsSpan().StartsWith(PngSignature))
        {
            var png = PngImageReader.Decode(
                payload,
                unpremultiply: false,
                c.Limits,
                c.CancellationToken);
            width = png.Width;
            height = png.Height;
            pixels = png.Rgba;
        }
        else
        {
            (width, height, pixels) = DecodeDib(payload, c);
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ico.frames"] = count.ToString(),
            ["ico.selectedFrame"] = $"{width}x{height}"
        };
        if (isCursor)
            metadata["cur.hotspot"] = $"{selected.HotX},{selected.HotY}";
        var image = new DecodedImage(width, height, pixels, metadata: metadata) { Name = name };
        return ValueTask.FromResult(new DecodedImageSet([image], metadata));
    }

    private static (int Width, int Height, byte[] Pixels) DecodeDib(byte[] data, OperationContext c)
    {
        Require(data.Length >= 12, "ICO DIB header is truncated.");
        int headerSize = I32(data, 0);
        int width, totalHeight, bitsPerPixel, paletteEntrySize, paletteOffset;
        uint compression = 0;
        uint colorsUsed = 0;
        uint redMask = 0x7C00, greenMask = 0x03E0, blueMask = 0x001F, alphaMask = 0;
        bool hasMasks = false;

        if (headerSize == 12)
        {
            width = U16(data, 4);
            totalHeight = U16(data, 6);
            bitsPerPixel = U16(data, 10);
            paletteEntrySize = 3;
            paletteOffset = 12;
        }
        else
        {
            Require(headerSize >= 40 && headerSize <= data.Length, "Invalid ICO DIB header size.");
            width = I32(data, 4);
            totalHeight = I32(data, 8);
            bitsPerPixel = U16(data, 14);
            compression = U32(data, 16);
            colorsUsed = U32(data, 32);
            paletteEntrySize = 4;
            paletteOffset = headerSize;

            if (compression is 3 or 6)
            {
                int maskCount = compression == 6 ? 4 : 3;
                Require(paletteOffset + maskCount * 4 <= data.Length,
                    "ICO DIB bit masks are truncated.");
                redMask = U32(data, paletteOffset);
                greenMask = U32(data, paletteOffset + 4);
                blueMask = U32(data, paletteOffset + 8);
                if (maskCount == 4)
                    alphaMask = U32(data, paletteOffset + 12);
                paletteOffset += maskCount * 4;
                hasMasks = true;
            }
            else if (compression != 0)
            {
                throw new FormatFailure(
                    DiagnosticCode.UnsupportedVariant,
                    $"Unsupported ICO DIB compression method {compression}.");
            }
        }

        Require(width > 0 && totalHeight != 0, "Invalid ICO DIB dimensions.");
        Require(totalHeight % 2 == 0, "ICO DIB height must contain the XOR and AND masks.");
        int height = Math.Abs(totalHeight) / 2;
        bool bottomUp = totalHeight > 0;
        Require(height > 0, "Invalid ICO DIB height.");
        Require(bitsPerPixel is 1 or 4 or 8 or 16 or 24 or 32,
            "Unsupported ICO DIB bit depth.");
        int canvasBytes = Pixels(width, height, c.Limits);

        int paletteColors = 0;
        if (bitsPerPixel <= 8)
        {
            paletteColors = colorsUsed != 0 ? checked((int)colorsUsed) : 1 << bitsPerPixel;
            Require(paletteColors is > 0 and <= 256, "Invalid ICO DIB palette size.");
            Bounds(paletteOffset, (long)paletteColors * paletteEntrySize, data.Length);
        }

        int paletteBytes = checked(paletteColors * paletteEntrySize);
        int xorStride = checked(((width * bitsPerPixel + 31) / 32) * 4);
        int xorOffset = checked(paletteOffset + paletteBytes);
        int xorBytes = checked(xorStride * height);
        Bounds(xorOffset, xorBytes, data.Length);
        int andStride = checked(((width + 31) / 32) * 4);
        int andOffset = checked(xorOffset + xorBytes);
        int andBytes = checked(andStride * height);
        bool hasAndMask = andOffset + andBytes <= data.Length;
        if (bitsPerPixel != 32)
            Require(hasAndMask, "ICO DIB transparency mask is truncated.");

        var pixels = new byte[canvasBytes];
        bool anyAlpha = false;
        for (int y = 0; y < height; y++)
        {
            int sourceRow = bottomUp ? height - 1 - y : y;
            int row = xorOffset + sourceRow * xorStride;
            for (int x = 0; x < width; x++)
            {
                int destination = (y * width + x) * 4;
                byte blue = 0, green = 0, red = 0, alpha = 255;
                switch (bitsPerPixel)
                {
                    case 1:
                    case 4:
                    case 8:
                    {
                        int index;
                        if (bitsPerPixel == 1)
                        {
                            Require(row + (x >> 3) < data.Length, "ICO 1-bit pixel is truncated.");
                            index = (data[row + (x >> 3)] >> (7 - (x & 7))) & 1;
                        }
                        else if (bitsPerPixel == 4)
                        {
                            Require(row + (x >> 1) < data.Length, "ICO 4-bit pixel is truncated.");
                            byte packed = data[row + (x >> 1)];
                            index = (x & 1) == 0 ? packed >> 4 : packed & 0x0F;
                        }
                        else
                        {
                            Require(row + x < data.Length, "ICO 8-bit pixel is truncated.");
                            index = data[row + x];
                        }

                        Require(index < paletteColors, "ICO palette index is out of range.");
                        int palette = paletteOffset + index * paletteEntrySize;
                        blue = data[palette];
                        green = data[palette + 1];
                        red = data[palette + 2];
                        break;
                    }
                    case 16:
                    {
                        Require(row + x * 2 + 1 < data.Length, "ICO 16-bit pixel is truncated.");
                        uint value = (uint)U16(data, row + x * 2);
                        if (!hasMasks)
                        {
                            redMask = 0x7C00;
                            greenMask = 0x03E0;
                            blueMask = 0x001F;
                        }
                        red = ExpandMasked(value, redMask);
                        green = ExpandMasked(value, greenMask);
                        blue = ExpandMasked(value, blueMask);
                        if (alphaMask != 0)
                        {
                            alpha = ExpandMasked(value, alphaMask);
                            anyAlpha |= alpha != 0;
                        }
                        break;
                    }
                    case 24:
                    {
                        Require(row + x * 3 + 2 < data.Length, "ICO 24-bit pixel is truncated.");
                        blue = data[row + x * 3];
                        green = data[row + x * 3 + 1];
                        red = data[row + x * 3 + 2];
                        break;
                    }
                    case 32:
                    {
                        Require(row + x * 4 + 3 < data.Length, "ICO 32-bit pixel is truncated.");
                        if (hasMasks)
                        {
                            uint value = U32(data, row + x * 4);
                            red = ExpandMasked(value, redMask);
                            green = ExpandMasked(value, greenMask);
                            blue = ExpandMasked(value, blueMask);
                            alpha = alphaMask != 0 ? ExpandMasked(value, alphaMask) : (byte)0;
                        }
                        else
                        {
                            blue = data[row + x * 4];
                            green = data[row + x * 4 + 1];
                            red = data[row + x * 4 + 2];
                            alpha = data[row + x * 4 + 3];
                        }

                        anyAlpha |= alpha != 0;
                        break;
                    }
                }

                pixels[destination] = red;
                pixels[destination + 1] = green;
                pixels[destination + 2] = blue;
                pixels[destination + 3] = alpha;
            }
        }

        if (hasAndMask)
        {
            for (int y = 0; y < height; y++)
            {
                int sourceRow = bottomUp ? height - 1 - y : y;
                int row = andOffset + sourceRow * andStride;
                for (int x = 0; x < width; x++)
                {
                    bool transparent = (data[row + (x >> 3)] & (0x80 >> (x & 7))) != 0;
                    int destination = (y * width + x) * 4 + 3;
                    if (transparent)
                        pixels[destination] = 0;
                    else if (bitsPerPixel != 32 || !anyAlpha)
                        pixels[destination] = 255;
                }
            }
        }
        else if (bitsPerPixel == 32 && !anyAlpha)
        {
            for (int alpha = 3; alpha < pixels.Length; alpha += 4)
                pixels[alpha] = 255;
        }

        return (width, height, pixels);
    }

    private static byte ExpandMasked(uint value, uint mask)
    {
        if (mask == 0)
            return 0;
        int shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
        uint narrowedMask = mask >> shift;
        uint extracted = (value >> shift) & narrowedMask;
        return (byte)((extracted * 255u + (narrowedMask >> 1)) / narrowedMask);
    }
}
