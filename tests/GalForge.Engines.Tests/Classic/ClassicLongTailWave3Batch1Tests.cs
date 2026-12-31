using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch1Tests
{
    private static readonly OperationContext Default = OperationContext.Default;
    private static readonly byte[] Payload = "GalForge-W8A-TestPayload"u8.ToArray();
    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;

    private static readonly string[] AllTrack1Ids =
    [
        // 12 Magic Archives
        "archive.ellefin.epk",
        "archive.masys.mgd",
        "archive.masys.mgs",
        "archive.bluegale.amv",
        "archive.familyadv.csaf",
        "archive.mixwill.arc0",
        "archive.studiojikkenshitsu.umpk",
        "archive.supernekox.gpc",
        "archive.sviu.klz",
        "archive.sviu.pkz",
        "archive.sviu.mov",
        "archive.apricot.mpf2",
        // 14 Structural Archives
        "archive.irrlicht.ark",
        "archive.seraphim.archangel",
        "archive.seraphim.arch",
        "archive.seraphim.scn",
        "archive.seraphim.scn95",
        "archive.bluegale.snn",
        "archive.dogenzaka.bin",
        "archive.dogenzaka.gamedat",
        "archive.misc.bin",
        "archive.tmrhiro.pac",
        "archive.yanesdk.dat",
        "archive.yanesdk.hibiki",
        "archive.ads.pac",
        "archive.groover.pcg",
        // 17 Images
        "image.bellda.cp",
        "image.kurumi.gra",
        "image.masys.ag",
        "image.scoop.scp",
        "image.seraphim.cf",
        "image.seraphim.ct",
        "image.seraphim.cb",
        "image.seraphim.cx",
        "image.succubus.gh",
        "image.dogenzaka.rc4png",
        "image.mixwill.pb00",
        "image.studiojikkenshitsu.dat",
        "image.studiojikkenshitsu.grc",
        "image.studiojikkenshitsu.grd",
        "image.sviu.gbp",
        "image.tmrhiro.grd",
        "image.bruns.eenc",
        // 1 Audio
        "audio.bruns.um3",
    ];

    private sealed class MapResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context)
        {
            string key = Path.GetFileName(relativePath);
            if (files.TryGetValue(relativePath, out byte[]? exact))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(exact)));
            if (files.TryGetValue(key, out byte[]? byName))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(byName)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, relativePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePrefix, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToList());
    }

    private static (List<IArchiveFormat> Magic, List<IArchiveFormat> Structural, List<IImageDecoder> Images, List<IAudioDecoder> Audio) CollectBatch1()
    {
        var magic = new List<IArchiveFormat>();
        var structural = new List<IArchiveFormat>();
        var images = new List<IImageDecoder>();
        var audio = new List<IAudioDecoder>();
        ClassicLongTailWave3Batch1Registration.RegisterMagic(magic.Add);
        ClassicLongTailWave3Batch1Registration.RegisterStructural(structural.Add);
        ClassicLongTailWave3Batch1Registration.RegisterImages(images.Add);
        ClassicLongTailWave3Batch1Registration.RegisterAudio(audio.Add);
        return (magic, structural, images, audio);
    }

    private static IArchiveFormat GetArchive(string id)
    {
        var (magic, structural, _, _) = CollectBatch1();
        return magic.Concat(structural).Single(f => f.FormatId == id);
    }

    private static OperationContext WithKey(string key, string value, ICompanionResolver? resolver = null)
    {
        var keys = new DictionaryKeyMaterialProvider();
        keys.Set(key, value);
        return new OperationContext { Keys = keys, CompanionResolver = resolver };
    }

    private static async Task<Dictionary<string, byte[]>> OpenAllAsync(
        IArchiveFormat fmt, string name, byte[] data, OperationContext? ctx = null, bool requireProbe = true, bool skipTrunc = false)
    {
        ctx ??= Default;
        using var src = new MemoryBinarySource(data);
        if (requireProbe)
            Assert.True(fmt.Probe(name, src, ctx.Limits).IsMatch, $"Probe failed for {fmt.FormatId} ({name}).");

        Assert.False(fmt.Probe(name, src, new ResourceLimits { MaxProbeBytes = 0 }).IsMatch);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await fmt.OpenAsync(name, src, new OperationContext
            {
                Keys = ctx.Keys,
                CompanionResolver = ctx.CompanionResolver,
                CancellationToken = new CancellationToken(true)
            }));

        if (!skipTrunc && data.Length > 4)
        {
            using var trunc = new MemoryBinarySource(data[..Math.Max(1, Math.Min(4, data.Length - 1))]);
            Assert.False(fmt.Probe(name, trunc, ctx.Limits).IsMatch, $"Truncated input unexpectedly matched {fmt.FormatId}.");
        }

        var opened = await fmt.OpenAsync(name, src, ctx);
        Assert.True(opened.IsSuccess, $"{fmt.FormatId} open failed: {opened.Error?.Code} {opened.Error?.Message}");
        await using var session = opened.Value;
        var results = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        await foreach (var entry in session.EnumerateEntriesAsync(ctx))
        {
            var res = await session.OpenEntrySourceAsync(entry.Id, ctx);
            Assert.True(res.IsSuccess, $"{fmt.FormatId} entry '{entry.NormalizedPath}' failed: {res.Error?.Code} {res.Error?.Message}");
            using var es = res.Value;
            results[entry.NormalizedPath] = es.ReadBytesAt(0, (int)es.Length);
        }
        return results;
    }

    [Fact]
    public void RegistryUniquenessAndCounts()
    {
        var (magic, structural, images, audio) = CollectBatch1();
        Assert.Equal(12, magic.Count);
        Assert.Equal(14, structural.Count);
        Assert.Equal(17, images.Count);
        Assert.Single(audio);
        Assert.Equal(44, magic.Count + structural.Count + images.Count + audio.Count);

        var allIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new List<string>();
        void Track(string id)
        {
            if (!allIds.Add(id)) duplicates.Add(id);
        }

        ClassicEngineRegistration.Register(
            a => Track(a.FormatId),
            i => Track(i.FormatId),
            _ => { },
            au => Track(au.FormatId));

        Assert.Equal(44, magic.Count + structural.Count + images.Count + audio.Count);
        Assert.Empty(duplicates);
        foreach (string expected in AllTrack1Ids)
            Assert.Contains(expected, allIds);
    }

    [Fact]
    public async Task AllStructuralReadersRejectStandardFiles()
    {
        var (_, structural, _, _) = CollectBatch1();
        byte[] png = Make1x1Png(10, 20, 30, 255);
        byte[] bmp = Make1x1Bmp(10, 20, 30);
        byte[] wav = ClassicWavHelper.CreatePcmWav([1, 2, 3, 4], 22050, 1, 16, 1024);
        byte[] ogg = "OggS\0\x02\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\x01\x04test"u8.ToArray();
        byte[] zip = [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] elf = [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] mz = [(byte)'M', (byte)'Z', 0x90, 0, 3, 0, 0, 0, 4, 0, 0, 0, 0xFF, 0xFF, 0, 0];
        byte[] txt = "Just some plain ASCII text file content.\r\n"u8.ToArray();

        (string Name, byte[] Data)[] samples =
        [
            ("a.png", png), ("a.bmp", bmp), ("a.wav", wav), ("a.ogg", ogg),
            ("a.zip", zip), ("a.elf", elf), ("a.exe", mz), ("readme.txt", txt),
            ("a.dat", png), ("a.bin", bmp), ("a.pac", zip), ("ARCHPAC.DAT", elf),
            ("SCNPAC.DAT", wav), ("cg01.dat", ogg)
        ];
        foreach (var fmt in structural)
        {
            // BlueGale SNN intentionally accepts any non-empty .snn file (resolved by companion .inx).
            if (fmt.FormatId == "archive.bluegale.snn") continue;
            foreach (var (sName, data) in samples)
            {
                using var s = new MemoryBinarySource(data);
                Assert.False(fmt.Probe(sName, s, Default.Limits).IsMatch, $"{fmt.FormatId} falsely matched {sName}.");
            }
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task EllefinEpk_PlainAndEncryptedRoundTrip()
    {
        var fmt = GetArchive("archive.ellefin.epk");
        // Plain (flags = 0x02)
        {
            byte[] entryName = "a.txt"u8.ToArray();
            int idxLen = 4 + 1 + entryName.Length + 12;
            byte[] epk = new byte[8 + idxLen + Payload.Length];
            "EPK"u8.CopyTo(epk);
            epk[3] = 0x02;
            BinaryPrimitives.WriteUInt32LittleEndian(epk.AsSpan(4, 4), (uint)(idxLen + 8));
            BinaryPrimitives.WriteInt32LittleEndian(epk.AsSpan(8, 4), 1);
            epk[12] = (byte)entryName.Length;
            entryName.CopyTo(epk, 13);
            int rec = 13 + entryName.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(epk.AsSpan(rec, 4), (uint)(8 + idxLen));
            BinaryPrimitives.WriteUInt32LittleEndian(epk.AsSpan(rec + 4, 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(epk.AsSpan(rec + 8, 4), 0);
            Payload.CopyTo(epk, 8 + idxLen);

            var files = await OpenAllAsync(fmt, "plain.epk", epk);
            Assert.Equal(Payload, files["a.txt"]);
        }
        // Encrypted trie index + wholeCrypt + entry header crypt (flags = 0x1E = 0x10|0x08|0x04|0x02)
        {
            string stem = "TEST";
            uint arcKey = 0xA6BD375Eu, indexKey = 0x375D916Bu;
            byte[] stemBytes = Sjis.GetBytes(stem);
            for (int i = 0; i < stemBytes.Length; i++)
            {
                arcKey ^= stemBytes[stemBytes.Length - 1 - i];
                indexKey ^= stemBytes[i];
                arcKey = BitOperations.RotateRight(arcKey, 8);
                indexKey = BitOperations.RotateLeft(indexKey, 8);
            }
            // Build trie for single entry "x" -> dirIndex 0:
            // node0: count=1, 'x', relOff=0 -> node1: count=1, 0x00, dirIndex=0 (wide=0 -> u16)
            byte[] trie = [1, (byte)'x', 0, 0, 1, 0, 0, 0];
            byte[] index = new byte[4 + 1 + 1 + 4 + trie.Length + 12];
            BinaryPrimitives.WriteInt32LittleEndian(index.AsSpan(0, 4), 1);
            index[4] = 0; // no prefix
            index[5] = 0; // u16 offsets
            BinaryPrimitives.WriteInt32LittleEndian(index.AsSpan(6, 4), trie.Length);
            trie.CopyTo(index, 10);
            int recOff = 10 + trie.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(recOff, 4), (uint)(8 + index.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(recOff + 4, 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(recOff + 8, 4), 0);

            byte[] encData = (byte[])Payload.Clone();
            // Inverse of DecryptEntry (XOR is self-inverse)
            EncryptOrDecryptEpkEntry(encData, Math.Min(encData.Length, 0x10), arcKey);
            // Inverse of DecryptContent: RotR8(b ^ 0xD9, 4) -> RotL8(b, 4) ^ 0xD9
            for (int i = 0; i < encData.Length; i++)
                encData[i] = (byte)(RotateLeft8(encData[i], 4) ^ 0xD9);

            byte[] encIndex = (byte[])index.Clone();
            EncryptOrDecryptEpkIndex(encIndex, indexKey);

            byte[] epk = new byte[8 + encIndex.Length + encData.Length];
            "EPK"u8.CopyTo(epk);
            epk[3] = 0x1E;
            BinaryPrimitives.WriteUInt32LittleEndian(epk.AsSpan(4, 4), (uint)encIndex.Length ^ indexKey);
            encIndex.CopyTo(epk, 8);
            encData.CopyTo(epk, 8 + encIndex.Length);

            var files = await OpenAllAsync(fmt, "test.epk", epk);
            Assert.Equal(Payload, files["x"]);
        }
    }

    private static byte RotateLeft8(byte v, int n) => (byte)((v << n) | (v >> (8 - n)));

    private static void EncryptOrDecryptEpkIndex(Span<byte> data, uint key)
    {
        uint pattern = 0x17236351u;
        for (int i = 0; i < data.Length / 4; i++)
        {
            int p = i * 4;
            BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(p, 4), BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p, 4)) ^ key);
            pattern = BitOperations.RotateLeft(pattern, 4);
            key = BitOperations.RotateRight(key, (int)(pattern & 31));
        }
    }

    private static void EncryptOrDecryptEpkEntry(Span<byte> data, int length, uint key)
    {
        uint pattern = 0x17236351u;
        for (int i = 0; i < length / 4; i++)
        {
            int p = i * 4;
            BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(p, 4), BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p, 4)) ^ key);
            pattern = BitOperations.RotateRight(pattern, 4);
            key = BitOperations.RotateLeft(key, (int)(pattern & 31));
        }
    }

    [Fact]
    public async Task IrrlichtArk_RoundTripAndValidation()
    {
        var fmt = GetArchive("archive.irrlicht.ark");
        int firstOff = 4 + 0x10C;
        byte[] ark = new byte[firstOff + Payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(ark.AsSpan(0, 4), 1);
        Array.Fill(ark, (byte)0xFF, 4, 0x104);
        byte[] nm = "sub/a.txt"u8.ToArray();
        for (int i = 0; i < nm.Length; i++) ark[4 + i] = (byte)(nm[i] ^ 0xFF);
        BinaryPrimitives.WriteUInt32LittleEndian(ark.AsSpan(4 + 0x104, 4), (uint)firstOff);
        BinaryPrimitives.WriteUInt32LittleEndian(ark.AsSpan(4 + 0x108, 4), (uint)Payload.Length);
        for (int i = 0; i < Payload.Length; i++) ark[firstOff + i] = (byte)(Payload[i] ^ 0xFF);

        var files = await OpenAllAsync(fmt, "data.ark", ark);
        Assert.Equal(Payload, files["sub/a.txt"]);
    }

    [Fact]
    public async Task MasysMgdAndMgs_RoundTripAndDisambiguation()
    {
        // MGD (encrypted names, flag = 100)
        var mgdFmt = GetArchive("archive.masys.mgd");
        byte[] mgdName = "hero.bin"u8.ToArray();
        byte[] key = "Powerd by Masys"u8.ToArray();
        for (int i = 0; i < mgdName.Length; i++) mgdName[i] ^= key[i % key.Length];
        int mgdDataOff = 0x22 + 2 + mgdName.Length + 8;
        byte[] mgd = new byte[mgdDataOff + Payload.Length];
        "MGD"u8.CopyTo(mgd);
        BinaryPrimitives.WriteUInt16LittleEndian(mgd.AsSpan(3, 2), 100);
        BinaryPrimitives.WriteInt16LittleEndian(mgd.AsSpan(0x20, 2), 1);
        mgd[0x23] = (byte)mgdName.Length;
        mgdName.CopyTo(mgd, 0x24);
        BinaryPrimitives.WriteUInt32LittleEndian(mgd.AsSpan(0x24 + mgdName.Length, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(mgd.AsSpan(0x24 + mgdName.Length + 4, 4), (uint)mgdDataOff);
        Payload.CopyTo(mgd, mgdDataOff);
        var mgdFiles = await OpenAllAsync(mgdFmt, "data.mgd", mgd);
        Assert.Equal(Payload, mgdFiles["hero.bin"]);

        // Ensure NSystem "MGD " image is NOT matched by Masys MGD archive
        byte[] nsysMgd = new byte[0x40];
        "MGD "u8.CopyTo(nsysMgd);
        using (var s = new MemoryBinarySource(nsysMgd))
            Assert.False(mgdFmt.Probe("a.mgd", s, Default.Limits).IsMatch);

        // MGS (uncompressed PCM + ADPCM mono)
        var mgsFmt = GetArchive("archive.masys.mgs");
        byte[] rawPcm = [0x11, 0x22, 0x33, 0x44];
        byte[] adpcmChunk = [0x00, 0x01, 0x00, 0x00, 0x12, 0x34]; // 6-byte mono chunk -> 5 samples (10 bytes)
        byte[] n1 = "bgm.snd"u8.ToArray();
        byte[] n2 = "se.snd"u8.ToArray();
        int mgsDataOff = 0x22 + (10 + n1.Length + 8) + (10 + n2.Length + 8);
        byte[] mgs = new byte[mgsDataOff + rawPcm.Length + adpcmChunk.Length];
        "MGS"u8.CopyTo(mgs);
        BinaryPrimitives.WriteInt16LittleEndian(mgs.AsSpan(0x20, 2), 2);
        int p = 0x22;
        mgs[p] = 0; // format 0
        BinaryPrimitives.WriteUInt16LittleEndian(mgs.AsSpan(p + 1, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mgs.AsSpan(p + 3, 4), 22050);
        BinaryPrimitives.WriteUInt16LittleEndian(mgs.AsSpan(p + 7, 2), 16);
        mgs[p + 9] = (byte)n1.Length;
        n1.CopyTo(mgs, p + 10);
        p += 10 + n1.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(mgs.AsSpan(p, 4), (uint)rawPcm.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(mgs.AsSpan(p + 4, 4), (uint)mgsDataOff);
        p += 8;

        mgs[p] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(mgs.AsSpan(p + 1, 2), 0x8001); // mono ADPCM
        BinaryPrimitives.WriteUInt32LittleEndian(mgs.AsSpan(p + 3, 4), 22050);
        BinaryPrimitives.WriteUInt16LittleEndian(mgs.AsSpan(p + 7, 2), 6); // 6 bytes per chunk
        mgs[p + 9] = (byte)n2.Length;
        n2.CopyTo(mgs, p + 10);
        p += 10 + n2.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(mgs.AsSpan(p, 4), (uint)adpcmChunk.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(mgs.AsSpan(p + 4, 4), (uint)(mgsDataOff + rawPcm.Length));
        rawPcm.CopyTo(mgs, mgsDataOff);
        adpcmChunk.CopyTo(mgs, mgsDataOff + rawPcm.Length);

        var mgsFiles = await OpenAllAsync(mgsFmt, "sound.mgs", mgs);
        Assert.Equal("RIFF"u8.ToArray(), mgsFiles["bgm.wav"][..4]);
        Assert.Equal(44 + rawPcm.Length, mgsFiles["bgm.wav"].Length);
        Assert.Equal(rawPcm, mgsFiles["bgm.wav"][44..]);
        Assert.Equal("RIFF"u8.ToArray(), mgsFiles["se.wav"][..4]);
        Assert.Equal(44 + 10, mgsFiles["se.wav"].Length);
    }

    [Fact]
    public async Task SeraphimArchives_AllFourAndDisambiguation()
    {
        // SCNPAC.DAT (ScnArchive)
        byte[] lzPayload = BuildSeraphimLz(Payload);
        byte[] scn = new byte[4 + 8 + lzPayload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(scn.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(scn.AsSpan(4, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(scn.AsSpan(8, 4), (uint)(12 + lzPayload.Length));
        lzPayload.CopyTo(scn, 12);
        var scnFmt = GetArchive("archive.seraphim.scn");
        var scn95Fmt = GetArchive("archive.seraphim.scn95");
        var scnFiles = await OpenAllAsync(scnFmt, "SCNPAC.DAT", scn);
        Assert.Equal(Payload, scnFiles["00000"]);
        using (var s = new MemoryBinarySource(scn))
            Assert.False(scn95Fmt.Probe("SCNPAC.DAT", s, Default.Limits).IsMatch);

        // SCNPAC.DAT (Scn95Archive)
        byte[] scn95 = new byte[4 + 4 + lzPayload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(scn95.AsSpan(0, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(scn95.AsSpan(4, 4), (uint)lzPayload.Length);
        lzPayload.CopyTo(scn95, 8);
        var scn95Files = await OpenAllAsync(scn95Fmt, "SCNPAC.DAT", scn95);
        Assert.Equal(Payload, scn95Files["00000"]);
        using (var s = new MemoryBinarySource(scn95))
            Assert.False(scnFmt.Probe("SCNPAC.DAT", s, Default.Limits).IsMatch);

        // ARCHPAC.DAT (ArchAngel)
        byte[] aa = new byte[2 + 4 + 6 + Payload.Length];
        BinaryPrimitives.WriteInt16LittleEndian(aa.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(aa.AsSpan(2, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(aa.AsSpan(6, 4), 12);
        BinaryPrimitives.WriteInt16LittleEndian(aa.AsSpan(10, 2), 0);
        Payload.CopyTo(aa, 12);
        var aaFmt = GetArchive("archive.seraphim.archangel");
        var archFmt = GetArchive("archive.seraphim.arch");
        var aaFiles = await OpenAllAsync(aaFmt, "ARCHPAC.DAT", aa);
        Assert.Equal(Payload, aaFiles["0-000000"]);
        using (var s = new MemoryBinarySource(aa))
            Assert.False(archFmt.Probe("ARCHPAC.DAT", s, Default.Limits).IsMatch);

        // ARCHPAC.DAT (ArchPac with Wave6 Jinmonkan IndexOffset = 0? Use explicit seraph_index_offset + companion ScnPac.dat)
        byte[] archZlib = ZlibCompress(Payload);
        // Put index after payload so file starts with zlib header 78 9C.
        int idxOff = archZlib.Length;
        byte[] archIdx = new byte[8 + 8 + 8];
        BinaryPrimitives.WriteInt32LittleEndian(archIdx.AsSpan(0, 4), 1); // baseCount
        BinaryPrimitives.WriteInt32LittleEndian(archIdx.AsSpan(4, 4), 1); // fileCount
        BinaryPrimitives.WriteUInt32LittleEndian(archIdx.AsSpan(8, 4), 0); // base offset
        BinaryPrimitives.WriteInt32LittleEndian(archIdx.AsSpan(12, 4), 1); // count
        BinaryPrimitives.WriteUInt32LittleEndian(archIdx.AsSpan(16, 4), 0); // start
        BinaryPrimitives.WriteUInt32LittleEndian(archIdx.AsSpan(20, 4), (uint)archZlib.Length); // end
        byte[] archData = [.. archZlib, .. archIdx];

        var explicitFiles = await OpenAllAsync(archFmt, "ArchPac.dat", archData, WithKey("seraph_index_offset", idxOff.ToString()));
        Assert.Equal(Payload, explicitFiles["0-00000.cts"]);

        // Companion ScnPac.dat path
        byte[] scnpac = new byte[12 + archIdx.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(scnpac.AsSpan(4, 4), 12); // firstOffset
        BinaryPrimitives.WriteUInt32LittleEndian(scnpac.AsSpan(8, 4), 12); // indexOffset
        archIdx.CopyTo(scnpac, 12);
        var compCtx = new OperationContext { CompanionResolver = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["ScnPac.dat"] = scnpac }) };
        var compFiles = await OpenAllAsync(archFmt, "ArchPac.dat", archData, compCtx);
        Assert.Equal(Payload, compFiles["0-00000.cts"]);
        // Missing companion fails cleanly
        using (var s = new MemoryBinarySource(archData))
        {
            var missing = await archFmt.OpenAsync("ArchPac.dat", s, Default);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error?.Code);
        }
    }

    [Fact]
    public async Task BlueGaleSnnAndAmv_RoundTrip()
    {
        // SNN + INX companion
        var snnFmt = GetArchive("archive.bluegale.snn");
        byte[] inx = new byte[4 + 0x48];
        BinaryPrimitives.WriteInt32LittleEndian(inx.AsSpan(0, 4), 1);
        "entry.bin"u8.CopyTo(inx.AsSpan(4));
        BinaryPrimitives.WriteUInt32LittleEndian(inx.AsSpan(4 + 0x40, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(inx.AsSpan(4 + 0x44, 4), (uint)Payload.Length);
        var snnCtx = new OperationContext { CompanionResolver = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["test.Inx"] = inx }) };
        var snnFiles = await OpenAllAsync(snnFmt, "test.snn", Payload, snnCtx, skipTrunc: true);
        Assert.Equal(Payload, snnFiles["entry.bin"]);
        using (var s = new MemoryBinarySource(Payload))
        {
            var missing = await snnFmt.OpenAsync("test.snn", s, Default);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error?.Code);
        }

        // AMV frame container (1x1 24bpp BMP starting at DIB offset 0xE)
        var amvFmt = GetArchive("archive.bluegale.amv");
        byte[] bmp = Make1x1Bmp(11, 22, 33);
        byte[] dibPart = bmp[0x0E..];
        byte[] packed = PackZbmLiterals(dibPart);
        byte[] amv = new byte[0x32 + 4 + packed.Length];
        "ampV"u8.CopyTo(amv);
        BinaryPrimitives.WriteInt16LittleEndian(amv.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(amv.AsSpan(0x16, 4), (uint)(bmp.Length - 0x36));
        BinaryPrimitives.WriteInt32LittleEndian(amv.AsSpan(0x2A, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(amv.AsSpan(0x32, 4), (uint)packed.Length);
        packed.CopyTo(amv, 0x36);

        var amvFiles = await OpenAllAsync(amvFmt, "clip.amv", amv);
        Assert.Equal(bmp, amvFiles["clip#0000.bmp"]);
    }

    [Fact]
    public async Task DogenzakaAndMiscBin_RoundTripAndDisambiguation()
    {
        var dogeFmt = GetArchive("archive.dogenzaka.bin");
        var gdFmt = GetArchive("archive.dogenzaka.gamedat");
        var miscFmt = GetArchive("archive.misc.bin");

        // Dogenzaka BIN (unpacked flag=2)
        byte[] dBin = new byte[12 + 12 + Payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(dBin.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dBin.AsSpan(4, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(dBin.AsSpan(8, 4), (uint)(12 + Payload.Length));
        BinaryPrimitives.WriteInt32LittleEndian(dBin.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dBin.AsSpan(16, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(dBin.AsSpan(20, 4), 0x80000000u | (uint)Payload.Length);
        Payload.CopyTo(dBin, 24);
        var dFiles = await OpenAllAsync(dogeFmt, "voice.bin", dBin);
        Assert.Equal(Payload, dFiles["voice#00000"]);
        using (var s = new MemoryBinarySource(dBin))
            Assert.False(gdFmt.Probe("voice.bin", s, Default.Limits).IsMatch);

        // Dogenzaka Gamedat BIN
        byte[] gd = new byte[12 + Payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(gd.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(gd.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(gd.AsSpan(8, 4), (uint)Payload.Length);
        Payload.CopyTo(gd, 12);
        var gdFiles = await OpenAllAsync(gdFmt, "gamedat.bin", gd);
        Assert.Equal(Payload, gdFiles["gamedat#0000"]);
        using (var s = new MemoryBinarySource(gd))
        {
            Assert.False(dogeFmt.Probe("gamedat.bin", s, Default.Limits).IsMatch);
            Assert.False(miscFmt.Probe("gamedat.bin", s, Default.Limits).IsMatch);
        }

        // Misc BIN (packed flag=0 with 4-byte packed size prefix at entry+pos)
        byte[] lz = EncodeLzssAllLiterals(Payload);
        byte[] mBin = new byte[12 + 12 + 4 + lz.Length];
        BinaryPrimitives.WriteInt32LittleEndian(mBin.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mBin.AsSpan(4, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(mBin.AsSpan(8, 4), (uint)(12 + 4 + lz.Length));
        BinaryPrimitives.WriteInt32LittleEndian(mBin.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mBin.AsSpan(16, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(mBin.AsSpan(20, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(mBin.AsSpan(24, 4), (uint)lz.Length);
        lz.CopyTo(mBin, 28);
        var mFiles = await OpenAllAsync(miscFmt, "arc.bin", mBin);
        Assert.Equal(Payload, mFiles["arc#00000"]);
        using (var s = new MemoryBinarySource(mBin))
            Assert.False(dogeFmt.Probe("arc.bin", s, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task FamilyAdvCsaf_PlainAndEncryptedRoundTrip()
    {
        var fmt = GetArchive("archive.familyadv.csaf");
        // Plain CSAF
        byte[] nameBytes = Encoding.Unicode.GetBytes("test.txt\0");
        byte[] nameBlock = new byte[16];
        // Wait: CSAF expects 10 bytes after null terminator (namePos += nameLen + 10).
        nameBlock = new byte[32];
        nameBytes.CopyTo(nameBlock, 0);
        int indexSize = 0xFE0;
        byte[] index = new byte[indexSize + nameBlock.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(0x10, 4), 2); // offset = 2 << 12 = 0x2000
        BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(0x14, 4), (uint)Payload.Length);
        nameBlock.CopyTo(index, indexSize);
        byte[] md5 = MD5.HashData(index);
        int dataStart = 0x20 + index.Length;
        byte[] plain = new byte[0x2000 + Payload.Length];
        "CSAF"u8.CopyTo(plain);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(4, 4), 0x10000u);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(12, 4), (uint)nameBlock.Length);
        md5.CopyTo(plain, 0x10);
        index.CopyTo(plain, 0x20);
        Assert.True(dataStart <= 0x2000);
        Payload.CopyTo(plain, 0x2000);
        var plainFiles = await OpenAllAsync(fmt, "a.csaf", plain);
        Assert.Equal(Payload, plainFiles["test.txt"]);

        // Encrypted CSAF with custom key
        string pass = "TestPass!";
        byte[] master = FamilyAdvCsafArchive.InitMasterKey(pass);
        byte[] encNames = EncryptCsafBlock(nameBlock, master, 0);
        byte[] dataBlock = new byte[0x1000];
        Payload.CopyTo(dataBlock, 0);
        byte[] encDataBlock = EncryptCsafBlock(dataBlock, master, 2);

        byte[] enc = new byte[0x3000];
        "CSAF"u8.CopyTo(enc);
        BinaryPrimitives.WriteUInt32LittleEndian(enc.AsSpan(4, 4), 0x80010000u);
        BinaryPrimitives.WriteInt32LittleEndian(enc.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(enc.AsSpan(12, 4), (uint)nameBlock.Length);
        md5.CopyTo(enc, 0x10);
        index.AsSpan(0, indexSize).CopyTo(enc.AsSpan(0x20));
        encNames.CopyTo(enc, 0x20 + indexSize);
        encDataBlock.CopyTo(enc, 0x2000);

        using (var s = new MemoryBinarySource(enc))
        {
            Assert.True(fmt.Probe("enc.csaf", s, Default.Limits).IsProtected);
            var noKey = await fmt.OpenAsync("enc.csaf", s, Default);
            Assert.False(noKey.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, noKey.Error?.Code);
        }
        var encFiles = await OpenAllAsync(fmt, "enc.csaf", enc, WithKey("csaf_key", pass));
        Assert.Equal(Payload, encFiles["test.txt"]);
    }

    private static byte[] EncryptCsafBlock(byte[] input, byte[] masterKey, int blockNum)
    {
        byte[] blockKey = FamilyAdvCsafArchive.DeriveBlockKey(masterKey, blockNum);
        using var aes = Aes.Create();
        aes.Key = blockKey;
        return aes.EncryptCbc(input, "FamilyAdvSystem "u8, PaddingMode.None);
    }

    [Fact]
    public async Task MixwillArc0_RoundTripAndTanakaDisambiguation()
    {
        var mixFmt = GetArchive("archive.mixwill.arc0");
        var tanaka = new ClassicTableFormat("Tanaka", "ARC0", ".arc", "ARC0", 8, 16, 32, 20, 0, 4, nameAt: 12);
        int dataOff = 0x10008 + 0x108;
        byte[] arc = new byte[dataOff + Payload.Length];
        "ARC0"u8.CopyTo(arc);
        BinaryPrimitives.WriteInt32LittleEndian(arc.AsSpan(0x10004, 4), 1);
        byte[] entryName = "note.txt"u8.ToArray();
        for (int i = 0; i < 0x100; i++)
            arc[0x10008 + i] = (byte)((i < entryName.Length ? entryName[i] : 0) ^ (byte)i);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(0x10008 + 0x100, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(0x10008 + 0x104, 4), (uint)dataOff);
        for (int i = 0; i < Payload.Length; i++) arc[dataOff + i] = (byte)(Payload[i] ^ (byte)i);

        var files = await OpenAllAsync(mixFmt, "data.arc", arc);
        Assert.Equal(Payload, files["note.txt"]);
        using (var s = new MemoryBinarySource(arc))
            Assert.False(tanaka.Probe("data.arc", s, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task UmpkAndGpc7_RoundTrip()
    {
        // UMPK
        var umpkFmt = GetArchive("archive.studiojikkenshitsu.umpk");
        string entryName = "se.wav";
        byte[] hdrName = "bank"u8.ToArray();
        int baseOff = 0x1A + hdrName.Length;
        int recLen = 16 + entryName.Length;
        int dataAbs = baseOff + 12 + recLen + 4;
        int relOff = dataAbs - (8 + baseOff);
        byte key = StudioJikkenshitsuUmpkArchive.GetEntryKey(entryName, (uint)Payload.Length, 42);
        byte[] umpk = new byte[dataAbs + Payload.Length];
        "UMPK0001"u8.CopyTo(umpk);
        umpk[0x18] = (byte)hdrName.Length;
        hdrName.CopyTo(umpk, 0x19);
        BinaryPrimitives.WriteInt32LittleEndian(umpk.AsSpan(baseOff + 8, 4), 1);
        int rp = baseOff + 12;
        BinaryPrimitives.WriteUInt32LittleEndian(umpk.AsSpan(rp, 4), (uint)recLen);
        BinaryPrimitives.WriteUInt32LittleEndian(umpk.AsSpan(rp + 4, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(umpk.AsSpan(rp + 8, 4), (uint)relOff);
        BinaryPrimitives.WriteUInt32LittleEndian(umpk.AsSpan(rp + 12, 4), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(umpk.AsSpan(rp + 16, 4), (uint)entryName.Length);
        Encoding.ASCII.GetBytes(entryName, umpk.AsSpan(rp + 20));
        for (int i = 0; i < Payload.Length; i++) umpk[dataAbs + i] = (byte)(Payload[i] ^ key);

        var umpkFiles = await OpenAllAsync(umpkFmt, "audio.pac", umpk);
        Assert.Equal(Payload, umpkFiles[entryName]);

        // GPC7 (stage-1 literal run)
        var gpcFmt = GetArchive("archive.supernekox.gpc");
        byte[] stage1 = [checked((byte)(Payload.Length - 1)), .. Payload];
        byte[] gpc = new byte[12 + 8 + stage1.Length];
        "Gpc7"u8.CopyTo(gpc);
        BinaryPrimitives.WriteInt32LittleEndian(gpc.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(gpc.AsSpan(8, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(gpc.AsSpan(12, 4), (uint)stage1.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(gpc.AsSpan(16, 4), (uint)Payload.Length);
        stage1.CopyTo(gpc, 20);
        var gpcFiles = await OpenAllAsync(gpcFmt, "pack.gpc", gpc);
        Assert.Equal(Payload, gpcFiles["pack#0000"]);
    }

    [Fact]
    public async Task SviuArchives_KlzPkzMov_RoundTrip()
    {
        // KLZ5 (packed literal stream)
        var klzFmt = GetArchive("archive.sviu.klz");
        byte[] lz = EncodeSviuLzLiterals(Payload);
        int klzDataOff = 0x10 + 0x34;
        byte[] klz = new byte[klzDataOff + lz.Length];
        "KLZ5"u8.CopyTo(klz);
        BinaryPrimitives.WriteInt32LittleEndian(klz.AsSpan(4, 4), 1);
        "item.bin"u8.CopyTo(klz.AsSpan(0x10));
        BinaryPrimitives.WriteUInt32LittleEndian(klz.AsSpan(0x10 + 0x20, 4), (uint)lz.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(klz.AsSpan(0x10 + 0x24, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(klz.AsSpan(0x10 + 0x2C, 4), 0);
        lz.CopyTo(klz, klzDataOff);
        var klzFiles = await OpenAllAsync(klzFmt, "data.klz", klz);
        Assert.Equal(Payload, klzFiles["item.bin"]);

        // PKZ0 (encrypted with custom pkz_key)
        var pkzFmt = GetArchive("archive.sviu.pkz");
        string rawKeyStr = "SVIU";
        byte[] encKey = Sjis.GetBytes(rawKeyStr).Select(b => unchecked((byte)(b + 6))).ToArray();
        int pkzDataOff = 0x14 + 0x2C;
        byte[] pkzIndex = new byte[pkzDataOff - 8];
        "secret.txt"u8.CopyTo(pkzIndex.AsSpan(0x0C));
        BinaryPrimitives.WriteUInt32LittleEndian(pkzIndex.AsSpan(0x0C + 0x20, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkzIndex.AsSpan(0x0C + 0x24, 4), 0);
        byte[] pkzData = (byte[])Payload.Clone();
        EncryptSviuPkzInPlace(pkzIndex, encKey);
        EncryptSviuPkzInPlace(pkzData, encKey);
        byte[] pkz = new byte[pkzDataOff + pkzData.Length];
        "PKZ0"u8.CopyTo(pkz);
        BinaryPrimitives.WriteInt32LittleEndian(pkz.AsSpan(4, 4), 1);
        pkzIndex.CopyTo(pkz, 8);
        pkzData.CopyTo(pkz, pkzDataOff);

        using (var s = new MemoryBinarySource(pkz))
        {
            var bad = await pkzFmt.OpenAsync("data.pkz", s, Default);
            Assert.False(bad.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, bad.Error?.Code);
        }
        var pkzFiles = await OpenAllAsync(pkzFmt, "data.pkz", pkz, WithKey("pkz_key", rawKeyStr));
        Assert.Equal(Payload, pkzFiles["secret.txt"]);

        // MOV1 frame container (1 frame + audio)
        var movFmt = GetArchive("archive.sviu.mov");
        byte[] audData = "AUD!"u8.ToArray();
        int movDataOff = 0x30 + 2 * 0x18;
        byte[] mov = new byte[movDataOff + Payload.Length + audData.Length];
        "MOV1"u8.CopyTo(mov);
        BinaryPrimitives.WriteInt32LittleEndian(mov.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mov.AsSpan(0x2C, 4), (uint)movDataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(mov.AsSpan(0x30 + 4, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(mov.AsSpan(0x30 + 0x10, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(mov.AsSpan(0x48 + 4, 4), (uint)audData.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(mov.AsSpan(0x48 + 0x10, 4), (uint)Payload.Length);
        Payload.CopyTo(mov, movDataOff);
        audData.CopyTo(mov, movDataOff + Payload.Length);
        var movFiles = await OpenAllAsync(movFmt, "op.mov", mov);
        Assert.Equal(Payload, movFiles["op#00000"]);
        Assert.Equal(audData, movFiles["op#audio"]);
    }

    [Fact]
    public async Task TmrHiroPac_YaneSdk_Ads_Apricot_Groover_RoundTrip()
    {
        // Tmr-Hiro PAC v1 + SRP entry
        var tmrFmt = GetArchive("archive.tmrhiro.pac");
        byte[] srpPlain = [1, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0x12, 0x34, 0x56, 0x78, 0x10, 0x00, 0x03, 0x00];
        byte[] srpEnc = (byte[])srpPlain.Clone();
        for (int i = 10; i < 14; i++) srpEnc[i] = RotateLeft8(srpEnc[i], 4);
        int tmrDataOff = 7 + 8 + 8;
        byte[] tmr = new byte[tmrDataOff + srpEnc.Length];
        BinaryPrimitives.WriteInt16LittleEndian(tmr.AsSpan(0, 2), 1);
        tmr[2] = 8;
        BinaryPrimitives.WriteUInt32LittleEndian(tmr.AsSpan(3, 4), (uint)tmrDataOff);
        "s001.bin"u8.CopyTo(tmr.AsSpan(7));
        BinaryPrimitives.WriteUInt32LittleEndian(tmr.AsSpan(15, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(tmr.AsSpan(19, 4), (uint)srpEnc.Length);
        srpEnc.CopyTo(tmr, tmrDataOff);
        var tmrFiles = await OpenAllAsync(tmrFmt, "srp.pac", tmr);
        Assert.Equal(srpPlain, tmrFiles["s001.srp"]);

        // YaneSDK DAT
        var yaneFmt = GetArchive("archive.yanesdk.dat");
        int yaneDataOff = 2 + 0x2C;
        byte[] yane = new byte[yaneDataOff + Payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(yane.AsSpan(0, 2), (ushort)(1 ^ 0x8080));
        "a.txt"u8.CopyTo(yane.AsSpan(2));
        BinaryPrimitives.WriteUInt16LittleEndian(yane.AsSpan(2 + 0x22, 2), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(yane.AsSpan(2 + 0x24, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(yane.AsSpan(2 + 0x28, 4), (uint)yaneDataOff);
        for (int i = 2; i < yaneDataOff; i++) yane[i] ^= 0x80;
        Payload.CopyTo(yane, yaneDataOff);
        for (int i = 0; i < 4; i++) yane[yaneDataOff + i] ^= 0x80;
        var yaneFiles = await OpenAllAsync(yaneFmt, "data.dat", yane);
        Assert.Equal(Payload, yaneFiles["a.txt"]);

        // YaneSDK Hibiki DAT (embedded + explicit hibiki_key + companion .lst)
        var hibikiFmt = GetArchive("archive.yanesdk.hibiki");
        int hibDataOff = 2 + 0x10A;
        byte[] hibKey = [0xAA, 0x55, 0x33, 0xCC];
        byte[] hib = new byte[hibDataOff + Payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(hib.AsSpan(0, 2), (ushort)(1 ^ 0x8080));
        "hib.txt"u8.CopyTo(hib.AsSpan(2));
        BinaryPrimitives.WriteUInt32LittleEndian(hib.AsSpan(2 + 0x102, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(hib.AsSpan(2 + 0x106, 4), (uint)hibDataOff);
        for (int i = 2; i < hibDataOff; i++) hib[i] ^= 0x80;
        Payload.CopyTo(hib, hibDataOff);
        for (int i = 0; i < hibKey.Length; i++) hib[hibDataOff + i] ^= hibKey[i];
        var hibFiles = await OpenAllAsync(hibikiFmt, "init.dat", hib, WithKey("hibiki_key", "0xAA5533CC"));
        Assert.Equal(Payload, hibFiles["hib.txt"]);
        using (var s = new MemoryBinarySource(hib))
            Assert.False(yaneFmt.Probe("init.dat", s, Default.Limits).IsMatch);

        // Ads PAC (root + file with RLE method = 1)
        var adsFmt = GetArchive("archive.ads.pac");
        byte[] rlePayload = [0, 0x41, 0x42, 0x43, 1, 3, 0, 0, 0]; // "ABC" + repeat 2 more times = "ABCABCABC"
        byte[] expectedAds = "ABCABCABC"u8.ToArray();
        int adsIdxSize = 4 + 8 + 0x104 + 0x104 + 12;
        byte[] ads = new byte[adsIdxSize + rlePayload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(ads.AsSpan(0, 4), (uint)adsIdxSize);
        BinaryPrimitives.WriteInt32LittleEndian(ads.AsSpan(4, 4), 0); // dirCount
        BinaryPrimitives.WriteInt32LittleEndian(ads.AsSpan(8, 4), 1); // fileCount
        WriteInvertedCString(ads.AsSpan(12, 0x104), "root");
        WriteInvertedCString(ads.AsSpan(12 + 0x104, 0x104), "msg.txt");
        int ep = 12 + 0x208;
        BinaryPrimitives.WriteUInt32LittleEndian(ads.AsSpan(ep, 4), (uint)rlePayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(ads.AsSpan(ep + 4, 4), (uint)adsIdxSize);
        BinaryPrimitives.WriteInt32LittleEndian(ads.AsSpan(ep + 8, 4), 1); // RLE
        rlePayload.CopyTo(ads, adsIdxSize);
        var adsFiles = await OpenAllAsync(adsFmt, "arc.pac", ads);
        Assert.Equal(expectedAds, adsFiles["msg.txt"]);

        // Apricot MPF2 (multi-volume with .a01 companion)
        var mpfFmt = GetArchive("archive.apricot.mpf2");
        byte[] part1 = Payload[..10];
        byte[] part2 = Payload[10..];
        byte[] zEntry = ZlibCompress(Payload);
        byte[] mpfName = Encoding.Unicode.GetBytes("voice/a.ogg");
        byte[] mpfEntry = new byte[528 + mpfName.Length];
        BinaryPrimitives.WriteInt32LittleEndian(mpfEntry.AsSpan(0, 4), mpfEntry.Length);
        BinaryPrimitives.WriteInt64LittleEndian(mpfEntry.AsSpan(8, 8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(mpfEntry.AsSpan(20, 4), (uint)zEntry.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(mpfEntry.AsSpan(24, 4), (uint)Payload.Length);
        mpfName.CopyTo(mpfEntry, 528);
        byte[] zIdx = ZlibCompress(mpfEntry);
        int mpfDataOff = 0x20 + zIdx.Length;
        byte[] mpfMain = new byte[mpfDataOff + zEntry.Length / 2];
        "MPF2"u8.CopyTo(mpfMain);
        BinaryPrimitives.WriteUInt32LittleEndian(mpfMain.AsSpan(8, 4), (uint)zIdx.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(mpfMain.AsSpan(0x10, 4), (uint)mpfDataOff);
        zIdx.CopyTo(mpfMain, 0x20);
        zEntry.AsSpan(0, zEntry.Length / 2).CopyTo(mpfMain.AsSpan(mpfDataOff));
        byte[] mpfA01 = zEntry[(zEntry.Length / 2)..];
        _ = part1;
        _ = part2;
        var mpfCtx = new OperationContext { CompanionResolver = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["data.a01"] = mpfA01 }) };
        var mpfFiles = await OpenAllAsync(mpfFmt, "data.dat", mpfMain, mpfCtx);
        Assert.Equal(Payload, mpfFiles["voice/a.ogg"]);

        // Groover PCG (.dat + .pcg companion with NCMP and RCB images)
        var groFmt = GetArchive("archive.groover.pcg");
        byte[] ncmp = new byte[0x18 + 3];
        "NCMP"u8.CopyTo(ncmp);
        BinaryPrimitives.WriteUInt32LittleEndian(ncmp.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ncmp.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(ncmp.AsSpan(16, 4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(ncmp.AsSpan(20, 4), 1);
        ncmp[0x18] = 30; ncmp[0x19] = 20; ncmp[0x1A] = 10; // BGR -> RGB(10, 20, 30)

        byte[] rcb = new byte[0x18 + 4];
        "RCB\0"u8.CopyTo(rcb);
        BinaryPrimitives.WriteUInt32LittleEndian(rcb.AsSpan(8, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(rcb.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(rcb.AsSpan(16, 4), 6);
        BinaryPrimitives.WriteInt32LittleEndian(rcb.AsSpan(20, 4), 1);
        rcb[0x18] = 99; rcb[0x19] = 88; rcb[0x1A] = 77; rcb[0x1B] = 2;

        byte[] groDat = [.. ncmp, .. rcb];
        byte[] groIdx = new byte[0x198 + 2 * 0x30];
        BinaryPrimitives.WriteInt32LittleEndian(groIdx.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(groIdx.AsSpan(4, 4), 2);
        "cg01"u8.CopyTo(groIdx.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(groIdx.AsSpan(0x148, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(groIdx.AsSpan(0x170, 4), 2);
        "pic1.img"u8.CopyTo(groIdx.AsSpan(0x198));
        BinaryPrimitives.WriteUInt32LittleEndian(groIdx.AsSpan(0x198 + 0x20, 4), (uint)ncmp.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(groIdx.AsSpan(0x198 + 0x24, 4), 0);
        "pic2.img"u8.CopyTo(groIdx.AsSpan(0x198 + 0x30));
        BinaryPrimitives.WriteUInt32LittleEndian(groIdx.AsSpan(0x198 + 0x30 + 0x20, 4), (uint)rcb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(groIdx.AsSpan(0x198 + 0x30 + 0x24, 4), (uint)ncmp.Length);

        var groCtx = new OperationContext { CompanionResolver = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["cg.pcg"] = groIdx }) };
        var groFiles = await OpenAllAsync(groFmt, "cg01.dat", groDat, groCtx);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], groFiles["pic1.png"][..4]);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], groFiles["pic2.png"][..4]);
        using (var s = new MemoryBinarySource(groDat))
        {
            var missing = await groFmt.OpenAsync("cg01.dat", s, Default);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error?.Code);
        }
    }

    private static void WriteInvertedCString(Span<byte> dest, string value)
    {
        byte[] raw = Sjis.GetBytes(value);
        for (int i = 0; i < raw.Length; i++)
            dest[i] = (byte)(raw[i] ^ 0xFF);
        dest[raw.Length] = 0;
    }

    private static byte[] BuildSeraphimLz(byte[] plain)
    {
        var ms = new MemoryStream();
        Span<byte> t4 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(t4, plain.Length);
        ms.Write(t4);
        int i = 0;
        while (i < plain.Length)
        {
            int take = Math.Min(128, plain.Length - i);
            ms.WriteByte((byte)(take - 1));
            ms.Write(plain, i, take);
            i += take;
        }
        return ms.ToArray();
    }

    private static byte[] ZlibCompress(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, true))
            zs.Write(plain);
        return ms.ToArray();
    }

    private static byte[] PackZbmLiterals(byte[] data)
    {
        var bits = new List<bool> { false }; // skipped initial bit
        void WriteByte(byte b)
        {
            for (int s = 7; s >= 0; s--) bits.Add(((b >> s) & 1) != 0);
        }
        int pos = 0;
        while (pos < data.Length)
        {
            int take = Math.Min(127, data.Length - pos);
            WriteByte((byte)take);
            for (int i = 0; i < take; i++) WriteByte(data[pos++]);
        }
        byte[] packed = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) packed[i >> 3] |= (byte)(0x80 >> (i & 7));
        return packed;
    }

    private static byte[] EncodeLzssAllLiterals(byte[] data)
    {
        var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += 8)
        {
            int take = Math.Min(8, data.Length - i);
            ms.WriteByte((byte)((1 << take) - 1));
            ms.Write(data, i, take);
        }
        return ms.ToArray();
    }

    private static byte[] EncodeSviuLzLiterals(byte[] data) => EncodeLzssAllLiterals(data);

    private static void EncryptSviuPkzInPlace(byte[] data, byte[] key)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)(unchecked((byte)(data[i] - 0x80)) ^ key[i % key.Length]);
    }
}
