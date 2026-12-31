namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room reader for external Enigma Virtual Box (<c>EVB\0</c>) container files
/// (<c>.pck</c>, <c>.chs</c>, <c>.yks</c>, <c>.cpk</c>).
/// Implements the public external EVB container layout (MIT <c>evbunpack</c> specification):
/// 0x40-byte header, main node, UTF-16LE recursive directory/file node tree, and raw file payload region.
/// </summary>
public sealed class EvbArchiveFormat()
    : ClassicArchive("archive.evb.container", "Enigma Virtual Box Container", "Enigma Virtual Box", ".pck", ".chs", ".yks", ".cpk")
{
    private const int HeaderSize = 0x40;
    private const int MainNodePrefixSize = 19; // uint32 mainSize + 15 header bytes before named nodes
    private const int MainSizeAdjustment = 15; // mainSize counts bytes starting after the 4-byte size field
    private const int NamedNodeHeaderSize = 12;
    private const int FolderTrailerSize = 29; // 1 byte pad + 3x8 timestamps + 4 bytes attributes
    private const int FileTrailerSize = 57;   // 2B flags + 8B orig + 24B timestamps + 4B attrs + 3B + 8B relOff + 8B stored
    private const int InterleavedNodeHeaderSize = 16;
    private const int InterleavedFolderTrailerSize = 29;
    private const int InterleavedFileTrailerSize = 49;
    private const int MaxTreeDepth = 64;
    private const int MaxNameChars = 1024;
    private const byte NodeTypeFile = 2;
    private const byte NodeTypeFolder = 3;
    private const string DefaultFolderPrefix = "%DEFAULT FOLDER%";

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("EVB\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderSize + MainNodePrefixSize || !Magic(s, "EVB\0"u8))
        {
            return false;
        }

        if (s.ReadUInt32LE(4) != HeaderSize ||
            s.ReadUInt32LE(0x10) != 1 ||
            s.ReadUInt64LE(0x18) != HeaderSize)
        {
            return false;
        }

        uint mainSize = s.ReadUInt32LE(HeaderSize);
        if (mainSize < MainSizeAdjustment || mainSize > limits.MaxIndexBytes)
        {
            return false;
        }

        long dataStart = HeaderSize + 4L + mainSize;
        return dataStart <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint mainSize = s.ReadUInt32LE(HeaderSize);
        int treeLength = Size((long)mainSize - MainSizeAdjustment, c.Limits.MaxIndexBytes);
        long treeOffset = HeaderSize + MainNodePrefixSize;
        long dataStart = checked(HeaderSize + 4L + mainSize);
        if (LooksLikeInterleavedRoot(s, treeOffset, c.Limits))
        {
            return IndexInterleaved(s, c);
        }
        Bounds(treeOffset, treeLength, s.Length);

        byte[] tree = Bytes(s, treeOffset, treeLength, c.Limits.MaxIndexBytes);
        int rootObjects = checked((int)s.ReadUInt32LE(HeaderSize + 12));
        long maxTotalNodes = checked(Math.Max((long)c.Limits.MaxEntryCount * 2L, c.Limits.MaxEntryCount + 1024L));

        int pos = 0;
        long nodeCount = 0;
        long metadataBytes = 0;
        var items = new List<Item>();

        for (int i = 0; i < rootObjects; i++)
        {
            ParseNode(s, tree, ref pos, s.Length, dataStart, parentPath: string.Empty, depth: 0,
                ref nodeCount, maxTotalNodes, ref metadataBytes, items, c);
        }

        Require(pos == tree.Length, "Trailing unparsed bytes in EVB node tree.");
        return items;
    }

    private static bool LooksLikeInterleavedRoot(IBinarySource source, long offset, ResourceLimits limits)
    {
        if (offset < 0 || offset + InterleavedNodeHeaderSize > source.Length) return false;
        uint nodeSize = source.ReadUInt32LE(offset);
        if (nodeSize < InterleavedNodeHeaderSize + 2 ||
            nodeSize > Math.Min(limits.MaxIndexBytes, 4096))
        {
            return false;
        }

        long nameOffset = offset + InterleavedNodeHeaderSize;
        int available = (int)Math.Min(
            (long)MaxNameChars * 2 + 2,
            source.Length - nameOffset);
        if (available < 4) return false;
        byte[] nameBytes = source.ReadBytesAt(nameOffset, available);
        for (int p = 0; p + 1 < nameBytes.Length; p += 2)
        {
            if (nameBytes[p] != 0 || nameBytes[p + 1] != 0) continue;
            if (p == 0 || p + 3 >= nameBytes.Length) return false;
            byte nodeType = nameBytes[p + 2];
            return nodeType is NodeTypeFile or NodeTypeFolder;
        }
        return false;
    }

    private static IEnumerable<Item> IndexInterleaved(IBinarySource source, OperationContext context)
    {
        long rootObjects = source.ReadUInt32LE(HeaderSize + 12);
        Require(rootObjects > 0 && rootObjects <= context.Limits.MaxEntryCount);
        long maxTotalNodes = checked(Math.Max(
            (long)context.Limits.MaxEntryCount * 2L,
            context.Limits.MaxEntryCount + 1024L));
        long pos = HeaderSize + MainNodePrefixSize;
        long nodeCount = 0;
        long metadataBytes = 0;
        var items = new List<Item>();
        for (long i = 0; i < rootObjects; i++)
        {
            ParseInterleavedNode(
                source,
                ref pos,
                parentPath: string.Empty,
                depth: 0,
                ref nodeCount,
                maxTotalNodes,
                ref metadataBytes,
                items,
                context);
        }
        return items;
    }

    private static void ParseInterleavedNode(
        IBinarySource source,
        ref long pos,
        string parentPath,
        int depth,
        ref long nodeCount,
        long maxTotalNodes,
        ref long metadataBytes,
        List<Item> items,
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        Require(depth <= MaxTreeDepth, "EVB directory nesting exceeds maximum depth.");
        nodeCount = checked(nodeCount + 1);
        Size(nodeCount, maxTotalNodes);

        Bounds(pos, InterleavedNodeHeaderSize, source.Length);
        long nodeStart = pos;
        uint nodeSize = source.ReadUInt32LE(nodeStart);
        uint childCount = source.ReadUInt32LE(nodeStart + 12);
        Size(childCount, context.Limits.MaxEntryCount);
        Require(nodeSize >= InterleavedNodeHeaderSize + 2);
        pos += InterleavedNodeHeaderSize;

        string nodeName = ReadSourceUtf16Z(source, ref pos);
        Bounds(pos, 1, source.Length);
        byte nodeType = source.ReadUInt8(pos);
        pos++;

        if (nodeType == NodeTypeFolder)
        {
            Bounds(pos, InterleavedFolderTrailerSize, source.Length);
            pos += InterleavedFolderTrailerSize;

            string folderPath = CombinePath(
                parentPath,
                nodeName,
                isRootVirtualFolder: depth == 0,
                ref metadataBytes,
                context.Limits);
            for (uint i = 0; i < childCount; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                ParseInterleavedNode(
                    source,
                    ref pos,
                    folderPath,
                    depth + 1,
                    ref nodeCount,
                    maxTotalNodes,
                    ref metadataBytes,
                    items,
                    context);
            }
        }
        else if (nodeType == NodeTypeFile)
        {
            Bounds(pos, InterleavedFileTrailerSize, source.Length);
            uint originalSize = source.ReadUInt32LE(pos + 2);
            uint storedSize = source.ReadUInt32LE(pos + 41);
            pos += InterleavedFileTrailerSize;

            long dataOffset = pos;
            Bounds(dataOffset, storedSize, source.Length);
            long expectedEnd = checked(nodeStart + (long)nodeSize + 4L);
            Require(dataOffset == expectedEnd, "EVB file payload does not follow its node.");

            string filePath = CombinePath(
                parentPath,
                nodeName,
                isRootVirtualFolder: false,
                ref metadataBytes,
                context.Limits);
            Require(filePath.Length > 0, "EVB file entry has an empty normalized path.");
            Size(items.Count + 1L, context.Limits.MaxEntryCount);

            string? unavailable = null;
            Func<OperationContext, byte[]>? decode = null;
            if (storedSize != originalSize)
            {
                if (TryParseChunkTable(source, dataOffset, storedSize, out long[] chunkSizes, out string? chunkError)
                    && originalSize <= int.MaxValue)
                {
                    decode = ctx => DecompressCompressedEntry(
                        source, dataOffset, storedSize, (int)originalSize, chunkSizes, ctx);
                }
                else
                {
                    unavailable = chunkError ?? "Compressed EVB entry exceeds the in-memory decode limit.";
                }
            }
            items.Add(new Item(
                filePath,
                dataOffset,
                storedSize,
                originalSize,
                Decode: decode,
                UnavailableReason: unavailable));

            pos = checked(dataOffset + storedSize);
        }
        else
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                $"Unsupported EVB node type {nodeType}.");
        }
    }

    private static string ReadSourceUtf16Z(IBinarySource source, ref long pos)
    {
        var text = new StringBuilder();
        while (pos + 1 < source.Length)
        {
            char value = (char)source.ReadUInt16LE(pos);
            pos += 2;
            if (value == '\0')
            {
                Require(text.Length > 0, "EVB node name is empty.");
                return text.ToString();
            }
            Require(!char.IsControl(value), "EVB node name contains control characters.");
            text.Append(value);
            Require(text.Length <= MaxNameChars, "EVB node name exceeds maximum length.");
        }
        throw new InvalidDataException("Unterminated UTF-16LE EVB node name.");
    }

    private static void ParseNode(
        IBinarySource source,
        byte[] tree,
        ref int pos,
        long archiveLength,
        long dataStart,
        string parentPath,
        int depth,
        ref long nodeCount,
        long maxTotalNodes,
        ref long metadataBytes,
        List<Item> items,
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        Require(depth <= MaxTreeDepth, "EVB directory nesting exceeds maximum depth.");
        nodeCount = checked(nodeCount + 1);
        Size(nodeCount, maxTotalNodes);

        Bounds(pos, NamedNodeHeaderSize, tree.Length);
        uint childCount = U32(tree, pos + 8);
        pos += NamedNodeHeaderSize;

        string nodeName = ReadUtf16Z(tree, ref pos);
        Require(pos < tree.Length, "Unexpected EOF reading EVB node type.");
        byte nodeType = tree[pos++];

        if (nodeType == NodeTypeFolder)
        {
            Bounds(pos, FolderTrailerSize, tree.Length);
            pos += FolderTrailerSize;

            string folderPath = CombinePath(parentPath, nodeName, isRootVirtualFolder: depth == 0, ref metadataBytes, context.Limits);
            for (uint i = 0; i < childCount; i++)
            {
                ParseNode(source, tree, ref pos, archiveLength, dataStart, folderPath, depth + 1,
                    ref nodeCount, maxTotalNodes, ref metadataBytes, items, context);
            }
        }
        else if (nodeType == NodeTypeFile)
        {
            Bounds(pos, FileTrailerSize, tree.Length);
            ulong originalSizeU = BinaryPrimitives.ReadUInt64LittleEndian(tree.AsSpan(pos + 2, 8));
            ulong relOffsetU = BinaryPrimitives.ReadUInt64LittleEndian(tree.AsSpan(pos + 41, 8));
            ulong storedSizeU = BinaryPrimitives.ReadUInt64LittleEndian(tree.AsSpan(pos + 49, 8));
            pos += FileTrailerSize;

            Require(originalSizeU <= long.MaxValue && relOffsetU <= long.MaxValue && storedSizeU <= long.MaxValue,
                "EVB file size or offset exceeds Int64 range.");

            long originalSize = (long)originalSizeU;
            long relOffset = (long)relOffsetU;
            long storedSize = (long)storedSizeU;
            long absOffset = checked(dataStart + relOffset);
            Bounds(absOffset, storedSize, archiveLength);

            string filePath = CombinePath(parentPath, nodeName, isRootVirtualFolder: false, ref metadataBytes, context.Limits);
            Require(filePath.Length > 0, "EVB file entry has an empty normalized path.");
            Size(items.Count + 1L, context.Limits.MaxEntryCount);

            string? unavailable = null;
            Func<OperationContext, byte[]>? decode = null;
            if (storedSize != originalSize)
            {
                if (TryParseChunkTable(source, absOffset, storedSize, out long[] chunkSizes, out string? chunkError)
                    && originalSize <= int.MaxValue)
                {
                    decode = ctx => DecompressCompressedEntry(
                        source, absOffset, storedSize, (int)originalSize, chunkSizes, ctx);
                }
                else
                {
                    unavailable = chunkError ?? "Compressed EVB entry exceeds the in-memory decode limit.";
                }
            }
            items.Add(new Item(
                filePath,
                absOffset,
                storedSize,
                originalSize,
                Decode: decode,
                UnavailableReason: unavailable));
        }
        else
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported EVB node type {nodeType}.");
        }
    }

    private static string ReadUtf16Z(byte[] buffer, ref int pos)
    {
        int start = pos;
        int chars = 0;
        while (pos + 1 < buffer.Length)
        {
            if (buffer[pos] == 0 && buffer[pos + 1] == 0)
            {
                string text = Wide.GetString(buffer, start, pos - start);
                pos += 2;
                Require(text.Length > 0, "EVB node name is empty.");
                foreach (char ch in text)
                {
                    Require(!char.IsControl(ch), "EVB node name contains control characters.");
                }

                return text;
            }

            pos += 2;
            chars++;
            Require(chars <= MaxNameChars, "EVB node name exceeds maximum length.");
        }

        throw new InvalidDataException("Unterminated UTF-16LE EVB node name.");
    }

    private static string CombinePath(
        string parentPath,
        string nodeName,
        bool isRootVirtualFolder,
        ref long metadataBytes,
        ResourceLimits limits)
    {
        if (isRootVirtualFolder && string.Equals(nodeName, DefaultFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        string cleaned = nodeName.Replace('\\', '/').Trim('/');
        Require(cleaned.Length > 0, "EVB path segment is empty.");
        Require(cleaned.Length <= MaxNameChars, "EVB path segment exceeds maximum length.");
        Require(!cleaned.Contains('/') && cleaned != "." && cleaned != "..",
            "EVB path segment contains invalid traversal or separator characters.");
        Require(!Path.IsPathRooted(cleaned) && !cleaned.Contains(':'),
            "EVB path segment must be relative.");

        long expandedChars = parentPath.Length == 0 ? cleaned.Length : checked(parentPath.Length + 1L + cleaned.Length);
        ChargeMetadata(ref metadataBytes, checked(expandedChars * 2L), limits.MaxMetadataBytes);
        return parentPath.Length == 0 ? cleaned : $"{parentPath}/{cleaned}";
    }

    private static void ChargeMetadata(ref long used, long bytes, long limit)
    {
        long next = checked(used + bytes);
        if (next > limit)
        {
            throw new FormatFailure(
                DiagnosticCode.ResourceLimitExceeded,
                $"Metadata size {next} exceeds the configured limit {limit}.");
        }

        used = next;
    }

    private static bool TryParseChunkTable(
        IBinarySource source,
        long offset,
        long storedSize,
        out long[] chunkSizes,
        out string? error)
    {
        chunkSizes = [];
        error = null;
        if (storedSize < 12 || offset < 0 || offset + storedSize > source.Length)
        {
            error = "Compressed EVB entry chunk table is out of bounds.";
            return false;
        }

        uint blockSize = source.ReadUInt32LE(offset);
        if (blockSize < 12 || blockSize > storedSize || blockSize % 12 != 0)
        {
            error = "Unsupported EVB compression chunk table layout.";
            return false;
        }

        long count = blockSize / 12;
        if (count <= 0 || count > 1_000_000)
        {
            error = "EVB compression chunk count is out of range.";
            return false;
        }

        var sizes = new long[count];
        long dataBytes = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            uint compressed = source.ReadUInt32LE(offset + 8 + 12L * i);
            if (compressed == 0)
            {
                error = "EVB compressed chunk has zero length.";
                return false;
            }

            sizes[i] = compressed;
            dataBytes = checked(dataBytes + compressed);
        }

        if (dataBytes != storedSize - blockSize)
        {
            error = "EVB compressed chunk sizes do not match the stored entry size.";
            return false;
        }

        chunkSizes = sizes;
        return true;
    }

    private static byte[] DecompressCompressedEntry(
        IBinarySource source,
        long offset,
        long storedSize,
        int originalSize,
        long[] chunkSizes,
        OperationContext context)
    {
        uint blockSize = source.ReadUInt32LE(offset);
        byte[] output = new byte[originalSize];
        int outputPos = 0;
        long dataPos = offset + blockSize;
        long dataEnd = offset + storedSize;
        const int ChunkOutputSize = 65536;

        for (int i = 0; i < chunkSizes.Length; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            long compressedSize = chunkSizes[i];
            if (compressedSize <= 0 || compressedSize > int.MaxValue || dataPos + compressedSize > dataEnd)
                throw new FormatFailure(DiagnosticCode.MalformedData, "EVB compressed chunk exceeds the stored entry.");

            byte[] chunk = source.ReadBytesAt(dataPos, (int)compressedSize);
            dataPos += compressedSize;

            int remaining = originalSize - outputPos;
            int expectedSize = i == chunkSizes.Length - 1 ? remaining : Math.Min(ChunkOutputSize, remaining);
            if (expectedSize <= 0)
                throw new FormatFailure(DiagnosticCode.MalformedData, "EVB compressed entry expands beyond its declared size.");

            byte[] decoded = APLibDecompressor.Decompress(chunk, expectedSize);
            Buffer.BlockCopy(decoded, 0, output, outputPos, decoded.Length);
            outputPos += decoded.Length;
        }

        if (outputPos != originalSize)
        {
            throw new FormatFailure(
                DiagnosticCode.MalformedData,
                $"EVB compressed entry decoded {outputPos} bytes, expected {originalSize}.");
        }

        return output;
    }
}
