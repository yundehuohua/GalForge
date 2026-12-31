using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch2Tests
{
    private static readonly byte[] Payload = "GALFORGE_WAVE3B2_OK"u8.ToArray();
    private static readonly OperationContext Default = new();

    private static readonly string[] AllTrack2Ids =
    [
        // Magic archives (19)
        "archive.lambda.lax",
        "archive.slg.szs",
        "archive.ail.lnk2",
        "archive.artdink.dat",
        "archive.daisystem.pac",
        "archive.livemaker.galx",
        "archive.palmtree.ar",
        "archive.pandora.pbx",
        "archive.emonengine.eme",
        "archive.littlewitch.repipack",
        "archive.microvision.arc1",
        "archive.scrplayer.pak",
        "archive.tanaka.arcg",
        "archive.tanaka.smv",
        "archive.tanukisoft.tac",
        "archive.csware.arc2",
        "archive.csware.pcs",
        "archive.mnp.mma",
        "archive.mokopro.nnnn",
        // Structural archives (9)
        "archive.nekosdk.dat",
        "archive.umesoft.pk",
        "archive.valkyria.dat",
        "archive.ail.dat",
        "archive.ankh.grp",
        "archive.headlock.dat",
        "archive.eternity.miris",
        "archive.sideb.dat",
        "archive.fog.dat",
        // Images (18)
        "image.lambda.cls",
        "image.slg.alb",
        "image.slg.tig",
        "image.slg.tic",
        "image.slg.tim",
        "image.valkyria.mg2",
        "image.ice.ibm",
        "image.livemaker.galx",
        "image.pandora.xl24",
        "image.eternity.sgf",
        "image.ism.isg",
        "image.scrplayer.img2",
        "image.scrplayer.img",
        "image.tanaka.bc",
        "image.csware.b5",
        "image.csware.bpc",
        "image.csware.gdt",
        "image.mokopro.nnnn",
        // Audio (1)
        "audio.mokopro.nnnn",
    ];

    private static readonly Dictionary<string, IFormatProbe> Track2Formats = CollectTrack2();

    private static Dictionary<string, IFormatProbe> CollectTrack2()
    {
        var all = new List<IFormatProbe>();
        ClassicLongTailWave3Batch2Registration.RegisterMagic(all.Add);
        ClassicLongTailWave3Batch2Registration.RegisterStructural(all.Add);
        ClassicLongTailWave3Batch2Registration.RegisterImages(all.Add);
        ClassicLongTailWave3Batch2Registration.RegisterAudio(all.Add);
        return all.ToDictionary(p => p.FormatId, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class DictResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context)
        {
            if (files.TryGetValue(relativePath, out byte[]? exact))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(exact)));
            string name = Path.GetFileName(relativePath);
            foreach (var kv in files)
                if (Path.GetFileName(kv.Key).Equals(name, StringComparison.OrdinalIgnoreCase))
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(kv.Value)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, relativePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePrefix, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<string> list = files.Keys.ToList();
            return ValueTask.FromResult(list);
        }
    }

    private static byte[] ZlibCompress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data);
        return ms.ToArray();
    }

    private static byte[] DeflateCompress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var d = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            d.Write(data);
        return ms.ToArray();
    }

    // Standard Okumura literal-only LZSS (MSB/LSB selectable).
    private static byte[] EncodeLzssLiterals(ReadOnlySpan<byte> data, bool msbFirst = false, bool invertFlags = false)
    {
        var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += 8)
        {
            int count = Math.Min(8, data.Length - i);
            byte flag = 0;
            for (int b = 0; b < count; b++)
                flag |= (byte)(msbFirst ? (0x80 >> b) : (1 << b));
            if (invertFlags) flag = (byte)~flag;
            ms.WriteByte(flag);
            ms.Write(data.Slice(i, count));
        }
        return ms.ToArray();
    }

    private static byte[] EncodeBlowfishLe(byte[] key, byte[] plain)
    {
        var bf = MinoriPazArchiveFormat.CreateLittleEndianBlowfish(key, forEncryption: true);
        byte[] buf = (byte[])plain.Clone();
        MinoriPazArchiveFormat.TransformBlowfishLe(bf, buf);
        return buf;
    }

    private static byte[] EncryptRijndael256Cbc(byte[] plain, byte[] key32, byte[] iv32)
    {
        int aligned = (plain.Length + 31) & ~31;
        byte[] padded = new byte[aligned];
        plain.CopyTo(padded, 0);
        var engine = new CbcBlockCipher(new RijndaelEngine(256));
        engine.Init(forEncryption: true, new ParametersWithIV(new KeyParameter(key32), iv32));
        byte[] output = new byte[aligned];
        for (int i = 0; i < aligned; i += 32)
            engine.ProcessBlock(padded, i, output, i);
        return output;
    }

    private static async Task<Dictionary<string, byte[]>> OpenAndExtractAllAsync(
        string formatId, string fileName, byte[] data, OperationContext? ctx = null, bool skipTrunc = false)
    {
        ctx ??= Default;
        var archive = (IArchiveFormat)Track2Formats[formatId];
        using (var probeSrc = new MemoryBinarySource(data))
        {
            var probe = archive.Probe(fileName, probeSrc, ctx.Limits);
            Assert.True(probe.IsMatch, $"{formatId} failed positive probe for {fileName}");
        }

        if (!skipTrunc && data.Length > 8)
        {
            byte[] trunc = data[..(data.Length / 2)];
            using var truncSrc = new MemoryBinarySource(trunc);
            if (archive.Probe(fileName, truncSrc, ctx.Limits).IsMatch)
            {
                var tr = await archive.OpenAsync(fileName, truncSrc, ctx);
                if (tr.IsSuccess)
                {
                    await using var ts = tr.Value;
                    await foreach (var e in ts.EnumerateEntriesAsync(ctx))
                    {
                        var er = await ts.OpenEntrySourceAsync(e.Id, ctx);
                        if (er.IsSuccess)
                        {
                            using var es = er.Value;
                            Assert.True(es.Length >= 0);
                        }
                    }
                }
            }
        }

        var openResult = await archive.OpenAsync(fileName, new MemoryBinarySource(data), ctx);
        Assert.True(openResult.IsSuccess, $"{formatId} OpenAsync failed: {openResult.Error?.Message}");
        await using var session = openResult.Value;
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        await foreach (var entry in session.EnumerateEntriesAsync(ctx))
        {
            var er = await session.OpenEntrySourceAsync(entry.Id, ctx);
            Assert.True(er.IsSuccess, $"{formatId} failed to extract '{entry.NormalizedPath}': {er.Error?.Message}");
            using var src = er.Value;
            map[entry.NormalizedPath] = src.ReadBytesAt(0, (int)src.Length);
        }
        Assert.NotEmpty(map);
        return map;
    }

    private static async Task AssertSingleEntryAsync(
        string formatId, string fileName, byte[] data, string expectedEntry, byte[] expectedBytes,
        OperationContext? ctx = null, bool skipTrunc = false)
    {
        var files = await OpenAndExtractAllAsync(formatId, fileName, data, ctx, skipTrunc);
        Assert.True(files.ContainsKey(expectedEntry),
            $"{formatId}: expected '{expectedEntry}', got [{string.Join(", ", files.Keys)}]");
        Assert.Equal(expectedBytes, files[expectedEntry]);
    }

    [Fact]
    public void RegistryUniquenessAndNonHijacking()
    {
        Assert.Equal(47, AllTrack2Ids.Length);
        Assert.Equal(47, AllTrack2Ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(47, Track2Formats.Count);

        var registry = new FormatRegistry();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new List<string>();
        void Track(string id)
        {
            if (!ids.Add(id)) duplicates.Add(id);
        }

        ClassicEngineRegistration.Register(
            a => { Track(a.FormatId); registry.AddArchiveFormat(a); },
            i => { Track(i.FormatId); registry.AddImageDecoder(i); },
            s => { Track(s.FormatId); registry.AddSpriteMetadataReader(s); },
            au => { Track(au.FormatId); registry.AddAudioDecoder(au); },
            t => { Track(t.FormatId); registry.AddTextDecoder(t); },
            an => { Track(an.FormatId); registry.AddAnimationProvider(an); });

        Assert.Empty(duplicates);
        foreach (string id in AllTrack2Ids)
            Assert.Contains(id, ids);

        // Non-hijacking checks:
        // 1. Standard PK ZIP must never match PalmTree AR.
        byte[] stdZip;
        using (var zms = new MemoryStream())
        {
            using (var za = new ZipArchive(zms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var ze = za.CreateEntry("hello.txt");
                using var zs = ze.Open();
                zs.Write(Payload);
            }
            stdZip = zms.ToArray();
        }
        using (var s = new MemoryBinarySource(stdZip))
        {
            Assert.False(Track2Formats["archive.palmtree.ar"].Probe("test.arc", s, Default.Limits).IsMatch);
            Assert.Equal("archive.zip", registry.MatchArchive("test.zip", s, Default.Limits)?.Format.FormatId);
        }

        // 2. Succubus ARC1 must never match MicroVision ARC1.
        byte[] succubus = new byte[16 + 24 + 4];
        "ARC1"u8.CopyTo(succubus);
        BinaryPrimitives.WriteInt32LittleEndian(succubus.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(succubus.AsSpan(8, 4), 16);
        "a.bin"u8.CopyTo(succubus.AsSpan(16));
        BinaryPrimitives.WriteUInt32LittleEndian(succubus.AsSpan(16 + 16, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(succubus.AsSpan(16 + 20, 4), 40);
        Payload[..4].CopyTo(succubus, 40);
        using (var s = new MemoryBinarySource(succubus))
        {
            Assert.False(Track2Formats["archive.microvision.arc1"].Probe("a.arc", s, Default.Limits).IsMatch);
            Assert.Equal("archive.succubus.arc1", registry.MatchArchive("a.arc", s, Default.Limits)?.Format.FormatId);
        }

        // 3. AST ARC1 must never match MicroVision ARC1.
        byte[] ast = new byte[32];
        "ARC1"u8.CopyTo(ast);
        BinaryPrimitives.WriteInt32LittleEndian(ast.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ast.AsSpan(8, 4), 24);
        ast[16] = 5;
        "a.txt"u8.CopyTo(ast.AsSpan(17));
        using (var s = new MemoryBinarySource(ast))
            Assert.False(Track2Formats["archive.microvision.arc1"].Probe("a.arc", s, Default.Limits).IsMatch);

        // 4. Random .dat / standard media must not match any Track 2 format.
        byte[] noise = new byte[512];
        new Random(12345).NextBytes(noise);
        using (var s = new MemoryBinarySource(noise))
        {
            foreach (var p in Track2Formats.Values)
                Assert.False(p.Probe("random.dat", s, Default.Limits).IsMatch, $"{p.FormatId} falsely matched random.dat");
        }
        byte[] png = Make1x1Png(10, 20, 30, 255);
        using (var s = new MemoryBinarySource(png))
        {
            foreach (var p in Track2Formats.Values)
                Assert.False(p.Probe("a.png", s, Default.Limits).IsMatch, $"{p.FormatId} falsely matched PNG");
        }
        byte[] wav = ClassicWavHelper.CreatePcmWav([1, 2, 3, 4], 22050, 1, 16, 1024);
        using (var s = new MemoryBinarySource(wav))
        {
            foreach (var p in Track2Formats.Values)
                Assert.False(p.Probe("a.wav", s, Default.Limits).IsMatch, $"{p.FormatId} falsely matched WAV");
        }
    }

    [Fact]
    public async Task AllTrack2ArchivesRoundTripAndValidate()
    {
        // 1. archive.lambda.lax (LZSS + Huffman chunks)
        {
            byte[] lzChunk = BuildLaxChunk((byte)'1', EncodeLzssLiterals(Payload), Payload.Length);
            byte[] huffPayload = BuildLaxHuffmanChunk(Payload);
            byte[] indexPlain = new byte[0x128 * 2];
            "$LapF__"u8.CopyTo(indexPlain);
            BinaryPrimitives.WriteUInt32LittleEndian(indexPlain.AsSpan(0x10, 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(indexPlain.AsSpan(0x14, 4), (uint)lzChunk.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(indexPlain.AsSpan(0x18, 4), 0);
            "a.bin"u8.CopyTo(indexPlain.AsSpan(0x24));

            "$LapF__"u8.CopyTo(indexPlain.AsSpan(0x128));
            BinaryPrimitives.WriteUInt32LittleEndian(indexPlain.AsSpan(0x128 + 0x10, 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(indexPlain.AsSpan(0x128 + 0x14, 4), (uint)huffPayload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(indexPlain.AsSpan(0x128 + 0x18, 4), (uint)lzChunk.Length);
            "b.bin"u8.CopyTo(indexPlain.AsSpan(0x128 + 0x24));

            byte[] packedIdx = BuildLaxChunk((byte)'0', indexPlain, indexPlain.Length);
            byte[] footer = new byte[0x28];
            "$LapI__"u8.CopyTo(footer);
            BinaryPrimitives.WriteInt32LittleEndian(footer.AsSpan(8, 4), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(0x0C, 4), (uint)(8 + lzChunk.Length + huffPayload.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(0x10, 4), (uint)indexPlain.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(0x14, 4), (uint)packedIdx.Length);
            byte[] lax = [.. "$LapH__\0"u8.ToArray(), .. lzChunk, .. huffPayload, .. packedIdx, .. footer];
            var files = await OpenAndExtractAllAsync("archive.lambda.lax", "t.lax", lax);
            Assert.Equal(Payload, files["a.bin"]);
            Assert.Equal(Payload, files["b.bin"]);
        }

        // 2. archive.nekosdk.dat (raw + LZSS)
        {
            byte[] packed = EncodeLzssLiterals(Payload);
            byte[] dat = new byte[0x8C * 3 + Payload.Length + packed.Length];
            uint baseOff = 0x8C * 3;
            "raw.bin"u8.CopyTo(dat);
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(0x80, 4), 0u ^ 0xCACACAu);
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(0x84, 4), (uint)Payload.Length ^ 0xCACACAu);
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(0x88, 4), baseOff ^ 0xCACACAu);

            "lz.bin"u8.CopyTo(dat.AsSpan(0x8C));
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(0x8C + 0x80, 4), (uint)Payload.Length ^ 0xCACACAu);
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(0x8C + 0x84, 4), (uint)packed.Length ^ 0xCACACAu);
            BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(0x8C + 0x88, 4), (baseOff + (uint)Payload.Length) ^ 0xCACACAu);

            Payload.CopyTo(dat, (int)baseOff);
            packed.CopyTo(dat, (int)baseOff + Payload.Length);
            var files = await OpenAndExtractAllAsync("archive.nekosdk.dat", "t.dat", dat);
            Assert.Equal(Payload, files["raw.bin"]);
            Assert.Equal(Payload, files["lz.bin"]);
        }

        // 3. archive.slg.szs
        {
            byte[] szs = new byte[0x10 + 0x110 + Payload.Length];
            "SZS100__"u8.CopyTo(szs);
            BinaryPrimitives.WriteInt32LittleEndian(szs.AsSpan(0x0C, 4), 1);
            "dir;file.txt"u8.CopyTo(szs.AsSpan(0x10));
            BinaryPrimitives.WriteInt64LittleEndian(szs.AsSpan(0x110, 8), 0x120);
            BinaryPrimitives.WriteUInt32LittleEndian(szs.AsSpan(0x118, 4), (uint)Payload.Length);
            for (int i = 0; i < Payload.Length; i++) szs[0x120 + i] = (byte)(Payload[i] ^ 0x90);
            await AssertSingleEntryAsync("archive.slg.szs", "t.szs", szs, "dir/file.txt", Payload);
        }

        // 4. archive.umesoft.pk (raw + packed .scr XOR 0x42)
        {
            byte[] scrXor = Payload.Select(b => (byte)(b ^ 0x42)).ToArray();
            byte[] scrLz = EncodeLzssLiterals(scrXor, msbFirst: true, invertFlags: true);
            byte[] scrBlk = new byte[4 + scrLz.Length];
            BinaryPrimitives.WriteInt32LittleEndian(scrBlk.AsSpan(0, 4), scrXor.Length);
            scrLz.CopyTo(scrBlk, 4);

            var idx = new MemoryStream();
            void WriteRec(string n, uint off, uint sz)
            {
                byte[] nb = Encoding.ASCII.GetBytes(n);
                idx.WriteByte((byte)nb.Length);
                idx.Write(nb);
                idx.Write(new byte[6]);
                Span<byte> t = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(t[..4], sz);
                BinaryPrimitives.WriteUInt32LittleEndian(t[4..], off);
                idx.Write(t);
            }
            WriteRec("a.bin", 0, (uint)Payload.Length);
            WriteRec("b.scr", (uint)Payload.Length, (uint)scrBlk.Length);
            byte[] idxBytes = idx.ToArray();
            byte[] footer = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(footer, (uint)idxBytes.Length);
            byte[] pk = [.. Payload, .. scrBlk, .. idxBytes, .. footer];
            var files = await OpenAndExtractAllAsync("archive.umesoft.pk", "t.pk", pk);
            Assert.Equal(Payload, files["a.bin"]);
            Assert.Equal(Payload, files["b.scr"]);
        }

        // 5. archive.valkyria.dat (v0, v1 encrypted, v1 system.dat)
        {
            byte[] v0 = new byte[4 + 0x10C + Payload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(v0, 0x10C);
            "v0.txt"u8.CopyTo(v0.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(v0.AsSpan(4 + 0x104, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(v0.AsSpan(4 + 0x108, 4), (uint)Payload.Length);
            Payload.CopyTo(v0, 4 + 0x10C);
            await AssertSingleEntryAsync("archive.valkyria.dat", "t.dat", v0, "v0.txt", Payload);

            byte[] v1Idx = new byte[0x10C];
            "v1.txt"u8.CopyTo(v1Idx);
            BinaryPrimitives.WriteUInt32LittleEndian(v1Idx.AsSpan(0x104, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(v1Idx.AsSpan(0x108, 4), (uint)Payload.Length);
            byte[] v1EncIdx = ValkyriaEncryptIndex(v1Idx, 0x627e907b, 7, 0xe1da85e3, 3, 0x10C);
            byte[] v1Enc = [.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(0x10Cu), .. v1EncIdx, .. Payload];
            await AssertSingleEntryAsync("archive.valkyria.dat", "t.dat", v1Enc, "v1.txt", Payload);

            byte[] sysDat = new byte[0x10E + 260];
            "MYGAME"u8.CopyTo(sysDat.AsSpan(0x10E));
            byte[] arcKey = ValkyriaCrypto.ComputeNameKey(sysDat.AsSpan(0x10E, 260));
            byte[] v1SysIdx = new byte[0x10C];
            "sys.txt"u8.CopyTo(v1SysIdx);
            uint ek = ValkyriaCrypto.GetEntryKey(arcKey, v1SysIdx.AsSpan(0, 0x104));
            BinaryPrimitives.WriteUInt32LittleEndian(v1SysIdx.AsSpan(0x104, 4), 0u ^ ek);
            BinaryPrimitives.WriteUInt32LittleEndian(v1SysIdx.AsSpan(0x108, 4), (uint)Payload.Length ^ ek);
            byte[] v1Sys = [.. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(0x10Cu), .. v1SysIdx, .. Payload];
            var sysCtx = new OperationContext { CompanionResolver = new DictResolver(new() { ["system.dat"] = sysDat }) };
            await AssertSingleEntryAsync("archive.valkyria.dat", "t.dat", v1Sys, "sys.txt", Payload, sysCtx, skipTrunc: true);
        }

        // 6. archive.ail.dat & 7. archive.ail.lnk2
        {
            byte[] ogg = [.. "OggS"u8.ToArray(), .. new byte[12]];
            byte[] e0 = [.. BitConverter.GetBytes(0u), .. ogg];
            byte[] lz = EncodeLzssLiterals(Payload, invertFlags: true);
            byte[] e1 = [1, 0, .. BitConverter.GetBytes((uint)Payload.Length), .. lz];
            byte[] dat = [.. BitConverter.GetBytes(2), .. BitConverter.GetBytes((uint)e0.Length), .. BitConverter.GetBytes((uint)e1.Length), .. e0, .. e1];
            var f1 = await OpenAndExtractAllAsync("archive.ail.dat", "a.dat", dat);
            Assert.Equal(ogg, f1["a#00000.ogg"]);
            Assert.Equal(Payload, f1["a#00001.bin"]);

            byte[] lnk2 = [.. "LNK2"u8.ToArray(), .. BitConverter.GetBytes(1), .. BitConverter.GetBytes((uint)e0.Length), .. BitConverter.GetBytes((uint)e1.Length), .. e0, .. e1];
            var f2 = await OpenAndExtractAllAsync("archive.ail.lnk2", "a.dat", lnk2);
            Assert.Equal(ogg, f2["a#00000.ogg"]);
            Assert.Equal(Payload, f2["a#00001.bin"]);
        }

        // 8. archive.ankh.grp (TPW + zfd + OggS + raw PNG)
        {
            byte[] tpw = BuildTpw(Payload);
            byte[] z = ZlibCompress(Payload);
            byte[] zfd = [.. "zfd "u8.ToArray(), .. BitConverter.GetBytes((uint)Payload.Length), .. z];
            byte[] ogg = [.. "OggS"u8.ToArray(), .. new byte[8]];
            byte[] eOgg = [0, 0, 0, 0, .. ogg];
            uint off0 = 16;
            uint off1 = off0 + (uint)tpw.Length;
            uint off2 = off1 + (uint)zfd.Length;
            uint off3 = off2 + (uint)eOgg.Length;
            byte[] grp = [.. BitConverter.GetBytes(off0), .. BitConverter.GetBytes(off1), .. BitConverter.GetBytes(off2), .. BitConverter.GetBytes(off3),
                .. tpw, .. zfd, .. eOgg];
            var files = await OpenAndExtractAllAsync("archive.ankh.grp", "g.grp", grp);
            Assert.Equal(Payload, files["g#0000.bin"]);
            Assert.Equal(Payload, files["g#0001.tga"]);
            Assert.Equal(ogg, files["g#0002.ogg"]);
        }

        // 9. archive.artdink.dat (Table2 + FSTS + ARZ1)
        {
            byte[] arz1 = [.. "ARZ1"u8.ToArray(), .. BitConverter.GetBytes((uint)Payload.Length),
                .. EncodeLzssLiterals(Payload).Select(b => (byte)(b ^ 0x72)).ToArray()];
            var ms = new MemoryStream();
            ms.Write(new byte[0x28]);
            long tbl2Off = ms.Position;
            byte[] rec = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0, 4), 0); // file
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(4, 4), 0); // nameOff
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x0C, 4), 0x80);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x10, 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x14, 4), (uint)arz1.Length);
            ms.Write(rec);
            long poolOff = ms.Position;
            ms.Write("sub.bin\0"u8);
            while (ms.Position < 0x80) ms.WriteByte(0);
            arz1.CopyTo(new byte[arz1.Length], 0);
            ms.Write(arz1);
            byte[] art = ms.ToArray();
            "PIDX"u8.CopyTo(art);
            BinaryPrimitives.WriteUInt32LittleEndian(art.AsSpan(0x0C, 4), (uint)tbl2Off);
            BinaryPrimitives.WriteUInt32LittleEndian(art.AsSpan(0x10, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(art.AsSpan(0x20, 4), (uint)poolOff);
            await AssertSingleEntryAsync("archive.artdink.dat", "a.dat", art, "sub.bin", Payload);
        }

        // 10. archive.daisystem.pac (HA0 codes 2+3+4)
        {
            byte[] ha0Payload = BuildHa0Raw(Payload);
            byte[] idxPlain = [.. "a.bin,"u8.ToArray(), 0, 0, 0, 0, 0];
            uint dataOff = (uint)(0x16 + idxPlain.Length);
            BinaryPrimitives.WriteUInt32BigEndian(idxPlain.AsSpan(6, 4), dataOff);
            for (int i = 0; i < idxPlain.Length; i++) idxPlain[i] = unchecked((byte)(idxPlain[i] + i + 0x28));
            byte[] pac = new byte[0x16 + idxPlain.Length + ha0Payload.Length];
            "DAI_SYSTEM_01000"u8.CopyTo(pac);
            BinaryPrimitives.WriteUInt16BigEndian(pac.AsSpan(0x10, 2), 1);
            BinaryPrimitives.WriteUInt32BigEndian(pac.AsSpan(0x12, 4), (uint)idxPlain.Length);
            idxPlain.CopyTo(pac, 0x16);
            ha0Payload.CopyTo(pac, (int)dataOff);
            await AssertSingleEntryAsync("archive.daisystem.pac", "d.pac", pac, "a.bin", Payload);
        }

        // 11. archive.headlock.dat (layout 1 + XOR checksum + LZSS)
        {
            byte[] lz = EncodeLzssLiterals(Payload);
            byte[] dataBlk = BuildHeadlockBlock(Payload.Length, lz, checksum: 0x01020304u);
            byte[] nameBytes = "h.txt"u8.ToArray();
            var idxMs = new MemoryStream();
            idxMs.Write(BitConverter.GetBytes((uint)nameBytes.Length));
            idxMs.Write(BitConverter.GetBytes(0u));
            idxMs.Write(nameBytes);
            idxMs.WriteByte(0);
            byte[] idxPlain = idxMs.ToArray();
            byte[] idxBlk = BuildHeadlockBlock(idxPlain.Length, idxPlain, checksum: 0u);
            byte[] hl = [.. idxBlk, .. dataBlk];
            await AssertSingleEntryAsync("archive.headlock.dat", "data01.dat", hl, "h.txt", Payload);
        }

        // 12. archive.livemaker.galx (multi-frame)
        {
            byte[] galx = BuildGalX200(frameCount: 2, 1, 1, 24, comp: 0, [0xFF, 0x00, 0x00]);
            var frames = await OpenAndExtractAllAsync("archive.livemaker.galx", "anim.gal", galx);
            Assert.Equal(2, frames.Count);
            Assert.True(frames["anim#0000.png"].AsSpan(0, 4).SequenceEqual([(byte)0x89, (byte)'P', (byte)'N', (byte)'G']));
            Assert.True(frames["anim#0001.png"].AsSpan(0, 4).SequenceEqual([(byte)0x89, (byte)'P', (byte)'N', (byte)'G']));
        }

        // 13. archive.palmtree.ar (Store + Deflate)
        {
            byte[] ar = BuildPalmTreeAr([("s.txt", Payload, false), ("d.txt", Payload, true)]);
            var files = await OpenAndExtractAllAsync("archive.palmtree.ar", "t.arc", ar);
            Assert.Equal(Payload, files["s.txt"]);
            Assert.Equal(Payload, files["d.txt"]);
        }

        // 14. archive.pandora.pbx (raw + MvDc literal)
        {
            byte[] mvdc = new byte[0x10 + 2 + Payload.Length];
            "MvDc"u8.CopyTo(mvdc);
            BinaryPrimitives.WriteInt32LittleEndian(mvdc.AsSpan(8, 4), Payload.Length);
            mvdc[0x10] = Payload[0];
            mvdc[0x11] = (byte)(Payload.Length - 2); // literal count = ctl + 1
            Payload.AsSpan(1).CopyTo(mvdc.AsSpan(0x12));
            uint firstOff = 0x10 + 0x10 * 2;
            byte[] pbx = new byte[firstOff + Payload.Length + mvdc.Length];
            "Pandora.box\0"u8.CopyTo(pbx);
            BinaryPrimitives.WriteUInt32LittleEndian(pbx.AsSpan(0x0C, 4), firstOff);
            "raw.bin"u8.CopyTo(pbx.AsSpan(0x10));
            BinaryPrimitives.WriteUInt32LittleEndian(pbx.AsSpan(0x1C, 4), firstOff + (uint)Payload.Length);
            "mv.bin"u8.CopyTo(pbx.AsSpan(0x20));
            BinaryPrimitives.WriteUInt32LittleEndian(pbx.AsSpan(0x2C, 4), (uint)pbx.Length);
            Payload.CopyTo(pbx, (int)firstOff);
            mvdc.CopyTo(pbx, (int)firstOff + Payload.Length);
            var files = await OpenAndExtractAllAsync("archive.pandora.pbx", "p.pbx", pbx);
            Assert.Equal(Payload, files["raw.bin"]);
            Assert.Equal(Payload, files["mv.bin"]);
        }

        // 15. archive.emonengine.eme (SubType 5 + SubType 3)
        {
            byte[] key = new byte[40];
            key[7] = 1; // op 1 = XOR uint32
            BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(36, 4), 0x12345678u);
            byte[] eData = (byte[])Payload.Clone();
            EmonEngineEmeArchive.Decrypt(eData, 0, 4, key); // XOR is self-inverse
            byte[] rec = new byte[0x60];
            "test.bin"u8.CopyTo(rec);
            BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(0x48, 4), 5);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x4C, 4), (uint)eData.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x50, 4), (uint)eData.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x54, 4), 8);
            EmonEngineEmeArchive.Decrypt(rec, 0, 0x60, key);
            byte[] eme = [.. "RREDATA "u8.ToArray(), .. eData, .. key, .. rec, .. BitConverter.GetBytes(1)];
            await AssertSingleEntryAsync("archive.emonengine.eme", "e.eme", eme, "test.bin", Payload);
        }

        // 16. archive.eternity.miris (companion *l.dat + *.dat)
        {
            byte[] idx = ZlibCompress(Encoding.ASCII.GetBytes($"m.txt,{Payload.Length},0#"));
            var ctx = new OperationContext { CompanionResolver = new DictResolver(new() { ["data.dat"] = Payload }) };
            await AssertSingleEntryAsync("archive.eternity.miris", "datal.dat", idx, "m.txt", Payload, ctx, skipTrunc: true);
        }

        // 17. archive.littlewitch.repipack (v2 mode 1 + v5 scheme lookup + missing key protection)
        {
            uint[] k = [0x11223344u, 0x55667788u, 0x99AABBCCu];
            byte[] arcName4 = "test"u8.ToArray();
            uint hdrNameKey = BinaryPrimitives.ReadUInt32LittleEndian(arcName4) ^ k[0];
            byte[] entryPlain = (byte[])Payload.Clone();
            byte[] entryEnc = RepiEncryptData(entryPlain, k[2], k[1]);
            byte[] idxRec = new byte[0x50];
            "r.txt"u8.CopyTo(idxRec);
            uint dataOff = 0x18 + 0x50;
            BinaryPrimitives.WriteUInt32LittleEndian(idxRec.AsSpan(0x40, 4), dataOff);
            BinaryPrimitives.WriteUInt32LittleEndian(idxRec.AsSpan(0x44, 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(idxRec.AsSpan(0x48, 4), (uint)entryEnc.Length);
            BinaryPrimitives.WriteInt32LittleEndian(idxRec.AsSpan(0x4C, 4), 1);
            byte[] idxEnc = RepiEncryptData(idxRec, k[2], k[1]);
            byte[] repi = [.. "RepiPack"u8.ToArray(), .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(4u),
                .. BitConverter.GetBytes(hdrNameKey), .. BitConverter.GetBytes(1), .. idxEnc, .. entryEnc];

            var missingCtx = new OperationContext();
            var missingRes = await ((IArchiveFormat)Track2Formats["archive.littlewitch.repipack"])
                .OpenAsync("test.dat", new MemoryBinarySource(repi), missingCtx);
            Assert.False(missingRes.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, missingRes.Error?.Code);

            var keyCtx = new OperationContext { Keys = new DictionaryKeyMaterialProvider(new Dictionary<string, string> { ["repipack_key"] = $"{k[0]},{k[1]},{k[2]}" }) };
            await AssertSingleEntryAsync("archive.littlewitch.repipack", "test.dat", repi, "r.txt", Payload, keyCtx);
        }

        // 18. archive.microvision.arc1
        {
            byte[] mv = BuildMicroVisionArc1("mv.bin", Payload);
            await AssertSingleEntryAsync("archive.microvision.arc1", "m.arc", mv, "mv.bin", Payload);
        }

        // 19. archive.scrplayer.pak (pack + pac2)
        {
            byte[] nameBytes = "s.bin"u8.ToArray();
            int step = ((8 + 1 + nameBytes.Length) & -8) + 8;
            byte[] idx = new byte[step];
            uint dataOff = (uint)(8 + idx.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0, 4), dataOff);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(4, 4), (uint)Payload.Length);
            idx[8] = (byte)nameBytes.Length;
            nameBytes.CopyTo(idx, 9);
            byte[] pack = [.. "pack"u8.ToArray(), .. BitConverter.GetBytes((uint)idx.Length), .. idx, .. Payload];
            await AssertSingleEntryAsync("archive.scrplayer.pak", "s.pak", pack, "s.bin", Payload);

            uint[] pKey = [0x305325A0u, 0x306F308Cu, 0x672C5742u, 0x5C0B5343u, 0x8457306Eu, 0x72694F5Cu, 0x30423067u, 0x0000308Bu];
            byte[] idx2 = (byte[])idx.Clone();
            for (int i = 0; i < idx2.Length / 4; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(idx2.AsSpan(i * 4, 4),
                    BinaryPrimitives.ReadUInt32LittleEndian(idx2.AsSpan(i * 4, 4)) ^ pKey[i & 7]);
            byte[] pac2 = [.. "pac2"u8.ToArray(), .. BitConverter.GetBytes((uint)idx2.Length), .. idx2, .. Payload];
            await AssertSingleEntryAsync("archive.scrplayer.pak", "s2.pak", pac2, "s.bin", Payload);
        }

        // 20. archive.sideb.dat (Rijndael-256 CBC + zlib)
        {
            byte[] key32 = new byte[32];
            "OTG"u8.CopyTo(key32);
            byte[] hdrIv = Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray();
            byte[] infoPlain = Encoding.UTF8.GetBytes($"U_0:sb.txt\t{Payload.Length}\t\n".PadRight(32, '\n'));
            byte[] hdrEnc = EncryptRijndael256Cbc(infoPlain, key32, hdrIv);
            uint dataOffset = (uint)(0x60 + infoPlain.Length + (infoPlain.Length % 32));
            byte[] dataIv = Enumerable.Range(0, 32).Select(i => (byte)(i + 0x40)).ToArray();
            byte[] zPayload = ZlibCompress(Payload);
            byte[] dataEnc = EncryptRijndael256Cbc(zPayload, key32, dataIv);

            byte[] sideb = new byte[dataOffset + dataEnc.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(sideb.AsSpan(0, 4), 0x00030006u);
            BinaryPrimitives.WriteUInt32LittleEndian(sideb.AsSpan(0x1C, 4), (uint)infoPlain.Length);
            hdrIv.CopyTo(sideb, 0x20);
            hdrEnc.CopyTo(sideb, 0x40);
            dataIv.CopyTo(sideb, (int)dataOffset - 32);
            dataEnc.CopyTo(sideb, (int)dataOffset);
            await AssertSingleEntryAsync("archive.sideb.dat", "s.dat", sideb, "sb.txt", Payload);
        }

        // 21. archive.tanaka.arcg (inline + companion .bmi via Wave6Schemes)
        {
            byte[] inlineArcG = BuildArcG("dir", "a.bin", Payload, inlineIndex: true, out _);
            await AssertSingleEntryAsync("archive.tanaka.arcg", "t.arc", inlineArcG, "dir/a.bin", Payload);

            byte[] bmx = BuildArcG("dir", "b.bin", Payload, inlineIndex: false, out byte[] bmiPlain);
            string pass = "TESTPASS";
            byte[] bmiEnc = (byte[])bmiPlain.Clone();
            TanakaArcGArchive.DecryptBmi(bmiEnc, TanakaArcGArchive.GetSeedFromString(pass));
            var bmxCtx = new OperationContext
            {
                CompanionResolver = new DictResolver(new() { ["g.bmi"] = bmiEnc }),
                Keys = new DictionaryKeyMaterialProvider(new Dictionary<string, string> { ["arcg_passkey"] = pass })
            };
            await AssertSingleEntryAsync("archive.tanaka.arcg", "g.bmx", bmx, "dir/b.bin", Payload, bmxCtx, skipTrunc: true);
        }

        // 22. archive.tanaka.smv
        {
            byte[] tx = BuildTx04Raw(2, 1, [0, 1]);
            uint palOff = 0x40 + 0x12 + 4;
            uint idxOff = palOff + 0x400;
            uint frameOff = idxOff + 0x10;
            byte[] smv = new byte[frameOff + tx.Length];
            "SMV1"u8.CopyTo(smv);
            BinaryPrimitives.WriteUInt32LittleEndian(smv.AsSpan(4, 4), (uint)smv.Length);
            BinaryPrimitives.WriteInt32LittleEndian(smv.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(smv.AsSpan(0x40, 4), 0x12);
            BinaryPrimitives.WriteInt32LittleEndian(smv.AsSpan(0x4E, 4), 8);
            BinaryPrimitives.WriteUInt32LittleEndian(smv.AsSpan((int)idxOff, 4), frameOff);
            BinaryPrimitives.WriteUInt32LittleEndian(smv.AsSpan((int)idxOff + 4, 4), (uint)tx.Length);
            tx.CopyTo(smv, (int)frameOff);
            var frames = await OpenAndExtractAllAsync("archive.tanaka.smv", "anim.smv", smv);
            Assert.True(frames["anim#00.png"].AsSpan(0, 4).SequenceEqual([(byte)0x89, (byte)'P', (byte)'N', (byte)'G']));
        }

        // 23. archive.tanukisoft.tac (v1.00 packed + Blowfish entry)
        {
            const uint seed = 0x1234u;
            string name = "hello.txt";
            ulong hash = TanukiSoftTacArchive.HashFromAsciiString(name, seed);
            ushort bucketHash = (ushort)(hash & 0xFFFF);
            ulong hiHash = hash >> 16;
            byte[] zData = ZlibCompress(Payload);
            byte[] idxPlain = new byte[8 + 24];
            BinaryPrimitives.WriteUInt16LittleEndian(idxPlain.AsSpan(0, 2), bucketHash);
            BinaryPrimitives.WriteUInt16LittleEndian(idxPlain.AsSpan(2, 2), 1);
            BinaryPrimitives.WriteInt32LittleEndian(idxPlain.AsSpan(4, 4), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(idxPlain.AsSpan(8, 8), hiHash);
            BinaryPrimitives.WriteInt32LittleEndian(idxPlain.AsSpan(16, 4), 1); // packed zlib
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(20, 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(24, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(idxPlain.AsSpan(28, 4), (uint)zData.Length);
            byte[] zIdx = ZlibCompress(idxPlain);
            int padLen = (zIdx.Length + 7) & ~7;
            byte[] idxBuf = new byte[padLen];
            zIdx.CopyTo(idxBuf, 0);
            byte[] encIdx = EncodeBlowfishLe("TLibArchiveData"u8.ToArray(), idxBuf);

            byte[] tac = new byte[0x24 + encIdx.Length + zData.Length];
            "TArc1.00"u8.CopyTo(tac);
            BinaryPrimitives.WriteInt32LittleEndian(tac.AsSpan(0x14, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(tac.AsSpan(0x18, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(tac.AsSpan(0x1C, 4), (uint)encIdx.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(tac.AsSpan(0x20, 4), seed);
            encIdx.CopyTo(tac, 0x24);
            zData.CopyTo(tac, 0x24 + encIdx.Length);
            var tacCtx = new OperationContext { Keys = new DictionaryKeyMaterialProvider(new Dictionary<string, string> { ["tanuki_names"] = name }) };
            await AssertSingleEntryAsync("archive.tanukisoft.tac", "t.tac", tac, name, Payload, tacCtx);
        }

        // 24. archive.csware.arc2
        {
            const uint k1 = 3, k2 = 7;
            int aligned = (Payload.Length + 3) & ~3;
            byte[] enc = new byte[aligned];
            Payload.CopyTo(enc, 0);
            uint a = k1, b = k2;
            for (int p = 0; p < aligned; p += 4)
            {
                uint sum = unchecked(a + b);
                BinaryPrimitives.WriteUInt32LittleEndian(enc.AsSpan(p, 4),
                    unchecked(BinaryPrimitives.ReadUInt32LittleEndian(enc.AsSpan(p, 4)) + sum));
                a = b; b = sum;
            }
            byte[] arc2 = new byte[0x0C + 0x20 + Payload.Length];
            "arc2"u8.CopyTo(arc2);
            BinaryPrimitives.WriteInt32LittleEndian(arc2.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(arc2.AsSpan(8, 4), 0x0C);
            "cw.bin"u8.CopyTo(arc2.AsSpan(0x0C));
            BinaryPrimitives.WriteUInt32LittleEndian(arc2.AsSpan(0x1C, 4), 0x2C);
            BinaryPrimitives.WriteUInt32LittleEndian(arc2.AsSpan(0x20, 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(arc2.AsSpan(0x24, 4), k1);
            BinaryPrimitives.WriteUInt32LittleEndian(arc2.AsSpan(0x28, 4), k2);
            enc.AsSpan(0, Payload.Length).CopyTo(arc2.AsSpan(0x2C));
            await AssertSingleEntryAsync("archive.csware.arc2", "a.dat", arc2, "cw.bin", Payload);
        }

        // 25. archive.csware.pcs (version 4)
        {
            byte[] rawName = "p.txt\0"u8.ToArray();
            byte checksum = 0;
            byte[] encName = new byte[rawName.Length];
            for (int i = 0; i < rawName.Length; i++)
            {
                if (rawName[i] != 0) checksum = unchecked((byte)(checksum + rawName[i]));
                encName[i] = Wave2.RotR8(rawName[i], 4);
            }
            byte[] entEnc = Payload.Select(x => unchecked((byte)(checksum - x - 1))).ToArray();
            var idxMs = new MemoryStream();
            idxMs.Write(BitConverter.GetBytes(1)); idxMs.WriteByte(0); idxMs.WriteByte(0); // skipped name v2+
            idxMs.Write(BitConverter.GetBytes(encName.Length)); idxMs.WriteByte(0);
            idxMs.Write(encName);
            byte[] offSz = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(offSz.AsSpan(0, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(offSz.AsSpan(4, 4), (uint)entEnc.Length);
            int baseC = -1 - checksum;
            for (int j = 0; j < 4; j++)
            {
                byte k = (byte)((checksum + (17 << j)) & 0x33);
                offSz[j] = unchecked((byte)(baseC + k - offSz[j]));
                offSz[j + 4] = unchecked((byte)(baseC + k - offSz[j + 4]));
            }
            idxMs.Write(offSz);
            byte[] idxBytes = idxMs.ToArray();
            uint dataOff = (uint)(0x10 + idxBytes.Length);
            byte[] pcs = new byte[dataOff + entEnc.Length];
            "PCCS"u8.CopyTo(pcs);
            BinaryPrimitives.WriteUInt16LittleEndian(pcs.AsSpan(4, 2), 4);
            BinaryPrimitives.WriteInt32LittleEndian(pcs.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(pcs.AsSpan(12, 4), dataOff);
            idxBytes.CopyTo(pcs, 0x10);
            entEnc.CopyTo(pcs, (int)dataOff);
            await AssertSingleEntryAsync("archive.csware.pcs", "t.pcs", pcs, "p.txt", Payload);
        }

        // 26. archive.fog.dat (multipart)
        {
            byte[] nameBytes = "f.bin"u8.ToArray();
            var idxMs = new MemoryStream();
            byte[] t4 = new byte[4];
            void Wbe(uint v) { BinaryPrimitives.WriteUInt32BigEndian(t4, v); idxMs.Write(t4); }
            Wbe((uint)nameBytes.Length);
            idxMs.Write(nameBytes);
            Wbe(0); // part 00
            Wbe(0); // unk
            Wbe(0); // offset
            Wbe(0); // unk
            Wbe((uint)Payload.Length);
            byte[] idxBytes = idxMs.ToArray().Select(b => (byte)~b).ToArray();
            byte[] part00 = Payload.Select(b => (byte)~b).ToArray();
            var fogCtx = new OperationContext { CompanionResolver = new DictResolver(new() { ["arc_00.dat"] = part00 }) };
            await AssertSingleEntryAsync("archive.fog.dat", "arcFile.dat", idxBytes, "f.bin", Payload, fogCtx, skipTrunc: true);
        }

        // 27. archive.mnp.mma (list + LZ)
        {
            byte[] key =
            [
                0x77, 0x2C, 0x6F, 0x7A, 0x71, 0x4F, 0x25, 0x74, 0x6C, 0x28, 0x7A, 0x81, 0x4C, 0x31, 0x81, 0x5B,
                0x77, 0x81, 0x4D, 0x79, 0x29, 0x69, 0x45, 0x6B, 0x79, 0x7A, 0x68, 0x2D, 0x69, 0x66, 0x29, 0x39
            ];
            byte[] enc = (byte[])Payload.Clone();
            for (int i = 0; i < enc.Length; i++)
                enc[i] = (byte)(Wave2.RotL8(enc[i], 3) ^ key[i % key.Length]);
            uint idxOff = (uint)(0x14 + enc.Length);
            byte[] mma = new byte[idxOff + 0x14];
            "ARC!"u8.CopyTo(mma);
            BinaryPrimitives.WriteUInt32LittleEndian(mma.AsSpan(4, 4), idxOff);
            BinaryPrimitives.WriteInt32LittleEndian(mma.AsSpan(0x0C, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(mma.AsSpan(0x10, 4), 1);
            enc.CopyTo(mma, 0x14);
            BinaryPrimitives.WriteUInt32LittleEndian(mma.AsSpan((int)idxOff, 4), 0x14);
            BinaryPrimitives.WriteUInt32LittleEndian(mma.AsSpan((int)idxOff + 4, 4), (uint)Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(mma.AsSpan((int)idxOff + 8, 4), (uint)enc.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(mma.AsSpan((int)idxOff + 0x0C, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(mma.AsSpan((int)idxOff + 0x10, 4), 4);
            await AssertSingleEntryAsync("archive.mnp.mma", "m.mma", mma, "m#00000", Payload);
        }

        // 28. archive.mokopro.nnnn (generic non-BMP/non-OGG payload)
        {
            byte[] nnnn = BuildMokoNnnn(Payload);
            await AssertSingleEntryAsync("archive.mokopro.nnnn", "blob.dat", nnnn, "blob.dat", Payload);
        }
    }

    [Fact]
    public async Task CancellationAndLimitsEnforced()
    {
        byte[] szs = new byte[0x10 + 0x110 + Payload.Length];
        "SZS100__"u8.CopyTo(szs);
        BinaryPrimitives.WriteInt32LittleEndian(szs.AsSpan(0x0C, 4), 1);
        "a.txt"u8.CopyTo(szs.AsSpan(0x10));
        BinaryPrimitives.WriteInt64LittleEndian(szs.AsSpan(0x110, 8), 0x120);
        BinaryPrimitives.WriteUInt32LittleEndian(szs.AsSpan(0x118, 4), (uint)Payload.Length);
        Payload.CopyTo(szs, 0x120);

        var fmt = (IArchiveFormat)Track2Formats["archive.slg.szs"];
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await fmt.OpenAsync("t.szs", new MemoryBinarySource(szs), new OperationContext { CancellationToken = cts.Token }));

        var tightLimits = new ResourceLimits { MaxProbeBytes = 4 };
        using (var s = new MemoryBinarySource(szs))
            Assert.False(fmt.Probe("t.szs", s, tightLimits).IsMatch);
    }

    // --- Fixture builders ---
    private static byte[] BuildLaxChunk(byte method, byte[] body, int unpackedLen)
    {
        byte[] chunk = new byte[10 + body.Length];
        "_AF"u8.CopyTo(chunk);
        chunk[3] = method;
        BinaryPrimitives.WriteUInt16LittleEndian(chunk.AsSpan(4, 2), (ushort)chunk.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(chunk.AsSpan(6, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(chunk.AsSpan(8, 2), (ushort)unpackedLen);
        body.CopyTo(chunk, 10);
        return chunk;
    }

    private static byte[] BuildLaxHuffmanChunk(byte[] payload)
    {
        // Build trivial MSB-first single-bit-per-byte Huffman tree: distinct bytes -> right-skewed chain.
        byte[] uniq = payload.Distinct().ToArray();
        var bits = new List<int>();
        var codes = new Dictionary<byte, int[]>();
        void Emit(int idx, List<int> path)
        {
            if (idx == uniq.Length - 1)
            {
                bits.Add(0);
                for (int b = 7; b >= 0; b--) bits.Add((uniq[idx] >> b) & 1);
                codes[uniq[idx]] = path.ToArray();
                return;
            }
            bits.Add(1);
            bits.Add(0);
            for (int b = 7; b >= 0; b--) bits.Add((uniq[idx] >> b) & 1);
            codes[uniq[idx]] = [.. path, 0];
            path.Add(1);
            Emit(idx + 1, path);
        }
        Emit(0, []);
        foreach (byte x in payload) bits.AddRange(codes[x]);
        byte[] packed = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i] != 0) packed[i >> 3] |= (byte)(0x80 >> (i & 7));
        return BuildLaxChunk((byte)'2', packed, payload.Length);
    }

    private static byte[] ValkyriaEncryptIndex(byte[] plain, uint oddK1, int oddK2, uint evenK1, int evenK2, uint length)
    {
        byte[] buf = (byte[])plain.Clone();
        bool branch = (buf.Length - 4) % 2 == 1;
        for (int i = buf.Length - 4; i >= 0; i--)
        {
            uint val = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i, 4));
            uint k1 = branch ? oddK1 : evenK1;
            int k2 = branch ? oddK2 : evenK2;
            uint enc = unchecked(BitOperations.RotateLeft(val ^ length, k2) + k1);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(i, 4), enc);
            branch = !branch;
        }
        return buf;
    }

    private static byte[] BuildTpw(byte[] data)
    {
        var ms = new MemoryStream();
        ms.Write("TPW\x01"u8);
        ms.Write(BitConverter.GetBytes((uint)data.Length));
        ms.Write(BitConverter.GetBytes((ushort)16));
        ms.WriteByte((byte)data.Length); // literal run < 0x40
        ms.Write(data);
        ms.WriteByte(0);
        return ms.ToArray();
    }

    private static byte[] BuildHa0Raw(byte[] data)
    {
        // Pipeline codes executed MSB-first as pattern shifts left: 0x04030200 -> 4 (Unpack4), 3 (delta), 2 (3-plane).
        // Encode reverse order: 1) inverse of Decrypt2 (3-plane interleave), 2) inverse of Decrypt3 (diff), 3) literal Unpack4.
        byte[] inv3 = (byte[])data.Clone();
        for (int i = inv3.Length - 1; i >= 1; i--) inv3[i] = unchecked((byte)(inv3[i] - inv3[i - 1]));
        byte[] inv2 = new byte[inv3.Length];
        int src = 0;
        for (int c = 0; c < 3; c++)
            for (int p = c; p < inv3.Length; p += 3)
                inv2[src++] = inv3[p];
        // Wait: execution order in PacArchive is pattern >> 24 while shifting left.
        // Putting 0x02030400 in LE uint32 makes >> 24 read 0x02, then 0x03, then 0x04 -> wait we want Decrypt2 -> Decrypt3 -> Unpack4?
        // Actually applying Unpack4 FIRST (0x04 in top byte), then Decrypt3 (0x03), then Decrypt2 (0x02) -> pattern = 0x04030200.
        // Inverse of (Decrypt2(Decrypt3(Unpack4(x)))): x = Pack4(Inv3(Inv2(data))).
        byte[] inv2First = new byte[data.Length];
        int s2 = 0;
        for (int c = 0; c < 3; c++)
            for (int p = c; p < data.Length; p += 3)
                inv2First[s2++] = data[p];
        byte[] inv3Second = (byte[])inv2First.Clone();
        for (int i = inv3Second.Length - 1; i >= 1; i--)
            inv3Second[i] = unchecked((byte)(inv3Second[i] - inv3Second[i - 1]));
        int ctlBytes = (inv3Second.Length + 7) / 8;
        byte[] body = new byte[12 + ctlBytes + inv3Second.Length];
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(0, 4), inv3Second.Length);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(4, 4), inv3Second.Length);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(8, 4), ctlBytes);
        // all control bits 0 = literal
        inv3Second.CopyTo(body, 12 + ctlBytes);
        byte[] ha0 = new byte[0x10 + body.Length];
        "HA0\0"u8.CopyTo(ha0);
        BinaryPrimitives.WriteUInt32BigEndian(ha0.AsSpan(4, 4), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(ha0.AsSpan(8, 4), 0x04030200u);
        body.CopyTo(ha0, 0x10);
        return ha0;
    }

    private static byte[] BuildHeadlockBlock(int unpackedLen, byte[] payload, uint checksum)
    {
        bool isPacked = payload.Length != unpackedLen;
        byte key = 0;
        if (checksum != 0)
        {
            int sum = (int)((checksum & 0xFF) + ((checksum >> 8) & 0xFF) + ((checksum >> 16) & 0xFF) + ((checksum >> 24) & 0xFF));
            key = (byte)(sum & 0xFF);
            if (key == 0) key = 0xAA;
        }
        byte[] enc = payload.Select(b => (byte)(b ^ key)).ToArray();
        byte[] blk = new byte[12 + enc.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(0, 4), (uint)unpackedLen ^ 0x1F84C9AFu);
        BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(4, 4), (isPacked ? (uint)enc.Length : 0u) ^ 0x9ED835ABu);
        BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(8, 4), checksum);
        enc.CopyTo(blk, 12);
        return blk;
    }

    private static byte[] BuildGalX200(int frameCount, int w, int h, int bpp, int comp, byte[] bgrPixel)
    {
        int stride = (w * bpp / 8 + 3) & ~3;
        byte[] raw = new byte[stride * h];
        for (int i = 0; i < w * h; i++)
            bgrPixel.CopyTo(raw, i * (bpp / 8));
        byte[] frameData = comp == 0 ? ZlibCompress(raw) : raw;

        var xml = new StringBuilder();
        xml.Append($"<Frames Version=\"200\" Width=\"{w}\" Height=\"{h}\" Bpp=\"{bpp}\" Count=\"{frameCount}\" Randomized=\"0\" CompType=\"{comp}\" BGColor=\"0\" BlockWidth=\"0\" BlockHeight=\"0\">");
        for (int f = 0; f < frameCount; f++)
            xml.Append($"<Frame Id=\"{f}\" Name=\"f{f}\" Name=\"dup\"><Layers Width=\"{w}\" Height=\"{h}\" Bpp=\"{bpp}\" Count=\"1\"><Layer AlphaOn=\"0\" /></Layers></Frame>");
        xml.Append("</Frames>");
        byte[] zXml = ZlibCompress(Encoding.UTF8.GetBytes(xml.ToString()));

        var ms = new MemoryStream();
        ms.Write("GaleX200"u8);
        ms.Write(BitConverter.GetBytes(zXml.Length));
        ms.Write(zXml);
        for (int f = 0; f < frameCount; f++)
        {
            ms.Write(BitConverter.GetBytes(frameData.Length));
            ms.Write(frameData);
        }
        return ms.ToArray();
    }

    private static byte[] BuildPalmTreeAr((string Name, byte[] Data, bool Deflate)[] entries)
    {
        var dataMs = new MemoryStream();
        var cdMs = new MemoryStream();
        Span<byte> t2 = stackalloc byte[2];
        Span<byte> t4 = stackalloc byte[4];
        foreach (var (name, data, useDeflate) in entries)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            byte[] body = useDeflate ? DeflateCompress(data) : data;
            ushort method = useDeflate ? (ushort)8 : (ushort)0;
            uint localOff = (uint)dataMs.Position;

            dataMs.Write("AR\x03\x04"u8);
            BinaryPrimitives.WriteUInt16LittleEndian(t2, 20); dataMs.Write(t2);
            BinaryPrimitives.WriteUInt16LittleEndian(t2, 0x0800); dataMs.Write(t2);
            BinaryPrimitives.WriteUInt16LittleEndian(t2, method); dataMs.Write(t2);
            dataMs.Write(new byte[8]); // time/date/crc
            BinaryPrimitives.WriteUInt32LittleEndian(t4, (uint)body.Length); dataMs.Write(t4);
            BinaryPrimitives.WriteUInt32LittleEndian(t4, (uint)data.Length); dataMs.Write(t4);
            BinaryPrimitives.WriteUInt16LittleEndian(t2, (ushort)nameBytes.Length); dataMs.Write(t2);
            BinaryPrimitives.WriteUInt16LittleEndian(t2, 0); dataMs.Write(t2);
            dataMs.Write(nameBytes);
            dataMs.Write(body);

            cdMs.Write("AR\x01\x02"u8);
            cdMs.Write(new byte[4]); // versions
            BinaryPrimitives.WriteUInt16LittleEndian(t2, 0x0800); cdMs.Write(t2);
            BinaryPrimitives.WriteUInt16LittleEndian(t2, method); cdMs.Write(t2);
            cdMs.Write(new byte[8]); // time/date/crc
            BinaryPrimitives.WriteUInt32LittleEndian(t4, (uint)body.Length); cdMs.Write(t4);
            BinaryPrimitives.WriteUInt32LittleEndian(t4, (uint)data.Length); cdMs.Write(t4);
            BinaryPrimitives.WriteUInt16LittleEndian(t2, (ushort)nameBytes.Length); cdMs.Write(t2);
            cdMs.Write(new byte[12]); // extra/comment/disk/attrs
            BinaryPrimitives.WriteUInt32LittleEndian(t4, localOff); cdMs.Write(t4);
            cdMs.Write(nameBytes);
        }
        uint cdOff = (uint)dataMs.Position;
        byte[] cd = cdMs.ToArray();
        dataMs.Write(cd);
        dataMs.Write("AR\x05\x06"u8);
        dataMs.Write(new byte[4]);
        BinaryPrimitives.WriteUInt16LittleEndian(t2, (ushort)entries.Length); dataMs.Write(t2); dataMs.Write(t2);
        BinaryPrimitives.WriteUInt32LittleEndian(t4, (uint)cd.Length); dataMs.Write(t4);
        BinaryPrimitives.WriteUInt32LittleEndian(t4, cdOff); dataMs.Write(t4);
        BinaryPrimitives.WriteUInt16LittleEndian(t2, 0); dataMs.Write(t2);
        return dataMs.ToArray();
    }

    private static byte[] RepiEncryptData(byte[] plain, uint key, uint seed)
    {
        byte[] buf = (byte[])plain.Clone();
        for (int off = 0; off + 4 <= buf.Length; off += 4)
        {
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), w ^ key);
            key = unchecked(key + (BitOperations.RotateLeft(w, 16) ^ seed));
        }
        return buf;
    }

    private static byte[] BuildMicroVisionArc1(string entryName, byte[] data)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(entryName);
        byte[] buf = new byte[0x100 + data.Length];
        "ARC1"u8.CopyTo(buf);
        void WriteObf(int off, int step, uint val)
        {
            buf[off] = (byte)val;
            buf[off + step] = (byte)(val >> 8);
            buf[off + step * 2] = (byte)(val >> 16);
            buf[off + step * 3] = (byte)(val >> 24);
        }
        WriteObf(4, 0x0C, 0x40);         // indexOffset
        WriteObf(8, 0x0C, 0x60);         // namesOffset
        WriteObf(9, 0x0C, (uint)nameBytes.Length); // namesLength
        WriteObf(0x0D, 0x0C, 1);         // count
        WriteObf(0x42, 7, 0x60);         // nameOffset
        WriteObf(0x43, 7, (uint)nameBytes.Length);
        WriteObf(0x44, 7, 0x100);        // dataOffset
        WriteObf(0x45, 7, (uint)data.Length);
        WriteObf(0x46, 7, (uint)data.Length);
        nameBytes.CopyTo(buf, 0x60);
        data.CopyTo(buf, 0x100);
        return buf;
    }

    private static byte[] BuildArcG(string dirName, string fileName, byte[] data, bool inlineIndex, out byte[] bmiBytes)
    {
        byte[] dName = Encoding.ASCII.GetBytes(dirName + "\0");
        byte[] fName = Encoding.ASCII.GetBytes(fileName + "\0");
        int baseOff = inlineIndex ? 0x16 + data.Length : 0x16;
        int dirTableSize = 1 + dName.Length + 8;
        int fileRecOff = baseOff + dirTableSize;
        var idxMs = new MemoryStream();
        idxMs.WriteByte((byte)(dName.Length + 1)); // Wait: upstream reads nameLen bytes (1 + nameLen-1)
        idxMs.Write(dName);
        idxMs.Write(BitConverter.GetBytes(fileRecOff));
        idxMs.Write(BitConverter.GetBytes(1));
        idxMs.WriteByte((byte)(fName.Length + 1));
        idxMs.Write(fName);
        idxMs.Write(BitConverter.GetBytes(0x16u));
        idxMs.Write(BitConverter.GetBytes((uint)data.Length));
        byte[] idxBody = idxMs.ToArray();

        if (inlineIndex)
        {
            bmiBytes = [];
            byte[] arc = new byte[0x16 + data.Length + idxBody.Length];
            "ARCG"u8.CopyTo(arc);
            BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(4, 4), 0x10000u);
            BinaryPrimitives.WriteInt32LittleEndian(arc.AsSpan(8, 4), 0x16 + data.Length);
            BinaryPrimitives.WriteInt32LittleEndian(arc.AsSpan(0x0C, 4), idxBody.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(arc.AsSpan(0x10, 2), 1);
            BinaryPrimitives.WriteInt32LittleEndian(arc.AsSpan(0x12, 4), 1);
            data.CopyTo(arc, 0x16);
            idxBody.CopyTo(arc, 0x16 + data.Length);
            return arc;
        }
        else
        {
            byte[] bmi = new byte[0x16 + idxBody.Length];
            "ARCG"u8.CopyTo(bmi);
            BinaryPrimitives.WriteUInt32LittleEndian(bmi.AsSpan(4, 4), 0x10000u);
            BinaryPrimitives.WriteInt32LittleEndian(bmi.AsSpan(8, 4), 0x16);
            BinaryPrimitives.WriteInt32LittleEndian(bmi.AsSpan(0x0C, 4), idxBody.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(bmi.AsSpan(0x10, 2), 1);
            BinaryPrimitives.WriteInt32LittleEndian(bmi.AsSpan(0x12, 4), 1);
            idxBody.CopyTo(bmi, 0x16);
            // Align to 4 bytes for MT word XOR
            int aligned = (bmi.Length + 3) & ~3;
            Array.Resize(ref bmi, aligned);
            bmiBytes = bmi;

            byte[] bmx = new byte[0x16 + data.Length];
            "ARCG"u8.CopyTo(bmx);
            BinaryPrimitives.WriteUInt32LittleEndian(bmx.AsSpan(4, 4), 0x10000u);
            data.CopyTo(bmx, 0x16);
            return bmx;
        }
    }

    private static byte[] BuildTx04Raw(int w, int h, byte[] body)
    {
        var ms = new MemoryStream();
        ms.Write("TX04"u8);
        ms.Write(BitConverter.GetBytes((ushort)w));
        ms.Write(BitConverter.GetBytes((ushort)h));
        if (body.Length >= 2)
        {
            ms.Write(body, 0, 2);
            int p = 2;
            while (p < body.Length)
            {
                int chunk = Math.Min(32, body.Length - p);
                ms.WriteByte((byte)(0xE0 | (chunk - 1)));
                ms.Write(body, p, chunk);
                p += chunk;
            }
        }
        else
        {
            ms.Write(body);
        }
        return ms.ToArray();
    }

    private static byte[] BuildMokoNnnn(byte[] plain)
    {
        byte[] cipher = EncodeLzssLiterals(plain);
        byte[] key = [0x01, 0x23];
        // Inverse of backwards Decrypt: forward encrypt.
        for (int i = 0; i <= cipher.Length - 2; i++)
        {
            cipher[i + 1] ^= (byte)(key[0] ^ cipher[i]);
            cipher[i] ^= (byte)(key[1] ^ cipher[i + 1]);
        }
        byte[] outBuf = new byte[8 + cipher.Length];
        "NNNN"u8.CopyTo(outBuf);
        BinaryPrimitives.WriteInt32LittleEndian(outBuf.AsSpan(4, 4), plain.Length);
        cipher.CopyTo(outBuf, 8);
        return outBuf;
    }

    private static byte[] Make1x1Png(byte r, byte g, byte b, byte a)
    {
        using var surface = SKSurface.Create(new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        surface.Canvas.Clear(new SKColor(r, g, b, a));
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
