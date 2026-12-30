// Format references (MIT): GARbro-Mod ArcFormats/BlackCyc/AudioVAW.cs & ImageDWQ.cs (morkt).
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal static partial class BlackCycHeader
{
    [GeneratedRegex(@"^PACKTYPE=(\d+)(A?) +$")]
    private static partial Regex PackTypeRegex();

    internal static bool TryRead(IBinarySource s, out byte[] header, out int packType, out bool aType)
    {
        header = [];
        packType = -1;
        aType = false;
        if (s.Length < 0x40) return false;
        header = s.ReadBytesAt(0, 0x40);
        for (int i = 0x30; i < 0x40; i++)
        {
            if (header[i] is < 0x20 or > 0x7E) return false;
        }
        string tag = Encoding.ASCII.GetString(header, 0x30, 0x10);
        var match = PackTypeRegex().Match(tag);
        if (!match.Success) return false;
        if (!ushort.TryParse(match.Groups[1].Value, out ushort parsed)) return false;
        packType = parsed;
        aType = match.Groups[2].Value.Length > 0;
        return true;
    }
}

internal sealed class BlackCycVawAudio()
    : ClassicFormat("audio.blackcyc.vaw", "Black Cyc VAW Audio", "BlackCyc", ".vaw", ".wgq"), IAudioDecoder
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x44 || l.MaxProbeBytes < 0x44) return false;
        if (!BlackCycHeader.TryRead(s, out byte[] hdr, out int packType, out _)) return false;
        return packType switch
        {
            0 => Magic(s, "RIFF"u8, 0x40),
            1 => s.Length >= 0x54 && l.MaxProbeBytes >= 0x54 && Magic(s, "RIFF"u8, 0x40) &&
                 s.ReadInt32LE(0x50) is >= 16 and <= 0x1000 &&
                 0x54L + s.ReadInt32LE(0x50) <= s.Length,
            2 => s.Length >= 0x70 && l.MaxProbeBytes >= 0x70 && Magic(s, "OggS"u8, 0x6C),
            6 => hdr.AsSpan(0x10, 4).SequenceEqual("OGG "u8) && Magic(s, "OggS"u8, 0x40),
            _ => false
        };
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(BlackCycHeader.TryRead(source, out byte[] hdr, out int packType, out _), "Invalid VAW header.");
            long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            DecodedAudio decoded = packType switch
            {
                0 => new DecodedAudio(Bytes(source, 0x40, source.Length - 0x40, max, context.CancellationToken),
                    "wav", SuggestedExtension: ".wav"),
                1 => UnpackDeltaPcm(source, max, context.CancellationToken),
                2 => new DecodedAudio(Bytes(source, 0x6C, source.Length - 0x6C, max, context.CancellationToken),
                    "ogg", SuggestedExtension: ".ogg"),
                6 when hdr.AsSpan(0x10, 4).SequenceEqual("OGG "u8) =>
                    new DecodedAudio(Bytes(source, 0x40, source.Length - 0x40, max, context.CancellationToken),
                        "ogg", SuggestedExtension: ".ogg"),
                _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported VAW pack type {packType}.")
            };
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(decoded));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private static DecodedAudio UnpackDeltaPcm(IBinarySource s, long max, CancellationToken ct)
    {
        Bounds(0x40, 0x14, s.Length);
        byte[] wavHead = Bytes(s, 0x40, 0x14, 0x14);
        Require(wavHead.AsSpan(0, 4).SequenceEqual("RIFF"u8), "Invalid VAW RIFF header.");
        int fmtSize = I32(wavHead, 0x10);
        Require(fmtSize >= 16 && fmtSize <= 0x1000, "Invalid VAW fmt size.");
        int headerSize = checked(0x14 + fmtSize);
        Bounds(0x40, headerSize, s.Length);

        byte[] outputHeader = new byte[headerSize];
        Buffer.BlockCopy(wavHead, 0, outputHeader, 0, 0x14);
        s.ReadExactlyAt(0x54, outputHeader.AsSpan(0x14, fmtSize));

        int riffSize = checked(I32(outputHeader, 4) + 8);
        int dataSize = Size(riffSize - headerSize, max - headerSize);
        Require(dataSize >= 0 && (dataSize & 1) == 0, "Invalid VAW PCM size.");
        int totalSize = Size(checked((long)headerSize + dataSize), max);
        byte[] wav = new byte[totalSize];
        Buffer.BlockCopy(outputHeader, 0, wav, 0, headerSize);

        byte[] packed = Bytes(s, 0x40L + headerSize, s.Length - (0x40L + headerSize), max, ct);
        int bitSrc = 0;
        uint bitBuf = 0;
        int bitCount = 0;
        int GetBits(int n)
        {
            while (bitCount < n)
            {
                if (bitSrc >= packed.Length) return -1;
                bitBuf |= (uint)packed[bitSrc++] << bitCount;
                bitCount += 8;
            }
            int v = (int)(bitBuf & ((1u << n) - 1));
            bitBuf >>= n;
            bitCount -= n;
            return v;
        }

        short sample = 0;
        int dst = headerSize;
        for (int written = 0; written < dataSize; written += 2)
        {
            if ((written & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int c = GetBits(4);
            if (c < 0) c = 0;
            int code = 0;
            if (c > 0)
            {
                int raw = GetBits(c);
                if (raw < 0) raw = 0;
                code = raw << (32 - c);
                code >>= 32 - c;
            }
            int sign = code >> 31;
            code ^= 0x4000 >> (15 - c);
            code -= sign;
            sample = unchecked((short)(sample + code));
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), sample);
            dst += 2;
        }

        uint rate = U32(outputHeader, 0x18);
        int channels = U16(outputHeader, 0x16);
        int bits = U16(outputHeader, 0x22);
        return new DecodedAudio(wav, "wav", (int)rate, channels, bits, ".wav");
    }
}

