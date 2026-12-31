using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using GalForge.Application;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch4Tests
{
    private static readonly OperationContext Default = new();
    private static readonly byte[] Payload = "HELLO_TRACK4!"u8.ToArray();

    private static readonly string[] ExpectedArchiveIds =
    [
        "archive.djsystem.dat",
        "archive.emic.pack",
        "archive.hecate.dat",
        "archive.mai.mai",
        "archive.patisserie.oz",
        "archive.zyx.bdf",
        "archive.advscripter.md002",
        "archive.gamesystem.chr",
        "archive.gamesystem.cmp",
        "archive.gamesystem.dat",
        "archive.gamesystem.puremail",
        "archive.origin.heddat",
        "archive.origin.gaf",
        "archive.speed.rec",
        "archive.wildbug.wbp",
        "archive.activesoft.adpack",
        "archive.animegamesystem.ani",
        "archive.animegamesystem.dat",
        "archive.glib.gml",
        "archive.jamcreation.dat",
        "archive.moonhir.fpk",
        "archive.parsley.yanepack",
        "archive.parsley.cg1",
        "archive.parsley.cg2",
        "archive.parsley.desertcg",
        "archive.parsley.ucg",
        "archive.sohfu.ska",
    ];

    private static readonly string[] ExpectedImageIds =
    [
        "image.mai.cm",
        "image.mai.am",
        "image.mai.msk",
        "image.zyx.mtl",
        "image.zyx.spl",
        "image.zyx.xmg",
        "image.gamesystem.bgd",
        "image.gamesystem.cgd",
        "image.gamesystem.chr",
        "image.ipac.ies",
        "image.ipac.iesraw",
        "image.wildbug.wbm",
        "image.activesoft.edt",
        "image.activesoft.ed8",
        "image.animegamesystem.cg",
        "image.jamcreation.dpo",
        "image.sohfu.dtl",
        "image.sohfu.dtlc",
    ];

    private static readonly string[] ExpectedAudioIds =
    [
        "audio.gamesystem.adp4",
        "audio.wildbug.wwa",
    ];

    private static readonly Dictionary<string, IFormatProbe> Batch4Formats = CollectBatch4();

    private static Dictionary<string, IFormatProbe> CollectBatch4()
    {
        var all = new List<IFormatProbe>();
        ClassicLongTailWave3Batch4Registration.RegisterMagic(all.Add);
        ClassicLongTailWave3Batch4Registration.RegisterStructural(all.Add);
        ClassicLongTailWave3Batch4Registration.RegisterImages(all.Add);
        ClassicLongTailWave3Batch4Registration.RegisterAudio(all.Add);
        return all.ToDictionary(f => f.FormatId, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class MapResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context)
        {
            if (files.TryGetValue(relativePath, out byte[]? exact))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(exact)));
            string norm = relativePath.Replace('\\', '/');
            if (files.TryGetValue(norm, out byte[]? byNorm))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(byNorm)));
            string key = Path.GetFileName(norm);
            if (files.TryGetValue(key, out byte[]? byName))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(byName)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, relativePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePrefix, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<string> list = files.Keys.ToList();
            return ValueTask.FromResult(list);
        }
    }

    private static byte[] U32(uint v)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }

    private static byte[] I32(int v) => U32(unchecked((uint)v));

    private static byte[] U16(ushort v)
    {
        byte[] b = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        return b;
    }

    private static byte[] I64(long v)
    {
        byte[] b = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, v);
        return b;
    }

    private static byte[] ZlibCompress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zs.Write(data);
        return ms.ToArray();
    }

    // Wrap raw bytes as all-literal Okumura LZSS stream (LSB flags = 0xFF).
    private static byte[] LzssLiterals(byte[] data)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += 8)
        {
            int n = Math.Min(8, data.Length - i);
            ms.WriteByte(0xFF);
            ms.Write(data, i, n);
        }
        return ms.ToArray();
    }

    private static byte[] CmpLzLiterals(byte[] data)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += 128)
        {
            int n = Math.Min(128, data.Length - i);
            ms.WriteByte((byte)(n - 1));
            ms.Write(data, i, n);
        }
        return ms.ToArray();
    }

    private static byte[] PureMailLzLiterals(byte[] data)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += 8)
        {
            int n = Math.Min(8, data.Length - i);
            ms.WriteByte(0x00); // MSB-first 0 bits = literal
            ms.Write(data, i, n);
        }
        return ms.ToArray();
    }

    private static byte[] GLibLzLiterals(byte[] data) => LzssLiterals(data);

    private static byte[] SohfuLzLiterals(byte[] data)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += 8)
        {
            int n = Math.Min(8, data.Length - i);
            ms.WriteByte(0x00); // LSB-first 0 bits = literal
            ms.Write(data, i, n);
        }
        return ms.ToArray();
    }

    private static void WriteFixedAscii(byte[] dst, int offset, int length, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        Array.Copy(bytes, 0, dst, offset, Math.Min(bytes.Length, length));
    }

    private static byte[] AesEncryptCbc(byte[] plain, byte[] rawKey)
    {
        static byte[] Resize(byte[] k, int size)
        {
            byte[] o = new byte[size];
            for (int i = 0; i < k.Length; i++) o[i % size] ^= k[i];
            return o;
        }
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = Resize(rawKey, 32);
        aes.IV = Resize(rawKey, 16);
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(plain, 0, plain.Length);
    }

    private static async Task<IArchiveSession> OpenArchiveAsync(string id, string name, byte[] data, OperationContext? ctx = null, bool expectProbe = true)
    {
        var op = ctx ?? Default;
        var fmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch4Formats[id]);
        if (expectProbe)
        {
            using var probeSrc = new MemoryBinarySource(data);
            Assert.True(fmt.Probe(name, probeSrc, op.Limits).IsMatch, $"{id} failed to probe {name}");
        }
        var src = new MemoryBinarySource(data);
        var opened = await fmt.OpenAsync(name, src, op);
        Assert.True(opened.IsSuccess, $"{id} failed to open {name}: {opened.Error?.Message}");
        return opened.Value;
    }

    private static async Task<List<ArchiveEntry>> ListEntriesAsync(IArchiveSession session)
    {
        var list = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) list.Add(e);
        return list;
    }

    private static async Task<byte[]> ExtractEntryAsync(IArchiveSession session, ArchiveEntry entry)
    {
        var res = await session.OpenEntrySourceAsync(entry.Id, Default);
        Assert.True(res.IsSuccess, $"Extract failed for {entry.NormalizedPath}: {res.Error?.Message}");
        using var s = res.Value;
        return await s.ReadAllBytesBoundedAsync(1024 * 1024);
    }

    private static async Task AssertArchiveRoundTripAsync(
        string id, string name, byte[] data, string expectedPath, byte[] expectedPayload,
        OperationContext? ctx = null, bool skipTrunc = false, bool checkPng = false)
    {
        var op = ctx ?? Default;
        var fmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch4Formats[id]);
        await using (var session = await OpenArchiveAsync(id, name, data, op))
        {
            var entries = await ListEntriesAsync(session);
            var entry = Assert.Single(entries);
            Assert.Equal(expectedPath, entry.NormalizedPath);
            byte[] actual = await ExtractEntryAsync(session, entry);
            if (checkPng)
                Assert.True(actual.Length > 8 && actual.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
                    $"{id} did not emit valid PNG header.");
            else
                Assert.Equal(expectedPayload, actual);
        }

        if (!skipTrunc)
        {
            using var truncated = new MemoryBinarySource(data[..Math.Min(12, data.Length - 1)]);
            Assert.False((await fmt.OpenAsync(name, truncated, op)).IsSuccess, $"{id} accepted truncated input.");
        }

        using var s = new MemoryBinarySource(data);
        var zeroLimit = new OperationContext { Limits = op.Limits with { MaxEntryCount = 0 }, CompanionResolver = op.CompanionResolver, Keys = op.Keys };
        Assert.False((await fmt.OpenAsync(name, s, zeroLimit)).IsSuccess, $"{id} ignored MaxEntryCount=0.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await fmt.OpenAsync(name, s, new OperationContext { CancellationToken = new CancellationToken(true), CompanionResolver = op.CompanionResolver, Keys = op.Keys }));
    }

    [Fact]
    public void RegistryUniquenessCountsAndAntiHijackChecks()
    {
        var allExpected = ExpectedArchiveIds.Concat(ExpectedImageIds).Concat(ExpectedAudioIds).ToArray();
        Assert.Equal(47, allExpected.Length);
        Assert.Equal(27, ExpectedArchiveIds.Length);
        Assert.Equal(18, ExpectedImageIds.Length);
        Assert.Equal(2, ExpectedAudioIds.Length);
        Assert.Equal(allExpected.Order(), Batch4Formats.Keys.Order());

        var registry = new FormatRegistry();
        var allProbes = new List<IFormatProbe>();
        void TrackArchive(IArchiveFormat f) { allProbes.Add(f); registry.AddArchiveFormat(f); }
        void TrackImage(IImageDecoder d) { allProbes.Add(d); registry.AddImageDecoder(d); }
        void TrackAudio(IAudioDecoder a) { allProbes.Add(a); registry.AddAudioDecoder(a); }

        ClassicEngineRegistration.Register(TrackArchive, TrackImage, _ => { }, TrackAudio);
        Assert.Equal(47, Batch4Formats.Count);

        var dupes = allProbes.GroupBy(p => p.FormatId, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.Empty(dupes);

        // Existing formats must NOT be hijacked by new readers.
        // 1. ActiveSoft ADPACK32 vs A98SYS ADPACK
        {
            byte[] ad32 = new byte[0x10 + 0x40 + 4];
            "ADPACK32"u8.CopyTo(ad32);
            BinaryPrimitives.WriteInt32LittleEndian(ad32.AsSpan(12, 4), 2);
            WriteFixedAscii(ad32, 0x10, 0x18, "a.bin");
            BinaryPrimitives.WriteUInt32LittleEndian(ad32.AsSpan(0x10 + 0x1C, 4), 0x50);
            BinaryPrimitives.WriteUInt32LittleEndian(ad32.AsSpan(0x30 + 0x1C, 4), 0x54);
            using var s = new MemoryBinarySource(ad32);
            Assert.Equal("archive.activesoft.adpack32", registry.MatchArchive("a.pak", s, Default.Limits)?.Format.FormatId);
            Assert.False(Batch4Formats["archive.activesoft.adpack"].Probe("a.pak", s, Default.Limits).IsMatch);
        }
        // 2. Carriere CGD vs GameSystem CGD
        {
            byte[] carCgd = new byte[0x14 + 4];
            "cgd\0"u8.CopyTo(carCgd);
            BinaryPrimitives.WriteUInt32LittleEndian(carCgd.AsSpan(12, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(carCgd.AsSpan(16, 4), 1);
            using var s = new MemoryBinarySource(carCgd);
            Assert.Equal("image.carriere.cgd", registry.MatchImage("a.cgd", s, Default.Limits)?.Decoder.FormatId);
            Assert.False(Batch4Formats["image.gamesystem.cgd"].Probe("a.cgd", s, Default.Limits).IsMatch);
        }
        // 3. CDPA PACK, Aims PACK, HcSystem PACK vs Emic PACK
        {
            byte[] aims = new byte[8 + 0x50 + 4];
            "PACK"u8.CopyTo(aims);
            BinaryPrimitives.WriteInt32LittleEndian(aims.AsSpan(4, 4), 1);
            WriteFixedAscii(aims, 8, 0x40, "a.bin");
            BinaryPrimitives.WriteUInt32LittleEndian(aims.AsSpan(8 + 0x48, 4), 0x58);
            BinaryPrimitives.WriteUInt32LittleEndian(aims.AsSpan(8 + 0x4C, 4), 4);
            using var s = new MemoryBinarySource(aims);
            Assert.Equal("archive.aims.pack", registry.MatchArchive("a.pac", s, Default.Limits)?.Format.FormatId);
            Assert.False(Batch4Formats["archive.emic.pack"].Probe("a.pac", s, Default.Limits).IsMatch);

            byte[] cdpa = new byte[8 + 40 + 4];
            "PACK"u8.CopyTo(cdpa);
            BinaryPrimitives.WriteInt32LittleEndian(cdpa.AsSpan(4, 4), 1);
            WriteFixedAscii(cdpa, 8, 32, "a.bin");
            BinaryPrimitives.WriteUInt32LittleEndian(cdpa.AsSpan(40, 4), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(cdpa.AsSpan(44, 4), 48);
            using var sc = new MemoryBinarySource(cdpa);
            Assert.Equal("archive.cdpa.pack", registry.MatchArchive("a.pac", sc, Default.Limits)?.Format.FormatId);
            Assert.False(Batch4Formats["archive.emic.pack"].Probe("a.pac", sc, Default.Limits).IsMatch);

            byte[] hc = new byte[12 + 0x2C + 4];
            "PACK"u8.CopyTo(hc);
            BinaryPrimitives.WriteInt32LittleEndian(hc.AsSpan(4, 4), 1);
            WriteFixedAscii(hc, 12, 0x20, "a.bin");
            BinaryPrimitives.WriteUInt32LittleEndian(hc.AsSpan(12 + 0x20, 4), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(hc.AsSpan(12 + 0x28, 4), 0x38);
            using var sh = new MemoryBinarySource(hc);
            Assert.Equal("archive.hcsystem.pak", registry.MatchArchive("a.pak", sh, Default.Limits)?.Format.FormatId);
            Assert.False(Batch4Formats["archive.emic.pack"].Probe("a.pak", sh, Default.Limits).IsMatch);
        }
        // 4. Interheart FPK 2.00 & Abel FPK vs Moonhir FPK 0100
        {
            byte[] fpk2 = new byte[0x40 + 4];
            "FPK 2.00"u8.CopyTo(fpk2);
            BinaryPrimitives.WriteInt32LittleEndian(fpk2.AsSpan(0x1C, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(fpk2.AsSpan(0x20, 4), 0x40);
            BinaryPrimitives.WriteUInt32LittleEndian(fpk2.AsSpan(0x24, 4), 4);
            WriteFixedAscii(fpk2, 0x28, 0x18, "a.bin");
            using var s = new MemoryBinarySource(fpk2);
            Assert.Equal("archive.interheart.fpk2", registry.MatchArchive("a.fpk", s, Default.Limits)?.Format.FormatId);
            Assert.False(Batch4Formats["archive.moonhir.fpk"].Probe("a.fpk", s, Default.Limits).IsMatch);

            byte[] abel = new byte[0x1A];
            "FPK\0"u8.CopyTo(abel);
            BinaryPrimitives.WriteInt32LittleEndian(abel.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(abel.AsSpan(8, 4), 6);
            BinaryPrimitives.WriteUInt32LittleEndian(abel.AsSpan(12, 4), 26);
            WriteFixedAscii(abel, 20, 6, "a.bin\0");
            using var sa = new MemoryBinarySource(abel);
            Assert.Equal("archive.abel.fpk", registry.MatchArchive("a.fpk", sa, Default.Limits)?.Format.FormatId);
            Assert.False(Batch4Formats["archive.moonhir.fpk"].Probe("a.fpk", sa, Default.Limits).IsMatch);
        }
        // 5. Hypatia !WBM vs WildBug WPX\x1ABMP
        {
            byte[] hyp = new byte[32];
            "!WBM"u8.CopyTo(hyp);
            BinaryPrimitives.WriteUInt16LittleEndian(hyp.AsSpan(4, 2), 2);
            BinaryPrimitives.WriteUInt16LittleEndian(hyp.AsSpan(6, 2), 2);
            using var s = new MemoryBinarySource(hyp);
            Assert.False(Batch4Formats["image.wildbug.wbm"].Probe("a.wbm", s, Default.Limits).IsMatch);
        }
        // 6. Ankh MSK ("msk\0") vs MAI MSK
        {
            byte[] ankh = new byte[32];
            "msk\0"u8.CopyTo(ankh);
            BinaryPrimitives.WriteInt32LittleEndian(ankh.AsSpan(4, 4), 2);
            BinaryPrimitives.WriteInt32LittleEndian(ankh.AsSpan(8, 4), 2);
            using var s = new MemoryBinarySource(ankh);
            Assert.False(Batch4Formats["image.mai.msk"].Probe("a.msk", s, Default.Limits).IsMatch);
        }
        // 7. Standard media & zero buffers rejected by all 47 formats.
        byte[][] stdSignatures =
        [
            [], [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], [0xFF, 0xD8, 0xFF, 0xE0],
            "BM"u8.ToArray(), "GIF89a"u8.ToArray(), "RIFF____WAVE"u8.ToArray(), "OggS"u8.ToArray(),
            "ID3"u8.ToArray(), [0xFF, 0xFB, 0x90, 0x00], "PK\x03\x04"u8.ToArray(), "MZ"u8.ToArray(),
            "\x7fELF"u8.ToArray()
        ];
        foreach (var fmt in Batch4Formats.Values)
        {
            var exts = fmt.KnownExtensions.Count > 0 ? fmt.KnownExtensions : [".dat"];
            foreach (string ext in exts)
            foreach (byte[] sig in stdSignatures)
            {
                byte[] buf = new byte[1080];
                if (sig.Length > 0) sig.CopyTo(buf, 0);
                using var s = new MemoryBinarySource(buf);
                Assert.False(fmt.Probe("00000001" + ext, s, Default.Limits).IsMatch, $"{fmt.FormatId} matched std sig on {ext}");
            }
        }
        // 8. Companion .dat formats do not outrank Cyberworks DATA (0.35).
        byte[] dummy = new byte[128];
        dummy[0] = 0x11; dummy[1] = 0x22;
        using (var s = new MemoryBinarySource(dummy))
        {
            var match = registry.MatchArchive("Data01.dat", s, Default.Limits);
            Assert.NotNull(match);
            Assert.DoesNotContain(match!.Value.Format.FormatId, new[] { "archive.hecate.dat", "archive.origin.heddat", "archive.jamcreation.dat" });
        }
    }

    [Fact]
    public async Task ArchivesRoundTripGroups1To6()
    {
        // 1. archive.djsystem.dat (plain, ENCODE, NO-ENCODE)
        {
            byte[] encBody = Payload.Select(b => (byte)(b ^ 0xFF)).ToArray();
            byte[] encEntry = [.. "DJCODE NLINE-ENCODE\n"u8, .. encBody];
            byte[] noEncPlain = "AB\r\nC"u8.ToArray();
            byte[] noEncBody = [(byte)('A' ^ 0xFF), (byte)('B' ^ 0xFF), (byte)'\r', (byte)'\n', (byte)('C' ^ 0xFF)];
            byte[] noEncEntry = [.. "DJCODE NLINE-NO-ENCODE\n"u8, .. noEncBody];
            string list1 = "FILECMB-DATA-LIST-IN\nplain.bin\t00000\t00000\nLIST-END\n";
            int hdrLen = Encoding.ASCII.GetByteCount(
                $"FILECMB-DATA-LIST-IN\nplain.bin\t0000\t0000\nenc.txt\t0000\t0000\nnoenc.txt\t0000\t0000\nLIST-END\n");
            _ = list1;
            int off0 = hdrLen;
            int off1 = off0 + Payload.Length;
            int off2 = off1 + encEntry.Length;
            int off3 = off2 + noEncEntry.Length;
            string hdr = $"FILECMB-DATA-LIST-IN\nplain.bin\t{off0:D4}\t{off1:D4}\nenc.txt\t{off1:D4}\t{off2:D4}\nnoenc.txt\t{off2:D4}\t{off3:D4}\nLIST-END\n";
            byte[] dat = [.. Encoding.ASCII.GetBytes(hdr), .. Payload, .. encEntry, .. noEncEntry];
            await using var session = await OpenArchiveAsync("archive.djsystem.dat", "a.dat", dat);
            var entries = await ListEntriesAsync(session);
            Assert.Equal(3, entries.Count);
            Assert.Equal(Payload, await ExtractEntryAsync(session, entries[0]));
            Assert.Equal(Payload, await ExtractEntryAsync(session, entries[1]));
            Assert.Equal(noEncPlain, await ExtractEntryAsync(session, entries[2]));
        }

        // 2. archive.emic.pack (Layout A encrypted & Layout B plain)
        {
            byte[] key = Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 3)).ToArray();
            byte[] encHdrKey = key.Select(b => (byte)(b ^ 0xAA)).ToArray();
            byte[] nameBytes = "test.bin"u8.ToArray();
            int dataOff = 0x2C + 4 + nameBytes.Length + 8;
            byte[] raw = [.. "PACK"u8, .. U32(1), .. encHdrKey, .. I32(1), .. I32(nameBytes.Length), .. nameBytes, .. U32((uint)Payload.Length), .. U32((uint)dataOff), .. Payload];
            for (int i = 0x2C; i < raw.Length; i++) raw[i] ^= key[i % 32];
            await AssertArchiveRoundTripAsync("archive.emic.pack", "a.pac", raw, "test.bin", Payload);

            byte[] keyB = new byte[32];
            byte[] rawB = [.. "PACK"u8, .. I32(1), .. U32(0), .. keyB, .. I32(nameBytes.Length), .. nameBytes, .. U32((uint)Payload.Length), .. U32((uint)dataOff), .. Payload];
            await AssertArchiveRoundTripAsync("archive.emic.pack", "b.pac", rawB, "test.bin", Payload);
        }

        // 3. archive.hecate.dat (.dat + .lib + missing companion)
        {
            byte[] hKey = Encoding.UTF8.GetBytes("プッチンプリン食べたいなー");
            byte[] encBlock = AesEncryptCbc(Payload[..8], hKey);
            byte[] remBlock = Payload[8..];
            byte[] dat = [.. encBlock, .. remBlock];
            byte[] libPlain = new byte[8 + 0x228];
            I64(1).CopyTo(libPlain, 0);
            WriteFixedAscii(libPlain, 8, 0x200, "intro");
            I64(Payload.Length).CopyTo(libPlain, 8 + 0x200);
            I64(encBlock.Length).CopyTo(libPlain, 8 + 0x208);
            I64(remBlock.Length).CopyTo(libPlain, 8 + 0x210);
            I64(0).CopyTo(libPlain, 8 + 0x218);
            byte[] libEnc = AesEncryptCbc(libPlain, hKey);
            var ctx = new OperationContext { CompanionResolver = new MapResolver(new() { ["script.lib"] = libEnc, ["script.dat"] = dat }) };
            await AssertArchiveRoundTripAsync("archive.hecate.dat", "script.dat", dat, "intro.ks", Payload, ctx, skipTrunc: true);
            await AssertArchiveRoundTripAsync("archive.hecate.dat", "script.lib", libEnc, "intro.ks", Payload, ctx, skipTrunc: true);
            // Missing companion
            using var sDat = new MemoryBinarySource(dat);
            var miss = await ((IArchiveFormat)Batch4Formats["archive.hecate.dat"]).OpenAsync("script.dat", sDat, Default);
            Assert.Equal(DiagnosticCode.MissingCompanion, miss.Error?.Code);
        }

        // 4. archive.mai.mai (with folder table)
        {
            int dataOff = 0x10 + 0x18 + 8;
            byte[] arc = new byte[dataOff + Payload.Length];
            "MAI\n"u8.CopyTo(arc);
            U32((uint)arc.Length).CopyTo(arc, 4);
            I32(1).CopyTo(arc, 8);
            arc[0x0D] = 2;
            U16(1).CopyTo(arc, 0x0E);
            WriteFixedAscii(arc, 0x10, 0x10, "a.bin");
            U32((uint)dataOff).CopyTo(arc, 0x20);
            U32((uint)Payload.Length).CopyTo(arc, 0x24);
            WriteFixedAscii(arc, 0x28, 4, "bg");
            I32(0).CopyTo(arc, 0x2C);
            Payload.CopyTo(arc, dataOff);
            await AssertArchiveRoundTripAsync("archive.mai.mai", "a.arc", arc, "bg/a.bin", Payload);
        }

        // 5. archive.patisserie.oz (DATA + DFLT + optional .lst)
        {
            byte[] z = ZlibCompress(Payload);
            byte[] e0 = [.. "DATA"u8, .. U32((uint)Payload.Length), .. Payload];
            byte[] e1 = [.. "DFLT"u8, .. U32((uint)z.Length), .. U32((uint)Payload.Length), .. z];
            int off0 = 12 + 8;
            int off1 = off0 + e0.Length;
            byte[] oz = [0x4F, 0x5A, 0x00, 0x01, .. "OFST"u8, .. I32(8), .. U32((uint)off0), .. U32((uint)off1), .. e0, .. e1];
            var ctx = new OperationContext { CompanionResolver = new MapResolver(new() { ["pack.lst"] = "first.bin\nsecond.bin\n"u8.ToArray() }) };
            await using var session = await OpenArchiveAsync("archive.patisserie.oz", "pack.bin", oz, ctx);
            var entries = await ListEntriesAsync(session);
            Assert.Equal(["first.bin", "second.bin"], entries.Select(e => e.NormalizedPath).ToArray());
            Assert.Equal(Payload, await ExtractEntryAsync(session, entries[0]));
            Assert.Equal(Payload, await ExtractEntryAsync(session, entries[1]));
        }

        // 6. archive.zyx.bdf (base + incremental frame -> PNG)
        {
            // 2x1 BGR24: base frame literal cmd=6 (6-4=2 pixels), inc frame skip 1 pixel (cmd=5,1) + literal 1 (cmd=7, 3 bytes)
            byte[] f0 = [6, 10, 20, 30, 40, 50, 60];
            byte[] f1 = [5, 1, 7, 70, 80, 90];
            byte[] bdf = new byte[4 + 2 * 0x1C + f0.Length + f1.Length];
            I32(2).CopyTo(bdf, 0);
            // Frame 0
            U32(0).CopyTo(bdf, 4); U32((uint)f0.Length).CopyTo(bdf, 8); I32(0).CopyTo(bdf, 12);
            I32(2).CopyTo(bdf, 4 + 0x14); I32(1).CopyTo(bdf, 4 + 0x18);
            // Frame 1
            int idx1 = 4 + 0x1C;
            U32((uint)f0.Length).CopyTo(bdf, idx1); U32((uint)f1.Length).CopyTo(bdf, idx1 + 4); I32(1).CopyTo(bdf, idx1 + 8);
            I32(2).CopyTo(bdf, idx1 + 0x14); I32(1).CopyTo(bdf, idx1 + 0x18);
            f0.CopyTo(bdf, 4 + 2 * 0x1C);
            f1.CopyTo(bdf, 4 + 2 * 0x1C + f0.Length);
            await using var session = await OpenArchiveAsync("archive.zyx.bdf", "anim.bdf", bdf);
            var entries = await ListEntriesAsync(session);
            Assert.Equal(["anim#00.png", "anim#01.png"], entries.Select(e => e.NormalizedPath).ToArray());
            byte[] p1 = await ExtractEntryAsync(session, entries[1]);
            Assert.True(p1.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
        }
    }

    [Fact]
    public async Task ArchivesRoundTripGroups7To11()
    {
        // 7. archive.advscripter.md002 (v1 plain, v4 name-enc, v5 xor, v9 rot+LZSS)
        foreach (int ver in new[] { 1, 4, 5, 9 })
        {
            uint key = 0x13579BDFu;
            byte[] keyBytes = U32(key);
            byte[] packed = ver == 9 ? LzssLiterals(Payload) : Payload;
            byte[] storedData = ver == 5 ? packed.Select(b => (byte)(b ^ 0xFF)).ToArray() : packed;
            byte[] pak = new byte[0x28 + 0x30 + storedData.Length];
            "MD002"u8.CopyTo(pak);
            U32(key).CopyTo(pak, 0x1C);
            pak[0x20] = (byte)('0' + ver);
            "00V"u8.CopyTo(pak.AsSpan(0x21));
            I32(1).CopyTo(pak, 0x24);
            WriteFixedAscii(pak, 0x28, 0x20, "a.bin");
            if (ver is 4 or 9)
                for (int i = 0; i < 28; i++) pak[0x28 + i] ^= keyBytes[i & 3];
            I32(ver == 9 ? 1 : 0).CopyTo(pak, 0x28 + 0x20);
            uint off = 0x58, unp = (uint)Payload.Length, pkd = (uint)storedData.Length;
            if (ver == 9)
            {
                off = ((off >> 15) | (off << 17)) ^ key;
                unp = ((unp >> 14) | (unp << 18)) ^ key;
                pkd = ((pkd >> 13) | (pkd << 19)) ^ key;
            }
            else if (ver == 4)
            {
                off = (off << 1) ^ key;
                unp = (unp << 2) ^ key;
                pkd = (pkd << 3) ^ key;
            }
            U32(off).CopyTo(pak, 0x28 + 0x24);
            U32(unp).CopyTo(pak, 0x28 + 0x28);
            U32(pkd).CopyTo(pak, 0x28 + 0x2C);
            storedData.CopyTo(pak, 0x58);
            await AssertArchiveRoundTripAsync("archive.advscripter.md002", $"v{ver}.pak", pak, "a.bin", Payload);
        }

        // 8. archive.gamesystem.chr (baseline + overlay -> 2 PNGs)
        {
            byte[] rgb = [0x7F, 10, 20, 30, 0xFF]; // 1x1 literal pixel (alpha=255) + row end
            byte[] chr = new byte[0x20 + rgb.Length + 4 + 16 + 4];
            int rgbSize = 0x20 + rgb.Length;
            U32((uint)chr.Length).CopyTo(chr, 0);
            I32(rgbSize).CopyTo(chr, 4);
            U32(1).CopyTo(chr, 8);
            U32(1).CopyTo(chr, 12);
            rgb.CopyTo(chr, 0x20);
            U32(20).CopyTo(chr, rgbSize);
            I32(1).CopyTo(chr, rgbSize + 8);
            BinaryPrimitives.WriteInt16LittleEndian(chr.AsSpan(rgbSize + 0x10, 2), 1);
            BinaryPrimitives.WriteInt16LittleEndian(chr.AsSpan(rgbSize + 0x12, 2), 1);
            chr[rgbSize + 0x14] = 1; chr[rgbSize + 0x15] = 2; chr[rgbSize + 0x16] = 3; chr[rgbSize + 0x17] = 0x80;
            await using var session = await OpenArchiveAsync("archive.gamesystem.chr", "hero.chr", chr);
            var entries = await ListEntriesAsync(session);
            Assert.Equal(["hero#00.png", "hero#01.png"], entries.Select(e => e.NormalizedPath).ToArray());
            byte[] png0 = await ExtractEntryAsync(session, entries[0]);
            byte[] png1 = await ExtractEntryAsync(session, entries[1]);
            Assert.Equal((byte)0x89, png0[0]);
            Assert.Equal((byte)0x89, png1[0]);
        }

        // 9. archive.gamesystem.cmp (plain + Wave6Schemes KnownKey + explicit key + wrong key)
        {
            byte[] nameUtf16 = Encoding.Unicode.GetBytes("a.txt");
            byte[] entryPacked = [.. U32((uint)Payload.Length), .. CmpLzLiterals(Payload)];
            byte[] idxPlain = [.. U32(0), (byte)(nameUtf16.Length / 2), 1, 0, 0, 0, 0, .. nameUtf16, .. U32((uint)entryPacked.Length), 0, 0, 0, 0, 0];
            byte[] idxPacked = CmpLzLiterals(idxPlain);
            byte[] plainCmp = [.. entryPacked, .. I32(idxPlain.Length), .. idxPacked, .. "PACK"u8, .. U32((uint)entryPacked.Length)];
            await AssertArchiveRoundTripAsync("archive.gamesystem.cmp", "plain.cmp", plainCmp, "a.txt", Payload);

            byte[] knownKey = Wave6Schemes.DecodeBase64(Wave6Schemes.GetObjectValues("CMP", "KnownKeys")[0])!;
            byte[] encIdx = idxPacked.Select((b, i) => (byte)(b ^ knownKey[i % knownKey.Length])).ToArray();
            uint encSig = BinaryPrimitives.ReadUInt32LittleEndian("PACK"u8) ^ BinaryPrimitives.ReadUInt32LittleEndian(knownKey);
            byte[] encCmp = [.. entryPacked, .. I32(idxPlain.Length), .. encIdx, .. U32(encSig), .. U32((uint)entryPacked.Length)];
            await AssertArchiveRoundTripAsync("archive.gamesystem.cmp", "enc.cmp", encCmp, "a.txt", Payload);

            // Unknown key requires cmp_key
            byte[] customKey = [0x12, 0x34, 0x56, 0x78];
            byte[] customIdx = idxPacked.Select((b, i) => (byte)(b ^ customKey[i % customKey.Length])).ToArray();
            uint customSig = BinaryPrimitives.ReadUInt32LittleEndian("PACK"u8) ^ BinaryPrimitives.ReadUInt32LittleEndian(customKey);
            byte[] customCmp = [.. entryPacked, .. I32(idxPlain.Length), .. customIdx, .. U32(customSig), .. U32((uint)entryPacked.Length)];
            using (var s = new MemoryBinarySource(customCmp))
                Assert.Equal(DiagnosticCode.KeyRequired, (await ((IArchiveFormat)Batch4Formats["archive.gamesystem.cmp"]).OpenAsync("c.cmp", s, Default)).Error?.Code);
            var keyCtx = new OperationContext { Keys = new DictKeyProvider(new() { ["cmp_key"] = "12345678" }) };
            await using (var s = await OpenArchiveAsync("archive.gamesystem.cmp", "c.cmp", customCmp, keyCtx, expectProbe: false))
            {
                var entry = Assert.Single(await ListEntriesAsync(s));
                Assert.Equal("a.txt", entry.NormalizedPath);
                Assert.Equal(Payload, await ExtractEntryAsync(s, entry));
            }
        }

        // 10. archive.gamesystem.dat (6-bit packed entry name)
        {
            static byte[] PackName(string stem, string ext)
            {
                string full = stem.PadRight(12, ' ')[..12] + ext.PadRight(4, ' ')[..4];
                byte[] res = new byte[12];
                for (int i = 0, s = 0; i < 12; i += 3, s += 4)
                {
                    int w = (((full[s] - 0x20) & 0x3F) << 18) | (((full[s + 1] - 0x20) & 0x3F) << 12) |
                            (((full[s + 2] - 0x20) & 0x3F) << 6) | ((full[s + 3] - 0x20) & 0x3F);
                    res[i] = (byte)(w >> 16); res[i + 1] = (byte)(w >> 8); res[i + 2] = (byte)w;
                }
                return res;
            }
            byte[] dat = new byte[0x800];
            U32(3).CopyTo(dat, 0); // index_size = 3 * 512 = 0x600
            PackName("TEST", "TXT").CopyTo(dat, 0x400);
            U32(3).CopyTo(dat, 0x40C);
            dat.AsSpan(0x410, 12).Fill(0xFF);
            U32(4).CopyTo(dat, 0x41C);
            Payload.CopyTo(dat, 0x600);
            byte[] expectedSector = new byte[0x200];
            Payload.CopyTo(expectedSector, 0);
            await AssertArchiveRoundTripAsync("archive.gamesystem.dat", "gs.dat", dat, "TEST.TXT", expectedSector);
        }

        // 11. archive.gamesystem.puremail (packed + storedSize)
        {
            byte[] entryPacked = [.. U32((uint)Payload.Length), .. PureMailLzLiterals(Payload)];
            byte[] idxPlain = new byte[0x50];
            I32(0x02010000).CopyTo(idxPlain, 0); // IsPacked + StoredSize
            WriteFixedAscii(idxPlain, 4, 0x40, "pm.txt");
            U32(0).CopyTo(idxPlain, 0x44);
            U32((uint)entryPacked.Length).CopyTo(idxPlain, 0x48);
            U32((uint)Payload.Length).CopyTo(idxPlain, 0x4C);
            byte[] idxPacked = PureMailLzLiterals(idxPlain);
            byte[] pm = [.. entryPacked, .. idxPacked, .. U32((uint)idxPacked.Length ^ 0xF0F0F0F0u), .. U32((uint)idxPlain.Length ^ 0xF0F0F0F0u), .. U32(0)];
            await AssertArchiveRoundTripAsync("archive.gamesystem.puremail", "pm.dat", pm, "pm.txt", Payload);
        }

        // 12. archive.origin.heddat (.dat + .hed with Ogg + missing companion)
        {
            byte[] oggPayload = [.. "OggS"u8, 1, 2, 3, 4];
            byte[] dat = [.. new byte[0xD], .. oggPayload];
            byte[] nameEnc = "bgm.bin"u8.ToArray().Select(b => (byte)(b ^ 0xFF)).ToArray();
            byte[] hed = [(byte)nameEnc.Length, .. nameEnc, .. U32(0)];
            var ctx = new OperationContext { CompanionResolver = new MapResolver(new() { ["BGM.HED"] = hed, ["BGM.DAT"] = dat }) };
            await AssertArchiveRoundTripAsync("archive.origin.heddat", "BGM.DAT", dat, "bgm.ogg", oggPayload, ctx, skipTrunc: true);
            await AssertArchiveRoundTripAsync("archive.origin.heddat", "BGM.HED", hed, "bgm.ogg", oggPayload, ctx, skipTrunc: true);
            using (var s = new MemoryBinarySource(dat))
                Assert.Equal(DiagnosticCode.MissingCompanion, (await ((IArchiveFormat)Batch4Formats["archive.origin.heddat"]).OpenAsync("BGM.DAT", s, Default)).Error?.Code);
        }

        // 13. archive.origin.gaf (2x1 Gray8 RLE -> PNG)
        {
            byte[] gaf = [.. U32(2), .. U32(1), .. I32(1), 0x80, 2];
            await AssertArchiveRoundTripAsync("archive.origin.gaf", "gaf", gaf, "gaf#0000.png", [], checkPng: true);
        }

        // 14. archive.speed.rec (plain entry + compressed BGRA image entry)
        {
            byte[] nameRec = new byte[0x10];
            WriteFixedAscii(nameRec, 0, 0x10, "a.bin");
            byte[] nameRecImg = new byte[0x10];
            WriteFixedAscii(nameRecImg, 0, 0x10, "b.bmp");
            // 1x1 BGRA encoded as 4 MSB-first 0+8bit literals: 0,B,0,G,0,R,0,A = 36 bits = 5 bytes
            byte[] imgLz = [0x08, 0x40, 0x40, 0x08, 0x00]; // wait: pack cleanly
            // Use bit writer: 0+10, 0+20, 0+30, 0+255
            using var bw = new MemoryStream();
            {
                int buf = 0, cnt = 0;
                void Put(int v, int n) { buf = (buf << n) | (v & ((1 << n) - 1)); cnt += n; while (cnt >= 8) { cnt -= 8; bw.WriteByte((byte)(buf >> cnt)); } }
                foreach (byte ch in new byte[] { 10, 20, 30, 255 }) { Put(0, 1); Put(ch, 8); }
                if (cnt > 0) bw.WriteByte((byte)(buf << (8 - cnt)));
            }
            imgLz = bw.ToArray();
            byte[] entry0 = [.. U32((uint)Payload.Length), .. Payload];
            byte[] entry1 = [.. I32(1), .. I32(1), .. U32(4), .. U32((uint)imgLz.Length), .. imgLz];
            byte[] rec = [.. U32(0x10), .. I32(2), .. I32(2), .. I32(0),
                .. nameRec, .. nameRecImg, .. new byte[0x20],
                .. U32(4), .. I32(2), .. I32(2), .. I32(0),
                .. U32(0), .. U32((uint)entry0.Length), .. new byte[8], .. I32(0),
                .. entry0, .. entry1];
            await using var session = await OpenArchiveAsync("archive.speed.rec", "test.rec", rec);
            var entries = await ListEntriesAsync(session);
            Assert.Equal(["a.bin", "b.png"], entries.Select(e => e.NormalizedPath).ToArray());
            Assert.Equal(Payload, await ExtractEntryAsync(session, entries[0]));
            Assert.Equal((byte)0x89, (await ExtractEntryAsync(session, entries[1]))[0]);
        }
    }

    [Fact]
    public async Task ArchivesRoundTripGroups12To19()
    {
        // 15. archive.wildbug.wbp (v3 & v4)
        {
            byte[] nm = "a.bin"u8.ToArray();
            byte[] idx3 = new byte[0x14 + nm.Length];
            U32((uint)(0x20 + idx3.Length)).CopyTo(idx3, 0);
            U32((uint)Payload.Length).CopyTo(idx3, 4);
            idx3[9] = (byte)nm.Length;
            nm.CopyTo(idx3, 0x14);
            byte[] wbp3 = new byte[0x20 + idx3.Length + Payload.Length];
            "ARCFORM3 WBUG "u8.CopyTo(wbp3);
            I32(1).CopyTo(wbp3, 0x10);
            U32(0x20).CopyTo(wbp3, 0x14);
            U32((uint)idx3.Length).CopyTo(wbp3, 0x18);
            U32((uint)(0x20 + idx3.Length)).CopyTo(wbp3, 0x1C);
            idx3.CopyTo(wbp3, 0x20);
            Payload.CopyTo(wbp3, 0x20 + idx3.Length);
            await AssertArchiveRoundTripAsync("archive.wildbug.wbp", "v3.wbp", wbp3, "a.bin", Payload);

            byte[] dirName = "d/"u8.ToArray();
            byte dirHash = (byte)dirName.Sum(b => (int)b);
            byte resHash = (byte)nm.Sum(b => (int)b);
            int dirOff = 0x824;
            int dirRecLen = 5 + dirName.Length + 1; // +1 terminator byte
            int resOff = dirOff + dirRecLen;
            int resStep = (0x18 + nm.Length) & ~3;
            int dataOff = resOff + resStep + 1;
            byte[] wbp4 = new byte[dataOff + Payload.Length];
            "ARCFORM4 WBUG "u8.CopyTo(wbp4);
            I32(1).CopyTo(wbp4, 0x10);
            U32((uint)dirOff).CopyTo(wbp4, 0x14);
            U32((uint)(dataOff - dirOff)).CopyTo(wbp4, 0x18);
            U32((uint)dataOff).CopyTo(wbp4, 0x1C);
            U32((uint)dirOff).CopyTo(wbp4, 0x24 + dirHash * 4);
            U32((uint)resOff).CopyTo(wbp4, 0x424 + resHash * 4);
            wbp4[dirOff] = dirHash; wbp4[dirOff + 1] = (byte)dirName.Length; U16(1).CopyTo(wbp4, dirOff + 2);
            dirName.CopyTo(wbp4, dirOff + 4);
            wbp4[resOff] = resHash; wbp4[resOff + 1] = (byte)nm.Length; U16(1).CopyTo(wbp4, resOff + 2);
            U32((uint)dataOff).CopyTo(wbp4, resOff + 4); U32((uint)Payload.Length).CopyTo(wbp4, resOff + 8);
            nm.CopyTo(wbp4, resOff + 0x14);
            Payload.CopyTo(wbp4, dataOff);
            await AssertArchiveRoundTripAsync("archive.wildbug.wbp", "v4.wbp", wbp4, "d/a.bin", Payload);
        }

        // 16. archive.activesoft.adpack (standard + voice 0x4000)
        {
            byte[] std = new byte[2 + 32 + Payload.Length];
            U16(2).CopyTo(std, 0);
            WriteFixedAscii(std, 2, 8, "HELLO");
            WriteFixedAscii(std, 10, 4, "BIN");
            U32(34).CopyTo(std, 14);
            U32((uint)std.Length).CopyTo(std, 30);
            Payload.CopyTo(std, 34);
            await AssertArchiveRoundTripAsync("archive.activesoft.adpack", "a.pak", std, "HELLO.BIN", Payload);

            byte[] voice = new byte[4 + 16 + 16 + Payload.Length];
            U16(0x4000).CopyTo(voice, 0);
            U16(2).CopyTo(voice, 2);
            U32(36).CopyTo(voice, 8);
            U32((uint)voice.Length).CopyTo(voice, 16);
            WriteFixedAscii(voice, 20, 8, "V001");
            WriteFixedAscii(voice, 28, 4, "WAV");
            U32((uint)Payload.Length).CopyTo(voice, 32);
            Payload.CopyTo(voice, 36);
            await AssertArchiveRoundTripAsync("archive.activesoft.adpack", "v.pak", voice, "V001.WAV", Payload);
        }

        // 17. archive.animegamesystem.ani (keyframe + delta -> 2 PNGs)
        {
            // 1x1 RGB CG frame: type 0x10 (RGB, no rect), w=1, h=1, pixel: 0x80, 0x10, 0x20 => b=(0+0)*2=0, g=0x10, r=0x20
            byte[] cg0 = [0x10, 1, 0, 1, 0, 0x80, 0x10, 0x20];
            // frame 1: type 0x11 (RGB with rect 0,0,1,1), skip 1 pixel (0x01)
            byte[] cg1 = [0x11, 1, 0, 1, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0x01];
            byte[] ani = [.. U32(8), .. U32((uint)(8 + cg0.Length)), .. cg0, .. cg1];
            await using var session = await OpenArchiveAsync("archive.animegamesystem.ani", "test.ani", ani);
            var entries = await ListEntriesAsync(session);
            Assert.Equal(["0000.png", "0001.png"], entries.Select(e => e.NormalizedPath).ToArray());
            Assert.Equal((byte)0x89, (await ExtractEntryAsync(session, entries[0]))[0]);
            Assert.Equal((byte)0x89, (await ExtractEntryAsync(session, entries[1]))[0]);
        }

        // 18. archive.animegamesystem.dat (plain + Wave6Schemes encrypted script.dat + explicit key + missing key)
        {
            byte[] MakeAgs(string entryName, byte[] content)
            {
                byte[] buf = new byte[6 + 0x18 + content.Length];
                "pack"u8.CopyTo(buf);
                U16(1).CopyTo(buf, 4);
                WriteFixedAscii(buf, 6, 0x10, entryName);
                U32(0x1E).CopyTo(buf, 0x16);
                U32((uint)content.Length).CopyTo(buf, 0x1A);
                content.CopyTo(buf, 0x1E);
                return buf;
            }
            await AssertArchiveRoundTripAsync("archive.animegamesystem.dat", "data.dat", MakeAgs("a.bin", Payload), "a.bin", Payload);
            // Known scheme: Love Fetish script.dat -> Initial=41, Increment=13
            byte[] encBody = (byte[])Payload.Clone();
            byte k = 41;
            for (int i = 0; i < encBody.Length; i++) { encBody[i] ^= k; k = unchecked((byte)(k + 13)); }
            await AssertArchiveRoundTripAsync("archive.animegamesystem.dat", "script.dat", MakeAgs("s.txt", encBody), "s.txt", Payload);
            // Unknown key on script.dat -> KeyRequired
            byte[] badBody = [0x81, 0x82, 0x83, 0x84, 0x85, 0x86];
            using (var s = new MemoryBinarySource(MakeAgs("s.bin", badBody)))
                Assert.Equal(DiagnosticCode.KeyRequired, (await ((IArchiveFormat)Batch4Formats["archive.animegamesystem.dat"]).OpenAsync("script.dat", s, Default)).Error?.Code);
            // Explicit key works
            var agsCtx = new OperationContext { Keys = new DictKeyProvider(new() { ["ags_key"] = "41,13" }) };
            await AssertArchiveRoundTripAsync("archive.animegamesystem.dat", "script.dat", MakeAgs("s.txt", encBody), "s.txt", Payload, agsCtx, skipTrunc: true);
        }

        // 19. archive.glib.gml
        {
            byte[] subst = Enumerable.Range(0, 256).Select(i => (byte)(i ^ 0x5A)).ToArray();
            byte[] nm = "g.bin"u8.ToArray();
            byte[] idxPlain = [.. subst, .. I32(1), .. I32(nm.Length), .. nm, .. U32(0), .. U32((uint)Payload.Length), .. Payload[..4]];
            byte[] idxPacked = GLibLzLiterals(idxPlain);
            for (int i = 0; i < idxPacked.Length; i++) idxPacked[i] ^= 0xFF;
            byte[] entryData = (byte[])Payload.Clone();
            for (int i = 4; i < entryData.Length; i++) entryData[i] ^= 0x5A; // self-inverse
            for (int i = 0; i < 4; i++) entryData[i] = 0; // header restored from index
            byte[] gml = [.. "GML_ARC\0"u8, .. U32((uint)(0x14 + idxPacked.Length)), .. U32((uint)idxPlain.Length), .. U32((uint)idxPacked.Length), .. idxPacked, .. entryData];
            await AssertArchiveRoundTripAsync("archive.glib.gml", "a.g", gml, "g.bin", Payload);
        }

        // 20. archive.jamcreation.dat (+ 00000000.dat + raw/enc/zlib + missing companion)
        {
            static byte[] JamEnc(byte[] src)
            {
                byte[] dst = (byte[])src.Clone();
                byte prev = dst[0];
                for (int i = 1; i < dst.Length; i++)
                {
                    byte nextPrev = dst[i];
                    dst[i] = unchecked((byte)(dst[i] + i + prev));
                    prev = nextPrev;
                }
                return dst;
            }
            byte[] zPayload = ZlibCompress(Payload);
            byte[] encPayload = JamEnc(Payload);
            byte[] dat = [.. Payload, .. encPayload, .. zPayload];

            byte[] entriesRaw = new byte[4 * 24];
            // entry 0: directory
            U32(0x80000000u).CopyTo(entriesRaw, 0x10);
            // entry 1: raw
            I32(0).CopyTo(entriesRaw, 24); U32(0).CopyTo(entriesRaw, 28); U32((uint)Payload.Length).CopyTo(entriesRaw, 32); U32((uint)Payload.Length).CopyTo(entriesRaw, 36);
            // entry 2: encrypted
            I32(0).CopyTo(entriesRaw, 48); U32((uint)Payload.Length).CopyTo(entriesRaw, 52); U32((uint)encPayload.Length).CopyTo(entriesRaw, 56); U32((uint)Payload.Length).CopyTo(entriesRaw, 60); U32(0x200).CopyTo(entriesRaw, 64);
            // entry 3: zlib
            I32(0).CopyTo(entriesRaw, 72); U32((uint)(Payload.Length + encPayload.Length)).CopyTo(entriesRaw, 76); U32((uint)zPayload.Length).CopyTo(entriesRaw, 80); U32((uint)Payload.Length).CopyTo(entriesRaw, 84); U32(0x100).CopyTo(entriesRaw, 88);

            byte[] names = "sub\0raw.bin\0enc.bin\0z.bin\0"u8.ToArray();
            byte[] namesIdx = [.. I32(0), .. I32(4), .. I32(12), .. I32(20)];
            byte[] arcNames = "00000001.dat\0"u8.ToArray();
            byte[] arcNamesIdx = I32(0);
            byte[] s0 = [.. I32(4), .. JamEnc(entriesRaw)];
            byte[] s1 = [.. I32(4), .. JamEnc(namesIdx)];
            byte[] s2 = JamEnc(names);
            byte[] s3 = [.. I32(1), .. JamEnc(arcNamesIdx)];
            byte[] s4 = JamEnc(arcNames);
            int p0 = 0x40, p1 = p0 + s0.Length, p2 = p1 + s1.Length, p3 = p2 + s2.Length, p4 = p3 + s3.Length;
            byte[] idx = [.. new byte[0x14], .. U32(1),
                .. U32((uint)p0), .. U32((uint)s0.Length),
                .. U32((uint)p1), .. U32((uint)s1.Length),
                .. U32((uint)p2), .. U32((uint)s2.Length),
                .. U32((uint)p3), .. U32((uint)s3.Length),
                .. U32((uint)p4), .. U32((uint)s4.Length),
                .. s0, .. s1, .. s2, .. s3, .. s4];
            var ctx = new OperationContext { CompanionResolver = new MapResolver(new() { ["00000000.dat"] = idx }) };
            await using (var session = await OpenArchiveAsync("archive.jamcreation.dat", "00000001.dat", dat, ctx))
            {
                var entries = await ListEntriesAsync(session);
                Assert.Equal(["sub/raw.bin", "sub/enc.bin", "sub/z.bin"], entries.Select(e => e.NormalizedPath).ToArray());
                Assert.Equal(Payload, await ExtractEntryAsync(session, entries[0]));
                Assert.Equal(Payload, await ExtractEntryAsync(session, entries[1]));
                Assert.Equal(Payload, await ExtractEntryAsync(session, entries[2]));
            }
            using (var s = new MemoryBinarySource(dat))
                Assert.Equal(DiagnosticCode.MissingCompanion, (await ((IArchiveFormat)Batch4Formats["archive.jamcreation.dat"]).OpenAsync("00000001.dat", s, Default)).Error?.Code);
        }

        // 21. archive.moonhir.fpk (plain + known key + explicit key + FBX)
        {
            static byte[] EncryptFpk(byte[] plain, uint key)
            {
                int paddedLen = (plain.Length + 3) & ~3;
                byte[] buf = new byte[paddedLen + 8];
                plain.CopyTo(buf, 0);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(paddedLen, 4), plain.Length);
                uint[] words = new uint[buf.Length / 4];
                for (int i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i * 4, 4));
                uint k1 = unchecked(key + (uint)buf.Length - 4u);
                uint k2 = key;
                for (int i = words.Length - 1; i >= 0; i--)
                {
                    uint plainW = words[i];
                    words[i] = unchecked((plainW ^ k2) + k1);
                    k2 = unchecked(((k2 - plainW) >> 7) ^ ((k1 + k2) << 7));
                    k1 = unchecked(k1 - 3u);
                }
                for (int i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(i * 4, 4), words[i]);
                return buf;
            }
            byte[] MakeFpk(byte[] body, bool enc)
            {
                byte[] f = new byte[0x10 + 0x18 + body.Length];
                "FPK\00100"u8.CopyTo(f);
                U32(0x10).CopyTo(f, 8);
                I32(1).CopyTo(f, 0x0C);
                U32(enc ? 1u : 0u).CopyTo(f, 0x10);
                U32(0x28).CopyTo(f, 0x14);
                U32((uint)body.Length).CopyTo(f, 0x18);
                WriteFixedAscii(f, 0x1C, 12, "x.bin");
                body.CopyTo(f, 0x28);
                return f;
            }
            await AssertArchiveRoundTripAsync("archive.moonhir.fpk", "p.fpk", MakeFpk(Payload, false), "x.bin", Payload);
            // Known key #1 from Wave6Schemes: 86494307
            await AssertArchiveRoundTripAsync("archive.moonhir.fpk", "k.fpk", MakeFpk(EncryptFpk(Payload, 86494307u), true), "x.bin", Payload);
            // FBX\x01 payload: header 16 bytes + ctl(1 byte: 0x00 = 4 literals) + 4 bytes
            byte[] fbx = [.. "FBX\x01"u8, 0, 0, 0, 16, .. I32(5), .. I32(4), 0x00, (byte)'A', (byte)'B', (byte)'C', (byte)'D'];
            await AssertArchiveRoundTripAsync("archive.moonhir.fpk", "f.fpk", MakeFpk(fbx, false), "x.bin", "ABCD"u8.ToArray());
            // Custom key
            byte[] customFpk = MakeFpk(EncryptFpk(Payload, 0xDEADBEEFu), true);
            using (var s = new MemoryBinarySource(customFpk))
                Assert.Equal(DiagnosticCode.KeyRequired, (await ((IArchiveFormat)Batch4Formats["archive.moonhir.fpk"]).OpenAsync("u.fpk", s, Default)).Error?.Code);
            var fpkCtx = new OperationContext { Keys = new DictKeyProvider(new() { ["fpk_key"] = "0xDEADBEEF" }) };
            await AssertArchiveRoundTripAsync("archive.moonhir.fpk", "u.fpk", customFpk, "x.bin", Payload, fpkCtx, skipTrunc: true);
        }

        // 22. archive.parsley.yanepack (with magic & headerless)
        {
            byte[] yp = new byte[12 + 0x28 + Payload.Length];
            "yanepack"u8.CopyTo(yp);
            I32(1).CopyTo(yp, 8);
            WriteFixedAscii(yp, 12, 0x20, "y.bin");
            U32(0x34).CopyTo(yp, 0x2C);
            U32((uint)Payload.Length).CopyTo(yp, 0x30);
            Payload.CopyTo(yp, 0x34);
            await AssertArchiveRoundTripAsync("archive.parsley.yanepack", "a.dat", yp, "y.bin", Payload);
        }

        // 23. archive.parsley.cg1 (CG & UCG)
        {
            byte[] nm = "pic"u8.ToArray();
            int off0 = 4 + nm.Length + 1 + 4;
            byte[] img = [.. U32(1), .. U32(1), 0, 0x77]; // 1x1 gray8
            byte[] cg1 = [.. I32(1), .. nm, 0, .. U32((uint)off0), .. img];
            await AssertArchiveRoundTripAsync("archive.parsley.cg1", "CG", cg1, "pic.png", [], checkPng: true);

            byte[] bgr565 = [0x1F, 0xF8]; // 1x1 red
            byte[] ucgImg = [.. U32(1), .. U32(1), 0, 0, 0, 0, 0, 0, 0, 0, .. LzssLiterals(bgr565)];
            byte[] ucg1 = [.. I32(1), .. nm, 0, .. U32((uint)off0), .. ucgImg];
            await AssertArchiveRoundTripAsync("archive.parsley.cg1", "UCG1", ucg1, "pic.png", [], checkPng: true);
        }

        // 24. archive.parsley.cg2
        {
            byte[] unp = new byte[0x400 + 4];
            unp[0] = 0; unp[1] = 0; unp[2] = 0xFF; // index 0 = red
            byte[] pkd = LzssLiterals(unp);
            byte[] cg2 = new byte[0x6000 + pkd.Length];
            WriteFixedAscii(cg2, 0, 0x20, "hero");
            U32(0).CopyTo(cg2, 0x20); U32(1).CopyTo(cg2, 0x24); U32(1).CopyTo(cg2, 0x28); U32((uint)pkd.Length).CopyTo(cg2, 0x2C);
            pkd.CopyTo(cg2, 0x6000);
            await AssertArchiveRoundTripAsync("archive.parsley.cg2", "CG", cg2, "hero.png", [], checkPng: true);
        }

        // 25. archive.parsley.desertcg (fallback CG#0000 & optional DTime.exe)
        {
            byte[] frame = new byte[0x408 + 4];
            U32(1).CopyTo(frame, 0); U32(1).CopyTo(frame, 4);
            frame[8] = 0x11; frame[9] = 0x22; frame[10] = 0x33;
            byte[] dcg = [.. I32(1), .. U32(12), 0, 0, 0, 0, .. frame];
            await AssertArchiveRoundTripAsync("archive.parsley.desertcg", "CG", dcg, "CG#0000.png", [], checkPng: true);

            // Synthetic PE32 DTime.exe with VA 0x49E348 -> ImageBase=0x400000, section VA=0x9E000, rawPtr=0x200
            byte[] exe = new byte[0x700];
            exe[0] = (byte)'M'; exe[1] = (byte)'Z';
            U32(0x80).CopyTo(exe, 0x3C);
            "PE\0\0"u8.CopyTo(exe.AsSpan(0x80));
            U16(1).CopyTo(exe, 0x86);
            U16(0xE0).CopyTo(exe, 0x94);
            U16(0x10B).CopyTo(exe, 0x98);
            U32(0x400000).CopyTo(exe, 0x98 + 28);
            int sec = 0x80 + 24 + 0xE0;
            WriteFixedAscii(exe, sec, 8, ".rdata");
            U32(0x1000).CopyTo(exe, sec + 8);
            U32(0x9E000).CopyTo(exe, sec + 12);
            U32(0x400).CopyTo(exe, sec + 16);
            U32(0x200).CopyTo(exe, sec + 20);
            WriteFixedAscii(exe, 0x200 + 0x348, 0x104, "desert_bg");
            var exeCtx = new OperationContext { CompanionResolver = new MapResolver(new() { ["../DTime.exe"] = exe }) };
            await AssertArchiveRoundTripAsync("archive.parsley.desertcg", "CG", dcg, "desert_bg.png", [], exeCtx, skipTrunc: true, checkPng: true);
        }

        // 26. archive.parsley.ucg
        {
            byte[] pkd = LzssLiterals([10, 20, 30, 255]);
            byte[] frame = [.. U32((uint)pkd.Length), 0, 0, 0, 0, .. U32(1), .. U32(1), 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. pkd];
            byte[] ucg = new byte[8 + 0x18 + frame.Length];
            U32(0x64).CopyTo(ucg, 0);
            I32(1).CopyTo(ucg, 4);
            WriteFixedAscii(ucg, 8, 0x14, "u1");
            U32(0x20).CopyTo(ucg, 0x1C);
            frame.CopyTo(ucg, 0x20);
            await AssertArchiveRoundTripAsync("archive.parsley.ucg", "CGPACK", ucg, "u1.png", [], checkPng: true);
        }

        // 27. archive.sohfu.ska (raw + LS8B)
        {
            byte[] lz = SohfuLzLiterals(Payload);
            byte[] ls8b = [.. "LS8B"u8, .. U32((uint)Payload.Length), .. U32((uint)lz.Length), .. lz];
            byte[] ska = new byte[8 + 48 + Payload.Length + ls8b.Length];
            "IPF2"u8.CopyTo(ska);
            I32(2).CopyTo(ska, 4);
            WriteFixedAscii(ska, 8, 16, "raw\0bin");
            U32(56).CopyTo(ska, 24); U32((uint)Payload.Length).CopyTo(ska, 28);
            WriteFixedAscii(ska, 32, 16, "cmp\0ls8b");
            U32((uint)(56 + Payload.Length)).CopyTo(ska, 48); U32((uint)ls8b.Length).CopyTo(ska, 52);
            Payload.CopyTo(ska, 56);
            ls8b.CopyTo(ska, 56 + Payload.Length);
            await using var session = await OpenArchiveAsync("archive.sohfu.ska", "a.ska", ska);
            var entries = await ListEntriesAsync(session);
            Assert.Equal(["raw.bin", "cmp.ls8b"], entries.Select(e => e.NormalizedPath).ToArray());
            Assert.Equal(Payload, await ExtractEntryAsync(session, entries[0]));
            Assert.Equal(Payload, await ExtractEntryAsync(session, entries[1]));
        }
    }

    private sealed class DictKeyProvider(Dictionary<string, string> keys) : IKeyMaterialProvider
    {
        public bool TryGetValue(string formatId, string keyName, out string? value)
        {
            if (keys.TryGetValue(keyName, out string? v)) { value = v; return true; }
            value = null;
            return false;
        }
    }
}
