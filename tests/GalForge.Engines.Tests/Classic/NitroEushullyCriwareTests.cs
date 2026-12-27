using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class NitroEushullyCriwareTests
{
    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly Encoding Wide = new UnicodeEncoding(false, false, true);
    private static readonly OperationContext DefaultCtx = OperationContext.Default;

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

    private sealed class DictCompanionResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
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

    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            z.Write(raw);
        return ms.ToArray();
    }

    private static byte[] CompressDeflate(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var d = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            d.Write(raw);
        return ms.ToArray();
    }

    private static async Task<byte[]> ReadAllEntryAsync(IArchiveSession session, ArchiveEntryId id, OperationContext ctx)
    {
        var opened = await session.OpenEntrySourceAsync(id, ctx);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        using var src = opened.Value;
        return src.ReadBytesAt(0, (int)src.Length);
    }

    #region NitroSchemes.json

    [Fact]
    public void NitroSchemes_LoadsEmbeddedCatalog()
    {
        Assert.Equal(26, NitroSchemes.NpaSchemes.Count);
        Assert.Contains(NitroSchemes.NpaSchemes, s => s.Title == "Muramasa" && s.TitleId == 5);
        Assert.Contains(NitroSchemes.NpaSchemes, s => s.Title == "Lamento" && s.TitleId == 9);
        Assert.Contains(NitroSchemes.NpaSchemes, s => s.Title == "Kimi to Kanojo to Kanojo no Koi" && s.TitleId == 22);
        Assert.Equal(3, NitroSchemes.NpkKeys.Count);
        Assert.True(NitroSchemes.NpkKeys.ContainsKey("Tokyo Necro"));
        Assert.True(NitroSchemes.NpkKeys.ContainsKey("Sonicomi"));
        Assert.True(NitroSchemes.NpkKeys.ContainsKey("Minikui Mojika no Ko"));
    }

    #endregion

    #region Nitroplus NPA

    private static byte EncryptNameByte(int index, int entryIndex, int arcKey)
    {
        int key = unchecked(0xFC * index);
        key = unchecked(key - (arcKey >> 24) - (arcKey >> 16) - (arcKey >> 8) - (arcKey & 0xFF));
        key = unchecked(key - (entryIndex >> 24) - (entryIndex >> 16) - (entryIndex >> 8) - entryIndex);
        return (byte)(key & 0xFF);
    }

    private static byte[] BuildSyntheticNpa(
        int key1,
        int key2,
        bool compressed,
        NpaSchemeSpec? scheme,
        (string Name, byte[] Plaintext, bool ForceCompress)[] files,
        bool truncateFirstZlib = false)
    {
        const int lamentoId = 9;
        int titleId = scheme?.TitleId ?? 0;
        int arcKey = titleId == lamentoId ? unchecked(key1 + key2) : unchecked(key1 * key2);

        byte[]? encTable = null;
        if (scheme is not null)
        {
            byte[] decTable = NitroPlusNpaArchiveFormat.GenerateKeyTable(scheme.TitleId, scheme.Order);
            encTable = new byte[256];
            for (int i = 0; i < 256; i++)
                encTable[decTable[i]] = (byte)i;
        }

        using var dirMs = new MemoryStream();
        using var dataMs = new MemoryStream();
        using var dirBw = new BinaryWriter(dirMs, Encoding.ASCII, leaveOpen: true);

        for (int i = 0; i < files.Length; i++)
        {
            var (name, plaintext, forceCompress) = files[i];
            byte[] rawName = Sjis.GetBytes(name);
            byte[] stored = forceCompress ? CompressZlib(plaintext) : (byte[])plaintext.Clone();
            if (truncateFirstZlib && i == 0 && stored.Length > 4)
                stored = stored[..^4];

            if (scheme is not null && encTable is not null)
            {
                int ekInt = unchecked((int)scheme.NameKey);
                for (int j = 0; j < rawName.Length; j++)
                    ekInt = unchecked(ekInt - rawName[j]);
                ekInt = unchecked(ekInt * rawName.Length);
                if (titleId != lamentoId)
                {
                    ekInt = unchecked(ekInt + arcKey);
                    ekInt = unchecked(ekInt * plaintext.Length);
                }
                byte ek = (byte)(ekInt & 0xFF);
                int encLen = Math.Min(stored.Length, 0x1000 + (titleId == lamentoId ? 0 : rawName.Length));
                for (int j = 0; j < encLen; j++)
                {
                    int val = titleId == lamentoId ? stored[j] + ek : stored[j] + ek + j;
                    stored[j] = encTable[val & 0xFF];
                }
            }

            uint relOff = (uint)dataMs.Position;
            dataMs.Write(stored);

            dirBw.Write(rawName.Length);
            for (int x = 0; x < rawName.Length; x++)
                dirBw.Write(unchecked((byte)(rawName[x] - EncryptNameByte(x, i, arcKey))));
            dirBw.Write((byte)2);
            dirBw.Write(0);
            dirBw.Write(relOff);
            dirBw.Write((uint)stored.Length);
            dirBw.Write((uint)plaintext.Length);
        }

        byte[] dir = dirMs.ToArray();
        byte[] data = dataMs.ToArray();
        byte[] archive = new byte[41 + dir.Length + data.Length];
        "NPA\x01"u8.CopyTo(archive);
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(7), key1);
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(11), key2);
        archive[15] = compressed ? (byte)1 : (byte)0;
        archive[16] = scheme is not null ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(17), files.Length);
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(21), 0);
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(25), files.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(37), (uint)dir.Length);
        dir.CopyTo(archive.AsSpan(41));
        data.CopyTo(archive.AsSpan(41 + dir.Length));
        return archive;
    }

    [Fact]
    public async Task Npa_AutoMatchesMuramasaAndExtractsCompressedScriptAndImage()
    {
        var muramasa = NitroSchemes.NpaSchemes.Single(s => s.Title == "Muramasa");
        var fmt = new NitroPlusNpaArchiveFormat();

        byte[] script = Encoding.ASCII.GetBytes("#include \"boot.nss\"\n" + new string('A', 200));
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8];

        byte[] arc = BuildSyntheticNpa(0x12345678, 0x00023457, compressed: true, muramasa,
        [
            ("boot.nss", script, true),
            ("cg/pic.png", fakePng, true)
        ]);

        using var src = new MemoryBinarySource(arc);
        Assert.True(fmt.Probe("test.npa", src, DefaultCtx.Limits).IsMatch);

        var open = await fmt.OpenAsync("test.npa", src, DefaultCtx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        Assert.Equal("Muramasa", session.Metadata["npa.scheme"]);

        Assert.Equal(script, await ReadAllEntryAsync(session, new ArchiveEntryId(0), DefaultCtx));
        Assert.Equal(fakePng, await ReadAllEntryAsync(session, new ArchiveEntryId(1), DefaultCtx));
    }

    [Fact]
    public async Task Npa_UncompressedLargeTailAndExplicitSchemeAndWrongKey()
    {
        var muramasa = NitroSchemes.NpaSchemes.Single(s => s.Title == "Muramasa");
        var wrongScheme = NitroSchemes.NpaSchemes.Single(s => s.Title == "Sumaga");
        var fmt = new NitroPlusNpaArchiveFormat();

        byte[] bigOgg = new byte[0x1500];
        "OggS"u8.CopyTo(bigOgg);
        for (int i = 4; i < bigOgg.Length; i++) bigOgg[i] = (byte)(i * 17 + 3);

        byte[] arc = BuildSyntheticNpa(0x11223344, 0x00010203, compressed: false, muramasa,
            [("voice/long.ogg", bigOgg, false)]);

        using var src = new MemoryBinarySource(arc);

        // Explicit scheme by title name.
        var okKeys = new DictionaryKeyMaterialProvider();
        okKeys.Set("npa_scheme", "Muramasa");
        var okOpen = await fmt.OpenAsync("voice.npa", src, new OperationContext { Keys = okKeys });
        Assert.True(okOpen.IsSuccess, okOpen.Error?.Message);
        await using (var session = okOpen.Value)
        {
            Assert.Equal(bigOgg, await ReadAllEntryAsync(session, new ArchiveEntryId(0), DefaultCtx));
        }

        // Wrong explicit scheme must return ProtectedResource.
        using var badSrc = new MemoryBinarySource(arc);
        var badKeys = new DictionaryKeyMaterialProvider();
        badKeys.Set("npa_scheme", wrongScheme.Title);
        var badOpen = await fmt.OpenAsync("voice.npa", badSrc, new OperationContext { Keys = badKeys });
        Assert.False(badOpen.IsSuccess);
        Assert.Equal(DiagnosticCode.ProtectedResource, badOpen.Error!.Code);

        // Explicit compact key syntax ("titleId:nameKey:orderHex") for Lamento add-key mode.
        var lamento = NitroSchemes.NpaSchemes.Single(s => s.TitleId == 9);
        byte[] lamentoScript = Encoding.ASCII.GetBytes("lamento script payload test 1234567890");
        byte[] lamentoArc = BuildSyntheticNpa(0x10101010, 0x02020202, compressed: true, lamento,
            [("scene.nss", lamentoScript, true)]);
        using var lSrc = new MemoryBinarySource(lamentoArc);
        var lKeys = new DictionaryKeyMaterialProvider();
        lKeys.Set("npa_key", $"{lamento.TitleId}:0x{lamento.NameKey:X8}:{Convert.ToHexString(lamento.Order)}");
        var lOpen = await fmt.OpenAsync("lamento.npa", lSrc, new OperationContext { Keys = lKeys });
        Assert.True(lOpen.IsSuccess, lOpen.Error?.Message);
        await using (var ls = lOpen.Value)
        {
            Assert.Equal(lamentoScript, await ReadAllEntryAsync(ls, new ArchiveEntryId(0), DefaultCtx));
        }
    }

    [Fact]
    public async Task Npa_RejectsTruncatedZlibUnsafePathAndLimits()
    {
        var muramasa = NitroSchemes.NpaSchemes.Single(s => s.Title == "Muramasa");
        var fmt = new NitroPlusNpaArchiveFormat();

        byte[] payload = Encoding.ASCII.GetBytes(new string('Z', 128));
        byte[] truncArc = BuildSyntheticNpa(0x22334455, 0x00001235, compressed: true, muramasa,
            [("bad.nss", payload, true)], truncateFirstZlib: true);
        using (var src = new MemoryBinarySource(truncArc))
        {
            var keys = new DictionaryKeyMaterialProvider();
            keys.Set("npa_scheme", "Muramasa");
            var res = await fmt.OpenAsync("trunc.npa", src, new OperationContext { Keys = keys });
            Assert.False(res.IsSuccess);
        }

        byte[] traversalArc = BuildSyntheticNpa(0x22334455, 0x00001235, compressed: false, null,
            [("../evil.txt", [1, 2, 3], false)]);
        using (var src = new MemoryBinarySource(traversalArc))
        {
            var res = await fmt.OpenAsync("evil.npa", src, DefaultCtx);
            Assert.False(res.IsSuccess);
        }

        byte[] validArc = BuildSyntheticNpa(0x22334455, 0x00001235, compressed: true, muramasa,
            [("ok.nss", payload, true)]);
        using (var cnt = new CountingBinarySource(validArc))
        {
            Assert.False(fmt.Probe("ok.npa", cnt, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(cnt.TotalBytesRead <= 1);
        }

        using (var src = new MemoryBinarySource(validArc))
        {
            var keys = new DictionaryKeyMaterialProvider();
            keys.Set("npa_scheme", "Muramasa");
            var open = await fmt.OpenAsync("ok.npa", src, new OperationContext { Keys = keys });
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var tight = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 32 } };
            var read = await session.OpenEntrySourceAsync(new ArchiveEntryId(0), tight);
            Assert.False(read.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, read.Error!.Code);
        }
    }

    [Fact]
    public async Task Npa_H2_RawImageFallbackReconcilesSizeAndEnforcesMaxExtractionBytes()
    {
        var fmt = new NitroPlusNpaArchiveFormat();
        // Raw PNG inside a compressed NPA archive, then tamper directory unpackedSize to a smaller value (16).
        byte[] rawPng = new byte[120];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(rawPng, 0);
        for (int i = 8; i < rawPng.Length; i++) rawPng[i] = (byte)i;

        byte[] arc = BuildSyntheticNpa(0x12345678, 0x00023457, compressed: true, scheme: null,
            [("cg/raw.png", rawPng, false)]);
        // Directory record: int32 nameLen + nameBytes + byte type + int32 folderId + uint32 relOff + uint32 size + uint32 unpackedSize.
        int dirSize = BinaryPrimitives.ReadInt32LittleEndian(arc.AsSpan(37));
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(41 + dirSize - 4), 16u);

        using var src = new MemoryBinarySource(arc);
        var open = await fmt.OpenAsync("rawimg.npa", src, DefaultCtx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(DefaultCtx)) entries.Add(e);
        Assert.Single(entries);
        Assert.Equal(rawPng.Length, entries[0].UnpackedSize);

        var tight = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 32 } };
        var rejected = await session.OpenEntrySourceAsync(entries[0].Id, tight);
        Assert.False(rejected.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, rejected.Error!.Code);

        Assert.Equal(rawPng, await ReadAllEntryAsync(session, entries[0].Id, DefaultCtx));
    }

    #endregion

    #region Nitroplus NPK2

    private static byte[] EncryptAesCbc(byte[] plain, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(plain, 0, plain.Length);
    }

    private static byte[] BuildSyntheticNpk2(byte[] key, byte[] iv, (string Name, byte[] Data, bool Compress)[] files)
    {
        var rawPayloads = new List<(string Name, byte[] Unpacked, List<(byte[] Enc, uint RawLen, uint UnpackedLen)> Segs)>();
        int indexPlainLen = 0;

        foreach (var (name, data, compress) in files)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            var segs = new List<(byte[], uint, uint)>();
            if (data.Length > 0)
            {
                byte[] body = compress ? CompressDeflate(data) : data;
                if (compress && body.Length >= data.Length) body = data;
                byte[] enc = EncryptAesCbc(body, key, iv);
                segs.Add((enc, (uint)body.Length, (uint)data.Length));
            }
            indexPlainLen += 3 + nameBytes.Length + 4 + 32 + 4 + segs.Count * 20;
            rawPayloads.Add((name, data, segs));
        }

        int paddedIndexLen = ((indexPlainLen / 16) + 1) * 16;
        using var arcMs = new MemoryStream();
        arcMs.Write(new byte[0x20 + paddedIndexLen]);

        using var idxMs = new MemoryStream();
        using var idxBw = new BinaryWriter(idxMs, Encoding.ASCII, leaveOpen: true);

        foreach (var (name, unpacked, segs) in rawPayloads)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            idxBw.Write((byte)0);
            idxBw.Write((ushort)nameBytes.Length);
            idxBw.Write(nameBytes);
            idxBw.Write((uint)unpacked.Length);
            idxBw.Write(SHA256.HashData(unpacked));
            idxBw.Write(segs.Count);
            foreach (var (enc, rawLen, unpLen) in segs)
            {
                long segOff = arcMs.Position;
                arcMs.Write(enc);
                idxBw.Write(segOff);
                idxBw.Write((uint)enc.Length);
                idxBw.Write(rawLen);
                idxBw.Write(unpLen);
            }
        }

        byte[] encIndex = EncryptAesCbc(idxMs.ToArray(), key, iv);
        Assert.Equal(paddedIndexLen, encIndex.Length);

        byte[] archive = arcMs.ToArray();
        "NPK2"u8.CopyTo(archive);
        archive[4] = 1;
        iv.CopyTo(archive.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(0x18), files.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(0x1C), (uint)encIndex.Length);
        encIndex.CopyTo(archive.AsSpan(0x20));
        return archive;
    }

    [Fact]
    public async Task Npk2_AutoMatchesKnownKeySupportsExplicitKeyAndRejectsWrongKeyAndLimits()
    {
        var fmt = new NitroPlusNpkArchiveFormat();
        byte[] knownKey = NitroSchemes.NpkKeys["Sonicomi"];
        byte[] iv = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Nitroplus NPK2 deflate test! ", 10)));
        byte[] raw = [0xDE, 0xAD, 0xBE, 0xEF, 0x42];

        byte[] arc = BuildSyntheticNpk2(knownKey, iv,
        [
            ("script/main.nut", text, true),
            ("data/raw.bin", raw, false)
        ]);

        using (var src = new MemoryBinarySource(arc))
        {
            Assert.True(fmt.Probe("data.npk", src, DefaultCtx.Limits).IsMatch);
            var open = await fmt.OpenAsync("data.npk", src, DefaultCtx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            Assert.Equal("Sonicomi", session.Metadata["npk.keyTitle"]);
            Assert.Equal(text, await ReadAllEntryAsync(session, new ArchiveEntryId(0), DefaultCtx));
            Assert.Equal(raw, await ReadAllEntryAsync(session, new ArchiveEntryId(1), DefaultCtx));

            var tight = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 32 } };
            var over = await session.OpenEntrySourceAsync(new ArchiveEntryId(0), tight);
            Assert.False(over.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, over.Error!.Code);
        }

        // Custom explicit hex key.
        byte[] customKey = Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 5)).ToArray();
        byte[] customArc = BuildSyntheticNpk2(customKey, iv, [("a.txt", text, true)]);
        using (var src = new MemoryBinarySource(customArc))
        {
            var missing = await fmt.OpenAsync("c.npk", src, DefaultCtx);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, missing.Error!.Code);

            var bad = new DictionaryKeyMaterialProvider();
            bad.Set("npk_key", Convert.ToHexString(knownKey));
            var badOpen = await fmt.OpenAsync("c.npk", src, new OperationContext { Keys = bad });
            Assert.False(badOpen.IsSuccess);
            Assert.Equal(DiagnosticCode.ProtectedResource, badOpen.Error!.Code);

            var good = new DictionaryKeyMaterialProvider();
            good.Set("npk_key", Convert.ToHexString(customKey));
            var okOpen = await fmt.OpenAsync("c.npk", src, new OperationContext { Keys = good });
            Assert.True(okOpen.IsSuccess, okOpen.Error?.Message);
            await using var s = okOpen.Value;
            Assert.Equal(text, await ReadAllEntryAsync(s, new ArchiveEntryId(0), DefaultCtx));
        }

        // Unsafe path rejected during index parse.
        byte[] evilArc = BuildSyntheticNpk2(knownKey, iv, [("../escape.txt", raw, false)]);
        using (var src = new MemoryBinarySource(evilArc))
        {
            var open = await fmt.OpenAsync("evil.npk", src, DefaultCtx);
            Assert.False(open.IsSuccess);
        }

        using (var cnt = new CountingBinarySource(arc))
        {
            Assert.False(fmt.Probe("data.npk", cnt, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(cnt.TotalBytesRead <= 1);
        }
    }

    [Fact]
    public async Task Npk2_M9_EnforcesOutputPlusDoubleEncryptedSegmentBudget()
    {
        var fmt = new NitroPlusNpkArchiveFormat();
        byte[] knownKey = NitroSchemes.NpkKeys["Sonicomi"];
        byte[] iv = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] payload = Enumerable.Range(0, 100).Select(i => (byte)(i + 1)).ToArray();

        // Raw segment: unpacked=100, aligned AES-CBC=112 -> output(100) + enc(112) + dec(112) = 324.
        byte[] arc = BuildSyntheticNpk2(knownKey, iv, [("data/item.bin", payload, false)]);
        using var src = new MemoryBinarySource(arc);
        var open = await fmt.OpenAsync("m9.npk", src, DefaultCtx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        // 250 allows output + 1*aligned (212), but must reject output + 2*aligned (324).
        var tight = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 250 } };
        var over = await session.OpenEntrySourceAsync(new ArchiveEntryId(0), tight);
        Assert.False(over.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, over.Error!.Code);

        var exact = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 324 } };
        Assert.Equal(payload, await ReadAllEntryAsync(session, new ArchiveEntryId(0), exact));
    }

    #endregion

    #region Eushully ALF

    // Minimal valid Okumura LZSS literal-only encoder (ring fill 0x00, initPos 0xFEE, LSB flags).
    private static byte[] EncodeLzssLiterals(byte[] input)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < input.Length; i += 8)
        {
            int count = Math.Min(8, input.Length - i);
            byte flags = (byte)((1 << count) - 1);
            ms.WriteByte(flags);
            ms.Write(input, i, count);
        }
        return ms.ToArray();
    }

    private static byte[] BuildEushullyIndex(
        string magic8,
        int headerOffset,
        bool isUnicode,
        string[] arcNames,
        (string Name, int ArcId, uint Offset, uint Size)[] entries,
        byte[]? trailingBytes = null)
    {
        int arcField = isUnicode ? 0x200 : 0x100;
        int nameField = isUnicode ? 0x80 : 0x40;
        Encoding enc = isUnicode ? Wide : Sjis;

        using var bodyMs = new MemoryStream();
        using var bw = new BinaryWriter(bodyMs, Encoding.ASCII, leaveOpen: true);
        bw.Write(arcNames.Length);
        foreach (string arc in arcNames)
        {
            byte[] buf = new byte[arcField];
            byte[] encoded = enc.GetBytes(arc);
            encoded.CopyTo(buf.AsSpan(0, encoded.Length));
            bw.Write(buf);
        }
        bw.Write(entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            var (name, arcId, offset, size) = entries[i];
            byte[] buf = new byte[nameField];
            byte[] encoded = enc.GetBytes(name);
            encoded.CopyTo(buf.AsSpan(0, encoded.Length));
            bw.Write(buf);
            bw.Write(arcId);
            bw.Write(i);
            bw.Write(offset);
            bw.Write(size);
        }
        if (trailingBytes is not null)
            bw.Write(trailingBytes);

        byte[] packed = EncodeLzssLiterals(bodyMs.ToArray());
        byte[] header = new byte[headerOffset + 4 + packed.Length];
        byte[] sigBytes = isUnicode ? Wide.GetBytes(magic8) : Encoding.ASCII.GetBytes(magic8);
        sigBytes.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(headerOffset), (uint)packed.Length);
        packed.CopyTo(header.AsSpan(headerOffset + 4));
        return header;
    }

    [Fact]
    public async Task Eushully_S4IndexAndDirectAlfAndS5UnicodeAndCompanionLookup()
    {
        var fmt = new EushullyAlfArchiveFormat();
        byte[] payloadA = "SYS4450 \x01\x00\x00\x00hello"u8.ToArray();
        byte[] payloadB = "OggS-audio-test-bytes"u8.ToArray();
        byte[] alfData = new byte[payloadA.Length + payloadB.Length];
        payloadA.CopyTo(alfData);
        payloadB.CopyTo(alfData.AsSpan(payloadA.Length));

        // S4IC index with trailing engine config bytes (like real SYS4INI.BIN).
        byte[] s4ic = BuildEushullyIndex("S4IC450 ", 0x134, isUnicode: false,
            ["DATA1.ALF"],
            [
                ("SYSTEM4.BIN", 0, 0, (uint)payloadA.Length),
                ("@", 0, 0, 0),
                ("BGM001.OGG", 0, (uint)payloadA.Length, (uint)payloadB.Length)
            ],
            trailingBytes: [0xF4, 0, 0, 0, 0, 0, 0, 0]);

        var companions = new DictCompanionResolver(new Dictionary<string, byte[]>
        {
            ["SYS4INI.BIN"] = s4ic,
            ["DATA1.ALF"] = alfData
        });
        var ctx = new OperationContext { CompanionResolver = companions };

        // 1. Open SYS4INI.BIN directly and extract via companion DATA1.ALF.
        using (var iniSrc = new MemoryBinarySource(s4ic))
        {
            Assert.True(fmt.Probe("SYS4INI.BIN", iniSrc, DefaultCtx.Limits).IsMatch);
            var open = await fmt.OpenAsync("SYS4INI.BIN", iniSrc, ctx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var list = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(ctx)) list.Add(e);
            Assert.Equal(2, list.Count); // "@" placeholder skipped
            Assert.Equal("DATA1.ALF/SYSTEM4.BIN", list[0].NormalizedPath);
            Assert.Equal(payloadA, await ReadAllEntryAsync(session, list[0].Id, ctx));
            Assert.Equal(payloadB, await ReadAllEntryAsync(session, list[1].Id, ctx));
        }

        // 2. Open APPEND01_0.ALF directly and locate companion APPEND01.AAI (S4AC).
        byte[] s4ac = BuildEushullyIndex("S4AC485 ", 0x114, isUnicode: false,
            ["APPEND01_0.ALF"],
            [("$1$AUTORUN.BIN", 0, 0, (uint)payloadA.Length)]);
        var appendResolver = new DictCompanionResolver(new Dictionary<string, byte[]>
        {
            ["APPEND01.AAI"] = s4ac
        });
        using (var alfSrc = new MemoryBinarySource(alfData))
        {
            Assert.True(fmt.Probe("APPEND01_0.ALF", alfSrc, DefaultCtx.Limits).IsMatch);
            var open = await fmt.OpenAsync("APPEND01_0.ALF", alfSrc, new OperationContext { CompanionResolver = appendResolver });
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            Assert.Equal(payloadA, await ReadAllEntryAsync(session, new ArchiveEntryId(0), DefaultCtx));
        }

        // 3. S5IC UTF-16LE index.
        byte[] s5ic = BuildEushullyIndex("S5IC500 ", 0x224, isUnicode: true,
            ["DATA1.ALF"],
            [("スクリプト.BIN", 0, 0, (uint)payloadA.Length)]);
        using (var s5Src = new MemoryBinarySource(s5ic))
        {
            Assert.True(fmt.Probe("SYS5INI.BIN", s5Src, DefaultCtx.Limits).IsMatch);
            var open = await fmt.OpenAsync("SYS5INI.BIN", s5Src, ctx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(ctx)) entries.Add(e);
            Assert.Single(entries);
            Assert.Equal("DATA1.ALF/スクリプト.BIN", entries[0].NormalizedPath);
        }
    }

    [Fact]
    public async Task Eushully_RejectsRandomBinUnsafePathAndEnforcesLimits()
    {
        var fmt = new EushullyAlfArchiveFormat();
        byte[] random = new byte[1024];
        new Random(7).NextBytes(random);
        using (var randSrc = new MemoryBinarySource(random))
            Assert.False(fmt.Probe("random.bin", randSrc, DefaultCtx.Limits).IsMatch);

        // Script data (e.g. ORGANIZE.BIN / SHOP.BIN) shares the "SYS4nnn " prefix but is not an index.
        byte[] sys4Script = [.. "SYS4450 "u8, .. new byte[64]];
        using (var scriptSrc = new MemoryBinarySource(sys4Script))
            Assert.False(fmt.Probe("ORGANIZE.BIN", scriptSrc, DefaultCtx.Limits).IsMatch);

        byte[] s4ic = BuildEushullyIndex("S4IC450 ", 0x134, isUnicode: false,
            ["DATA1.ALF"],
            [("SYSTEM4.BIN", 0, 0, 16)]);
        using (var cnt = new CountingBinarySource(s4ic))
        {
            Assert.False(fmt.Probe("SYS4INI.BIN", cnt, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(cnt.TotalBytesRead <= 1);
        }

        byte[] badPath = BuildEushullyIndex("S4AC450 ", 0x114, isUnicode: false,
            ["APPEND01.ALF"],
            [("../escape.bin", 0, 0, 16)]);
        using (var badSrc = new MemoryBinarySource(badPath))
        {
            Assert.False((await fmt.OpenAsync("APPEND01.AAI", badSrc, DefaultCtx)).IsSuccess);
        }

        // Truncated LZSS backreference (flag=0 with only 1 byte).
        Assert.ThrowsAny<Exception>(() =>
            EushullyAlfArchiveFormat.DecompressLzssBounded([0x00, 0x12], DefaultCtx.Limits, CancellationToken.None));

        // Memory budget exceeded.
        Assert.Throws<FormatFailure>(() =>
            EushullyAlfArchiveFormat.DecompressLzssBounded(
                EncodeLzssLiterals(new byte[128]),
                new ResourceLimits { MaxMemoryCacheBytes = 64 },
                CancellationToken.None));

        // M8: Packed index larger than MaxMemoryCacheBytes (but <= MaxIndexBytes) rejected before read.
        int packedLen = BinaryPrimitives.ReadInt32LittleEndian(s4ic.AsSpan(0x134));
        using (var iniSrc = new CountingBinarySource(s4ic))
        {
            var tightCache = new OperationContext
            {
                Limits = new ResourceLimits { MaxIndexBytes = 1024 * 1024, MaxMemoryCacheBytes = Math.Max(1, packedLen - 1) }
            };
            var res = await fmt.OpenAsync("SYS4INI.BIN", iniSrc, tightCache);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
            Assert.True(iniSrc.TotalBytesRead <= 0x134 + 4);
        }

        // M8: DecompressLzssBounded enforces packed + 2 * unpacked <= MaxMemoryCacheBytes.
        byte[] raw80 = new byte[80];
        byte[] packed80 = EncodeLzssLiterals(raw80); // 90 bytes
        Assert.Throws<FormatFailure>(() =>
            EushullyAlfArchiveFormat.DecompressLzssBounded(
                packed80,
                new ResourceLimits { MaxMemoryCacheBytes = packed80.Length + raw80.Length },
                CancellationToken.None));
        byte[] okOut = EushullyAlfArchiveFormat.DecompressLzssBounded(
            packed80,
            new ResourceLimits { MaxMemoryCacheBytes = packed80.Length + raw80.Length * 2L },
            CancellationToken.None);
        Assert.Equal(raw80, okOut);
    }

    #endregion

    #region CRIWARE CPK

    private static byte[] EncryptUtf(byte[] plain)
    {
        byte[] outBuf = new byte[plain.Length];
        ushort m = 0x655F;
        const ushort t = 0x4115;
        for (int i = 0; i < plain.Length; i++)
        {
            outBuf[i] = (byte)(plain[i] ^ (m & 0xFF));
            m = unchecked((ushort)(m * t));
        }
        return outBuf;
    }

    private static byte[] BuildUtfTable(
        string tableName,
        (string Name, byte Type, byte Storage, object? ConstVal)[] columns,
        object?[][] rows,
        bool encrypt = false)
    {
        var strPool = new MemoryStream();
        var dataPool = new MemoryStream();
        int AddString(string s)
        {
            int off = (int)strPool.Position;
            byte[] b = Encoding.UTF8.GetBytes(s);
            strPool.Write(b);
            strPool.WriteByte(0);
            return off;
        }
        (int Off, int Len) AddData(byte[] d)
        {
            int off = (int)dataPool.Position;
            dataPool.Write(d);
            return (off, d.Length);
        }

        int tableNameOff = AddString(tableName);
        int[] colNameOffs = columns.Select(c => AddString(c.Name)).ToArray();

        static int ValueSize(byte type) => type switch
        {
            0 or 1 => 1,
            2 or 3 => 2,
            4 or 5 or 8 or 10 => 4,
            6 or 7 or 9 or 11 => 8,
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };

        void WriteVal(BinaryWriter bw, byte type, object? val)
        {
            Span<byte> buf = stackalloc byte[8];
            switch (type)
            {
                case 0: bw.Write(Convert.ToByte(val)); break;
                case 2: BinaryPrimitives.WriteUInt16BigEndian(buf, Convert.ToUInt16(val)); bw.Write(buf[..2]); break;
                case 4: BinaryPrimitives.WriteUInt32BigEndian(buf, Convert.ToUInt32(val)); bw.Write(buf[..4]); break;
                case 6: BinaryPrimitives.WriteUInt64BigEndian(buf, Convert.ToUInt64(val)); bw.Write(buf[..8]); break;
                case 10:
                    int so = AddString((string)(val ?? string.Empty));
                    BinaryPrimitives.WriteInt32BigEndian(buf, so);
                    bw.Write(buf[..4]);
                    break;
                case 11:
                    var (dOff, dLen) = AddData((byte[])(val ?? Array.Empty<byte>()));
                    BinaryPrimitives.WriteInt32BigEndian(buf, dOff);
                    BinaryPrimitives.WriteInt32BigEndian(buf[4..], dLen);
                    bw.Write(buf[..8]);
                    break;
                default: throw new NotSupportedException($"Type {type}");
            }
        }

        using var schemaMs = new MemoryStream();
        Span<byte> tmp = stackalloc byte[4];
        using (var sbw = new BinaryWriter(schemaMs, Encoding.ASCII, leaveOpen: true))
        {
            for (int i = 0; i < columns.Length; i++)
            {
                var (_, type, storage, constVal) = columns[i];
                sbw.Write((byte)(storage | type));
                BinaryPrimitives.WriteInt32BigEndian(tmp, colNameOffs[i]);
                sbw.Write(tmp);
                if (storage == 0x30)
                    WriteVal(sbw, type, constVal);
            }
        }

        int rowLen = columns.Where(c => c.Storage == 0x50).Sum(c => ValueSize(c.Type));
        using var rowsMs = new MemoryStream();
        using (var rbw = new BinaryWriter(rowsMs, Encoding.ASCII, leaveOpen: true))
        {
            foreach (var row in rows)
            {
                for (int c = 0; c < columns.Length; c++)
                {
                    if (columns[c].Storage == 0x50)
                        WriteVal(rbw, columns[c].Type, row[c]);
                }
            }
        }

        byte[] schema = schemaMs.ToArray();
        byte[] rowBytes = rowsMs.ToArray();
        byte[] strBytes = strPool.ToArray();
        byte[] dataBytes = dataPool.ToArray();

        int rowsOff = 24 + schema.Length;
        int strOff = rowsOff + rowBytes.Length;
        int dataOff = strOff + strBytes.Length;
        int tableSize = dataOff + dataBytes.Length;

        byte[] result = new byte[8 + tableSize];
        "@UTF"u8.CopyTo(result);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4), (uint)tableSize);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(8), rowsOff);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(12), strOff);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(16), dataOff);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(20), tableNameOff);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(24), (ushort)columns.Length);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(26), (ushort)rowLen);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(28), (uint)rows.Length);
        schema.CopyTo(result.AsSpan(8 + 24));
        rowBytes.CopyTo(result.AsSpan(8 + rowsOff));
        strBytes.CopyTo(result.AsSpan(8 + strOff));
        dataBytes.CopyTo(result.AsSpan(8 + dataOff));

        return encrypt ? EncryptUtf(result) : result;
    }

    private static byte[] WrapCpkPacket(string magic4, byte[] utfBytes)
    {
        byte[] pkt = new byte[16 + utfBytes.Length];
        Encoding.ASCII.GetBytes(magic4).CopyTo(pkt);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4), 0xFF);
        BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(8), (ulong)utfBytes.Length);
        utfBytes.CopyTo(pkt.AsSpan(16));
        return pkt;
    }

    // Minimal valid CRILAYLA encoder emitting literal bytes (reversed MSB-first bitstream + trailing 0x100 header).
    private static byte[] EncodeCrilaylaLiterals(byte[] plaintext)
    {
        Assert.True(plaintext.Length >= 0x100);
        int bodyLen = plaintext.Length - 0x100;
        var bitStream = new List<int>();
        void PushBits(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                bitStream.Add((value >> i) & 1);
        }

        for (int i = bodyLen - 1; i >= 0; i--)
        {
            PushBits(0, 1);
            PushBits(plaintext[0x100 + i], 8);
        }

        int byteCount = (bitStream.Count + 7) / 8;
        byte[] compReversed = new byte[byteCount];
        for (int i = 0; i < bitStream.Count; i++)
        {
            int byteIdx = i / 8;
            int bitPos = 7 - (i % 8);
            if (bitStream[i] != 0)
                compReversed[byteIdx] |= (byte)(1 << bitPos);
        }
        Array.Reverse(compReversed);

        byte[] output = new byte[0x10 + compReversed.Length + 0x100];
        "CRILAYLA"u8.CopyTo(output);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8), (uint)bodyLen);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12), (uint)compReversed.Length);
        compReversed.CopyTo(output.AsSpan(0x10));
        plaintext.AsSpan(0, 0x100).CopyTo(output.AsSpan(0x10 + compReversed.Length));
        return output;
    }

    [Fact]
    public async Task Cpk_PlainAndEncryptedUtfTocEtocAndCrilaylaAndItoc()
    {
        var fmt = new CriwareCpkArchiveFormat();
        byte[] rawFile = "CRID-movie-header-sample"u8.ToArray();
        byte[] criPlain = new byte[0x120];
        for (int i = 0; i < criPlain.Length; i++) criPlain[i] = (byte)(i * 3 + 1);
        byte[] criPacked = EncodeCrilaylaLiterals(criPlain);

        foreach (bool encrypted in new[] { false, true })
        {
            const ulong contentOff = 0x800;
            byte[] tocUtf = BuildUtfTable("CpkTocInfo",
            [
                ("DirName", 10, 0x30, "movies"),
                ("FileName", 10, 0x50, null),
                ("FileSize", 4, 0x50, null),
                ("ExtractSize", 4, 0x50, null),
                ("FileOffset", 6, 0x50, null),
                ("ID", 4, 0x50, null)
            ],
            [
                [null, "op.usm", (uint)rawFile.Length, (uint)rawFile.Length, 0UL, 0u],
                [null, "script.bin", (uint)criPacked.Length, (uint)criPlain.Length, 0x100UL, 1u]
            ], encrypt: encrypted);
            byte[] tocPkt = WrapCpkPacket("TOC ", tocUtf);

            byte[] etocUtf = BuildUtfTable("CpkEtocInfo",
            [
                ("UpdateDateTime", 6, 0x50, null),
                ("LocalDir", 10, 0x50, null)
            ],
            [
                [123456UL, "src/movies"],
                [789012UL, "src/scripts"],
                [999999UL, ""]
            ], encrypt: encrypted);
            byte[] etocPkt = WrapCpkPacket("ETOC", etocUtf);

            ulong tocOff = contentOff + 0x100UL + (ulong)criPacked.Length;
            ulong etocOff = tocOff + (ulong)tocPkt.Length;

            byte[] hdrUtf = BuildUtfTable("CpkHeader",
            [
                ("ContentOffset", 6, 0x50, null),
                ("TocOffset", 6, 0x50, null),
                ("TocSize", 6, 0x50, null),
                ("EtocOffset", 6, 0x50, null),
                ("Files", 4, 0x50, null)
            ],
            [[contentOff, tocOff, (ulong)tocPkt.Length, etocOff, 2u]], encrypt: encrypted);
            byte[] hdrPkt = WrapCpkPacket("CPK ", hdrUtf);

            byte[] cpk = new byte[(int)etocOff + etocPkt.Length];
            hdrPkt.CopyTo(cpk);
            rawFile.CopyTo(cpk.AsSpan((int)contentOff));
            criPacked.CopyTo(cpk.AsSpan((int)contentOff + 0x100));
            tocPkt.CopyTo(cpk.AsSpan((int)tocOff));
            etocPkt.CopyTo(cpk.AsSpan((int)etocOff));

            using var src = new MemoryBinarySource(cpk);
            Assert.True(fmt.Probe("test.cpk", src, DefaultCtx.Limits).IsMatch);

            var open = await fmt.OpenAsync("test.cpk", src, DefaultCtx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(DefaultCtx)) entries.Add(e);
            Assert.Equal(2, entries.Count);
            Assert.Equal("movies/op.usm", entries[0].NormalizedPath);
            Assert.Equal("src/movies", entries[0].Metadata!["cpk.localDir"]);
            Assert.Equal("movies/script.bin", entries[1].NormalizedPath);

            Assert.Equal(rawFile, await ReadAllEntryAsync(session, entries[0].Id, DefaultCtx));
            Assert.Equal(criPlain, await ReadAllEntryAsync(session, entries[1].Id, DefaultCtx));

            // CRILAYLA memory budget enforced.
            var tight = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 128 } };
            var over = await session.OpenEntrySourceAsync(entries[1].Id, tight);
            Assert.False(over.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, over.Error!.Code);
        }

        // ITOC-only CPK (DataL + DataH + Align).
        byte[] dataL = BuildUtfTable("CpkItocL",
            [("ID", 2, 0x50, null), ("FileSize", 2, 0x50, null), ("ExtractSize", 2, 0x50, null)],
            [[(ushort)0, (ushort)rawFile.Length, (ushort)rawFile.Length]]);
        byte[] dataH = BuildUtfTable("CpkItocH",
            [("ID", 2, 0x50, null), ("FileSize", 4, 0x50, null), ("ExtractSize", 4, 0x50, null)],
            [[(ushort)1, (uint)criPacked.Length, (uint)criPlain.Length]]);
        byte[] itocUtf = BuildUtfTable("CpkItocInfo",
            [("DataL", 11, 0x50, null), ("DataH", 11, 0x50, null)],
            [[dataL, dataH]]);
        byte[] itocPkt = WrapCpkPacket("ITOC", itocUtf);

        const ulong align = 64;
        const ulong itocContentOff = 0x200;
        const ulong secondOff = itocContentOff + align;
        ulong itocOff = secondOff + (ulong)criPacked.Length;
        byte[] itocHdr = WrapCpkPacket("CPK ", BuildUtfTable("CpkHeader",
            [("ContentOffset", 6, 0x50, null), ("ItocOffset", 6, 0x50, null), ("Align", 2, 0x50, null), ("TocOffset", 6, 0x50, null)],
            [[itocContentOff, itocOff, (ushort)align, ulong.MaxValue]]));

        byte[] itocCpk = new byte[(int)itocOff + itocPkt.Length];
        itocHdr.CopyTo(itocCpk);
        rawFile.CopyTo(itocCpk.AsSpan((int)itocContentOff));
        criPacked.CopyTo(itocCpk.AsSpan((int)secondOff));
        itocPkt.CopyTo(itocCpk.AsSpan((int)itocOff));

        using (var src = new MemoryBinarySource(itocCpk))
        {
            var open = await fmt.OpenAsync("itoc.cpk", src, DefaultCtx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            Assert.Equal(rawFile, await ReadAllEntryAsync(session, new ArchiveEntryId(0), DefaultCtx));
            Assert.Equal(criPlain, await ReadAllEntryAsync(session, new ArchiveEntryId(1), DefaultCtx));
        }
    }

    [Fact]
    public async Task Cpk_RejectsEvbUnsafePathTruncatedCrilaylaAndMaxProbeBytes()
    {
        var fmt = new CriwareCpkArchiveFormat();
        byte[] evbFake = new byte[128];
        "EVB\0"u8.CopyTo(evbFake);
        using (var evbSrc = new MemoryBinarySource(evbFake))
            Assert.False(fmt.Probe("game.cpk", evbSrc, DefaultCtx.Limits).IsMatch);

        byte[] tocUtf = BuildUtfTable("CpkTocInfo",
            [("FileName", 10, 0x50, null), ("FileSize", 4, 0x50, null), ("FileOffset", 6, 0x50, null)],
            [["../evil.bin", 4u, 0UL]]);
        byte[] tocPkt = WrapCpkPacket("TOC ", tocUtf);
        byte[] hdrPkt = WrapCpkPacket("CPK ", BuildUtfTable("CpkHeader",
            [("ContentOffset", 6, 0x50, null), ("TocOffset", 6, 0x50, null)],
            [[0x200UL, 0x204UL]]));
        byte[] evilCpk = new byte[0x204 + tocPkt.Length];
        hdrPkt.CopyTo(evilCpk);
        tocPkt.CopyTo(evilCpk.AsSpan(0x204));
        using (var src = new MemoryBinarySource(evilCpk))
            Assert.False((await fmt.OpenAsync("evil.cpk", src, DefaultCtx)).IsSuccess);

        using (var cnt = new CountingBinarySource(evilCpk))
        {
            Assert.False(fmt.Probe("evil.cpk", cnt, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(cnt.TotalBytesRead <= 1);
        }

        byte[] truncCri = EncodeCrilaylaLiterals(new byte[0x120]);
        truncCri[0x10] ^= 0xFF; // corrupt bitstream byte
        BinaryPrimitives.WriteUInt32LittleEndian(truncCri.AsSpan(12), 2u); // truncate compressed stream length
        Assert.ThrowsAny<Exception>(() =>
            CriwareCpkArchiveFormat.DecompressCrilayla(truncCri, 0x120, DefaultCtx.Limits, CancellationToken.None));
    }

    [Fact]
    public async Task Cpk_H1_CompactConstantColumnsAndCellBudgetEnforcement()
    {
        var fmt = new CriwareCpkArchiveFormat();
        byte[] payload = "abc"u8.ToArray();

        // 1. Many constant columns (64) + high row count (512) succeeds compactly without per-row dictionary bloat.
        var cols = new List<(string Name, byte Type, byte Storage, object? ConstVal)>
        {
            ("FileName", 10, 0x50, null),
            ("FileSize", 4, 0x30, (uint)payload.Length),
            ("ExtractSize", 4, 0x30, (uint)payload.Length),
            ("FileOffset", 6, 0x30, 0UL)
        };
        for (int c = 0; c < 64; c++)
            cols.Add(($"Const{c}", 10, 0x30, "shared_constant_value"));

        object?[][] rows = Enumerable.Range(0, 512).Select(i =>
        {
            var r = new object?[cols.Count];
            r[0] = $"f_{i:D4}.bin";
            return r;
        }).ToArray();

        byte[] tocPkt = WrapCpkPacket("TOC ", BuildUtfTable("CpkTocInfo", cols.ToArray(), rows));
        const ulong contentOff = 0x100;
        ulong tocOff = contentOff + 0x100;
        byte[] hdrPkt = WrapCpkPacket("CPK ", BuildUtfTable("CpkHeader",
            [("ContentOffset", 6, 0x50, null), ("TocOffset", 6, 0x50, null)],
            [[contentOff, tocOff]]));

        byte[] cpk = new byte[(int)tocOff + tocPkt.Length];
        hdrPkt.CopyTo(cpk);
        payload.CopyTo(cpk.AsSpan((int)contentOff));
        tocPkt.CopyTo(cpk.AsSpan((int)tocOff));

        using (var src = new MemoryBinarySource(cpk))
        {
            var open = await fmt.OpenAsync("const.cpk", src, DefaultCtx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            int count = 0;
            await foreach (var _ in session.EnumerateEntriesAsync(DefaultCtx)) count++;
            Assert.Equal(512, count);
        }

        // 2. Per-row cell budget rejects rowCount * perRowCols * 16 > Min(MaxIndexBytes, MaxMemoryCacheBytes).
        // 512 rows * 1 per-row column * 16 bytes = 8192 bytes; set MaxMemoryCacheBytes = 4096.
        using (var src = new MemoryBinarySource(cpk))
        {
            var tight = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = 4096 } };
            var res = await fmt.OpenAsync("const.cpk", src, tight);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
        }
    }

    #endregion
}
