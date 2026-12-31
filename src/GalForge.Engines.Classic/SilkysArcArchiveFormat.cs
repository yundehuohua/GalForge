namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT-referenced implementation of the Silky's / Azurite ARC/CHS archive format
/// (with Ai6Win 4096-byte LZSS decompression).
/// </summary>
public sealed class SilkysArcArchiveFormat()
    : ClassicArchive("archive.silkys.arc", "Silky's ARC", "Silky's", ".arc", ".chs")
{
    private const int MinIndexSize = 14; // 1-byte nameLen + 1-byte name + 12-byte metadata
    private const int MaxProbeEntries = 8;
    private const int MaxProbeIndexBytes = 4096;
    private const int RingSize = 0x1000;
    private const int RingMask = RingSize - 1;
    private const int RingInitPos = 0x0FEE;

    private static readonly Encoding Gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(
        54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    private static readonly char[] InvalidNameChars = [':', '*', '?', '"', '<', '>', '|'];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < 4 || s.Length < 4 + MinIndexSize)
            return false;

        uint indexSizeU = s.ReadUInt32LE(0);
        if (indexSizeU < MinIndexSize || indexSizeU > limits.MaxIndexBytes || 4L + indexSizeU >= s.Length)
            return false;

        long indexSize = indexSizeU;
        long dataStart = 4L + indexSize;
        long remainingProbe = limits.MaxProbeBytes - 4;
        int probeLen = (int)Math.Min(indexSize, Math.Min(MaxProbeIndexBytes, remainingProbe));
        if (probeLen < MinIndexSize)
            return false;
        byte[] probe = new byte[probeLen];
        s.ReadExactlyAt(4, probe);
        remainingProbe -= probeLen;

        int pos = 0;
        int checkedEntries = 0;
        while (pos < probe.Length && checkedEntries < MaxProbeEntries)
        {
            int nameLen = probe[pos++];
            if (nameLen == 0)
                return false;

            if (pos + nameLen + 12 > indexSize)
                return false;

            if (pos + nameLen + 12 > probe.Length)
                break;

            string? decoded = TryDecodeEntryName(probe.AsSpan(pos, nameLen), nameLen);
            if (decoded is null)
                return false;

            pos += nameLen;
            uint packed = BinaryPrimitives.ReadUInt32BigEndian(probe.AsSpan(pos, 4));
            uint unpacked = BinaryPrimitives.ReadUInt32BigEndian(probe.AsSpan(pos + 4, 4));
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(probe.AsSpan(pos + 8, 4));
            pos += 12;

            if (offset < dataStart || offset > s.Length) return false;
            if (packed > s.Length - offset)
            {
                if (packed != unpacked || !IsScript(name, decoded) || s.Length - offset < 28 ||
                    remainingProbe < 4 || !Magic(s, "SCRE"u8, offset)) return false;
                remainingProbe -= 4;
            }

            if (packed == 0 && unpacked > 0)
                return false;

            checkedEntries++;
        }

        if (checkedEntries == 0)
            return false;

        // If the entire index fit in the probe buffer, require exact consumption with no trailing garbage.
        return checkedEntries >= MaxProbeEntries || pos == indexSize;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int indexSize = Size(s.ReadUInt32LE(0), c.Limits.MaxIndexBytes);
        Require(indexSize >= MinIndexSize && 4L + indexSize <= s.Length, "Invalid Silky's index size.");

        long dataStart = 4L + indexSize;
        byte[] index = Bytes(s, 4, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        long[]? boundaries = name.EndsWith(".chs", StringComparison.OrdinalIgnoreCase)
            ? ScriptBoundaries(index, s.Length, c) : null;
        int pos = 0;

        while (pos < index.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();

            int nameLen = index[pos++];
            Require(nameLen > 0 && pos + nameLen + 12 <= index.Length, "Truncated Silky's entry record.");

            string? entryName = TryDecodeEntryName(index.AsSpan(pos, nameLen), nameLen);
            Require(entryName is not null, "Invalid Silky's entry name.");
            pos += nameLen;

            uint packed = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(pos, 4));
            uint unpacked = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(pos + 4, 4));
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(pos + 8, 4));
            pos += 12;

            Require(offset >= dataStart, "Silky's entry overlaps archive index.");
            if (boundaries != null && packed > 0 && packed == unpacked && IsScript(name, entryName!))
            {
                int at = Array.BinarySearch(boundaries, (long)offset);
                Require(at >= 0 && at + 1 < boundaries.Length);
                long end = boundaries[at + 1];
                if (offset + (long)packed > end)
                {
                    // Some translated scripts retain their old sizes. Only accept a complete
                    // script ending exactly where the next physical record (or EOF) begins.
                    Require(end - offset >= 28 && Magic(s, "SCRE"u8, offset) &&
                        s.ReadUInt32LE(offset + 12L) == 20 &&
                        s.ReadUInt32LE(offset + 16L) == 20 + 4L * s.ReadUInt32LE(offset + 8L) &&
                        s.ReadUInt32LE(offset + 16L) <= end - offset - 8 &&
                        Magic(s, [0, 0x32, 0, 0, 0, 10, 23, 0], end - 8) &&
                        (end == s.Length || Magic(s, "SCRE"u8, end)), "Invalid Silky's script boundary.");
                    c.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.MalformedData,
                        $"脚本长度记录为 {packed}，按完整脚本边界读取 {end - offset} 字节。", entryName));
                    packed = unpacked = checked((uint)(end - offset));
                }
            }
            Bounds(offset, packed, s.Length);

            if (packed == unpacked)
            {
                yield return new Item(entryName!, offset, packed, packed);
            }
            else
            {
                Require(packed > 0 || unpacked == 0, "Empty packed Silky's entry with non-zero unpacked size.");
                long capturedOffset = offset;
                uint capturedPacked = packed;
                uint capturedUnpacked = unpacked;
                yield return new Item(
                    entryName!,
                    capturedOffset,
                    capturedPacked,
                    capturedUnpacked,
                    ctx => DecompressEntry(s, capturedOffset, capturedPacked, capturedUnpacked, ctx.Limits, ctx.CancellationToken));
            }
        }
    }

    private static bool IsScript(string archive, string path) =>
        archive.EndsWith(".chs", StringComparison.OrdinalIgnoreCase) &&
        path.EndsWith(".script", StringComparison.OrdinalIgnoreCase);

    private static long[] ScriptBoundaries(byte[] index, long end, OperationContext c)
    {
        var offsets = new HashSet<long> { end };
        int count = 0;
        for (int p = 0; p < index.Length;)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(++count, c.Limits.MaxEntryCount);
            p = checked(p + index[p] + 13);
            Require(p <= index.Length, "Truncated Silky's entry record.");
            long offset = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(p - 4));
            Require(offset <= end);
            if (BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(p - 12)) != 0)
                offsets.Add(offset);
        }
        return offsets.Order().ToArray();
    }

    private static string? TryDecodeEntryName(ReadOnlySpan<byte> encoded, int nameLen)
    {
        Span<byte> decodedBytes = nameLen <= 256 ? stackalloc byte[nameLen] : new byte[nameLen];
        for (int i = 0; i < nameLen; i++)
            decodedBytes[i] = (byte)(encoded[i] + (nameLen - i));

        string decoded;
        try
        {
            decoded = Sjis.GetString(decodedBytes);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                decoded = Gb18030.GetString(decodedBytes);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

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
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        int expected = Size(unpackedSize, limits.MaxExtractionBytes);
        if (expected == 0)
            return [];

        Size(checked((long)packedSize + expected), limits.MaxMemoryCacheBytes);
        byte[] packed = Bytes(source, offset, packedSize, limits.MaxMemoryCacheBytes, cancellationToken);
        return DecompressLzss(packed, expected, cancellationToken);
    }

    private static byte[] DecompressLzss(byte[] input, int unpackedSize, CancellationToken cancellationToken)
    {
        byte[] output = new byte[unpackedSize];
        byte[] ring = new byte[RingSize];
        int ringPos = RingInitPos;
        int src = 0;
        int dst = 0;
        int flags = 0;
        int iter = 0;

        while (dst < unpackedSize)
        {
            if ((iter++ & 0x3FFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            flags >>= 1;
            if ((flags & 0x100) == 0)
            {
                Require(src < input.Length, "Truncated Silky's LZSS flag byte.");
                flags = input[src++] | 0xFF00;
            }

            if ((flags & 1) != 0)
            {
                Require(src < input.Length, "Truncated Silky's LZSS literal.");
                byte value = input[src++];
                output[dst++] = value;
                ring[ringPos] = value;
                ringPos = (ringPos + 1) & RingMask;
            }
            else
            {
                Require(src + 1 < input.Length, "Truncated Silky's LZSS back-reference.");
                byte lo = input[src++];
                byte hi = input[src++];
                int backOffset = lo | ((hi & 0xF0) << 4);
                int length = (hi & 0x0F) + 3;

                for (int i = 0; i < length && dst < unpackedSize; i++)
                {
                    byte value = ring[(backOffset + i) & RingMask];
                    output[dst++] = value;
                    ring[ringPos] = value;
                    ringPos = (ringPos + 1) & RingMask;
                }
            }
        }

        return output;
    }
}
