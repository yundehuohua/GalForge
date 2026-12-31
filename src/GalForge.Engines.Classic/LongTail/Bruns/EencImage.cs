// Format reference (MIT): GARbro-Mod ArcFormats/Bruns/ImageEENC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class BrunsEencImage()
    : ClassicImage("image.bruns.eenc", "Bruns EENC/EENZ Image", "Bruns", ".brs", ".eenc", ".eenz", ".png", ".bmp")
{
    private const uint EencKey = 0xDEADBEEFu;

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("EENC"u8, 0), U32("EENZ"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16) return false;
        bool isEenc = Magic(s, "EENC"u8);
        bool isEenz = !isEenc && Magic(s, "EENZ"u8);
        if (!isEenc && !isEenz) return false;

        uint key = s.ReadUInt32LE(4) ^ EencKey;
        int headLen = (int)Math.Min(s.Length - 8, 16);
        byte[] head = s.ReadBytesAt(8, headLen);
        DecryptInPlace(head, key, CancellationToken.None);

        if (isEenz)
        {
            if (head.Length < 2) return false;
            byte cmf = head[0], flg = head[1];
            return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && ((cmf * 256 + flg) % 31) == 0;
        }
        return IsStandardImagePrefix(head);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        bool isCompressed = s.ReadUInt8(3) == (byte)'Z';
        uint key = s.ReadUInt32LE(4) ^ EencKey;
        long max = c.Limits.MaxMemoryCacheBytes;
        byte[] payload = Bytes(s, 8, s.Length - 8, max, c.CancellationToken);
        DecryptInPlace(payload, key, c.CancellationToken);
        if (isCompressed)
        {
            long maxOut = Math.Min(max, checked(c.Limits.MaxDecodedImageBytes + 0x10000L));
            payload = Wave7Batch4Helper.UnpackZlibBounded(payload, maxOut, c.CancellationToken);
        }
        var (w, h, rgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static bool IsStandardImagePrefix(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 8 && b[0] == 0x89 && b.Slice(1, 7).SequenceEqual("PNG\r\n\x1A\n"u8)) return true;
        if (b.Length >= 2 && b[0] == (byte)'B' && b[1] == (byte)'M') return true;
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true;
        if (b.Length >= 6 && (b[..6].SequenceEqual("GIF87a"u8) || b[..6].SequenceEqual("GIF89a"u8))) return true;
        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8)) return true;
        return false;
    }

    internal static void DecryptInPlace(Span<byte> data, uint key, CancellationToken ct)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            data[i] ^= (byte)(key >> ((i & 3) << 3));
        }
    }
}
