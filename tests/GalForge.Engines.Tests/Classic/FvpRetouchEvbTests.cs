using System.Buffers.Binary;
using System.IO.Compression;

namespace GalForge.Engines.Tests.Classic;

public sealed class FvpRetouchEvbTests
{
    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;

    #region FVP BIN

    private static byte[] BuildFvpBin((string Name, byte[] Data)[] entries, int firstNamePad = 0)
    {
        var names = new List<byte>();
        if (firstNamePad > 0)
        {
            names.AddRange(new byte[firstNamePad]);
        }

        var nameOffsets = new int[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            nameOffsets[i] = names.Count;
            names.AddRange(Sjis.GetBytes(entries[i].Name));
            names.Add(0);
        }

        int dataStart = 8 + entries.Length * 12 + names.Count;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(entries.Length);
        bw.Write(names.Count);

        int offset = dataStart;
        for (int i = 0; i < entries.Length; i++)
        {
            bw.Write(nameOffsets[i]);
            bw.Write(offset);
            bw.Write(entries[i].Data.Length);
            offset += entries[i].Data.Length;
        }

        bw.Write(names.ToArray());
        foreach (var (_, data) in entries)
        {
            bw.Write(data);
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task FvpBin_MatchesAndExtractsEntriesIncludingNonZeroFirstNameOffset()
    {
        var format = new FvpBinArchiveFormat();
        byte[] payloadA = "OggS-alpha-test"u8.ToArray();
        byte[] payloadB = [1, 2, 3, 4, 5];
        byte[] archive = BuildFvpBin([("CHR_つかさ_喜", payloadA), ("se_001", payloadB)], firstNamePad: 16);

        using var source = new MemoryBinarySource(archive);
        Assert.True(format.Probe("graph_bs.bin", source, Default.Limits).IsMatch);
        Assert.False(format.Probe("graph_bs.dat", source, Default.Limits).IsMatch);

        var open = await format.OpenAsync("graph_bs.bin", source, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        var list = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default))
        {
            list.Add(entry);
        }

        Assert.Equal(2, list.Count);
        Assert.Equal("CHR_つかさ_喜", list[0].OriginalName);
        Assert.Equal("se_001", list[1].OriginalName);

        var s0 = await session.OpenEntrySourceAsync(list[0].Id, Default);
        Assert.True(s0.IsSuccess);
        using var entry0 = s0.Value;
        Assert.Equal(payloadA, entry0.ReadBytesAt(0, (int)entry0.Length));

        var s1 = await session.OpenEntrySourceAsync(list[1].Id, Default);
        Assert.True(s1.IsSuccess);
        using var entry1 = s1.Value;
        Assert.Equal(payloadB, entry1.ReadBytesAt(0, (int)entry1.Length));
    }

    [Fact]
    public void FvpBin_RejectsRandomDataAndInvalidOffsetsAndTruncation()
    {
        var format = new FvpBinArchiveFormat();
        byte[] random = new byte[128];
        new Random(42).NextBytes(random);
        using var randomSrc = new MemoryBinarySource(random);
        Assert.False(format.Probe("save.bin", randomSrc, Default.Limits).IsMatch);

        byte[] valid = BuildFvpBin([("abc", [1, 2, 3])]);
        // Corrupt first entry offset so it no longer equals dataStart.
        byte[] badOffset = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badOffset.AsSpan(12, 4), BinaryPrimitives.ReadUInt32LittleEndian(badOffset.AsSpan(12, 4)) + 4);
        using var badOffsetSrc = new MemoryBinarySource(badOffset);
        Assert.False(format.Probe("test.bin", badOffsetSrc, Default.Limits).IsMatch);

        // Truncate payload.
        using var truncSrc = new MemoryBinarySource(valid.AsMemory(0, valid.Length - 1));
        Assert.False(format.Probe("test.bin", truncSrc, Default.Limits).IsMatch);
    }

    #endregion

    #region FVP HZC/NVSG

    private static byte[] CompressZlib(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            z.Write(data);
        }