internal sealed class BlackCycDwqImage()
    : ClassicImage("image.blackcyc.dwq", "Black Cyc DWQ Image", "BlackCyc", ".dwq")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x44 || l.MaxProbeBytes < 0x40) return false;
        if (!BlackCycHeader.TryRead(s, out byte[] hdr, out int packType, out _)) return false;

        if (hdr.AsSpan(0, 13).SequenceEqual("IF PACKTYPE=="u8))
        {
            if (!hdr.AsSpan(0x0D, 2).SequenceEqual("0 "u8) ||
                !hdr.AsSpan(0x2C, 4).SequenceEqual("BMP "u8) ||
                packType is not (0 or 1))
                return false;
            if (s.Length < 0x40 + 30 || l.MaxProbeBytes < 0x40 + 30) return false;
            byte[] bmpHead = s.ReadBytesAt(0x40, 30);
            return Wave7Batch1Helper.IsValidBmpHeader(bmpHead, s.Length - 0x40, l);
        }

        uint sig = U32(hdr, 0);
        if (sig is not (0x4745504Au or 0x20504D42u or 0x20474E50u or 0x4B434150u or 0x2B504D42u))
            return false;

        long packedSize = packType switch
        {
            0 or 5 or 8 => s.Length - 0x40,
            2 or 3 or 7 => I32(hdr, 0x20),
            _ => -1
        };
        if (packedSize <= 0 || 0x40L + packedSize > s.Length) return false;
        uint w = U32(hdr, 0x24);
        uint h = U32(hdr, 0x28);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(BlackCycHeader.TryRead(s, out byte[] hdr, out int packType, out bool aType), "Invalid DWQ header.");
        bool isIfHeader = hdr.AsSpan(0, 13).SequenceEqual("IF PACKTYPE=="u8);
        int width, height, packedSize;
        bool hasAlpha;
        if (isIfHeader)
        {
            Require(s.Length >= 0x40 + 0x36, "Truncated DWQ BMP payload.");
            byte[] bmpHdr = Bytes(s, 0x40, 0x36, 0x36);
            width = I32(bmpHdr, 0x12);
            height = Math.Abs(I32(bmpHdr, 0x16));
            packedSize = Size(s.Length - 0x40, c.Limits.MaxMemoryCacheBytes);
            hasAlpha = aType;
        }
        else
        {
            width = Size(U32(hdr, 0x24), c.Limits.MaxImageDimension);
            height = Size(U32(hdr, 0x28), c.Limits.MaxImageDimension);
            packedSize = packType is 0 or 5 or 8
                ? Size(s.Length - 0x40, c.Limits.MaxMemoryCacheBytes)
                : Size(I32(hdr, 0x20), c.Limits.MaxMemoryCacheBytes);
            hasAlpha = aType || packType is 7 or 3;
        }

        int rgbaLen = Pixels(width, height, c.Limits);
        Bounds(0x40, packedSize, s.Length);
        byte[] payload = Bytes(s, 0x40, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        byte[] rgba;
        switch (packType)
        {
            case 5:
            case 7:
            case 8:
            {
                var (dw, dh, decoded) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
                Require(dw == width && dh == height, "DWQ payload dimensions do not match header.");
                rgba = decoded;
                break;
            }
            case 0:
            case 2:
                rgba = DecodeRgbBmp(payload, width, height, rgbaLen, c.CancellationToken);
                break;
            case 1:
            case 3:
                rgba = DecodePackedBmp(payload, width, height, c.Limits, c.CancellationToken, out _, out _);
                break;
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported DWQ pack type {packType}.");
        }

        if (hasAlpha && 0x40L + packedSize < s.Length)
        {
            byte[] maskBytes = Bytes(s, 0x40L + packedSize, s.Length - (0x40L + packedSize),
                c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] maskRgba = DecodePackedBmp(maskBytes, width, height, c.Limits, c.CancellationToken, out int maskBpp, out byte[] maskIdx);
            if (maskBpp == 8 && maskIdx.Length == width * height)
            {
                int pixels = width * height;
                for (int i = 0; i < pixels; i++)
                {
                    int p = i * 4;
                    rgba[p + 3] = (byte)((maskRgba[p] + maskRgba[p + 1] + maskRgba[p + 2]) / 3);
                }
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static byte[] DecodeRgbBmp(byte[] data, int width, int height, int rgbaLen, CancellationToken ct)
    {
        Require(data.Length >= 0x36, "Truncated DWQ BMP.");
        int w = I32(data, 0x12);
        int h = I32(data, 0x16);
        Require(w == width && Math.Abs(h) == height, "DWQ BMP dimension mismatch.");
        int bpp = U16(data, 0x1C);
        Require(bpp is 8 or 16 or 24 or 32, $"Unsupported DWQ BMP bit depth {bpp}.");

        int pos = 0x36;
        byte[] palette = [];
        if (bpp == 8)
        {
            int colors = Math.Min(I32(data, 0x2E), 0x100);
            if (colors <= 0) colors = 0x100;
            Bounds(pos, colors * 4L, data.Length);
            palette = data.AsSpan(pos, colors * 4).ToArray();
            pos += colors * 4;
        }

        int pixelSize = bpp / 8;
        int stride = checked((width * pixelSize + 3) & ~3);
        Bounds(pos, checked((long)stride * height), data.Length);
        return ConvertDwqPixelsToRgba(data.AsSpan(pos, stride * height), width, height, bpp, stride, palette, swapRb: false, rgbaLen, ct);
    }

    private static byte[] DecodePackedBmp(
        byte[] data, int width, int height, ResourceLimits limits, CancellationToken ct, out int bpp, out byte[] rawOut)
    {
        Require(data.Length >= 0x36, "Truncated DWQ PACKBMP.");
        int w = I32(data, 0x12);
        int h = I32(data, 0x16);
        Require(w == width && Math.Abs(h) == height, "DWQ PACKBMP dimension mismatch.");
        bpp = U16(data, 0x1C);
        Require(bpp is 8 or 16 or 24 or 32, $"Unsupported DWQ PACKBMP bit depth {bpp}.");

        byte[] palette = [];
        if (bpp == 8)
        {
            int colors = Math.Min(I32(data, 0x2E), 0x100);
            if (colors <= 0) colors = 0x100;
            Bounds(0x36, colors * 4L, data.Length);
            palette = data.AsSpan(0x36, colors * 4).ToArray();
        }

        int src = Size(U32(data, 0x0A), data.Length);
        int stride = checked(width * (bpp / 8));
        int total = Size(checked((long)stride * height), limits.MaxMemoryCacheBytes);
        byte[] pixels = new byte[total];
        byte[] prev = new byte[stride];
        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            for (int x = 0; x < stride;)
            {
                Require(src < data.Length, "Truncated DWQ RLE stream.");
                byte b = data[src++];
                if (b != 0)
                {
                    pixels[dst + x++] = b;
                }
                else
                {
                    Require(src < data.Length, "Truncated DWQ RLE zero count.");
                    int count = data[src++];
                    Require(x + count <= stride, "DWQ RLE row overflow.");
                    x += count;
                }
            }
            for (int i = 0; i < stride; i++)
            {
                pixels[dst] ^= prev[i];
                prev[i] = pixels[dst++];
            }
        }
        rawOut = pixels;
        int rgbaLen = Pixels(width, height, limits);
        return ConvertDwqPixelsToRgba(pixels, width, height, bpp, stride, palette, swapRb: true, rgbaLen, ct);
    }

    private static byte[] ConvertDwqPixelsToRgba(
        ReadOnlySpan<byte> src, int width, int height, int bpp, int stride,
        ReadOnlySpan<byte> paletteBgrx, bool swapRb, int rgbaLen, CancellationToken ct)
    {
        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int sr = y * stride;
            int dr = y * width * 4;
            switch (bpp)
            {
                case 8:
                    for (int x = 0; x < width; x++)
                    {
                        int p = src[sr + x] * 4;
                        if (p + 3 < paletteBgrx.Length)
                        {
                            rgba[dr] = paletteBgrx[p + 2];
                            rgba[dr + 1] = paletteBgrx[p + 1];
                            rgba[dr + 2] = paletteBgrx[p];
                        }
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 16:
                    for (int x = 0; x < width; x++)
                    {
                        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(sr + x * 2, 2));
                        rgba[dr] = (byte)(((v >> 11) & 0x1F) * 255 / 31);
                        rgba[dr + 1] = (byte)(((v >> 5) & 0x3F) * 255 / 63);
                        rgba[dr + 2] = (byte)((v & 0x1F) * 255 / 31);
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 24:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = sr + x * 3;
                        rgba[dr] = swapRb ? src[sp + 2] : src[sp];
                        rgba[dr + 1] = src[sp + 1];
                        rgba[dr + 2] = swapRb ? src[sp] : src[sp + 2];
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 32:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = sr + x * 4;
                        rgba[dr] = swapRb ? src[sp + 2] : src[sp];
                        rgba[dr + 1] = src[sp + 1];
                        rgba[dr + 2] = swapRb ? src[sp] : src[sp + 2];
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
            }
        }
        return rgba;
    }
}
