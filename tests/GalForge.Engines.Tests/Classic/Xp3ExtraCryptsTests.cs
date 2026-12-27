using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GalForge.Core.Catalog;

namespace GalForge.Engines.Tests.Classic;

public sealed class Xp3ExtraCryptsTests
{
    private static readonly uint[] SyntheticControlBlock = Enumerable.Range(0, 0x400)
        .Select(static index => unchecked((uint)(index * 2654435761u) ^ 0x5A3C96E1u))
        .ToArray();

    private static readonly uint[] SyntheticYuzKey =
    [
        0x11223344u, 0x55667788u, 0x99AABBCCu, 0xDDEEFF00u, 0x13579BDFu, 0x2468ACE0u
    ];

    private static readonly byte[] SyntheticPlain =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        .. Enumerable.Range(0, 512).Select(static i => (byte)((i * 37 + 13) & 0xFF))
    ];

    private static readonly byte[] PlainStartupTjs =
        Encoding.ASCII.GetBytes("TJS2100\0<\x01\0\0DATA-synthetic-startup-tjs-content-0123456789abcdef");

    [Fact]
    public void Xcs2LoadsAllFiveKindsAndPreservesXcs1BackwardCompatibility()
    {
        using var xcs1 = new MemoryStream();
        using (var w = new BinaryWriter(xcs1, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("XCS1"u8);
            w.Write(1);
            WriteString(w, "legacy-cx");
            w.Write(0x1FFu);
            w.Write(0x40u);
            w.Write(new byte[] { 0, 1, 2 });
            w.Write(new byte[] { 0, 1, 2, 3, 4, 5 });
            w.Write(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 });
            w.Write((byte)1); // StartupTjsNotEncrypted
            w.Write((byte)1); // has control block
            foreach (uint word in SyntheticControlBlock) w.Write(word);
        }
        xcs1.Position = 0;
        IReadOnlyList<Xp3KnownCxScheme> legacy = Xp3KnownCxSchemes.LoadFromStream(xcs1);
        Xp3KnownCxScheme v1 = Assert.Single(legacy);
        Assert.Equal("legacy-cx", v1.Name);
        Assert.Equal(Xp3CxKind.Standard, v1.Kind);
        Assert.True(v1.StartupTjsNotEncrypted);
        Assert.False(v1.ObfuscatedIndex);
        Assert.True(v1.HasControlBlock);

        using var xcs2 = new MemoryStream();
        using (var w = new BinaryWriter(xcs2, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("XCS2"u8);
            w.Write(5);
            WriteXcs2Entry(w, "cx-std", Xp3CxKind.Standard, 0, null, 0, 0, false, false, true);
            WriteXcs2Entry(w, "cx-senren", Xp3CxKind.Senren, 0, null, 0, 0, false, false, true);
            WriteXcs2Entry(w, "cx-cabbage", Xp3CxKind.Cabbage, 0x92D68CA2u, null, 0, 0, false, false, true);
            WriteXcs2Entry(w, "cx-nana", Xp3CxKind.Nana, 0x92D68CA2u, SyntheticYuzKey, 0, 0, true, false, true);
            WriteXcs2Entry(w, "cx-riddle", Xp3CxKind.Riddle, 0x92D68CA2u, SyntheticYuzKey, 0x465836BBu, 0xA54F5410u, true, true, false);
        }
        xcs2.Position = 0;
        IReadOnlyList<Xp3KnownCxScheme> parsed = Xp3KnownCxSchemes.LoadFromStream(xcs2);
        Assert.Equal(5, parsed.Count);
        Assert.Equal(Xp3CxKind.Senren, parsed[1].Kind);
        Assert.Equal("sen:", parsed[1].NameSectionId);
        Assert.Equal(Xp3CxKind.Cabbage, parsed[2].Kind);
        Assert.Equal(0x92D68CA2u, parsed[2].RandomSeed);
        Assert.Equal("cbg:", parsed[2].NameSectionId);
        Assert.Equal(Xp3CxKind.Nana, parsed[3].Kind);
        Assert.Equal(SyntheticYuzKey, parsed[3].YuzKey);
        Assert.Equal("dls:", parsed[3].NameSectionId);
        Assert.Equal(Xp3CxKind.Riddle, parsed[4].Kind);
        Assert.Equal(0x465836BBu, parsed[4].RiddleKey1);
        Assert.Equal(0xA54F5410u, parsed[4].RiddleKey2);
        Assert.True(parsed[4].ObfuscatedIndex);
        Assert.False(parsed[4].HasControlBlock);
        Assert.Equal("plugin\\dummy.tpm", parsed[4].TpmFileName);
    }

    [Fact]
    public void XcsLoaderRejectsInvalidMagicAndTruncatedStream()
    {
        using var badMagic = new MemoryStream("NOPE\x01\0\0\0"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => Xp3KnownCxSchemes.LoadFromStream(badMagic));

        using var truncated = new MemoryStream("XCS2\x01\0\0\0\x04\0ab"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => Xp3KnownCxSchemes.LoadFromStream(truncated));
    }

    [Fact]
    public async Task AllFiveCxKindsRoundTripAndDifferByVariant()
    {
        var std = new Xp3KnownCxScheme(
            "std", 0x1FF, 0x37, [0, 1, 2], [2, 5, 3, 4, 1, 0], [0, 2, 3, 1, 5, 6, 4, 7],
            false, false, SyntheticControlBlock, "", Xp3CxKind.Standard);
        var senren = std with { Name = "senren", Kind = Xp3CxKind.Senren };
        var cabbage = std with { Name = "cabbage", Kind = Xp3CxKind.Cabbage, RandomSeed = 0x92D68CA2u };
        var nana = std with { Name = "nana", Kind = Xp3CxKind.Nana, RandomSeed = 0x92D68CA2u, YuzKey = SyntheticYuzKey };
        var riddle = std with
        {
            Name = "riddle",
            Kind = Xp3CxKind.Riddle,
            RandomSeed = 0x92D68CA2u,
            YuzKey = SyntheticYuzKey,
            RiddleKey1 = 0x465836BBu,
            RiddleKey2 = 0xA54F5410u
        };

        uint checksum = Xp3SchemeValidator.Adler32(SyntheticPlain);
        byte[] encStd = ApplyCopy(Xp3CryptoScheme.CreateKnownCxDec(std), SyntheticPlain, checksum);
        byte[] encSenren = ApplyCopy(Xp3CryptoScheme.CreateKnownCxDec(senren), SyntheticPlain, checksum);
        byte[] encCabbage = ApplyCopy(Xp3CryptoScheme.CreateKnownCxDec(cabbage), SyntheticPlain, checksum);
        byte[] encNana = ApplyCopy(Xp3CryptoScheme.CreateKnownCxDec(nana), SyntheticPlain, checksum);
        byte[] encRiddle = ApplyCopy(Xp3CryptoScheme.CreateKnownCxDec(riddle), SyntheticPlain, checksum);

        Assert.Equal(encStd, encSenren);
        Assert.NotEqual(encStd, encCabbage);
        Assert.Equal(encCabbage, encNana);
        Assert.NotEqual(encNana, encRiddle);

        // Verify JSON parsing for custom RiddleCxCrypt scheme + wrong riddleKey1 rejection.
        string riddleJson = JsonSerializer.Serialize(new
        {
            profile = "cxdec",
            kind = "riddle",
            mask = riddle.Mask,
            offset = riddle.Offset,
            prolog = riddle.Prolog.Select(b => (int)b).ToArray(),
            odd = riddle.Odd.Select(b => (int)b).ToArray(),
            even = riddle.Even.Select(b => (int)b).ToArray(),
            randomSeed = riddle.RandomSeed,
            yuzKey = riddle.YuzKey,
            riddleKey1 = riddle.RiddleKey1,
            riddleKey2 = riddle.RiddleKey2,
            controlBlock = SyntheticControlBlock
        });
        byte[] archive = BuildXp3([("startup.tjs", PlainStartupTjs, PlainStartupTjs, true), ("data.png", SyntheticPlain, encRiddle, true)]);
        using var source = new MemoryBinarySource(archive);
        Xp3ValidationPlan plan = (await Xp3SchemeValidator.LoadPlanAsync("riddle.xp3", source, new ResourceLimits())).Value;
        Assert.True(Xp3SchemeValidator.ValidateScheme(plan, riddleJson).IsStronglyVerified);

        string wrongKeyJson = riddleJson.Replace(riddle.RiddleKey1.ToString(), (riddle.RiddleKey1 ^ 1).ToString(), StringComparison.Ordinal);
        Assert.False(Xp3SchemeValidator.ValidateScheme(plan, wrongKeyJson).IsValid);

        // Open with valid scheme and confirm plaintext startup.tjs is preserved without corruption!
        var ctx = new OperationContext { Keys = Keys("xp3_cxdec_scheme", riddleJson) };
        await using var session = (await new Xp3ArchiveFormat().OpenAsync("riddle.xp3", source, ctx)).Value;
        var entries = await ReadAllEntriesAsync(session);
        Assert.Equal(2, entries.Count);
        Assert.Equal(PlainStartupTjs, await ReadEntryAsync(session, entries[0].Id, ctx));
        Assert.Equal(SyntheticPlain, await ReadEntryAsync(session, entries[1].Id, ctx));
    }

    [Fact]
    public async Task YuzNameTableRecoversRealFilenamesForSenrenNanaAndRiddle()
    {
        var riddle = new Xp3KnownCxScheme(
            "riddle", 0x1FF, 0x37, [0, 1, 2], [2, 5, 3, 4, 1, 0], [0, 2, 3, 1, 5, 6, 4, 7],
            true, false, SyntheticControlBlock, "", Xp3CxKind.Riddle, 0x92D68CA2u,
            SyntheticYuzKey, 0xAAAAAAAAu, 0x55555555u);
        var cxTransform = (Xp3CryptoScheme.CxDecTransform)Xp3CryptoScheme.CreateKnownCxDec(riddle);

        uint checksum = Xp3SchemeValidator.Adler32(SyntheticPlain);
        byte[] encData = ApplyCopy(cxTransform, SyntheticPlain, checksum);

        byte[] nameTableRaw = BuildYuzNameTable([(checksum, "cg/recovered_title.png")]);
        byte[] nameTableZlib = CompressZlib(nameTableRaw);
        byte[] nameTableEnc = (byte[])nameTableZlib.Clone();
        cxTransform.DecryptNameTablePrefix(nameTableEnc);

        byte[] archive = BuildXp3WithCustomSection(
            "yuz:",
            nameTableEnc,
            (uint)nameTableRaw.Length,
            [("0123456789abcdef0123456789abcdef", SyntheticPlain, encData, true)]);

        using var source = new MemoryBinarySource(archive);
        var format = new Xp3ArchiveFormat(cxTransform);
        await using var session = (await format.OpenAsync("riddle-names.xp3", source, new OperationContext())).Value;
        var entries = await ReadAllEntriesAsync(session);
        ArchiveEntry entry = Assert.Single(entries);
        Assert.Equal("cg/recovered_title.png", entry.NormalizedPath);
        Assert.Equal(SyntheticPlain, await ReadEntryAsync(session, entry.Id, new OperationContext()));
    }

    [Theory]
    [InlineData("{\"profile\":\"hash\"}")]
    [InlineData("{\"profile\":\"flyingshine\"}")]
    [InlineData("{\"profile\":\"poringsoft\"}")]
    [InlineData("{\"profile\":\"dieselmine\"}")]
    [InlineData("{\"profile\":\"applique\"}")]
    [InlineData("{\"profile\":\"natsupochi\"}")]
    [InlineData("{\"profile\":\"nephrite\"}")]
    [InlineData("{\"profile\":\"damegane\"}")]
    [InlineData("{\"profile\":\"sourire\"}")]
    [InlineData("{\"profile\":\"hibiki\"}")]
    [InlineData("{\"profile\":\"okiba\"}")]
    [InlineData("{\"profile\":\"seiten\"}")]
    [InlineData("{\"profile\":\"alteredpink\"}")]
    [InlineData("{\"profile\":\"honeycomb\"}")]
    [InlineData("{\"profile\":\"kano2\"}")]
    [InlineData("{\"profile\":\"miburo\"}")]
    [InlineData("{\"profile\":\"syangrilasmart\"}")]
    [InlineData("{\"profile\":\"smx\",\"mask\":3,\"keySeq\":[3,5,4,3,8]}")]
    [InlineData("{\"profile\":\"smile\",\"keyXor\":3505437307,\"firstXor\":123,\"zeroXor\":94}")]
    [InlineData("{\"profile\":\"puca\",\"hashTable\":[1,2,3],\"keyTable\":[11,22,33]}")]
    [InlineData("{\"profile\":\"nekoworks\",\"defaultKey\":[1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31]}")]
    [InlineData("{\"profile\":\"ninkiseiyuu\",\"key1\":7953573635333415499,\"key2\":12618520504104391278,\"key3\":16867801142055146094}")]
    public async Task NewNonCxSchemesRoundTripAndValidate(string schemeJson)
    {
        IXp3Transform transform = Xp3CryptoScheme.Parse(schemeJson);
        uint checksum = Xp3SchemeValidator.Adler32(SyntheticPlain);
        // Apply inverse for non-involutive transforms (flyingshine, dieselmine, seiten, ninkiseiyuu).
        byte[] encrypted = EncryptForTest(schemeJson, SyntheticPlain, checksum);

        byte[] archive = BuildXp3([("sample.png", SyntheticPlain, encrypted, true)]);
        using var source = new MemoryBinarySource(archive);
        Xp3ValidationPlan plan = (await Xp3SchemeValidator.LoadPlanAsync("extra.xp3", source, new ResourceLimits())).Value;
        Assert.True(Xp3SchemeValidator.ValidateScheme(plan, schemeJson).IsStronglyVerified);

        var ctx = new OperationContext { Keys = Keys("xp3_cxdec_scheme", schemeJson) };
        await using var session = (await new Xp3ArchiveFormat().OpenAsync("extra.xp3", source, ctx)).Value;
        var entries = await ReadAllEntriesAsync(session);
        Assert.Equal(SyntheticPlain, await ReadEntryAsync(session, entries[0].Id, ctx));
    }

    [Fact]
    public async Task MadoUsesModulo31NotMask1E()
    {
        const uint seed = 0x12345678u;
        IXp3Transform transform = Xp3CryptoScheme.CreateSeed("mado", seed);
        byte[] plain = Enumerable.Range(0, 128).Select(static i => (byte)(i * 19 + 7)).ToArray();
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] encrypted = ApplyCopy(transform, plain, checksum);

        // Compute expected key table independently using modulo 31.
        uint hash = (checksum ^ seed) & 0x7FFFFFFFu;
        hash = (hash << 31) | hash;
        byte[] table = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            table[i] = (byte)hash;
            hash = ((hash & 0xFFFFFFFEu) << 23) | (hash >> 8);
        }
        byte[] expected = plain.Select((b, i) => (byte)(b ^ table[i % 0x1F])).ToArray();
        Assert.Equal(expected, encrypted);

        // Verify wrong seed is rejected.
        byte[] archive = BuildXp3([("data.bin", plain, encrypted, true)]);
        using var source = new MemoryBinarySource(archive);
        Xp3ValidationPlan plan = (await Xp3SchemeValidator.LoadPlanAsync("mado.xp3", source, new ResourceLimits())).Value;
        Assert.True(Xp3SchemeValidator.ValidateScheme(plan, Xp3CryptoScheme.SerializeSeed("mado", seed)).IsStronglyVerified);
        Assert.False(Xp3SchemeValidator.ValidateScheme(plan, Xp3CryptoScheme.SerializeSeed("mado", seed ^ 1)).IsValid);
    }

    [Fact]
    public async Task HashAfterCryptSchemesVerifyCipherAdlerAndDecrypt()
    {
        // Fate
        byte[] fateEnc = (byte[])SyntheticPlain.Clone();
        IXp3Transform fate = Xp3CryptoScheme.Parse("""{"profile":"fate"}""");
        fate.Apply(fateEnc, 0);
        await VerifyHashAfterCryptAsync("fate.png", fateEnc, """{"profile":"fate"}""");

        // Mizukake (inverse: xor B6, xor 3 at 0x83, xor 1 at 0x3F82, inc at 0x103)
        byte[] mizuEnc = (byte[])SyntheticPlain.Clone();
        for (int i = 0; i < mizuEnc.Length; i++) mizuEnc[i] ^= 0xB6;
        if (mizuEnc.Length > 0x83) mizuEnc[0x83] ^= 3;
        if (mizuEnc.Length > 0x103) mizuEnc[0x103] = unchecked((byte)(mizuEnc[0x103] + 1));
        await VerifyHashAfterCryptAsync("mizu.png", mizuEnc, """{"profile":"mizukake"}""");

        // PuCaCrypt hashTable/keyTable direct hit test (non-fallback branch).
        uint hitHash = Xp3SchemeValidator.Adler32(SyntheticPlain);
        string pucaJson = JsonSerializer.Serialize(new
        {
            profile = "puca",
            hashTable = new[] { hitHash },
            keyTable = new[] { 0x5D }
        });
        byte[] pucaEnc = SyntheticPlain.Select(static b => (byte)(b ^ 0x5D)).ToArray();
        byte[] pucaArchive = BuildXp3([("hit.png", SyntheticPlain, pucaEnc, true)]);
        using var pucaSource = new MemoryBinarySource(pucaArchive);
        Xp3ValidationPlan pucaPlan = (await Xp3SchemeValidator.LoadPlanAsync("puca.xp3", pucaSource, new ResourceLimits())).Value;
        Assert.True(Xp3SchemeValidator.ValidateScheme(pucaPlan, pucaJson).IsStronglyVerified);

        // Tokidoki (.tjs full length vs .png 0x100 cap)
        byte[] tjsPlain = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("var greeting = 'hello tokidoki';\n", 16)));
        byte[] tjsEnc = (byte[])tjsPlain.Clone();
        var tokidoki = (Xp3CryptoScheme.Parse("""{"profile":"tokidoki"}""") as IXp3FileAwareTransform)!;
        tokidoki.ApplyFile(tjsEnc, 0, "script.tjs");
        byte[] tjsArchive = BuildXp3([("script.tjs", tjsEnc, tjsEnc, true)]);
        using var tjsSource = new MemoryBinarySource(tjsArchive);
        var tjsCtx = new OperationContext { Keys = Keys("xp3_cxdec_scheme", """{"profile":"tokidoki"}""") };
        await using var tjsSession = (await new Xp3ArchiveFormat().OpenAsync("tokidoki.xp3", tjsSource, tjsCtx)).Value;
        Assert.Equal(tjsPlain, await ReadEntryAsync(tjsSession, new ArchiveEntryId(0), tjsCtx));

        byte[] binEnc = (byte[])SyntheticPlain.Clone();
        tokidoki.ApplyFile(binEnc, 0, "data.bin");
        Assert.Equal(SyntheticPlain.AsSpan(0x100).ToArray(), binEnc.AsSpan(0x100).ToArray());
        Assert.NotEqual(SyntheticPlain.AsSpan(0, 0x100).ToArray(), binEnc.AsSpan(0, 0x100).ToArray());
    }

    [Fact]
    public async Task PlaintextStartupAloneDoesNotAcceptWrongCipherAndNoCryptOpensAllPlaintext()
    {
        uint checksum = Xp3SchemeValidator.Adler32(SyntheticPlain);
        byte[] encrypted = (byte[])SyntheticPlain.Clone();
        for (int i = 0; i < encrypted.Length; i++) encrypted[i] ^= 0xA3;

        byte[] mixedArchive = BuildXp3([
            ("startup.tjs", PlainStartupTjs, PlainStartupTjs, true),
            ("real.png", SyntheticPlain, encrypted, true)
        ]);
        using var mixedSource = new MemoryBinarySource(mixedArchive);
        Xp3ValidationPlan mixedPlan = (await Xp3SchemeValidator.LoadPlanAsync("mixed.xp3", mixedSource, new ResourceLimits())).Value;
        Assert.False(Xp3SchemeValidator.ValidateScheme(mixedPlan, """{"profile":"hash"}""").IsValid);
        Assert.Empty(Xp3SchemeValidator.FindKeylessSchemes(mixedPlan));

        byte[] plainArchive = BuildXp3([
            ("AppConfig.tjs", PlainStartupTjs, PlainStartupTjs, true),
            ("image.png", SyntheticPlain, SyntheticPlain, true)
        ]);
        using var plainSource = new MemoryBinarySource(plainArchive);
        Xp3ValidationPlan plainPlan = (await Xp3SchemeValidator.LoadPlanAsync("plain.xp3", plainSource, new ResourceLimits())).Value;
        Assert.Contains("""{"profile":"nocrypt"}""", Xp3SchemeValidator.FindKeylessSchemes(plainPlan));
        await using var opened = (await new Xp3ArchiveFormat().OpenAsync("plain.xp3", plainSource, new OperationContext())).Value;
        Assert.Equal(SyntheticPlain, await ReadEntryAsync(opened, new ArchiveEntryId(1), new OperationContext()));
    }

    [Fact]
    public void BundledDatabasesLoadWithExpectedCountsAndCompanionTraversalIsBlocked()
    {
        Assert.True(Xp3KnownCxSchemes.All.Count >= 120);
        Assert.Contains(Xp3KnownCxSchemes.All, s => s.Kind == Xp3CxKind.Senren);
        Assert.Contains(Xp3KnownCxSchemes.All, s => s.Kind == Xp3CxKind.Cabbage);
        Assert.Contains(Xp3KnownCxSchemes.All, s => s.Kind == Xp3CxKind.Nana);
        Assert.Contains(Xp3KnownCxSchemes.All, s => s.Kind == Xp3CxKind.Riddle);

        Assert.True(Xp3ExtraSchemes.All.Count >= 70);
        Assert.Contains(Xp3ExtraSchemes.All, s => s.Algo == "applique");
        Assert.Contains(Xp3ExtraSchemes.All, s => s.Algo == "smile");
        Assert.Contains(Xp3ExtraSchemes.All, s => s.Algo == "smx");
        Assert.Contains(Xp3ExtraSchemes.All, s => s.Algo == "puca" && s.HashTable is { Length: > 0 });

        string dir = Path.Combine(Path.GetTempPath(), $"galforge-tpm-test-{Guid.NewGuid():N}");
        string sub = Path.Combine(dir, "game");
        Directory.CreateDirectory(sub);
        try
        {
            string outside = Path.Combine(dir, "secret.tpm");
            byte[] tpmData = new byte[0x400 * 4];
            " Encryption control block"u8.CopyTo(tpmData);
            File.WriteAllBytes(outside, tpmData);

            uint[]? escaped = Xp3KnownCxSchemes.TryReadCompanionTpmControlBlock(
                Path.Combine(sub, "data.xp3"),
                @"..\secret.tpm",
                1024 * 1024);
            Assert.Null(escaped);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task H3_EnforcesCombinedIndexAndYuzMemoryBudgetAndDirectSegmentInflate()
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. BitConverter.GetBytes((long)data.Length), .. data];

        // 1. Compressed index: packed <= budget and unpacked <= budget, packed + unpacked > budget.
        byte[] rawEntry = Encoding.Unicode.GetBytes("a.bin");
        byte[] bigIndex = Chunk("File",
        [
            .. Chunk("info", [.. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(1L), .. BitConverter.GetBytes(1L), .. BitConverter.GetBytes((ushort)5), .. rawEntry]),
            .. Chunk("segm", [.. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(19L), .. BitConverter.GetBytes(1L), .. BitConverter.GetBytes(1L)]),
            .. new byte[512]
        ]);
        byte[] packedIndex = CompressZlib(bigIndex);
        long indexOffset = 20;
        byte[] indexArchive =
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. BitConverter.GetBytes(indexOffset),
            0x41,
            1, .. BitConverter.GetBytes((long)packedIndex.Length), .. BitConverter.GetBytes((long)bigIndex.Length), .. packedIndex
        ];
        long tightIndexMem = bigIndex.Length + packedIndex.Length - 1;
        using (var idxSrc = new MemoryBinarySource(indexArchive))
        {
            var res = await new Xp3ArchiveFormat().OpenAsync(
                "tight-idx.xp3",
                idxSrc,
                new OperationContext { Limits = new ResourceLimits { MaxIndexBytes = 64 * 1024, MaxMemoryCacheBytes = tightIndexMem } });
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
        }

        // 2. Direct segment inflate: file.Raw + packed.Length fits, while file.Raw + packed.Length + segment.Raw does not.
        byte[] payload = Enumerable.Range(0, 600).Select(static i => (byte)((i * 13) & 0xFF)).ToArray();
        byte[] packedSeg = CompressZlib(payload);
        byte[] segArchive = BuildXp3Compressed("payload.bin", payload, packedSeg);
        long peakDirect = payload.Length + packedSeg.Length;
        Assert.True(peakDirect < payload.Length + packedSeg.Length + payload.Length);

        using (var segSrc = new MemoryBinarySource(segArchive))
        {
            var tooTight = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = peakDirect - 1, MaxIndexBytes = 64 * 1024 } };
            await using (var session = (await new Xp3ArchiveFormat().OpenAsync("seg.xp3", segSrc, new OperationContext())).Value)
            {
                var failRes = await session.OpenEntrySourceAsync(new ArchiveEntryId(0), tooTight);
                Assert.False(failRes.IsSuccess);
                Assert.Equal(DiagnosticCode.ResourceLimitExceeded, failRes.Error!.Code);

                var justEnough = new OperationContext { Limits = new ResourceLimits { MaxMemoryCacheBytes = peakDirect, MaxIndexBytes = 64 * 1024 } };
                using var okSrc = (await session.OpenEntrySourceAsync(new ArchiveEntryId(0), justEnough)).Value;
                Assert.Equal(payload, await okSrc.ReadAllBytesBoundedAsync(4096));
            }
        }

        // 3. Truncated compressed segment & corrupted zlib Adler trailer are rejected.
        byte[] truncatedSeg = packedSeg[..^3];
        using (var badSrc = new MemoryBinarySource(BuildXp3Compressed("bad.bin", payload, truncatedSeg)))
        {
            await using var badSession = (await new Xp3ArchiveFormat().OpenAsync("bad.xp3", badSrc, new OperationContext())).Value;
            var badRes = await badSession.OpenEntrySourceAsync(new ArchiveEntryId(0), new OperationContext());
            Assert.False(badRes.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, badRes.Error!.Code);
        }

        byte[] badTrailer = (byte[])packedSeg.Clone();
        badTrailer[^1] ^= 0xFF;
        using (var badTrailerSrc = new MemoryBinarySource(BuildXp3Compressed("bad2.bin", payload, badTrailer)))
        {
            await using var badSession = (await new Xp3ArchiveFormat().OpenAsync("bad2.xp3", badTrailerSrc, new OperationContext())).Value;
            var badRes = await badSession.OpenEntrySourceAsync(new ArchiveEntryId(0), new OperationContext());
            Assert.False(badRes.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, badRes.Error!.Code);
        }

        // 4. YUZ name table exceeding combined memory budget is skipped safely without crashing open.
        var riddle = new Xp3KnownCxScheme(
            "riddle", 0x1FF, 0x37, [0, 1, 2], [2, 5, 3, 4, 1, 0], [0, 2, 3, 1, 5, 6, 4, 7],
            true, false, SyntheticControlBlock, "", Xp3CxKind.Riddle, 0x92D68CA2u,
            SyntheticYuzKey, 0xAAAAAAAAu, 0x55555555u);
        var cxTransform = (Xp3CryptoScheme.CxDecTransform)Xp3CryptoScheme.CreateKnownCxDec(riddle);
        byte[] encData = ApplyCopy(cxTransform, SyntheticPlain, Xp3SchemeValidator.Adler32(SyntheticPlain));
        byte[] nameTableRaw = BuildYuzNameTable(
            Enumerable.Range(0, 4).Select(static i =>
                (Xp3SchemeValidator.Adler32(SyntheticPlain) ^ (uint)i, $"cg/should_skip_budget_{i}_{new string('k', 40)}.png")));
        byte[] nameTableZlib = CompressZlib(nameTableRaw);
        byte[] nameTableEnc = (byte[])nameTableZlib.Clone();
        cxTransform.DecryptNameTablePrefix(nameTableEnc);
        byte[] yuzArchive = BuildXp3WithCustomSection(
            "yuz:",
            nameTableEnc,
            (uint)nameTableRaw.Length,
            [("hashed_fallback", SyntheticPlain, encData, true)]);
        using var yuzSrc = new MemoryBinarySource(yuzArchive);
        // Set MaxMemoryCacheBytes below (nameTableRaw.Length + nameTableEnc.Length) while large enough for each table & index.
        long yuzTight = nameTableRaw.Length + nameTableEnc.Length - 1;
        Assert.True(yuzTight > nameTableRaw.Length && yuzTight > nameTableEnc.Length);
        var yuzOpen = await new Xp3ArchiveFormat(cxTransform).OpenAsync(
            "yuz-budget.xp3",
            yuzSrc,
            new OperationContext { Limits = new ResourceLimits { MaxIndexBytes = 64 * 1024, MaxMemoryCacheBytes = yuzTight } });
        Assert.True(yuzOpen.IsSuccess, yuzOpen.Error?.Message);
        await using (var yuzSession = yuzOpen.Value)
        {
            var entry = Assert.Single(await ReadAllEntriesAsync(yuzSession));
            Assert.Equal("hashed_fallback", entry.NormalizedPath);
        }
    }

    [Fact]
    public void M1_M3_ReadFileRangeDisposesSlicesAndRejectsShortReadsAndLargeLongSkip()
    {
        // Large long skip (> int.MaxValue) must NOT wrap negative; premature EOF must throw InvalidDataException.
        using var shortStream = new MemoryStream(new byte[10]);
        Assert.Throws<InvalidDataException>(() =>
            Xp3ArchiveFormat.SkipExactly(shortStream, (long)int.MaxValue + 100L, CancellationToken.None));

        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. BitConverter.GetBytes((long)data.Length), .. data];

        byte[] seg1Raw = "SEGMENT_ONE_DATA"u8.ToArray();
        byte[] seg1Packed = CompressZlib(seg1Raw);
        byte[] seg1Truncated = seg1Packed[..^6];
        byte[] seg2Raw = "SEGMENT_TWO_DATA"u8.ToArray();

        byte[] BuildMultiSegArchive(byte[] firstPacked)
        {
            long off1 = 19;
            long off2 = off1 + firstPacked.Length;
            long totalRaw = seg1Raw.Length + seg2Raw.Length;
            byte[] info =
            [
                .. BitConverter.GetBytes(0u),
                .. BitConverter.GetBytes(totalRaw),
                .. BitConverter.GetBytes((long)firstPacked.Length + seg2Raw.Length),
                .. BitConverter.GetBytes((ushort)5),
                .. Encoding.Unicode.GetBytes("a.bin")
            ];
            byte[] segm =
            [
                .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(off1), .. BitConverter.GetBytes((long)seg1Raw.Length), .. BitConverter.GetBytes((long)firstPacked.Length),
                .. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(off2), .. BitConverter.GetBytes((long)seg2Raw.Length), .. BitConverter.GetBytes((long)seg2Raw.Length)
            ];
            byte[] index = Chunk("File", [.. Chunk("info", info), .. Chunk("segm", segm)]);
            return
            [
                88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
                .. BitConverter.GetBytes(off2 + seg2Raw.Length),
                .. firstPacked,
                .. seg2Raw,
                0, .. BitConverter.GetBytes((long)index.Length), .. index
            ];
        }

        using (var validSrc = new SliceTrackingBinarySource(new MemoryBinarySource(BuildMultiSegArchive(seg1Packed))))
        {
            var scan = Xp3ArchiveFormat.ReadSmallEntries(validSrc, CancellationToken.None);
            var entry = Assert.Single(scan.Entries);
            byte[]? slice = entry.ReadRange(4, 20);
            Assert.NotNull(slice);
            Assert.Equal("ENT_ONE_DATASEGMENT_"u8.ToArray(), slice);
            Assert.Equal(0, validSrc.ActiveSlices);
            Assert.True(validSrc.TotalSlicesCreated > 0);
        }

        using (var truncSrc = new SliceTrackingBinarySource(new MemoryBinarySource(BuildMultiSegArchive(seg1Truncated))))
        {
            var scan = Xp3ArchiveFormat.ReadSmallEntries(truncSrc, CancellationToken.None);
            var entry = Assert.Single(scan.Entries);
            byte[]? slice = entry.ReadRange(4, 20);
            Assert.Null(slice);
            Assert.Equal(0, truncSrc.ActiveSlices);
        }
    }

    [Fact]
    public async Task M2_ValidationPlanEnforcesAggregateSampleBudget()
    {
        var files = new List<(string Name, byte[] Plain, byte[] Data, bool Protected)>();
        var usedSeeds = new HashSet<uint>();
        for (int seedNum = 0; files.Count < 4 && seedNum < 10000; seedNum++)
        {
            byte[] candidate = Enumerable.Range(0, 200).Select(i => (byte)((i * 7 + seedNum) & 0xFF)).ToArray();
            uint seed = Xp3SchemeValidator.Adler32(candidate) & 0x7Fu;
            if (!usedSeeds.Add(seed)) continue;
            byte[] enc = candidate.Select(static b => (byte)(b ^ 0x5A)).ToArray();
            files.Add(($"s{files.Count}.bin", candidate, enc, true));
        }
        Assert.Equal(4, files.Count);

        byte[] archive = BuildXp3(files.ToArray());
        using var source = new MemoryBinarySource(archive);
        var limits = new ResourceLimits { MaxMemoryCacheBytes = 900, MaxIndexBytes = 64 * 1024 };
        var planRes = await Xp3SchemeValidator.LoadPlanAsync("budget.xp3", source, limits);
        Assert.True(planRes.IsSuccess, planRes.Error?.Message);
        Assert.Equal(2, planRes.Value.Files.Count);
        Assert.True(planRes.Value.Files.Sum(static f => f.Data.Length) <= 450);
    }

    [Fact]
    public async Task M12_CompanionTpmUsesResolverFirstAndRejectsTraversalAndReparsePoints()
    {
        byte[] tpmData = new byte[0x400 * 4];
        for (int w = 0; w < 0x400; w++)
            BitConverter.GetBytes(~SyntheticControlBlock[w]).CopyTo(tpmData, w * 4);
        " Encryption control block"u8.CopyTo(tpmData);

        var requested = new List<string>();
        var resolver = new StubCompanionResolver(rel =>
        {
            requested.Add(rel);
            return rel.Equals("plugin/test.tpm", StringComparison.OrdinalIgnoreCase)
                ? Result<IBinarySource>.Ok(new MemoryBinarySource(tpmData))
                : Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "missing");
        });

        Assert.Null(Xp3KnownCxSchemes.TryReadCompanionTpmControlBlock(resolver, @"..\secret.tpm", 1024 * 1024, new OperationContext()));
        Assert.Empty(requested);

        Assert.Null(Xp3KnownCxSchemes.TryReadCompanionTpmControlBlock(resolver, @"plugin\test.tpm", 512, new OperationContext()));
        Assert.Empty(requested);

        uint[]? loaded = Xp3KnownCxSchemes.TryReadCompanionTpmControlBlock(resolver, @"plugin\test.tpm", 1024 * 1024, new OperationContext());
        Assert.NotNull(loaded);
        Assert.Equal("plugin/test.tpm", Assert.Single(requested));

        // Verify Xp3ArchiveFormat routes companion TPM lookup through OperationContext.CompanionResolver.
        Xp3KnownCxScheme? candidate = Xp3KnownCxSchemes.CompanionTpmCandidates.FirstOrDefault();
        Assert.NotNull(candidate);
        string tpmFile = Path.GetFileName(candidate!.TpmFileName.Replace('\\', '/'));
        byte[] encSample = ApplyCopy(Xp3CryptoScheme.CreateKnownCxDec(candidate, loaded), SyntheticPlain, Xp3SchemeValidator.Adler32(SyntheticPlain));
        byte[] xp3 = BuildXp3([("cg.png", SyntheticPlain, encSample, true)]);
        var xp3Requested = new List<string>();
        var xp3Resolver = new StubCompanionResolver(rel =>
        {
            xp3Requested.Add(rel);
            return rel.Equals($"plugin/{tpmFile}", StringComparison.OrdinalIgnoreCase)
                ? Result<IBinarySource>.Ok(new MemoryBinarySource(tpmData))
                : Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "missing");
        });
        using (var src = new MemoryBinarySource(xp3))
        {
            var ctx = new OperationContext().WithCompanionResolver(xp3Resolver);
            var open = await new Xp3ArchiveFormat().OpenAsync("virtual.xp3", src, ctx);
            Assert.True(open.IsSuccess, open.Error?.Message);
            Assert.Contains($"plugin/{tpmFile}", xp3Requested, StringComparer.OrdinalIgnoreCase);
            await using var session = open.Value;
            Assert.Equal(SyntheticPlain, await ReadEntryAsync(session, new ArchiveEntryId(0), ctx));
        }

        // Verify directory junction (reparse point) on plugin/parent directory is rejected.
        if (OperatingSystem.IsWindows())
        {
            string root = Path.Combine(Path.GetTempPath(), $"galforge-tpm-reparse-{Guid.NewGuid():N}");
            string outside = Path.Combine(root, "outside");
            string gameDir = Path.Combine(root, "game");
            string pluginJunction = Path.Combine(gameDir, "plugin");
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(gameDir);
            string outsideTpm = Path.Combine(outside, "test.tpm");
            File.WriteAllBytes(outsideTpm, tpmData);
            bool junctionCreated = false;
            try
            {
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{pluginJunction}\" \"{outside}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                Assert.NotNull(proc);
                proc!.WaitForExit(10000);
                junctionCreated = proc.ExitCode == 0 && Directory.Exists(pluginJunction);
                Assert.True(junctionCreated, "Failed to create directory junction for reparse-point test.");
                Assert.Null(Xp3KnownCxSchemes.TryReadCompanionTpmControlBlock(Path.Combine(gameDir, "data.xp3"), "test.tpm", 1024 * 1024));
                Assert.Null(Xp3KnownCxSchemes.TryReadTpmControlBlock(Path.Combine(pluginJunction, "test.tpm"), 1024 * 1024));
            }
            finally
            {
                if (junctionCreated && Directory.Exists(pluginJunction))
                    Directory.Delete(pluginJunction, recursive: false);
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task L1_L5_Xp3ProbeBudgetAndStrictRelativePathValidation()
    {
        byte[] valid = BuildXp3([("good.txt", SyntheticPlain, SyntheticPlain, false)]);
        using (var src = new MemoryBinarySource(valid))
        {
            var format = new Xp3ArchiveFormat();
            Assert.False(format.Probe("a.xp3", src, new ResourceLimits { MaxProbeBytes = 10 }).IsMatch);
            Assert.True(format.Probe("a.xp3", src, new ResourceLimits { MaxProbeBytes = 11 }).IsMatch);
        }

        Assert.True(Xp3ArchiveFormat.TryValidateRelativePath("$$$ warning $$$.txt", out string n1) && n1 == "$$$ warning $$$.txt");
        Assert.True(Xp3ArchiveFormat.TryValidateRelativePath("data/bg/背景 01.png", out string n2) && n2 == "data/bg/背景 01.png");
        Assert.True(Xp3ArchiveFormat.TryValidateRelativePath(@"sub\a.bin", out string n3) && n3 == "sub/a.bin");
        Assert.True(Xp3ArchiveFormat.TryValidateRelativePath(".hidden", out string n4) && n4 == ".hidden");

        foreach (string unsafePath in new[] { "../x", "a/../b", "./x", "a/./b", "/abs", @"\abs", "dir/", "a//b", "C:/x", "a:stream", "a\0b" })
            Assert.False(Xp3ArchiveFormat.TryValidateRelativePath(unsafePath, out _), unsafePath);

        byte[] mixed = BuildXp3([
            ("good.txt", SyntheticPlain, SyntheticPlain, false),
            ("./bad1.txt", SyntheticPlain, SyntheticPlain, false),
            ("a//bad2.txt", SyntheticPlain, SyntheticPlain, false),
            ("dir/", SyntheticPlain, SyntheticPlain, false),
            ("/abs.txt", SyntheticPlain, SyntheticPlain, false),
            ("C:/drive.txt", SyntheticPlain, SyntheticPlain, false),
            ("ads:stream.txt", SyntheticPlain, SyntheticPlain, false)
        ]);
        using (var src = new MemoryBinarySource(mixed))
        await using (var session = (await new Xp3ArchiveFormat().OpenAsync("paths.xp3", src, new OperationContext())).Value)
        {
            var entries = await ReadAllEntriesAsync(session);
            Assert.Equal(["good.txt"], entries.Select(static e => e.NormalizedPath).ToArray());
        }

        // Unsafe recovered yuz: name table paths must be ignored and keep safe original name.
        var riddle = new Xp3KnownCxScheme(
            "riddle", 0x1FF, 0x37, [0, 1, 2], [2, 5, 3, 4, 1, 0], [0, 2, 3, 1, 5, 6, 4, 7],
            true, false, SyntheticControlBlock, "", Xp3CxKind.Riddle, 0x92D68CA2u,
            SyntheticYuzKey, 0xAAAAAAAAu, 0x55555555u);
        var cxTransform = (Xp3CryptoScheme.CxDecTransform)Xp3CryptoScheme.CreateKnownCxDec(riddle);
        uint checksum = Xp3SchemeValidator.Adler32(SyntheticPlain);
        byte[] encData = ApplyCopy(cxTransform, SyntheticPlain, checksum);
        byte[] badTable = BuildYuzNameTable([(checksum, "C:/evil.png")]);
        byte[] badTableEnc = CompressZlib(badTable);
        cxTransform.DecryptNameTablePrefix(badTableEnc);
        byte[] yuzArchive = BuildXp3WithCustomSection("yuz:", badTableEnc, (uint)badTable.Length, [("safe_orig.bin", SyntheticPlain, encData, true)]);
        using (var src = new MemoryBinarySource(yuzArchive))
        await using (var session = (await new Xp3ArchiveFormat(cxTransform).OpenAsync("yuz-unsafe.xp3", src, new OperationContext())).Value)
        {
            var entry = Assert.Single(await ReadAllEntriesAsync(session));
            Assert.Equal("safe_orig.bin", entry.NormalizedPath);
        }
    }

    [Fact]
    public void O3_Xp3SchemeValidatorHonorsCancellationToken()
    {
        byte[] cipher = SyntheticPlain.Select(static b => (byte)(b ^ 0x5A)).ToArray();
        var plan = new Xp3ValidationPlan(
            "cancel.xp3",
            [new Xp3ValidationFile("a.png", Xp3SchemeValidator.Adler32(SyntheticPlain), SyntheticPlain.Length, cipher)]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => Xp3SchemeValidator.ValidateScheme(plan, """{"profile":"hash"}""", cts.Token));
        Assert.Throws<OperationCanceledException>(() => Xp3SchemeValidator.ValidateXor(plan, "5A", cts.Token));
        Assert.Throws<OperationCanceledException>(() => Xp3SchemeValidator.ValidateSeed(plan, "akabei", 1, false, cts.Token));
        Assert.Throws<OperationCanceledException>(() => Xp3SchemeValidator.FindKeylessSchemes(plan, cts.Token));
        Assert.Throws<OperationCanceledException>(() => Xp3SchemeValidator.FindStripeScheme(plan, out _, cts.Token));
        Assert.Throws<OperationCanceledException>(() => Xp3SchemeValidator.FindSingleByteXor(plan, out _, cts.Token));
    }

    private static byte[] BuildXp3Compressed(string name, byte[] plain, byte[] packed)
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. BitConverter.GetBytes((long)data.Length), .. data];

        byte[] info =
        [
            .. BitConverter.GetBytes(0u),
            .. BitConverter.GetBytes((long)plain.Length),
            .. BitConverter.GetBytes((long)packed.Length),
            .. BitConverter.GetBytes((ushort)name.Length),
            .. Encoding.Unicode.GetBytes(name)
        ];
        byte[] segm =
        [
            .. BitConverter.GetBytes(1u),
            .. BitConverter.GetBytes(19L),
            .. BitConverter.GetBytes((long)plain.Length),
            .. BitConverter.GetBytes((long)packed.Length)
        ];
        byte[] index = Chunk("File", [.. Chunk("info", info), .. Chunk("segm", segm), .. Chunk("adlr", BitConverter.GetBytes(Xp3SchemeValidator.Adler32(plain)))]);
        return
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. BitConverter.GetBytes(19L + packed.Length),
            .. packed,
            0, .. BitConverter.GetBytes((long)index.Length), .. index
        ];
    }

    private sealed class SliceTrackingBinarySource(IBinarySource inner) : IBinarySource
    {
        private int _activeSlices;
        private int _totalCreated;

        public int ActiveSlices => Volatile.Read(ref _activeSlices);
        public int TotalSlicesCreated => Volatile.Read(ref _totalCreated);
        public long Length => inner.Length;

        public int ReadAt(long offset, Span<byte> destination) => inner.ReadAt(offset, destination);
        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default) =>
            inner.ReadAtAsync(offset, destination, cancellationToken);
        public Stream OpenRead() => inner.OpenRead();
        public void Dispose() => inner.Dispose();
        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public IBinarySource Slice(long offset, long length)
        {
            Interlocked.Increment(ref _activeSlices);
            Interlocked.Increment(ref _totalCreated);
            return new TrackedSlice(this, inner.Slice(offset, length));
        }

        private sealed class TrackedSlice(SliceTrackingBinarySource owner, IBinarySource slice) : IBinarySource
        {
            private int _disposed;
            public long Length => slice.Length;
            public int ReadAt(long offset, Span<byte> destination) => slice.ReadAt(offset, destination);
            public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default) =>
                slice.ReadAtAsync(offset, destination, cancellationToken);
            public IBinarySource Slice(long offset, long length) => owner.Slice(offset, length);
            public Stream OpenRead() => slice.OpenRead();

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._activeSlices);
                    slice.Dispose();
                }
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._activeSlices);
                    return slice.DisposeAsync();
                }
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class StubCompanionResolver(Func<string, Result<IBinarySource>> opener) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context) =>
            ValueTask.FromResult(opener(referencePath));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>([]);
    }

    [Fact]
    public async Task CancelledTokenThrowsOperationCanceledException()
    {
        byte[] archive = BuildXp3([("a.png", SyntheticPlain, SyntheticPlain, true)]);
        using var source = new MemoryBinarySource(archive);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await new Xp3ArchiveFormat().OpenAsync("cancel.xp3", source, new OperationContext { CancellationToken = cts.Token }));
    }

    private static async Task VerifyHashAfterCryptAsync(string name, byte[] cipher, string schemeJson)
    {
        byte[] archive = BuildXp3([(name, cipher, cipher, true)]);
        using var source = new MemoryBinarySource(archive);
        Xp3ValidationPlan plan = (await Xp3SchemeValidator.LoadPlanAsync("hac.xp3", source, new ResourceLimits())).Value;
        RuntimeKeyValidation validation = Xp3SchemeValidator.ValidateScheme(plan, schemeJson);
        Assert.True(validation.IsValid, validation.Evidence);
        var ctx = new OperationContext { Keys = Keys("xp3_cxdec_scheme", schemeJson) };
        await using var session = (await new Xp3ArchiveFormat().OpenAsync("hac.xp3", source, ctx)).Value;
        Assert.Equal(SyntheticPlain, await ReadEntryAsync(session, new ArchiveEntryId(0), ctx));
    }

    private static byte[] EncryptForTest(string schemeJson, byte[] plain, uint checksum)
    {
        using var doc = JsonDocument.Parse(schemeJson);
        string profile = doc.RootElement.GetProperty("profile").GetString()!;
        byte[] buf = (byte[])plain.Clone();
        switch (profile)
        {
            case "flyingshine":
            {
                int shift = (int)(checksum & 0xFFu);
                if (shift == 0) shift = 0x0F;
                int s = shift & 7;
                byte xor = (byte)(checksum >> 8);
                if (xor == 0) xor = 0xF0;
                for (int i = 0; i < buf.Length; i++)
                {
                    byte rot = s == 0 ? buf[i] : (byte)((buf[i] << s) | (buf[i] >> (8 - s)));
                    buf[i] = (byte)(rot ^ xor);
                }
                return buf;
            }
            case "dieselmine":
            {
                byte key = (byte)checksum;
                for (int i = 0; i < buf.Length; i++)
                {
                    if (i < 123) buf[i] ^= unchecked((byte)(21 * key));
                    else if (i < 246) buf[i] = unchecked((byte)(buf[i] - unchecked((byte)(-32 * key))));
                    else if (i < 369) buf[i] ^= unchecked((byte)(43 * key));
                    else buf[i] = unchecked((byte)(buf[i] - unchecked((byte)(-54 * key))));
                }
                return buf;
            }
            case "seiten":
            {
                for (int i = 0; i < buf.Length; i++)
                {
                    uint key = checksum ^ (uint)i;
                    byte v = buf[i];
                    if ((key & 8) != 0)
                        v = unchecked((byte)(v + (byte)(key >> (int)(key & 0x10))));
                    if ((key & 4) != 0)
                        v = unchecked((byte)(v - (byte)key));
                    if ((key & 2) != 0)
                    {
                        int shift = (int)(key & 0x18);
                        v ^= (byte)((key >> shift) | (key >> (shift & 8)));
                    }
                    buf[i] = v;
                }
                return buf;
            }
            case "ninkiseiyuu":
            {
                ulong k1 = doc.RootElement.GetProperty("key1").GetUInt64();
                ulong k2 = doc.RootElement.GetProperty("key2").GetUInt64();
                ulong k3 = doc.RootElement.GetProperty("key3").GetUInt64();
                byte[] zero = new byte[buf.Length];
                Xp3CryptoScheme.Parse(schemeJson).Apply(zero, checksum);
                // Invert: plain[i] = (enc[i] ^ tbl1[i%31]) + delta[i%61] => enc[i] = (plain[i] - delta[i%61]) ^ tbl1[i%31]
                byte[] tbl1 = new byte[31];
                uint v48 = checksum & 0x7FFFFFFFu;
                for (int i = 0; i < 31; i++)
                {
                    tbl1[i] = (byte)v48;
                    v48 = (v48 >> 8) | ((uint)(byte)v48 << 23);
                }
                // delta[i] = zero[i] - tbl1[i%31]
                for (int i = 0; i < buf.Length; i++)
                {
                    byte delta = unchecked((byte)(zero[i] - tbl1[i % 0x1F]));
                    buf[i] = (byte)(unchecked((byte)(buf[i] - delta)) ^ tbl1[i % 0x1F]);
                }
                _ = (k1, k2, k3);
                return buf;
            }
            default:
                Xp3CryptoScheme.Parse(schemeJson).Apply(buf, checksum);
                return buf;
        }
    }

    private static byte[] ApplyCopy(IXp3Transform transform, byte[] plain, uint checksum)
    {
        byte[] copy = (byte[])plain.Clone();
        transform.Apply(copy, checksum);
        return copy;
    }

    private static void WriteXcs2Entry(
        BinaryWriter w,
        string name,
        Xp3CxKind kind,
        uint randomSeed,
        uint[]? yuzKey,
        uint rk1,
        uint rk2,
        bool startup,
        bool obfuscated,
        bool hasControlBlock)
    {
        WriteString(w, name);
        w.Write((byte)kind);
        w.Write(0x1FFu);
        w.Write(0x37u);
        w.Write(new byte[] { 0, 1, 2 });
        w.Write(new byte[] { 2, 5, 3, 4, 1, 0 });
        w.Write(new byte[] { 0, 2, 3, 1, 5, 6, 4, 7 });
        w.Write((byte)((startup ? 1 : 0) | (obfuscated ? 2 : 0)));
        if (kind >= Xp3CxKind.Cabbage) w.Write(randomSeed);
        if (kind >= Xp3CxKind.Nana)
        {
            foreach (uint word in yuzKey!) w.Write(word);
        }
        if (kind == Xp3CxKind.Riddle)
        {
            w.Write(rk1);
            w.Write(rk2);
        }
        if (hasControlBlock)
        {
            w.Write((byte)1);
            foreach (uint word in SyntheticControlBlock) w.Write(word);
        }
        else
        {
            w.Write((byte)0);
            WriteString(w, "plugin\\dummy.tpm");
        }
    }

    private static void WriteString(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static byte[] BuildYuzNameTable(IEnumerable<(uint Hash, string Name)> entries)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.Unicode, leaveOpen: true);
        foreach (var (hash, name) in entries)
        {
            byte[] nameBytes = Encoding.Unicode.GetBytes(name);
            w.Write(0x454D414Eu);
            w.Write((long)(6 + nameBytes.Length));
            w.Write(hash);
            w.Write((ushort)name.Length);
            w.Write(nameBytes);
        }
        return ms.ToArray();
    }

    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw);
        return ms.ToArray();
    }

    private static byte[] BuildXp3((string Name, byte[] Plain, byte[] Data, bool Protected)[] files) =>
        BuildXp3Internal(null, null, 0, files);

    private static byte[] BuildXp3WithCustomSection(
        string sectionTag,
        byte[] sectionData,
        uint unpackedSize,
        (string Name, byte[] Plain, byte[] Data, bool Protected)[] files) =>
        BuildXp3Internal(sectionTag, sectionData, unpackedSize, files);

    private static byte[] BuildXp3Internal(
        string? sectionTag,
        byte[]? sectionData,
        uint sectionUnpackedSize,
        (string Name, byte[] Plain, byte[] Data, bool Protected)[] files)
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. BitConverter.GetBytes((long)data.Length), .. data];

        using var dataStream = new MemoryStream();
        using var indexStream = new MemoryStream();
        long baseOffset = 19;

        if (sectionTag is not null && sectionData is not null)
        {
            long secOffset = baseOffset + dataStream.Position;
            dataStream.Write(sectionData);
            byte[] payload =
            [
                .. BitConverter.GetBytes(secOffset),
                .. BitConverter.GetBytes(sectionUnpackedSize),
                .. BitConverter.GetBytes((uint)sectionData.Length)
            ];
            indexStream.Write(Chunk(sectionTag, payload));
        }

        foreach (var (name, plain, data, isProtected) in files)
        {
            long fileOffset = baseOffset + dataStream.Position;
            dataStream.Write(data);
            uint checksum = Xp3SchemeValidator.Adler32(plain);
            byte[] info =
            [
                .. BitConverter.GetBytes(isProtected ? 0x80000000u : 0u),
                .. BitConverter.GetBytes((long)plain.Length),
                .. BitConverter.GetBytes((long)data.Length),
                .. BitConverter.GetBytes((ushort)name.Length),
                .. Encoding.Unicode.GetBytes(name)
            ];
            byte[] segment =
            [
                .. BitConverter.GetBytes(0u),
                .. BitConverter.GetBytes(fileOffset),
                .. BitConverter.GetBytes((long)plain.Length),
                .. BitConverter.GetBytes((long)data.Length)
            ];
            indexStream.Write(Chunk("File",
            [
                .. Chunk("info", info),
                .. Chunk("segm", segment),
                .. Chunk("adlr", BitConverter.GetBytes(checksum))
            ]));
        }

        byte[] body = dataStream.ToArray();
        byte[] index = indexStream.ToArray();
        long indexOffset = baseOffset + body.Length;
        return
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. BitConverter.GetBytes(indexOffset),
            .. body,
            0,
            .. BitConverter.GetBytes((long)index.Length),
            .. index
        ];
    }

    private static async Task<List<ArchiveEntry>> ReadAllEntriesAsync(IArchiveSession session)
    {
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(new OperationContext()))
            entries.Add(entry);
        return entries;
    }

    private static async Task<byte[]> ReadEntryAsync(IArchiveSession session, ArchiveEntryId id, OperationContext ctx)
    {
        using var data = (await session.OpenEntrySourceAsync(id, ctx)).Value;
        return await data.ReadAllBytesBoundedAsync(1024 * 1024);
    }

    private static DictionaryKeyMaterialProvider Keys(string name, string value)
    {
        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("archive.xp3", name, value);
        return keys;
    }
}
