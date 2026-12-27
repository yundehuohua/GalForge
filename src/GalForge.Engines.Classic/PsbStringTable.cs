using System.Buffers.Binary;
using System.Text;

namespace GalForge.Engines.Classic;

/// <summary>
/// Extracts the UTF-8 string table from an unprotected PSB document without
/// materializing its tree or resource blobs. PSB scenario files commonly
/// contain the original resource references that HXV4 filename hashes hide.
/// </summary>
internal static class PsbStringTable
{
    private const int MaxOffsetTableBytes = 8 * 1024 * 1024;
    private const int MaxStringAreaBytes = 16 * 1024 * 1024;
    private const int MaxLastStringBytes = 64 * 1024;
    private const int MaxStrings = 1_000_000;

    public static bool TryExtract(
        Func<long, int, byte[]?> readRange,
        long length,
        out IReadOnlyList<string> strings)
    {
        strings = [];
        if (length < 40) return false;

        byte[]? header = readRange(0, 56);
        if (header is null || header.Length < 24 ||
            !header.AsSpan(0, 4).SequenceEqual("PSB\0"u8))
        {
            return false;
        }

        int version = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4, 2));
        if (version is < 2 or > 4) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2)) != 0) return false;

        int headerSize = version switch { 2 => 40, 3 => 44, _ => 56 };
        if (length < headerSize || header.Length < headerSize) return false;

        uint stringsOffset = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16, 4));
        uint stringBase = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20, 4));
        if (stringsOffset < headerSize || stringBase < headerSize ||
            stringsOffset >= length || stringBase >= length)
        {
            return false;
        }

        byte[]? descriptor = readRange(stringsOffset, 16);
        if (descriptor is null || descriptor.Length < 3) return false;
        int countWidth = descriptor[0] - 12;
        if (countWidth is < 1 or > 4 || descriptor.Length < 2 + countWidth) return false;
        ulong rawCount = ReadUnsigned(descriptor.AsSpan(1, countWidth));
        if (rawCount is 0 or > MaxStrings) return false;
        int count = (int)rawCount;

        int itemWidth = descriptor[1 + countWidth] - 12;
        if (itemWidth is < 1 or > 4) return false;

        long tableStart = stringsOffset + 1L + countWidth + 1L;
        long tableBytes = (long)count * itemWidth;
        if (tableBytes > MaxOffsetTableBytes || tableStart + tableBytes > length) return false;
        byte[]? table = readRange(tableStart, (int)tableBytes);
        if (table is null || table.Length != tableBytes) return false;

        uint minOffset = uint.MaxValue;
        uint maxOffset = 0;
        for (int index = 0; index < count; index++)
        {
            uint offset = (uint)ReadUnsigned(table.AsSpan(index * itemWidth, itemWidth));
            minOffset = Math.Min(minOffset, offset);
            maxOffset = Math.Max(maxOffset, offset);
        }
        if (minOffset == uint.MaxValue) return false;

        long available = length - stringBase;
        if (minOffset >= available) return false;
        long requested = Math.Min(
            available - minOffset,
            (long)(maxOffset - minOffset) + MaxLastStringBytes);
        if (requested > MaxStringAreaBytes) return false;
        byte[]? area = readRange((long)stringBase + minOffset, (int)requested);
        if (area is null || area.Length == 0) return false;

        var values = new List<string>(Math.Min(count, 65536));
        for (int index = 0; index < count; index++)
        {
            uint offset = (uint)ReadUnsigned(table.AsSpan(index * itemWidth, itemWidth));
            long relative = (long)offset - minOffset;
            if (relative < 0 || relative >= area.Length) continue;
            int start = (int)relative;
            int end = Array.IndexOf(area, (byte)0, start);
            if (end < 0) continue;
            if (end == start) continue;
            values.Add(Encoding.UTF8.GetString(area, start, end - start));
        }

        strings = values;
        return values.Count > 0;
    }

    private static ulong ReadUnsigned(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        for (int index = 0; index < bytes.Length; index++)
            value |= (ulong)bytes[index] << (index * 8);
        return value;
    }
}
