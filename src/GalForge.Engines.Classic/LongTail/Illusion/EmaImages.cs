// Format references (MIT): GARbro-Mod ArcFormats/Illusion/ImageEMA.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class IllusionEmaBmpImage() : ClassicImage("image.illusion.emabmp", "Illusion EMA BMP", "Illusion", ".ema")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x2B || l.MaxProbeBytes < 0x2B) return false;
        Span<byte> hdr = stackalloc byte[0x0D];
        s.ReadExactlyAt(0, hdr);
        if (!hdr.Slice(8, 4).SequenceEqual(".bmp"u8)) return false;
        uint w = U32(hdr, 0);
        uint h = U32(hdr, 4);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        byte[] bmpHead = s.ReadBytesAt(0x0D, 30);
        bmpHead[0] = (byte)'B';
        bmpHead[1] = (byte)'M';
        if (!Wave7Batch1Helper.IsValidBmpHeader(bmpHead, s.Length - 0x0D, l)) return false;
        uint dibSize = U32(bmpHead, 14);
        int bw = dibSize == 12 ? U16(bmpHead, 18) : I32(bmpHead, 18);
        int bh = dibSize == 12 ? U16(bmpHead, 20) : Math.Abs(I32(bmpHead, 22));
        return bw == w && bh == h;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] bmp = Bytes(s, 0x0D, s.Length - 0x0D, max, c.CancellationToken);
        Require(bmp.Length >= 30, "Truncated EMA BMP payload.");
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class IllusionEmaTgaImage() : ClassicImage("image.illusion.ematga", "Illusion EMA TGA", "Illusion", ".ema")
{
    private static readonly TgaImageDecoder InnerTga = new();

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x1F || l.MaxProbeBytes < 0x1F) return false;
        Span<byte> hdr = stackalloc byte[0x0D];
        s.ReadExactlyAt(0, hdr);
        if (!hdr.Slice(8, 4).SequenceEqual(".tga"u8)) return false;
        uint w = U32(hdr, 0);
        uint h = U32(hdr, 4);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        Span<byte> tga = stackalloc byte[18];
        s.ReadExactlyAt(0x0D, tga);
        int tw = U16(tga, 12);
        int th = U16(tga, 14);
        int depth = tga[16];
        return tw == w && th == h && depth is 8 or 16 or 24 or 32;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] tgaBytes = Bytes(s, 0x0D, s.Length - 0x0D, max, c.CancellationToken);
        Require(tgaBytes.Length >= 18, "Truncated EMA TGA payload.");
        int bpp = tgaBytes[16];
        using var tgaSrc = new MemoryBinarySource(tgaBytes);
        var res = await InnerTga.DecodeAsync("image.tga", tgaSrc, c).ConfigureAwait(false);
        if (!res.IsSuccess)
            throw new FormatFailure(res.Error?.Code ?? DiagnosticCode.MalformedData, res.Error?.Message ?? "Failed to decode EMA TGA.");

        var img = res.Value.Images[0];
        if (bpp == 32)
        {
            byte[] rgba = (byte[])img.Pixels.Clone();
            // Upstream EMA/TGA 32bpp stores [A, B, G, R]; remap TgaImageDecoder RGBA output.
            for (int i = 0; i + 3 < rgba.Length; i += 4)
            {
                if ((i & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                byte r = rgba[i], g = rgba[i + 1], b = rgba[i + 2], a = rgba[i + 3];
                rgba[i] = a;
                rgba[i + 1] = r;
                rgba[i + 2] = g;
                rgba[i + 3] = b;
            }
            return new DecodedImageSet([new DecodedImage(img.Width, img.Height, rgba)]);
        }
        return res.Value;
    }
}
