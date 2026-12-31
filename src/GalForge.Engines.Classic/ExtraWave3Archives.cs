using System.Globalization;

namespace GalForge.Engines.Classic;

public sealed class InterheartFpkArchiveFormat()
    : ClassicArchive("archive.interheart.fpk", "Interheart / CandySoft FPK", "Interheart / CandySoft", ".fpk")
{
    private const uint EncryptedCountFlag = 0x80000000u;
    private const int EntrySize = 36;
    private const int NameFieldSize = 24;
    private const int FooterSize = 8;
    private const int MinHeaderSize = 4 + EntrySize + FooterSize;
    private const uint MaxSaneEntryCount = 0x00FFFFFFu;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < MinHeaderSize || source.Length < MinHeaderSize)
            return false;

        Span<byte> head = stackalloc byte[4];
        source.ReadExactlyAt(0, head);
        uint countRaw = U32(head, 0);
        if ((countRaw & EncryptedCountFlag) == 0)
            return false;

        uint count = countRaw & ~EncryptedCountFlag;
        if (count == 0 || count > MaxSaneEntryCount)
            return false;

        Span<byte> footer = stackalloc byte[FooterSize];
        source.ReadExactlyAt(source.Length - FooterSize, footer);
        long indexOffset = U32(footer, 4);
        long dataEnd = source.Length - FooterSize;
        if (indexOffset < 4 || indexOffset > dataEnd || (long)count * EntrySize > dataEnd - indexOffset)
            return false;

        Span<byte> first = stackalloc byte[EntrySize];
        source.ReadExactlyAt(indexOffset, first);
        for (int i = 0; i < EntrySize; i++)
            first[i] ^= footer[i & 3];

        long firstOffset = U32(first, 0);
        long firstSize = U32(first, 4);
        if (firstOffset < 4 || firstOffset > dataEnd || firstSize > dataEnd - firstOffset)
            return false;

        ReadOnlySpan<byte> rawName = first.Slice(8, NameFieldSize);
        int nameEnd = rawName.IndexOf((byte)0);
        if (nameEnd == 0)
            return false;

        string entryName = Sjis.GetString(nameEnd < 0 ? rawName : rawName[..nameEnd]);
        return !string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        long dataEnd = source.Length - FooterSize;
        Require(dataEnd >= 4 + EntrySize, "Interheart FPK archive is truncated.");

        byte[] header = Bytes(source, 0, 4, context.Limits.MaxMetadataBytes);
        uint countRaw = U32(header, 0);
        Require((countRaw & EncryptedCountFlag) != 0, "Unsupported Interheart FPK header flag.");

        long count = countRaw & ~EncryptedCountFlag;
        Require(count > 0, "Empty Interheart FPK archive.");
        Size(count, context.Limits.MaxEntryCount);

        int tableSize = Size(checked(count * EntrySize), context.Limits.MaxIndexBytes);
        byte[] footer = Bytes(source, dataEnd, FooterSize, context.Limits.MaxMetadataBytes);
        ReadOnlySpan<byte> key = footer.AsSpan(0, 4);
        long indexOffset = U32(footer, 4);
        Require(indexOffset >= 4, "Invalid Interheart FPK index offset.");
        Bounds(indexOffset, tableSize, dataEnd);

        byte[] table = Bytes(source, indexOffset, tableSize, context.Limits.MaxIndexBytes);
        for (int i = 0; i < table.Length; i++)
            table[i] ^= key[i & 3];

        var items = new List<Item>((int)count);
        Span<byte> entryHead = stackalloc byte[8];
        for (int i = 0; i < (int)count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            long offset = U32(table, pos);
            long size = U32(table, pos + 4);
            ReadOnlySpan<byte> rawName = table.AsSpan(pos + 8, NameFieldSize);
            int nameEnd = rawName.IndexOf((byte)0);
            Require(nameEnd != 0, "Empty Interheart FPK entry name.");
            string entryName = Sjis.GetString(nameEnd < 0 ? rawName : rawName[..nameEnd]);
            uint entryId = U32(table, pos + 32);

            Require(offset >= 4, "Invalid Interheart FPK entry offset.");
            Bounds(offset, size, dataEnd);

            var metadata = new Dictionary<string, string>
            {
                ["entryId"] = entryId.ToString(CultureInfo.InvariantCulture)
            };

            if (size >= 8)
            {
                source.ReadExactlyAt(offset, entryHead);
                if (entryHead[..4].SequenceEqual("ZLC2"u8))
                {
                    long unpacked = U32(entryHead, 4);
                    metadata["compression"] = "ZLC2";
                    items.Add(new Item(
                        entryName,
                        offset,
                        size,
                        unpacked,
                        ctx => DecompressZlc2(source, offset, size, ctx.Limits, ctx.CancellationToken),
                        metadata));
                    continue;
                }
            }

            items.Add(new Item(entryName, offset, size, size, Metadata: metadata));
        }

        return items;
    }

    internal static byte[] DecompressZlc2(
        IBinarySource source,
        long offset,
        long size,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        Require(size >= 8, "Truncated ZLC2 header.");
        Bounds(offset, size, source.Length);
        Span<byte> zlcHeader = stackalloc byte[8];
        source.ReadExactlyAt(offset, zlcHeader);
        Require(zlcHeader[..4].SequenceEqual("ZLC2"u8), "Invalid ZLC2 signature.");

        int unpacked = Size(U32(zlcHeader, 4), limits.MaxExtractionBytes);
        if (unpacked == 0)
            return [];

        Size(checked(size + unpacked), limits.MaxMemoryCacheBytes);
        byte[] packed = Bytes(source, offset, size, limits.MaxMemoryCacheBytes);
        var output = new byte[unpacked];
        int src = 8;
        int dst = 0;

        while (dst < unpacked)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(src < packed.Length, "Truncated ZLC2 control byte.");
            byte flags = packed[src++];

            for (int bit = 0; bit < 8 && dst < unpacked; bit++)
            {
                if ((flags & (0x80 >> bit)) == 0)
                {
                    Require(src < packed.Length, "Truncated ZLC2 literal byte.");
                    output[dst++] = packed[src++];
                }
                else
                {
                    Require(src + 2 <= packed.Length, "Truncated ZLC2 match token.");
                    int b0 = packed[src++];
                    int b1 = packed[src++];
                    int distance = b0 | ((b1 & 0xF0) << 4);
                    if (distance == 0)
                        distance = 4096;

                    int count = (b1 & 0x0F) + 3;
                    for (int k = 0; k < count && dst < unpacked; k++)
                    {
                        int copyPos = dst - distance;
                        output[dst++] = copyPos >= 0 ? output[copyPos] : (byte)0;
                    }
                }
            }
        }

        return output;
    }
}

