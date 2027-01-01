using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Kirikiri text obfuscation wrappers (header FE FE [0|1|2] FF FE).
/// Modes 0 and 1 transform UTF-16LE code units; mode 2 wraps zlib-compressed UTF-16LE text.
/// </summary>
internal static class KirikiriTextWrapper
{
    public const long MaxUncompressedBytes = 16L * 1024 * 1024;

    public static bool HasHeader(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 5 &&
        bytes[0] == 0xFE &&
        bytes[1] == 0xFE &&
        bytes[2] <= 2 &&
        bytes[3] == 0xFF &&
        bytes[4] == 0xFE;

    public static bool LooksValidHeader(ReadOnlySpan<byte> prefix, long totalLength)
    {
        if (!HasHeader(prefix)) return false;

        byte mode = prefix[2];
        if (mode is 0 or 1)
            return totalLength >= 5 && (totalLength - 5) % 2 == 0;

        if (mode != 2 || totalLength < 21 || prefix.Length < 21) return false;
        long compressed = BinaryPrimitives.ReadInt64LittleEndian(prefix.Slice(5, 8));
        long uncompressed = BinaryPrimitives.ReadInt64LittleEndian(prefix.Slice(13, 8));
        return compressed >= 0 &&
               uncompressed >= 0 &&
               uncompressed <= MaxUncompressedBytes &&
               21L + compressed == totalLength;
    }

    public static byte[]? TryDecodeToUtf16LeWithBom(
        ReadOnlySpan<byte> bytes,
        long maxUncompressedBytes = MaxUncompressedBytes,
        bool allowTruncatedStream = false)
    {
        if (!HasHeader(bytes)) return null;

        byte mode = bytes[2];
        if (mode is 0 or 1)
        {
            int payloadLength = bytes.Length - 5;
            if (allowTruncatedStream)
            {
                payloadLength &= ~1;
            }
            else if ((payloadLength & 1) != 0)
            {
                return null;
            }

            byte[] output = new byte[payloadLength + 2];
            output[0] = 0xFF;
            output[1] = 0xFE;
            int position = 2;
            for (int index = 5; index < 5 + payloadLength; index += 2)
            {
                ushort value = (ushort)(bytes[index] | (bytes[index + 1] << 8));
                if (mode == 1)
                    value = (ushort)(((value & 0xAAAA) >> 1) | ((value & 0x5555) << 1));
                else if (value >= 0x20)
                    value ^= (ushort)(((value & 0x00FE) << 8) ^ 1);
                output[position++] = (byte)value;
                output[position++] = (byte)(value >> 8);
            }
            return output;
        }

        if (mode != 2 || bytes.Length < 21) return null;
        long limit = Math.Min(maxUncompressedBytes, MaxUncompressedBytes);
        long compressed = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(5, 8));
        long uncompressed = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(13, 8));
        if (compressed < 0 || uncompressed < 0 || uncompressed > limit || 21L + compressed != bytes.Length)
            return null;

        try
        {
            using var input = new MemoryStream(bytes[21..].ToArray(), writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            byte[] body = new byte[uncompressed];
            zlib.ReadExactly(body);
            if (body.Length >= 2 && body[0] == 0xFF && body[1] == 0xFE) return body;
            byte[] output = new byte[checked(body.Length + 2)];
            output[0] = 0xFF;
            output[1] = 0xFE;
            body.CopyTo(output, 2);
            return output;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
        {
            return null;
        }
    }

    public static bool TryDecodeText(
        ReadOnlySpan<byte> bytes,
        out string text,
        out byte mode,
        long maxUncompressedBytes = MaxUncompressedBytes,
        bool allowTruncatedStream = false)
    {
        text = string.Empty;
        mode = 0;
        if (!HasHeader(bytes)) return false;

        byte[]? decoded = TryDecodeToUtf16LeWithBom(bytes, maxUncompressedBytes, allowTruncatedStream);
        if (decoded is null || decoded.Length < 2) return false;

        mode = bytes[2];
        text = Encoding.Unicode.GetString(decoded, 2, decoded.Length - 2);
        return true;
    }
}
