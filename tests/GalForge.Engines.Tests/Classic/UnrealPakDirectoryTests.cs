using System.Globalization;
using System.Security.Cryptography;

namespace GalForge.Engines.Tests.Classic;

public sealed class UnrealPakDirectoryTests
{
    private const uint PakMagic = 0x5A6F12E1u;
    private const int InvalidLocation = int.MinValue;
    private const int UnusedLocation = int.MaxValue;

    private enum EntryStorage
    {
        Encoded = 0,
        Unencoded = 1,
        InvalidLocation = 2
    }

    private sealed record DirectoryFileSpec(
        string Directory,
        string FileName,
        byte[] Data,
        EntryStorage Storage = EntryStorage.Encoded,
        uint CompressionMethod = 0,
        uint CompressionBlockSize = 0,
        bool Encrypted = false,
        bool Deleted = false,
        bool UnicodeDirectory = false,
        bool UnicodeFileName = false,
        bool Force64BitOffset = false,
        bool Force64BitUncompressedSize = false,
        bool Force64BitCompressedSize = false,
        bool CorruptInlineSize = false,
        bool CorruptInlineOffset = false,
        bool CorruptInlineBlockSize = false,
        bool AppendZlibTrailingByte = false,
        bool TruncateZlibBlock = false,
        bool ForceExplicitBlockSize = false,
        int? LocationOverride = null,
        long? ManualOffset = null);

    private static long Align16(long value) => (value + 15L) & ~15L;