        return ms.ToArray();
    }

    private static byte[] BuildHzcNvsg(
        ushort type,
        ushort width,
        ushort height,
        short ox,
        short oy,
        uint frameCount,
        byte[] rawPixels,
        int padding = 0)
    {
        byte[] inflatePayload = padding == 0 ? rawPixels : [.. rawPixels, .. new byte[padding]];
        byte[] packed = CompressZlib(inflatePayload);
        byte[] buf = new byte[12 + 32 + packed.Length];
        "hzc1"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)inflatePayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), 32);
        "NVSG"u8.CopyTo(buf.AsSpan(12));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16), 0x0100);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18), type);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(20), width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(22), height);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(24), ox);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(26), oy);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32), frameCount);
        packed.CopyTo(buf.AsSpan(44));
        return buf;
    }

    [Fact]
    public async Task FvpHzc_MatchesExtensionlessAndDecodesAllTypes()
    {
        var decoder = new FvpHzcImageDecoder();

        // Type 0: BGR24 -> RGBA8888 (opaque)
        byte[] t0 = BuildHzcNvsg(0, 2, 1, -3, 7, 0, [30, 20, 10, 60, 50, 40]);
        using (var s = new MemoryBinarySource(t0))
        {
            Assert.True(decoder.Probe("a_bu_cp1", s, Default.Limits).IsMatch);
            var res = await decoder.DecodeAsync("a_bu_cp1", s, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal([10, 20, 30, 255, 40, 50, 60, 255], set.Images[0].Pixels);
            Assert.Equal((-3, 7), (set.Images[0].OffsetX, set.Images[0].OffsetY));
        }

        // Type 1: BGRA32 -> RGBA8888 (some releases append two alignment bytes)
        byte[] t1 = BuildHzcNvsg(1, 1, 1, 0, 0, 0, [100, 150, 200, 128], padding: 2);
        using (var s = new MemoryBinarySource(t1))
        {
            var res = await decoder.DecodeAsync("img.hzc", s, Default);
            Assert.True(res.IsSuccess);
            using var set = res.Value;
            Assert.Equal([200, 150, 100, 128], set.Images[0].Pixels);
        }

        // Type 2: multi-frame BGRA32
        byte[] t2 = BuildHzcNvsg(2, 1, 1, 4, -5, 2, [1, 2, 3, 255, 4, 5, 6, 100]);
        using (var s = new MemoryBinarySource(t2))
        {
            var res = await decoder.DecodeAsync("anim", s, Default);
            Assert.True(res.IsSuccess);
            using var set = res.Value;
            Assert.Equal(2, set.Images.Count);
            Assert.Equal([3, 2, 1, 255], set.Images[0].Pixels);
            Assert.Equal([6, 5, 4, 100], set.Images[1].Pixels);
            Assert.Equal((4, -5), (set.Images[1].OffsetX, set.Images[1].OffsetY));
        }

        // Type 3: 8-bit grayscale
        byte[] t3 = BuildHzcNvsg(3, 2, 1, 0, 0, 0, [0, 160]);
        using (var s = new MemoryBinarySource(t3))
        {
            var res = await decoder.DecodeAsync("diss00", s, Default);
            Assert.True(res.IsSuccess);
            using var set = res.Value;
            Assert.Equal([0, 0, 0, 255, 160, 160, 160, 255], set.Images[0].Pixels);
        }

        // Type 4: 1-bit mask (0/non-zero -> 0/255)
        byte[] t4 = BuildHzcNvsg(4, 2, 1, 0, 0, 0, [0, 1]);
        using (var s = new MemoryBinarySource(t4))
        {
            var res = await decoder.DecodeAsync("gaiji_ase", s, Default);
            Assert.True(res.IsSuccess);
            using var set = res.Value;
            Assert.Equal([0, 0, 0, 255, 255, 255, 255, 255], set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task FvpHzc_RejectsBadAdlerTruncationAndLimitExceeded()
    {
        var decoder = new FvpHzcImageDecoder();
        byte[] valid = BuildHzcNvsg(1, 2, 1, 0, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);

        byte[] badAdler = (byte[])valid.Clone();
        badAdler[^1] ^= 0xFF;
        using (var s = new MemoryBinarySource(badAdler))
        {
            Assert.False((await decoder.DecodeAsync("bad", s, Default)).IsSuccess);
        }

        using (var trunc = new MemoryBinarySource(valid.AsMemory(0, valid.Length - 2)))
        {
            Assert.False((await decoder.DecodeAsync("trunc", trunc, Default)).IsSuccess);
        }

        var limits = new OperationContext { Limits = new() { MaxDecodedImageBytes = 4 } };
        using (var s = new MemoryBinarySource(valid))
        {
            var res = await decoder.DecodeAsync("big", s, limits);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
        }
    }

    #endregion

    #region Retouch AiFS GRP

    private sealed class TrackingBinarySource(byte[] data, Action onDispose) : IBinarySource
    {
        private readonly MemoryBinarySource _inner = new(data);
        public int DisposeCount { get; private set; }
        public long Length => _inner.Length;
        public int ReadAt(long offset, Span<byte> destination) => _inner.ReadAt(offset, destination);
        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
            => _inner.ReadAtAsync(offset, destination, cancellationToken);
        public IBinarySource Slice(long offset, long length) => _inner.Slice(offset, length);
        public Stream OpenRead() => _inner.OpenRead();
        public void Dispose()
        {
            DisposeCount++;
            onDispose();
            _inner.Dispose();
        }
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeCompanionResolver(Dictionary<string, Func<IBinarySource>> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            if (files.TryGetValue(referencePath, out var factory))
            {
                return ValueTask.FromResult(Result<IBinarySource>.Ok(factory()));
            }

            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Missing {referencePath}"));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());
    }

    private static byte[] BuildAiFsIndex((int VolId, uint FirstId, (uint Offset, uint Size)[] Slots)[] volumes)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write("AiFS"u8);
        bw.Write(0x0005_0000u);
        bw.Write(0x20u);
        bw.Write((uint)volumes.Length);

        foreach (var (volId, firstId, slots) in volumes)
        {
            if (volumes.Length > 1)
            {
                bw.Write(0x0100_0000u);
            }

            bw.Write((uint)volId);
            bw.Write(firstId);
            bw.Write(firstId + (uint)slots.Length - 1);
            bw.Write((uint)slots.Length);
            foreach (var (off, sz) in slots)
            {
                bw.Write(off);
                bw.Write(sz);
            }
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task RetouchGrp_MultiVolumeOverlappingIdsAndDeterministicDisposal()
    {
        var format = new RetouchGrpArchiveFormat();
        byte[] vol1Data = [.. "OggS-vol1-a"u8, .. "OggS-vol1-b"u8];
        byte[] vol2Data = [.. "OggS-vol2-a"u8];
        byte[] indexData = BuildAiFsIndex([
            (1, 10, [(0u, 11u), (0u, 0u), (11u, 11u)]),
            (2, 10, [(0u, 11u)])
        ]);

        int indexDisposed = 0, vol1Disposed = 0, vol2Disposed = 0;
        var indexSrc = new TrackingBinarySource(indexData, () => indexDisposed++);
        var resolver = new FakeCompanionResolver(new(StringComparer.OrdinalIgnoreCase)
        {
            ["res2001.grp"] = () => new TrackingBinarySource(vol1Data, () => vol1Disposed++),
            ["res2002.grp"] = () => new TrackingBinarySource(vol2Data, () => vol2Disposed++)
        });

        Assert.True(format.Probe("res2000.grp", indexSrc, Default.Limits).IsMatch);
        var open = await format.OpenAsync("res2000.grp", indexSrc, Default.WithCompanionResolver(resolver));
        Assert.True(open.IsSuccess, open.Error?.Message);
        var session = open.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default))
        {
            entries.Add(e);
        }

        Assert.Equal(["res2001/00010.ogg", "res2001/00012.ogg", "res2002/00010.ogg"], entries.Select(e => e.NormalizedPath).ToArray());

        var r2 = await session.OpenEntrySourceAsync(entries[2].Id, Default);
        Assert.True(r2.IsSuccess);
        using (var e2 = r2.Value)
        {
            Assert.Equal(vol2Data, e2.ReadBytesAt(0, (int)e2.Length));
        }

        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.Equal(1, indexDisposed);
        Assert.Equal(1, vol1Disposed);
        Assert.Equal(1, vol2Disposed);
    }

    [Fact]
    public async Task RetouchGrp_DisposesOpenedFirstVolumeWhenSecondVolumeFails()
    {
        var format = new RetouchGrpArchiveFormat();
        byte[] indexData = BuildAiFsIndex([
            (1, 1, [(0u, 4u)]),
            (2, 2, [(0u, 4u)])
        ]);
        int vol1Disposed = 0;
        using var indexSrc = new MemoryBinarySource(indexData);
        var resolver = new FakeCompanionResolver(new(StringComparer.OrdinalIgnoreCase)
        {
            ["res2001.grp"] = () => new TrackingBinarySource("OggS"u8.ToArray(), () => vol1Disposed++)
        });

        var open = await format.OpenAsync("res2000.grp", indexSrc, Default.WithCompanionResolver(resolver));
        Assert.False(open.IsSuccess);
        Assert.Equal(1, vol1Disposed);

        // Missing resolver fails cleanly too.
        var noResolver = await format.OpenAsync("res2000.grp", indexSrc, Default);
        Assert.False(noResolver.IsSuccess);
    }

    #endregion

    #region Retouch GYU

    private static byte[] BuildGyu(
        ushort flags,
        ushort mode,
        uint key,
        uint bpp,
        uint width,
        uint height,
        byte[] payload,
        byte[]? alphaPayload = null,
        byte[]? palette = null)
    {
        uint palCount = palette is null ? 0u : (uint)(palette.Length / 4);
        int alphaLen = alphaPayload?.Length ?? 0;
        byte[] buf = new byte[36 + (palette?.Length ?? 0) + payload.Length + alphaLen];
        "GYU\x1a"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6), mode);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), key);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20), height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28), (uint)alphaLen);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32), palCount);
        int pos = 36;
        if (palette is not null)
        {
            palette.CopyTo(buf.AsSpan(pos));
            pos += palette.Length;
        }

        payload.CopyTo(buf.AsSpan(pos));
        pos += payload.Length;
        alphaPayload?.CopyTo(buf.AsSpan(pos));
        return buf;
    }

    private static byte[] EncodeLzssAllLiterals(byte[] input)
    {
        var output = new List<byte>();
        for (int i = 0; i < input.Length; i += 8)
        {
            int chunk = Math.Min(8, input.Length - i);
            output.Add(0xFF);
            for (int j = 0; j < chunk; j++)
            {
                output.Add(input[i + j]);
            }
        }

        return output.ToArray();
    }

    private static void ScrambleMt19937LegacyReverse(byte[] buffer, uint seed)
    {
        const int n = 624;
        uint[] mt = new uint[n];
        uint s = seed;
        for (int i = 0; i < n; i++)
        {
            mt[i] = s & 0xFFFF_0000u;
            s = unchecked(69069u * s + 1u);
            mt[i] |= (s & 0xFFFF_0000u) >> 16;
            s = unchecked(69069u * s + 1u);
        }

        int idx = n;
        uint Next()
        {
            if (idx >= n)
            {
                for (int k = 0; k < n; k++)
                {
                    uint y = (mt[k] & 0x8000_0000u) | (mt[(k + 1) % n] & 0x7FFF_FFFFu);
                    mt[k] = mt[(k + 397) % n] ^ (y >> 1) ^ ((y & 1u) != 0 ? 0x9908_B0DFu : 0u);
                }

                idx = 0;
            }

            uint v = mt[idx++];
            v ^= v >> 11;
            v ^= (v << 7) & 0x9D2C_5680u;
            v ^= (v << 15) & 0xEFC6_0000u;
            v ^= v >> 18;
            return v;
        }

        var pairs = new (int A, int B)[10];
        for (int k = 0; k < 10; k++)
        {
            pairs[k] = ((int)(Next() % (uint)buffer.Length), (int)(Next() % (uint)buffer.Length));
        }

        for (int k = 9; k >= 0; k--)
        {
            (buffer[pairs[k].A], buffer[pairs[k].B]) = (buffer[pairs[k].B], buffer[pairs[k].A]);
        }
    }

    [Fact]
    public async Task RetouchGyu_DecodesRawLzssAlphaAndScrambledKey()
    {
        var decoder = new RetouchGyuImageDecoder();

        // 1x2 24bpp bottom-up BMP raw (stride = 4): row0 (bottom) = blue, row1 (top) = red.
        byte[] raw24 = [255, 0, 0, 0, 0, 0, 255, 0];
        byte[] gyuRaw = BuildGyu(0, 0x0100, 0xFFFF_FFFFu, 24, 1, 2, raw24);
        using (var s = new MemoryBinarySource(gyuRaw))
        {
            Assert.True(decoder.Probe("a.gyu", s, Default.Limits).IsMatch);
            var res = await decoder.DecodeAsync("a.gyu", s, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal([255, 0, 0, 255, 0, 0, 255, 255], set.Images[0].Pixels);
        }

        // 2x1 8bpp with 4-bit alpha (flags=1) and MT19937-1999 scramble.
        byte[] palette = [10, 20, 30, 0, 40, 50, 60, 0];
        byte[] indices = [0, 1, 0, 0]; // stride 4
        byte[] colorPayload = EncodeLzssAllLiterals(indices);
        const uint sampleKey = 0x1234_5678u;
        ScrambleMt19937LegacyReverse(colorPayload, sampleKey);
        byte[] alphaPayload = EncodeLzssAllLiterals([0, 16, 0, 0]);
        byte[] gyuPal = BuildGyu(1, 0x0400, sampleKey, 8, 2, 1, colorPayload, alphaPayload, palette);

        using (var s = new MemoryBinarySource(gyuPal))
        {
            var res = await decoder.DecodeAsync("pal.gyu", s, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal([30, 20, 10, 0, 60, 50, 40, 255], set.Images[0].Pixels);
        }

        // key == 0 requires caller-supplied gyu_key.
        byte[] zeroKeyPayload = EncodeLzssAllLiterals(indices);
        ScrambleMt19937LegacyReverse(zeroKeyPayload, sampleKey);
        byte[] gyuZeroKey = BuildGyu(3, 0x0400, 0u, 8, 2, 1, zeroKeyPayload, EncodeLzssAllLiterals([128, 200, 0, 0]), palette);
        using (var s = new MemoryBinarySource(gyuZeroKey))
        {
            Assert.True(decoder.Probe("locked.gyu", s, Default.Limits).IsProtected);
            var missing = await decoder.DecodeAsync("locked.gyu", s, Default);
            Assert.Equal(DiagnosticCode.KeyRequired, missing.Error!.Code);

            var keys = new DictionaryKeyMaterialProvider();
            keys.Set("gyu_key", $"0x{sampleKey:X8}");
            var unlocked = await decoder.DecodeAsync("locked.gyu", s, new OperationContext { Keys = keys });
            Assert.True(unlocked.IsSuccess, unlocked.Error?.Message);
            using var set = unlocked.Value;
            Assert.Equal([30, 20, 10, 128, 60, 50, 40, 200], set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task RetouchGyu_Decodes0800BitstreamWithShortLongAndExtendedMatches()
    {
        var decoder = new RetouchGyuImageDecoder();
        // 4x1 24bpp -> rawSize = 12 bytes (1 pixel = 3 bytes, stride = 12):
        // [10,20,30,  10,20,30,  10,20,30,  10,20,30]
        // Byte 4 = initial lit 10
        // Bitstream (MSB-first):
        //   1 (lit 20), 1 (lit 30)
        //   0 0 0 0 + 0xFD (short: cnt=2, off=-3) -> 10,20
        //   0 1 + BE((0x2000-3)<<3 | 1) (long: cnt=3, off=-3) -> 30,10,20
        //   0 1 + BE((0x2000-3)<<3 | 0) + 0x03 (extended: cnt=4, off=-3) -> 30,10,20,30
        //   0 1 + 0x0000 + 0x00 (end)
        // Bits: 1 1 0000 01 01 01 (12 bits) -> 0xC1, 0x50
        byte[] stream =
        [
            0x00, 0x00, 0x00, 0x0C, // BE unpacked size = 12
            10,                     // initial literal
            0b1100_0001,            // lit, lit, short(cnt=2), long...
            20, 30, 0xFD,           // literal 20, literal 30, short off=-3
            0xFF, 0xE9,             // long: off=-3, cnt=3 (word&7=1)
            0b0101_0000,            // long (extended), long (end)
            0xFF, 0xE8, 0x03,       // long: off=-3, cnt=0, ext=3 -> 4 bytes
            0x00, 0x00, 0x00        // end marker
        ];

        byte[] gyu = BuildGyu(0, 0x0800, 0xFFFF_FFFFu, 24, 4, 1, stream);
        using var s = new MemoryBinarySource(gyu);
        var res = await decoder.DecodeAsync("bs.gyu", s, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal([30, 20, 10, 255, 30, 20, 10, 255, 30, 20, 10, 255, 30, 20, 10, 255], set.Images[0].Pixels);
    }

    private static byte[] EncodeLzssWithRepeats(byte[] input)
    {
        var frame = new byte[0x1000];
        int framePos = 0x0FEE;
        var output = new List<byte>();
        int pos = 0;

        while (pos < input.Length)
        {
            int flagPos = output.Count;
            output.Add(0);
            byte flags = 0;

            for (int bit = 0; bit < 8 && pos < input.Length; bit++)
            {
                int bestLen = 0;
                int bestOff = 0;
                int maxLen = Math.Min(18, input.Length - pos);
                if (maxLen >= 3)
                {
                    for (int dist = 1; dist <= 0x0F00; dist++)
                    {
                        int off = (framePos - dist) & 0x0FFF;
                        int len = 0;
                        while (len < maxLen && frame[(off + len) & 0x0FFF] == input[pos + len])
                        {
                            if (((off + len) & 0x0FFF) == framePos)
                            {
                                break;
                            }

                            len++;
                        }

                        if (len > bestLen)
                        {
                            bestLen = len;
                            bestOff = off;
                            if (bestLen == maxLen)
                            {
                                break;
                            }
                        }
                    }
                }

                if (bestLen >= 3)
                {
                    output.Add((byte)(bestOff & 0xFF));
                    output.Add((byte)(((bestOff >> 4) & 0xF0) | (bestLen - 3)));
                    for (int i = 0; i < bestLen; i++)
                    {
                        frame[framePos] = input[pos++];
                        framePos = (framePos + 1) & 0x0FFF;
                    }
                }
                else
                {
                    flags |= (byte)(1 << bit);
                    byte value = input[pos++];
                    output.Add(value);
                    frame[framePos] = value;
                    framePos = (framePos + 1) & 0x0FFF;
                }
            }

            output[flagPos] = flags;
        }

        return output.ToArray();
    }

    private static byte[] EncodeBitstreamAllLiteralsAligned(byte[] input)
    {
        // Build bits lazily in the exact order DecodeBitstream consumes flag bytes and literal bytes.
        var output = new List<byte>(input.Length + input.Length / 8 + 16)
        {
            (byte)(input.Length >> 24),
            (byte)(input.Length >> 16),
            (byte)(input.Length >> 8),
            (byte)input.Length,
            input[0]
        };

        int flagIndex = -1;
        int bitCount = 0;
        void WriteBit(int bit)
        {
            if (bitCount == 0)
            {
                flagIndex = output.Count;
                output.Add(0);
            }

            output[flagIndex] |= (byte)((bit & 1) << (7 - bitCount));
            bitCount = (bitCount + 1) & 7;
        }

        for (int pos = 1; pos < input.Length; pos++)
        {
            WriteBit(1);
            output.Add(input[pos]);
        }

        WriteBit(0);
        WriteBit(1);
        output.Add(0);
        output.Add(0);
        output.Add(0);
        return output.ToArray();
    }

    private static (string NumericId, List<(string Title, uint Key)> CollidingEntries, string StringTitle, string StringStem, uint StringKey) LoadDynamicTestSchemes()
    {
        using Stream stream = typeof(RetouchGyuImageDecoder).Assembly
            .GetManifestResourceStream("GalForge.Wave2Schemes.json")
            ?? throw new InvalidOperationException("Missing embedded Wave2Schemes.json.");
        using var doc = System.Text.Json.JsonDocument.Parse(stream);
        var gyu = doc.RootElement.GetProperty("GYU");

        var byNum = new Dictionary<string, List<(string Title, uint Key)>>();
        foreach (var titleProp in gyu.GetProperty("NumericKeys").EnumerateObject())
        {
            foreach (var kv in titleProp.Value.EnumerateObject())
            {
                if (!byNum.TryGetValue(kv.Name, out var list))
                {
                    list = [];
                    byNum[kv.Name] = list;
                }

                list.Add((titleProp.Name, kv.Value.GetUInt32()));
            }
        }

        var chosenNum = byNum
            .Where(kv => kv.Value.Select(e => e.Key).Distinct().Count() >= 3)
            .OrderBy(kv => int.Parse(kv.Key, System.Globalization.CultureInfo.InvariantCulture))
            .First();

        var strTitleProp = gyu.GetProperty("StringKeys").EnumerateObject().First();
        var strEntry = strTitleProp.Value.EnumerateObject().First();
        return (chosenNum.Key, chosenNum.Value, strTitleProp.Name, strEntry.Name, strEntry.Value.GetUInt32());
    }

    [Fact]
    public async Task RetouchGyu_DecodesLegacy0200LzssWithPaletteAndAlpha()
    {
        var decoder = new RetouchGyuImageDecoder();
        byte[] palette = [10, 20, 30, 0, 40, 50, 60, 0];
        byte[] indices = [0, 1, 0, 0];
        byte[] colorPayload = EncodeLzssAllLiterals(indices);
        const uint sampleKey = 0x2468_ACE0u;
        ScrambleMt19937LegacyReverse(colorPayload, sampleKey);
        byte[] alphaPayload = EncodeLzssAllLiterals([0, 16, 0, 0]);
        byte[] gyu = BuildGyu(1, 0x0200, sampleKey, 8, 2, 1, colorPayload, alphaPayload, palette);

        using var s = new MemoryBinarySource(gyu);
        Assert.True(decoder.Probe("legacy.gyu", s, Default.Limits).IsMatch);
        var res = await decoder.DecodeAsync("legacy.gyu", s, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal([30, 20, 10, 0, 60, 50, 40, 255], set.Images[0].Pixels);
    }

    [Fact]
    public async Task RetouchGyu_AutoResolvesZeroKeyFromEmbeddedNumericAndStringSchemes()
    {
        var decoder = new RetouchGyuImageDecoder();
        var (numId, colliding, _, strStem, strKey) = LoadDynamicTestSchemes();
        var chosen = colliding[0];

        // 64x4 24bpp synthetic image with repeating blocks so LZSS emits real back-references.
        const int w = 64, h = 4;
        byte[] bgr = new byte[w * 3 * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = (h - 1 - y) * w * 3 + x * 3;
                bgr[off] = (byte)((x % 8) * 32);
                bgr[off + 1] = (byte)((y * 60 + x % 4) & 0xFF);
                bgr[off + 2] = (byte)(((x / 8) % 2) * 200);
            }
        }

        byte[] expectedRgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int sOff = (h - 1 - y) * w * 3 + x * 3;
                int dOff = (y * w + x) * 4;
                expectedRgba[dOff] = bgr[sOff + 2];
                expectedRgba[dOff + 1] = bgr[sOff + 1];
                expectedRgba[dOff + 2] = bgr[sOff];
                expectedRgba[dOff + 3] = 255;
            }
        }

        string paddedName = $"{int.Parse(numId, System.Globalization.CultureInfo.InvariantCulture):D4}.gyu";

        // 1. Numeric ID colliding across multiple titles, mode 0x0400 LZSS with back-references, leading zeros.
        byte[] lzssPayload = EncodeLzssWithRepeats(bgr);
        ScrambleMt19937LegacyReverse(lzssPayload, chosen.Key);
        using (var s = new MemoryBinarySource(BuildGyu(0, 0x0400, 0u, 24, w, h, lzssPayload)))
        {
            var res = await decoder.DecodeAsync(paddedName, s, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(expectedRgba, set.Images[0].Pixels);
        }

        // 2. Numeric ID colliding across multiple titles, mode 0x0800 bitstream standalone.
        byte[] bsPayload = EncodeBitstreamAllLiteralsAligned(bgr);
        ScrambleMt19937LegacyReverse(bsPayload, chosen.Key);
        using (var s = new MemoryBinarySource(BuildGyu(0, 0x0800, 0u, 24, w, h, bsPayload)))
        {
            var res = await decoder.DecodeAsync(paddedName, s, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(expectedRgba, set.Images[0].Pixels);
        }

        // 3. StringKeys entry with uppercase filename.
        byte[] strPayload = EncodeLzssWithRepeats(bgr);
        ScrambleMt19937LegacyReverse(strPayload, strKey);
        using (var s = new MemoryBinarySource(BuildGyu(0, 0x0400, 0u, 24, w, h, strPayload)))
        {
            var res = await decoder.DecodeAsync(strStem.ToUpperInvariant() + ".GYU", s, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(expectedRgba, set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task RetouchGyu_ResolvesZeroKeyViaExhibitIniAndGyuSchemeAndRejectsUnlistedOrInvalidKeys()
    {
        var decoder = new RetouchGyuImageDecoder();
        var (numId, colliding, _, _, _) = LoadDynamicTestSchemes();
        var distinct = colliding
            .GroupBy(e => e.Key)
            .Select(g => g.First())
            .Take(2)
            .ToList();
        var chosen = distinct[0];
        var other = distinct[1];
        string fileName = $"{int.Parse(numId, System.Globalization.CultureInfo.InvariantCulture):D4}.gyu";

        // 8x4 24bpp raw image scrambled with chosen.Key (different from other.Key).
        const int w = 8, h = 4;
        byte[] rawBgr = new byte[w * 3 * h];
        for (int i = 0; i < rawBgr.Length; i++)
        {
            rawBgr[i] = (byte)((i * 37 + 13) & 0xFF);
        }

        byte[] expectedRgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int sOff = (h - 1 - y) * w * 3 + x * 3;
                int dOff = (y * w + x) * 4;
                expectedRgba[dOff] = rawBgr[sOff + 2];
                expectedRgba[dOff + 1] = rawBgr[sOff + 1];
                expectedRgba[dOff + 2] = rawBgr[sOff];
                expectedRgba[dOff + 3] = 255;
            }
        }

        byte[] rawPayload = (byte[])rawBgr.Clone();
        ScrambleMt19937LegacyReverse(rawPayload, chosen.Key);
        byte[] rawGyu = BuildGyu(0, 0x0100, 0u, 24, w, h, rawPayload);

        // 1. ExHIBIT.ini ancestor discovery (4 levels up: <tmp>/<dir>/res/g/ev/01/ -> <tmp>/<dir>/ExHIBIT.ini).
        string tmpRoot = Path.Combine(Path.GetTempPath(), $"galforge-gyu-{Guid.NewGuid():N}");
        string subDir = Path.Combine(tmpRoot, "res", "g", "ev", "01");
        Directory.CreateDirectory(subDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tmpRoot, "ExHIBIT.ini"), $"[setting]\r\nTITLE={chosen.Title}\r\n");
            var resolver = new GalForge.Infrastructure.Vfs.HostCompanionResolver(tmpRoot, "res/g/ev/01");
            using var s = new MemoryBinarySource(rawGyu);
            var res = await decoder.DecodeAsync(fileName, s, Default.WithCompanionResolver(resolver));
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(expectedRgba, set.Images[0].Pixels);
            Assert.Equal(chosen.Title, set.Metadata["gyu.scheme"]);
        }
        finally
        {
            if (Directory.Exists(tmpRoot))
            {
                Directory.Delete(tmpRoot, recursive: true);
            }
        }

        // 2. Explicit gyu_scheme selects the requested title's key; unknown gyu_scheme fails with ProtectedResource.
        using (var s = new MemoryBinarySource(rawGyu))
        {
            var keys = new DictionaryKeyMaterialProvider();
            keys.Set("gyu_scheme", chosen.Title);
            var ok = await decoder.DecodeAsync(fileName, s, new OperationContext { Keys = keys });
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var set = ok.Value;
            Assert.Equal(expectedRgba, set.Images[0].Pixels);
            Assert.Equal(chosen.Title, set.Metadata["gyu.scheme"]);

            var wrongKeys = new DictionaryKeyMaterialProvider();
            wrongKeys.Set("gyu_scheme", "No Such Title");
            var badScheme = await decoder.DecodeAsync(fileName, s, new OperationContext { Keys = wrongKeys });
            Assert.False(badScheme.IsSuccess);
            Assert.Equal(DiagnosticCode.ProtectedResource, badScheme.Error!.Code);

            // 3. Malformed gyu_key fails with ProtectedResource.
            var badKeyProvider = new DictionaryKeyMaterialProvider();
            badKeyProvider.Set("gyu_key", "not-a-number");
            var badKey = await decoder.DecodeAsync(fileName, s, new OperationContext { Keys = badKeyProvider });
            Assert.False(badKey.IsSuccess);
            Assert.Equal(DiagnosticCode.ProtectedResource, badKey.Error!.Code);

            // Verify second distinct key is indeed different (guard against test drift).
            Assert.NotEqual(chosen.Key, other.Key);
        }

        // 4. Colliding numeric ID scrambled with an unlisted key fails with KeyRequired (no silent corruption).
        byte[] unlistedBgr = new byte[64 * 3 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                int off = (3 - y) * 64 * 3 + x * 3;
                unlistedBgr[off] = (byte)((x % 8) * 31);
                unlistedBgr[off + 1] = (byte)((y * 55 + x % 5) & 0xFF);
                unlistedBgr[off + 2] = (byte)(((x / 8) % 2) * 199);
            }
        }

        uint unlistedKey = 0xDECA_FBADu;
        while (colliding.Any(e => e.Key == unlistedKey))
        {
            unlistedKey++;
        }

        byte[] unlistedPayload = EncodeLzssWithRepeats(unlistedBgr);
        ScrambleMt19937LegacyReverse(unlistedPayload, unlistedKey);
        using (var s = new MemoryBinarySource(BuildGyu(0, 0x0400, 0u, 24, 64, 4, unlistedPayload)))
        {
            var res = await decoder.DecodeAsync(fileName, s, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, res.Error!.Code);
        }
    }

    #endregion

    #region EVB Container

    private static void WriteEvbNodeName(List<byte> buf, string name)
    {
        buf.AddRange(Encoding.Unicode.GetBytes(name));
        buf.Add(0);
        buf.Add(0);
    }

    private static byte[] BuildEvbFolder(string name, byte[][] children)
    {
        var buf = new List<byte>();
        buf.AddRange(new byte[8]);
        buf.AddRange(BitConverter.GetBytes((uint)children.Length));
        WriteEvbNodeName(buf, name);
        buf.Add(3); // folder
        buf.AddRange(new byte[29]);
        foreach (var child in children)
        {
            buf.AddRange(child);
        }

        return buf.ToArray();
    }

    private static byte[] BuildEvbFile(string name, ulong origSize, ulong relOffset, ulong storedSize)
    {
        var buf = new List<byte>();
        buf.AddRange(new byte[12]);
        WriteEvbNodeName(buf, name);
        buf.Add(2); // file
        byte[] trailer = new byte[57];
        BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(2, 8), origSize);
        BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(34, 4), 0x20);
        BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(41, 8), relOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(49, 8), storedSize);
        buf.AddRange(trailer);
        return buf.ToArray();
    }

    private static byte[] BuildEvbArchive(byte[] rootNode, byte[] payload)
    {
        uint mainSize = checked((uint)(15 + rootNode.Length));
        byte[] header = new byte[0x40];
        "EVB\0"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0x40);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x10), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x14), 3);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x18), 0x40);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x20), (ulong)(mainSize + 4 + payload.Length - 0x40 + 0x40));
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x28), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x30), (ulong)(0x40 + 4 + mainSize + payload.Length));

        byte[] mainNode = new byte[19];
        BinaryPrimitives.WriteUInt32LittleEndian(mainNode.AsSpan(0), mainSize);
        BinaryPrimitives.WriteUInt32LittleEndian(mainNode.AsSpan(12), 1);

        return [.. header, .. mainNode, .. rootNode, .. payload];
    }

    private static byte[] BuildInterleavedEvbFile(string name, byte[] stored, int originalSize)
    {
        var node = new List<byte>();
        node.AddRange(new byte[16]);
        WriteEvbNodeName(node, name);
        node.Add(2);
        byte[] trailer = new byte[49];
        BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(2), (uint)originalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(41), (uint)stored.Length);
        node.AddRange(trailer);
        byte[] metadata = node.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(0), (uint)(metadata.Length - 4));
        return [.. metadata, .. stored];
    }

    private static byte[] BuildInterleavedEvbFolder(string name, byte[][] children)
    {
        var node = new List<byte>();
        node.AddRange(new byte[16]);
        WriteEvbNodeName(node, name);
        node.Add(3);
        node.AddRange(new byte[29]);
        byte[] metadata = node.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(0), (uint)(metadata.Length - 4));
        BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(12), (uint)children.Length);
        return [.. metadata, .. children.SelectMany(child => child)];
    }

    private static byte[] BuildInterleavedEvbArchive(byte[] rootNode)
    {
        byte[] header = new byte[0x40];
        "EVB\0"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0x40);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x10), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x18), 0x40);
        byte[] mainNode = new byte[19];
        BinaryPrimitives.WriteUInt32LittleEndian(mainNode.AsSpan(0), 15);
        BinaryPrimitives.WriteUInt32LittleEndian(mainNode.AsSpan(12), 1);
        return [.. header, .. mainNode, .. rootNode];
    }

    [Fact]
    public async Task Evb_ReadsTreeExtractsRawHandlesZeroByteAndCompressedEntries()
    {
        var format = new EvbArchiveFormat();
        byte[] f1 = "hello-evb"u8.ToArray();
        byte[] f2 = [0xAA, 0xBB, 0xCC];
        byte[] payload = [.. f1, .. f2];

        byte[] root = BuildEvbFolder("%DEFAULT FOLDER%", [
            BuildEvbFolder("script", [
                BuildEvbFile("hello.txt", (ulong)f1.Length, 0, (ulong)f1.Length),
                BuildEvbFile("empty.txt", 0, (ulong)f1.Length, 0),
                BuildEvbFile("packed.bin", 99, (ulong)f1.Length, (ulong)f2.Length)
            ])
        ]);

        byte[] archive = BuildEvbArchive(root, payload);
        using var src = new MemoryBinarySource(archive);
        Assert.True(format.Probe("patch.cpk", src, Default.Limits).IsMatch);

        var open = await format.OpenAsync("patch.cpk", src, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default))
        {
            entries.Add(e);
        }

        Assert.Equal(3, entries.Count);
        Assert.Equal("script/hello.txt", entries[0].NormalizedPath);
        Assert.Equal("script/empty.txt", entries[1].NormalizedPath);
        Assert.Equal("script/packed.bin", entries[2].NormalizedPath);
        Assert.Equal(ArchiveEntryCapabilities.None, entries[2].Capabilities);

        var r0 = await session.OpenEntrySourceAsync(entries[0].Id, Default);
        Assert.True(r0.IsSuccess);
        using (var e0 = r0.Value)
        {
            Assert.Equal(f1, e0.ReadBytesAt(0, (int)e0.Length));
        }

        var r1 = await session.OpenEntrySourceAsync(entries[1].Id, Default);
        Assert.True(r1.IsSuccess);
        using (var e1 = r1.Value)
        {
            Assert.Equal(0, e1.Length);
        }

        var r2 = await session.OpenEntrySourceAsync(entries[2].Id, Default);
        Assert.False(r2.IsSuccess);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, r2.Error!.Code);
    }

    [Fact]
    public async Task Evb_ReadsInterleavedLegacyLayout()
    {
        byte[] payload = "interleaved-evb"u8.ToArray();
        byte[] file = BuildInterleavedEvbFile("p.bin", payload, payload.Length);
        byte[] root = BuildInterleavedEvbFolder("%DEFAULT FOLDER%", [file]);
        byte[] archive = BuildInterleavedEvbArchive(root);

        using var source = new MemoryBinarySource(archive);
        var format = new EvbArchiveFormat();
        Assert.True(format.Probe("image.pck", source, Default.Limits).IsMatch);
        var opened = await format.OpenAsync("image.pck", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default))
            entries.Add(entry);
        var only = Assert.Single(entries);
        Assert.Equal("p.bin", only.NormalizedPath);

        var result = await session.OpenEntrySourceAsync(only.Id, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var openedEntry = result.Value;
        Assert.Equal(payload, openedEntry.ReadBytesAt(0, payload.Length));
    }

    [Fact]
    public async Task Evb_DecompressesAPlibChunkedEntries()
    {
        byte[] raw = Encoding.UTF8.GetBytes("EVB aPLib compressed payload 0123456789");
        byte[] stored = BuildEvbCompressedPayload(raw);
        Assert.NotEqual(raw.Length, stored.Length);

        var format = new EvbArchiveFormat();

        byte[] root = BuildEvbFolder("%DEFAULT FOLDER%", [
            BuildEvbFile("packed.txt", (ulong)raw.Length, 0, (ulong)stored.Length)
        ]);
        using (var src = new MemoryBinarySource(BuildEvbArchive(root, stored)))
        {
            var opened = await format.OpenAsync("patch.pck", src, Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var session = opened.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var entry in session.EnumerateEntriesAsync(Default))
                entries.Add(entry);
            var only = Assert.Single(entries);
            Assert.Equal("packed.txt", only.NormalizedPath);
            Assert.Equal(ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess, only.Capabilities);

            var read = await session.OpenEntrySourceAsync(only.Id, Default);
            Assert.True(read.IsSuccess, read.Error?.Message);
            await using var decoded = read.Value;
            Assert.Equal(raw, decoded.ReadBytesAt(0, raw.Length));
        }

        byte[] interleaved = BuildInterleavedEvbFile("packed2.txt", stored, raw.Length);
        byte[] interleavedRoot = BuildInterleavedEvbFolder("%DEFAULT FOLDER%", [interleaved]);
        using (var src = new MemoryBinarySource(BuildInterleavedEvbArchive(interleavedRoot)))
        {
            var opened = await format.OpenAsync("patch2.pck", src, Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var session = opened.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var entry in session.EnumerateEntriesAsync(Default))
                entries.Add(entry);
            var only = Assert.Single(entries);
            Assert.Equal("packed2.txt", only.NormalizedPath);

            var read = await session.OpenEntrySourceAsync(only.Id, Default);
            Assert.True(read.IsSuccess, read.Error?.Message);
            await using var decoded = read.Value;
            Assert.Equal(raw, decoded.ReadBytesAt(0, raw.Length));
        }
    }

    private static byte[] BuildEvbCompressedPayload(byte[] raw)
    {
        byte[] stream = EncodeLiteralAPlib(raw);
        var payload = new List<byte>();
        payload.AddRange(BitConverter.GetBytes(12u));
        payload.AddRange(BitConverter.GetBytes(0u));
        payload.AddRange(BitConverter.GetBytes((uint)stream.Length));
        payload.AddRange(stream);
        return payload.ToArray();
    }

    private static byte[] EncodeLiteralAPlib(byte[] data)
    {
        if (data.Length == 0) throw new ArgumentException("aPLib literal encoder needs at least one byte.", nameof(data));
        var output = new List<byte> { data[0] };
        if (data.Length == 1)
        {
            output.Add(0xC0);
            output.Add(0);
            return output.ToArray();
        }

        int pos = 1;
        while (pos < data.Length)
        {
            int count = Math.Min(8, data.Length - pos);
            bool last = pos + count >= data.Length;
            if (!last)
            {
                output.Add(0);
                for (int i = 0; i < count; i++)
                    output.Add(data[pos + i]);
                pos += count;
                continue;
            }

            int spare = 8 - count;
            if (spare >= 3)
            {
                output.Add((byte)(0b110 << (spare - 3)));
                for (int i = 0; i < count; i++)
                    output.Add(data[pos + i]);
                output.Add(0);
                break;
            }

            output.Add((byte)(0b110 >> (3 - spare)));
            for (int i = 0; i < count; i++)
                output.Add(data[pos + i]);
            int remaining = 3 - spare;
            output.Add((byte)((0b110 & ((1 << remaining) - 1)) << (8 - remaining)));
            output.Add(0);
            break;
        }
        return output.ToArray();
    }

    [Fact]
    public async Task Evb_RejectsPathTraversalDeepRecursionAndBadMagic()
    {
        var format = new EvbArchiveFormat();

        using (var bad = new MemoryBinarySource("NOTEVB\0\0"u8.ToArray()))
        {
            Assert.False(format.Probe("a.pck", bad, Default.Limits).IsMatch);
        }

        byte[] traversalRoot = BuildEvbFolder("%DEFAULT FOLDER%", [
            BuildEvbFile("..evil.txt", 0, 0, 0)
        ]);
        // Exact ".." traversal segment.
        byte[] exactTraversal = BuildEvbFolder("%DEFAULT FOLDER%", [
            BuildEvbFolder("..", [BuildEvbFile("x.txt", 0, 0, 0)])
        ]);
        using (var s = new MemoryBinarySource(BuildEvbArchive(exactTraversal, [])))
        {
            Assert.False((await format.OpenAsync("bad.yks", s, Default)).IsSuccess);
        }

        // Control check: "..evil.txt" is not a traversal segment and succeeds.
        using (var ok = new MemoryBinarySource(BuildEvbArchive(traversalRoot, [])))
        {
            Assert.True((await format.OpenAsync("ok.chs", ok, Default)).IsSuccess);
        }

        // Nesting depth > 64 is rejected.
        byte[] deep = BuildEvbFile("leaf.txt", 0, 0, 0);
        for (int i = 0; i < 66; i++)
        {
            deep = BuildEvbFolder($"d{i}", [deep]);
        }
        deep = BuildEvbFolder("%DEFAULT FOLDER%", [deep]);
        using (var deepSrc = new MemoryBinarySource(BuildEvbArchive(deep, [])))
        {
            Assert.False((await format.OpenAsync("deep.pck", deepSrc, Default)).IsSuccess);
        }
    }

    private sealed class CountingBinarySource(byte[] data) : IBinarySource
    {
        private readonly MemoryBinarySource _inner = new(data);
        public long TotalBytesRead { get; private set; }
        public long Length => _inner.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            int read = _inner.ReadAt(offset, destination);
            TotalBytesRead += read;
            return read;
        }

        public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            int read = await _inner.ReadAtAsync(offset, destination, cancellationToken).ConfigureAwait(false);
            TotalBytesRead += read;
            return read;
        }

        public IBinarySource Slice(long offset, long length) => _inner.Slice(offset, length);
        public Stream OpenRead() => _inner.OpenRead();
        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private static byte[] BuildFvpBinSharedName(int count, int nameLength)
    {
        byte[] names = [.. Enumerable.Repeat((byte)'n', nameLength), 0];
        int dataStart = 8 + count * 12 + names.Length;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(count);
        bw.Write(names.Length);
        for (int i = 0; i < count; i++)
        {
            bw.Write(0);
            bw.Write(dataStart);
            bw.Write(0);
        }

        bw.Write(names);
        return ms.ToArray();
    }

    [Fact]
    public async Task FvpBin_EnforcesNameLengthCapAndRepeatedOffsetMetadataBudget()
    {
        var format = new FvpBinArchiveFormat();
        byte[] repeated = BuildFvpBinSharedName(count: 20, nameLength: 500);

        using (var src = new MemoryBinarySource(repeated))
        {
            var tightMeta = new OperationContext { Limits = new ResourceLimits { MaxMetadataBytes = 4096 } };
            var fail = await format.OpenAsync("shared.bin", src, tightMeta);
            Assert.False(fail.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, fail.Error!.Code);

            var allowMeta = new OperationContext { Limits = new ResourceLimits { MaxMetadataBytes = 16_384 } };
            var ok = await format.OpenAsync("shared.bin", src, allowMeta);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            await using var session = ok.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(allowMeta))
            {
                entries.Add(e);
            }

            Assert.Equal(20, entries.Count);
            Assert.Same(entries[0].OriginalName, entries[19].OriginalName);
        }

        byte[] tooLong = BuildFvpBinSharedName(count: 1, nameLength: 1025);
        using (var src = new MemoryBinarySource(tooLong))
        {
            Assert.False((await format.OpenAsync("toolong.bin", src, Default)).IsSuccess);
        }
    }

    [Fact]
    public void FvpBinAndRetouchGrp_RespectMaxProbeBytes()
    {
        var fvp = new FvpBinArchiveFormat();
        byte[] fvpBytes = BuildFvpBin([("abc", [1, 2, 3])]);
        using (var src = new CountingBinarySource(fvpBytes))
        {
            Assert.False(fvp.Probe("test.bin", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 1, $"FVP read {src.TotalBytesRead} bytes with MaxProbeBytes=1.");
        }

        using (var src = new CountingBinarySource(fvpBytes))
        {
            Assert.False(fvp.Probe("test.bin", src, new ResourceLimits { MaxProbeBytes = 20 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 20, $"FVP read {src.TotalBytesRead} bytes with MaxProbeBytes=20.");
        }

        var grp = new RetouchGrpArchiveFormat();
        byte[] grpBytes = BuildAiFsIndex([(1, 1, [(0u, 4u)])]);
        using (var src = new CountingBinarySource(grpBytes))
        {
            Assert.False(grp.Probe("res2000.grp", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 1, $"AiFS read {src.TotalBytesRead} bytes with MaxProbeBytes=1.");
        }

        using (var src = new CountingBinarySource(grpBytes))
        {
            Assert.False(grp.Probe("res2000.grp", src, new ResourceLimits { MaxProbeBytes = 20 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 20, $"AiFS read {src.TotalBytesRead} bytes with MaxProbeBytes=20.");
        }
    }

    [Fact]
    public async Task Evb_EnforcesSegmentLengthCapAndCumulativeMetadataBudget()
    {
        var format = new EvbArchiveFormat();
        byte[] node = BuildEvbFile("leaf.txt", 0, 0, 0);
        string seg = new('a', 80);
        for (int i = 0; i < 10; i++)
        {
            node = BuildEvbFolder(seg, [node]);
        }

        byte[] nested = BuildEvbArchive(BuildEvbFolder("%DEFAULT FOLDER%", [node]), []);
        using (var src = new MemoryBinarySource(nested))
        {
            var tightMeta = new OperationContext { Limits = new ResourceLimits { MaxMetadataBytes = 4096 } };
            var fail = await format.OpenAsync("meta.pck", src, tightMeta);
            Assert.False(fail.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, fail.Error!.Code);

            var ok = await format.OpenAsync("meta.pck", src, Default);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
        }

        byte[] longSeg = BuildEvbArchive(
            BuildEvbFolder("%DEFAULT FOLDER%", [BuildEvbFile(new string('b', 1025), 0, 0, 0)]),
            []);
        using (var src = new MemoryBinarySource(longSeg))
        {
            Assert.False((await format.OpenAsync("long.pck", src, Default)).IsSuccess);
        }
    }

    #endregion
}
