using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Shared clean-room helpers for F&amp;C Co. FC01 graphic formats (ACD, MCG, MCA, CLM).
/// </summary>
internal static class Fc01Codec
{
    private const uint RangeMaskBase = 0xFFu;

    internal static void Decrypt(byte[] data, int offset, int length, byte key)
    {
        if (key == 0 || length <= 0)
            return;

        byte k = key;
        int rem = length;
        for (int i = 0; i < length; i++)
        {
            data[offset + i] = (byte)(Wave2.RotL8(data[offset + i], 1) ^ k);
            k = unchecked((byte)(k + rem));
            rem--;
        }
    }

    internal static (byte[] Output, int Written, int Consumed) LzssDecompress(
        ReadOnlySpan<byte> input,
        int maxOutput,
        bool requireFullOutput,
        CancellationToken ct)
    {
        Require(maxOutput >= 0, "Invalid FC01 LZSS output length.");
        byte[] output = new byte[maxOutput];
        byte[] frame = new byte[0x1000];
        int src = 0, dst = 0, framePos = 0xFEE;

        while (src < input.Length && dst < maxOutput)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < maxOutput; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    if (input.Length - src < 2)
                    {
                        if (requireFullOutput)
                            throw new InvalidDataException("Truncated FC01 LZSS stream.");
                        return (output, dst, src);
                    }
                    int offset = input[src] | (input[src + 1] << 8);
                    src += 2;
                    int count = (offset >> 12) + 3;
                    for (int k = 0; k < count && dst < maxOutput; k++)
                    {
                        byte v = frame[offset & 0xFFF];
                        offset++;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }

        if (requireFullOutput)
            Require(dst == maxOutput, "Truncated FC01 LZSS stream.");

        return (output, dst, src);
    }

    internal static byte ResolveLzssKey(
        ReadOnlySpan<byte> input,
        int decryptLength,
        int expectedOutput,
        int preferredTrailing,
        byte? explicitKey,
        ref int cachedKey,
        string formatId,
        string displayName,
        CancellationToken ct)
    {
        if (explicitKey is { } supplied)
        {
            if (expectedOutput == 0 ||
                TryLzssLength(input, decryptLength, expectedOutput, supplied, out _, out _))
            {
                if (supplied != 0) Volatile.Write(ref cachedKey, supplied);
                return supplied;
            }
            throw ProtectedKeyFailure(false, formatId, displayName,
                "The supplied FC01 key does not match this image.");
        }

        if (expectedOutput == 0)
            return 0;

        byte? looseMatch = null;
        if (TryLzssLength(input, decryptLength, expectedOutput, 0, out int rem0, out bool exact0))
        {
            if (rem0 == preferredTrailing && exact0)
                return 0;
            looseMatch = 0;
        }

        int cached = Volatile.Read(ref cachedKey);
        if (cached is > 0 and <= 255)
        {
            ct.ThrowIfCancellationRequested();
            if (TryLzssLength(input, decryptLength, expectedOutput, (byte)cached, out int remC, out bool exactC))
            {
                if (remC == preferredTrailing && exactC)
                    return (byte)cached;
                looseMatch ??= (byte)cached;
            }
        }

        for (int candidate = 1; candidate <= 255; candidate++)
        {
            if (candidate == cached) continue;
            ct.ThrowIfCancellationRequested();
            if (TryLzssLength(input, decryptLength, expectedOutput, (byte)candidate, out int rem, out bool exact))
            {
                if (rem == preferredTrailing && exact)
                {
                    Volatile.Write(ref cachedKey, candidate);
                    return (byte)candidate;
                }
                looseMatch ??= (byte)candidate;
            }
        }

        if (looseMatch is { } fallback)
        {
            if (fallback != 0) Volatile.Write(ref cachedKey, fallback);
            return fallback;
        }

        throw ProtectedKeyFailure(true, formatId, displayName,
            "Unable to recover FC01 1-byte key for this image. Supply fc01_key (0-255 or 0x00-0xFF).");
    }

