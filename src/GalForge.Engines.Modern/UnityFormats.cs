using System.Buffers.Binary;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Engines.Modern;

/// <summary>
/// Read-only archive adapter for standard UnityFS AssetBundles (.bundle / .unity3d)
/// powered by AssetsTools.NET (MIT). Pre-validates header metadata sizes BEFORE calling the library,
/// bounds actual unpacked output bytes, reparses unpacked bundles for accurate payload offsets,
/// and guarantees deterministic cleanup on every failure path.
/// </summary>
public sealed class UnityBundleArchiveFormat : IArchiveFormat
{
    public string FormatId => "archive.unity.bundle";
    public string DisplayName => "UnityFS AssetBundle";
    public string EngineFamily => "Unity";
    public IReadOnlyList<string> KnownExtensions => [".bundle", ".unity3d"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 16) return FormatProbeResult.NoMatch(FormatId);
        string sig = source.ReadAsciiZ(0, 16);
        if (sig is "UnityFS" or "UnityWeb" or "UnityRaw")
        {
            return new FormatProbeResult(FormatId, 0.99, [$"Unity bundle magic '{sig}'"], VariantHint: sig);
        }

        int scanLen = (int)Math.Min(source.Length, 256);
        if (scanLen > 16)
        {
            byte[] head = source.ReadBytesAt(0, scanLen);
            int idx = head.AsSpan().IndexOf("UnityFS\0"u8);
            if (idx > 0)
            {
                return new FormatProbeResult(
                    FormatId,
                    0.70,
                    [$"Shifted UnityFS signature detected at offset 0x{idx:X}"],
                    IsProtected: true,
                    VariantHint: $"shifted@{idx}");
            }
        }

