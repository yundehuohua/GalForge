using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class ClassicWave6_Batch2Tests
{
    private static readonly OperationContext DefaultCtx = OperationContext.Default;

    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;

    private sealed class MemoryCompanionResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
    {
        private readonly Dictionary<string, byte[]> _map = new(files, StringComparer.OrdinalIgnoreCase);

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            string name = Path.GetFileName(referencePath);
            if (_map.TryGetValue(name, out byte[]? data))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, $"Missing {name}", referencePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>([.. _map.Keys]);
    }

    private static OperationContext WithCompanions(params (string Name, byte[] Data)[] files)
    {
        var dict = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, data) in files) dict[name] = data;
        return DefaultCtx.WithCompanionResolver(new MemoryCompanionResolver(dict));
    }

    private static OperationContext WithKey(string keyName, string value)
    {
        var keys = new DictionaryKeyMaterialProvider();
        keys.Set(keyName, value);
        return new OperationContext { Keys = keys };
    }

    private static async Task<Dictionary<string, byte[]>> OpenAll(IArchiveFormat f, string name, byte[] bytes, OperationContext? ctx = null)
    {
        ctx ??= DefaultCtx;
        using var s = new MemoryBinarySource(bytes);
        var opened = await f.OpenAsync(name, s, ctx);
        Assert.True(opened.IsSuccess, $"{f.FormatId}: {opened.Error?.Message}");
        await using var session = opened.Value;
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await foreach (var entry in session.EnumerateEntriesAsync(ctx))
        {
            var src = await session.OpenEntrySourceAsync(entry.Id, ctx);
            Assert.True(src.IsSuccess, $"{f.FormatId}/{entry.NormalizedPath}: {src.Error?.Message}");
            using var data = src.Value;
            map[entry.NormalizedPath] = await data.ReadAllBytesBoundedAsync(4 * 1024 * 1024);
        }
        return map;
    }

    private static byte[] U16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); return b; }
    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] I32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); return b; }
    private static byte[] I32BE(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); return b; }

    private static byte[] FixedAscii(string text, int length)
    {
        byte[] buf = new byte[length];
        Encoding.ASCII.GetBytes(text).CopyTo(buf, 0);
        return buf;
    }

    private static byte[] EncodeLzssLiterals(byte[] plain)
    {
        var outList = new List<byte>();
        for (int i = 0; i < plain.Length; i += 8)
        {
            outList.Add(0xFF);
            for (int j = 0; j < 8 && i + j < plain.Length; j++)
                outList.Add(plain[i + j]);
        }
        return [.. outList];
    }

    private static byte[] EncodeMsbLzssLiterals(byte[] plain)
    {
        var bytes = new List<byte>();
        int cur = 0, bits = 0;
        void WriteBit(int b)
        {
            cur = (cur << 1) | (b & 1);
            if (++bits == 8) { bytes.Add((byte)cur); cur = 0; bits = 0; }
        }
        foreach (byte v in plain)
        {
            WriteBit(1);
            for (int i = 7; i >= 0; i--) WriteBit((v >> i) & 1);
        }
        if (bits > 0) bytes.Add((byte)(cur << (8 - bits)));
        return [.. bytes];
    }

    private static byte[] EncodeCyberworksDecimal(uint value, int length, bool reversed)
    {
        byte[] buf = new byte[length];
        Array.Fill(buf, (byte)0xFF);
        string text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (reversed)
        {
            for (int i = 0; i < text.Length; i++)
                buf[i] = (byte)((text[text.Length - 1 - i] - '0') ^ 0x7F);
        }
        else
        {
            for (int i = 0; i < text.Length; i++)
                buf[length - text.Length + i] = (byte)((text[i] - '0') ^ 0x7F);
        }
        return buf;
    }

    private static byte[] BuildCyberworksToc(byte[] plainToc, int numLength, bool reversed)
    {
        byte[] packed = EncodeLzssLiterals(plainToc);
        return
        [
            .. EncodeCyberworksDecimal((uint)plainToc.Length, numLength, reversed),
            .. EncodeCyberworksDecimal((uint)packed.Length, numLength, reversed),
            .. packed
        ];
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int total = parts.Sum(p => p.Length);
        byte[] result = new byte[total];
        int pos = 0;
        foreach (byte[] p in parts)
        {
            p.CopyTo(result, pos);
            pos += p.Length;
        }
        return result;
    }

    private static byte RotL8(byte v, int n) => (byte)((v << n) | (v >> (8 - n)));
    private static byte RotR8(byte v, int n) => (byte)((v >> n) | (v << (8 - n)));

    private static void AdsCryptInPlace(byte[] buffer, byte[] key)
    {
        for (long blockPos = 0; blockPos < buffer.Length; blockPos += 1024)
        {
            int blockLen = (int)Math.Min(1024, buffer.Length - blockPos);
            byte[] bn = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(bn, (int)(blockPos / 1024));
            byte[] md5 = MD5.HashData(bn);
            byte[] sha1 = SHA1.HashData(bn);
            byte[] hmacKey = new byte[16];
            for (int i = 0; i < 16; i++) hmacKey[i] = (byte)(md5[i] ^ sha1[i]);
            byte[] hmacHash = HMACSHA512.HashData(hmacKey, key);
            byte[] map = new byte[256];
            for (int i = 0; i < 256; i++) map[i] = (byte)i;
            byte index = 0;
            int h = 0;
            for (int i = 0; i < 256; i++)
            {
                if (h == hmacHash.Length) h = 0;
                byte tmp = map[i];
                index = unchecked((byte)(tmp + hmacHash[h++] + index));
                map[i] = map[index];
                map[index] = tmp;
            }
            int i0 = 0, i1 = 0;
            for (int i = 0; i < 300; i++)
            {
                i0 = (i0 + 1) & 0xFF;
                byte tmp = map[i0];
                i1 = (i1 + tmp) & 0xFF;
                map[i0] = map[i1];
                map[i1] = tmp;
            }
            for (int i = 0; i < blockLen; i++)
            {
                i0 = (i0 + 1) & 0xFF;
                byte tmp = map[i0];
                i1 = (i1 + tmp) & 0xFF;
                map[i0] = map[i1];
                map[i1] = tmp;
                buffer[blockPos + i] ^= map[(map[i0] + tmp) & 0xFF];
            }
        }
    }

    private static byte[] StandardSample(string ext)
    {
        byte[] b = new byte[200];
        switch (ext)
        {
            case ".png": new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(b, 0); break;
            case ".bmp": b[0] = (byte)'B'; b[1] = (byte)'M'; BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(2), 200); break;
            case ".jpg": b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0; break;
            case ".gif": "GIF89a"u8.CopyTo(b); break;
            case ".webp": "RIFF"u8.CopyTo(b); "WEBP"u8.CopyTo(b.AsSpan(8)); break;
            case ".zip": new byte[] { 0x50, 0x4B, 0x03, 0x04 }.CopyTo(b, 0); break;
            case ".mp4": "ftyp"u8.CopyTo(b.AsSpan(4)); "isom"u8.CopyTo(b.AsSpan(8)); break;
            case ".ogg": "OggS"u8.CopyTo(b); break;
            case ".wav": "RIFF"u8.CopyTo(b); "WAVE"u8.CopyTo(b.AsSpan(8)); break;
            case ".mp3": "ID3"u8.CopyTo(b); break;
        }
        return b;
    }

    private static IArchiveFormat[] AllFormats() =>
    [
        new BlackRainbowAdsArchiveFormat(),
        new BlackRainbowCcfArchiveFormat(),
        new BlackRainbowDatArchiveFormat(),
        new BlackRainbowDxPackArchiveFormat(),
        new BlackRainbowGspArchiveFormat(),
        new BlackRainbowImpArchiveFormat(),
        new BlackRainbowSpPakArchiveFormat(),
        new CyberworksAppArchiveFormat(),
        new CyberworksDatArchiveFormat(),
        new CyberworksDat2024ArchiveFormat(),
        new CyberworksOldDatArchiveFormat(),
        new CyberworksOldDat2ArchiveFormat(),
        new CyberworksDataArchiveFormat(),
        new CyberworksP8ArchiveFormat(),
        new DxLibMedArchiveFormat(),
        new EntisTeriosPacArchiveFormat(),
        new EushullyGpcArchiveFormat(),
        new EushullySndArchiveFormat(),
        new EushullySnrArchiveFormat(),
        new Fc01Mrg0ArchiveFormat(),
        new Fc01AgsiPakArchiveFormat(),
        new Fc01ScxaArchiveFormat(),
        new FavoriteAcpxpkArchiveFormat(),
        new FrontWingDatArchiveFormat(),
        new FrontWingFgArchiveFormat()
    ];

    [Fact]
    public void AllFormats_RejectZerosAndStandardMediaFormats()
    {
        byte[] zeros = new byte[200];
        string[] exts = [".png", ".bmp", ".jpg", ".gif", ".webp", ".zip", ".mp4", ".ogg", ".wav", ".mp3"];
        IArchiveFormat[] formats = AllFormats();
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (IArchiveFormat fmt in formats)
        {
            Assert.True(ids.Add(fmt.FormatId), $"Duplicate FormatId: {fmt.FormatId}");
            using (var zs = new MemoryBinarySource(zeros))
            {
                string primaryExt = fmt.KnownExtensions.Count > 0 ? fmt.KnownExtensions[0] : ".bin";
                string sampleName = fmt.FormatId == "archive.cyberworks.data" ? "Data01.dat"
                    : fmt.FormatId.StartsWith("archive.cyberworks.olddat", StringComparison.Ordinal) ? "Arc02.dat"
                    : fmt.FormatId.StartsWith("archive.cyberworks.dat", StringComparison.Ordinal) ? "Arc04.dat"
                    : $"empty{primaryExt}";
                Assert.False(fmt.Probe(sampleName, zs, DefaultCtx.Limits).IsMatch, $"{fmt.FormatId} matched all zeros!");
            }

            foreach (string ext in exts)
            {
                byte[] sample = StandardSample(ext);
                using var ms = new MemoryBinarySource(sample);
                Assert.False(fmt.Probe($"sample{ext}", ms, DefaultCtx.Limits).IsMatch,
                    $"{fmt.FormatId} matched standard format {ext}!");
            }
        }
    }

    [Fact]
    public async Task BlackRainbowAds_DecryptsCrossBlockEntries()
    {
        byte[] key = Encoding.ASCII.GetBytes("synthetic-ads-test-key-0123456789");
        byte[] payload = Enumerable.Range(0, 1200).Select(i => (byte)(i * 7 + 3)).ToArray();
        // header (0x10) + 1 offset (4) = 0x14 = baseOff; entry header (0x24) + payload
        byte[] plain = Concat(
            U32(4), U32(0), I32(1), U32(0x14),
            U32(0),
            FixedAscii("sample.bin", 0x20), U32((uint)payload.Length),
            payload);
        byte[] enc = [.. plain];
        AdsCryptInPlace(enc, key);

        var fmt = new BlackRainbowAdsArchiveFormat();
        var ctx = WithKey("ads_key", Convert.ToHexString(key));
        var files = await OpenAll(fmt, "test.ads", enc, ctx);
        Assert.Equal(payload, files["sample.bin"]);
    }

    [Fact]
    public async Task BlackRainbowCcf_ReadsEntriesWithSniffedExtension()
    {
        byte[] ogg = "OggS-fake-audio-data"u8.ToArray();
        byte[] txt = "hello-ccf"u8.ToArray();
        byte[] arc = Concat("CCf\""u8.ToArray(), I32(2), U32(0), U32((uint)ogg.Length), ogg, txt);
        var fmt = new BlackRainbowCcfArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("voice.pak", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "voice.pak", arc);
        Assert.Equal(ogg, files["voice#0000.ogg"]);
        Assert.Equal(txt, files["voice#0001.bin"]);
    }

    [Fact]
    public async Task BlackRainbowDat_ReadsNamedAndUnnamedBmd()
    {
        byte[] p1 = "hello-dat"u8.ToArray();
        byte[] p2 = "_BMDsample"u8.ToArray();
        byte[] arc = Concat(
            U32(4), U32(0), I32(2), U32(0x18),
            U32(0), U32((uint)(0x24 + p1.Length)),
            FixedAscii("one.txt", 0x24), p1,
            new byte[0x24], p2);
        var fmt = new BlackRainbowDatArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("data.dat", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "data.dat", arc);
        Assert.Equal(p1, files["one.txt"]);
        Assert.Equal(p2, files["01_data#01.bmd"]);
    }

    [Fact]
    public async Task BlackRainbowDxPack_ReadsTreeAndNegatesHse()
    {
        byte[] plainHse = [10, 20, 30, 40];
        byte[] encHse = plainHse.Select(b => unchecked((byte)-b)).ToArray();
        // Root dir @8: dirCount=1, dir entry "sub" -> subOff=52 (0x34), dataOff=100; fileCount=0 @52-4? Wait:
        // dirCount=1 (4 bytes @8..12) + dirEntry(0x28 @12..52) + rootFileCount=0 (4 bytes @52..56)
        // subDir @56: dirCount=0 (4 bytes @56..60) + fileCount=1 (4 bytes @60..64) + fileEntry(0x28 @64..104)
        uint indexLen = 104;
        byte[] arc = Concat(
            "PACK"u8.ToArray(), U32(indexLen),
            I32(1), FixedAscii("sub", 0x20), U32(56), U32(indexLen),
            I32(0),
            I32(0), I32(1), FixedAscii("a.hse", 0x20), U32(0), U32((uint)encHse.Length),
            encHse);
        var fmt = new BlackRainbowDxPackArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("game.pak", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "game.pak", arc);
        Assert.Equal(plainHse, files["sub/a.hse"]);
    }

    [Fact]
    public async Task BlackRainbowGsp_ReadsFlatArchive()
    {
        byte[] payload = "gsp-payload"u8.ToArray();
        uint dataOff = 4 + 0x40;
        byte[] arc = Concat(I32(1), U32(dataOff), U32((uint)payload.Length), FixedAscii("test.bin", 0x38), payload);
        var fmt = new BlackRainbowGspArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("pack.gsp", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "pack.gsp", arc);
        Assert.Equal(payload, files["test.bin"]);
    }

    [Fact]
    public async Task BlackRainbowImp_DecodesXorLzssToBmp()
    {
        byte[] bgra = [0x11, 0x22, 0x33, 0xFF, 0x44, 0x55, 0x66, 0x80]; // 2x1
        byte[] packed = EncodeLzssLiterals(bgra);
        byte[] keyBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, 0xCE032ADBu);
        for (int i = 0; i < packed.Length; i++) packed[i] ^= keyBytes[i & 3];
        byte[] entry = Concat(U32(2), U32(1), U32((uint)packed.Length), U32(1), packed);
        byte[] table = new byte[0x400];
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(4), (uint)entry.Length);
        for (int i = 2; i < 0x100; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 4), (uint)entry.Length);
        byte[] arc = Concat(U32(0x3D66u), table, entry);
        var fmt = new BlackRainbowImpArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("cg.imp", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "cg.imp", arc);
        byte[] bmp = files["cg#000.bmp"];
        Assert.Equal((byte)'B', bmp[0]);
        Assert.Equal((byte)'M', bmp[1]);
        Assert.Equal(bgra, bmp[54..]);
    }

    [Fact]
    public async Task BlackRainbowSpPak_DecryptsScript()
    {
        byte[] plain = "script-content"u8.ToArray();
        byte[] enc = plain.Select(b => (byte)(RotL8(b, 2) ^ 0x07)).ToArray();
        byte[] arc = Concat(U32(0x69695669u), I32(1), U32(0), enc);
        var fmt = new BlackRainbowSpPakArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("sp.pak", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "sp.pak", arc);
        Assert.Equal(plain, files["sp#0000"]);
    }

    [Fact]
    public async Task CyberworksApp_ReadsLzssEntry()
    {
        byte[] payload = "appendix-data"u8.ToArray();
        byte[] packed = EncodeLzssLiterals(payload);
        // entry record: entrySize=0x12 (18), id=7, unpacked, size, relOff=0, type="b0"
        byte[] rec = Concat(I32(18), U32(7), U32((uint)payload.Length), U32((uint)packed.Length), U32(0), "b0"u8.ToArray());
        byte[] toc = BuildCyberworksToc(rec, 8, false);
        byte[] arc = Concat(I32(2), new byte[4], toc, packed); // indexOff = 4 + 2*2 = 8
        var fmt = new CyberworksAppArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("patch.appendix", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "patch.appendix", arc);
        Assert.Equal(payload, files["000007.b0"]);
    }

    [Fact]
    public async Task CyberworksDatAndDat2024_ReadWithCompanionToc()
    {
        byte[] payload = "cyberworks-payload"u8.ToArray();
        byte[] recPlain = Concat(I32(0x17), U32(3), U32(0), U32((uint)payload.Length), U32(0), "b0"u8.ToArray(), new byte[4], [0]);
        byte[] tocPlain = BuildCyberworksToc(recPlain, 8, false);
        var files1 = await OpenAll(new CyberworksDatArchiveFormat(), "Arc04.dat", payload, WithCompanions(("Arc01.dat", tocPlain)));
        Assert.Equal(payload, files1["000003.b0"]);

        byte[] rec2024 = Concat(I32(0x17), U32(4), U32(0), U32(0), U32((uint)payload.Length), "n0"u8.ToArray(), new byte[4], [0]);
        byte[] toc2024 = BuildCyberworksToc(rec2024, 8, true);
        var files2 = await OpenAll(new CyberworksDat2024ArchiveFormat(), "Arc04.dat", payload, WithCompanions(("Arc01.dat", toc2024)));
        Assert.Equal(payload, files2["000004.n0"]);
    }

    [Fact]
    public async Task CyberworksOldDatVariants_ReadWithCompanionToc()
    {
        byte[] payload = "old-cyberworks"u8.ToArray();
        byte[] csv = Encoding.ASCII.GetBytes($"entry0,0,{payload.Length},0,b\n");
        byte[] toc1 = BuildCyberworksToc(csv, 4, false);
        var files1 = await OpenAll(new CyberworksOldDatArchiveFormat(), "Arc02.dat", payload, WithCompanions(("Arc00.dat", toc1)));
        Assert.Equal(payload, files1["entry0.b"]);

        byte[] rec2 = Concat(I32(0x11), U32(5), U32(0), U32((uint)payload.Length), U32(0), [(byte)'b']);
        byte[] toc2 = BuildCyberworksToc(rec2, 4, false);
        var files2 = await OpenAll(new CyberworksOldDat2ArchiveFormat(), "Arc02.dat", payload, WithCompanions(("Arc00.dat", toc2)));
        Assert.Equal(payload, files2["000005.b"]);
    }

    [Fact]
    public async Task CyberworksData_ReadsWithCompanionData00()
    {
        byte[] payload = "data01-content"u8.ToArray();
        // fileCount=2, file0: 0 entries, chunkA=0, chunkB=0; file1: 1 entry (extra=4), chunkA=0, chunkB=0
        byte[] toc = Concat(
            I32(2),
            I32(0), I32(0), I32(0),
            I32(1), U32(0), U32((uint)payload.Length), U32(0), U32(0),
            I32(0), I32(0));
        var files = await OpenAll(new CyberworksDataArchiveFormat(), "Data01.dat", payload, WithCompanions(("Data00.dat", toc)));
        Assert.Equal(payload, files["0000"]);
    }

    [Fact]
    public async Task CyberworksP8_ReadsEntries()
    {
        byte[] payload = "p8-data"u8.ToArray();
        uint off = 4 + 0x1C;
        byte[] arc = Concat(I32(1), FixedAscii("file.txt", 0x10), U32((uint)payload.Length), U32(0), U32(off), payload);
        var fmt = new CyberworksP8ArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("pack.pak", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "pack.pak", arc);
        Assert.Equal(payload, files["file.txt"]);
    }

    [Fact]
    public async Task DxLibMed_ReadsPlainAndEncryptedScript()
    {
        byte[] plain = Concat(I32(8), new byte[12], "abcdefgh"u8.ToArray()); // total len 0x18 = 0x10 + 8
        byte[] key = Encoding.ASCII.GetBytes("KEY1");
        byte[] enc = [.. plain];
        for (int i = 0x10; i < enc.Length; i++)
            enc[i] = unchecked((byte)(enc[i] - key[i % key.Length]));

        ushort entryLen = 0x18;
        uint off = 0x10u + entryLen;
        byte[] arc = Concat(
            "MD\0\0"u8.ToArray(), U16(entryLen), U16(1), new byte[8],
            FixedAscii("s01.bin", 0x10), U32((uint)enc.Length), U32(off),
            enc);
        var fmt = new DxLibMedArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("game_scr.med", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "game_scr.med", arc, WithKey("med_key", "KEY1"));
        Assert.Equal(plain, files["s01.bin"]);
    }

    [Fact]
    public async Task EntisTeriosPac_DecryptsLeadingZeroEntry()
    {
        byte[] pw = Sjis.GetBytes("パブロ・ディエゴ・ホセ・フランチスコ・ド・ポール・ジャン・ネボムチェーノ・クリスバン・ クリスピアノ・ド・ラ・ンチシュ・トリニダット・ルイス・イ・ピカソのシプリアーノ･サンティシマ･トリニダードは三位一体の事だったりする");
        byte[] plain = "terios-secret"u8.ToArray();
        byte[] enc = new byte[1 + plain.Length];
        enc[0] = 0;
        for (int i = 0; i < plain.Length; i++) enc[i + 1] = (byte)(plain[i] ^ (byte)~pw[i % pw.Length]);

        byte[] arc = new byte[0x40000 + enc.Length];
        byte[] name = Enumerable.Repeat((byte)0x20, 0x18).ToArray();
        Encoding.ASCII.GetBytes("test.txt").CopyTo(name, 0);
        name.CopyTo(arc, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(0x18), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(0x1C), (uint)enc.Length);
        Array.Fill(arc, (byte)0x20, 0x20, 0x18);
        enc.CopyTo(arc, 0x40000);

        var fmt = new EntisTeriosPacArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("data.pac", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "data.pac", arc);
        Assert.Equal(plain, files["test.txt"]);
    }

    [Fact]
    public async Task EushullyHArchives_ReadGpcSndSnr()
    {
        byte[] BuildIdx(string entryName, uint offset)
        {
            byte[] nameBytes = Encoding.ASCII.GetBytes(entryName).Select(b => (byte)(b ^ 0xFF)).ToArray();
            return Concat([(byte)nameBytes.Length], nameBytes, U32(offset));
        }

        byte[] gpcData = "gpc-bytes"u8.ToArray();
        var gpc = await OpenAll(new EushullyGpcArchiveFormat(), "DATA.GPC", gpcData, WithCompanions(("DATA.GPH", BuildIdx("img01", 0))));
        Assert.Equal(gpcData, gpc["img01.gpcf"]);

        byte[] fmtChunk = Concat(U16(1), U16(1), U32(22050), U32(44100), U16(2), U16(16));
        byte[] pcm = [1, 0, 2, 0, 3, 0, 4, 0];
        byte[] sndData = Concat([0], fmtChunk, U32((uint)pcm.Length), pcm);
        var snd = await OpenAll(new EushullySndArchiveFormat(), "SE.SND", sndData, WithCompanions(("SE.SNH", BuildIdx("se01", 0))));
        byte[] wav = snd["se01.wav"];
        Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
        Assert.Equal("WAVE"u8.ToArray(), wav[8..12]);
        Assert.Equal(pcm, wav[0x2C..]);

        byte[] snrData = "snr-script"u8.ToArray();
        var snr = await OpenAll(new EushullySnrArchiveFormat(), "SC.SNR", snrData, WithCompanions(("SC.SNH", BuildIdx("s01.bin", 0))));
        Assert.Equal(snrData, snr["s01.bin"]);
    }

    [Fact]
    public async Task Fc01Mrg0AndScxa_ReadEntries()
    {
        byte[] p1 = "mrg0-hello"u8.ToArray();
        byte[] mrg0 = Concat("mrg0"u8.ToArray(), I32(1), U32(0x5C), U32(0), FixedAscii("a.bin", 0x40), U32((uint)p1.Length), new byte[8], p1);
        var fm = new Fc01Mrg0ArchiveFormat();
        using (var s = new MemoryBinarySource(mrg0)) Assert.True(fm.Probe("arc.mrg", s, DefaultCtx.Limits).IsMatch);
        var mrgFiles = await OpenAll(fm, "arc.mrg", mrg0);
        Assert.Equal(p1, mrgFiles["a.bin"]);

        byte[] p2 = "scxa-hello"u8.ToArray();
        byte[] nameEntry = Concat(U32(0), U32((uint)p2.Length), "hello.scx\0"u8.ToArray());
        uint dataStart = (uint)(16 + nameEntry.Length);
        byte[] scxa = Concat("SCXA"u8.ToArray(), U32(dataStart), I32(1), U32(0), nameEntry, p2);
        var fs = new Fc01ScxaArchiveFormat();
        using (var s = new MemoryBinarySource(scxa)) Assert.True(fs.Probe("arc.scx", s, DefaultCtx.Limits).IsMatch);
        var scxaFiles = await OpenAll(fs, "arc.scx", scxa);
        Assert.Equal(p2, scxaFiles["hello.scx"]);
    }

    [Fact]
    public async Task Fc01AgsiPak_ReadsPlainAndDesEncryptedEntries()
    {
        byte[] plainMsb = "agsi-msb-lz"u8.ToArray();
        byte[] packedMsb = EncodeMsbLzssLiterals(plainMsb);
        byte[] plainDes = "agsi-des-secret!"u8.ToArray(); // 16 bytes
        byte[] desKey = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
        // Store 16 bytes payload + 4 bytes headerSize(16) + 4 bytes padding = 24 bytes (multiple of 8)
        byte[] desPlain = Concat(plainDes, new byte[4], I32(plainDes.Length));
        byte[] desCipher = new byte[desPlain.Length];
        using (var des = DES.Create())
        {
            des.Mode = CipherMode.ECB;
            des.Padding = PaddingMode.None;
            des.Key = desKey;
            using var enc = des.CreateEncryptor();
            enc.TransformBlock(desPlain, 0, desPlain.Length, desCipher, 0);
        }

        int recordSize = 0x20;
        byte[] rec1 = Concat(U32((uint)plainMsb.Length), U32((uint)packedMsb.Length), I32(2), U32(0), FixedAscii("m.bin", 0x10));
        byte[] rec2 = Concat(U32((uint)plainDes.Length), U32((uint)desCipher.Length), I32(3), U32((uint)packedMsb.Length), FixedAscii("d.bin", 0x10));
        byte[] arc = Concat("PACK"u8.ToArray(), I32(2), I32(recordSize), rec1, rec2, packedMsb, desCipher);

        var fmt = new Fc01AgsiPakArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("data.pak", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "data.pak", arc, WithKey("agsi_key", Convert.ToHexString(desKey)));
        Assert.Equal(plainMsb, files["m.bin"]);
        Assert.Equal(plainDes, files["d.bin"]);
    }

    [Fact]
    public async Task FavoriteAcpxpk_ReadsRawAndLzwEntries()
    {
        byte[] raw = "acpx-raw"u8.ToArray();
        // LZW stream for "ABAB" (9-bit MSB): 'A', 'B', 0x103 ("AB"), 0x100 (EOF)
        var bytes = new List<byte>();
        int cur = 0, bits = 0;
        void Write9(int v)
        {
            for (int i = 8; i >= 0; i--)
            {
                cur = (cur << 1) | ((v >> i) & 1);
                if (++bits == 8) { bytes.Add((byte)cur); cur = 0; bits = 0; }
            }
        }
        Write9('A');
        Write9('B');
        Write9(0x103);
        Write9(0x100);
        if (bits > 0) bytes.Add((byte)(cur << (8 - bits)));
        byte[] lzwEntry = Concat("acp\0"u8.ToArray(), I32BE(4), [.. bytes]);

        uint off0 = 12 + 0x50;
        uint off1 = off0 + (uint)raw.Length;
        byte[] arc = Concat(
            "ACPXPK01"u8.ToArray(), I32(2),
            FixedAscii("r.bin", 0x20), U32(off0), U32((uint)raw.Length),
            FixedAscii("z.bin", 0x20), U32(off1), U32((uint)lzwEntry.Length),
            raw, lzwEntry);
        var fmt = new FavoriteAcpxpkArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("data.bin", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "data.bin", arc);
        Assert.Equal(raw, files["r.bin"]);
        Assert.Equal("ABAB"u8.ToArray(), files["z.bin"]);
    }

    [Fact]
    public async Task FrontWingDat_ReadsPlainAndEncryptedArchive()
    {
        byte[] plain = "frontwing-test-payload!"u8.ToArray();
        byte[] idxPlain = Concat(FixedAscii("a.txt", 0x40), U32(0), U32(0), U32((uint)plain.Length), U32(0));
        byte[] arcPlain = Concat(plain, idxPlain, I32(1));
        var fmt = new FrontWingDatArchiveFormat();
        using (var s = new MemoryBinarySource(arcPlain)) Assert.True(fmt.Probe("data.dat", s, DefaultCtx.Limits).IsMatch);
        var pFiles = await OpenAll(fmt, "data.dat", arcPlain);
        Assert.Equal(plain, pFiles["a.txt"]);

        byte[] keyTable = [0xFF, 0xFF, 0xFF, 0x01, 0x9C, 0xAA, 0xA5, 0x00, 0x30, 0xFF, 0x77, 0x00, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] dataEnc = [.. plain];
        for (int i = 2; i < dataEnc.Length; i += 6) dataEnc[i] = (byte)(((dataEnc[i] & 0xF0) >> 4) | ((dataEnc[i] & 0x0F) << 4));
        for (int i = 0; i < dataEnc.Length; i += 3) dataEnc[i] ^= keyTable[i / 5 % 5 + i % 6];
        for (int i = 1; i < dataEnc.Length; i += 4) dataEnc[i] = unchecked((byte)-dataEnc[i]);

        byte[] idxEnc = [.. idxPlain];
        for (int i = 0; i < idxEnc.Length; i++) idxEnc[i] = (byte)(((idxEnc[i] & 0xF0) >> 4) | ((idxEnc[i] & 0x0F) << 4));
        byte[] arcEnc = Concat(dataEnc, idxEnc, I32(1));
        using (var s = new MemoryBinarySource(arcEnc)) Assert.True(fmt.Probe("enc.dat", s, DefaultCtx.Limits).IsMatch);
        var eFiles = await OpenAll(fmt, "enc.dat", arcEnc);
        Assert.Equal(plain, eFiles["a.txt"]);
    }

    [Fact]
    public async Task FrontWingFg_ReadsLayerBmpAndMetadata()
    {
        byte[] bmp = StandardSample(".bmp");
        byte[] rec = new byte[0x1AC];
        BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(0), 1);
        BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(8), 10);
        BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(0x0C), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x18), 100);
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x1C), 200);
        Encoding.ASCII.GetBytes("dir\\layer0.bmp").CopyTo(rec, 0x20);
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x124), 0x1AC);
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x128), (uint)bmp.Length);
        byte[] arc = Concat("FWGI"u8.ToArray(), rec, bmp);
        var fmt = new FrontWingFgArchiveFormat();
        using (var s = new MemoryBinarySource(arc)) Assert.True(fmt.Probe("chara.fg", s, DefaultCtx.Limits).IsMatch);
        var files = await OpenAll(fmt, "chara.fg", arc);
        Assert.Equal(bmp, files["layer0.bmp"]);
    }
}
