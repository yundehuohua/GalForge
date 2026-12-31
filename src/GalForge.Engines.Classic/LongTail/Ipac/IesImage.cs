// Format references (MIT): GARbro-Mod ArcFormats/Ipac/ImageIES.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class IpacIesImage()
    : ClassicImage("image.ipac.ies", "IPAC IES2 Image", "Ipac", ".ies")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("IES2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x420 || l.MaxProbeBytes < 0x14 || !Magic(s, "IES2"u8))
            return false;
        uint w = s.ReadUInt32LE(8);
        uint h = s.ReadUInt32LE(0x0C);
        int bpp = s.ReadInt32LE(0x10);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (bpp is not (8 or 24)) return false;
        long bytesNeeded = bpp == 24 ? (long)w * h * 4L : (long)w * h;
        return 0x420L + bytesNeeded <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxImageDimension);
        int bpp = s.ReadInt32LE(0x10);
        int rgbaLen = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);

        if (bpp == 24)
        {
            long rgbLen = checked((long)pixelCount * 3);
            byte[] rgb = Bytes(s, 0x420, rgbLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] alpha = Bytes(s, 0x420 + rgbLen, pixelCount, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] rgba = new byte[rgbaLen];
            for (int i = 0; i < pixelCount; i++)
            {
                if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int sp = i * 3;
                int dp = i * 4;
                rgba[dp] = rgb[sp + 2];
                rgba[dp + 1] = rgb[sp + 1];
                rgba[dp + 2] = rgb[sp];
                rgba[dp + 3] = alpha[i];
            }
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
        }

        Require(bpp == 8, $"Unsupported IES2 color depth: {bpp}.");
        byte[] pal = Bytes(s, 0x20, 0x400, 0x400);
        byte[] idx = Bytes(s, 0x420, pixelCount, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] outRgba = new byte[rgbaLen];
        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = idx[i] * 4;
            int dp = i * 4;
            outRgba[dp] = pal[p];
            outRgba[dp + 1] = pal[p + 1];
            outRgba[dp + 2] = pal[p + 2];
            outRgba[dp + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, outRgba)]));
    }
}

internal sealed class IpacIesRawImage()
    : ClassicImage("image.ipac.iesraw", "IPAC IES Raw Image", "Ipac", ".ies")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Magic(s, "IES2"u8) ||
            !LongTailProbe.Possible(s, l, 0x414) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        if (s.ReadInt32LE(12) != 0) return false;
        uint w = s.ReadUInt32LE(0);
        uint h = s.ReadUInt32LE(4);
        int bpp = s.ReadInt32LE(8);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        if (bpp is not (8 or 32)) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        return (long)w * h * (bpp / 8) == s.Length - 0x414L;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(0), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int bpp = s.ReadInt32LE(8);
        int rgbaLen = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);

        if (bpp == 32)
        {
            byte[] raw = Bytes(s, 0x414, rgbaLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            ClassicWave4Helper.BgraToRgbaInPlace(raw);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, raw)]));
        }

        Require(bpp == 8, $"Unsupported raw IES color depth: {bpp}.");
        byte[] pal = Bytes(s, 0x14, 0x400, 0x400);
        byte[] idx = Bytes(s, 0x414, pixelCount, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = idx[i] * 4;
            int dp = i * 4;
            rgba[dp] = pal[p];
            rgba[dp + 1] = pal[p + 1];
            rgba[dp + 2] = pal[p + 2];
            rgba[dp + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
