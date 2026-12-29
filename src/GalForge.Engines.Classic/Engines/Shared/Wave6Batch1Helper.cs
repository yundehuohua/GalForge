// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal static class Wave6Batch1Helper
{
    private static readonly uint[] Crc32Table = Wave2.MakeCrc32Table();

    internal static uint UpdateCrc32(uint initCrc, ReadOnlySpan<byte> data)
    {
        uint crc = initCrc;
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    internal static void CopyOverlapped(byte[] output, int src, int dst, int count)
    {
        Require(src >= 0 && dst >= 0 && count >= 0 && (long)dst + count <= output.Length,
            "Invalid LZ back-reference range.");
        for (int i = 0; i < count; i++)
            output[dst + i] = output[src + i];
    }

    internal static bool IsCleanName(string name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) && !name.Contains('\0');

    internal static string DecodeSjisOrLenient(ReadOnlySpan<byte> raw)
    {
        int end = raw.IndexOf((byte)0);
        if (end >= 0) raw = raw[..end];
        if (raw.IsEmpty) return string.Empty;
        try { return Sjis.GetString(raw); }
        catch (DecoderFallbackException) { return NameLenient(raw); }
    }

    internal static bool IsValidBmpHeader(ReadOnlySpan<byte> buf, long fileLength, ResourceLimits limits,
        bool checkReservedZero = true)
    {
        if (buf.Length < 26 || buf[0] != (byte)'B' || buf[1] != (byte)'M') return false;
        if (checkReservedZero && (buf[6] != 0 || buf[7] != 0 || buf[8] != 0 || buf[9] != 0)) return false;
        uint dataOffset = U32(buf, 10);
        uint dibSize = U32(buf, 14);
        if (dibSize is not (12 or 40 or 52 or 56 or 108 or 124)) return false;
        if (dataOffset < 14 + dibSize || (fileLength > 0 && dataOffset >= fileLength)) return false;
        int w, h, planes, bpp;
        if (dibSize == 12)
        {
            w = U16(buf, 18);
            h = U16(buf, 20);
            planes = U16(buf, 22);
            bpp = U16(buf, 24);
        }
        else
        {
            if (buf.Length < 30) return false;
            w = I32(buf, 18);
            h = I32(buf, 22);
            if (h == int.MinValue) return false;
            h = Math.Abs(h);
            planes = U16(buf, 26);
            bpp = U16(buf, 28);
        }
        if (planes != 1 || bpp is not (1 or 4 or 8 or 16 or 24 or 32)) return false;
        if (w <= 0 || h <= 0 || w > limits.MaxImageDimension || h > limits.MaxImageDimension) return false;
        return (long)w * h * 4 <= limits.MaxDecodedImageBytes;
    }

    internal static bool IsValidPngHeader(ReadOnlySpan<byte> buf, ResourceLimits limits)
    {
        if (buf.Length < 24) return false;
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!buf[..8].SequenceEqual(sig)) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(8, 4)) != 13) return false;
        if (!buf.Slice(12, 4).SequenceEqual("IHDR"u8)) return false;
        int w = BinaryPrimitives.ReadInt32BigEndian(buf.Slice(16, 4));
        int h = BinaryPrimitives.ReadInt32BigEndian(buf.Slice(20, 4));
        if (w <= 0 || h <= 0 || w > limits.MaxImageDimension || h > limits.MaxImageDimension) return false;
        return (long)w * h * 4 <= limits.MaxDecodedImageBytes;
    }

    internal static bool TryParseOptionalUInt(string? value, out uint result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result);
        return uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    internal static bool TryParseOptionalByte(string? value, out byte result)
    {
        result = 0;
        if (!TryParseOptionalUInt(value, out uint u) || u > 0xFF) return false;
        result = (byte)u;
        return true;
    }

    internal static byte[] ReadDeflateBounded(byte[] packed, int offset, int length, long maxBytes, CancellationToken ct)
    {
        Require(offset >= 0 && length >= 0 && (long)offset + length <= packed.Length, "Truncated deflate stream.");
        using var input = new MemoryStream(packed, offset, length, writable: false);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > maxBytes || total > Array.MaxLength)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Deflate output exceeds limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static byte[] UnpackZlibAutoBounded(byte[] packed, int offset, int length, long maxBytes, CancellationToken ct)
    {
        Require(offset >= 0 && length >= 0 && (long)offset + length <= packed.Length, "Truncated zlib stream.");
        using var input = new MemoryStream(packed, offset, length, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > maxBytes || total > Array.MaxLength)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Zlib output exceeds limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static byte[] UnpackLzssPrefix(
        ReadOnlySpan<byte> input,
        int maxOutput,
        byte frameFill = 0,
        int initPos = 0xFEE)
    {
        byte[] frame = new byte[4096];
        if (frameFill != 0) Array.Fill(frame, frameFill);
        byte[] output = new byte[maxOutput];
        int src = 0, dst = 0, framePos = initPos & 0xFFF;
        while (src < input.Length && dst < maxOutput)
        {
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
                    if (input.Length - src < 2) return output[..dst];
                    int lo = input[src++], hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = (hi & 0x0F) + 3;
                    for (int k = 0; k < count && dst < maxOutput; k++)
                    {
                        byte v = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        return output[..dst];
    }

    internal static byte[] UnpackLzssFlexible(byte[] input, int unpacked, byte fill, int initPos, CancellationToken ct)
    {
        int outLen = Size(unpacked, Array.MaxLength);
        byte[] frame = new byte[4096];
        if (fill != 0) Array.Fill(frame, fill);
        byte[] output = new byte[outLen];
        int src = 0, dst = 0, framePos = initPos & 0xFFF;
        while (src < input.Length && dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < outLen; bit <<= 1)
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
                    Require(input.Length - src >= 2, "Truncated LZSS stream.");
                    int lo = input[src++], hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = (hi & 0x0F) + 3;
                    for (int k = 0; k < count && dst < outLen; k++)
                    {
                        byte v = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        Require(dst == outLen, "Truncated LZSS stream.");
        return output;
    }

    internal static string ReadUtf16LengthPrefixed(IBinarySource s, ref long pos, long limit)
    {
        int byteLen = 0;
        int shift = 0;
        while (true)
        {
            Require(pos < limit && shift < 35, "Truncated 7-bit string length.");
            byte b = s.ReadUInt8(pos++);
            byteLen |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        Require(byteLen >= 0 && (byteLen & 1) == 0 && byteLen <= 4096 && pos + byteLen <= limit,
            "Invalid UTF-16LE string length.");
        if (byteLen == 0) return string.Empty;
        byte[] raw = s.ReadBytesAt(pos, byteLen);
        pos += byteLen;
        return Wide.GetString(raw);
    }
}