    private static bool TryLzssLength(
        ReadOnlySpan<byte> input,
        int decryptLength,
        int expectedOutput,
        byte key,
        out int remaining,
        out bool exactEnd)
    {
        remaining = input.Length;
        exactEnd = true;
        int src = 0, dst = 0;
        byte k = key;
        int rem = decryptLength;

        static byte NextByte(ReadOnlySpan<byte> buf, ref int pos, int decLen, byte baseKey, ref byte curKey, ref int left)
        {
            byte b = buf[pos++];
            if (baseKey != 0 && pos - 1 < decLen)
            {
                b = (byte)(Wave2.RotL8(b, 1) ^ curKey);
                curKey = unchecked((byte)(curKey + left));
                left--;
            }
            return b;
        }

        while (src < input.Length && dst < expectedOutput)
        {
            int ctl = NextByte(input, ref src, decryptLength, key, ref k, ref rem);
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < expectedOutput; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    _ = NextByte(input, ref src, decryptLength, key, ref k, ref rem);
                    dst++;
                }
                else
                {
                    if (input.Length - src < 2)
                        return false;
                    _ = NextByte(input, ref src, decryptLength, key, ref k, ref rem);
                    int hi = NextByte(input, ref src, decryptLength, key, ref k, ref rem);
                    int count = (hi >> 4) + 3;
                    dst += count;
                    if (dst > expectedOutput)
                    {
                        exactEnd = false;
                        dst = expectedOutput;
                        break;
                    }
                    if (dst == expectedOutput)
                    {
                        exactEnd = true;
                        break;
                    }
                }
            }
        }

        remaining = input.Length - src;
        return dst == expectedOutput && remaining <= 1;
    }

    internal static byte? ParseOptionalByteKey(
        OperationContext c, string formatId, string engineFamily, string displayName)
    {
        string? raw = null;
        if (c.Keys.TryGetValue(formatId, "fc01_key", out var v) ||
            c.Keys.TryGetValue(engineFamily, "fc01_key", out v))
            raw = v;
        else if (c.Keys.TryGetValue(formatId, "mcg_key", out v) ||
                 c.Keys.TryGetValue(engineFamily, "mcg_key", out v))
            raw = v;

        if (raw is null)
            return null;

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (byte.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte hexVal))
                return hexVal;
        }
        else if (byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte decVal))
        {
            return decVal;
        }

        throw ProtectedKeyFailure(false, formatId, displayName,
            "FC01 key must be a byte value (0-255 or 0x00-0xFF).");
    }

    internal static FormatFailure ProtectedKeyFailure(bool missing, string formatId, string displayName, string message) =>
        new(
            missing ? DiagnosticCode.KeyRequired : DiagnosticCode.ProtectedResource,
            message,
            new ProtectionRequirement(
                formatId,
                displayName,
                message,
                [new ProtectionParameterSpec("fc01_key", "fc01_key", message)]));

    internal static bool TryRangeDecodePlane(
        ReadOnlySpan<byte> input,
        ref int src,
        byte[] output,
        byte key,
        CancellationToken ct)
    {
        if (input.Length - src < 0x104)
            return false;

        ushort[] freq = new ushort[0x200];
        byte[] sym = new byte[0x10000];
        uint total = 0;
        byte k = key;
        int t = 0;

        for (int i = 0; i < 0x100; i++)
        {
            byte c = input[src++];
            if (key != 0)
            {
                c = (byte)(Wave2.RotL8(c, 1) ^ k);
                k = unchecked((byte)(k - i));
            }
            freq[i * 2] = (ushort)total;
            freq[i * 2 + 1] = c;
            total += c;
            if (total > 0x10000 || t + c > sym.Length)
                return false;
            for (int j = 0; j < c; j++)
                sym[t++] = (byte)i;
        }

        if (total == 0)
            return false;

        uint d = (total - 1) >> 8;
        uint mask = RangeMaskBase;
        while (d > 0)
        {
            d >>= 1;
            mask = (mask << 1) | 1u;
        }

        uint scale = 0x10000u / total;
        uint b = 0, cRange = 0xFFFFFFFFu;
        uint a = BinaryPrimitives.ReadUInt32BigEndian(input.Slice(src, 4));
        src += 4;

        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            cRange = ((cRange >> 8) * scale) >> 8;
            if (cRange == 0)
                return false;
            uint v = (a - b) / cRange;
            if (v >= total)
                return false;
            byte symbol = sym[v];
            output[dst++] = symbol;
            b += freq[symbol * 2] * cRange;
            cRange *= freq[symbol * 2 + 1];

            while (((cRange + b) ^ b) < 0x01000000u)
            {
                if (src >= input.Length)
                    return dst == output.Length;
                a = (a << 8) | input[src++];
                b <<= 8;
                cRange <<= 8;
            }
            while (cRange <= mask)
            {
                if (src >= input.Length)
                    return dst == output.Length;
                cRange = (~b & mask) << 8;
                a = (a << 8) | input[src++];
                b <<= 8;
            }
        }
        return true;
    }

    internal static void ConvertIndexed8(
        ReadOnlySpan<byte> src,
        ReadOnlySpan<byte> paletteBgrx,
        int width,
        int height,
        int stride,
        byte[] rgba)
    {
        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
            {
                int p = src[row + x] * 4;
                rgba[dst++] = paletteBgrx[p + 2];
                rgba[dst++] = paletteBgrx[p + 1];
                rgba[dst++] = paletteBgrx[p];
                rgba[dst++] = 255;
            }
        }
    }

    internal static void ConvertBgr24(
        ReadOnlySpan<byte> src, int width, int height, int stride, byte[] rgba)
    {
        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
            {
                int p = row + x * 3;
                rgba[dst++] = src[p + 2];
                rgba[dst++] = src[p + 1];
                rgba[dst++] = src[p];
                rgba[dst++] = 255;
            }
        }
    }

    internal static void ConvertBgr32Opaque(
        ReadOnlySpan<byte> src, int width, int height, int stride, byte[] rgba)
    {
        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
            {
                int p = row + x * 4;
                rgba[dst++] = src[p + 2];
                rgba[dst++] = src[p + 1];
                rgba[dst++] = src[p];
                rgba[dst++] = 255;
            }
        }
    }

    internal static void ConvertBgr16(
        ReadOnlySpan<byte> src, int width, int height, int stride, bool is565, byte[] rgba)
    {
        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
            {
                int pixel = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(row + x * 2, 2));
                int r, g, b;
                if (is565)
                {
                    r = (pixel >> 11) & 0x1F;
                    g = (pixel >> 5) & 0x3F;
                    b = pixel & 0x1F;
                    rgba[dst++] = (byte)((r << 3) | (r >> 2));
                    rgba[dst++] = (byte)((g << 2) | (g >> 4));
                    rgba[dst++] = (byte)((b << 3) | (b >> 2));
                }
                else
                {
                    r = (pixel >> 10) & 0x1F;
                    g = (pixel >> 5) & 0x1F;
                    b = pixel & 0x1F;
                    rgba[dst++] = (byte)((r << 3) | (r >> 2));
                    rgba[dst++] = (byte)((g << 3) | (g >> 2));
                    rgba[dst++] = (byte)((b << 3) | (b >> 2));
                }
                rgba[dst++] = 255;
            }
        }
    }
}

