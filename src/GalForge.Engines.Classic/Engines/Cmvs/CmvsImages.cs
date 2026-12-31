// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Cmvs/ImageMSK.cs, ImagePB2.cs, ImagePSB.cs
using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>CMVS <c>MSK0</c> 8-bit grayscale mask image decoder.</summary>
public sealed class CmvsMsk0ImageDecoder() : ClassicImage("image.cmvs.msk0", "CMVS MSK0", "CMVS", ".msk")
{
    private static ReadOnlySpan<byte> MskMagic => "MSK0"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(MskMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x10 || s.Length < 0x10 || !Magic(s, MskMagic))
            return false;
        uint w = s.ReadUInt32LE(8);
        uint h = s.ReadUInt32LE(12);
        return w > 0 && h > 0
               && w <= (uint)limits.MaxImageDimension
               && h <= (uint)limits.MaxImageDimension
               && s.Length >= 0x10L + (long)w * h;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x10 && Magic(s, MskMagic), "Invalid MSK0 header.");
        int w = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(w, h, c.Limits);
        byte[] gray = Bytes(s, 0x10, checked((long)w * h), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];
        for (int i = 0; i < gray.Length; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
            byte v = gray[i];
            int dp = i * 4;
            rgba[dp] = v;
            rgba[dp + 1] = v;
            rgba[dp + 2] = v;
            rgba[dp + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

/// <summary>CMVS / Purple Software <c>PB2A</c> image decoder (types 1, 2, 3, 4, and 6).</summary>
public sealed class CmvsPb2ImageDecoder() : ClassicImage("image.cmvs.pb2", "CMVS PB2A", "Purple Software", ".pb2")
{
    private const int HeaderSize = 0x20;
    private const int TailKeySize = 27;
    private static ReadOnlySpan<byte> Pb2Magic => "PB2A"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(Pb2Magic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 8 && s.Length >= HeaderSize + TailKeySize && Magic(s, Pb2Magic);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= HeaderSize + TailKeySize && Magic(s, Pb2Magic), "Invalid PB2A header.");
        byte[] input = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        int keyBase = input.Length - TailKeySize;
        byte k24 = input[keyBase + 24];
        byte k25 = input[keyBase + 25];
        for (int i = 8; i < HeaderSize; i += 2)
        {
            input[i] = unchecked((byte)((input[i] ^ k24) - input[keyBase + i - 8]));
            input[i + 1] = unchecked((byte)((input[i + 1] ^ k25) - input[keyBase + i - 7]));
        }

        int type = U16(input, 0x10);
        int width = Size(U16(input, 0x12), c.Limits.MaxImageDimension);
        int height = Size(U16(input, 0x14), c.Limits.MaxImageDimension);
        int bpp = U16(input, 0x16);
        int offset1 = I32(input, 0x18);
        int offset2 = I32(input, 0x1C);
        Require(width > 0 && height > 0, "Invalid PB2A dimensions.");
        int rgbaSize = Pixels(width, height, c.Limits);

        if (type is 5 or 7 || type is < 1 or > 6)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"PB2A v{type} images are not supported.");

        bool hasAlpha = bpp == 32 || type is 4 or 6;
        int pixelSize = hasAlpha ? 4 : bpp / 8;
        Require(pixelSize is 3 or 4, $"Unsupported PB2A bit depth {bpp}.");
        int stride = checked(width * pixelSize);

        byte[] bgra = type switch
        {
            1 => UnpackV1(input, width, height, pixelSize, stride, offset1, offset2, c.CancellationToken),
            2 => UnpackV2(input, width, height, pixelSize, stride, offset1, offset2, c.Limits, c.CancellationToken),
            3 or 4 => PurplePb3ImageDecoder.UnpackJbpAt(
                input, HeaderSize, offset1, width, height, type == 4 ? 32 : bpp, rgbaSize, c.Limits, c.CancellationToken),
            6 => UnpackV6(input, width, height, c.CancellationToken),
            _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"PB2A v{type} images are not supported.")
        };

        int outChannels = type is 3 or 4 or 6 ? 4 : pixelSize;
        bool writeAlpha = hasAlpha;
        byte[] rgba = new byte[rgbaSize];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0 && y > 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = y * width * outChannels;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
                Bgra(bgra.AsSpan(srcRow + x * outChannels, outChannels), rgba.AsSpan(dstRow + x * 4, 4), writeAlpha ? 4 : 3);
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["pb2.type"] = type.ToString(CultureInfo.InvariantCulture),
                ["pb2.bpp"] = bpp.ToString(CultureInfo.InvariantCulture)
            })
        ]));
    }

    private static byte[] UnpackV1(
        byte[] input, int width, int height, int pixelSize, int stride, int offset1, int offset2, CancellationToken ct)
    {
        int total = checked(stride * height);
        byte[] blocks = new byte[total];
        byte[] frame = new byte[0x800];
        PurplePb3ImageDecoder.LzssUnpackInternal(input, offset1, offset2, blocks, total, frame, ct);

        byte[] output = new byte[total];
        int wBlocks = (width + 7) / 8;
        int hBlocks = (height + 7) / 8;
        int src = 0;
        for (int ch = 0; ch < pixelSize; ch++)
        {
            ct.ThrowIfCancellationRequested();
            int dst = ch;
            for (int by = 0; by < hBlocks; by++)
            {
                int bh = Math.Min(8, height - by * 8);
                int dstRow = dst;
                for (int bx = 0; bx < wBlocks; bx++)
                {
                    int bw = Math.Min(8, width - bx * 8);
                    int dstPx = dstRow;
                    for (int i = 0; i < bh; i++)
                    {
                        for (int j = 0; j < bw; j++)
                            output[dstPx + j * pixelSize] = blocks[src++];
                        dstPx += stride;
                    }
                    dstRow += 8 * pixelSize;
                }
                dst += stride * 8;
            }
        }
        return output;
    }

    private static byte[] UnpackV2(
        byte[] input, int width, int height, int pixelSize, int stride, int offset1, int offset2,
        ResourceLimits limits, CancellationToken ct)
    {
        // A two-byte LZSS match yields at most 34 bytes, so no valid stream expands further.
        const long maxExpansion = 17;
        byte[] output = new byte[checked(stride * height)];
        byte[] frame = new byte[0x800];
        byte[]? blockData = null;
        int wBlocks = (width + 7) / 8;
        int hBlocks = (height + 7) / 8;
        int ctlOffset = checked(offset1 + pixelSize * 4);
        int dataOffset = checked(offset2 + pixelSize * 4);

        for (int ch = 0; ch < pixelSize; ch++)
        {
            ct.ThrowIfCancellationRequested();
            Bounds(ctlOffset, 12, input.Length);
            int flagLen = I32(input, ctlOffset);
            int solidLen = I32(input, ctlOffset + 4);
            int unpackedSize = I32(input, ctlOffset + 8);
            Require(flagLen >= 0 && solidLen >= 0 && unpackedSize >= 0, "Invalid PB2A v2 channel lengths.");
            if (unpackedSize > 0)
            {
                Bounds(dataOffset, 1, input.Length);
                Require(unpackedSize <= (input.Length - dataOffset) * maxExpansion, "PB2A v2 block size exceeds its data.");
                Size(unpackedSize, limits.MaxMemoryCacheBytes);
            }

            int bitSrc = checked(ctlOffset + flagLen + solidLen + 12);
            if (blockData is null || blockData.Length < unpackedSize)
                blockData = new byte[unpackedSize];
            if (unpackedSize > 0)
                PurplePb3ImageDecoder.LzssUnpackInternal(input, bitSrc, dataOffset, blockData, unpackedSize, frame, ct);

            int flagPos = checked(ctlOffset + 12);
            int solidPos = checked(flagPos + flagLen);
            int blockSrc = 0;
            byte bitMask = 0x80;
            int dstBlock = ch;
            for (int by = 0; by < hBlocks; by++)
            {
                int bh = Math.Min(8, height - by * 8);
                int dstRow = dstBlock;
                for (int bx = 0; bx < wBlocks; bx++)
                {
                    int bw = Math.Min(8, width - bx * 8);
                    if (bitMask == 0)
                    {
                        flagPos++;
                        bitMask = 0x80;
                    }
                    Require(flagPos < input.Length, "Truncated PB2A v2 block flags.");
                    int dstPx = dstRow;
                    if ((bitMask & input[flagPos]) != 0)
                    {
                        Require(solidPos < input.Length, "Truncated PB2A v2 solid fill byte.");
                        byte b = input[solidPos++];
                        for (int i = 0; i < bh; i++)
                        {
                            for (int j = 0; j < bw; j++)
                                output[dstPx + j * pixelSize] = b;
                            dstPx += stride;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < bh; i++)
                        {
                            for (int j = 0; j < bw; j++)
                            {
                                Require(blockSrc < unpackedSize, "PB2A v2 block data exhausted.");
                                output[dstPx + j * pixelSize] = blockData[blockSrc++];
                            }
                            dstPx += stride;
                        }
                    }
                    dstRow += 8 * pixelSize;
                    bitMask >>= 1;
                }
                dstBlock += stride * 8;
            }

            Bounds(offset1 + ch * 4, 4, input.Length);
            Bounds(offset2 + ch * 4, 4, input.Length);
            ctlOffset = checked(ctlOffset + I32(input, offset1 + ch * 4));
            dataOffset = checked(dataOffset + I32(input, offset2 + ch * 4));
        }

        return output;
    }

    private static byte[] UnpackV6(byte[] input, int width, int height, CancellationToken ct)
    {
        int planeLen = checked(width * height);
        int nul = Array.IndexOf<byte>(input, 0, 0x24);
        Require(nul >= 0x24, "Invalid PB2A v6 header terminator.");
        int src = (nul + 4) & ~3;
        Bounds(src, 0x20, input.Length);

        byte[][] channels = new byte[4][];
        byte[] frame = new byte[0x800];
        for (int i = 0; i < 4; i++)
        {
            ct.ThrowIfCancellationRequested();
            channels[i] = new byte[planeLen];
            int bitSrc = checked(src + 0x20 + I32(input, src + i * 8));
            int dataSrc = checked(src + 0x20 + I32(input, src + i * 8 + 4));
            PurplePb3ImageDecoder.LzssUnpackInternal(input, bitSrc, dataSrc, channels[i], planeLen, frame, ct);
        }

        byte[] output = new byte[checked(planeLen * 4)];
        for (int i = 0; i < planeLen; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0) ct.ThrowIfCancellationRequested();
            byte a = channels[3][i];
            byte r = (byte)(channels[2][i] ^ a);
            byte g = (byte)(channels[1][i] ^ r);
            byte b = (byte)(channels[0][i] ^ g);
            int dp = i * 4;
            output[dp] = b;
            output[dp + 1] = g;
            output[dp + 2] = r;
            output[dp + 3] = a;
        }
        return output;
    }
}

