namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for Propeller MGR multi-frame images (ArcFormats/Propeller/ImageMGR.cs,
/// ArcMGR.cs, MIT). An MGR file begins with a u16 frame count followed by a u32 offset table
/// (the first offset equals 2 + count * 4). Each frame at its offset stores a u32 unpacked
/// size, u32 packed size and an LZSS-compressed BMP file. Outputs straight-alpha RGBA.
/// </summary>
public sealed class PropellerMgrImageDecoder()
    : ClassicImage("image.propeller.mgr", "Propeller MGR Image", "Propeller", ".mgr")
{
    private const int MaxFrames = 0x100;
    private const int BmpHeaderProbe = 0x36;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 16 || limits.MaxProbeBytes < 16) return false;
        int count = s.ReadUInt16LE(0);
        if (count <= 0 || count > MaxFrames) return false;

        long first = count == 1 ? 2 : s.ReadUInt32LE(2);
        if (count > 1 && first != 2L + count * 4L) return false;
        if (first + 8 > s.Length) return false;
        uint unpacked = s.ReadUInt32LE(first);
        uint packed = s.ReadUInt32LE(first + 4);
        if (unpacked < BmpHeaderProbe || packed == 0 || first + 8 + packed > s.Length) return false;

        int probeLen = (int)Math.Min(packed, 1024);
        if (probeLen > limits.MaxProbeBytes) probeLen = (int)limits.MaxProbeBytes;
        if (probeLen < 8) return false;
        byte[] packedHead = s.ReadBytesAt(first + 8, probeLen);
        byte[] header = new byte[BmpHeaderProbe];
        int written = Decompress(packedHead, header);
        return written == BmpHeaderProbe && header[0] == 'B' && header[1] == 'M';
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadUInt16LE(0);
        Require(count > 0 && count <= MaxFrames, "Invalid MGR frame count.");
        long[] offsets = new long[count];
        if (count == 1)
        {
            offsets[0] = 2;
        }
        else
        {
            Require(s.ReadUInt32LE(2) == 2L + count * 4L, "Invalid MGR offset table.");
            for (int i = 0; i < count; i++) offsets[i] = s.ReadUInt32LE(2 + i * 4L);
        }

        string stem = Path.GetFileNameWithoutExtension(name);
        var images = new List<DecodedImage>(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                long offset = offsets[i];
                Require(offset >= 2 && offset + 8 <= s.Length, "MGR frame offset is out of range.");
                long unpacked = s.ReadUInt32LE(offset);
                long packed = s.ReadUInt32LE(offset + 4);
                Require(packed > 0 && offset + 8 + packed <= s.Length, "MGR frame payload is truncated.");
                Require(unpacked >= BmpHeaderProbe && unpacked <= c.Limits.MaxMemoryCacheBytes,
                    "MGR frame size exceeds the memory budget.");
                Require(packed <= c.Limits.MaxMemoryCacheBytes, "MGR packed frame exceeds the memory budget.");

                byte[] packedBytes = s.ReadBytesAt(offset + 8, (int)packed);
                byte[] bmp = new byte[unpacked];
                int written = Decompress(packedBytes, bmp);
                Require(written == bmp.Length, "MGR frame did not decompress to its declared size.");
                Require(bmp[0] == 'B' && bmp[1] == 'M', "MGR frame is not a BMP image.");

                var (width, height, rgba) = DecodeBmp(bmp, c);
                images.Add(new DecodedImage(width, height, rgba)
                {
                    Name = count == 1 ? stem : $"{stem}#{i:D4}"
                });
            }
        }
        catch
        {
            foreach (var img in images) img.Dispose();
            throw;
        }

        return ValueTask.FromResult(new DecodedImageSet(images));
    }

    private static (int Width, int Height, byte[] Rgba) DecodeBmp(byte[] bmp, OperationContext c)
    {
        Require(bmp.Length >= 54, "MGR BMP is truncated.");
        int pixelOffset = (int)U32(bmp, 0x0A);
        int dibSize = (int)U32(bmp, 0x0E);
        int width = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(0x12));
        int rawHeight = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(0x16));
        int bpp = BinaryPrimitives.ReadUInt16LittleEndian(bmp.AsSpan(0x1C));
        int compression = (int)U32(bmp, 0x1E);
        Bounds(pixelOffset, 0, bmp.Length);
        Require(width > 0 && rawHeight != 0 && dibSize >= 40, "Invalid MGR BMP header.");
        int height = Math.Abs(rawHeight);
        int stride = Pixels(width, height, c.Limits);

        // 32bpp frames carry a straight BGRA bitmap; decode directly so alpha is preserved
        // even when the BMP header omits an explicit alpha mask.
        if (bpp == 32 && compression is 0 or 3)
        {
            int rowBytes = checked(width * 4);
            Require(pixelOffset + (long)rowBytes * height <= bmp.Length, "MGR 32bpp BMP is truncated.");
            byte[] rgba = new byte[stride];
            bool anyAlpha = false;
            bool topDown = rawHeight < 0;
            for (int y = 0; y < height; y++)
            {
                if ((y & 0x3F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int srcRow = pixelOffset + (topDown ? y : height - 1 - y) * rowBytes;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int s = srcRow + x * 4, d = dstRow + x * 4;
                    byte a = bmp[s + 3];
                    rgba[d] = bmp[s + 2];
                    rgba[d + 1] = bmp[s + 1];
                    rgba[d + 2] = bmp[s];
                    rgba[d + 3] = a;
                    if (a != 0) anyAlpha = true;
                }
            }
            if (!anyAlpha)
                for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
            return (width, height, rgba);
        }

        return SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
    }

    /// <summary>Propeller LZSS: control bytes below 0x20 copy 1-32 literals; otherwise copy an
    /// overlapping match with a 13-bit distance and a 3-bit (+ extension) length.</summary>
    internal static int Decompress(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int src = 0, dst = 0;
        while (dst < output.Length)
        {
            if (src >= input.Length) break;
            int control = input[src++];
            if (control < 0x20)
            {
                int count = Math.Min(control + 1, output.Length - dst);
                int take = Math.Min(count, input.Length - src);
                input.Slice(src, take).CopyTo(output.Slice(dst, take));
                src += take;
                dst += take;
                if (take < count) break;
            }
            else
            {
                int offset = ((control & 0x1F) << 8) + 1;
                int count = control >> 5;
                if (count == 7)
                {
                    if (src >= input.Length) break;
                    count += input[src++];
                }
                if (src >= input.Length) break;
                offset += input[src++];
                if (offset > dst) throw new InvalidDataException("MGR LZSS back-reference is out of range.");
                count = Math.Min(count + 2, output.Length - dst);
                for (int k = 0; k < count; k++) output[dst + k] = output[dst - offset + k];
                dst += count;
            }
        }
        return dst;
    }
}