/// <summary>
/// F&amp;C Co. FC01 "ACD 1.00" 8-bit grayscale alpha mask / wipe texture decoder.
/// </summary>
public sealed class Fc01AcdImageDecoder()
    : ClassicImage("image.fc01.acd", "F&C FC01 ACD", "F&C Co.", ".acd")
{
    private const int HeaderSize = 0x1C;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
        => MatchesHeader(s, limits);

    internal static bool MatchesHeader(IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderSize || limits.MaxProbeBytes < HeaderSize)
            return false;

        Span<byte> h = stackalloc byte[HeaderSize];
        s.ReadExactlyAt(0, h);
        if (!h[..8].SequenceEqual("ACD 1.00"u8))
            return false;

        int headerSize = I32(h, 8);
        int packed = I32(h, 12);
        int unpacked = I32(h, 16);
        int width = I32(h, 20);
        int height = I32(h, 24);
        return headerSize >= HeaderSize &&
               packed > 0 &&
               unpacked > 0 &&
               (long)headerSize + packed <= s.Length &&
               width > 0 && width <= limits.MaxImageDimension &&
               height > 0 && height <= limits.MaxImageDimension;
    }

    internal static byte[] DecodeAlphaBytes(
        IBinarySource s,
        ResourceLimits limits,
        CancellationToken ct,
        out int width,
        out int height)
    {
        byte[] h = Bytes(s, 0, HeaderSize, limits.MaxMemoryCacheBytes, ct);
        Require(h.AsSpan(0, 8).SequenceEqual("ACD 1.00"u8), "Invalid ACD header.");

        int headerSize = I32(h, 8);
        int packedSize = I32(h, 12);
        int unpackedSize = I32(h, 16);
        width = I32(h, 20);
        height = I32(h, 24);
        Require(headerSize >= HeaderSize && packedSize > 0 && unpackedSize > 0, "Invalid ACD header fields.");
        Pixels(width, height, limits);

        byte[] packed = Bytes(s, headerSize, packedSize, limits.MaxMemoryCacheBytes, ct);
        var (bitsData, bitsLength, _) = Fc01Codec.LzssDecompress(
            packed, Size(unpackedSize, limits.MaxMemoryCacheBytes), requireFullOutput: false, ct);

        int count = checked(width * height);
        byte[] alpha = new byte[count];
        int pos = 0;
        int bits = 0;

        int GetBit()
        {
            int bit = bits >> 7;
            bits = (bits << 1) & 0xFF;
            if (bits == 0)
            {
                Require(pos < bitsLength, "Truncated ACD alpha bitstream.");
                bits = bitsData[pos++];
                bit = bits >> 7;
                bits = ((bits << 1) & 0xFF) | 1;
            }
            return bit;
        }

        for (int dst = 0; dst < count; dst++)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int pixel = 0;
            if (GetBit() != 0)
            {
                pixel--;
                if (GetBit() == 0)
                {
                    pixel += 3;
                    int bit;
                    do
                    {
                        bit = GetBit();
                        pixel += pixel + bit;
                        bit = (pixel >> 8) & 1;
                        pixel &= 0xFF;
                    }
                    while (bit == 0);
                    if (pixel != 0)
                    {
                        pixel = (int)(((uint)(pixel + 1) * 0x28CCCCDu) >> 24);
                    }
                }
            }
            alpha[dst] = (byte)pixel;
        }
        return alpha;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] alpha = DecodeAlphaBytes(s, c.Limits, c.CancellationToken, out int width, out int height);
        byte[] rgba = new byte[Pixels(width, height, c.Limits)];
        for (int i = 0; i < alpha.Length; i++)
        {
            byte v = alpha[i];
            int d = i * 4;
            rgba[d] = v;
            rgba[d + 1] = v;
            rgba[d + 2] = v;
            rgba[d + 3] = 255;
        }

        var meta = new Dictionary<string, string>(StringComparer.Ordinal) { ["acd.format"] = "gray8" };
        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(width, height, rgba, metadata: meta) { Name = Path.GetFileNameWithoutExtension(name) }
        ], meta));
    }
}

