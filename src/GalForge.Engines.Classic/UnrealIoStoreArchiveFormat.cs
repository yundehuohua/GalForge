using System.Globalization;
using System.IO.Compression;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room reader for public, unencrypted Unreal Engine IoStore containers (.utoc + .ucas / _sN.ucas),
/// covering TOC versions v1–v8 (v1 unindexed; v2–v8 with real FIoDirectoryIndexResource path mapping,
/// unencrypted Signed containers with signature-table layout validation, cross-block chunk slicing,
/// partitioned .ucas files, and raw / zlib / gzip / LZ4 / Zstd / pure-managed MIT Oodle Kraken decompression).
/// Encrypted and on-demand containers are explicitly rejected without key prompting or decryption.
/// </summary>
public sealed class UnrealIoStoreArchiveFormat()
    : ClassicFormat("archive.unreal.iostore", "Unreal IoStore", "Unreal", ".utoc"), IArchiveFormat
{
    private const int TocHeaderSize = 144;
    private const int TocCompressedBlockEntrySize = 12;
    private const int TocCompressionMethodNameLength = 32;
    private const int ChunkIdSize = 12;
    private const int OffsetAndLengthSize = 10;
    private const int LegacyChunkHashSize = 32;
    private const int IoHashSize = 20;
    private const int DirectoryEntrySize = 16;
    private const int FileEntrySize = 12;
    private const int MaxFStringBytes = 8192;
    private const int MaxDirectoryDepth = 128;
    private const uint InvalidIndex = uint.MaxValue;

    private const byte TocVersionInvalid = 0;
    private const byte TocVersionInitial = 1;
    private const byte TocVersionDirectoryIndex = 2;
    private const byte TocVersionPartitionSize = 3;
    private const byte TocVersionPerfectHash = 4;
    private const byte TocVersionPerfectHashWithOverflow = 5;
    private const byte TocVersionOnDemandMetaData = 6;
    private const byte TocVersionRemovedOnDemandMetaData = 7;
    private const byte TocVersionReplaceIoChunkHashWithIoHash = 8;

    private const byte ContainerFlagCompressed = 1 << 0;
    private const byte ContainerFlagEncrypted = 1 << 1;
    private const byte ContainerFlagSigned = 1 << 2;
    private const byte ContainerFlagIndexed = 1 << 3;
    private const byte ContainerFlagOnDemand = 1 << 4;
    private const byte KnownContainerFlagsMask =
        ContainerFlagCompressed | ContainerFlagEncrypted | ContainerFlagSigned | ContainerFlagIndexed | ContainerFlagOnDemand;

    private const byte MetaFlagCompressed = 1 << 0;
    private const byte MetaFlagMemoryMapped = 1 << 1;
    private const byte KnownMetaFlagsMask = MetaFlagCompressed | MetaFlagMemoryMapped;

    private static ReadOnlySpan<byte> TocMagic => "-==--==--==--==-"u8;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly char[] InvalidSegmentChars = ['<', '>', ':', '"', '|', '?', '*'];

    private enum CompressionKind : byte
    {
        None = 0,
        Zlib = 1,
        Lz4 = 2,
        Gzip = 3,
        Zstd = 4,
        Oodle = 5,
        Unsupported = 6
    }

    private sealed record TocHeader(
        byte Version,
        uint EntryCount,
        uint CompressedBlockEntryCount,
        uint CompressionMethodNameCount,
        uint CompressionBlockSize,
        uint DirectoryIndexSize,
        uint PartitionCount,
        ulong ContainerId,
        bool HasEncryptionKeyGuid,
        byte ContainerFlags,
        uint PerfectHashSeedsCount,
        ulong PartitionSize,
        uint ChunksWithoutPerfectHashCount)
    {
        public string VariantHint => $"v{Version}";
        public bool IsSupportedVersion => Version is >= TocVersionInitial and <= TocVersionReplaceIoChunkHashWithIoHash;
        public bool IsEncrypted => (ContainerFlags & ContainerFlagEncrypted) != 0;
        public bool IsSigned => (ContainerFlags & ContainerFlagSigned) != 0;
        public bool IsIndexed => (ContainerFlags & ContainerFlagIndexed) != 0;
        public bool IsOnDemand => (ContainerFlags & ContainerFlagOnDemand) != 0;
        public bool HasUnknownFlags => (ContainerFlags & ~KnownContainerFlagsMask) != 0;
        public uint EffectivePartitionCount => Version >= TocVersionPartitionSize ? PartitionCount : 1u;
        public ulong EffectivePartitionSize => Version >= TocVersionPartitionSize ? PartitionSize : ulong.MaxValue;
        public int ChunkHashSize => Version >= TocVersionReplaceIoChunkHashWithIoHash ? IoHashSize : LegacyChunkHashSize;
    }

    private readonly record struct CompressionMethod(string Name, CompressionKind Kind);

    private readonly record struct CompressedBlock(
        ulong GlobalOffset,
        uint PartitionIndex,
        long LocalOffset,
        int CompressedSize,
        int UncompressedSize,
        byte MethodIndex);

    private readonly record struct ChunkEntry(
        string OriginalName,
        string NormalizedPath,
        int ChunkIndex,
        string ChunkIdHex,
        byte ChunkType,
        ulong ChunkOffset,
        ulong ChunkLength,
        int FirstBlock,
        int LastBlock,
        long PackedSize,
        string ChunkHashHex,
        byte MetaFlags,
        bool IsIndexed,
        string CompressionLabel,
        string? UnavailableReason)
    {
        public bool IsEmpty => ChunkLength == 0;
        public int BlockCount => IsEmpty ? 0 : LastBlock - FirstBlock + 1;
    }

    private sealed record ParsedToc(
        TocHeader Header,
        string MountPoint,
        CompressionMethod[] Methods,
        CompressedBlock[] Blocks,
        List<ChunkEntry> Entries,
        SortedSet<uint> ReferencedPartitions);

    public override FormatProbeHints ProbeHints => new(RequiresKnownExtension: true, MinLength: TocHeaderSize);

    public new FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (!virtualName.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase) ||
                source.Length < TocHeaderSize ||
                limits.MaxProbeBytes < TocHeaderSize)
            {
                return FormatProbeResult.NoMatch(FormatId);
            }

            Span<byte> headerBytes = stackalloc byte[TocHeaderSize];
            source.ReadExactlyAt(0, headerBytes);
            if (!TryParseHeader(headerBytes, out var header))
                return FormatProbeResult.NoMatch(FormatId);

            if (header.Version == TocVersionInvalid)
                return FormatProbeResult.NoMatch(FormatId);

            var evidence = new List<string>(2)
            {
                $"Unreal IoStore TOC magic ({header.VariantHint})"
            };

            bool isProtected = header.IsEncrypted;
            bool isUnsupported = !header.IsSupportedVersion || isProtected || header.IsOnDemand || header.HasUnknownFlags;

            if (!header.IsSupportedVersion)
                evidence.Add($"Unsupported IoStore TOC version {header.VariantHint}");
            else if (header.IsEncrypted)
                evidence.Add("Encrypted IoStore container (unsupported)");
            else if (header.IsOnDemand)
                evidence.Add("On-demand IoStore container (unsupported)");
            else if (header.HasUnknownFlags)
                evidence.Add($"Unknown IoStore container flags 0x{header.ContainerFlags:X2}");
            else if (header.IsSigned)
                evidence.Add("Signed IoStore container (signature metadata skipped)");

            return new FormatProbeResult(
                FormatId,
                0.97,
                evidence,
                IsProtected: isProtected,
                VariantHint: header.VariantHint)
            {
                IsUnsupportedVariant = isUnsupported
            };
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        => Probe(virtualName, source, limits);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
        => Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        var partitionSources = new Dictionary<uint, IBinarySource>();
        bool ownershipTransferred = false;

        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (!virtualName.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase))
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.MalformedData,
                    "Expected an Unreal IoStore .utoc file.",
                    virtualName);

            if (source.Length < TocHeaderSize)
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.MalformedData,
                    "Truncated Unreal IoStore .utoc header.",
                    virtualName);

            byte[] headerBytes = new byte[TocHeaderSize];
            source.ReadExactlyAt(0, headerBytes);
            if (!TryParseHeader(headerBytes, out var header) || header.Version == TocVersionInvalid)
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.MalformedData,
                    "Invalid Unreal IoStore .utoc header or magic.",
                    virtualName);

            if (header.IsEncrypted)
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.ProtectedResource,
                    $"Unreal IoStore {header.VariantHint} 容器已加密，不支持解密或提取。",
                    virtualName);

            if (!header.IsSupportedVersion)
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"不支持的 Unreal IoStore TOC 版本 {header.VariantHint}；仅支持公开未加密的 v1–v8。",
                    virtualName);

            if (header.IsOnDemand)
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"不支持 OnDemand 流式 Unreal IoStore 容器（{header.VariantHint}）。",
                    virtualName);

            if (header.HasUnknownFlags)
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"Unreal IoStore {header.VariantHint} 包含未知容器标志 0x{header.ContainerFlags:X2}。",
                    virtualName);

            long tocBudget = Math.Min(context.Limits.MaxIndexBytes, context.Limits.MaxMemoryCacheBytes);
            byte[] tocBytes = Bytes(source, 0, source.Length, tocBudget, context.CancellationToken);

            var parsed = ParseToc(tocBytes, header, context);

            if (parsed.ReferencedPartitions.Count > 0)
            {
                if (context.CompanionResolver is null)
                    return Result<IArchiveSession>.Fail(
                        DiagnosticCode.MissingCompanion,
                        "打开 Unreal IoStore .utoc 需要同目录配对的 .ucas 数据文件，但当前未提供 CompanionResolver。",
                        virtualName);

                string stem = Path.GetFileNameWithoutExtension(virtualName);
                if (string.IsNullOrWhiteSpace(stem))
                    return Result<IArchiveSession>.Fail(
                        DiagnosticCode.MalformedData,
                        "Invalid Unreal IoStore .utoc file name.",
                        virtualName);

                foreach (uint partitionIndex in parsed.ReferencedPartitions)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    string partName = FormatPartitionFileName(stem, partitionIndex);
                    var opened = await context.CompanionResolver.TryOpenCompanionAsync(partName, context).ConfigureAwait(false);
                    if (!opened.IsSuccess)
                    {
                        if (opened.Error?.Code == DiagnosticCode.IoError)
                            return opened.MapFailure<IArchiveSession>();

                        return Result<IArchiveSession>.Fail(
                            DiagnosticCode.MissingCompanion,
                            $"未能找到 Unreal IoStore 分区数据文件 '{partName}'。",
                            virtualName);
                    }

                    partitionSources[partitionIndex] = opened.Value;
                }

                ValidateBlocksAgainstPartitions(parsed.Blocks, partitionSources, stem, context.CancellationToken);
            }

            var metadata = BuildSessionMetadata(parsed);
            ownershipTransferred = true;
            return Result<IArchiveSession>.Ok(
                new UnrealIoStoreSession(
                    this,
                    virtualName,
                    source,
                    partitionSources,
                    parsed.Header,
                    parsed.Methods,
                    parsed.Blocks,
                    parsed.Entries,
                    metadata));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
        finally
        {
            if (!ownershipTransferred)
                await DisposeSourcesAsync(partitionSources.Values).ConfigureAwait(false);
        }
    }

    private static bool TryParseHeader(ReadOnlySpan<byte> h, out TocHeader header)
    {
        header = null!;
        if (h.Length < TocHeaderSize || !h[..TocMagic.Length].SequenceEqual(TocMagic))
            return false;

        byte version = h[16];
        uint tocHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(h[20..]);
        uint compressedBlockEntrySize = BinaryPrimitives.ReadUInt32LittleEndian(h[32..]);
        uint compressionMethodNameLength = BinaryPrimitives.ReadUInt32LittleEndian(h[40..]);
        if (tocHeaderSize != TocHeaderSize ||
            compressedBlockEntrySize != TocCompressedBlockEntrySize ||
            compressionMethodNameLength != TocCompressionMethodNameLength)
        {
            return false;
        }

        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(h[24..]);
        uint compressedBlockEntryCount = BinaryPrimitives.ReadUInt32LittleEndian(h[28..]);
        uint compressionMethodNameCount = BinaryPrimitives.ReadUInt32LittleEndian(h[36..]);
        uint compressionBlockSize = BinaryPrimitives.ReadUInt32LittleEndian(h[44..]);
        uint directoryIndexSize = BinaryPrimitives.ReadUInt32LittleEndian(h[48..]);
        uint partitionCount = BinaryPrimitives.ReadUInt32LittleEndian(h[52..]);
        ulong containerId = BinaryPrimitives.ReadUInt64LittleEndian(h[56..]);

        bool hasGuid = false;
        foreach (byte b in h.Slice(64, 16))
        {
            if (b != 0)
            {
                hasGuid = true;
                break;
            }
        }

        byte containerFlags = h[80];
        uint perfectHashSeedsCount = BinaryPrimitives.ReadUInt32LittleEndian(h[84..]);
        ulong partitionSize = BinaryPrimitives.ReadUInt64LittleEndian(h[88..]);
        uint chunksWithoutPerfectHashCount = BinaryPrimitives.ReadUInt32LittleEndian(h[96..]);

        header = new TocHeader(
            version,
            entryCount,
            compressedBlockEntryCount,
            compressionMethodNameCount,
            compressionBlockSize,
            directoryIndexSize,
            partitionCount,
            containerId,
            hasGuid,
            containerFlags,
            perfectHashSeedsCount,
            partitionSize,
            chunksWithoutPerfectHashCount);
        return true;
    }

    private static ParsedToc ParseToc(byte[] tocBytes, TocHeader header, OperationContext context)
    {
        if (header.EntryCount > (uint)context.Limits.MaxEntryCount)
        {
            throw new FormatFailure(
                DiagnosticCode.ResourceLimitExceeded,
                $"Unreal IoStore chunk count {header.EntryCount} exceeds limit {context.Limits.MaxEntryCount}.");
        }

        uint partitionCount = header.EffectivePartitionCount;
        ulong partitionSize = header.EffectivePartitionSize;
        if (header.Version >= TocVersionPartitionSize)
        {
            if (partitionCount == 0)
            {
                Require(
                    header.EntryCount == 0 && header.CompressedBlockEntryCount == 0,
                    "Unreal IoStore PartitionCount must be positive for non-empty containers.");
            }
            else
            {
                Require(partitionSize > 0, "Unreal IoStore PartitionSize must be positive.");
            }
        }

        if (header.Version < TocVersionPerfectHash)
            Require(header.PerfectHashSeedsCount == 0, "Unexpected perfect hash seeds in pre-v4 Unreal IoStore TOC.");
        if (header.Version < TocVersionPerfectHashWithOverflow)
            Require(header.ChunksWithoutPerfectHashCount == 0, "Unexpected perfect hash overflow count in pre-v5 Unreal IoStore TOC.");

        if (header.Version < TocVersionDirectoryIndex)
            Require(header.DirectoryIndexSize == 0, "Unexpected directory index in Unreal IoStore v1 TOC.");
        else if (header.IsIndexed)
            Require(header.DirectoryIndexSize > 0 || header.EntryCount == 0, "Indexed Unreal IoStore container has empty DirectoryIndexSize.");
        else
            Require(header.DirectoryIndexSize == 0, "Unindexed Unreal IoStore container unexpectedly contains directory index bytes.");

        if (header.EntryCount == 0)
            Require(header.CompressedBlockEntryCount == 0, "Empty Unreal IoStore TOC must not contain compression blocks.");

        int pos = TocHeaderSize;
        int entryCount = (int)header.EntryCount;
        int blockCount = (int)header.CompressedBlockEntryCount;
        int methodCount = (int)header.CompressionMethodNameCount;
        long metadataUsed = 0;

        long chunkIdsBytes = checked((long)header.EntryCount * ChunkIdSize);
        long offsetLengthsBytes = checked((long)header.EntryCount * OffsetAndLengthSize);
        long perfectHashSeedsBytes = header.Version >= TocVersionPerfectHash
            ? checked((long)header.PerfectHashSeedsCount * 4L)
            : 0L;
        long withoutPerfectHashBytes = header.Version >= TocVersionPerfectHashWithOverflow
            ? checked((long)header.ChunksWithoutPerfectHashCount * 4L)
            : 0L;
        long blocksBytes = checked((long)header.CompressedBlockEntryCount * TocCompressedBlockEntrySize);
        long methodsBytes = checked((long)header.CompressionMethodNameCount * TocCompressionMethodNameLength);
        long signedBlockOffset = checked(TocHeaderSize + chunkIdsBytes + offsetLengthsBytes + perfectHashSeedsBytes + withoutPerfectHashBytes + blocksBytes + methodsBytes);
        long signaturesBytes = 0L;
        if (header.IsSigned)
        {
            Require(signedBlockOffset + 4L <= tocBytes.Length, "Truncated Unreal IoStore Signed signature section.");
            int hashSize = I32(tocBytes, (int)signedBlockOffset);
            Require(hashSize is > 0 and <= 4096, "Invalid Unreal IoStore signature hash size (must be 1..4096 bytes).");
            signaturesBytes = checked(4L + 2L * hashSize + (long)header.CompressedBlockEntryCount * 20L);
            Require(checked(signedBlockOffset + signaturesBytes) <= tocBytes.Length, "Truncated Unreal IoStore Signed signature table.");
        }
        long directoryIndexBytesLen = header.Version >= TocVersionDirectoryIndex ? header.DirectoryIndexSize : 0L;
        // The v8 FIoHash record is four-byte aligned. Older FIoChunkHash records are packed.
        int chunkMetaEntrySize = header.Version >= TocVersionReplaceIoChunkHashWithIoHash ? 24 : 33;
        long chunkMetasBytes = checked((long)header.EntryCount * chunkMetaEntrySize);

        long expectedTotal = TocHeaderSize;
        expectedTotal = checked(expectedTotal + chunkIdsBytes);
        expectedTotal = checked(expectedTotal + offsetLengthsBytes);
        expectedTotal = checked(expectedTotal + perfectHashSeedsBytes);
        expectedTotal = checked(expectedTotal + withoutPerfectHashBytes);
        expectedTotal = checked(expectedTotal + blocksBytes);
        expectedTotal = checked(expectedTotal + methodsBytes);
        expectedTotal = checked(expectedTotal + signaturesBytes);
        expectedTotal = checked(expectedTotal + directoryIndexBytesLen);
        expectedTotal = checked(expectedTotal + chunkMetasBytes);
        Require(expectedTotal == tocBytes.Length, "Unreal IoStore .utoc size does not match header section counts.");

        ChargeMetadata(ref metadataUsed, checked(chunkIdsBytes + offsetLengthsBytes + blocksBytes + methodsBytes + chunkMetasBytes), context.Limits.MaxMetadataBytes);

        // 1. Chunk IDs (FIoChunkId, 12 bytes each).
        int chunkIdsOffset = pos;
        pos += (int)chunkIdsBytes;

        // 2. Chunk offsets and lengths (FIoOffsetAndLength, 5+5 bytes big-endian each).
        int offsetLengthsOffset = pos;
        ulong[] chunkOffsets = entryCount == 0 ? [] : new ulong[entryCount];
        ulong[] chunkLengths = entryCount == 0 ? [] : new ulong[entryCount];
        for (int i = 0; i < entryCount; i++)
        {
            if ((i & 4095) == 0)
                context.CancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<byte> ol = tocBytes.AsSpan(offsetLengthsOffset + i * OffsetAndLengthSize, OffsetAndLengthSize);
            chunkOffsets[i] = ReadUInt40BE(ol);
            chunkLengths[i] = ReadUInt40BE(ol[5..]);
        }
        pos += (int)offsetLengthsBytes;

        // 3. Perfect hash seeds (v4+).
        pos += (int)perfectHashSeedsBytes;

        // 4. Chunk indices without perfect hash (v5+).
        if (withoutPerfectHashBytes > 0)
        {
            int overflowCount = (int)header.ChunksWithoutPerfectHashCount;
            for (int i = 0; i < overflowCount; i++)
            {
                if ((i & 4095) == 0)
                    context.CancellationToken.ThrowIfCancellationRequested();

                int chunkIdx = I32(tocBytes, pos + i * 4);
                Require(chunkIdx >= 0 && chunkIdx < entryCount, "Unreal IoStore ChunksWithoutPerfectHash index is out of range.");
            }
            pos += (int)withoutPerfectHashBytes;
        }

        // 5. Compressed block table (FIoStoreTocCompressedBlockEntry, 12 bytes each).
        int blocksOffset = pos;
        pos += (int)blocksBytes;

        // 6. Compression method names (fixed 32-byte ASCII slots).
        CompressionMethod[] methods = methodCount == 0 ? [] : new CompressionMethod[methodCount];
        for (int i = 0; i < methodCount; i++)
        {
            ReadOnlySpan<byte> slot = tocBytes.AsSpan(pos + i * TocCompressionMethodNameLength, TocCompressionMethodNameLength);
            Require(TryParseCompressionMethodName(slot, out string name), "Invalid compression method name slot in Unreal IoStore TOC.");
            methods[i] = new CompressionMethod(name, ClassifyCompressionMethod(name));
        }
        pos += (int)methodsBytes;
        pos += (int)signaturesBytes;

        // Validate and decode compression block entries once method count is known.
        CompressedBlock[] blocks = blockCount == 0 ? [] : new CompressedBlock[blockCount];
        var referencedPartitions = new SortedSet<uint>();
        long[] compressedSizePrefix = new long[blockCount + 1];
        int[] nonFullBlockPrefix = new int[blockCount + 1];
        int[] unsupportedBlockPrefix = new int[blockCount + 1];

        for (int i = 0; i < blockCount; i++)
        {
            if ((i & 4095) == 0)
                context.CancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<byte> entry = tocBytes.AsSpan(blocksOffset + i * TocCompressedBlockEntrySize, TocCompressedBlockEntrySize);
            ulong globalOffset = ReadUInt40LE(entry);
            uint compressedSize = ReadUInt24LE(entry[5..]);
            uint uncompressedSize = ReadUInt24LE(entry[8..]);
            byte methodIndex = entry[11];

            Require(methodIndex <= methods.Length, $"Unreal IoStore block {i} references out-of-range compression method index {methodIndex}.");
            CompressionKind kind = CompressionKind.None;
            if (methodIndex > 0)
            {
                Require(methods[methodIndex - 1].Name.Length > 0, $"Unreal IoStore block {i} references an empty compression method slot {methodIndex}.");
                kind = methods[methodIndex - 1].Kind;
            }

            if (uncompressedSize == 0)
            {
                Require(compressedSize == 0, $"Unreal IoStore block {i} has zero UncompressedSize but non-zero CompressedSize.");
            }
            else
            {
                Require(compressedSize > 0, $"Unreal IoStore block {i} has zero CompressedSize for non-empty block.");
                Require(header.CompressionBlockSize > 0, "Unreal IoStore CompressionBlockSize must be positive when blocks are present.");
                Require(uncompressedSize <= header.CompressionBlockSize, $"Unreal IoStore block {i} UncompressedSize exceeds CompressionBlockSize.");
                if (methodIndex == 0)
                    Require(compressedSize == uncompressedSize, $"Uncompressed Unreal IoStore block {i} must have CompressedSize == UncompressedSize.");
            }

            uint partIdx = 0;
            long localOffset = 0;
            if (compressedSize > 0)
            {
                Require(partitionCount > 0 && partitionSize > 0, "Unreal IoStore container has blocks but no partitions.");
                ulong computedPart = globalOffset / partitionSize;
                Require(computedPart < partitionCount, $"Unreal IoStore block {i} partition index {computedPart} exceeds PartitionCount {partitionCount}.");
                ulong computedLocal = globalOffset % partitionSize;
                Require(computedLocal <= long.MaxValue, $"Unreal IoStore block {i} local offset exceeds supported range.");
                if (partitionSize != ulong.MaxValue)
                    Require(compressedSize <= partitionSize - computedLocal, $"Unreal IoStore block {i} crosses a partition boundary.");

                partIdx = (uint)computedPart;
                localOffset = (long)computedLocal;
                referencedPartitions.Add(partIdx);
            }

            blocks[i] = new CompressedBlock(globalOffset, partIdx, localOffset, (int)compressedSize, (int)uncompressedSize, methodIndex);
            compressedSizePrefix[i + 1] = checked(compressedSizePrefix[i] + compressedSize);
            nonFullBlockPrefix[i + 1] = nonFullBlockPrefix[i] + (uncompressedSize != header.CompressionBlockSize ? 1 : 0);
            unsupportedBlockPrefix[i + 1] = unsupportedBlockPrefix[i] + (kind == CompressionKind.Unsupported ? 1 : 0);
        }

        // 7. Directory index buffer (v2+, when Indexed).
        int dirIndexOffset = pos;
        int dirIndexLength = (int)directoryIndexBytesLen;
        pos += dirIndexLength;

        // 8. Chunk metadata (FIoStoreTocEntryMeta).
        int chunkMetasOffset = pos;
        byte[] metaFlags = entryCount == 0 ? [] : new byte[entryCount];
        for (int i = 0; i < entryCount; i++)
        {
            if ((i & 4095) == 0)
                context.CancellationToken.ThrowIfCancellationRequested();

            byte flags = tocBytes[chunkMetasOffset + i * chunkMetaEntrySize + header.ChunkHashSize];
            Require((flags & ~KnownMetaFlagsMask) == 0, $"Unsupported Unreal IoStore chunk meta flags 0x{flags:X2}.");
            metaFlags[i] = flags;
        }
        pos += (int)chunkMetasBytes;
        Require(pos == tocBytes.Length, "Unexpected trailing bytes inside Unreal IoStore .utoc.");

        // Validate virtual chunk ranges in O(N log N) without per-block loops.
        ValidateVirtualChunkRanges(chunkOffsets, chunkLengths, blocks, header.CompressionBlockSize, nonFullBlockPrefix, context.CancellationToken);

        // Parse directory index mapping if present.
        string mountPoint = string.Empty;
        var entries = new List<ChunkEntry>(Math.Min(entryCount, 4096));
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool[] indexedChunks = entryCount == 0 ? [] : new bool[entryCount];

        if (dirIndexLength > 0)
        {
            var mappedFiles = ParseDirectoryIndex(
                tocBytes.AsSpan(dirIndexOffset, dirIndexLength),
                entryCount,
                context,
                ref metadataUsed,
                out mountPoint);

            foreach (var (rawPath, normalizedPath, chunkIndex) in mappedFiles)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                EnsureCanAddEntry(entries.Count, context.Limits.MaxEntryCount);
                if (!seenPaths.Add(normalizedPath))
                {
                    throw new FormatFailure(
                        DiagnosticCode.CollisionDetected,
                        $"Unreal IoStore contains duplicate normalized entry path '{normalizedPath}'.");
                }

                indexedChunks[chunkIndex] = true;
                entries.Add(CreateChunkEntry(
                    rawPath,
                    normalizedPath,
                    chunkIndex,
                    isIndexed: true,
                    tocBytes,
                    chunkIdsOffset,
                    chunkOffsets[chunkIndex],
                    chunkLengths[chunkIndex],
                    header.CompressionBlockSize,
                    blocks,
                    methods,
                    compressedSizePrefix,
                    unsupportedBlockPrefix,
                    chunkMetasOffset,
                    chunkMetaEntrySize,
                    header.ChunkHashSize,
                    metaFlags[chunkIndex]));
            }
        }

        // Expose any chunks not referenced by the directory index under a deterministic synthetic folder.
        for (int i = 0; i < entryCount; i++)
        {
            if (indexedChunks[i])
                continue;

            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureCanAddEntry(entries.Count, context.Limits.MaxEntryCount);

            ReadOnlySpan<byte> rawId = tocBytes.AsSpan(chunkIdsOffset + i * ChunkIdSize, ChunkIdSize);
            string idHex = Convert.ToHexString(rawId);
            byte chunkType = rawId[11];
            string syntheticPath = $"__chunks__/type{chunkType:X2}_{idHex}.bin";
            if (!seenPaths.Add(syntheticPath))
            {
                throw new FormatFailure(
                    DiagnosticCode.CollisionDetected,
                    $"Unreal IoStore contains duplicate chunk path '{syntheticPath}'.");
            }

            ChargeMetadata(ref metadataUsed, (long)syntheticPath.Length * 2L, context.Limits.MaxMetadataBytes);
            entries.Add(CreateChunkEntry(
                syntheticPath,
                syntheticPath,
                i,
                isIndexed: false,
                tocBytes,
                chunkIdsOffset,
                chunkOffsets[i],
                chunkLengths[i],
                header.CompressionBlockSize,
                blocks,
                methods,
                compressedSizePrefix,
                unsupportedBlockPrefix,
                chunkMetasOffset,
                chunkMetaEntrySize,
                header.ChunkHashSize,
                metaFlags[i]));
        }

        return new ParsedToc(header, mountPoint, methods, blocks, entries, referencedPartitions);
    }

    private static void ValidateVirtualChunkRanges(
        ulong[] chunkOffsets,
        ulong[] chunkLengths,
        CompressedBlock[] blocks,
        uint compressionBlockSize,
        int[] nonFullBlockPrefix,
        CancellationToken cancellationToken)
    {
        var nonEmptyRanges = new List<(ulong Start, ulong End)>(Math.Min(chunkOffsets.Length, 4096));

        for (int i = 0; i < chunkOffsets.Length; i++)
        {
            if ((i & 4095) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            ulong length = chunkLengths[i];
            if (length == 0)
                continue;

            ulong start = chunkOffsets[i];
            ulong end = checked(start + length);
            Require(compressionBlockSize > 0 && blocks.Length > 0, $"Non-empty Unreal IoStore chunk {i} has no compression blocks.");

            ulong firstBlockU64 = start / compressionBlockSize;
            ulong lastBlockU64 = (end - 1) / compressionBlockSize;
            Require(
                firstBlockU64 < (ulong)blocks.Length && lastBlockU64 < (ulong)blocks.Length,
                $"Unreal IoStore chunk {i} references compression blocks outside TOC bounds.");

            int firstBlock = (int)firstBlockU64;
            int lastBlock = (int)lastBlockU64;

            if (firstBlock < lastBlock)
            {
                Require(
                    nonFullBlockPrefix[lastBlock] - nonFullBlockPrefix[firstBlock] == 0,
                    $"Unreal IoStore chunk {i} spans a short compression block before its final block.");
            }

            ulong lastBlockStart = (ulong)lastBlock * compressionBlockSize;
            ulong requiredInLast = end - lastBlockStart;
            Require(
                requiredInLast <= (ulong)blocks[lastBlock].UncompressedSize,
                $"Unreal IoStore chunk {i} extends beyond the uncompressed size of block {lastBlock}.");

            if (firstBlock == lastBlock)
            {
                ulong firstOffsetInBlock = start - lastBlockStart;
                Require(
                    firstOffsetInBlock < (ulong)blocks[firstBlock].UncompressedSize,
                    $"Unreal IoStore chunk {i} starts beyond block {firstBlock}.");
            }

            nonEmptyRanges.Add((start, end));
        }

        if (nonEmptyRanges.Count > 1)
        {
            nonEmptyRanges.Sort(static (a, b) =>
            {
                int cmp = a.Start.CompareTo(b.Start);
                return cmp != 0 ? cmp : a.End.CompareTo(b.End);
            });

            for (int i = 1; i < nonEmptyRanges.Count; i++)
            {
                if ((i & 4095) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                Require(
                    nonEmptyRanges[i].Start >= nonEmptyRanges[i - 1].End,
                    "Unreal IoStore contains overlapping virtual chunk ranges.");
            }
        }
    }

    private static List<(string RawPath, string NormalizedPath, int ChunkIndex)> ParseDirectoryIndex(
        ReadOnlySpan<byte> buffer,
        int chunkCount,
        OperationContext context,
        ref long metadataUsed,
        out string mountPoint)
    {
        int pos = 0;
        mountPoint = ReadFString(buffer, ref pos, context.Limits.MaxMetadataBytes, ref metadataUsed);
        EnsureNoControlChars(mountPoint, "Unreal IoStore mount point contains control characters.");

        Require(buffer.Length - pos >= 4, "Truncated Unreal IoStore directory entry count.");
        int dirCount = I32(buffer, pos);
        pos += 4;
        Require(dirCount >= 0, "Negative Unreal IoStore directory entry count.");
        long dirBytes = (long)dirCount * DirectoryEntrySize;
        Require(dirBytes <= buffer.Length - pos, "Unreal IoStore directory entry table exceeds buffer bounds.");
        ChargeMetadata(ref metadataUsed, dirBytes, context.Limits.MaxMetadataBytes);

        int dirTableOffset = pos;
        pos += (int)dirBytes;

        Require(buffer.Length - pos >= 4, "Truncated Unreal IoStore file entry count.");
        int fileCount = I32(buffer, pos);
        pos += 4;
        Require(fileCount >= 0, "Negative Unreal IoStore file entry count.");
        if (fileCount > context.Limits.MaxEntryCount)
        {
            throw new FormatFailure(
                DiagnosticCode.ResourceLimitExceeded,
                $"Unreal IoStore directory index file count {fileCount} exceeds limit {context.Limits.MaxEntryCount}.");
        }

        long fileBytes = (long)fileCount * FileEntrySize;
        Require(fileBytes <= buffer.Length - pos, "Unreal IoStore file entry table exceeds buffer bounds.");
        ChargeMetadata(ref metadataUsed, fileBytes, context.Limits.MaxMetadataBytes);

        int fileTableOffset = pos;
        pos += (int)fileBytes;

        Require(buffer.Length - pos >= 4, "Truncated Unreal IoStore string table count.");
        int stringCount = I32(buffer, pos);
        pos += 4;
        Require(stringCount >= 0, "Negative Unreal IoStore string table count.");
        Require((long)stringCount * 4L <= buffer.Length - pos, "Unreal IoStore string table count exceeds buffer bounds.");

        string[] strings = stringCount == 0 ? [] : new string[stringCount];
        for (int i = 0; i < stringCount; i++)
        {
            if ((i & 4095) == 0)
                context.CancellationToken.ThrowIfCancellationRequested();

            strings[i] = ReadFString(buffer, ref pos, context.Limits.MaxMetadataBytes, ref metadataUsed);
        }

        Require(pos == buffer.Length, "Unexpected trailing bytes inside Unreal IoStore directory index.");

        var result = new List<(string RawPath, string NormalizedPath, int ChunkIndex)>(Math.Min(fileCount, 4096));
        if (dirCount == 0)
        {
            Require(fileCount == 0, "Unreal IoStore directory index has files without a root directory.");
            return result;
        }

        bool[] visitedDirs = new bool[dirCount];
        bool[] visitedFiles = fileCount == 0 ? [] : new bool[fileCount];
        int visitedDirCount = 0;
        int visitedFileCount = 0;

        uint rootNextSibling = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(dirTableOffset + 8, 4));
        Require(rootNextSibling == InvalidIndex, "Unreal IoStore root directory must not have a sibling.");
        uint rootNameIdx = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(dirTableOffset, 4));
        string rootPrefix = string.Empty;
        if (rootNameIdx != InvalidIndex)
        {
            Require(rootNameIdx < (uint)stringCount, "Unreal IoStore root directory name index is out of range.");
            string rootName = strings[(int)rootNameIdx];
            if (rootName.Length > 0)
            {
                ValidatePathSegment(rootName);
                rootPrefix = rootName;
            }
        }

        visitedDirs[0] = true;
        visitedDirCount++;

        var stack = new Stack<(uint DirIndex, string Prefix, int Depth)>();
        var childBatch = new List<(uint DirIndex, string Prefix)>();
        stack.Push((0u, rootPrefix, 0));

        while (stack.Count > 0)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var (dirIndex, prefix, depth) = stack.Pop();
            int dirOffset = dirTableOffset + (int)dirIndex * DirectoryEntrySize;

            uint firstChild = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(dirOffset + 4, 4));
            uint firstFile = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(dirOffset + 12, 4));

            // Walk files inside this directory.
            uint fileIndex = firstFile;
            while (fileIndex != InvalidIndex)
            {
                if ((visitedFileCount & 4095) == 0)
                    context.CancellationToken.ThrowIfCancellationRequested();

                Require(fileIndex < (uint)fileCount, $"Unreal IoStore file entry index {fileIndex} is out of range.");
                Require(!visitedFiles[fileIndex], "Unreal IoStore directory index contains a file cycle.");
                visitedFiles[fileIndex] = true;
                visitedFileCount++;

                int fOff = fileTableOffset + (int)fileIndex * FileEntrySize;
                uint nameIdx = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(fOff, 4));
                uint nextFile = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(fOff + 4, 4));
                uint userData = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(fOff + 8, 4));

                Require(nameIdx < (uint)stringCount, $"Unreal IoStore file name index {nameIdx} is out of range.");
                Require(userData < (uint)chunkCount, $"Unreal IoStore file entry UserData chunk index {userData} is out of range.");

                string fileName = strings[(int)nameIdx];
                ValidatePathSegment(fileName);

                string rawPath = prefix.Length == 0 ? fileName : $"{prefix}/{fileName}";
                string normalizedPath = NormalizeAndValidateRelativePath(rawPath);
                ChargeMetadata(ref metadataUsed, (long)normalizedPath.Length * 2L, context.Limits.MaxMetadataBytes);

                result.Add((rawPath, normalizedPath, (int)userData));
                fileIndex = nextFile;
            }

            // Collect child directories iteratively (push reversed for deterministic order).
            childBatch.Clear();
            uint childIndex = firstChild;
            while (childIndex != InvalidIndex)
            {
                if ((visitedDirCount & 4095) == 0)
                    context.CancellationToken.ThrowIfCancellationRequested();

                Require(childIndex < (uint)dirCount, $"Unreal IoStore child directory index {childIndex} is out of range.");
                Require(!visitedDirs[childIndex], "Unreal IoStore directory index contains a directory cycle.");
                visitedDirs[childIndex] = true;
                visitedDirCount++;

                int childDepth = depth + 1;
                if (childDepth > MaxDirectoryDepth)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal IoStore directory nesting depth exceeds supported limit.");

                int cOff = dirTableOffset + (int)childIndex * DirectoryEntrySize;
                uint nameIdx = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(cOff, 4));
                uint nextSibling = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(cOff + 8, 4));

                Require(nameIdx < (uint)stringCount, $"Unreal IoStore directory name index {nameIdx} is out of range.");
                string dirName = strings[(int)nameIdx];
                ValidatePathSegment(dirName);

                string childPrefix = prefix.Length == 0 ? dirName : $"{prefix}/{dirName}";
                ChargeMetadata(ref metadataUsed, (long)childPrefix.Length * 2L, context.Limits.MaxMetadataBytes);
                childBatch.Add((childIndex, childPrefix));
                childIndex = nextSibling;
            }

            for (int i = childBatch.Count - 1; i >= 0; i--)
                stack.Push((childBatch[i].DirIndex, childBatch[i].Prefix, depth + 1));
        }

        Require(
            visitedDirCount == dirCount && visitedFileCount == fileCount,
            "Unreal IoStore directory index contains unreachable or orphaned entries.");

        return result;
    }

    private static ChunkEntry CreateChunkEntry(
        string originalName,
        string normalizedPath,
        int chunkIndex,
        bool isIndexed,
        byte[] tocBytes,
        int chunkIdsOffset,
        ulong chunkOffset,
        ulong chunkLength,
        uint compressionBlockSize,
        CompressedBlock[] blocks,
        CompressionMethod[] methods,
        long[] compressedSizePrefix,
        int[] unsupportedBlockPrefix,
        int chunkMetasOffset,
        int chunkMetaEntrySize,
        int chunkHashSize,
        byte metaFlags)
    {
        ReadOnlySpan<byte> rawId = tocBytes.AsSpan(chunkIdsOffset + chunkIndex * ChunkIdSize, ChunkIdSize);
        string chunkIdHex = Convert.ToHexString(rawId);
        byte chunkType = rawId[11];
        string chunkHashHex = Convert.ToHexString(tocBytes.AsSpan(chunkMetasOffset + chunkIndex * chunkMetaEntrySize, chunkHashSize));

        if (chunkLength == 0)
        {
            return new ChunkEntry(
                originalName,
                normalizedPath,
                chunkIndex,
                chunkIdHex,
                chunkType,
                chunkOffset,
                0,
                0,
                -1,
                0,
                chunkHashHex,
                metaFlags,
                isIndexed,
                "None",
                null);
        }

        int firstBlock = (int)(chunkOffset / compressionBlockSize);
        int lastBlock = (int)((chunkOffset + chunkLength - 1) / compressionBlockSize);
        bool hasUnsupported = unsupportedBlockPrefix[lastBlock + 1] - unsupportedBlockPrefix[firstBlock] > 0;
        string compressionLabel = ResolveChunkCompressionLabel(blocks, methods, firstBlock, lastBlock, out string? firstUnsupported);

        long packedSize = firstBlock == lastBlock && blocks[firstBlock].MethodIndex == 0
            ? checked((long)chunkLength)
            : compressedSizePrefix[lastBlock + 1] - compressedSizePrefix[firstBlock];

        string? unavailableReason = hasUnsupported
            ? $"不支持的 Unreal IoStore 压缩方法：{firstUnsupported ?? compressionLabel}。"
            : null;

        return new ChunkEntry(
            originalName,
            normalizedPath,
            chunkIndex,
            chunkIdHex,
            chunkType,
            chunkOffset,
            chunkLength,
            firstBlock,
            lastBlock,
            packedSize,
            chunkHashHex,
            metaFlags,
            isIndexed,
            compressionLabel,
            unavailableReason);
    }

    private static string ResolveChunkCompressionLabel(
        CompressedBlock[] blocks,
        CompressionMethod[] methods,
        int firstBlock,
        int lastBlock,
        out string? firstUnsupported)
    {
        firstUnsupported = null;
        string? single = null;
        bool mixed = false;

        // Avoid huge O(N) scans on malformed spans: fast-exit once mixed & unsupported are known.
        for (int b = firstBlock; b <= lastBlock; b++)
        {
            byte methodIndex = blocks[b].MethodIndex;
            string name = methodIndex == 0 ? "None" : methods[methodIndex - 1].Name;
            if (methodIndex > 0 && methods[methodIndex - 1].Kind == CompressionKind.Unsupported)
                firstUnsupported ??= name;

            if (single is null)
            {
                single = name;
            }
            else if (!string.Equals(single, name, StringComparison.OrdinalIgnoreCase))
            {
                mixed = true;
                if (firstUnsupported is not null)
                    break;
            }
        }

        if (single is null)
            return "None";

        return mixed ? (firstUnsupported is not null ? $"Mixed({firstUnsupported})" : "Mixed") : single;
    }

    private static void ValidateBlocksAgainstPartitions(
        CompressedBlock[] blocks,
        Dictionary<uint, IBinarySource> partitionSources,
        string stem,
        CancellationToken cancellationToken)
    {
        var rangesByPartition = new Dictionary<uint, List<(long Start, long End)>>();

        for (int i = 0; i < blocks.Length; i++)
        {
            if ((i & 4095) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var block = blocks[i];
            if (block.CompressedSize == 0)
                continue;

            var partSource = partitionSources[block.PartitionIndex];
            if (block.LocalOffset > partSource.Length || block.CompressedSize > partSource.Length - block.LocalOffset)
            {
                throw new InvalidDataException(
                    $"Unreal IoStore block {i} exceeds partition '{FormatPartitionFileName(stem, block.PartitionIndex)}' bounds.");
            }

            if (!rangesByPartition.TryGetValue(block.PartitionIndex, out var ranges))
            {
                ranges = [];
                rangesByPartition[block.PartitionIndex] = ranges;
            }

            ranges.Add((block.LocalOffset, checked(block.LocalOffset + block.CompressedSize)));
        }

        foreach (var (partIndex, ranges) in rangesByPartition)
        {
            if (ranges.Count <= 1)
                continue;

            ranges.Sort(static (a, b) =>
            {
                int cmp = a.Start.CompareTo(b.Start);
                return cmp != 0 ? cmp : a.End.CompareTo(b.End);
            });

            for (int i = 1; i < ranges.Count; i++)
            {
                if ((i & 4095) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                if (ranges[i].Start < ranges[i - 1].End)
                {
                    throw new InvalidDataException(
                        $"Unreal IoStore partition '{FormatPartitionFileName(stem, partIndex)}' contains overlapping compressed blocks.");
                }
            }
        }
    }

    private static IReadOnlyDictionary<string, string> BuildSessionMetadata(ParsedToc parsed)
    {
        var h = parsed.Header;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unreal.tocVersion"] = h.Version.ToString(CultureInfo.InvariantCulture),
            ["unreal.variant"] = h.VariantHint,
            ["unreal.containerId"] = h.ContainerId.ToString("X16", CultureInfo.InvariantCulture),
            ["unreal.containerFlags"] = $"0x{h.ContainerFlags:X2}",
            ["unreal.compressionBlockSize"] = h.CompressionBlockSize.ToString(CultureInfo.InvariantCulture),
            ["unreal.partitionCount"] = h.EffectivePartitionCount.ToString(CultureInfo.InvariantCulture),
            ["unreal.hasEncryptionKeyGuid"] = h.HasEncryptionKeyGuid ? "true" : "false",
            ["unreal.indexed"] = h.IsIndexed ? "true" : "false",
            ["unreal.signed"] = h.IsSigned ? "true" : "false",
            ["unreal.chunkCount"] = h.EntryCount.ToString(CultureInfo.InvariantCulture),
            ["unreal.compressedBlockCount"] = h.CompressedBlockEntryCount.ToString(CultureInfo.InvariantCulture),
            ["unreal.entryCount"] = parsed.Entries.Count.ToString(CultureInfo.InvariantCulture),
            ["entryCount"] = parsed.Entries.Count.ToString(CultureInfo.InvariantCulture)
        };

        if (h.IsSigned)
            metadata["unreal.signatureVerified"] = "false";

        if (h.Version >= TocVersionPartitionSize)
            metadata["unreal.partitionSize"] = h.EffectivePartitionSize.ToString(CultureInfo.InvariantCulture);

        if (parsed.MountPoint.Length > 0)
            metadata["unreal.mountPoint"] = parsed.MountPoint;

        string[] nonEmptyMethods = parsed.Methods.Where(static m => m.Name.Length > 0).Select(static m => m.Name).ToArray();
        if (nonEmptyMethods.Length > 0)
            metadata["unreal.compressionMethods"] = string.Join(",", nonEmptyMethods);

        return metadata;
    }

    private static string FormatPartitionFileName(string stem, uint partitionIndex)
        => partitionIndex == 0
            ? $"{stem}.ucas"
            : $"{stem}_s{partitionIndex.ToString(CultureInfo.InvariantCulture)}.ucas";

    private static CompressionKind ClassifyCompressionMethod(string name)
    {
        if (string.Equals(name, "Zlib", StringComparison.OrdinalIgnoreCase))
            return CompressionKind.Zlib;
        if (string.Equals(name, "LZ4", StringComparison.OrdinalIgnoreCase))
            return CompressionKind.Lz4;
        if (string.Equals(name, "Gzip", StringComparison.OrdinalIgnoreCase))
            return CompressionKind.Gzip;
        if (string.Equals(name, "Zstd", StringComparison.OrdinalIgnoreCase))
            return CompressionKind.Zstd;
        if (string.Equals(name, "Oodle", StringComparison.OrdinalIgnoreCase))
            return CompressionKind.Oodle;
        return CompressionKind.Unsupported;
    }

    private static bool TryParseCompressionMethodName(ReadOnlySpan<byte> slot, out string name)
    {
        name = string.Empty;
        int nul = slot.IndexOf((byte)0);
        if (nul < 0)
            return false;

        for (int i = 0; i < nul; i++)
        {
            byte ch = slot[i];
            if (ch is < 0x21 or > 0x7E)
                return false;
        }

        for (int i = nul + 1; i < slot.Length; i++)
        {
            if (slot[i] != 0)
                return false;
        }

        if (nul > 0)
            name = Encoding.ASCII.GetString(slot[..nul]);

        return true;
    }

    private static string ReadFString(ReadOnlySpan<byte> data, ref int pos, long maxMetadataBytes, ref long metadataUsed)
    {
        Require(data.Length - pos >= 4, "Truncated Unreal FString length.");
        int rawLength = I32(data, pos);
        pos += 4;

        if (rawLength == 0)
            return string.Empty;

        string decoded;
        if (rawLength > 0)
        {
            Require(rawLength <= MaxFStringBytes, "Unreal FString exceeds maximum path length.");
            Require(rawLength <= data.Length - pos, "Truncated Unreal ANSI/UTF-8 FString.");

            ReadOnlySpan<byte> raw = data.Slice(pos, rawLength);
            pos += rawLength;
            Require(raw[^1] == 0, "Unreal FString is missing trailing NUL terminator.");

            ReadOnlySpan<byte> content = raw[..^1];
            Require(content.IndexOf((byte)0) < 0, "Unreal FString contains embedded NUL byte.");
            decoded = Utf8.GetString(content);
        }
        else
        {
            Require(rawLength != int.MinValue, "Invalid Unreal FString length.");
            long charCount = -(long)rawLength;
            long byteCount = checked(charCount * 2L);
            Require(byteCount <= MaxFStringBytes, "Unreal UTF-16 FString exceeds maximum path length.");
            Require(byteCount <= data.Length - pos, "Truncated Unreal UTF-16 FString.");

            ReadOnlySpan<byte> raw = data.Slice(pos, (int)byteCount);
            pos += (int)byteCount;
            Require(raw[^2] == 0 && raw[^1] == 0, "Unreal UTF-16 FString is missing trailing NUL terminator.");

            decoded = Wide.GetString(raw[..^2]);
            Require(!decoded.Contains('\0'), "Unreal UTF-16 FString contains embedded NUL character.");
        }

        ChargeMetadata(ref metadataUsed, (long)decoded.Length * 2L, maxMetadataBytes);
        return decoded;
    }

    private static void EnsureNoControlChars(string value, string message)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
                throw new InvalidDataException(message);
        }
    }

    private static void ValidatePathSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, "Unreal IoStore directory index contains an empty path segment.");

        if (segment is "." or "..")
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal IoStore path segment '{segment}' is not allowed.");

        if (segment.Contains('/') || segment.Contains('\\'))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal IoStore path segment '{segment}' must not contain path separators.");

        if (segment.EndsWith('.') || segment.EndsWith(' '))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal IoStore path segment '{segment}' ends with a trailing dot or space.");

        foreach (char c in segment)
        {
            if (char.IsControl(c) || InvalidSegmentChars.Contains(c))
                throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal IoStore path segment '{segment}' contains invalid characters.");
        }

        string stem = segment.Split('.')[0];
        if (ReservedDeviceNames.Contains(stem))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal IoStore path segment '{segment}' uses a reserved Windows device name.");
    }

    private static string NormalizeAndValidateRelativePath(string rawPath)
    {
        var validated = SafePathValidator.NormalizeRelativePath(rawPath);
        if (!validated.IsSuccess)
        {
            throw new FormatFailure(
                DiagnosticCode.PathValidationFailed,
                validated.Error?.Message ?? $"Unreal IoStore entry path '{rawPath}' is invalid.");
        }

        return validated.Value;
    }

    private static void ChargeMetadata(ref long used, long delta, long maxMetadataBytes)
    {
        used = checked(used + delta);
        if (used > maxMetadataBytes)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal IoStore metadata exceeds configured limit.");
    }

    private static void EnsureCanAddEntry(int currentCount, int maxEntryCount)
    {
        if (currentCount >= maxEntryCount)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Unreal IoStore entry count exceeds limit {maxEntryCount}.");
    }

    private static ulong ReadUInt40BE(ReadOnlySpan<byte> b)
        => ((ulong)b[0] << 32)
           | ((ulong)b[1] << 24)
           | ((ulong)b[2] << 16)
           | ((ulong)b[3] << 8)
           | b[4];

    private static ulong ReadUInt40LE(ReadOnlySpan<byte> b)
        => b[0]
           | ((ulong)b[1] << 8)
           | ((ulong)b[2] << 16)
           | ((ulong)b[3] << 24)
           | ((ulong)b[4] << 32);

    private static uint ReadUInt24LE(ReadOnlySpan<byte> b)
        => (uint)(b[0] | (b[1] << 8) | (b[2] << 16));

    // Uncompressed movie and bulk-data chunks can be larger than the memory cache.
    // Coalesce adjacent blocks, but never expose physical padding or partition gaps.
    private static IBinarySource? TryOpenStoredChunk(ChunkEntry item, TocHeader header, CompressedBlock[] blocks,
        Dictionary<uint, IBinarySource> partitions, OperationContext context)
    {
        for (int i = item.FirstBlock; i <= item.LastBlock; i++)
        {
            if ((i & 4095) == 0) context.CancellationToken.ThrowIfCancellationRequested();
            if (blocks[i].MethodIndex != 0) return null;
        }
        var parts = new List<IBinarySource>();
        long remaining = (long)item.ChunkLength;
        try
        {
            for (int i = item.FirstBlock; i <= item.LastBlock;)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var first = blocks[i];
                long skip = i == item.FirstBlock ? (long)(item.ChunkOffset % header.CompressionBlockSize) : 0;
                long start = first.LocalOffset + skip;
                long length = first.UncompressedSize - skip;
                i++;
                while (i <= item.LastBlock && blocks[i].PartitionIndex == first.PartitionIndex &&
                    blocks[i].LocalOffset == start + length)
                {
                    if ((i & 4095) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                    length += blocks[i++].UncompressedSize;
                }
                length = Math.Min(remaining, length);
                Require(length > 0);
                Size((parts.Count + 1L) * 96, context.Limits.MaxMetadataBytes);
                parts.Add(partitions[first.PartitionIndex].SliceChecked(start, length));
                remaining -= length;
            }
            Require(remaining == 0, "Incomplete raw IoStore chunk.");
            return parts.Count == 1 ? parts[0] : new ZipParts(parts.ToArray(), spanned: false);
        }
        catch
        {
            foreach (var part in parts) part.Dispose();
            throw;
        }
    }

    private static byte[] ReadChunkBytes(
        ChunkEntry entry,
        TocHeader header,
        CompressionMethod[] methods,
        CompressedBlock[] blocks,
        Dictionary<uint, IBinarySource> partitionSources,
        OperationContext context)
    {
        if (entry.IsEmpty)
            return [];

        long memoryBudget = Math.Min(context.Limits.MaxExtractionBytes, context.Limits.MaxMemoryCacheBytes);
        int outputLength = Size((long)entry.ChunkLength, memoryBudget);
        byte[] output = new byte[outputLength];

        byte[]? packedBuffer = null;
        byte[]? blockBuffer = null;
        ulong chunkEnd = entry.ChunkOffset + entry.ChunkLength;
        int outOffset = 0;

        for (int b = entry.FirstBlock; b <= entry.LastBlock; b++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            var block = blocks[b];
            var partSource = partitionSources[block.PartitionIndex];
            ulong blockVirtStart = (ulong)b * header.CompressionBlockSize;
            ulong sliceStartU64 = Math.Max(entry.ChunkOffset, blockVirtStart) - blockVirtStart;
            ulong sliceEndU64 = Math.Min(chunkEnd, blockVirtStart + (ulong)block.UncompressedSize) - blockVirtStart;
            Require(sliceEndU64 > sliceStartU64 && sliceEndU64 <= (ulong)block.UncompressedSize, $"Invalid block slice inside Unreal IoStore entry '{entry.NormalizedPath}'.");

            int sliceStart = (int)sliceStartU64;
            int copyLength = (int)(sliceEndU64 - sliceStartU64);

            if (block.MethodIndex == 0)
            {
                long readOffset = checked(block.LocalOffset + sliceStart);
                partSource.ReadExactlyAt(readOffset, output.AsSpan(outOffset, copyLength));
                outOffset += copyLength;
                continue;
            }

            int packedLen = Size(block.CompressedSize, context.Limits.MaxMemoryCacheBytes);
            int unpackedLen = Size(block.UncompressedSize, context.Limits.MaxMemoryCacheBytes);

            if (packedBuffer is null || packedBuffer.Length < packedLen)
                packedBuffer = new byte[packedLen];
            if (blockBuffer is null || blockBuffer.Length < unpackedLen)
                blockBuffer = new byte[unpackedLen];

            ReadSourceExactWithCancel(partSource, block.LocalOffset, packedBuffer.AsSpan(0, packedLen), context.CancellationToken);

            var method = methods[block.MethodIndex - 1];
            switch (method.Kind)
            {
                case CompressionKind.Zlib:
                    UnrealCompression.DecompressZlibBlock(packedBuffer, packedLen, blockBuffer.AsSpan(0, unpackedLen), entry.NormalizedPath, b, context.CancellationToken);
                    break;

                case CompressionKind.Lz4:
                    UnrealCompression.DecompressLz4Block(packedBuffer.AsSpan(0, packedLen), blockBuffer.AsSpan(0, unpackedLen), entry.NormalizedPath, b, context.CancellationToken);
                    break;

                case CompressionKind.Gzip:
                    UnrealCompression.DecompressGzipBlock(packedBuffer, packedLen, blockBuffer.AsSpan(0, unpackedLen), entry.NormalizedPath, b, context.CancellationToken);
                    break;

                case CompressionKind.Zstd:
                    UnrealCompression.DecompressZstdBlock(packedBuffer, packedLen, blockBuffer.AsSpan(0, unpackedLen), entry.NormalizedPath, b, context.CancellationToken);
                    break;

                case CompressionKind.Oodle:
                    UnrealCompression.DecompressOodleBlock(packedBuffer.AsSpan(0, packedLen), blockBuffer.AsSpan(0, unpackedLen), entry.NormalizedPath, b, context);
                    break;

                default:
                    throw new FormatFailure(
                        DiagnosticCode.UnsupportedVariant,
                        $"Unreal IoStore 条目 '{entry.NormalizedPath}' 使用不支持的压缩方法：{method.Name}。");
            }

            blockBuffer.AsSpan(sliceStart, copyLength).CopyTo(output.AsSpan(outOffset, copyLength));
            outOffset += copyLength;
        }

        Require(outOffset == outputLength, $"Decompressed length mismatch for Unreal IoStore entry '{entry.NormalizedPath}'.");
        return output;
    }

    private static void ReadSourceExactWithCancel(
        IBinarySource source,
        long offset,
        Span<byte> destination,
        CancellationToken cancellationToken)
    {
        Bounds(offset, destination.Length, source.Length);
        for (int p = 0; p < destination.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = source.ReadAt(offset + p, destination.Slice(p, Math.Min(65536, destination.Length - p)));
            if (read <= 0)
                throw new EndOfStreamException("Unexpected EOF while reading Unreal IoStore .ucas block.");
            p += read;
        }
    }

    private static async ValueTask DisposeSourcesAsync(IEnumerable<IBinarySource> sources)
    {
        List<Exception>? errors = null;
        foreach (var s in sources)
        {
            try
            {
                await s.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors ??= [];
                errors.Add(ex);
            }
        }

        if (errors is not null)
            throw new AggregateException(errors);
    }

    private sealed class UnrealIoStoreSession(
        UnrealIoStoreArchiveFormat format,
        string sourceName,
        IBinarySource tocSource,
        Dictionary<uint, IBinarySource> partitionSources,
        TocHeader header,
        CompressionMethod[] methods,
        CompressedBlock[] blocks,
        List<ChunkEntry> entries,
        IReadOnlyDictionary<string, string> metadata) : IArchiveSession
    {
        private int _disposed;

        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata => metadata;

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];

                var capabilities = item.UnavailableReason is null
                    ? ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess
                    : ArchiveEntryCapabilities.None;

                var entryMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["unreal.chunkId"] = item.ChunkIdHex,
                    ["unreal.chunkType"] = item.ChunkType.ToString(CultureInfo.InvariantCulture),
                    ["unreal.compression"] = item.CompressionLabel,
                    ["unreal.hash"] = item.ChunkHashHex,
                    ["unreal.metaFlags"] = item.MetaFlags.ToString(CultureInfo.InvariantCulture),
                    ["unreal.indexed"] = item.IsIndexed ? "true" : "false"
                };

                if (!item.IsEmpty)
                {
                    entryMeta["unreal.blockCount"] = item.BlockCount.ToString(CultureInfo.InvariantCulture);
                    entryMeta["unreal.firstPartition"] = blocks[item.FirstBlock].PartitionIndex.ToString(CultureInfo.InvariantCulture);
                    entryMeta["unreal.lastPartition"] = blocks[item.LastBlock].PartitionIndex.ToString(CultureInfo.InvariantCulture);
                }

                if (header.IsIndexed && metadata.TryGetValue("unreal.mountPoint", out string? mountPoint))
                    entryMeta["unreal.mountPoint"] = mountPoint;

                if (item.UnavailableReason is not null)
                    entryMeta["unavailableReason"] = item.UnavailableReason;

                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    item.OriginalName,
                    item.NormalizedPath,
                    item.PackedSize,
                    (long)item.ChunkLength,
                    capabilities,
                    Metadata: entryMeta);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count, $"Entry {entryId} not found.");
                var item = entries[(int)entryId.Value];

                if (item.UnavailableReason is not null)
                {
                    return ValueTask.FromResult(Result<IBinarySource>.Fail(
                        DiagnosticCode.UnsupportedVariant,
                        item.UnavailableReason,
                        sourceName));
                }

                if (item.ChunkLength > (ulong)context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal IoStore entry exceeds extraction budget.");

                if (item.IsEmpty)
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(Array.Empty<byte>())));

                if (TryOpenStoredChunk(item, header, blocks, partitionSources, context) is { } stored)
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(stored));

                byte[] decoded = ReadChunkBytes(item, header, methods, blocks, partitionSources, context);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(decoded)));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(ex, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess)
                return result.MapFailure<Stream>();

            using var entry = result.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            List<Exception>? errors = null;
            try
            {
                await tocSource.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors ??= [];
                errors.Add(ex);
            }

            try
            {
                await DisposeSourcesAsync(partitionSources.Values).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors ??= [];
                errors.Add(ex);
            }

            if (errors is not null)
                throw new AggregateException(errors);
        }
    }
}
