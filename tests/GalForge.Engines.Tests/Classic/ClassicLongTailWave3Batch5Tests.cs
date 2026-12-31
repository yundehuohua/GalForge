using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using GalForge.Engines.Classic;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch5Tests
{
    private static readonly OperationContext Default = new();
    private static readonly byte[] Payload = "HELLO_WAVE10B!"u8.ToArray();
    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;

    private static readonly string[] AllBatch5Ids =
    [
        // Magic archives (10)
        "archive.macromedia.dxr",
        "archive.macromedia.swf",
        "archive.airnovel.air",
        "archive.hypatia.hypack",
        "archive.nonono.npf",
        "archive.tactics.arc",
        "archive.tactics.arc2",
        "archive.dvn.dvn",
        "archive.illusion.pp",
        "archive.tamasoft.epk",
        // Structural archives (10)
        "archive.guyzware.gdp",
        "archive.nags.nfs",
        "archive.sceneplayer.pma",
        "archive.sceneplayer.pmx",
        "archive.tactics.lst",
        "archive.tactics.yu",
        "archive.ucom.data",
        "archive.ffa.blackpackage",
        "archive.ffa.jdat",
        "archive.rpm.arc",
        // Images (14)
        "image.vitamin.mfc",
        "image.vitamin.sbi",
        "image.c4.gd",
        "image.c4.xexgd",
        "image.sceneplayer.pmp",
        "image.tactics.tgf",
        "image.ucom.gpc",
        "image.advsys.gr2",
        "image.advsys.pola",
        "image.advsys.gwd",
        "image.antique.gpd",
        "image.ffa.pt1",
        "image.illusion.emabmp",
        "image.illusion.ematga",
        // Audio (7)
        "audio.macromedia.edim",
        "audio.macromedia.snd",
        "audio.c4.vmd",
        "audio.hypatia.adp",
        "audio.sceneplayer.pmw",
        "audio.ffa.wa1",
        "audio.ffa.wa2",
    ];

    private static readonly Dictionary<string, IFormatProbe> Batch5Formats = CollectBatch5();

    private static Dictionary<string, IFormatProbe> CollectBatch5()
    {
        var all = new List<IFormatProbe>();
        ClassicLongTailWave3Batch5Registration.RegisterMagic(all.Add);
        ClassicLongTailWave3Batch5Registration.RegisterStructural(all.Add);
        ClassicLongTailWave3Batch5Registration.RegisterImages(all.Add);
        ClassicLongTailWave3Batch5Registration.RegisterAudio(all.Add);
        return all.ToDictionary(p => p.FormatId, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class MapResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context)
        {
            string norm = relativePath.Replace('\\', '/');
            if (files.TryGetValue(norm, out byte[]? exact))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(exact)));
            string name = Path.GetFileName(norm);
            if (files.TryGetValue(name, out byte[]? byName))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(byName)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, relativePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePrefix, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<string> list = files.Keys.ToList();
            return ValueTask.FromResult(list);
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

    private static byte[] CompressZlib(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, true)) zs.Write(data);
        return ms.ToArray();
    }

    private static byte[] WrapLzssLiterals(byte[] data)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += 8)
        {
            int count = Math.Min(8, data.Length - i);
            byte mask = (byte)((1 << count) - 1);
            ms.WriteByte(mask);
            ms.Write(data, i, count);
        }
        return ms.ToArray();
    }

    private static async Task<Dictionary<string, byte[]>> OpenAllEntriesAsync(
        string id, string name, byte[] data, OperationContext? ctx = null, bool checkNegativeAndCancel = true)
    {
        var context = ctx ?? Default;
        var fmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch5Formats[id]);
        using var src = new MemoryBinarySource(data);
        Assert.True(fmt.Probe(name, src, context.Limits).IsMatch, $"Probe failed for {id} ({name})");

        var opened = await fmt.OpenAsync(name, src, context);
        Assert.True(opened.IsSuccess, $"{id} OpenAsync failed: {opened.Error?.Code} {opened.Error?.Message}");
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        await using (var session = opened.Value)
        {
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(context)) entries.Add(e);
            Assert.NotEmpty(entries);
            foreach (var e in entries)
            {
                var es = await session.OpenEntrySourceAsync(e.Id, context);
                Assert.True(es.IsSuccess, $"{id} entry {e.NormalizedPath} failed: {es.Error?.Code} {es.Error?.Message}");
                using var esrc = es.Value;
                map[e.NormalizedPath] = esrc.ReadBytesAt(0, (int)esrc.Length);
            }
        }

        if (checkNegativeAndCancel)
        {
            using var truncated = new MemoryBinarySource(data[..Math.Max(1, Math.Min(3, data.Length - 1))]);
            Assert.False(fmt.Probe(name, truncated, Default.Limits).IsMatch, $"{id} matched truncated input");
            using var zeroSrc = new MemoryBinarySource(new byte[Math.Min(64, data.Length)]);
            Assert.False(fmt.Probe(name, zeroSrc, Default.Limits).IsMatch, $"{id} matched zero input");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await fmt.OpenAsync(name, src, new OperationContext { CancellationToken = new CancellationToken(true) }));
        }
        return map;
    }

    private static byte[] MakeMinimalPe(byte[]? overlay = null)
    {
        int peOff = 0x80;
        int secTable = peOff + 24 + 0xE0;
        int rawOff = 0x200;
        int rawSize = 0x200;
        byte[] pe = new byte[rawOff + rawSize + (overlay?.Length ?? 0)];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), peOff);
        "PE\0\0"u8.CopyTo(pe.AsSpan(peOff));
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 6, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 20, 2), 0xE0);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 24, 2), 0x10B);
        ".text\0\0\0"u8.CopyTo(pe.AsSpan(secTable));
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 12, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 16, 4), (uint)rawSize);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 20, 4), (uint)rawOff);
        overlay?.CopyTo(pe, rawOff + rawSize);
        return pe;
    }

    private static void WriteFourCC(Span<byte> dst, string fourCC, bool le)
    {
        uint v = BinaryPrimitives.ReadUInt32BigEndian(Encoding.Latin1.GetBytes(fourCC));
        if (le) BinaryPrimitives.WriteUInt32LittleEndian(dst, v);
        else BinaryPrimitives.WriteUInt32BigEndian(dst, v);
    }

    private static byte[] BuildSyntheticDxr(bool littleEndian, bool includeBitd = true)
    {
        void WriteU16(Span<byte> d, ushort v) { if (littleEndian) BinaryPrimitives.WriteUInt16LittleEndian(d, v); else BinaryPrimitives.WriteUInt16BigEndian(d, v); }
        void WriteU32(Span<byte> d, uint v) { if (littleEndian) BinaryPrimitives.WriteUInt32LittleEndian(d, v); else BinaryPrimitives.WriteUInt32BigEndian(d, v); }
        void WriteI32(Span<byte> d, int v) => WriteU32(d, unchecked((uint)v));

        // Chunks: 0=imap, 1=mmap, 2=KEY*, 3=VWCF, 4=CAS*, 5=CASt(bitmap), 6=BITD, 7=STXT, 8=CASt(sound), 9=sndH, 10=sndS
        byte[] keyData = new byte[12 + 3 * 12];
        WriteU16(keyData.AsSpan(0), 12);
        WriteI32(keyData.AsSpan(4), 3);
        WriteI32(keyData.AsSpan(8), 3);
        // Key 0: BITD (id 6 -> cast 5)
        WriteI32(keyData.AsSpan(12), 6); WriteI32(keyData.AsSpan(16), 5); WriteFourCC(keyData.AsSpan(20), "BITD", littleEndian);
        // Key 1: sndH (id 9 -> cast 8)
        WriteI32(keyData.AsSpan(24), 9); WriteI32(keyData.AsSpan(28), 8); WriteFourCC(keyData.AsSpan(32), "sndH", littleEndian);
        // Key 2: sndS (id 10 -> cast 8)
        WriteI32(keyData.AsSpan(36), 10); WriteI32(keyData.AsSpan(40), 8); WriteFourCC(keyData.AsSpan(44), "sndS", littleEndian);

        byte[] vwcf = new byte[0x48];
        BinaryPrimitives.WriteUInt16BigEndian(vwcf.AsSpan(0x24), 1100); // <= 1200

        byte[] casData = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(casData.AsSpan(0), 5);
        BinaryPrimitives.WriteInt32BigEndian(casData.AsSpan(4), 8);

        // Build bitmap cast member (type 1, 2x1 24bpp)
        byte[] bmSpec = new byte[0x1C];
        BinaryPrimitives.WriteInt16BigEndian(bmSpec.AsSpan(2), 0); // top
        BinaryPrimitives.WriteInt16BigEndian(bmSpec.AsSpan(4), 0); // left
        BinaryPrimitives.WriteInt16BigEndian(bmSpec.AsSpan(6), 1); // bottom
        BinaryPrimitives.WriteInt16BigEndian(bmSpec.AsSpan(8), 2); // right
        BinaryPrimitives.WriteUInt16BigEndian(bmSpec.AsSpan(0x16), 24);
        byte[] bmCast = new byte[8 + bmSpec.Length];
        BinaryPrimitives.WriteUInt16BigEndian(bmCast.AsSpan(0), (ushort)(2 + bmSpec.Length));
        bmCast[6] = (byte)DirectorDataType.Bitmap;
        bmSpec.CopyTo(bmCast, 8);

        // BITD 2x1 24bpp planar R, G, B (stride=6)
        byte[] bitd = [0x05, 0xAA, 0x11, 0xBB, 0x22, 0xCC, 0x33]; // literal 6 bytes: R0,R1,G0,G1,B0,B1

        // STXT chunk: BE offset=8, len=Payload.Length, then Payload
        byte[] stxt = new byte[8 + Payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(stxt.AsSpan(0), 8);
        BinaryPrimitives.WriteUInt32BigEndian(stxt.AsSpan(4), (uint)Payload.Length);
        Payload.CopyTo(stxt, 8);

        // Sound cast member (type 6)
        byte[] sndCast = new byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(sndCast.AsSpan(0), 2);
        sndCast[6] = (byte)DirectorDataType.Sound;

        byte[] sndH = new byte[0x54];
        BinaryPrimitives.WriteUInt32BigEndian(sndH.AsSpan(0x2C), 22050);
        BinaryPrimitives.WriteUInt32BigEndian(sndH.AsSpan(0x44), 16);
        BinaryPrimitives.WriteUInt32BigEndian(sndH.AsSpan(0x4C), 1);
        byte[] sndS = [0x12, 0x34, 0x56, 0x78]; // BE 16-bit samples

        var chunks = new (string FourCC, byte[] Data)[]
        {
            ("KEY*", keyData),
            ("VWCF", vwcf),
            ("CAS*", casData),
            ("CASt", bmCast),
            ("BITD", includeBitd ? bitd : []),
            ("STXT", stxt),
            ("CASt", sndCast),
            ("sndH", sndH),
            ("sndS", sndS),
        };

        // Layout:
        // 0..12: XFIR/RIFX + size + MV93
        // 12..32: imap (header 8 + 12 bytes)
        // 32..: chunks[0..8] (each 8-byte header + data)
        // mmap at end
        using var ms = new MemoryStream();
        byte[] fileHdr = new byte[12];
        Encoding.Latin1.GetBytes(littleEndian ? "XFIR" : "RIFX").CopyTo(fileHdr, 0);
        WriteFourCC(fileHdr.AsSpan(8), "MV93", littleEndian);
        ms.Write(fileHdr);

        long imapPos = ms.Position;
        byte[] imapBuf = new byte[24];
        WriteFourCC(imapBuf.AsSpan(0), "imap", littleEndian);
        WriteU32(imapBuf.AsSpan(4), 16);
        ms.Write(imapBuf);

        var dirRecords = new List<(string FourCC, uint Size, uint RawOff)>();
        dirRecords.Add(("imap", 16, (uint)imapPos));
        int mmapIdxSlot = dirRecords.Count;
        dirRecords.Add(("mmap", 0, 0));
        foreach (var ch in chunks)
        {
            uint rawOff = (uint)ms.Position;
            byte[] chHdr = new byte[8];
            WriteFourCC(chHdr.AsSpan(0), ch.FourCC, littleEndian);
            WriteU32(chHdr.AsSpan(4), (uint)ch.Data.Length);
            ms.Write(chHdr);
            ms.Write(ch.Data);
            dirRecords.Add((ch.FourCC, (uint)ch.Data.Length, rawOff));
        }

        uint mmapPos = (uint)ms.Position;
        // Patch imap -> mmapPos (at offset 12 + 8 + 8 = 28)
        int mmapLen = 0x18 + dirRecords.Count * 0x14;
        dirRecords[mmapIdxSlot] = ("mmap", (uint)mmapLen, mmapPos);

        byte[] mmapBuf = new byte[8 + mmapLen];
        WriteFourCC(mmapBuf.AsSpan(0), "mmap", littleEndian);
        WriteU32(mmapBuf.AsSpan(4), (uint)mmapLen);
        WriteU16(mmapBuf.AsSpan(8), 0x18);
        WriteU16(mmapBuf.AsSpan(10), 0x14);
        WriteI32(mmapBuf.AsSpan(12), dirRecords.Count);
        WriteI32(mmapBuf.AsSpan(16), dirRecords.Count);
        for (int i = 0; i < dirRecords.Count; i++)
        {
            int p = 8 + 0x18 + i * 0x14;
            WriteFourCC(mmapBuf.AsSpan(p), dirRecords[i].FourCC, littleEndian);
            WriteU32(mmapBuf.AsSpan(p + 4), dirRecords[i].Size);
            WriteU32(mmapBuf.AsSpan(p + 8), dirRecords[i].RawOff);
        }
        ms.Write(mmapBuf);

        byte[] result = ms.ToArray();
        WriteU32(result.AsSpan(4), (uint)(result.Length - 8));
        WriteU32(result.AsSpan(12 + 12), mmapPos); // relative to 0 (matches standalone and relative fallback)
        return result;
    }

    private static byte[] BuildSyntheticSwf(bool compressed)
    {
        using var body = new MemoryStream();
        // RECT: 1 byte (nbits=1 -> 9 bits => 2 bytes)
        body.Write([0x08, 0x00]);
        // frameRate (u16), frameCount (u16)
        body.Write([0x00, 0x18, 0x01, 0x00]);

        void WriteTag(int type, byte[] data)
        {
            if (data.Length < 0x3F)
            {
                ushort code = (ushort)((type << 6) | data.Length);
                body.Write([unchecked((byte)code), (byte)(code >> 8)]);
            }
            else
            {
                ushort code = (ushort)((type << 6) | 0x3F);
                body.Write([unchecked((byte)code), (byte)(code >> 8)]);
                Span<byte> lenBuf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, data.Length);
                body.Write(lenBuf);
            }
            body.Write(data);
        }

        // DefineBitsLossless2 (36): 2x1 ARGB (format=5)
        byte[] rawPixels = [0xFF, 0x10, 0x20, 0x30, 0x80, 0xAA, 0xBB, 0xCC];
        byte[] zPixels = CompressZlib(rawPixels);
        byte[] imgTag = new byte[7 + zPixels.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(imgTag.AsSpan(0), 1); // id=1
        imgTag[2] = 5;
        BinaryPrimitives.WriteUInt16LittleEndian(imgTag.AsSpan(3), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(imgTag.AsSpan(5), 1);
        zPixels.CopyTo(imgTag, 7);
        WriteTag(36, imgTag);

        // DefineSound (14): MP3 format=2
        byte[] mp3 = [0xFF, 0xFB, 0x90, 0x64, 0x01, 0x02, 0x03];
        byte[] sndTag = new byte[9 + mp3.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(sndTag.AsSpan(0), 2); // id=2
        sndTag[2] = 0x2E; // format=2 (MP3)
        mp3.CopyTo(sndTag, 9);
        WriteTag(14, sndTag);

        // DoAction (12)
        WriteTag(12, [0x01, 0x00, 0x00, 0x00]);
        // End tag (0)
        body.Write([0x00, 0x00]);

        byte[] bodyBytes = body.ToArray();
        byte[] payload = compressed ? CompressZlib(bodyBytes) : bodyBytes;
        byte[] swf = new byte[8 + payload.Length];
        Encoding.ASCII.GetBytes(compressed ? "CWS" : "FWS").CopyTo(swf, 0);
        swf[3] = 8;
        BinaryPrimitives.WriteUInt32LittleEndian(swf.AsSpan(4), (uint)(8 + bodyBytes.Length));
        payload.CopyTo(swf, 8);
        return swf;
    }

    private static byte[] BuildSyntheticAir(string key, string scriptText)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            using (var cfg = zip.CreateEntry("config.anprj").Open())
                cfg.Write("<config><coder len=\"0x10\" /></config>"u8);
            byte[] plain = Encoding.UTF8.GetBytes(scriptText);
            byte[] rc4Key = AirNovelAirArchive.AirRc4Crypt.GenerateKey(key);
            new AirNovelAirArchive.AirRc4Crypt(rc4Key).Decrypt(plain, 0, plain.Length);
            using (var s = zip.CreateEntry("main.an_").Open())
                s.Write(plain);
            using (var u = zip.CreateEntry("plain.txt").Open())
                u.Write(Payload);
        }
        return ms.ToArray();
    }

    private static string GetFirstAirKnownKey()
    {
        using var s = typeof(ClassicEngineRegistration).Assembly.GetManifestResourceStream("GalForge.Wave6Schemes.json")!;
        using var doc = JsonDocument.Parse(s);
        var props = doc.RootElement.GetProperty("Schemes").GetProperty("AIR").GetProperty("KnownKeys").EnumerateObject().First();
        return props.Value.GetString()!;
    }

    private static void NpfRng1Seed(ref int seed, int val)
    {
        seed = val;
        for (int i = 0; i < 32; i++) NpfRng1Next(ref seed);
    }

    private static int NpfRng1Next(ref int seed)
    {
        seed ^= 0x65AC9365;
        seed ^= (((seed >> 1) ^ seed) >> 3) ^ (((seed << 1) ^ seed) << 3);
        return seed;
    }

    private static void NpfRng2Seed(out int s1, out int s2, int val)
    {
        s1 = val;
        s2 = unchecked(((val >> 12) ^ (val << 18)) - 0x579E2B8D);
    }

    private static int NpfRng2Next(int s1, ref int s2)
    {
        int n = unchecked(s2 + ((s1 >> 10) ^ (s1 << 14)));
        s2 = unchecked(n - 0x15633649 + ((s2 >> 12) ^ (s2 << 18)));
        return s2;
    }

    [Fact]
    public void RegistryUniquenessAndCollisionChecks()
    {
        var archives = new List<IArchiveFormat>();
        var images = new List<IImageDecoder>();
        var audio = new List<IAudioDecoder>();
        ClassicEngineRegistration.Register(archives.Add, images.Add, _ => { }, audio.Add);

        var allIds = archives.Select(a => a.FormatId)
            .Concat(images.Select(i => i.FormatId))
            .Concat(audio.Select(a => a.FormatId))
            .ToList();
        var dupes = allIds.GroupBy(x => x, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.Empty(dupes);
        Assert.Equal(41, Batch5Formats.Count);
        Assert.All(AllBatch5Ids, id => Assert.Contains(id, Batch5Formats.Keys));

        // Ordinary Windows PE .exe must NOT match archive.macromedia.dxr
        byte[] plainExe = MakeMinimalPe([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        using (var s = new MemoryBinarySource(plainExe))
            Assert.False(Batch5Formats["archive.macromedia.dxr"].Probe("app.exe", s, Default.Limits).IsMatch);

        // Ordinary .zip must NOT match archive.airnovel.air
        byte[] plainZip;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            using (var e = z.CreateEntry("a.txt").Open())
                e.Write(Payload);
            plainZip = ms.ToArray();
        }
        using (var s = new MemoryBinarySource(plainZip))
            Assert.False(Batch5Formats["archive.airnovel.air"].Probe("test.air", s, Default.Limits).IsMatch);

        // Adobe AIR DAT (AMF3) must NOT match archive.airnovel.air
        byte[] adobeAirDat = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(adobeAirDat.AsSpan(0), 16);
        using (var s = new MemoryBinarySource(adobeAirDat))
            Assert.False(Batch5Formats["archive.airnovel.air"].Probe("test.air", s, Default.Limits).IsMatch);

        // CDPA PACK must NOT match archive.nonono.npf
        byte[] cdpa = new byte[8 + 40 + 4];
        "PACK"u8.CopyTo(cdpa);
        BinaryPrimitives.WriteInt32LittleEndian(cdpa.AsSpan(4), 1);
        "a.bin"u8.CopyTo(cdpa.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(cdpa.AsSpan(8 + 32), 4);
        BinaryPrimitives.WriteInt32LittleEndian(cdpa.AsSpan(8 + 36), 48);
        using (var s = new MemoryBinarySource(cdpa))
        {
            Assert.False(Batch5Formats["archive.nonono.npf"].Probe("a.npf", s, Default.Limits).IsMatch);
            Assert.Contains(archives, a => a.FormatId == "archive.cdpa.pack" && a.Probe("a.pak", s, Default.Limits).IsMatch);
        }

        // MicroVision GPC ("GPC0") vs Ucom GPC ("GP\x28\x00")
        byte[] mvGpc = new byte[144 + 4];
        "GPC0"u8.CopyTo(mvGpc);
        BinaryPrimitives.WriteUInt16LittleEndian(mvGpc.AsSpan(12), 0x2000);
        BinaryPrimitives.WriteUInt16LittleEndian(mvGpc.AsSpan(80), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(mvGpc.AsSpan(82), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(mvGpc.AsSpan(84), 1);
        using (var s = new MemoryBinarySource(mvGpc))
        {
            Assert.False(Batch5Formats["image.ucom.gpc"].Probe("a.gpc", s, Default.Limits).IsMatch);
            Assert.Contains(images, i => i.FormatId == "image.microvision.gpc" && i.Probe("a.gpc", s, Default.Limits).IsMatch);
        }

        // Ankh GPD ("gpd\0") vs Antique GPD ("GPD ")
        byte[] ankhGpd = new byte[32];
        "gpd\0"u8.CopyTo(ankhGpd);
        BinaryPrimitives.WriteInt32LittleEndian(ankhGpd.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(ankhGpd.AsSpan(8), 1);
        using (var s = new MemoryBinarySource(ankhGpd))
        {
            Assert.False(Batch5Formats["image.antique.gpd"].Probe("a.gpd", s, Default.Limits).IsMatch);
            Assert.Contains(images, i => i.FormatId == "image.ankh.gpd" && i.Probe("a.gpd", s, Default.Limits).IsMatch);
        }

        // Abogado ADP vs Hypatia ADP ("ADP1")
        byte[] abogadoAdp = new byte[0x40];
        BinaryPrimitives.WriteUInt32LittleEndian(abogadoAdp.AsSpan(0), 0x00010000);
        using (var s = new MemoryBinarySource(abogadoAdp))
            Assert.False(Batch5Formats["audio.hypatia.adp"].Probe("a.adp", s, Default.Limits).IsMatch);

        // Standard BMP / WAV / MP3 rejected by structural/XOR readers
        byte[] bmp = Make1x1Bmp(1, 2, 3);
        using (var s = new MemoryBinarySource(bmp))
        {
            Assert.False(Batch5Formats["image.sceneplayer.pmp"].Probe("a.pmp", s, Default.Limits).IsMatch);
            Assert.False(Batch5Formats["archive.guyzware.gdp"].Probe("a.dat", s, Default.Limits).IsMatch);
            Assert.False(Batch5Formats["archive.ffa.jdat"].Probe("a.dat", s, Default.Limits).IsMatch);
            Assert.False(Batch5Formats["archive.rpm.arc"].Probe("a.arc", s, Default.Limits).IsMatch);
            Assert.False(Batch5Formats["archive.nags.nfs"].Probe("a.nfs", s, Default.Limits).IsMatch);
        }
        byte[] wav = ClassicWavHelper.CreatePcmWav([1, 2, 3, 4], 22050, 1, 16, 1024);
        using (var s = new MemoryBinarySource(wav))
        {
            Assert.False(Batch5Formats["audio.sceneplayer.pmw"].Probe("a.pmw", s, Default.Limits).IsMatch);
            Assert.False(Batch5Formats["audio.c4.vmd"].Probe("a.vmd", s, Default.Limits).IsMatch);
        }
    }

    [Fact]
    public async Task MacromediaAndAirNovelArchivesRoundTrip()
    {
        // 1. DXR (XFIR LE, RIFX BE, PE overlay)
        byte[] dxrLe = BuildSyntheticDxr(littleEndian: true);
        var leMap = await OpenAllEntriesAsync("archive.macromedia.dxr", "movie.dxr", dxrLe);
        Assert.Equal(Payload, leMap.First(kv => kv.Key.EndsWith(".STXT")).Value);
        var pngBytes = leMap.First(kv => kv.Key.EndsWith(".png")).Value;
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], pngBytes[..4]);
        var wavBytes = leMap.First(kv => kv.Key.EndsWith(".wav")).Value;
        Assert.Equal("RIFF"u8.ToArray(), wavBytes[..4]);
        Assert.Equal([0x34, 0x12, 0x78, 0x56], wavBytes[44..48]); // BE swapped to LE

        byte[] dxrBe = BuildSyntheticDxr(littleEndian: false);
        var beMap = await OpenAllEntriesAsync("archive.macromedia.dxr", "movie.dir", dxrBe);
        Assert.Equal(Payload, beMap.First(kv => kv.Key.EndsWith(".STXT")).Value);

        byte[] dxrExe = MakeMinimalPe(dxrLe);
        var exeMap = await OpenAllEntriesAsync("archive.macromedia.dxr", "proj.exe", dxrExe, checkNegativeAndCancel: false);
        Assert.Equal(Payload, exeMap.First(kv => kv.Key.EndsWith(".STXT")).Value);

        // 2. SWF (FWS + CWS)
        foreach (bool comp in new[] { false, true })
        {
            byte[] swf = BuildSyntheticSwf(comp);
            var map = await OpenAllEntriesAsync("archive.macromedia.swf", "demo.swf", swf);
            Assert.Contains(map, kv => kv.Key.EndsWith(".png") && kv.Value.AsSpan(0, 4).SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]));
            Assert.Contains(map, kv => kv.Key.EndsWith(".mp3") && kv.Value[0] == 0xFF && kv.Value[1] == 0xFB);
        }

        // 3. AIRNovel AIR (known key, explicit key, missing key)
        string knownKey = GetFirstAirKnownKey();
        byte[] airKnown = BuildSyntheticAir(knownKey, "start_scene()");
        var airMap = await OpenAllEntriesAsync("archive.airnovel.air", "game.air", airKnown);
        Assert.Equal("start_scene()", Encoding.UTF8.GetString(airMap["main.an"]));
        Assert.Equal(Payload, airMap["plain.txt"]);

        byte[] airCustom = BuildSyntheticAir("MyCustomAirKey!", "custom_script();");
        var airFmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch5Formats["archive.airnovel.air"]);
        using (var src = new MemoryBinarySource(airCustom))
        {
            var missing = await airFmt.OpenAsync("g.air", src, Default);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, missing.Error?.Code);
        }
        var customCtx = new OperationContext { Keys = new DictKeyProvider(new() { ["air_key"] = "MyCustomAirKey!" }) };
        var airCustomMap = await OpenAllEntriesAsync("archive.airnovel.air", "g.air", airCustom, customCtx);
        Assert.Equal("custom_script();", Encoding.UTF8.GetString(airCustomMap["main.an"]));
    }

    [Fact]
    public async Task GuyzwareHypatiaNagsNononoScenePlayerArchivesRoundTrip()
    {
        // 4. Guyzware GDP (fixed + variable)
        {
            byte[] fixedGdp = new byte[4 + 40 + Payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(fixedGdp.AsSpan(0), 1);
            "test_file.txt"u8.CopyTo(fixedGdp.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(fixedGdp.AsSpan(36), 44);
            BinaryPrimitives.WriteUInt32LittleEndian(fixedGdp.AsSpan(40), (uint)Payload.Length);
            Payload.CopyTo(fixedGdp, 44);
            var map = await OpenAllEntriesAsync("archive.guyzware.gdp", "a.dat", fixedGdp);
            Assert.Equal(Payload, map["test_file.txt"]);

            byte[] nameBytes = "v.bin\0"u8.ToArray();
            byte[] varGdp = new byte[4 + 1 + nameBytes.Length + 8 + Payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(varGdp.AsSpan(0), 1);
            varGdp[4] = (byte)nameBytes.Length;
            nameBytes.CopyTo(varGdp, 5);
            uint dataOff = (uint)(5 + nameBytes.Length + 8);
            BinaryPrimitives.WriteUInt32LittleEndian(varGdp.AsSpan(5 + nameBytes.Length), dataOff);
            BinaryPrimitives.WriteUInt32LittleEndian(varGdp.AsSpan(9 + nameBytes.Length), (uint)Payload.Length);
            Payload.CopyTo(varGdp, (int)dataOff);
            var vmap = await OpenAllEntriesAsync("archive.guyzware.gdp", "b.gdp", varGdp);
            Assert.Equal(Payload, vmap["v.bin"]);
        }

        // 5. Hypatia HyPack (v1 raw, v2 XOR/Mariel/Cocotte unavailable, v3 raw)
        {
            // v2 with raw + XOR + Mariel + Cocotte (type 2)
            byte[] raw = Payload;
            byte[] xored = raw.Select(b => (byte)(b ^ 0xFF)).ToArray();
            byte[] mariel = new byte[4 + raw.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(mariel.AsSpan(0), 0u); // 32 literal flag bits
            raw.CopyTo(mariel, 4);
            byte[] cocotte = [1, 2, 3, 4];
            int idxOff = raw.Length + xored.Length + mariel.Length + cocotte.Length;
            byte[] pak = new byte[0x10 + idxOff + 4 * 40];
            "HyPack"u8.CopyTo(pak);
            BinaryPrimitives.WriteUInt16LittleEndian(pak.AsSpan(6), 0x200);
            BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(8), (uint)idxOff);
            BinaryPrimitives.WriteInt32LittleEndian(pak.AsSpan(12), 4);
            int cur = 0;
            void AddHyp(int idx, string stem, string ext, byte[] body, int unpacked, byte type)
            {
                body.CopyTo(pak, 0x10 + cur);
                int p = 0x10 + idxOff + idx * 40;
                Encoding.ASCII.GetBytes(stem).CopyTo(pak, p);
                Encoding.ASCII.GetBytes(ext).CopyTo(pak, p + 0x15);
                BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(p + 0x18), (uint)cur);
                BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(p + 0x1C), (uint)unpacked);
                BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(p + 0x20), (uint)body.Length);
                pak[p + 0x24] = type;
                cur += body.Length;
            }
            AddHyp(0, "raw", "bin", raw, raw.Length, 0);
            AddHyp(1, "mar", "bin", mariel, raw.Length, 1);
            AddHyp(2, "coc", "bin", cocotte, raw.Length, 2);
            AddHyp(3, "xor", "bin", xored, raw.Length, 3);

            var fmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch5Formats["archive.hypatia.hypack"]);
            using var s = new MemoryBinarySource(pak);
            Assert.True(fmt.Probe("a.pak", s, Default.Limits).IsMatch);
            var opened = await fmt.OpenAsync("a.pak", s, Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using (var session = opened.Value)
            {
                var list = new List<ArchiveEntry>();
                await foreach (var e in session.EnumerateEntriesAsync(Default)) list.Add(e);
                Assert.Equal(4, list.Count);
                Assert.Equal(raw, (await session.OpenEntrySourceAsync(list[0].Id, Default)).Value.ReadBytesAt(0, raw.Length));
                Assert.Equal(raw, (await session.OpenEntrySourceAsync(list[1].Id, Default)).Value.ReadBytesAt(0, raw.Length));
                var cocRes = await session.OpenEntrySourceAsync(list[2].Id, Default);
                Assert.False(cocRes.IsSuccess);
                Assert.Equal(DiagnosticCode.UnsupportedVariant, cocRes.Error?.Code);
                Assert.Equal(raw, (await session.OpenEntrySourceAsync(list[3].Id, Default)).Value.ReadBytesAt(0, raw.Length));
            }
        }

        // 6. Nags NFS (raw + .scb inverted)
        {
            const int count = 2;
            const byte key = (byte)count;
            byte[] nfs = new byte[4 + count * 0x20 + Payload.Length * 2];
            BinaryPrimitives.WriteInt32LittleEndian(nfs.AsSpan(0), count);
            Encoding.ASCII.GetBytes("a.bin").CopyTo(nfs, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(nfs.AsSpan(4 + 0x18), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(nfs.AsSpan(4 + 0x1C), (uint)Payload.Length);
            Encoding.ASCII.GetBytes("s.scb").CopyTo(nfs, 4 + 0x20);
            BinaryPrimitives.WriteUInt32LittleEndian(nfs.AsSpan(4 + 0x20 + 0x18), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(nfs.AsSpan(4 + 0x20 + 0x1C), (uint)Payload.Length);
            for (int i = 4; i < 4 + count * 0x20; i++) nfs[i] ^= key;
            Payload.CopyTo(nfs, 4 + count * 0x20);
            for (int i = 0; i < Payload.Length; i++) nfs[4 + count * 0x20 + Payload.Length + i] = (byte)(Payload[i] ^ 0xFF);
            var map = await OpenAllEntriesAsync("archive.nags.nfs", "a.nfs", nfs);
            Assert.Equal(Payload, map["a.bin"]);
            Assert.Equal(Payload, map["s.scb"]);
        }

        // 7. Nonono NPF (gen1 & gen2)
        foreach (int gen in new[] { 1, 2 })
        {
            byte[] nameBytes = "npf.txt"u8.ToArray();
            int seed = 0x12345;
            byte[] hdr = new byte[12];
            "PACK"u8.CopyTo(hdr);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4), 4);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(8), 1);

            byte[] fat = new byte[20];
            "FAT "u8.CopyTo(fat);
            BinaryPrimitives.WriteInt32LittleEndian(fat.AsSpan(8), 1);

            int dataOff = 0x20 + 20 + nameBytes.Length;
            byte[] idx = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(4), (uint)dataOff);
            BinaryPrimitives.WriteInt32LittleEndian(idx.AsSpan(8), seed);
            BinaryPrimitives.WriteInt32LittleEndian(idx.AsSpan(12), nameBytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(16), (uint)Payload.Length);

            byte[] encName = (byte[])nameBytes.Clone();
            byte[] encData = (byte[])Payload.Clone();
            if (gen == 1)
            {
                int r = 0;
                NpfRng1Seed(ref r, 0x46415420); for (int i = 0; i < fat.Length; i++) fat[i] ^= (byte)NpfRng1Next(ref r);
                NpfRng1Seed(ref r, 1); for (int i = 0; i < idx.Length; i++) idx[i] ^= (byte)NpfRng1Next(ref r);
                NpfRng1Seed(ref r, seed); for (int i = 0; i < encName.Length; i++) encName[i] ^= (byte)NpfRng1Next(ref r);
                NpfRng1Seed(ref r, seed); for (int i = 0; i < encData.Length; i++) encData[i] ^= (byte)NpfRng1Next(ref r);
            }
            else
            {
                NpfRng2Seed(out int s1, out int s2, 0x46415420); for (int i = 0; i < fat.Length; i++) fat[i] ^= (byte)NpfRng2Next(s1, ref s2);
                NpfRng2Seed(out s1, out s2, 1); for (int i = 0; i < idx.Length; i++) idx[i] ^= (byte)NpfRng2Next(s1, ref s2);
                NpfRng2Seed(out s1, out s2, seed); for (int i = 0; i < encName.Length; i++) encName[i] ^= (byte)NpfRng2Next(s1, ref s2);
                NpfRng2Seed(out s1, out s2, seed); for (int i = 0; i < encData.Length; i++) encData[i] ^= (byte)NpfRng2Next(s1, ref s2);
            }
            byte[] npf = [.. hdr, .. fat, .. idx, .. encName, .. encData];
            var map = await OpenAllEntriesAsync("archive.nonono.npf", $"g{gen}.npf", npf);
            Assert.Equal(Payload, map["npf.txt"]);
        }

        // 8. ScenePlayer PMA & PMX
        {
            byte[] bmp = Make1x1Bmp(10, 20, 30);
            byte[] pmaPlain = new byte[4 + 1 + bmp.Length];
            BinaryPrimitives.WriteInt32LittleEndian(pmaPlain.AsSpan(0), 1);
            bmp.CopyTo(pmaPlain, 5);
            byte[] pma = CompressZlib(pmaPlain).Select(b => (byte)(b ^ 0x21)).ToArray();
            var pmaMap = await OpenAllEntriesAsync("archive.sceneplayer.pma", "anim.pma", pma);
            Assert.Equal(bmp, pmaMap["anim#0.bmp"]);

            byte[] pmxPlain = new byte[4 + 0x24 + Payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(pmxPlain.AsSpan(0), 1);
            "s.txt"u8.CopyTo(pmxPlain.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(pmxPlain.AsSpan(4 + 0x20), (uint)Payload.Length);
            Payload.CopyTo(pmxPlain, 4 + 0x24);
            byte[] pmx = CompressZlib(pmxPlain).Select(b => (byte)(b ^ 0x21)).ToArray();
            var pmxMap = await OpenAllEntriesAsync("archive.sceneplayer.pmx", "scr.pmx", pmx);
            Assert.Equal(Payload, pmxMap["s.txt"]);
        }
    }

    [Fact]
    public async Task TacticsUcomDvnFfaIllusionRpmTamaSoftArchivesRoundTrip()
    {
        // 9. Tactics LST (Moon + Nexton)
        {
            byte[] moonLst = new byte[4 + 0x2C];
            BinaryPrimitives.WriteUInt32LittleEndian(moonLst.AsSpan(0), 1u ^ 0xCCCCCCCCu);
            BinaryPrimitives.WriteUInt32LittleEndian(moonLst.AsSpan(4), 0u ^ 0xCCCCCCCCu);
            BinaryPrimitives.WriteUInt32LittleEndian(moonLst.AsSpan(8), (uint)Payload.Length ^ 0xCCCCCCCCu);
            byte[] mName = "moon.txt"u8.ToArray();
            for (int i = 0; i < mName.Length; i++) moonLst[12 + i] = (byte)(mName[i] ^ 0xCC);
            var ctx = new OperationContext { CompanionResolver = new MapResolver(new() { ["data"] = Payload }) };
            var map = await OpenAllEntriesAsync("archive.tactics.lst", "data.lst", moonLst, ctx);
            Assert.Equal(Payload, map["moon.txt"]);

            byte key = 0x5A;
            uint key32 = 0x5A5A5A5Au;
            byte[] nxtLst = new byte[4 + 0x4C];
            BinaryPrimitives.WriteUInt32LittleEndian(nxtLst.AsSpan(0), 1u ^ key32);
            BinaryPrimitives.WriteUInt32LittleEndian(nxtLst.AsSpan(4), 0u ^ key32);
            BinaryPrimitives.WriteUInt32LittleEndian(nxtLst.AsSpan(8), (uint)Payload.Length ^ key32);
            byte[] nName = "scr.dat"u8.ToArray();
            for (int i = 0; i < nName.Length; i++) nxtLst[12 + i] = (byte)(nName[i] ^ key);
            BinaryPrimitives.WriteInt32LittleEndian(nxtLst.AsSpan(4 + 0x48), 1); // SNX -> xor key+1
            byte[] snxEnc = Payload.Select(b => (byte)(b ^ (key + 1))).ToArray();
            var nCtx = new OperationContext { CompanionResolver = new MapResolver(new() { ["nxt"] = snxEnc }) };
            var nMap = await OpenAllEntriesAsync("archive.tactics.lst", "nxt.lst", nxtLst, nCtx);
            Assert.Equal(Payload, nMap["scr.SNX"]);

            // Missing companion
            var lstFmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch5Formats["archive.tactics.lst"]);
            using var s = new MemoryBinarySource(moonLst);
            Assert.Equal(DiagnosticCode.MissingCompanion, (await lstFmt.OpenAsync("data.lst", s, Default)).Error?.Code);
        }

        // 10. Tactics ARC (V0 + V1) & ARC2 (CustomLzss + known key + explicit key + missing key)
        {
            // V1 stride 0x18
            byte[] pwd = "PW"u8.ToArray();
            byte[] fname = "a.txt"u8.ToArray();
            byte[] idxPlain = new byte[pwd.Length + 1 + 0x18 + fname.Length];
            pwd.CopyTo(idxPlain, 0);
            int p = pwd.Length + 1;
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(p), 0); // rel offset
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(p + 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(p + 8), 0); // unpacked=0 (raw)
            BinaryPrimitives.WriteInt32LittleEndian(idxPlain.AsSpan(p + 12), fname.Length);
            fname.CopyTo(idxPlain, p + 0x18);
            byte[] idxLz = WrapLzssLiterals(idxPlain).Select(b => (byte)~b).ToArray();
            byte[] encData = Payload.Select((b, i) => (byte)(b ^ pwd[i % pwd.Length])).ToArray();
            byte[] arcV1 = new byte[0x20 + idxLz.Length + encData.Length];
            "TACTICS_ARC_FILE"u8.CopyTo(arcV1);
            BinaryPrimitives.WriteUInt32LittleEndian(arcV1.AsSpan(0x10), (uint)idxLz.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(arcV1.AsSpan(0x14), (uint)idxPlain.Length);
            BinaryPrimitives.WriteInt32LittleEndian(arcV1.AsSpan(0x18), 1);
            idxLz.CopyTo(arcV1, 0x20);
            encData.CopyTo(arcV1, 0x20 + idxLz.Length);
            var map = await OpenAllEntriesAsync("archive.tactics.arc", "t.arc", arcV1);
            Assert.Equal(Payload, map["a.txt"]);

            // ARC2 with known scheme password "qkh873z1" + CustomLzss literal packet
            byte[] knownPwd = "qkh873z1"u8.ToArray();
            byte[] customPacked = new byte[2 + Payload.Length];
            customPacked[0] = (byte)Payload.Length; // varint unpacked len
            customPacked[1] = (byte)((Payload.Length - 1) << 2); // literal count = Payload.Length
            Payload.CopyTo(customPacked, 2);
            byte[] encCustom = customPacked.Select((b, i) => (byte)(b ^ knownPwd[i % knownPwd.Length])).ToArray();
            byte[] a2Name = "c.bin"u8.ToArray();
            byte[] arc2 = new byte[0x10 + 0x14 + a2Name.Length + encCustom.Length + 0x14];
            "TACTICS_ARC_FILE"u8.CopyTo(arc2);
            BinaryPrimitives.WriteUInt32LittleEndian(arc2.AsSpan(0x10), (uint)encCustom.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(arc2.AsSpan(0x14), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(arc2.AsSpan(0x18), (uint)a2Name.Length);
            a2Name.CopyTo(arc2, 0x24);
            encCustom.CopyTo(arc2, 0x24 + a2Name.Length);
            var a2Map = await OpenAllEntriesAsync("archive.tactics.arc2", "t2.arc", arc2);
            Assert.Equal(Payload, a2Map["c.bin"]);

            // ARC2 explicit key & missing key
            byte[] unkPwd = "Zz99!!"u8.ToArray();
            byte[] encUnk = customPacked.Select((b, i) => (byte)(b ^ unkPwd[i % unkPwd.Length])).ToArray();
            byte[] arc2Unk = (byte[])arc2.Clone();
            encUnk.CopyTo(arc2Unk, 0x24 + a2Name.Length);
            var a2Fmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch5Formats["archive.tactics.arc2"]);
            using (var s = new MemoryBinarySource(arc2Unk))
                Assert.Equal(DiagnosticCode.KeyRequired, (await a2Fmt.OpenAsync("u.arc", s, Default)).Error?.Code);
            var a2Ctx = new OperationContext { Keys = new DictKeyProvider(new() { ["tactics_password"] = "Zz99!!", ["tactics_custom_lzss"] = "true" }) };
            Assert.Equal(Payload, (await OpenAllEntriesAsync("archive.tactics.arc2", "u.arc", arc2Unk, a2Ctx))["c.bin"]);
        }

        // 11. Tactics YU (.dll companion)
        {
            byte[] dll = new byte[0x46];
            byte[] yName = "pic.dat"u8.ToArray();
            for (int i = 0; i < yName.Length; i++) dll[i] = (byte)(yName[i] ^ 0x55);
            BinaryPrimitives.WriteUInt32LittleEndian(dll.AsSpan(0x41), 0);
            dll[0x45] = 3; // xor 0x55 payload
            byte[] yuData = Payload.Select(b => (byte)(b ^ 0x55)).ToArray();
            var ctx = new OperationContext { CompanionResolver = new MapResolver(new() { ["arc"] = yuData }) };
            var map = await OpenAllEntriesAsync("archive.tactics.yu", "arc.dll", dll, ctx);
            Assert.Equal(Payload, map["pic.dat"]);
        }

        // 12. Ucom DATA (data01 + data02)
        {
            byte[] d1 = new byte[4 + 0x18];
            "IF"u8.CopyTo(d1);
            BinaryPrimitives.WriteInt16LittleEndian(d1.AsSpan(2), 1);
            "s.bin"u8.CopyTo(d1.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(d1.AsSpan(0x14), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(d1.AsSpan(0x18), (uint)Payload.Length);
            byte[] d2 = new byte[2 + Payload.Length];
            "PF"u8.CopyTo(d2);
            for (int i = 0; i < Payload.Length; i++)
                d2[2 + i] = (byte)(i % 5 != 0 ? Payload[i] ^ 0x45 : Payload[i]);
            var ctx = new OperationContext { CompanionResolver = new MapResolver(new() { ["data01"] = d1, ["data02"] = d2 }) };
            var map = await OpenAllEntriesAsync("archive.ucom.data", "data02", d2, ctx);
            Assert.Equal(Payload, map["s.bin"]);
            var map1 = await OpenAllEntriesAsync("archive.ucom.data", "data01", d1, ctx);
            Assert.Equal(Payload, map1["s.bin"]);
        }

        // 13. DVN
        {
            byte[] name = "img0"u8.ToArray();
            byte[] dvn = new byte[8 + 4 + name.Length + 4 + Payload.Length];
            "DVNB"u8.CopyTo(dvn);
            BinaryPrimitives.WriteUInt32LittleEndian(dvn.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(dvn.AsSpan(8), (uint)name.Length);
            name.CopyTo(dvn, 12);
            BinaryPrimitives.WriteUInt32LittleEndian(dvn.AsSpan(12 + name.Length), (uint)Payload.Length);
            Payload.CopyTo(dvn, 16 + name.Length);
            var map = await OpenAllEntriesAsync("archive.dvn.dvn", "images.dvn", dvn);
            Assert.Equal(Payload, map["img0"]);
            var mappedCtx = new OperationContext
            {
                CompanionResolver = new MapResolver(new() { ["resources/main.json"] = "{\"img0\":{\"path\":\"bg/title.png\"}}"u8.ToArray() })
            };
            var mapped = await OpenAllEntriesAsync("archive.dvn.dvn", "images.dvn", dvn, mappedCtx);
            Assert.Equal(Payload, mapped["bg/title.png"]);
        }

        // 14. FFA BlackPackage (.lst + .dat with .so4 LZSS) & JDat
        {
            byte[] lz = WrapLzssLiterals(Payload);
            byte[] so4 = new byte[8 + lz.Length];
            BinaryPrimitives.WriteInt32LittleEndian(so4.AsSpan(0), lz.Length);
            BinaryPrimitives.WriteInt32LittleEndian(so4.AsSpan(4), Payload.Length);
            lz.CopyTo(so4, 8);
            byte[] lst = new byte[0x16];
            "test.so4"u8.CopyTo(lst);
            BinaryPrimitives.WriteUInt32LittleEndian(lst.AsSpan(14), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(lst.AsSpan(18), (uint)so4.Length);
            var ctx = new OperationContext { CompanionResolver = new MapResolver(new() { ["pkg.dat"] = so4 }) };
            var map = await OpenAllEntriesAsync("archive.ffa.blackpackage", "pkg.lst", lst, ctx);
            Assert.Equal(Payload, map["test.so4"]);

            var bpFmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch5Formats["archive.ffa.blackpackage"]);
            using (var s = new MemoryBinarySource(lst))
                Assert.Equal(DiagnosticCode.MissingCompanion, (await bpFmt.OpenAsync("pkg.lst", s, Default)).Error?.Code);

            byte[] jdat = new byte[4 + Payload.Length + 0x34];
            BinaryPrimitives.WriteUInt32LittleEndian(jdat.AsSpan(0), (uint)(4 + Payload.Length));
            Payload.CopyTo(jdat, 4);
            "j.bin"u8.CopyTo(jdat.AsSpan(4 + Payload.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(jdat.AsSpan(4 + Payload.Length + 0x20), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(jdat.AsSpan(4 + Payload.Length + 0x24), (uint)Payload.Length);
            var jmap = await OpenAllEntriesAsync("archive.ffa.jdat", "j.dat", jdat);
            Assert.Equal(Payload, jmap["j.bin"]);
        }

        // 15. Illusion PP ([PPVER] method 2 raw + method 1 Wave6Schemes + explicit key + missing key)
        {
            static void CryptIdx(Span<byte> buf)
            {
                byte[] k0 = [0xFA, 0x49, 0x7B, 0x1C, 0xF9, 0x4D, 0x83, 0x0A];
                byte[] k1 = [0x3A, 0xE3, 0x87, 0xC2, 0xBD, 0x1E, 0xA6, 0xFE];
                for (int i = 0; i < buf.Length; i++) { int k = i & 7; k0[k] = unchecked((byte)(k0[k] + k1[k])); buf[i] ^= k0[k]; }
            }
            byte[] BuildPp(byte encMethod, byte[] body, bool withVer)
            {
                int baseOff = withVer ? 0x0C : 0;
                int extra = withVer ? 0x14 : 0;
                int stride = 0x10C + extra;
                byte[] pp = new byte[baseOff + 5 + stride + body.Length];
                if (withVer)
                {
                    "[PPVER]\0"u8.CopyTo(pp);
                    BinaryPrimitives.WriteInt32LittleEndian(pp.AsSpan(8), 0x6C);
                    CryptIdx(pp.AsSpan(8, 4));
                }
                pp[baseOff] = encMethod; CryptIdx(pp.AsSpan(baseOff, 1));
                BinaryPrimitives.WriteInt32LittleEndian(pp.AsSpan(baseOff + 1), 1); CryptIdx(pp.AsSpan(baseOff + 1, 4));
                "item.txt"u8.CopyTo(pp.AsSpan(baseOff + 5));
                BinaryPrimitives.WriteUInt32LittleEndian(pp.AsSpan(baseOff + 5 + 0x104), (uint)body.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(pp.AsSpan(baseOff + 5 + 0x108), (uint)(baseOff + 5 + stride));
                CryptIdx(pp.AsSpan(baseOff + 5, stride));
                body.CopyTo(pp, baseOff + 5 + stride);
                return pp;
            }
            var rawMap = await OpenAllEntriesAsync("archive.illusion.pp", "test.pp", BuildPp(2, Payload, true));
            Assert.Equal(Payload, rawMap["item.txt"]);

            // Known School Mate Sweets! (Method 0, byte XOR)
            byte[] smKey = [unchecked((byte)16262), unchecked((byte)47317), unchecked((byte)19124), unchecked((byte)1780),
                            unchecked((byte)28918), unchecked((byte)1930), unchecked((byte)12070), unchecked((byte)13682)];
            byte[] smBody = Payload.Select((b, i) => (byte)(b ^ smKey[i % smKey.Length])).ToArray();
            var smMap = await OpenAllEntriesAsync("archive.illusion.pp", "sm.pp", BuildPp(1, smBody, false));
            Assert.Equal(Payload, smMap["item.txt"]);

            // Explicit key + missing key
            byte[] expBody = Payload.Select((b, i) => (byte)(b ^ 0x5A)).ToArray();
            var expPp = BuildPp(1, expBody, false);
            var ppFmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch5Formats["archive.illusion.pp"]);
            using (var s = new MemoryBinarySource(expPp))
                Assert.Equal(DiagnosticCode.KeyRequired, (await ppFmt.OpenAsync("e.pp", s, Default)).Error?.Code);
            var ppCtx = new OperationContext { Keys = new DictKeyProvider(new() { ["pp_key"] = "0x5A", ["pp_method"] = "0" }) };
            Assert.Equal(Payload, (await OpenAllEntriesAsync("archive.illusion.pp", "e.pp", expPp, ppCtx))["item.txt"]);
        }

        // 16. RPM ARC (guessed keyword + Wave6Schemes keyword)
        {
            byte[] BuildRpm(string kw, int nameLen, int idxOff, bool comp, byte[] body)
            {
                int stride = nameLen + 12;
                int dataOff = idxOff + stride;
                byte[] stored = comp ? WrapLzssLiterals(body) : body;
                byte[] arc = new byte[dataOff + stored.Length];
                BinaryPrimitives.WriteInt32LittleEndian(arc.AsSpan(0), 1);
                if (idxOff == 8) BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(4), comp ? 1u : 0u);
                "rpm.txt"u8.CopyTo(arc.AsSpan(idxOff));
                BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(idxOff + nameLen), (uint)body.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(idxOff + nameLen + 4), (uint)stored.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(idxOff + nameLen + 8), (uint)dataOff);
                for (int i = 0; i < stride; i++) arc[idxOff + i] = unchecked((byte)(arc[idxOff + i] - (byte)kw[i % kw.Length]));
                stored.CopyTo(arc, dataOff);
                return arc;
            }
            var rMap = await OpenAllEntriesAsync("archive.rpm.arc", "test.arc", BuildRpm("TEST", 32, 8, false, Payload));
            Assert.Equal(Payload, rMap["rpm.txt"]);
            var rComp = await OpenAllEntriesAsync("archive.rpm.arc", "comp.arc", BuildRpm("after", 24, 8, true, Payload));
            Assert.Equal(Payload, rComp["rpm.txt"]);
        }

        // 17. TamaSoft EPK (single + cross-volume .e01 + missing companion)
        {
            byte[] eName = "tama/f.txt"u8.ToArray().Select(b => (byte)(b ^ 0xFF)).ToArray();
            int nameOff = 0x48;
            int idxEnd = nameOff + 4 + eName.Length;
            byte[] epk = new byte[idxEnd + Payload.Length];
            "EPK "u8.CopyTo(epk);
            BinaryPrimitives.WriteUInt32LittleEndian(epk.AsSpan(4), (uint)idxEnd);
            BinaryPrimitives.WriteInt32LittleEndian(epk.AsSpan(0x18), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(epk.AsSpan(0x28), (uint)nameOff);
            BinaryPrimitives.WriteInt64LittleEndian(epk.AsSpan(0x30), idxEnd);
            BinaryPrimitives.WriteUInt32LittleEndian(epk.AsSpan(0x38), (uint)Payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(epk.AsSpan(nameOff), eName.Length);
            eName.CopyTo(epk, nameOff + 4);
            Payload.CopyTo(epk, idxEnd);
            var map = await OpenAllEntriesAsync("archive.tamasoft.epk", "a.epk", epk);
            Assert.Equal(Payload, map["tama/f.txt"]);

            // Split across a.epk + a.e01
            byte[] part0 = epk[..(idxEnd + 4)];
            byte[] part1 = epk[(idxEnd + 4)..];
            var epkFmt = Assert.IsAssignableFrom<IArchiveFormat>(Batch5Formats["archive.tamasoft.epk"]);
            using (var s = new MemoryBinarySource(part0))
                Assert.Equal(DiagnosticCode.MissingCompanion, (await epkFmt.OpenAsync("a.epk", s, Default)).Error?.Code);
            var partCtx = new OperationContext { CompanionResolver = new MapResolver(new() { ["a.e01"] = part1 }) };
            var splitMap = await OpenAllEntriesAsync("archive.tamasoft.epk", "a.epk", part0, partCtx, checkNegativeAndCancel: false);
            Assert.Equal(Payload, splitMap["tama/f.txt"]);
        }
    }
}
