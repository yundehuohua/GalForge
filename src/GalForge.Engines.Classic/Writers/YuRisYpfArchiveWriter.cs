using System.Globalization;
using System.IO.Compression;

namespace GalForge.Engines.Classic;

public sealed class YuRisYpfArchiveWriter() : ArchiveWriterBase(
    "archive.yuris.ypf", "Yu-Ris YPF", "Yu-Ris", ".ypf", true, "v500", "v290")
{
    private const int HeaderSize = 32;
    private const byte DefaultNameKey = 0xAA;

    private static readonly byte[] SwapTable04 =
    [
        0x0C, 0x10, 0x11, 0x19, 0x1C, 0x1E,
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

    public override bool SupportsEncryption => true;
    public override IReadOnlyList<string> EncryptionKeyNames { get; } = ["ypf_name_key"];

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        bool v290 = string.Equals(options.Variant, "v290", StringComparison.OrdinalIgnoreCase);
        uint version = v290 ? 0x122u : 0x1F4u;
        int extraHeader = v290 ? 0 : 4;
        byte[] swapTable = v290 ? SwapTable04 : SwapTable1F4;
        byte nameKey = ParseNameKey(session.TryGetKey("ypf_name_key", options));

        // Reader guesses the XOR name key from entry 0's 3- or 4-letter ASCII extension.
        var ordered = OrderForKeyGuessing(entries);
        var encodedNames = new byte[ordered.Count][];
        var nameCrcs = new uint[ordered.Count];
        int tailSize = 0x12 + extraHeader;
        long indexBodySize = 0;

        for (int i = 0; i < ordered.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            string path = ordered[i].RelativePath;
            foreach (char ch in path)
            {
                if (char.IsControl(ch) || InvalidNameChars.Contains(ch))
                    throw new InvalidDataException($"Invalid character in YPF path: {path}");
            }
            byte[] utf8 = Utf8.GetBytes(path);
            if (utf8.Length is 0 or > 255)
                throw new InvalidDataException($"YPF entry path must be 1..255 UTF-8 bytes: {path}");
            nameCrcs[i] = Wave2.Crc32(utf8);
            for (int j = 0; j < utf8.Length; j++) utf8[j] ^= nameKey;
            encodedNames[i] = utf8;
            indexBodySize += 5 + utf8.Length + tailSize;
            session.CheckIndex(indexBodySize);
        }

        uint dirSize = checked((uint)(v290 ? indexBodySize : HeaderSize + indexBodySize));
        long dataStart = checked(HeaderSize + indexBodySize);
        output.SetLength(dataStart);
        output.Position = dataStart;

        var records = new (long Offset, uint PackedSize, uint UnpackedSize, bool Compressed)[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = ordered[i];
            if (entry.Length > uint.MaxValue)
                throw new OverflowException($"YPF entry exceeds 32-bit size limit: {entry.RelativePath}");
            long offset = output.Position;
            if (v290 && offset > uint.MaxValue)
                throw new OverflowException($"YPF v290 offset exceeds 32-bit range: {entry.RelativePath}");

            bool compress = options.Compress && entry.Length > 0 &&
                2 * entry.Length + entry.Length / 1000 + 64 <= session.Limits.MaxMemoryCacheBytes;
            if (compress)
            {
                await using var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true);
                await session.CopyAsync(entry, zlib).ConfigureAwait(false);
            }
            else
            {
                await session.CopyAsync(entry, output).ConfigureAwait(false);
            }

            long packedSize = output.Position - offset;
            if (packedSize > uint.MaxValue)
                throw new OverflowException($"YPF packed entry exceeds 32-bit size limit: {entry.RelativePath}");
            records[i] = (offset, (uint)packedSize, (uint)entry.Length, compress);
        }

        long end = output.Position;
        output.Position = 0;
        using var writer = new BinaryWriter(output, Utf8, leaveOpen: true);
        writer.Write("YPF\0"u8);
        writer.Write(version);
        writer.Write(checked((uint)ordered.Count));
        writer.Write(dirSize);
        writer.Write(0L);
        writer.Write(0L);

        for (int i = 0; i < ordered.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            byte[] xoredName = encodedNames[i];
            var record = records[i];
            writer.Write(nameCrcs[i]);
            writer.Write((byte)(SwapLength(swapTable, (byte)xoredName.Length) ^ 0xFF));
            writer.Write(xoredName);
            writer.Write((byte)0); // fileType
            writer.Write(record.Compressed ? (byte)1 : (byte)0);
            writer.Write(record.UnpackedSize);
            writer.Write(record.PackedSize);
            if (v290)
                writer.Write(checked((uint)record.Offset));
            else
                writer.Write((ulong)record.Offset);
            writer.Write(0u);
        }

        output.Position = end;
    }

    private static List<ArchiveWriteEntry> OrderForKeyGuessing(IReadOnlyList<ArchiveWriteEntry> entries)
    {
        int preferred = -1;
        for (int i = 0; i < entries.Count; i++)
        {
            if (HasAsciiLetterExtension(entries[i].RelativePath, 3))
            {
                preferred = i;
                break;
            }
        }
        if (preferred < 0)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (HasAsciiLetterExtension(entries[i].RelativePath, 4))
                {
                    preferred = i;
                    break;
                }
            }
        }
        if (preferred <= 0)
            return entries.ToList();

        var ordered = new List<ArchiveWriteEntry>(entries.Count) { entries[preferred] };
        for (int i = 0; i < entries.Count; i++)
        {
            if (i != preferred) ordered.Add(entries[i]);
        }
        return ordered;
    }

    private static bool HasAsciiLetterExtension(string path, int letters)
    {
        int dotIndex = path.Length - letters - 1;
        if (dotIndex < 0 || path[dotIndex] != '.') return false;
        for (int i = dotIndex + 1; i < path.Length; i++)
        {
            char c = path[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')))
                return false;
        }
        return true;
    }

    private static byte SwapLength(byte[] swapTable, byte value)
    {
        int index = Array.IndexOf(swapTable, value);
        if (index < 0) return value;
        return (index & 1) != 0 ? swapTable[index - 1] : swapTable[index + 1];
    }

    private static byte ParseNameKey(string? raw)
    {
        if (raw is null) return DefaultNameKey;
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            byte.TryParse(raw.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte hexPrefixed))
            return hexPrefixed;
        if (raw.Length == 2 && raw.All(Uri.IsHexDigit) &&
            byte.TryParse(raw, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte hexTwo))
            return hexTwo;
        if (byte.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out byte decValue))
            return decValue;
        throw new InvalidDataException($"Invalid Yu-Ris YPF name key: '{raw}'.");
    }
}
