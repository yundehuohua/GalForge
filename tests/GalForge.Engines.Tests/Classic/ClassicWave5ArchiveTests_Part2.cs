using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace GalForge.Engines.Tests.Classic;

public sealed class ClassicWave5ArchiveTests_Part2
{
    private static async Task<Dictionary<string, byte[]>> OpenAll(IArchiveFormat f, string name, byte[] bytes, OperationContext? ctx = null)
    {
        ctx ??= Default;
        using var s = new MemoryBinarySource(bytes);
        Assert.True(f.Probe(name, s, ctx.Limits).IsMatch, $"{f.FormatId} failed Probe on {name}");
        var opened = await f.OpenAsync(name, s, ctx);
        Assert.True(opened.IsSuccess, $"{f.FormatId}: {opened.Error?.Message}");
        await using var session = opened.Value;
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await foreach (var entry in session.EnumerateEntriesAsync(ctx))
        {
            var src = await session.OpenEntrySourceAsync(entry.Id, ctx);
            Assert.True(src.IsSuccess, $"{f.FormatId}/{entry.NormalizedPath}: {src.Error?.Message}");
            using var data = src.Value;
            map[entry.NormalizedPath] = await data.ReadAllBytesBoundedAsync(1024 * 1024);
        }
        return map;
    }

