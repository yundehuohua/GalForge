// Format reference (MIT): GARbro-Mod ArcFormats/Mixwill/ImagePB00.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MixwillPb00Image()
    : ClassicImage("image.mixwill.pb00", "Mixwill PB00 Image", "Mixwill", ".pb", ".pb00")
{
    private const int HeaderSize = 0x20;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PB00"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < HeaderSize || l.MaxProbeBytes < HeaderSize || !Magic(s, "PB00"u8))
            return false;
        int channels = s.ReadInt32LE(4);
        if (channels is not (3 or 4)) return false;
        uint w = s.ReadUInt32LE(8);
        uint h = s.ReadUInt32LE(0x0C);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension ||
            (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        long total = 0;
        for (int i = 0; i < channels; i++)
        {
            int len = s.ReadInt32LE(0x10 + i * 4);
            if (len <= 0) return false;
            total += len;
        }
        return HeaderSize + total <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, HeaderSize, HeaderSize);
        int channels = I32(hdr, 4);
        int width = Size(U32(hdr, 8), c.Limits.MaxImageDimension);
        int height = Size(U32(hdr, 0x0C), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(width, height, c.Limits);

        byte[] rgba = new byte[rgbaLen];
        if (channels == 3)
        {
            for (int i = 3; i < rgba.Length; i += 4)
                rgba[i] = 255;
        }

        // File channel order is R, G, B (, A), matching RGBA byte offsets 0, 1, 2 (, 3).
        long pos = HeaderSize;
        for (int ch = 0; ch < channels; ch++)
        {
            int len = I32(hdr, 0x10 + ch * 4);
            Require(len > 0, "Invalid PB00 channel length.");
            byte[] stream = Bytes(s, pos, len, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pos += len;

            int dst = ch;
            int j = 0;
            while (j < stream.Length && dst < rgba.Length)
            {
                if ((j & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                sbyte b = unchecked((sbyte)stream[j++]);
                if (b >= 0)
                {
                    int count = b + 1;
                    Require(j + count <= stream.Length, "Truncated PB00 literal run.");
                    for (int k = 0; k < count && dst < rgba.Length; k++)
                    {
                        rgba[dst] = stream[j++];
                        dst += 4;
                    }
                }
                else
                {
                    int count = 1 - b;
                    Require(j < stream.Length, "Truncated PB00 repeat run.");
                    byte val = stream[j++];
                    for (int k = 0; k < count && dst < rgba.Length; k++)
                    {
                        rgba[dst] = val;
                        dst += 4;
                    }
                }
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}
