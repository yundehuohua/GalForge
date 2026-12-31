// Format reference (MIT): GARbro-Mod ArcFormats/StudioJikkenshitsu/ImageDAT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class StudioJikkenshitsuDatImage()
    : ClassicImage("image.studiojikkenshitsu.dat", "StudioJikkenshitsu DAT Image", "StudioJikkenshitsu", ".dat")
{
    private const int HeaderSize = 0x22;

    protected override bool HasProtection(string name, IBinarySource source) =>
        source.Length >= 2 && (source.ReadUInt16LE(0) & 8) != 0;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < HeaderSize + 4 || l.MaxProbeBytes < HeaderSize + 4) return false;
        int flags = s.ReadUInt16LE(0);
        if (flags == 0 || (flags & ~0xFF) != 0 || s.ReadUInt8(2) != 1 || s.ReadUInt8(3) != 0)
            return false;
        if (s.ReadInt32LE(4) != 0) return false;
        int w = s.ReadUInt16LE(0x16);
        int h = s.ReadUInt16LE(0x18);
        int colors = s.ReadUInt16LE(0x1E);
        int maxDim = Math.Min(0x2000, l.MaxImageDimension);
        if (w <= 0 || h <= 0 || w > maxDim || h > maxDim || colors > 0x100)
            return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;

        int packedSize = s.ReadInt32LE(HeaderSize);
        if (packedSize < 0) return false;
        long pos = HeaderSize + 4L + colors * 4L;
        long colorLen = packedSize == 0 ? (long)w * h : packedSize;
        if (pos > s.Length - colorLen) return false;
        pos += colorLen;

        if ((flags & 0xF4) == 4)
        {
            if (pos + 4 > s.Length) return false;
            int alphaPacked = s.ReadInt32LE(pos);
            if (alphaPacked < 0) return false;
            pos += 4;
            long alphaLen = alphaPacked == 0 ? ((long)w * h) >> 1 : alphaPacked;
            if (pos > s.Length - alphaLen) return false;
            pos += alphaLen;
        }
        long trailing = s.Length - pos;
        return trailing is >= 0 and <= 16;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, HeaderSize, HeaderSize);
        int flags = U16(hdr, 0);
        bool isEncrypted = (flags & 8) != 0;
        bool hasAlphaFlag = (flags & 0xF4) == 4;
        int width = Size(U16(hdr, 0x16), Math.Min(0x2000, c.Limits.MaxImageDimension));
        int height = Size(U16(hdr, 0x18), Math.Min(0x2000, c.Limits.MaxImageDimension));
        int colors = U16(hdr, 0x1E);
        Require(colors <= 0x100, "Invalid DAT/SPEED palette size.");
        int rgbaLen = Pixels(width, height, c.Limits);

        int packedSize = s.ReadInt32LE(HeaderSize);
        Require(packedSize >= 0, "Negative DAT/SPEED color stream size.");
        long pos = HeaderSize + 4L;
        byte[] palette = [];
        if (colors > 0)
        {
            long palBytes = colors * 4L;
            Bounds(pos, palBytes, s.Length);
            palette = Bytes(s, pos, palBytes, palBytes);
            pos += palBytes;
        }

        int pixelCount = checked(width * height);
        byte[] rawColor = packedSize == 0
            ? Bytes(s, pos, pixelCount, c.Limits.MaxMemoryCacheBytes, c.CancellationToken)
            : Bytes(s, pos, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        pos += packedSize == 0 ? pixelCount : packedSize;

        byte[]? rawAlpha = null;
        int alphaPacked = 0;
        if (hasAlphaFlag && pos + 4 <= s.Length)
        {
            alphaPacked = s.ReadInt32LE(pos);
            pos += 4;
            if (alphaPacked != 0)
            {
                Require(alphaPacked > 0, "Negative DAT/SPEED alpha stream size.");
                rawAlpha = Bytes(s, pos, alphaPacked, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            }
        }

        byte[]? indices = null;
        byte[]? alpha = null;
        byte[]? matchedKey = null;

        if (!isEncrypted)
        {
            indices = packedSize == 0 ? rawColor : UnpackRleStrict(rawColor, pixelCount, c.CancellationToken);
            if (rawAlpha is not null)
                alpha = UnpackRleStrict(rawAlpha, pixelCount >> 1, c.CancellationToken);
        }
        else
        {
            string? explicitKeyText = Key(c, SjCrypto.KeyParamName);
            List<byte[]> candidates;
            if (explicitKeyText is not null)
            {
                if (!SjCrypto.TryParseKeyOverride(explicitKeyText, out byte[] parsed))
                    throw Protected(missing: false, SjCrypto.KeyParamName);
                candidates = [parsed];
            }
            else
            {
                candidates = [.. SjCrypto.KnownKeys];
            }

            foreach (byte[] key in candidates)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                byte[]? trialColor = rawColor;
                if (packedSize != 0)
                {
                    trialColor = (byte[])rawColor.Clone();
                    SjCrypto.DecryptInPlace(trialColor, key, c.CancellationToken);
                    if (!TryUnpackRle(trialColor, pixelCount, c.CancellationToken, out trialColor))
                        continue;
                }
                if (trialColor is null || (colors > 0 && trialColor.Any(v => v >= colors)))
                    continue;
                byte[]? trialAlpha = null;
                if (rawAlpha is not null)
                {
                    byte[] aCopy = (byte[])rawAlpha.Clone();
                    SjCrypto.DecryptInPlace(aCopy, key, c.CancellationToken);
                    if (!TryUnpackRle(aCopy, pixelCount >> 1, c.CancellationToken, out trialAlpha))
                        continue;
                }
                indices = trialColor;
                alpha = trialAlpha;
                matchedKey = key;
                break;
            }
            if (matchedKey is null || indices is null)
                throw Protected(missing: explicitKeyText is null, SjCrypto.KeyParamName);
        }

        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = (height - 1 - y) * width;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int src = srcRow + x;
                int dp = dstRow + x * 4;
                if (colors > 0)
                {
                    int idx = indices[src];
                    if (idx < colors)
                    {
                        int p = idx * 4;
                        rgba[dp] = palette[p + 2];
                        rgba[dp + 1] = palette[p + 1];
                        rgba[dp + 2] = palette[p];
                    }
                }
                else
                {
                    byte g = (byte)(indices[src] & 0xF0);
                    rgba[dp] = g;
                    rgba[dp + 1] = g;
                    rgba[dp + 2] = g;
                }
                if (alpha is not null && (src >> 1) < alpha.Length)
                    rgba[dp + 3] = (byte)(((alpha[src >> 1] >> ((~src & 1) << 2)) & 0x0F) * 0x11);
                else
                    rgba[dp + 3] = 255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static byte[] UnpackRleStrict(ReadOnlySpan<byte> input, int outLen, CancellationToken ct)
    {
        Require(TryUnpackRle(input, outLen, ct, out byte[]? output) && output is not null, "Invalid DAT/SPEED RLE stream.");
        return output!;
    }

    private static bool TryUnpackRle(ReadOnlySpan<byte> input, int outLen, CancellationToken ct, out byte[]? output)
    {
        output = null;
        byte[] buf = new byte[outLen];
        int src = 0, dst = 0, state = 0;
        byte pixel = 0;
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (src >= input.Length) return false;
            int rep = input[src++];
            if (state == 0)
            {
                state = 1;
                buf[dst++] = (byte)rep;
            }
            else if (state == 1)
            {
                if (buf[dst - 1] == rep)
                {
                    pixel = (byte)rep;
                    state = 2;
                }
                buf[dst++] = (byte)rep;
            }
            else
            {
                int count = rep - 2;
                if (count < 0 || dst + count > outLen) return false;
                buf.AsSpan(dst, count).Fill(pixel);
                dst += count;
                state = 0;
            }
        }
        output = buf;
        return true;
    }
}
