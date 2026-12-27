using System.Buffers.Binary;
using System.Security.Cryptography;

namespace GalForge.Engines.Tests.Classic;

public sealed class UnrealPakTests
{
    private const uint PakMagic = 0x5A6F12E1u;

    private sealed record SyntheticEntry(
        string Name,
        byte[] Data,
        uint CompressionMethod = 0,
        uint CompressionBlockSize = 0,
        bool Encrypted = false,
        bool Deleted = false,
        bool UnicodeName = false,
        bool ForceRelativeOffsets = false,
        bool ForceAbsoluteOffsets = false,
        int ExtraEncryptedPayloadPadding = 0,
        byte RawFlagsOverride = 0,
        bool UseRawFlagsOverride = false,
        bool OverrideUncompressedSize = false,
        long UncompressedSizeValue = 0,
        bool OverrideSize = false,
        long SizeValue = 0,
        bool OverrideBlockCount = false,
        int FakeBlockCount = 0,
        bool CorruptInlineSize = false,
        bool CorruptInlineOffset = false,
        bool CorruptInlineHash = false,
        bool AppendZlibTrailingByte = false,
        bool TruncateZlibBlock = false,
        bool OverlapFirstTwoBlocks = false,
        long? ManualOffset = null,
        long? ManualBlockStartOverride = null,
        long? ManualBlockEndOverride = null,
        ulong Timestamp = 0,
        bool CorruptInlineTimestamp = false);

