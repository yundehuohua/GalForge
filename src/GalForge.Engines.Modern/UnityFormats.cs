using System.Buffers.Binary;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Modern;

/// <summary>
/// Read-only archive adapter for standard UnityFS AssetBundles (.bundle / .unity3d)
/// powered by AssetsTools.NET (MIT). Pre-validates header metadata sizes BEFORE calling the library,
/// bounds actual unpacked output bytes, reparses unpacked bundles for accurate payload offsets,
/// and guarantees deterministic cleanup on every failure path.
/// </summary>
public sealed class UnityBundleArchiveFormat : IArchiveFormat
{
    private static readonly FormatProbeResult NoMatch = FormatProbeResult.NoMatch("archive.unity.bundle");
    public string FormatId => NoMatch.FormatId;
    public string DisplayName => "UnityFS AssetBundle";
    public string EngineFamily => "Unity";
    public IReadOnlyList<string> KnownExtensions => [".bundle", ".unity3d"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        long probeLength = Math.Min(Math.Min(source.Length, 256), limits.MaxProbeBytes);
        if (probeLength < 16) return NoMatch;
        Span<byte> head = stackalloc byte[(int)probeLength];
        int read = source.ReadAt(0, head[..16]);
        var signature = head[..read];
        int zero = signature.IndexOf((byte)0);
        if (zero >= 0) signature = signature[..zero];
        string? sig = signature.SequenceEqual("UnityFS"u8) ? "UnityFS" :
            signature.SequenceEqual("UnityWeb"u8) ? "UnityWeb" :
            signature.SequenceEqual("UnityRaw"u8) ? "UnityRaw" : null;
        if (sig is not null)
        {
            return new FormatProbeResult(FormatId, 0.99, [$"Unity bundle magic '{sig}'"], VariantHint: sig);
        }

        if (head.Length > 16)
        {
            source.ReadExactlyAt(read, head[read..]);
            int idx = head.IndexOf("UnityFS\0"u8);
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

        return NoMatch;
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

    internal static async ValueTask CopyBoundedToFileAsync(IBinarySource source, string destPath, long maxBytes, CancellationToken ct)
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

    internal static void CleanupTemp(string? path)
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
    private static readonly FormatProbeResult NoMatch = FormatProbeResult.NoMatch("archive.unity.assets");
    public string FormatId => NoMatch.FormatId;
    public string DisplayName => "Unity Serialized Assets";
    public string EngineFamily => "Unity";
    public IReadOnlyList<string> KnownExtensions => [".assets"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 48) return NoMatch;

        uint formatVersion = source.ReadUInt32BE(8);
        if (formatVersion is < 9 or > 25) return NoMatch;

        byte firstByte = source.ReadUInt8(0);
        if (firstByte == (byte)'U')
        {
            string s = source.ReadAsciiZ(0, 8);
            if (s is "UnityFS" or "UnityWeb" or "UnityRaw") return NoMatch;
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

        if (!valid) return NoMatch;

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
        uint formatVersion = source.Length >= 16 ? source.ReadUInt32BE(8) : 0;

        // AssetsTools.NET does not support the Unity 3.x/4.x metadata layout reliably.
        // Those files commonly have no type trees, but their object table still exposes
        // every payload offset and class id, which is enough for lossless raw extraction.
        if (formatVersion is >= 9 and < 14)
        {
            var legacy = TryReadLegacyAssets(source, context);
            if (!legacy.IsSuccess) return legacy.MapFailure<IArchiveSession>();
            return Result<IArchiveSession>.Ok(new LegacyUnityAssetsSession(virtualName, source, legacy.Value));
        }

        AssetsManager? manager = null;
        Stream? dataStream = null;
        bool ownershipTransferred = false;
        bool legacyAttempted = false;
        try
        {
            manager = new AssetsManager();
            dataStream = new BinarySourceReadStream(source);
            var afileInst = manager.LoadAssetsFile(dataStream, virtualName, loadDeps: false);

            var entries = new List<UnityAssetItem>();
            if (afileInst.file.Metadata.TypeTreeEnabled)
            {
                EnumerateTypedAssets(manager, afileInst, context, entries);
            }
            else
            {
                EnumerateRawAssets(source, afileInst, context, entries);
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
            if (formatVersion is >= 14 and < 16 && !legacyAttempted)
            {
                legacyAttempted = true;
                manager?.UnloadAll();
                manager = null;
                dataStream?.Dispose();
                dataStream = null;

                var legacy = TryReadLegacyAssets(source, context);
                if (legacy.IsSuccess)
                {
                    ownershipTransferred = true;
                    return Result<IArchiveSession>.Ok(new LegacyUnityAssetsSession(virtualName, source, legacy.Value));
                }
            }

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

    private static void EnumerateTypedAssets(
        AssetsManager manager,
        AssetsFileInstance afileInst,
        OperationContext context,
        List<UnityAssetItem> entries)
    {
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

            if (classId == AssetClassID.Texture2D && info.ByteSize is > 0 and <= 512)
            {
                try
                {
                    var baseField = manager.GetBaseField(afileInst, info);
                    if (baseField is not null && IsEmptyPlaceholderTexture(TextureFile.ReadTextureFile(baseField)))
                    {
                        continue;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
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
                info,
                null));
        }
    }

    private static void EnumerateRawAssets(
        IBinarySource source,
        AssetsFileInstance afileInst,
        OperationContext context,
        List<UnityAssetItem> entries)
    {
        string unityVersion = afileInst.file.Metadata.UnityVersion ?? "";
        int unityMajor = UnityRawObjectParser.ParseUnityMajor(unityVersion);
        var textureIds = new HashSet<long>();
        foreach (var info in afileInst.file.AssetInfos)
        {
            if (info.TypeId == (int)AssetClassID.Texture2D) textureIds.Add(info.PathId);
        }

        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long nextId = 1;

        foreach (var info in afileInst.file.AssetInfos)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (entries.Count >= context.Limits.MaxEntryCount) break;

            var classId = (AssetClassID)info.TypeId;
            if (classId is not (AssetClassID.TextAsset or AssetClassID.Texture2D or AssetClassID.AudioClip or AssetClassID.VideoClip or AssetClassID.Sprite))
            {
                continue;
            }

            long absOff = info.GetAbsoluteByteOffset(afileInst.file);
            if (absOff < 0 || info.ByteSize <= 0 || info.ByteSize > int.MaxValue ||
                absOff > source.Length || info.ByteSize > source.Length - absOff)
            {
                continue;
            }

            byte[] head = ReadObjectRange(source, absOff, (int)Math.Min(info.ByteSize, 1024));
            int tailLen = (int)Math.Min(info.ByteSize, 512);
            byte[] tail = tailLen == head.Length
                ? head
                : ReadObjectRange(source, absOff + info.ByteSize - tailLen, tailLen);
            long tailStartInObject = info.ByteSize - tailLen;

            string name = "";
            UnityRawObjectParser.TryReadName(head, out name, out _);

            string ext = classId switch
            {
                AssetClassID.TextAsset => ".txt",
                AssetClassID.Texture2D => ".png",
                AssetClassID.Sprite => ".png",
                AssetClassID.AudioClip => ".audio.bin",
                AssetClassID.VideoClip => ".mp4",
                _ => ".bin"
            };
            var caps = ArchiveEntryCapabilities.Extract;
            if (classId == AssetClassID.TextAsset) caps |= ArchiveEntryCapabilities.PreviewText;
            if (classId is AssetClassID.Texture2D or AssetClassID.Sprite) caps |= ArchiveEntryCapabilities.PreviewImage;
            if (classId == AssetClassID.AudioClip) caps |= ArchiveEntryCapabilities.PreviewAudio;
            if (classId == AssetClassID.VideoClip) caps |= ArchiveEntryCapabilities.PreviewVideo;

            UnityRawAssetMeta? meta = null;
            long? payloadSize = null;

            switch (classId)
            {
                case AssetClassID.Texture2D:
                    if (UnityRawObjectParser.TryParseTextureHeader(head, unityMajor, out var texHeader))
                    {
                        UnityStreamReference? stream =
                            UnityRawObjectParser.TryParseTextureStreamReference(tail, tailStartInObject, info.ByteSize, unityMajor, out var texStream)
                                ? texStream
                                : null;
                        long embeddedOffset = -1;
                        int embeddedSize = 0;
                        if (stream is null && texHeader.CompleteImageSize > 0 &&
                            UnityRawObjectParser.TryLocateEmbeddedTextureData(head, texHeader.AfterName + 32, info.ByteSize, texHeader.CompleteImageSize, out embeddedOffset))
                        {
                            embeddedSize = texHeader.CompleteImageSize;
                        }

                        if (texHeader.IsEmptyPlaceholder && stream is null && embeddedSize == 0)
                        {
                            continue;
                        }

                        meta = new UnityRawAssetMeta
                        {
                            Name = texHeader.Name,
                            Width = texHeader.Width,
                            Height = texHeader.Height,
                            TextureFormat = texHeader.TextureFormat,
                            MipCount = texHeader.MipCount,
                            CompleteImageSize = texHeader.CompleteImageSize,
                            Stream = stream,
                            EmbeddedDataOffset = embeddedOffset,
                            EmbeddedDataSize = embeddedSize
                        };
                        payloadSize = stream is { } s
                            ? ClampToLong(s.Size)
                            : embeddedSize > 0 ? embeddedSize : info.ByteSize;
                    }
                    break;
                case AssetClassID.Sprite:
                    if (UnityRawObjectParser.TryParseSprite(head, textureIds, out string spriteName, out _, out long spriteTextureId))
                    {
                        if (string.IsNullOrWhiteSpace(name)) name = spriteName;
                        meta = new UnityRawAssetMeta
                        {
                            Name = spriteName,
                            SpriteTexturePathId = spriteTextureId
                        };
                    }
                    break;
                case AssetClassID.AudioClip:
                    if (UnityRawObjectParser.TryParseStreamedResource(tail, tailStartInObject, info.ByteSize, out var audioStream, out _))
                    {
                        meta = new UnityRawAssetMeta { Name = name, Stream = audioStream };
                        payloadSize = ClampToLong(audioStream.Size);
                        ext = ".fsb";
                    }
                    else
                    {
                        meta = new UnityRawAssetMeta { Name = name };
                    }
                    break;
                case AssetClassID.VideoClip:
                    if (UnityRawObjectParser.TryParseStreamedResource(tail, tailStartInObject, info.ByteSize, out var videoStream, out string? videoExt))
                    {
                        meta = new UnityRawAssetMeta { Name = name, Stream = videoStream, VideoExtension = videoExt };
                        payloadSize = ClampToLong(videoStream.Size);
                        if (!string.IsNullOrEmpty(videoExt)) ext = videoExt;
                    }
                    else
                    {
                        meta = new UnityRawAssetMeta { Name = name };
                    }
                    break;
                case AssetClassID.TextAsset:
                    meta = new UnityRawAssetMeta { Name = name };
                    break;
            }

            meta ??= new UnityRawAssetMeta { Name = name };

            string dirName = classId.ToString();
            string stem = SanitizeEntryName(name, $"{dirName}_{info.PathId}");
            string path = $"{dirName}/{stem}{ext}";
            int suffix = 2;
            while (!usedPaths.Add(path))
            {
                path = $"{dirName}/{stem}_{suffix++}{ext}";
            }

            long unpacked = payloadSize ?? info.ByteSize;
            entries.Add(new UnityAssetItem(
                new ArchiveEntry(new ArchiveEntryId(nextId++), path, path, info.ByteSize, unpacked, caps),
                info,
                meta));
        }
    }

    private static bool IsEmptyPlaceholderTexture(TextureFile tex) =>
        tex.m_Width == 0 &&
        tex.m_Height == 0 &&
        tex.m_CompleteImageSize == 0 &&
        (tex.pictureData is null || tex.pictureData.Length == 0) &&
        (string.IsNullOrWhiteSpace(tex.m_StreamData.path) || tex.m_StreamData.size == 0);

    private static byte[] ReadObjectRange(IBinarySource source, long offset, int length)
    {
        byte[] buffer = new byte[length];
        source.ReadExactlyAt(offset, buffer);
        return buffer;
    }

    private static long ClampToLong(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

    private static string SanitizeEntryName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name.Trim())
        {
            if (ch < 0x20 || ch == 0x7f || ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                sb.Append('_');
            else
                sb.Append(ch);
        }
        string result = sb.ToString().Trim().TrimEnd('.');
        if (result.Length == 0 || result == "." || result == "..") return fallback;
        return result.Length > 100 ? result[..100] : result;
    }

    private static Result<LegacyUnityAssetsManifest> TryReadLegacyAssets(
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            var reader = new LegacyUnityAssetsReader(source);
            return Result<LegacyUnityAssetsManifest>.Ok(reader.Read(context));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<LegacyUnityAssetsManifest>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"Could not read legacy Unity serialized metadata: {ex.Message}");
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

    private sealed record UnityAssetItem(ArchiveEntry Entry, AssetFileInfo Info, UnityRawAssetMeta? Raw);

    private sealed class UnityAssetsSession(
        string sourceName,
        IBinarySource owner,
        AssetsManager manager,
        Stream dataStream,
        AssetsFileInstance afileInst,
        List<UnityAssetItem> entries) : IArchiveSession, IUnityAssetStreamLookup
    {
        private int _unityMajor = -1;

        private int UnityMajor => _unityMajor >= 0
            ? _unityMajor
            : (_unityMajor = UnityRawObjectParser.ParseUnityMajor(afileInst.file.Metadata.UnityVersion));

        public string FormatId => "archive.unity.assets";
        public string EngineFamily => "Unity";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["unity.version"] = afileInst.file.Metadata.UnityVersion ?? "",
            ["entryCount"] = entries.Count.ToString()
        };

        public bool EntryReferencesStream(ArchiveEntryId entryId, string normalizedStreamFileName)
        {
            int index = (int)entryId.Value - 1;
            if (index < 0 || index >= entries.Count) return false;
            if (entries[index].Raw?.Stream is not { } stream) return false;
            string? normalized = UnityAssetsArchiveFormat.NormalizeUnityStreamCompanionPath(stream.Path);
            if (normalized is null) return false;
            return string.Equals(Path.GetFileName(normalized), normalizedStreamFileName, StringComparison.OrdinalIgnoreCase);
        }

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
            if (item.Raw is { } raw)
            {
                try
                {
                    return await OpenRawEntrySourceAsync(item, raw, context).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return Result<IBinarySource>.Fail(
                        DiagnosticCode.UnsupportedVariant,
                        $"Could not extract Unity asset {item.Entry.NormalizedPath}: {ex.Message}",
                        item.Entry.NormalizedPath);
                }
            }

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

        private async ValueTask<Result<IBinarySource>> OpenRawEntrySourceAsync(
            UnityAssetItem item,
            UnityRawAssetMeta raw,
            OperationContext context)
        {
            var classId = (AssetClassID)item.Info.TypeId;
            switch (classId)
            {
                case AssetClassID.TextAsset:
                    return OpenRawTextAssetSource(item.Info, context);
                case AssetClassID.Texture2D:
                {
                    var png = await DecodeRawTextureToPngAsync(item.Info, context).ConfigureAwait(false);
                    if (!png.IsSuccess) return png.MapFailure<IBinarySource>();
                    return Result<IBinarySource>.Ok(new InMemorySliceSource(png.Value));
                }
                case AssetClassID.Sprite:
                {
                    var png = await DecodeRawSpriteToPngAsync(item.Info, context).ConfigureAwait(false);
                    if (!png.IsSuccess) return png.MapFailure<IBinarySource>();
                    return Result<IBinarySource>.Ok(new InMemorySliceSource(png.Value));
                }
                case AssetClassID.VideoClip:
                    if (raw.Stream is { } videoStream)
                        return await OpenCompanionSliceAsync(videoStream, context).ConfigureAwait(false);
                    return ReadRawObjectSource(item.Info, context);
                case AssetClassID.AudioClip:
                {
                    if (raw.Stream is { } audioStream)
                        return await OpenCompanionSliceAsync(audioStream, context).ConfigureAwait(false);
                    var bytesRes = ReadRawObjectBytes(item.Info, context);
                    if (!bytesRes.IsSuccess) return bytesRes.MapFailure<IBinarySource>();
                    byte[] rawBytes = bytesRes.Value;
                    if (UnityRawObjectParser.TrySliceEmbeddedFsb5(rawBytes, out int start, out int length))
                        return Result<IBinarySource>.Ok(new InMemorySliceSource(rawBytes.AsMemory(start, length)));
                    return Result<IBinarySource>.Ok(new InMemorySliceSource(rawBytes));
                }
                default:
                    return ReadRawObjectSource(item.Info, context);
            }
        }

        private Result<byte[]> ReadRawObjectBytes(AssetFileInfo info, OperationContext context)
        {
            long absOff = info.GetAbsoluteByteOffset(afileInst.file);
            if (absOff < 0 || info.ByteSize < 0 || info.ByteSize > context.Limits.MaxMemoryCacheBytes ||
                info.ByteSize > int.MaxValue || absOff > owner.Length || info.ByteSize > owner.Length - absOff)
            {
                return Result<byte[]>.Fail(DiagnosticCode.MalformedData, "Unity asset payload exceeds bounds or budget.");
            }

            byte[] buffer = new byte[(int)info.ByteSize];
            owner.ReadExactlyAt(absOff, buffer);
            return Result<byte[]>.Ok(buffer);
        }

        private Result<IBinarySource> ReadRawObjectSource(AssetFileInfo info, OperationContext context)
        {
            var bytesRes = ReadRawObjectBytes(info, context);
            if (!bytesRes.IsSuccess) return bytesRes.MapFailure<IBinarySource>();
            return Result<IBinarySource>.Ok(new InMemorySliceSource(bytesRes.Value));
        }

        private Result<IBinarySource> OpenRawTextAssetSource(AssetFileInfo info, OperationContext context)
        {
            var bytesRes = ReadRawObjectBytes(info, context);
            if (!bytesRes.IsSuccess) return bytesRes.MapFailure<IBinarySource>();
            byte[] raw = bytesRes.Value;
            if (UnityRawObjectParser.TryReadName(raw, out _, out int afterName) && afterName + 4 <= raw.Length)
            {
                int len = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(afterName, 4));
                if (len >= 0 && len <= raw.Length - afterName - 4)
                    return Result<IBinarySource>.Ok(new InMemorySliceSource(raw.AsMemory(afterName + 4, len)));
            }
            return Result<IBinarySource>.Ok(new InMemorySliceSource(raw));
        }

        private async ValueTask<Result<IBinarySource>> OpenCompanionSliceAsync(
            UnityStreamReference stream,
            OperationContext context)
        {
            string? companionRef = UnityAssetsArchiveFormat.NormalizeUnityStreamCompanionPath(stream.Path);
            if (companionRef is null)
            {
                return Result<IBinarySource>.Fail(
                    DiagnosticCode.PathValidationFailed,
                    $"Rejected unsafe Unity streaming companion path: {stream.Path}",
                    stream.Path);
            }

            if (context.CompanionResolver is null)
            {
                return Result<IBinarySource>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"Companion resolver unavailable for Unity streaming resource '{companionRef}'.",
                    companionRef);
            }

            var openRes = await context.CompanionResolver.TryOpenCompanionAsync(companionRef, context).ConfigureAwait(false);
            if (!openRes.IsSuccess)
            {
                return Result<IBinarySource>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"Could not open Unity streaming companion '{companionRef}': {openRes.Error?.Message}",
                    companionRef);
            }

            using var companion = openRes.Value;
            ulong companionLength = (ulong)Math.Max(0, companion.Length);
            if (stream.Size == 0 || stream.Offset > companionLength || stream.Size > companionLength - stream.Offset)
            {
                return Result<IBinarySource>.Fail(
                    DiagnosticCode.MalformedData,
                    $"Unity streaming range [{stream.Offset}, +{stream.Size}) exceeds companion '{companionRef}' length ({companion.Length}).",
                    companionRef);
            }

            if (stream.Size > long.MaxValue)
                return Result<IBinarySource>.Fail(DiagnosticCode.ResourceLimitExceeded, "Unity streaming payload exceeds supported size.", companionRef);

            return Result<IBinarySource>.Ok(companion.SliceChecked((long)stream.Offset, (long)stream.Size));
        }

        private async ValueTask<Result<byte[]>> DecodeRawTextureToPngAsync(AssetFileInfo texInfo, OperationContext context)
        {
            var rgbaRes = await DecodeRawTextureToRgbaAsync(texInfo, context).ConfigureAwait(false);
            if (!rgbaRes.IsSuccess) return rgbaRes.MapFailure<byte[]>();
            var (rgba, width, height) = rgbaRes.Value;
            return EncodeRgbaToPng(rgba, width, height);
        }

        private async ValueTask<Result<(byte[] Rgba, int Width, int Height)>> DecodeRawTextureToRgbaAsync(
            AssetFileInfo texInfo,
            OperationContext context)
        {
            long absOff = texInfo.GetAbsoluteByteOffset(afileInst.file);
            if (absOff < 0 || texInfo.ByteSize <= 0 || absOff > owner.Length || texInfo.ByteSize > owner.Length - absOff)
                return Result<(byte[], int, int)>.Fail(DiagnosticCode.MalformedData, "Unity Texture2D payload is out of bounds.");

            int headLen = (int)Math.Min(texInfo.ByteSize, 1024);
            byte[] head = new byte[headLen];
            owner.ReadExactlyAt(absOff, head);
            if (!UnityRawObjectParser.TryParseTextureHeader(head, UnityMajor, out var hdr))
                return Result<(byte[], int, int)>.Fail(DiagnosticCode.MalformedData, "Could not parse Unity Texture2D header.");

            var tex = new TextureFile
            {
                m_Name = hdr.Name,
                m_Width = hdr.Width,
                m_Height = hdr.Height,
                m_TextureFormat = hdr.TextureFormat,
                m_MipCount = hdr.MipCount,
                m_CompleteImageSize = hdr.CompleteImageSize,
                m_StreamData = new TextureFile.StreamingInfo()
            };
            if (!ValidateTextureBudget(tex, context.Limits, out long rgbaBytes, out var budgetError))
                return Result<(byte[], int, int)>.Fail(budgetError!);

            int tailLen = (int)Math.Min(texInfo.ByteSize, 512);
            byte[] tail = new byte[tailLen];
            owner.ReadExactlyAt(absOff + texInfo.ByteSize - tailLen, tail);

            byte[] picture;
            if (UnityRawObjectParser.TryParseTextureStreamReference(
                    tail, texInfo.ByteSize - tailLen, texInfo.ByteSize, UnityMajor, out var stream))
            {
                if (stream.Size > uint.MaxValue)
                    return Result<(byte[], int, int)>.Fail(DiagnosticCode.ResourceLimitExceeded, "Unity streaming texture exceeds supported size.");
                tex.m_StreamData = new TextureFile.StreamingInfo
                {
                    path = stream.Path,
                    offset = stream.Offset,
                    size = (uint)stream.Size
                };
                var picRes = await ReadTexturePictureDataAsync(tex, context).ConfigureAwait(false);
                if (!picRes.IsSuccess) return picRes.MapFailure<(byte[], int, int)>();
                picture = picRes.Value;
            }
            else
            {
                if (hdr.CompleteImageSize <= 0 ||
                    hdr.CompleteImageSize > context.Limits.MaxDecodedImageBytes ||
                    !UnityRawObjectParser.TryLocateEmbeddedTextureData(
                        head, hdr.AfterName + 32, texInfo.ByteSize, hdr.CompleteImageSize, out long relativeOffset))
                {
                    return Result<(byte[], int, int)>.Fail(
                        DiagnosticCode.MissingCompanion,
                        "Unity Texture2D has no usable streaming or embedded picture data.");
                }
                picture = new byte[hdr.CompleteImageSize];
                owner.ReadExactlyAt(absOff + relativeOffset, picture);
            }

            byte[] rgba = tex.DecodeTextureRaw(picture, useBgra: false);
            if (rgba is null || rgba.LongLength < rgbaBytes)
            {
                return Result<(byte[], int, int)>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"Unsupported Unity TextureFormat {(TextureFormat)tex.m_TextureFormat}.");
            }

            byte[] topDown = TextureOperations.FlipRGBA32Vertically(rgba, tex.m_Width, tex.m_Height);
            return Result<(byte[], int, int)>.Ok((topDown, tex.m_Width, tex.m_Height));
        }

