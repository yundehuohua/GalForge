// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Risa SYG image (MAGIC: '$SYG')
public sealed class RisaSygImageDecoder()
    : ClassicImage("image.risa.syg", "Risa SYG", "Risa", ".syg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("$SYG"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20 || !Magic(s, "$SYG"u8)) return false;
        uint w = s.ReadUInt32LE(0x10);
        uint h = s.ReadUInt32LE(0x14);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        long pixels = (long)w * h;
        return pixels * 4 <= l.MaxDecodedImageBytes && 0x20L + pixels * 3 <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x20, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int w = Size(U32(hdr, 0x10), c.Limits.MaxImageDimension);
        int h = Size(U32(hdr, 0x14), c.Limits.MaxImageDimension);
        uint alphaOffset = U32(hdr, 0x1C);
        int rgbaSize = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);
        byte[] bgr = Bytes(s, 0x20, checked((long)pixelCount * 3), c.Limits.MaxDecodedImageBytes, c.CancellationToken);

        byte[] rgba;
        if (alphaOffset != 0)
        {
            Require(alphaOffset >= pixelCount * 3L && 0x20L + alphaOffset + pixelCount <= s.Length);
            byte[] alpha = Bytes(s, 0x20L + alphaOffset, pixelCount, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            rgba = new byte[rgbaSize];
            int src = 0, dst = 0;
            for (int i = 0; i < pixelCount; i++)
            {
                byte b = bgr[src++];
                byte g = bgr[src++];
                byte r = bgr[src++];
                rgba[dst++] = r;
                rgba[dst++] = g;
                rgba[dst++] = b;
                rgba[dst++] = alpha[i];
            }
        }
        else
        {
            rgba = ClassicWave4Helper.Bgr24ToRgba(bgr, w, h, w * 3);
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
