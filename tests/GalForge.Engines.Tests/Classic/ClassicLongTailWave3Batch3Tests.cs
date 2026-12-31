using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch3Tests
{
    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly OperationContext DefaultCtx = new();
    private static readonly byte[] SamplePayload = "GALFORGE_TRACK3_TEST"u8.ToArray();
    private static readonly byte[] SampleBz2Plain = Encoding.ASCII.GetBytes("HELLO_TAMAMO_BZ2HELLO_TAMAMO_BZ2HELLO_TAMAMO_BZ2HELLO_TAMAMO_BZ2");
    private static readonly byte[] SampleBz2 = Convert.FromBase64String(
        "QlpoOTFBWSZTWfy0DfIAAAuOABAAMkaEEKAAMQDTTQFVAaYlFElknSSiRBogosfF3JFOFCQ/LQN8gA==");
    private static readonly byte[] SamplePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEklEQVR4nGP4z8DAAMIM/4EAAB/uBfsL2WiLAAAAAElFTkSuQmCC");

    private static readonly string[] AllTrack3ArchiveIds =
    [
        "archive.morning.pak", "archive.morning.ttd",
        "archive.musica.mip", "archive.musica.pak",
        "archive.tail.caf",
        "archive.tamamo.pck",
        "archive.topcat.tcd1", "archive.topcat.tcd3",
        "archive.anchor.fpd",
        "archive.actgs.cg", "archive.actgs.cg2", "archive.actgs.dat",
        "archive.advrun.ard",
        "archive.bonk.pack",
        "archive.comicplayer.cp3", "archive.comicplayer.cpf",
        "archive.gss.lsd",
        "archive.hexenhaus.arcc", "archive.hexenhaus.odio", "archive.hexenhaus.wag",
        "archive.marble.dns", "archive.marble.mbl", "archive.marble.mblgra", "archive.marble.anim",
        "archive.nekonyan.dat",
        "archive.vnmaker.zip",
        "archive.yuukinovel.packagefile2",
        "archive.abel.arc",
        "archive.amaterasu.ami",
        "archive.aoi.box", "archive.aoi.aoimy", "archive.aoi.aoimyunicode",
    ];

    private static readonly string[] AllTrack3ImageIds =
    [
        "image.tail.cfp", "image.tail.cfp2",
        "image.topcat.spd",
        "image.actgs.pb6",
        "image.hexenhaus.imgd",
        "image.marble.prs", "image.marble.yp",
        "image.vnmaker.png",
        "image.abel.cbf", "image.abel.gps",
        "image.aoi.agf",
    ];

    private static readonly string[] AllTrack3AudioIds =
    [
        "audio.anchor.fcd",
        "audio.marble.wady",
        "audio.vnmaker.mp3",
        "audio.vnmaker.ogg",
    ];

    private static readonly Dictionary<string, IArchiveFormat> Track3Archives = CollectArchives();
    private static readonly Dictionary<string, IImageDecoder> Track3Images = CollectImages();
    private static readonly Dictionary<string, IAudioDecoder> Track3Audio = CollectAudio();

    private static Dictionary<string, IArchiveFormat> CollectArchives()
    {
        var list = new List<IArchiveFormat>();
        ClassicLongTailWave3Batch3Registration.RegisterMagic(list.Add);
        ClassicLongTailWave3Batch3Registration.RegisterStructural(list.Add);
        return list.ToDictionary(f => f.FormatId, StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, IImageDecoder> CollectImages()
    {
        var list = new List<IImageDecoder>();
        ClassicLongTailWave3Batch3Registration.RegisterImages(list.Add);
        return list.ToDictionary(f => f.FormatId, StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, IAudioDecoder> CollectAudio()
    {
        var list = new List<IAudioDecoder>();
        ClassicLongTailWave3Batch3Registration.RegisterAudio(list.Add);
        return list.ToDictionary(f => f.FormatId, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class MapCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            string key = Path.GetFileName(referencePath);
            if (files.TryGetValue(referencePath, out byte[]? exact))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(exact)));
            if (files.TryGetValue(key, out byte[]? byName))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(byName)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, referencePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToList());
    }

    private sealed class SparseBinarySource(long length, params (long Offset, byte[] Data)[] chunks) : IBinarySource
    {
        public long Length => length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            if (offset < 0 || offset >= length || destination.IsEmpty) return 0;
            int count = (int)Math.Min(destination.Length, length - offset);
            destination[..count].Clear();
            foreach (var (chunkOff, data) in chunks)
            {
                long start = Math.Max(offset, chunkOff);
                long end = Math.Min(offset + count, chunkOff + data.Length);
                if (end > start)
                    data.AsSpan((int)(start - chunkOff), (int)(end - start)).CopyTo(destination.Slice((int)(start - offset)));
            }
            return count;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ReadAt(offset, destination.Span));

        public IBinarySource Slice(long offset, long sliceLength)
            => new SlicedSparse(this, offset, sliceLength);

        public Stream OpenRead() => new BinarySourceReadStream(this);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class SlicedSparse(SparseBinarySource parent, long baseOff, long len) : IBinarySource
        {
            public long Length => len;
            public int ReadAt(long offset, Span<byte> destination)
            {
                if (offset < 0 || offset >= len || destination.IsEmpty) return 0;
                int take = (int)Math.Min(destination.Length, len - offset);
                return parent.ReadAt(baseOff + offset, destination[..take]);
            }
            public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
                => ValueTask.FromResult(ReadAt(offset, destination.Span));
            public IBinarySource Slice(long offset, long sliceLength) => new SlicedSparse(parent, baseOff + offset, sliceLength);
            public Stream OpenRead() => new BinarySourceReadStream(this);
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static OperationContext WithKeys(params (string Key, string Value)[] keys)
        => new()
        {
            Keys = new DictionaryKeyMaterialProvider(
                keys.Select(k => new KeyValuePair<string, string>(k.Key, k.Value)))
        };

    private static byte[] ZlibCompress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data);
        return ms.ToArray();
    }

    private static byte[] LzssLiteralsOnly(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += 8)
        {
            int count = Math.Min(8, data.Length - i);
            ms.WriteByte((byte)((1 << count) - 1));
            ms.Write(data.Slice(i, count));
        }
        return ms.ToArray();
    }

    private static byte[] MakePe32(byte[]? overlay = null, uint imageBase = 0x400000, uint secVa = 0x1000, byte[]? secData = null)
    {
        int peOff = 0x80;
        int secTable = peOff + 24 + 0xE0;
        int rawOff = 0x200;
        byte[] section = secData ?? [0];
        int rawSize = (section.Length + 0x1FF) & ~0x1FF;
        int total = rawOff + rawSize + (overlay?.Length ?? 0);
        byte[] pe = new byte[total];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), peOff);
        "PE\0\0"u8.CopyTo(pe.AsSpan(peOff));
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 6, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 20, 2), 0xE0);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 24, 2), 0x010B);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(peOff + 24 + 0x1C, 4), imageBase);
        ".data\0\0\0"u8.CopyTo(pe.AsSpan(secTable));
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 8, 4), (uint)section.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 12, 4), secVa);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 16, 4), (uint)rawSize);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secTable + 20, 4), (uint)rawOff);
        section.CopyTo(pe, rawOff);
        overlay?.CopyTo(pe, rawOff + rawSize);
        return pe;
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> ExtractAllAsync(
        string formatId, string virtualName, byte[] data, OperationContext? ctx = null, bool skipTruncatedCheck = false)
    {
        var fmt = Track3Archives[formatId];
        using var src = new MemoryBinarySource(data);
        var context = ctx ?? DefaultCtx;
        var probe = fmt.Probe(virtualName, src, context.Limits);
        Assert.True(probe.IsMatch, $"{formatId} failed to probe {virtualName}");
        Assert.False(fmt.Probe(virtualName, src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch,
            $"{formatId} should respect MaxProbeBytes=1");
        if (!skipTruncatedCheck)
        {
            using var trunc = new MemoryBinarySource(data.AsSpan(0, Math.Min(8, data.Length)).ToArray());
            Assert.False(fmt.Probe(virtualName, trunc, context.Limits).IsMatch,
                $"{formatId} should reject truncated input");
        }
        var open = await fmt.OpenAsync(virtualName, src, context);
        Assert.True(open.IsSuccess, $"{formatId} open failed: {open.Error?.Code} {open.Error?.Message}");
        await using var session = open.Value;
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        await foreach (var entry in session.EnumerateEntriesAsync(context))
        {
            var es = await session.OpenEntrySourceAsync(entry.Id, context);
            Assert.True(es.IsSuccess, $"{formatId} entry '{entry.OriginalName}' failed: {es.Error?.Code} {es.Error?.Message}");
            using var entrySrc = es.Value;
            result[entry.OriginalName] = entrySrc.ReadBytesAt(0, (int)entrySrc.Length);
        }
        return result;
    }

    [Fact]
    public async Task RegistryUniquenessAndNonHijacking()
    {
        var registry = new FormatRegistry();
        var magicArc = new List<IArchiveFormat>();
        var structArc = new List<IArchiveFormat>();
        var imgs = new List<IImageDecoder>();
        var auds = new List<IAudioDecoder>();
        ClassicLongTailWave3Batch3Registration.RegisterMagic(magicArc.Add);
        ClassicLongTailWave3Batch3Registration.RegisterStructural(structArc.Add);
        ClassicLongTailWave3Batch3Registration.RegisterImages(imgs.Add);
        ClassicLongTailWave3Batch3Registration.RegisterAudio(auds.Add);

        Assert.Equal(32, magicArc.Count + structArc.Count);
        Assert.Equal(11, imgs.Count);
        Assert.Equal(4, auds.Count);
        Assert.Equal(AllTrack3ArchiveIds.Order(), magicArc.Concat(structArc).Select(x => x.FormatId).Order());
        Assert.Equal(AllTrack3ImageIds.Order(), imgs.Select(x => x.FormatId).Order());
        Assert.Equal(AllTrack3AudioIds.Order(), auds.Select(x => x.FormatId).Order());

        var allIds = new List<string>();
        ClassicEngineRegistration.Register(
            a => { registry.AddArchiveFormat(a); allIds.Add(a.FormatId); },
            i => { registry.AddImageDecoder(i); allIds.Add(i.FormatId); },
            _ => { },
            au => { registry.AddAudioDecoder(au); allIds.Add(au.FormatId); });
        Assert.Equal(47, magicArc.Count + structArc.Count + imgs.Count + auds.Count);

        var dupes = allIds.GroupBy(x => x, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.Empty(dupes);

        // 1. Standard ZIP must stay on archive.zip (never hijacked by VnMaker ZIP)
        using (var zipMs = new MemoryStream())
        {
            using (var z = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var e = z.CreateEntry("hello.txt");
                using var s = e.Open();
                s.Write(SamplePayload);
            }
            byte[] zipBytes = zipMs.ToArray();
            using var zipSrc = new MemoryBinarySource(zipBytes);
            Assert.Equal("archive.zip", registry.MatchArchive("game.zip", zipSrc, DefaultCtx.Limits)?.Format.FormatId);
            Assert.False(Track3Archives["archive.vnmaker.zip"].Probe("game.zip", zipSrc, DefaultCtx.Limits).IsMatch);
        }

        // 2. Plain PNG / OGG / MP3 must NOT match VnMaker readers
        using (var pngSrc = new MemoryBinarySource(SamplePng))
        {
            Assert.False(Track3Images["image.vnmaker.png"].Probe("a.png", pngSrc, DefaultCtx.Limits).IsMatch);
            Assert.Null(registry.MatchImage("a.png", pngSrc, DefaultCtx.Limits));
            Assert.Equal("image.standard.magic", registry.MatchImage("a.bin", pngSrc, DefaultCtx.Limits)?.Decoder.FormatId);
        }
        byte[] plainOgg = [.. "OggS\0\x02"u8, .. new byte[20], 1, 4, .. "test"u8];
        using (var oggSrc = new MemoryBinarySource(plainOgg))
            Assert.False(Track3Audio["audio.vnmaker.ogg"].Probe("a.ogg", oggSrc, DefaultCtx.Limits).IsMatch);
        byte[] plainMp3 = [.. "ID3\x03\x00\x00\x00\x00\x00\x00"u8, 0xFF, 0xFB, 0x90, 0x00, 0x00, 0x00];
        using (var mp3Src = new MemoryBinarySource(plainMp3))
            Assert.False(Track3Audio["audio.vnmaker.mp3"].Probe("a.mp3", mp3Src, DefaultCtx.Limits).IsMatch);

        // 3. Eushully AGF vs Aoi AGF
        byte[] eushullyAgf = new byte[80];
        "ACGF"u8.CopyTo(eushullyAgf);
        BinaryPrimitives.WriteUInt32LittleEndian(eushullyAgf.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(eushullyAgf.AsSpan(12, 4), 60);
        BinaryPrimitives.WriteUInt32LittleEndian(eushullyAgf.AsSpan(20, 4), 40);
        using (var euSrc = new MemoryBinarySource(eushullyAgf))
            Assert.False(Track3Images["image.aoi.agf"].Probe("a.agf", euSrc, DefaultCtx.Limits).IsMatch);

        // 4. CDPA PACK vs Tamamo PACK_FILE001
        byte[] cdpa = new byte[8 + 40 + 4];
        "PACK"u8.CopyTo(cdpa);
        BinaryPrimitives.WriteInt32LittleEndian(cdpa.AsSpan(4, 4), 1);
        "a.bin"u8.CopyTo(cdpa.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(cdpa.AsSpan(8 + 32, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(cdpa.AsSpan(8 + 36, 4), 48);
        using (var cdpaSrc = new MemoryBinarySource(cdpa))
        {
            Assert.Equal("archive.cdpa.pack", registry.MatchArchive("a.pack", cdpaSrc, DefaultCtx.Limits)?.Format.FormatId);
            Assert.False(Track3Archives["archive.tamamo.pck"].Probe("a.pack", cdpaSrc, DefaultCtx.Limits).IsMatch);
        }

        // 5. Plain PE .exe must NOT match YuukiNovel, CP3, or CPF
        using (var peSrc = new MemoryBinarySource(MakePe32()))
        {
            Assert.False(Track3Archives["archive.yuukinovel.packagefile2"].Probe("app.exe", peSrc, DefaultCtx.Limits).IsMatch);
            Assert.False(Track3Archives["archive.comicplayer.cp3"].Probe("app.exe", peSrc, DefaultCtx.Limits).IsMatch);
            Assert.False(Track3Archives["archive.comicplayer.cpf"].Probe("app.exe", peSrc, DefaultCtx.Limits).IsMatch);
        }

        // 6. Cancellation test
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var cancelSrc = new MemoryBinarySource(BuildMorningTtd("a.txt", SamplePayload, false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Track3Archives["archive.morning.ttd"].OpenAsync("a.ttd", cancelSrc, new OperationContext { CancellationToken = cts.Token }).AsTask());
    }

    private static byte[] BuildMorningTtd(string entryName, byte[] payload, bool dsff)
    {
        uint key = 0x12345678u;
        byte[] stored = dsff ? [.. "DSFF"u8, 0, 0, 0, 0, .. LzssLiteralsOnly(payload)] : payload;
        int dataOff = 0x14 + 0x2C;
        byte[] buf = new byte[dataOff + stored.Length];
        ".FRC"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), key);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x0C, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x14, 4), (uint)stored.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x18, 4), (uint)dataOff);
        Sjis.GetBytes(entryName).CopyTo(buf, 0x14 + 12);
        for (int i = 0; i < 0x2C; i += 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0x14 + i, 4)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x14 + i, 4), v);
        }
        stored.CopyTo(buf, dataOff);
        return buf;
    }

    [Fact]
    public async Task MorningArchivesRoundTrip()
    {
        // PAK (with PNG header restoration + explicit key)
        byte[] key = Wave6Schemes.GetBytesProperty("PAK/MORNING", "DefaultKey")!;
        byte[] pngNoSig = SamplePng[8..];
        int dataOff = 8 + 0x200;
        byte[] pak = new byte[dataOff + pngNoSig.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(0, 4), 0x58668F8Bu);
        BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(4, 4), 1);
        byte[] block = new byte[0x200];
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(4, 4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(8, 4), (uint)dataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(12, 4), (uint)pngNoSig.Length);
        "img.png"u8.CopyTo(block.AsSpan(16));
        for (int i = 0; i < 0x200; i++) block[i] ^= key[i % key.Length];
        block.CopyTo(pak, 8);
        pngNoSig.CopyTo(pak, dataOff);
        var pakFiles = await ExtractAllAsync("archive.morning.pak", "a.pak", pak);
        Assert.Equal(SamplePng, pakFiles["img.png"]);

        // Wrong explicit morning_key -> ProtectedResource
        using (var src = new MemoryBinarySource(pak))
        {
            var bad = await Track3Archives["archive.morning.pak"].OpenAsync("a.pak", src, WithKeys(("morning_key", "00112233")));
            Assert.False(bad.IsSuccess);
            Assert.Equal(DiagnosticCode.ProtectedResource, bad.Error!.Code);
        }

        // TTD (plain & DSFF LZSS)
        var ttdRaw = await ExtractAllAsync("archive.morning.ttd", "a.ttd", BuildMorningTtd("a.txt", SamplePayload, false));
        Assert.Equal(SamplePayload, ttdRaw["a.txt"]);
        var ttdLz = await ExtractAllAsync("archive.morning.ttd", "b.ttd", BuildMorningTtd("b.txt", SamplePayload, true));
        Assert.Equal(SamplePayload, ttdLz["b.txt"]);
    }

    [Fact]
    public async Task MusicaArchivesRoundTrip()
    {
        // MIP (res.mip + sc.mip with synthetic PE32 BSF.exe + MissingCompanion)
        byte[] table = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(4, 4), (uint)(SamplePng.Length - 8));
        byte[] resData = SamplePng[8..].Select(b => (byte)(b ^ 0xFF)).ToArray();
        byte[] exeRes = MakePe32(imageBase: 0x400000, secVa: 0x2E100, secData: table);
        var resResolver = new MapCompanionResolver(new(StringComparer.OrdinalIgnoreCase) { ["BSF.exe"] = exeRes });
        var resFiles = await ExtractAllAsync("archive.musica.mip", "res.mip", resData,
            new OperationContext { CompanionResolver = resResolver }, skipTruncatedCheck: true);
        Assert.Equal(SamplePng, resFiles["0000.png"]);

        byte[] scTable = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(scTable.AsSpan(4, 4), (uint)SamplePayload.Length);
        byte[] scData = SamplePayload.Select(b => (byte)(b ^ 0xFF)).ToArray();
        byte[] exeSc = MakePe32(imageBase: 0x400000, secVa: 0x2F1D0, secData: scTable);
        var scResolver = new MapCompanionResolver(new(StringComparer.OrdinalIgnoreCase) { ["BSF.exe"] = exeSc });
        var scFiles = await ExtractAllAsync("archive.musica.mip", "sc.mip", scData,
            new OperationContext { CompanionResolver = scResolver }, skipTruncatedCheck: true);
        Assert.Equal(SamplePayload, scFiles["0000"]);

        using (var src = new MemoryBinarySource(resData))
        {
            var missing = await Track3Archives["archive.musica.mip"].OpenAsync("res.mip", src, DefaultCtx);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error!.Code);
        }

        // PAK (negated bytes)
        byte[] name = "hello.txt\0"u8.ToArray();
        uint recLen = (uint)(name.Length + 8);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(1);
        bw.Write(recLen);
        bw.Write(name);
        bw.Write((uint)SamplePayload.Length);
        bw.Write(0u);
        bw.Write(SamplePayload);
        byte[] negPak = ms.ToArray().Select(b => unchecked((byte)-b)).ToArray();
        var pakFiles = await ExtractAllAsync("archive.musica.pak", "data.pak", negPak);
        Assert.Equal(SamplePayload, pakFiles["hello.txt"]);
    }

    [Fact]
    public async Task TailCafAndTamamoPckRoundTrip()
    {
        // Tail CAF with PREN, CFP0, and HP (single-symbol/two-symbol tree)
        byte[] pren = [.. "PREN"u8, 0, 0, 0, 0, 5, 0, 0, 0, 0xAA, 0, 0, 0, 0xAA, 5, (byte)'Z'];
        byte[] cfp0 = [.. "CFP0"u8, 0, 0, 0, 0, 5, 0, 0, 0, 0, 3, (byte)'A', (byte)'B', (byte)'C', 6, 3, 0, 2, 0, 15];
        using var hpMs = new MemoryStream();
        using (var hw = new BinaryWriter(hpMs, Encoding.ASCII, leaveOpen: true))
        {
            hw.Write("HP\0\0"u8);
            hw.Write(0);
            hw.Write(4); // unpackedSize
            hw.Write(0x100); // rootToken
            hw.Write(1); // nodeCount => totalNodes = 1 + 0x100 - 0xFF = 2? Need only 1 internal node: nodeCount = 0
            hpMs.Seek(-4, SeekOrigin.Current);
            hw.Write(0); // nodeCount = 0 => totalNodes = 1
            hw.Write(4); // packedCount
            hw.Write(0x100); hw.Write((int)'X'); hw.Write((int)'Y'); // root 0x100: 0->'X', 1->'Y'
            hw.Write((byte)0b0101_0000); // X Y X Y
        }
        byte[] hp = hpMs.ToArray();

        byte[] names = "sub\0a.bin\0b.bin\0c.bin\0"u8.ToArray();
        int idxOff = 0x1C;
        int idxSize = 3 * 0x14;
        int namesOff = idxOff + idxSize;
        using var cafMs = new MemoryStream();
        using (var cw = new BinaryWriter(cafMs, Encoding.ASCII, leaveOpen: true))
        {
            cw.Write("CAF0"u8); cw.Write(0); cw.Write(3);
            cw.Write(idxOff); cw.Write(idxSize); cw.Write(namesOff); cw.Write(names.Length);
            cw.Write(0); cw.Write(0); cw.Write(4); cw.Write(0); cw.Write(pren.Length);
            cw.Write(0); cw.Write(-1); cw.Write(10); cw.Write(pren.Length); cw.Write(cfp0.Length);
            cw.Write(0); cw.Write(-1); cw.Write(16); cw.Write(pren.Length + cfp0.Length); cw.Write(hp.Length);
            cw.Write(names);
            cw.Write(pren); cw.Write(cfp0); cw.Write(hp);
        }
        var cafFiles = await ExtractAllAsync("archive.tail.caf", "a.caf", cafMs.ToArray());
        Assert.Equal("ZZZZZ"u8.ToArray(), cafFiles["sub/a.bin"]);
        Assert.Equal("ABCAB"u8.ToArray(), cafFiles["b.bin"]);
        Assert.Equal("XYXY"u8.ToArray(), cafFiles["c.bin"]);

        // Tamamo PCK (raw type=0, Blowfish type=1, Blowfish+BZip2 type=3)
        byte[] key = "aC6Bjma36a"u8.ToArray();
        var encBf = MinoriPazArchiveFormat.CreateLittleEndianBlowfish(key, forEncryption: true);

        byte[] rawEntry = SamplePayload;
        byte[] encPlain = new byte[(SamplePayload.Length + 7) & ~7];
        SamplePayload.CopyTo(encPlain, 0);
        MinoriPazArchiveFormat.TransformBlowfishLe(encBf, encPlain);
        byte[] encBz2 = new byte[(SampleBz2.Length + 7) & ~7];
        SampleBz2.CopyTo(encBz2, 0);
        MinoriPazArchiveFormat.TransformBlowfishLe(encBf, encBz2);

        using var idxMs = new MemoryStream();
        using (var iw = new BinaryWriter(idxMs, Encoding.ASCII, leaveOpen: true))
        {
            iw.Write(rawEntry.Length); iw.Write("raw.bin\0"u8); iw.Write(rawEntry.Length);
            iw.Write(SamplePayload.Length); iw.Write("bf.bin\0"u8); iw.Write(encPlain.Length);
            iw.Write(SampleBz2Plain.Length); iw.Write("bz.bin\0"u8); iw.Write(encBz2.Length);
            while (idxMs.Length % 8 != 0) iw.Write((byte)0);
        }
        byte[] idxBytes = idxMs.ToArray();
        MinoriPazArchiveFormat.TransformBlowfishLe(encBf, idxBytes);

        using var pckMs = new MemoryStream();
        using (var pw = new BinaryWriter(pckMs, Encoding.ASCII, leaveOpen: true))
        {
            pw.Write("PACK_FILE001"u8);
            pw.Write(3);
            pw.Write(idxBytes.Length);
            pw.Write(idxBytes);
            pw.Write((byte)0); pw.Write(rawEntry);
            pw.Write((byte)1); pw.Write(encPlain);
            pw.Write((byte)3); pw.Write(encBz2);
        }
        var pckFiles = await ExtractAllAsync("archive.tamamo.pck", "a.pck", pckMs.ToArray());
        Assert.Equal(SamplePayload, pckFiles["raw.bin"]);
        Assert.Equal(SamplePayload, pckFiles["bf.bin"]);
        Assert.Equal(SampleBz2Plain, pckFiles["bz.bin"]);
    }

    [Fact]
    public async Task TopCatArchivesRoundTrip()
    {
        // TCD1
        byte[] nameEnc = "a.bin"u8.ToArray().Select(b => unchecked((byte)(b + 0x57))).Concat([(byte)0]).ToArray();
        uint idxOff = 16;
        uint namesOff = 24;
        uint dataOff = (uint)(namesOff + nameEnc.Length);
        byte[] tcd1 = new byte[dataOff + SamplePayload.Length];
        "TCD1"u8.CopyTo(tcd1);
        BinaryPrimitives.WriteInt32LittleEndian(tcd1.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(tcd1.AsSpan(8, 4), idxOff);
        BinaryPrimitives.WriteUInt32LittleEndian(tcd1.AsSpan(12, 4), namesOff);
        BinaryPrimitives.WriteUInt32LittleEndian(tcd1.AsSpan(16, 4), unchecked(dataOff + (idxOff << 8)));
        BinaryPrimitives.WriteUInt32LittleEndian(tcd1.AsSpan(20, 4), (uint)(dataOff + SamplePayload.Length));
        nameEnc.CopyTo(tcd1, (int)namesOff);
        SamplePayload.CopyTo(tcd1, (int)dataOff);
        var tcd1Files = await ExtractAllAsync("archive.topcat.tcd1", "a.tcd", tcd1);
        Assert.Equal(SamplePayload, tcd1Files["a.bin"]);

        // TCD3 with .TSF (LZ + ROR1), .SPD (key-protected), .OGG (CRC restore)
        int tcdKey = 327047585; // Atori no Sora to Shinchuu no Tsuki
        byte[] tsfEnc = [.. BitConverter.GetBytes(SamplePayload.Length), .. LzssLiteralsOnly(SamplePayload.Select(b => Wave2.RotL8(b, 1)).ToArray())];
        byte[] spdPlain = new byte[0x14 + 4];
        "SPDC"u8.CopyTo(spdPlain);
        byte[] spdEnc = (byte[])spdPlain.Clone();
        for (int i = 0; i < 5; i++)
        {
            int w = BinaryPrimitives.ReadInt32LittleEndian(spdEnc.AsSpan(i * 4, 4));
            BinaryPrimitives.WriteInt32LittleEndian(spdEnc.AsSpan(i * 4, 4), unchecked(w - tcdKey * (3 + i)));
        }
        byte[] ogg = [.. "OggS\0\x02"u8, .. new byte[16], 0, 0, 0, 0, 1, 4, (byte)'d', (byte)'a', (byte)'t', (byte)'a'];
        uint expectedCrc = ClassicWavHelper.ComputeOggCrc32(ogg);

        // Build 3-section TCD3 (sections 1=.TSF, 2=.SPD, 3=.OGG)
        using var tcdMs = new MemoryStream();
        tcdMs.Write("TCD3"u8);
        tcdMs.Write(BitConverter.GetBytes(3)); // totalCount
        byte[] secTable = new byte[5 * 0x20];
        tcdMs.Write(secTable);

        void WriteSection(int secIdx, string dirName, string fileName, byte[] entryData)
        {
            uint sectionIndexOff = (uint)tcdMs.Position;
            byte secKey = 0x11;
            byte[] dn = new byte[8];
            Sjis.GetBytes(dirName).CopyTo(dn, 0);
            for (int i = 0; i < dn.Length; i++) dn[i] = unchecked((byte)(dn[i] + secKey));
            byte[] fn = new byte[8];
            Sjis.GetBytes(fileName).CopyTo(fn, 0);
            for (int i = 0; i < fn.Length; i++) fn[i] = unchecked((byte)(fn[i] + secKey));
            uint entryDataOff = sectionIndexOff + 8 + 16 + 8 + 8;

            tcdMs.Write(dn);
            tcdMs.Write(BitConverter.GetBytes(1)); tcdMs.Write(BitConverter.GetBytes(0)); tcdMs.Write(BitConverter.GetBytes(0)); tcdMs.Write(BitConverter.GetBytes(0));
            tcdMs.Write(fn);
            tcdMs.Write(BitConverter.GetBytes(entryDataOff));
            tcdMs.Write(BitConverter.GetBytes(entryDataOff + (uint)entryData.Length));
            tcdMs.Write(entryData);

            int sp = secIdx * 0x20;
            BinaryPrimitives.WriteUInt32LittleEndian(secTable.AsSpan(sp, 4), (uint)entryData.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(secTable.AsSpan(sp + 4, 4), sectionIndexOff);
            BinaryPrimitives.WriteInt32LittleEndian(secTable.AsSpan(sp + 8, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(secTable.AsSpan(sp + 12, 4), 8);
            BinaryPrimitives.WriteInt32LittleEndian(secTable.AsSpan(sp + 16, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(secTable.AsSpan(sp + 20, 4), 8);
        }

        WriteSection(1, "scr", "s1", tsfEnc);
        WriteSection(2, "cg", "p1", spdEnc);
        WriteSection(3, "bgm", "m1", ogg);
        byte[] tcd3 = tcdMs.ToArray();
        secTable.CopyTo(tcd3, 8);

        var tcd3Files = await ExtractAllAsync("archive.topcat.tcd3", "all.tcd", tcd3);
        Assert.Equal(SamplePayload, tcd3Files["scr/s1.TSF"]);
        Assert.Equal(spdPlain, tcd3Files["cg/p1.SPD"]);
        Assert.Equal(expectedCrc, BinaryPrimitives.ReadUInt32LittleEndian(tcd3Files["bgm/m1.OGG"].AsSpan(0x16, 4)));
    }

    [Fact]
    public async Task AnchorFpdRoundTrip()
    {
        byte[] archiveKey = Wave6Schemes.GetBytesProperty("FPD", "ArchiveKey")!;
        byte[] epkCtx = Wave6Schemes.GetBytesProperty("FPD", "EpkContext")!;

        // Build plain + zlib + .epk entries
        byte[] rawPlain = SamplePayload;
        byte[] rawPacked = ZlibCompress(SamplePayload);
        byte[] epkPlain = new byte[0x40];
        SamplePayload.CopyTo(epkPlain, 0);
        var epkCipher = new Mk2BlowfishCipher("test"u8, epkCtx);
        epkCipher.EncryptInPlace(epkPlain);
        // ArcFPD reads `last` from the pre-Blowfish-decrypt (post-archiveKey-XOR) buffer at ^0x20.
        BinaryPrimitives.WriteUInt32BigEndian(epkPlain.AsSpan(epkPlain.Length - 0x20, 4), (uint)SamplePayload.Length);

        byte[] names = ZlibCompress("a.bin\0b.bin\0test.epk\0"u8.ToArray());
        long indexLen = 3 * 32 + names.Length;
        long dataStart = 0x38 + indexLen;
        byte[] idxBuf = new byte[indexLen];
        void PutEntry(int i, long nameOff, long relOff, long sz, long unp)
        {
            int p = i * 32;
            BinaryPrimitives.WriteInt64BigEndian(idxBuf.AsSpan(p, 8), nameOff);
            BinaryPrimitives.WriteInt64BigEndian(idxBuf.AsSpan(p + 8, 8), relOff);
            BinaryPrimitives.WriteInt64BigEndian(idxBuf.AsSpan(p + 16, 8), sz);
            BinaryPrimitives.WriteInt64BigEndian(idxBuf.AsSpan(p + 24, 8), unp);
        }
        PutEntry(0, 0, 0, rawPlain.Length, 0);
        PutEntry(1, 6, rawPlain.Length, rawPacked.Length, SamplePayload.Length);
        PutEntry(2, 12, rawPlain.Length + rawPacked.Length, epkPlain.Length, 0);
        names.CopyTo(idxBuf, 3 * 32);
        for (int i = 0; i < idxBuf.Length; i++) idxBuf[i] ^= archiveKey[i % archiveKey.Length];

        byte[] EncryptData(byte[] d)
        {
            byte[] c = (byte[])d.Clone();
            for (int i = 0; i < c.Length; i++) c[i] ^= archiveKey[i % archiveKey.Length];
            return c;
        }

        using var ms = new MemoryStream();
        ms.Write("FPD\0"u8);
        byte[] hdr = new byte[0x34];
        BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteInt64BigEndian(hdr.AsSpan(4, 8), 3);
        BinaryPrimitives.WriteInt64BigEndian(hdr.AsSpan(12, 8), dataStart);
        ms.Write(hdr);
        ms.Write(idxBuf);
        ms.Write(EncryptData(rawPlain));
        ms.Write(EncryptData(rawPacked));
        ms.Write(EncryptData(epkPlain));

        var files = await ExtractAllAsync("archive.anchor.fpd", "data.fpd", ms.ToArray());
        Assert.Equal(SamplePayload, files["a.bin"]);
        Assert.Equal(SamplePayload, files["b.bin"]);
        Assert.Equal(SamplePayload, files["test.epk"]);
    }

    [Fact]
    public async Task ActgsArchivesRoundTrip()
    {
        byte[] key = Wave6Schemes.DecodeBase64(Wave6Schemes.GetObjectValues("CG/ACTGS", "KnownKeys")[0])!;

        // 1. CG
        byte[] cg = new byte[0x10 + 32 + SamplePayload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(cg.AsSpan(0, 4), 1u ^ BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(0, 4)));
        for (int i = 4; i < 12; i++) cg[i] = key[i % key.Length];
        byte[] rec = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0, 4), 0x30);
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(4, 4), (uint)SamplePayload.Length);
        "a.bin"u8.CopyTo(rec.AsSpan(8));
        for (int i = 0; i < 32; i++) rec[i] ^= key[i % key.Length];
        rec.CopyTo(cg, 0x10);
        byte[] encBody = (byte[])SamplePayload.Clone();
        for (int i = 0; i < encBody.Length; i++) encBody[i] ^= key[i % key.Length];
        encBody.CopyTo(cg, 0x30);
        var cgFiles = await ExtractAllAsync("archive.actgs.cg", "a.cg", cg);
        Assert.Equal(SamplePayload, cgFiles["a.bin"]);

        // 2. CG2
        byte[] lzPayload = [.. BitConverter.GetBytes(SamplePayload.Length), .. LzssLiteralsOnly(SamplePayload)];
        for (int i = 0; i < lzPayload.Length; i++) lzPayload[i] ^= key[i % key.Length];
        byte[] cg2 = new byte[0x1020 + lzPayload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(cg2.AsSpan(0, 4), 1);
        byte[] rec2 = new byte[0x20];
        BinaryPrimitives.WriteUInt32LittleEndian(rec2.AsSpan(0, 4), (uint)lzPayload.Length);
        "c.bin"u8.CopyTo(rec2.AsSpan(4));
        for (int i = 0; i < 0x20; i++) rec2[i] ^= key[i % key.Length];
        rec2.CopyTo(cg2, 0x1000);
        lzPayload.CopyTo(cg2, 0x1020);
        var cg2Files = await ExtractAllAsync("archive.actgs.cg2", "b.cg", cg2);
        Assert.Equal(SamplePayload, cg2Files["c.bin"]);

        // 3. DAT (encrypted .scr + "PAK " LZSS)
        byte[] scrPlain = "Nhello script"u8.ToArray();
        byte[] scrEnc = (byte[])scrPlain.Clone();
        scrEnc[0] = (byte)'X';
        for (int i = 1; i < scrEnc.Length; i++) scrEnc[i] ^= key[(i - 1) % key.Length];
        byte[] pakInner = LzssLiteralsOnly(SamplePayload);
        byte[] pakEntry = [.. "PAK "u8, .. BitConverter.GetBytes(pakInner.Length), .. BitConverter.GetBytes(SamplePayload.Length), .. pakInner];
        int datDataOff = 0x10 + 2 * 0x20;
        byte[] dat = new byte[datDataOff + scrEnc.Length + pakEntry.Length];
        BinaryPrimitives.WriteInt32LittleEndian(dat.AsSpan(0, 4), 2);
        void PutDat(int i, uint off, uint sz, string n)
        {
            byte[] r = new byte[0x20];
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(0, 4), off);
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4, 4), sz);
            Encoding.ASCII.GetBytes(n).CopyTo(r, 8);
            for (int k = 0; k < 0x20; k++) r[k] ^= key[(i * 0x20 + k) % key.Length];
            r.CopyTo(dat, 0x10 + i * 0x20);
        }
        PutDat(0, (uint)datDataOff, (uint)scrEnc.Length, "s.scr");
        PutDat(1, (uint)(datDataOff + scrEnc.Length), (uint)pakEntry.Length, "p.bin");
        scrEnc.CopyTo(dat, datDataOff);
        pakEntry.CopyTo(dat, datDataOff + scrEnc.Length);
        var datFiles = await ExtractAllAsync("archive.actgs.dat", "d.dat", dat);
        Assert.Equal(scrPlain, datFiles["s.scr"]);
        Assert.Equal(SamplePayload, datFiles["p.bin"]);
    }

    [Fact]
    public async Task AdvRunAndBonkArchivesRoundTrip()
    {
        // AdvRun ARD with Game.Inf + MissingCompanion check
        byte[] conf = Encoding.ASCII.GetBytes("@gcode(\"KEY12X\")\n\0");
        byte[] infBody = [0, 0, 0, 0, .. ZlibCompress(conf)];
        byte[] infKey = "1#jk@oih%6"u8.ToArray();
        for (int i = 0; i < infBody.Length; i++) infBody[i] ^= infKey[i % infKey.Length];

        byte[] snfBody = [0, 0, 0, 0, .. ZlibCompress(SamplePayload)];
        byte[] ardKey = "KEY12"u8.ToArray();
        for (int i = 0; i < snfBody.Length; i++) snfBody[i] ^= ardKey[i % ardKey.Length];

        byte[] ard = new byte[0x100 + 0x2D + snfBody.Length];
        "ARD0"u8.CopyTo(ard.AsSpan(4));
        BinaryPrimitives.WriteInt32LittleEndian(ard.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ard.AsSpan(0x100, 4), 0x100 + 0x2D);
        BinaryPrimitives.WriteUInt32LittleEndian(ard.AsSpan(0x104, 4), (uint)snfBody.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(ard.AsSpan(0x108, 4), (uint)snfBody.Length);
        "s.snf"u8.CopyTo(ard.AsSpan(0x10C));
        snfBody.CopyTo(ard, 0x100 + 0x2D);

        var ardResolver = new MapCompanionResolver(new(StringComparer.OrdinalIgnoreCase) { ["Game.Inf"] = infBody });
        var ardFiles = await ExtractAllAsync("archive.advrun.ard", "a.ard", ard,
            new OperationContext { CompanionResolver = ardResolver });
        Assert.Equal(SamplePayload, ardFiles["s.snf"]);

        using (var src = new MemoryBinarySource(ard))
        {
            var missing = await Track3Archives["archive.advrun.ard"].OpenAsync("a.ard", src, DefaultCtx);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error!.Code);
        }

        // Bonk PACK (sparse data_002.pack, size 0x01F9B000, testing raw entry and SLID entry)
        byte[] slidBody = LzssLiteralsOnly(SamplePayload);
        byte[] slid = new byte[16 + slidBody.Length];
        "SLID"u8.CopyTo(slid);
        BinaryPrimitives.WriteUInt32LittleEndian(slid.AsSpan(4, 4), (uint)SamplePayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(slid.AsSpan(8, 4), (uint)slidBody.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(slid.AsSpan(12, 2), 0x1000);
        slidBody.CopyTo(slid, 16);

        using var sparse = new SparseBinarySource(0x01F9B000L, (0L, SamplePayload), (0x000D8800L, slid));
        var bonkFmt = Track3Archives["archive.bonk.pack"];
        Assert.True(bonkFmt.Probe("data_002.pack", sparse, DefaultCtx.Limits).IsMatch);
        var bonkOpen = await bonkFmt.OpenAsync("data_002.pack", sparse, DefaultCtx);
        Assert.True(bonkOpen.IsSuccess);
        await using var bonkSession = bonkOpen.Value;
        ArchiveEntry? entry0 = null, entry1 = null;
        await foreach (var e in bonkSession.EnumerateEntriesAsync(DefaultCtx))
        {
            if (e.NormalizedPath.EndsWith("wipe.png")) entry0 = e;
            if (e.NormalizedPath.EndsWith("ntr_wipe_000.png")) entry1 = e;
        }
        Assert.NotNull(entry0);
        Assert.NotNull(entry1);
        using (var s0 = (await bonkSession.OpenEntrySourceAsync(entry0!.Id, DefaultCtx)).Value)
            Assert.Equal(SamplePayload, s0.ReadBytesAt(0, SamplePayload.Length));
        using (var s1 = (await bonkSession.OpenEntrySourceAsync(entry1!.Id, DefaultCtx)).Value)
            Assert.Equal(SamplePayload, s1.ReadBytesAt(0, SamplePayload.Length));
    }

    [Fact]
    public async Task ComicPlayerArchivesRoundTrip()
    {
        // CP3 (standalone + PE overlay, encrypted + zlib)
        byte[] encKey = Enumerable.Range(0, 0x100).Select(i => (byte)(i ^ 0x5A)).ToArray();
        byte[] zdata = ZlibCompress(SamplePayload);
        for (int i = 0; i < zdata.Length; i++) zdata[i] ^= encKey[i & 0xFF];
        byte[] entryName = "page1.cf3"u8.ToArray();

        using var cp3Ms = new MemoryStream();
        cp3Ms.Write("CM3PKG\0\0"u8);
        cp3Ms.Write(new byte[0x110]);
        cp3Ms.Write(encKey);
        // offset = 0x218
        cp3Ms.Write("LI\0\0\0\0"u8);
        cp3Ms.WriteByte((byte)entryName.Length);
        cp3Ms.Write(entryName);
        byte[] flagsBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(flagsBytes, 0x80080000u); // packed + encrypted
        cp3Ms.Write(flagsBytes);
        cp3Ms.Write(new byte[4]); // sizePos is at +8 from flagsPos
        byte[] sizeBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(sizeBytes, (uint)zdata.Length);
        cp3Ms.Write(sizeBytes);
        cp3Ms.Write(new byte[8]); // +12 to dataOff
        cp3Ms.Write(zdata);
        cp3Ms.Write("EP"u8);
        byte[] cp3 = cp3Ms.ToArray();

        var cp3Files = await ExtractAllAsync("archive.comicplayer.cp3", "book.cp3", cp3);
        Assert.Equal(SamplePayload, cp3Files["page1.cf3"]);
        byte[] cp3Exe = MakePe32(overlay: [.. new byte[0x100], .. cp3]);
        var cp3ExeFiles = await ExtractAllAsync("archive.comicplayer.cp3", "book.exe", cp3Exe, skipTruncatedCheck: true);
        Assert.Equal(SamplePayload, cp3ExeFiles["page1.cf3"]);

        // CPF (standalone CM3PKG + PE overlay ICM95)
        byte[] BuildCpf(string magic)
        {
            byte[] packed = ZlibCompress(SamplePayload);
            byte[] buf = new byte[0x10C + 0x110 + packed.Length];
            Encoding.ASCII.GetBytes(magic).CopyTo(buf, 0);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x108, 4), 1);
            "doc.csf"u8.CopyTo(buf.AsSpan(0x10C));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10C + 0x100, 4), 0x80000000u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10C + 0x108, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10C + 0x10C, 4), (uint)packed.Length);
            packed.CopyTo(buf, 0x10C + 0x110);
            return buf;
        }
        var cpfFiles = await ExtractAllAsync("archive.comicplayer.cpf", "a.cpf", BuildCpf("CM3PKG"));
        Assert.Equal(SamplePayload, cpfFiles["doc.csf"]);
        byte[] cpfExe = MakePe32(overlay: [.. new byte[0x100], .. BuildCpf("ICM95")]);
        var cpfExeFiles = await ExtractAllAsync("archive.comicplayer.cpf", "a.exe", cpfExe, skipTruncatedCheck: true);
        Assert.Equal(SamplePayload, cpfExeFiles["doc.csf"]);
    }

    [Fact]
    public async Task GssLsdArchiveRoundTrip()
    {
        // Build RLE 'R' + delta 'B' payload
        byte[] plain = "AABBBCCCCD"u8.ToArray();
        byte[] delta = new byte[plain.Length];
        for (int i = 0; i < plain.Length; i++)
            delta[i] = i == 0 ? unchecked((byte)-plain[i]) : unchecked((byte)(plain[i - 1] - plain[i]));
        byte[] rle = [(byte)(0x40 | delta.Length), .. delta];
        byte[] arcEntryR = [.. "LSD\x1A"u8, (byte)'B', (byte)'R', .. BitConverter.GetBytes(plain.Length), 0, 0, .. rle];

        // Build minimal Huffman 'H' payload: 1-bit code 0->'X', 1-bit code 1->'Y'
        using var hMs = new MemoryStream();
        hMs.WriteByte(1); hMs.WriteByte(0);
        for (int sym = 0; sym < 256; sym++)
        {
            if (sym == 'X') { hMs.WriteByte(1); hMs.WriteByte(0); }
            else if (sym == 'Y') { hMs.WriteByte(1); hMs.WriteByte(1); }
            else hMs.WriteByte(0);
        }
        hMs.WriteByte(0b0000_1010); // LSB-first: 0(X),1(Y),0(X),1(Y)
        byte[] hData = hMs.ToArray();
        byte[] arcEntryH = [.. "LSD\x1A"u8, (byte)'N', (byte)'H', .. BitConverter.GetBytes(4), 0, 0, .. hData];

        // Build D-mode payload: 4 words using idx=0 (value = 0 + 0 = 0, sign=0, 5 bits of 0)
        byte[] arcEntryD = [.. "LSD\x1A"u8, (byte)'N', (byte)'D', .. BitConverter.GetBytes(4), 0, 0, 0, 0, 0, 0];

        byte[] arc = [.. arcEntryR, .. arcEntryH, .. arcEntryD];
        using var binMs = new MemoryStream();
        binMs.Write("LSDARC V.100"u8);
        binMs.Write(BitConverter.GetBytes(3));
        void AddRec(int off, int unp, int sz, string n)
        {
            binMs.Write(BitConverter.GetBytes(1));
            binMs.Write(BitConverter.GetBytes(off));
            binMs.Write(BitConverter.GetBytes(unp));
            binMs.Write(BitConverter.GetBytes(sz));
            binMs.Write(Encoding.ASCII.GetBytes(n));
            binMs.WriteByte(0);
        }
        AddRec(0, plain.Length, arcEntryR.Length, "r.bin");
        AddRec(arcEntryR.Length, 4, arcEntryH.Length, "h.bin");
        AddRec(arcEntryR.Length + arcEntryH.Length, 4, arcEntryD.Length, "d.bin");
        byte[] bin = binMs.ToArray();

        var resolver = new MapCompanionResolver(new(StringComparer.OrdinalIgnoreCase) { ["data.arc"] = arc, ["data.BIN"] = bin });
        var filesFromBin = await ExtractAllAsync("archive.gss.lsd", "data.bin", bin, new OperationContext { CompanionResolver = resolver });
        Assert.Equal(plain, filesFromBin["r.bin"]);
        Assert.Equal("XYXY"u8.ToArray(), filesFromBin["h.bin"]);
        Assert.Equal([0, 0, 0, 0], filesFromBin["d.bin"]);

        var filesFromArc = await ExtractAllAsync("archive.gss.lsd", "data.arc", arc, new OperationContext { CompanionResolver = resolver });
        Assert.Equal(plain, filesFromArc["r.bin"]);

        // Missing companion
        using var onlyBin = new MemoryBinarySource(bin);
        var miss = await Track3Archives["archive.gss.lsd"].OpenAsync("data.bin", onlyBin, DefaultCtx);
        Assert.False(miss.IsSuccess);
        Assert.Equal(DiagnosticCode.MissingCompanion, miss.Error!.Code);
    }

    [Fact]
    public async Task HexenhausArchivesRoundTrip()
    {
        // 1. ARCC
        byte[] encName = "t.bin"u8.ToArray().Select(b => (byte)(b ^ 0x69)).ToArray();
        int cinfPos = 0x38 + 4 + 8 + 4 + 8 + 4;
        int addrPos = cinfPos + 6 + 4 + encName.Length + 2;
        int filePos = addrPos + 4 + 12;
        byte[] arcc = new byte[filePos + 0x22 + SamplePayload.Length];
        "ARCC"u8.CopyTo(arcc);
        BinaryPrimitives.WriteInt32LittleEndian(arcc.AsSpan(0x14, 4), 1);
        "NAME"u8.CopyTo(arcc.AsSpan(0x2A));
        BinaryPrimitives.WriteInt64LittleEndian(arcc.AsSpan(0x2E, 8), addrPos);
        "NIDX"u8.CopyTo(arcc.AsSpan(0x38));
        "EIDX"u8.CopyTo(arcc.AsSpan(0x38 + 12));
        "CINF"u8.CopyTo(arcc.AsSpan(0x38 + 24));
        BinaryPrimitives.WriteUInt16LittleEndian(arcc.AsSpan(cinfPos + 6, 2), (ushort)encName.Length);
        encName.CopyTo(arcc, cinfPos + 10);
        "ADDR"u8.CopyTo(arcc.AsSpan(addrPos));
        BinaryPrimitives.WriteInt64LittleEndian(arcc.AsSpan(addrPos + 6, 8), filePos);
        "FILE"u8.CopyTo(arcc.AsSpan(filePos));
        BinaryPrimitives.WriteUInt32LittleEndian(arcc.AsSpan(filePos + 0x18, 4), (uint)SamplePayload.Length);
        SamplePayload.CopyTo(arcc, filePos + 0x22);
        var arccFiles = await ExtractAllAsync("archive.hexenhaus.arcc", "a.arc", arcc);
        Assert.Equal(SamplePayload, arccFiles["t.bin"]);

        // 2. ODIO (ONCE + ROR4)
        byte[] odioPayload = [.. "ONCE"u8, .. new byte[0x28], .. SamplePayload.Select(b => Wave2.RotL8(b, 4))];
        byte[] odio = new byte[0x18 + odioPayload.Length];
        "ODIO"u8.CopyTo(odio);
        BinaryPrimitives.WriteUInt32LittleEndian(odio.AsSpan(0x0A, 4), 0xCCAE01FFu);
        BinaryPrimitives.WriteUInt32LittleEndian(odio.AsSpan(0x12, 4), 0x18);
        odioPayload.CopyTo(odio, 0x18);
        var odioFiles = await ExtractAllAsync("archive.hexenhaus.odio", "bgm.bin", odio);
        Assert.Equal(SamplePayload, odioFiles["bgm#0000.ogg"]);

        // 3. WAG (nibble-swapped DATA/FNNE/IMGD)
        byte[] imgd = [.. "IMGD"u8, .. BitConverter.GetBytes(SamplePng.Length), 0, 0, 0, 0, 0, 0, 0, 0, .. SamplePng];
        byte[] fnneName = "a.png"u8.ToArray();
        using var secMs = new MemoryStream();
        secMs.Write("DATA"u8); secMs.Write(BitConverter.GetBytes(2)); secMs.Write(new byte[2]);
        secMs.Write("FNNE"u8); secMs.Write(BitConverter.GetBytes(fnneName.Length + 2)); secMs.Write(new byte[2]); secMs.Write(fnneName); secMs.Write(new byte[2]);
        secMs.Write(imgd); secMs.Write(new byte[2]);
        byte[] encSec = secMs.ToArray().Select(b => Wave2.RotL8(b, 4)).ToArray();
        byte[] wag = new byte[0x4E + encSec.Length];
        "IAF_"u8.CopyTo(wag);
        BinaryPrimitives.WriteInt32LittleEndian(wag.AsSpan(6, 4), 1);
        byte[] offBytes = BitConverter.GetBytes(0x4E).Select(b => Wave2.RotL8(b, 4)).ToArray();
        offBytes.CopyTo(wag, 0x4A);
        encSec.CopyTo(wag, 0x4E);
        var wagFiles = await ExtractAllAsync("archive.hexenhaus.wag", "g.wag", wag);
        Assert.Equal(imgd, wagFiles["a.png"]);
    }

    [Fact]
    public async Task MarbleArchivesRoundTrip()
    {
        // 1. DNS
        byte[] dns = new byte[0x8000 + SamplePayload.Length];
        "scr01"u8.CopyTo(dns);
        BinaryPrimitives.WriteUInt32LittleEndian(dns.AsSpan(8, 4), 0x8000);
        BinaryPrimitives.WriteUInt32LittleEndian(dns.AsSpan(12, 4), (uint)SamplePayload.Length);
        SamplePayload.Select(b => unchecked((byte)-b)).ToArray().CopyTo(dns, 0x8000);
        var dnsFiles = await ExtractAllAsync("archive.marble.dns", "data.dns", dns);
        Assert.Equal(SamplePayload, dnsFiles["scr01.S"]);

        // 2. MBLGRA
        byte[] zBmp = ZlibCompress(SamplePayload);
        byte[] gra = new byte[8 + 16 + zBmp.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(gra.AsSpan(0, 4), 8);
        BinaryPrimitives.WriteInt32LittleEndian(gra.AsSpan(4, 4), 1);
        "IMG1"u8.CopyTo(gra.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(gra.AsSpan(16, 4), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(gra.AsSpan(20, 4), (uint)zBmp.Length);
        zBmp.CopyTo(gra, 24);
        var graFiles = await ExtractAllAsync("archive.marble.mblgra", "mg_gra.mbl", gra);
        Assert.Equal(SamplePayload, graFiles["img1.bmp"]);

        // 3. MBL (with double-string extension and script password XOR)
        byte[] pw = Sjis.GetBytes("naze"); // Chikatetsu Fuusa Jiken
        byte[] scrEnc = SamplePayload.Select((b, i) => (byte)(b ^ pw[i % pw.Length])).ToArray();
        int mblIdx = 8;
        int mblData = mblIdx + 16 + 8;
        byte[] mbl = new byte[mblData + scrEnc.Length];
        BinaryPrimitives.WriteInt32LittleEndian(mbl.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mbl.AsSpan(4, 4), 16);
        "S01\0s\0"u8.CopyTo(mbl.AsSpan(mblIdx));
        BinaryPrimitives.WriteUInt32LittleEndian(mbl.AsSpan(mblIdx + 16, 4), (uint)mblData);
        BinaryPrimitives.WriteUInt32LittleEndian(mbl.AsSpan(mblIdx + 20, 4), (uint)scrEnc.Length);
        scrEnc.CopyTo(mbl, mblData);
        var mblFiles = await ExtractAllAsync("archive.marble.mbl", "game_data.mbl", mbl,
            WithKeys(("mbl_title", "Chikatetsu Fuusa Jiken")));
        Assert.Equal(SamplePayload, mblFiles["s01.s"]);

        // 4. ANIM
        byte[] anim = new byte[0x18 + 14 + SamplePayload.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(anim.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(anim.AsSpan(4, 4), 0x21);
        BinaryPrimitives.WriteInt32LittleEndian(anim.AsSpan(8, 4), 640);
        BinaryPrimitives.WriteInt32LittleEndian(anim.AsSpan(12, 4), 480);
        BinaryPrimitives.WriteUInt32LittleEndian(anim.AsSpan(0x10, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(anim.AsSpan(0x14, 4), (uint)(0x18 + 14 + SamplePayload.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(anim.AsSpan(0x18 + 6, 4), 0x18 + 14);
        BinaryPrimitives.WriteUInt32LittleEndian(anim.AsSpan(0x18 + 10, 4), (uint)SamplePayload.Length);
        SamplePayload.CopyTo(anim, 0x18 + 14);
        "WADY"u8.CopyTo(anim.AsSpan(0x18 + 14 + SamplePayload.Length));
        var animFiles = await ExtractAllAsync("archive.marble.anim", "op.anim", anim);
        Assert.Equal(SamplePayload, animFiles["op#00000.jpg"]);
        Assert.Equal("WADY"u8.ToArray(), animFiles["op#audio.way"]);
    }

    [Theory]
    [InlineData("V10", 4, 0x1CDF, 0xA74C, 17, 0x38, 0xEF, 1, 253, 0x03, 89, 0x99, "Aokana.exe")]
    [InlineData("V11", 3, 0x131C, 0xA740, 7, 0x9C, 0xCE, 3, 179, 0x03, 89, 0x77, "AokanaEXTRA2.exe")]
    [InlineData("V12", 4, 0x1CDF, 0xA74C, 17, 0x38, 0xEF, 1, 253, 0x00, 59, 0x99, "Clover Days Plus.exe")]
    [InlineData("V13", 3, 0x1704, 0xA140, 7, 0x155, 0xDC, 2, 235, 0x1F, 87, 0xA5, "KoiChoco.exe")]
    public async Task NekoNyanDatAllVariantsRoundTrip(
        string ver, int countStart, uint mult, uint add, int shl, uint add2, uint mask, int shr,
        int mod1, byte addC, int mod2, byte finalXor, string exeName)
    {
        void Encrypt(byte[] buf, uint key)
        {
            byte[] table = new byte[256];
            uint k1 = unchecked(key * mult + add);
            uint k2 = unchecked((k1 << shl) ^ k1);
            for (int i = 0; i < 256; i++)
            {
                k1 = unchecked(k1 - key + k2);
                k2 = unchecked(k1 + add2);
                k1 = unchecked(k1 * (k2 & mask));
                table[i] = unchecked((byte)k1);
                k1 >>= shr;
            }
            for (int i = 0; i < buf.Length; i++)
            {
                byte t = buf[i];
                t ^= finalXor;
                t = unchecked((byte)(t - table[i % mod2]));
                t = unchecked((byte)(t - addC));
                t ^= table[i % mod1];
                buf[i] = t;
            }
        }

        byte[] pkgInfo = new byte[1024];
        uint entryKey = 1001, namesKey = 2002, dataKey = 3003;
        BinaryPrimitives.WriteInt32LittleEndian(pkgInfo.AsSpan(countStart * 4, 4), 1 - (int)entryKey - (int)namesKey);
        BinaryPrimitives.WriteUInt32LittleEndian(pkgInfo.AsSpan(53 * 4, 4), entryKey);
        BinaryPrimitives.WriteUInt32LittleEndian(pkgInfo.AsSpan(23 * 4, 4), namesKey);

        byte[] names = "sub/a.bin\0"u8.ToArray();
        uint dataOff = (uint)(1024 + 16 + names.Length);
        byte[] entryRec = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(entryRec.AsSpan(0, 4), (uint)SamplePayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(entryRec.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(entryRec.AsSpan(8, 4), dataKey);
        BinaryPrimitives.WriteUInt32LittleEndian(entryRec.AsSpan(12, 4), dataOff);
        byte[] body = (byte[])SamplePayload.Clone();

        Encrypt(entryRec, entryKey);
        Encrypt(names, namesKey);
        Encrypt(body, dataKey);

        byte[] dat = [.. pkgInfo, .. entryRec, .. names, .. body];
        var resolver = new MapCompanionResolver(new(StringComparer.OrdinalIgnoreCase) { [exeName] = [0] });
        var files = await ExtractAllAsync("archive.nekonyan.dat", "data.dat", dat,
            new OperationContext { CompanionResolver = resolver });
        Assert.Equal(SamplePayload, files["sub/a.bin"]);

        // Explicit version selector
        var filesExplicit = await ExtractAllAsync("archive.nekonyan.dat", "data.dat", dat,
            WithKeys(("nekonyan_version", ver)));
        Assert.Equal(SamplePayload, filesExplicit["sub/a.bin"]);
    }

    [Fact]
    public async Task VnMakerYuukiAbelAmaterasuAoiArchivesRoundTrip()
    {
        // 1. VnMaker ZIP
        byte[] vnKey = [0x0A, 0x2B, 0x36, 0x6F, 0x0B];
        byte[] rawZip;
        using (var zm = new MemoryStream())
        {
            using (var z = new ZipArchive(zm, ZipArchiveMode.Create, leaveOpen: true))
            {
                var e = z.CreateEntry("res/test.txt");
                using var es = e.Open();
                es.Write(SamplePayload);
            }
            rawZip = zm.ToArray();
        }
        for (int i = 0; i < rawZip.Length; i++) rawZip[i] ^= vnKey[i % vnKey.Length];
        var vnZipFiles = await ExtractAllAsync("archive.vnmaker.zip", "data.zip", rawZip);
        Assert.Equal(SamplePayload, vnZipFiles["res/test.txt"]);

        // 2. YuukiNovel PackageFile2 (V1 and V2 autorun.yne)
        byte[] ynePlain = [0x01, .. "YuukiNovel WorkFile!"u8];
        byte[] v1Key = [0x1F, 0x53, 0x58, 0x60, 0x86, 0x27, 0x11, 0xD5, 0x8B, 0xCA, 0x00, 0x33, 0x54, 0xC1, 0x08, 0x01];
        byte[] yneV1 = ynePlain.Select((b, i) => (byte)(b ^ v1Key[i % v1Key.Length])).ToArray();
        uint seed = 0x11223344u;
        byte[] yneV2 = new byte[4 + ynePlain.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(yneV2.AsSpan(0, 4), seed);
        for (int i = 0; i < ynePlain.Length; i++)
        {
            seed = unchecked(seed * 0x6C078965u + 1u);
            yneV2[4 + i] = (byte)(ynePlain[i] ^ (byte)(seed >> 24));
        }

        byte[] BuildYuuki(byte[] autorun)
        {
            byte[] ov = new byte[0x0F + 0x108 + autorun.Length];
            "\x0cPackageFile2"u8.CopyTo(ov);
            BinaryPrimitives.WriteUInt16LittleEndian(ov.AsSpan(0x0D, 2), 1);
            byte[] n = "autorun.yne"u8.ToArray();
            ov[0x0F] = (byte)n.Length;
            n.CopyTo(ov, 0x10);
            BinaryPrimitives.WriteUInt32LittleEndian(ov.AsSpan(0x0F + 0x100, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(ov.AsSpan(0x0F + 0x104, 4), (uint)autorun.Length);
            autorun.CopyTo(ov, 0x0F + 0x108);
            return MakePe32(overlay: ov);
        }
        Assert.Equal(ynePlain, (await ExtractAllAsync("archive.yuukinovel.packagefile2", "y1.exe", BuildYuuki(yneV1), skipTruncatedCheck: true))["autorun.yne"]);
        Assert.Equal(ynePlain, (await ExtractAllAsync("archive.yuukinovel.packagefile2", "y2.exe", BuildYuuki(yneV2), skipTruncatedCheck: true))["autorun.yne"]);

        // 3. Abel ARC (.cmp + .acd)
        byte[] cmpLz = LzssLiteralsOnly(SamplePayload);
        byte[] cmpData = [.. "CMP\0"u8, 0, 0, 0, 0, 12, 0, 0, 0, 0, 0, 0, 0, 0, .. BitConverter.GetBytes(cmpLz.Length), 0, 0, 0, 0, 0, 0, 0, 0, .. cmpLz];
        byte[] acdData = [.. "ACD\0"u8, 0, 0, 0, 0, .. SamplePayload.Select(b => (byte)(0xFF - b))];
        byte[] abelIdx = new byte[2 * 0x26];
        "a.cmp"u8.CopyTo(abelIdx);
        BinaryPrimitives.WriteUInt32LittleEndian(abelIdx.AsSpan(30, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(abelIdx.AsSpan(34, 4), (uint)cmpData.Length);
        "b.acd"u8.CopyTo(abelIdx.AsSpan(0x26));
        BinaryPrimitives.WriteUInt32LittleEndian(abelIdx.AsSpan(0x26 + 30, 4), (uint)cmpData.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(abelIdx.AsSpan(0x26 + 34, 4), (uint)acdData.Length);
        byte[] abelIdxLz = LzssLiteralsOnly(abelIdx);
        byte[] abelArc = [.. "arc\0"u8, 0, 0, 0, 0, .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(0x18 + abelIdxLz.Length), .. BitConverter.GetBytes(abelIdxLz.Length), .. BitConverter.GetBytes(abelIdx.Length), .. abelIdxLz, .. cmpData, .. acdData];
        var abelFiles = await ExtractAllAsync("archive.abel.arc", "a.arc", abelArc);
        Assert.Equal(SamplePayload, abelFiles["a.cmp"]);
        Assert.Equal("ACD\0\0\0\0\0"u8.ToArray().Concat(SamplePayload).ToArray(), abelFiles["b.acd"]);

        // 4. Amaterasu AMI (raw + zlib)
        byte[] amiZ = ZlibCompress(SamplePayload);
        byte[] ami = [.. "AMI\0"u8, .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(16 + 32), 0, 0, 0, 0,
            1, 0, 0, 0, 48, 0, 0, 0, (byte)SamplePayload.Length, 0, 0, 0, 0, 0, 0, 0,
            2, 0, 0, 0, (byte)(48 + SamplePayload.Length), 0, 0, 0, (byte)SamplePayload.Length, 0, 0, 0, (byte)amiZ.Length, 0, 0, 0,
            .. SamplePayload, .. amiZ];
        var amiFiles = await ExtractAllAsync("archive.amaterasu.ami", "a.ami", ami);
        Assert.Equal(SamplePayload, amiFiles["00000001.dat"]);
        Assert.Equal(SamplePayload, amiFiles["00000002.grp"]);

        // 5. Aoi BOX (v10 + v5), AOIMY, AOIMY Unicode
        byte[] box10 = new byte[0x10 + 0x18 + SamplePayload.Length];
        "AOIBX10\0"u8.CopyTo(box10);
        BinaryPrimitives.WriteInt32LittleEndian(box10.AsSpan(8, 4), 1);
        "s1.evt"u8.CopyTo(box10.AsSpan(0x10));
        BinaryPrimitives.WriteUInt32LittleEndian(box10.AsSpan(0x20, 4), 0x28);
        BinaryPrimitives.WriteUInt32LittleEndian(box10.AsSpan(0x24, 4), (uint)SamplePayload.Length);
        SamplePayload.Select(b => (byte)(b ^ 0xB2)).ToArray().CopyTo(box10, 0x28);
        Assert.Equal(SamplePayload, (await ExtractAllAsync("archive.aoi.box", "a.box", box10))["s1.evt"]);

        byte[] box5 = [.. "AOIBOX5 "u8, .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(0x10), .. SamplePayload.Select(b => (byte)(b ^ 0xAD)).ToArray()];
        Assert.Equal(SamplePayload, (await ExtractAllAsync("archive.aoi.box", "v5.box", box5))["v5#00.evt"]);

        byte[] aoimy = new byte[0x10 + 0x18 + SamplePayload.Length];
        "AOIMY01\0"u8.CopyTo(aoimy);
        BinaryPrimitives.WriteInt32BigEndian(aoimy.AsSpan(8, 4), 1);
        "m1.evt"u8.CopyTo(aoimy.AsSpan(0x10));
        BinaryPrimitives.WriteUInt32BigEndian(aoimy.AsSpan(0x20, 4), 0x28);
        BinaryPrimitives.WriteUInt32BigEndian(aoimy.AsSpan(0x24, 4), (uint)SamplePayload.Length);
        for (int i = 0; i < SamplePayload.Length; i++) aoimy[0x28 + i] = (byte)(SamplePayload[i] ^ AoiShared.KeyFromOffset((uint)(0x28 + i)));
        Assert.Equal(SamplePayload, (await ExtractAllAsync("archive.aoi.aoimy", "m.box", aoimy))["m1.evt"]);

        byte[] aoimyU = new byte[0x18 + 0x28 + SamplePayload.Length];
        Encoding.Unicode.GetBytes("AOIMY01\0").CopyTo(aoimyU, 0);
        BinaryPrimitives.WriteInt32BigEndian(aoimyU.AsSpan(0x10, 4), 1);
        Encoding.Unicode.GetBytes("u1.evt").CopyTo(aoimyU, 0x18);
        BinaryPrimitives.WriteUInt32BigEndian(aoimyU.AsSpan(0x38, 4), 0x40);
        BinaryPrimitives.WriteUInt32BigEndian(aoimyU.AsSpan(0x3C, 4), (uint)SamplePayload.Length);
        for (int i = 0; i < SamplePayload.Length; i++) aoimyU[0x40 + i] = (byte)(SamplePayload[i] ^ AoiShared.KeyFromOffset((uint)(0x40 + i)));
        Assert.Equal(SamplePayload, (await ExtractAllAsync("archive.aoi.aoimyunicode", "u.box", aoimyU))["u1.evt"]);
    }
}
