using System.Security.Cryptography;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room parser for unencrypted Unreal Engine PAK v10/v11 directory-indexed archives
/// (<c>FullDirectoryIndex</c>, <c>EncodedPakEntries</c>, and unencoded <c>FPakEntry</c> records).
/// Does not perform decryption, key recovery, or path-hash brute forcing.
/// </summary>
internal static class UnrealPakDirectory
{
    private const int Sha1HashSize = 20;
    private const int MinPrimaryIndexSize = 32;
    private const int MinEncodedBlockMetaBytes = 16;
    private const int HashChunkSize = 65536;
    private const int InvalidEntryLocation = int.MinValue; // 0x80000000: FPakEntryLocation::Invalid
    private const int UnusedEntryLocation = int.MaxValue;  // 0x7FFFFFFF: unused / invalid sentinel
    private const int MinDirectoryRecordBytes = 8;         // FString len (4) + fileCount (4)
    private const int MinFileRecordBytes = 8;              // FString len (4) + FPakEntryLocation (4)
    private const long DirectoryMetadataOverheadBytes = 16L;

    internal static UnrealPakArchiveFormat.ParsedPakIndex ParseDirectoryIndex(
        IBinarySource source,
        byte[] primaryIndexBytes,
        UnrealPakArchiveFormat.PakFooter footer,
        long sourceLength,
        OperationContext context)
    {
        Require(primaryIndexBytes.Length >= MinPrimaryIndexSize, "Truncated Unreal PAK primary index.");

        int pos = 0;
        long metadataUsed = 0;
        long dataRegionEnd = sourceLength - footer.FooterSize;
        var limits = context.Limits;
        var cancellation = context.CancellationToken;

        cancellation.ThrowIfCancellationRequested();

        string mountPoint = UnrealPakArchiveFormat.ReadFString(primaryIndexBytes, ref pos, limits.MaxMetadataBytes, ref metadataUsed);
        UnrealPakArchiveFormat.EnsureNoControlChars(mountPoint, "Unreal PAK mount point contains control characters.");

        int declaredEntryCount = ReadInt32(primaryIndexBytes, ref pos, "Truncated Unreal PAK entry count.");
        Require(declaredEntryCount >= 0, "Negative Unreal PAK entry count.");
        if (declaredEntryCount > limits.MaxEntryCount)
            throw new FormatFailure(
                DiagnosticCode.ResourceLimitExceeded,
                $"Unreal PAK entry count {declaredEntryCount} exceeds limit {limits.MaxEntryCount}.");

        ulong pathHashSeed = ReadUInt64(primaryIndexBytes, ref pos, "Truncated Unreal PAK path hash seed.");

        var primaryRange = (Start: footer.IndexOffset, End: checked(footer.IndexOffset + footer.IndexSize));
        var reservedRanges = new List<(long Start, long End)>(3) { primaryRange };
        long totalDeclaredIndexBytes = footer.IndexSize;

        uint hasPathHashRaw = ReadUInt32(primaryIndexBytes, ref pos, "Truncated Unreal PAK bHasPathHashIndex flag.");
        Require(hasPathHashRaw <= 1u, "Invalid Unreal PAK bHasPathHashIndex flag.");
        bool hasPathHashIndex = hasPathHashRaw != 0;

        long pathHashOffset = 0;
        long pathHashSize = 0;
        byte[]? pathHashSha1 = null;
        if (hasPathHashIndex)
        {
            pathHashOffset = ReadInt64(primaryIndexBytes, ref pos, "Truncated Unreal PAK PathHashIndexOffset.");
            pathHashSize = ReadInt64(primaryIndexBytes, ref pos, "Truncated Unreal PAK PathHashIndexSize.");
            pathHashSha1 = ReadFixedBytes(primaryIndexBytes, ref pos, Sha1HashSize, "Truncated Unreal PAK PathHashIndexHash.");

            Require(
                pathHashOffset >= 0 &&
                pathHashSize >= 4 &&
                pathHashOffset <= dataRegionEnd &&
                pathHashSize <= dataRegionEnd - pathHashOffset,
                "Unreal PAK PathHashIndex range is invalid or outside archive bounds.");

            totalDeclaredIndexBytes = checked(totalDeclaredIndexBytes + pathHashSize);
            if (totalDeclaredIndexBytes > limits.MaxIndexBytes)
                throw new FormatFailure(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Unreal PAK combined index size {totalDeclaredIndexBytes} exceeds limit {limits.MaxIndexBytes}.");

            var pathHashRange = (Start: pathHashOffset, End: checked(pathHashOffset + pathHashSize));
            EnsureNoOverlapWithExisting(pathHashRange, reservedRanges, "Unreal PAK PathHashIndex overlaps another index region.");
            reservedRanges.Add(pathHashRange);
        }

        uint hasFullDirRaw = ReadUInt32(primaryIndexBytes, ref pos, "Truncated Unreal PAK bHasFullDirectoryIndex flag.");
        Require(hasFullDirRaw <= 1u, "Invalid Unreal PAK bHasFullDirectoryIndex flag.");
        bool hasFullDirectoryIndex = hasFullDirRaw != 0;

        long fullDirOffset = 0;
        long fullDirSize = 0;
        byte[]? fullDirSha1 = null;
        if (hasFullDirectoryIndex)
        {
            fullDirOffset = ReadInt64(primaryIndexBytes, ref pos, "Truncated Unreal PAK FullDirectoryIndexOffset.");
            fullDirSize = ReadInt64(primaryIndexBytes, ref pos, "Truncated Unreal PAK FullDirectoryIndexSize.");
            fullDirSha1 = ReadFixedBytes(primaryIndexBytes, ref pos, Sha1HashSize, "Truncated Unreal PAK FullDirectoryIndexHash.");

            Require(
                fullDirOffset >= 0 &&
                fullDirSize >= 4 &&
                fullDirOffset <= dataRegionEnd &&
                fullDirSize <= dataRegionEnd - fullDirOffset,
                "Unreal PAK FullDirectoryIndex range is invalid or outside archive bounds.");

            totalDeclaredIndexBytes = checked(totalDeclaredIndexBytes + fullDirSize);
            if (totalDeclaredIndexBytes > limits.MaxIndexBytes)
                throw new FormatFailure(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Unreal PAK combined index size {totalDeclaredIndexBytes} exceeds limit {limits.MaxIndexBytes}.");

            long inMemoryIndexBytes = checked(footer.IndexSize + fullDirSize);
            long inMemoryBudget = Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes);
            if (inMemoryIndexBytes > inMemoryBudget)
                throw new FormatFailure(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Unreal PAK in-memory index size {inMemoryIndexBytes} exceeds limit {inMemoryBudget}.");

            var fullDirRange = (Start: fullDirOffset, End: checked(fullDirOffset + fullDirSize));
            EnsureNoOverlapWithExisting(fullDirRange, reservedRanges, "Unreal PAK FullDirectoryIndex overlaps another index region.");
            reservedRanges.Add(fullDirRange);
        }

        int encodedLength = ReadInt32(primaryIndexBytes, ref pos, "Truncated Unreal PAK EncodedPakEntries length.");
        Require(
            encodedLength >= 0 && encodedLength <= primaryIndexBytes.Length - pos,
            "Invalid Unreal PAK EncodedPakEntries length.");
        ReadOnlySpan<byte> encodedEntries = primaryIndexBytes.AsSpan(pos, encodedLength);
        pos += encodedLength;

        int unencodedCount = ReadInt32(primaryIndexBytes, ref pos, "Truncated Unreal PAK unencoded Files count.");
        Require(unencodedCount >= 0, "Negative Unreal PAK unencoded Files count.");
        long minUnencodedBytes = (long)unencodedCount * footer.BaseEntryHeaderSize;
        Require(
            minUnencodedBytes <= primaryIndexBytes.Length - pos,
            "Unreal PAK unencoded Files count exceeds primary index bounds.");

        if (unencodedCount > limits.MaxEntryCount)
            throw new FormatFailure(
                DiagnosticCode.ResourceLimitExceeded,
                $"Unreal PAK unencoded entry count {unencodedCount} exceeds limit {limits.MaxEntryCount}.");

        var unencodedHeaders = new List<UnrealPakArchiveFormat.ParsedEntryHeader>(Math.Min(unencodedCount, 4096));
        for (int i = 0; i < unencodedCount; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            unencodedHeaders.Add(UnrealPakArchiveFormat.ReadEntryHeader(
                primaryIndexBytes,
                ref pos,
                footer,
                inIndex: true,
                limits,
                ref metadataUsed));
        }

        Require(pos == primaryIndexBytes.Length, "Unexpected trailing bytes inside Unreal PAK primary index.");

        if (!hasFullDirectoryIndex)
        {
            if (!hasPathHashIndex)
            {
                if (declaredEntryCount == 0 && unencodedHeaders.Count == 0 && encodedEntries.Length == 0)
                {
                    return new UnrealPakArchiveFormat.ParsedPakIndex(
                        mountPoint, [], 0, 0, 0, 0, 0, false, pathHashSeed, "empty");
                }

                throw new FormatFailure(
                    DiagnosticCode.UnsupportedVariant,
                    $"Unreal PAK {footer.VariantHint} 既不含 FullDirectoryIndex 也不含 PathHashIndex，无法枚举条目。");
            }

            long phiBudget = Math.Min(limits.MaxIndexBytes - footer.IndexSize, limits.MaxMemoryCacheBytes - footer.IndexSize);
            byte[] phiBytes = Bytes(source, pathHashOffset, pathHashSize, phiBudget, cancellation);
            Span<byte> computedPhiHash = stackalloc byte[Sha1HashSize];
            SHA1.HashData(phiBytes, computedPhiHash);
            if (!CryptographicOperations.FixedTimeEquals(computedPhiHash, pathHashSha1!))
                throw new InvalidDataException("Unreal PAK PathHashIndex SHA-1 hash mismatch.");

            return ParsePathHashOnlyIndex(
                phiBytes,
                encodedEntries,
                unencodedHeaders,
                mountPoint,
                declaredEntryCount,
                pathHashSeed,
                footer,
                dataRegionEnd,
                reservedRanges,
                context);
        }

        if (hasPathHashIndex)
        {
            VerifyRangeSha1Streaming(
                source,
                pathHashOffset,
                pathHashSize,
                pathHashSha1!,
                cancellation,
                "Unreal PAK PathHashIndex SHA-1 hash mismatch.");
        }

        long fullDirBudget = Math.Min(limits.MaxIndexBytes - footer.IndexSize, limits.MaxMemoryCacheBytes - footer.IndexSize);
        byte[] fullDirBytes = Bytes(source, fullDirOffset, fullDirSize, fullDirBudget, cancellation);

        Span<byte> computedFullDirHash = stackalloc byte[Sha1HashSize];
        SHA1.HashData(fullDirBytes, computedFullDirHash);
        if (!CryptographicOperations.FixedTimeEquals(computedFullDirHash, fullDirSha1!))
            throw new InvalidDataException("Unreal PAK FullDirectoryIndex SHA-1 hash mismatch.");

        return ParseFullDirectoryIndex(
            fullDirBytes,
            encodedEntries,
            unencodedHeaders,
            mountPoint,
            declaredEntryCount,
            hasPathHashIndex,
            pathHashSeed,
            footer,
            dataRegionEnd,
            reservedRanges,
            context);
    }

    private static UnrealPakArchiveFormat.ParsedPakIndex ParseFullDirectoryIndex(
        byte[] fullDirBytes,
        ReadOnlySpan<byte> encodedEntries,
        List<UnrealPakArchiveFormat.ParsedEntryHeader> unencodedHeaders,
        string mountPoint,
        int declaredEntryCount,
        bool hasPathHashIndex,
        ulong pathHashSeed,
        UnrealPakArchiveFormat.PakFooter footer,
        long dataRegionEnd,
        IReadOnlyList<(long Start, long End)> reservedRanges,
        OperationContext context)
    {
        var limits = context.Limits;
        var cancellation = context.CancellationToken;
        int pos = 0;
        long metadataUsed = 0;

        int directoryCount = ReadInt32(fullDirBytes, ref pos, "Truncated Unreal PAK directory count.");
        Require(directoryCount >= 0, "Negative Unreal PAK directory count.");

        Require(
            (long)directoryCount * MinDirectoryRecordBytes <= fullDirBytes.Length - pos,
            "Unreal PAK directory count exceeds FullDirectoryIndex bounds.");

        long maxDirectoryCount = Math.Max((long)limits.MaxEntryCount * 8L, 4096L);
        if (directoryCount > maxDirectoryCount)
            throw new FormatFailure(
                DiagnosticCode.ResourceLimitExceeded,
                $"Unreal PAK directory count {directoryCount} exceeds limit {maxDirectoryCount}.");

        var entries = new List<UnrealPakArchiveFormat.PakIndexEntry>(Math.Min(declaredEntryCount, 4096));
        var seenDirectories = new HashSet<string>(StringComparer.Ordinal);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedEncodedOffsets = new HashSet<int>();
        var usedUnencodedIndices = new HashSet<int>();
        var encodedByteRanges = new List<(long Start, long End)>(Math.Min(declaredEntryCount, 4096));
        var occupiedRanges = new List<(long Start, long End)>(Math.Min(declaredEntryCount, 4096));

        int encryptedCount = 0;
        int deleteCount = 0;
        int encodedEntryCount = 0;
        int unencodedEntryCount = 0;

        for (int dirIdx = 0; dirIdx < directoryCount; dirIdx++)
        {
            cancellation.ThrowIfCancellationRequested();

            string rawDir = UnrealPakArchiveFormat.ReadFString(fullDirBytes, ref pos, limits.MaxMetadataBytes, ref metadataUsed);
            metadataUsed = checked(metadataUsed + DirectoryMetadataOverheadBytes);
            if (metadataUsed > limits.MaxMetadataBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK metadata exceeds configured limit.");

            var (dirKey, dirPrefix) = ValidateAndNormalizeDirectoryName(rawDir);
            Require(seenDirectories.Add(dirKey), $"Unreal PAK FullDirectoryIndex contains duplicate directory '{dirKey}'.");

            int fileCount = ReadInt32(fullDirBytes, ref pos, "Truncated Unreal PAK directory file count.");
            Require(fileCount >= 0, "Negative Unreal PAK directory file count.");
            Require(
                (long)fileCount * MinFileRecordBytes <= fullDirBytes.Length - pos,
                "Unreal PAK directory file count exceeds FullDirectoryIndex bounds.");

            if ((long)entries.Count + fileCount > limits.MaxEntryCount)
                throw new FormatFailure(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Unreal PAK entry count exceeds limit {limits.MaxEntryCount}.");

            for (int fileIdx = 0; fileIdx < fileCount; fileIdx++)
            {
                cancellation.ThrowIfCancellationRequested();

                string rawFileName = UnrealPakArchiveFormat.ReadFString(fullDirBytes, ref pos, limits.MaxMetadataBytes, ref metadataUsed);
                ValidateFileNameSegment(rawFileName);

                string originalName = dirPrefix + rawFileName;
                string normalizedPath = UnrealPakArchiveFormat.ValidateAndNormalizeEntryPath(originalName);
                metadataUsed = checked(metadataUsed + (long)normalizedPath.Length * 2L);
                if (metadataUsed > limits.MaxMetadataBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK metadata exceeds configured limit.");

                if (!seenPaths.Add(normalizedPath))
                    throw new FormatFailure(
                        DiagnosticCode.CollisionDetected,
                        $"Unreal PAK contains duplicate normalized entry path '{normalizedPath}'.");

                int rawLocation = ReadInt32(fullDirBytes, ref pos, "Truncated Unreal PAK FPakEntryLocation.");

                UnrealPakArchiveFormat.ParsedEntryHeader header;
                UnrealPakArchiveFormat.PakCompressionKind compressionKind;
                string compressionLabel;
                string? unavailableReason = null;

                if (rawLocation == InvalidEntryLocation)
                {
                    header = new UnrealPakArchiveFormat.ParsedEntryHeader(
                        Offset: 0,
                        Size: 0,
                        UncompressedSize: 0,
                        CompressionMethodRaw: 0,
                        Hash: [],
                        CompressionBlocks: [],
                        Flags: UnrealPakArchiveFormat.FlagDeleted,
                        CompressionBlockSize: 0,
                        InlineHeaderSize: 0,
                        Timestamp: 0,
                        HasIndexHash: false,
                        FromEncodedIndex: false);
                    compressionKind = UnrealPakArchiveFormat.PakCompressionKind.None;
                    compressionLabel = "None";
                    deleteCount++;
                    unavailableReason = "条目是 v10/v11 索引中的无效/删除占位记录（FPakEntryLocation::Invalid），不含可提取数据。";
                }
                else
                {
                    if (rawLocation == UnusedEntryLocation)
                        throw new InvalidDataException("Unreal PAK FullDirectoryIndex contains reserved unused FPakEntryLocation (0x7FFFFFFF).");

                    if (rawLocation >= 0)
                    {
                        Require(rawLocation < encodedEntries.Length, "Unreal PAK encoded entry offset exceeds EncodedPakEntries bounds.");
                        Require(usedEncodedOffsets.Add(rawLocation), $"Unreal PAK FullDirectoryIndex references encoded entry offset {rawLocation} more than once.");

                        int encStart = rawLocation;
                        int encPos = rawLocation;
                        header = DecodeEncodedEntry(encodedEntries, ref encPos, footer, limits, ref metadataUsed);
                        encodedByteRanges.Add((encStart, encPos));
                        encodedEntryCount++;
                    }
                    else
                    {
                        int listIndex = -(rawLocation + 1);
                        Require(
                            listIndex >= 0 && listIndex < unencodedHeaders.Count,
                            "Unreal PAK unencoded entry index exceeds Files list bounds.");
                        Require(
                            usedUnencodedIndices.Add(listIndex),
                            $"Unreal PAK FullDirectoryIndex references unencoded entry index {listIndex} more than once.");

                        header = unencodedHeaders[listIndex];
                        unencodedEntryCount++;
                    }

                    (compressionKind, compressionLabel) = UnrealPakArchiveFormat.ResolveCompression(header.CompressionMethodRaw, footer);
                    UnrealPakArchiveFormat.ValidateEntryBounds(
                        header,
                        compressionKind,
                        footer,
                        dataRegionEnd,
                        reservedRanges,
                        occupiedRanges);

                    if (header.IsEncrypted)
                    {
                        encryptedCount++;
                        unavailableReason = "条目已加密，不支持解密或提取。";
                    }
                    else if (header.IsDeleted)
                    {
                        deleteCount++;
                        unavailableReason = "条目是补丁删除记录（DeleteRecord），不含可提取数据。";
                    }
                    else if (compressionKind == UnrealPakArchiveFormat.PakCompressionKind.Unsupported)
                    {
                        unavailableReason = $"不支持的 Unreal PAK 压缩方法：{compressionLabel}。";
                    }
                }

                entries.Add(new UnrealPakArchiveFormat.PakIndexEntry(
                    originalName,
                    normalizedPath,
                    header,
                    compressionKind,
                    compressionLabel,
                    unavailableReason));
            }
        }

        Require(pos == fullDirBytes.Length, "Unexpected trailing bytes inside Unreal PAK FullDirectoryIndex.");
        Require(
            entries.Count == declaredEntryCount,
            $"Unreal PAK entry count mismatch: primary index declares {declaredEntryCount}, FullDirectoryIndex contains {entries.Count}.");

        UnrealPakArchiveFormat.ValidateNonOverlappingRanges(
            encodedByteRanges,
            cancellation,
            "Unreal PAK EncodedPakEntries contains overlapping entry byte ranges.");

        UnrealPakArchiveFormat.ValidateNonOverlappingRanges(
            occupiedRanges,
            cancellation,
            "Unreal PAK contains overlapping entry byte ranges.");

        return new UnrealPakArchiveFormat.ParsedPakIndex(
            mountPoint,
            entries,
            encryptedCount,
            deleteCount,
            directoryCount,
            encodedEntryCount,
            unencodedEntryCount,
            hasPathHashIndex,
            pathHashSeed,
            "fullDirectoryIndex");
    }

    private static UnrealPakArchiveFormat.ParsedPakIndex ParsePathHashOnlyIndex(
        byte[] phiBytes,
        ReadOnlySpan<byte> encodedEntries,
        List<UnrealPakArchiveFormat.ParsedEntryHeader> unencodedHeaders,
        string mountPoint,
        int declaredEntryCount,
        ulong pathHashSeed,
        UnrealPakArchiveFormat.PakFooter footer,
        long dataRegionEnd,
        IReadOnlyList<(long Start, long End)> reservedRanges,
        OperationContext context)
    {
        var limits = context.Limits;
        var cancellation = context.CancellationToken;
        int pos = 0;
        long metadataUsed = 0;

        int hashCount = ReadInt32(phiBytes, ref pos, "Truncated Unreal PAK PathHashIndex count.");
        Require(hashCount >= 0, "Negative Unreal PAK PathHashIndex entry count.");
        if (hashCount > limits.MaxEntryCount)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Unreal PAK PathHashIndex entry count {hashCount} exceeds limit {limits.MaxEntryCount}.");

        // Each record in TMap<uint64, FPakEntryLocation> is 12 bytes (u64 hash + i32 location).
        Require((long)hashCount * 12L <= phiBytes.Length - pos, "Unreal PAK PathHashIndex exceeds buffer bounds.");

        var entries = new List<UnrealPakArchiveFormat.PakIndexEntry>(Math.Min(hashCount, 4096));
        var seenHashes = new HashSet<ulong>();
        var usedEncodedOffsets = new HashSet<int>();
        var usedUnencodedIndices = new HashSet<int>();
        var encodedByteRanges = new List<(long Start, long End)>(Math.Min(hashCount, 4096));
        var occupiedRanges = new List<(long Start, long End)>(Math.Min(hashCount, 4096));

        int encryptedCount = 0;
        int deleteCount = 0;
        int encodedEntryCount = 0;
        int unencodedEntryCount = 0;

        for (int i = 0; i < hashCount; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            ulong pathHash = ReadUInt64(phiBytes, ref pos, "Truncated Unreal PAK PathHashIndex hash.");
            int rawLocation = ReadInt32(phiBytes, ref pos, "Truncated Unreal PAK PathHashIndex location.");
            Require(seenHashes.Add(pathHash), $"Duplicate PathHash 0x{pathHash:X16} in Unreal PAK PathHashIndex.");

            string syntheticPath = $"__hashed__/{pathHash:X16}.bin";
            metadataUsed = checked(metadataUsed + (long)syntheticPath.Length * 2L);
            if (metadataUsed > limits.MaxMetadataBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK metadata exceeds configured limit.");

            UnrealPakArchiveFormat.ParsedEntryHeader header;
            UnrealPakArchiveFormat.PakCompressionKind compressionKind;
            string compressionLabel;
            string? unavailableReason = null;

            if (rawLocation == InvalidEntryLocation)
            {
                header = new UnrealPakArchiveFormat.ParsedEntryHeader(
                    0, 0, 0, 0, [], [], UnrealPakArchiveFormat.FlagDeleted, 0, 0, 0, false, false);
                compressionKind = UnrealPakArchiveFormat.PakCompressionKind.None;
                compressionLabel = "None";
                deleteCount++;
                unavailableReason = "条目是 v10/v11 索引中的无效/删除占位记录（FPakEntryLocation::Invalid），不含可提取数据。";
            }
            else
            {
                if (rawLocation == UnusedEntryLocation)
                    throw new InvalidDataException("Unreal PAK PathHashIndex contains reserved unused FPakEntryLocation (0x7FFFFFFF).");

                if (rawLocation >= 0)
                {
                    Require(rawLocation < encodedEntries.Length, "Unreal PAK encoded entry offset exceeds EncodedPakEntries bounds.");
                    Require(usedEncodedOffsets.Add(rawLocation), $"Unreal PAK PathHashIndex references encoded entry offset {rawLocation} more than once.");
                    int encStart = rawLocation;
                    int encPos = rawLocation;
                    header = DecodeEncodedEntry(encodedEntries, ref encPos, footer, limits, ref metadataUsed);
                    encodedByteRanges.Add((encStart, encPos));
                    encodedEntryCount++;
                }
                else
                {
                    int listIndex = -(rawLocation + 1);
                    Require(listIndex >= 0 && listIndex < unencodedHeaders.Count, "Unreal PAK unencoded entry index exceeds Files list bounds.");
                    Require(usedUnencodedIndices.Add(listIndex), $"Unreal PAK PathHashIndex references unencoded entry index {listIndex} more than once.");
                    header = unencodedHeaders[listIndex];
                    unencodedEntryCount++;
                }

                (compressionKind, compressionLabel) = UnrealPakArchiveFormat.ResolveCompression(header.CompressionMethodRaw, footer);
                UnrealPakArchiveFormat.ValidateEntryBounds(header, compressionKind, footer, dataRegionEnd, reservedRanges, occupiedRanges);

                if (header.IsEncrypted)
                {
                    encryptedCount++;
                    unavailableReason = "条目已加密，不支持解密或提取。";
                }
                else if (header.IsDeleted)
                {
                    deleteCount++;
                    unavailableReason = "条目是补丁删除记录（DeleteRecord），不含可提取数据。";
                }
                else if (compressionKind == UnrealPakArchiveFormat.PakCompressionKind.Unsupported)
                {
                    unavailableReason = $"不支持的 Unreal PAK 压缩方法：{compressionLabel}。";
                }
            }

            entries.Add(new UnrealPakArchiveFormat.PakIndexEntry(
                syntheticPath,
                syntheticPath,
                header,
                compressionKind,
                compressionLabel,
                unavailableReason));
        }

        // Optional trailing pruned directory index (FPakFile::PruneDirectoryIndex):
        // 0 directory count (4 zero bytes) OR a populated bounded directory map whose locations resolve names.
        int prunedDirCount = 0;
        if (pos < phiBytes.Length)
        {
            prunedDirCount = ReadInt32(phiBytes, ref pos, "Truncated Unreal PAK PathHashIndex pruned directory count.");
            Require(prunedDirCount >= 0, "Negative Unreal PAK pruned directory count.");
            Require(
                (long)prunedDirCount * MinDirectoryRecordBytes <= phiBytes.Length - pos,
                "Unreal PAK pruned directory count exceeds PathHashIndex bounds.");

            long maxDirCount = Math.Max((long)limits.MaxEntryCount * 8L, 4096L);
            if (prunedDirCount > maxDirCount)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Unreal PAK pruned directory count {prunedDirCount} exceeds limit {maxDirCount}.");

            var locationToEntryIndex = new Dictionary<int, int>(entries.Count);
            // Re-scan PathHashIndex pairs to map rawLocation -> entry index cleanly
            int mapPos = 4;
            for (int i = 0; i < entries.Count; i++)
            {
                mapPos += 8;
                int loc = I32(phiBytes, mapPos);
                mapPos += 4;
                if (loc != InvalidEntryLocation && loc != UnusedEntryLocation)
                    locationToEntryIndex.TryAdd(loc, i);
            }

            var seenDirs = new HashSet<string>(StringComparer.Ordinal);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int d = 0; d < prunedDirCount; d++)
            {
                cancellation.ThrowIfCancellationRequested();
                string rawDir = UnrealPakArchiveFormat.ReadFString(phiBytes, ref pos, limits.MaxMetadataBytes, ref metadataUsed);
                metadataUsed = checked(metadataUsed + DirectoryMetadataOverheadBytes);
                if (metadataUsed > limits.MaxMetadataBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK metadata exceeds configured limit.");

                var (dirKey, dirPrefix) = ValidateAndNormalizeDirectoryName(rawDir);
                Require(seenDirs.Add(dirKey), $"Unreal PAK pruned directory contains duplicate directory '{dirKey}'.");

                int fileCount = ReadInt32(phiBytes, ref pos, "Truncated Unreal PAK pruned directory file count.");
                Require(fileCount >= 0, "Negative Unreal PAK pruned directory file count.");
                Require(
                    (long)fileCount * MinFileRecordBytes <= phiBytes.Length - pos,
                    "Unreal PAK pruned directory file count exceeds PathHashIndex bounds.");

                for (int f = 0; f < fileCount; f++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string rawFileName = UnrealPakArchiveFormat.ReadFString(phiBytes, ref pos, limits.MaxMetadataBytes, ref metadataUsed);
                    ValidateFileNameSegment(rawFileName);
                    string originalName = dirPrefix + rawFileName;
                    string normalizedPath = UnrealPakArchiveFormat.ValidateAndNormalizeEntryPath(originalName);
                    metadataUsed = checked(metadataUsed + (long)normalizedPath.Length * 2L);
                    if (metadataUsed > limits.MaxMetadataBytes)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK metadata exceeds configured limit.");
                    if (!seenNames.Add(normalizedPath))
                        throw new FormatFailure(DiagnosticCode.CollisionDetected, $"Unreal PAK pruned directory contains duplicate normalized path '{normalizedPath}'.");

                    int loc = ReadInt32(phiBytes, ref pos, "Truncated Unreal PAK pruned directory location.");
                    if (loc == InvalidEntryLocation) continue;
                    Require(locationToEntryIndex.TryGetValue(loc, out int idx), $"Unreal PAK pruned directory references unknown entry location {loc}.");
                    var existing = entries[idx];
                    entries[idx] = existing with { OriginalName = originalName, NormalizedPath = normalizedPath };
                }
            }
        }

        Require(pos == phiBytes.Length, "Unexpected trailing bytes inside Unreal PAK PathHashIndex.");
        Require(
            entries.Count == declaredEntryCount,
            $"Unreal PAK entry count mismatch: primary index declares {declaredEntryCount}, PathHashIndex contains {entries.Count}.");

        UnrealPakArchiveFormat.ValidateNonOverlappingRanges(
            encodedByteRanges, cancellation, "Unreal PAK EncodedPakEntries contains overlapping entry byte ranges.");
        UnrealPakArchiveFormat.ValidateNonOverlappingRanges(
            occupiedRanges, cancellation, "Unreal PAK contains overlapping entry byte ranges.");

        return new UnrealPakArchiveFormat.ParsedPakIndex(
            mountPoint,
            entries,
            encryptedCount,
            deleteCount,
            prunedDirCount,
            encodedEntryCount,
            unencodedEntryCount,
            HasPathHashIndex: true,
            PathHashSeed: pathHashSeed,
            IndexType: "pathHashIndex");
    }

    private static UnrealPakArchiveFormat.ParsedEntryHeader DecodeEncodedEntry(
        ReadOnlySpan<byte> encoded,
        ref int pos,
        UnrealPakArchiveFormat.PakFooter footer,
        ResourceLimits limits,
        ref long metadataUsed)
    {
        Require(encoded.Length - pos >= 4, "Truncated Unreal PAK encoded entry bitfield.");
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(encoded[pos..]);
        pos += 4;

        bool isOffset32BitSafe = (bits & (1u << 31)) != 0;
        bool isUncompressedSize32BitSafe = (bits & (1u << 30)) != 0;
        bool isSize32BitSafe = (bits & (1u << 29)) != 0;
        uint compressionMethodRaw = (bits >> 23) & 0x3Fu;
        bool isEncrypted = (bits & (1u << 22)) != 0;
        int compressionBlockCount = (int)((bits >> 6) & 0xFFFFu);
        uint compressionBlockSize = bits & 0x3Fu;

        if (compressionBlockSize == 0x3Fu)
        {
            Require(encoded.Length - pos >= 4, "Truncated Unreal PAK encoded compression block size.");
            compressionBlockSize = BinaryPrimitives.ReadUInt32LittleEndian(encoded[pos..]);
            pos += 4;
        }
        else
        {
            compressionBlockSize <<= 11;
        }

        long offset;
        if (isOffset32BitSafe)
        {
            Require(encoded.Length - pos >= 4, "Truncated Unreal PAK encoded offset.");
            offset = BinaryPrimitives.ReadUInt32LittleEndian(encoded[pos..]);
            pos += 4;
        }
        else
        {
            Require(encoded.Length - pos >= 8, "Truncated Unreal PAK encoded 64-bit offset.");
            offset = BinaryPrimitives.ReadInt64LittleEndian(encoded[pos..]);
            pos += 8;
            Require(offset >= 0, "Negative Unreal PAK encoded offset.");
        }

        long uncompressedSize;
        if (isUncompressedSize32BitSafe)
        {
            Require(encoded.Length - pos >= 4, "Truncated Unreal PAK encoded uncompressed size.");
            uncompressedSize = BinaryPrimitives.ReadUInt32LittleEndian(encoded[pos..]);
            pos += 4;
        }
        else
        {
            Require(encoded.Length - pos >= 8, "Truncated Unreal PAK encoded 64-bit uncompressed size.");
            uncompressedSize = BinaryPrimitives.ReadInt64LittleEndian(encoded[pos..]);
            pos += 8;
            Require(uncompressedSize >= 0, "Negative Unreal PAK encoded uncompressed size.");
        }

        long size;
        if (compressionMethodRaw != 0)
        {
            if (isSize32BitSafe)
            {
                Require(encoded.Length - pos >= 4, "Truncated Unreal PAK encoded compressed size.");
                size = BinaryPrimitives.ReadUInt32LittleEndian(encoded[pos..]);
                pos += 4;
            }
            else
            {
                Require(encoded.Length - pos >= 8, "Truncated Unreal PAK encoded 64-bit compressed size.");
                size = BinaryPrimitives.ReadInt64LittleEndian(encoded[pos..]);
                pos += 8;
                Require(size >= 0, "Negative Unreal PAK encoded compressed size.");
            }
        }
        else
        {
            Require(compressionBlockCount == 0, "Uncompressed Unreal PAK encoded entry must not declare compression blocks.");
            size = isEncrypted ? Align16(uncompressedSize) : uncompressedSize;
        }

        int inlineHeaderSize = UnrealPakArchiveFormat.ComputeEntryInlineHeaderSize(footer, compressionMethodRaw, compressionBlockCount);

        UnrealPakArchiveFormat.PakBlock[] blocks = [];
        if (compressionBlockCount > 0)
        {
            Require(compressionMethodRaw != 0, "Unreal PAK encoded entry declares compression blocks without a compression method.");
            long blockMetaBytes = (long)compressionBlockCount * MinEncodedBlockMetaBytes;
            metadataUsed = checked(metadataUsed + blockMetaBytes);
            if (metadataUsed > limits.MaxMetadataBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK encoded block metadata exceeds configured limit.");

            if (compressionBlockCount == 1 && !isEncrypted)
            {
                blocks = [new UnrealPakArchiveFormat.PakBlock(inlineHeaderSize, checked(inlineHeaderSize + size))];
            }
            else
            {
                Require(
                    (long)compressionBlockCount * 4L <= encoded.Length - pos,
                    "Unreal PAK encoded compression block sizes exceed EncodedPakEntries bounds.");

                blocks = new UnrealPakArchiveFormat.PakBlock[compressionBlockCount];
                long currentOffset = inlineHeaderSize;
                for (int i = 0; i < compressionBlockCount; i++)
                {
                    uint blockPackedSize = BinaryPrimitives.ReadUInt32LittleEndian(encoded[pos..]);
                    pos += 4;
                    long blockEnd = checked(currentOffset + blockPackedSize);
                    blocks[i] = new UnrealPakArchiveFormat.PakBlock(currentOffset, blockEnd);
                    long step = isEncrypted ? Align16(blockPackedSize) : blockPackedSize;
                    currentOffset = checked(currentOffset + step);
                }
            }
        }

        byte flags = isEncrypted ? UnrealPakArchiveFormat.FlagEncrypted : (byte)0;
        return new UnrealPakArchiveFormat.ParsedEntryHeader(
            offset,
            size,
            uncompressedSize,
            compressionMethodRaw,
            [],
            blocks,
            flags,
            compressionBlockSize,
            inlineHeaderSize,
            Timestamp: 0,
            HasIndexHash: false,
            FromEncodedIndex: true);
    }

    private static (string DirKey, string DirPrefix) ValidateAndNormalizeDirectoryName(string rawDir)
    {
        if (string.IsNullOrEmpty(rawDir))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, "Unreal PAK FullDirectoryIndex contains an empty directory name.");

        if (rawDir.Any(char.IsControl))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, "Unreal PAK directory name contains control characters.");

        string unified = rawDir.Replace('\\', '/');
        if (unified == "/")
            return ("/", string.Empty);

        if (unified.StartsWith('/'))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal PAK directory '{rawDir}' must be relative.");

        if (!unified.EndsWith('/'))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal PAK directory '{rawDir}' must end with a path separator.");

        string withoutTrailingSlash = unified[..^1];
        if (withoutTrailingSlash.Length == 0)
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal PAK directory '{rawDir}' is invalid.");

        string normalizedDir = UnrealPakArchiveFormat.ValidateAndNormalizeEntryPath(withoutTrailingSlash);
        string dirWithSlash = normalizedDir + "/";
        return (dirWithSlash, dirWithSlash);
    }

    private static void ValidateFileNameSegment(string rawFileName)
    {
        if (string.IsNullOrWhiteSpace(rawFileName))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, "Unreal PAK file name is empty.");

        if (rawFileName.Any(char.IsControl))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, "Unreal PAK file name contains control characters.");

        if (rawFileName.Contains('/') || rawFileName.Contains('\\'))
            throw new FormatFailure(
                DiagnosticCode.PathValidationFailed,
                $"Unreal PAK FullDirectoryIndex file name '{rawFileName}' must not contain path separators.");

        var validated = SafePathValidator.NormalizeRelativePath(rawFileName);
        if (!validated.IsSuccess)
            throw new FormatFailure(
                DiagnosticCode.PathValidationFailed,
                validated.Error?.Message ?? $"Unreal PAK file name '{rawFileName}' is invalid.");
    }

    private static void EnsureNoOverlapWithExisting(
        (long Start, long End) candidate,
        IReadOnlyList<(long Start, long End)> existing,
        string message)
    {
        foreach (var range in existing)
            UnrealPakArchiveFormat.EnsureDoesNotOverlap(candidate.Start, candidate.End, range.Start, range.End, message);
    }

    private static void VerifyRangeSha1Streaming(
        IBinarySource source,
        long offset,
        long size,
        ReadOnlySpan<byte> expectedHash,
        CancellationToken cancellationToken,
        string errorMessage)
    {
        Bounds(offset, size, source.Length);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        byte[] buffer = new byte[(int)Math.Min(HashChunkSize, size)];
        long remaining = size;
        long cursor = offset;

        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = source.ReadAt(cursor, buffer.AsSpan(0, toRead));
            if (read <= 0)
                throw new EndOfStreamException("Unexpected end of stream while verifying Unreal PAK index hash.");
            sha1.AppendData(buffer, 0, read);
            cursor += read;
            remaining -= read;
        }

        byte[] actualHash = sha1.GetHashAndReset();
        if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
            throw new InvalidDataException(errorMessage);
    }

    private static long Align16(long value)
    {
        Require(value >= 0 && value <= long.MaxValue - 15L, "Unreal PAK encrypted size alignment overflow.");
        return (value + 15L) & ~15L;
    }

    private static int ReadInt32(byte[] data, ref int pos, string error)
    {
        Require(data.Length - pos >= 4, error);
        int value = I32(data, pos);
        pos += 4;
        return value;
    }

    private static uint ReadUInt32(byte[] data, ref int pos, string error)
    {
        Require(data.Length - pos >= 4, error);
        uint value = U32(data, pos);
        pos += 4;
        return value;
    }

    private static long ReadInt64(byte[] data, ref int pos, string error)
    {
        Require(data.Length - pos >= 8, error);
        long value = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(pos, 8));
        pos += 8;
        return value;
    }

    private static ulong ReadUInt64(byte[] data, ref int pos, string error)
    {
        Require(data.Length - pos >= 8, error);
        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(pos, 8));
        pos += 8;
        return value;
    }

    private static byte[] ReadFixedBytes(byte[] data, ref int pos, int count, string error)
    {
        Require(count >= 0 && data.Length - pos >= count, error);
        byte[] result = data.AsSpan(pos, count).ToArray();
        pos += count;
        return result;
    }
}