    private static byte[] BuildDirectoryPak(
        int version,
        IReadOnlyList<DirectoryFileSpec> files,
        IReadOnlyList<string>? extraDirectories = null,
        string mountPoint = "../../../Game/Content/",
        string[]? compressionMethods = null,
        bool includePathHashIndex = true,
        bool includeFullDirectoryIndex = true,
        byte[]? pathHashPayloadOverride = null,
        bool encryptedIndex = false,
        bool corruptPrimaryHash = false,
        bool corruptPathHashSha1 = false,
        bool corruptFullDirHash = false,
        bool appendTrailingPrimaryByte = false,
        bool appendTrailingFullDirByte = false,
        uint hasPathHashFlagOverride = 0,
        bool useHasPathHashFlagOverride = false,
        uint hasFullDirFlagOverride = 0,
        bool useHasFullDirFlagOverride = false,
        int? declaredEntryCountOverride = null,
        bool overlapFullDirWithPrimary = false,
        bool overlapPathHashWithFullDir = false,
        bool overlapEncodedEntries = false,
        byte[]? rawEncodedOverride = null,
        byte[]? rawFullDirOverride = null,
        ulong pathHashSeed = 0x123456789ABCDEF0UL,
        byte[]? guid = null,
        bool forceDuplicateDirectoryKey = false,
        int? unencodedCountOverride = null,
        int? fakeDirectoryCountOverride = null)
    {
        var archive = new List<byte>();
        var encoded = new List<byte>();
        var unencoded = new List<byte>();
        var dirEntries = new List<(string Dir, bool UnicodeDir, List<(string FileName, bool UnicodeFile, int Location)> Files)>();

        void AddToDir(string dir, bool unicodeDir, string fileName, bool unicodeFile, int location)
        {
            if (!forceDuplicateDirectoryKey)
            {
                for (int i = 0; i < dirEntries.Count; i++)
                {
                    if (string.Equals(dirEntries[i].Dir, dir, StringComparison.Ordinal))
                    {
                        dirEntries[i].Files.Add((fileName, unicodeFile, location));
                        return;
                    }
                }
            }

            dirEntries.Add((dir, unicodeDir, [(fileName, unicodeFile, location)]));
        }

        if (extraDirectories is not null)
        {
            foreach (string dir in extraDirectories)
                dirEntries.Add((dir, dir.Any(static c => c > 127), []));
        }

        int unencodedListIndex = 0;
        foreach (var file in files)
        {
            if (file.Storage == EntryStorage.InvalidLocation)
            {
                AddToDir(file.Directory, file.UnicodeDirectory, file.FileName, file.UnicodeFileName, file.LocationOverride ?? InvalidLocation);
                continue;
            }

            if (file.Deleted)
            {
                int loc = file.LocationOverride ?? -(unencodedListIndex + 1);
                unencodedListIndex++;
                WriteUnencodedHeader(unencoded, 0, 0, 0, 0, new byte[20], [], 0x02, 0);
                AddToDir(file.Directory, file.UnicodeDirectory, file.FileName, file.UnicodeFileName, loc);
                continue;
            }

            long entryOffset = file.ManualOffset ?? archive.Count;
            bool isCompressed = file.CompressionMethod != 0;
            var blocks = new List<(long Start, long End)>();
            var packedBlockLengths = new List<uint>();
            var payload = new List<byte>();
            long uncompressedSize = file.Data.Length;
            uint blockSize = file.CompressionBlockSize;
            long logicalSize;

            if (!isCompressed)
            {
                payload.AddRange(file.Data);
                if (file.Encrypted)
                {
                    long aligned = Align16(file.Data.Length);
                    if (aligned > file.Data.Length)
                        payload.AddRange(new byte[aligned - file.Data.Length]);
                    logicalSize = aligned;
                }
                else
                {
                    logicalSize = file.Data.Length;
                }
            }
            else if (file.Data.Length == 0)
            {
                logicalSize = 0;
            }
            else
            {
                uint effBlockSize = blockSize == 0 ? (uint)Math.Max(1, file.Data.Length) : blockSize;
                int chunkCount = (file.Data.Length - 1) / (int)effBlockSize + 1;
                long inlineHeaderSize = 53L + 4L + (long)chunkCount * 16L;
                long cursor = inlineHeaderSize;

                for (int i = 0; i < chunkCount; i++)
                {
                    int srcOff = i * (int)effBlockSize;
                    int srcLen = Math.Min((int)effBlockSize, file.Data.Length - srcOff);
                    byte[] chunk = file.Data.AsSpan(srcOff, srcLen).ToArray();
                    byte[] packed = Z(chunk);
                    if (file.AppendZlibTrailingByte && i == 0)
                        packed = [.. packed, 0xEE];
                    if (file.TruncateZlibBlock && i == 0)
                        packed = packed[..^2];

                    packedBlockLengths.Add(checked((uint)packed.Length));
                    blocks.Add((cursor, cursor + packed.Length));
                    payload.AddRange(packed);

                    long step = file.Encrypted ? Align16(packed.Length) : packed.Length;
                    if (file.Encrypted && step > packed.Length)
                        payload.AddRange(new byte[step - packed.Length]);
                    cursor += step;
                }

                logicalSize = payload.Count;
            }

            byte flags = file.Encrypted ? (byte)0x01 : (byte)0x00;
            byte[] entryHash = SHA1.HashData(payload.ToArray());

            int location;
            if (file.Storage == EntryStorage.Encoded)
            {
                int encodedOffset = overlapEncodedEntries && encoded.Count > 0 ? 1 : encoded.Count;
                if (!overlapEncodedEntries)
                {
                    WriteEncodedEntry(
                        encoded,
                        entryOffset,
                        uncompressedSize,
                        logicalSize,
                        file.CompressionMethod,
                        file.Encrypted,
                        blockSize,
                        packedBlockLengths,
                        file.Force64BitOffset,
                        file.Force64BitUncompressedSize,
                        file.Force64BitCompressedSize,
                        file.ForceExplicitBlockSize);
                }

                location = file.LocationOverride ?? encodedOffset;
            }
            else
            {
                WriteUnencodedHeader(unencoded, entryOffset, logicalSize, uncompressedSize, file.CompressionMethod, entryHash, blocks, flags, blockSize);
                location = file.LocationOverride ?? -(unencodedListIndex + 1);
                unencodedListIndex++;
            }

            AddToDir(file.Directory, file.UnicodeDirectory, file.FileName, file.UnicodeFileName, location);

            if (file.ManualOffset is null)
            {
                WriteUnencodedHeader(
                    archive,
                    file.CorruptInlineOffset ? 42 : 0,
                    file.CorruptInlineSize ? logicalSize + 1 : logicalSize,
                    uncompressedSize,
                    file.CompressionMethod,
                    entryHash,
                    blocks,
                    flags,
                    file.CorruptInlineBlockSize ? blockSize + 1 : blockSize);
                archive.AddRange(payload);
            }
        }

        byte[] finalEncoded = rawEncodedOverride ?? encoded.ToArray();
        byte[] finalPathHash = pathHashPayloadOverride ?? [.. I(0), .. I(0)];
        byte[] finalFullDir = rawFullDirOverride ?? BuildFullDirectoryBytes(dirEntries, appendTrailingFullDirByte, fakeDirectoryCountOverride);

        long primaryOffset = archive.Count;
        // Reserve placeholder space by computing exact primary size after writing offsets.
        byte[] pathHashSha1 = SHA1.HashData(finalPathHash);
        if (corruptPathHashSha1) pathHashSha1[0] ^= 0x55;
        byte[] fullDirSha1 = SHA1.HashData(finalFullDir);
        if (corruptFullDirHash) fullDirSha1[0] ^= 0xAA;

        byte[] BuildPrimary(long pOffset, long fOffset)
        {
            var primary = new List<byte>();
            WriteFString(primary, mountPoint, false);
            primary.AddRange(I(declaredEntryCountOverride ?? files.Count));
            primary.AddRange(BitConverter.GetBytes(pathHashSeed));

            uint hasPh = useHasPathHashFlagOverride ? hasPathHashFlagOverride : (includePathHashIndex ? 1u : 0u);
            primary.AddRange(BitConverter.GetBytes(hasPh));
            if (includePathHashIndex)
            {
                primary.AddRange(L(pOffset));
                primary.AddRange(L(finalPathHash.Length));
                primary.AddRange(pathHashSha1);
            }

            uint hasFd = useHasFullDirFlagOverride ? hasFullDirFlagOverride : (includeFullDirectoryIndex ? 1u : 0u);
            primary.AddRange(BitConverter.GetBytes(hasFd));
            if (includeFullDirectoryIndex)
            {
                primary.AddRange(L(fOffset));
                primary.AddRange(L(finalFullDir.Length));
                primary.AddRange(fullDirSha1);
            }

            primary.AddRange(I(finalEncoded.Length));
            primary.AddRange(finalEncoded);
            primary.AddRange(I(unencodedCountOverride ?? unencodedListIndex));
            primary.AddRange(unencoded);
            if (appendTrailingPrimaryByte)
                primary.Add(0xEE);
            return primary.ToArray();
        }

        byte[] dummyPrimary = BuildPrimary(0, 0);
        long pathHashOffset = primaryOffset + dummyPrimary.Length;
        long fullDirOffset = pathHashOffset + (includePathHashIndex ? finalPathHash.Length : 0);

        if (overlapFullDirWithPrimary)
            fullDirOffset = primaryOffset;
        if (overlapPathHashWithFullDir && includePathHashIndex && includeFullDirectoryIndex)
            pathHashOffset = fullDirOffset;

        byte[] finalPrimary = BuildPrimary(pathHashOffset, fullDirOffset);
        archive.AddRange(finalPrimary);
        if (includePathHashIndex && !overlapPathHashWithFullDir)
            archive.AddRange(finalPathHash);
        if (includeFullDirectoryIndex && !overlapFullDirWithPrimary)
            archive.AddRange(finalFullDir);

        byte[] primaryHash = SHA1.HashData(finalPrimary);
        if (corruptPrimaryHash) primaryHash[0] ^= 0x5A;

        // v10/v11 footer (221 bytes)
        archive.AddRange(guid ?? [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        archive.Add((byte)(encryptedIndex ? 1 : 0));
        archive.AddRange(BitConverter.GetBytes(PakMagic));
        archive.AddRange(I(version));
        archive.AddRange(L(primaryOffset));
        archive.AddRange(L(finalPrimary.Length));
        archive.AddRange(primaryHash);

        for (int i = 0; i < 5; i++)
        {
            byte[] slot = new byte[32];
            if (compressionMethods is not null && i < compressionMethods.Length)
                Encoding.ASCII.GetBytes(compressionMethods[i]).CopyTo(slot, 0);
            archive.AddRange(slot);
        }

        return archive.ToArray();
    }

    private static byte[] BuildFullDirectoryBytes(
        List<(string Dir, bool UnicodeDir, List<(string FileName, bool UnicodeFile, int Location)> Files)> dirEntries,
        bool appendTrailingByte,
        int? fakeDirectoryCountOverride)
    {
        var fullDir = new List<byte>();
        fullDir.AddRange(I(fakeDirectoryCountOverride ?? dirEntries.Count));
        foreach (var (dir, unicodeDir, entries) in dirEntries)
        {
            WriteFString(fullDir, dir, unicodeDir);
            fullDir.AddRange(I(entries.Count));
            foreach (var (fileName, unicodeFile, location) in entries)
            {
                WriteFString(fullDir, fileName, unicodeFile);
                fullDir.AddRange(I(location));
            }
        }
        if (appendTrailingByte)
            fullDir.Add(0xAB);
        return fullDir.ToArray();
    }

    private static void WriteEncodedEntry(
        List<byte> target,
        long offset,
        long uncompressedSize,
        long size,
        uint compressionMethod,
        bool encrypted,
        uint compressionBlockSize,
        IReadOnlyList<uint> blockPackedLengths,
        bool force64BitOffset,
        bool force64BitUncompressedSize,
        bool force64BitCompressedSize,
        bool forceExplicitBlockSize)
    {
        bool offset32 = !force64BitOffset && offset >= 0 && offset <= uint.MaxValue;
        bool raw32 = !force64BitUncompressedSize && uncompressedSize >= 0 && uncompressedSize <= uint.MaxValue;
        bool size32 = !force64BitCompressedSize && size >= 0 && size <= uint.MaxValue;
        bool canShiftBlockSize = !forceExplicitBlockSize && (compressionBlockSize & 0x7FFu) == 0 && (compressionBlockSize >> 11) < 0x3Fu;
        uint blockSizeField = canShiftBlockSize ? (compressionBlockSize >> 11) : 0x3Fu;

        uint bits =
            (offset32 ? 1u << 31 : 0u) |
            (raw32 ? 1u << 30 : 0u) |
            (size32 ? 1u << 29 : 0u) |
            ((compressionMethod & 0x3Fu) << 23) |
            (encrypted ? 1u << 22 : 0u) |
            (((uint)blockPackedLengths.Count & 0xFFFFu) << 6) |
            blockSizeField;

        target.AddRange(BitConverter.GetBytes(bits));
        if (blockSizeField == 0x3Fu)
            target.AddRange(BitConverter.GetBytes(compressionBlockSize));

        if (offset32) target.AddRange(BitConverter.GetBytes((uint)offset));
        else target.AddRange(L(offset));

        if (raw32) target.AddRange(BitConverter.GetBytes((uint)uncompressedSize));
        else target.AddRange(L(uncompressedSize));

        if (compressionMethod != 0)
        {
            if (size32) target.AddRange(BitConverter.GetBytes((uint)size));
            else target.AddRange(L(size));
        }

        if (blockPackedLengths.Count > 1 || (blockPackedLengths.Count == 1 && encrypted))
        {
            foreach (uint len in blockPackedLengths)
                target.AddRange(BitConverter.GetBytes(len));
        }
    }

    private static void WriteUnencodedHeader(
        List<byte> target,
        long offset,
        long size,
        long uncompressedSize,
        uint compressionMethod,
        byte[] hash,
        IReadOnlyList<(long Start, long End)> blocks,
        byte flags,
        uint blockSize)
    {
        target.AddRange(L(offset));
        target.AddRange(L(size));
        target.AddRange(L(uncompressedSize));
        target.AddRange(BitConverter.GetBytes(compressionMethod));
        target.AddRange(hash);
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
    [InlineData(10, "v10")]
    [InlineData(11, "v11")]
    public async Task OpensAndExtractsEncodedAndUnencodedEntriesAcrossV10AndV11(int version, string expectedVariant)
    {
        byte[] rawRoot = "RootFilePayload"u8.ToArray();
        byte[] raw64 = "SixtyFourBitEncoded"u8.ToArray();
        byte[] singleZlib = Enumerable.Range(0, 700).Select(i => (byte)(i & 0xFF)).ToArray();
        byte[] multiZlib = Enumerable.Range(0, 2600).Select(i => (byte)((i * 29) & 0xFF)).ToArray();
        byte[] unencRaw = "UnencodedRawEntry"u8.ToArray();
        byte[] unencZlib = Enumerable.Range(0, 2200).Select(i => (byte)((i * 13) & 0xFF)).ToArray();
        byte[] unicodeData = "UnicodeDirectoryFile"u8.ToArray();

        byte[] pak = BuildDirectoryPak(
            version,
            [
                new("/", "root.txt", rawRoot),
                new("/", "empty.bin", []),
                new("Sub/Dir/", "wide64.bin", raw64, Force64BitOffset: true, Force64BitUncompressedSize: true),
                new("Sub/Dir/", "single.bin", singleZlib, CompressionMethod: 2u, CompressionBlockSize: 65536u),
                new("Sub/Dir/", "multi.bin", multiZlib, CompressionMethod: 2u, CompressionBlockSize: 1024u, Force64BitCompressedSize: true),
                new("Sub/Dir/", "zero_comp.bin", [], CompressionMethod: 2u, CompressionBlockSize: 0u),
                new("文本/", "测试.txt", unicodeData, UnicodeDirectory: true, UnicodeFileName: true),
                new("Fallback/", "raw.bin", unencRaw, Storage: EntryStorage.Unencoded),
                new("Fallback/", "zip.bin", unencZlib, Storage: EntryStorage.Unencoded, CompressionMethod: 2u, CompressionBlockSize: 1024u)
            ],
            extraDirectories: ["EmptyParent/"],
            compressionMethods: ["Oodle", "Zlib"],
            includePathHashIndex: true,
            includeFullDirectoryIndex: true);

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
        Assert.Equal("fullDirectoryIndex", session.Metadata["unreal.indexType"]);
        Assert.Equal("5", session.Metadata["unreal.directoryCount"]);
        Assert.Equal("7", session.Metadata["unreal.encodedEntryCount"]);
        Assert.Equal("2", session.Metadata["unreal.unencodedEntryCount"]);
        Assert.Equal("true", session.Metadata["unreal.hasPathHashIndex"]);
        Assert.Equal("0x123456789ABCDEF0", $"0x{ulong.Parse(session.Metadata["unreal.pathHashSeed"], CultureInfo.InvariantCulture):X16}");
        Assert.Equal("Oodle,Zlib", session.Metadata["unreal.compressionMethods"]);

        var entries = await ReadAllEntriesAsync(session);
        Assert.Equal(9, entries.Count);

        var byPath = entries.ToDictionary(e => e.NormalizedPath, StringComparer.Ordinal);
        Assert.Equal("encoded", byPath["root.txt"].Metadata!["unreal.entryEncoding"]);
        Assert.False(byPath["root.txt"].Metadata!.ContainsKey("unreal.hash"));
        Assert.Equal("unencoded", byPath["Fallback/raw.bin"].Metadata!["unreal.entryEncoding"]);
        Assert.True(byPath["Fallback/raw.bin"].Metadata!.ContainsKey("unreal.hash"));

        using var rootSrc = (await session.OpenEntrySourceAsync(byPath["root.txt"].Id, Default)).Value;
        using var rootStream = (await session.OpenEntryStreamAsync(byPath["root.txt"].Id, Default)).Value;
        using var emptySrc = (await session.OpenEntrySourceAsync(byPath["empty.bin"].Id, Default)).Value;
        using var wide64Src = (await session.OpenEntrySourceAsync(byPath["Sub/Dir/wide64.bin"].Id, Default)).Value;
        using var singleSrc = (await session.OpenEntrySourceAsync(byPath["Sub/Dir/single.bin"].Id, Default)).Value;
        using var multiSrc = (await session.OpenEntrySourceAsync(byPath["Sub/Dir/multi.bin"].Id, Default)).Value;
        using var zeroCompSrc = (await session.OpenEntrySourceAsync(byPath["Sub/Dir/zero_comp.bin"].Id, Default)).Value;
        using var uniSrc = (await session.OpenEntrySourceAsync(byPath["文本/测试.txt"].Id, Default)).Value;
        using var unencRawSrc = (await session.OpenEntrySourceAsync(byPath["Fallback/raw.bin"].Id, Default)).Value;
        using var unencZipSrc = (await session.OpenEntrySourceAsync(byPath["Fallback/zip.bin"].Id, Default)).Value;

        await session.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => source.ReadUInt8(0));

        Assert.Equal(rawRoot, await rootSrc.ReadAllBytesBoundedAsync(1024));
        byte[] streamCopy = new byte[rawRoot.Length];
        await rootStream.ReadExactlyAsync(streamCopy);
        Assert.Equal(rawRoot, streamCopy);
        Assert.Empty(await emptySrc.ReadAllBytesBoundedAsync(16));
        Assert.Equal(raw64, await wide64Src.ReadAllBytesBoundedAsync(1024));
        Assert.Equal(singleZlib, await singleSrc.ReadAllBytesBoundedAsync(4096));
        Assert.Equal(multiZlib, await multiSrc.ReadAllBytesBoundedAsync(8192));
        Assert.Empty(await zeroCompSrc.ReadAllBytesBoundedAsync(16));
        Assert.Equal(unicodeData, await uniSrc.ReadAllBytesBoundedAsync(1024));
        Assert.Equal(unencRaw, await unencRawSrc.ReadAllBytesBoundedAsync(1024));
        Assert.Equal(unencZlib, await unencZipSrc.ReadAllBytesBoundedAsync(8192));
    }

    [Fact]
    public async Task HandlesProtectedDeletedAndUnsupportedCompressionEntriesInV11()
    {
        byte[] plain = "VisibleInV11"u8.ToArray();
        byte[] pak = BuildDirectoryPak(
            11,
            [
                new("Public/", "ok.txt", plain),
                new("Private/", "enc_raw.bin", "17-byte-secret!!!"u8.ToArray(), Encrypted: true),
                new("Private/", "enc_zip.bin", Encoding.ASCII.GetBytes(new string('Z', 300)), CompressionMethod: 2u, CompressionBlockSize: 128u, Encrypted: true),
                new("Private/", "enc_unenc.bin", "secret-unencoded"u8.ToArray(), Storage: EntryStorage.Unencoded, Encrypted: true),
                new("Patch/", "tombstone.uasset", [], Storage: EntryStorage.InvalidLocation),
                new("Patch/", "deleted.uasset", [], Storage: EntryStorage.Unencoded, Deleted: true),
                new("Packed/", "custom.bin", "0123456789ABCDEF"u8.ToArray(), CompressionMethod: 1u, CompressionBlockSize: 64u)
            ],
            compressionMethods: ["CustomUnknown", "Zlib"]);

        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("mixed_v11.pak", source, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        Assert.Equal("3", session.Metadata["unreal.encryptedEntryCount"]);
        Assert.Equal("2", session.Metadata["unreal.deleteRecordCount"]);

        var entries = (await ReadAllEntriesAsync(session)).ToDictionary(e => e.NormalizedPath, StringComparer.Ordinal);
        using var okSrc = (await session.OpenEntrySourceAsync(entries["Public/ok.txt"].Id, Default)).Value;
        Assert.Equal(plain, await okSrc.ReadAllBytesBoundedAsync(128));

        foreach (string path in new[] { "Private/enc_raw.bin", "Private/enc_zip.bin", "Private/enc_unenc.bin" })
        {
            Assert.Equal(ArchiveEntryCapabilities.Protected, entries[path].Capabilities);
            var err = (await session.OpenEntrySourceAsync(entries[path].Id, Default)).Error!;
            Assert.Equal(DiagnosticCode.ProtectedResource, err.Code);
            Assert.Null(err.Requirement);
        }

        Assert.Equal(ArchiveEntryCapabilities.None, entries["Patch/tombstone.uasset"].Capabilities);
        Assert.Equal("invalidLocation", entries["Patch/tombstone.uasset"].Metadata!["unreal.entryEncoding"]);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await session.OpenEntrySourceAsync(entries["Patch/tombstone.uasset"].Id, Default)).Error!.Code);

        Assert.Equal(ArchiveEntryCapabilities.None, entries["Patch/deleted.uasset"].Capabilities);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await session.OpenEntrySourceAsync(entries["Patch/deleted.uasset"].Id, Default)).Error!.Code);

