using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class ClassicWave2ArchiveTests
{
    private static byte[] U16(int v) => BitConverter.GetBytes((ushort)v);
    private static byte[] U32(uint v) => BitConverter.GetBytes(v);
    private static byte[] Fixed(string s, int width)
    {
        var enc = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
        byte[] raw = enc.GetBytes(s);
        var buf = new byte[width];
        Array.Copy(raw, buf, Math.Min(raw.Length, width));
        return buf;
    }

    private static byte[] Xor(byte[] data, byte key)
    {
        var outBuf = (byte[])data.Clone();
        for (int i = 0; i < outBuf.Length; i++) outBuf[i] ^= key;
        return outBuf;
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

    private static byte[] KaguyaLzLiterals(byte[] plain)
    {
        var bits = new List<int>();
        foreach (byte b in plain)
        {
            bits.Add(1);
            for (int i = 7; i >= 0; i--) bits.Add((b >> i) & 1);
        }
        var outBytes = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            outBytes[i >> 3] |= (byte)(bits[i] << (7 - (i & 7)));
        return outBytes;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    private static async Task Check(IArchiveFormat format, string name, byte[] file, string expectedPath,
        byte[] expectedPayload, OperationContext? ctx = null, bool checkTruncated = true)
    {
        ctx ??= Default;
        using var source = new MemoryBinarySource(file);
        Assert.True(format.Probe(name, source, ctx.Limits).IsMatch, $"{format.FormatId} should match {name}");
        var opened = await format.OpenAsync(name, source, ctx);
        Assert.True(opened.IsSuccess, $"{format.FormatId}: {opened.Error?.Message}");
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(ctx)) entries.Add(e);
        var entry = Assert.Single(entries);
        Assert.Equal(expectedPath, entry.NormalizedPath);
        var read = await session.OpenEntrySourceAsync(entry.Id, ctx);
        Assert.True(read.IsSuccess, $"{format.FormatId}: {read.Error?.Message}");
        using var data = read.Value;
        Assert.Equal(expectedPayload, data.ReadBytesAt(0, (int)data.Length));

        if (checkTruncated)
        {
            using var truncated = new MemoryBinarySource(file[..^1]);
            bool failedOpen = !(await format.OpenAsync(name, truncated, ctx)).IsSuccess;
            if (!failedOpen)
            {
                await using var tSession = (await format.OpenAsync(name, truncated, ctx)).Value;
                Assert.False((await tSession.OpenEntrySourceAsync(new(0), ctx)).IsSuccess, $"{format.FormatId} should fail truncated");
            }
        }

        using var limited = new MemoryBinarySource(file);
        var limitRes = await format.OpenAsync(name, limited, new() { Limits = new() { MaxEntryCount = 0 } });
        Assert.False(limitRes.IsSuccess, $"{format.FormatId} should enforce MaxEntryCount");
    }

    [Fact]
    public void Wave2FormatsHaveUniqueIdsAndRejectZeroInput()
    {
        IArchiveFormat[] formats =
        [
            new AliceAfaArchiveFormat(),
            new KaguyaWflArchiveFormat(),
            new KaguyaLinkArchiveFormat(),
            new Sas5IarArchiveFormat(),
            new Sas5WarArchiveFormat(),
            new Sas5GarArchiveFormat(),
            new LiarXflArchiveFormat(),
            new NekoPackArchiveFormat(),
            new PropellerMpkArchiveFormat(),
            new PalettePak2ArchiveFormat(),
            new TeriosArcxArchiveFormat(),
            new GsWinDataPack5ArchiveFormat(),
            new CadathDaf2ArchiveFormat(),
            new CadathKarArchiveFormat(),
            new DoSm2ArchiveFormat(),
            new G2GcexArchiveFormat(),
            new BasilMifArchiveFormat(),
            new SmlPackOnlyArchiveFormat(),
            new YoxArchiveFormat(),
            new LeafPakuArchiveFormat(),
            new HellGuideDatArchiveFormat(),
            new Fc01MrgArchiveFormat(),
            new AlcotTriptychArchiveFormat(),
            new DxLibDxa8ArchiveFormat(),
            new BlackRainbowPakArchiveFormat(),
            new DeepBlueAcArchiveFormat()
        ];
        Assert.Equal(formats.Length, formats.Select(f => f.FormatId).Distinct().Count());
        using var zeros = new MemoryBinarySource(new byte[200]);
        foreach (var f in formats)
            foreach (var ext in f.KnownExtensions)
                Assert.False(f.Probe("sample" + ext, zeros, Default.Limits).IsMatch, f.FormatId);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task AliceAfaVersionsAndAff(int version, bool aff)
    {
        byte[] plain = [1, 2, 3, 4, 5, 6];
        byte[] affKey = [0xC8, 0xBB, 0x8F, 0xB7, 0xED, 0x43, 0x99, 0x4A, 0xA2, 0x7E, 0x5B, 0xB0, 0x68, 0x18, 0xF8, 0x88];
        byte[] stored = aff ? [.. "AFF\0"u8, .. new byte[12], .. plain.Select((b, i) => (byte)(b ^ affKey[i]))] : plain;
        byte[] index = [.. I(5), .. I(5), .. "a.txt"u8, .. I(0), .. I(0), .. (version < 2 ? I(0) : Array.Empty<byte>()), .. I(0), .. I(stored.Length)];
        byte[] z = Z(index);
        int baseOff = 0x2C + z.Length;
        byte[] file = [.. "AFAH"u8, .. I(0x1C), .. "AlicArch"u8, .. I(version), .. I(1), .. I(baseOff),
                       .. "INFO"u8, .. I(z.Length), .. I(index.Length), .. I(1), .. z, .. stored];
        await Check(new AliceAfaArchiveFormat(), "test.afa", file, "a.txt", plain);
    }

    [Fact]
    public async Task AliceAfaDecodesGbkPatchedFileName()
    {
        byte[] plain = [7, 8, 9];
        Encoding gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        byte[] name = gbk.GetBytes("立绘差异.bmp");
        byte[] index = [.. I(name.Length), .. I(name.Length), .. name,
                       .. new byte[8], .. I(0), .. I(plain.Length)];
        byte[] z = Z(index);
        int baseOff = 0x2C + z.Length;
        byte[] file = [.. "AFAH"u8, .. I(0x1C), .. "AlicArch"u8, .. I(2), .. I(1), .. I(baseOff),
                       .. "INFO"u8, .. I(z.Length), .. I(index.Length), .. I(1), .. z, .. plain];
        await Check(new AliceAfaArchiveFormat(), "test.afa", file, "立绘差异.bmp", plain);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task KaguyaWflRawAndLzss(int mode)
    {
        byte[] plain = "hello!"u8.ToArray();
        byte[] stored = mode == 1 ? KaguyaLzLiterals(plain) : plain;
        byte[] name = Xor("\\a.bin"u8.ToArray(), 0xFF);
        byte[] file = [.. "WFL1"u8, .. I(name.Length), .. name, .. U16(mode), .. I(stored.Length),
                       .. (mode == 1 ? I(plain.Length) : Array.Empty<byte>()), .. stored];
        await Check(new KaguyaWflArchiveFormat(), "test.arc", file, "a.bin", plain);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task KaguyaLink4RawAndLzss(int mode)
    {
        byte[] plain = "link!"u8.ToArray();
        byte[] stored = mode == 1 ? [.. I(plain.Length), .. KaguyaLzLiterals(plain)] : plain;
        byte[] rec = [.. I(16 + 5 + stored.Length), .. U16(mode), .. new byte[7], 5, 0, 0, .. "a.bin"u8, .. stored];
        byte[] file = [.. "LINK4cgd\0\0"u8, .. rec];
        await Check(new KaguyaLinkArchiveFormat(), "test.arc", file, "a.bin", plain);
    }

    [Fact]
    public async Task KaguyaLink4MarksBmrUnavailable()
    {
        byte[] bmr = [.. "BMR\0"u8, .. I(12), 1, 2, 3, 4];
        byte[] rec = [.. I(16 + 5 + bmr.Length), .. U16(2), .. new byte[7], 5, 0, 0, .. "a.bmr"u8, .. bmr];
        byte[] file = [.. "LINK4cgd\0\0"u8, .. rec];
        using var s = new MemoryBinarySource(file);
        await using var session = (await new KaguyaLinkArchiveFormat().OpenAsync("t.arc", s, Default)).Value;
        await foreach (var e in session.EnumerateEntriesAsync(Default))
            Assert.Equal(ArchiveEntryCapabilities.None, e.Capabilities);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Sas5IarVersions(int version)
    {
        byte[] off = version < 3 ? I(0x20 + 4) : L(0x20 + 8);
        byte[] file = [.. "iar "u8, .. U16(version), .. U16(0), .. new byte[16], .. I(1), .. I(1), .. off, 10, 20, 30];
        var format = new Sas5IarArchiveFormat();
        await Check(format, "cg.iar", file, "cg#00000.iarbin", [10, 20, 30], checkTruncated: false);
        using var truncated = new MemoryBinarySource(file[..0x22]);
        Assert.False((await format.OpenAsync("cg.iar", truncated, Default)).IsSuccess);
    }

    [Fact]
    public async Task Sas5Iar_Ver4_OffByOneCount_OpensCleanly()
    {
        // Header claims 2 entries, while offset table holds 1 valid offset pointing at 0x20 + 8.
        byte[] file = [.. "iar "u8, .. U16(4), .. U16(0), .. new byte[16], .. I(2), .. I(2), .. L(0x28), 11, 22, 33, 44];
        await Check(new Sas5IarArchiveFormat(), "cg.iar", file, "cg#00000.iarbin", [11, 22, 33, 44], checkTruncated: false);
    }

    [Fact]
    public async Task KaguyaLink_BmrCompressedEntry_DecompressesRoundTrip()
    {
        // Build a synthetic BMR payload: step=0, raw="abcd", BWT of "abcd" => last column "dabc", key=0,
        // MTF over identity dict, single-leaf Huffman tree? Use 2-symbol trivial BMR "aaaa" (BWT="aaaa", key=0, MTF=[97,0,0,0]).
        // Tree: internal(leaf 97, leaf 0) => bits: 1, 0,01100001(97), 0,00000000(0)
        // Symbols: 97(bit 0), 0(bit 1), 0(bit 1), 0(bit 1)
        var bits = new List<int> { 1, 0 };
        for (int i = 7; i >= 0; i--) bits.Add((97 >> i) & 1);
        bits.Add(0);
        for (int i = 0; i < 8; i++) bits.Add(0);
        bits.AddRange([0, 1, 1, 1]);
        byte[] stream = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i] != 0) stream[i >> 3] |= (byte)(1 << (7 - (i & 7)));
        byte[] bmr = [.. "BMR\0"u8, .. I(4), .. I(0), .. I(4), .. I(0), .. stream];
        byte[] rec = [.. I(16 + 5 + bmr.Length), .. U16(2), .. new byte[7], 5, 0, 0, .. "a.bin"u8, .. bmr];
        byte[] file = [.. "LINK4cgd\0\0"u8, .. rec];
        await Check(new KaguyaLinkArchiveFormat(), "test.arc", file, "a.bin", "aaaa"u8.ToArray(), checkTruncated: false);
    }

    [Fact]
    public async Task Sas5WarAndGar()
    {
        byte[] fmt = new byte[16];
        fmt[0] = 1; fmt[2] = 1;
        byte[] pcm = [1, 2, 3, 4];
        byte[] raw = [.. I(fmt.Length), .. I(pcm.Length), .. fmt, .. pcm];
        byte[] war = [.. "war "u8, .. I(1), .. I(1), .. I(0x18), .. I(0x28), .. I(raw.Length), .. new byte[12], 0, 0, 0, 0, .. raw];
        byte[] expectedWav = [.. "RIFF"u8, .. I(36 + pcm.Length), .. "WAVEfmt "u8, .. I(16), .. fmt, .. "data"u8, .. I(pcm.Length), .. pcm];
        await Check(new Sas5WarArchiveFormat(), "vo.war", war, "vo#00000.wav", expectedWav);

        byte[] gar = [.. "GAR "u8, .. I(1), .. I(0x20), .. I(0), .. I(0), .. I(2), .. I(0), .. I(0),
                      .. I(3), .. new byte[28],
                      .. I(2), .. I(0), .. I(0), .. I(0), .. I(0),
                      .. I(3), .. I(0x68), .. I(0), .. I(3), .. I(0),
                      7, 8, 9];
        await Check(new Sas5GarArchiveFormat(), "mv.gar", gar, "mv#00001.bin", [7, 8, 9]);
    }

    [Fact]
    public async Task LiarXflFlatAndNested()
    {
        byte[] inner = [.. "LB\x01\0"u8, .. I(40), .. I(1), .. Fixed("b.bin", 32), .. I(0), .. I(2), 9, 8];
        byte[] outer = [.. "LB\x01\0"u8, .. I(40), .. I(1), .. Fixed("sub.xfl", 32), .. I(0), .. I(inner.Length), .. inner];
        await Check(new LiarXflArchiveFormat(), "root.xfl", outer, "sub.xfl/b.bin", [9, 8]);
    }

    [Fact]
    public async Task NekoPackV1()
    {
        static ulong PAddW(ulong a, ulong b)
        {
            ulong r = 0;
            for (int s = 0; s < 64; s += 16)
                r |= ((((a >> s) & 0xFFFF) + ((b >> s) & 0xFFFF)) & 0xFFFF) << s;
            return r;
        }
        static byte[] Enc(uint hash, byte[] plain)
        {
            uint v2 = hash ^ (hash + 1566083941u);
            uint v3 = v2 ^ (hash - 899497514u);
            ulong lo = v3 ^ (v2 - 1894007588u);
            ulong key = lo | ((lo ^ (v3 + 1812433253u)) << 32);
            var outBuf = new byte[(plain.Length + 7) & ~7];
            Array.Copy(plain, outBuf, plain.Length);
            for (int p = 0; p < outBuf.Length; p += 8)
            {
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(outBuf.AsSpan(p));
                BinaryPrimitives.WriteUInt64LittleEndian(outBuf.AsSpan(p), v ^ key);
                key = PAddW(key, v);
            }
            return outBuf;
        }
        byte[] payload = "OggS1234"u8.ToArray();
        byte[] indexPlain = [.. U32(0x11223344), .. I(1), .. U32(0x55667788), .. I(payload.Length)];
        byte[] encIdx = Enc(0x12345678, indexPlain);
        byte[] encData = Enc(0x87654321, payload);
        byte[] file = [.. "NEKOPACK"u8, .. U32(0xDEADBEEF), .. I(0), .. U32(0x12345678), .. I(encIdx.Length),
                       .. encIdx, .. U32(0x87654321), .. I(payload.Length), .. encData];
        await Check(new NekoPackArchiveFormat(), "sound.dat", file, "11223344/55667788.ogg", payload);
    }

    [Fact]
    public async Task PropellerMpkAndDoesNotConflictWithMages()
    {
        byte[] payload = [0x88 ^ 0, 0x88 ^ 2, 0x88 ^ 3];
        byte[] entry = Xor([.. Fixed("\\a.msc", 32), .. I(8), .. I(payload.Length)], 0x58);
        byte[] file = [.. I(8 + payload.Length), .. I(1), .. payload, .. entry];
        await Check(new PropellerMpkArchiveFormat(), "v.mpk", file, "a.msc", [0, 2, 3]);
        using var mages = new MemoryBinarySource((byte[])[.. "MPK\0\0\0\x02\0"u8, .. new byte[64]]);
        Assert.False(new PropellerMpkArchiveFormat().Probe("m.mpk", mages, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task PropellerMpkAcceptsEntriesAppendedAfterIndex()
    {
        byte[] first = [1, 2, 3];
        byte[] second = [4, 5, 6, 7];
        int indexOff = 8 + first.Length;
        int secondOff = indexOff + 80;
        byte[] entry1 = Xor([.. Fixed("\\a.mgr", 32), .. I(8), .. I(first.Length)], 0x58);
        byte[] entry2 = Xor([.. Fixed("\\b.mgr", 32), .. I(secondOff), .. I(second.Length)], 0x58);
        byte[] file = [.. I(indexOff), .. I(2), .. first, .. entry1, .. entry2, .. second];

        using var source = new MemoryBinarySource(file);
        var format = new PropellerMpkArchiveFormat();
        Assert.True(format.Probe("v.mpk", source, Default.Limits).IsMatch);
        var opened = await format.OpenAsync("v.mpk", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        Assert.Equal(["a.mgr", "b.mgr"], entries.Select(e => e.NormalizedPath).ToArray());
        var read = await session.OpenEntrySourceAsync(entries[1].Id, Default);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var data = read.Value;
        Assert.Equal(second, data.ReadBytesAt(0, (int)data.Length));
    }

    [Fact]
    public async Task PalettePack2AndTeriosArcx()
    {
        byte[] name = Xor("bg/a.pga"u8.ToArray(), 0xFF);
        int dataOff = 10 + 1 + name.Length + 8;
        byte[] pak2 = [.. "\x05PACK2"u8, .. I(1), (byte)name.Length, .. name, .. I(dataOff), .. I(3), 4, 5, 6];
        await Check(new PalettePak2ArchiveFormat(), "bg.pak", pak2, "bg/a.pga", [4, 5, 6]);

        byte[] plain = [1, 2, 3, 4];
        byte[] pk = LzssLiterals(plain);
        byte[] arcx = [.. "ARCX"u8, .. I(1), .. I(0x10), .. I(0x90), .. Fixed("c.bmp", 100),
                       .. I(0x90), .. I(pk.Length), .. I(plain.Length), .. new byte[7], 1, .. new byte[8], .. pk];
        await Check(new TeriosArcxArchiveFormat(), "cg.arc", arcx, "c.bmp", plain);
    }

    [Fact]
    public async Task GsWinDataPack5Encrypted()
    {
        byte[] entryPlain = [.. Fixed("BG_test", 0x40), .. I(0), .. I(8), .. new byte[0x20]];
        byte[] packedIdx = LzssLiterals(entryPlain);
        for (int i = 0; i < packedIdx.Length; i++) packedIdx[i] ^= (byte)i;
        uint key = 0;
        foreach (char ch in "BG_test") key = unchecked(key * 37u + (uint)(ch | 0x20));
        byte[] rawPayload = [10, 20, 30, 40, 50, 60, 70, 80];
        byte[] encPayload = (byte[])rawPayload.Clone();
        for (int i = 0; i < 8; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(encPayload.AsSpan(i), BitConverter.ToUInt32(encPayload, i) ^ key);
        var hdr = new byte[0x48];
        "DataPack5"u8.CopyTo(hdr);
        U16(1).CopyTo(hdr, 0x30);
        U16(5).CopyTo(hdr, 0x32);
        I(packedIdx.Length).CopyTo(hdr, 0x34);
        I(3).CopyTo(hdr, 0x38);
        I(1).CopyTo(hdr, 0x3C);
        I(0x48).CopyTo(hdr, 0x40);
        I(0x48 + encPayload.Length).CopyTo(hdr, 0x44);
        await Check(new GsWinDataPack5ArchiveFormat(), "Graphic.pak", [.. hdr, .. encPayload, .. packedIdx], "BG_test", rawPayload);
    }

    [Fact]
    public async Task CadathDaf2CompactAndKar()
    {
        uint key = 0x11223344u;
        byte[] payload = "OggSdata"u8.ToArray();
        byte[] rec = new byte[0x30];
        U32(0x30u ^ key).CopyTo(rec, 0);
        U32(0u ^ key).CopyTo(rec, 4);
        U32((uint)(payload.Length + 2) ^ key).CopyTo(rec, 8);
        U32((uint)payload.Length ^ key).CopyTo(rec, 12);
        Fixed("v/a.ogg", 28).CopyTo(rec, 0x14);
        byte[] zIdx = Z(rec);
        var hdr = new byte[0x30];
        "DAF2"u8.CopyTo(hdr);
        U32(1u ^ key).CopyTo(hdr, 8);
        U32((uint)zIdx.Length ^ key).CopyTo(hdr, 0x10);
        U32((uint)rec.Length ^ key).CopyTo(hdr, 0x14);
        I(1).CopyTo(hdr, 0x18);
        U32((uint)(0x30 + zIdx.Length) ^ key).CopyTo(hdr, 0x1C);
        hdr[0x20] = 0x11; hdr[0x25] = 0x22; hdr[0x2A] = 0x33; hdr[0x2F] = 0x44;
        byte[] daf2 = [.. hdr, .. zIdx, .. payload, 0xCC, 0xCC];
        await Check(new CadathDaf2ArchiveFormat(), "voice.dat", daf2, "v/a.ogg", payload, checkTruncated: false);

        // Compact 0x28-byte entry layout (observed in MapleColors2 adv.dat).
        byte[] rec28 = new byte[0x28];
        U32(0x28u ^ key).CopyTo(rec28, 0);
        U32(0u ^ key).CopyTo(rec28, 4);
        U32((uint)(payload.Length + 2) ^ key).CopyTo(rec28, 8);
        U32((uint)payload.Length ^ key).CopyTo(rec28, 12);
        Fixed("a.bmp", 20).CopyTo(rec28, 0x14);
        byte[] zIdx28 = Z(rec28);
        var hdr28 = new byte[0x30];
        "DAF2"u8.CopyTo(hdr28);
        U32(1u ^ key).CopyTo(hdr28, 8);
        U32((uint)zIdx28.Length ^ key).CopyTo(hdr28, 0x10);
        U32((uint)rec28.Length ^ key).CopyTo(hdr28, 0x14);
        I(1).CopyTo(hdr28, 0x18);
        U32((uint)(0x30 + zIdx28.Length) ^ key).CopyTo(hdr28, 0x1C);
        hdr28[0x20] = 0x11; hdr28[0x25] = 0x22; hdr28[0x2A] = 0x33; hdr28[0x2F] = 0x44;
        await Check(new CadathDaf2ArchiveFormat(), "adv.dat", [.. hdr28, .. zIdx28, .. payload, 0xCC, 0xCC], "a.bmp", payload, checkTruncated: false);

        // Compact 0x34-byte entry layout (observed in MapleColors2 field.dat): the record
        // has the compact 20-byte header and a full 32-byte name field.
        byte[] rec34 = new byte[0x34];
        U32(0x34u ^ key).CopyTo(rec34, 0);
        U32(0u ^ key).CopyTo(rec34, 4);
        U32((uint)(payload.Length + 2) ^ key).CopyTo(rec34, 8);
        U32((uint)payload.Length ^ key).CopyTo(rec34, 12);
        Fixed("field.bmp", 32).CopyTo(rec34, 0x14);
        byte[] zIdx34 = Z(rec34);
        var hdr34 = new byte[0x30];
        "DAF2"u8.CopyTo(hdr34);
        U32(1u ^ key).CopyTo(hdr34, 8);
        U32((uint)zIdx34.Length ^ key).CopyTo(hdr34, 0x10);
        U32((uint)rec34.Length ^ key).CopyTo(hdr34, 0x14);
        I(1).CopyTo(hdr34, 0x18);
        U32((uint)(0x30 + zIdx34.Length) ^ key).CopyTo(hdr34, 0x1C);
        hdr34[0x20] = 0x11; hdr34[0x25] = 0x22; hdr34[0x2A] = 0x33; hdr34[0x2F] = 0x44;
        await Check(new CadathDaf2ArchiveFormat(), "field.dat", [.. hdr34, .. zIdx34, .. payload, 0xCC, 0xCC], "field.bmp", payload, checkTruncated: false);

        // Compact 0x38-byte entry layout with a long name (also observed in field.dat).
        byte[] rec38 = new byte[0x38];
        U32(0x38u ^ key).CopyTo(rec38, 0);
        U32(0u ^ key).CopyTo(rec38, 4);
        U32((uint)(payload.Length + 2) ^ key).CopyTo(rec38, 8);
        U32((uint)payload.Length ^ key).CopyTo(rec38, 12);
        Fixed("long_field_name.bmp", 36).CopyTo(rec38, 0x14);
        byte[] zIdx38 = Z(rec38);
        var hdr38 = new byte[0x30];
        "DAF2"u8.CopyTo(hdr38);
        U32(1u ^ key).CopyTo(hdr38, 8);
        U32((uint)zIdx38.Length ^ key).CopyTo(hdr38, 0x10);
        U32((uint)rec38.Length ^ key).CopyTo(hdr38, 0x14);
        I(1).CopyTo(hdr38, 0x18);
        U32((uint)(0x30 + zIdx38.Length) ^ key).CopyTo(hdr38, 0x1C);
        hdr38[0x20] = 0x11; hdr38[0x25] = 0x22; hdr38[0x2A] = 0x33; hdr38[0x2F] = 0x44;
        await Check(new CadathDaf2ArchiveFormat(), "field_long.dat", [.. hdr38, .. zIdx38, .. payload, 0xCC, 0xCC], "long_field_name.bmp", payload, checkTruncated: false);

        byte[] ns6Plain = "abcdefg"u8.ToArray();
        byte[] ns6Enc = Xor(ns6Plain, (byte)(ns6Plain.Length / 7));
        byte[] kar = [.. "KAR\0"u8, .. I(1), .. I(12), .. Fixed("s.ns6", 32), .. I(ns6Enc.Length), .. I(52), .. ns6Enc];
        await Check(new CadathKarArchiveFormat(), "karc.bin", kar, "s.ns6", ns6Plain);
    }

    [Fact]
    public async Task DoSm2GcexAndBasilMif()
    {
        byte[] isfPlain = [0, 0, 0, 0, 0x97, 0xD1, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9];
        byte[] isfEnc = (byte[])isfPlain.Clone();
        for (int i = 8; i < isfEnc.Length; i++) isfEnc[i] = (byte)~isfEnc[i];
        byte[] sm2 = [.. "SM2MPX10"u8, .. I(1), .. I(0x14), .. new byte[16], .. Fixed("A.ISF", 12), .. I(0x34), .. I(isfEnc.Length), .. isfEnc];
        await Check(new DoSm2ArchiveFormat(), "DATA", sm2, "a.isf", isfPlain);

        byte[] entryData = "OggSxyz"u8.ToArray();
        byte[] nameBytes = "v.ogg"u8.ToArray();
        byte[] gceIdx = [.. new byte[0x10], .. I(entryData.Length), .. I(0), .. I(entryData.Length), .. I(0),
                         .. U16(nameBytes.Length), .. nameBytes];
        byte[] gceBlock = [.. "GCE3"u8, .. I(0), .. I(0x20 + gceIdx.Length), .. I(0), .. I(0), .. I(0), .. I(1), .. I(0), .. gceIdx];
        byte[] gcex = [.. "GCEX"u8, .. I(0), .. L(0x10 + entryData.Length), .. entryData, .. gceBlock];
        await Check(new G2GcexArchiveFormat(), "vo.pak", gcex, "v.ogg", entryData);

        byte[] mif = [.. "MIF\0"u8, .. I(1), .. Fixed("s.whc", 16), .. I(32), .. I(3), 5, 6, 7];
        await Check(new BasilMifArchiveFormat(), "se.mif", mif, "s.whc", [5, 6, 7]);
    }

    [Fact]
    public async Task SmlPackOnlyTailAndHeaderPlus()
    {
        byte[] payload = "OggS"u8.ToArray();
        var hdr = new byte[0x34];
        "PackOnly"u8.CopyTo(hdr);
        I(1).CopyTo(hdr, 0x2C);
        I(0x34 + payload.Length).CopyTo(hdr, 0x30);
        var rec = new byte[48];
        Fixed("a.ogg", 39).CopyTo(rec, 0);
        rec[39] = 10;
        I(0x34 + 10).CopyTo(rec, 40);
        I(payload.Length + 10).CopyTo(rec, 44);
        await Check(new SmlPackOnlyArchiveFormat(), "bgm.pd", [.. hdr, .. payload, .. rec], "a.ogg", payload);

        var plusHdr = new byte[0x48];
        "PackPlus"u8.CopyTo(plusHdr);
        I(1).CopyTo(plusHdr, 0x40);
        byte[] raw = [1, 2, 3, 4];
        byte[] plusFile = [.. plusHdr, .. Fixed("a.dsf", 0x80), .. L(0xD8), .. I(raw.Length), .. I(0), .. Xor(raw, 0xFF)];
        await Check(new SmlPackOnlyArchiveFormat(), "s.pd", plusFile, "a.dsf", raw);
    }

    [Fact]
    public async Task YoxLeafPakuAndHellGuide()
    {
        byte[] raw = [9, 8, 7, 6];
        byte[] z = Z(raw);
        byte[] entry = [.. "YOX\0"u8, .. I(2), .. I(raw.Length), .. I(0), .. z];
        byte[] yox = [.. "YOX\0"u8, .. I(0), .. I(0x10 + entry.Length), .. I(1), .. entry, .. I(0x10), .. I(entry.Length)];
        await Check(new YoxArchiveFormat(), "m.dat", yox, "00000.bin", raw);

        byte[] paku = [0x82, 0xCF, 0x82, 0xAD, .. I(1), .. I(0x11C), .. I(0),
                       .. Fixed("bgm/0.ogg", 0x100), .. I(0), .. I(4), .. I(9), .. "OggS"u8];
        await Check(new LeafPakuArchiveFormat(), "Bgm.pac", paku, "bgm/0.ogg", "OggS"u8.ToArray());

        byte[] hg = [.. I(1), .. Fixed("01_音", 68), .. I(4), .. I(80), .. "OggS"u8];
        await Check(new HellGuideDatArchiveFormat(), "snd.dat", hg, "01_音", "OggS"u8.ToArray());
    }

    [Fact]
    public async Task Fc01MrgAndAlcotAzSys()
    {
        byte[] payload = "abcd"u8.ToArray();
        uint fileSize = 16 + 64 + (uint)payload.Length;
        byte[] idx = [.. Fixed("a.mes", 0x0E), .. I(payload.Length), 0, .. new byte[9], .. I(80),
                      .. new byte[0x1C], .. U32(fileSize)];
        byte key = 0x96;
        int rem = idx.Length;
        for (int i = 0; i < idx.Length; i++)
        {
            byte plain = (byte)(idx[i] ^ key);
            idx[i] = (byte)((plain >> 1) | (plain << 7));
            key += (byte)rem--;
        }
        byte[] mrg = [.. "MRG\0"u8, .. U16(2), .. U16(1), .. I(80), .. I(1), .. idx, .. payload];
        await Check(new Fc01MrgArchiveFormat(), "game.mrg", mrg, "a.mes", payload);

        byte[] plainIdx = new byte[0x40];
        I(0).CopyTo(plainIdx, 0);
        I(4).CopyTo(plainIdx, 4);
        Fixed("a.cpb", 0x30).CopyTo(plainIdx, 0x10);
        byte[] packedBody = [0x00, 63, .. plainIdx];
        uint crc = Crc32(packedBody);
        byte[] packed = [.. U32(crc), .. I(1), .. I(0), .. I(65), .. I(64), .. packedBody];
        var hdr = new byte[0x30];
        "ARC\x1a"u8.CopyTo(hdr);
        I(1).CopyTo(hdr, 4);
        I(1).CopyTo(hdr, 8);
        I(packed.Length).CopyTo(hdr, 12);
        byte[] az = [.. hdr, .. packed, .. "CPB\x1a"u8];
        await Check(new AlcotTriptychArchiveFormat(), "graphic.arc", az, "a.cpb", "CPB\x1a"u8.ToArray());
    }

    [Fact]
    public async Task DxLibDxa8PlainAndKeyed()
    {
        // Build minimal v8 index: root dir (32B) + 1 file entry (0x48B) + filename block.
        byte[] nameTable = [.. U16(0), .. U16(0), .. "a.txt\0"u8];
        byte[] payload = "dx8ok!"u8.ToArray();
        var fileEnt = new byte[0x48];
        L(0x48).CopyTo(fileEnt, 0);            // name table offset relative to fileTable
        L(0x20).CopyTo(fileEnt, 8);            // FILE_ATTRIBUTE_ARCHIVE
        L(0).CopyTo(fileEnt, 0x28);            // data offset relative to baseOffset
        L(payload.Length).CopyTo(fileEnt, 0x30);
        L(-1).CopyTo(fileEnt, 0x38);           // no LZ
        L(-1).CopyTo(fileEnt, 0x40);           // no Huffman
        var dirEnt = new byte[32];
        L(-1).CopyTo(dirEnt, 0);
        L(-1).CopyTo(dirEnt, 8);
        L(1).CopyTo(dirEnt, 16);
        L(0).CopyTo(dirEnt, 24);
        byte[] rawIdx = [.. fileEnt, .. nameTable, .. dirEnt];
        int dirTable = fileEnt.Length + nameTable.Length;
        long indexOff = 0x40 + payload.Length;

        static byte[] Build(byte[] payload, byte[] idx, long indexOff, long dirTable, uint flags)
        {
            var hdr = new byte[0x40];
            "DX\x08\0"u8.CopyTo(hdr);
            I(idx.Length).CopyTo(hdr, 4);
            L(0x40).CopyTo(hdr, 8);
            L(indexOff).CopyTo(hdr, 0x10);
            L(0).CopyTo(hdr, 0x18);
            L(dirTable).CopyTo(hdr, 0x20);
            I(932).CopyTo(hdr, 0x28);
            U32(flags).CopyTo(hdr, 0x2C);
            hdr[0x30] = 10;
            return [.. hdr, .. payload, .. idx];
        }

        await Check(new DxLibDxa8ArchiveFormat(), "plain.dxa", Build(payload, rawIdx, indexOff, dirTable, 3), "a.txt", payload);

        static byte[] Key8(string text)
        {
            byte[] kw = Encoding.ASCII.GetBytes(text);
            var odd = kw.Where((_, i) => (i & 1) == 0).ToArray();
            var even = kw.Where((_, i) => (i & 1) == 1).ToArray();
            uint c0 = Crc32(odd), c1 = Crc32(even);
            return [(byte)c0, (byte)(c0 >> 8), (byte)(c0 >> 16), (byte)(c0 >> 24),
                    (byte)c1, (byte)(c1 >> 8), (byte)(c1 >> 16)];
        }
        byte[] idxKey = Key8("TESTKEY");
        byte[] encIdx = (byte[])rawIdx.Clone();
        for (int i = 0; i < encIdx.Length; i++) encIdx[i] ^= idxKey[i % idxKey.Length];
        byte[] entKey = Key8("TESTKEYA.TXT");
        byte[] encPay = (byte[])payload.Clone();
        for (int i = 0; i < encPay.Length; i++) encPay[i] ^= entKey[(payload.Length + i) % entKey.Length];
        byte[] protectedDxa = Build(encPay, encIdx, indexOff, dirTable, 2);

        using var s = new MemoryBinarySource(protectedDxa);
        var miss = await new DxLibDxa8ArchiveFormat().OpenAsync("enc.dxa", s, Default);
        Assert.Equal(DiagnosticCode.KeyRequired, miss.Error!.Code);
        var bad = await new DxLibDxa8ArchiveFormat().OpenAsync("enc.dxa", s, With("dx_key", "WRONGKEY"));
        Assert.Equal(DiagnosticCode.ProtectedResource, bad.Error!.Code);
        await Check(new DxLibDxa8ArchiveFormat(), "enc.dxa", protectedDxa, "a.txt", payload, With("dx_key", "TESTKEY"));
    }

    [Fact]
    public async Task DxLibDxa8AcceptsRootDirectoryWithNonNegativeNameOffset()
    {
        byte[] nameTable = [.. U16(0), .. U16(0), .. "a.txt\0"u8];
        byte[] payload = "dx8root!"u8.ToArray();
        var fileEnt = new byte[0x48];
        L(0x48).CopyTo(fileEnt, 0);
        L(0x20).CopyTo(fileEnt, 8);
        L(0).CopyTo(fileEnt, 0x28);
        L(payload.Length).CopyTo(fileEnt, 0x30);
        L(-1).CopyTo(fileEnt, 0x38);
        L(-1).CopyTo(fileEnt, 0x40);
        var dirEnt = new byte[32];
        L(0).CopyTo(dirEnt, 0);
        L(-1).CopyTo(dirEnt, 8);
        L(1).CopyTo(dirEnt, 16);
        L(0).CopyTo(dirEnt, 24);
        byte[] rawIdx = [.. fileEnt, .. nameTable, .. dirEnt];
        int dirTable = fileEnt.Length + nameTable.Length;
        long indexOff = 0x40 + payload.Length;

        static byte[] Key8(string text)
        {
            byte[] kw = Encoding.ASCII.GetBytes(text);
            var odd = kw.Where((_, i) => (i & 1) == 0).ToArray();
            var even = kw.Where((_, i) => (i & 1) == 1).ToArray();
            uint c0 = Crc32(odd), c1 = Crc32(even);
            return [(byte)c0, (byte)(c0 >> 8), (byte)(c0 >> 16), (byte)(c0 >> 24),
                    (byte)c1, (byte)(c1 >> 8), (byte)(c1 >> 16)];
        }

        byte[] idxKey = Key8("TESTKEY");
        byte[] encIdx = (byte[])rawIdx.Clone();
        for (int i = 0; i < encIdx.Length; i++) encIdx[i] ^= idxKey[i % idxKey.Length];
        byte[] entKey = Key8("TESTKEYA.TXT");
        byte[] encPay = (byte[])payload.Clone();
        for (int i = 0; i < encPay.Length; i++) encPay[i] ^= entKey[(payload.Length + i) % entKey.Length];
        var hdr = new byte[0x40];
        "DX\x08\0"u8.CopyTo(hdr);
        I(encIdx.Length).CopyTo(hdr, 4);
        L(0x40).CopyTo(hdr, 8);
        L(indexOff).CopyTo(hdr, 0x10);
        L(0).CopyTo(hdr, 0x18);
        L(dirTable).CopyTo(hdr, 0x20);
        I(932).CopyTo(hdr, 0x28);
        U32(2).CopyTo(hdr, 0x2C);
        hdr[0x30] = 10;
        byte[] archive = [.. hdr, .. encPay, .. encIdx];

        await Check(new DxLibDxa8ArchiveFormat(), "root-zero-name.dxa", archive, "a.txt", payload, With("dx_key", "TESTKEY"));
    }

    [Fact]
    public async Task BlackRainbowPakAndDeepBlueAc()
    {
        byte[] raw = "pngdata!"u8.ToArray();
        byte[] pk = Z(raw);
        byte[] nm = Encoding.Unicode.GetBytes("data/a.png");
        byte[] idx = [.. I(0), .. I(pk.Length), .. I(raw.Length), .. I(nm.Length / 2), .. nm];
        byte[] br = [.. pk, .. idx, .. I(1), .. I(idx.Length)];
        await Check(new BlackRainbowPakArchiveFormat(), "001.pak", br, "data/a.png", raw);

        byte[] acPlain = "hello!"u8.ToArray();
        byte[] acPk = LzssLiterals(acPlain);
        byte[] rec = [.. Fixed("DATA\\A.TXT", 0x40), .. I(acPk.Length), .. I(0), .. I(1), .. I(acPlain.Length), .. new byte[0x14]];
        for (int i = 0; i < rec.Length; i++)
        {
            byte x = (byte)((rec[i] >> 4) | (rec[i] << 4));
            rec[i] = (byte)(x ^ 0xFF);
        }
        byte[] ac = [.. I(1), .. I(12), .. I(12 + 0x64), .. rec, .. acPk];
        await Check(new DeepBlueAcArchiveFormat(), "Data.ac2", ac, "DATA/A.TXT", acPlain);
    }

    private static byte[] BuildXfl(params (string Name, byte[] Data)[] entries)
    {
        int dirSize = entries.Length * 40;
        var table = new List<byte>(dirSize);
        var body = new List<byte>();
        foreach (var (name, data) in entries)
        {
            table.AddRange(Fixed(name, 32));
            table.AddRange(I(body.Count));
            table.AddRange(I(data.Length));
            body.AddRange(data);
        }
        return [.. "LB\x01\0"u8, .. I(dirSize), .. I(entries.Length), .. table, .. body];
    }

    private static byte[] BuildDxa8Tree(byte[] payload, byte[] rawIdx, long dirTableOff)
    {
        var hdr = new byte[0x40];
        "DX\x08\0"u8.CopyTo(hdr);
        I(rawIdx.Length).CopyTo(hdr, 4);
        L(0x40).CopyTo(hdr, 8);
        L(0x40 + payload.Length).CopyTo(hdr, 0x10);
        L(0).CopyTo(hdr, 0x18);
        L(dirTableOff).CopyTo(hdr, 0x20);
        I(932).CopyTo(hdr, 0x28);
        U32(3).CopyTo(hdr, 0x2C);
        hdr[0x30] = 10;
        return [.. hdr, .. payload, .. rawIdx];
    }

    private static byte[] MakeDxaFileEntry(long nameOff, long attr, long off, long unpacked, long lzSize = -1, long hufSize = -1)
    {
        var e = new byte[0x48];
        L(nameOff).CopyTo(e, 0);
        L(attr).CopyTo(e, 8);
        L(off).CopyTo(e, 0x28);
        L(unpacked).CopyTo(e, 0x30);
        L(lzSize).CopyTo(e, 0x38);
        L(hufSize).CopyTo(e, 0x40);
        return e;
    }

    private static byte[] MakeDxaDirEntry(long dirNameOff, long parentOff, long fileCount, long filesOff)
    {
        var d = new byte[32];
        L(dirNameOff).CopyTo(d, 0);
        L(parentOff).CopyTo(d, 8);
        L(fileCount).CopyTo(d, 16);
        L(filesOff).CopyTo(d, 24);
        return d;
    }

    private static byte[] BuildMrg(byte method, byte[] stored, int unpacked)
    {
        uint fileSize = 16 + 64 + (uint)stored.Length;
        byte[] idx = [.. Fixed("a.mes", 0x0E), .. I(unpacked), method, .. new byte[9], .. I(80),
                      .. new byte[0x1C], .. U32(fileSize)];
        byte key = 0x96;
        int rem = idx.Length;
        for (int i = 0; i < idx.Length; i++)
        {
            byte plain = (byte)(idx[i] ^ key);
            idx[i] = (byte)((plain >> 1) | (plain << 7));
            key += (byte)rem--;
        }
        return [.. "MRG\0"u8, .. U16(2), .. U16(1), .. I(80), .. I(1), .. idx, .. stored];
    }

    [Fact]
    public async Task LiarXflEnforcesGlobalEntryCountAndDepthLimit()
    {
        var format = new LiarXflArchiveFormat();
        byte[] sub1 = BuildXfl(("a.bin", [1]), ("b.bin", [2]));
        byte[] sub2 = BuildXfl(("c.bin", [3]), ("d.bin", [4]));
        byte[] multi = BuildXfl(("s1.xfl", sub1), ("s2.xfl", sub2));

        using var sMulti = new MemoryBinarySource(multi);
        var tooMany = await format.OpenAsync("multi.xfl", sMulti, new() { Limits = new() { MaxEntryCount = 3 } });
        Assert.False(tooMany.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, tooMany.Error?.Code);

        var ok = await format.OpenAsync("multi.xfl", sMulti, new() { Limits = new() { MaxEntryCount = 4 } });
        Assert.True(ok.IsSuccess, ok.Error?.Message);
        await using (ok.Value)
        {
            int count = 0;
            await foreach (var _ in ok.Value.EnumerateEntriesAsync(Default)) count++;
            Assert.Equal(4, count);
        }

        byte[] nested = BuildXfl(("leaf.bin", [42]));
        for (int i = 0; i < 9; i++) nested = BuildXfl(($"d{i}.xfl", nested));
        using var sDeep = new MemoryBinarySource(nested);
        var deepRes = await format.OpenAsync("deep.xfl", sDeep, Default);
        Assert.False(deepRes.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, deepRes.Error?.Code);
    }

    [Fact]
    public async Task DxLibDxa8EnforcesGlobalEntryCountAndDepthLimit()
    {
        var format = new DxLibDxa8ArchiveFormat();

        // Root (relDir=0) -> 2 subdirs (relDir=32, 64), each with 2 files (4 total files).
        var names = new List<byte>();
        long AddName(string text)
        {
            long off = 6 * 0x48 + names.Count;
            names.AddRange(U16(0));
            names.AddRange(U16(0));
            names.AddRange(Encoding.ASCII.GetBytes(text));
            names.Add(0);
            return off;
        }
        var fileTable = new List<byte>();
        fileTable.AddRange(MakeDxaFileEntry(AddName("s1"), 0x10, 32, 0));
        fileTable.AddRange(MakeDxaFileEntry(AddName("s2"), 0x10, 64, 0));
        fileTable.AddRange(MakeDxaFileEntry(AddName("a.bin"), 0x20, 0, 1));
        fileTable.AddRange(MakeDxaFileEntry(AddName("b.bin"), 0x20, 1, 1));
        fileTable.AddRange(MakeDxaFileEntry(AddName("c.bin"), 0x20, 2, 1));
        fileTable.AddRange(MakeDxaFileEntry(AddName("d.bin"), 0x20, 3, 1));
        long dirTableOff = fileTable.Count + names.Count;
        var dirTable = new List<byte>();
        dirTable.AddRange(MakeDxaDirEntry(-1, -1, 2, 0));
        dirTable.AddRange(MakeDxaDirEntry(0, 0, 2, 2 * 0x48));
        dirTable.AddRange(MakeDxaDirEntry(0x48, 0, 2, 4 * 0x48));
        byte[] multi = BuildDxa8Tree([1, 2, 3, 4], [.. fileTable, .. names, .. dirTable], dirTableOff);

        using var sMulti = new MemoryBinarySource(multi);
        var limited = await format.OpenAsync("multi.dxa", sMulti, new() { Limits = new() { MaxEntryCount = 3 } });
        Assert.False(limited.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, limited.Error?.Code);

        var ok = await format.OpenAsync("multi.dxa", sMulti, new() { Limits = new() { MaxEntryCount = 4 } });
        Assert.True(ok.IsSuccess, ok.Error?.Message);
        await using (ok.Value)
        {
            int count = 0;
            await foreach (var _ in ok.Value.EnumerateEntriesAsync(Default)) count++;
            Assert.Equal(4, count);
        }

        // Build chain of 66 directories (depth 0..65) to exceed MaxDirDepth (64).
        const int dirNodes = 66;
        int deepFileCount = dirNodes; // 65 subdir entries + 1 leaf file entry
        var dNames = new List<byte>();
        long AddDeepName(string text)
        {
            long off = deepFileCount * 0x48 + dNames.Count;
            dNames.AddRange(U16(0));
            dNames.AddRange(U16(0));
            dNames.AddRange(Encoding.ASCII.GetBytes(text));
            dNames.Add(0);
            return off;
        }
        var dFiles = new List<byte>();
        for (int i = 1; i < dirNodes; i++)
            dFiles.AddRange(MakeDxaFileEntry(AddDeepName($"d{i}"), 0x10, i * 32L, 0));
        dFiles.AddRange(MakeDxaFileEntry(AddDeepName("leaf.bin"), 0x20, 0, 1));
        long dTableOff = dFiles.Count + dNames.Count;
        var dDirs = new List<byte>();
        dDirs.AddRange(MakeDxaDirEntry(-1, -1, 1, 0));
        for (int i = 1; i < dirNodes; i++)
            dDirs.AddRange(MakeDxaDirEntry((i - 1) * 0x48L, 0, 1, i * 0x48L));
        byte[] deep = BuildDxa8Tree([7], [.. dFiles, .. dNames, .. dDirs], dTableOff);

        using var sDeep = new MemoryBinarySource(deep);
        var deepRes = await format.OpenAsync("deep.dxa", sDeep, Default);
        Assert.False(deepRes.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, deepRes.Error?.Code);
    }

    [Fact]
    public async Task Fc01MrgAndDxLibDxa8EnforceMaxExtractionBytesAndLengthValidation()
    {
        var mrgFormat = new Fc01MrgArchiveFormat();
        byte[] mrgOversize = BuildMrg(1, new byte[40], 20);
        using var sMrg = new MemoryBinarySource(mrgOversize);
        await using (var session = (await mrgFormat.OpenAsync("lim.mrg", sMrg, Default)).Value)
        {
            var res = await session.OpenEntrySourceAsync(new(0), new()
            {
                Limits = new() { MaxExtractionBytes = 30, MaxMemoryCacheBytes = 1000 }
            });
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error?.Code);
        }

        // Method 3 range-coded header claiming unpacked=500 with MaxExtractionBytes=300.
        var rangeHdr = new byte[0x108];
        U32(500).CopyTo(rangeHdr, 0);
        U32(0).CopyTo(rangeHdr, 0x104);
        byte[] mrgRange = BuildMrg(3, rangeHdr, 20);
        using var sMrgRange = new MemoryBinarySource(mrgRange);
        await using (var session = (await mrgFormat.OpenAsync("range.mrg", sMrgRange, Default)).Value)
        {
            var res = await session.OpenEntrySourceAsync(new(0), new()
            {
                Limits = new() { MaxExtractionBytes = 300, MaxMemoryCacheBytes = 1000 }
            });
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error?.Code);
        }

        // Method 2 payload smaller than 0x108 whose length does not match unpacked must fail.
        byte[] mrgShort = BuildMrg(2, new byte[10], 20);
        using var sMrgShort = new MemoryBinarySource(mrgShort);
        await using (var session = (await mrgFormat.OpenAsync("short.mrg", sMrgShort, Default)).Value)
        {
            var res = await session.OpenEntrySourceAsync(new(0), Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // DXA8 LZ entry where stored (40) > MaxExtractionBytes (30) while unpacked (20) <= 30.
        byte[] dxaName = [.. U16(0), .. U16(0), .. "a.bin\0"u8];
        byte[] dxaFileEnt = MakeDxaFileEntry(0x48, 0x20, 0, 20, lzSize: 40);
        byte[] dxaDirEnt = MakeDxaDirEntry(-1, -1, 1, 0);
        byte[] dxaLim = BuildDxa8Tree(new byte[40], [.. dxaFileEnt, .. dxaName, .. dxaDirEnt], dxaFileEnt.Length + dxaName.Length);
        using var sDxa = new MemoryBinarySource(dxaLim);
        await using (var session = (await new DxLibDxa8ArchiveFormat().OpenAsync("lim.dxa", sDxa, Default)).Value)
        {
            var res = await session.OpenEntrySourceAsync(new(0), new()
            {
                Limits = new() { MaxExtractionBytes = 30, MaxMemoryCacheBytes = 1000 }
            });
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error?.Code);
        }
    }

    [Fact]
    public async Task TruncatedLzssKaguyaMrgGceAndDxa8AreRejected()
    {
        Assert.Throws<InvalidDataException>(() => Wave2.Lzss(LzssLiterals([1, 2, 3]), 6));
        Assert.Throws<InvalidDataException>(() => Wave2.KaguyaLz(KaguyaLzLiterals([1, 2, 3]), 6, CancellationToken.None));

        byte[] truncGce0 = [.. "GCE0"u8, .. I(2), 1, 2];
        Assert.Throws<InvalidDataException>(() => G2GcexArchiveFormat.UnpackGce(truncGce0, 5, CancellationToken.None));

        byte[] truncGce1 = [.. "GCE1"u8, .. I(4), .. I(0), .. I(1), .. I(0), .. I(1), 0x41, 0x40];
        Assert.Throws<InvalidDataException>(() => G2GcexArchiveFormat.UnpackGce(truncGce1, 4, CancellationToken.None));

        byte[] shortLz = LzssLiterals([1, 2, 3]);
        byte[] arcx = [.. "ARCX"u8, .. I(1), .. I(0x10), .. I(0x90), .. Fixed("c.bmp", 100),
                       .. I(0x90), .. I(shortLz.Length), .. I(8), .. new byte[7], 1, .. new byte[8], .. shortLz];
        using var sArcx = new MemoryBinarySource(arcx);
        await using (var session = (await new TeriosArcxArchiveFormat().OpenAsync("t.arc", sArcx, Default)).Value)
        {
            var res = await session.OpenEntrySourceAsync(new(0), Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        byte[] mrgTrunc = BuildMrg(1, shortLz, 8);
        using var sMrg = new MemoryBinarySource(mrgTrunc);
        await using (var session = (await new Fc01MrgArchiveFormat().OpenAsync("t.mrg", sMrg, Default)).Value)
        {
            var res = await session.OpenEntrySourceAsync(new(0), Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        byte[] dxLz = [.. I(8), .. I(12), 0xAA, 1, 2, 3];
        byte[] dxaName = [.. U16(0), .. U16(0), .. "a.bin\0"u8];
        byte[] dxaFileEnt = MakeDxaFileEntry(0x48, 0x20, 0, 8, lzSize: dxLz.Length);
        byte[] dxaDirEnt = MakeDxaDirEntry(-1, -1, 1, 0);
        byte[] dxaTrunc = BuildDxa8Tree(dxLz, [.. dxaFileEnt, .. dxaName, .. dxaDirEnt], dxaFileEnt.Length + dxaName.Length);
        using var sDxa = new MemoryBinarySource(dxaTrunc);
        await using (var session = (await new DxLibDxa8ArchiveFormat().OpenAsync("t.dxa", sDxa, Default)).Value)
        {
            var res = await session.OpenEntrySourceAsync(new(0), Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }
    }

    [Fact]
    public void DetectExtMatchesPngMagicBytesNotUtf8Encoded()
    {
        Assert.Equal(".png", Wave2.DetectExt([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        Assert.Equal(".mng", Wave2.DetectExt([0x8A, 0x4D, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        Assert.Equal(".bin", Wave2.DetectExt([0xC2, 0x89, 0x50, 0x4E, 0x47]));
    }

    [Fact]
    public async Task Gce1AndAzSysRejectIntegerAndSubstreamOverflows()
    {
        // Literal length 1 (bits: 0,1) followed by match GetLen()=int.MaxValue (0 + 30 zeros + 1 + 30 ones).
        byte[] cmd = [0x40, 0x00, 0x00, 0x00, 0x7F, 0xFF, 0xFF, 0xFF];
        byte[] gce1 = [.. "GCE1"u8, .. I(4), .. I(0), .. I(1), .. I(0), .. I(cmd.Length), 0x41, .. cmd];
        Assert.Throws<OverflowException>(() => G2GcexArchiveFormat.UnpackGce(gce1, 4, CancellationToken.None));

        static byte[] BuildAz(int ctlLen, int c1Len, int c2Len, byte[] body)
        {
            byte[] packed = [.. U32(Crc32(body)), .. I(ctlLen), .. I(c1Len), .. I(c2Len), .. I(64), .. body];
            var hdr = new byte[0x30];
            "ARC\x1a"u8.CopyTo(hdr);
            I(1).CopyTo(hdr, 4);
            I(1).CopyTo(hdr, 8);
            I(packed.Length).CopyTo(hdr, 12);
            return [.. hdr, .. packed];
        }

        var azFormat = new AlcotTriptychArchiveFormat();
        byte[] azOverflow = BuildAz(int.MaxValue, 1, 0, [0x00]);
        using (var s = new MemoryBinarySource(azOverflow))
        {
            var res = await azFormat.OpenAsync("ovf.arc", s, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        byte[] azCtlBoundary = BuildAz(0, 0, 65, [0x00, 63, .. new byte[64]]);
        using (var s = new MemoryBinarySource(azCtlBoundary))
        {
            var res = await azFormat.OpenAsync("ctl.arc", s, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        byte[] azC1Boundary = BuildAz(1, 0, 2, [0x80, 0x00, 0x00]);
        using (var s = new MemoryBinarySource(azC1Boundary))
        {
            var res = await azFormat.OpenAsync("c1.arc", s, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }
    }
}