/// <summary>
/// F&amp;C Co. FC01 "MCG 1.00/1.01/2.00" image decoder with 1-byte key recovery
/// and optional companion .acd alpha merging.
/// </summary>
public sealed class Fc01McgImageDecoder()
    : ClassicImage("image.fc01.mcg", "F&C FC01 MCG", "F&C Co.", ".mcg")
{
    private const int HeaderSize = 0x40;
    private static readonly int[] V200ChannelOrder = [1, 0, 2];
    private static int _cachedKey;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderSize || limits.MaxProbeBytes < HeaderSize)
            return false;

        Span<byte> h = stackalloc byte[HeaderSize];
        s.ReadExactlyAt(0, h);
        if (!TryParseVersion(h, out _))
            return false;

        int headerSize = I32(h, 0x10);
        int width = I32(h, 0x1C);
        int height = I32(h, 0x20);
        int bpp = I32(h, 0x24);
        int packed = I32(h, 0x38);
        return headerSize >= HeaderSize &&
               width > 0 && width <= limits.MaxImageDimension &&
               height > 0 && height <= limits.MaxImageDimension &&
               bpp is 8 or 16 or 24 &&
               (packed == 0 || (packed >= headerSize && packed <= s.Length));
    }

    private static bool TryParseVersion(ReadOnlySpan<byte> h, out int version)
    {
        version = 0;
        if (!h[..4].SequenceEqual("MCG "u8) || h[5] != (byte)'.')
            return false;
        if (h[4] is < (byte)'0' or > (byte)'9' ||
            h[6] is < (byte)'0' or > (byte)'9' ||
            h[7] is < (byte)'0' or > (byte)'9')
            return false;
        version = (h[4] - '0') * 100 + (h[6] - '0') * 10 + (h[7] - '0');
        return version is 100 or 101 or 200;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, HeaderSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(TryParseVersion(h, out int version), "Unsupported MCG version.");

        int headerSize = I32(h, 0x10);
        int offsetX = I32(h, 0x14);
        int offsetY = I32(h, 0x18);
        int width = I32(h, 0x1C);
        int height = I32(h, 0x20);
        int bpp = I32(h, 0x24);
        int channelsCount = I32(h, 0x34);
        int packedEnd = I32(h, 0x38);
        int rgbaLen = Pixels(width, height, c.Limits);

        long inputEnd = packedEnd == 0 ? s.Length : packedEnd;
        Require(headerSize >= HeaderSize && inputEnd >= headerSize && inputEnd <= s.Length,
            "Invalid MCG data range.");
        long pos = headerSize;

        byte[]? palette = null;
        bool is565 = false;
        if (bpp == 8)
        {
            Bounds(pos, 0x400, inputEnd);
            palette = Bytes(s, pos, 0x400, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pos += 0x400;
        }
        else if (channelsCount > 0)
        {
            long maskBytes = checked((long)channelsCount * 4);
            Bounds(pos, maskBytes, inputEnd);
            byte[] masks = Bytes(s, pos, maskBytes, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pos += maskBytes;
            if (bpp == 16 && channelsCount == 3 && I32(masks, 4) == 0x7E0)
                is565 = true;
        }

        byte[] payload = Bytes(s, pos, inputEnd - pos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte? explicitKey = Fc01Codec.ParseOptionalByteKey(c, FormatId, EngineFamily, DisplayName);
        byte[] rgba = new byte[rgbaLen];
        byte usedKey;

        if (version == 200)
        {
            Require(bpp == 24, "MCG 2.00 only supports 24bpp images.");
            usedKey = DecodeV200(payload, width, height, explicitKey, rgba, c.CancellationToken);
        }
        else
        {
            int stride = checked(((width * (bpp / 8)) + 3) & ~3);
            int expected = Size(checked((long)stride * height), c.Limits.MaxMemoryCacheBytes);
            int decryptLen = Math.Max(0, payload.Length - 1);
            usedKey = Fc01Codec.ResolveLzssKey(
                payload, decryptLen, expected, preferredTrailing: 1, explicitKey, ref _cachedKey,
                FormatId, DisplayName, c.CancellationToken);
            if (usedKey != 0)
                Fc01Codec.Decrypt(payload, 0, decryptLen, usedKey);
            var (raw, _, _) = Fc01Codec.LzssDecompress(payload, expected, requireFullOutput: true, c.CancellationToken);
            switch (bpp)
            {
                case 8: Fc01Codec.ConvertIndexed8(raw, palette!, width, height, stride, rgba); break;
                case 16: Fc01Codec.ConvertBgr16(raw, width, height, stride, is565, rgba); break;
                case 24: Fc01Codec.ConvertBgr24(raw, width, height, stride, rgba); break;
                default: throw new InvalidDataException($"Unsupported MCG bit depth {bpp}.");
            }
        }

        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mcg.version"] = version.ToString(CultureInfo.InvariantCulture),
            ["mcg.bpp"] = bpp.ToString(CultureInfo.InvariantCulture),
            ["mcg.key"] = $"0x{usedKey:X2}"
        };

        if (c.CompanionResolver is not null)
        {
            string sibling = Path.ChangeExtension(Path.GetFileName(name), ".acd");
            var companion = await c.CompanionResolver.TryOpenCompanionAsync(sibling, c).ConfigureAwait(false);
            if (companion.IsSuccess)
            {
                using var maskSource = companion.Value;
                if (Fc01AcdImageDecoder.MatchesHeader(maskSource, c.Limits))
                {
                    try
                    {
                        byte[] alpha = Fc01AcdImageDecoder.DecodeAlphaBytes(
                            maskSource, c.Limits, c.CancellationToken, out int aw, out int ah);
                        if (aw == width && ah == height)
                        {
                            for (int i = 0; i < alpha.Length; i++)
                                rgba[i * 4 + 3] = alpha[i];
                            meta["mcg.alphaCompanion"] = sibling;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
                    {
                        // Ignore unusable sibling masks and preserve opaque MCG output.
                    }
                }
            }
        }

        return new DecodedImageSet([
            new DecodedImage(width, height, rgba, metadata: meta)
            {
                Name = Path.GetFileNameWithoutExtension(name),
                OffsetX = offsetX,
                OffsetY = offsetY
            }
        ], meta);
    }

    private byte DecodeV200(
        byte[] payload, int width, int height, byte? explicitKey, byte[] rgba, CancellationToken ct)
    {
        int pixelCount = checked(width * height);
        int bgrLen = Size(checked((long)pixelCount * 3), int.MaxValue);
        byte[] bgr = new byte[bgrLen];
        byte[] plane = new byte[pixelCount];

        bool TryWithKey(byte candidate)
        {
            int src = 0;
            for (int i = 0; i < 3; i++)
            {
                if (!Fc01Codec.TryRangeDecodePlane(payload, ref src, plane, candidate, ct))
                    return false;
                int ch = V200ChannelOrder[i];
                for (int p = 0; p < pixelCount; p++)
                    bgr[p * 3 + ch] = plane[p];
            }
            return true;
        }

        byte found;
        if (explicitKey is { } supplied)
        {
            if (!TryWithKey(supplied))
                throw Fc01Codec.ProtectedKeyFailure(false, FormatId, DisplayName,
                    "The supplied FC01 key does not match this MCG 2.00 image.");
            found = supplied;
        }
        else
        {
            int cached = Volatile.Read(ref _cachedKey);
            if (TryWithKey(0))
            {
                found = 0;
            }
            else if (cached is > 0 and <= 255 && TryWithKey((byte)cached))
            {
                found = (byte)cached;
            }
            else
            {
                int matched = -1;
                for (int candidate = 1; candidate <= 255; candidate++)
                {
                    if (candidate == cached) continue;
                    ct.ThrowIfCancellationRequested();
                    if (TryWithKey((byte)candidate))
                    {
                        matched = candidate;
                        break;
                    }
                }
                if (matched < 0)
                    throw Fc01Codec.ProtectedKeyFailure(true, FormatId, DisplayName,
                        "Unable to recover FC01 1-byte key for this MCG 2.00 image.");
                found = (byte)matched;
            }
        }

        if (found != 0) Volatile.Write(ref _cachedKey, found);
        TransformV200(bgr, width, height);
        Fc01Codec.ConvertBgr24(bgr, width, height, width * 3, rgba);
        return found;
    }

    private static void TransformV200(byte[] bgr, int width, int height)
    {
        int stride = checked(width * 3);
        int dst = 0;
        for (int y = height - 1; y > 0; y--)
        {
            for (int x = stride - 3; x > 0; x--)
            {
                int p0 = bgr[dst];
                int py = bgr[dst + stride] - p0;
                int px = bgr[dst + 3] - p0;
                int absSum = Math.Abs(px + py);
                int absY = Math.Abs(py);
                int absX = Math.Abs(px);
                byte pv = absSum >= absX && absY >= absX
                    ? bgr[dst + stride]
                    : absSum < absY ? bgr[dst] : bgr[dst + 3];
                bgr[dst + stride + 3] = unchecked((byte)(bgr[dst + stride + 3] + pv + 0x80));
                dst++;
            }
            dst += 3;
        }

        int pixels = checked(width * height);
        for (int i = 0; i < pixels; i++)
        {
            int d = i * 3;
            int b = -128 + (sbyte)bgr[d];
            int r = -128 + (sbyte)bgr[d + 2];
            int g = bgr[d + 1] - ((b + r) >> 2);
            bgr[d] = (byte)(b + g);
            bgr[d + 1] = (byte)g;
            bgr[d + 2] = (byte)(r + g);
        }
    }
}

/// <summary>
/// F&amp;C Co. FC01 "MCA " multi-frame animation/sprite image decoder.
/// </summary>
public sealed class Fc01McaImageDecoder()
    : ClassicImage("image.fc01.mca", "F&C FC01 MCA", "F&C Co.", ".mca")
{
    private const int HeaderSize = 0x30;
    private const int FrameHeaderSize = 0x20;
    private static int _cachedKey;

    private readonly record struct FrameSpec(
        int Index,
        long Offset,
        int Method,
        int OffsetX,
        int OffsetY,
        int Width,
        int Height,
        int PackedSize,
        int UnpackedSize);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderSize || limits.MaxProbeBytes < HeaderSize)
            return false;

        Span<byte> h = stackalloc byte[HeaderSize];
        s.ReadExactlyAt(0, h);
        if (!h[..4].SequenceEqual("MCA "u8))
            return false;

        long indexOff = U32(h, 0x10);
        int bpp = I32(h, 0x14);
        int count = I32(h, 0x20);
        if (indexOff < HeaderSize || indexOff >= s.Length)
            return false;
        if (bpp is not (8 or 24) || count <= 0 || count > limits.MaxEntryCount)
            return false;

        long tableStart = indexOff + (bpp == 8 ? 0x400L : 0L);
        if (tableStart + (long)count * 4L > s.Length)
            return false;

        if (tableStart + 4 <= Math.Min(limits.MaxProbeBytes, 4096))
        {
            uint firstOffset = s.ReadUInt32LE(tableStart);
            if (firstOffset <= tableStart || firstOffset > s.Length)
                return false;
        }
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, HeaderSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(h.AsSpan(0, 4).SequenceEqual("MCA "u8), "Invalid MCA header.");

        long indexOff = U32(h, 0x10);
        int bpp = I32(h, 0x14);
        int count = Size(I32(h, 0x20), c.Limits.MaxEntryCount);
        Require(indexOff >= HeaderSize && bpp is 8 or 24 && count > 0, "Invalid MCA header fields.");

        byte[]? palette = null;
        if (bpp == 8)
        {
            Bounds(indexOff, 0x400, s.Length);
            palette = Bytes(s, indexOff, 0x400, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            indexOff += 0x400;
        }

        long tableBytes = checked((long)count * 4L);
        Bounds(indexOff, tableBytes, s.Length);
        byte[] table = Bytes(s, indexOff, tableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        var frames = new List<FrameSpec>(count);
        for (int i = 0; i < count; i++)
        {
            long frameOff = U32(table, i * 4);
            long nextOff = i + 1 == count ? s.Length : U32(table, (i + 1) * 4);
            Require(frameOff > indexOff + tableBytes - 4 && frameOff <= s.Length && nextOff >= frameOff && nextOff <= s.Length,
                "Invalid MCA frame offset table.");
            long frameSize = nextOff - frameOff;
            if (frameSize <= FrameHeaderSize)
                continue;

            byte[] fh = Bytes(s, frameOff, FrameHeaderSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            int method = I32(fh, 0);
            int ox = I32(fh, 4);
            int oy = I32(fh, 8);
            int fw = I32(fh, 12);
            int fhPx = I32(fh, 16);
            int packedSize = I32(fh, 20);
            int unpackedSize = I32(fh, 24);
            Require(method is 0 or 1, $"Unsupported MCA frame compression method {method}.");
            Require(packedSize >= 0 && unpackedSize >= 0 && (long)FrameHeaderSize + packedSize <= frameSize,
                "MCA frame payload exceeds entry bounds.");
            Pixels(fw, fhPx, c.Limits);
            frames.Add(new FrameSpec(i, frameOff, method, ox, oy, fw, fhPx, packedSize, unpackedSize));
        }

        Require(frames.Count > 0, "MCA contains no decodable frames.");

        byte? explicitKey = Fc01Codec.ParseOptionalByteKey(c, FormatId, EngineFamily, DisplayName);
        byte usedKey;
        var compressedProbe = frames
            .Where(f => f.Method == 1 && f.PackedSize > 0 && f.UnpackedSize > 0)
            .OrderBy(f => f.PackedSize)
            .Cast<FrameSpec?>()
            .FirstOrDefault();

        if (compressedProbe is { } probeFrame)
        {
            byte[] probeData = Bytes(
                s, probeFrame.Offset + FrameHeaderSize, probeFrame.PackedSize,
                c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            usedKey = Fc01Codec.ResolveLzssKey(
                probeData, probeData.Length, probeFrame.UnpackedSize, preferredTrailing: 0,
                explicitKey, ref _cachedKey, FormatId, DisplayName, c.CancellationToken);
        }
        else if (explicitKey is { } supplied)
        {
            usedKey = supplied;
        }
        else
        {
            int cached = Volatile.Read(ref _cachedKey);
            usedKey = cached is > 0 and <= 255 ? (byte)cached : (byte)0;
        }

        string stem = Path.GetFileNameWithoutExtension(name);
        int maxRight = 0, maxBottom = 0;
        foreach (var f in frames)
        {
            long right = (long)Math.Max(0, f.OffsetX) + f.Width;
            long bottom = (long)Math.Max(0, f.OffsetY) + f.Height;
            if (right <= int.MaxValue && right > maxRight) maxRight = (int)right;
            if (bottom <= int.MaxValue && bottom > maxBottom) maxBottom = (int)bottom;
        }
        int? canvasWidth = maxRight > 0 ? maxRight : null;
        int? canvasHeight = maxBottom > 0 ? maxBottom : null;

        var images = new List<DecodedImage>(frames.Count);
        try
        {
            long usedDecodedBytes = 0;
            foreach (var f in frames)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int rgbaLen = Pixels(f.Width, f.Height, c.Limits, usedDecodedBytes);
                byte[] payload = Bytes(
                    s, f.Offset + FrameHeaderSize, f.PackedSize,
                    c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                if (usedKey != 0)
                    Fc01Codec.Decrypt(payload, 0, payload.Length, usedKey);

                byte[] raw;
                if (f.Method == 1)
                {
                    int expected = Size(f.UnpackedSize, c.Limits.MaxMemoryCacheBytes);
                    (raw, _, _) = Fc01Codec.LzssDecompress(payload, expected, requireFullOutput: true, c.CancellationToken);
                }
                else
                {
                    raw = payload;
                }

                int stride = checked(((f.Width * (bpp / 8)) + 3) & ~3);
                Require(raw.LongLength >= checked((long)stride * f.Height), "Decoded MCA frame is truncated.");

                byte[] rgba = new byte[rgbaLen];
                if (bpp == 8)
                    Fc01Codec.ConvertIndexed8(raw, palette!, f.Width, f.Height, stride, rgba);
                else
                    Fc01Codec.ConvertBgr24(raw, f.Width, f.Height, stride, rgba);

                var meta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["mca.frame"] = f.Index.ToString(CultureInfo.InvariantCulture),
                    ["mca.frameCount"] = frames.Count.ToString(CultureInfo.InvariantCulture),
                    ["mca.bpp"] = bpp.ToString(CultureInfo.InvariantCulture),
                    ["mca.key"] = $"0x{usedKey:X2}"
                };

                images.Add(new DecodedImage(f.Width, f.Height, rgba, metadata: meta)
                {
                    Name = $"{stem}#{f.Index:D4}",
                    OffsetX = f.OffsetX,
                    OffsetY = f.OffsetY,
                    CanvasWidth = canvasWidth,
                    CanvasHeight = canvasHeight
                });
                usedDecodedBytes = checked(usedDecodedBytes + rgba.Length);
            }

            var setMeta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["mca.frameCount"] = images.Count.ToString(CultureInfo.InvariantCulture),
                ["mca.key"] = $"0x{usedKey:X2}"
            };
            return ValueTask.FromResult(new DecodedImageSet(images, setMeta)
            {
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight
            });
        }
        catch
        {
            foreach (var img in images)
                img.Dispose();
            throw;
        }
    }
}

/// <summary>
/// F&amp;C Co. FC01 "CLM 1.00" layout/color-map image decoder.
/// </summary>
public sealed class Fc01ClmImageDecoder()
    : ClassicImage("image.fc01.clm", "F&C FC01 CLM", "F&C Co.", ".clm")
{
    private const int HeaderSize = 0x40;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderSize || limits.MaxProbeBytes < HeaderSize)
            return false;

        Span<byte> h = stackalloc byte[HeaderSize];
        s.ReadExactlyAt(0, h);
        if (!h[..8].SequenceEqual("CLM 1.00"u8))
            return false;

        long dataOff = U32(h, 0x10);
        int width = I32(h, 0x1C);
        int height = I32(h, 0x20);
        int bpp = I32(h, 0x24);
        int unpacked = I32(h, 0x28);
        return dataOff >= HeaderSize && dataOff < s.Length &&
               width > 0 && width <= limits.MaxImageDimension &&
               height > 0 && height <= limits.MaxImageDimension &&
               bpp is 8 or 24 or 32 &&
               unpacked > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, HeaderSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(h.AsSpan(0, 8).SequenceEqual("CLM 1.00"u8), "Invalid CLM header.");

        long dataOff = U32(h, 0x10);
        int width = I32(h, 0x1C);
        int height = I32(h, 0x20);
        int bpp = I32(h, 0x24);
        int unpacked = Size(I32(h, 0x28), c.Limits.MaxMemoryCacheBytes);
        int rgbaLen = Pixels(width, height, c.Limits);
        Require(dataOff >= HeaderSize && dataOff < s.Length && bpp is 8 or 24 or 32 && unpacked > 0,
            "Invalid CLM header fields.");

        byte[]? palette = null;
        if (bpp == 8)
        {
            Bounds(dataOff, 0x400, s.Length);
            palette = Bytes(s, dataOff, 0x400, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            dataOff += 0x400;
        }

        byte[] packed = Bytes(s, dataOff, s.Length - dataOff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var (raw, _, _) = Fc01Codec.LzssDecompress(packed, unpacked, requireFullOutput: true, c.CancellationToken);

        int minStride = checked(width * (bpp / 8));
        int stride = unpacked / height;
        Require(stride >= minStride && checked(stride * height) == unpacked,
            "Invalid CLM unpacked dimensions.");

        byte[] rgba = new byte[rgbaLen];
        switch (bpp)
        {
            case 8: Fc01Codec.ConvertIndexed8(raw, palette!, width, height, stride, rgba); break;
            case 24: Fc01Codec.ConvertBgr24(raw, width, height, stride, rgba); break;
            case 32: Fc01Codec.ConvertBgr32Opaque(raw, width, height, stride, rgba); break;
            default: throw new InvalidDataException($"Unsupported CLM bit depth {bpp}.");
        }

        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["clm.bpp"] = bpp.ToString(CultureInfo.InvariantCulture)
        };
        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(width, height, rgba, metadata: meta) { Name = Path.GetFileNameWithoutExtension(name) }
        ], meta));
    }
}
