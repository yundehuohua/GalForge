namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room reader for the merged composite image of Adobe Photoshop PSD files
/// (version 1, 8-bit RGB or grayscale, raw or PackBits RLE). Outputs straight-alpha RGBA8888.
/// </summary>
public sealed class PsdImageDecoder()
    : ClassicImage("image.adobe.psd", "Adobe Photoshop PSD Image", "Adobe", ".psd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("8BPS"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 26 || !Magic(s, "8BPS"u8)) return false;
        int version = s.ReadUInt16BE(4);
        int channels = s.ReadUInt16BE(12);
        uint height = s.ReadUInt32BE(14), width = s.ReadUInt32BE(18);
        int depth = s.ReadUInt16BE(22), mode = s.ReadUInt16BE(24);
        return version == 1 && channels is >= 1 and <= 56 && depth == 8 && mode is 1 or 3 &&
               width > 0 && height > 0 && width <= limits.MaxImageDimension && height <= limits.MaxImageDimension &&
               checked((ulong)width * height * 4) <= (ulong)limits.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] src = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int channels = U16BE(src, 12);
        int height = (int)U32BE(src, 14), width = (int)U32BE(src, 18);
        int mode = U16BE(src, 24);
        int rgbaSize = Pixels(width, height, c.Limits);
        int planeSize = checked(width * height);
        int planeBytes = Size((long)channels * planeSize, c.Limits.MaxDecodedImageBytes);

        long pos = 26;
        pos = SkipBlock(src, pos, "color mode data");
        pos = SkipBlock(src, pos, "image resources");
        pos = SkipBlock(src, pos, "layer and mask information");
        Require(pos + 2 <= src.Length, "PSD image data header out of range.");
        int compression = U16BE(src, (int)pos);
        pos += 2;

        byte[] planes;
        if (compression == 0)
        {
            Require(pos + planeBytes <= src.Length, "PSD raw image data is truncated.");
            planes = src.AsSpan((int)pos, planeBytes).ToArray();
        }
        else if (compression == 1)
        {
            planes = DecodeRle(src, pos, channels, width, height, planeSize, planeBytes, c.CancellationToken);
        }
        else
        {
            throw new InvalidDataException($"Unsupported PSD compression {compression}.");
        }

        byte[] rgba = new byte[rgbaSize];
        bool rgb = mode == 3;
        if (rgb && channels < 3) throw new InvalidDataException("PSD RGB image needs at least three channels.");
        for (int i = 0; i < planeSize; i++)
        {
            int o = i * 4;
            if (rgb)
            {
                rgba[o] = planes[i];
                rgba[o + 1] = planes[planeSize + i];
                rgba[o + 2] = planes[2 * planeSize + i];
                rgba[o + 3] = channels >= 4 ? planes[3 * planeSize + i] : (byte)255;
            }
            else
            {
                byte gray = planes[i];
                rgba[o] = gray;
                rgba[o + 1] = gray;
                rgba[o + 2] = gray;
                rgba[o + 3] = channels >= 2 ? planes[planeSize + i] : (byte)255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static byte[] DecodeRle(byte[] src, long pos, int channels, int width, int height, int planeSize,
        int planeBytes, CancellationToken ct)
    {
        long rowCountsBytes = checked((long)channels * height * 2);
        Require(pos + rowCountsBytes <= src.Length, "PSD RLE row table is truncated.");
        var rowCounts = new int[channels * height];
        for (int i = 0; i < rowCounts.Length; i++) rowCounts[i] = U16BE(src, (int)(pos + i * 2L));
        pos += rowCountsBytes;

        var planes = new byte[planeBytes];
        int dst = 0;
        int rows = 0;
        foreach (int lineCount in rowCounts)
        {
            if ((++rows & 0x3F) == 0) ct.ThrowIfCancellationRequested();
            long lineEnd = pos + lineCount;
            Require(lineCount >= 0 && lineEnd <= src.Length, "PSD RLE row extends past end of file.");
            int written = 0;
            while (pos < lineEnd)
            {
                sbyte header = (sbyte)src[pos++];
                if (header >= 0)
                {
                    int count = header + 1;
                    Require(written + count <= width && pos + count <= lineEnd, "PSD RLE literal run overflow.");
                    src.AsSpan((int)pos, count).CopyTo(planes.AsSpan(dst));
                    pos += count;
                    dst += count;
                    written += count;
                }
                else if (header > -128)
                {
                    int count = 1 - header;
                    Require(written + count <= width && pos < lineEnd, "PSD RLE repeat run overflow.");
                    planes.AsSpan(dst, count).Fill(src[pos++]);
                    dst += count;
                    written += count;
                }
            }
            Require(written == width, "PSD RLE row did not decode the full scanline.");
        }
        return planes;
    }

    private static long SkipBlock(byte[] src, long pos, string label)
    {
        Require(pos + 4 <= src.Length, $"PSD {label} length is out of range.");
        uint length = U32BE(src, (int)pos);
        long next = pos + 4 + length;
        Require(next <= src.Length, $"PSD {label} extends past end of file.");
        return next;
    }

    private static int U16BE(byte[] b, int p) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(p, 2));
    private static uint U32BE(byte[] b, int p) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p, 4));
}
