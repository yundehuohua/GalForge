using System.Buffers.Binary;
using System.Text;

namespace GalForge.Core.IO;

public static class BinarySourceExtensions
{
    public static int ReadExactlyAt(this IBinarySource source, long offset, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Offset must be non-negative.");
        }

        if (destination.Length == 0)
        {
            if (offset > source.Length)
            {
                throw new EndOfStreamException($"Offset {offset} exceeds source length {source.Length}.");
            }

            return 0;
        }

        long end = checked(offset + destination.Length);
        if (end > source.Length)
        {
            throw new EndOfStreamException(
                $"Attempted to read {destination.Length} bytes at offset {offset}, exceeding source length {source.Length}.");
        }

        int total = 0;
        while (total < destination.Length)
        {
            int read = source.ReadAt(checked(offset + total), destination[total..]);
            if (read <= 0)
            {
                throw new EndOfStreamException(
                    $"Unexpected EOF after reading {total} of {destination.Length} bytes at offset {offset}.");
            }

            total += read;
        }

        return total;
    }

    public static async ValueTask<int> ReadExactlyAtAsync(
        this IBinarySource source,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Offset must be non-negative.");
        }

        if (destination.Length == 0)
        {
            if (offset > source.Length)
            {
                throw new EndOfStreamException($"Offset {offset} exceeds source length {source.Length}.");
            }

            return 0;
        }

        long end = checked(offset + destination.Length);
        if (end > source.Length)
        {
            throw new EndOfStreamException(
                $"Attempted to read {destination.Length} bytes at offset {offset}, exceeding source length {source.Length}.");
        }

        int total = 0;
        while (total < destination.Length)
        {
            int read = await source.ReadAtAsync(checked(offset + total), destination[total..], cancellationToken)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                throw new EndOfStreamException(
                    $"Unexpected EOF after reading {total} of {destination.Length} bytes at offset {offset}.");
            }

            total += read;
        }

        return total;
    }

    public static byte[] ReadBytesAt(this IBinarySource source, long offset, int count, int maxBytes = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Count must be non-negative.");
        }

        if (count > maxBytes)
        {
            throw new InvalidDataException($"Requested read size {count} exceeds limit {maxBytes}.");
        }

        var buffer = new byte[count];
        source.ReadExactlyAt(offset, buffer);
        return buffer;
    }

    public static byte ReadUInt8(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[1];
        source.ReadExactlyAt(offset, buf);
        return buf[0];
    }

    public static ushort ReadUInt16LE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[2];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadUInt16LittleEndian(buf);
    }

    public static short ReadInt16LE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[2];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadInt16LittleEndian(buf);
    }

    public static ushort ReadUInt16BE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[2];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadUInt16BigEndian(buf);
    }

    public static uint ReadUInt32LE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[4];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    public static int ReadInt32LE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[4];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadInt32LittleEndian(buf);
    }

    public static uint ReadUInt32BE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[4];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadUInt32BigEndian(buf);
    }

    public static int ReadInt32BE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[4];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadInt32BigEndian(buf);
    }

    public static ulong ReadUInt64LE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[8];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }

    public static long ReadInt64LE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[8];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadInt64LittleEndian(buf);
    }

    public static ulong ReadUInt64BE(this IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[8];
        source.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadUInt64BigEndian(buf);
    }

    public static string ReadAsciiZ(this IBinarySource source, long offset, int maxLength = 4096)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (offset < 0 || offset > source.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        int available = (int)Math.Min(Math.Max(0, source.Length - offset), maxLength);
        if (available == 0)
        {
            return string.Empty;
        }

        byte[] buffer = new byte[available];
        int read = source.ReadAt(offset, buffer);
        int zero = Array.IndexOf(buffer, (byte)0, 0, read);
        int len = zero >= 0 ? zero : read;
        return Encoding.ASCII.GetString(buffer, 0, len);
    }

    public static async ValueTask<byte[]> ReadAllBytesBoundedAsync(
        this IBinarySource source,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length > maxBytes)
        {
            throw new InvalidDataException($"Binary source length {source.Length} exceeds limit {maxBytes}.");
        }

        if (source.Length > int.MaxValue)
        {
            throw new InvalidDataException($"Binary source length {source.Length} cannot fit into a byte array.");
        }

        byte[] buffer = new byte[(int)source.Length];
        await source.ReadExactlyAtAsync(0, buffer, cancellationToken).ConfigureAwait(false);
        return buffer;
    }

    public static IBinarySource SliceChecked(this IBinarySource source, long offset, long length)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (offset < 0 || length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Slice offset and length must be non-negative.");
        }

        long end = checked(offset + length);
        if (end > source.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(length),
                $"Slice [{offset}, {end}) exceeds source length {source.Length}.");
        }

        return source.Slice(offset, length);
    }
}
