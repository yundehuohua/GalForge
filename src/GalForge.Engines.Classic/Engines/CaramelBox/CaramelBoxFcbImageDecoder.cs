// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// CaramelBox/ImageFCB.cs
namespace GalForge.Engines.Classic;

/// <summary>Caramel BOX <c>fcb1</c> delta-coded 32-bit image decoder (tZ and zlib methods).</summary>
public sealed class CaramelBoxFcbImageDecoder()
    : ClassicImage("image.caramelbox.fcb", "Caramel BOX FCB", "Caramel BOX", ".fcb")
{
    private static ReadOnlySpan<byte> FcbMagic => "fcb1"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(FcbMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x10
        && s.Length >= 0x16
        && Magic(s, FcbMagic)
        && s.ReadUInt32LE(4) > 0
        && s.ReadUInt32LE(8) > 0
        && s.ReadUInt32LE(4) <= (uint)limits.MaxImageDimension
        && s.ReadUInt32LE(8) <= (uint)limits.MaxImageDimension
        && s.ReadInt32LE(12) is 0 or 1;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x16 && Magic(s, FcbMagic), "Invalid FCB header.");
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int method = s.ReadInt32LE(12);
        int rgbaSize = Pixels(w, h, c.Limits);

        byte[] input;
        if (method == 0)
        {
            byte[] packed = Bytes(s, 0x10, s.Length - 0x10, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            input = CaramelBoxArc4ArchiveFormat.UnpackTz(packed, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        else if (method == 1)
        {
            Bounds(0x14, 8, s.Length);
            long unpackedSize = s.ReadUInt32BE(0x14);
            byte[] packed = Bytes(s, 0x1C, s.Length - 0x1C, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            input = Inflate(packed, unpackedSize, c.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true);
        }
        else
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported FCB method {method}.");
        }

        byte[] rgba = new byte[rgbaSize];
        byte refB = 0x80, refG = 0x80, refR = 0x80, refA = 0xFF;
        int src = 0, dst = 0;

        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0 && y > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            byte pb = refB, pg = refG, pr = refR, pa = refA;
            for (int x = 0; x < w; x++)
            {
                Require(src < input.Length, "Truncated FCB pixel stream.");
                int v = input[src++];
                int d0, d1, d2, d3;
                if ((v & 0x80) != 0)
                {
                    if ((v & 0x40) != 0)
                    {
                        if ((v & 0x20) != 0)
                        {
                            if ((v & 0x10) != 0)
                            {
                                if ((v & 0x08) != 0)
                                {
                                    if (v == 0xFE)
                                    {
                                        Bounds(src, 3, input.Length);
                                        d0 = input[src++] - 128;
                                        d1 = input[src++] - 128;
                                        d2 = input[src++] - 128;
                                        d3 = 0;
                                    }
                                    else
                                    {
                                        Bounds(src, 4, input.Length);
                                        d0 = input[src++] - 128;
                                        d1 = input[src++] - 128;
                                        d2 = input[src++] - 128;
                                        d3 = input[src++] - 128;
                                    }
                                }
                                else
                                {
                                    Bounds(src, 3, input.Length);
                                    v = (v << 8) | input[src++];
                                    v = (v << 8) | input[src++];
                                    v = (v << 8) | input[src++];
                                    d0 = ((v >> 20) & 0x7F) - 64;
                                    d1 = ((v >> 14) & 0x3F) - 32;
                                    d2 = ((v >> 8) & 0x3F) - 32;
                                    d3 = (v & 0xFF) - 128;
                                }
                            }
                            else
                            {
                                Bounds(src, 2, input.Length);
                                v = (v << 8) | input[src++];
                                v = (v << 8) | input[src++];
                                d0 = ((v >> 14) & 0x3F) - 32;
                                d1 = ((v >> 10) & 0x0F) - 8;
                                d2 = ((v >> 6) & 0x0F) - 8;
                                d3 = (v & 0x3F) - 32;
                            }
                        }
                        else
                        {
                            Bounds(src, 2, input.Length);
                            v = (v << 8) | input[src++];
                            v = (v << 8) | input[src++];
                            d0 = ((v >> 13) & 0xFF) - 128;
                            d1 = ((v >> 7) & 0x3F) - 32;
                            d2 = (v & 0x7F) - 64;
                            d3 = 0;
                        }
                    }
                    else
                    {
                        Require(src < input.Length, "Truncated FCB delta stream.");
                        v = (v << 8) | input[src++];
                        d0 = ((v >> 8) & 0x3F) - 32;
                        d1 = ((v >> 4) & 0x0F) - 8;
                        d2 = (v & 0x0F) - 8;
                        d3 = 0;
                    }
                }
                else
                {
                    d0 = ((v >> 4) & 7) - 4;
                    d1 = ((v >> 2) & 3) - 2;
                    d2 = (v & 3) - 2;
                    d3 = 0;
                }

                pb = unchecked((byte)(pb + d0 + d1));
                pg = unchecked((byte)(pg + d0));
                pr = unchecked((byte)(pr + d0 + d2));
                pa = unchecked((byte)(pa + d3));

                rgba[dst++] = pr;
                rgba[dst++] = pg;
                rgba[dst++] = pb;
                rgba[dst++] = pa;

                if (x == 0)
                {
                    refB = pb;
                    refG = pg;
                    refR = pr;
                    refA = pa;
                }
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
