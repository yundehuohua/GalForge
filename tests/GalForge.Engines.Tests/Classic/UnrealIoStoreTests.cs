using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class UnrealIoStoreTests
{
    private const int TocHeaderSize = 144;
    private static readonly byte[] Magic = "-==--==--==--==-"u8.ToArray();

    [Fact]
    public async Task V8ReadsAlignedMetadataWithoutUsingContainerBuilder()
    {
        // Two one-byte chunks share a single uncompressed block. Deliberately nonzero padding.
        byte[] toc = new byte[248];
        Magic.CopyTo(toc, 0);
        toc[16] = 8;
        toc[20] = 144;
        toc[24] = 2;
        toc[28] = 1;
        toc[32] = 12;
        toc[40] = 32;
        toc[44] = 64;
        toc[52] = 1;
        toc.AsSpan(88, 8).Fill(0xff);
        toc[144] = 1;
        toc[156] = 2;
        toc[177] = toc[182] = toc[187] = 1;
        toc[193] = toc[196] = 2;
        toc.AsSpan(221, 3).Fill(0xaf);
        toc.AsSpan(224, 20).Fill(0xcc);
        toc[244] = 2;
        var (resolver, _) = MakeResolver(new Dictionary<string, byte[]> { ["plain.ucas"] = [4, 5] });
        var ctx = Default.WithCompanionResolver(resolver);
        var format = new UnrealIoStoreArchiveFormat();
        using var truncated = new MemoryBinarySource(toc[..^3]);
        Assert.False((await format.OpenAsync("plain.utoc", truncated, ctx)).IsSuccess);
        using var source = new MemoryBinarySource(toc);
        var open = await format.OpenAsync("plain.utoc", source, ctx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entry = (await ReadAllEntriesAsync(session))[1];
        Assert.Equal(new string('C', 40), entry.Metadata!["unreal.hash"]);
        Assert.Equal("2", entry.Metadata["unreal.metaFlags"]);
        using var data = (await session.OpenEntrySourceAsync(entry.Id, ctx)).Value;
        Assert.Equal((byte)5, data.ReadBytesAt(0, 1)[0]);
    }

    private sealed class MapCompanionResolver(IReadOnlyDictionary<string, IBinarySource> files) : ICompanionResolver
    {
        public int OpenAttempts { get; private set; }
        public List<string> RequestedNames { get; } = [];

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            OpenAttempts++;
            RequestedNames.Add(referencePath);
            if (files.TryGetValue(referencePath, out var source))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(source));

            return ValueTask.FromResult(Result<IBinarySource>.Fail(
                DiagnosticCode.MissingCompanion,
                $"Missing companion '{referencePath}'.",
                referencePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());
        }
    }

    private sealed class SyntheticBlock(
        byte[] uncompressedData,
        byte methodIndex,
        byte[] packedData,
        ulong? manualGlobalOffset = null,
        uint? manualCompressedSize = null,
        uint? manualUncompressedSize = null)
    {
        public byte[] UncompressedData { get; } = uncompressedData;
        public byte MethodIndex { get; } = methodIndex;
        public byte[] PackedData { get; } = packedData;
        public ulong? ManualGlobalOffset { get; } = manualGlobalOffset;
        public uint? ManualCompressedSize { get; } = manualCompressedSize;
        public uint? ManualUncompressedSize { get; } = manualUncompressedSize;
    }

    private sealed record SyntheticDirNode(uint NameIndex, uint FirstChild, uint NextSibling, uint FirstFile);
    private sealed record SyntheticFileNode(uint NameIndex, uint NextFile, uint ChunkIndex);

    private sealed record SyntheticContainer(
        byte[] UtocBytes,
        Dictionary<string, byte[]> PartitionBytes);

    private sealed record BlockPlan(
        byte[] UncompressedData,
        byte MethodIndex = 0,
        byte[]? PackedOverride = null,
        int PaddingBefore = 0,
        bool ForceNextPartition = false,
        ulong? ManualGlobalOffset = null,
        uint? ManualCompressedSize = null,
        uint? ManualUncompressedSize = null);

    private sealed record ChunkPlan(
        byte[] ChunkId,
        ulong Offset,
        ulong Length,
        byte MetaFlags = 0,
        byte[]? HashOverride = null);

    private static byte[] MakeChunkId(ulong id, ushort index = 0, byte type = 1)
    {
        byte[] raw = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(0, 8), id);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(8, 2), index);
        raw[10] = 0;
        raw[11] = type;
        return raw;
    }

    private static byte[] CompressLz4Block(ReadOnlySpan<byte> input)
    {
        if (input.Length == 0)
            return [];

        var output = new List<byte>();
        var headTable = new Dictionary<int, int>();
        int anchor = 0;
        int pos = 0;
        const int minMatch = 4;
        int matchLimit = input.Length - 5; // keep last 5 bytes as literals

        while (pos < matchLimit)
        {
            int key = BinaryPrimitives.ReadInt32LittleEndian(input.Slice(pos, 4));
            if (headTable.TryGetValue(key, out int refPos) && pos - refPos > 0 && pos - refPos <= 65535)
            {
                int matchLen = 0;
                int maxMatch = input.Length - 5 - pos;
                while (matchLen < maxMatch && input[refPos + matchLen] == input[pos + matchLen])
                    matchLen++;

                if (matchLen >= minMatch)
                {
                    int litLen = pos - anchor;
                    int matchCode = Math.Min(matchLen - minMatch, 15);
                    int litCode = Math.Min(litLen, 15);
                    output.Add((byte)((litCode << 4) | matchCode));
                    WriteLz4Length(output, litLen);
                    for (int i = anchor; i < pos; i++)
                        output.Add(input[i]);

                    int offset = pos - refPos;
                    output.Add((byte)(offset & 0xFF));
                    output.Add((byte)((offset >> 8) & 0xFF));
                    WriteLz4Length(output, matchLen - minMatch);

                    headTable[key] = pos;
                    pos += matchLen;
                    anchor = pos;
                    continue;
                }
            }

            headTable[key] = pos;
            pos++;
        }

        int finalLitLen = input.Length - anchor;
        output.Add((byte)(Math.Min(finalLitLen, 15) << 4));
        WriteLz4Length(output, finalLitLen);
        for (int i = anchor; i < input.Length; i++)
            output.Add(input[i]);

        return output.ToArray();
    }

    private static byte[] CompressLz4LiteralsOnly(ReadOnlySpan<byte> input)
    {
        if (input.Length == 0)
            return [];

        var output = new List<byte> { (byte)(Math.Min(input.Length, 15) << 4) };
        WriteLz4Length(output, input.Length);
        for (int i = 0; i < input.Length; i++)
            output.Add(input[i]);
        return output.ToArray();
    }

    private static byte[] CompressLz4Rle(byte value, int count)
    {
        // Emit 1 literal byte, then an overlapping match with offset=1 for the remaining (count - 1) bytes,
        // and terminate with a 5-byte literal tail (per LZ4 spec).
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 10);
        int matchLen = count - 1 - 5;
        var output = new List<byte>();
        int matchCode = Math.Min(matchLen - 4, 15);
        output.Add((byte)((1 << 4) | matchCode));
        output.Add(value);
        output.Add(1); // offset = 1 (LE)
        output.Add(0);
        WriteLz4Length(output, matchLen - 4);
        output.Add(0x50); // 5 trailing literals
        for (int i = 0; i < 5; i++)
            output.Add(value);
        return output.ToArray();
    }

    private static void WriteLz4Length(List<byte> output, int length)
    {
        if (length < 15)
            return;

        int rem = length - 15;
        while (rem >= 255)
        {
            output.Add(255);
            rem -= 255;
        }
        output.Add((byte)rem);
    }

    private static byte[] BuildDirectoryIndex(
        string mountPoint,
        IReadOnlyList<SyntheticDirNode> dirs,
        IReadOnlyList<SyntheticFileNode> files,
        IReadOnlyList<string> strings,
        bool unicodeStrings = false,
        bool appendTrailingByte = false)
    {
        var buf = new List<byte>();
        WriteFString(buf, mountPoint, unicodeStrings);
        buf.AddRange(I(dirs.Count));
        foreach (var d in dirs)
        {
            buf.AddRange(U(d.NameIndex));
            buf.AddRange(U(d.FirstChild));
            buf.AddRange(U(d.NextSibling));
            buf.AddRange(U(d.FirstFile));
        }

        buf.AddRange(I(files.Count));
        foreach (var f in files)
        {
            buf.AddRange(U(f.NameIndex));
            buf.AddRange(U(f.NextFile));
            buf.AddRange(U(f.ChunkIndex));
        }

        buf.AddRange(I(strings.Count));
        foreach (string s in strings)
            WriteFString(buf, s, unicodeStrings);

        if (appendTrailingByte)
            buf.Add(0x7F);

        return buf.ToArray();
    }

    private static byte[] BuildSimpleDirectoryIndex(
        IReadOnlyList<(string Path, uint ChunkIndex)> mappedFiles,
        string mountPoint = "../../../Game/Content/",
        bool unicodeStrings = false)
    {
        var strings = new List<string>();
        var stringLookup = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint Intern(string s)
        {
            if (stringLookup.TryGetValue(s, out uint idx))
                return idx;
            idx = (uint)strings.Count;
            strings.Add(s);
            stringLookup[s] = idx;
            return idx;
        }

        var dirs = new List<SyntheticDirNode> { new(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue) };
        var childMaps = new List<Dictionary<string, int>> { new(StringComparer.Ordinal) };
        var files = new List<SyntheticFileNode>();

        foreach (var (rawPath, chunkIndex) in mappedFiles)
        {
            string[] parts = rawPath.Split('/');
            int currentDir = 0;
            for (int p = 0; p < parts.Length - 1; p++)
            {
                string seg = parts[p];
                if (!childMaps[currentDir].TryGetValue(seg, out int nextDir))
                {
                    nextDir = dirs.Count;
                    var parent = dirs[currentDir];
                    dirs.Add(new(Intern(seg), uint.MaxValue, uint.MaxValue, uint.MaxValue));
                    if (parent.FirstChild == uint.MaxValue)
                    {
                        dirs[currentDir] = parent with { FirstChild = (uint)nextDir };
                    }
                    else
                    {
                        uint tail = parent.FirstChild;
                        while (dirs[(int)tail].NextSibling != uint.MaxValue)
                            tail = dirs[(int)tail].NextSibling;
                        dirs[(int)tail] = dirs[(int)tail] with { NextSibling = (uint)nextDir };
                    }
                    childMaps.Add(new(StringComparer.Ordinal));
                    childMaps[currentDir][seg] = nextDir;
                }
                currentDir = nextDir;
            }

            var targetDir = dirs[currentDir];
            uint fileIdx = (uint)files.Count;
            files.Add(new(Intern(parts[^1]), uint.MaxValue, chunkIndex));
            if (targetDir.FirstFile == uint.MaxValue)
            {
                dirs[currentDir] = targetDir with { FirstFile = fileIdx };
            }
            else
            {
                uint tail = targetDir.FirstFile;
                while (files[(int)tail].NextFile != uint.MaxValue)
                    tail = files[(int)tail].NextFile;
                files[(int)tail] = files[(int)tail] with { NextFile = fileIdx };
            }
        }

        return BuildDirectoryIndex(mountPoint, dirs, files, strings, unicodeStrings);
    }

    private static SyntheticContainer BuildContainer(
        byte version,
        string stem,
        IReadOnlyList<ChunkPlan> chunks,
        IReadOnlyList<BlockPlan> blockPlans,
        string[]? compressionMethods = null,
        uint compressionBlockSize = 64,
        byte[]? directoryIndexBytes = null,
        byte? containerFlagsOverride = null,
        ulong partitionSize = ulong.MaxValue,
        uint? partitionCountOverride = null,
        int[]? perfectHashSeeds = null,
        int[]? chunksWithoutPerfectHash = null,
        ulong containerId = 0x1122334455667788ul,
        byte[]? encryptionKeyGuid = null,
        bool appendTrailingTocByte = false,
        byte[]? magicOverride = null,
        uint headerSizeOverride = TocHeaderSize,
        uint blockEntrySizeOverride = 12,
        uint methodNameLengthOverride = 32,
        byte[]? corruptMethodSlot = null)
    {
        compressionMethods ??= [];
        var partitions = new Dictionary<uint, List<byte>>();
        var builtBlocks = new List<SyntheticBlock>(blockPlans.Count);
        uint currentPart = 0;
        ulong currentLocalOffset = 0;

        List<byte> EnsurePartition(uint partIdx)
        {
            if (!partitions.TryGetValue(partIdx, out var list))
            {
                list = [];
                partitions[partIdx] = list;
            }
            return list;
        }

        foreach (var plan in blockPlans)
        {
            byte[] packed = plan.PackedOverride ?? plan.MethodIndex switch
            {
                0 => plan.UncompressedData,
                _ when string.Equals(compressionMethods[plan.MethodIndex - 1], "Zlib", StringComparison.OrdinalIgnoreCase) => Z(plan.UncompressedData),
                _ when string.Equals(compressionMethods[plan.MethodIndex - 1], "LZ4", StringComparison.OrdinalIgnoreCase) => CompressLz4Block(plan.UncompressedData),
                _ => plan.UncompressedData
            };

            if (plan.ForceNextPartition && partitionSize != ulong.MaxValue)
            {
                currentPart++;
                currentLocalOffset = 0;
            }
            else if (plan.PaddingBefore > 0)
            {
                EnsurePartition(currentPart).AddRange(new byte[plan.PaddingBefore]);
                currentLocalOffset += (ulong)plan.PaddingBefore;
            }

            if (partitionSize != ulong.MaxValue &&
                currentLocalOffset > 0 &&
                currentLocalOffset + (ulong)packed.Length > partitionSize)
            {
                currentPart++;
                currentLocalOffset = 0;
            }

            ulong globalOffset = plan.ManualGlobalOffset ??
                                 (partitionSize == ulong.MaxValue
                                     ? currentLocalOffset
                                     : currentPart * partitionSize + currentLocalOffset);

            EnsurePartition(currentPart).AddRange(packed);
            currentLocalOffset += (ulong)packed.Length;

            builtBlocks.Add(new SyntheticBlock(
                plan.UncompressedData,
                plan.MethodIndex,
                packed,
                globalOffset,
                plan.ManualCompressedSize,
                plan.ManualUncompressedSize));
        }

        uint effectivePartitionCount = partitionCountOverride ?? (uint)Math.Max(1, partitions.Count == 0 ? 1 : (int)currentPart + 1);
        byte flags = containerFlagsOverride ?? (byte)(
            (blockPlans.Any(b => b.MethodIndex > 0) ? 1 : 0) |
            (directoryIndexBytes is { Length: > 0 } ? 8 : 0));

        int[] seeds = perfectHashSeeds ?? (version >= 4 ? new[] { 0, -1, 2 } : Array.Empty<int>());
        int[] overflow = chunksWithoutPerfectHash ?? (version >= 5 && chunks.Count > 0 ? new[] { 0 } : Array.Empty<int>());
        int hashSize = version >= 8 ? 20 : 32;

        byte[] header = new byte[TocHeaderSize];
        (magicOverride ?? Magic).AsSpan(0, Math.Min(16, (magicOverride ?? Magic).Length)).CopyTo(header.AsSpan(0, 16));
        header[16] = version;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), headerSizeOverride);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), (uint)chunks.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), (uint)builtBlocks.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32, 4), blockEntrySizeOverride);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(36, 4), (uint)compressionMethods.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40, 4), methodNameLengthOverride);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(44, 4), compressionBlockSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(48, 4), (uint)(directoryIndexBytes?.Length ?? 0));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(52, 4), version >= 3 ? effectivePartitionCount : 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(56, 8), containerId);
        if (encryptionKeyGuid is not null)
            encryptionKeyGuid.AsSpan(0, Math.Min(16, encryptionKeyGuid.Length)).CopyTo(header.AsSpan(64, 16));
        header[80] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(84, 4), (uint)seeds.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(88, 8), version >= 3 ? partitionSize : 0ul);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96, 4), (uint)overflow.Length);

        var toc = new List<byte>(header);

        // 1. Chunk IDs
        foreach (var chunk in chunks)
            toc.AddRange(chunk.ChunkId);

        // 2. Chunk offsets & lengths (big-endian 5 + 5 bytes)
        foreach (var chunk in chunks)
        {
            WriteUInt40BE(toc, chunk.Offset);
            WriteUInt40BE(toc, chunk.Length);
        }

        // 3. Perfect hash seeds (v4+)
        if (version >= 4)
        {
            foreach (int s in seeds)
                toc.AddRange(I(s));
        }

        // 4. Chunks without perfect hash (v5+)
        if (version >= 5)
        {
            foreach (int idx in overflow)
                toc.AddRange(I(idx));
        }

        // 5. Compressed blocks (12 bytes LE)
        foreach (var b in builtBlocks)
        {
            WriteUInt40LE(toc, b.ManualGlobalOffset ?? 0);
            WriteUInt24LE(toc, b.ManualCompressedSize ?? (uint)b.PackedData.Length);
            WriteUInt24LE(toc, b.ManualUncompressedSize ?? (uint)b.UncompressedData.Length);
            toc.Add(b.MethodIndex);
        }

        // 6. Compression method names (32 bytes each)
        for (int i = 0; i < compressionMethods.Length; i++)
        {
            byte[] slot = new byte[32];
            if (i == 0 && corruptMethodSlot is not null)
                corruptMethodSlot.AsSpan(0, Math.Min(32, corruptMethodSlot.Length)).CopyTo(slot);
            else
                Encoding.ASCII.GetBytes(compressionMethods[i]).CopyTo(slot, 0);
            toc.AddRange(slot);
        }

        // 7. Directory index buffer (v2+)
        if (directoryIndexBytes is { Length: > 0 })
            toc.AddRange(directoryIndexBytes);

        // 8. Chunk metas (hash, flags, and the v8 alignment bytes)
        for (int i = 0; i < chunks.Count; i++)
        {
            byte[] hash = new byte[hashSize];
            if (chunks[i].HashOverride is { } hOverride)
                hOverride.AsSpan(0, Math.Min(hashSize, hOverride.Length)).CopyTo(hash);
            else
                hash[0] = (byte)(i + 1);
            toc.AddRange(hash);
            toc.Add(chunks[i].MetaFlags);
            if (version >= 8) toc.AddRange(new byte[3]);
        }

        if (appendTrailingTocByte)
            toc.Add(0xEE);

        var partitionBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (partIdx, bytes) in partitions)
        {
            string fileName = partIdx == 0 ? $"{stem}.ucas" : $"{stem}_s{partIdx}.ucas";
            partitionBytes[fileName] = bytes.ToArray();
        }

        return new SyntheticContainer(toc.ToArray(), partitionBytes);
    }

    private static void WriteUInt40BE(List<byte> target, ulong value)
    {
        target.Add((byte)((value >> 32) & 0xFF));
        target.Add((byte)((value >> 24) & 0xFF));
        target.Add((byte)((value >> 16) & 0xFF));
        target.Add((byte)((value >> 8) & 0xFF));
        target.Add((byte)(value & 0xFF));
    }

    private static void WriteUInt40LE(List<byte> target, ulong value)
    {
        target.Add((byte)(value & 0xFF));
        target.Add((byte)((value >> 8) & 0xFF));
        target.Add((byte)((value >> 16) & 0xFF));
        target.Add((byte)((value >> 24) & 0xFF));
        target.Add((byte)((value >> 32) & 0xFF));
    }

    private static void WriteUInt24LE(List<byte> target, uint value)
    {
        target.Add((byte)(value & 0xFF));
        target.Add((byte)((value >> 8) & 0xFF));
        target.Add((byte)((value >> 16) & 0xFF));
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
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            target.AddRange(I(utf8.Length + 1));
            target.AddRange(utf8);
            target.Add(0);
        }
    }

    private static byte[] U(uint value) => BitConverter.GetBytes(value);

    private static (MapCompanionResolver Resolver, Dictionary<string, MemoryBinarySource> Sources) MakeResolver(
        Dictionary<string, byte[]> partitionBytes)
    {
        var sources = new Dictionary<string, MemoryBinarySource>(StringComparer.OrdinalIgnoreCase);
        var iface = new Dictionary<string, IBinarySource>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, data) in partitionBytes)
        {
            var src = new MemoryBinarySource(data);
            sources[name] = src;
            iface[name] = src;
        }

        return (new MapCompanionResolver(iface), sources);
    }

    private static async Task<List<ArchiveEntry>> ReadAllEntriesAsync(IArchiveSession session, OperationContext? ctx = null)
    {
        var list = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(ctx ?? Default))
            list.Add(entry);
        return list;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task OpensDirectoryMappedContainerAcrossVersionsWithCrossBlockAndMixedCompression(byte version)
    {
        const uint blockSize = 64;
        byte[] fileA = Encoding.ASCII.GetBytes("Alpha-SharedBlock!"); // 18 bytes, virt [0, 18)
        byte[] fileB = Enumerable.Range(0, 150).Select(i => (byte)((i * 29 + 7) & 0xFF)).ToArray(); // 150 bytes, virt [18, 168), spans blocks 0, 1, 2
        byte[] fileC = []; // empty
        byte[] unindexedChunk = Encoding.ASCII.GetBytes("ContainerHeader"); // 15 bytes, virt [168, 183), inside block 2

        byte[] virtualStream = [.. fileA, .. fileB, .. unindexedChunk]; // 183 bytes -> 64 + 64 + 55
        byte[] b0 = virtualStream[..64];
        byte[] b1 = virtualStream[64..128];
        byte[] b2 = virtualStream[128..];

        byte[] dirIndex = BuildSimpleDirectoryIndex(
            [
                ("Maps/Intro/Alpha.txt", 0),
                ("Data/Cross/Mixed.bin", 1),
                ("Data/Empty.bin", 2)
            ],
            mountPoint: "../../../Project/Content/",
            unicodeStrings: version is 3 or 8);

        var container = BuildContainer(
            version,
            "pakchunk0",
            [
                new(MakeChunkId(0xAA01, 0, 1), 0, (ulong)fileA.Length),
                new(MakeChunkId(0xAA02, 1, 2), (ulong)fileA.Length, (ulong)fileB.Length, MetaFlags: 0x01),
                new(MakeChunkId(0xAA03, 0, 3), 0, 0),
                new(MakeChunkId(0xAA04, 0, 10), (ulong)(fileA.Length + fileB.Length), (ulong)unindexedChunk.Length)
            ],
            [
                new(b0, MethodIndex: 0), // Raw
                new(b1, MethodIndex: 1, PaddingBefore: 7), // Zlib with alignment gap
                new(b2, MethodIndex: 2, PaddingBefore: 3)  // LZ4 with alignment gap
            ],
            compressionMethods: ["Zlib", "LZ4"],
            compressionBlockSize: blockSize,
            directoryIndexBytes: dirIndex);

        var format = new UnrealIoStoreArchiveFormat();
        using var tocSource = new MemoryBinarySource(container.UtocBytes);
        var (resolver, partSources) = MakeResolver(container.PartitionBytes);
        var ctx = Default.WithCompanionResolver(resolver);

        var probe = format.Probe("pakchunk0.utoc", tocSource, ctx.Limits);
        Assert.True(probe.IsMatch);
        Assert.False(probe.IsProtected);
        Assert.False(probe.IsUnsupportedVariant);
        Assert.Equal($"v{version}", probe.VariantHint);

        var open = await format.OpenAsync("pakchunk0.utoc", tocSource, ctx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        Assert.Equal($"v{version}", session.Metadata["unreal.variant"]);
        Assert.Equal("../../../Project/Content/", session.Metadata["unreal.mountPoint"]);
        Assert.Equal("Zlib,LZ4", session.Metadata["unreal.compressionMethods"]);

        var entries = await ReadAllEntriesAsync(session);
        Assert.Equal(4, entries.Count);
        var entryA = entries.Single(e => e.NormalizedPath == "Maps/Intro/Alpha.txt");
        var entryB = entries.Single(e => e.NormalizedPath == "Data/Cross/Mixed.bin");
        var entryC = entries.Single(e => e.NormalizedPath == "Data/Empty.bin");
        var entryUnindexed = entries.Single(e => e.NormalizedPath.StartsWith("__chunks__/type0A_", StringComparison.Ordinal));
        Assert.Equal("true", entryA.Metadata!["unreal.indexed"]);
        Assert.Equal("false", entryUnindexed.Metadata!["unreal.indexed"]);
        Assert.Equal("3", entryB.Metadata!["unreal.blockCount"]);
        Assert.Equal("Mixed", entryB.Metadata!["unreal.compression"]);
        Assert.Equal(version >= 8 ? 40 : 64, entryA.Metadata!["unreal.hash"].Length);
        Assert.StartsWith("02", entryB.Metadata!["unreal.hash"]);
        Assert.Equal("1", entryB.Metadata["unreal.metaFlags"]);

        using var srcA = (await session.OpenEntrySourceAsync(entryA.Id, ctx)).Value;
        using var streamB = (await session.OpenEntryStreamAsync(entryB.Id, ctx)).Value;
        using var srcC = (await session.OpenEntrySourceAsync(entryC.Id, ctx)).Value;
        using var srcUnindexed = (await session.OpenEntrySourceAsync(entryUnindexed.Id, ctx)).Value;

        await session.DisposeAsync();
        await session.DisposeAsync(); // idempotent

        // Primary .utoc and companion .ucas are disposed; returned entry leases remain valid.
        Assert.Throws<ObjectDisposedException>(() => tocSource.ReadUInt8(0));
        Assert.Throws<ObjectDisposedException>(() => partSources["pakchunk0.ucas"].ReadUInt8(0));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await ReadAllEntriesAsync(session));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await session.OpenEntrySourceAsync(new(0), ctx));

        Assert.Equal(fileA, await srcA.ReadAllBytesBoundedAsync(1024));
        byte[] readB = new byte[fileB.Length];
        await streamB.ReadExactlyAsync(readB);
        Assert.Equal(fileB, readB);
        Assert.Empty(await srcC.ReadAllBytesBoundedAsync(16));
        Assert.Equal(unindexedChunk, await srcUnindexed.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task OpensUnindexedV1Container()
    {
        byte[] raw = "LegacyIoStoreV1Data!"u8.ToArray();
        var container = BuildContainer(
            version: 1,
            stem: "legacy",
            chunks: [new(MakeChunkId(1234, 0, 1), 0, (ulong)raw.Length)],
            blockPlans: [new(raw, MethodIndex: 1)],
            compressionMethods: ["Zlib"],
            compressionBlockSize: 64);

        var format = new UnrealIoStoreArchiveFormat();
        using var tocSource = new MemoryBinarySource(container.UtocBytes);
        var (resolver, _) = MakeResolver(container.PartitionBytes);
        var ctx = Default.WithCompanionResolver(resolver);

        var open = await format.OpenAsync("legacy.utoc", tocSource, ctx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entry = Assert.Single(await ReadAllEntriesAsync(session));
        Assert.StartsWith("__chunks__/type01_", entry.NormalizedPath, StringComparison.Ordinal);
        Assert.Equal("false", entry.Metadata!["unreal.indexed"]);
        using var data = (await session.OpenEntrySourceAsync(entry.Id, ctx)).Value;
        Assert.Equal(raw, await data.ReadAllBytesBoundedAsync(256));
    }

    [Fact]
    public async Task StoredSpanSkipsPartitionPaddingAndKeepsSliceAliveWithoutBuffering()
    {
        byte[] bytes = Enumerable.Range(0, 180).Select(i => (byte)i).ToArray();
        var fixture = BuildContainer(8, "raw", [new(MakeChunkId(5), 13, 151)],
            [new(bytes[..64], MethodIndex: 0), new(bytes[64..128], MethodIndex: 0),
                new(bytes[128..], MethodIndex: 0, ForceNextPartition: true)],
            compressionMethods: [], compressionBlockSize: 64, partitionSize: 256);
        var (resolver, _) = MakeResolver(fixture.PartitionBytes);
        using var toc = new MemoryBinarySource(fixture.UtocBytes);
        var open = await new UnrealIoStoreArchiveFormat().OpenAsync("raw.utoc", toc, Default.WithCompanionResolver(resolver));
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var ctx = new OperationContext { Limits = new() { MaxMemoryCacheBytes = 16 } };
        using var source = (await session.OpenEntrySourceAsync(new(0), ctx)).Value;
        Assert.Equal(151, source.Length);
        using var slice = source.Slice(99, 24);
        source.Dispose();
        await session.DisposeAsync();
        Assert.Equal(bytes[112..136], slice.ReadBytesAt(0, 24));
    }

    [Fact]
    public async Task ReadsAcrossMultipleUcasPartitionsAndReportsMissingPartition()
    {
        const uint blockSize = 64;
        const ulong partitionSize = 128;

        byte[] p0 = Enumerable.Range(0, 64).Select(i => (byte)(i + 1)).ToArray();
        byte[] p1 = Enumerable.Range(0, 64).Select(i => (byte)(100 + i)).ToArray();
        byte[] p2 = Enumerable.Range(0, 40).Select(i => (byte)(200 + i)).ToArray();
        byte[] combined = [.. p0, .. p1, .. p2];

        byte[] dirIndex = BuildSimpleDirectoryIndex([("Multi/Span.bin", 0)]);
        var container = BuildContainer(
            version: 5,
            stem: "game",
            chunks: [new(MakeChunkId(77), 0, (ulong)combined.Length)],
            blockPlans:
            [
                new(p0, MethodIndex: 0), // game.ucas (partition 0)
                new(p1, MethodIndex: 1, ForceNextPartition: true), // game_s1.ucas (partition 1)
                new(p2, MethodIndex: 2, ForceNextPartition: true)  // game_s2.ucas (partition 2)
            ],
            compressionMethods: ["Zlib", "LZ4"],
            compressionBlockSize: blockSize,
            directoryIndexBytes: dirIndex,
            partitionSize: partitionSize);

        Assert.Equal(3, container.PartitionBytes.Count);
        Assert.Contains("game.ucas", container.PartitionBytes.Keys);
        Assert.Contains("game_s1.ucas", container.PartitionBytes.Keys);
        Assert.Contains("game_s2.ucas", container.PartitionBytes.Keys);

        var format = new UnrealIoStoreArchiveFormat();
        using (var tocSource = new MemoryBinarySource(container.UtocBytes))
        {
            var (resolver, partSources) = MakeResolver(container.PartitionBytes);
            var ctx = Default.WithCompanionResolver(resolver);
            var open = await format.OpenAsync("game.utoc", tocSource, ctx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            Assert.Equal("3", session.Metadata["unreal.partitionCount"]);

            var entry = Assert.Single(await ReadAllEntriesAsync(session));
            Assert.Equal("0", entry.Metadata!["unreal.firstPartition"]);
            Assert.Equal("2", entry.Metadata!["unreal.lastPartition"]);
            using var src = (await session.OpenEntrySourceAsync(entry.Id, ctx)).Value;
            Assert.Equal(combined, await src.ReadAllBytesBoundedAsync(1024));

            await session.DisposeAsync();
            foreach (var ps in partSources.Values)
                Assert.Throws<ObjectDisposedException>(() => ps.ReadUInt8(0));
        }

        // Missing _s2.ucas fails with MissingCompanion and disposes already-opened _s0/_s1 while keeping .utoc open.
        using (var tocSource = new MemoryBinarySource(container.UtocBytes))
        {
            var partial = new Dictionary<string, byte[]>(container.PartitionBytes);
            partial.Remove("game_s2.ucas");
            var (resolver, partSources) = MakeResolver(partial);
            var open = await format.OpenAsync("game.utoc", tocSource, Default.WithCompanionResolver(resolver));
            Assert.False(open.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, open.Error!.Code);
            Assert.Equal(container.UtocBytes[0], tocSource.ReadUInt8(0));
            foreach (var ps in partSources.Values)
                Assert.Throws<ObjectDisposedException>(() => ps.ReadUInt8(0));
        }

        // Missing CompanionResolver fails cleanly.
        using (var tocSource = new MemoryBinarySource(container.UtocBytes))
        {
            var open = await format.OpenAsync("game.utoc", tocSource, Default);
            Assert.False(open.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, open.Error!.Code);
        }
    }

    [Fact]
    public async Task DecompressesLz4LiteralsRleAndExtendedLengthsAndRejectsMalformedLz4()
    {
        byte[] literalsOnly = "ShortLit!"u8.ToArray();
        byte[] rleData = Enumerable.Repeat((byte)'Q', 80).ToArray();
        byte[] longLiterals = Enumerable.Range(0, 300).Select(i => (byte)(i % 251)).ToArray();

        byte[] dirIndex = BuildSimpleDirectoryIndex(
            [
                ("Lz4/Lit.bin", 0),
                ("Lz4/Rle.bin", 1),
                ("Lz4/LongLit.bin", 2)
            ]);

        var container = BuildContainer(
            version: 5,
            stem: "lz4",
            chunks:
            [
                new(MakeChunkId(1), 0, (ulong)literalsOnly.Length),
                new(MakeChunkId(2), 512, (ulong)rleData.Length),
                new(MakeChunkId(3), 1024, (ulong)longLiterals.Length)
            ],
            blockPlans:
            [
                new(literalsOnly, MethodIndex: 1, PackedOverride: CompressLz4LiteralsOnly(literalsOnly)),
                new(rleData, MethodIndex: 1, PackedOverride: CompressLz4Rle((byte)'Q', rleData.Length)),
                new(longLiterals, MethodIndex: 1, PackedOverride: CompressLz4LiteralsOnly(longLiterals))
            ],
            compressionMethods: ["LZ4"],
            compressionBlockSize: 512,
            directoryIndexBytes: dirIndex);

        var format = new UnrealIoStoreArchiveFormat();
        using (var tocSource = new MemoryBinarySource(container.UtocBytes))
        {
            var (resolver, _) = MakeResolver(container.PartitionBytes);
            var ctx = Default.WithCompanionResolver(resolver);
            await using var session = (await format.OpenAsync("lz4.utoc", tocSource, ctx)).Value;
            var entries = await ReadAllEntriesAsync(session);

            using var s0 = (await session.OpenEntrySourceAsync(entries[0].Id, ctx)).Value;
            using var s1 = (await session.OpenEntrySourceAsync(entries[1].Id, ctx)).Value;
            using var s2 = (await session.OpenEntrySourceAsync(entries[2].Id, ctx)).Value;
            Assert.Equal(literalsOnly, await s0.ReadAllBytesBoundedAsync(1024));
            Assert.Equal(rleData, await s1.ReadAllBytesBoundedAsync(1024));
            Assert.Equal(longLiterals, await s2.ReadAllBytesBoundedAsync(1024));
        }

        byte[] lz4Overrun = new byte[19];
        lz4Overrun[0] = 0xF0;
        lz4Overrun[1] = 0x02;
        byte[][] badLz4Blocks =
        [
            new byte[] { 0x10, (byte)'A', 0x00, 0x00 }, // offset == 0
            new byte[] { 0x10, (byte)'A', 0x05, 0x00 }, // offset > dstPos
            new byte[] { 0xF0 },                        // truncated extended literal length
            new byte[] { 0x10, (byte)'A', 0x01, 0x00 }, // ends on match without trailing literals
            new byte[] { 0x50, 1, 2, 3, 4, 5 },         // output underrun (expects 16)
            lz4Overrun                                  // output overrun (17 > 16)
        ];

        foreach (byte[] badBlock in badLz4Blocks)
        {
            var bad = BuildContainer(
                version: 5,
                stem: "badlz4",
                chunks: [new(MakeChunkId(9), 0, 16)],
                blockPlans: [new(new byte[16], MethodIndex: 1, PackedOverride: badBlock)],
                compressionMethods: ["LZ4"],
                compressionBlockSize: 64,
                directoryIndexBytes: BuildSimpleDirectoryIndex([("bad.bin", 0)]));

            using var tocSource = new MemoryBinarySource(bad.UtocBytes);
            var (resolver, _) = MakeResolver(bad.PartitionBytes);
            var ctx = Default.WithCompanionResolver(resolver);
            await using var session = (await format.OpenAsync("badlz4.utoc", tocSource, ctx)).Value;
            var res = await session.OpenEntrySourceAsync(new(0), ctx);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
        }
    }

    [Fact]
    public async Task MarksUnsupportedCompressionUnavailableWhileKeepingSupportedChunksReadable()
    {
        byte[] okData = "PlainReadable!"u8.ToArray();
        byte[] oodleData = [1, 2, 3, 4, 5, 6, 7, 8];
        var container = BuildContainer(
            version: 5,
            stem: "mixed",
            chunks:
            [
                new(MakeChunkId(1), 0, (ulong)okData.Length),
                new(MakeChunkId(2), 64, (ulong)oodleData.Length)
            ],
            blockPlans:
            [
                new(okData, MethodIndex: 2),
                new(oodleData, MethodIndex: 1)
            ],
            compressionMethods: ["CustomUnknown", "Zlib"],
            compressionBlockSize: 64,
            directoryIndexBytes: BuildSimpleDirectoryIndex([("Ok.txt", 0), ("Unsupported.bin", 1)]));

        var format = new UnrealIoStoreArchiveFormat();
        using var tocSource = new MemoryBinarySource(container.UtocBytes);
        var (resolver, _) = MakeResolver(container.PartitionBytes);
        var ctx = Default.WithCompanionResolver(resolver);

        await using var session = (await format.OpenAsync("mixed.utoc", tocSource, ctx)).Value;
        var entries = await ReadAllEntriesAsync(session);
        Assert.Equal(2, entries.Count);

        using var okSrc = (await session.OpenEntrySourceAsync(entries[0].Id, ctx)).Value;
        Assert.Equal(okData, await okSrc.ReadAllBytesBoundedAsync(256));

        Assert.Equal(ArchiveEntryCapabilities.None, entries[1].Capabilities);
        Assert.Equal("CustomUnknown", entries[1].Metadata!["unreal.compression"]);
        Assert.True(entries[1].Metadata!.ContainsKey("unavailableReason"));
        var fail = await session.OpenEntrySourceAsync(entries[1].Id, ctx);
        Assert.False(fail.IsSuccess);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, fail.Error!.Code);
    }

    [Theory]
    [InlineData(0x02, DiagnosticCode.ProtectedResource, true)]  // Encrypted
    [InlineData(0x03, DiagnosticCode.ProtectedResource, true)]  // Compressed | Encrypted
    [InlineData(0x06, DiagnosticCode.ProtectedResource, true)]  // Encrypted | Signed
    [InlineData(0x10, DiagnosticCode.UnsupportedVariant, false)] // OnDemand
    [InlineData(0x40, DiagnosticCode.UnsupportedVariant, false)] // Unknown flag
    public async Task RejectsProtectedAndUnsupportedContainersWithoutTouchingCompanions(
        byte flags,
        DiagnosticCode expectedCode,
        bool expectedProtected)
    {
        var container = BuildContainer(
            version: 5,
            stem: "protected",
            chunks: [new(MakeChunkId(1), 0, 4)],
            blockPlans: [new([1, 2, 3, 4], MethodIndex: 0)],
            containerFlagsOverride: flags,
            directoryIndexBytes: BuildSimpleDirectoryIndex([("a.bin", 0)]),
            encryptionKeyGuid: (flags & 0x02) != 0 ? Enumerable.Repeat((byte)0xAB, 16).ToArray() : null);

        var format = new UnrealIoStoreArchiveFormat();
        using var tocSource = new MemoryBinarySource(container.UtocBytes);
        var (resolver, _) = MakeResolver(container.PartitionBytes);
        var ctx = Default.WithCompanionResolver(resolver);

        var probe = format.Probe("protected.utoc", tocSource, ctx.Limits);
        Assert.True(probe.IsMatch);
        Assert.Equal(expectedProtected, probe.IsProtected);
        Assert.True(probe.IsUnsupportedVariant);

        var open = await format.OpenAsync("protected.utoc", tocSource, ctx);
        Assert.False(open.IsSuccess);
        Assert.Equal(expectedCode, open.Error!.Code);
        Assert.Null(open.Error.Requirement);
        Assert.Equal(0, resolver.OpenAttempts);
        Assert.Equal(container.UtocBytes[0], tocSource.ReadUInt8(0));
    }

    [Fact]
    public async Task RejectsInvalidHeadersVersionsAndGarbageOnProbeAndOpen()
    {
        var format = new UnrealIoStoreArchiveFormat();

        using (var zeros = new MemoryBinarySource(new byte[256]))
            Assert.False(format.Probe("a.utoc", zeros, Default.Limits).IsMatch);

        using (var shortBuf = new MemoryBinarySource(new byte[64]))
            Assert.False(format.Probe("a.utoc", shortBuf, Default.Limits).IsMatch);

        var v0 = BuildContainer(0, "a", [], []);
        using (var s = new MemoryBinarySource(v0.UtocBytes))
            Assert.False(format.Probe("a.utoc", s, Default.Limits).IsMatch);

        var badMagic = BuildContainer(5, "a", [], [], magicOverride: "XXXXXXXXXXXXXXXX"u8.ToArray());
        using (var s = new MemoryBinarySource(badMagic.UtocBytes))
            Assert.False(format.Probe("a.utoc", s, Default.Limits).IsMatch);

        var badHeaderSize = BuildContainer(5, "a", [], [], headerSizeOverride: 140);
        using (var s = new MemoryBinarySource(badHeaderSize.UtocBytes))
            Assert.False(format.Probe("a.utoc", s, Default.Limits).IsMatch);

        var badBlockSize = BuildContainer(5, "a", [], [], blockEntrySizeOverride: 16);
        using (var s = new MemoryBinarySource(badBlockSize.UtocBytes))
            Assert.False(format.Probe("a.utoc", s, Default.Limits).IsMatch);

        var badMethodLen = BuildContainer(5, "a", [], [], methodNameLengthOverride: 16);
        using (var s = new MemoryBinarySource(badMethodLen.UtocBytes))
            Assert.False(format.Probe("a.utoc", s, Default.Limits).IsMatch);

        var v9 = BuildContainer(9, "a", [], []);
        using (var s = new MemoryBinarySource(v9.UtocBytes))
        {
            var probe = format.Probe("a.utoc", s, Default.Limits);
            Assert.True(probe.IsMatch);
            Assert.True(probe.IsUnsupportedVariant);
            Assert.Equal("v9", probe.VariantHint);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, (await format.OpenAsync("a.utoc", s, Default)).Error!.Code);
        }

        var v5 = BuildContainer(5, "a", [], []);
        using (var s = new MemoryBinarySource(v5.UtocBytes))
        {
            Assert.False(format.Probe("a.utoc", s, new ResourceLimits { MaxProbeBytes = 100 }).IsMatch);
            Assert.False(format.Probe("a.pak", s, Default.Limits).IsMatch);
        }
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("bad.")]
    [InlineData("CON.txt")]
    [InlineData("a:stream")]
    [InlineData("bad\u0001name.txt")]
    public async Task RejectsUnsafeDirectoryIndexSegments(string badSegment)
    {
        byte[] dirIndex = BuildDirectoryIndex(
            "../../../",
            [new(uint.MaxValue, uint.MaxValue, uint.MaxValue, 0)],
            [new(0, uint.MaxValue, 0)],
            [badSegment]);

        var container = BuildContainer(
            5,
            "unsafe",
            [new(MakeChunkId(1), 0, 4)],
            [new([1, 2, 3, 4], MethodIndex: 0)],
            directoryIndexBytes: dirIndex);

        var format = new UnrealIoStoreArchiveFormat();
        using var tocSource = new MemoryBinarySource(container.UtocBytes);
        var (resolver, _) = MakeResolver(container.PartitionBytes);
        var open = await format.OpenAsync("unsafe.utoc", tocSource, Default.WithCompanionResolver(resolver));
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.PathValidationFailed, open.Error!.Code);
    }

    [Fact]
    public async Task RejectsDirectoryCyclesOrphansDuplicatePathsAndStructuralCorruption()
    {
        var format = new UnrealIoStoreArchiveFormat();

        async Task AssertOpenFailsAsync(SyntheticContainer c, DiagnosticCode expectedCode)
        {
            using var tocSource = new MemoryBinarySource(c.UtocBytes);
            var (resolver, _) = MakeResolver(c.PartitionBytes);
            var open = await format.OpenAsync("corrupt.utoc", tocSource, Default.WithCompanionResolver(resolver));
            Assert.False(open.IsSuccess);
            Assert.Equal(expectedCode, open.Error!.Code);
        }

        // Duplicate normalized paths (case-insensitive).
        await AssertOpenFailsAsync(
            BuildContainer(
                5,
                "corrupt",
                [new(MakeChunkId(1), 0, 2), new(MakeChunkId(2), 2, 2)],
                [new([1, 2, 3, 4], MethodIndex: 0)],
                directoryIndexBytes: BuildSimpleDirectoryIndex([("Dir/File.txt", 0), ("dir/file.txt", 1)])),
            DiagnosticCode.CollisionDetected);

        // Directory cycle (child points to root).
        byte[] dirCycle = BuildDirectoryIndex(
            "../../../",
            [new(uint.MaxValue, 0, uint.MaxValue, uint.MaxValue)],
            [],
            []);
        await AssertOpenFailsAsync(
            BuildContainer(5, "corrupt", [new(MakeChunkId(1), 0, 1)], [new([1], 0)], directoryIndexBytes: dirCycle),
            DiagnosticCode.MalformedData);

        // File cycle.
        byte[] fileCycle = BuildDirectoryIndex(
            "../../../",
            [new(uint.MaxValue, uint.MaxValue, uint.MaxValue, 0)],
            [new(0, 0, 0)],
            ["loop.bin"]);
        await AssertOpenFailsAsync(
            BuildContainer(5, "corrupt", [new(MakeChunkId(1), 0, 1)], [new([1], 0)], directoryIndexBytes: fileCycle),
            DiagnosticCode.MalformedData);

        // Unreachable orphan directory.
        byte[] orphanDir = BuildDirectoryIndex(
            "../../../",
            [
                new(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue),
                new(0, uint.MaxValue, uint.MaxValue, uint.MaxValue)
            ],
            [],
            ["orphan"]);
        await AssertOpenFailsAsync(
            BuildContainer(5, "corrupt", [new(MakeChunkId(1), 0, 1)], [new([1], 0)], directoryIndexBytes: orphanDir),
            DiagnosticCode.MalformedData);

        // Trailing bytes in directory index.
        byte[] dirTrailing = BuildDirectoryIndex(
            "../../../",
            [new(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue)],
            [],
            [],
            appendTrailingByte: true);
        await AssertOpenFailsAsync(
            BuildContainer(5, "corrupt", [new(MakeChunkId(1), 0, 1)], [new([1], 0)], directoryIndexBytes: dirTrailing),
            DiagnosticCode.MalformedData);

        // Trailing bytes in .utoc.
        await AssertOpenFailsAsync(
            BuildContainer(5, "corrupt", [], [], appendTrailingTocByte: true),
            DiagnosticCode.MalformedData);

        // Corrupt compression method slot (non-zero byte after NUL).
        byte[] badSlot = new byte[32];
        Encoding.ASCII.GetBytes("Zlib").CopyTo(badSlot, 0);
        badSlot[12] = 0x58;
        await AssertOpenFailsAsync(
            BuildContainer(5, "corrupt", [], [], compressionMethods: ["Zlib"], corruptMethodSlot: badSlot),
            DiagnosticCode.MalformedData);

        // Indexed flag mismatch (Indexed set with zero DirectoryIndexSize on non-empty container).
        await AssertOpenFailsAsync(
            BuildContainer(5, "corrupt", [new(MakeChunkId(1), 0, 2)], [new([1, 2], 0)], containerFlagsOverride: 0x08),
            DiagnosticCode.MalformedData);

        // Block straddling partition boundary.
        await AssertOpenFailsAsync(
            BuildContainer(
                5,
                "corrupt",
                [new(MakeChunkId(1), 0, 32)],
                [new(new byte[32], MethodIndex: 0, ManualGlobalOffset: 112)],
                partitionSize: 128,
                partitionCountOverride: 2),
            DiagnosticCode.MalformedData);

        // Overlapping physical blocks in same partition.
        await AssertOpenFailsAsync(
            BuildContainer(
                5,
                "corrupt",
                [new(MakeChunkId(1), 0, 64), new(MakeChunkId(2), 64, 64)],
                [
                    new(new byte[64], MethodIndex: 0, ManualGlobalOffset: 0),
                    new(new byte[64], MethodIndex: 0, ManualGlobalOffset: 32)
                ]),
            DiagnosticCode.MalformedData);

        // Overlapping virtual chunks.
        await AssertOpenFailsAsync(
            BuildContainer(
                5,
                "corrupt",
                [new(MakeChunkId(1), 0, 40), new(MakeChunkId(2), 20, 40)],
                [new(new byte[64], MethodIndex: 0)]),
            DiagnosticCode.MalformedData);

        // Short block before final block of a multi-block chunk.
        await AssertOpenFailsAsync(
            BuildContainer(
                5,
                "corrupt",
                [new(MakeChunkId(1), 0, 80)],
                [new(new byte[40], MethodIndex: 0), new(new byte[40], MethodIndex: 0)],
                compressionBlockSize: 64),
            DiagnosticCode.MalformedData);

        // Raw block CompressedSize != UncompressedSize.
        await AssertOpenFailsAsync(
            BuildContainer(
                5,
                "corrupt",
                [new(MakeChunkId(1), 0, 10)],
                [new(new byte[10], MethodIndex: 0, ManualCompressedSize: 12)]),
            DiagnosticCode.MalformedData);

        // Unknown chunk meta flags.
        await AssertOpenFailsAsync(
            BuildContainer(
                5,
                "corrupt",
                [new(MakeChunkId(1), 0, 4, MetaFlags: 0x80)],
                [new([1, 2, 3, 4], MethodIndex: 0)]),
            DiagnosticCode.MalformedData);

        // Perfect hash overflow index out of range.
        await AssertOpenFailsAsync(
            BuildContainer(
                5,
                "corrupt",
                [new(MakeChunkId(1), 0, 4)],
                [new([1, 2, 3, 4], MethodIndex: 0)],
                chunksWithoutPerfectHash: [99]),
            DiagnosticCode.MalformedData);

        // Truncated .ucas partition.
        var valid = BuildContainer(5, "corrupt", [new(MakeChunkId(1), 0, 16)], [new(new byte[16], 0)]);
        valid.PartitionBytes["corrupt.ucas"] = new byte[8];
        await AssertOpenFailsAsync(valid, DiagnosticCode.MalformedData);

        // Truncated / trailing-byte zlib block fails on extraction.
        byte[] goodZlib = Z(new byte[64]);
        byte[] trailingZlib = new byte[goodZlib.Length + 1];
        goodZlib.CopyTo(trailingZlib, 0);
        trailingZlib[^1] = 0xCC;
        foreach (byte[] badZlib in new byte[][] { goodZlib[..^2], trailingZlib })
        {
            var c = BuildContainer(
                5,
                "badz",
                [new(MakeChunkId(1), 0, 64)],
                [new(new byte[64], MethodIndex: 1, PackedOverride: badZlib)],
                compressionMethods: ["Zlib"],
                compressionBlockSize: 64,
                directoryIndexBytes: BuildSimpleDirectoryIndex([("z.bin", 0)]));

            using var tocSource = new MemoryBinarySource(c.UtocBytes);
            var (resolver, _) = MakeResolver(c.PartitionBytes);
            var ctx = Default.WithCompanionResolver(resolver);
            await using var session = (await format.OpenAsync("badz.utoc", tocSource, ctx)).Value;
            var res = await session.OpenEntrySourceAsync(new(0), ctx);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
        }
    }

    [Fact]
    public async Task EnforcesBudgetsAndCancellation()
    {
        byte[] payload = Enumerable.Repeat((byte)0x42, 256).ToArray();
        var container = BuildContainer(
            5,
            "limits",
            [
                new(MakeChunkId(1), 0, (ulong)payload.Length),
                new(MakeChunkId(2), 256, 5)
            ],
            [
                new(payload[..128], MethodIndex: 1),
                new(payload[128..], MethodIndex: 1),
                new("hello"u8.ToArray(), MethodIndex: 0)
            ],
            compressionMethods: ["Zlib"],
            compressionBlockSize: 128,
            directoryIndexBytes: BuildSimpleDirectoryIndex([("One.bin", 0), ("Two.bin", 1)]));

        var format = new UnrealIoStoreArchiveFormat();
        using var tocSource = new MemoryBinarySource(container.UtocBytes);
        var (resolver, partSources) = MakeResolver(container.PartitionBytes);
        var ctx = Default.WithCompanionResolver(resolver);

        var smallIndex = new OperationContext { CompanionResolver = resolver, Limits = new ResourceLimits { MaxIndexBytes = 64 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("limits.utoc", tocSource, smallIndex)).Error!.Code);

        var smallEntries = new OperationContext { CompanionResolver = resolver, Limits = new ResourceLimits { MaxEntryCount = 1 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("limits.utoc", tocSource, smallEntries)).Error!.Code);

        var smallMeta = new OperationContext { CompanionResolver = resolver, Limits = new ResourceLimits { MaxMetadataBytes = 16 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("limits.utoc", tocSource, smallMeta)).Error!.Code);

        await using var session = (await format.OpenAsync("limits.utoc", tocSource, ctx)).Value;
        var oneEntry = (await ReadAllEntriesAsync(session)).Single(e => e.NormalizedPath == "One.bin");
        var smallExtract = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 100 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(oneEntry.Id, smallExtract)).Error!.Code);

        var smallMemory = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 100 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(oneEntry.Id, smallMemory)).Error!.Code);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = new OperationContext { CompanionResolver = resolver, CancellationToken = cts.Token };
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await format.OpenAsync("limits.utoc", tocSource, cancelled));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await ReadAllEntriesAsync(session, cancelled));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await session.OpenEntrySourceAsync(new(0), cancelled));

        await session.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => partSources["limits.ucas"].ReadUInt8(0));
    }
}
