// Format reference (MIT): GARbro-Mod ArcFormats/BellDa/ImageCP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class BellDaCpImage()
    : ClassicImage("image.bellda.cp", "BellDa CP Bitmap", "BellDa", ".cp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CP"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 5 || l.MaxProbeBytes < 5) return false;
        if (!Magic(s, "CP"u8) || (s.ReadUInt8(2) & 0xC0) != 0xC0 || !Magic(s, "BM"u8, 3))
            return false;
        int probeLen = (int)Math.Min(s.Length - 2, Math.Min(l.MaxProbeBytes - 2, 128));
        if (probeLen < 3) return false;
        byte[] sample = s.ReadBytesAt(2, probeLen);
        byte[] bmpHead = UnpackCpLzss(sample, 54, allowTruncated: true, CancellationToken.None);
        return Wave7Batch1Helper.IsValidBmpHeader(bmpHead, 0, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        long maxPacked = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] packed = Bytes(s, 2, s.Length - 2, maxPacked, c.CancellationToken);
        long maxOut = Math.Min(c.Limits.MaxMemoryCacheBytes, checked(c.Limits.MaxDecodedImageBytes + 0x10000L));
        byte[] bmp = UnpackCpLzss(packed, maxOut, allowTruncated: false, c.CancellationToken);
        Require(bmp.Length >= 54 && bmp[0] == (byte)'B' && bmp[1] == (byte)'M', "Decompressed CP stream is not a BMP.");
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] UnpackCpLzss(ReadOnlySpan<byte> input, long maxBytes, bool allowTruncated, CancellationToken ct)
    {
        byte[] frame = new byte[0x1000];
        int framePos = 1;
        const int frameMask = 0xFFF;
        using var output = new MemoryStream();
        int src = 0;
        long total = 0;

        while (src < input.Length && total < maxBytes)
        {
            if ((total & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 0x80; bit != 0 && total < maxBytes; bit >>= 1)
            {
                if ((ctl & bit) != 0)
                {
                    if (src >= input.Length)
                        return output.ToArray();
                    byte b = input[src++];
                    frame[framePos++ & frameMask] = b;
                    output.WriteByte(b);
                    total++;
                }
                else
                {
                    if (src + 1 >= input.Length)
                        return output.ToArray();
                    int hi = input[src++];
                    int lo = input[src++];
                    int offset = (hi << 4) | (lo >> 4);
                    int count = 2 + (lo & 0x0F);
                    for (int i = 0; i < count && total < maxBytes; i++)
                    {
                        byte v = frame[offset++ & frameMask];
                        frame[framePos++ & frameMask] = v;
                        output.WriteByte(v);
                        total++;
                    }
                }
            }
        }

        if (!allowTruncated && src < input.Length && total >= maxBytes)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Decompressed CP bitmap exceeds limit.");
        return output.ToArray();
    }
}
