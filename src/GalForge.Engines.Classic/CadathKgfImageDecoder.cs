using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for Cadath <c>KGF\0</c> images (<c>.kgf</c>).
/// Supports modes 0 (raw interleaved), 1 (raw planar), 2 (bitmask RLE planar), and
/// 5 (two-level zero-bitmask + delta-XOR + vertical row-XOR planar) in 24bpp BGR and 32bpp BGRA top-down layout.
/// </summary>
public sealed class CadathKgfImageDecoder()
    : ClassicImage("image.cadath.kgf", "Cadath KGF", "Cadath", ".kgf")
{
    private const int BaseHeaderSize = 28;
    private const int ExtendedHeaderSize = 40;
    private const int ModeRawInterleaved = 0;
    private const int ModeRawPlanar = 1;
    private const int ModeRlePlanar = 2;
    private const int ModeBitmaskDeltaPlanar = 5;
    private const int Mode5BlockSize = 512;
    private const int Mode5MetaBytes = 64;
    private const int Mode5MetaMaskBytes = 8;

    private readonly record struct KgfHeader(
        int Width,
        int Height,
        int Bpp,
        int Mode,
        long Extra0,
        long Extra1,
        long Extra2);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        TryParseHeader(s, limits, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out KgfHeader header), "Invalid Cadath KGF header.");

        int rgbaBytes = Pixels(header.Width, header.Height, c.Limits);
        int channels = header.Bpp / 8;
        int pixelCount = checked(header.Width * header.Height);
        int planarBytes = Size(checked((long)pixelCount * channels), c.Limits.MaxDecodedImageBytes);
        byte[] rgba = new byte[rgbaBytes];

        switch (header.Mode)
        {
            case ModeRawInterleaved:
            {
                byte[] raw = Bytes(s, BaseHeaderSize, planarBytes, c.Limits.MaxMemoryCacheBytes);
                ConvertInterleavedToRgba(raw, rgba, pixelCount, channels, c.CancellationToken);
                break;
            }
            case ModeRawPlanar:
            {
                byte[] planar = Bytes(s, BaseHeaderSize, planarBytes, c.Limits.MaxMemoryCacheBytes);
                ScatterPlanesToRgba(planar, rgba, pixelCount, channels, c.CancellationToken);
                break;
            }
            case ModeRlePlanar:
            {
                Size(checked(header.Extra1 + header.Extra2), c.Limits.MaxMemoryCacheBytes);
                byte[] flags = Bytes(s, ExtendedHeaderSize, header.Extra1, c.Limits.MaxMemoryCacheBytes);
                byte[] data = Bytes(s, ExtendedHeaderSize + header.Extra1, header.Extra2, c.Limits.MaxMemoryCacheBytes);
                byte[] planar = DecodeMode2Rle(flags, data, header.Extra0, planarBytes, c.CancellationToken);
                ScatterPlanesToRgba(planar, rgba, pixelCount, channels, c.CancellationToken);
                break;
            }
            case ModeBitmaskDeltaPlanar:
            {
                byte[] packed = Bytes(s, ExtendedHeaderSize, header.Extra2, c.Limits.MaxMemoryCacheBytes);
                byte[] planar = DecompressMode5(packed, planarBytes, c.CancellationToken);
                UnfilterVerticalXorToRgba(planar, rgba, header.Width, header.Height, channels, c.CancellationToken);
                break;
            }
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported Cadath KGF mode {header.Mode}.");
        }

        var metadata = new Dictionary<string, string>
        {
            ["kgf.mode"] = header.Mode.ToString(CultureInfo.InvariantCulture),
            ["kgf.bpp"] = header.Bpp.ToString(CultureInfo.InvariantCulture)
        };
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(header.Width, header.Height, rgba, metadata: metadata)], metadata));
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits limits, out KgfHeader header)
    {
        header = default;
        if (limits.MaxProbeBytes < BaseHeaderSize || s.Length < BaseHeaderSize)
        {
            return false;
        }

        Span<byte> head = stackalloc byte[BaseHeaderSize];
        s.ReadExactlyAt(0, head);
        if (!head[..4].SequenceEqual("KGF\0"u8))
        {
            return false;
        }

        uint widthU = U32(head, 4);
        uint heightU = U32(head, 8);
        uint bppU = U32(head, 12);
        uint modeU = U32(head, 16);

        if (widthU == 0 || widthU > int.MaxValue ||
            heightU == 0 || heightU > int.MaxValue ||
            widthU > limits.MaxImageDimension ||
            heightU > limits.MaxImageDimension ||
            bppU is not (24 or 32) ||
            modeU is not (ModeRawInterleaved or ModeRawPlanar or ModeRlePlanar or ModeBitmaskDeltaPlanar))
        {
            return false;
        }

        int width = (int)widthU;
        int height = (int)heightU;
        int bpp = (int)bppU;
        int mode = (int)modeU;

        if (mode is ModeRawInterleaved or ModeRawPlanar)
        {
            long channels = bpp / 8;
            long avail = s.Length - BaseHeaderSize;
            if (width > avail / channels || height > (avail / channels) / width)
            {
                return false;
            }

            header = new KgfHeader(width, height, bpp, mode, 0, 0, 0);
            return true;
        }

        if (limits.MaxProbeBytes < ExtendedHeaderSize || s.Length < ExtendedHeaderSize)
        {
            return false;
        }

        Span<byte> ext = stackalloc byte[12];
        s.ReadExactlyAt(BaseHeaderSize, ext);
        long extra0 = U32(ext, 0);
        long extra1 = U32(ext, 4);
        long extra2 = U32(ext, 8);
        long payloadAvail = s.Length - ExtendedHeaderSize;

        if (mode == ModeRlePlanar)
        {
            if (extra0 <= 0 || extra1 <= 0 || extra2 <= 0 ||
                extra1 * 8L < extra0 ||
                extra1 > payloadAvail ||
                extra2 > payloadAvail - extra1)
            {
                return false;
            }
        }
        else // ModeBitmaskDeltaPlanar
        {
            if (extra2 < Mode5MetaMaskBytes || extra2 > payloadAvail)
            {
                return false;
            }
        }

        header = new KgfHeader(width, height, bpp, mode, extra0, extra1, extra2);
        return true;
    }

    private static void ConvertInterleavedToRgba(
        byte[] src, byte[] dst, int pixelCount, int channels, CancellationToken ct)
    {
        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0x3FFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            int sOff = i * channels;
            int dOff = i * 4;
            dst[dOff] = src[sOff + 2];
            dst[dOff + 1] = src[sOff + 1];
            dst[dOff + 2] = src[sOff];
            dst[dOff + 3] = channels == 4 ? src[sOff + 3] : (byte)255;
        }
    }

    private static void ScatterPlanesToRgba(
        byte[] planar, byte[] dst, int pixelCount, int channels, CancellationToken ct)
    {
        int pB = 0;
        int pG = pixelCount;
        int pR = pixelCount * 2;
        int pA = pixelCount * 3;
        bool hasAlpha = channels == 4;

        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0x3FFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            int dOff = i * 4;
            dst[dOff] = planar[pR + i];
            dst[dOff + 1] = planar[pG + i];
            dst[dOff + 2] = planar[pB + i];
            dst[dOff + 3] = hasAlpha ? planar[pA + i] : (byte)255;
        }
    }

    private static void UnfilterVerticalXorToRgba(
        byte[] planar, byte[] dst, int width, int height, int channels, CancellationToken ct)
    {
        int pixelCount = checked(width * height);
        byte[] prevRow = new byte[width];

        for (int ch = 0; ch < channels; ch++)
        {
            Array.Clear(prevRow);
            int dstChannel = ch switch
            {
                0 => 2, // B
                1 => 1, // G
                2 => 0, // R
                _ => 3  // A
            };
            int baseOffset = ch * pixelCount;

            for (int y = 0; y < height; y++)
            {
                if ((y & 31) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                int rowOff = y * width;
                for (int x = 0; x < width; x++)
                {
                    byte val = (byte)(planar[baseOffset + rowOff + x] ^ prevRow[x]);
                    prevRow[x] = val;
                    dst[(rowOff + x) * 4 + dstChannel] = val;
                }
            }
        }

        if (channels == 3)
        {
            for (int i = 3; i < dst.Length; i += 4)
            {
                if ((i & 0xFFFF) == 3)
                {
                    ct.ThrowIfCancellationRequested();
                }

                dst[i] = 255;
            }
        }
    }

    private static byte[] DecodeMode2Rle(
        byte[] flags, byte[] data, long bitCount, int outLength, CancellationToken ct)
    {
        var planar = new byte[outLength];
        int dataPos = 0;
        int outPos = 0;

        for (long bit = 0; bit < bitCount; bit++)
        {
            if ((bit & 0x3FFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            bool isRun = ((flags[(int)(bit >> 3)] >> (int)(bit & 7)) & 1) != 0;
            if (isRun)
            {
                Require(dataPos + 2 <= data.Length, "Truncated KGF mode 2 RLE run.");
                byte value = data[dataPos++];
                int run = data[dataPos++] + 3;
                Require(run <= outLength - outPos, "KGF mode 2 RLE output overflow.");
                planar.AsSpan(outPos, run).Fill(value);
                outPos += run;
            }
            else
            {
                Require(dataPos < data.Length, "Truncated KGF mode 2 RLE literal.");
                Require(outPos < outLength, "KGF mode 2 RLE literal overflow.");
                planar[outPos++] = data[dataPos++];
            }
        }

        Require(outPos == outLength, "KGF mode 2 decoded length mismatch.");
        return planar;
    }

    private static byte[] DecompressMode5(byte[] packed, int outLength, CancellationToken ct)
    {
        var output = new byte[outLength];
        Span<byte> dataMask = stackalloc byte[Mode5MetaBytes];
        byte metaPrev = 0;
        byte dataPrev = 0;
        int sp = 0;
        int op = 0;

        while (op < outLength)
        {
            ct.ThrowIfCancellationRequested();
            Require(sp + Mode5MetaMaskBytes <= packed.Length, "Truncated KGF mode 5 meta mask.");
            ReadOnlySpan<byte> metaMask = packed.AsSpan(sp, Mode5MetaMaskBytes);
            sp += Mode5MetaMaskBytes;

            DecodeMaskBlock(packed, metaMask, dataMask, ref sp, ref metaPrev);

            int take = Math.Min(Mode5BlockSize, outLength - op);
            DecodeMaskBlock(packed, dataMask, output.AsSpan(op, take), ref sp, ref dataPrev);
            op += take;
        }

        return output;
    }

    private static void DecodeMaskBlock(
        ReadOnlySpan<byte> src,
        ReadOnlySpan<byte> mask,
        Span<byte> dst,
        ref int srcPos,
        ref byte prev)
    {
        byte acc = prev;
        for (int i = 0; i < dst.Length; i++)
        {
            byte raw;
            if (((mask[i >> 3] >> (i & 7)) & 1) != 0)
            {
                raw = 0;
            }
            else
            {
                Require(srcPos < src.Length, "Unexpected EOF in KGF mode 5 stream.");
                raw = src[srcPos++];
            }

            acc ^= raw;
            dst[i] = acc;
        }

        prev = acc;
    }
}