        Assert.Equal(ArchiveEntryCapabilities.None, entries["Packed/custom.bin"].Capabilities);
        Assert.Equal("CustomUnknown", entries["Packed/custom.bin"].Metadata!["unreal.compression"]);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await session.OpenEntrySourceAsync(entries["Packed/custom.bin"].Id, Default)).Error!.Code);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public async Task AllowsEmptyV10AndV11DirectoryIndexes(int version, bool includeRootDir)
    {
        byte[] pak = BuildDirectoryPak(
            version,
            [],
            extraDirectories: includeRootDir ? ["/"] : null,
            includePathHashIndex: false,
            includeFullDirectoryIndex: true);

        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("empty.pak", source, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        Assert.Empty(await ReadAllEntriesAsync(session));
        Assert.Equal(includeRootDir ? "1" : "0", session.Metadata["unreal.directoryCount"]);
    }

    [Theory]
    [InlineData(10, "v10")]
    [InlineData(11, "v11")]
    public async Task RejectsEncryptedIndexAndPathHashOnlyArchives(int version, string expectedVariant)
    {
        var format = new UnrealPakArchiveFormat();

        byte[] encPak = BuildDirectoryPak(version, [new("/", "a.txt", [1, 2, 3])], encryptedIndex: true);
        using (var encSource = new MemoryBinarySource(encPak))
        {
            var probe = format.Probe("enc.pak", encSource, Default.Limits);
            Assert.True(probe.IsMatch);
            Assert.True(probe.IsProtected);
            Assert.True(probe.IsUnsupportedVariant);
            Assert.Equal(expectedVariant, probe.VariantHint);

            var open = await format.OpenAsync("enc.pak", encSource, Default);
            Assert.False(open.IsSuccess);
            Assert.Equal(DiagnosticCode.ProtectedResource, open.Error!.Code);
            Assert.Null(open.Error.Requirement);
            Assert.Equal(encPak[0], encSource.ReadUInt8(0));
        }

        // Valid PathHashIndex-only archive is now supported and exposes __hashed__/<hash16>.bin entries.
        byte[] payload = "HashedEntryPayload"u8.ToArray();
        var validPathHash = new List<byte>();
        validPathHash.AddRange(I(1));
        validPathHash.AddRange(BitConverter.GetBytes(0xCAFEBABE12345678UL));
        validPathHash.AddRange(I(0));
        byte[] hashOnly = BuildDirectoryPak(
            version,
            [new("/", "a.txt", payload)],
            includePathHashIndex: true,
            includeFullDirectoryIndex: false,
            pathHashPayloadOverride: validPathHash.ToArray());
        using (var hashSource = new MemoryBinarySource(hashOnly))
        {
            var open = await format.OpenAsync("hashonly.pak", hashSource, Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            Assert.Equal("pathHashIndex", session.Metadata["unreal.indexType"]);
            var entry = Assert.Single(await ReadAllEntriesAsync(session));
            Assert.Equal("__hashed__/CAFEBABE12345678.bin", entry.NormalizedPath);
            using var entrySrc = (await session.OpenEntrySourceAsync(entry.Id, Default)).Value;
            Assert.Equal(payload, await entrySrc.ReadAllBytesBoundedAsync(256));
        }

        // Non-empty archive with neither FullDirectoryIndex nor PathHashIndex is rejected cleanly.
        byte[] noIndex = BuildDirectoryPak(
            version,
            [new("/", "a.txt", [1, 2, 3])],
            includePathHashIndex: false,
            includeFullDirectoryIndex: false);
        using (var noIdxSource = new MemoryBinarySource(noIndex))
        {
            var open = await format.OpenAsync("noindex.pak", noIdxSource, Default);
            Assert.False(open.IsSuccess);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, open.Error!.Code);
        }
    }

    [Fact]
    public async Task RejectsCorruptedHashesFlagsOverlapsLocationsAndInlineMismatches()
    {
        var format = new UnrealPakArchiveFormat();

        byte[][] malformedCases =
        [
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], corruptPrimaryHash: true),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], corruptPathHashSha1: true),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], corruptFullDirHash: true),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], appendTrailingPrimaryByte: true),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], appendTrailingFullDirByte: true),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], useHasPathHashFlagOverride: true, hasPathHashFlagOverride: 2u),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], useHasFullDirFlagOverride: true, hasFullDirFlagOverride: 2u),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], overlapFullDirWithPrimary: true),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], overlapPathHashWithFullDir: true),
            BuildDirectoryPak(11, [new("/", "a.txt", [1]), new("/", "b.txt", [2])], overlapEncodedEntries: true),
            BuildDirectoryPak(11, [new("/", "a.txt", [1]), new("/", "b.txt", [2], LocationOverride: 0)]),
            BuildDirectoryPak(11, [new("/", "a.txt", [1], Storage: EntryStorage.Unencoded), new("/", "b.txt", [2], Storage: EntryStorage.Unencoded, LocationOverride: -1)]),
            BuildDirectoryPak(11, [new("/", "a.txt", [1], LocationOverride: UnusedLocation)]),
            BuildDirectoryPak(11, [new("/", "a.txt", [1], LocationOverride: 999)]),
            BuildDirectoryPak(11, [new("/", "a.txt", [1], Storage: EntryStorage.Unencoded, LocationOverride: -5)]),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], declaredEntryCountOverride: 2),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], unencodedCountOverride: 100_000_000),
            BuildDirectoryPak(11, [new("/", "a.txt", [1])], fakeDirectoryCountOverride: 100_000_000),
            BuildDirectoryPak(11, [new("Sub/", "a.txt", [1]), new("Sub/", "b.txt", [2])], forceDuplicateDirectoryKey: true)
        ];

        foreach (byte[] pak in malformedCases)
        {
            using var source = new MemoryBinarySource(pak);
            var open = await format.OpenAsync("bad.pak", source, Default);
            Assert.False(open.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, open.Error!.Code);
        }

        // Inline mismatches & corrupted zlib blocks are caught when opening the entry.
        DirectoryFileSpec[] badInlineSpecs =
        [
            new("/", "size.bin", [1, 2, 3], CorruptInlineSize: true),
            new("/", "off.bin", [1, 2, 3], CorruptInlineOffset: true),
            new("/", "bs.bin", new byte[64], CompressionMethod: 1u, CompressionBlockSize: 64u, CorruptInlineBlockSize: true),
            new("/", "trunc.bin", new byte[64], CompressionMethod: 1u, CompressionBlockSize: 64u, TruncateZlibBlock: true),
            new("/", "trail.bin", new byte[64], CompressionMethod: 1u, CompressionBlockSize: 64u, AppendZlibTrailingByte: true)
        ];

        foreach (var spec in badInlineSpecs)
        {
            byte[] pak = BuildDirectoryPak(11, [spec], compressionMethods: ["Zlib"]);
            using var source = new MemoryBinarySource(pak);
            await using var session = (await format.OpenAsync("bad_entry.pak", source, Default)).Value;
            var res = await session.OpenEntrySourceAsync(new(0), Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
        }

        // Uncompressed encoded entry declaring non-zero block count must fail.
        var badEncoded = new List<byte>();
        uint badBits = (1u << 31) | (1u << 30) | (1u << 6); // uncompressed, blockCount = 1
        badEncoded.AddRange(BitConverter.GetBytes(badBits));
        badEncoded.AddRange(BitConverter.GetBytes(0u));
        badEncoded.AddRange(BitConverter.GetBytes(0u));
        byte[] badEncPak = BuildDirectoryPak(11, [new("/", "a.bin", [])], rawEncodedOverride: badEncoded.ToArray());
        using (var source = new MemoryBinarySource(badEncPak))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("bad_enc.pak", source, Default)).Error!.Code);

        // Negative 64-bit offset in encoded entry must fail.
        var negOffsetEncoded = new List<byte>();
        negOffsetEncoded.AddRange(BitConverter.GetBytes(1u << 30)); // 64-bit offset, 32-bit uncompressed size
        negOffsetEncoded.AddRange(L(-1L));
        negOffsetEncoded.AddRange(BitConverter.GetBytes(0u));
        byte[] negOffPak = BuildDirectoryPak(11, [new("/", "a.bin", [])], rawEncodedOverride: negOffsetEncoded.ToArray());
        using (var source = new MemoryBinarySource(negOffPak))
            Assert.Equal(DiagnosticCode.MalformedData, (await format.OpenAsync("neg_off.pak", source, Default)).Error!.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/abs/")]
    [InlineData("../escape/")]
    [InlineData("a/./b/")]
    [InlineData("a/../b/")]
    [InlineData("a//b/")]
    [InlineData("C:/dir/")]
    [InlineData("CON/")]
    [InlineData("bad./")]
    [InlineData("missing_slash")]
    [InlineData("bad\u0001dir/")]
    public async Task RejectsUnsafeDirectoriesEvenWhenEmpty(string badDir)
    {
        byte[] pak = BuildDirectoryPak(11, [], extraDirectories: [badDir]);
        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("baddir.pak", source, Default);
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.PathValidationFailed, open.Error!.Code);
    }

    [Theory]
    [InlineData("sub/file.txt")]
    [InlineData("sub\\file.txt")]
    [InlineData("../escape.txt")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("CON.txt")]
    [InlineData("bad.")]
    [InlineData("a:stream")]
    [InlineData("bad\u0001.txt")]
    public async Task RejectsUnsafeDirectoryFileNames(string badFile)
    {
        byte[] pak = BuildDirectoryPak(11, [new("Sub/", badFile, [1, 2, 3])]);
        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("badfile.pak", source, Default);
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.PathValidationFailed, open.Error!.Code);
    }

    [Fact]
    public async Task RejectsCaseInsensitivePathCollisionsAcrossDirectories()
    {
        byte[] pak = BuildDirectoryPak(11,
        [
            new("Sub/", "File.txt", [1]),
            new("sub/", "file.txt", [2])
        ]);
        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("collision.pak", source, Default);
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.CollisionDetected, open.Error!.Code);
    }

    [Fact]
    public async Task EnforcesCombinedIndexMemoryEntryMetadataLimitsAndCancellation()
    {
        byte[] payload = Enumerable.Repeat((byte)0x55, 512).ToArray();
        byte[] bigPathHash = new byte[2048];
        byte[] pak = BuildDirectoryPak(
            11,
            [
                new("Dir/", "One.bin", payload, CompressionMethod: 1u, CompressionBlockSize: 256u, ForceExplicitBlockSize: true),
                new("Dir/", "Two.bin", "hello"u8.ToArray())
            ],
            compressionMethods: ["Zlib"],
            pathHashPayloadOverride: bigPathHash);

        var format = new UnrealPakArchiveFormat();
        using var source = new MemoryBinarySource(pak);

        // Primary index fits, but combined primary + PathHashIndex + FullDirectoryIndex exceeds MaxIndexBytes.
        var smallIndex = new OperationContext { Limits = new ResourceLimits { MaxIndexBytes = 1024 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("a.pak", source, smallIndex)).Error!.Code);

        // PathHashIndex is stream-hashed so it does not consume MaxMemoryCacheBytes.
        var smallCacheAllowsStreamingPathHash = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 1024, MaxIndexBytes = 16 * 1024 } };
        await using (var okSession = (await format.OpenAsync("a.pak", new MemoryBinarySource(pak), smallCacheAllowsStreamingPathHash)).Value)
            Assert.Equal(2, (await ReadAllEntriesAsync(okSession)).Count);

        // Primary + FullDirectoryIndex together exceeding MaxMemoryCacheBytes is rejected.
        var tinyCache = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 16 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("a.pak", source, tinyCache)).Error!.Code);

        var smallEntries = new OperationContext { Limits = new ResourceLimits { MaxEntryCount = 1 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("a.pak", source, smallEntries)).Error!.Code);

        var smallMeta = new OperationContext { Limits = new ResourceLimits { MaxMetadataBytes = 16 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("a.pak", source, smallMeta)).Error!.Code);

        await using var session = (await format.OpenAsync("a.pak", source, Default)).Value;
        var smallExtract = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 100 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(0), smallExtract)).Error!.Code);

        var smallDecompressMem = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 100 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(0), smallDecompressMem)).Error!.Code);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = new OperationContext { CancellationToken = cts.Token };
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await format.OpenAsync("a.pak", source, cancelled));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await ReadAllEntriesAsync(session, cancelled));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await session.OpenEntrySourceAsync(new(0), cancelled));
    }
}