    private static byte[] BuildUnrealPak(
        int version,
        IReadOnlyList<SyntheticEntry> entries,
        string mountPoint = "../../../Game/Content/",
        bool encryptedIndex = false,
        byte encryptedIndexByteOverride = 0,
        bool useEncryptedIndexByteOverride = false,
        byte[]? guid = null,
        string[]? compressionMethods = null,
        int v8SlotCount = 5,
        bool frozenIndex = false,
        bool corruptIndexHash = false,
        bool appendTrailingIndexByte = false,
        byte[]? rawIndexOverride = null,
        bool unicodeMountPoint = false,
        bool corruptMagic = false,
        byte[]? corruptCompressionSlot = null)
    {
        var archive = new List<byte>();
        bool compact = version == 8 && v8SlotCount == 4;
        bool hasTimestamp = version == 1;
        bool hasCompressionAndFlags = version >= 3;
        var index = new List<byte>();

        WriteFString(index, mountPoint, unicodeMountPoint);
        index.AddRange(I(entries.Count));

        foreach (var entry in entries)
        {
            WriteFString(index, entry.Name, entry.UnicodeName);

            if (entry.Deleted)
            {
                byte delFlags = entry.UseRawFlagsOverride ? entry.RawFlagsOverride : (byte)(0x02 | (entry.Encrypted ? 0x01 : 0x00));
                byte[] delHash = new byte[20];
                WriteEntryHeader(index, 0, 0, 0, 0, delHash, [], delFlags, 0, compact, hasTimestamp, hasCompressionAndFlags, entry.Timestamp);
                continue;
            }

            long entryOffset = entry.ManualOffset ?? archive.Count;
            bool isCompressed = entry.CompressionMethod != 0;
            bool useRelative = entry.ForceRelativeOffsets || (!entry.ForceAbsoluteOffsets && version >= 5);
            long relativeBase = useRelative ? entryOffset : 0L;

            var blocks = new List<(long Start, long End)>();
            var payload = new List<byte>();
            long logicalSize;
            long logicalUncompressed = entry.OverrideUncompressedSize ? entry.UncompressedSizeValue : entry.Data.Length;
            uint blockSize = entry.CompressionBlockSize;

            if (!isCompressed || !hasCompressionAndFlags)
            {
                payload.AddRange(entry.Data);
                if (entry.ExtraEncryptedPayloadPadding > 0)
                    payload.AddRange(new byte[entry.ExtraEncryptedPayloadPadding]);
                logicalSize = entry.OverrideSize ? entry.SizeValue : entry.Data.Length;
            }
            else if (entry.Data.Length == 0 && !entry.OverrideUncompressedSize)
            {
                logicalSize = entry.OverrideSize ? entry.SizeValue : 0;
            }
            else
            {
                uint effBlockSize = blockSize == 0 ? (uint)Math.Max(1, entry.Data.Length) : blockSize;
                int chunkCount = entry.Data.Length == 0 ? 0 : (entry.Data.Length - 1) / (int)effBlockSize + 1;
                long inlineHeaderSize = (compact ? 50L : 53L) + 4L + (long)chunkCount * 16L;
                long cursor = entryOffset + inlineHeaderSize;

                for (int i = 0; i < chunkCount; i++)
                {
                    int srcOff = i * (int)effBlockSize;
                    int srcLen = Math.Min((int)effBlockSize, entry.Data.Length - srcOff);
                    byte[] chunk = entry.Data.AsSpan(srcOff, srcLen).ToArray();
                    byte[] packed = Z(chunk);
                    if (entry.AppendZlibTrailingByte && i == 0)
                        packed = [.. packed, 0xEE];
                    if (entry.TruncateZlibBlock && i == 0)
                        packed = packed[..^2];

                    long start = entry.ManualBlockStartOverride ?? (cursor - relativeBase);
                    long end = entry.ManualBlockEndOverride ?? (cursor + packed.Length - relativeBase);
                    if (entry.OverlapFirstTwoBlocks && i == 1)
                        start = blocks[0].End - 1;

                    blocks.Add((start, end));
                    payload.AddRange(packed);
                    cursor += packed.Length;

                    if (entry.Encrypted && entry.ExtraEncryptedPayloadPadding > 0)
                    {
                        payload.AddRange(new byte[entry.ExtraEncryptedPayloadPadding]);
                        cursor += entry.ExtraEncryptedPayloadPadding;
                    }
                }

                logicalSize = entry.OverrideSize ? entry.SizeValue : payload.Count;
            }

            if (entry.OverrideBlockCount)
            {
                blocks.Clear();
                for (int i = 0; i < entry.FakeBlockCount; i++)
                    blocks.Add((0, 0));
            }

            byte flags = entry.UseRawFlagsOverride ? entry.RawFlagsOverride : (byte)(entry.Encrypted ? 0x01 : 0x00);
            byte[] entryHash = SHA1.HashData(payload.ToArray());

            WriteEntryHeader(index, entryOffset, logicalSize, logicalUncompressed, entry.CompressionMethod, entryHash, blocks, flags, blockSize, compact, hasTimestamp, hasCompressionAndFlags, entry.Timestamp);

            if (entry.ManualOffset is null)
            {
                byte[] inlineHash = (byte[])entryHash.Clone();
                if (entry.CorruptInlineHash) inlineHash[0] ^= 0xFF;
                ulong inlineTimestamp = entry.CorruptInlineTimestamp ? entry.Timestamp ^ 1UL : entry.Timestamp;
                WriteEntryHeader(
                    archive,
                    entry.CorruptInlineOffset ? 123 : 0,
                    entry.CorruptInlineSize ? logicalSize + 1 : logicalSize,
                    logicalUncompressed,
                    entry.CompressionMethod,
                    inlineHash,
                    blocks,
                    flags,
                    blockSize,
                    compact,
                    hasTimestamp,
                    hasCompressionAndFlags,
                    inlineTimestamp);
                archive.AddRange(payload);
            }
        }

        if (appendTrailingIndexByte)
            index.Add(0xAB);

        byte[] finalIndex = rawIndexOverride ?? index.ToArray();
        long indexOffset = archive.Count;
        archive.AddRange(finalIndex);

        byte[] indexHash = SHA1.HashData(finalIndex);
        if (corruptIndexHash)
            indexHash[0] ^= 0x5A;

        // Footer (FPakInfo)
        if (version >= 7)
            archive.AddRange(guid ?? new byte[16]);
        if (version >= 4)
            archive.Add(useEncryptedIndexByteOverride ? encryptedIndexByteOverride : (byte)(encryptedIndex ? 1 : 0));

        uint magic = corruptMagic ? PakMagic ^ 1u : PakMagic;
        archive.AddRange(BitConverter.GetBytes(magic));
        archive.AddRange(I(version));
        archive.AddRange(L(indexOffset));
        archive.AddRange(L(finalIndex.Length));
        archive.AddRange(indexHash);

        if (version == 9)
            archive.Add((byte)(frozenIndex ? 1 : 0));

        if (version >= 8)
        {
            int slots = version == 8 ? v8SlotCount : 5;
            for (int i = 0; i < slots; i++)
            {
                byte[] slot = new byte[32];
                if (i == 0 && corruptCompressionSlot is not null)
                {
                    corruptCompressionSlot.AsSpan(0, Math.Min(32, corruptCompressionSlot.Length)).CopyTo(slot);
                }
                else if (compressionMethods is not null && i < compressionMethods.Length)
                {
                    byte[] nameBytes = Encoding.ASCII.GetBytes(compressionMethods[i]);
                    nameBytes.CopyTo(slot, 0);
                }
                archive.AddRange(slot);
            }
        }

        return archive.ToArray();
    }