        return FormatProbeResult.NoMatch(FormatId);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var probe = Probe(virtualName, source, context.Limits);
        if (probe.IsProtected)
        {
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.ProtectedResource,
                $"Unity bundle '{virtualName}' appears to have a non-standard/obfuscated header ({probe.VariantHint}).",
                virtualName);
        }

        if (!probe.IsMatch)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid Unity bundle signature.", virtualName);
        }

        // Pre-validate UnityFS header metadata budgets BEFORE AssetsTools.NET allocates metadata buffers!
        if (probe.VariantHint == "UnityFS")
        {
            var pre = TryPreValidateUnityFsHeader(source, context.Limits);
            if (!pre.IsSuccess)
            {
                return pre.MapFailure<IArchiveSession>();
            }
        }

        string? tempFile = null;
        string? unpackedTempFile = null;
        AssetsManager? manager = null;
        AssetsManager? unpackedManager = null;
        MemoryStream? sourceMem = null;
        FileStream? tempFileStream = null;
        MemoryStream? unpackedMem = null;
        FileStream? unpackedFileStream = null;
        bool ownershipTransferred = false;

        try
        {
            manager = new AssetsManager();
            BundleFileInstance bunInst;
            long inMemoryLimit = Math.Min(64L * 1024 * 1024, context.Limits.MaxMemoryCacheBytes);

            if (source.Length <= inMemoryLimit)
            {
                byte[] buf = await source.ReadAllBytesBoundedAsync(inMemoryLimit, context.CancellationToken).ConfigureAwait(false);
                sourceMem = new MemoryStream(buf, writable: false);
                bunInst = manager.LoadBundleFile(sourceMem, virtualName, unpackIfPacked: false);
            }
            else
            {
                if (source.Length > context.Limits.MaxTempDiskBytes)
                {
                    return Result<IArchiveSession>.Fail(
                        DiagnosticCode.ResourceLimitExceeded,
                        $"Unity bundle ({source.Length} bytes) exceeds MaxTempDiskBytes ({context.Limits.MaxTempDiskBytes}).",
                        virtualName);
                }

                string baseTmp = context.TempDirectory ?? Path.GetTempPath();
                Directory.CreateDirectory(baseTmp);
                tempFile = Path.Combine(baseTmp, $"galforge-unity-{Guid.NewGuid():N}.bundle");
                await CopyBoundedToFileAsync(source, tempFile, context.Limits.MaxTempDiskBytes, context.CancellationToken).ConfigureAwait(false);
                // Open the stream explicitly so failure cleanup can always close it even if LoadBundleFile throws before registration.
                tempFileStream = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                bunInst = manager.LoadBundleFile(tempFileStream, virtualName, unpackIfPacked: false);
            }

            long totalDecompressed = 0;
            bool anyCompressed = false;
            bool isUnityFs = probe.VariantHint == "UnityFS";
            long blockOffset = isUnityFs ? bunInst.file.Header.GetFileDataOffset() : 0;
            if (isUnityFs && (blockOffset < 0 || blockOffset > source.Length))
            {
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.MalformedData,
                    "UnityFS data block offset exceeds source length.",
                    virtualName);
            }

            long maxDataDictBytes = Math.Min(Math.Min(context.Limits.MaxExtractionBytes, context.Limits.MaxMemoryCacheBytes), 32L * 1024 * 1024);
            var blocks = bunInst.file.BlockAndDirInfo?.BlockInfos;
            if (blocks is not null)
            {
                foreach (var blk in blocks)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    uint blkCompType = (uint)(blk.Flags & 0x3F);
                    if (blkCompType != 0) anyCompressed = true;
                    if (isUnityFs)
                    {
                        if (blk.CompressedSize > source.Length - blockOffset)
                        {
                            return Result<IArchiveSession>.Fail(
                                DiagnosticCode.MalformedData,
                                "UnityFS data block extends beyond source length.",
                                virtualName);
                        }

                        if (blkCompType == 1)
                        {
                            if (blk.CompressedSize < 5)
                            {
                                return Result<IArchiveSession>.Fail(
                                    DiagnosticCode.MalformedData,
                                    "UnityFS LZMA data block is truncated.",
                                    virtualName);
                            }

                            byte[] props5 = source.ReadBytesAt(blockOffset, 5);
                            var lzmaCheck = ValidateLzmaProperties(props5, maxDataDictBytes, "UnityFS LZMA data block");
                            if (!lzmaCheck.IsSuccess)
                            {
                                return lzmaCheck.MapFailure<IArchiveSession>();
                            }
                        }

                        blockOffset = checked(blockOffset + blk.CompressedSize);
                    }

                    totalDecompressed = checked(totalDecompressed + blk.DecompressedSize);
                    if (totalDecompressed > context.Limits.MaxExtractionBytes)
                    {
                        return Result<IArchiveSession>.Fail(
                            DiagnosticCode.ResourceLimitExceeded,
                            $"Unity bundle decompressed size exceeds MaxExtractionBytes ({context.Limits.MaxExtractionBytes}).",
                            virtualName);
                    }
                }
            }

            var dirInfos = bunInst.file.BlockAndDirInfo?.DirectoryInfos;
            if (dirInfos is null || dirInfos.Count > context.Limits.MaxEntryCount)
            {
                return Result<IArchiveSession>.Fail(
                    dirInfos is null ? DiagnosticCode.MalformedData : DiagnosticCode.ResourceLimitExceeded,
                    dirInfos is null ? "Unity bundle missing directory info." : "Unity bundle entry count exceeds limit.",
                    virtualName);
            }

            AssetsManager activeManager = manager;
            BundleFileInstance activeBundle = bunInst;

            if (anyCompressed)
            {
                // Account for headers, directory metadata, and alignment overhead alongside block payload.
                long maxMetadataAllowance = Math.Min(context.Limits.MaxIndexBytes, 16L * 1024 * 1024);
                long maxUnpackedTotal = checked(totalDecompressed + maxMetadataAllowance);

                if (maxUnpackedTotal <= inMemoryLimit)
                {
                    unpackedMem = new MemoryStream();
                    using (var bounded = new BoundedWriteStream(unpackedMem, inMemoryLimit))
                    {
                        bunInst.file.Unpack(new AssetsFileWriter(bounded));
                    }

                    unpackedMem.Position = 0;
                    unpackedManager = new AssetsManager();
                    activeBundle = unpackedManager.LoadBundleFile(unpackedMem, virtualName, unpackIfPacked: false);
                    activeManager = unpackedManager;
                    manager.UnloadAll();
                    manager = null;
                    sourceMem?.Dispose();
                    sourceMem = null;
                    tempFileStream?.Dispose();
                    tempFileStream = null;
                    CleanupTemp(tempFile);
                    tempFile = null;
                }
                else
                {
                    long remainingTemp = context.Limits.MaxTempDiskBytes - (tempFile is not null ? source.Length : 0);
                    if (remainingTemp <= 0 || totalDecompressed > remainingTemp)
                    {
                        return Result<IArchiveSession>.Fail(
                            DiagnosticCode.ResourceLimitExceeded,
                            $"Unity bundle unpacked output exceeds available temp storage budget ({remainingTemp}).",
                            virtualName);
                    }

                    long writeBudget = Math.Min(remainingTemp, maxUnpackedTotal);
                    string baseTmp = context.TempDirectory ?? Path.GetTempPath();
                    Directory.CreateDirectory(baseTmp);
                    unpackedTempFile = Path.Combine(baseTmp, $"galforge-unity-u-{Guid.NewGuid():N}.bundle");
                    unpackedFileStream = new FileStream(unpackedTempFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    using (var bounded = new BoundedWriteStream(unpackedFileStream, writeBudget))
                    {
                        bunInst.file.Unpack(new AssetsFileWriter(bounded));
                    }

                    unpackedFileStream.Position = 0;
                    unpackedManager = new AssetsManager();
                    activeBundle = unpackedManager.LoadBundleFile(unpackedFileStream, virtualName, unpackIfPacked: false);
                    activeManager = unpackedManager;
                    manager.UnloadAll();
                    manager = null;
                    tempFileStream?.Dispose();
                    tempFileStream = null;
                    CleanupTemp(tempFile);
                    tempFile = null;
                }
            }

            var activeDirs = activeBundle.file.BlockAndDirInfo?.DirectoryInfos;
            if (activeDirs is null || activeDirs.Count > context.Limits.MaxEntryCount)
            {
                return Result<IArchiveSession>.Fail(
                    activeDirs is null ? DiagnosticCode.MalformedData : DiagnosticCode.ResourceLimitExceeded,
                    activeDirs is null ? "Unpacked Unity bundle missing directory info." : "Unpacked Unity bundle entry count exceeds limit.",
                    virtualName);
            }
            var entries = new List<UnityEntry>(activeDirs.Count);
            for (int i = 0; i < activeDirs.Count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var dir = activeDirs[i];
                var caps = ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess;
                if ((dir.Flags & 4) != 0) caps |= ArchiveEntryCapabilities.NestedArchive;
                entries.Add(new UnityEntry(
                    new ArchiveEntry(
                        new ArchiveEntryId(entries.Count + 1),
                        dir.Name,
                        dir.Name.Replace('\\', '/'),
                        dir.DecompressedSize,
                        dir.DecompressedSize,
                        caps,
                        Metadata: new Dictionary<string, string> { ["unity.dirIndex"] = i.ToString() }),
                    i,
                    dir.Offset,
                    dir.DecompressedSize));
            }

            var session = new UnityBundleSession(
                virtualName, source, activeManager, activeBundle, entries, sourceMem, tempFileStream, unpackedMem, unpackedFileStream, tempFile, unpackedTempFile);
            ownershipTransferred = true;
            return Result<IArchiveSession>.Ok(session);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ResourceLimitExceededException ex)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.ResourceLimitExceeded, ex.Message, virtualName);
        }
        catch (OverflowException)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.ResourceLimitExceeded, "Unity bundle block size overflows 64-bit integer.", virtualName);
        }
        catch (Exception ex)
        {
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"Failed to open Unity bundle '{virtualName}': {ex.Message}",
                virtualName);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                unpackedManager?.UnloadAll();
                manager?.UnloadAll();
                unpackedFileStream?.Dispose();
                tempFileStream?.Dispose();
                unpackedMem?.Dispose();
                sourceMem?.Dispose();
                CleanupTemp(tempFile);
                CleanupTemp(unpackedTempFile);
            }
        }
    }

    public static Result TryPreValidateUnityFsHeader(IBinarySource source, ResourceLimits limits)
    {
        try
        {
            long pos = 0;
            if (!TrySkipAsciiZ(source, ref pos, 16, out string sig) || sig != "UnityFS")
                return Result.Fail(DiagnosticCode.MalformedData, "Invalid UnityFS header signature.");

            if (source.Length - pos < 4) return Result.Fail(DiagnosticCode.MalformedData, "Truncated UnityFS version.");
            uint formatVersion = source.ReadUInt32BE(pos);
            pos += 4;

            if (!TrySkipAsciiZ(source, ref pos, 64, out string genVer) || !TrySkipAsciiZ(source, ref pos, 64, out string engVer))
                return Result.Fail(DiagnosticCode.MalformedData, "Invalid UnityFS version strings.");

            // size(8) + compressedBlocksInfoSize(4) + uncompressedBlocksInfoSize(4) + flags(4) = 20 bytes
            if (source.Length - pos < 20)
                return Result.Fail(DiagnosticCode.MalformedData, "Truncated UnityFS header metadata.");

            ulong declaredSizeU = source.ReadUInt64BE(pos);
            long declaredSize = declaredSizeU <= long.MaxValue ? (long)declaredSizeU : -1;
            uint compBlocksInfo = source.ReadUInt32BE(pos + 8);
            uint uncompBlocksInfo = source.ReadUInt32BE(pos + 12);
            uint flags = source.ReadUInt32BE(pos + 16);

            if (declaredSize <= 0 || declaredSize > source.Length)
                return Result.Fail(DiagnosticCode.MalformedData, $"UnityFS declared size ({declaredSize}) exceeds source length ({source.Length}).");

            long metaCap = Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes);
            uint compType = flags & 0x3F;
            if (compType > 3)
                return Result.Fail(DiagnosticCode.UnsupportedVariant, $"Unsupported UnityFS blocks info compression type {compType}.");

            if (compType == 1)
            {
                long lzmaCap = Math.Min(metaCap, 4L * 1024 * 1024);
                if (compBlocksInfo > lzmaCap || uncompBlocksInfo > lzmaCap)
                    return Result.Fail(
                        DiagnosticCode.ResourceLimitExceeded,
                        $"UnityFS LZMA blocks info metadata ({compBlocksInfo}/{uncompBlocksInfo} bytes) exceeds limit ({lzmaCap}).");
            }
            else if (compBlocksInfo > metaCap || uncompBlocksInfo > metaCap)
            {
                return Result.Fail(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"UnityFS blocks info metadata ({compBlocksInfo}/{uncompBlocksInfo} bytes) exceeds limit ({metaCap}).");
            }

            // Compute exact blocksInfo offset matching AssetsTools.NET 3.0.6 AssetBundleHeader.GetBundleInfoOffset.
            long blocksInfoOffset;
            if ((flags & 0x80) != 0)
            {
                blocksInfoOffset = declaredSize - compBlocksInfo;
            }
            else
            {
                long baseHeader = genVer.Length + engVer.Length + 26L;
                long rawOffset = (flags & 0x100) != 0 ? baseHeader + 10L : baseHeader + sig.Length + 1L;
                blocksInfoOffset = formatVersion >= 7 ? (rawOffset + 15L) & ~15L : rawOffset;
            }

            if (blocksInfoOffset < 0 || blocksInfoOffset > source.Length || compBlocksInfo > source.Length - blocksInfoOffset)
                return Result.Fail(DiagnosticCode.MalformedData, "UnityFS blocks info range exceeds file length.");

            if (uncompBlocksInfo < 24)
                return Result.Fail(DiagnosticCode.MalformedData, "UnityFS blocks info is truncated.");

            byte[] compBytes = source.ReadBytesAt(blocksInfoOffset, (int)compBlocksInfo);
            byte[] blocksInfo;
            if (compType == 0)
            {
                if (compBlocksInfo != uncompBlocksInfo)
                    return Result.Fail(DiagnosticCode.MalformedData, "Uncompressed UnityFS blocks info size mismatch.");
                blocksInfo = compBytes;
            }
            else if (compType == 1)
            {
                if (compBytes.Length < 5)
                    return Result.Fail(DiagnosticCode.MalformedData, "UnityFS LZMA blocks info is truncated.");

                var lzmaCheck = ValidateLzmaProperties(compBytes.AsSpan(0, 5), Math.Min(metaCap, 16L * 1024 * 1024), "UnityFS LZMA blocks info");
                if (!lzmaCheck.IsSuccess) return lzmaCheck;

                try
                {
                    using var inMs = new MemoryStream(compBytes, 5, compBytes.Length - 5, writable: false);
                    using var outMs = new MemoryStream((int)uncompBlocksInfo);
                    using (var bounded = new BoundedWriteStream(outMs, uncompBlocksInfo))
                    {
                        var decoder = new SevenZip.Compression.LZMA.Decoder();
                        decoder.SetDecoderProperties(compBytes[..5]);
                        decoder.Code(inMs, bounded, compBytes.Length - 5, uncompBlocksInfo, progress: null);
                    }

                    if (outMs.Length != uncompBlocksInfo)
                        return Result.Fail(DiagnosticCode.MalformedData, $"UnityFS blocks info LZMA output length mismatch ({outMs.Length} != {uncompBlocksInfo}).");

                    blocksInfo = outMs.ToArray();
                }
                catch (ResourceLimitExceededException ex)
                {
                    return Result.Fail(DiagnosticCode.ResourceLimitExceeded, ex.Message);
                }
                catch (Exception ex)
                {
                    return Result.Fail(DiagnosticCode.MalformedData, $"Malformed UnityFS LZMA blocks info: {ex.Message}");
                }
            }
            else
            {
                blocksInfo = new byte[uncompBlocksInfo];
                var lz4Res = DecompressLz4Block(compBytes, blocksInfo);
                if (!lz4Res.IsSuccess) return lz4Res;
            }

            const int MaxBlockCount = 65536;
            int blockCountRaw = BinaryPrimitives.ReadInt32BigEndian(blocksInfo.AsSpan(16, 4));
            if (blockCountRaw < 0)
                return Result.Fail(DiagnosticCode.MalformedData, $"UnityFS negative block count ({blockCountRaw}).");
            if (blockCountRaw > MaxBlockCount)
                return Result.Fail(DiagnosticCode.ResourceLimitExceeded, $"UnityFS block count ({blockCountRaw}) exceeds limit ({MaxBlockCount}).");
            if ((long)blockCountRaw * 10 > blocksInfo.Length - 24)
                return Result.Fail(DiagnosticCode.MalformedData, "UnityFS block table exceeds blocks info length.");

            long totalDecompressed = 0;
            int cursor = 20;
            for (int i = 0; i < blockCountRaw; i++, cursor += 10)
            {
                uint blkDecomp = BinaryPrimitives.ReadUInt32BigEndian(blocksInfo.AsSpan(cursor, 4));
                totalDecompressed = checked(totalDecompressed + blkDecomp);
                if (totalDecompressed > limits.MaxExtractionBytes)
                    return Result.Fail(
                        DiagnosticCode.ResourceLimitExceeded,
                        $"UnityFS declared decompressed payload exceeds MaxExtractionBytes ({limits.MaxExtractionBytes}).");
            }

            int dirCountRaw = BinaryPrimitives.ReadInt32BigEndian(blocksInfo.AsSpan(cursor, 4));
            if (dirCountRaw < 0)
                return Result.Fail(DiagnosticCode.MalformedData, $"UnityFS negative directory count ({dirCountRaw}).");
            if (dirCountRaw > limits.MaxEntryCount)
                return Result.Fail(DiagnosticCode.ResourceLimitExceeded, $"UnityFS directory count ({dirCountRaw}) exceeds limit ({limits.MaxEntryCount}).");
            if ((long)dirCountRaw * 21 > blocksInfo.Length - (24L + (long)blockCountRaw * 10))
                return Result.Fail(DiagnosticCode.MalformedData, "UnityFS directory table exceeds blocks info length.");

            cursor += 4;
            for (int i = 0; i < dirCountRaw; i++)
            {
                if (blocksInfo.Length - cursor < 21)
                    return Result.Fail(DiagnosticCode.MalformedData, "UnityFS directory entry is truncated.");
                cursor += 20; // Offset(8) + DecompressedSize(8) + Flags(4)
                int zeroPos = Array.IndexOf(blocksInfo, (byte)0, cursor);
                if (zeroPos < 0)
                    return Result.Fail(DiagnosticCode.MalformedData, "UnityFS directory entry name is not null-terminated within blocks info.");
                cursor = zeroPos + 1;
            }

            return Result.Ok();
        }
        catch (Exception ex) when (ex is EndOfStreamException or OverflowException or ArgumentOutOfRangeException)
        {
            return Result.Fail(DiagnosticCode.MalformedData, $"Malformed UnityFS header: {ex.Message}");
        }
    }

    private static Result ValidateLzmaProperties(ReadOnlySpan<byte> props5, long maxDictBytes, string contextLabel)
    {
        if (props5.Length < 5)
            return Result.Fail(DiagnosticCode.MalformedData, $"{contextLabel} properties header is truncated.");

        byte d = props5[0];
        if (d >= 225)
            return Result.Fail(DiagnosticCode.MalformedData, $"{contextLabel} has invalid LZMA properties byte ({d}).");

        int lc = d % 9;
        int rem = d / 9;
        int lp = rem % 5;
        if (lc + lp > 6)
            return Result.Fail(DiagnosticCode.ResourceLimitExceeded, $"{contextLabel} LZMA literal context (lc={lc}, lp={lp}) exceeds safe limit (lc+lp<=6).");

        uint dictSize = BinaryPrimitives.ReadUInt32LittleEndian(props5.Slice(1, 4));
        long effectiveMaxDict = Math.Min(Math.Max(0L, maxDictBytes), int.MaxValue);
        if (dictSize > (ulong)effectiveMaxDict)
            return Result.Fail(
                DiagnosticCode.ResourceLimitExceeded,
                $"{contextLabel} LZMA dictionary size ({dictSize} bytes) exceeds limit ({effectiveMaxDict}).");

        return Result.Ok();
    }

    private static Result DecompressLz4Block(ReadOnlySpan<byte> src, byte[] dst)
    {
        int srcPos = 0;
        int dstPos = 0;

        while (srcPos < src.Length)
        {
            byte token = src[srcPos++];
            int litLen = token >> 4;
            if (litLen == 15)
            {
                byte b;
                do
                {
                    if (srcPos >= src.Length)
                        return Result.Fail(DiagnosticCode.MalformedData, "Truncated LZ4 literal length in UnityFS blocks info.");
                    b = src[srcPos++];
                    if (litLen > int.MaxValue - b)
                        return Result.Fail(DiagnosticCode.MalformedData, "LZ4 literal length overflow in UnityFS blocks info.");
                    litLen += b;
                } while (b == 255);
            }

            if (litLen > src.Length - srcPos || litLen > dst.Length - dstPos)
                return Result.Fail(DiagnosticCode.MalformedData, "LZ4 literals exceed bounds in UnityFS blocks info.");

            src.Slice(srcPos, litLen).CopyTo(dst.AsSpan(dstPos, litLen));
            srcPos += litLen;
            dstPos += litLen;

            if (srcPos >= src.Length) break;

            if (src.Length - srcPos < 2)
                return Result.Fail(DiagnosticCode.MalformedData, "Truncated LZ4 match offset in UnityFS blocks info.");
            int offset = src[srcPos] | (src[srcPos + 1] << 8);
            srcPos += 2;
            if (offset == 0 || offset > dstPos)
                return Result.Fail(DiagnosticCode.MalformedData, "Invalid LZ4 match offset in UnityFS blocks info.");

            int matchLen = (token & 0x0F) + 4;
            if ((token & 0x0F) == 15)
            {
                byte b;
                do
                {
                    if (srcPos >= src.Length)
                        return Result.Fail(DiagnosticCode.MalformedData, "Truncated LZ4 match length in UnityFS blocks info.");
                    b = src[srcPos++];
                    if (matchLen > int.MaxValue - b)
                        return Result.Fail(DiagnosticCode.MalformedData, "LZ4 match length overflow in UnityFS blocks info.");
                    matchLen += b;
                } while (b == 255);
            }

            if (matchLen > dst.Length - dstPos)
                return Result.Fail(DiagnosticCode.MalformedData, "LZ4 match exceeds output bounds in UnityFS blocks info.");

            for (int i = 0; i < matchLen; i++)
            {
                dst[dstPos] = dst[dstPos - offset];
                dstPos++;
            }
        }

        return dstPos == dst.Length
            ? Result.Ok()
            : Result.Fail(DiagnosticCode.MalformedData, $"UnityFS blocks info LZ4 output length mismatch ({dstPos} != {dst.Length}).");
    }

    private static bool TrySkipAsciiZ(IBinarySource source, ref long pos, int maxLen, out string text)
    {
        text = string.Empty;
        if (pos < 0 || pos >= source.Length) return false;
        int avail = (int)Math.Min(source.Length - pos, maxLen);
        byte[] buf = source.ReadBytesAt(pos, avail);
        int zero = Array.IndexOf(buf, (byte)0);
        if (zero < 0) return false;
        // Reject non-ASCII bytes so byte offset calculation always matches UTF-8 string lengths in AssetsTools.NET.
        for (int i = 0; i < zero; i++)
        {
            if (buf[i] >= 0x80) return false;
        }
        text = Encoding.ASCII.GetString(buf, 0, zero);
        pos += zero + 1;
        return true;
    }

    private static async ValueTask CopyBoundedToFileAsync(IBinarySource source, string destPath, long maxBytes, CancellationToken ct)
    {
        byte[] buffer = new byte[81920];
        long written = 0;
        await using var src = source.OpenRead();
        await using var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        while (true)
        {
            int n = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0) break;
            if (n > maxBytes - written) throw new ResourceLimitExceededException("Unity bundle temp copy exceeds MaxTempDiskBytes.");
            written += n;
            await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        await dst.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void CleanupTemp(string? path)
    {
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }

    private sealed class ResourceLimitExceededException(string message) : IOException(message);

    private sealed class BoundedWriteStream(Stream inner, long maxBytes) : Stream
    {
        private long _highWater;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set
            {
                if (value < 0 || value > maxBytes)
                    throw new ResourceLimitExceededException($"UnityFS unpack position ({value}) exceeds budget ({maxBytes}).");
                inner.Position = value;
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            long end = checked(inner.Position + count);
            if (end > maxBytes)
                throw new ResourceLimitExceededException($"UnityFS unpack output exceeds budget ({maxBytes} bytes).");
            inner.Write(buffer, offset, count);
            if (end > _highWater) _highWater = end;
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(inner.Position + offset),
                SeekOrigin.End => checked(inner.Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0 || target > maxBytes)
                throw new ResourceLimitExceededException($"UnityFS unpack seek ({target}) exceeds budget ({maxBytes}).");
            return inner.Seek(offset, origin);
        }

        public override void SetLength(long value)
        {
            if (value > maxBytes)
                throw new ResourceLimitExceededException($"UnityFS unpack length ({value}) exceeds budget ({maxBytes}).");
            inner.SetLength(value);
        }
    }

    private sealed record UnityEntry(ArchiveEntry Entry, int DirIndex, long Offset, long Size);

    private sealed class UnityBundleSession(
        string sourceName,
        IBinarySource owner,
        AssetsManager manager,
        BundleFileInstance bunInst,
        List<UnityEntry> entries,
        MemoryStream? sourceMem,
        FileStream? tempFileStream,
        MemoryStream? unpackedMem,
        FileStream? unpackedFileStream,
        string? tempFile,
        string? unpackedTempFile) : IArchiveSession
    {
        public string FormatId => "archive.unity.bundle";
        public string EngineFamily => "Unity";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["unity.signature"] = bunInst.file.Header.Signature ?? "",
            ["unity.version"] = bunInst.file.Header.EngineVersion ?? "",
            ["entryCount"] = entries.Count.ToString()
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            foreach (var e in entries)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                yield return e.Entry;
            }
            await Task.CompletedTask;
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            int idx = (int)entryId.Value - 1;
            if (idx < 0 || idx >= entries.Count)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Entry {entryId} not found."));

            var item = entries[idx];
            if (item.Size < 0 || item.Size > context.Limits.MaxMemoryCacheBytes || item.Size > int.MaxValue)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.ResourceLimitExceeded, "Unity bundle entry exceeds memory cache limit."));

            try
            {
                byte[] bytes = ReadBundleEntryBytes(bunInst, item.DirIndex);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new InMemorySliceSource(bytes)));
            }
            catch (Exception ex)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MalformedData, ex.Message, item.Entry.NormalizedPath));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(entry.OpenRead());
        }

        public async ValueTask DisposeAsync()
        {
            manager.UnloadAll();
            unpackedFileStream?.Dispose();
            tempFileStream?.Dispose();
            unpackedMem?.Dispose();
            sourceMem?.Dispose();
            CleanupTemp(tempFile);
            CleanupTemp(unpackedTempFile);
            await owner.DisposeAsync().ConfigureAwait(false);
        }

        private static byte[] ReadBundleEntryBytes(BundleFileInstance bun, int index)
        {
            var dir = bun.file.BlockAndDirInfo.DirectoryInfos[index];
            var reader = bun.file.DataReader;
            lock (reader)
            {
                if (dir.Offset < 0 || dir.DecompressedSize < 0 ||
                    dir.Offset > reader.BaseStream.Length || dir.DecompressedSize > reader.BaseStream.Length - dir.Offset)
                {
                    throw new InvalidDataException($"Bundle entry '{dir.Name}' exceeds unpacked stream bounds.");
                }
                reader.BaseStream.Position = dir.Offset;
                return reader.ReadBytes((int)dir.DecompressedSize);
            }
        }
    }
}

