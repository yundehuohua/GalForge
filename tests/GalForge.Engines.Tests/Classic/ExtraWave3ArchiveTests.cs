using System.Buffers.Binary;
using System.IO.Compression;

namespace GalForge.Engines.Tests.Classic;

public class ExtraWave3ArchiveTests
{
    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Wide = new UnicodeEncoding(false, false, true);
    private static readonly byte[] Cm3d2Magic = [0x77, 0x61, 0x72, 0x63, 0xFF, 0xAA, 0x45, 0xF1];

    private static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }

    private static byte[] I32(int v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        return b;
    }

    private static byte[] I64(long v)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, v);
        return b;
    }

    private static byte[] U64(ulong v)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        return b;
    }

    private static byte[] Zlib(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            z.Write(plain);
        return ms.ToArray();
    }

    private static byte[] FixedSjis(string value, int width)
    {
        byte[] raw = Sjis.GetBytes(value);
        var buf = new byte[width];
        Array.Copy(raw, buf, Math.Min(raw.Length, width));
        return buf;
    }

    private static byte[] EncodeZlc2Literals(byte[] plain, bool addTrailingZero = false)
    {
        using var ms = new MemoryStream();
        ms.Write("ZLC2"u8);
        ms.Write(U32((uint)plain.Length));
        for (int i = 0; i < plain.Length; i += 8)
        {
            ms.WriteByte(0x00); // all 8 tokens are literals (MSB-first, 0 = literal)
            int chunk = Math.Min(8, plain.Length - i);
            ms.Write(plain, i, chunk);
        }

        if (addTrailingZero)
            ms.WriteByte(0x00);
        return ms.ToArray();
    }

    private static byte[] EncodeZlc2WithBackRefAndZeroDistance(byte[] plain)
    {
        // Requires plain.Length == 4100 where bytes [4096..4100] equal bytes [0..4].
        // Emits 4096 literal bytes, then one match token with encoded distance=0 (meaning 4096) and count=4 ((1 & 0xF) + 3).
        using var ms = new MemoryStream();
        ms.Write("ZLC2"u8);
        ms.Write(U32((uint)plain.Length));
        for (int i = 0; i < 4096; i += 8)
        {
            ms.WriteByte(0x00);
            ms.Write(plain, i, 8);
        }

        ms.WriteByte(0x80); // first bit = 1 (match token)
        ms.WriteByte(0x00); // b0 = 0
        ms.WriteByte(0x01); // b1 = 0x01 => dist = 0 (-> 4096), count = 1 + 3 = 4
        return ms.ToArray();
    }

    private static byte[] BuildInterheartFpk(IReadOnlyList<(string Name, byte[] Payload, uint Id)> entries, byte[] key)
    {
        using var ms = new MemoryStream();
        ms.Write(U32(0x80000000u | (uint)entries.Count));

        var table = new byte[entries.Count * 36];
        for (int i = 0; i < entries.Count; i++)
        {
            long offset = ms.Position;
            ms.Write(entries[i].Payload);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 36, 4), (uint)offset);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 36 + 4, 4), (uint)entries[i].Payload.Length);
            FixedSjis(entries[i].Name, 24).CopyTo(table.AsSpan(i * 36 + 8, 24));
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 36 + 32, 4), entries[i].Id);
        }

        uint indexOffset = (uint)ms.Position;
        for (int i = 0; i < table.Length; i++)
            table[i] ^= key[i & 3];
        ms.Write(table);
        ms.Write(key);
        ms.Write(U32(indexOffset));
        return ms.ToArray();
    }

    private static byte[] BuildCm3d2NameTable(IEnumerable<(ulong Hash, string Name)> names, bool compressed)
    {
        using var raw = new MemoryStream();
        foreach (var (hash, name) in names)
        {
            byte[] encoded = Wide.GetBytes(name);
            raw.Write(U64(hash));
            raw.Write(U32((uint)name.Length));
            raw.Write(encoded);
        }

        byte[] plain = raw.ToArray();
        byte[] payload = compressed ? Zlib(plain) : plain;
        using var chunk = new MemoryStream();
        chunk.Write(U64(compressed ? 1UL : 0UL));
        chunk.Write(U32((uint)plain.Length));
        chunk.Write(U32((uint)payload.Length));
        chunk.Write(payload);
        return chunk.ToArray();
    }

    private static void WriteDirNode(
        Stream s,
        ulong dirHash,
        IReadOnlyList<(ulong Hash, long RelOffset)> subDirs,
        IReadOnlyList<(ulong Hash, long DataRelOffset)> files)
    {
        s.Write(U32(32));
        s.Write(U32(0x10));
        s.Write(U64(dirHash));
        s.Write(U32((uint)subDirs.Count));
        s.Write(U32((uint)files.Count));
        s.Write(I64(0));
        foreach (var (hash, relOff) in subDirs)
        {
            s.Write(U64(hash));
            s.Write(I64(relOff));
        }

        foreach (var (hash, dataOff) in files)
        {
            s.Write(U64(hash));
            s.Write(I64(dataOff));
        }
    }

    private static byte[] BuildCm3d2Sample(bool compressNameTable, ulong entryFlag = 0, bool compressPayload = false)
    {
        byte[] fileA = "OggS-raw-voice-data"u8.ToArray();
        byte[] fileBPlain = "CM3D2/Lighted shader text!"u8.ToArray();
        byte[] fileBStored = compressPayload ? Zlib(fileBPlain) : fileBPlain;

        using var data = new MemoryStream();
        long offA = data.Position;
        data.Write(U64(entryFlag));
        data.Write(U32((uint)fileA.Length));
        data.Write(U32((uint)fileA.Length));
        data.Write(fileA);

        long offB = data.Position;
        data.Write(U64(compressPayload ? 1UL : 0UL));
        data.Write(U32((uint)fileBStored.Length));
        data.Write(U32((uint)fileBPlain.Length));
        data.Write(fileBStored);

        long dirOffset = data.Position;
        using var tree = new MemoryStream();
        const ulong rootHash = 0x100;
        const ulong bgHash = 0x200;
        const ulong aHash = 0x300;
        const ulong bHash = 0x400;

        // Root has 1 subdir ("bg") at offset 48 (32 + 16), 0 files.
        WriteDirNode(tree, rootHash, [(bgHash, 48)], []);
        // Subdir "bg" has 0 subdirs, 2 files.
        WriteDirNode(tree, bgHash, [], [(aHash, offA), (bHash, offB)]);
        byte[] treeBytes = tree.ToArray();

        byte[] nameBytes = BuildCm3d2NameTable(
        [
            (rootHash, "g:\\cm3d2\\gamedata\\sample"),
            (bgHash, "bg"),
            (aHash, "a.ogg"),
            (bHash, "b.txt")
        ], compressNameTable);

        using var ms = new MemoryStream();
        ms.Write(Cm3d2Magic);
        ms.Write(U32(1000));
        ms.Write(U32(4));
        ms.Write(U32(2));
        ms.Write(I64(dirOffset));
        ms.Write(data.ToArray());

        ms.Write(U32(0));
        ms.Write(I64(treeBytes.Length));
        ms.Write(treeBytes);

        // Include a dummy type=1 hash chunk to confirm it is skipped cleanly.
        ms.Write(U32(1));
        ms.Write(I64(16));
        ms.Write(new byte[16]);

        ms.Write(U32(3));
        ms.Write(I64(nameBytes.Length));
        ms.Write(nameBytes);
        return ms.ToArray();
    }

    private static void Write7BitEncodedInt(Stream s, int value)
    {
        uint v = (uint)value;
        while (v >= 0x80)
        {
            s.WriteByte((byte)(v | 0x80));
            v >>= 7;
        }

        s.WriteByte((byte)v);
    }

    private static void WriteNrbfString(Stream s, string value)
    {
        byte[] bytes = Utf8.GetBytes(value);
        Write7BitEncodedInt(s, bytes.Length);
        s.Write(bytes);
    }

    private static byte[] BuildGx4Package(
        string libraryName,
        string typePrefix,
        IReadOnlyList<(string FileName, byte[] Payload)> entries,
        bool deduplicateFirstName = false,
        bool deduplicateAllNames = false)
    {
        string headersType = $"{typePrefix}`1+PFHeaders[[UnityEngine.Texture2D, UnityEngine, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]]";
        string headerType = $"{typePrefix}`1+PFHeader[[UnityEngine.Texture2D, UnityEngine, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]]";

        using var nrbf = new MemoryStream();
        // SerializedStreamHeader (rootId=1, headerId=-1, major=1, minor=0)
        nrbf.WriteByte(0);
        nrbf.Write(I32(1));
        nrbf.Write(I32(-1));
        nrbf.Write(I32(1));
        nrbf.Write(I32(0));

        // BinaryLibrary (id=2)
        nrbf.WriteByte(12);
        nrbf.Write(I32(2));
        WriteNrbfString(nrbf, libraryName);

        // ClassWithMembersAndTypes (id=1, PFHeaders)
        nrbf.WriteByte(5);
        nrbf.Write(I32(1));
        WriteNrbfString(nrbf, headersType);
        nrbf.Write(I32(1));
        WriteNrbfString(nrbf, "headers");
        nrbf.WriteByte(4); // BinaryTypeEnum.Class
        WriteNrbfString(nrbf, headerType + "[]");
        nrbf.Write(I32(2)); // libraryId
        nrbf.Write(I32(2)); // class libraryId
        nrbf.WriteByte(9); // MemberReference -> id=3
        nrbf.Write(I32(3));

        // BinaryArray (id=3, rank=1, Single)
        nrbf.WriteByte(7);
        nrbf.Write(I32(3));
        nrbf.WriteByte(0);
        nrbf.Write(I32(1));
        nrbf.Write(I32(entries.Count));
        nrbf.WriteByte(4);
        WriteNrbfString(nrbf, headerType);
        nrbf.Write(I32(2));
        for (int i = 0; i < entries.Count; i++)
        {
            nrbf.WriteByte(9);
            nrbf.Write(I32(4 + i));
        }

        long cursor = 0;
        int firstStringId = 1000;
        for (int i = 0; i < entries.Count; i++)
        {
            if (i == 0)
            {
                nrbf.WriteByte(5);
                nrbf.Write(I32(4));
                WriteNrbfString(nrbf, headerType);
                nrbf.Write(I32(3));
                WriteNrbfString(nrbf, "FileName");
                WriteNrbfString(nrbf, "readStartBytePos");
                WriteNrbfString(nrbf, "ByteLength");
                nrbf.WriteByte(1); // String
                nrbf.WriteByte(0); // Primitive
                nrbf.WriteByte(0); // Primitive
                nrbf.WriteByte(9); // Int64
                nrbf.WriteByte(9); // Int64
                nrbf.Write(I32(2)); // libraryId
            }
            else
            {
                nrbf.WriteByte(1); // ClassWithId
                nrbf.Write(I32(4 + i));
                nrbf.Write(I32(4));
            }

            if ((deduplicateFirstName && i == 1) || (deduplicateAllNames && i >= 1))
            {
                nrbf.WriteByte(9);
                nrbf.Write(I32(firstStringId));
            }
            else
            {
                nrbf.WriteByte(6);
                nrbf.Write(I32(firstStringId + i));
                WriteNrbfString(nrbf, entries[i].FileName);
            }

            nrbf.Write(I64(cursor));
            nrbf.Write(I64(entries[i].Payload.Length));
            cursor += entries[i].Payload.Length;
        }

        nrbf.WriteByte(11); // MessageEnd
        byte[] nrbfBytes = nrbf.ToArray();

        using var file = new MemoryStream();
        file.Write(U32((uint)nrbfBytes.Length));
        file.Write(nrbfBytes);
        foreach (var (_, payload) in entries)
            file.Write(payload);
        return file.ToArray();
    }

    private sealed class SparseBinarySource(long totalLength, IReadOnlyList<(long Offset, byte[] Data)> segments) : IBinarySource
    {
        public long Length => totalLength;

        public int ReadAt(long offset, Span<byte> destination)
        {
            if (offset < 0 || offset >= totalLength || destination.IsEmpty)
                return 0;

            int count = (int)Math.Min(destination.Length, totalLength - offset);
            destination[..count].Clear();
            long end = offset + count;

            foreach (var (segOff, segData) in segments)
            {
                long segEnd = segOff + segData.Length;
                long lo = Math.Max(offset, segOff);
                long hi = Math.Min(end, segEnd);
                if (lo < hi)
                {
                    segData.AsSpan((int)(lo - segOff), (int)(hi - lo))
                        .CopyTo(destination.Slice((int)(lo - offset), (int)(hi - lo)));
                }
            }

            return count;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long length) =>
            throw new NotSupportedException("Slice is not needed for this test stub.");

        public Stream OpenRead() =>
            throw new NotSupportedException("OpenRead is not needed for this test stub.");

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<List<ArchiveEntry>> ReadAllEntries(IArchiveSession session, OperationContext ctx)
    {
        var list = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(ctx))
            list.Add(entry);
        return list;
    }

    [Fact]
    public void Wave3FormatsHaveUniqueIdsAndRejectZeroAndNonMatchingInput()
    {
        IArchiveFormat[] formats =
        [
            new InterheartFpkArchiveFormat(),
            new Cm3d2ArcArchiveFormat(),
            new Gx4PackageArchiveFormat()
        ];

        Assert.Equal(formats.Length, formats.Select(f => f.FormatId).Distinct().Count());
        using var zeros = new MemoryBinarySource(new byte[200]);
        foreach (var format in formats)
        {
            foreach (var ext in format.KnownExtensions)
                Assert.False(format.Probe("sample" + ext, zeros, Default.Limits).IsMatch, format.FormatId);
        }

        // Random .dat containing a valid NRBF header but missing GX4.PackageFile marker must not match.
        byte[] unrelatedNrbf = BuildGx4Package("SomeOtherLib", "Some.Other.Type", [("a.bin", [1, 2, 3])]);
        using var unrelatedSource = new MemoryBinarySource(unrelatedNrbf);
        Assert.False(new Gx4PackageArchiveFormat().Probe("random.dat", unrelatedSource, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task InterheartFpkRawZlc2TrailingPadAndLimits()
    {
        byte[] oggPayload = "OggS-fake-audio-stream"u8.ToArray();
        var pattern = new byte[4100];
        for (int i = 0; i < 4096; i++)
            pattern[i] = (byte)((i * 37 + 13) & 0xFF);
        Array.Copy(pattern, 0, pattern, 4096, 4);

        byte[] zlcSimple = EncodeZlc2Literals("GCGK-test-image"u8.ToArray(), addTrailingZero: true);
        byte[] zlcZeroDist = EncodeZlc2WithBackRefAndZeroDistance(pattern);
        byte[] key = [0x65, 0x6C, 0x6F, 0x1D];

        byte[] archive = BuildInterheartFpk(
        [
            ("BGM00001.ogg", oggPayload, 0x126C),
            ("CI000001.kg", zlcSimple, 0x0E9E),
            ("BG000001.bmp", zlcZeroDist, 0x0EA5)
        ], key);

        var format = new InterheartFpkArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        Assert.True(format.Probe("cg.fpk", source, Default.Limits).IsMatch);
        Assert.False(format.Probe("cg.bin", source, Default.Limits).IsMatch);

        var opened = await format.OpenAsync("cg.fpk", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;

        var entries = await ReadAllEntries(session, Default);
        Assert.Equal(3, entries.Count);
        Assert.Equal("BGM00001.ogg", entries[0].NormalizedPath);
        Assert.Equal("CI000001.kg", entries[1].NormalizedPath);
        Assert.Equal("BG000001.bmp", entries[2].NormalizedPath);
        Assert.Equal("ZLC2", entries[1].Metadata!["compression"]);
        Assert.Equal((long?)"GCGK-test-image"u8.Length, entries[1].UnpackedSize);
        Assert.Equal((long?)pattern.Length, entries[2].UnpackedSize);

        var r0 = await session.OpenEntrySourceAsync(entries[0].Id, Default);
        Assert.True(r0.IsSuccess);
        using (r0.Value)
            Assert.Equal(oggPayload, r0.Value.ReadBytesAt(0, (int)r0.Value.Length));

        var r1 = await session.OpenEntrySourceAsync(entries[1].Id, Default);
        Assert.True(r1.IsSuccess);
        using (r1.Value)
            Assert.Equal("GCGK-test-image"u8.ToArray(), r1.Value.ReadBytesAt(0, (int)r1.Value.Length));

        var r2 = await session.OpenEntrySourceAsync(entries[2].Id, Default);
        Assert.True(r2.IsSuccess);
        using (r2.Value)
            Assert.Equal(pattern, r2.Value.ReadBytesAt(0, (int)r2.Value.Length));

        // MaxExtractionBytes enforcement on ZLC2 entry.
        var tightExtract = new OperationContext { Limits = new() { MaxExtractionBytes = 8 } };
        Assert.False((await session.OpenEntrySourceAsync(entries[1].Id, tightExtract)).IsSuccess);

        // MaxEntryCount = 0 enforcement.
        var zeroEntries = new OperationContext { Limits = new() { MaxEntryCount = 0 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("cg.fpk", source, zeroEntries)).Error?.Code);

        // Truncated input rejected.
        using var truncated = new MemoryBinarySource(archive[..^1]);
        Assert.False((await format.OpenAsync("cg.fpk", truncated, Default)).IsSuccess);

        // Truncated ZLC2 payload rejected on extraction.
        byte[] badZlc = BuildInterheartFpk([("bad.kg", [.. "ZLC2"u8, .. U32(32), 0x00, 0x41], 1)], key);
        using var badSource = new MemoryBinarySource(badZlc);
        var badOpen = await format.OpenAsync("bad.fpk", badSource, Default);
        Assert.True(badOpen.IsSuccess);
        await using var badSession = badOpen.Value;
        Assert.False((await badSession.OpenEntrySourceAsync(new(0), Default)).IsSuccess);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Cm3d2ArcRawAndZlibEntriesAndLimits(bool compressNames, bool compressPayload)
    {
        byte[] archive = BuildCm3d2Sample(compressNames, entryFlag: 0, compressPayload: compressPayload);
        var format = new Cm3d2ArcArchiveFormat();
        using var source = new MemoryBinarySource(archive);

        Assert.True(format.Probe("bg_sample.arc", source, Default.Limits).IsMatch);
        var opened = await format.OpenAsync("bg_sample.arc", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;

        var entries = await ReadAllEntries(session, Default);
        Assert.Equal(2, entries.Count);
        Assert.Equal("bg/a.ogg", entries[0].NormalizedPath);
        Assert.Equal("bg/b.txt", entries[1].NormalizedPath);

        var r0 = await session.OpenEntrySourceAsync(entries[0].Id, Default);
        Assert.True(r0.IsSuccess);
        using (r0.Value)
            Assert.Equal("OggS-raw-voice-data"u8.ToArray(), r0.Value.ReadBytesAt(0, (int)r0.Value.Length));

        var r1 = await session.OpenEntrySourceAsync(entries[1].Id, Default);
        Assert.True(r1.IsSuccess);
        using (r1.Value)
            Assert.Equal("CM3D2/Lighted shader text!"u8.ToArray(), r1.Value.ReadBytesAt(0, (int)r1.Value.Length));

        var tightExtract = new OperationContext { Limits = new() { MaxExtractionBytes = 4 } };
        Assert.False((await session.OpenEntrySourceAsync(entries[1].Id, tightExtract)).IsSuccess);

        var zeroEntries = new OperationContext { Limits = new() { MaxEntryCount = 0 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("bg_sample.arc", source, zeroEntries)).Error?.Code);

        using var truncated = new MemoryBinarySource(archive[..^1]);
        Assert.False((await format.OpenAsync("bg_sample.arc", truncated, Default)).IsSuccess);
    }

    [Fact]
    public async Task Cm3d2ArcHandlesLarge64BitOffsetAndUnsupportedFlag()
    {
        // Unsupported entry flag should surface as unavailable rather than crashing the whole archive.
        byte[] unsupported = BuildCm3d2Sample(compressNameTable: true, entryFlag: 99, compressPayload: false);
        var format = new Cm3d2ArcArchiveFormat();
        using (var src = new MemoryBinarySource(unsupported))
        {
            var opened = await format.OpenAsync("flagged.arc", src, Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var session = opened.Value;
            var entries = await ReadAllEntries(session, Default);
            Assert.Equal(ArchiveEntryCapabilities.None, entries[0].Capabilities);
            Assert.Equal(ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess, entries[1].Capabilities);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, (await session.OpenEntrySourceAsync(entries[0].Id, Default)).Error?.Code);
        }

        // Cyclic directory offset must be rejected cleanly.
        using (var cyclicTree = new MemoryStream())
        {
            WriteDirNode(cyclicTree, 1, [(2, 0)], []);
            byte[] cyclicTreeBytes = cyclicTree.ToArray();
            using var cyclicMs = new MemoryStream();
            cyclicMs.Write(Cm3d2Magic);
            cyclicMs.Write(U32(1000));
            cyclicMs.Write(U32(4));
            cyclicMs.Write(U32(2));
            cyclicMs.Write(I64(0));
            cyclicMs.Write(U32(0));
            cyclicMs.Write(I64(cyclicTreeBytes.Length));
            cyclicMs.Write(cyclicTreeBytes);
            using var cyclicSrc = new MemoryBinarySource(cyclicMs.ToArray());
            Assert.False((await format.OpenAsync("cyclic.arc", cyclicSrc, Default)).IsSuccess);
        }

        // Sparse >2 GiB archive verifies 64-bit directory/entry offsets.
        const long dataRelOff = 0x9000_0000L; // > 2 GiB
        byte[] payload = "OggS-past-2gb"u8.ToArray();
        byte[] entryHeader = [.. U64(0), .. U32((uint)payload.Length), .. U32((uint)payload.Length), .. payload];
        long dirRelOff = dataRelOff + entryHeader.Length;

        using var tree = new MemoryStream();
        WriteDirNode(tree, 1, [], [(2, dataRelOff)]);
        byte[] treeBytes = tree.ToArray();
        byte[] nameBytes = BuildCm3d2NameTable([(1, "root"), (2, "late.ogg")], compressed: false);

        using var indexMs = new MemoryStream();
        indexMs.Write(U32(0));
        indexMs.Write(I64(treeBytes.Length));
        indexMs.Write(treeBytes);
        indexMs.Write(U32(3));
        indexMs.Write(I64(nameBytes.Length));
        indexMs.Write(nameBytes);
        byte[] indexBytes = indexMs.ToArray();

        byte[] header = [.. Cm3d2Magic, .. U32(1000), .. U32(4), .. U32(2), .. I64(dirRelOff)];
        long totalLen = 28L + dirRelOff + indexBytes.Length;

        using var sparse = new SparseBinarySource(totalLen,
        [
            (0, header),
            (28L + dataRelOff, entryHeader),
            (28L + dirRelOff, indexBytes)
        ]);
        Assert.True(format.Probe("voice_big.arc", sparse, Default.Limits).IsMatch);
        var bigOpen = await format.OpenAsync("voice_big.arc", sparse, Default);
        Assert.True(bigOpen.IsSuccess, bigOpen.Error?.Message);
        await using var bigSession = bigOpen.Value;
        var bigEntries = await ReadAllEntries(bigSession, Default);
        var bigEntry = Assert.Single(bigEntries);
        Assert.Equal("late.ogg", bigEntry.NormalizedPath);
        Assert.Equal((long?)payload.Length, bigEntry.UnpackedSize);
    }

    [Theory]
    [InlineData("GX4Lib", false)]
    [InlineData("Assembly-CSharp", true)]
    public async Task Gx4PackageParsesBsz1AndBsz2AndEnforcesLimits(string assemblyName, bool dedupName)
    {
        byte[] p0 = "UnityRaw-clip-0"u8.ToArray();
        byte[] p1 = [];
        byte[] p2 = "texture-bytes-2"u8.ToArray();

        byte[] archive = BuildGx4Package(
            assemblyName,
            "GX4.PackageFile",
            [("00000000", p0), ("empty_entry", p1), ("face_01", p2)],
            deduplicateFirstName: dedupName);

        var format = new Gx4PackageArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        Assert.True(format.Probe("voice.dat", source, Default.Limits).IsMatch);
        Assert.False(format.Probe("voice.bin", source, Default.Limits).IsMatch);

        var opened = await format.OpenAsync("voice.dat", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;

        var entries = await ReadAllEntries(session, Default);
        Assert.Equal(3, entries.Count);
        Assert.Equal("00000000", entries[0].NormalizedPath);
        Assert.Equal(dedupName ? "00000000" : "empty_entry", entries[1].NormalizedPath);
        Assert.Equal("face_01", entries[2].NormalizedPath);

        var r0 = await session.OpenEntrySourceAsync(entries[0].Id, Default);
        Assert.True(r0.IsSuccess);
        using (r0.Value)
            Assert.Equal(p0, r0.Value.ReadBytesAt(0, (int)r0.Value.Length));

        var r2 = await session.OpenEntrySourceAsync(entries[2].Id, Default);
        Assert.True(r2.IsSuccess);
        using (r2.Value)
            Assert.Equal(p2, r2.Value.ReadBytesAt(0, (int)r2.Value.Length));

        var tightExtract = new OperationContext { Limits = new() { MaxExtractionBytes = 4 } };
        Assert.False((await session.OpenEntrySourceAsync(entries[0].Id, tightExtract)).IsSuccess);

        var zeroEntries = new OperationContext { Limits = new() { MaxEntryCount = 0 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await format.OpenAsync("voice.dat", source, zeroEntries)).Error?.Code);

        using var truncated = new MemoryBinarySource(archive[..^1]);
        Assert.False((await format.OpenAsync("voice.dat", truncated, Default)).IsSuccess);
    }

    [Fact]
    public async Task Gx4PackageRejectsTrailingGarbageAndLarge64BitBounds()
    {
        byte[] valid = BuildGx4Package("GX4Lib", "GX4.PackageFile", [("clip", [1, 2, 3, 4])]);
        uint nrbfLen = BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(0, 4));
        byte[] withGarbage = [.. U32(nrbfLen + 1), .. valid.AsSpan(4, (int)nrbfLen), 0x00, .. valid.AsSpan(4 + (int)nrbfLen)];
        var format = new Gx4PackageArchiveFormat();
        using (var src = new MemoryBinarySource(withGarbage))
            Assert.False((await format.OpenAsync("bad.dat", src, Default)).IsSuccess);

        // Verify 64-bit readStartBytePos past 2 GiB on a sparse source.
        const long farOffset = 0x8800_0000L;
        byte[] payload = "UnityRaw-far"u8.ToArray();
        using var nrbf = new MemoryStream();
        string headersType = "GX4.PackageFile`1+PFHeaders[[UnityEngine.AudioClip, UnityEngine, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]]";
        string headerType = "GX4.PackageFile`1+PFHeader[[UnityEngine.AudioClip, UnityEngine, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]]";
        nrbf.WriteByte(0);
        nrbf.Write(I32(1));
        nrbf.Write(I32(-1));
        nrbf.Write(I32(1));
        nrbf.Write(I32(0));
        nrbf.WriteByte(12);
        nrbf.Write(I32(2));
        WriteNrbfString(nrbf, "Assembly-CSharp");
        nrbf.WriteByte(5);
        nrbf.Write(I32(1));
        WriteNrbfString(nrbf, headersType);
        nrbf.Write(I32(1));
        WriteNrbfString(nrbf, "headers");
        nrbf.WriteByte(4);
        WriteNrbfString(nrbf, headerType + "[]");
        nrbf.Write(I32(2));
        nrbf.Write(I32(2));
        nrbf.WriteByte(9);
        nrbf.Write(I32(3));
        nrbf.WriteByte(7);
        nrbf.Write(I32(3));
        nrbf.WriteByte(0);
        nrbf.Write(I32(1));
        nrbf.Write(I32(1));
        nrbf.WriteByte(4);
        WriteNrbfString(nrbf, headerType);
        nrbf.Write(I32(2));
        nrbf.WriteByte(9);
        nrbf.Write(I32(4));
        nrbf.WriteByte(5);
        nrbf.Write(I32(4));
        WriteNrbfString(nrbf, headerType);
        nrbf.Write(I32(3));
        WriteNrbfString(nrbf, "FileName");
        WriteNrbfString(nrbf, "readStartBytePos");
        WriteNrbfString(nrbf, "ByteLength");
        nrbf.WriteByte(1);
        nrbf.WriteByte(0);
        nrbf.WriteByte(0);
        nrbf.WriteByte(9);
        nrbf.WriteByte(9);
        nrbf.Write(I32(2));
        nrbf.WriteByte(6);
        nrbf.Write(I32(10));
        WriteNrbfString(nrbf, "far_voice");
        nrbf.Write(I64(farOffset));
        nrbf.Write(I64(payload.Length));
        nrbf.WriteByte(11);
        byte[] nrbfBytes = nrbf.ToArray();
        byte[] prefix = [.. U32((uint)nrbfBytes.Length), .. nrbfBytes];
        long totalLen = prefix.Length + farOffset + payload.Length;

        using var sparse = new SparseBinarySource(totalLen, [(0, prefix), (prefix.Length + farOffset, payload)]);
        var opened = await format.OpenAsync("voice.dat", sparse, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entry = Assert.Single(await ReadAllEntries(session, Default));
        Assert.Equal("far_voice", entry.NormalizedPath);
        Assert.Equal((long?)payload.Length, entry.UnpackedSize);
    }

    [Fact]
    public async Task Gx4PackageRejectsDisallowedClassAndInvalidNrbfRecord()
    {
        var format = new Gx4PackageArchiveFormat();

        // Starts with GX4.PackageFile in the header class name so probe matches, but contains an unexpected record type.
        using var badRecord = new MemoryStream();
        badRecord.WriteByte(0);
        badRecord.Write(I32(1));
        badRecord.Write(I32(-1));
        badRecord.Write(I32(1));
        badRecord.Write(I32(0));
        badRecord.WriteByte(12);
        badRecord.Write(I32(2));
        WriteNrbfString(badRecord, "GX4Lib");
        badRecord.WriteByte(5);
        badRecord.Write(I32(1));
        WriteNrbfString(badRecord, "GX4.PackageFile`1+PFHeaders[[UnityEngine.Texture2D]]");
        badRecord.Write(I32(1));
        WriteNrbfString(badRecord, "headers");
        badRecord.WriteByte(4);
        WriteNrbfString(badRecord, "System.Diagnostics.Process");
        badRecord.Write(I32(2));
        badRecord.Write(I32(2));
        badRecord.WriteByte(10);
        badRecord.WriteByte(11);
        byte[] nrbfBytes = badRecord.ToArray();
        byte[] file = [.. U32((uint)nrbfBytes.Length), .. nrbfBytes];
        using var src = new MemoryBinarySource(file);
        Assert.False((await format.OpenAsync("disallowed.dat", src, Default)).IsSuccess);
    }

    [Fact]
    public async Task InterheartAndCm3d2RejectCombinedPackedAndUnpackedOverMemoryCacheBudget()
    {
        // Interheart ZLC2 (H1).
        byte[] plain = Encoding.ASCII.GetBytes(new string('I', 64));
        byte[] zlc = EncodeZlc2Literals(plain);
        byte[] key = [0x65, 0x6C, 0x6F, 0x1D];
        byte[] fpk = BuildInterheartFpk([("BIG.kg", zlc, 1)], key);
        var fpkFormat = new InterheartFpkArchiveFormat();
        using (var src = new MemoryBinarySource(fpk))
        {
            var open = await fpkFormat.OpenAsync("cg.fpk", src, Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var entries = await ReadAllEntries(session, Default);
            long cacheLimit = Math.Max(entries[0].PackedSize!.Value, entries[0].UnpackedSize!.Value);
            var tight = new OperationContext { Limits = new() { MaxExtractionBytes = 1024, MaxMemoryCacheBytes = cacheLimit } };
            var read = await session.OpenEntrySourceAsync(entries[0].Id, tight);
            Assert.False(read.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, read.Error!.Code);
        }

        // CM3D2 zlib (H1).
        byte[] cm3d2 = BuildCm3d2Sample(compressNameTable: false, entryFlag: 0, compressPayload: true);
        var cm3d2Format = new Cm3d2ArcArchiveFormat();
        using (var src = new MemoryBinarySource(cm3d2))
        {
            var open = await cm3d2Format.OpenAsync("bg.arc", src, Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var entries = await ReadAllEntries(session, Default);
            long cacheLimit = Math.Max(entries[1].PackedSize!.Value, entries[1].UnpackedSize!.Value);
            var tight = new OperationContext { Limits = new() { MaxExtractionBytes = 1024, MaxMemoryCacheBytes = cacheLimit } };
            var read = await session.OpenEntrySourceAsync(entries[1].Id, tight);
            Assert.False(read.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, read.Error!.Code);
        }
    }

    [Fact]
    public async Task Cm3d2ArcRejectsDuplicateChildDirsQueueLimitAndMetadataLimit()
    {
        var format = new Cm3d2ArcArchiveFormat();

        // Duplicate child directory offset in the same parent node must be rejected before queueing.
        using (var dupTree = new MemoryStream())
        {
            // Root node size = 32 + 2 * 16 = 64 bytes; both entries point to child at offset 64.
            WriteDirNode(dupTree, 1, [(2, 64), (3, 64)], []);
            WriteDirNode(dupTree, 2, [], []);
            byte[] treeBytes = dupTree.ToArray();
            using var ms = new MemoryStream();
            ms.Write(Cm3d2Magic);
            ms.Write(U32(1000));
            ms.Write(U32(4));
            ms.Write(U32(2));
            ms.Write(I64(0));
            ms.Write(U32(0));
            ms.Write(I64(treeBytes.Length));
            ms.Write(treeBytes);
            using var src = new MemoryBinarySource(ms.ToArray());
            Assert.False((await format.OpenAsync("dup.arc", src, Default)).IsSuccess);
        }

        // Queue limit enforcement on 100 distinct empty subdirectories when MaxEntryCount=2 (maxDirs = 68).
        using (var manyTree = new MemoryStream())
        {
            int childCount = 100;
            int rootSize = 32 + childCount * 16;
            var subs = new List<(ulong Hash, long RelOffset)>(childCount);
            for (int i = 0; i < childCount; i++)
                subs.Add(((ulong)(10 + i), rootSize + i * 32));
            WriteDirNode(manyTree, 1, subs, []);
            for (int i = 0; i < childCount; i++)
                WriteDirNode(manyTree, (ulong)(10 + i), [], []);
            byte[] treeBytes = manyTree.ToArray();
            using var ms = new MemoryStream();
            ms.Write(Cm3d2Magic);
            ms.Write(U32(1000));
            ms.Write(U32(4));
            ms.Write(U32(2));
            ms.Write(I64(0));
            ms.Write(U32(0));
            ms.Write(I64(treeBytes.Length));
            ms.Write(treeBytes);
            using var src = new MemoryBinarySource(ms.ToArray());
            var tightDirs = new OperationContext { Limits = new() { MaxEntryCount = 2 } };
            var res = await format.OpenAsync("manydirs.arc", src, tightDirs);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
        }

        // Expanded metadata budget enforcement.
        using (var metaTree = new MemoryStream())
        {
            byte[] payload = [1, 2, 3, 4];
            byte[] entryHdr = [.. U64(0), .. U32((uint)payload.Length), .. U32((uint)payload.Length), .. payload];
            long dirRelOff = entryHdr.Length;
            WriteDirNode(metaTree, 1, [(2, 48)], []);
            WriteDirNode(metaTree, 2, [], [(3, 0), (4, 0), (5, 0)]);
            byte[] treeBytes = metaTree.ToArray();
            byte[] names = BuildCm3d2NameTable(
            [
                (1, "root"),
                (2, new string('d', 150)),
                (3, "a.bin"),
                (4, "b.bin"),
                (5, "c.bin")
            ], compressed: false);
            using var ms = new MemoryStream();
            ms.Write(Cm3d2Magic);
            ms.Write(U32(1000));
            ms.Write(U32(4));
            ms.Write(U32(2));
            ms.Write(I64(dirRelOff));
            ms.Write(entryHdr);
            ms.Write(U32(0));
            ms.Write(I64(treeBytes.Length));
            ms.Write(treeBytes);
            ms.Write(U32(3));
            ms.Write(I64(names.Length));
            ms.Write(names);
            using var src = new MemoryBinarySource(ms.ToArray());
            var tightMeta = new OperationContext { Limits = new() { MaxMetadataBytes = 1024 } };
            var res = await format.OpenAsync("meta.arc", src, tightMeta);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
        }
    }

    [Fact]
    public async Task Gx4PackageCachesSharedRefsEnforcesMetadataBudgetAndQuarantinesUnsafePaths()
    {
        var format = new Gx4PackageArchiveFormat();
        string longName = new('g', 200);
        var sharedEntries = Enumerable.Range(0, 10).Select(_ => (longName, new byte[] { 1 })).ToArray();
        byte[] sharedArchive = BuildGx4Package("GX4Lib", "GX4.PackageFile", sharedEntries, deduplicateAllNames: true);

        using (var src = new MemoryBinarySource(sharedArchive))
        {
            var tightMeta = new OperationContext { Limits = new() { MaxMetadataBytes = 2048 } };
            var fail = await format.OpenAsync("shared.dat", src, tightMeta);
            Assert.False(fail.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, fail.Error!.Code);

            var allowMeta = new OperationContext { Limits = new() { MaxMetadataBytes = 8192 } };
            var ok = await format.OpenAsync("shared.dat", src, allowMeta);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            await using var session = ok.Value;
            var entries = await ReadAllEntries(session, allowMeta);
            Assert.Equal(10, entries.Count);
            Assert.Same(entries[1].OriginalName, entries[9].OriginalName);
        }

        byte[] mixedArchive = BuildGx4Package("GX4Lib", "GX4.PackageFile",
        [
            ("safe/voice_01.ogg", [1, 2]),
            ("../escape.bin", [3, 4]),
            ("dir\\..\\escape2.bin", [5, 6]),
            ("/etc/passwd", [7, 8]),
            ("C:\\Windows\\win.ini", [9, 10]),
            ("file.txt:ads", [11, 12]),
            ("..ok.txt", [13, 14])
        ]);

        using (var src = new MemoryBinarySource(mixedArchive))
        {
            var ok = await format.OpenAsync("mixed.dat", src, Default);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            await using var session = ok.Value;
            var entries = await ReadAllEntries(session, Default);
            Assert.Equal(7, entries.Count);

            Assert.Equal(ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess, entries[0].Capabilities);
            Assert.Equal(ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess, entries[6].Capabilities);

            for (int i = 1; i <= 5; i++)
            {
                Assert.Equal(ArchiveEntryCapabilities.None, entries[i].Capabilities);
                Assert.True(entries[i].Metadata?.ContainsKey("unavailableReason") == true);
                var denied = await session.OpenEntrySourceAsync(entries[i].Id, Default);
                Assert.False(denied.IsSuccess);
                Assert.Equal(DiagnosticCode.UnsupportedVariant, denied.Error!.Code);
            }

            var safeRead = await session.OpenEntrySourceAsync(entries[0].Id, Default);
            Assert.True(safeRead.IsSuccess);
            using (safeRead.Value)
                Assert.Equal(new byte[] { 1, 2 }, safeRead.Value.ReadBytesAt(0, 2));
        }
    }
}
