// Format references: GARbro-Mod ArcFormats/CaramelBox/ArcARC3.cs and ArcARC4.cs (MIT, morkt).
namespace GalForge.Engines.Classic;

internal static class CaramelBoxIndex
{
    internal static int Big24(ReadOnlySpan<byte> data, int p) =>
        (data[p] << 16) | (data[p + 1] << 8) | data[p + 2];

    internal static long Cluster(long start, long relative, uint alignment) =>
        checked((start + relative) * alignment);

    internal static void CopyMatch(byte[] output, ref int dst, int end, int distance, int count)
    {
        Require(distance > 0 && distance <= dst && count <= end - dst, "Invalid LZ match.");
        for (int i = 0; i < count; i++, dst++) output[dst] = output[dst - distance];
    }
}

public sealed class CaramelBoxArc4ArchiveFormat() : ClassicArchive(
    "archive.caramelbox.arc4", "Caramel BOX ARC4", "Caramel BOX", ".bin", ".dat", ".データ")
{
    private readonly record struct Segment(long Offset, long Size);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARC4\0\0\x01\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 8 && s.Length >= 48 && Magic(s, "ARC4\0\0\x01\0"u8);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        // ARC4 stores the absolute end of the tZ stream, not its length. The
        // names and segment offsets refer to the expanded directory instead.
        long end = s.ReadUInt32LE(8), start = s.ReadUInt32LE(20);
        uint alignment = s.ReadUInt32LE(12);
        int count = Size(s.ReadUInt32LE(16), c.Limits.MaxEntryCount);
        long namesPos = s.ReadUInt32LE(28), segmentsPos = s.ReadUInt32LE(36);
        uint baseCluster = s.ReadUInt32LE(44);
        Require(alignment > 0 && count > 0 && start >= 48 && start + 6 <= end);
        long dataStart = CaramelBoxIndex.Cluster(baseCluster, 0, alignment);
        Require(end <= dataStart && dataStart < s.Length);
        Require(s.ReadUInt32LE(24) == count * 8L && namesPos == start + count * 8L);
        Require(segmentsPos == namesPos + s.ReadUInt32LE(32) && segmentsPos > namesPos);
        long expectedExpanded = segmentsPos - start + s.ReadUInt32LE(40);
        Require(Magic(s, "tZ"u8, start));

        long budget = Math.Min(c.Limits.MaxIndexBytes, c.Limits.MaxMemoryCacheBytes);
        byte[] packedIndex = Bytes(s, start, end - start, budget);
        long unpackedIndexLen = U32(packedIndex, 2);
        Require(unpackedIndexLen == expectedExpanded, "ARC4 directory size mismatch.");
        Size(unpackedIndexLen + packedIndex.Length, budget);
        byte[] index = UnpackTz(packedIndex, c.Limits.MaxIndexBytes, c.CancellationToken);

        int namesOffset = checked((int)(namesPos - start));
        int segmentTable = checked((int)(segmentsPos - start));
        Require(count * 8L <= namesOffset && namesOffset <= segmentTable && segmentTable <= index.Length);

        var items = new List<Item>(count);
        Span<byte> prefix = stackalloc byte[6];
        for (int i = 0, p = 0; i < count; i++, p += 8)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int namePos = checked(CaramelBoxIndex.Big24(index, p) * 2);
            int nameLen = index[p + 3];
            int chunkCount = index[p + 4];
            int relative = CaramelBoxIndex.Big24(index, p + 5);
            Require(nameLen > 0 && chunkCount > 0, "Invalid ARC4 entry metadata.");
            Bounds(checked((long)namesOffset + namePos), nameLen, index.Length);
            string entryName = Name(index.AsSpan(namesOffset + namePos, nameLen));

            var segments = new Segment[chunkCount];
            long totalSize = 0;
            if (chunkCount > 1)
            {
                long segPos = checked((long)segmentTable + 3L * relative);
                Bounds(segPos, 3L * chunkCount, index.Length);
                for (int j = 0; j < chunkCount; j++)
                {
                    int segRel = CaramelBoxIndex.Big24(index, (int)(segPos + j * 3));
                    segments[j] = ReadSegment(s, baseCluster, segRel, alignment);
                    totalSize = checked(totalSize + segments[j].Size);
                }
            }
            else
            {
                segments[0] = ReadSegment(s, baseCluster, relative, alignment);
                totalSize = segments[0].Size;
            }

            bool isTz = false;
            long unpackedSize = totalSize;
            if (totalSize >= 6)
            {
                ReadSegmentPrefix(s, segments, prefix);
                if (prefix[0] == (byte)'t' && prefix[1] == (byte)'Z')
                {
                    isTz = true;
                    unpackedSize = BinaryPrimitives.ReadUInt32LittleEndian(prefix[2..]);
                }
            }

            if (isTz)
            {
                items.Add(new(entryName, segments[0].Offset, totalSize, unpackedSize, ctx =>
                {
                    long memBudget = ctx.Limits.MaxMemoryCacheBytes;
                    int outLen = Size(unpackedSize, memBudget);
                    byte[] raw = ReadSegments(s, segments, totalSize, memBudget - outLen, ctx.CancellationToken);
                    byte[] decoded = UnpackTz(raw, memBudget, ctx.CancellationToken);
                    Require(decoded.Length == outLen, "ARC4 entry unpacked size mismatch.");
                    return decoded;
                }));
            }
            else if (segments.Length == 1)
            {
                items.Add(new(entryName, segments[0].Offset, segments[0].Size));
            }
            else
            {
                items.Add(new(entryName, segments[0].Offset, totalSize, totalSize,
                    ctx => ReadSegments(s, segments, totalSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken)));
            }
        }
        return items;
    }

    private static Segment ReadSegment(IBinarySource s, uint baseCluster, int relative, uint alignment)
    {
        long headerOffset = CaramelBoxIndex.Cluster(baseCluster, relative, alignment);
        Bounds(headerOffset, 16, s.Length);
        long size = s.ReadUInt32BE(headerOffset + 4);
        long dataOffset = checked(headerOffset + 16);
        Bounds(dataOffset, size, s.Length);
        return new(dataOffset, size);
    }

    private static void ReadSegmentPrefix(IBinarySource s, Segment[] segments, Span<byte> dest)
    {
        int written = 0;
        for (int i = 0; i < segments.Length && written < dest.Length; i++)
        {
            long segSize = segments[i].Size;
            if (segSize == 0) continue;
            int take = (int)Math.Min(segSize, dest.Length - written);
            s.ReadExactlyAt(segments[i].Offset, dest.Slice(written, take));
            written += take;
        }
        Require(written == dest.Length, "Truncated ARC4 segment prefix.");
    }

    private static byte[] ReadSegments(IBinarySource s, Segment[] segments, long totalSize, long budget, CancellationToken ct)
    {
        int len = Size(totalSize, budget);
        var buffer = new byte[len];
        int dst = 0;
        foreach (var segment in segments)
        {
            ct.ThrowIfCancellationRequested();
            if (segment.Size == 0) continue;
            int take = checked((int)segment.Size);
            Bounds(dst, take, buffer.Length);
            Bounds(segment.Offset, take, s.Length);
            s.ReadExactlyAt(segment.Offset, buffer.AsSpan(dst, take));
            dst += take;
        }
        Require(dst == len, "Incomplete ARC4 segmented entry.");
        return buffer;
    }

    internal static byte[] UnpackTz(byte[] input, long maxOutputBytes, CancellationToken ct)
    {
        Require(input.Length >= 6 && input[0] == (byte)'t' && input[1] == (byte)'Z', "Invalid tZ signature.");
        int unpackedSize = Size(U32(input, 2), maxOutputBytes);
        var output = new byte[unpackedSize];
        int src = 6, dst = 0;
        while (dst < unpackedSize)
        {
            ct.ThrowIfCancellationRequested();
            Bounds(src, 8, input.Length);
            ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src, 2));
            int stored = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src + 2, 2));
            int blockUnpacked = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src + 4, 2));
            uint key = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src + 6, 2));
            src += 8;
            Require((kind is 0x7453 or 0x745a) && stored > 0 && blockUnpacked > 0 && blockUnpacked <= unpackedSize - dst,
                "Invalid tZ block header.");
            Bounds(src, stored, input.Length);
            byte[] block = input.AsSpan(src, stored).ToArray();
            src += stored;
            DecryptTzBlock(block, key);
            if (kind == 0x7453) // 'St' (raw block)
            {
                Require(stored >= blockUnpacked, "Truncated tS block.");
                block.AsSpan(0, blockUnpacked).CopyTo(output.AsSpan(dst, blockUnpacked));
                dst += blockUnpacked;
            }
            else // 'Zt' (LZ block)
            {
                dst = UnpackTzBlock(block, output, dst, dst + blockUnpacked);
            }
        }
        Require(src == input.Length, "Trailing bytes in tZ stream.");
        return output;
    }

    private static void DecryptTzBlock(Span<byte> data, uint key)
    {
        for (int i = 0; i + 2 <= data.Length; i += 2)
        {
            unchecked
            {
                key = key * 0x1465D9u + 0x0FB5u;
                ushort value = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(i, 2));
                BinaryPrimitives.WriteUInt16LittleEndian(data.Slice(i, 2), (ushort)(value - (ushort)(key >> 16)));
            }
        }
    }

    private static int UnpackTzBlock(byte[] input, byte[] output, int dst, int blockEnd)
    {
        int src = 0;
        while (src < input.Length)
        {
            int ctl = input[src++];
            if (ctl == 0) break;
            if ((ctl & 0x80) != 0)
            {
                int offset, count;
                if ((ctl & 0x40) != 0)
                {
                    if ((ctl & 0x20) != 0)
                    {
                        Bounds(src, 2, input.Length);
                        ctl = (ctl << 8) | input[src++];
                        ctl = (ctl << 8) | input[src++];
                        count = (ctl & 0x3F) + 4;
                        offset = (ctl >> 6) & 0x7FFF;
                    }
                    else
                    {
                        Bounds(src, 1, input.Length);
                        ctl = (ctl << 8) | input[src++];
                        count = (ctl & 7) + 3;
                        offset = (ctl >> 3) & 0x3FF;
                    }
                }
                else
                {
                    count = (ctl & 3) + 2;
                    offset = (ctl >> 2) & 0xF;
                }
                CaramelBoxIndex.CopyMatch(output, ref dst, blockEnd, offset + 1, count);
            }
            else
            {
                Bounds(src, ctl, input.Length);
                Require(ctl <= blockEnd - dst, "Literal run overflows tZ block.");
                input.AsSpan(src, ctl).CopyTo(output.AsSpan(dst, ctl));
                src += ctl;
                dst += ctl;
            }
        }
        Require(dst == blockEnd, "Incomplete tZ block.");
        return dst;
    }
}

