using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT-referenced implementation of the Yu-Ris YPF archive format (v263/v290/v292/v500 and general layout).
/// </summary>
public sealed class YuRisYpfArchiveFormat()
    : ClassicArchive("archive.yuris.ypf", "Yu-Ris YPF", "Yu-Ris", ".ypf")
{
    private const int HeaderSize = 32;
    private const int MinFixedEntrySize = 5 + 0x12;

    // Name-length byte swap tables (XOR'd with 0xFF first).
    // SwapTable00/04/10 match MIT GARbro ArcYPF.cs; SwapTable1F4 matches Yu-Ris 0.500 (0x1F4) archives.
    private static readonly byte[] SwapTable00 =
    [
        0x03, 0x48, 0x06, 0x35,
        0x0C, 0x10, 0x11, 0x19, 0x1C, 0x1E,
        0x09, 0x0B, 0x0D, 0x13, 0x15, 0x1B,
        0x20, 0x23, 0x26, 0x29, 0x2C, 0x2F, 0x2E, 0x32
    ];

    private static readonly byte[] SwapTable04 =
    [
        0x0C, 0x10, 0x11, 0x19, 0x1C, 0x1E,
        0x09, 0x0B, 0x0D, 0x13, 0x15, 0x1B,
        0x20, 0x23, 0x26, 0x29, 0x2C, 0x2F, 0x2E, 0x32
    ];

    private static readonly byte[] SwapTable10 =
    [
        0x09, 0x0B, 0x0D, 0x13, 0x15, 0x1B,
        0x20, 0x23, 0x26, 0x29, 0x2C, 0x2F, 0x2E, 0x32
    ];

    private static readonly byte[] SwapTable1F4 =
    [
        0x03, 0x0A, 0x06, 0x35,
        0x0C, 0x10, 0x11, 0x18, 0x1C, 0x1E,
        0x09, 0x0B, 0x0D, 0x13, 0x15, 0x1B,
        0x20, 0x23, 0x26, 0x29, 0x2C, 0x2F, 0x14, 0x2E
    ];

    private static readonly char[] InvalidNameChars = [':', '*', '?', '"', '<', '>', '|'];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("YPF\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderSize || !Magic(s, "YPF\0"u8))
            return false;

        uint version = s.ReadUInt32LE(4);
        uint count = s.ReadUInt32LE(8);
        uint dirSize = s.ReadUInt32LE(12);
        int extraHeader = ExtraHeaderSize(version);
        if (count == 0 || count > limits.MaxEntryCount)
            return false;

        long minIndexBytes = checked((long)count * (MinFixedEntrySize + extraHeader));
        if (dirSize < minIndexBytes || dirSize > limits.MaxIndexBytes)
            return false;

        long available = s.Length - HeaderSize;
        if (extraHeader >= 4)
            return dirSize <= s.Length && available >= dirSize - HeaderSize;

        return dirSize <= available;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint version = s.ReadUInt32LE(4);
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        int dirSize = Size(s.ReadUInt32LE(12), c.Limits.MaxIndexBytes);
        Require(count > 0, "Empty YPF archive.");

        int extraHeader = ExtraHeaderSize(version);
        long minIndexBytes = checked((long)count * (MinFixedEntrySize + extraHeader));
        Require(dirSize >= minIndexBytes, "Invalid YPF directory size.");

        long readLength = extraHeader >= 4
            ? Math.Min(dirSize, s.Length - HeaderSize)
            : dirSize;
        Require(readLength >= minIndexBytes, "Truncated YPF directory.");

        byte[] index = Bytes(s, HeaderSize, readLength, c.Limits.MaxIndexBytes);
        byte[][] candidates = CandidateSwapTables(version);
        string? lastFailure = null;

        foreach (byte[] table in candidates)
        {
            var parsed = TryParseDirectory(s, index, version, count, dirSize, extraHeader, table, c.CancellationToken, out string? failure);
            if (parsed is not null)
                return parsed;
            lastFailure ??= failure;
        }

        throw new InvalidDataException(lastFailure is null
            ? "Unsupported or malformed Yu-Ris YPF directory table."
            : $"Unsupported or malformed Yu-Ris YPF directory table: {lastFailure}");
    }

    private static int ExtraHeaderSize(uint version) => version switch
    {
        >= 0x1D9 => 4,
        0xDE => 8,
        _ => 0
    };

    private static byte[][] CandidateSwapTables(uint version) => version switch
    {
        0x1F4 => [SwapTable1F4, SwapTable04, SwapTable00, SwapTable10],
        >= 0x12C and < 0x196 => [SwapTable10, SwapTable04, SwapTable00, SwapTable1F4],
        _ => [SwapTable04, SwapTable00, SwapTable10, SwapTable1F4]
    };

    private static List<Item>? TryParseDirectory(
        IBinarySource source,
        byte[] index,
        uint version,
        int count,
        int dirSize,
        int extraHeader,
        byte[] swapTable,
        CancellationToken cancellationToken,
        out string? failure)
    {
        failure = null;
        int entryTailSize = 0x12 + extraHeader;
        int pos = 0;
        byte key = 0;
        bool needKey = true;
        var items = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (pos > index.Length - (5 + entryTailSize))
            {
                failure ??= $"entry {i} header out of bounds";
                return null;
            }

            int nameLen = DecryptLength(swapTable, (byte)(index[pos + 4] ^ 0xFF));
            if (nameLen <= 0 || nameLen > index.Length - (pos + 5 + entryTailSize))
            {
                failure ??= $"entry {i} invalid name length {nameLen}";
                return null;
            }

            byte[] rawName = new byte[nameLen];
            Buffer.BlockCopy(index, pos + 5, rawName, 0, nameLen);
            pos += 5 + nameLen;

            if (needKey)
            {
                if (!TryGuessNameKey(rawName, out key))
                {
                    failure ??= $"entry {i} unable to guess name key";
                    return null;
                }
                needKey = false;
            }

            for (int j = 0; j < nameLen; j++)
                rawName[j] ^= key;

            string? entryPath = TryDecodeName(rawName);
            if (entryPath is null)
            {
                failure ??= $"entry {i} undecodable name";
                return null;
            }

            byte fileType = index[pos];
            byte packFlag = index[pos + 1];
            if (packFlag > 1)
            {
                failure ??= $"entry {i} invalid pack flag {packFlag}";
                return null;
            }

            uint unpackedSize = U32(index, pos + 2);
            uint packedSize = U32(index, pos + 6);
            long offset;
            if (extraHeader == 4)
            {
                ulong rawOffset = BinaryPrimitives.ReadUInt64LittleEndian(index.AsSpan(pos + 10));
                if (rawOffset > long.MaxValue)
                {
                    failure ??= $"entry {i} offset overflows";
                    return null;
                }
                offset = (long)rawOffset;
            }
            else
            {
                offset = U32(index, pos + 10);
            }

            pos += entryTailSize;

            if (offset < HeaderSize || packedSize > source.Length - offset)
            {
                failure ??= $"entry {i} range out of bounds";
                return null;
            }

            bool isPacked = packFlag != 0;
            var metadata = new Dictionary<string, string>(3)
            {
                ["ypf.version"] = version.ToString(CultureInfo.InvariantCulture),
                ["ypf.fileType"] = fileType.ToString(CultureInfo.InvariantCulture),
                ["ypf.packed"] = isPacked ? "true" : "false"
            };

            if (isPacked)
            {
                long capturedOffset = offset;
                uint capturedPacked = packedSize;
                uint capturedUnpacked = unpackedSize;
                items.Add(new Item(
                    entryPath,
                    capturedOffset,
                    capturedPacked,
                    capturedUnpacked,
                    ctx => DecompressEntry(source, capturedOffset, capturedPacked, capturedUnpacked, ctx.Limits),
                    metadata));
            }
            else
            {
                items.Add(new Item(entryPath, offset, packedSize, packedSize, Metadata: metadata));
            }
        }

        // In v500 (extraHeader >= 4), dirSize commonly includes the 32-byte header.
        bool validEnd = pos == dirSize || (extraHeader >= 4 && pos == dirSize - HeaderSize);
        if (!validEnd)
        {
            failure ??= $"directory end mismatch pos={pos} dirSize={dirSize}";
            return null;
        }

        long dataStart = HeaderSize + pos;
        foreach (var item in items)
        {
            if (item.Size > 0 && item.Offset < dataStart)
            {
                failure ??= $"entry {item.Path} overlaps directory";
                return null;
            }
        }

        return items;
    }

    private static byte DecryptLength(byte[] swapTable, byte value)
    {
        int index = Array.IndexOf(swapTable, value);
        if (index < 0)
            return value;
        return (index & 1) != 0 ? swapTable[index - 1] : swapTable[index + 1];
    }

    private static bool TryGuessNameKey(byte[] rawName, out byte key)
    {
        for (int extSize = 4; extSize <= 5; extSize++)
        {
            if (rawName.Length < extSize)
                break;

            byte candidate = (byte)(rawName[rawName.Length - extSize] ^ '.');
            int valid = 1;
            for (; valid < extSize; valid++)
            {
                byte c = (byte)(rawName[rawName.Length - valid] ^ candidate);
                bool isAsciiLetter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
                if (!isAsciiLetter)
                    break;
            }

            if (valid == extSize)
            {
                key = candidate;
                return true;
            }
        }

        key = 0;
        return false;
    }

    private static string? TryDecodeName(byte[] rawName)
    {
        string decoded = NameLenient(rawName);
        if (string.IsNullOrWhiteSpace(decoded))
            return null;

        foreach (char ch in decoded)
        {
            if (char.IsControl(ch) || InvalidNameChars.Contains(ch))
                return null;
        }

        return decoded;
    }

    private static byte[] DecompressEntry(
        IBinarySource source,
        long offset,
        uint packedSize,
        uint unpackedSize,
        ResourceLimits limits)
    {
        int expected = Size(unpackedSize, limits.MaxExtractionBytes);
        if (expected == 0 && packedSize == 0)
            return [];

        Size(checked((long)packedSize + expected), limits.MaxMemoryCacheBytes);
        byte[] packed = Bytes(source, offset, packedSize, limits.MaxMemoryCacheBytes);
        if (packed.Length < 6 || !HasValidZlibHeader(packed))
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                "YPF packed entry does not use a standard zlib stream (custom game-specific compression or encryption).");
        }

        return Inflate(packed, expected, limits.MaxExtractionBytes, allowTrailingPadding: true);
    }

    private static bool HasValidZlibHeader(ReadOnlySpan<byte> data)
    {
        byte cmf = data[0];
        byte flg = data[1];
        return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && (((cmf << 8) | flg) % 31) == 0;
    }
}
