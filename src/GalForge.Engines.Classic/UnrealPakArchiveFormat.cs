using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room reader for public, unencrypted Unreal Engine PAK archives:
/// legacy flat-index UE4 v1–v2 (raw entries), v3–v8 (including v8A 4-slot and v8B 5-slot compression
/// method tables), unfrozen v9 flat-index archives, and v10/v11 directory-indexed archives
/// (<c>FullDirectoryIndex</c> and <c>PathHashIndex</c>-only with optional pruned directory tails).
/// Supports raw (uncompressed), RFC 1950 zlib, RFC 1952 gzip, raw LZ4, Zstd, and pure-managed MIT Oodle Kraken
/// decompression (with optional explicit local <c>GALFORGE_OODLE_DLL</c> environment variable for non-Kraken Oodle sub-codecs).
/// Encrypted indices, encrypted entries, frozen v9 indices, and unknown compression methods are explicitly rejected
/// or marked unavailable without key prompting or decryption.
/// </summary>
public sealed class UnrealPakArchiveFormat()
    : ClassicFormat("archive.unreal.pak", "Unreal PAK", "Unreal", ".pak"), IArchiveFormat
{
    private const uint PakFileMagic = 0x5A6F12E1u;
    private const int MinFooterSize = 44;
    private const int MaxFooterSize = 222;
    private const int Sha1HashSize = 20;
    private const int GuidSize = 16;
    private const int CompressionMethodNameLength = 32;
    private const int MaxFStringBytes = 8192;
    private const int CompressedBlockRecordBytes = 16;

    internal const byte FlagEncrypted = 0x01;
    internal const byte FlagDeleted = 0x02;

    private const uint CompressNone = 0x00u;
    private const uint CompressZlib = 0x01u;
    private const uint CompressGzip = 0x02u;
    private const uint CompressCustom = 0x04u;
    private const uint LegacyHintFlagsMask = 0x130u; // BiasMemory (0x10) | BiasSpeed (0x20) | ForPackaging (0x100)

    private sealed record FooterLayoutSpec(
        int FooterSize,
        int MagicOffset,
        int MinVersion,
        int MaxVersion,
        bool HasEncryptedIndex,
        bool HasGuid,
        bool HasFrozenFlag,
        int CompressionMethodSlots,
        string? FixedVariantHint = null);

    // Ordered from largest footer size to smallest. Distinct MagicOffset + Version values eliminate ambiguity.
    private static readonly FooterLayoutSpec[] FooterLayouts =
    [
        new(222, 17, 9, 9, HasEncryptedIndex: true, HasGuid: true, HasFrozenFlag: true, CompressionMethodSlots: 5),
        new(221, 17, 8, 8, HasEncryptedIndex: true, HasGuid: true, HasFrozenFlag: false, CompressionMethodSlots: 5, FixedVariantHint: "v8B"),
        new(221, 17, 10, 11, HasEncryptedIndex: true, HasGuid: true, HasFrozenFlag: false, CompressionMethodSlots: 5),
        new(189, 17, 8, 8, HasEncryptedIndex: true, HasGuid: true, HasFrozenFlag: false, CompressionMethodSlots: 4, FixedVariantHint: "v8A"),
        new(61, 17, 7, 7, HasEncryptedIndex: true, HasGuid: true, HasFrozenFlag: false, CompressionMethodSlots: 0),
        new(45, 1, 4, 6, HasEncryptedIndex: true, HasGuid: false, HasFrozenFlag: false, CompressionMethodSlots: 0),
        new(44, 0, 1, 3, HasEncryptedIndex: false, HasGuid: false, HasFrozenFlag: false, CompressionMethodSlots: 0)
    ];

    internal enum PakCompressionKind
    {
        None = 0,
        Zlib = 1,
        Gzip = 2,
        Lz4 = 3,
        Zstd = 4,
        Oodle = 5,
        Unsupported = 6
    }

    internal readonly record struct PakBlock(long Start, long End);

    internal sealed record PakFooter(
        int FooterSize,
        int Version,
        string VariantHint,
        long IndexOffset,
        long IndexSize,
        byte[] IndexHash,
        bool EncryptedIndex,
        bool HasEncryptionKeyGuid,
        bool IndexIsFrozen,
        string[] CompressionMethods)
    {
        public bool IsFrozenUnsupported => Version == 9 && IndexIsFrozen;
        public bool IsSupportedVersion => Version is >= 1 and <= 11 && !IsFrozenUnsupported;
        public bool UsesDirectoryIndex => Version >= 10;
        public bool HasEntryTimestamp => Version == 1;
        public bool HasEntryCompressionAndFlags => Version >= 3;
        public bool UsesRelativeChunkOffsets => Version >= 5;
        public bool SupportsDeleteRecords => Version >= 6;
        public bool UsesCompactCompressionMethod => Version == 8 && CompressionMethods.Length == 4;
        public int BaseEntryHeaderSize =>
            24 + (UsesCompactCompressionMethod ? 1 : 4) + (HasEntryTimestamp ? 8 : 0) + Sha1HashSize + (HasEntryCompressionAndFlags ? 5 : 0);
    }

    internal sealed record ParsedEntryHeader(
        long Offset,
        long Size,
        long UncompressedSize,
        uint CompressionMethodRaw,
        byte[] Hash,
        PakBlock[] CompressionBlocks,
        byte Flags,
        uint CompressionBlockSize,
        int InlineHeaderSize,
        ulong Timestamp = 0,
        bool HasIndexHash = true,
        bool FromEncodedIndex = false)
    {
        public bool IsEncrypted => (Flags & FlagEncrypted) != 0;
        public bool IsDeleted => (Flags & FlagDeleted) != 0;
    }

    internal sealed record PakIndexEntry(
        string OriginalName,
        string NormalizedPath,
        ParsedEntryHeader Header,
        PakCompressionKind CompressionKind,
        string CompressionLabel,
        string? UnavailableReason)
    {
        public long DataOffset => checked(Header.Offset + Header.InlineHeaderSize);
    }

    internal sealed record ParsedPakIndex(
        string MountPoint,
        List<PakIndexEntry> Entries,
        int EncryptedCount,
        int DeleteCount,
        int DirectoryCount = 0,
        int EncodedEntryCount = 0,
        int UnencodedEntryCount = 0,
        bool HasPathHashIndex = false,
        ulong? PathHashSeed = null,
        string IndexType = "flat");

    public override FormatProbeHints ProbeHints => new(RequiresKnownExtension: true, MinLength: MinFooterSize);

    public new FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (!virtualName.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) ||
                source.Length < MinFooterSize || limits.MaxProbeBytes < MinFooterSize)
                return FormatProbeResult.NoMatch(FormatId);

            if (!TryReadFooter(source, limits.MaxProbeBytes, out var footer))
                return FormatProbeResult.NoMatch(FormatId);

            var evidence = new List<string>(2)
            {
                $"Unreal PAK footer magic 0x{PakFileMagic:X8} ({footer.VariantHint})"
            };
            if (footer.EncryptedIndex)
                evidence.Add("Encrypted index (unsupported)");
            else if (footer.IsFrozenUnsupported)
                evidence.Add("Frozen index (unsupported)");
            else if (!footer.IsSupportedVersion)
                evidence.Add($"Unsupported PAK version v{footer.Version}");

            return new FormatProbeResult(
                FormatId,
                0.96,
                evidence,
                IsProtected: footer.EncryptedIndex,
                VariantHint: footer.VariantHint) { IsUnsupportedVariant = !footer.IsSupportedVersion || footer.EncryptedIndex };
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

    public ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (!TryReadFooter(source, MaxFooterSize, out var footer))
                return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                    DiagnosticCode.MalformedData,
                    "Invalid Unreal PAK footer or magic.",
                    virtualName));

            if (footer.EncryptedIndex)
                return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                    DiagnosticCode.ProtectedResource,
                    $"Unreal PAK {footer.VariantHint} 的索引已加密，不支持解密或提取加密索引封包。",
                    virtualName));

            if (footer.IsFrozenUnsupported)
                return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    "Unreal PAK v9 启用了 FrozenIndex（冻结索引），不支持该变体。",
                    virtualName));

            if (!footer.IsSupportedVersion)
                return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"不支持的 Unreal PAK 版本 {footer.VariantHint}；仅支持公开未加密的 v1–v8（含 v8A/v8B）、未冻结 v9 以及含 FullDirectoryIndex 的 v10/v11。",
                    virtualName));

            long indexBudget = Math.Min(context.Limits.MaxIndexBytes, context.Limits.MaxMemoryCacheBytes);
            byte[] indexBytes = Bytes(source, footer.IndexOffset, footer.IndexSize, indexBudget, context.CancellationToken);

            Span<byte> computedHash = stackalloc byte[Sha1HashSize];
            SHA1.HashData(indexBytes, computedHash);
            if (!CryptographicOperations.FixedTimeEquals(computedHash, footer.IndexHash))
                throw new InvalidDataException("Unreal PAK index SHA-1 hash mismatch.");

            ParsedPakIndex parsedIndex = footer.UsesDirectoryIndex
                ? UnrealPakDirectory.ParseDirectoryIndex(source, indexBytes, footer, source.Length, context)
                : ParseFlatIndex(indexBytes, footer, source.Length, context);

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["unreal.pakVersion"] = footer.Version.ToString(CultureInfo.InvariantCulture),
                ["unreal.variant"] = footer.VariantHint,
                ["unreal.indexType"] = footer.UsesDirectoryIndex ? parsedIndex.IndexType : "flat",
                ["unreal.mountPoint"] = parsedIndex.MountPoint,
                ["unreal.indexOffset"] = footer.IndexOffset.ToString(CultureInfo.InvariantCulture),
                ["unreal.indexSize"] = footer.IndexSize.ToString(CultureInfo.InvariantCulture),
                ["unreal.indexHash"] = Convert.ToHexString(footer.IndexHash),
                ["unreal.hasEncryptionKeyGuid"] = footer.HasEncryptionKeyGuid ? "true" : "false",
                ["unreal.entryCount"] = parsedIndex.Entries.Count.ToString(CultureInfo.InvariantCulture),
                ["unreal.encryptedEntryCount"] = parsedIndex.EncryptedCount.ToString(CultureInfo.InvariantCulture),
                ["unreal.deleteRecordCount"] = parsedIndex.DeleteCount.ToString(CultureInfo.InvariantCulture),
                ["entryCount"] = parsedIndex.Entries.Count.ToString(CultureInfo.InvariantCulture)
            };

            if (footer.Version == 9)
                metadata["unreal.indexIsFrozen"] = "false";

            if (footer.UsesDirectoryIndex)
            {
                metadata["unreal.directoryCount"] = parsedIndex.DirectoryCount.ToString(CultureInfo.InvariantCulture);
                metadata["unreal.encodedEntryCount"] = parsedIndex.EncodedEntryCount.ToString(CultureInfo.InvariantCulture);
                metadata["unreal.unencodedEntryCount"] = parsedIndex.UnencodedEntryCount.ToString(CultureInfo.InvariantCulture);
                metadata["unreal.hasPathHashIndex"] = parsedIndex.HasPathHashIndex ? "true" : "false";
                if (parsedIndex.PathHashSeed is ulong seed)
                    metadata["unreal.pathHashSeed"] = seed.ToString(CultureInfo.InvariantCulture);
            }

            string[] nonEmptyMethods = footer.CompressionMethods.Where(static m => m.Length > 0).ToArray();
            if (nonEmptyMethods.Length > 0)
                metadata["unreal.compressionMethods"] = string.Join(",", nonEmptyMethods);

            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new UnrealPakSession(this, virtualName, source, footer, parsedIndex.Entries, metadata)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(ex, virtualName));
        }
    }

    private static bool TryReadFooter(IBinarySource source, long maxTailBytes, out PakFooter footer)
    {
        footer = null!;
        long sourceLength = source.Length;
        if (sourceLength < MinFooterSize || maxTailBytes < MinFooterSize)
            return false;

        int readLength = (int)Math.Min(sourceLength, Math.Min(MaxFooterSize, maxTailBytes));
        Span<byte> tail = stackalloc byte[MaxFooterSize];
        Span<byte> window = tail[..readLength];
        source.ReadExactlyAt(sourceLength - readLength, window);

        foreach (var spec in FooterLayouts)
        {
            if (TryParseFooterLayout(window, sourceLength, spec, out footer))
                return true;
        }

        return false;
    }

    private static bool TryParseFooterLayout(
        ReadOnlySpan<byte> tail,
        long sourceLength,
        FooterLayoutSpec spec,
        out PakFooter footer)
    {
        footer = null!;
        if (tail.Length < spec.FooterSize)
            return false;

        ReadOnlySpan<byte> f = tail[^spec.FooterSize..];
        int p = spec.MagicOffset;
        if (BinaryPrimitives.ReadUInt32LittleEndian(f[p..]) != PakFileMagic)
            return false;

        int version = BinaryPrimitives.ReadInt32LittleEndian(f[(p + 4)..]);
        if (version < spec.MinVersion || version > spec.MaxVersion)
            return false;

        bool encryptedIndex = false;
        if (spec.HasEncryptedIndex)
        {
            byte encFlag = f[p - 1];
            if (encFlag > 1)
                return false;
            encryptedIndex = encFlag != 0;
        }

        bool hasGuid = false;
        if (spec.HasGuid)
        {
            foreach (byte b in f[..GuidSize])
            {
                if (b != 0)
                {
                    hasGuid = true;
                    break;
                }
            }
        }

        long indexOffset = BinaryPrimitives.ReadInt64LittleEndian(f[(p + 8)..]);
        long indexSize = BinaryPrimitives.ReadInt64LittleEndian(f[(p + 16)..]);
        long dataRegionEnd = sourceLength - spec.FooterSize;
        if (indexOffset < 0 || indexSize < 1 || indexOffset > dataRegionEnd || indexSize > dataRegionEnd - indexOffset)
            return false;

        byte[] indexHash = f.Slice(p + 24, Sha1HashSize).ToArray();
        int cursor = p + 24 + Sha1HashSize;

        bool isFrozen = false;
        if (spec.HasFrozenFlag)
        {
            byte frozenFlag = f[cursor++];
            if (frozenFlag > 1)
                return false;
            isFrozen = frozenFlag != 0;
        }

        long minIndexSize = encryptedIndex || isFrozen
            ? 1
            : version >= 10
                ? 32
                : 8;
        if (indexSize < minIndexSize)
            return false;

        string[] methods = spec.CompressionMethodSlots == 0
            ? []
            : new string[spec.CompressionMethodSlots];

        for (int i = 0; i < spec.CompressionMethodSlots; i++)
        {
            ReadOnlySpan<byte> slot = f.Slice(cursor, CompressionMethodNameLength);
            cursor += CompressionMethodNameLength;
            if (!TryParseCompressionMethodName(slot, out string methodName))
                return false;
            methods[i] = methodName;
        }

        string variantHint = spec.FixedVariantHint ?? $"v{version}";
        footer = new PakFooter(
            spec.FooterSize,
            version,
            variantHint,
            indexOffset,
            indexSize,
            indexHash,
            encryptedIndex,
            hasGuid,
            isFrozen,
            methods);
        return true;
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

    private static ParsedPakIndex ParseFlatIndex(
        byte[] indexBytes,
        PakFooter footer,
        long sourceLength,
        OperationContext context)
    {
        int pos = 0;
        long metadataUsed = 0;

        string mountPoint = ReadFString(indexBytes, ref pos, context.Limits.MaxMetadataBytes, ref metadataUsed);
        EnsureNoControlChars(mountPoint, "Unreal PAK mount point contains control characters.");

        Require(indexBytes.Length - pos >= 4, "Truncated Unreal PAK entry count.");
        int entryCount = I32(indexBytes, pos);
        pos += 4;
        Require(entryCount >= 0, "Negative Unreal PAK entry count.");
        if (entryCount > context.Limits.MaxEntryCount)
            throw new FormatFailure(
                DiagnosticCode.ResourceLimitExceeded,
                $"Unreal PAK entry count {entryCount} exceeds limit {context.Limits.MaxEntryCount}.");

        long dataRegionEnd = sourceLength - footer.FooterSize;
        (long Start, long End)[] reservedRanges = [(footer.IndexOffset, checked(footer.IndexOffset + footer.IndexSize))];

        var entries = new List<PakIndexEntry>(Math.Min(entryCount, 4096));
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var occupiedRanges = new List<(long Start, long End)>(Math.Min(entryCount, 4096));
        int encryptedCount = 0;
        int deleteCount = 0;

        for (int i = 0; i < entryCount; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            string rawName = ReadFString(indexBytes, ref pos, context.Limits.MaxMetadataBytes, ref metadataUsed);
            string normalizedPath = ValidateAndNormalizeEntryPath(rawName);
            metadataUsed = checked(metadataUsed + (long)normalizedPath.Length * 2L);
            if (metadataUsed > context.Limits.MaxMetadataBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK metadata exceeds configured limit.");

            if (!seenPaths.Add(normalizedPath))
                throw new FormatFailure(
                    DiagnosticCode.CollisionDetected,
                    $"Unreal PAK contains duplicate normalized entry path '{normalizedPath}'.");

            var header = ReadEntryHeader(indexBytes, ref pos, footer, inIndex: true, context.Limits, ref metadataUsed);
            var (compressionKind, compressionLabel) = ResolveCompression(header.CompressionMethodRaw, footer);

            ValidateEntryBounds(
                header,
                compressionKind,
                footer,
                dataRegionEnd,
                reservedRanges,
                occupiedRanges);

            string? unavailableReason = null;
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
            else if (compressionKind == PakCompressionKind.Unsupported)
            {
                unavailableReason = !footer.HasEntryCompressionAndFlags
                    ? $"不支持的 Unreal PAK {footer.VariantHint} 旧式压缩方法：{compressionLabel}（缺少压缩块表）。"
                    : $"不支持的 Unreal PAK 压缩方法：{compressionLabel}。";
            }

            entries.Add(new PakIndexEntry(rawName, normalizedPath, header, compressionKind, compressionLabel, unavailableReason));
        }

        Require(pos == indexBytes.Length, "Unexpected trailing bytes inside Unreal PAK index.");

        ValidateNonOverlappingRanges(
            occupiedRanges,
            context.CancellationToken,
            "Unreal PAK contains overlapping entry byte ranges.");

        return new ParsedPakIndex(mountPoint, entries, encryptedCount, deleteCount);
    }

    internal static string ReadFString(byte[] data, ref int pos, long maxMetadataBytes, ref long metadataUsed)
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

            ReadOnlySpan<byte> raw = data.AsSpan(pos, rawLength);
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

            ReadOnlySpan<byte> raw = data.AsSpan(pos, (int)byteCount);
            pos += (int)byteCount;
            Require(raw[^2] == 0 && raw[^1] == 0, "Unreal UTF-16 FString is missing trailing NUL terminator.");

            decoded = Wide.GetString(raw[..^2]);
            Require(!decoded.Contains('\0'), "Unreal UTF-16 FString contains embedded NUL character.");
        }

        metadataUsed = checked(metadataUsed + (long)decoded.Length * 2L);
        if (metadataUsed > maxMetadataBytes)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK metadata exceeds configured limit.");

        return decoded;
    }

    internal static void EnsureNoControlChars(string value, string message)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
                throw new InvalidDataException(message);
        }
    }

    internal static string ValidateAndNormalizeEntryPath(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, "Unreal PAK entry path is empty.");

        if (rawName.Any(char.IsControl))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal PAK entry path contains control characters.");

        string unified = rawName.Replace('\\', '/');
        if (unified.StartsWith('/') || unified.EndsWith('/'))
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal PAK entry path '{rawName}' must not start or end with a separator.");

        foreach (string segment in unified.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unreal PAK entry path '{rawName}' contains an invalid segment.");
        }

        var validated = SafePathValidator.NormalizeRelativePath(rawName);
        if (!validated.IsSuccess)
            throw new FormatFailure(
                DiagnosticCode.PathValidationFailed,
                validated.Error?.Message ?? $"Unreal PAK entry path '{rawName}' is invalid.");

        return validated.Value;
    }

    internal static int ComputeEntryInlineHeaderSize(PakFooter footer, uint compressionMethodRaw, int blockCount)
    {
        int size = footer.BaseEntryHeaderSize;
        if (footer.HasEntryCompressionAndFlags && compressionMethodRaw != CompressNone)
            size = checked(size + 4 + checked(blockCount * CompressedBlockRecordBytes));
        return size;
    }

    internal static ParsedEntryHeader ReadEntryHeader(
        byte[] buffer,
        ref int pos,
        PakFooter footer,
        bool inIndex,
        ResourceLimits limits,
        ref long metadataUsed)
    {
        int begin = pos;
        bool compact = footer.UsesCompactCompressionMethod;
        int prefixBytes = 24 + (compact ? 1 : 4) + (footer.HasEntryTimestamp ? 8 : 0) + Sha1HashSize;
        Require(buffer.Length - pos >= prefixBytes, "Truncated Unreal FPakEntry header.");

        long offset = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(pos, 8));
        pos += 8;
        long size = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(pos, 8));
        pos += 8;
        long uncompressedSize = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(pos, 8));
        pos += 8;
        uint compressionMethodRaw = compact ? buffer[pos] : U32(buffer, pos);
        pos += compact ? 1 : 4;
        ulong timestamp = 0;
        if (footer.HasEntryTimestamp)
        {
            timestamp = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(pos, 8));
            pos += 8;
        }
        byte[] hash = buffer.AsSpan(pos, Sha1HashSize).ToArray();
        pos += Sha1HashSize;

        Require(offset >= 0 && size >= 0 && uncompressedSize >= 0, "Negative offset or size in Unreal FPakEntry.");
        if (!inIndex)
            Require(offset == 0, "Inline Unreal FPakEntry header must record Offset = 0.");

        PakBlock[] blocks = [];
        byte flags = 0;
        uint compressionBlockSize = 0;

        if (footer.HasEntryCompressionAndFlags)
        {
            if (compressionMethodRaw != CompressNone)
            {
                Require(buffer.Length - pos >= 4, "Truncated Unreal FPakEntry compression block count.");
                int blockCount = I32(buffer, pos);
                pos += 4;
                Require(blockCount >= 0, "Negative compression block count in Unreal FPakEntry.");

                long blockBytes = (long)blockCount * CompressedBlockRecordBytes;
                Require(blockBytes <= buffer.Length - pos, "Unreal FPakEntry compression block array exceeds buffer bounds.");

                if (inIndex && blockCount > 0)
                {
                    metadataUsed = checked(metadataUsed + blockBytes);
                    if (metadataUsed > limits.MaxMetadataBytes)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK block metadata exceeds configured limit.");
                }

                if (blockCount > 0)
                {
                    blocks = new PakBlock[blockCount];
                    for (int i = 0; i < blockCount; i++)
                    {
                        long start = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(pos, 8));
                        pos += 8;
                        long end = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(pos, 8));
                        pos += 8;
                        Require(start >= 0 && end >= start, "Invalid Unreal FPakCompressedBlock range.");
                        blocks[i] = new PakBlock(start, end);
                    }
                }
            }

            Require(buffer.Length - pos >= 5, "Truncated Unreal FPakEntry flags or block size.");
            flags = buffer[pos++];
            compressionBlockSize = U32(buffer, pos);
            pos += 4;

            byte allowedFlags = footer.SupportsDeleteRecords
                ? (byte)(FlagEncrypted | FlagDeleted)
                : FlagEncrypted;
            Require((flags & ~allowedFlags) == 0, $"Unsupported flags 0x{flags:X2} in Unreal PAK {footer.VariantHint}.");
        }

        return new ParsedEntryHeader(
            offset,
            size,
            uncompressedSize,
            compressionMethodRaw,
            hash,
            blocks,
            flags,
            compressionBlockSize,
            pos - begin,
            timestamp,
            HasIndexHash: true,
            FromEncodedIndex: false);
    }

    internal static (PakCompressionKind Kind, string Label) ResolveCompression(uint rawMethod, PakFooter footer)
    {
        if (rawMethod == CompressNone)
            return (PakCompressionKind.None, "None");

        if (footer.Version >= 8)
        {
            Require(
                rawMethod <= (uint)footer.CompressionMethods.Length,
                $"Unreal PAK {footer.VariantHint} compression method index {rawMethod} is out of range.");
            string methodName = footer.CompressionMethods[(int)rawMethod - 1];
            Require(methodName.Length > 0, $"Unreal PAK {footer.VariantHint} compression method slot {rawMethod} is empty.");
            if (string.Equals(methodName, "Zlib", StringComparison.OrdinalIgnoreCase))
                return (PakCompressionKind.Zlib, methodName);
            if (string.Equals(methodName, "Gzip", StringComparison.OrdinalIgnoreCase))
                return (PakCompressionKind.Gzip, methodName);
            if (string.Equals(methodName, "LZ4", StringComparison.OrdinalIgnoreCase))
                return (PakCompressionKind.Lz4, methodName);
            if (string.Equals(methodName, "Zstd", StringComparison.OrdinalIgnoreCase))
                return (PakCompressionKind.Zstd, methodName);
            if (string.Equals(methodName, "Oodle", StringComparison.OrdinalIgnoreCase))
                return (PakCompressionKind.Oodle, methodName);
            return (PakCompressionKind.Unsupported, methodName);
        }

        uint formatBits = rawMethod & ~LegacyHintFlagsMask;
        if (!footer.HasEntryCompressionAndFlags)
        {
            return formatBits switch
            {
                CompressZlib => (PakCompressionKind.Unsupported, "Zlib"),
                CompressGzip => (PakCompressionKind.Unsupported, "Gzip"),
                CompressCustom => (PakCompressionKind.Unsupported, "Custom"),
                _ => (PakCompressionKind.Unsupported, $"0x{rawMethod:X}")
            };
        }

        return formatBits switch
        {
            CompressZlib => (PakCompressionKind.Zlib, "Zlib"),
            CompressGzip => (PakCompressionKind.Gzip, "Gzip"),
            CompressCustom => (PakCompressionKind.Oodle, "Oodle"),
            _ => (PakCompressionKind.Unsupported, $"0x{rawMethod:X}")
        };
    }

    internal static void ValidateEntryBounds(
        ParsedEntryHeader header,
        PakCompressionKind compressionKind,
        PakFooter footer,
        long dataRegionEnd,
        IReadOnlyList<(long Start, long End)> reservedRanges,
        List<(long Start, long End)> occupiedRanges)
    {
        if (header.IsDeleted)
        {
            Require(
                header.Offset == 0 &&
                header.Size == 0 &&
                header.UncompressedSize == 0 &&
                header.CompressionMethodRaw == CompressNone &&
                header.CompressionBlocks.Length == 0 &&
                header.CompressionBlockSize == 0,
                "Invalid Unreal PAK delete record.");
            return;
        }

        long headerSize = header.InlineHeaderSize;
        Require(header.Offset <= dataRegionEnd && headerSize <= dataRegionEnd - header.Offset, "Unreal FPakEntry inline header exceeds archive bounds.");
        long dataOffset = checked(header.Offset + headerSize);
        Require(header.Size <= dataRegionEnd - dataOffset, "Unreal FPakEntry payload exceeds archive bounds.");
        long payloadEnd = checked(dataOffset + header.Size);
        long effectiveEnd = payloadEnd;

        if (!footer.HasEntryCompressionAndFlags)
        {
            if (compressionKind == PakCompressionKind.None)
                Require(header.Size == header.UncompressedSize, "Uncompressed Unreal FPakEntry Size must equal UncompressedSize.");
        }
        else if (compressionKind == PakCompressionKind.None)
        {
            Require(header.CompressionBlocks.Length == 0, "Uncompressed Unreal FPakEntry must not contain compression blocks.");
            if (!header.IsEncrypted)
            {
                Require(header.Size == header.UncompressedSize, "Uncompressed Unreal FPakEntry Size must equal UncompressedSize.");
                Require(header.CompressionBlockSize == 0, "Uncompressed Unreal FPakEntry must have CompressionBlockSize = 0.");
            }
        }
        else if (header.UncompressedSize == 0)
        {
            Require(header.Size == 0 && header.CompressionBlocks.Length == 0, "Empty compressed Unreal FPakEntry must have zero size and zero blocks.");
        }
        else
        {
            Require(header.Size > 0 && header.CompressionBlocks.Length > 0, "Compressed non-empty Unreal FPakEntry must define blocks and positive size.");
            if (header.CompressionBlockSize == 0)
            {
                Require(header.CompressionBlocks.Length == 1, "CompressionBlockSize = 0 is only valid for single-block Unreal PAK entries.");
            }
            else
            {
                long expectedBlocks = checked((header.UncompressedSize - 1) / header.CompressionBlockSize + 1);
                Require(header.CompressionBlocks.Length == expectedBlocks, "Unreal FPakEntry compression block count does not match UncompressedSize and CompressionBlockSize.");
            }

            long relativeBase = footer.UsesRelativeChunkOffsets ? header.Offset : 0L;
            long prevEnd = dataOffset;
            long totalBlockBytes = 0;

            foreach (var block in header.CompressionBlocks)
            {
                long absStart = checked(relativeBase + block.Start);
                long absEnd = checked(relativeBase + block.End);
                Require(absStart >= prevEnd, "Unreal FPakCompressedBlock ranges overlap or precede entry data.");
                if (header.IsEncrypted)
                {
                    Require(absEnd <= dataRegionEnd, "Encrypted Unreal FPakCompressedBlock exceeds archive bounds.");
                    foreach (var reserved in reservedRanges)
                        EnsureDoesNotOverlap(absStart, absEnd, reserved.Start, reserved.End, "Encrypted Unreal FPakCompressedBlock overlaps index.");
                    if (absEnd > effectiveEnd)
                        effectiveEnd = absEnd;
                }
                else
                {
                    Require(absEnd <= payloadEnd, "Unreal FPakCompressedBlock exceeds entry payload range.");
                    long packedLen = absEnd - absStart;
                    Require(packedLen > 0, "Unreal FPakCompressedBlock must be non-empty.");
                    if (compressionKind == PakCompressionKind.Zlib)
                        Require(packedLen >= 6, "Unreal PAK zlib block is shorter than the minimum RFC 1950 stream.");
                    totalBlockBytes = checked(totalBlockBytes + packedLen);
                }

                prevEnd = absEnd;
            }

            if (!header.IsEncrypted)
                Require(totalBlockBytes <= header.Size, "Sum of Unreal FPakCompressedBlock lengths exceeds entry Size.");
        }

        foreach (var reserved in reservedRanges)
            EnsureDoesNotOverlap(header.Offset, effectiveEnd, reserved.Start, reserved.End, "Unreal FPakEntry overlaps archive index.");
        occupiedRanges.Add((header.Offset, effectiveEnd));
    }

    internal static void ValidateNonOverlappingRanges(
        List<(long Start, long End)> ranges,
        CancellationToken cancellationToken,
        string errorMessage)
    {
        if (ranges.Count <= 1)
            return;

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
                throw new InvalidDataException(errorMessage);
        }
    }

    internal static void EnsureDoesNotOverlap(long start, long end, long otherStart, long otherEnd, string message)
    {
        if (start < otherEnd && otherStart < end)
            throw new InvalidDataException(message);
    }

    private static void VerifyInlineHeader(
        IBinarySource source,
        PakIndexEntry entry,
        PakFooter footer,
        OperationContext context)
    {
        long inlineSize = entry.Header.InlineHeaderSize;
        byte[] inlineBytes = Bytes(source, entry.Header.Offset, inlineSize, inlineSize, context.CancellationToken);

        int pos = 0;
        long metadataIgnored = 0;
        var inlineHeader = ReadEntryHeader(inlineBytes, ref pos, footer, inIndex: false, context.Limits, ref metadataIgnored);
        Require(pos == inlineBytes.Length, "Inline Unreal FPakEntry header length mismatch.");

        var idx = entry.Header;
        bool hashMatches = !idx.HasIndexHash || CryptographicOperations.FixedTimeEquals(inlineHeader.Hash, idx.Hash);
        Require(
            inlineHeader.Size == idx.Size &&
            inlineHeader.UncompressedSize == idx.UncompressedSize &&
            inlineHeader.CompressionMethodRaw == idx.CompressionMethodRaw &&
            inlineHeader.Timestamp == idx.Timestamp &&
            inlineHeader.Flags == idx.Flags &&
            inlineHeader.CompressionBlockSize == idx.CompressionBlockSize &&
            hashMatches &&
            inlineHeader.CompressionBlocks.AsSpan().SequenceEqual(idx.CompressionBlocks),
            $"Inline Unreal FPakEntry header mismatch for '{entry.NormalizedPath}'.");
    }

    private static byte[] DecompressCompressedEntry(
        IBinarySource source,
        PakIndexEntry entry,
        PakFooter footer,
        OperationContext context)
    {
        var header = entry.Header;
        if (header.UncompressedSize == 0)
            return [];

        long memoryBudget = Math.Min(context.Limits.MaxExtractionBytes, context.Limits.MaxMemoryCacheBytes);
        int outputLength = Size(header.UncompressedSize, memoryBudget);
        Size(header.Size, context.Limits.MaxExtractionBytes);

        byte[] output = new byte[outputLength];
        byte[]? packedBuffer = null;
        long relativeBase = footer.UsesRelativeChunkOffsets ? header.Offset : 0L;
        int outOffset = 0;

        for (int i = 0; i < header.CompressionBlocks.Length; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            var block = header.CompressionBlocks[i];
            long absStart = checked(relativeBase + block.Start);
            long absEnd = checked(relativeBase + block.End);
            long packedLength = absEnd - absStart;
            int expectedLength = header.CompressionBlockSize == 0
                ? outputLength
                : (int)Math.Min(header.CompressionBlockSize, outputLength - outOffset);

            Require(packedLength > 0 && expectedLength > 0, $"Invalid compressed block {i} in Unreal PAK entry '{entry.NormalizedPath}'.");
            int packedLenInt = Size(packedLength, context.Limits.MaxMemoryCacheBytes);
            if (packedBuffer is null || packedBuffer.Length < packedLenInt)
                packedBuffer = new byte[packedLenInt];

            Bounds(absStart, packedLenInt, source.Length);
            source.ReadExactlyAt(absStart, packedBuffer.AsSpan(0, packedLenInt));

            Span<byte> dstSpan = output.AsSpan(outOffset, expectedLength);
            switch (entry.CompressionKind)
            {
                case PakCompressionKind.Zlib:
                    UnrealCompression.DecompressZlibBlock(packedBuffer, packedLenInt, dstSpan, entry.NormalizedPath, i, context.CancellationToken);
                    break;
                case PakCompressionKind.Gzip:
                    UnrealCompression.DecompressGzipBlock(packedBuffer, packedLenInt, dstSpan, entry.NormalizedPath, i, context.CancellationToken);
                    break;
                case PakCompressionKind.Lz4:
                    UnrealCompression.DecompressLz4Block(packedBuffer.AsSpan(0, packedLenInt), dstSpan, entry.NormalizedPath, i, context.CancellationToken);
                    break;
                case PakCompressionKind.Zstd:
                    UnrealCompression.DecompressZstdBlock(packedBuffer, packedLenInt, dstSpan, entry.NormalizedPath, i, context.CancellationToken);
                    break;
                case PakCompressionKind.Oodle:
                    UnrealCompression.DecompressOodleBlock(packedBuffer.AsSpan(0, packedLenInt), dstSpan, entry.NormalizedPath, i, context);
                    break;
                default:
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"不支持的 Unreal PAK 压缩方法：{entry.CompressionLabel}。");
            }

            outOffset += expectedLength;
        }

        Require(outOffset == outputLength, $"Decompressed length mismatch for Unreal PAK entry '{entry.NormalizedPath}'.");
        return output;
    }

    private sealed class UnrealPakSession(
        UnrealPakArchiveFormat format,
        string sourceName,
        IBinarySource source,
        PakFooter footer,
        List<PakIndexEntry> entries,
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

                ArchiveEntryCapabilities capabilities;
                if (item.Header.IsEncrypted)
                    capabilities = ArchiveEntryCapabilities.Protected;
                else if (item.UnavailableReason is not null)
                    capabilities = ArchiveEntryCapabilities.None;
                else
                    capabilities = ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess;

                var entryMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["unreal.compression"] = item.CompressionLabel
                };
                if (item.Header.HasIndexHash)
                    entryMeta["unreal.hash"] = Convert.ToHexString(item.Header.Hash);
                if (footer.UsesDirectoryIndex)
                    entryMeta["unreal.entryEncoding"] = item.Header.FromEncodedIndex ? "encoded" : (item.Header.IsDeleted && !item.Header.HasIndexHash ? "invalidLocation" : "unencoded");
                if (item.Header.IsEncrypted)
                    entryMeta["unreal.encrypted"] = "true";
                if (item.Header.IsDeleted)
                    entryMeta["unreal.deleted"] = "true";
                if (item.CompressionKind != PakCompressionKind.None && item.Header.CompressionBlocks.Length > 0)
                {
                    entryMeta["unreal.blockCount"] = item.Header.CompressionBlocks.Length.ToString(CultureInfo.InvariantCulture);
                    entryMeta["unreal.blockSize"] = item.Header.CompressionBlockSize.ToString(CultureInfo.InvariantCulture);
                }
                if (item.UnavailableReason is not null)
                    entryMeta["unavailableReason"] = item.UnavailableReason;

                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    item.OriginalName,
                    item.NormalizedPath,
                    item.Header.Size,
                    item.Header.UncompressedSize,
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

                if (item.Header.IsEncrypted)
                    return ValueTask.FromResult(Result<IBinarySource>.Fail(
                        DiagnosticCode.ProtectedResource,
                        $"Unreal PAK 条目 '{item.NormalizedPath}' 已加密，不支持解密或提取。",
                        sourceName));

                if (item.Header.IsDeleted)
                    return ValueTask.FromResult(Result<IBinarySource>.Fail(
                        DiagnosticCode.UnsupportedVariant,
                        item.UnavailableReason ?? $"Unreal PAK 条目 '{item.NormalizedPath}' 是补丁删除记录（DeleteRecord），不含可提取数据。",
                        sourceName));

                if (item.CompressionKind == PakCompressionKind.Unsupported)
                    return ValueTask.FromResult(Result<IBinarySource>.Fail(
                        DiagnosticCode.UnsupportedVariant,
                        item.UnavailableReason ?? $"Unreal PAK 条目 '{item.NormalizedPath}' 使用不支持的压缩方法：{item.CompressionLabel}。",
                        sourceName));

                if (item.Header.UncompressedSize > context.Limits.MaxExtractionBytes ||
                    item.Header.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Unreal PAK entry exceeds extraction budget.");

                VerifyInlineHeader(source, item, footer, context);

                IBinarySource result = item.CompressionKind == PakCompressionKind.None
                    ? source.SliceChecked(item.DataOffset, item.Header.Size)
                    : new MemoryBinarySource(DecompressCompressedEntry(source, item, footer, context));

                return ValueTask.FromResult(Result<IBinarySource>.Ok(result));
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

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? source.DisposeAsync()
            : ValueTask.CompletedTask;
    }
}
