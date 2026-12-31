// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// YuRis/ImageYCG.cs, ImageYDG.cs
namespace GalForge.Engines.Classic;

/// <summary>YU-RIS <c>YCG\0</c> 32-bit split-zlib RGBA image decoder.</summary>
public sealed class YuRisYcgImageDecoder() : ClassicImage("image.yuris.ycg", "YU-RIS YCG", "YU-RIS", ".ycg")
{
    private static ReadOnlySpan<byte> YcgMagic => "YCG\0"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(YcgMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x38
        && s.Length >= 0x38
        && Magic(s, YcgMagic)
        && s.ReadUInt32LE(4) > 0
        && s.ReadUInt32LE(8) > 0
        && s.ReadUInt32LE(4) <= (uint)limits.MaxImageDimension
        && s.ReadUInt32LE(8) <= (uint)limits.MaxImageDimension
        && s.ReadInt32LE(12) == 32
        && s.ReadInt32LE(16) is 1 or 2;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x38 && Magic(s, YcgMagic), "Invalid YCG header.");
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int bpp = s.ReadInt32LE(12);
        int method = s.ReadInt32LE(16);
        Require(bpp == 32, $"Unsupported YCG bit depth {bpp}.");
        if (method == 2)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "YCG YSSnp compression is not supported.");
        Require(method == 1, $"Unsupported YCG compression method {method}.");

        long unpacked1 = s.ReadUInt32LE(0x20);
        long packed1 = s.ReadUInt32LE(0x24);
        long unpacked2 = s.ReadUInt32LE(0x30);
        long packed2 = s.ReadUInt32LE(0x34);
        int rgbaSize = Pixels(w, h, c.Limits);
        Require(checked(unpacked1 + unpacked2) == rgbaSize, "YCG unpacked halves do not match image size.");
        Size(checked(packed1 + packed2 + rgbaSize), c.Limits.MaxMemoryCacheBytes);

        byte[] part1 = Inflate(Bytes(s, 0x38, packed1, c.Limits.MaxMemoryCacheBytes, c.CancellationToken),
            unpacked1, rgbaSize, allowTrailingPadding: true);
        byte[] part2 = Inflate(Bytes(s, checked(0x38L + packed1), packed2, c.Limits.MaxMemoryCacheBytes, c.CancellationToken),
            unpacked2, rgbaSize, allowTrailingPadding: true);

        byte[] rgba = new byte[rgbaSize];
        part1.AsSpan().CopyTo(rgba.AsSpan(0, part1.Length));
        part2.AsSpan().CopyTo(rgba.AsSpan(part1.Length, part2.Length));
        for (int i = 0; i < rgbaSize; i += 4)
        {
            if ((i & 0xFFFF) == 0 && i > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class YuRisYdgImageDecoder() : ClassicImage("image.yuris.ydg", "YU-RIS YDG", "YU-RIS", ".ydg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("YDG\0YU-RIS"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x30 && s.Length >= 0x30 && Magic(s, "YDG\0YU-RIS"u8)
        && s.ReadUInt16LE(0x20) > 0 && s.ReadUInt16LE(0x22) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = Bytes(s, 0, 0x30, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int width = U16(header, 0x20), height = U16(header, 0x22);
        int headerLen = I32(header, 0x10);
        byte[] canvas = new byte[Pixels(width, height, c.Limits)];

        Bounds(headerLen, 4, s.Length);
        int count = Size(s.ReadInt32LE(headerLen), c.Limits.MaxEntryCount);
        Require(count > 0, "YDG has no slices.");
        long tablePos = headerLen + 4L;
        Bounds(tablePos, checked((long)count * 16), s.Length);
        byte[] table = Bytes(s, tablePos, count * 16, c.Limits.MaxIndexBytes, c.CancellationToken);

        int y = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int off = i * 16;
            uint sliceOff = U32(table, off);
            uint sliceSize = U32(table, off + 4);
            int sx = U16(table, off + 8);
            int sh = U16(table, off + 10);
            Require(sx < width && sh > 0 && y < height);
            byte[] sliceData = Bytes(s, sliceOff, Size(sliceSize, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            var (sw, decH, pixels) = sliceData.Length >= 12 && sliceData.AsSpan(0, 4).SequenceEqual("RIFF"u8) && sliceData.AsSpan(8, 4).SequenceEqual("WEBP"u8)
                ? SkiaImageRgba.Decode(sliceData, c.Limits, c.CancellationToken)
                : ClassicWave4Helper.DecodeQoi(sliceData, c.Limits, c.CancellationToken);

            int copyW = Math.Min(sw, width - sx);
            int copyH = Math.Min(Math.Min(decH, sh), height - y);
            if (copyW > 0 && copyH > 0)
            {
                for (int r = 0; r < copyH; r++)
                    Buffer.BlockCopy(pixels, r * sw * 4, canvas, ((y + r) * width + sx) * 4, copyW * 4);
            }
            y += sh;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, canvas)]));
    }
}
