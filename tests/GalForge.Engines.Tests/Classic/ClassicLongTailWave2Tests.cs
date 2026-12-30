using System.Buffers.Binary;
using System.IO.Compression;
using GalForge.Application;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave2Tests
{
    private static readonly byte[] Payload = "TEST"u8.ToArray();

    private static readonly string[] AllWave2Ids =
    [
        // Batch A (19)
        "archive.elf.ai5dat", "archive.elf.ai5arc", "archive.elf.hed",
        "image.elf.gcc", "image.elf.gph",
        "archive.blackcyc.gpk", "archive.blackcyc.vpk", "audio.blackcyc.vaw", "image.blackcyc.dwq",
        "archive.ugos.det", "image.ugos.bmp", "image.ugos.txt",
        "archive.banana.pk", "image.banana.gec", "image.banana.mag",
        "archive.abogado.dsk", "audio.abogado.adp", "image.abogado.kg",
        "image.macintosh.pict",
        // Batch B (22)
        "image.otemoto.mag",
        "archive.kaas.pd", "image.kaas.pic",
        "audio.mebius.koe", "image.mebius.mcg",
        "archive.stack.gpk",
        "archive.vnengine.axr",
        "archive.aims.pack",
        "archive.dac.dpk", "image.dac.dgc",
        "archive.gscripter.data",
        "archive.maika.bk", "archive.maika.mk2",
        "archive.primel.pcf", "image.primel.gbc",
        "archive.techgian.rfil",
        "archive.triangle.cgf", "image.triangle.iaf",
        "image.ps1.tim",
        "archive.nekosdk.pak",
        "archive.livemaker.vf", "image.livemaker.gal",
    ];

    private static readonly Dictionary<string, IFormatProbe> Wave2Formats = CollectWave2();

    internal static IEnumerable<string> CoveredFormatIds => AllWave2Ids;

    private static Dictionary<string, IFormatProbe> CollectWave2()
    {
        var all = new List<IFormatProbe>();
        ClassicLongTailRegistration.RegisterMagic(all.Add);
        ClassicLongTailRegistration.RegisterStructural(all.Add);
        ClassicLongTailRegistration.RegisterImages(all.Add);
        ClassicLongTailRegistration.RegisterAudio(all.Add);
        var set = new HashSet<string>(AllWave2Ids, StringComparer.OrdinalIgnoreCase);
        return all.Where(p => set.Contains(p.FormatId)).ToDictionary(p => p.FormatId, StringComparer.OrdinalIgnoreCase);
    }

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

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePrefix, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<string> list = files.Keys.ToList();
            return ValueTask.FromResult(list);
        }
    }

    private static byte[] Make1x1Bmp(byte r, byte g, byte b)
    {
        byte[] bmp = new byte[58];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), 4);
        bmp[54] = b; bmp[55] = g; bmp[56] = r;
        return bmp;
    }

    private static byte[] MakePeHeaderWithRsrc(byte[] rsrcBytes, byte[]? overlay = null)
    {
        int peOff = 0x80;
        int secTable = peOff + 24 + 0xE0; // PE32 optional header = 0xE0
        int rsrcRawOff = 0x200;
        int rsrcRawSize = (rsrcBytes.Length + 0x1FF) & ~0x1FF;
        int total = rsrcRawOff + rsrcRawSize + (overlay?.Length ?? 0);
        byte[] pe = new byte[total];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), peOff);
        "PE\0\0"u8.CopyTo(pe.AsSpan(peOff));
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 6, 2), 1); // 1 section
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 20, 2), 0xE0);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 24, 2), 0x10B); // PE32
        // Resource data directory at optHeader + 96 + 2*8 = peOff + 24 + 112
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(peOff + 24 + 112, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(peOff + 24 + 116, 4), (uint)rsrcBytes.Length);
        // .rsrc section header
        ".rsrc\0\0\0"u8.CopyTo(pe.AsSpan(secTable));
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 8, 4), (uint)rsrcBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 12, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 16, 4), (uint)rsrcRawSize);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 20, 4), (uint)rsrcRawOff);
        rsrcBytes.CopyTo(pe, rsrcRawOff);
        overlay?.CopyTo(pe, rsrcRawOff + rsrcRawSize);
        return pe;
    }

    private static byte[] BuildStackCipherRsrc(byte[] code16)
    {
        // Minimal 3-level PE resource directory: CIPHERCODE -> CODE -> lang 0 -> code16
        byte[] rsrc = new byte[0x100];
        // Level 0 dir at 0x00 (1 named entry -> Level 1 dir at 0x18)
        BinaryPrimitives.WriteUInt16LittleEndian(rsrc.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(rsrc.AsSpan(16, 4), 0x80000080u); // "CIPHERCODE" at 0x80
        BinaryPrimitives.WriteUInt32LittleEndian(rsrc.AsSpan(20, 4), 0x80000018u);
        // Level 1 dir at 0x18 (1 named entry -> Level 2 dir at 0x30)
        BinaryPrimitives.WriteUInt16LittleEndian(rsrc.AsSpan(0x18 + 12, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(rsrc.AsSpan(0x18 + 16, 4), 0x800000A0u); // "CODE" at 0xA0
        BinaryPrimitives.WriteUInt32LittleEndian(rsrc.AsSpan(0x18 + 20, 4), 0x80000030u);
        // Level 2 dir at 0x30 (1 id entry -> DataEntry at 0x48)
        BinaryPrimitives.WriteUInt16LittleEndian(rsrc.AsSpan(0x30 + 14, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(rsrc.AsSpan(0x30 + 16, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(rsrc.AsSpan(0x30 + 20, 4), 0x48);
        // DataEntry at 0x48 -> RVA 0x1000 + 0xC0, len 16
        BinaryPrimitives.WriteUInt32LittleEndian(rsrc.AsSpan(0x48, 4), 0x10C0);
        BinaryPrimitives.WriteUInt32LittleEndian(rsrc.AsSpan(0x4C, 4), (uint)code16.Length);
        // Strings
        void WriteWide(int off, string s)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(rsrc.AsSpan(off, 2), (ushort)s.Length);
            Encoding.Unicode.GetBytes(s, rsrc.AsSpan(off + 2, s.Length * 2));
        }
        WriteWide(0x80, "CIPHERCODE");
        WriteWide(0xA0, "CODE");
        code16.CopyTo(rsrc, 0xC0);
        return rsrc;
    }

    private static byte[] BuildStackGpk(string entryName, byte[] entryData, byte[] key)
    {
        var idx = new MemoryStream();
        Span<byte> t2 = stackalloc byte[2];
        Span<byte> t4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(t2, (ushort)entryName.Length);
        idx.Write(t2);
        idx.Write(Encoding.Unicode.GetBytes(entryName));
        idx.Write(new byte[6]);
        BinaryPrimitives.WriteUInt32LittleEndian(t4, 0); // offset
        idx.Write(t4);
        BinaryPrimitives.WriteUInt32LittleEndian(t4, (uint)entryData.Length); // size
        idx.Write(t4);
        idx.Write(new byte[4]); // reserved
        idx.Write(new byte[4]); // unpacked = 0 (raw)
        idx.WriteByte(0); // headerLen = 0
        idx.Write(new byte[2]); // terminator

        using var zms = new MemoryStream();
        using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, true)) zs.Write(idx.ToArray());
        byte[] z = zms.ToArray();
        byte[] packed = new byte[4 + z.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(0, 4), (int)idx.Length);
        z.CopyTo(packed, 4);
        for (int i = 0; i < packed.Length; i++) packed[i] ^= key[i % key.Length];

        var arc = new MemoryStream();
        arc.Write(entryData);
        arc.Write(packed);
        arc.Write("STKFile0PIDX"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(t4, (uint)packed.Length);
        arc.Write(t4);
        arc.Write("STKFile0PACKFILE"u8);
        return arc.ToArray();
    }

    private static uint AxrMutate(uint key)
    {
        key ^= (key & 0xFFF) << 17;
        return ~(key ^ ((key << 18) | (key >> 15)));
    }

    private static void AxrCrypt(byte[] data, uint key, int byteCount)
    {
        for (int i = 0; i < byteCount / 4; i++)
        {
            int p = i * 4;
            key = AxrMutate(key);
            uint plain = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), plain ^ key);
            key = unchecked(key + plain);
        }
    }

    private static byte[] BuildLiveMakerVf(string entryName, byte[] payload, long dataOffsetOverride = -1)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(entryName);
        var rnd = new LiveMakerTpRandom(0x75D6EE39u);
        byte[] encName = (byte[])nameBytes.Clone();
        for (int i = 0; i < encName.Length; i++) encName[i] ^= (byte)rnd.GetRand32();

        int indexSize = 10 + 4 + nameBytes.Length + 16 + 1;
        long startOff = dataOffsetOverride >= 0 ? dataOffsetOverride : indexSize;
        long endOff = startOff + payload.Length;

        byte[] vf = new byte[indexSize + (dataOffsetOverride >= 0 ? 0 : payload.Length)];
        vf[0] = 0x76; vf[1] = 0x66; vf[2] = 0x66; vf[3] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(vf.AsSpan(4, 2), 100);
        BinaryPrimitives.WriteInt32LittleEndian(vf.AsSpan(6, 4), 1);
        int pos = 10;
        BinaryPrimitives.WriteUInt32LittleEndian(vf.AsSpan(pos, 4), (uint)encName.Length);
        pos += 4;
        encName.CopyTo(vf, pos);
        pos += encName.Length;

        rnd.Reset();
        BinaryPrimitives.WriteInt64LittleEndian(vf.AsSpan(pos, 8), startOff ^ unchecked((int)rnd.GetRand32()));
        pos += 8;
        BinaryPrimitives.WriteInt64LittleEndian(vf.AsSpan(pos, 8), endOff ^ unchecked((int)rnd.GetRand32()));
        pos += 8;
        vf[pos] = 1; // raw, unscrambled
        if (dataOffsetOverride < 0) payload.CopyTo(vf, indexSize);
        return vf;
    }

    private static byte[] PackMaikaBkBits(byte[] plain)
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
        return bytes.ToArray();
    }

    private static async Task AssertArchiveAsync(
        string formatId, string name, byte[] data, string expectedEntry, byte[] expectedBytes,
        OperationContext? ctx = null, bool skipTrunc = false)
    {
        ctx ??= Default;
        var fmt = Assert.IsAssignableFrom<IArchiveFormat>(Wave2Formats[formatId]);
        using var src = new MemoryBinarySource(data);
        Assert.True(fmt.Probe(name, src, ctx.Limits).IsMatch, formatId);
        var opened = await fmt.OpenAsync(name, src, ctx);
        Assert.True(opened.IsSuccess, $"{formatId}: {opened.Error?.Message}");
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(ctx)) entries.Add(e);
        var entry = Assert.Single(entries);
        Assert.Equal(expectedEntry, entry.NormalizedPath);
        var read = await session.OpenEntrySourceAsync(entry.Id, ctx);
        Assert.True(read.IsSuccess, $"{formatId}: {read.Error?.Message}");
        await using var es = read.Value;
        byte[] actual = new byte[es.Length];
        await es.ReadExactlyAtAsync(0, actual, CancellationToken.None);
        Assert.Equal(expectedBytes, actual);

        if (!skipTrunc)
        {
            using var trunc = new MemoryBinarySource(data[..Math.Max(1, data.Length / 2)]);
            Assert.False((await fmt.OpenAsync(name, trunc, ctx)).IsSuccess, $"{formatId} truncated");
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await fmt.OpenAsync(name, src, new() { CompanionResolver = ctx.CompanionResolver, Keys = ctx.Keys, CancellationToken = new(true) }));
    }

    [Fact]
    public async Task BatchAArchivesRoundTrip()
    {
        // 1. archive.elf.ai5dat
        {
            uint key = 0x11223344u;
            byte nameKey = 0x5A;
            byte[] dat = new byte[8 + 0x1C + 4];
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(0, 4), 1u ^ key);
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(4, 4), key);
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(8, 4), 4u ^ key);
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(12, 4), (uint)(8 + 0x1C) ^ key);
            Encoding.ASCII.GetBytes("a.bin").CopyTo(dat, 16);
            for (int i = 16; i < 16 + 0x14; i++) dat[i] ^= nameKey;
            Payload.CopyTo(dat, 8 + 0x1C);
            await AssertArchiveAsync("archive.elf.ai5dat", "data.dat", dat, "a.bin", Payload);
        }
        // 2. archive.elf.ai5arc (2 entries for dynamic key recovery)
        {
            byte nameKey = 0x33;
            uint sizeKey = 0x12345678u;
            uint offKey = 0x87654321u;
            uint dataStart = 4 + 2 * 0x1C;
            byte[] arc = new byte[dataStart + 8];
            BinaryPrimitives.WriteInt32LittleEndian(arc.AsSpan(0, 4), 2);
            void Put(int idx, string n, uint off, uint sz)
            {
                int p = 4 + idx * 0x1C;
                Encoding.ASCII.GetBytes(n).CopyTo(arc, p);
                for (int i = 0; i < 0x14; i++) arc[p + i] ^= nameKey;
                BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(p + 0x14, 4), sz ^ sizeKey);
                BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(p + 0x18, 4), off ^ offKey);
            }
            Put(0, "a.bin", dataStart, 4);
            Put(1, "b.bin", dataStart + 4, 4);
            Payload.CopyTo(arc, (int)dataStart);
            Payload.CopyTo(arc, (int)dataStart + 4);
            var fmt = Assert.IsAssignableFrom<IArchiveFormat>(Wave2Formats["archive.elf.ai5arc"]);
            using var s = new MemoryBinarySource(arc);
            Assert.True(fmt.Probe("data.arc", s, Default.Limits).IsMatch);
            var opened = await fmt.OpenAsync("data.arc", s, Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var session = opened.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
            Assert.Equal(2, entries.Count);
            Assert.Equal("a.bin", entries[0].NormalizedPath);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await fmt.OpenAsync("data.arc", s, new() { CancellationToken = new(true) }));
        }
        // 3. archive.elf.hed (companion .bin + avking.map)
        {
            byte[] hed = new byte[16];
            "hed\0"u8.CopyTo(hed);
            BinaryPrimitives.WriteInt32LittleEndian(hed.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(hed.AsSpan(8, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(hed.AsSpan(12, 4), 4);
            var res = new MapResolver(new(StringComparer.OrdinalIgnoreCase)
            {
                ["cg.bin"] = Payload,
                ["avking.map"] = "//BG FILES = 1\nbg01.bin\n"u8.ToArray()
            });
            await AssertArchiveAsync("archive.elf.hed", "cg.hed", hed, "bg01.bin", Payload, new() { CompanionResolver = res });
        }
        // 4. archive.blackcyc.gpk (companion .gtb/.gpk)
        {
            byte[] gtb = new byte[20];
            BinaryPrimitives.WriteInt32LittleEndian(gtb.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(gtb.AsSpan(4, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(gtb.AsSpan(8, 4), 0);
            Encoding.ASCII.GetBytes("a.bin\0").CopyTo(gtb, 12);
            var res = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["data.gpk"] = Payload });
            await AssertArchiveAsync("archive.blackcyc.gpk", "data.gtb", gtb, "a.bin.dwq", Payload, new() { CompanionResolver = res });
        }
        // 5. archive.blackcyc.vpk (companion .vtb/.vpk)
        {
            byte[] vtb = new byte[24];
            Encoding.ASCII.GetBytes("v001").CopyTo(vtb, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(vtb.AsSpan(8, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(vtb.AsSpan(20, 4), 4);
            var res = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["voice.vpk"] = Payload });
            await AssertArchiveAsync("archive.blackcyc.vpk", "voice.vtb", vtb, "v001.vaw", Payload, new() { CompanionResolver = res });
        }
        // 6. archive.ugos.det (companion .nme + .det)
        {
            byte[] atm = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(atm.AsSpan(0, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(atm.AsSpan(4, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(atm.AsSpan(8, 4), 4);
            var res = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["arc.nme"] = "u.bin\0"u8.ToArray(), ["arc.det"] = Payload });
            await AssertArchiveAsync("archive.ugos.det", "arc.atm", atm, "u.bin", Payload, new() { CompanionResolver = res });
        }
        // 7. archive.banana.pk
        {
            byte[] nameBytes = "a.bin"u8.ToArray();
            byte[] pk = new byte[4 + 1 + nameBytes.Length + 8 + 4];
            BinaryPrimitives.WriteInt32LittleEndian(pk.AsSpan(0, 4), 1);
            pk[4] = (byte)nameBytes.Length;
            byte k = (byte)(nameBytes.Length + 1);
            for (int i = 0; i < nameBytes.Length; i++) pk[5 + i] = unchecked((byte)(nameBytes[i] + k--));
            BinaryPrimitives.WriteUInt32BigEndian(pk.AsSpan(10, 4), 18);
            BinaryPrimitives.WriteUInt32BigEndian(pk.AsSpan(14, 4), 4);
            Payload.CopyTo(pk, 18);
            await AssertArchiveAsync("archive.banana.pk", "a.pk", pk, "a.bin", Payload);
        }
        // 8. archive.abogado.dsk (companion .pft/.dsk)
        {
            byte[] pft = new byte[24];
            BinaryPrimitives.WriteUInt16LittleEndian(pft.AsSpan(0, 2), 8);
            BinaryPrimitives.WriteUInt16LittleEndian(pft.AsSpan(2, 2), 16);
            BinaryPrimitives.WriteInt32LittleEndian(pft.AsSpan(4, 4), 1);
            Encoding.ASCII.GetBytes("BACK").CopyTo(pft, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(pft.AsSpan(16, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(pft.AsSpan(20, 4), 4);
            byte[] dsk = new byte[16];
            Payload.CopyTo(dsk, 0);
            var res = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["BACK.dsk"] = dsk });
            await AssertArchiveAsync("archive.abogado.dsk", "BACK.pft", pft, "BACK.kg", Payload, new() { CompanionResolver = res });
        }
    }

    [Fact]
    public async Task BatchBArchivesRoundTrip()
    {
        // 9. archive.kaas.pd
        {
            byte key = 0x12;
            byte[] pd = new byte[0x28 + 4];
            pd[0] = 0x10; pd[1] = key;
            BinaryPrimitives.WriteUInt16LittleEndian(pd.AsSpan(0x10, 2), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(0x20, 4), 0x28);
            BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(0x24, 4), 4);
            for (int i = 0; i < 8; i++)
            {
                int k = i + 14;
                int r = ((k * 0x6B) % (k / 2 + 1)) + key * 0x3B * (k + 11) * (k % (k + 17));
                pd[0x20 + i] = unchecked((byte)(pd[0x20 + i] + r));
            }
            Payload.CopyTo(pd, 0x28);
            await AssertArchiveAsync("archive.kaas.pd", "a.pd", pd, "a#0000.pic", Payload);
        }
        // 10. archive.stack.gpk (both explicit key & companion PE .rsrc)
        {
            byte[] key = "0123456789ABCDEF"u8.ToArray();
            byte[] gpk = BuildStackGpk("s.txt", Payload, key);
            await AssertArchiveAsync("archive.stack.gpk", "data.gpk", gpk, "s.txt", Payload, With("stack_gpk_key", Convert.ToHexString(key)));
            byte[] exe = MakePeHeaderWithRsrc(BuildStackCipherRsrc(key));
            var rsrcRes = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["game.exe"] = exe });
            await AssertArchiveAsync("archive.stack.gpk", "data.gpk", gpk, "s.txt", Payload, new() { CompanionResolver = rsrcRes }, skipTrunc: true);
        }
        // 11. archive.vnengine.axr
        {
            byte[] idxPlain = new byte[16]; // off(4) + size(4) + "a.bin\0"(6) + pad(2)
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(0, 4), 0x20);
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(4, 4), 4);
            Encoding.ASCII.GetBytes("a.bin\0").CopyTo(idxPlain, 8);
            byte[] axr = BuildValidAxr(0x12345678u, idxPlain, Payload);
            await AssertArchiveAsync("archive.vnengine.axr", "a.axr", axr, "a.bin", Payload);
        }
        // 12. archive.aims.pack (raw uncompressed entry)
        {
            byte[] aims = new byte[8 + 0x50 + 4];
            "PACK"u8.CopyTo(aims);
            BinaryPrimitives.WriteInt32LittleEndian(aims.AsSpan(4, 4), 1);
            Encoding.ASCII.GetBytes("a.bin").CopyTo(aims, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(aims.AsSpan(8 + 0x48, 4), 8 + 0x50);
            BinaryPrimitives.WriteUInt32LittleEndian(aims.AsSpan(8 + 0x4C, 4), 4);
            Payload.CopyTo(aims, 8 + 0x50);
            await AssertArchiveAsync("archive.aims.pack", "a.pac", aims, "a.bin", Payload);
        }
        // 13. archive.dac.dpk (with explicit dpk_key1/dpk_key2)
        {
            uint k1 = 65432u, k2 = 1139247708u;
            byte[] nameBytes = "a.bin"u8.ToArray();
            byte[] idxPlain = new byte[4 + 4 + 0x0C + nameBytes.Length + 1];
            BinaryPrimitives.WriteInt32LittleEndian(idxPlain.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(idxPlain.AsSpan(4, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(8, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(12, 4), 4);
            nameBytes.CopyTo(idxPlain, 20);

            int dataOff = 16 + idxPlain.Length;
            byte[] hdr = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0, 4), dataOff);
            for (int i = 0; i < 8; i++) hdr[i] ^= unchecked((byte)(i - 8));
            byte last = hdr[7];

            byte[] idxEnc = (byte[])idxPlain.Clone();
            byte prevLast = last;
            for (int i = 0; i < idxEnc.Length; i++)
            {
                byte plain = idxEnc[i];
                idxEnc[i] = (byte)(plain ^ (byte)(16 + i + prevLast));
                prevLast = idxEnc[i];
            }

            uint hash = 0;
            for (int i = nameBytes.Length - 1; i >= 0; i--)
                hash = unchecked(hash + k1 + k2 * (4u + nameBytes[i]));
            byte[] encData = (byte[])Payload.Clone();
            uint kk = k1;
            for (int i = 0; i < encData.Length; i++)
            {
                encData[i] = (byte)(unchecked((byte)(encData[i] + (byte)hash)) ^ (byte)(kk + (kk >> 8)));
                kk = unchecked(kk + k2);
            }

            byte[] dpk = [.. "DPK\0"u8, 0, 0, 0, 0, .. hdr, .. idxEnc, .. encData];
            var provider = new DictionaryKeyMaterialProvider();
            provider.Set("dpk_key1", k1.ToString());
            provider.Set("dpk_key2", k2.ToString());
            await AssertArchiveAsync("archive.dac.dpk", "a.dpk", dpk, "a.bin", Payload, new() { Keys = provider });
        }
        // 14. archive.gscripter.data (companion .info + data)
        {
            byte[] info = new byte[0x28];
            Encoding.ASCII.GetBytes("g.txt").CopyTo(info, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x20, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x24, 4), 4);
            var res = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["data"] = Payload });
            await AssertArchiveAsync("archive.gscripter.data", "data.info", info, "g.txt", Payload, new() { CompanionResolver = res });
        }
        // 15. archive.maika.bk
        {
            byte[] idxPlain = new byte[4 + 0x110];
            BinaryPrimitives.WriteInt32LittleEndian(idxPlain.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(4, 4), 8);
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(8, 4), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(12, 4), 4);
            Encoding.ASCII.GetBytes("b.txt").CopyTo(idxPlain, 16);
            byte[] packedIdx = PackMaikaBkBits(idxPlain);
            byte[] bk = new byte[12 + packedIdx.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(bk.AsSpan(0, 4), 12);
            BinaryPrimitives.WriteUInt32LittleEndian(bk.AsSpan(4, 4), (uint)packedIdx.Length);
            Payload.CopyTo(bk, 8);
            packedIdx.CopyTo(bk, 12);
            await AssertArchiveAsync("archive.maika.bk", "a.bk", bk, "b.txt", Payload);
        }
        // 16. archive.maika.mk2 (with C1 + LZSS-literal BPR01 exercising MaikaMik.DecodeBpr!)
        {
            byte[] bpr = [.. "BPR01"u8, 1, .. BitConverter.GetBytes(3), 22, 0, .. BitConverter.GetBytes(1), 19, 255];
            byte[] lz = [255, .. bpr[..8], 255, .. bpr[8..16], 255, .. bpr[16..]];
            byte[] entry = new byte[10 + lz.Length];
            "C1"u8.CopyTo(entry);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(2, 4), (uint)lz.Length);
            lz.CopyTo(entry, 10);
            int idxOff = 0x18 + entry.Length;
            byte[] nameBytes = "m.bin"u8.ToArray();
            byte[] idx = new byte[12 + 9 + nameBytes.Length + 4];
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0, 4), 12);
            BinaryPrimitives.WriteUInt16LittleEndian(idx.AsSpan(4, 2), 1);
            int sentinelOff = 12 + 9 + nameBytes.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(6, 4), (uint)sentinelOff);
            BinaryPrimitives.WriteUInt16LittleEndian(idx.AsSpan(10, 2), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(12, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(16, 4), (uint)entry.Length);
            idx[20] = (byte)nameBytes.Length;
            nameBytes.CopyTo(idx, 21);
            BinaryPrimitives.WriteInt32LittleEndian(idx.AsSpan(sentinelOff, 4), -1);
            byte[] mk2 = new byte[idxOff + idx.Length];
            "MK2.0\0"u8.CopyTo(mk2);
            BinaryPrimitives.WriteUInt16LittleEndian(mk2.AsSpan(8, 2), 0x18);
            BinaryPrimitives.WriteUInt32LittleEndian(mk2.AsSpan(0x0A, 4), (uint)idx.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(mk2.AsSpan(0x0E, 4), (uint)idxOff);
            BinaryPrimitives.WriteInt32LittleEndian(mk2.AsSpan(0x12, 4), 1);
            entry.CopyTo(mk2, 0x18);
            idx.CopyTo(mk2, idxOff);
            await AssertArchiveAsync("archive.maika.mk2", "a.mk2", mk2, "m.bin", [22, 22, 22, 19]);
        }
        // 17. archive.primel.pcf
        {
            byte[] idx = new byte[0x80];
            Encoding.ASCII.GetBytes("p.txt").CopyTo(idx, 0);
            BinaryPrimitives.WriteInt64LittleEndian(idx.AsSpan(0x50, 8), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0x58, 4), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0x60, 4), 4);
            byte[] pcf = new byte[0x60 + 4 + idx.Length];
            "PackCode"u8.CopyTo(pcf);
            BinaryPrimitives.WriteInt32LittleEndian(pcf.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteInt64LittleEndian(pcf.AsSpan(0x10, 8), 4 + idx.Length);
            BinaryPrimitives.WriteInt64LittleEndian(pcf.AsSpan(0x28, 8), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(pcf.AsSpan(0x30, 4), (uint)idx.Length);
            Payload.CopyTo(pcf, 0x60);
            idx.CopyTo(pcf, 0x64);
            await AssertArchiveAsync("archive.primel.pcf", "a.pcf", pcf, "p.txt", Payload);
        }
        // 18. archive.techgian.rfil (LCG encrypted index + method 1 XOR 0x7F)
        {
            byte[] rfil = new byte[0x10 + 0x40 + 4];
            "RFIL"u8.CopyTo(rfil);
            BinaryPrimitives.WriteInt32LittleEndian(rfil.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(rfil.AsSpan(12, 4), 1234);
            Encoding.ASCII.GetBytes("t.bin").CopyTo(rfil, 0x10);
            BinaryPrimitives.WriteUInt32LittleEndian(rfil.AsSpan(0x10 + 0x34, 4), 0x50);
            BinaryPrimitives.WriteUInt32LittleEndian(rfil.AsSpan(0x10 + 0x38, 4), 4);
            BinaryPrimitives.WriteInt32LittleEndian(rfil.AsSpan(0x10 + 0x3C, 4), 1);
            uint state = 0;
            for (int i = 0; i < 0x40; i++)
            {
                state = unchecked(state * 214013u + 2531011u);
                rfil[0x10 + i] ^= (byte)((state >> 16) & 0x7FFF);
            }
            for (int i = 0; i < 4; i++) rfil[0x50 + i] = (byte)(Payload[i] ^ 0x7F);
            await AssertArchiveAsync("archive.techgian.rfil", "a.bin", rfil, "t.bin", Payload);
        }
        // 19. archive.triangle.cgf (2 raw IAF entries)
        {
            byte[] cgf = new byte[4 + 0x28 + 8];
            BinaryPrimitives.WriteInt32LittleEndian(cgf.AsSpan(0, 4), 2);
            Encoding.ASCII.GetBytes("a.iaf").CopyTo(cgf, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(cgf.AsSpan(4 + 0x10, 4), 0x2Cu | 0x40000000u);
            Encoding.ASCII.GetBytes("b.iaf").CopyTo(cgf, 4 + 0x14);
            BinaryPrimitives.WriteUInt32LittleEndian(cgf.AsSpan(4 + 0x24, 4), 0x30u | 0x40000000u);
            Payload.CopyTo(cgf, 0x2C);
            Payload.CopyTo(cgf, 0x30);
            var fmt = Assert.IsAssignableFrom<IArchiveFormat>(Wave2Formats["archive.triangle.cgf"]);
            using var s = new MemoryBinarySource(cgf);
            Assert.True(fmt.Probe("a.cgf", s, Default.Limits).IsMatch);
            var opened = await fmt.OpenAsync("a.cgf", s, Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var session = opened.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
            Assert.Equal(2, entries.Count);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await fmt.OpenAsync("a.cgf", s, new() { CancellationToken = new(true) }));
        }
        // 20. archive.nekosdk.pak (NEKOPACK4A)
        {
            byte[] nameBytes = "n.bin\0"u8.ToArray();
            int key = nameBytes.Sum(b => (int)(sbyte)b);
            using var zms = new MemoryStream();
            using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, true)) zs.Write(Payload);
            byte[] z = zms.ToArray();
            byte[] entryData = new byte[z.Length + 4];
            z.CopyTo(entryData, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(entryData.AsSpan(z.Length, 4), 4);
            uint eKey = (uint)entryData.Length / 8 + 0x22;
            for (int i = 0; i < 4; i++) { entryData[i] ^= (byte)eKey; eKey <<= 3; }

            uint indexSize = (uint)(4 + nameBytes.Length + 8);
            byte[] pak = new byte[0x0E + indexSize + entryData.Length];
            "NEKOPACK4A"u8.CopyTo(pak);
            BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(0x0A, 4), indexSize);
            BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(0x0E, 4), (uint)nameBytes.Length);
            nameBytes.CopyTo(pak, 0x12);
            BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(0x12 + nameBytes.Length, 4), (uint)(0x0E + indexSize) ^ unchecked((uint)key));
            BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(0x12 + nameBytes.Length + 4, 4), (uint)entryData.Length ^ unchecked((uint)key));
            entryData.CopyTo(pak, (int)(0x0E + indexSize));
            await AssertArchiveAsync("archive.nekosdk.pak", "a.pak", pak, "n.bin", Payload);
        }
        // 21. archive.livemaker.vf (standalone + PE overlay + .001 multi-part)
        {
            byte[] vf = BuildLiveMakerVf("v.txt", Payload);
            await AssertArchiveAsync("archive.livemaker.vf", "a.vf", vf, "v.txt", Payload);
            byte[] exe = MakePeHeaderWithRsrc([0], vf);
            await AssertArchiveAsync("archive.livemaker.vf", "game.exe", exe, "v.txt", Payload, skipTrunc: true);
            byte[] vfHead = BuildLiveMakerVf("m.txt", Payload, dataOffsetOverride: 100);
            byte[] paddedHead = new byte[100];
            vfHead.CopyTo(paddedHead, 0);
            var partRes = new MapResolver(new(StringComparer.OrdinalIgnoreCase) { ["a.001"] = Payload });
            await AssertArchiveAsync("archive.livemaker.vf", "a.dat", paddedHead, "m.txt", Payload, new() { CompanionResolver = partRes }, skipTrunc: true);
        }
    }

    private static byte[] BuildValidAxr(uint h8, byte[] idxPlain, byte[] payload)
    {
        uint magic = 0x65525841u;
        uint t = AxrMutate(AxrMutate(h8 ^ magic));
        uint key = t ^ (uint)idxPlain.Length;
        byte[] hdr = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), magic);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), key);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), h8);
        byte checksum = hdr[4];
        for (int i = 1; i < 8; i++)
            checksum ^= Wave2.RotR8(hdr[4 + i], i);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), checksum ^ AxrMutate(t));

        byte[] idxEnc = (byte[])idxPlain.Clone();
        AxrCrypt(idxEnc, (uint)idxPlain.Length, idxEnc.Length);
        byte[] keyTable = new byte[0x400];
        AxrCrypt(keyTable, key, keyTable.Length);
        byte[] encPayload = (byte[])payload.Clone();
        for (int i = 0; i < encPayload.Length; i++) encPayload[i] ^= keyTable[i & 0x3FF];
        return [.. hdr, .. idxEnc, .. encPayload];
    }

    [Fact]
    public void Wave2DisambiguationAndFalsePositiveChecks()
    {
        using var provider = GalForgeServices.BuildServiceProvider();
        var registry = provider.GetRequiredService<FormatRegistry>();

        // 1. OtemotoMag vs BananaMag ("MAKI02")
        byte[] palGrb = new byte[16 * 3];
        byte[] maki = MakeOtemotoMag(8, 1, 4, palGrb, new byte[4]);
        using (var s = new MemoryBinarySource(maki))
        {
            Assert.Equal("image.otemoto.mag", registry.MatchImage("a.mag", s, Default.Limits)?.Decoder.FormatId);
            Assert.False(Wave2Formats["image.banana.mag"].Probe("a.mag", s, Default.Limits).IsMatch);
        }

        // 2. BlackCycVpk rejects Tanaka VPK0/VPK1
        foreach (string sig in new[] { "VPK0", "VPK1" })
        {
            byte[] vpk = new byte[0x60];
            Encoding.ASCII.GetBytes(sig).CopyTo(vpk, 0);
            using var s = new MemoryBinarySource(vpk);
            Assert.False(Wave2Formats["archive.blackcyc.vpk"].Probe("a.vpk", s, Default.Limits).IsMatch);
        }

        // 3. MebiusMcg vs Fc01Mcg ("MCG ")
        byte[] fc01Mcg = new byte[0x40];
        "MCG "u8.CopyTo(fc01Mcg);
        using (var s = new MemoryBinarySource(fc01Mcg))
            Assert.False(Wave2Formats["image.mebius.mcg"].Probe("a.mcg", s, Default.Limits).IsMatch);

        // 4. AbogadoKg vs InterheartKg ("GCGK")
        byte[] gcgk = new byte[0x40];
        "GCGK"u8.CopyTo(gcgk);
        using (var s = new MemoryBinarySource(gcgk))
            Assert.False(Wave2Formats["image.abogado.kg"].Probe("a.kg", s, Default.Limits).IsMatch);

        // 5. NekoSdkPak vs NekoPack
        byte[] nekoOld = new byte[0x40];
        "NEKOPACK"u8.CopyTo(nekoOld);
        using (var s = new MemoryBinarySource(nekoOld))
            Assert.False(Wave2Formats["archive.nekosdk.pak"].Probe("a.pak", s, Default.Limits).IsMatch);

        // 6. AimsPack vs AdvDxPkd vs HcSystemPak
        byte[] aims = new byte[8 + 0x50 + 4];
        "PACK"u8.CopyTo(aims);
        BinaryPrimitives.WriteInt32LittleEndian(aims.AsSpan(4, 4), 1);
        Encoding.ASCII.GetBytes("a.bin").CopyTo(aims, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(aims.AsSpan(8 + 0x48, 4), 8 + 0x50);
        BinaryPrimitives.WriteUInt32LittleEndian(aims.AsSpan(8 + 0x4C, 4), 4);
        using (var s = new MemoryBinarySource(aims))
            Assert.Equal("archive.aims.pack", registry.MatchArchive("a.pac", s, Default.Limits)?.Format.FormatId);

        // 7. Standard BMP must NOT match UGosBmpImage
        byte[] bmp = Make1x1Bmp(1, 2, 3);
        using (var s = new MemoryBinarySource(bmp))
            Assert.NotEqual("image.ugos.bmp", registry.MatchImage("a.bmp", s, Default.Limits)?.Decoder.FormatId);

        // 8. Plain TXT must NOT match UGosTxtImage
        byte[] plainTxt = "Hello, this is ordinary text.\r\n"u8.ToArray();
        using (var s = new MemoryBinarySource(plainTxt))
            Assert.Null(registry.MatchImage("readme.txt", s, Default.Limits));

        // 9. Standard WAV must NOT match MebiusKoeAudio (on .wav)
        byte[] wav = ClassicWavHelper.CreatePcmWav([1, 2, 3, 4], 22050, 1, 16, 1024);
        using (var s = new MemoryBinarySource(wav))
            Assert.NotEqual("audio.mebius.koe", registry.MatchAudio("a.wav", s, Default.Limits)?.Decoder.FormatId);
    }
}
