// Format references (MIT): GARbro-Mod ArcFormats/Valkyria/ImageMG2.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ValkyriaMg2Image()
    : ClassicImage("image.valkyria.mg2", "Valkyria MG2 Image", "Valkyria", ".mg2")
{
    private static bool TryParse(
        IBinarySource s, ResourceLimits l, out int imageLen, out int alphaLen, out int schemeId)
    {
        imageLen = alphaLen = schemeId = 0;
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x18) return false;
        byte[] hdr = s.ReadBytesAt(0, 0x10);
        if (!DecryptHeader(hdr, s.Length)) return false;
        if (!hdr.AsSpan(4, 3).SequenceEqual("CG0"u8) || hdr[7] < (byte)'0' || hdr[7] > (byte)'3')
            return false;

        int imgLen = I32(hdr, 8);
        int aLen = I32(hdr, 12);
        if (imgLen < 8 || aLen < 0 || 0x10L + imgLen + aLen > s.Length) return false;

        int headLen = Math.Min(imgLen, 8);
        byte[] head = s.ReadBytesAt(0x10, headLen);
        for (int scheme = 1; scheme <= 4; scheme++)
        {
            byte[] trial = (byte[])head.Clone();
            DecryptSlice(trial, scheme, imgLen);
            if (IsPngOrJpegPrefix(trial))
            {
                imageLen = imgLen;
                alphaLen = aLen;
                schemeId = scheme;
                return true;
            }
        }

        if (imgLen <= l.MaxMemoryCacheBytes && imgLen >= 8)
        {
            byte[] v5 = Bytes(s, 0x10, imgLen, l.MaxMemoryCacheBytes);
            ValkyriaCrypto.DecryptIndex(v5, 0x915c1a4c, 5, 0xbd3accdd, 3, (uint)imgLen);
            if (IsPngOrJpegPrefix(v5))
            {
                imageLen = imgLen;
                alphaLen = aLen;
                schemeId = 5;
                return true;
            }
        }
        return false;
    }

    private static bool DecryptHeader(byte[] hdr, long fileLen)
    {
        if (hdr.AsSpan(0, 4).SequenceEqual("MICO"u8)) return true;
        byte[] copy = (byte[])hdr.Clone();
        ValkyriaCrypto.DecryptIndex(copy, 0xd17aca4b, 2, 0x6269b97c, 3, unchecked((uint)fileLen));
        if (copy.AsSpan(0, 4).SequenceEqual("MICO"u8))
        {
            Buffer.BlockCopy(copy, 0, hdr, 0, 16);
            return true;
        }
        ValkyriaCrypto.DecryptHeader2(copy, fileLen);
        if (copy.AsSpan(0, 4).SequenceEqual("MICO"u8))
        {
            Buffer.BlockCopy(copy, 0, hdr, 0, 16);
            return true;
        }
        copy = (byte[])hdr.Clone();
        ValkyriaCrypto.DecryptHeader2(copy, fileLen);
        if (copy.AsSpan(0, 4).SequenceEqual("MICO"u8))
        {
            Buffer.BlockCopy(copy, 0, hdr, 0, 16);
            return true;
        }
        return false;
    }

    private static bool IsPngOrJpegPrefix(ReadOnlySpan<byte> b) =>
        (b.Length >= 4 && b[..4].SequenceEqual([(byte)0x89, (byte)'P', (byte)'N', (byte)'G'])) ||
        (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF && b[3] == 0xE0);

    private static void DecryptSlice(byte[] data, int scheme, int key)
    {
        switch (scheme)
        {
            case 1:
            {
                int threshold = Math.Min(key / 5, data.Length);
                for (int i = 0; i < threshold; i++)
                    data[i] ^= (byte)i;
                break;
            }
            case 2:
            {
                int threshold = Math.Min(Math.Min(25, key), data.Length);
                byte k0 = (byte)key;
                for (int i = 0; i < threshold; i++)
                    data[i] ^= unchecked((byte)(k0 + i));
                break;
            }
            case 3:
            {
                byte k0 = (byte)(key >> 1);
                byte k1 = (byte)((key & 1) + (key >> 3));
                for (int i = 0; i < data.Length; i++)
                    data[i] ^= unchecked((byte)((i >> 4) ^ (i + k0) ^ k1));
                break;
            }
            case 4:
            {
                Span<byte> v0 = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(v0, key);
                byte v1 = unchecked((byte)(v0[1] + v0[3]));
                byte v2 = unchecked((byte)(v0[0] + v0[2]));
                for (int i = 0; i < data.Length; i++)
                {
                    data[i] ^= v1;
                    v1 = unchecked((byte)(v1 + v2));
                }
                break;
            }
            case 5:
                ValkyriaCrypto.DecryptIndex(data, 0x915c1a4c, 5, 0xbd3accdd, 3, unchecked((uint)key));
                break;
        }
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryParse(s, l, out _, out _, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParse(s, c.Limits, out int imageLen, out int alphaLen, out int scheme),
            "Invalid Valkyria MG2 header.");
        byte[] imgBytes = Bytes(s, 0x10, imageLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        DecryptSlice(imgBytes, scheme, imageLen);
        var (w, h, rgba) = SkiaImageRgba.Decode(imgBytes, c.Limits, c.CancellationToken);

        if (alphaLen > 0)
        {
            byte[] alphaBytes = Bytes(s, 0x10L + imageLen, alphaLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            DecryptSlice(alphaBytes, scheme, imageLen);
            var (aw, ah, alphaRgba) = SkiaImageRgba.Decode(alphaBytes, c.Limits, c.CancellationToken);
            if (aw == w && ah == h)
            {
                int count = w * h;
                for (int i = 0; i < count; i++)
                {
                    int p = i * 4;
                    rgba[p + 3] = (byte)((alphaRgba[p] * 77 + alphaRgba[p + 1] * 150 + alphaRgba[p + 2] * 29) >> 8);
                }
            }
        }

        if (scheme >= 2)
        {
            int stride = w * 4;
            byte[] tmp = new byte[stride];
            for (int y = 0; y < h / 2; y++)
            {
                int top = y * stride;
                int bot = (h - 1 - y) * stride;
                Buffer.BlockCopy(rgba, top, tmp, 0, stride);
                Buffer.BlockCopy(rgba, bot, rgba, top, stride);
                Buffer.BlockCopy(tmp, 0, rgba, bot, stride);
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
