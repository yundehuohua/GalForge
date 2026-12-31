// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// RealLive/ImagePDT.cs, ImageG00Jpeg.cs
namespace GalForge.Engines.Classic;

/// <summary>RealLive / AVG32 <c>PDT10</c> and <c>PDT11</c> LZSS image decoder.</summary>
public sealed class RealLivePdtImageDecoder() : ClassicImage("image.reallive.pdt", "RealLive PDT", "RealLive", ".pdt")
{
    private static ReadOnlySpan<byte> PdtMagic => "PDT1"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(PdtMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x20 || s.Length < 0x20 || !Magic(s, PdtMagic))
            return false;
        byte ver = s.ReadUInt8(4);
        uint w = s.ReadUInt32LE(0x0C);
        uint h = s.ReadUInt32LE(0x10);
        return ver is (byte)'0' or (byte)'1'
               && w > 0 && h > 0
               && w <= (uint)limits.MaxImageDimension
               && h <= (uint)limits.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x20 && Magic(s, PdtMagic), "Invalid PDT1 header.");
        int version = s.ReadUInt8(4) - '0';
        Require(version is 0 or 1, $"Unsupported PDT1 version {version}.");
        int w = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x10), c.Limits.MaxImageDimension);
        uint alphaOff = s.ReadUInt32LE(0x1C);
        int rgbaSize = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);

        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];

        if (version == 0)
        {
            byte[] bgrx = new byte[rgbaSize];
            int src = 0x20, dst = 0, bits = 0, mask = 0, iter = 0;
            while (dst < bgrx.Length)
            {
                if ((++iter & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                mask >>= 1;
                if (mask == 0)
                {
                    Require(src < data.Length, "Truncated PDT10 flag stream.");
                    bits = data[src++];
                    mask = 0x80;
                }
                if ((bits & mask) != 0)
                {
                    Bounds(src, 3, data.Length);
                    bgrx[dst] = data[src++];
                    bgrx[dst + 1] = data[src++];
                    bgrx[dst + 2] = data[src++];
                    dst += 4;
                }
                else
                {
                    Bounds(src, 2, data.Length);
                    int code = U16(data, src);
                    src += 2;
                    int count = (1 + (code & 0xF)) * 4;
                    int dist = (1 + (code >> 4)) * 4;
                    Require(dist <= dst && count <= bgrx.Length - dst, "Invalid PDT10 LZ match.");
                    for (int k = 0; k < count; k++, dst++)
                        bgrx[dst] = bgrx[dst - dist];
                }
            }

            byte[]? alpha = alphaOff != 0 ? UnpackAlpha8(data, (int)alphaOff, pixelCount, c.CancellationToken) : null;
            for (int i = 0; i < pixelCount; i++)
            {
                int p = i * 4;
                rgba[p] = bgrx[p + 2];
                rgba[p + 1] = bgrx[p + 1];
                rgba[p + 2] = bgrx[p];
                rgba[p + 3] = alpha is not null ? alpha[i] : (byte)255;
            }
        }
        else
        {
            Bounds(0x20, 0x440, data.Length);
            Span<int> offsets = stackalloc int[16];
            for (int i = 0; i < 16; i++)
                offsets[i] = I32(data, 0x420 + i * 4);

            byte[] indices = new byte[pixelCount];
            int src = 0x460, dst = 0, bits = 0, mask = 0, iter = 0;
            while (dst < indices.Length)
            {
                if ((++iter & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                mask >>= 1;
                if (mask == 0)
                {
                    Require(src < data.Length, "Truncated PDT11 flag stream.");
                    bits = data[src++];
                    mask = 0x80;
                }
                if ((bits & mask) != 0)
                {
                    Require(src < data.Length, "Truncated PDT11 literal stream.");
                    indices[dst++] = data[src++];
                }
                else
                {
                    Require(src < data.Length, "Truncated PDT11 match byte.");
                    int code = data[src++];
                    int count = Math.Min(2 + (code >> 4), indices.Length - dst);
                    int dist = offsets[code & 0xF];
                    Require(dist > 0, "Invalid PDT11 match distance.");
                    if (dst < dist)
                    {
                        int gap = Math.Min(dist - dst, count);
                        dst += gap;
                        count -= gap;
                    }
                    for (int k = 0; k < count; k++, dst++)
                        indices[dst] = indices[dst - dist];
                }
            }

            byte[]? alpha = alphaOff != 0 ? UnpackAlpha8(data, (int)alphaOff, pixelCount, c.CancellationToken) : null;
            for (int i = 0; i < pixelCount; i++)
            {
                int cp = 0x20 + indices[i] * 4;
                int dp = i * 4;
                rgba[dp] = data[cp + 2];
                rgba[dp + 1] = data[cp + 1];
                rgba[dp + 2] = data[cp];
                rgba[dp + 3] = alpha is not null ? alpha[i] : (byte)255;
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, h, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["pdt.version"] = $"PDT1{version}"
            })
        ]));
    }

    private static byte[] UnpackAlpha8(byte[] data, int src, int pixelCount, CancellationToken ct)
    {
        Require(src >= 0 && src <= data.Length, "Invalid PDT alpha offset.");
        byte[] output = new byte[pixelCount];
        int dst = 0, bits = 0, mask = 0, iter = 0;
        while (dst < pixelCount)
        {
            if ((++iter & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            mask >>= 1;
            if (mask == 0)
            {
                Require(src < data.Length, "Truncated PDT alpha flag stream.");
                bits = data[src++];
                mask = 0x80;
            }
            if ((bits & mask) != 0)
            {
                Require(src < data.Length, "Truncated PDT alpha literal.");
                output[dst++] = data[src++];
            }
            else
            {
                Bounds(src, 2, data.Length);
                int count = 2 + data[src++];
                int dist = 1 + data[src++];
                Require(dist <= dst && count <= pixelCount - dst, "Invalid PDT alpha LZ match.");
                for (int k = 0; k < count; k++, dst++)
                    output[dst] = output[dst - dist];
            }
        }
        return output;
    }
}

public sealed class RealLiveG00JpegImageDecoder() : ClassicImage("image.reallive.g00jpeg", "RealLive G00 JPEG", "RealLive", ".g00")
{
    private static readonly byte[] DefaultKey =
    [
        0x45, 0x0C, 0x85, 0xC0, 0x75, 0x14, 0xE5, 0x5D, 0x8B, 0x55, 0xEC, 0xC0, 0x5B, 0x8B, 0xC3, 0x8B,
        0x81, 0xFF, 0x00, 0x00, 0x04, 0x00, 0x85, 0xFF, 0x6A, 0x00, 0x76, 0xB0, 0x43, 0x00, 0x76, 0x49,
        0x00, 0x8B, 0x7D, 0xE8, 0x8B, 0x75, 0xA1, 0xE0, 0x0C, 0x85, 0xC0, 0xC0, 0x75, 0x78, 0x30, 0x44,
        0x00, 0x85, 0xFF, 0x76, 0x37, 0x81, 0x1D, 0xD0, 0xFF, 0x00, 0x00, 0x75, 0x44, 0x8B, 0xB0, 0x43,
        0x45, 0xF8, 0x8D, 0x55, 0xFC, 0x52, 0x00, 0x76, 0x68, 0x00, 0x00, 0x04, 0x00, 0x6A, 0x43, 0x8B,
        0xB1, 0x43, 0x00, 0x6A, 0x05, 0xFF, 0x50, 0xFF, 0xD3, 0xA1, 0xE0, 0x04, 0x00, 0x56, 0x15, 0x2C,
        0x44, 0x00, 0x85, 0xC0, 0x74, 0x09, 0xC3, 0xA1, 0x5F, 0x5E, 0x33, 0x8B, 0xE5, 0x5D, 0xE0, 0x30,
        0x04, 0x00, 0x81, 0xC6, 0x00, 0x00, 0x81, 0xEF, 0x04, 0x00, 0x85, 0x30, 0x44, 0x00, 0x00, 0x00,
        0x5D, 0xC3, 0x8B, 0x55, 0xF8, 0x8D, 0x5E, 0x5B, 0x4D, 0xFC, 0x51, 0xC4, 0x04, 0x5F, 0x8B, 0xE5,
        0x43, 0x00, 0xEB, 0xD8, 0x8B, 0x45, 0xFF, 0x15, 0xE8, 0x83, 0xC0, 0x57, 0x56, 0x52, 0x2C, 0xB1,
        0x01, 0x00, 0x8B, 0x7D, 0xE8, 0x89, 0x00, 0xE8, 0x45, 0xF4, 0x8B, 0x20, 0x50, 0x6A, 0x47, 0x28,
        0x00, 0x50, 0x53, 0xFF, 0x15, 0x34, 0xE4, 0x6A, 0xB1, 0x43, 0x00, 0x0C, 0x8B, 0x45, 0x00, 0x6A,
        0x8B, 0x4D, 0xEC, 0x89, 0x08, 0x8A, 0x85, 0xC0, 0x45, 0xF0, 0x84, 0x8B, 0x45, 0x10, 0x74, 0x05,
        0xF5, 0x28, 0x01, 0x00, 0x83, 0xC4, 0x52, 0x6A, 0x08, 0x89, 0x45, 0x83, 0xC2, 0x20, 0x00, 0xE8,
        0xE8, 0xF4, 0xFB, 0xFF, 0xFF, 0x8B, 0x8B, 0x5D, 0x45, 0x0C, 0x83, 0xC0, 0x74, 0xC5, 0xF8, 0x53,
        0xC4, 0x08, 0x85, 0xC0, 0x75, 0x56, 0x30, 0x44, 0x8B, 0x1D, 0xD0, 0xF0, 0xA1, 0xE0, 0x00, 0x83,
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 9 || s.Length < 9 || s.ReadUInt8(0) != 3) return false;
        int w = s.ReadUInt16LE(1), h = s.ReadUInt16LE(3);
        if (w is 0 or > 0x8000 || h is 0 or > 0x8000) return false;
        byte b0 = (byte)(s.ReadUInt8(5) ^ DefaultKey[0]);
        byte b1 = (byte)(s.ReadUInt8(6) ^ DefaultKey[1]);
        byte b2 = (byte)(s.ReadUInt8(7) ^ DefaultKey[2]);
        return b0 == 0xFF && b1 == 0xD8 && b2 == 0xFF;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] jpeg = Bytes(s, 5, Size(s.Length - 5, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        for (int i = 0; i < jpeg.Length; i++) jpeg[i] ^= DefaultKey[i & 0xFF];
        var (w, h, rgba) = SkiaImageRgba.Decode(jpeg, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