public sealed class Cm3d2ArcArchiveFormat()
    : ClassicArchive("archive.kiss.cm3d2", "KISS / CM3D2 ARC", "KISS / CM3D2", ".arc")
{
    private const int HeaderSize = 28;
    private const int ChunkHeaderSize = 12;
    private const int DirHeaderSize = 32;
    private const int EntryHeaderSize = 16;
    private const int MaxDirectoryDepth = 64;

    private static ReadOnlySpan<byte> HeaderMagic => [0x77, 0x61, 0x72, 0x63, 0xFF, 0xAA, 0x45, 0xF1];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(HeaderMagic);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < HeaderSize || source.Length < HeaderSize + ChunkHeaderSize)
            return false;

        if (!Magic(source, HeaderMagic))
            return false;

        Span<byte> fields = stackalloc byte[20];
        source.ReadExactlyAt(8, fields);
        uint version = U32(fields, 0);
        long dirOffset = BinaryPrimitives.ReadInt64LittleEndian(fields.Slice(12, 8));
        return version > 0 && dirOffset >= 0 && dirOffset <= source.Length - HeaderSize - ChunkHeaderSize;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        byte[] header = Bytes(source, 0, HeaderSize, context.Limits.MaxMetadataBytes);
        Require(header.AsSpan(0, HeaderMagic.Length).SequenceEqual(HeaderMagic), "Invalid CM3D2 ARC magic.");

        long dirOffset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(20, 8));
        Require(dirOffset >= 0, "Invalid CM3D2 directory offset.");

        long pos = checked(HeaderSize + dirOffset);
        Bounds(pos, ChunkHeaderSize, source.Length);

        byte[]? offsetTable = null;
        byte[]? nameTableRaw = null;
        Span<byte> chunkHeader = stackalloc byte[ChunkHeaderSize];

        while (pos < source.Length)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, ChunkHeaderSize, source.Length);
            source.ReadExactlyAt(pos, chunkHeader);
            uint chunkType = U32(chunkHeader, 0);
            long chunkSize = BinaryPrimitives.ReadInt64LittleEndian(chunkHeader.Slice(4, 8));
            Require(chunkSize >= 0, "Negative CM3D2 chunk size.");
            long payloadOffset = checked(pos + ChunkHeaderSize);
            Bounds(payloadOffset, chunkSize, source.Length);

            if (chunkType == 0)
            {
                Require(offsetTable is null, "Duplicate CM3D2 offset table chunk.");
                offsetTable = Bytes(source, payloadOffset, chunkSize, context.Limits.MaxIndexBytes);
            }
            else if (chunkType == 3)
            {
                Require(nameTableRaw is null, "Duplicate CM3D2 name table chunk.");
                nameTableRaw = Bytes(source, payloadOffset, chunkSize, context.Limits.MaxIndexBytes);
            }

            pos = checked(payloadOffset + chunkSize);
        }

        if (offsetTable is null)
            throw new InvalidDataException("Missing CM3D2 offset table chunk.");
        Dictionary<ulong, string> names = nameTableRaw is null
            ? new Dictionary<ulong, string>()
            : ParseNameTable(nameTableRaw, context.Limits, context.CancellationToken);

        var items = new List<Item>();
        var scheduled = new HashSet<int> { 0 };
        var stack = new Stack<(int Offset, string Prefix, int Depth)>();
        stack.Push((0, string.Empty, 0));
        long maxDirectories = checked(Math.Max((long)context.Limits.MaxEntryCount * 2L, 1L) + 64L);
        long expandedMetadataBytes = 0;

        Span<byte> entryHeader = stackalloc byte[EntryHeaderSize];
        while (stack.Count > 0)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var (nodeOffset, prefix, depth) = stack.Pop();
            Require(depth <= MaxDirectoryDepth, "CM3D2 directory nesting exceeds limit.");
            Bounds(nodeOffset, DirHeaderSize, offsetTable.Length);

            uint nodeHeaderSize = U32(offsetTable, nodeOffset);
            uint nodeMarker = U32(offsetTable, nodeOffset + 4);
            Require(nodeHeaderSize == DirHeaderSize && nodeMarker == 0x10u, "Invalid CM3D2 directory node header.");

            ulong dirHash = BinaryPrimitives.ReadUInt64LittleEndian(offsetTable.AsSpan(nodeOffset + 8, 8));
            uint dirCount = U32(offsetTable, nodeOffset + 16);
            uint fileCount = U32(offsetTable, nodeOffset + 20);

            long tableBytes = checked(((long)dirCount + fileCount) * 16L);
            int tableStart = checked(nodeOffset + DirHeaderSize);
            Bounds(tableStart, tableBytes, offsetTable.Length);
            Size(checked(items.Count + (long)fileCount), context.Limits.MaxEntryCount);

            string currentPrefix = prefix;
            if (depth > 0)
            {
                string dirName = ResolveCleanName(names, dirHash, dirHash.ToString("x16", CultureInfo.InvariantCulture));
                long prefixChars = string.IsNullOrEmpty(prefix) ? dirName.Length : checked(prefix.Length + 1L + dirName.Length);
                ChargeMetadata(ref expandedMetadataBytes, checked(prefixChars * 2L), context.Limits.MaxMetadataBytes);
                currentPrefix = string.IsNullOrEmpty(prefix) ? dirName : $"{prefix}/{dirName}";
            }

            int cursor = tableStart;
            int childStart = cursor;
            cursor = checked(cursor + (int)((long)dirCount * 16L));

            for (uint i = 0; i < fileCount; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                ulong fileHash = BinaryPrimitives.ReadUInt64LittleEndian(offsetTable.AsSpan(cursor, 8));
                long dataRelOffset = BinaryPrimitives.ReadInt64LittleEndian(offsetTable.AsSpan(cursor + 8, 8));
                cursor += 16;

                Require(dataRelOffset >= 0, "Negative CM3D2 entry data offset.");
                long absOffset = checked(HeaderSize + dataRelOffset);
                Bounds(absOffset, EntryHeaderSize, source.Length);
                source.ReadExactlyAt(absOffset, entryHeader);

                ulong entryFlag = BinaryPrimitives.ReadUInt64LittleEndian(entryHeader[..8]);
                long compSize = U32(entryHeader, 8);
                long uncompSize = U32(entryHeader, 12);
                long dataOffset = checked(absOffset + EntryHeaderSize);
                Bounds(dataOffset, compSize, source.Length);

                string fileName = ResolveCleanName(names, fileHash, $"{fileHash:x16}.bin");
                long fullPathChars = string.IsNullOrEmpty(currentPrefix)
                    ? fileName.Length
                    : checked(currentPrefix.Length + 1L + fileName.Length);
                ChargeMetadata(ref expandedMetadataBytes, checked(fullPathChars * 2L), context.Limits.MaxMetadataBytes);
                string fullPath = string.IsNullOrEmpty(currentPrefix) ? fileName : $"{currentPrefix}/{fileName}";

                if (entryFlag == 0)
                {
                    Require(compSize == uncompSize, "Raw CM3D2 entry size mismatch.");
                    items.Add(new Item(fullPath, dataOffset, compSize, uncompSize));
                }
                else if (entryFlag == 1)
                {
                    long capturedOffset = dataOffset;
                    long capturedCompSize = compSize;
                    long capturedUncompSize = uncompSize;
                    items.Add(new Item(
                        fullPath,
                        capturedOffset,
                        capturedCompSize,
                        capturedUncompSize,
                        ctx => DecompressEntry(source, capturedOffset, capturedCompSize, capturedUncompSize, ctx.Limits),
                        new Dictionary<string, string> { ["compression"] = "zlib" }));
                }
                else
                {
                    items.Add(new Item(
                        fullPath,
                        dataOffset,
                        compSize,
                        uncompSize,
                        UnavailableReason: $"Unsupported CM3D2 entry flag {entryFlag}."));
                }
            }

            // Push in reverse order to preserve archive directory ordering.
            if (dirCount > 0)
            {
                Require(depth < MaxDirectoryDepth, "CM3D2 directory nesting exceeds limit.");
            }

            for (int i = (int)dirCount - 1; i >= 0; i--)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int entryPos = checked(childStart + i * 16);
                long childRelOffset = BinaryPrimitives.ReadInt64LittleEndian(offsetTable.AsSpan(entryPos + 8, 8));
                long childOffset = checked(nodeOffset + childRelOffset);
                Require(childOffset >= 0 && childOffset != nodeOffset && childOffset <= offsetTable.Length - DirHeaderSize,
                    "Invalid CM3D2 child directory offset.");
                Size(scheduled.Count + 1L, maxDirectories);
                Require(scheduled.Add((int)childOffset), "Cyclic or duplicate CM3D2 directory offset.");
                stack.Push(((int)childOffset, currentPrefix, depth + 1));
            }
        }

        return items;
    }

    private static byte[] DecompressEntry(
        IBinarySource source,
        long offset,
        long compSize,
        long uncompSize,
        ResourceLimits limits)
    {
        int expected = Size(uncompSize, limits.MaxExtractionBytes);
        Size(checked(compSize + expected), limits.MaxMemoryCacheBytes);
        byte[] packed = Bytes(source, offset, compSize, limits.MaxMemoryCacheBytes);
        return Inflate(packed, expected, limits.MaxExtractionBytes);
    }

    private static void ChargeMetadata(ref long used, long bytes, long limit)
    {
        long next = checked(used + bytes);
        if (next > limit)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Metadata size {next} exceeds the configured limit {limit}.");
        used = next;
    }

    private static Dictionary<ulong, string> ParseNameTable(
        byte[] raw,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        Require(raw.Length >= 16, "Truncated CM3D2 name table header.");
        ulong flag = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(0, 8));
        long uncompSize = U32(raw, 8);
        long compSize = U32(raw, 12);
        Bounds(16, compSize, raw.Length);

        byte[] data;
        if (flag == 0)
        {
            Require(compSize == uncompSize, "Raw CM3D2 name table size mismatch.");
            data = raw.AsSpan(16, (int)compSize).ToArray();
        }
        else if (flag == 1)
        {
            data = Inflate(raw.AsSpan(16, (int)compSize).ToArray(), uncompSize, limits.MaxIndexBytes);
        }
        else
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported CM3D2 name table flag {flag}.");
        }

        var names = new Dictionary<ulong, string>();
        long metadataBytes = 0;
        int pos = 0;
        while (pos < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 12, data.Length);
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(pos, 8));
            uint charCount = U32(data, pos + 8);
            long byteCount = checked((long)charCount * 2L);
            Bounds(pos + 12, byteCount, data.Length);
            ChargeMetadata(ref metadataBytes, byteCount, limits.MaxMetadataBytes);
            string value = Wide.GetString(data.AsSpan(pos + 12, (int)byteCount));
            names[hash] = value;
            pos = checked(pos + 12 + (int)byteCount);
        }

        return names;
    }

    private static string ResolveCleanName(Dictionary<ulong, string> names, ulong hash, string fallback)
    {
        if (!names.TryGetValue(hash, out string? value) || string.IsNullOrWhiteSpace(value))
            return fallback;

        string cleaned = value.Replace('\\', '/').Trim('/');
        Require(!string.IsNullOrWhiteSpace(cleaned) && !cleaned.Any(char.IsControl), "Invalid CM3D2 entry name.");
        return cleaned;
    }
}