/// <summary>
/// Read-only archive adapter for Unity serialized .assets and extensionless CAB-* files.
/// Resolves external streaming (.resS) texture data strictly through ICompanionResolver.
/// </summary>
public sealed class UnityAssetsArchiveFormat : IArchiveFormat
{
    public string FormatId => "archive.unity.assets";
    public string DisplayName => "Unity Serialized Assets";
    public string EngineFamily => "Unity";
    public IReadOnlyList<string> KnownExtensions => [".assets"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 48) return FormatProbeResult.NoMatch(FormatId);

        uint formatVersion = source.ReadUInt32BE(8);
        if (formatVersion is < 9 or > 25) return FormatProbeResult.NoMatch(FormatId);

        byte firstByte = source.ReadUInt8(0);
        if (firstByte == (byte)'U')
        {
            string s = source.ReadAsciiZ(0, 8);
            if (s is "UnityFS" or "UnityWeb" or "UnityRaw") return FormatProbeResult.NoMatch(FormatId);
        }

        bool valid;
        if (formatVersion >= 22)
        {
            // Verified against AssetsTools.NET 3.0.6 AssetsFileHeader.Write:
            // legacy fields at 0/4/12 are 0; metadataSize=offset 20 (u32 BE), fileSize=offset 24 (u64 BE), dataOffset=offset 32 (u64 BE).
            uint metadataSize = source.ReadUInt32BE(20);
            ulong fileSize64 = source.ReadUInt64BE(24);
            ulong dataOffset64 = source.ReadUInt64BE(32);
            valid = metadataSize > 0 &&
                    metadataSize <= (ulong)limits.MaxIndexBytes &&
                    fileSize64 == (ulong)source.Length &&
                    dataOffset64 <= fileSize64;
        }
        else
        {
            uint metadataSize = source.ReadUInt32BE(0);
            uint fileSize32 = source.ReadUInt32BE(4);
            uint dataOffset32 = source.ReadUInt32BE(12);
            valid = metadataSize > 0 &&
                    metadataSize < source.Length &&
                    fileSize32 == (uint)source.Length &&
                    dataOffset32 <= fileSize32;
        }

