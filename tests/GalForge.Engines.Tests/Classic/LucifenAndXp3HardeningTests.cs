using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace GalForge.Engines.Tests.Classic;

public sealed class LucifenAndXp3HardeningTests
{
    private sealed class TestTrieNode
    {
        public SortedDictionary<byte, TestTrieNode> Children { get; } = [];
        public int? EntryIndex { get; set; }
    }

    private const uint DefaultBaseKey1 = 0xA5B9AC6Bu;
    private const uint DefaultBaseKey2 = 0x9A639DE5u;
    private const byte DefaultContentXor = 0x5D;
    private const uint DefaultRotatePattern = 0x31746285u;

    private static (uint Key1, uint Key2) DeriveLpkKeys(string baseName, uint base1, uint base2, uint fk1 = 0, uint fk2 = 0)
    {
        byte[] name = Encoding.ASCII.GetBytes(baseName.ToUpperInvariant());
        uint key1 = base1, key2 = base2;
        for (int b = 0, e = name.Length - 1; e >= 0; ++b, --e)
        {
            key1 ^= name[e];
            key2 ^= name[b];
            key1 = BitOperations.RotateRight(key1, 7);
            key2 = BitOperations.RotateLeft(key2, 7);
        }

        return (key1 ^ fk1, key2 ^ fk2);
    }