        private async ValueTask<Result<byte[]>> DecodeRawSpriteToPngAsync(AssetFileInfo spriteInfo, OperationContext context)
        {
            var rawRes = ReadRawObjectBytes(spriteInfo, context);
            if (!rawRes.IsSuccess) return rawRes.MapFailure<byte[]>();
            byte[] raw = rawRes.Value;

            if (!UnityRawObjectParser.TryParseSprite(raw, null, out _, out int afterName, out long texPathId))
            {
                return Result<byte[]>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    "Could not resolve Unity Sprite texture reference.");
            }

            var texInfo = afileInst.file.GetAssetInfo(texPathId);
            if (texInfo is null || texInfo.TypeId != (int)AssetClassID.Texture2D)
            {
                return Result<byte[]>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"Parent Texture2D PathID={texPathId} not found in same assets file.");
            }

            var rgbaRes = await DecodeRawTextureToRgbaAsync(texInfo, context).ConfigureAwait(false);
            if (!rgbaRes.IsSuccess) return rgbaRes.MapFailure<byte[]>();
            var (rgba, width, height) = rgbaRes.Value;

            if (!UnityRawObjectParser.TryFindSpriteTextureRect(raw, afterName, width, height, out var rect))
                return EncodeRgbaToPng(rgba, width, height);

            int rx = Math.Clamp(rect.X, 0, width - 1);
            int ryBottom = Math.Clamp(rect.Y, 0, height - 1);
            int rw = Math.Clamp(rect.Width, 1, width - rx);
            int rh = Math.Clamp(rect.Height, 1, height - ryBottom);
            int ryTop = Math.Clamp(height - ryBottom - rh, 0, height - rh);

            long cropBytes = checked((long)rw * rh * 4);
            if (cropBytes > context.Limits.MaxDecodedImageBytes || cropBytes > int.MaxValue)
                return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, "Cropped Unity Sprite exceeds decoded byte limit.");

            byte[] cropped = new byte[(int)cropBytes];
            int srcStride = width * 4;
            int dstStride = rw * 4;
            for (int y = 0; y < rh; y++)
            {
                Buffer.BlockCopy(rgba, (ryTop + y) * srcStride + rx * 4, cropped, y * dstStride, dstStride);
            }

            return EncodeRgbaToPng(cropped, rw, rh);
        }

        private static Result<byte[]> EncodeRgbaToPng(byte[] rgbaTopDown, int width, int height)
        {
            using var ms = new MemoryStream();
            if (!TextureOperations.WriteRawImage(rgbaTopDown, width, height, ms, ImageExportType.Png, 100))
                return Result<byte[]>.Fail(DiagnosticCode.IoError, "Failed to encode Unity texture as PNG.");
            return Result<byte[]>.Ok(ms.ToArray());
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
            return EncodeRgbaToPng(topDown, tex.m_Width, tex.m_Height);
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
            if (IsEmptyPlaceholderTexture(tex))
            {
                error = DiagnosticMessage.Error(
                    DiagnosticCode.UnsupportedVariant,
                    "Unity Texture2D is an empty runtime placeholder (0x0, no static pixel data).");
                return false;
            }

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

internal sealed record LegacyUnityAsset(
    long PathId,
    long Offset,
    int Size,
    int ClassId);

internal sealed record LegacyUnityAssetsManifest(
    uint FormatVersion,
    string UnityVersion,
    int TargetPlatform,
    IReadOnlyList<LegacyUnityAsset> Assets);

internal sealed class LegacyUnityAssetsReader
{
    private const int MaxStringBytes = 4096;
    private readonly IBinarySource _source;
    private long _position;
    private bool _bigEndian;
    private int _version;
    private long _dataOffset;

    public LegacyUnityAssetsReader(IBinarySource source)
    {
        _source = source;
    }

    public LegacyUnityAssetsManifest Read(OperationContext context)
    {
        if (_source.Length < 32) throw new InvalidDataException("Legacy Unity header is truncated.");

        uint metadataSize = ReadUInt32At(0);
        uint fileSize = ReadUInt32At(4);
        uint version = ReadUInt32At(8);
        uint dataOffset = ReadUInt32At(12);
        if (version is < 9 or >= 16) throw new InvalidDataException($"Unsupported legacy Unity version {version}.");
        if (metadataSize == 0 || metadataSize > _source.Length ||
            fileSize != (uint)Math.Min(_source.Length, uint.MaxValue) ||
            dataOffset > _source.Length || dataOffset < metadataSize)
        {
            throw new InvalidDataException("Legacy Unity header bounds are inconsistent.");
        }

        _version = (int)version;
        _dataOffset = dataOffset;
        _position = 16;
        _bigEndian = ReadByte() != 0;
        _position += 3; // reserved

        string unityVersion = _version >= 7 ? ReadCString() : "";
        int targetPlatform = _version >= 8 ? ReadInt32() : 0;
        bool enableTypeTree = _version < 13 || ReadByte() != 0;

        int typeCount = ReadInt32();
        if (typeCount < 0 || typeCount > context.Limits.MaxEntryCount)
        {
            throw new InvalidDataException($"Legacy Unity type count {typeCount} exceeds limit.");
        }

        for (int i = 0; i < typeCount; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int classId = ReadInt32();
            if (_version >= 13)
            {
                if (_version < 16 && classId < 0) Skip(16); // script id (Hash128)
                Skip(16); // old type hash (Hash128)
            }

            if (!enableTypeTree) continue;
            if (_version >= 12 || _version == 10)
            {
                int nodeCount = ReadInt32();
                int stringBufferSize = ReadInt32();
                if (nodeCount < 0 || stringBufferSize < 0) throw new InvalidDataException("Invalid legacy type tree.");
                long nodeSize = _version >= 19 ? 32L : 24L;
                Skip(checked(nodeCount * nodeSize + stringBufferSize));
            }
            else
            {
                SkipLegacyTypeTree();
            }
        }

        bool bigIdEnabled = false;
        if (_version is >= 7 and < 14) bigIdEnabled = ReadInt32() != 0;

        int objectCount = ReadInt32();
        if (objectCount < 0 || objectCount > context.Limits.MaxEntryCount)
        {
            throw new InvalidDataException($"Legacy Unity object count {objectCount} exceeds limit.");
        }

        var assets = new List<LegacyUnityAsset>(objectCount);
        for (int i = 0; i < objectCount; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            long pathId;
            if (bigIdEnabled) pathId = ReadInt64();
            else if (_version < 14) pathId = ReadInt32();
            else
            {
                Align4();
                pathId = ReadInt64();
            }

            long byteStart = _version >= 22 ? ReadInt64() : ReadUInt32();
            uint byteSize = ReadUInt32();
            _ = ReadInt32(); // type index
            int classId = _version < 16 ? ReadUInt16() : 0;
            if (_version < 11) _ = ReadUInt16(); // isDestroyed
            if (_version is >= 11 and < 17) _ = ReadInt16(); // scriptTypeIndex
            if (_version is 15 or 16) _ = ReadByte(); // stripped

            long absoluteOffset = checked(_dataOffset + byteStart);
            if (absoluteOffset < _dataOffset || absoluteOffset > _source.Length ||
                byteSize > _source.Length - absoluteOffset)
            {
                throw new InvalidDataException($"Legacy Unity object {pathId} payload is out of bounds.");
            }
            if (byteSize > int.MaxValue) throw new InvalidDataException("Legacy Unity object exceeds supported entry size.");

            assets.Add(new LegacyUnityAsset(pathId, absoluteOffset, (int)byteSize, classId));
        }

        return new LegacyUnityAssetsManifest(version, unityVersion, targetPlatform, assets);
    }

    private void SkipLegacyTypeTree()
    {
        var stack = new Stack<(int Level, int Remaining)>();
        stack.Push((0, 1));
        while (stack.Count > 0)
        {
            var (level, remaining) = stack.Pop();
            if (remaining > 1) stack.Push((level, remaining - 1));

            _ = ReadCString(); // type
            _ = ReadCString(); // name
            _ = ReadInt32(); // byte size
            if (_version == 2) _ = ReadInt32();
            if (_version != 3) _ = ReadInt32(); // index
            _ = ReadInt32(); // type flags
            _ = ReadInt32(); // version
            if (_version != 3) _ = ReadInt32(); // meta flag
            int children = ReadInt32();
            if (children < 0) throw new InvalidDataException("Invalid legacy type tree child count.");
            if (children > 0) stack.Push((level + 1, children));
        }
    }

    private void Skip(long count)
    {
        if (count < 0 || count > _source.Length - _position) throw new EndOfStreamException();
        _position = checked(_position + count);
    }

    private void Align4() => _position = (_position + 3) & ~3L;

    private byte ReadByte()
    {
        Span<byte> b = stackalloc byte[1];
        _source.ReadExactlyAt(_position, b);
        _position++;
        return b[0];
    }

    private ushort ReadUInt16()
    {
        Span<byte> b = stackalloc byte[2];
        _source.ReadExactlyAt(_position, b);
        _position += 2;
        return _bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(b) : BinaryPrimitives.ReadUInt16LittleEndian(b);
    }

    private short ReadInt16() => unchecked((short)ReadUInt16());

    private int ReadInt32()
    {
        Span<byte> b = stackalloc byte[4];
        _source.ReadExactlyAt(_position, b);
        _position += 4;
        return _bigEndian ? BinaryPrimitives.ReadInt32BigEndian(b) : BinaryPrimitives.ReadInt32LittleEndian(b);
    }

    private uint ReadUInt32()
    {
        Span<byte> b = stackalloc byte[4];
        _source.ReadExactlyAt(_position, b);
        _position += 4;
        return _bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(b) : BinaryPrimitives.ReadUInt32LittleEndian(b);
    }

    private long ReadInt64()
    {
        Span<byte> b = stackalloc byte[8];
        _source.ReadExactlyAt(_position, b);
        _position += 8;
        return _bigEndian ? BinaryPrimitives.ReadInt64BigEndian(b) : BinaryPrimitives.ReadInt64LittleEndian(b);
    }

    private string ReadCString()
    {
        int length = 0;
        while (length < MaxStringBytes && _position + length < _source.Length &&
               _source.ReadUInt8(_position + length) != 0)
        {
            length++;
        }
        if (length >= MaxStringBytes || _position + length >= _source.Length)
        {
            throw new InvalidDataException("Unterminated legacy Unity string.");
        }
        if (length == 0)
        {
            _position++;
            return "";
        }
        byte[] bytes = new byte[length];
        _source.ReadExactlyAt(_position, bytes);
        _position += length + 1;
        return Encoding.UTF8.GetString(bytes);
    }

    private uint ReadUInt32At(long offset)
    {
        Span<byte> b = stackalloc byte[4];
        _source.ReadExactlyAt(offset, b);
        return BinaryPrimitives.ReadUInt32BigEndian(b);
    }
}

internal sealed class LegacyUnityAssetsSession(
    string sourceName,
    IBinarySource owner,
    LegacyUnityAssetsManifest manifest) : IArchiveSession
{
    private sealed record Item(ArchiveEntry Entry, long Offset, int Size);

    private readonly List<Item> _items = BuildItems(manifest);

    public string FormatId => "archive.unity.assets";
    public string EngineFamily => "Unity";
    public string SourceName => sourceName;
    public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
    {
        ["unity.version"] = manifest.UnityVersion,
        ["unity.platform"] = manifest.TargetPlatform.ToString(),
        ["entryCount"] = manifest.Assets.Count.ToString(),
        ["variant"] = $"legacy-v{manifest.FormatVersion}"
    };

    private static List<Item> BuildItems(LegacyUnityAssetsManifest manifest)
    {
        var items = new List<Item>(manifest.Assets.Count);
        long nextId = 1;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in manifest.Assets)
        {
            string className = LegacyClassName(asset.ClassId);
            string stem = $"{className}_{asset.PathId}";
            string path = $"{className}/{stem}.bin";
            int suffix = 2;
            while (!used.Add(path))
            {
                path = $"{className}/{stem}_{suffix++}.bin";
            }
            var entry = new ArchiveEntry(
                new ArchiveEntryId(nextId++),
                path,
                path,
                asset.Size,
                asset.Size,
                ArchiveEntryCapabilities.Extract);
            items.Add(new Item(entry, asset.Offset, asset.Size));
        }
        return items;
    }

    private static string LegacyClassName(int classId)
    {
        if (Enum.IsDefined(typeof(AssetClassID), classId))
        {
            return ((AssetClassID)classId).ToString();
        }
        return $"Class_{classId}";
    }

    public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
    {
        foreach (var item in _items)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            yield return item.Entry;
        }
        await Task.CompletedTask;
    }

    public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        int index = (int)entryId.Value - 1;
        if (index < 0 || index >= _items.Count)
        {
            return ValueTask.FromResult(Result<IBinarySource>.Fail(
                DiagnosticCode.IoError,
                $"Entry {entryId} not found."));
        }

        var item = _items[index];
        return ValueTask.FromResult(Result<IBinarySource>.Ok(owner.Slice(item.Offset, item.Size)));
    }

    public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
    {
        var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
        if (!result.IsSuccess) return result.MapFailure<Stream>();
        using var source = result.Value;
        return Result<Stream>.Ok(source.OpenRead());
    }

    public async ValueTask DisposeAsync()
    {
        await owner.DisposeAsync().ConfigureAwait(false);
    }
}
