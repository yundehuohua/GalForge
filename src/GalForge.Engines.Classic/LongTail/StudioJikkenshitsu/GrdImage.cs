// Format reference (MIT): GARbro-Mod ArcFormats/StudioJikkenshitsu/ImageGRD.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class StudioJikkenshitsuGrdImage()
    : ClassicImage("image.studiojikkenshitsu.grd", "StudioJikkenshitsu GRD Image", "StudioJikkenshitsu", ".grd")
{
    private const int HeaderSize = 0x18;

    protected override bool HasProtection(string name, IBinarySource source) =>
        source.Length >= 6 && (source.ReadUInt8(5) & 0x80) != 0;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GRD "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < HeaderSize + 1 || l.MaxProbeBytes < HeaderSize || !Magic(s, "GRD "u8))
            return false;
        int bpp = s.ReadUInt8(4);
        if (bpp is not (8 or 24)) return false;
        int w = s.ReadUInt16LE(6);
        int h = s.ReadUInt16LE(8);
        int packedLen = s.ReadInt32LE(0x0C);
        int alphaLen = s.ReadInt32LE(0x14);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension ||
            (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        if (packedLen <= 0 || HeaderSize + (long)packedLen > s.Length || alphaLen < 0)
            return false;
        if (alphaLen > 0 && HeaderSize + (long)packedLen >= s.Length)
            return false;
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, HeaderSize, HeaderSize);
        int bpp = hdr[4];
        bool isEncrypted = (hdr[5] & 0x80) != 0;
        int width = Size(U16(hdr, 6), c.Limits.MaxImageDimension);
        int height = Size(U16(hdr, 8), c.Limits.MaxImageDimension);
        int packedLen = I32(hdr, 0x0C);
        int alphaLen = I32(hdr, 0x14);
        int rgbaLen = Pixels(width, height, c.Limits);

        int stride = bpp == 8 ? (width + 3) & ~3 : checked(width * 3);
        int palSize = bpp == 8 ? 0x400 : 0;
        int expectedUnpacked = checked(0x28 + palSize + stride * height);
        Size(expectedUnpacked, c.Limits.MaxMemoryCacheBytes);

        byte[] packed = Bytes(s, HeaderSize, packedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[]? unpacked = null;

        if (!isEncrypted)
        {
            unpacked = Wave2.Lzss(packed, expectedUnpacked, 0, 0xFEE, c.CancellationToken);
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
                candidates = [SjCrypto.GiinOyakoKey];
                foreach (byte[] k in SjCrypto.KnownKeys)
                {
                    if (!k.AsSpan().SequenceEqual(SjCrypto.GiinOyakoKey))
                        candidates.Add(k);
                }
            }

            foreach (byte[] key in candidates)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                byte[] copy = (byte[])packed.Clone();
                SjCrypto.DecryptInPlace(copy, key, c.CancellationToken);
                try
                {
                    byte[] trial = Wave2.Lzss(copy, expectedUnpacked, 0, 0xFEE, c.CancellationToken);
                    if (I32(trial, 0) == 0x28 && I32(trial, 4) == width && Math.Abs(I32(trial, 8)) == height)
                    {
                        unpacked = trial;
                        break;
                    }
                    // Fallback when DIB header inside LZSS stream omits dimensions.
                    if (explicitKeyText is not null || key.AsSpan().SequenceEqual(SjCrypto.GiinOyakoKey))
                        unpacked ??= trial;
                }
                catch (InvalidDataException)
                {
                    continue;
                }
            }
            if (unpacked is null)
                throw Protected(missing: explicitKeyText is null, SjCrypto.KeyParamName);
        }

        ReadOnlySpan<byte> palette = bpp == 8 ? unpacked.AsSpan(0x28, palSize) : default;
        ReadOnlySpan<byte> pixels = unpacked.AsSpan(0x28 + palSize, stride * height);
        byte[] rgba = new byte[rgbaLen];

        if (alphaLen > 0 && bpp == 8)
        {
            long alphaOff = HeaderSize + (long)packedLen;
            byte[] alphaPacked = Bytes(s, alphaOff, s.Length - alphaOff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            int alphaOutLen = Size(alphaLen, c.Limits.MaxMemoryCacheBytes);
            byte[] alpha = Wave2.Lzss(alphaPacked, alphaOutLen, 0, 0xFEE, c.CancellationToken);

            int rowTableBytes = checked(height * 2);
            int linesBytes = checked(height * 4);
            int alphaPos = checked(rowTableBytes + linesBytes);
            Require(alpha.Length >= alphaPos, "Truncated GRD alpha table.");

            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int srcRow = (height - 1 - y) * stride;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    byte code = pixels[srcRow + x];
                    int p = code * 4;
                    int dp = dstRow + x * 4;
                    rgba[dp] = palette[p + 2];
                    rgba[dp + 1] = palette[p + 1];
                    rgba[dp + 2] = palette[p];
                    rgba[dp + 3] = code != 0 ? (byte)0xFF : (byte)0;
                }

                int rowCount = U16(alpha, y * 2);
                int lineIdx = I32(alpha, rowTableBytes + y * 4);
                int asrc = checked(alphaPos + 4 * lineIdx);
                for (int i = 0; i < rowCount; i++)
                {
                    Require(asrc >= alphaPos && asrc + 4 <= alpha.Length, "Invalid GRD alpha entry offset.");
                    int px = U16(alpha, asrc);
                    byte colorIdx = alpha[asrc + 2];
                    byte a = Math.Min(alpha[asrc + 3], (byte)0x0F);
                    if (px < width)
                    {
                        int dp = dstRow + px * 4;
                        if (a > 0)
                        {
                            int p = colorIdx * 4;
                            rgba[dp] = palette[p + 2];
                            rgba[dp + 1] = palette[p + 1];
                            rgba[dp + 2] = palette[p];
                            rgba[dp + 3] = (byte)(a * 0x11);
                        }
                        else
                        {
                            rgba[dp + 3] = 0;
                        }
                    }
                    asrc += 4;
                }
            }
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int srcRow = (height - 1 - y) * stride;
                int dstRow = y * width * 4;
                if (bpp == 8)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int p = pixels[srcRow + x] * 4;
                        int dp = dstRow + x * 4;
                        rgba[dp] = palette[p + 2];
                        rgba[dp + 1] = palette[p + 1];
                        rgba[dp + 2] = palette[p];
                        rgba[dp + 3] = 255;
                    }
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        int sp = srcRow + x * 3;
                        int dp = dstRow + x * 4;
                        rgba[dp] = pixels[sp + 2];
                        rgba[dp + 1] = pixels[sp + 1];
                        rgba[dp + 2] = pixels[sp];
                        rgba[dp + 3] = 255;
                    }
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}
