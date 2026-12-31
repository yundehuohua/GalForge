// Format reference: GARbro-Mod ArcFormats/AliceSoft/ImageAJP.cs (MIT, morkt).
namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for AliceSoft <c>AJP\0</c> encrypted JPEG images with optional zlib or PMS8 alpha masks.
/// </summary>
public sealed class AliceAjpImageDecoder()
    : ClassicImage("image.alicesoft.ajp", "AliceSoft AJP", "AliceSoft", ".ajp")
{
    private static ReadOnlySpan<byte> AjpMagic => "AJP\0"u8;
    private static ReadOnlySpan<byte> HeaderKey =>
    [
        0x5D, 0x91, 0xAE, 0x87, 0x4A, 0x56, 0x41, 0xCD,
        0x83, 0xEC, 0x4C, 0x92, 0xB5, 0xCB, 0x16, 0x34
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(AjpMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x24 || s.Length < 0x24 || !Magic(s, AjpMagic))
            return false;
        int version = s.ReadInt32LE(4);
        if (version < 0 || (version > 0 && s.Length < 0x28))
            return false;
        uint w = s.ReadUInt32LE(0x0C);
        uint h = s.ReadUInt32LE(0x10);
        uint imgSize = s.ReadUInt32LE(0x18);
        return w > 0 && h > 0 && w <= limits.MaxImageDimension && h <= limits.MaxImageDimension && imgSize > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x24 && Magic(s, AjpMagic), "Invalid AJP header.");
        int version = s.ReadInt32LE(4);
        Require(version >= 0 && (version == 0 || s.Length >= 0x28), "Invalid AJP version header.");

        int width = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(0x10), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(width, height, c.Limits);

        long imgOffset = s.ReadUInt32LE(0x14);
        long imgSize = s.ReadUInt32LE(0x18);
        long alphaOffset = s.ReadUInt32LE(0x1C);
        long alphaSize = s.ReadUInt32LE(0x20);
        long alphaUnpacked = version > 0 ? s.ReadUInt32LE(0x24) : 0;

        Require(imgSize > 0, "AJP JPEG payload is empty.");
        byte[] jpeg = Bytes(s, imgOffset, imgSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        XorPrefix(jpeg);

        var (decW, decH, rgba) = SkiaImageRgba.Decode(jpeg, c.Limits, c.CancellationToken);
        Require(decW == width && decH == height && rgba.Length == rgbaSize, "AJP JPEG dimensions mismatch.");

        if (alphaOffset != 0 && alphaSize != 0)
        {
            byte[] alphaRaw = Bytes(s, alphaOffset, alphaSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            XorPrefix(alphaRaw);
            int pixelCount = checked(width * height);
            byte[] alpha;
            if (alphaUnpacked != 0)
            {
                alpha = Inflate(alphaRaw, alphaUnpacked, c.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true);
                Require(alpha.Length >= pixelCount, "AJP zlib alpha mask is shorter than image.");
            }
            else
            {
                alpha = DecodePms8AlphaMask(alphaRaw, width, height, c.Limits, c.CancellationToken);
            }

            for (int i = 0; i < pixelCount; i++)
            {
                if ((i & 0xFFFF) == 0 && i > 0)
                    c.CancellationToken.ThrowIfCancellationRequested();
                rgba[i * 4 + 3] = alpha[i];
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ajp.version"] = version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["ajp.alpha"] = alphaOffset != 0 && alphaSize != 0 ? (alphaUnpacked != 0 ? "zlib" : "pms8") : "none"
            })
        ]));
    }

    private static void XorPrefix(byte[] data)
    {
        int n = Math.Min(HeaderKey.Length, data.Length);
        for (int i = 0; i < n; i++)
            data[i] ^= HeaderKey[i];
    }

    private static byte[] DecodePms8AlphaMask(
        byte[] input, int expectedW, int expectedH, ResourceLimits limits, CancellationToken ct)
    {
        Bounds(0, 0x40, input.Length);
        int width = Size(I32(input, 0x18), limits.MaxImageDimension);
        int height = Size(I32(input, 0x1C), limits.MaxImageDimension);
        Require(width == expectedW && height == expectedH, "AJP alpha mask dimensions mismatch.");

        int src = I32(input, 0x20);
        int palOffset = I32(input, 0x24);
        Require(src >= 0x40 && src <= input.Length, "Invalid AJP alpha mask data offset.");
        Bounds(palOffset, 0x300, input.Length);

        int countTotal = checked(width * height);
        Size(countTotal, limits.MaxDecodedImageBytes);
        byte[] pixels = new byte[countTotal];
        int dst = 0, iter = 0;

        while (dst < pixels.Length)
        {
            if ((++iter & 0x3FFF) == 0)
                ct.ThrowIfCancellationRequested();
            if (src >= input.Length)
                break;

            int code = input[src++];
            if (code < 0xF8)
            {
                pixels[dst++] = (byte)code;
                continue;
            }

            switch (code)
            {
                case 0xF8:
                    Require(src < input.Length, "Truncated AJP mask literal.");
                    pixels[dst++] = input[src++];
                    break;

                case 0xFC:
                {
                    Require(src < input.Length, "Truncated AJP mask pair repeat count.");
                    int repeat = input[src++] * 2 + 4;
                    Bounds(src, 2, input.Length);
                    int copyLen = repeat + 2;
                    Require(copyLen <= pixels.Length - dst, "AJP mask pair repeat overflows buffer.");
                    byte p0 = input[src++];
                    byte p1 = input[src++];
                    for (int i = 0; i < copyLen; i += 2)
                    {
                        pixels[dst + i] = p0;
                        pixels[dst + i + 1] = p1;
                    }
                    dst += copyLen;
                    break;
                }

                case 0xFD:
                {
                    Bounds(src, 2, input.Length);
                    int repeat = input[src++] + 4;
                    byte val = input[src++];
                    Require(repeat <= pixels.Length - dst, "AJP mask RLE overflows buffer.");
                    pixels.AsSpan(dst, repeat).Fill(val);
                    dst += repeat;
                    break;
                }

                case 0xFE:
                {
                    Require(src < input.Length, "Truncated AJP mask back-2-row count.");
                    int run = input[src++] + 3;
                    int back = checked(width * 2);
                    Require(back <= dst && run <= pixels.Length - dst, "Invalid AJP mask back-2-row copy.");
                    for (int i = 0; i < run; i++, dst++)
                        pixels[dst] = pixels[dst - back];
                    break;
                }

                case 0xFF:
                {
                    Require(src < input.Length, "Truncated AJP mask back-1-row count.");
                    int run = input[src++] + 3;
                    Require(width <= dst && run <= pixels.Length - dst, "Invalid AJP mask back-1-row copy.");
                    for (int i = 0; i < run; i++, dst++)
                        pixels[dst] = pixels[dst - width];
                    break;
                }

                default:
                    throw new InvalidDataException($"Unsupported AJP mask opcode 0x{code:X2}.");
            }
        }

        Require(dst == pixels.Length, "Truncated AJP alpha mask stream.");
        Span<byte> gray = stackalloc byte[0x100];
        for (int i = 0; i < 0x100; i++)
        {
            int c = palOffset + i * 3;
            gray[i] = (byte)((input[c] + input[c + 1] + input[c + 2]) / 3);
        }
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = gray[pixels[i]];
        return pixels;
    }
}