    private sealed class MapCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context) =>
            files.TryGetValue(relativePath, out var data)
                ? ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)))
                : ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, "Not found."));
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePath, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>([.. files.Keys]);
    }

    private static byte[] FixedAscii(string text, int length) { var b = new byte[length]; Encoding.ASCII.GetBytes(text).CopyTo(b, 0); return b; }
    private static byte[] U16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); return b; }
    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] U32BE(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
    private static byte[] RawDeflate(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, true)) ds.Write(plain);
        return ms.ToArray();
    }
    private static byte[] LzssLiterals(byte[] plain)
    {
        var list = new List<byte>();
        for (int i = 0; i < plain.Length; i += 8)
        {
            list.Add(0xFF);
            for (int j = 0; j < 8 && i + j < plain.Length; j++) list.Add(plain[i + j]);
        }
        return [.. list];
    }
    private static byte[] ShsLiterals(byte[] plain)
    {
        var list = new List<byte>();
        for (int i = 0; i < plain.Length; i += 28)
        {
            int n = Math.Min(28, plain.Length - i);
            list.Add((byte)(n - 1));
            for (int j = 0; j < n; j++) list.Add(plain[i + j]);
        }
        return [.. list];
    }
    private static byte[] RiddleCmpLiterals(byte[] plain)
    {
        var bytes = new List<byte>(); int cur = 0, bits = 0;
        void Write(int v, int count) { for (int i = count - 1; i >= 0; i--) { cur = (cur << 1) | ((v >> i) & 1); if (++bits == 8) { bytes.Add((byte)cur); cur = 0; bits = 0; } } }
        foreach (byte b in plain) { Write(1, 1); Write(b, 8); }
        if (bits > 0) bytes.Add((byte)(cur << (8 - bits)));
        return [.. bytes];
    }
    private static byte[] PackIgaInt(uint val)
    {
        var list = new List<byte>();
        uint x = (val << 1) | 1;
        // Single-byte fast path for < 128, multi-byte MSB-first otherwise
        if (val < 128) return [(byte)x];
        var chunks = new List<byte> { (byte)((val & 0x7F) << 1 | 1) };
        val >>= 7;
        while (val > 0) { chunks.Add((byte)((val & 0x7F) << 1)); val >>= 7; }
        chunks.Reverse();
        list.AddRange(chunks);
        return [.. list];
    }

    [Fact]
    public async Task Silkys_SoftPal_Interheart_Palette_Nitro_Magi()
    {
        byte[] payload = "wave5-part2-data"u8.ToArray();

        // 21. AI6WIN
        byte[] aiName = Encoding.ASCII.GetBytes("a.bin");
        byte[] aiRec = new byte[0x110];
        byte ak = (byte)(aiName.Length + 1);
        for (int i = 0; i < aiName.Length; i++) aiRec[i] = unchecked((byte)(aiName[i] + ak--));
        BinaryPrimitives.WriteUInt32BigEndian(aiRec.AsSpan(0x104), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32BigEndian(aiRec.AsSpan(0x108), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32BigEndian(aiRec.AsSpan(0x10C), 4 + 0x110);
        Assert.Equal(payload, (await OpenAll(new SilkysAi6WinArchiveFormat(), "ai.arc", [..I(1), ..aiRec, ..payload]))["a.bin"]);

        // 22. AWF
        byte[] awfRec = new byte[0x34];
        Encoding.ASCII.GetBytes("s.wav").CopyTo(awfRec, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(awfRec.AsSpan(0x20), 4 + 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(awfRec.AsSpan(0x24), (uint)payload.Length);
        byte[] awfWav = (await OpenAll(new SilkysAwfArchiveFormat(), "se.awf", [..I(1), ..awfRec, ..payload]))["s.wav"];
        Assert.Equal(payload, awfWav[44..]);

        // 23. SoftPal PAC v1
        byte[] sp1Hdr = new byte[0x3FE];
        BinaryPrimitives.WriteInt32LittleEndian(sp1Hdr, 1);
        byte[] sp1Rec = [..FixedAscii("p.bin", 0x20), ..I(payload.Length), ..I(0x3FE + 0x28)];
        Assert.Equal(payload, (await OpenAll(new SoftPalPacV1ArchiveFormat(), "v1.pac", [..sp1Hdr, ..sp1Rec, ..payload]))["p.bin"]);

        // 24. Interheart FPK 2.00
        byte[] fpk2Hdr = [.."FPK 2.00"u8, ..new byte[0x14], ..I(1)];
        byte[] fpk2Rec = [..I(0x40), ..I(payload.Length), ..FixedAscii("f.bin", 0x18)];
        Assert.Equal(payload, (await OpenAll(new InterheartFpk2ArchiveFormat(), "t.fpk", [..fpk2Hdr, ..fpk2Rec, ..payload]))["f.bin"]);

        // 25. Palette FilePack
        byte[] fpName = new byte[0x20];
        Encoding.ASCII.GetBytes("pal.bin").CopyTo(fpName, 0);
        for (int i = 0; i < fpName.Length; i++) fpName[i] ^= 0xFF;
        byte[] fpArc = [.."FilePack"u8, ..I(1), ..fpName, ..I(payload.Length), ..I(12 + 0x28), ..payload];
        Assert.Equal(payload, (await OpenAll(new PaletteFilePackArchiveFormat(), "p.pak", fpArc))["pal.bin"]);

        // 26. Nitro+ NPP
        byte[] nppRec = new byte[0x90];
        BinaryPrimitives.WriteInt32LittleEndian(nppRec.AsSpan(0), 8 + 0x90);
        BinaryPrimitives.WriteInt32LittleEndian(nppRec.AsSpan(4), payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(nppRec.AsSpan(8), payload.Length);
        Encoding.ASCII.GetBytes("sub").CopyTo(nppRec, 0x10);
        Encoding.ASCII.GetBytes("n.txt").CopyTo(nppRec, 0x50);
        Assert.Equal(payload, (await OpenAll(new NitroPlusNppArchiveFormat(), "n.npp", [.."nitP"u8, ..I(1), ..nppRec, ..payload]))["sub/n.txt"]);

        // 27. MAGI PAK v4
        byte[] dirName = "d"u8.ToArray(), fileName = "m.bin"u8.ToArray();
        byte[] magiIdx = [..I(dirName.Length), ..dirName, ..I(1), ..new byte[20], ..I(fileName.Length), ..fileName, ..I(0), ..I(0), ..I(payload.Length), ..I(0), ..I(0), ..I(0)];
        byte[] magiZ = Z(magiIdx);
        byte[] magiHdr = new byte[0x118];
        BinaryPrimitives.WriteInt32LittleEndian(magiHdr.AsSpan(0), 4);
        BinaryPrimitives.WriteInt32LittleEndian(magiHdr.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(magiHdr.AsSpan(0xC), magiZ.Length);
        Assert.Equal(payload, (await OpenAll(new MagiPakArchiveFormat(), "m.pak", [..magiHdr, ..magiZ, ..payload]))["d/m.bin"]);
    }

    [Fact]
    public async Task NSystem_Noesis_Astronauts_NekoWorks_LightVn_Suika()
    {
        byte[] payload = "engine-payload-ok"u8.ToArray();

        // 28. FJSYS (with encrypted .msd via fjsys_password)
        byte[] fjName = [.."s.msd"u8, 0];
        byte[] fjPlain = "MSCENARIO FILE  hello"u8.ToArray();
        byte[] fjEnc = (byte[])fjPlain.Clone();
        string hex = Convert.ToHexStringLower(MD5.HashData(Encoding.ASCII.GetBytes("pw0")));
        for (int i = 0; i < fjEnc.Length; i++) fjEnc[i] ^= (byte)hex[i];
        byte[] fjHdr = new byte[0x54];
        "FJSYS"u8.CopyTo(fjHdr);
        BinaryPrimitives.WriteInt32LittleEndian(fjHdr.AsSpan(0xC), fjName.Length);
        BinaryPrimitives.WriteInt32LittleEndian(fjHdr.AsSpan(0x10), 1);
        byte[] fjEnt = [..I(0), ..I(fjEnc.Length), ..L(0x54 + 0x10 + fjName.Length)];
        var fjFiles = await OpenAll(new NSystemFjsysArchiveFormat(), "f.fjsys", [..fjHdr, ..fjEnt, ..fjName, ..fjEnc], With("fjsys_password", "pw"));
        Assert.Equal(fjPlain, fjFiles["s.msd"]);

        // 29. Noesis IGA0
        byte[] igaName = "a.s"u8.ToArray();
        byte[] igaIdx = [..PackIgaInt(0), ..PackIgaInt(0), ..PackIgaInt((uint)payload.Length)];
        byte[] igaEncNames = igaName.SelectMany(b => PackIgaInt(b)).ToArray();
        byte[] igaEncPayload = payload.Select((b, i) => unchecked((byte)(b ^ ((i + 2) ^ 0xFF)))).ToArray();
        byte[] iga = [.."IGA0"u8, ..new byte[12], ..PackIgaInt((uint)igaIdx.Length), ..igaIdx, ..PackIgaInt((uint)igaEncNames.Length), ..igaEncNames, ..igaEncPayload];
        Assert.Equal(payload, (await OpenAll(new NoesisIgaArchiveFormat(), "a.iga", iga))["a.s"]);

        // 30. Astronauts GXP
        byte[] gxpKey = [0x40, 0x21, 0x28, 0x38, 0xA6, 0x6E, 0x43, 0xA5, 0x40, 0x21, 0x28, 0x38, 0xA6, 0x43, 0xA5, 0x64, 0x3E, 0x65, 0x24, 0x20, 0x46, 0x6E, 0x74];
        byte[] GxpXor(byte[] d) => d.Select((b, i) => unchecked((byte)(b ^ (i ^ gxpKey[i % gxpKey.Length])))).ToArray();
        byte[] gxpName = Encoding.Unicode.GetBytes("g.txt");
        byte[] gxpEnt = new byte[0x20 + gxpName.Length];
        BinaryPrimitives.WriteInt32LittleEndian(gxpEnt.AsSpan(0), gxpEnt.Length);
        BinaryPrimitives.WriteInt32LittleEndian(gxpEnt.AsSpan(4), payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(gxpEnt.AsSpan(0xC), 5);
        BinaryPrimitives.WriteInt64LittleEndian(gxpEnt.AsSpan(0x18), 0);
        gxpName.CopyTo(gxpEnt, 0x20);
        byte[] gxpHdr = new byte[0x30];
        "GXP\0"u8.CopyTo(gxpHdr);
        BinaryPrimitives.WriteInt32LittleEndian(gxpHdr.AsSpan(0x18), 1);
        BinaryPrimitives.WriteInt64LittleEndian(gxpHdr.AsSpan(0x28), 0x30 + gxpEnt.Length);
        Assert.Equal(payload, (await OpenAll(new AstronautsGxpArchiveFormat(), "t.gxp", [..gxpHdr, ..GxpXor(gxpEnt), ..GxpXor(payload)]))["g.txt"]);

        // 31. NEKO WORKs EXFS
        byte[] exPath = "ex/a.bin"u8.ToArray();
        byte[] exHdr = new byte[0x50];
        "EXFS"u8.CopyTo(exHdr);
        BinaryPrimitives.WriteUInt32LittleEndian(exHdr.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(exHdr.AsSpan(0xC), 1);
        BinaryPrimitives.WriteInt64LittleEndian(exHdr.AsSpan(0x10), 0x50);
        BinaryPrimitives.WriteInt64LittleEndian(exHdr.AsSpan(0x18), 0x20);
        BinaryPrimitives.WriteInt64LittleEndian(exHdr.AsSpan(0x20), exPath.Length);
        BinaryPrimitives.WriteInt64LittleEndian(exHdr.AsSpan(0x28), 0x50 + 0x20 + exPath.Length);
        byte[] exEnt = [..L(0), ..L(exPath.Length), ..L(0), ..L(payload.Length)];
        Assert.Equal(payload, (await OpenAll(new NekoWorksExfsArchiveFormat(), "e.pack", [..exHdr, ..exEnt, ..exPath, ..payload]))["ex/a.bin"]);

        // 32. LightVN MCDAT (via CompanionResolver)
        byte[] lvnKey = "d6c5fKI3GgBWpZF3Tz6ia3kF0"u8.ToArray();
        byte[] LvnEnc(byte[] d, int len)
        {
            byte[] r = (byte[])d.Clone();
            int n = len < 0 ? r.Length : Math.Min(r.Length, len);
            for (int i = 0; i < n; i++) r[i] ^= lvnKey[i % lvnKey.Length];
            for (int i = 1; i < n; i++) r[r.Length - i] ^= lvnKey[i % lvnKey.Length];
            return r;
        }
        byte[] mcJson = "{\"a.txt\":\"sub/a.dat\"}"u8.ToArray();
        byte[] mcArc = LvnEnc(mcJson, -1);
        var mcResolver = new MapCompanionResolver(new() { ["sub/a.dat"] = LvnEnc(payload, 100) });
        Assert.Equal(payload, (await OpenAll(new LightVnMcdatArchiveFormat(), "idx.mcdat", mcArc, new() { CompanionResolver = mcResolver }))["a.txt"]);

        // 33. LightVN VNDAT (ZIP ahead of ZipGameArchiveFormat)
        byte[] vnZip;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            using (var es = zip.CreateEntry("v.txt").Open())
                es.Write(LvnEnc(payload, 100));
            vnZip = ms.ToArray();
        }
        var reg = new List<IArchiveFormat>();
        ClassicEngineRegistration.Register(reg.Add, _ => { }, _ => { });
        using (var vs = new MemoryBinarySource(vnZip))
            Assert.Equal("archive.lightvn.vndat", reg.First(f => f.Probe("pack.vndat", vs, Default.Limits).IsMatch).FormatId);
        Assert.Equal(payload, (await OpenAll(new LightVnVndatArchiveFormat(), "pack.vndat", vnZip))["v.txt"]);

        // 34. Suika ARC (unencrypted + encrypted KnownKeys[0])
        byte[] suPlain = [..L(1), ..FixedAscii("s.txt", 0x100), ..L(payload.Length), ..L(0x118), ..payload];
        Assert.Equal(payload, (await OpenAll(new SuikaArcArchiveFormat(), "u.arc", suPlain))["s.txt"]);
        ulong sKey = 0xABADCAFEDEADBEEFu;
        ulong seed = sKey;
        byte NextS() { byte ret = (byte)seed; seed = (((sKey & 0xFF00u) * seed + (sKey & 0xFFu)) % sKey) ^ 0xFCBFAFF8F2F4F3F0u; return ret; }
        byte[] suEncName = FixedAscii("e.txt", 0x100).Select(b => (byte)(b ^ NextS())).ToArray();
        seed = sKey;
        byte[] suEncData = payload.Select(b => (byte)(b ^ NextS())).ToArray();
        byte[] suEnc = [..L(1), ..suEncName, ..L(suEncData.Length), ..L(0x118), ..suEncData];
        Assert.Equal(payload, (await OpenAll(new SuikaArcArchiveFormat(), "e.arc", suEnc))["e.txt"]);
    }

    [Fact]
    public async Task Moonstone_NekoNovel_MangaGamer_FrontWing_Key_Bishop_ActiveSoft_Lilim_Riddle_Rits_Ddp_Hxp_Debonosu_Gpk2_Pkg()
    {
        byte[] payload = "multi-format-test!"u8.ToArray();

        // 35. MOONSTONE DATA$TOP
        byte[] msHdr = new byte[0x40]; "DATA$TOP"u8.CopyTo(msHdr); BinaryPrimitives.WriteInt32LittleEndian(msHdr.AsSpan(0x38), 2);
        byte[] msRec = [..FixedAscii("m.txt", 0x30), ..I(0), ..I(0), ..I(payload.Length), ..I(0)];
        Assert.Equal(payload, (await OpenAll(new MoonstonePakArchiveFormat(), "m.pak", [..msHdr, ..msRec, ..payload]))["m.txt"]);

        // 36. NekoNovel NKPACK
        byte[] nkHdr = [0x0F, 0, 0, 0, .."NKNOEVL PACKAGE"u8];
        byte[] nkZ = Z(payload);
        byte[] nkIdx = [..I(0), ..I(1), ..I(5), .."a.txt"u8, ..U32(~(uint)nkHdr.Length), ..I(payload.Length), ..U32(~(uint)nkZ.Length)];
        byte[] nkArc = [..nkHdr, ..nkZ, ..nkIdx, ..U32(~(uint)(nkHdr.Length + nkZ.Length))];
        Assert.Equal(payload, (await OpenAll(new NekoNovelNkpackArchiveFormat(), "n.nkpack", nkArc))["a.txt"]);

        // 37. MangaGamer SHA_
        byte[] shaRec = new byte[0x50]; shaRec[0] = 5; "a.bin"u8.CopyTo(shaRec.AsSpan(1));
        BinaryPrimitives.WriteInt32LittleEndian(shaRec.AsSpan(0x40), 0xC + 0x50);
        BinaryPrimitives.WriteInt32LittleEndian(shaRec.AsSpan(0x44), payload.Length);
        Assert.Equal(payload, (await OpenAll(new MangaGamerShaArchiveFormat(), "s.pac", [.."SHA_"u8, ..I(0), ..I(1), ..shaRec, ..payload]))["a.bin"]);

        // 38. MangaGamer MGPK v1 + LZF literal .txt
        byte[] lzf = [(byte)(payload.Length - 1), ..payload];
        byte[] mkKey = "KEY1"u8.ToArray(), mkRoll = (byte[])mkKey.Clone();
        byte[] mkEnc = (byte[])lzf.Clone();
        for (int i = 0; i < mkEnc.Length; i++) { mkEnc[i] ^= mkRoll[i % mkRoll.Length]; mkRoll[i % mkRoll.Length] = unchecked((byte)(mkRoll[i % mkRoll.Length] + 27)); }
        byte[] mgRec = new byte[0x30]; mgRec[0] = 5; "a.txt"u8.CopyTo(mgRec.AsSpan(1));
        BinaryPrimitives.WriteInt32LittleEndian(mgRec.AsSpan(0x20), 0xC + 0x30);
        BinaryPrimitives.WriteInt32LittleEndian(mgRec.AsSpan(0x24), mkEnc.Length);
        Assert.Equal(payload, (await OpenAll(new MangaGamerMgpkArchiveFormat(), "g.pac", [.."MGPK"u8, ..I(1), ..I(1), ..mgRec, ..mkEnc], With("mgpk_key", "KEY1")))["a.txt"]);

        // 39. FrontWing VAV v200 (comp=0 -> XOR 0x55)
        byte[] vavRec = [..FixedAscii("v.bin", 0x20), ..I(payload.Length), ..I(payload.Length), ..I(16 + 0x38), ..I(0), ..I(0), ..I(0)];
        byte[] vav = [.."vav\0"u8, ..I(200), ..I(1), ..I(16), ..vavRec, ..payload.Select(b => (byte)(b ^ 0x55))];
        Assert.Equal(payload, (await OpenAll(new FrontWingVavArchiveFormat(), "v.pak", vav))["v.bin"]);

        // 40. FrontWing FLT
        byte[] fltHdr = new byte[0x100]; "LIB_PACKDATA0000"u8.CopyTo(fltHdr); BinaryPrimitives.WriteInt32LittleEndian(fltHdr.AsSpan(0x14), 1);
        byte[] fltZ = Z(payload);
        byte[] fltRec = new byte[0x100];
        Encoding.Unicode.GetBytes("f.bin").CopyTo(fltRec, 0);
        fltRec[0xEA] = 1; // zlib
        BinaryPrimitives.WriteUInt32LittleEndian(fltRec.AsSpan(0xF0), (uint)fltZ.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(fltRec.AsSpan(0xF4), (uint)payload.Length);
        BinaryPrimitives.WriteInt64LittleEndian(fltRec.AsSpan(0xF8), 0x200);
        Assert.Equal(payload, (await OpenAll(new FrontWingFltArchiveFormat(), "f.flt", [..fltHdr, ..fltRec, ..fltZ]))["f.bin"]);

        // 41. FrontWing TLP_DAT
        byte[] EncTlp(byte[] d, int len)
        {
            byte[] r = (byte[])d.Clone(); byte k = 0xCB;
            for (int i = 0; i < len; i++) { r[i] = (byte)(((r[i] << 1) | (r[i] >> 7)) ^ k); k = 1; }
            return r;
        }
        byte[] tlpZ = Z(payload);
        byte[] tlpEncZ = EncTlp(tlpZ, 4);
        byte[] tlpIdx = new byte[0x220];
        Encoding.ASCII.GetBytes("data/ajfkur3h45n56d7u78a7nh9u7iI8ny0fau6i4al27we4hfuelnrg").CopyTo(tlpIdx, 0);
        Encoding.ASCII.GetBytes("t.bin").CopyTo(tlpIdx, 0x110);
        BinaryPrimitives.WriteUInt32LittleEndian(tlpIdx.AsSpan(0x110 + 0x104), 0x240);
        BinaryPrimitives.WriteUInt32LittleEndian(tlpIdx.AsSpan(0x110 + 0x108), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(tlpIdx.AsSpan(0x110 + 0x10C), (uint)tlpEncZ.Length);
        byte[] tlpHdr = new byte[0x20]; "TLP_DAT"u8.CopyTo(tlpHdr);
        BinaryPrimitives.WriteInt32LittleEndian(tlpHdr.AsSpan(0x10), 2);
        tlpHdr[0x19] = 8; // prefixLen = 8 >> 1 = 4
        Assert.Equal(payload, (await OpenAll(new FrontWingTlpArchiveFormat(), "t.dat", [..tlpHdr, ..EncTlp(tlpIdx, tlpIdx.Length), ..tlpEncZ]))["t.bin"]);

        // 42. Key PAK (flags=2 with UTF-8 names)
        byte[] kpNames = [.."k.bin"u8, 0];
        byte[] kpHdr = new byte[0x40];
        BinaryPrimitives.WriteUInt32LittleEndian(kpHdr.AsSpan(0), 0x40);
        BinaryPrimitives.WriteInt32LittleEndian(kpHdr.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(kpHdr.AsSpan(0xC), 0x10);
        kpHdr[0x21] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(kpHdr.AsSpan(0x24), 0x30); // namesOff
        BinaryPrimitives.WriteUInt32LittleEndian(kpHdr.AsSpan(0x28), 4); // dataOff / 0x10
        BinaryPrimitives.WriteUInt32LittleEndian(kpHdr.AsSpan(0x2C), (uint)payload.Length);
        kpNames.CopyTo(kpHdr, 0x30);
        Assert.Equal(payload, (await OpenAll(new KeyPakArchiveFormat(), "k.pak", [..kpHdr, ..payload]))["k.bin"]);

        // 43. Bishop BSA v2 (with >dir / <)
        byte[] bsaNames = [..">sub"u8, 0, .."b.bin"u8, 0, .."<"u8, 0];
        byte[] bsaIdx = [..I(0), ..I(0), ..I(0), ..I(5), ..I(0x10), ..I(payload.Length), ..I(11), ..I(0), ..I(0)];
        byte[] bsa = [.."BSArc\0\0\0"u8, ..U16(2), ..U16(3), ..I(0x10 + payload.Length), ..payload, ..bsaIdx, ..bsaNames];
        Assert.Equal(payload, (await OpenAll(new BishopBsaArchiveFormat(), "b.bsa", bsa))["sub/b.bin"]);

        // 44. Bishop BSC
        byte[] bsgFrame = new byte[0x44]; "BSS-Graphics\0"u8.CopyTo(bsgFrame); BinaryPrimitives.WriteUInt32LittleEndian(bsgFrame.AsSpan(0x36), 4);
        byte[] bscHdr = new byte[0x20]; "BSS-Composition\0"u8.CopyTo(bscHdr); bscHdr[0x11] = 1;
        Assert.Equal(bsgFrame, (await OpenAll(new BishopBscArchiveFormat(), "c.bsc", [..bscHdr, ..bsgFrame]))["c#000.bsg"]);

        // 45. ActiveSoft ADPACK32
        byte[] adRec = [..FixedAscii("a.bin", 0x18), ..I(0), ..I(0x50), ..FixedAscii("", 0x18), ..I(0), ..I(0x50 + payload.Length)];
        Assert.Equal(payload, (await OpenAll(new ActiveSoftAdpack32ArchiveFormat(), "a.pak", [.."ADPACK32"u8, ..I(0), ..I(2), ..adRec, ..payload]))["a.bin"]);

        // 46. LiLiM AOS v1
        byte[] hPlain = [0x41, 0x42, 0x41, 0x42, 0x41, 0x42];
        byte[] hPacked = [..I(hPlain.Length), ..ClassicWave5ArchiveTests_Part1.EncodeSimpleHuffman(hPlain)];
        byte[] aos1 = [..FixedAscii("a.scr", 0x10), ..I(0x20), ..I(hPacked.Length), ..new byte[8], ..new byte[0x20], ..hPacked];
        Assert.Equal(hPlain, (await OpenAll(new LilimAosV1ArchiveFormat(), "a.aos", aos1))["a.scr"]);
        // A BGI/Ethornell voice companion ("bwef") must not be mistaken for an AOS archive.
        byte[] bgiCompanion = [.."bwef    "u8, ..new byte[8], ..I(0x20), ..I(0x10), ..new byte[0x40]];
        using (var companion = new MemoryBinarySource(bgiCompanion))
            Assert.False(new LilimAosV1ArchiveFormat().Probe("ik_0001+", companion, ResourceLimits.Default).IsMatch);

        // 47. Riddle Soft PAC1 (.scp with CMP1)
        byte[] rCmp = RiddleCmpLiterals(payload);
        byte[] rEntry = [.."CMP1"u8, ..I(payload.Length), ..I(rCmp.Length), ..rCmp];
        byte[] pac1 = [.."PAC1"u8, ..I(1), ..FixedAscii("s.scp", 0x10), ..I(rEntry.Length), .."CMP1"u8, ..I(payload.Length), ..I(0), ..rEntry];
        Assert.Equal(payload, (await OpenAll(new RiddleSoftPac1ArchiveFormat(), "r.pac", pac1))["s.scp"]);

        // 48. Rit's SAF v5 (0x501 encrypted) and v6 (0x601 encrypted)
        byte[] safRec5 = [..FixedAscii("r.bin", 0x14), ..I(1), ..I(payload.Length), ..I(0)];
        byte sk = 0xDF; for (int i = 0; i < 0x20; i++) safRec5[i] ^= sk++;
        byte[] saf5 = new byte[2048 + payload.Length];
        BinaryPrimitives.WriteInt16LittleEndian(saf5.AsSpan(0), 0x501);
        BinaryPrimitives.WriteInt16LittleEndian(saf5.AsSpan(2), 1);
        safRec5.CopyTo(saf5, 4); payload.CopyTo(saf5, 2048);
        Assert.Equal(payload, (await OpenAll(new RitsSafArchiveFormat(), "r5.saf", saf5))["r.bin"]);

        byte[] safNames6 = [.."v6.bin"u8, 0];
        byte[] safRec6 = [..I(0), ..I(1), ..I(payload.Length), ..I(0)];
        byte sk6 = 0xEF; for (int i = 0; i < 0x10; i++) safRec6[i] ^= sk6++;
        byte nk6 = 0xFF; for (int i = 0; i < safNames6.Length; i++) safNames6[i] ^= nk6--;
        byte[] saf6 = new byte[2048 + payload.Length];
        BinaryPrimitives.WriteInt16LittleEndian(saf6.AsSpan(0), 0x601);
        BinaryPrimitives.WriteInt16LittleEndian(saf6.AsSpan(2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(saf6.AsSpan(4), safNames6.Length);
        safRec6.CopyTo(saf6, 8); safNames6.CopyTo(saf6, 24); payload.CopyTo(saf6, 2048);
        Assert.Equal(payload, (await OpenAll(new RitsSafArchiveFormat(), "r6.saf", saf6))["v6.bin"]);

        // 49. DDSystem DDP2 & DDP3 (with SHS + DDSxHXB)
        byte[] hxb = [.."DDSxHXB"u8, 0, 0, 0, 20, 0, 0, 0, 0, 0, 0x11, 0x22, 0x33, 0x44];
        byte[] hxbPlain = (byte[])hxb.Clone();
        int hxKey = unchecked((((hxbPlain.Length << 5) ^ 0xA5) * (hxbPlain.Length + 0x6F349)) ^ 0x34A9B129);
        byte[] hxKb = BitConverter.GetBytes(hxKey);
        for (int i = 0x10; i < hxb.Length; i++) hxb[i] ^= hxKb[i & 3];
        byte[] shs = ShsLiterals(hxb);
        byte[] ddp2 = [.."DDP2"u8, ..I(1), ..new byte[24], ..I(0x30), ..I(hxb.Length), ..I(shs.Length), ..I(0), ..shs];
        Assert.Equal(hxbPlain, (await OpenAll(new DDSystemDdpArchiveFormat(), "d.ddp", ddp2))["d#00000.hxb"]);

        byte[] d3Name = "x.txt"u8.ToArray();
        byte[] d3Rec = [(byte)(17 + d3Name.Length), ..I(0x28 + 17 + d3Name.Length), ..I(payload.Length), ..I(0), ..I(0), ..d3Name];
        byte[] ddp3 = [.."DDP3"u8, ..I(1), ..new byte[24], ..I(d3Rec.Length), ..I(0x28), ..d3Rec, ..payload];
        Assert.Equal(payload, (await OpenAll(new DDSystemDdpArchiveFormat(), "d3.ddp", ddp3))["x.txt"]);

        // 50. SH System Him4 & Him5
        byte[] hShs = ShsLiterals(payload);
        byte[] him4 = [.."Him4"u8, ..I(1), ..I(12), ..I(hShs.Length), ..I(payload.Length), ..hShs];
        Assert.Equal(payload, (await OpenAll(new SHSystemHxpArchiveFormat(), "h4.hxp", him4))["00000.bin"]);
        byte[] h5Name = "h.txt"u8.ToArray();
        byte[] h5Rec = [(byte)(5 + h5Name.Length), ..U32BE((uint)(16 + 5 + h5Name.Length)), ..h5Name];
        byte[] him5 = [.."Him5"u8, ..I(1), ..I(h5Rec.Length), ..I(16), ..h5Rec, ..I(0), ..I(payload.Length), ..payload];
        Assert.Equal(payload, (await OpenAll(new SHSystemHxpArchiveFormat(), "h5.hxp", him5))["h.txt"]);

        // 51. Debonosu PAK
        byte[] dpRaw = RawDeflate(payload);
        byte[] dpIdx = [..L(0), ..L(payload.Length), ..L(dpRaw.Length), ..I(0), ..L(0), ..L(0), ..L(0), .."d.txt"u8, 0];
        byte[] dpIdxZ = RawDeflate(dpIdx);
        byte[] dpHdr = [.."PAK\0"u8, ..U16(12), ..U16(0), ..U16(0), ..U16(0), ..I(0x14), ..I(0), ..I(1), ..I(dpIdx.Length), ..I(dpIdxZ.Length)];
        Assert.Equal(payload, (await OpenAll(new DebonosuPakArchiveFormat(), "d.pak", [..dpHdr, ..dpIdxZ, ..dpRaw]))["d.txt"]);

        // 52. GPK2
        byte[] g2Rec = [..I(12 + 0x88), ..I(payload.Length), ..FixedAscii("g.txt", 0x80)];
        Assert.Equal(payload, (await OpenAll(new Gpk2ArchiveFormat(), "a.gpk2", [.."GPK2"u8, ..I(8), ..I(1), ..g2Rec, ..payload]))["g.txt"]);

        // 53. Yatagarasu PKG
        uint pk = 0x55AA55AAu;
        byte[] pkb = BitConverter.GetBytes(pk);
        byte[] PkXor(byte[] d) => d.Select((b, i) => (byte)(b ^ pkb[i & 3])).ToArray();
        byte[] pkgE1 = [..FixedAscii("a.bin", 0x80), ..I(payload.Length), ..I(8 + 2 * 0x88)];
        byte[] pkgE2 = [..FixedAscii("b.bin", 0x80), ..I(payload.Length), ..I(8 + 2 * 0x88 + payload.Length)];
        byte[] pkgHdr = [..U32(pk), ..U32(2u ^ pk)];
        byte[] pkg = [..pkgHdr, ..PkXor(pkgE1), ..PkXor(pkgE2), ..PkXor(payload), ..PkXor(payload)];
        var pkgFiles = await OpenAll(new YatagarasuPkgArchiveFormat(), "y.pkg", pkg);
        Assert.Equal(payload, pkgFiles["a.bin"]);
        Assert.Equal(payload, pkgFiles["b.bin"]);
    }

    [Fact]
    public async Task KogadoArcw_WithDds_And_NekoPackV2V3_RoundTrip()
    {
        // 54. Kogado ARCW (DDS section decoded by DdsImageDecoder)
        static byte[] Inv(byte[] d) => d.Select(b => (byte)(b ^ 0xFF)).ToArray();
        byte[] fnBytes = Encoding.Unicode.GetBytes("tex.dds\0");
        byte[] fnPacked = Inv(LzssLiterals(fnBytes));
        byte[] fnChunk = [..I(12 + fnPacked.Length), ..I(0), ..I(fnBytes.Length), ..fnPacked];

        byte[] ddsPixels = [10, 20, 30, 255]; // 1x1 BGRA -> RGBA (30, 20, 10, 255)
        byte[] ddsPacked = Inv(LzssLiterals(ddsPixels));
        byte[] secBody = [..I(0), ..I(1), ..I(1), ..I(1), ..I(1), ..I(0), ..I(ddsPacked.Length), ..I(0), ..I(ddsPixels.Length), ..I(0)];
        byte[] idxBytes = [..I(1), .."DDS\0"u8, ..I(0), ..I(1), ..I(secBody.Length), ..secBody];
        byte[] idxPacked = Inv(LzssLiterals(idxBytes));
        byte[] idxChunk = [..I(12 + idxPacked.Length), ..I(0), ..I(idxBytes.Length), ..idxPacked];

        int baseOff = 0x10 + fnChunk.Length + idxChunk.Length;
        byte[] arcw = [..U32(0xA8BCADBEu), ..I(0), ..I(0), ..I(baseOff), ..fnChunk, ..idxChunk, ..ddsPacked];
        var arcwFiles = await OpenAll(new KogadoArcwArchiveFormat(), "k.arc", arcw);
        byte[] dds = arcwFiles["tex.dds"];
        var ddsDec = new DdsImageDecoder();
        using (var ds = new MemoryBinarySource(dds))
        {
            Assert.True(ddsDec.Probe("tex.dds", ds, Default.Limits).IsMatch);
            var img = await ddsDec.DecodeAsync("tex.dds", ds, Default);
            Assert.True(img.IsSuccess, img.Error?.Message);
            Assert.Equal([30, 20, 10, 255], img.Value.Images[0].Pixels);
        }

        // 55. NekoPack v3 (safe managed cipher)
        uint initSeed = 3; // rounds = 3%7 + 3 = 6
        byte[] rawKey = new byte[0x400];
        for (int i = 0; i < rawKey.Length; i++) rawKey[i] = (byte)(i * 7 + 3);
        byte[] workKey = (byte[])rawKey.Clone();
        static void DecV3(byte[] data, byte[] key, ushort seed, bool init)
        {
            for (int i = 0; i < data.Length / 4; i++)
            {
                int pos = i * 4;
                uint s = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
                seed = unchecked((ushort)((seed + 0xC3) & 0x1FF));
                uint d = s ^ BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(seed));
                seed = unchecked((ushort)(seed + (ushort)(init ? s : d)));
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos), d);
            }
        }
        static void EncV3(byte[] data, byte[] key, ushort seed)
        {
            for (int i = 0; i < data.Length / 4; i++)
            {
                int pos = i * 4;
                uint d = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
                seed = unchecked((ushort)((seed + 0xC3) & 0x1FF));
                uint s = d ^ BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(seed));
                seed = unchecked((ushort)(seed + (ushort)d));
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos), s);
            }
        }
        int rounds = (int)(initSeed % 7u) + 3;
        for (int r = 0; r < rounds; r++) DecV3(workKey, workKey, (ushort)initSeed, true);

        byte[] npPlain = "NEKO3-OK"u8.ToArray();
        byte[] npEnc = (byte[])npPlain.Clone();
        EncV3(npEnc, workKey, 11);
        byte[] eHdr = [..I(npEnc.Length), ..I(npEnc.Length)];
        EncV3(eHdr, workKey, 11);
        byte[] eRec = [..U16(11), ..U16(0), ..eHdr, ..npEnc];
        byte[] idxPlain = [..I(1), 3, .."dir"u8, ..I(1), 0, 5, .."a.txt"u8, ..I(0), 0, 0, 0];
        // Pad to multiple of 4
        int padLen = (idxPlain.Length + 3) & ~3;
        Array.Resize(ref idxPlain, padLen);
        byte[] idxEnc = (byte[])idxPlain.Clone();
        EncV3(idxEnc, workKey, 5);
        byte[] idxInfo = [..I(idxEnc.Length), ..I(idxEnc.Length)];
        EncV3(idxInfo, workKey, 5);
        byte[] neko3 = [.."NEKOPACK"u8, ..I(0), ..U32(initSeed), ..rawKey, ..U16(5), ..U16(0), ..idxInfo, ..idxEnc, ..eRec];
        Assert.Equal(npPlain, (await OpenAll(new NekoPackV2V3ArchiveFormat(), "n3.dat", neko3))["dir/a.txt"]);

        // NekoPack v1 header (U32(0x0C) == 0) must NOT match v2/v3
        byte[] neko1Like = [.."NEKOPACK"u8, ..I(0), ..I(0), ..new byte[0x40]];
        using var ns1 = new MemoryBinarySource(neko1Like);
        Assert.False(new NekoPackV2V3ArchiveFormat().Probe("n1.dat", ns1, Default.Limits).IsMatch);
    }

    [Fact]
    public void Wave5Formats_DoNotHijackStandardFiles()
    {
        var archives = new List<IArchiveFormat>();
        var images = new List<IImageDecoder>();
        var audio = new List<IAudioDecoder>();
        ClassicEngineRegistration.Register(archives.Add, images.Add, _ => { }, audio.Add);

        var wave5ArchiveIds = new HashSet<string>
        {
            "archive.cri.afs","archive.alicesoft.alk","archive.alicesoft.aar","archive.crowd.pck","archive.crowd.pkwv",
            "archive.circus.pck","archive.reallive.koe","archive.reallive.seen","archive.mages.farc","archive.mages.gpda",
            "archive.mages.arc20","archive.catsystem2.zt","archive.cmvs.cpz1","archive.cmvs.cpz2","archive.cmvs.cpz3",
            "archive.kaguya.lin2","archive.kaguya.af01","archive.kaguya.uf01","archive.liar.lwg","archive.silkys.ifl",
            "archive.silkys.ai6win","archive.silkys.awf","archive.softpal.pac1","archive.interheart.fpk2","archive.palette.filepack",
            "archive.nitroplus.npp","archive.magi.pak","archive.nsystem.fjsys","archive.noesis.iga","archive.astronauts.gxp",
            "archive.nekoworks.exfs","archive.lightvn.mcdat","archive.lightvn.vndat","archive.suika.arc","archive.moonstone.pak",
            "archive.nekonovel.nkpack","archive.mangagamer.sha","archive.mangagamer.mgpk","archive.frontwing.vav","archive.frontwing.flt",
            "archive.frontwing.tlp","archive.key.pak","archive.bishop.bsa","archive.bishop.bsc","archive.activesoft.adpack32",
            "archive.lilim.aos1","archive.riddlesoft.pac1","archive.rits.saf","archive.ddsystem.ddp","archive.shsystem.hxp",
            "archive.debonosu.pak","archive.gpk2","archive.yatagarasu.pkg","archive.kogado.arcw","archive.nekopack.v2"
        };
        var wave5ImageIds = new HashSet<string>
        {
            "image.pajamas.epa","image.nsystem.mgd","image.frontwing.fwgi","image.key.cz",
            "image.bishop.bsg","image.riddlesoft.gcp","image.gpk2.gfb"
        };

        byte[] bmp = new byte[58]; bmp[0] = (byte)'B'; bmp[1] = (byte)'M'; BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..new byte[32]];
        byte[] mp4 = [0, 0, 0, 0x18, .."ftypisom"u8, ..new byte[32]];
        byte[] zipBytes;
        using (var ms = new MemoryStream()) { using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true)) using (var e = z.CreateEntry("a.txt").Open()) e.Write("hi"u8); zipBytes = ms.ToArray(); }

        foreach (var (fn, data) in new[] { ("a.bmp", bmp), ("a.png", png), ("a.zip", zipBytes), ("a.mp4", mp4) })
        {
            using var s = new MemoryBinarySource(data);
            foreach (var a in archives.Where(x => wave5ArchiveIds.Contains(x.FormatId)))
                Assert.False(a.Probe(fn, s, Default.Limits).IsMatch, $"{a.FormatId} hijacked {fn}");
            foreach (var i in images.Where(x => wave5ImageIds.Contains(x.FormatId)))
                Assert.False(i.Probe(fn, s, Default.Limits).IsMatch, $"{i.FormatId} hijacked {fn}");
        }
    }
}
