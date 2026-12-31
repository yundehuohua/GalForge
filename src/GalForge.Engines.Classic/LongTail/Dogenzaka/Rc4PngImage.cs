// Format reference (MIT): GARbro-Mod ArcFormats/Dogenzaka/ImageRSA.cs (morkt).
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

internal sealed class DogenzakaRc4PngImage()
    : ClassicImage("image.dogenzaka.rc4png", "Dogenzaka RC4 PNG", "Dogenzaka", ".a", ".png")
{
    private static readonly byte[] DefaultKey = SHA1.HashData("Hlk9D28p"u8)[..16];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 33 || l.MaxProbeBytes < 24) return false;
        byte[] head = s.ReadBytesAt(0, 24);
        Rc4InPlace(head, DefaultKey, CancellationToken.None);
        return Wave7Batch1Helper.IsValidPngHeader(head, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] payload = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Rc4InPlace(payload, DefaultKey, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    internal static void Rc4InPlace(Span<byte> data, ReadOnlySpan<byte> key, CancellationToken ct)
    {
        Require(!key.IsEmpty, "Empty RC4 key.");
        Span<byte> state = stackalloc byte[256];
        for (int i = 0; i < 256; i++) state[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + state[i] + key[i % key.Length]) & 0xFF;
            (state[i], state[j]) = (state[j], state[i]);
        }

        int x = 0, y = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            x = (x + 1) & 0xFF;
            byte a = state[x];
            y = (y + a) & 0xFF;
            byte b = state[y];
            state[x] = b;
            state[y] = a;
            data[i] ^= state[(a + b) & 0xFF];
        }
    }
}