    private static void WriteEntryHeader(
        List<byte> target,
        long offset,
        long size,
        long uncompressedSize,
        uint compressionMethod,
        byte[] hash,
        IReadOnlyList<(long Start, long End)> blocks,
        byte flags,
        uint blockSize,
        bool compact,
        bool hasTimestamp,
        bool hasCompressionAndFlags,
        ulong timestamp)
    {
        target.AddRange(L(offset));
        target.AddRange(L(size));
        target.AddRange(L(uncompressedSize));
        if (compact) target.Add(checked((byte)compressionMethod));
        else target.AddRange(BitConverter.GetBytes(compressionMethod));
        if (hasTimestamp) target.AddRange(BitConverter.GetBytes(timestamp));
        target.AddRange(hash);
        if (hasCompressionAndFlags)
        {
            if (compressionMethod != 0)
            {
                target.AddRange(I(blocks.Count));
                foreach (var (start, end) in blocks)
                {
                    target.AddRange(L(start));
                    target.AddRange(L(end));
                }
            }
            target.Add(flags);
            target.AddRange(BitConverter.GetBytes(blockSize));
        }
    }

    private static void WriteFString(List<byte> target, string value, bool unicode)
    {
        if (value.Length == 0)
        {
            target.AddRange(I(0));
            return;
        }

        if (unicode)
        {
            target.AddRange(I(-(value.Length + 1)));
            target.AddRange(Encoding.Unicode.GetBytes(value));
            target.Add(0);
            target.Add(0);
        }
        else
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            target.AddRange(I(bytes.Length + 1));
            target.AddRange(bytes);
            target.Add(0);
        }
    }

    private static async Task<List<ArchiveEntry>> ReadAllEntriesAsync(IArchiveSession session, OperationContext? ctx = null)
    {
        var list = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(ctx ?? Default))
            list.Add(entry);
        return list;
    }

    [Theory]
    [InlineData(1, 0, "v1")]
    [InlineData(2, 0, "v2")]
    [InlineData(3, 0, "v3")]
    [InlineData(4, 0, "v4")]
    [InlineData(5, 0, "v5")]
    [InlineData(6, 0, "v6")]
    [InlineData(7, 0, "v7")]
    [InlineData(8, 4, "v8A")]
    [InlineData(8, 5, "v8B")]
    [InlineData(9, 0, "v9")]
    public async Task OpensAndExtractsRawEntriesAcrossSupportedVersions(int version, int v8Slots, string expectedVariant)
    {
        byte[] textData = "Hello Unreal PAK!"u8.ToArray();
        byte[] pak = BuildUnrealPak(
            version,
            [
                new("Sub\\Dir/Hello.txt", textData, Timestamp: version == 1 ? 1700000000UL : 0UL),
                new("Empty.bin", [], Timestamp: version == 1 ? 1700000001UL : 0UL),
                new("文本/测试.txt", "UnicodePath"u8.ToArray(), UnicodeName: true, Timestamp: version == 1 ? 1700000002UL : 0UL)
            ],
            guid: version >= 7 ? [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16] : null,
            v8SlotCount: v8Slots > 0 ? v8Slots : 5,
            frozenIndex: false);

        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var probe = format.Probe("game.pak", source, Default.Limits);
        Assert.True(probe.IsMatch);
        Assert.False(probe.IsProtected);
        Assert.False(probe.IsUnsupportedVariant);
        Assert.Equal(expectedVariant, probe.VariantHint);

        var open = await format.OpenAsync("game.pak", source, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        Assert.Equal(expectedVariant, session.Metadata["unreal.variant"]);
        Assert.Equal("flat", session.Metadata["unreal.indexType"]);
        Assert.Equal("../../../Game/Content/", session.Metadata["unreal.mountPoint"]);
        Assert.Equal(version >= 7 ? "true" : "false", session.Metadata["unreal.hasEncryptionKeyGuid"]);
        if (version == 9)
            Assert.Equal("false", session.Metadata["unreal.indexIsFrozen"]);

        var entries = await ReadAllEntriesAsync(session);
        Assert.Equal(3, entries.Count);
        Assert.Equal("Sub/Dir/Hello.txt", entries[0].NormalizedPath);
        Assert.Equal("Empty.bin", entries[1].NormalizedPath);
        Assert.Equal("文本/测试.txt", entries[2].NormalizedPath);
        Assert.All(entries, e => Assert.True((e.Capabilities & (ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess)) != 0));

        var srcRes = await session.OpenEntrySourceAsync(entries[0].Id, Default);
        Assert.True(srcRes.IsSuccess, srcRes.Error?.Message);
        using var entrySource = srcRes.Value;
        using var entryStream = (await session.OpenEntryStreamAsync(entries[0].Id, Default)).Value;
        using var emptyData = (await session.OpenEntrySourceAsync(entries[1].Id, Default)).Value;
        using var unicodeData = (await session.OpenEntrySourceAsync(entries[2].Id, Default)).Value;

        await session.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => source.ReadUInt8(0));
        Assert.Equal(textData, await entrySource.ReadAllBytesBoundedAsync(1024));
        byte[] copied = new byte[textData.Length];
        await entryStream.ReadExactlyAsync(copied);
        Assert.Equal(textData, copied);
        Assert.Empty(await emptyData.ReadAllBytesBoundedAsync(16));
        Assert.Equal("UnicodePath"u8.ToArray(), await unicodeData.ReadAllBytesBoundedAsync(1024));
    }

    [Theory]
    [InlineData(3, 0, 0x01u)]
    [InlineData(4, 0, 0x11u)] // COMPRESS_ZLIB | COMPRESS_BiasMemory
    [InlineData(5, 0, 0x01u)]
    [InlineData(7, 0, 0x01u)]
    [InlineData(8, 4, 2u)] // 1-based index into ["Oodle", "Zlib"]
    [InlineData(8, 5, 2u)]
    [InlineData(9, 5, 2u)]
    public async Task DecompressesMultiBlockZlibEntriesForAbsoluteAndRelativeOffsets(int version, int v8Slots, uint compressionMethod)
    {
        byte[] payload = Enumerable.Range(0, 2500).Select(i => (byte)((i * 37) & 0xFF)).ToArray();
        byte[] pak = BuildUnrealPak(
            version,
            [
                new("Data/MultiBlock.bin", payload, CompressionMethod: compressionMethod, CompressionBlockSize: 1024),
                new("Data/ZeroCompressed.bin", [], CompressionMethod: compressionMethod, CompressionBlockSize: 0)
            ],
            compressionMethods: version >= 8 ? ["Oodle", "Zlib"] : null,
            v8SlotCount: v8Slots > 0 ? v8Slots : 5);

        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("compressed.pak", source, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        var entries = await ReadAllEntriesAsync(session);
        Assert.Equal(2, entries.Count);
        Assert.Equal("Zlib", entries[0].Metadata!["unreal.compression"]);
        Assert.Equal("3", entries[0].Metadata!["unreal.blockCount"]);

        var read0 = await session.OpenEntrySourceAsync(entries[0].Id, Default);
        Assert.True(read0.IsSuccess, read0.Error?.Message);
        using var src0 = read0.Value;
        Assert.Equal(payload, await src0.ReadAllBytesBoundedAsync(10_000));

        var read1 = await session.OpenEntrySourceAsync(entries[1].Id, Default);
        Assert.True(read1.IsSuccess, read1.Error?.Message);
        using var src1 = read1.Value;
        Assert.Empty(await src1.ReadAllBytesBoundedAsync(16));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task MarksEncryptedEntriesProtectedWhileKeepingPlainEntriesReadable(int version)
    {
        byte[] plain = "VisibleAsset"u8.ToArray();
        byte[] encRaw = "SecretRawPayload!"u8.ToArray();
        byte[] encZlib = Encoding.ASCII.GetBytes(new string('A', 200));

        byte[] pak = BuildUnrealPak(
            version,
            [
                new("Public/Ok.txt", plain),
                new("Private/Raw.bin", encRaw, Encrypted: true, ExtraEncryptedPayloadPadding: 15),
                new("Private/Zip.bin", encZlib, CompressionMethod: 1u, CompressionBlockSize: 128, Encrypted: true, ExtraEncryptedPayloadPadding: 8)
            ],
            compressionMethods: version >= 8 ? ["Zlib"] : null);

        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var probe = format.Probe("mixed.pak", source, Default.Limits);
        Assert.True(probe.IsMatch);
        Assert.False(probe.IsProtected);

        var open = await format.OpenAsync("mixed.pak", source, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        Assert.Equal("2", session.Metadata["unreal.encryptedEntryCount"]);

        var entries = await ReadAllEntriesAsync(session);
        Assert.Equal(3, entries.Count);

        using var okSrc = (await session.OpenEntrySourceAsync(entries[0].Id, Default)).Value;
        Assert.Equal(plain, await okSrc.ReadAllBytesBoundedAsync(1024));

        for (int i = 1; i <= 2; i++)
        {
            Assert.Equal(ArchiveEntryCapabilities.Protected, entries[i].Capabilities);
            Assert.Equal("true", entries[i].Metadata!["unreal.encrypted"]);
            Assert.True(entries[i].Metadata!.ContainsKey("unavailableReason"));

            var failSrc = await session.OpenEntrySourceAsync(entries[i].Id, Default);
            Assert.False(failSrc.IsSuccess);
            Assert.Equal(DiagnosticCode.ProtectedResource, failSrc.Error!.Code);
            Assert.Null(failSrc.Error.Requirement);

            var failStream = await session.OpenEntryStreamAsync(entries[i].Id, Default);
            Assert.False(failStream.IsSuccess);
            Assert.Equal(DiagnosticCode.ProtectedResource, failStream.Error!.Code);
        }
    }

    [Fact]
    public async Task HandlesDeleteRecordsAndUnsupportedCompressionMethodsGracefully()
    {
        byte[] plain = "StillReadable"u8.ToArray();
        byte[] pakV8 = BuildUnrealPak(
            8,
            [
                new("Keep/File.txt", plain),
                new("Removed/Old.uasset", [], Deleted: true),
                new("Packed/Custom.bin", "0123456789ABCDEF"u8.ToArray(), CompressionMethod: 1u, CompressionBlockSize: 64)
            ],
            compressionMethods: ["CustomUnknown", "Zlib"]);

        var format = new UnrealPakArchiveFormat();
        using var srcV8 = new MemoryBinarySource(pakV8);
        var openV8 = await format.OpenAsync("patch.pak", srcV8, Default);
        Assert.True(openV8.IsSuccess, openV8.Error?.Message);
        await using var session = openV8.Value;
        Assert.Equal("1", session.Metadata["unreal.deleteRecordCount"]);
        Assert.Equal("CustomUnknown,Zlib", session.Metadata["unreal.compressionMethods"]);

        var entries = await ReadAllEntriesAsync(session);
        Assert.Equal(3, entries.Count);

        using var ok = (await session.OpenEntrySourceAsync(entries[0].Id, Default)).Value;
        Assert.Equal(plain, await ok.ReadAllBytesBoundedAsync(128));

        Assert.Equal(ArchiveEntryCapabilities.None, entries[1].Capabilities);
        Assert.Equal("true", entries[1].Metadata!["unreal.deleted"]);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await session.OpenEntrySourceAsync(entries[1].Id, Default)).Error!.Code);

        Assert.Equal(ArchiveEntryCapabilities.None, entries[2].Capabilities);
        Assert.Equal("CustomUnknown", entries[2].Metadata!["unreal.compression"]);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await session.OpenEntrySourceAsync(entries[2].Id, Default)).Error!.Code);

        // Unknown legacy compression flag (0x08) in v6 is also marked unavailable cleanly.
        byte[] pakV6 = BuildUnrealPak(6, [new("Old/Unknown.bin", "abcdef"u8.ToArray(), CompressionMethod: 0x08u, CompressionBlockSize: 64)]);
        using var srcV6 = new MemoryBinarySource(pakV6);
        await using var s6 = (await format.OpenAsync("v6.pak", srcV6, Default)).Value;
        var e6 = Assert.Single(await ReadAllEntriesAsync(s6));
        Assert.Equal(ArchiveEntryCapabilities.None, e6.Capabilities);
        Assert.Equal("0x8", e6.Metadata!["unreal.compression"]);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await s6.OpenEntrySourceAsync(e6.Id, Default)).Error!.Code);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public async Task AllowsValidEmptyFlatIndexArchive(int version)
    {
        byte[] pak = BuildUnrealPak(version, [], mountPoint: "../../../");
        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("empty.pak", source, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        Assert.Empty(await ReadAllEntriesAsync(session));
    }

    [Fact]
    public void ProbeRejectsNonUnrealGarbageTruncatedAndInvalidFooterFields()
    {
        var format = new UnrealPakArchiveFormat();

        using (var zeros = new MemoryBinarySource(new byte[256]))
            Assert.False(format.Probe("a.pak", zeros, Default.Limits).IsMatch);

        using (var shortBuf = new MemoryBinarySource(new byte[20]))
            Assert.False(format.Probe("a.pak", shortBuf, Default.Limits).IsMatch);

        byte[] badMagic = BuildUnrealPak(4, [new("a.txt", [1])], corruptMagic: true);
        using (var s = new MemoryBinarySource(badMagic))
            Assert.False(format.Probe("a.pak", s, Default.Limits).IsMatch);

        byte[] badEncFlag = BuildUnrealPak(4, [new("a.txt", [1])], encryptedIndexByteOverride: 2, useEncryptedIndexByteOverride: true);
        using (var s = new MemoryBinarySource(badEncFlag))
            Assert.False(format.Probe("a.pak", s, Default.Limits).IsMatch);

        byte[] nonZeroAfterNul = new byte[32];
        Encoding.ASCII.GetBytes("Zlib").CopyTo(nonZeroAfterNul, 0);
        nonZeroAfterNul[10] = 0x41;
        byte[] badSlot = BuildUnrealPak(8, [new("a.txt", [1])], corruptCompressionSlot: nonZeroAfterNul);
        using (var s = new MemoryBinarySource(badSlot))
            Assert.False(format.Probe("a.pak", s, Default.Limits).IsMatch);

        byte[] v8b = BuildUnrealPak(8, [new("a.txt", [1])], v8SlotCount: 5);
        using (var s = new MemoryBinarySource(v8b))
        {
            Assert.False(format.Probe("a.pak", s, new ResourceLimits { MaxProbeBytes = 100 }).IsMatch);
            Assert.True(format.Probe("a.pak", s, new ResourceLimits { MaxProbeBytes = 221 }).IsMatch);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MarksLegacyV1AndV2CompressedEntriesUnavailable(int version)
    {
        byte[] pak = BuildUnrealPak(version, [new("Old/LegacyZlib.bin", "abcdef"u8.ToArray(), CompressionMethod: 0x01u)]);
        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync($"v{version}.pak", source, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        var entry = Assert.Single(await ReadAllEntriesAsync(session));
        Assert.Equal(ArchiveEntryCapabilities.None, entry.Capabilities);
        Assert.Equal("Zlib", entry.Metadata!["unreal.compression"]);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await session.OpenEntrySourceAsync(entry.Id, Default)).Error!.Code);
    }

    [Fact]
    public async Task RejectsV1InlineTimestampMismatch()
    {
        byte[] pak = BuildUnrealPak(1, [new("a.bin", [1, 2, 3], Timestamp: 12345UL, CorruptInlineTimestamp: true)]);
        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        await using var session = (await format.OpenAsync("v1.pak", source, Default)).Value;
        var res = await session.OpenEntrySourceAsync(new(0), Default);
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
    }

    [Theory]
    [InlineData(4, 0, "v4")]
    [InlineData(7, 0, "v7")]
    [InlineData(8, 4, "v8A")]
    [InlineData(8, 5, "v8B")]
    [InlineData(9, 5, "v9")]
    public async Task RejectsEncryptedIndexArchiveWithoutPromptingForKeys(int version, int v8Slots, string expectedVariant)
    {
        byte[] pak = BuildUnrealPak(
            version,
            [new("a.txt", [1, 2, 3])],
            encryptedIndex: true,
            v8SlotCount: v8Slots > 0 ? v8Slots : 5);

        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var probe = format.Probe("enc.pak", source, Default.Limits);
        Assert.True(probe.IsMatch);
        Assert.True(probe.IsProtected);
        Assert.Equal(expectedVariant, probe.VariantHint);

        var open = await format.OpenAsync("enc.pak", source, Default);
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.ProtectedResource, open.Error!.Code);
        Assert.Null(open.Error.Requirement);
        Assert.Equal(pak[0], source.ReadUInt8(0));
    }

    [Fact]
    public async Task RejectsFrozenV9IndexCleanly()
    {
        byte[] pak = BuildUnrealPak(9, [new("a.txt", [1])], frozenIndex: true);
        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);

        var probe = format.Probe("frozen.pak", source, Default.Limits);
        Assert.True(probe.IsMatch);
        Assert.False(probe.IsProtected);
        Assert.True(probe.IsUnsupportedVariant);
        Assert.Equal("v9", probe.VariantHint);

        var open = await format.OpenAsync("frozen.pak", source, Default);
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, open.Error!.Code);
    }

    [Fact]
    public async Task RejectsCorruptedIndexHashTrailingBytesAndInvalidFStrings()
    {
        var format = new UnrealPakArchiveFormat();

        byte[] badHash = BuildUnrealPak(4, [new("a.txt", [1])], corruptIndexHash: true);
        using (var s = new MemoryBinarySource(badHash))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        byte[] trailing = BuildUnrealPak(4, [new("a.txt", [1])], appendTrailingIndexByte: true);
        using (var s = new MemoryBinarySource(trailing))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Missing NUL terminator in mount point FString.
        byte[] noNul = [.. I(3), (byte)'a', (byte)'b', (byte)'c', .. I(0)];
        using (var s = new MemoryBinarySource(BuildUnrealPak(4, [], rawIndexOverride: noNul)))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Embedded NUL byte in FString.
        byte[] innerNul = [.. I(3), (byte)'a', 0, 0, .. I(0)];
        using (var s = new MemoryBinarySource(BuildUnrealPak(4, [], rawIndexOverride: innerNul)))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // int.MinValue FString length guard.
        byte[] minLen = [.. I(int.MinValue), .. I(0)];
        using (var s = new MemoryBinarySource(BuildUnrealPak(4, [], rawIndexOverride: minLen)))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("a/../b.txt")]
    [InlineData("/abs.txt")]
    [InlineData("C:/win.txt")]
    [InlineData("CON.txt")]
    [InlineData("bad./file.txt")]
    [InlineData("a:stream")]
    [InlineData("bad\u0001name.txt")]
    public async Task RejectsUnsafeEntryPaths(string badPath)
    {
        byte[] pak = BuildUnrealPak(5, [new(badPath, [1, 2, 3])]);
        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("badpath.pak", source, Default);
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.PathValidationFailed, open.Error!.Code);
    }

    [Fact]
    public async Task RejectsDuplicateNormalizedPathsCaseInsensitively()
    {
        byte[] pak = BuildUnrealPak(5, [new("Dir/File.txt", [1]), new("dir\\file.txt", [2])]);
        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("dup.pak", source, Default);
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.CollisionDetected, open.Error!.Code);
    }

    [Fact]
    public async Task RejectsOutOfBoundsOverlappingBadBlocksAndInlineMismatches()
    {
        var format = new UnrealPakArchiveFormat();

        // v5 accidentally storing absolute block offsets (outside relative range).
        byte[] wrongRel = BuildUnrealPak(5, [new("a.bin", new byte[128], CompressionMethod: 1, CompressionBlockSize: 64, ForceAbsoluteOffsets: true), new("pad.txt", [1])]);
        // Ensure entry offset is non-zero so absolute != relative.
        byte[] wrongRelNonZero = BuildUnrealPak(5, [new("pad.txt", [1]), new("a.bin", new byte[128], CompressionMethod: 1, CompressionBlockSize: 64, ForceAbsoluteOffsets: true)]);
        using (var s = new MemoryBinarySource(wrongRelNonZero))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);
        using (var s0 = new MemoryBinarySource(wrongRel))
            Assert.True((await format.OpenAsync("a.pak", s0, Default)).IsSuccess);

        // v3 accidentally storing relative block offsets when entry offset > 0.
        byte[] wrongAbs = BuildUnrealPak(3, [new("pad.txt", [1]), new("a.bin", new byte[128], CompressionMethod: 1, CompressionBlockSize: 64, ForceRelativeOffsets: true)]);
        using (var s = new MemoryBinarySource(wrongAbs))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Overlapping compression blocks.
        byte[] overlapBlocks = BuildUnrealPak(5, [new("a.bin", new byte[128], CompressionMethod: 1, CompressionBlockSize: 64, OverlapFirstTwoBlocks: true)]);
        using (var s = new MemoryBinarySource(overlapBlocks))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Block count mismatch vs UncompressedSize / CompressionBlockSize.
        byte[] badBlockCount = BuildUnrealPak(5, [new("a.bin", new byte[128], CompressionMethod: 1, CompressionBlockSize: 64, OverrideBlockCount: true, FakeBlockCount: 1)]);
        using (var s = new MemoryBinarySource(badBlockCount))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Forged huge block count cannot allocate.
        var badIndex = new List<byte>();
        WriteFString(badIndex, "../../../", false);
        badIndex.AddRange(I(1));
        WriteFString(badIndex, "bomb.bin", false);
        badIndex.AddRange(L(0)); // Offset
        badIndex.AddRange(L(10)); // Size
        badIndex.AddRange(L(100)); // UncompressedSize
        badIndex.AddRange(BitConverter.GetBytes(1u)); // Zlib
        badIndex.AddRange(new byte[20]); // Hash
        badIndex.AddRange(I(100_000_000)); // Huge block count
        badIndex.Add(0);
        badIndex.AddRange(BitConverter.GetBytes(64u));
        using (var s = new MemoryBinarySource(BuildUnrealPak(5, [], rawIndexOverride: badIndex.ToArray())))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // v8 compression method index out of range.
        byte[] badMethodIdx = BuildUnrealPak(8, [new("a.bin", [1, 2, 3], CompressionMethod: 9u, CompressionBlockSize: 64)], compressionMethods: ["Zlib"]);
        using (var s = new MemoryBinarySource(badMethodIdx))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Overlapping entries.
        byte[] overlapEntries = BuildUnrealPak(5, [new("first.bin", new byte[100]), new("second.bin", new byte[10], ManualOffset: 10)]);
        using (var s = new MemoryBinarySource(overlapEntries))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Entry payload extending into index / past archive end.
        byte[] oobEntry = BuildUnrealPak(5, [new("oob.bin", [1], OverrideSize: true, SizeValue: 10_000, OverrideUncompressedSize: true, UncompressedSizeValue: 10_000)]);
        using (var s = new MemoryBinarySource(oobEntry))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Uncompressed Size != UncompressedSize.
        byte[] sizeMismatch = BuildUnrealPak(5, [new("a.bin", [1, 2, 3], OverrideUncompressedSize: true, UncompressedSizeValue: 4)]);
        using (var s = new MemoryBinarySource(sizeMismatch))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Invalid Flag_Deleted bit in v5.
        byte[] badFlag = BuildUnrealPak(5, [new("a.bin", [1], UseRawFlagsOverride: true, RawFlagsOverride: 0x02)]);
        using (var s = new MemoryBinarySource(badFlag))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("a.pak", s, Default)).Error!.Code);

        // Inline header mismatches are caught when opening the entry.
        foreach (var entry in new[]
                 {
                     new SyntheticEntry("a.bin", [1, 2, 3], CorruptInlineSize: true),
                     new SyntheticEntry("b.bin", [1, 2, 3], CorruptInlineOffset: true),
                     new SyntheticEntry("c.bin", [1, 2, 3], CorruptInlineHash: true)
                 })
        {
            byte[] pak = BuildUnrealPak(5, [entry]);
            using var s = new MemoryBinarySource(pak);
            await using var session = (await format.OpenAsync("a.pak", s, Default)).Value;
            var res = await session.OpenEntrySourceAsync(new(0), Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
        }

        // Corrupted/truncated/trailing-byte zlib blocks fail on extraction.
        foreach (var entry in new[]
                 {
                     new SyntheticEntry("t.bin", new byte[64], CompressionMethod: 1, CompressionBlockSize: 64, TruncateZlibBlock: true),
                     new SyntheticEntry("p.bin", new byte[64], CompressionMethod: 1, CompressionBlockSize: 64, AppendZlibTrailingByte: true)
                 })
        {
            byte[] pak = BuildUnrealPak(5, [entry]);
            using var s = new MemoryBinarySource(pak);
            await using var session = (await format.OpenAsync("a.pak", s, Default)).Value;
            var res = await session.OpenEntrySourceAsync(new(0), Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
        }
    }

    [Fact]
    public async Task EnforcesResourceLimitsAndCancellation()
    {
        byte[] payload = Enumerable.Repeat((byte)0x42, 512).ToArray();
        byte[] pak = BuildUnrealPak(5,
        [
            new("One.bin", payload, CompressionMethod: 1, CompressionBlockSize: 256),
            new("Two.bin", "hello"u8.ToArray())
        ]);

        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);

        var smallIndex = new OperationContext { Limits = new ResourceLimits { MaxIndexBytes = 16 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("a.pak", source, smallIndex)).Error!.Code);

        var smallEntries = new OperationContext { Limits = new ResourceLimits { MaxEntryCount = 1 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("a.pak", source, smallEntries)).Error!.Code);

        var smallMeta = new OperationContext { Limits = new ResourceLimits { MaxMetadataBytes = 16 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("a.pak", source, smallMeta)).Error!.Code);

        await using var session = (await format.OpenAsync("a.pak", source, Default)).Value;
        var smallExtract = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 100 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(0), smallExtract)).Error!.Code);

        var smallMemory = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 100 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(0), smallMemory)).Error!.Code);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = new OperationContext { CancellationToken = cts.Token };
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await format.OpenAsync("a.pak", source, cancelled));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await ReadAllEntriesAsync(session, cancelled));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await session.OpenEntrySourceAsync(new(0), cancelled));
    }
}
