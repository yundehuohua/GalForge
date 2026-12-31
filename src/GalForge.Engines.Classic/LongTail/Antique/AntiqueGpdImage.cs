// Format references (MIT): GARbro-Mod ArcFormats/Antique/ImageGPD.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AntiqueGpdImage() : ClassicImage("image.antique.gpd", "An*tique GPD", "Antique", ".gpd")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 0x18) return false;
        Span<byte> h = stackalloc byte[0x18];
        s.ReadExactlyAt(0, h);
        // Distinct from Ankh GPD ("gpd\0"): Antique uses uppercase "GPD ".
        if (!h[..4].SequenceEqual("GPD "u8)) return false;
        uint w = U32(h, 8);
        uint hPx = U32(h, 0x0C);
        int colors = I32(h, 0x10);
        int bpp = I32(h, 0x14);
        if (bpp is not (8 or 24 or 32) || w == 0 || hPx == 0) return false;
        if (bpp == 8 && colors is <= 0 or > 256) return false;
        return w <= l.MaxImageDimension && hPx <= l.MaxImageDimension && (long)w * hPx * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x18, 0x18);
        int w = Size(U32(h, 8), c.Limits.MaxImageDimension);
        int hPx = Size(U32(h, 0x0C), c.Limits.MaxImageDimension);
        int colors = I32(h, 0x10);
        int bpp = I32(h, 0x14);
        Require(bpp is 8 or 24 or 32, $"Unsupported Antique GPD bit depth {bpp}.");
        Pixels(w, hPx, c.Limits);

        long pos = 0x18;
        byte[] palette = [];
        if (bpp == 8)
        {
            Require(colors is > 0 and <= 256, "Invalid Antique GPD palette count.");
            int palBytes = colors * 4;
            palette = Bytes(s, pos, palBytes, palBytes, c.CancellationToken);
            pos += palBytes;
        }

        Bounds(pos, 4, s.Length);
        int packedSize = s.ReadInt32LE(pos);
        pos += 4;
        int stride = checked(w * (bpp / 8));
        int unpackedSize = Size(checked((long)stride * hPx), c.Limits.MaxMemoryCacheBytes);
        byte[] raw;
        if (packedSize == -1)
        {
            raw = Bytes(s, pos, unpackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        else
        {
            byte[] packed = Bytes(s, pos, s.Length - pos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            raw = Wave2.Lzss(packed, unpackedSize, 0, 0xFEE, c.CancellationToken);
        }

        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(raw, w, hPx, bpp, stride, hasAlpha: false, flipped: true, palette);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, hPx, rgba)]));
    }
}
