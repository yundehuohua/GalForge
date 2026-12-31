// Format reference (MIT): GARbro-Mod ArcFormats/Kurumi/ImageGRA.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class KurumiGraImage()
    : ClassicImage("image.kurumi.gra", "Kurumi Virgin Snow GRA", "Kurumi", ".gra")
{
    private const int HeaderSize = 0x20;
    private static ReadOnlySpan<byte> HeaderMagic => "Virgin Snow Compressed Data 1.0"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(HeaderMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length > HeaderSize + 6 && l.MaxProbeBytes >= HeaderSize && Magic(s, HeaderMagic);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        long max = c.Limits.MaxMemoryCacheBytes;
        byte[] payload = Bytes(s, HeaderSize, s.Length - HeaderSize, max, c.CancellationToken);
        for (int i = 0; i < payload.Length; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            payload[i] ^= (i & 1) == 0 ? (byte)0x5A : (byte)0xA5;
        }
        long maxOut = Math.Min(max, checked(c.Limits.MaxDecodedImageBytes + 0x10000L));
        byte[] bmp = Wave7Batch4Helper.UnpackZlibBounded(payload, maxOut, c.CancellationToken);
        Require(bmp.Length >= 54 && bmp[0] == (byte)'B' && bmp[1] == (byte)'M', "Decompressed GRA stream is not a BMP.");
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
