// Format reference (MIT): GARbro-Mod ArcFormats/StudioJikkenshitsu/ImageGRC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class StudioJikkenshitsuGrcImage()
    : ClassicImage("image.studiojikkenshitsu.grc", "StudioJikkenshitsu GRC Image", "StudioJikkenshitsu", ".grc")
{
    private const int HeaderSize = 0x20;
    private const int PaletteSize = 0x400;

    protected override bool HasProtection(string name, IBinarySource source) =>
        source.Length >= 2 && (source.ReadUInt8(1) & 0x80) != 0;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < HeaderSize + PaletteSize || l.MaxProbeBytes < HeaderSize)
            return false;
        byte[] hdr = s.ReadBytesAt(0, HeaderSize);
        if (hdr[0] != 8 || U16(hdr, 2) != 0) return false;
        int w = U16(hdr, 4);
        int h = U16(hdr, 6);
        if (w < 4 || (w & 3) != 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension ||
            (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        int bitsOff = I32(hdr, 8), bitsLen = I32(hdr, 12);
        int dataOff = I32(hdr, 16), dataLen = I32(hdr, 20);
        int alphaOff = I32(hdr, 24), alphaLen = I32(hdr, 28);
        if (bitsOff < HeaderSize + PaletteSize + h || bitsLen < (w / 4) * h || bitsOff > s.Length - bitsLen)
            return false;
        if (dataOff < HeaderSize + PaletteSize || dataLen < 0 || dataOff > s.Length - dataLen)
            return false;
        if (alphaLen < 0 || (alphaLen > 0 && (alphaOff < HeaderSize || alphaOff > s.Length - alphaLen)))
            return false;
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] all = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int width = U16(all, 4);
        int height = U16(all, 6);
        bool isEncrypted = (all[1] & 0x80) != 0;
        int bitsOff = I32(all, 8), bitsLen = I32(all, 12);
        int dataOff = I32(all, 16), dataLen = I32(all, 20);
        int rgbaLen = Pixels(width, height, c.Limits);

        byte[]? decodedIndices = null;
        byte[]? decodedPalette = null;

        if (!isEncrypted)
        {
            decodedPalette = all.AsSpan(HeaderSize, PaletteSize).ToArray();
            decodedIndices = UnpackGrc(all, width, height, bitsOff, bitsLen, dataOff, dataLen, c.CancellationToken);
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
                byte[] copy = (byte[])all.Clone();
                SjCrypto.DecryptInPlace(copy.AsSpan(HeaderSize), key, c.CancellationToken);
                byte[]? trial = UnpackGrc(copy, width, height, bitsOff, bitsLen, dataOff, dataLen, c.CancellationToken);
                if (trial is not null)
                {
                    decodedPalette = copy.AsSpan(HeaderSize, PaletteSize).ToArray();
                    decodedIndices = trial;
                    break;
                }
            }
            if (decodedIndices is null || decodedPalette is null)
                throw Protected(missing: explicitKeyText is null, SjCrypto.KeyParamName);
        }

        if (decodedIndices is null || decodedPalette is null)
            throw new InvalidDataException("Invalid GRC image stream.");

        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = (height - 1 - y) * width;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int p = decodedIndices[srcRow + x] * 4;
                int dp = dstRow + x * 4;
                rgba[dp] = decodedPalette[p + 2];
                rgba[dp + 1] = decodedPalette[p + 1];
                rgba[dp + 2] = decodedPalette[p];
                rgba[dp + 3] = 255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static byte[]? UnpackGrc(
        byte[] buf, int width, int height, int bitsOff, int bitsLen, int dataOff, int dataLen, CancellationToken ct)
    {
        int rowsCtlPos = HeaderSize + PaletteSize;
        if (rowsCtlPos + height > buf.Length) return null;
        int blocks = width / 4;
        if (bitsOff < rowsCtlPos + height || bitsLen < blocks * height || bitsOff + bitsLen > buf.Length)
            return null;
        int dataEnd = dataOff + dataLen;
        if (dataOff < rowsCtlPos || dataEnd > buf.Length) return null;

        int[,] coord =
        {
            { 0, -1, -width, -width - 1 },
            { 0, -1, -2, -3 },
            { 0, -width, -2 * width, -3 * width },
            { 0, -width - 1, -width, -width + 1 }
        };

        byte[] output = new byte[checked(width * height)];
        int bitPos = bitsOff;
        int dataPos = dataOff;
        int dst = 0;

        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int ctl = buf[rowsCtlPos + y];
            if (ctl > 3) return null;
            for (int x = 0; x < blocks; x++)
            {
                int bits = buf[bitPos++];
                for (int shift = 6; shift >= 0; shift -= 2)
                {
                    int p = (bits >> shift) & 3;
                    byte px;
                    if (p != 0)
                    {
                        int refPos = dst + coord[ctl, p];
                        if ((uint)refPos >= (uint)dst) return null;
                        px = output[refPos];
                    }
                    else
                    {
                        if (dataPos >= dataEnd) return null;
                        px = buf[dataPos++];
                    }
                    output[dst++] = px;
                }
            }
        }
        return output;
    }
}