public sealed class CaramelBoxArc3ArchiveFormat() : ClassicArchive(
    "archive.caramelbox.arc3", "Caramel BOX arc3", "Caramel BOX", ".bin", ".ar3", ".ac3")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("arc3"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 16 && s.Length >= 32 && Magic(s, "arc3"u8)
        && s.ReadUInt32BE(8) > 0 && s.ReadUInt32BE(28) != 0;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint alignment = s.ReadUInt32BE(8), first = s.ReadUInt32BE(12), index = s.ReadUInt32BE(24);
        long start = CaramelBoxIndex.Cluster(index, 0, alignment);
        Require(start >= 32);
        long budget = Math.Min(c.Limits.MaxIndexBytes, c.Limits.MaxMemoryCacheBytes);
        byte[] table = Bytes(s, start, s.ReadUInt32BE(28), budget);
        long dataStart = CaramelBoxIndex.Cluster(first, 0, alignment);
        Require(dataStart >= start + table.Length);
        var records = ReadRecords(table, index, c);
        var entries = new List<Item>(records.Count);
        Item? longInfo = null;
        foreach (var (path, relative) in records)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long header = CaramelBoxIndex.Cluster(first, relative, alignment);
            Bounds(header, 32, s.Length);
            long offset = header + 32, size = s.ReadUInt32BE(header + 8);
            uint flags = s.ReadUInt32BE(header + 20);
            Bounds(offset, size, s.Length);
            Item entry;
            if (flags == 2)
                entry = new(path, offset, size, UnavailableReason: "Protected arc3 entry.");
            else if (size >= 2 && Magic(s, "lz"u8, offset))
            {
                Require(size >= 6);
                long unpacked = s.ReadUInt32BE(offset + 2);
                entry = new(path, offset, size, unpacked, ctx => Unpack(s, offset, size, unpacked, ctx));
            }
            else entry = new(path, offset, size);
            if (path == "longinfo.$$$") longInfo = entry;
            entries.Add(entry);
        }

        Dictionary<string, string>? names = null;
        if (s.ReadUInt32BE(4) > 1 && longInfo is { UnavailableReason: null })
        {
            long length = longInfo.Unpacked ?? longInfo.Size;
            Size(length + (longInfo.Decode is null ? 0 : longInfo.Size), budget - table.Length);
            Size(length, c.Limits.MaxExtractionBytes);
            byte[] map = longInfo.Decode?.Invoke(c) ?? Bytes(s, longInfo.Offset, length, budget);
            names = LongNames(map, c);
        }
        foreach (var entry in entries)
        {
            string path = names?.GetValueOrDefault(entry.Path) ?? entry.Path;
            yield return entry with { Path = path.Replace('*', '＊') };
        }
    }

    private static List<(string Path, long Relative)> ReadRecords(byte[] table, uint index, OperationContext c)
    {
        var result = new List<(string Path, long Relative)>();
        Span<byte> name = stackalloc byte[16];
        int pos = 0, length = 0;
        while (pos < table.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(result.Count + 1L, c.Limits.MaxEntryCount);
            int code = table[pos++], prefix = code >> 4, suffix = code & 15;
            bool full = prefix == 15 && suffix is > 0 and < 15;
            if (code == 255)
            {
                Require(length > 0);
                name[length - 1] = checked((byte)(name[length - 1] + 1));
            }
            else if (code != 0xf0)
            {
                if (full) prefix = 0;
                Require(prefix <= length && prefix + suffix is > 0 and <= 16);
                table.AsSpan(pos, suffix).CopyTo(name[prefix..]);
                length = prefix + suffix;
                pos += suffix;
            }
            long relative = CaramelBoxIndex.Big24(table, pos);
            pos += full ? 6 : 3;
            Require(pos <= table.Length);
            if (code == 0xf0)
            {
                Require(result.Count > 0);
                var previous = result[^1];
                result[^1] = (previous.Path, Math.Min(previous.Relative, Math.Abs(relative - index)));
            }
            string path = length <= 3 ? Sjis.GetString(name[..length])
                : Sjis.GetString(name[3..length]) + "." + Sjis.GetString(name[..3]);
            result.Add((path, relative));
        }
        return result;
    }

    private static Dictionary<string, string> LongNames(byte[] map, OperationContext c)
    {
        int count = Size(U32(map, 0), c.Limits.MaxEntryCount);
        int start = checked(4 + count * 8);
        Require(start <= map.Length);
        long remaining = c.Limits.MaxMetadataBytes;
        string At(int p)
        {
            int offset = checked(start + (int)U32(map, p));
            var text = map.AsSpan(offset);
            int length = text.IndexOf((byte)0);
            Require(length > 0);
            remaining -= Size(length, remaining);
            return Sjis.GetString(text[..length]);
        }
        var names = new Dictionary<string, string>();
        for (int p = 4; p < start; p += 8)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            names[At(p)] = At(p + 4);
        }
        return names;
    }

    private static byte[] Unpack(IBinarySource s, long offset, long size, long unpacked, OperationContext c)
    {
        long budget = c.Limits.MaxMemoryCacheBytes;
        int length = Size(unpacked, budget);
        byte[] input = Bytes(s, offset + 6, size - 6, budget - length);
        byte[] output = new byte[length];
        int src = 0, dst = 0;
        while (dst < length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(input.AsSpan(src, 2).SequenceEqual("ze"u8));
            int count = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(src + 2));
            Require(count > 0 && count <= length - dst);
            int end = dst + count;
            src += 4;
            // Chunks are MSB-first and padded to a whole 16-bit word.
            int left = 0, word = 0;
            int Bit()
            {
                if (left == 0)
                {
                    word = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(src));
                    src += 2;
                    left = 16;
                }
                return (word >> --left) & 1;
            }
            int Number()
            {
                int n = 0, value = 1;
                while (n < 16 && Bit() == 0) n++;
                while (n-- > 0) value = (value << 1) | Bit();
                return value;
            }
            while (dst < end)
            {
                int literals = Number() - 1;
                Require(literals <= end - dst);
                for (int i = 0; i < literals; i++)
                {
                    int b = 0;
                    for (int j = 0; j < 8; j++) b = (b << 1) | Bit();
                    output[dst++] = (byte)b;
                }
                if (dst < end) CaramelBoxIndex.CopyMatch(output, ref dst, end, Number(), Number());
            }
        }
        Require(src == input.Length);
        return output;
    }
}