public sealed class Gx4PackageArchiveFormat()
    : ClassicArchive("archive.gx4.package", "GX4 / Giga Package", "GX4 / Giga", ".dat")
{
    private const int MinNrbfSize = 40;
    private const int MaxProbePrefix = 512;

    private static ReadOnlySpan<byte> NrbfStreamHeader =>
    [
        0x00, 0x01, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF,
        0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < 4 + NrbfStreamHeader.Length || source.Length < 4 + MinNrbfSize)
            return false;

        Span<byte> sizeBuf = stackalloc byte[4];
        source.ReadExactlyAt(0, sizeBuf);
        long headerSize = U32(sizeBuf, 0);
        if (headerSize < MinNrbfSize || headerSize > source.Length - 4)
            return false;

        int probeLen = (int)Math.Min(headerSize, Math.Min(limits.MaxProbeBytes - 4, MaxProbePrefix));
        if (probeLen < NrbfStreamHeader.Length)
            return false;

        Span<byte> prefix = stackalloc byte[probeLen];
        source.ReadExactlyAt(4, prefix);
        if (!prefix[..NrbfStreamHeader.Length].SequenceEqual(NrbfStreamHeader))
            return false;

        return prefix.IndexOf("GX4.PackageFile"u8) >= 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        byte[] sizeBuf = Bytes(source, 0, 4, context.Limits.MaxMetadataBytes);
        long headerSize = U32(sizeBuf, 0);
        Require(headerSize >= MinNrbfSize, "Invalid GX4 header size.");
        Bounds(4, headerSize, source.Length);

        long maxHeader = Math.Min(context.Limits.MaxMetadataBytes, context.Limits.MaxIndexBytes);
        byte[] nrbf = Bytes(source, 4, headerSize, maxHeader);
        long dataBase = checked(4L + headerSize);

        var reader = new Gx4NrbfReader(nrbf, context.Limits.MaxEntryCount, context.Limits.MaxMetadataBytes, context.CancellationToken);
        List<Gx4Entry> entries = reader.ReadEntries();

        var items = new List<Item>(entries.Count);
        foreach (Gx4Entry entry in entries)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(entry.Offset >= 0 && entry.Length >= 0, "Negative GX4 entry range.");
            long absOffset = checked(dataBase + entry.Offset);
            Bounds(absOffset, entry.Length, source.Length);
            items.Add(new Item(entry.FileName, absOffset, entry.Length, entry.Length, UnavailableReason: entry.UnavailableReason));
        }

        return items;
    }

    private readonly record struct Gx4Entry(string FileName, long Offset, long Length, string? UnavailableReason);
    private readonly record struct ValidatedGx4Name(string Name, string? UnavailableReason);

    // Minimal, strictly bounded, non-executing NRBF parser solely for GX4.PackageFile PFHeaders/PFHeader metadata.
    private sealed class Gx4NrbfReader(byte[] data, int maxEntryCount, long maxMetadataBytes, CancellationToken cancellationToken)
    {
        private const int MaxDepth = 16;
        private const int MaxMembers = 16;
        private const string ExpectedTypePrefix = "GX4.PackageFile";

        private readonly Dictionary<int, object> _objects = [];
        private readonly Dictionary<int, ClassMeta> _classMeta = [];
        private readonly long _maxRecords = checked((long)Math.Max(maxEntryCount, 0) * 6L + 4096L);
        private readonly long _maxObjects = checked((long)Math.Max(maxEntryCount, 0) * 4L + 1024L);

        private int _pos;
        private int _rootId;
        private bool _ended;
        private long _recordCount;
        private long _arrayItemCount;

        private sealed record ClassMeta(
            int Id,
            string Name,
            string[] MemberNames,
            byte[] BinaryTypes,
            byte?[] PrimitiveTypes);

        private sealed record NrbfObject(string TypeName, Dictionary<string, object?> Members);
        private sealed record NrbfRef(int Id);

        public List<Gx4Entry> ReadEntries()
        {
            Require(data.Length > 0 && data[0] == 0, "Missing NRBF stream header.");
            while (!_ended && _pos < data.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadRecord(0, allowNullRun: false);
            }

            Require(_ended, "Missing NRBF MessageEnd record.");
            Require(_pos == data.Length, "Unexpected trailing data after NRBF MessageEnd.");
            if (!_objects.TryGetValue(_rootId, out object? rootObj) || rootObj is not NrbfObject root)
                throw new InvalidDataException("GX4 NRBF root object not found.");
            Require(root.TypeName.StartsWith($"{ExpectedTypePrefix}`1+PFHeaders", StringComparison.Ordinal)
                    || root.TypeName.StartsWith($"{ExpectedTypePrefix}+PFHeaders", StringComparison.Ordinal),
                "Unexpected GX4 root class.");
            if (!root.Members.TryGetValue("headers", out object? headersValue))
                throw new InvalidDataException("GX4 root object is missing 'headers'.");

            object? resolvedHeaders = DereferenceOnce(headersValue);
            if (resolvedHeaders is not object?[] headerArray)
                throw new InvalidDataException("GX4 'headers' field is not an array.");

            var validatedByRefId = new Dictionary<int, ValidatedGx4Name>();
            long expandedMetadataBytes = 0;
            var result = new List<Gx4Entry>(headerArray.Length);
            foreach (object? element in headerArray)
            {
                cancellationToken.ThrowIfCancellationRequested();
                object? resolved = DereferenceOnce(element);
                if (resolved is not NrbfObject obj)
                    throw new InvalidDataException("GX4 header array entry is not an object.");
                Require(obj.TypeName.StartsWith($"{ExpectedTypePrefix}`1+PFHeader", StringComparison.Ordinal)
                        || obj.TypeName.StartsWith($"{ExpectedTypePrefix}+PFHeader", StringComparison.Ordinal),
                    "Unexpected GX4 header element class.");

                if (!obj.Members.TryGetValue("FileName", out object? rawName)
                    || !obj.Members.TryGetValue("readStartBytePos", out object? rawOffset)
                    || !obj.Members.TryGetValue("ByteLength", out object? rawLength))
                {
                    throw new InvalidDataException("GX4 PFHeader is missing required fields.");
                }

                ValidatedGx4Name validated;
                if (rawName is NrbfRef nameRef)
                {
                    if (!validatedByRefId.TryGetValue(nameRef.Id, out validated))
                    {
                        object? nameObj = DereferenceOnce(rawName);
                        if (nameObj is not string fileName)
                            throw new InvalidDataException("GX4 PFHeader.FileName is not a string.");
                        validated = ValidateGx4Name(fileName);
                        validatedByRefId[nameRef.Id] = validated;
                    }
                }
                else if (rawName is string inlineName)
                {
                    validated = ValidateGx4Name(inlineName);
                }
                else
                {
                    throw new InvalidDataException("GX4 PFHeader.FileName is not a string.");
                }

                long nextMetadata = checked(expandedMetadataBytes + validated.Name.Length * 2L);
                if (nextMetadata > maxMetadataBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                        $"Metadata size {nextMetadata} exceeds the configured limit {maxMetadataBytes}.");
                expandedMetadataBytes = nextMetadata;

                long offset = ConvertToInt64(rawOffset, "readStartBytePos");
                long length = ConvertToInt64(rawLength, "ByteLength");
                result.Add(new Gx4Entry(validated.Name, offset, length, validated.UnavailableReason));
            }

            return result;
        }

        private static ValidatedGx4Name ValidateGx4Name(string fileName)
        {
            Require(!string.IsNullOrWhiteSpace(fileName) && !fileName.Any(char.IsControl),
                "Invalid GX4 entry file name.");
            string? unavailableReason = IsUnsafeEntryPath(fileName)
                ? "Unsafe GX4 entry path (traversal, rooted, or colon path) is quarantined."
                : null;
            return new ValidatedGx4Name(fileName, unavailableReason);
        }

        private static bool IsUnsafeEntryPath(string path)
        {
            if (Path.IsPathRooted(path) || path.Contains(':'))
                return true;

            string normalized = path.Replace('\\', '/');
            if (normalized.StartsWith('/'))
                return true;

            foreach (string segment in normalized.Split('/'))
            {
                if (segment == "..")
                    return true;
            }

            return false;
        }

        private object? DereferenceOnce(object? value)
        {
            if (value is not NrbfRef reference)
                return value;

            Require(_objects.TryGetValue(reference.Id, out object? target), "Unresolved NRBF object reference.");
            Require(target is not NrbfRef, "Chained or cyclic NRBF object reference.");
            return target;
        }

        private static long ConvertToInt64(object? value, string field) => value switch
        {
            long v => v,
            int v => v,
            uint v => v,
            ulong v when v <= long.MaxValue => (long)v,
            _ => throw new InvalidDataException($"GX4 PFHeader.{field} is not an integer.")
        };

        private object? ReadRecord(int depth, bool allowNullRun)
        {
            Require(depth <= MaxDepth, "NRBF nesting depth exceeded.");
            Require(++_recordCount <= _maxRecords, "NRBF record count limit exceeded.");

            byte recordType = ReadByte();
            switch (recordType)
            {
                case 0: // SerializedStreamHeader
                {
                    Require(_pos == 1 && _rootId == 0, "Unexpected NRBF stream header position.");
                    _rootId = ReadInt32();
                    _ = ReadInt32(); // headerId
                    int major = ReadInt32();
                    int minor = ReadInt32();
                    Require(major == 1 && minor == 0, "Unsupported NRBF version.");
                    return null;
                }
                case 1: // ClassWithId
                {
                    int id = ReadInt32();
                    int metaId = ReadInt32();
                    if (!_classMeta.TryGetValue(metaId, out ClassMeta? meta))
                        throw new InvalidDataException("Unknown NRBF class metadata id.");
                    return ReadClassMembers(id, meta, depth + 1);
                }
                case 4: // SystemClassWithMembersAndTypes
                case 5: // ClassWithMembersAndTypes
                {
                    int id = ReadInt32();
                    string className = ReadString();
                    Require(className.StartsWith(ExpectedTypePrefix, StringComparison.Ordinal),
                        "Disallowed NRBF class type.");
                    int memberCount = ReadInt32();
                    Require(memberCount >= 0 && memberCount <= MaxMembers, "Invalid NRBF member count.");
                    var memberNames = new string[memberCount];
                    for (int i = 0; i < memberCount; i++)
                        memberNames[i] = ReadString();

                    var binaryTypes = new byte[memberCount];
                    for (int i = 0; i < memberCount; i++)
                        binaryTypes[i] = ReadByte();

                    var primTypes = new byte?[memberCount];
                    for (int i = 0; i < memberCount; i++)
                    {
                        switch (binaryTypes[i])
                        {
                            case 0: // Primitive
                            {
                                byte pt = ReadByte();
                                Require(pt is 8 or 9 or 15 or 16, "Disallowed NRBF primitive type.");
                                primTypes[i] = pt;
                                break;
                            }
                            case 1: // String
                                break;
                            case 3: // SystemClass
                            {
                                string typeName = ReadString();
                                Require(typeName.StartsWith(ExpectedTypePrefix, StringComparison.Ordinal),
                                    "Disallowed NRBF member class type.");
                                break;
                            }
                            case 4: // Class
                            {
                                string typeName = ReadString();
                                _ = ReadInt32(); // libraryId
                                Require(typeName.StartsWith(ExpectedTypePrefix, StringComparison.Ordinal),
                                    "Disallowed NRBF member class type.");
                                break;
                            }
                            default:
                                throw new InvalidDataException($"Unsupported NRBF member type {binaryTypes[i]}.");
                        }
                    }

                    if (recordType == 5)
                        _ = ReadInt32(); // libraryId

                    var meta = new ClassMeta(id, className, memberNames, binaryTypes, primTypes);
                    Require(_classMeta.TryAdd(id, meta), "Duplicate NRBF class metadata id.");
                    return ReadClassMembers(id, meta, depth + 1);
                }
                case 6: // BinaryObjectString
                {
                    int id = ReadInt32();
                    string value = ReadString();
                    RegisterObject(id, value);
                    return value;
                }
                case 7: // BinaryArray
                {
                    int id = ReadInt32();
                    byte arrayType = ReadByte();
                    Require(arrayType == 0, "Unsupported NRBF array kind.");
                    int rank = ReadInt32();
                    Require(rank == 1, "Unsupported NRBF array rank.");
                    int length = ReadInt32();
                    Size(length, maxEntryCount);
                    _arrayItemCount = checked(_arrayItemCount + length);
                    Size(_arrayItemCount, maxEntryCount);

                    byte elemType = ReadByte();
                    Require(elemType is 3 or 4, "Unsupported NRBF array element type.");
                    string elemTypeName = ReadString();
                    Require(elemTypeName.StartsWith(ExpectedTypePrefix, StringComparison.Ordinal),
                        "Disallowed NRBF array element class.");
                    if (elemType == 4)
                        _ = ReadInt32(); // libraryId

                    Require(length <= data.Length - _pos, "NRBF array length exceeds remaining bytes.");
                    var items = new object?[length];
                    int index = 0;
                    while (index < length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        byte nextTag = PeekByte();
                        if (nextTag is 13 or 14)
                        {
                            _ = ReadByte();
                            int nulls = nextTag == 13 ? ReadByte() : ReadInt32();
                            Require(nulls > 0 && nulls <= length - index, "Invalid NRBF null run length.");
                            index += nulls;
                        }
                        else
                        {
                            items[index++] = ReadRecord(depth + 1, allowNullRun: true);
                        }
                    }

                    RegisterObject(id, items);
                    return items;
                }
                case 9: // MemberReference
                    return new NrbfRef(ReadInt32());
                case 10: // ObjectNull
                    return null;
                case 11: // MessageEnd
                    Require(depth == 0, "Unexpected NRBF MessageEnd inside nested record.");
                    _ended = true;
                    return null;
                case 12: // BinaryLibrary
                    _ = ReadInt32(); // libraryId
                    _ = ReadString(); // libraryName (metadata only; never loaded)
                    return null;
                default:
                    throw new InvalidDataException(allowNullRun && recordType is 13 or 14
                        ? "Unexpected NRBF null run."
                        : $"Unsupported NRBF record type {recordType}.");
            }
        }

        private NrbfObject ReadClassMembers(int id, ClassMeta meta, int depth)
        {
            var members = new Dictionary<string, object?>(meta.MemberNames.Length, StringComparer.Ordinal);
            for (int i = 0; i < meta.MemberNames.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                object? value = meta.BinaryTypes[i] switch
                {
                    0 => ReadPrimitive(meta.PrimitiveTypes[i]!.Value),
                    _ => ReadRecord(depth, allowNullRun: false)
                };
                members[meta.MemberNames[i]] = value;
            }

            var obj = new NrbfObject(meta.Name, members);
            RegisterObject(id, obj);
            return obj;
        }

        private void RegisterObject(int id, object value)
        {
            Require(id != 0, "Invalid NRBF object id.");
            Require(_objects.Count < _maxObjects, "NRBF object count limit exceeded.");
            Require(_objects.TryAdd(id, value), "Duplicate NRBF object id.");
        }

        private object ReadPrimitive(byte primitiveType) => primitiveType switch
        {
            8 => ReadInt32(),
            9 => ReadInt64(),
            15 => ReadUInt32(),
            16 => ReadUInt64(),
            _ => throw new InvalidDataException($"Unsupported NRBF primitive type {primitiveType}.")
        };

        private byte PeekByte()
        {
            Require(_pos < data.Length, "Unexpected end of NRBF stream.");
            return data[_pos];
        }

        private byte ReadByte()
        {
            Require(_pos < data.Length, "Unexpected end of NRBF stream.");
            return data[_pos++];
        }

        private int ReadInt32()
        {
            Require(4 <= data.Length - _pos, "Unexpected end of NRBF Int32.");
            int value = I32(data, _pos);
            _pos += 4;
            return value;
        }

        private uint ReadUInt32()
        {
            Require(4 <= data.Length - _pos, "Unexpected end of NRBF UInt32.");
            uint value = U32(data, _pos);
            _pos += 4;
            return value;
        }

        private long ReadInt64()
        {
            Require(8 <= data.Length - _pos, "Unexpected end of NRBF Int64.");
            long value = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(_pos, 8));
            _pos += 8;
            return value;
        }

        private ulong ReadUInt64()
        {
            Require(8 <= data.Length - _pos, "Unexpected end of NRBF UInt64.");
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(_pos, 8));
            _pos += 8;
            return value;
        }

        private string ReadString()
        {
            int length = 0;
            int shift = 0;
            while (true)
            {
                Require(shift <= 28, "Invalid NRBF 7-bit string length.");
                byte b = ReadByte();
                if (shift == 28 && (b & 0xF8) != 0)
                    throw new InvalidDataException("NRBF string length overflow.");
                length |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    break;
                shift += 7;
            }

            Require(length >= 0 && length <= data.Length - _pos, "NRBF string extends past header.");
            string value = Utf8.GetString(data.AsSpan(_pos, length));
            _pos += length;
            return value;
        }
    }
}
