using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class ExtraWave4ArchivesTests
{
    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(
        932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    private sealed class CountingBinarySource(byte[] data) : IBinarySource
    {
        public long TotalBytesRead { get; private set; }
        public long Length => data.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            if (offset < 0 || offset >= data.Length || destination.IsEmpty)
                return 0;
            int count = (int)Math.Min(destination.Length, data.Length - offset);
            data.AsSpan((int)offset, count).CopyTo(destination);
            TotalBytesRead += count;
            return count;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long length)
            => new MemoryBinarySource(data.AsMemory((int)offset, (int)length));

        public Stream OpenRead() => new BinarySourceReadStream(this);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MapCompanionResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
    {
        private readonly Dictionary<string, byte[]> _map = new(files, StringComparer.OrdinalIgnoreCase);

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            if (_map.TryGetValue(Path.GetFileName(referencePath), out var bytes))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(bytes)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Missing {referencePath}"));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(_map.Keys.ToArray());
    }

    private sealed class TrackingCompanionResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
    {
        private readonly Dictionary<string, CountingBinarySource> _sources = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, byte[]> _raw = new(files, StringComparer.OrdinalIgnoreCase);

        public long GetBytesRead(string fileName)
            => _sources.TryGetValue(fileName, out var src) ? src.TotalBytesRead : 0;

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            string key = Path.GetFileName(referencePath);
            if (_raw.TryGetValue(key, out var bytes))
            {
                var src = new CountingBinarySource(bytes);
                _sources[key] = src;
                return ValueTask.FromResult(Result<IBinarySource>.Ok(src));
            }
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Missing {referencePath}"));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(_raw.Keys.ToArray());
    }

    private static byte[] CompressZlib(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            z.Write(data);
        return ms.ToArray();
    }

    private static void DecryptOrEncryptWithName(byte[] data, byte[] name)
    {
        if (name.Length <= 1) return;
        int blockLength = data.Length / name.Length;
        int n = 0;
        for (int i = 0; i < name.Length - 1; i++)
            for (int j = 0; j < blockLength; j++)
                data[n++] ^= name[i];
    }

    private static void XorDwords(byte[] data, uint key)
    {
        for (int i = 0; i + 4 <= data.Length; i += 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i), v);
        }
    }

    private static (byte[] Idx, byte[] Dat) BuildNcFileMap(
        ulong schemeHash,
        IReadOnlyList<string> paths,
        bool sortByHash,
        int extraDatPaddingBytes = 0)
    {
        var dat = new List<byte>();
        var entries = new List<(ulong Hash, uint Off, uint Len)>();
        foreach (string p in paths)
        {
            byte[] raw = Sjis.GetBytes(p);
            uint off = (uint)dat.Count;
            dat.AddRange(raw);
            entries.Add((MiraiAcvArchiveFormat.ComputeCrc64(raw), off, (uint)raw.Length));
        }
        if (extraDatPaddingBytes > 0)
            dat.AddRange(new byte[extraDatPaddingBytes]);

        if (sortByHash)
            entries.Sort((a, b) => a.Hash.CompareTo(b.Hash));
        else if (entries.Count >= 2)
            (entries[0], entries[^1]) = (entries[^1], entries[0]);

        byte[] idx = new byte[16 + 16 + entries.Count * 16];
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0), 1u);
        BinaryPrimitives.WriteUInt64LittleEndian(idx.AsSpan(16), schemeHash);
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(24), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(28), (uint)entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            int o = 32 + i * 16;
            BinaryPrimitives.WriteUInt64LittleEndian(idx.AsSpan(o), entries[i].Hash);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(o + 8), entries[i].Off);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(o + 12), entries[i].Len);
        }
        return (idx, [.. dat]);
    }

    private static byte[] BuildNonColorArchive(
        bool isAcv1,
        ulong masterKey,
        params (string Path, byte Flags, byte[] Plain)[] items)
    {
        uint sigKey = isAcv1 ? 0x8B6A4E5Fu : 0x26ACA46Eu;
        int headerSize = isAcv1 ? 8 : 4;
        uint offXor = isAcv1 ? 0x8B6A4E5Fu : 0u;
        int tableEnd = headerSize + items.Length * 21;

        var buf = new List<byte>();
        if (isAcv1)
            buf.AddRange("ACV1"u8.ToArray());
        buf.AddRange(BitConverter.GetBytes((uint)items.Length ^ sigKey));

        var payload = new List<byte>();
        for (int i = 0; i < items.Length; i++)
        {
            var (path, flags, plain) = items[i];
            byte[] nb = Sjis.GetBytes(path);
            ulong hash = MiraiAcvArchiveFormat.ComputeCrc64(nb);
            uint fileOff = (uint)(tableEnd + payload.Count);

            if ((flags & 2) != 0)
            {
                byte[] packed = CompressZlib(plain);
                if (flags == 6 || masterKey != 0)
                    XorDwords(packed, masterKey != 0 ? unchecked((uint)(hash ^ masterKey)) : (uint)hash);
                buf.AddRange(BitConverter.GetBytes(hash));
                buf.Add((byte)(flags ^ (byte)hash));
                buf.AddRange(BitConverter.GetBytes(fileOff ^ offXor ^ (uint)hash));
                buf.AddRange(BitConverter.GetBytes((uint)packed.Length ^ (uint)hash));
                buf.AddRange(BitConverter.GetBytes((uint)plain.Length ^ (uint)hash));
                payload.AddRange(packed);
            }
            else
            {
                byte[] enc = (byte[])plain.Clone();
                if (flags != 0)
                    DecryptOrEncryptWithName(enc, nb);
                uint encOff = fileOff ^ offXor ^ nb[nb.Length >> 1] ^ (uint)hash;
                uint encSz = (uint)enc.Length ^ nb[nb.Length >> 2] ^ (uint)hash;
                uint encUnp = (uint)plain.Length ^ nb[nb.Length >> 3] ^ (uint)hash;
                buf.AddRange(BitConverter.GetBytes(hash));
                buf.Add((byte)(flags ^ (byte)hash));
                buf.AddRange(BitConverter.GetBytes(encOff));
                buf.AddRange(BitConverter.GetBytes(encSz));
                buf.AddRange(BitConverter.GetBytes(encUnp));
                payload.AddRange(enc);
            }
        }
        buf.AddRange(payload);
        return [.. buf];
    }

    private static async Task<Dictionary<string, byte[]>> ExtractAllAsync(IArchiveSession session, OperationContext ctx)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await foreach (var entry in session.EnumerateEntriesAsync(ctx))
        {
            var opened = await session.OpenEntrySourceAsync(entry.Id, ctx);
            Assert.True(opened.IsSuccess, $"Entry '{entry.NormalizedPath}' failed: {opened.Error?.Message}");
            using var src = opened.Value;
            map[entry.NormalizedPath] = src.ReadBytesAt(0, checked((int)src.Length));
        }
        return map;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NonColorDat_RoundTripWithNcFileMapAndKeyAutoDetection(bool sortMap)
    {
        const ulong loveMasterKey = 0x34D590F25B24338Eul;
        byte[] raw0 = [0x54, 0x4C, 0x47, 0x36, 0x2E, 0x30, 0x00, 0x72, 0x61, 0x77, 0x1A, 0x03, 0x01, 0x02, 0x03, 0x04];
        byte[] raw1 = "plain raw payload"u8.ToArray();
        byte[] script = "gosub *start\nend\n"u8.ToArray();
        byte[] arc = BuildNonColorArchive(
            isAcv1: false,
            masterKey: loveMasterKey,
            ("bg/bg_001.tlg", 1, raw0),
            ("sys/raw.bin", 0, raw1),
            ("script/main.scr", 2, script));

        var (idx, dat) = BuildNcFileMap(
            loveMasterKey,
            ["bg/bg_001.tlg", "sys/raw.bin", "script/main.scr", "unused/padding.png"],
            sortByHash: sortMap,
            extraDatPaddingBytes: 4096);
        var resolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>
        {
            ["NCFileMap.idx"] = idx,
            ["NCFileMap.dat"] = dat
        });
        var ctx = new OperationContext { CompanionResolver = resolver };

        var format = new NonColorDatArchiveFormat();
        using var src = new MemoryBinarySource(arc);
        Assert.True(format.Probe("arc0.dat", src, ctx.Limits).IsMatch);
        Assert.False(format.Probe("arc0.dat", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);

        var open = await format.OpenAsync("arc0.dat", src, ctx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var extracted = await ExtractAllAsync(session, ctx);
        Assert.Equal(3, extracted.Count);
        Assert.Equal(raw0, extracted["bg/bg_001.tlg"]);
        Assert.Equal(raw1, extracted["sys/raw.bin"]);
        Assert.Equal(script, extracted["script/main.scr"]);
        // Verify NCFileMap.dat was read by targeted spans rather than loading the entire padding tail.
        Assert.True(resolver.GetBytesRead("NCFileMap.dat") < 200);
    }

    [Fact]
    public async Task MiraiAcv_UnpackedOnlyResolvesViaNcFileMapAndReturnsKeyRequiredWithoutIt()
    {
        const ulong gfMasterKey = 0x7924F4A09D0BE0FAul;
        byte[] voice = "OggS\x00\x02synthetic_voice_bytes!"u8.ToArray();
        byte[] movie = "RIFF\x10\x00\x00\x00AVI synthetic"u8.ToArray();
        byte[] arc = BuildNonColorArchive(
            isAcv1: true,
            masterKey: gfMasterKey,
            ("vo/001/S001.ogg", 1, voice),
            ("an/op.avi", 0, movie));

        var format = new MiraiAcvArchiveFormat();
        using (var srcNoMap = new MemoryBinarySource(arc))
        {
            var missing = await format.OpenAsync("arc1.dat", srcNoMap, OperationContext.Default);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, missing.Error?.Code);
        }

        // Unsorted map AND sorted map with extra dummy entries to exercise binary search path.
        var paths = new List<string> { "vo/001/S001.ogg", "an/op.avi" };
        for (int i = 0; i < 40; i++)
            paths.Add($"pad/item_{i:D3}.bin");
        var (idx, dat) = BuildNcFileMap(gfMasterKey, paths, sortByHash: true, extraDatPaddingBytes: 4096);
        var resolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>
        {
            ["NCFileMap.idx"] = idx,
            ["NCFileMap.dat"] = dat
        });
        var ctx = new OperationContext { CompanionResolver = resolver };
        using var src = new MemoryBinarySource(arc);
        var open = await format.OpenAsync("arc1.dat", src, ctx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var extracted = await ExtractAllAsync(session, ctx);
        Assert.Equal(2, extracted.Count);
        Assert.Equal(voice, extracted["vo/001/S001.ogg"]);
        Assert.Equal(movie, extracted["an/op.avi"]);
        Assert.True(resolver.GetBytesRead("NCFileMap.idx") < idx.Length);
        Assert.True(resolver.GetBytesRead("NCFileMap.dat") < 200);
    }

    [Fact]
    public async Task NonColorDat_UsesEmbeddedNcFileMapWithoutCompanionFiles()
    {
        byte[] plain = "TLG6.0 synthetic preview payload"u8.ToArray();
        byte[] arc = BuildNonColorArchive(
            isAcv1: false,
            masterKey: 0,
            ("bg/BG_001_00_0.tlg", 1, plain));

        var format = new NonColorDatArchiveFormat();
        using var source = new MemoryBinarySource(arc);
        var open = await format.OpenAsync("arc0.dat", source, OperationContext.Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var extracted = await ExtractAllAsync(session, OperationContext.Default);
        Assert.Single(extracted);
        Assert.Equal(plain, extracted["bg/BG_001_00_0.tlg"]);
    }

    [Fact]
    public async Task NonColorDat_RejectsFalsePositivesUnsafeFileListAndMemoryBudget()
    {
        var format = new NonColorDatArchiveFormat();
        foreach (byte[] noise in new byte[][]
        {
            "ACV1\x01\x02\x03\x04\x05\x06\x07\x08\x09\x0a\x0b\x0c\x0d\x0e\x0f\x10\x11\x12\x13\x14\x15\x16\x17\x18\x19"u8.ToArray(),
            "Inno Setup Uninstall Log (b)\0\0\0\0"u8.ToArray(),
            "This is save data padding bytes!"u8.ToArray(),
            new byte[64]
        })
        {
            using var s = new MemoryBinarySource(noise);
            Assert.False(format.Probe("random.dat", s, OperationContext.Default.Limits).IsMatch);
        }

        // Unsafe path via noncolor_filelist must be rejected.
        byte[] arc = BuildNonColorArchive(false, 0x1122334455667788ul, ("../evil.txt", 1, "bad"u8.ToArray()));
        var badKeys = new DictionaryKeyMaterialProvider();
        badKeys.Set("noncolor_filelist", "../evil.txt");
        using (var s = new MemoryBinarySource(arc))
        {
            var res = await format.OpenAsync("arc0.dat", s, new OperationContext { Keys = badKeys });
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // Combined packed + unpacked memory budget enforcement.
        byte[] plain = Encoding.ASCII.GetBytes(new string('A', 200));
        byte[] packedArc = BuildNonColorArchive(false, 0x1122334455667788ul, ("s.txt", 2, plain));
        var keys = new DictionaryKeyMaterialProvider();
        keys.Set("noncolor_key", "1122334455667788");
        using (var s = new MemoryBinarySource(packedArc))
        {
            await using var session = (await format.OpenAsync("script.dat", s, new OperationContext { Keys = keys })).Value;
            var tight = new OperationContext
            {
                Keys = keys,
                Limits = ResourceLimits.Default with { MaxMemoryCacheBytes = plain.Length }
            };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(0), tight)).Error?.Code);
        }
    }

    [Fact]
    public async Task NonColorDat_M7_RejectsZlibLengthMismatchAgainstDeclaredUnpacked()
    {
        const ulong key = 0x1122334455667788ul;
        byte[] plain = Encoding.ASCII.GetBytes(new string('B', 120));
        byte[] arc = BuildNonColorArchive(false, key, ("s.txt", 2, plain));
        byte[] nb = Sjis.GetBytes("s.txt");
        ulong hash = MiraiAcvArchiveFormat.ComputeCrc64(nb);
        // Header (4) + record: hash (8) + flags (1) + offset (4) + size (4) + unpacked (4) => unpacked at 4 + 17 = 21.
        uint tamperedUnpacked = (uint)(plain.Length + 16) ^ (uint)hash;
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(21), tamperedUnpacked);

        var keys = new DictionaryKeyMaterialProvider();
        keys.Set("noncolor_key", "1122334455667788");
        var ctx = new OperationContext { Keys = keys };
        var format = new NonColorDatArchiveFormat();
        using var s = new MemoryBinarySource(arc);
        await using var session = (await format.OpenAsync("script.dat", s, ctx)).Value;
        var res = await session.OpenEntrySourceAsync(new(0), ctx);
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
    }

    [Fact]
    public async Task NonColorDat_BuiltInVfbSchemeAllowsSmallerInflatedPayload()
    {
        const ulong vfbMasterKey = 0xB3D137F6AF4F353Cul;
        byte[] plain = Encoding.ASCII.GetBytes("gosub *start\nend\n" + new string('x', 100));
        byte[] arc = BuildNonColorArchive(isAcv1: false, masterKey: vfbMasterKey, ("s.txt", 2, plain));
        byte[] nb = Sjis.GetBytes("s.txt");
        ulong hash = MiraiAcvArchiveFormat.ComputeCrc64(nb);
        uint tamperedUnpacked = (uint)(plain.Length + 16) ^ (uint)hash;
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(21), tamperedUnpacked);

        var format = new NonColorDatArchiveFormat();
        using var s = new MemoryBinarySource(arc);
        await using var session = (await format.OpenAsync("script.dat", s, OperationContext.Default)).Value;
        var res = await session.OpenEntrySourceAsync(new(0), OperationContext.Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        await using var decoded = res.Value;
        Assert.Equal(plain, decoded.ReadBytesAt(0, plain.Length));
    }

    private static byte[] BuildLib0Dir(params (string Name, byte[] Content)[] entries)
    {
        int headerEnd = 16 + entries.Length * 48;
        var buf = new List<byte>(headerEnd);
        buf.AddRange([0x4C, 0x49, 0x42, 0x00]);
        buf.AddRange(BitConverter.GetBytes(0x00010000u));
        buf.AddRange(BitConverter.GetBytes((uint)entries.Length));
        buf.AddRange(BitConverter.GetBytes(0x77DF6103u));

        var payload = new List<byte>();
        foreach (var (name, content) in entries)
        {
            byte[] nm = new byte[36];
            byte[] raw = Sjis.GetBytes(name);
            raw.CopyTo(nm, 0);
            buf.AddRange(nm);
            buf.AddRange(BitConverter.GetBytes((uint)content.Length));
            buf.AddRange(BitConverter.GetBytes((uint)(headerEnd + payload.Count)));
            buf.AddRange(BitConverter.GetBytes(0u));
            payload.AddRange(content);
        }
        buf.AddRange(payload);
        return [.. buf];
    }

    [Fact]
    public async Task MalieLib0_TraversesNestedDirectoriesAndRejectsUnsafeAndLibp()
    {
        byte[] leafA = "OggS_track"u8.ToArray();
        byte[] leafB = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        byte[] emptyFile = [];
        byte[] subDir = BuildLib0Dir(("deep.png", leafB), ("empty.txt", emptyFile));
        byte[] root = BuildLib0Dir(("bgm.ogg", leafA), ("chara", subDir));

        var format = new MalieLib0ArchiveFormat();
        using (var src = new CountingBinarySource(root))
        {
            Assert.False(format.Probe("data.lib", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 1);
            Assert.True(format.Probe("data.lib", src, OperationContext.Default.Limits).IsMatch);
        }

        // Must NOT match LIBP!
        byte[] libp = [.. "LIBP"u8, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, .. new byte[48]];
        using (var libpSrc = new MemoryBinarySource(libp))
            Assert.False(format.Probe("data.lib", libpSrc, OperationContext.Default.Limits).IsMatch);

        using (var src = new MemoryBinarySource(root))
        {
            var open = await format.OpenAsync("data.lib", src, OperationContext.Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var extracted = await ExtractAllAsync(session, OperationContext.Default);
            Assert.Equal(3, extracted.Count);
            Assert.Equal(leafA, extracted["bgm.ogg"]);
            Assert.Equal(leafB, extracted["chara/deep.png"]);
            Assert.Empty(extracted["chara/empty.txt"]);
        }

        // Reject unsafe ".." entry name.
        byte[] evil = BuildLib0Dir(("..", [1, 2, 3]));
        using (var evilSrc = new MemoryBinarySource(evil))
        {
            var res = await format.OpenAsync("evil.lib", evilSrc, OperationContext.Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // CancellationToken respected.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using (var src = new MemoryBinarySource(root))
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await format.OpenAsync("data.lib", src, new OperationContext { CancellationToken = cts.Token }));

        // L3: ResourceLimits.MaxNestingDepth respected.
        byte[] depth2 = BuildLib0Dir(("sub1", BuildLib0Dir(("sub2", BuildLib0Dir(("leaf.bin", leafA))))));
        using (var dSrc = new MemoryBinarySource(depth2))
        {
            var shallow = new OperationContext { Limits = ResourceLimits.Default with { MaxNestingDepth = 1 } };
            var res = await format.OpenAsync("deep.lib", dSrc, shallow);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);

            var ok = new OperationContext { Limits = ResourceLimits.Default with { MaxNestingDepth = 2 } };
            var okRes = await format.OpenAsync("deep.lib", dSrc, ok);
            Assert.True(okRes.IsSuccess, okRes.Error?.Message);
            await using var ds = okRes.Value;
            var extracted = await ExtractAllAsync(ds, ok);
            Assert.Equal(leafA, extracted["sub1/sub2/leaf.bin"]);
        }
    }

    [Fact]
    public async Task AliceSoftOldDat_ParsesSectorTableAndRejectsTextOrUnalignedFiles()
    {
        // Build minimal 3-sector-data (header=1 sector -> w0=2, entry0=1 sector, entry1=2 sectors, sentinel=5 -> total 1024B).
        byte[] dat = new byte[1024];
        BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(0), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(4), 0); // empty slot skipped
        BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(6), 5); // sentinel EOF = (5-1)*256 = 1024
        Array.Fill<byte>(dat, 0x11, 256, 256);
        Array.Fill<byte>(dat, 0x22, 512, 512);

        var format = new AliceSoftOldDatArchiveFormat();
        using (var src = new CountingBinarySource(dat))
        {
            Assert.False(format.Probe("ADISK.dat", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 1);
            Assert.True(format.Probe("ADISK.dat", src, OperationContext.Default.Limits).IsMatch);
        }

        // Reject ASLEEP save text and non-256-aligned files and random headers.
        byte[] asleep = new byte[1024];
        "This is save data"u8.CopyTo(asleep);
        using (var s = new MemoryBinarySource(asleep))
            Assert.False(format.Probe("ASLEEP_A.DAT", s, OperationContext.Default.Limits).IsMatch);
        using (var s = new MemoryBinarySource(new byte[1000]))
            Assert.False(format.Probe("GAIJI.DAT", s, OperationContext.Default.Limits).IsMatch);

        using (var src = new MemoryBinarySource(dat))
        {
            var open = await format.OpenAsync("ADISK.dat", src, OperationContext.Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var extracted = await ExtractAllAsync(session, OperationContext.Default);
            Assert.Equal(2, extracted.Count);
            Assert.Equal(256, extracted["0000.bin"].Length);
            Assert.All(extracted["0000.bin"], b => Assert.Equal(0x11, b));
            Assert.Equal(512, extracted["0001.bin"].Length);
            Assert.All(extracted["0001.bin"], b => Assert.Equal(0x22, b));
        }
    }

    private static byte[] EncodeLpLzssLiteralOnly(byte[] data)
    {
        var outBytes = new List<byte>();
        for (int i = 0; i < data.Length; i += 8)
        {
            int count = Math.Min(8, data.Length - i);
            byte flag = (byte)((1 << count) - 1);
            outBytes.Add(flag);
            for (int j = 0; j < count; j++)
                outBytes.Add(data[i + j]);
        }
        return [.. outBytes];
    }

    private static byte[] BuildLittlePrincessArc(uint version, params (string Name, byte[] Plain, byte[] Packed)[] entries)
    {
        var buf = new List<byte>();
        buf.AddRange(BitConverter.GetBytes((uint)entries.Length));
        buf.AddRange(BitConverter.GetBytes(version));
        uint dataStart = (uint)(8 + entries.Length * 44);
        var payload = new List<byte>();
        foreach (var (name, plain, packed) in entries)
        {
            byte[] rec = new byte[44];
            Sjis.GetBytes(name).CopyTo(rec, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(32), (uint)plain.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(36), (uint)packed.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(40), dataStart + (uint)payload.Count);
            for (int j = 0; j < 44; j++)
                buf.Add(unchecked((byte)(rec[j] + ((j & 1) == 0 ? 0xB2 : 0xB0))));
            payload.AddRange(packed);
        }
        buf.AddRange(payload);
        return [.. buf];
    }

    [Fact]
    public async Task LittlePrincessArc_RoundTripsV0V1ExpandedAndRejectsBadStreamsAndPaths()
    {
        byte[] raw = "01.txt raw payload"u8.ToArray();
        byte[] v0 = BuildLittlePrincessArc(0, ("01.txt", raw, raw));

        // Notice literal-only encoding produces packed > unpacked (like gra2.arc PNG entries).
        byte[] pngLike = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
        byte[] packedBigger = EncodeLpLzssLiteralOnly(pngLike);
        Assert.True(packedBigger.Length > pngLike.Length);
        byte[] v1 = BuildLittlePrincessArc(1, ("chi.png", pngLike, packedBigger));

        var format = new LittlePrincessArcArchiveFormat();
        using (var s0 = new CountingBinarySource(v0))
        {
            Assert.False(format.Probe("msg.arc", s0, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(s0.TotalBytesRead <= 1);
            var open = await format.OpenAsync("msg.arc", s0, OperationContext.Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var extracted = await ExtractAllAsync(session, OperationContext.Default);
            Assert.Equal(raw, extracted["01.txt"]);
        }

        using (var s1 = new MemoryBinarySource(v1))
        {
            var open = await format.OpenAsync("gra2.arc", s1, OperationContext.Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var extracted = await ExtractAllAsync(session, OperationContext.Default);
            Assert.Equal(pngLike, extracted["chi.png"]);

            // Combined packed + unpacked memory budget must reject tight limits.
            var tight = new OperationContext { Limits = ResourceLimits.Default with { MaxMemoryCacheBytes = pngLike.Length } };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(0), tight)).Error?.Code);
        }

        // Truncated LZSS stream must fail rather than zero-filling output.
        byte[] trunc = BuildLittlePrincessArc(1, ("bad.png", pngLike, packedBigger[..^1]));
        using (var st = new MemoryBinarySource(trunc))
        {
            await using var session = (await format.OpenAsync("gra2.arc", st, OperationContext.Default)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), OperationContext.Default)).Error?.Code);
        }

        // Unsafe path rejected.
        byte[] unsafeArc = BuildLittlePrincessArc(0, ("../evil.txt", raw, raw));
        using (var su = new MemoryBinarySource(unsafeArc))
            Assert.False(format.Probe("msg.arc", su, OperationContext.Default.Limits).IsMatch);
    }

    [Fact]
    public async Task MarronLump_OpensFromCpnAndDatAndRejectsUnsafePaths()
    {
        byte[] fileA = [0x0D, 0x0A, 0x0D, 0x0A, 0x2F, 0x2F, 0x81, 0x40, 0x74, 0x65, 0x73, 0x74];
        byte[] fileB = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        byte[] dat = [.. fileA, .. fileB];
        for (int i = 0; i < dat.Length; i++) dat[i] ^= 0x61;

        string idxText = $"\0@Lump.dat#./a.txt$0*{fileA.Length}+#./img/b.png${fileA.Length}*{fileB.Length}+";
        byte[] cpn = Sjis.GetBytes(idxText);
        for (int i = 0; i < cpn.Length; i++) cpn[i] ^= 0x61;

        var resolver = new MapCompanionResolver(new Dictionary<string, byte[]>
        {
            ["Lump.dat"] = dat,
            ["Lump.cpn"] = cpn
        });
        var ctx = new OperationContext { CompanionResolver = resolver };
        var format = new MarronLumpArchiveFormat();

        using (var s = new MemoryBinarySource(cpn))
        {
            Assert.False(format.Probe("Lump.cpn", s, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(format.Probe("Lump.cpn", s, ctx.Limits).IsMatch);
            var open = await format.OpenAsync("Lump.cpn", s, ctx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var extracted = await ExtractAllAsync(session, ctx);
            Assert.Equal(2, extracted.Count);
            Assert.Equal(fileA, extracted["a.txt"]);
            Assert.Equal(fileB, extracted["img/b.png"]);
        }

        using (var s = new MemoryBinarySource(dat))
        {
            Assert.True(format.Probe("Lump.dat", s, ctx.Limits).IsMatch);
            Assert.False(format.Probe("other.dat", s, ctx.Limits).IsMatch);
            var open = await format.OpenAsync("Lump.dat", s, ctx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var extracted = await ExtractAllAsync(session, ctx);
            Assert.Equal(fileB, extracted["img/b.png"]);
        }

        // Reject unsafe entry path inside Lump.cpn.
        byte[] badCpn = Sjis.GetBytes("\0@Lump.dat#./../escape.txt$0*4+");
        for (int i = 0; i < badCpn.Length; i++) badCpn[i] ^= 0x61;
        using (var s = new MemoryBinarySource(badCpn))
        {
            var res = await format.OpenAsync("Lump.cpn", s, ctx);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // H4: Delimiter-heavy CPN enforces MaxEntryCount and MaxMetadataBytes incrementally.
        string manyEntriesText = "\0@Lump.dat#" + new string('#', 200) + string.Concat(Enumerable.Repeat("a.txt$0*4+#", 10));
        byte[] manyEntriesCpn = Sjis.GetBytes(manyEntriesText);
        for (int i = 0; i < manyEntriesCpn.Length; i++) manyEntriesCpn[i] ^= 0x61;
        using (var s = new MemoryBinarySource(manyEntriesCpn))
        {
            var limitCount = new OperationContext
            {
                CompanionResolver = resolver,
                Limits = ResourceLimits.Default with { MaxEntryCount = 5 }
            };
            var resCount = await format.OpenAsync("Lump.cpn", s, limitCount);
            Assert.False(resCount.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, resCount.Error?.Code);

            var limitMeta = new OperationContext
            {
                CompanionResolver = resolver,
                Limits = ResourceLimits.Default with { MaxMetadataBytes = 40 }
            };
            var resMeta = await format.OpenAsync("Lump.cpn", s, limitMeta);
            Assert.False(resMeta.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, resMeta.Error?.Code);
        }
    }
}