public sealed class CmvsPsbImageDecoder() : ClassicImage("image.cmvs.psb", "CMVS PSB", "CMVS", ".psb")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PSBP"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x14 && s.Length >= 0x27 && Magic(s, "PSBP"u8);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] input = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(input.Length >= 0x27, "PSBP file too short.");
        byte[] hdr = input.AsSpan(0, 0x14).ToArray();
        int tailOff = input.Length - 0x13;
        for (int i = 4; i < 0x14; i++)
        {
            hdr[i] ^= input[tailOff + 0x10 + (i & 1)];
            hdr[i] -= input[tailOff + (i - 4)];
        }
        int tableOff = I32(hdr, 4);
        int dataOff = I32(hdr, 8);
        int method = U16(hdr, 0x0C);
        int w = U16(hdr, 0x0E), h = U16(hdr, 0x10), bpp = U16(hdr, 0x12);
        Require(bpp is 24 or 32, $"Invalid PSBP bit depth {bpp}.");
        int chCount = bpp / 8;
        int outPixels = Pixels(w, h, c.Limits);
        byte[] output = new byte[checked(w * h * chCount)];

        if (method == 2)
        {
            int planeSize = checked(w * h);
            Bounds(tableOff, chCount * 4, input.Length);
            int[] bitTbl = new int[chCount];
            int off = tableOff + chCount * 4;
            for (int i = 0; i < chCount; i++) { bitTbl[i] = off; off += I32(input, tableOff + i * 4); }
            int dHdr = off;
            Bounds(dHdr, chCount * 4, input.Length);
            int[] dataTbl = new int[chCount];
            off = dHdr + chCount * 4;
            for (int i = 0; i < chCount; i++) { dataTbl[i] = off; off += I32(input, dHdr + i * 4); }

            for (int ch = 0; ch < chCount; ch++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                byte[] plane = UnpackPsbLzss(input, bitTbl[ch], dataTbl[ch], planeSize);
                byte px = 0;
                int dst = ch;
                for (int i = 0; i < planeSize; i++, dst += chCount) { px += plane[i]; output[dst] = px; }
            }
        }
        else if (method == 3)
        {
            int stride = w * chCount;
            int xb = (w + 7) >> 3, yb = (h + 7) >> 3;
            Bounds(tableOff, chCount * 4, input.Length);
            int[] bitTbl = new int[chCount];
            int off = tableOff + chCount * 4;
            for (int i = 0; i < chCount; i++) { bitTbl[i] = off; off += I32(input, tableOff + i * 4); }
            Bounds(dataOff, chCount * 4, input.Length);
            int[] dataTbl = new int[chCount];
            off = dataOff + chCount * 4;
            for (int i = 0; i < chCount; i++) { dataTbl[i] = off; off += I32(input, dataOff + i * 4); }

            for (int ch = 0; ch < chCount; ch++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int src = bitTbl[ch];
                Bounds(src, 12, input.Length);
                int bitLen = I32(input, src);
                Require(bitLen >= (xb * yb + 7) / 8 && I32(input, src + 4) >= 0);
                int lzssBitSrc = checked(src + 12 + bitLen + I32(input, src + 4));
                int planeSize = Size(I32(input, src + 8), w * h);
                byte[] plane = UnpackPsbLzss(input, lzssBitSrc, dataTbl[ch], planeSize);

                int pSrc = 0, flagSrc = src + 12, fillSrc = flagSrc + bitLen, mask = 0x80;
                int dstRow = ch;
                for (int y = 0; y < yb; y++)
                {
                    int bh = Math.Min(8, h - y * 8);
                    int dst = dstRow;
                    for (int x = 0; x < xb; x++)
                    {
                        int bw = Math.Min(8, w - x * 8);
                        if (mask == 0) { flagSrc++; mask = 0x80; }
                        Bounds(flagSrc, 1, input.Length);
                        if ((mask & input[flagSrc]) != 0)
                        {
                            Bounds(fillSrc, 1, input.Length);
                            byte fill = input[fillSrc++];
                            for (int j = 0; j < bh; j++)
                            for (int i = 0; i < bw; i++)
                                output[dst + j * stride + i * chCount] = fill;
                        }
                        else
                        {
                            for (int j = 0; j < bh; j++)
                            for (int i = 0; i < bw; i++)
                                output[dst + j * stride + i * chCount] = plane[pSrc++];
                        }
                        mask >>= 1;
                        dst += 8 * chCount;
                    }
                    dstRow += 8 * stride;
                }
            }
        }
        else
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"PSBP image method {method} is not supported.");
        }

        byte[] rgba = chCount == 4
            ? ClassicWave4Helper.BgraToRgba(output, w, h, w * 4)
            : ClassicWave4Helper.Bgr24ToRgba(output, w, h, w * 3);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] UnpackPsbLzss(byte[] input, int bitSrc, int dataSrc, int outputSize)
    {
        byte[] output = new byte[outputSize];
        byte[] frame = new byte[0x1000];
        int dst = 0, mask = 0x80, fPos = 0xFEE;
        while (dst < outputSize)
        {
            if (mask == 0) { mask = 0x80; bitSrc++; }
            Bounds(bitSrc, 1, input.Length);
            if ((mask & input[bitSrc]) != 0)
            {
                Bounds(dataSrc, 2, input.Length);
                int v = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(dataSrc, 2));
                dataSrc += 2;
                int count = (v & 0x0F) + 3;
                int offset = v >> 4;
                for (int i = 0; i < count && dst < outputSize; i++)
                {
                    byte b = frame[(offset + i) & 0xFFF];
                    output[dst++] = b;
                    frame[fPos] = b;
                    fPos = (fPos + 1) & 0xFFF;
                }
            }
            else
            {
                Bounds(dataSrc, 1, input.Length);
                byte b = input[dataSrc++];
                output[dst++] = b;
                frame[fPos] = b;
                fPos = (fPos + 1) & 0xFFF;
            }
            mask >>= 1;
        }
        return output;
    }
}