    private static void XorEntry(byte[] data, int len, uint key, uint rotatePattern)
    {
        uint pattern = rotatePattern;
        for (int i = 0; i < len / 4; i++)
        {
            int pos = i * 4;
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), v);
            pattern = BitOperations.RotateRight(pattern, 4);
            key = BitOperations.RotateLeft(key, (int)pattern);
        }
    }

    private static void XorIndex(byte[] data, int len, uint key, uint rotatePattern)
    {
        uint pattern = rotatePattern;
        for (int i = 0; i < len / 4; i++)
        {
            int pos = i * 4;
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), v);
            pattern = BitOperations.RotateLeft(pattern, 4);
            key = BitOperations.RotateRight(key, (int)pattern);
        }
    }

    private static void EncryptWhole(byte[] data, byte contentXor)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte rot = (byte)((data[i] >> 4) | (data[i] << 4));
            data[i] = (byte)(rot ^ contentXor);
        }
    }

    // Minimal valid Okumura LZSS encoder (FrameSize=0x1000, FrameInitPos=0xFEE, bit 1=literal, bit 0=back-ref).
    private static byte[] CompressLzss(byte[] input)
    {
        var frame = new byte[0x1000];
        int framePos = 0x0FEE;
        var outBuf = new List<byte>();
        int src = 0;

        while (src < input.Length)
        {
            int flagPos = outBuf.Count;
            outBuf.Add(0);
            byte flags = 0;
            for (int bit = 0; bit < 8 && src < input.Length; bit++)
            {
                int bestLen = 0, bestOff = 0;
                int maxLen = Math.Min(18, input.Length - src);
                if (maxLen >= 3)
                {
                    // Search a small recent window for repeating data.
                    for (int dist = 1; dist <= 64; dist++)
                    {
                        int off = (framePos - dist) & 0x0FFF;
                        int len = 0;
                        while (len < maxLen && frame[(off + len) & 0x0FFF] == input[src + len])
                        {
                            // Avoid reading past framePos before write in synthetic encoder.
                            if (((off + len) & 0x0FFF) == framePos) break;
                            len++;
                        }
                        if (len > bestLen)
                        {
                            bestLen = len;
                            bestOff = off;
                            if (len == maxLen) break;
                        }
                    }
                }

                if (bestLen >= 3)
                {
                    outBuf.Add((byte)(bestOff & 0xFF));
                    outBuf.Add((byte)(((bestOff >> 4) & 0xF0) | (bestLen - 3)));
                    for (int i = 0; i < bestLen; i++)
                    {
                        frame[framePos] = input[src++];
                        framePos = (framePos + 1) & 0x0FFF;
                    }
                }
                else
                {
                    flags |= (byte)(1 << bit);
                    byte b = input[src++];
                    outBuf.Add(b);
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0x0FFF;
                }
            }

            outBuf[flagPos] = flags;
        }

        return outBuf.ToArray();
    }

    private static byte[] BuildLpk(
        string archiveBaseName,
        string entryName,
        byte[] logicalBody,
        byte[]? prefix = null,
        bool isEncrypted = false,
        bool isPacked = false,
        bool wholeCrypt = false,
        bool isPatchBypass = false,
        uint base1 = DefaultBaseKey1,
        uint base2 = DefaultBaseKey2,
        byte contentXor = DefaultContentXor,
        uint rotatePattern = DefaultRotatePattern,
        uint fk1 = 0,
        uint fk2 = 0)
    {
        var (key1, key2) = DeriveLpkKeys(archiveBaseName, base1, base2, fk1, fk2);
        byte[] stored = (byte[])logicalBody.Clone();
        if (isEncrypted) XorEntry(stored, Math.Min(stored.Length, 0x100), key1, rotatePattern);
        if (wholeCrypt && !isPatchBypass) EncryptWhole(stored, contentXor);
        byte[] payload = isPacked ? CompressLzss(stored) : stored;

        byte[] nameBytes = Encoding.ASCII.GetBytes(entryName);
        byte[] prefixBytes = prefix ?? [];

        // Build linear trie for a single filename using 16-bit offsets.
        var trie = new List<byte>();
        for (int i = 0; i < nameBytes.Length; i++)
        {
            trie.Add(1); // 1 child in node
            trie.Add(nameBytes[i]);
            trie.Add(0); // relative offset to next node = 0 (immediately follows)
            trie.Add(0);
        }
        trie.Add(1); // leaf node
        trie.Add(0); // terminal letter
        trie.Add(0); // entry index 0 (u16 LE)
        trie.Add(0);

        // Compute provisional index length to determine data offset.
        int entrySize = isPacked ? 13 : 9;
        var indexHeader = new List<byte>();
        indexHeader.AddRange(I(1)); // entry count
        indexHeader.Add((byte)prefixBytes.Length);
        indexHeader.AddRange(prefixBytes);
        indexHeader.Add(0); // indexWidth = 2 bytes
        indexHeader.AddRange(I(trie.Count));
        indexHeader.AddRange(trie);

        int indexLen = indexHeader.Count + entrySize;
        int dataOffset = 8 + indexLen;

        var entryRec = new List<byte>();
        if ((entrySize & 1) != 0) entryRec.Add(0); // flag
        entryRec.AddRange(BitConverter.GetBytes((uint)dataOffset));
        entryRec.AddRange(BitConverter.GetBytes((uint)payload.Length));
        if (isPacked) entryRec.AddRange(BitConverter.GetBytes((uint)logicalBody.Length));

        byte[] index = [.. indexHeader, .. entryRec];
        byte flags = 0x02; // Flag1
        if (isEncrypted) flags |= 0x04;
        if (isPacked) flags |= 0x08;
        if (wholeCrypt) flags |= 0x10;

        XorIndex(index, index.Length, key2, rotatePattern);
        uint code = ((uint)flags << 24) | ((uint)index.Length & 0xFFFFFFu);
        return [.. "LPK1"u8, .. BitConverter.GetBytes(code ^ key2), .. index, .. payload];
    }

    private static byte[] BuildLpkWithEntries(string archiveBaseName, params (string Name, byte[] Body)[] entries)
    {
        var root = new TestTrieNode();
        for (int entryIndex = 0; entryIndex < entries.Length; entryIndex++)
        {
            TestTrieNode node = root;
            foreach (byte value in Encoding.ASCII.GetBytes(entries[entryIndex].Name))
            {
                if (!node.Children.TryGetValue(value, out var child))
                {
                    child = new TestTrieNode();
                    node.Children.Add(value, child);
                }
                node = child;
            }
            node.EntryIndex = entryIndex;
        }

        var trie = new List<byte>();
        WriteTrieNode(root, trie);

        const int entrySize = 9;
        var index = new List<byte>();
        index.AddRange(I(entries.Length));
        index.Add(0); // No prefix.
        index.Add(0); // Two-byte trie offsets.
        index.AddRange(I(trie.Count));
        index.AddRange(trie);

        int dataOffset = 8 + index.Count + entries.Length * entrySize;
        int nextOffset = dataOffset;
        foreach (var entry in entries)
        {
            index.Add(0); // Entry flag.
            index.AddRange(BitConverter.GetBytes((uint)nextOffset));
            index.AddRange(BitConverter.GetBytes((uint)entry.Body.Length));
            nextOffset += entry.Body.Length;
        }

        var (_, key2) = DeriveLpkKeys(archiveBaseName, DefaultBaseKey1, DefaultBaseKey2);
        byte[] encryptedIndex = index.ToArray();
        XorIndex(encryptedIndex, encryptedIndex.Length, key2, DefaultRotatePattern);
        uint code = (0x02u << 24) | ((uint)encryptedIndex.Length & 0xFFFFFFu);
        return
        [
            .. "LPK1"u8,
            .. BitConverter.GetBytes(code ^ key2),
            .. encryptedIndex,
            .. entries.SelectMany(entry => entry.Body)
        ];
    }

    private static void WriteTrieNode(TestTrieNode node, List<byte> output)
    {
        var edges = node.Children.Select(pair => (Letter: pair.Key, Child: (TestTrieNode?)pair.Value, EntryIndex: -1))
            .ToList();
        if (node.EntryIndex is { } entryIndex)
        {
            edges.Add((0, null, entryIndex));
            edges.Sort((left, right) => left.Letter.CompareTo(right.Letter));
        }

        output.Add((byte)edges.Count);
        var offsetFields = new int[edges.Count];
        for (int i = 0; i < edges.Count; i++)
        {
            output.Add(edges[i].Letter);
            offsetFields[i] = output.Count;
            output.Add(0);
            output.Add(0);
        }

        for (int i = 0; i < edges.Count; i++)
        {
            var edge = edges[i];
            int relativeOrEntryIndex;
            if (edge.Child is not null)
            {
                int childStart = output.Count;
                relativeOrEntryIndex = childStart - (offsetFields[i] + 2);
            }
            else
            {
                relativeOrEntryIndex = edge.EntryIndex;
            }
            output[offsetFields[i]] = (byte)relativeOrEntryIndex;
            output[offsetFields[i] + 1] = (byte)(relativeOrEntryIndex >> 8);

            if (edge.Child is not null) WriteTrieNode(edge.Child, output);
        }
    }

    private sealed class SingleFileResolver(string expectedName, byte[] content) : ICompanionResolver
    {
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>([expectedName]);

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            if (string.Equals(referencePath, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(content)));
            }

            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "Missing."));
        }
    }

    private sealed class MultiFileResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            if (files.TryGetValue(referencePath, out byte[]? content))
            {
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(content)));
            }

            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "Missing."));
        }
    }

    [Fact]
    public async Task LucifenLpkOpensDirectAndExtractsLzssWholeCryptEncryptedPrefixedEntry()
    {
        byte[] prefix = "PFX:"u8.ToArray();
        byte[] body = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("LucifenLPKTestData!", 20)));
        Assert.True(body.Length > 0x100);

        byte[] lpk = BuildLpk("DATA", "sub/hello.txt", body, prefix: prefix, isEncrypted: true, isPacked: true, wholeCrypt: true);
        var format = new LucifenLpkArchiveFormat();
        using var src = new MemoryBinarySource(lpk);
        Assert.True(format.Probe("DATA.LPK", src, Default.Limits).IsMatch);

        var open = await format.OpenAsync("DATA.LPK", src, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        var entry = Assert.Single(entries);
        Assert.Equal("sub/hello.txt", entry.NormalizedPath);

        var read = await session.OpenEntrySourceAsync(entry.Id, Default);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var entrySrc = read.Value;
        byte[] expected = [.. prefix, .. body];
        Assert.Equal(expected, await entrySrc.ReadAllBytesBoundedAsync(10_000));

        // PATCH.LPK disables WholeCrypt flag even when bit 0x10 is set.
        byte[] patchLpk = BuildLpk("PATCH", "p.txt", body, isEncrypted: false, isPacked: false, wholeCrypt: true, isPatchBypass: true);
        using var patchSrc = new MemoryBinarySource(patchLpk);
        await using var patchSession = (await format.OpenAsync("PATCH.LPK", patchSrc, Default)).Value;
        using var patchData = (await patchSession.OpenEntrySourceAsync(new(0), Default)).Value;
        Assert.Equal(body, await patchData.ReadAllBytesBoundedAsync(10_000));

        // Custom lpk_scheme JSON override works and rejects bad scheme.
        byte[] customLpk = BuildLpk("CUST", "c.txt", body, base1: 0x11223344u, base2: 0x55667788u, contentXor: 0x2A, rotatePattern: 0x12345678u, wholeCrypt: true);
        using var customSrc = new MemoryBinarySource(customLpk);
        Assert.Equal(DiagnosticCode.KeyRequired, (await format.OpenAsync("CUST.LPK", customSrc, Default)).Error!.Code);
        Assert.Equal(DiagnosticCode.ProtectedResource, (await format.OpenAsync("CUST.LPK", customSrc, With("lpk_scheme", "{}"))).Error!.Code);
        var okCustom = await format.OpenAsync(
            "CUST.LPK",
            customSrc,
            With("lpk_scheme", """{"baseKey1":"0x11223344","baseKey2":"0x55667788","contentXor":"0x2A","rotatePattern":"0x12345678"}"""));
        Assert.True(okCustom.IsSuccess, okCustom.Error?.Message);
        await using var customSession = okCustom.Value;
        using var customData = (await customSession.OpenEntrySourceAsync(new(0), Default)).Value;
        Assert.Equal(body, await customData.ReadAllBytesBoundedAsync(10_000));
    }

    [Fact]
    public async Task LucifenLpkKeepsValidEntriesWhenAnotherEntryExtendsPastEndOfFile()
    {
        byte[] lpk = BuildLpkWithEntries(
            "DATA",
            ("good.txt", "valid-payload"u8.ToArray()),
            ("truncated.elg", "truncated-payload"u8.ToArray()));
        Array.Resize(ref lpk, lpk.Length - 3);

        var diagnostics = new ListDiagnosticSink();
        var context = new OperationContext { Diagnostics = diagnostics };
        var format = new LucifenLpkArchiveFormat();
        using var source = new MemoryBinarySource(lpk);
        var opened = await format.OpenAsync("DATA.LPK", source, context);

        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var item in session.EnumerateEntriesAsync(context)) entries.Add(item);
        Assert.Equal(2, entries.Count);
        var unavailable = Assert.Single(entries, item => item.OriginalName == "truncated.elg");
        Assert.Equal(ArchiveEntryCapabilities.None, unavailable.Capabilities);
        var valid = Assert.Single(entries, item => item.OriginalName == "good.txt");
        Assert.NotEqual(ArchiveEntryCapabilities.None, valid.Capabilities);

        var validResult = await session.OpenEntrySourceAsync(valid.Id, context);
        Assert.True(validResult.IsSuccess, validResult.Error?.Message);
        using (var validSource = validResult.Value)
        {
            Assert.Equal("valid-payload"u8.ToArray(), await validSource.ReadAllBytesBoundedAsync(1024));
        }

        var result = await session.OpenEntrySourceAsync(unavailable.Id, context);
        Assert.False(result.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, result.Error!.Code);
        Assert.Contains("extends beyond archive bounds", result.Error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostics.Snapshot(), d =>
            d.Severity == DiagnosticSeverity.Warning &&
            d.Message.Contains("不可提取", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LucifenLpkAutoDerivesKeyFromCompanionScriptLpkGameInit()
    {
        const uint fk1 = 0x13572468u;
        const uint fk2 = 0x24681357u;

        // Construct SOB0 payload with the 29-word pattern referencing "CHR.LPK\0".
        // At base bp (wordBase + 0), choose p[2] = 0x100, p[21] = 0x140 => nameIdx = bp + 0x40 + 0x34 = bp + 0x74.
        byte[] patternWords = new byte[29 * 4];
        static void SetWord(byte[] buf, int idx, uint val) => BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(idx * 4, 4), val);
        SetWord(patternWords, 0, 0x28u);
        SetWord(patternWords, 1, 0u);
        SetWord(patternWords, 2, 0x100u);
        SetWord(patternWords, 3, 8u);
        SetWord(patternWords, 4, 1u);
        SetWord(patternWords, 5, 8u);
        SetWord(patternWords, 6, 1u);
        SetWord(patternWords, 7, 8u);
        SetWord(patternWords, 8, fk1);
        SetWord(patternWords, 9, 8u);
        SetWord(patternWords, 10, fk2);
        SetWord(patternWords, 11, 5u);
        SetWord(patternWords, 17, 0x28u);
        SetWord(patternWords, 18, 0u);
        SetWord(patternWords, 19, 1u);
        SetWord(patternWords, 20, 8u);
        SetWord(patternWords, 21, 0x140u);
        SetWord(patternWords, 22, 8u);
        SetWord(patternWords, 23, 0xFFFFFFFFu);
        SetWord(patternWords, 24, 8u);
        SetWord(patternWords, 25, 1u);
        SetWord(patternWords, 26, 8u);
        SetWord(patternWords, 27, 1u);
        SetWord(patternWords, 28, 5u);

        byte[] sob = [.. "SOB0"u8, .. I(0), .. I(patternWords.Length), .. I(0), .. patternWords, .. "CHR.LPK\0"u8];
        byte[] scriptLpk = BuildLpk("SCRIPT", "gameinit.sob", sob);
        byte[] chrPayload = "LucifenDerivedOk"u8.ToArray();
        byte[] chrLpk = BuildLpk("CHR", "note.txt", chrPayload, isEncrypted: true, fk1: fk1, fk2: fk2);

        var format = new LucifenLpkArchiveFormat();
        using var chrSrc = new MemoryBinarySource(chrLpk);

        // Without companion resolver -> KeyRequired.
        var missing = await format.OpenAsync("CHR.LPK", chrSrc, Default);
        Assert.False(missing.IsSuccess);
        Assert.Equal(DiagnosticCode.KeyRequired, missing.Error!.Code);
        Assert.Equal("lpk_scheme", Assert.Single(missing.Error.Requirement!.RequiredParameters).KeyName);

        // With SCRIPT.LPK companion -> auto-derives keys and opens cleanly.
        var ctx = Default.WithCompanionResolver(new SingleFileResolver("SCRIPT.LPK", scriptLpk));
        var opened = await format.OpenAsync("CHR.LPK", chrSrc, ctx);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        using var entry = (await session.OpenEntrySourceAsync(new(0), ctx)).Value;
        Assert.Equal(chrPayload, await entry.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task LucifenLpkAutoDerivesKeysFromCompanionWhiteScriptAndExeGuid()
    {
        const string guid = "{D728FA98-265F-4cdf-87F7-9A069CDB2B68}";
        const uint fk1 = 0x13572468u;
        const uint fk2 = 0x24681357u;

        static uint GuidChunk(string g, int index)
            => (uint)(g[index * 4] | (g[index * 4 + 1] << 8) | (g[index * 4 + 2] << 16) | (g[index * 4 + 3] << 24));
        static byte[] U(uint value) => BitConverter.GetBytes(value);
        static void WriteAt(List<byte> buf, int offset, uint value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            for (int i = 0; i < 4; i++) buf[offset + i] = bytes[i];
        }

        // Build a minimal white04-style SOB0 script:
        //   image = [code padding][".lpk\0" + names][7 relocated string pointers][7 raw key pairs][trailer]
        // The key pairs are masked with the same GUID slices as the game EXE.
        string[] names = ["data", "voice", "se", "bgm", "pic", "chr", "sys"];
        const int codeSize = 0x40;
        var image = new List<byte>();
        image.AddRange(new byte[codeSize]);
        image.AddRange(".lpk\0"u8.ToArray());
        var nameOffsets = new List<int>();
        foreach (string name in names)
        {
            nameOffsets.Add(image.Count);
            image.AddRange(Encoding.ASCII.GetBytes(name));
            image.Add(0);
        }
        int pointerSlots = image.Count;
        image.AddRange(new byte[4 * names.Length]);
        int blobStart = image.Count;
        image.AddRange(new byte[8 * names.Length]);
        image.AddRange(new byte[4]);

        for (int slot = 0; slot < names.Length; slot++)
        {
            string name = names[names.Length - 1 - slot]; // script order: sys, chr, pic, bgm, se, voice, data
            (int c1, int c2) = name switch
            {
                "sys" or "se" => (3, 1),
                "chr" or "voice" => (2, 8),
                "pic" or "data" => (7, 5),
                "bgm" => (0, 6),
                _ => throw new InvalidOperationException()
            };
            uint aux1 = name == "bgm" ? fk1 : 0u;
            uint aux2 = name == "bgm" ? fk2 : 0u;
            uint raw1 = aux1 ^ GuidChunk(guid, c1);
            uint raw2 = aux2 ^ GuidChunk(guid, c2);
            WriteAt(image, blobStart + 8 * slot, raw1);
            WriteAt(image, blobStart + 8 * slot + 4, raw2);
        }

        // Relocations: engine vars / native calls / user vars / library offsets / image offsets.
        var reloc = new List<byte>();
        reloc.AddRange(U(0)); // EngineVariable
        reloc.AddRange(U(0)); // NativeFunction
        reloc.AddRange(U(0)); // UserVariable
        reloc.AddRange(U(0)); // LibraryOffset
        reloc.AddRange(U((uint)names.Length)); // ImageOffset
        for (int i = 0; i < names.Length; i++)
        {
            reloc.AddRange(U((uint)(pointerSlots + 4 * i)));
            reloc.AddRange(U((uint)nameOffsets[names.Length - 1 - i]));
        }
        reloc.AddRange(U(0)); // trailer

        byte[] sob =
        [
            .. "SOB0"u8,
            .. U((uint)reloc.Count),
            .. reloc,
            .. U(codeSize),
            .. U((uint)image.Count),
            .. image
        ];

        byte[] scriptLpk = BuildLpk("SCRIPT", "white04.sob", sob);
        byte[] payload = "LucifenWhiteScriptOk"u8.ToArray();
        byte[] bgmLpk = BuildLpk("BGM", "bgm.ogg", payload, isEncrypted: true, fk1: fk1, fk2: fk2);
        var format = new LucifenLpkArchiveFormat();
        using var bgmSrc = new MemoryBinarySource(bgmLpk);

        // Without the game EXE (no GUID) the white-script fallback cannot derive keys.
        var withoutExe = await format.OpenAsync("BGM.LPK", bgmSrc, Default.WithCompanionResolver(
            new MultiFileResolver(new Dictionary<string, byte[]> { ["SCRIPT.LPK"] = scriptLpk })));
        Assert.False(withoutExe.IsSuccess);
        Assert.Equal(DiagnosticCode.KeyRequired, withoutExe.Error!.Code);

        // With SCRIPT.LPK + EXE carrying the GUID, keys are derived and the archive opens.
        byte[] exe = [.. "MZ"u8, .. new byte[16], .. Encoding.ASCII.GetBytes(guid), .. new byte[16]];
        var ctx = Default.WithCompanionResolver(new MultiFileResolver(new Dictionary<string, byte[]>
        {
            ["SCRIPT.LPK"] = scriptLpk,
            ["GAME.EXE"] = exe
        }));
        var opened = await format.OpenAsync("BGM.LPK", bgmSrc, ctx);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        using var entry = (await session.OpenEntrySourceAsync(new(0), ctx)).Value;
        Assert.Equal(payload, await entry.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task LucifenLpkUsesBuiltInKnownKeysWhenGameInitOmitsThem()
    {
        // Ore-tachi ni Tsubasa wa Nai AfterStory DATA.LPK key pair (UBTL/Lucifen-Tools).
        const uint fk1 = 541253156u;
        const uint fk2 = 1466430324u;
        byte[] payload = "LucifenBuiltInKeyOk"u8.ToArray();
        byte[] lpk = BuildLpk("DATA", "bg.txt", payload, isEncrypted: true, fk1: fk1, fk2: fk2);

        var format = new LucifenLpkArchiveFormat();
        using var src = new MemoryBinarySource(lpk);
        var opened = await format.OpenAsync("DATA.LPK", src, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        using var entry = (await session.OpenEntrySourceAsync(new(0), Default)).Value;
        Assert.Equal(payload, await entry.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task ElgImageDecoderDecodes8Bit24BitAnd32BitWithOffsets()
    {
        var decoder = new ElgImageDecoder();

        // 1) 8-bit type 0 (2x1): palette entry 0 = BGR(30,20,10,0), entry 1 = BGR(90,80,70,0).
        var pal = new List<byte> { 0x07 }; // 8 literal bytes: entries 0 and 1
        pal.AddRange([30, 20, 10, 0, 90, 80, 70, 0]);
        pal.Add(0x40 | 0x20 | 0x03); // extended fill: ((3 << 8) + 252 + 35) = 1055? Wait: 1024-8 = 1016 bytes => 0x03<<8 + 0xD5 + 35 = 768+213+35=1016.
        pal.Add(0xD5);
        pal.Add(0x00);
        pal.Add(0xFF); // end palette
        pal.AddRange([0x01, 0x00, 0x01, 0xFF]); // indices: 0, 1
        byte[] elg8 = [.. "ELG"u8, 8, 2, 0, 1, 0, .. pal];
        using (var s8 = new MemoryBinarySource(elg8))
        {
            Assert.True(decoder.Probe("a.elg", s8, Default.Limits).IsMatch);
            using var res = (await decoder.DecodeAsync("a.elg", s8, Default)).Value;
            Assert.Equal([10, 20, 30, 255, 70, 80, 90, 255], res.Images[0].Pixels);
        }

        // 2) 24-bit type 1 (2x1) with offsets (-5, 12).
        byte[] elg24 =
        [
            .. "ELG"u8, 1, 24,
            .. BitConverter.GetBytes((short)-5),
            .. BitConverter.GetBytes((short)12),
            2, 0, 1, 0,
            0x01, 30, 20, 10, 90, 80, 70, 0xFF
        ];
        using (var s24 = new MemoryBinarySource(elg24))
        {
            using var res = (await decoder.DecodeAsync("b.elg", s24, Default)).Value;
            Assert.Equal(-5, res.Images[0].OffsetX);
            Assert.Equal(12, res.Images[0].OffsetY);
            Assert.Equal([10, 20, 30, 255, 70, 80, 90, 255], res.Images[0].Pixels);
        }

        // 3) 32-bit type 2 (2x2) with metadata skip block, offsets (3, -7), 2D back-ref, and alpha plane.
        byte[] elg32 =
        [
            .. "ELG"u8, 2, 32,
            2, 0, 2, 0,
            .. BitConverter.GetBytes((short)3),
            .. BitConverter.GetBytes((short)-7),
            1, .. I(6), 0xAA, 0xBB, // metadata block (size=6 => skip 2 bytes)
            0, // end metadata blocks
            0x01, 10, 20, 30, 40, 50, 60, // top row BGR: (30,20,10), (60,50,40)
            0xD0, // 2D back-ref y=1, x=0 => copy (30,20,10)
            0xD0, // 2D back-ref y=1, x=0 => copy (60,50,40)
            0xFF, // end RGBA
            0x03, 128, 200, 64, 255, // alpha plane: 4 literals
            0xFF // end alpha
        ];
        using (var s32 = new MemoryBinarySource(elg32))
        {
            using var res = (await decoder.DecodeAsync("c.elg", s32, Default)).Value;
            Assert.Equal(3, res.Images[0].OffsetX);
            Assert.Equal(-7, res.Images[0].OffsetY);
            Assert.Equal(
                [30, 20, 10, 128, 60, 50, 40, 200, 30, 20, 10, 64, 60, 50, 40, 255],
                res.Images[0].Pixels);
        }

        // Malformed metadata skip size (< 4) fails cleanly.
        byte[] badSkip = [.. "ELG"u8, 2, 32, 1, 0, 1, 0, 0, 0, 0, 0, 1, .. I(2)];
        using var badSrc = new MemoryBinarySource(badSkip);
        Assert.Equal(DiagnosticCode.MalformedData, (await decoder.DecodeAsync("bad.elg", badSrc, Default)).Error!.Code);
    }

    [Fact]
    public async Task Xp3HandlesHighBitSegmFlagsEliFAliasDecoyEntriesAndPaddedZlib()
    {
        static byte[] Chunk(string tag, byte[] data) => [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];

        byte[] payloadText = "HELLO!"u8.ToArray();
        uint payloadChecksum = Xp3SchemeValidator.Adler32(payloadText);
        byte[] paddedCompressedPayload = [.. Z(payloadText), 0xDE, 0xAD, 0xBE, 0xEF];
        byte[] plainPayload = "RAW"u8.ToArray();

        // Decoy entry with parent traversal path.
        byte[] decoyInfo = [.. I(0), .. L(3), .. L(3), .. BitConverter.GetBytes((ushort)12), .. Encoding.Unicode.GetBytes("decoy/../bad")];
        byte[] decoySegm = [.. I(0), .. L(19), .. L(3), .. L(3)];
        byte[] decoyFile = Chunk("File", [.. Chunk("info", decoyInfo), .. Chunk("segm", decoySegm)]);

        // Valid entry using high-bit compressed flag (0x80000001), oversized "info" length, mismatched totals, and eliF alias.
        byte[] realNameBytes = Encoding.Unicode.GetBytes("dummy.bin");
        byte[] oversizedInfoBody = [.. I(0), .. L(999), .. L(888), .. BitConverter.GetBytes((ushort)9), .. realNameBytes];
        byte[] oversizedInfoChunk = [.. "info"u8, .. L(oversizedInfoBody.Length + 40), .. oversizedInfoBody];
        byte[] realSegm = Chunk("segm", [.. BitConverter.GetBytes(0x80000001u), .. L(19), .. L(payloadText.Length), .. L(paddedCompressedPayload.Length)]);
        byte[] realAdlr = Chunk("adlr", BitConverter.GetBytes(payloadChecksum));
        byte[] realFile = Chunk("File", [.. realSegm, .. realAdlr, .. oversizedInfoChunk]);

        // Uncompressed entry with high flag bit (0x80000000).
        byte[] rawInfo = [.. I(0), .. L(plainPayload.Length), .. L(plainPayload.Length), .. BitConverter.GetBytes((ushort)7), .. Encoding.Unicode.GetBytes("raw.txt")];
        byte[] rawSegm = Chunk("segm", [.. BitConverter.GetBytes(0x80000000u), .. L(19 + paddedCompressedPayload.Length), .. L(plainPayload.Length), .. L(plainPayload.Length)]);
        byte[] rawFile = Chunk("File", [.. Chunk("info", rawInfo), .. rawSegm]);

        byte[] eliF = Chunk("eliF", [.. BitConverter.GetBytes(payloadChecksum), .. BitConverter.GetBytes((ushort)8), .. Encoding.Unicode.GetBytes("real.txt")]);

        // Append trailing < 12 padding bytes after index chunks.
        byte[] indexRaw = [.. eliF, .. decoyFile, .. realFile, .. rawFile, 0x00, 0x01, 0x02, 0x03];
        byte[] indexZ = [.. Z(indexRaw), 0xFA, 0xCE];
        long indexOffset = 19 + paddedCompressedPayload.Length + plainPayload.Length;
        byte[] xp3 =
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. L(indexOffset),
            .. paddedCompressedPayload,
            .. plainPayload,
            1, .. L(indexZ.Length), .. L(indexRaw.Length), .. indexZ
        ];

        var format = new Xp3ArchiveFormat();
        using var src = new MemoryBinarySource(xp3);
        var open = await format.OpenAsync("test.xp3", src, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        Assert.Equal(["real.txt", "raw.txt"], entries.Select(e => e.NormalizedPath).ToArray());

        using var realData = (await session.OpenEntrySourceAsync(entries[0].Id, Default)).Value;
        Assert.Equal(payloadText, await realData.ReadAllBytesBoundedAsync(1024));
        using var rawData = (await session.OpenEntrySourceAsync(entries[1].Id, Default)).Value;
        Assert.Equal(plainPayload, await rawData.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task Xp3ReportsKeyRequiredOnYuzusoftCustomEncryptedIndex()
    {
        var format = new Xp3ArchiveFormat();

        // Case A: non-standard index flags (0x02) -> KeyRequired instead of MalformedData.
        byte[] flagProtected =
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. L(19),
            0x02, .. L(0)
        ];
        using (var s1 = new MemoryBinarySource(flagProtected))
        {
            var r1 = await format.OpenAsync("limelight.xp3", s1, Default);
            Assert.False(r1.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, r1.Error!.Code);
        }

        // Case B: yuz: custom encrypted chunk with no plain File entries -> KeyRequired.
        byte[] yuzChunk = [.. "yuz:"u8, .. L(16), .. new byte[16]];
        byte[] yuzXp3 =
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. L(19),
            0x00, .. L(yuzChunk.Length), .. yuzChunk
        ];
        using (var s2 = new MemoryBinarySource(yuzXp3))
        {
            var r2 = await format.OpenAsync("bgimage.xp3", s2, Default);
            Assert.False(r2.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, r2.Error!.Code);
        }
    }
}
