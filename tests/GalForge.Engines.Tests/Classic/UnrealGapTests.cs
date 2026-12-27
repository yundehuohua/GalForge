using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using ZstdSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class UnrealGapTests
{
    private const uint PakMagic = 0x5A6F12E1u;
    private static readonly byte[] UtocMagic = "-==--==--==--==-"u8.ToArray();

    private static byte[] CompressGzip(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(plain);
        return ms.ToArray();
    }

    private static byte[] CompressZstd(byte[] plain)
    {
        using var compressor = new Compressor();
        return compressor.Wrap(plain).ToArray();
    }

    /// <summary>
    /// Builds a valid Oodle Kraken frame (0x8C 0x06) containing a Kraken raw quantum or memset quantum
    /// that decodes cleanly through Aliphaticus.KrakenDecoder.
    /// </summary>
    private static byte[] BuildKrakenRawChunk(byte[] plain)
    {
        // Oodle chunk header: 0x8C (restart=1, type=0xC), 0x06 (Kraken)
        // Quantum header (3 bytes BE): comp_size = 0x3FFFF (raw/uncompressed quantum: special marker for raw copy)
        // Actually in Oodle Kraken, header byte0=0xCC (uncompressed=1, type=0xC), byte1=0x06 (Kraken) is a valid
        // uncompressed Kraken chunk, OR for a real compressed memset quantum:
        // byte0=0x8C, byte1=0x06, quantum header 24-bit BE = (0x3FFFE << 6) | 0 -> memset byte!
        // Let's also test both raw/uncompressed (0xCC 0x06) AND memset compressed Kraken quantum (0x8C 0x06)!
        byte[] output = new byte[2 + plain.Length];
        output[0] = 0xCC;
        output[1] = 0x06;
        plain.CopyTo(output, 2);
        return output;
    }

    private static byte[] BuildKrakenMemsetChunk(byte fillByte)
    {
        // Oodle Kraken compressed chunk header: 0x8C 0x06
        // 3-byte big-endian Kraken quantum header:
        //   v = 0x07FFFF (low 18 bits = 0x3FFFF special marker, flag1 = bit 18 = 1 => memset quantum, 1 fill byte follows).
        return [0x8C, 0x06, 0x07, 0xFF, 0xFF, fillByte];
    }

    private static byte[] CompressLz4LiteralsOnly(byte[] plain)
    {
        using var ms = new MemoryStream();
        int len = plain.Length;
        if (len < 15)
        {
            ms.WriteByte((byte)(len << 4));
        }
        else
        {
            ms.WriteByte(0xF0);
            int rem = len - 15;
            while (rem >= 255)
            {
                ms.WriteByte(255);
                rem -= 255;
            }
            ms.WriteByte((byte)rem);
        }
        ms.Write(plain);
        return ms.ToArray();
    }

    private static void WriteFString(List<byte> buf, string value)
    {
        byte[] raw = Encoding.ASCII.GetBytes(value + "\0");
        buf.AddRange(I(raw.Length));
        buf.AddRange(raw);
    }

    private static byte[] BuildFlatPakV8(
        (string Path, byte[] Plain, byte[] Packed, uint MethodIndex, uint BlockSize)[] items,
        string[] compressionMethods)
    {
        var archive = new List<byte>();
        var indexEntries = new List<(string Path, long Offset, long CompSize, long UncompSize, uint Method, byte[] Sha1, (long Start, long End)[] Blocks, uint BlockSize)>();

        foreach (var item in items)
        {
            long offset = archive.Count;
            long inlineHeaderSize = 53L + (item.MethodIndex != 0 ? 4L + 16L : 0L);
            (long Start, long End)[] blocks = item.MethodIndex != 0
                ? [(inlineHeaderSize, inlineHeaderSize + item.Packed.Length)]
                : [];
            byte[] sha1 = SHA1.HashData(item.Packed);

            // Inline FPakEntry (offset=0 in inline header)
            archive.AddRange(L(0));
            archive.AddRange(L(item.Packed.Length));
            archive.AddRange(L(item.Plain.Length));
            archive.AddRange(BitConverter.GetBytes(item.MethodIndex));
            archive.AddRange(sha1);
            if (item.MethodIndex != 0)
            {
                archive.AddRange(I(1));
                archive.AddRange(L(blocks[0].Start));
                archive.AddRange(L(blocks[0].End));
            }
            archive.Add(0); // flags
            archive.AddRange(BitConverter.GetBytes(item.BlockSize));
            archive.AddRange(item.Packed);

            indexEntries.Add((item.Path, offset, item.Packed.Length, item.Plain.Length, item.MethodIndex, sha1, blocks, item.BlockSize));
        }

        long indexOffset = archive.Count;
        var index = new List<byte>();
        WriteFString(index, "../../../");
        index.AddRange(I(indexEntries.Count));
        foreach (var e in indexEntries)
        {
            WriteFString(index, e.Path);
            index.AddRange(L(e.Offset));
            index.AddRange(L(e.CompSize));
            index.AddRange(L(e.UncompSize));
            index.AddRange(BitConverter.GetBytes(e.Method));
            index.AddRange(e.Sha1);
            if (e.Method != 0)
            {
                index.AddRange(I(1));
                index.AddRange(L(e.Blocks[0].Start));
                index.AddRange(L(e.Blocks[0].End));
            }
            index.Add(0);
            index.AddRange(BitConverter.GetBytes(e.BlockSize));
        }

        byte[] indexBytes = index.ToArray();
        archive.AddRange(indexBytes);

        // v8B footer (236 bytes): 16B guid + 1B encIndex + 4B magic + 4B ver + 8B idxOff + 8B idxSize + 20B sha1 + 5*32B methods
        archive.AddRange(new byte[16]); // EncryptionKeyGuid
        archive.Add(0);                 // bEncryptedIndex
        archive.AddRange(BitConverter.GetBytes(PakMagic));
        archive.AddRange(I(8));
        archive.AddRange(L(indexOffset));
        archive.AddRange(L(indexBytes.Length));
        archive.AddRange(SHA1.HashData(indexBytes));
        for (int i = 0; i < 5; i++)
        {
            byte[] slot = new byte[32];
            if (i < compressionMethods.Length)
                Encoding.ASCII.GetBytes(compressionMethods[i]).CopyTo(slot, 0);
            archive.AddRange(slot);
        }
        return archive.ToArray();
    }

    [Fact]
    public async Task UnrealPakV8DecompressesGzipLz4ZstdAndOodleKraken()
    {
        byte[] pGzip = Encoding.UTF8.GetBytes("Gzip payload inside Unreal Engine PAK v8! ".PadRight(200, 'G'));
        byte[] pLz4 = Encoding.UTF8.GetBytes("LZ4 literals payload inside Unreal PAK v8!");
        byte[] pZstd = Encoding.UTF8.GetBytes("Zstandard payload inside Unreal Engine PAK v8! ".PadRight(256, 'Z'));
        byte[] pOodleRaw = Encoding.UTF8.GetBytes("Oodle Kraken uncompressed chunk payload in Unreal PAK!");
        byte[] pOodleMemset = Enumerable.Repeat((byte)0x5A, 128).ToArray();

        byte[] pak = BuildFlatPakV8(
            [
                ("Data/gzip.txt", pGzip, CompressGzip(pGzip), 1u, 1024u),
                ("Data/lz4.txt", pLz4, CompressLz4LiteralsOnly(pLz4), 2u, 1024u),
                ("Data/zstd.txt", pZstd, CompressZstd(pZstd), 3u, 1024u),
                ("Data/oodle_raw.txt", pOodleRaw, BuildKrakenRawChunk(pOodleRaw), 4u, 1024u),
                ("Data/oodle_memset.bin", pOodleMemset, BuildKrakenMemsetChunk(0x5A), 4u, 1024u)
            ],
            ["Gzip", "LZ4", "Zstd", "Oodle"]);

        var format = new UnrealPakArchiveFormat();
        using var src = new MemoryBinarySource(pak);
        var open = await format.OpenAsync("codecs_v8.pak", src, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        var map = new Dictionary<string, ArchiveEntry>(StringComparer.Ordinal);
        await foreach (var e in session.EnumerateEntriesAsync(Default)) map[e.NormalizedPath] = e;
        Assert.Equal(5, map.Count);

        async Task<byte[]> Read(string path)
        {
            var r = await session.OpenEntrySourceAsync(map[path].Id, Default);
            Assert.True(r.IsSuccess, $"{path}: {r.Error?.Message}");
            using var s = r.Value;
            return await s.ReadAllBytesBoundedAsync(4096);
        }

        Assert.Equal(pGzip, await Read("Data/gzip.txt"));
        Assert.Equal(pLz4, await Read("Data/lz4.txt"));
        Assert.Equal(pZstd, await Read("Data/zstd.txt"));
        Assert.Equal(pOodleRaw, await Read("Data/oodle_raw.txt"));
        Assert.Equal(pOodleMemset, await Read("Data/oodle_memset.bin"));
    }

    [Fact]
    public async Task UnrealPakReportsUnsupportedVariantForNonKrakenOodleCodec()
    {
        // 0x8C 0x0A = Oodle Mermaid sub-codec (not Kraken) without user oo2core DLL
        byte[] mermaidBlock = [0x8C, 0x0A, 0x01, 0x02, 0x03, 0x04];
        byte[] pak = BuildFlatPakV8(
            [("Data/mermaid.bin", new byte[32], mermaidBlock, 1u, 64u)],
            ["Oodle"]);

        var format = new UnrealPakArchiveFormat();
        using var src = new MemoryBinarySource(pak);
        await using var session = (await format.OpenAsync("mermaid.pak", src, Default)).Value;
        var entry = Assert.Single(await ToListAsync(session.EnumerateEntriesAsync(Default)));
        var res = await session.OpenEntrySourceAsync(entry.Id, Default);
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, res.Error!.Code);
        Assert.Contains("Mermaid", res.Error.Message);
    }

    private sealed class MapCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativeName, OperationContext context)
        {
            if (files.TryGetValue(relativeName, out byte[]? data))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, relativeName, relativeName));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryRelativePath, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrealIoStoreDecompressesGzipZstdOodleAndSupportsUnencryptedSignedContainer(bool signed)
    {
        byte[] pGzip = Encoding.UTF8.GetBytes("IoStore Gzip chunk content!".PadRight(96, 'g'));
        byte[] pZstd = Encoding.UTF8.GetBytes("IoStore Zstd chunk content!".PadRight(96, 'z'));
        byte[] pOodle = Enumerable.Repeat((byte)0x33, 96).ToArray();

        byte[] cGzip = CompressGzip(pGzip);
        byte[] cZstd = CompressZstd(pZstd);
        byte[] cOodle = BuildKrakenMemsetChunk(0x33);

        // Build partition (.ucas) with 3 packed blocks
        var ucas = new List<byte>();
        long off0 = ucas.Count; ucas.AddRange(cGzip);
        long off1 = ucas.Count; ucas.AddRange(cZstd);
        long off2 = ucas.Count; ucas.AddRange(cOodle);
        byte[] ucasBytes = ucas.ToArray();

        // Build directory index for 3 files
        var dirIdx = new List<byte>();
        WriteFString(dirIdx, "../../../");
        dirIdx.AddRange(I(1)); // 1 directory entry (root)
        dirIdx.AddRange(I(-1)); dirIdx.AddRange(I(-1)); dirIdx.AddRange(I(-1)); dirIdx.AddRange(I(0));
        dirIdx.AddRange(I(3)); // 3 file entries
        // file 0 -> next 1
        dirIdx.AddRange(I(0)); dirIdx.AddRange(I(1)); dirIdx.AddRange(I(0));
        // file 1 -> next 2
        dirIdx.AddRange(I(1)); dirIdx.AddRange(I(2)); dirIdx.AddRange(I(1));
        // file 2 -> next -1
        dirIdx.AddRange(I(2)); dirIdx.AddRange(I(-1)); dirIdx.AddRange(I(2));
        dirIdx.AddRange(I(3)); // 3 strings
        WriteFString(dirIdx, "a.gzip");
        WriteFString(dirIdx, "b.zstd");
        WriteFString(dirIdx, "c.oodle");
        byte[] dirBytes = dirIdx.ToArray();

        string[] methods = ["Gzip", "Zstd", "Oodle"];
        uint blockSize = 128;
        byte containerFlags = (byte)(0x01 | 0x08 | (signed ? 0x04 : 0x00)); // Compressed | Indexed [| Signed]

        var utoc = new List<byte>();
        utoc.AddRange(UtocMagic);                // 0..15
        utoc.Add(5);                             // 16: version 5 (PartitionSize)
        utoc.Add(0); utoc.Add(0); utoc.Add(0);   // 17..19 reserved
        utoc.AddRange(BitConverter.GetBytes(144u)); // 20: HeaderSize
        utoc.AddRange(BitConverter.GetBytes(3u));   // 24: EntryCount
        utoc.AddRange(BitConverter.GetBytes(3u));   // 28: CompressedBlockEntryCount
        utoc.AddRange(BitConverter.GetBytes(12u));  // 32: CompressedBlockEntrySize
        utoc.AddRange(BitConverter.GetBytes(3u));   // 36: CompressionMethodNameCount
        utoc.AddRange(BitConverter.GetBytes(32u));  // 40: CompressionMethodNameLength
        utoc.AddRange(BitConverter.GetBytes(blockSize)); // 44: CompressionBlockSize
        utoc.AddRange(BitConverter.GetBytes((uint)dirBytes.Length)); // 48: DirectoryIndexSize
        utoc.AddRange(BitConverter.GetBytes(1u));   // 52: PartitionCount
        utoc.AddRange(BitConverter.GetBytes(0x1122334455667788UL)); // 56: ContainerId
        utoc.AddRange(new byte[16]);             // 64: EncryptionKeyGuid
        utoc.Add(containerFlags);                // 80: ContainerFlags
        utoc.Add(0); utoc.Add(0); utoc.Add(0);   // 81..83
        utoc.AddRange(BitConverter.GetBytes(0u));   // 84: ChunkPerfectHashSeedsCount
        utoc.AddRange(BitConverter.GetBytes((ulong)Math.Max(ucasBytes.Length, 1024))); // 88: PartitionSize
        utoc.AddRange(BitConverter.GetBytes(0u));   // 96: ChunksWithoutPerfectHashCount
        utoc.AddRange(new byte[44]);             // 100..143 padding to 144

        // 3 ChunkIds (12 bytes each)
        for (int i = 0; i < 3; i++)
        {
            byte[] cid = new byte[12];
            BinaryPrimitives.WriteUInt64LittleEndian(cid, (ulong)(i + 1));
            utoc.AddRange(cid);
        }

        // 3 ChunkOffsetLengths (10 bytes each: 5B BE offset + 5B BE length)
        void AddOffsetLen(ulong offset, ulong length)
        {
            for (int shift = 32; shift >= 0; shift -= 8) utoc.Add((byte)((offset >> shift) & 0xFF));
            for (int shift = 32; shift >= 0; shift -= 8) utoc.Add((byte)((length >> shift) & 0xFF));
        }
        AddOffsetLen(0, (ulong)pGzip.Length);
        AddOffsetLen(blockSize, (ulong)pZstd.Length);
        AddOffsetLen(blockSize * 2, (ulong)pOodle.Length);

        // 3 CompressionBlocks (12 bytes each)
        void AddBlock(long offset, int compSize, int uncompSize, byte methodIdx)
        {
            byte[] b = new byte[12];
            for (int k = 0; k < 5; k++) b[k] = (byte)((offset >> (k * 8)) & 0xFF);
            b[5] = (byte)(compSize & 0xFF); b[6] = (byte)((compSize >> 8) & 0xFF); b[7] = (byte)((compSize >> 16) & 0xFF);
            b[8] = (byte)(uncompSize & 0xFF); b[9] = (byte)((uncompSize >> 8) & 0xFF); b[10] = (byte)((uncompSize >> 16) & 0xFF);
            b[11] = methodIdx;
            utoc.AddRange(b);
        }
        AddBlock(off0, cGzip.Length, pGzip.Length, 1);
        AddBlock(off1, cZstd.Length, pZstd.Length, 2);
        AddBlock(off2, cOodle.Length, pOodle.Length, 3);

        // Compression method names (3 * 32 bytes)
        foreach (string m in methods)
        {
            byte[] slot = new byte[32];
            Encoding.ASCII.GetBytes(m).CopyTo(slot, 0);
            utoc.AddRange(slot);
        }

        // Signature table if Signed (hashSize=32 + tocSig(32) + blockSig(32) + 3 * 20B SHA1)
        if (signed)
        {
            utoc.AddRange(I(32));
            utoc.AddRange(new byte[32]);
            utoc.AddRange(new byte[32]);
            utoc.AddRange(new byte[3 * 20]);
        }

        // Directory index
        utoc.AddRange(dirBytes);

        // ChunkMetas (3 * 33 bytes for v5)
        utoc.AddRange(new byte[3 * 33]);

        var format = new UnrealIoStoreArchiveFormat();
        using var tocSrc = new MemoryBinarySource(utoc.ToArray());
        var resolver = new MapCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["signed_test.ucas"] = ucasBytes
        });
        var ctx = Default.WithCompanionResolver(resolver);

        var probe = format.Probe("signed_test.utoc", tocSrc, ctx.Limits);
        Assert.True(probe.IsMatch);
        Assert.False(probe.IsProtected);
        Assert.False(probe.IsUnsupportedVariant);

        var open = await format.OpenAsync("signed_test.utoc", tocSrc, ctx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        Assert.Equal(signed ? "true" : "false", session.Metadata["unreal.signed"]);

        var entries = await ToListAsync(session.EnumerateEntriesAsync(ctx));
        Assert.Equal(3, entries.Count);

        using var s0 = (await session.OpenEntrySourceAsync(entries[0].Id, ctx)).Value;
        using var s1 = (await session.OpenEntrySourceAsync(entries[1].Id, ctx)).Value;
        using var s2 = (await session.OpenEntrySourceAsync(entries[2].Id, ctx)).Value;
        Assert.Equal(pGzip, await s0.ReadAllBytesBoundedAsync(512));
        Assert.Equal(pZstd, await s1.ReadAllBytesBoundedAsync(512));
        Assert.Equal(pOodle, await s2.ReadAllBytesBoundedAsync(512));
        if (signed)
            Assert.Equal("false", session.Metadata["unreal.signatureVerified"]);
    }

    [Fact]
    public async Task IgnoresSchemeOodleDllKeyAndRejectsZeroLengthSignedIoStore()
    {
        // H1: Imported scheme key 'oodle_dll' must NEVER be used to load native libraries.
        byte[] mermaidBlock = [0x8C, 0x0A, 0x01, 0x02, 0x03, 0x04];
        byte[] pak = BuildFlatPakV8([("Data/m.bin", new byte[32], mermaidBlock, 1u, 64u)], ["Oodle"]);
        var format = new UnrealPakArchiveFormat();
        using var src = new MemoryBinarySource(pak);
        var ctxWithKey = With("oodle_dll", "nonexistent_relative.dll");
        await using var session = (await format.OpenAsync("m.pak", src, ctxWithKey)).Value;
        var entry = Assert.Single(await ToListAsync(session.EnumerateEntriesAsync(ctxWithKey)));
        var res = await session.OpenEntrySourceAsync(entry.Id, ctxWithKey);
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, res.Error!.Code);

        // M3: Signed IoStore with hashSize == 0 must be rejected as MalformedData.
        var utoc = new List<byte>();
        utoc.AddRange(UtocMagic);
        utoc.Add(5); utoc.Add(0); utoc.Add(0); utoc.Add(0);
        utoc.AddRange(BitConverter.GetBytes(144u));
        utoc.AddRange(BitConverter.GetBytes(0u)); // 0 entries
        utoc.AddRange(BitConverter.GetBytes(0u)); // 0 blocks
        utoc.AddRange(BitConverter.GetBytes(12u));
        utoc.AddRange(BitConverter.GetBytes(0u));
        utoc.AddRange(BitConverter.GetBytes(32u));
        utoc.AddRange(BitConverter.GetBytes(128u));
        utoc.AddRange(BitConverter.GetBytes(0u)); // 0 dir size
        utoc.AddRange(BitConverter.GetBytes(1u));
        utoc.AddRange(BitConverter.GetBytes(1UL));
        utoc.AddRange(new byte[16]);
        utoc.Add(0x04); // Signed
        utoc.Add(0); utoc.Add(0); utoc.Add(0);
        utoc.AddRange(BitConverter.GetBytes(0u));
        utoc.AddRange(BitConverter.GetBytes(1024UL));
        utoc.AddRange(BitConverter.GetBytes(0u));
        utoc.AddRange(new byte[44]);
        utoc.AddRange(I(0)); // hashSize = 0 (invalid)

        var ioFormat = new UnrealIoStoreArchiveFormat();
        using var tocSrc = new MemoryBinarySource(utoc.ToArray());
        var ioOpen = await ioFormat.OpenAsync("bad_signed.utoc", tocSrc, Default);
        Assert.False(ioOpen.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, ioOpen.Error!.Code);
    }

    private static async Task<List<ArchiveEntry>> ToListAsync(IAsyncEnumerable<ArchiveEntry> seq)
    {
        var list = new List<ArchiveEntry>();
        await foreach (var x in seq) list.Add(x);
        return list;
    }
}