        if (!valid) return FormatProbeResult.NoMatch(FormatId);

        string name = Path.GetFileName(virtualName);
        bool namedHint = name.EndsWith(".assets", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("globalgamemanagers", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("sharedassets", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("level", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase);

        return new FormatProbeResult(
            FormatId,
            namedHint ? 0.94 : 0.82,
            [$"Unity serialized assets v{formatVersion}"],
            VariantHint: $"v{formatVersion}");
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        AssetsManager? manager = null;
        MemoryStream? dataStream = null;
        bool ownershipTransferred = false;
        try
        {
            long maxLen = Math.Min(context.Limits.MaxIndexBytes, context.Limits.MaxMemoryCacheBytes);
            byte[] data = await source.ReadAllBytesBoundedAsync(maxLen, context.CancellationToken).ConfigureAwait(false);
            manager = new AssetsManager();
            dataStream = new MemoryStream(data, writable: false);
            var afileInst = manager.LoadAssetsFile(dataStream, virtualName, loadDeps: false);

            var entries = new List<UnityAssetItem>();
            long nextId = 1;

            foreach (var info in afileInst.file.AssetInfos)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (entries.Count >= context.Limits.MaxEntryCount) break;

                var classId = (AssetClassID)info.TypeId;
                if (classId is not (AssetClassID.TextAsset or AssetClassID.Texture2D or AssetClassID.AudioClip or AssetClassID.Sprite))
                {
                    continue;
                }

                string label = $"{classId}_{info.PathId}";
                string ext = classId switch
                {
                    AssetClassID.TextAsset => ".txt",
                    AssetClassID.Texture2D => ".png",
                    AssetClassID.Sprite => ".png",
                    AssetClassID.AudioClip => ".audio.bin",
                    _ => ".bin"
                };

                var caps = ArchiveEntryCapabilities.Extract;
                if (classId == AssetClassID.TextAsset) caps |= ArchiveEntryCapabilities.PreviewText;
                if (classId is AssetClassID.Texture2D or AssetClassID.Sprite) caps |= ArchiveEntryCapabilities.PreviewImage;
                if (classId == AssetClassID.AudioClip) caps |= ArchiveEntryCapabilities.PreviewAudio;

                string path = $"{classId}/{label}{ext}";
                entries.Add(new UnityAssetItem(
                    new ArchiveEntry(new ArchiveEntryId(nextId++), path, path, info.ByteSize, info.ByteSize, caps),
                    info));
            }

            ownershipTransferred = true;
            return Result<IArchiveSession>.Ok(new UnityAssetsSession(virtualName, source, manager, dataStream, afileInst, entries));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"Failed to open Unity assets file '{virtualName}': {ex.Message}",
                virtualName);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                manager?.UnloadAll();
                dataStream?.Dispose();
            }
        }
    }

    public static async ValueTask<Result<byte[]>> ReadTexturePictureDataAsync(
        TextureFile tex,
        OperationContext context)
    {
        if (tex.pictureData is { Length: > 0 })
        {
            if (tex.pictureData.LongLength > context.Limits.MaxDecodedImageBytes)
            {
                return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, "Embedded Unity Texture2D picture data exceeds limit.");
            }
            return Result<byte[]>.Ok(tex.pictureData);
        }

        string? streamPath = tex.m_StreamData.path;
        uint streamSize = tex.m_StreamData.size;
        ulong streamOffset = tex.m_StreamData.offset;

        if (string.IsNullOrWhiteSpace(streamPath) || streamSize == 0)
        {
            return Result<byte[]>.Fail(DiagnosticCode.MissingCompanion, "Unity Texture2D has no embedded or streaming picture data.");
        }

        if (streamSize > context.Limits.MaxDecodedImageBytes)
        {
            return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, $"Unity streaming texture size ({streamSize}) exceeds limit.");
        }

        string? companionRef = NormalizeUnityStreamCompanionPath(streamPath);
        if (companionRef is null)
        {
            return Result<byte[]>.Fail(
                DiagnosticCode.PathValidationFailed,
                $"Rejected unsafe Unity streaming companion path: {streamPath}",
                streamPath);
        }

        if (context.CompanionResolver is null)
        {
            return Result<byte[]>.Fail(
                DiagnosticCode.MissingCompanion,
                $"Companion resolver unavailable for Unity streaming resource '{companionRef}'.",
                companionRef);
        }

        var openRes = await context.CompanionResolver.TryOpenCompanionAsync(companionRef, context).ConfigureAwait(false);
        if (!openRes.IsSuccess)
        {
            return Result<byte[]>.Fail(
                DiagnosticCode.MissingCompanion,
                $"Could not open Unity streaming companion '{companionRef}': {openRes.Error?.Message}",
                companionRef);
        }

        await using var compSrc = openRes.Value;
        ulong srcLen = (ulong)Math.Max(0, compSrc.Length);
        if (streamOffset > srcLen || streamSize > srcLen - streamOffset)
        {
            return Result<byte[]>.Fail(
                DiagnosticCode.MalformedData,
                $"Unity streaming range [{streamOffset}, +{streamSize}) exceeds companion '{companionRef}' length ({compSrc.Length}).",
                companionRef);
        }

        byte[] data = new byte[streamSize];
        await compSrc.ReadExactlyAtAsync((long)streamOffset, data, context.CancellationToken).ConfigureAwait(false);
        return Result<byte[]>.Ok(data);
    }

    public static string? NormalizeUnityStreamCompanionPath(string streamPath)
    {
        string normalized = streamPath.Replace('\\', '/').Trim();
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            string rest = normalized["archive:/".Length..];
            int slash = rest.IndexOf('/');
            normalized = slash >= 0 ? rest[(slash + 1)..] : rest;
        }

        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.Contains('\0') ||
            normalized.Contains(':') ||
            normalized.StartsWith('/') ||
            normalized.StartsWith('\\'))
        {
            return null;
        }

        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(static p => p == ".."))
        {
            return null;
        }

        return string.Join('/', parts);
    }

    private sealed record UnityAssetItem(ArchiveEntry Entry, AssetFileInfo Info);

    private sealed class UnityAssetsSession(
        string sourceName,
        IBinarySource owner,
        AssetsManager manager,
        MemoryStream dataStream,
        AssetsFileInstance afileInst,
        List<UnityAssetItem> entries) : IArchiveSession
    {
        public string FormatId => "archive.unity.assets";
        public string EngineFamily => "Unity";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["unity.version"] = afileInst.file.Metadata.UnityVersion ?? "",
            ["entryCount"] = entries.Count.ToString()
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            foreach (var e in entries)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                yield return e.Entry;
            }
            await Task.CompletedTask;
        }

        public async ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            int idx = (int)entryId.Value - 1;
            if (idx < 0 || idx >= entries.Count)
                return Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Entry {entryId} not found.");

            var item = entries[idx];
            try
            {
                var baseField = manager.GetBaseField(afileInst, item.Info);
                var classId = (AssetClassID)item.Info.TypeId;
                byte[] payload;
                if (classId == AssetClassID.TextAsset && baseField is not null)
                {
                    var script = baseField["m_Script"];
                    payload = script.IsDummy ? [] : (script.AsByteArray ?? Encoding.UTF8.GetBytes(script.AsString ?? ""));
                }
                else if (classId == AssetClassID.Texture2D && baseField is not null)
                {
                    var texResult = await TryDecodeTexture2DToPngAsync(baseField, context).ConfigureAwait(false);
                    if (!texResult.IsSuccess) return texResult.MapFailure<IBinarySource>();
                    payload = texResult.Value;
                }
                else if (classId == AssetClassID.Sprite && baseField is not null)
                {
                    var spriteRes = await TryDecodeSpriteToPngAsync(manager, afileInst, baseField, context).ConfigureAwait(false);
                    if (!spriteRes.IsSuccess) return spriteRes.MapFailure<IBinarySource>();
                    payload = spriteRes.Value;
                }
                else
                {
                    var reader = afileInst.file.Reader;
                    lock (reader)
                    {
                        long absOff = item.Info.GetAbsoluteByteOffset(afileInst.file);
                        if (absOff < 0 || item.Info.ByteSize > context.Limits.MaxMemoryCacheBytes ||
                            absOff > reader.BaseStream.Length || item.Info.ByteSize > reader.BaseStream.Length - absOff)
                        {
                            return Result<IBinarySource>.Fail(DiagnosticCode.MalformedData, "Unity asset payload exceeds bounds or budget.");
                        }
                        reader.BaseStream.Position = absOff;
                        payload = reader.ReadBytes((int)item.Info.ByteSize);
                    }
                }

                return Result<IBinarySource>.Ok(new InMemorySliceSource(payload));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Result<IBinarySource>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"Could not extract Unity asset {item.Entry.NormalizedPath} (TypeTree may be missing): {ex.Message}",
                    item.Entry.NormalizedPath);
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(entry.OpenRead());
        }

        private static async ValueTask<Result<byte[]>> TryDecodeTexture2DToPngAsync(
            AssetTypeValueField baseField,
            OperationContext context)
        {
            var tex = TextureFile.ReadTextureFile(baseField);
            if (!ValidateTextureBudget(tex, context.Limits, out long rgbaBytes, out var err))
            {
                return Result<byte[]>.Fail(err!);
            }

            var picRes = await ReadTexturePictureDataAsync(tex, context).ConfigureAwait(false);
            if (!picRes.IsSuccess) return picRes;

            byte[] rgba = tex.DecodeTextureRaw(picRes.Value, useBgra: false);
            if (rgba is null || rgba.LongLength < rgbaBytes)
            {
                return Result<byte[]>.Fail(DiagnosticCode.UnsupportedVariant, $"Unsupported Unity TextureFormat {(TextureFormat)tex.m_TextureFormat}.");
            }

            byte[] topDown = TextureOperations.FlipRGBA32Vertically(rgba, tex.m_Width, tex.m_Height);
            using var ms = new MemoryStream();
            if (!TextureOperations.WriteRawImage(topDown, tex.m_Width, tex.m_Height, ms, ImageExportType.Png, 100))
            {
                return Result<byte[]>.Fail(DiagnosticCode.IoError, "Failed to encode Unity Texture2D as PNG.");
            }

            return Result<byte[]>.Ok(ms.ToArray());
        }

        private static async ValueTask<Result<byte[]>> TryDecodeSpriteToPngAsync(
            AssetsManager manager,
            AssetsFileInstance afileInst,
            AssetTypeValueField spriteField,
            OperationContext context)
        {
            var rd = spriteField["m_RD"];
            if (rd.IsDummy) return Result<byte[]>.Fail(DiagnosticCode.UnsupportedVariant, "Unity Sprite missing m_RD field.");

            var texPtr = rd["texture"];
            long texPathId = texPtr["m_PathID"].AsLong;
            var texInfo = afileInst.file.GetAssetInfo(texPathId);
            if (texInfo is null) return Result<byte[]>.Fail(DiagnosticCode.MissingCompanion, $"Parent Texture2D PathID={texPathId} not found in same assets file.");

            var texBase = manager.GetBaseField(afileInst, texInfo);
            var tex = TextureFile.ReadTextureFile(texBase);
            if (!ValidateTextureBudget(tex, context.Limits, out long rgbaBytes, out var err))
            {
                return Result<byte[]>.Fail(err!);
            }

            var picRes = await ReadTexturePictureDataAsync(tex, context).ConfigureAwait(false);
            if (!picRes.IsSuccess) return picRes;

            byte[] rgba = tex.DecodeTextureRaw(picRes.Value, useBgra: false);
            if (rgba is null || rgba.LongLength < rgbaBytes)
            {
                return Result<byte[]>.Fail(DiagnosticCode.UnsupportedVariant, "Failed to decode parent Texture2D.");
            }

            byte[] topDown = TextureOperations.FlipRGBA32Vertically(rgba, tex.m_Width, tex.m_Height);

            var rect = rd["textureRect"];
            int rx = Math.Clamp((int)Math.Floor(rect["x"].AsFloat), 0, tex.m_Width - 1);
            int ryBottom = Math.Clamp((int)Math.Floor(rect["y"].AsFloat), 0, tex.m_Height - 1);
            int rw = Math.Clamp((int)Math.Ceiling(rect["width"].AsFloat), 1, tex.m_Width - rx);
            int rh = Math.Clamp((int)Math.Ceiling(rect["height"].AsFloat), 1, tex.m_Height - ryBottom);
            int ryTop = Math.Clamp(tex.m_Height - ryBottom - rh, 0, tex.m_Height - rh);

            long cropBytes = checked((long)rw * rh * 4);
            if (cropBytes > context.Limits.MaxDecodedImageBytes || cropBytes > int.MaxValue)
            {
                return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, "Cropped Unity Sprite exceeds decoded byte limit.");
            }

            byte[] cropped = new byte[(int)cropBytes];
            int srcStride = tex.m_Width * 4;
            int dstStride = rw * 4;
            for (int y = 0; y < rh; y++)
            {
                Buffer.BlockCopy(topDown, (ryTop + y) * srcStride + rx * 4, cropped, y * dstStride, dstStride);
            }

            using var ms = new MemoryStream();
            if (!TextureOperations.WriteRawImage(cropped, rw, rh, ms, ImageExportType.Png, 100))
            {
                return Result<byte[]>.Fail(DiagnosticCode.IoError, "Failed to encode cropped Unity Sprite as PNG.");
            }

            return Result<byte[]>.Ok(ms.ToArray());
        }

        private static bool ValidateTextureBudget(TextureFile tex, ResourceLimits limits, out long rgbaBytes, out DiagnosticMessage? error)
        {
            rgbaBytes = 0;
            if (tex.m_Width <= 0 || tex.m_Height <= 0)
            {
                error = DiagnosticMessage.Error(DiagnosticCode.MalformedData, "Unity Texture2D has invalid dimensions.");
                return false;
            }

            if (tex.m_Width > limits.MaxImageDimension || tex.m_Height > limits.MaxImageDimension)
            {
                error = DiagnosticMessage.Error(DiagnosticCode.ResourceLimitExceeded, $"Unity Texture2D dimensions {tex.m_Width}x{tex.m_Height} exceed limit.");
                return false;
            }

            try
            {
                rgbaBytes = checked((long)tex.m_Width * tex.m_Height * 4);
            }
            catch (OverflowException)
            {
                error = DiagnosticMessage.Error(DiagnosticCode.ResourceLimitExceeded, "Unity Texture2D byte count overflows.");
                return false;
            }

            if (rgbaBytes > limits.MaxDecodedImageBytes || rgbaBytes > int.MaxValue)
            {
                error = DiagnosticMessage.Error(DiagnosticCode.ResourceLimitExceeded, $"Unity Texture2D decoded size ({rgbaBytes}) exceeds limit.");
                return false;
            }

            error = null;
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            manager.UnloadAll();
            dataStream.Dispose();
            await owner.DisposeAsync().ConfigureAwait(false);
        }
    }
}
