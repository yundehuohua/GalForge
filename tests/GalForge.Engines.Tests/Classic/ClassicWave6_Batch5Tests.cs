using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class ClassicWave6_Batch5Tests
{
    private static readonly OperationContext DefaultCtx = OperationContext.Default;

    private sealed class MapCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context) =>
            files.TryGetValue(relativePath, out var data)
                ? ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)))
                : ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, "Not found."));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePath, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>([.. files.Keys]);
    }

    private static OperationContext WithCompanions(params (string Name, byte[] Data)[] files)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, data) in files) map[name] = data;
        return DefaultCtx.WithCompanionResolver(new MapCompanionResolver(map));
    }

    private static async Task<Dictionary<string, byte[]>> OpenAll(IArchiveFormat f, string name, byte[] bytes, OperationContext? ctx = null, bool requireProbe = true)
    {
        ctx ??= DefaultCtx;
        using var s = new MemoryBinarySource(bytes);
        if (requireProbe)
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
            map[entry.NormalizedPath] = await data.ReadAllBytesBoundedAsync(4 * 1024 * 1024);
        }
        return map;
    }

    private static async Task<DecodedImageSet> DecodeImage(IImageDecoder d, string name, byte[] bytes, OperationContext? ctx = null)
    {
        ctx ??= DefaultCtx;
        using var s = new MemoryBinarySource(bytes);
        Assert.True(d.Probe(name, s, ctx.Limits).IsMatch, $"{d.FormatId} failed Probe on {name}");
        var res = await d.DecodeAsync(name, s, ctx);
        Assert.True(res.IsSuccess, $"{d.FormatId}: {res.Error?.Message}");
        return res.Value;
    }

    private static byte[] MakePng(int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] MakeJpeg(int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 95);
        return data.ToArray();
    }

    private static byte[] MakeBmp24(int w, int h, byte r, byte g, byte b)
    {
        int stride = (w * 3 + 3) & ~3;
        byte[] bmp = new byte[54 + stride * h];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), w);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), h);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 24);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = 54 + y * stride + x * 3;
                bmp[p] = b; bmp[p + 1] = g; bmp[p + 2] = r;
            }
        return bmp;
    }

    private static byte[] U16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); return b; }
    private static byte[] I16(short v) { var b = new byte[2]; BinaryPrimitives.WriteInt16LittleEndian(b, v); return b; }
    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] I32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); return b; }
    private static byte[] I64(long v) { var b = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); return b; }
    private static byte[] FixedAscii(string text, int len) { var b = new byte[len]; Encoding.ASCII.GetBytes(text).CopyTo(b, 0); return b; }

    private static byte[] ZlibCompress(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, true)) zs.Write(plain);
        return ms.ToArray();
    }

    private static byte[] Encode1PcLiteral(byte[] plain)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x31, 0x50, 0x43, 0xFF }); // "1PC" + 0xFF
        ms.WriteByte(0); // 32-bit count
        ms.Write(new byte[3]);
        ms.Write(U32((uint)plain.Length));
        ms.WriteByte(0xFF); // skip 128 -> i=128, then emit identity entry for i=128
        ms.WriteByte(0x80); // left[128] = 128 (i -> 129)
        ms.WriteByte(0xFE); // skip 127 -> i=256 (break)
        ms.Write(I32(plain.Length));
        ms.Write(plain);
        return ms.ToArray();
    }

    private static byte[] EncodeYlz16Literal(byte[] plain)
    {
        // All-literal YLZ16 matching ArcWARC1.0 eager reload timing:
        // initial control word before literal 0, then reload word before every (16k-1)-th literal.
        using var ms = new MemoryStream();
        ms.Write("Ylz\0"u8);
        ms.Write(U32((uint)plain.Length));
        var payload = new List<byte>();
        for (int i = 0; i < plain.Length; i++)
        {
            if (i == 0 || (i + 1) % 16 == 0)
            {
                payload.Add(0xFF);
                payload.Add(0xFF);
            }
            payload.Add(plain[i]);
        }
        foreach (byte b in payload)
            ms.WriteByte((byte)(b ^ 0xE6));
        return ms.ToArray();
    }

    [Fact]
    public void AllFormats_RejectZerosAndStandardMedia()
    {
        var samples = new (string Ext, byte[] Data)[]
        {
            (".bin", new byte[200]),
            (".bin", [(byte)'M', (byte)'Z', 0x90, 0, .. new byte[196]]),
            (".png", MakePng(4, 4, new SKColor(10, 20, 30, 255))),
            (".bmp", MakeBmp24(4, 4, 10, 20, 30)),
            (".jpg", MakeJpeg(4, 4, new SKColor(10, 20, 30, 255))),
            (".gif", [.. "GIF89a"u8, .. new byte[194]]),
            (".webp", [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0xBC, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P', .. new byte[188]]),
            (".zip", [0x50, 0x4B, 0x03, 0x04, .. new byte[196]]),
            (".mp4", [0x00, 0x00, 0x00, 0x18, .. "ftypisom"u8, .. new byte[188]]),
            (".ogg", [.. "OggS"u8, .. new byte[196]]),
            (".wav", [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0xBC, 0, 0, 0, (byte)'W', (byte)'A', (byte)'V', (byte)'E', (byte)'f', (byte)'m', (byte)'t', (byte)' ', .. new byte[184]]),
            (".mp3", [.. "ID3\x03\x00\x00\x00\x00\x00\x00"u8, .. new byte[190]]),
        };

        (IFormatProbe Format, string TestName)[] formats =
        [
            (new PaletteChrArchiveFormat(), "test.chr"),
            (new QlieAbmpArchiveFormat(), "test.b"),
            (new QlieAbmp7ArchiveFormat(), "test.b"),
            (new RitsHbmImageDecoder(), "test.hbm"),
            (new Sas5Sec5ArchiveFormat(), "test.sec5"),
            (new Sas5Sep5ArchiveFormat(), "test.sep5"),
            (new ShiinaRioWar0ArchiveFormat(), "test.war"),
            (new SoftpalVafsArchiveFormat(), "BGM.052"),
            (new UnityBinIdxArchiveFormat(), "pack.bin"),
            (new UnityDsmArchiveFormat(), "data.dsm"),
            (new UnitySpVmArchiveFormat(), "CGDAT.bytes"),
            (new UnityPMasterDatArchiveFormat(), "data.dat"),
            (new UnityUtageImageDecoder(), "pic.utage"),
            (new XuseBinArchiveFormat(), "audio.bin"),
            (new XuseGdArchiveFormat(), "pack.gd"),
            (new XuseBgArchiveFormat(), "bg00"),
            (new XuseHArchiveFormat(), "H01"),
            (new XuseWagArchiveFormat(), "pack.wag"),
            (new XuseWvbArchiveFormat(), "voice.wvb"),
            (new XuseMikoArchiveFormat(), "pack.arc"),
            (new XuseKotoriArchiveFormat(), "audio.bin"),
            (new YatagarasuPkg2ArchiveFormat(), "pack.pkg"),
        ];

        foreach (var (fmt, defaultName) in formats)
        {
            foreach (var (ext, data) in samples)
            {
                using var s = new MemoryBinarySource(data);
                Assert.False(fmt.Probe(defaultName, s, DefaultCtx.Limits).IsMatch,
                    $"{fmt.FormatId} matched {ext} sample under {defaultName}");
                Assert.False(fmt.Probe($"sample{ext}", s, DefaultCtx.Limits).IsMatch,
                    $"{fmt.FormatId} matched sample{ext}");
            }
        }
    }

    [Fact]
    public async Task PaletteChr_RoundTripAndBlend()
    {
        byte[] basePng = MakePng(4, 4, new SKColor(200, 0, 0, 255));
        byte[] overPng = MakePng(2, 2, new SKColor(0, 0, 255, 255));
        byte[] baseBody = basePng[8..^12];
        byte[] overBody = overPng[8..^12];

        using var ms = new MemoryStream();
        ms.Write("char"u8);
        uint indexOff = (uint)(8 + baseBody.Length);
        ms.Write(U32(indexOff));
        ms.Write(baseBody);
        ms.Write(I32(1)); // count = 1 + 1
        byte[] partName = "ov"u8.ToArray();
        ms.WriteByte((byte)partName.Length);
        ms.Write(partName);
        ms.Write(U32((uint)(8 + overBody.Length)));
        ms.Write(I16(1)); // ox
        ms.Write(I16(1)); // oy
        ms.Write(U16(2)); // w
        ms.Write(U16(2)); // h
        ms.Write(overBody);

        var files = await OpenAll(new PaletteChrArchiveFormat(), "sprite.chr", ms.ToArray());
        Assert.Equal(3, files.Count);
        Assert.True(files.ContainsKey("sprite#0.png"));
        Assert.True(files.ContainsKey("sprite#ov.png"));
        Assert.True(files["sprite#ov.png"].AsSpan().IndexOf("oFFs"u8) >= 0);

        using var codec = SKCodec.Create(new MemoryStream(files["sprite#blend#ov.png"]));
        Assert.NotNull(codec);
        using var bmp = SKBitmap.Decode(files["sprite#blend#ov.png"]);
        Assert.Equal(4, bmp.Width);
        Assert.Equal(4, bmp.Height);
        Assert.Equal(new SKColor(200, 0, 0, 255), bmp.GetPixel(0, 0));
        Assert.Equal(new SKColor(0, 0, 255, 255), bmp.GetPixel(1, 1));
    }

    [Fact]
    public async Task QlieAbmp_And_Abmp7_RoundTrip()
    {
        byte[] rawPayload = Encoding.ASCII.GetBytes("hello-abmp-data");
        byte[] packedPayload = Encode1PcLiteral(Encoding.ASCII.GetBytes("packed-1pc-payload!"));
        byte[] pngPayload = MakePng(2, 2, new SKColor(12, 34, 56, 255));

        using var ms = new MemoryStream();
        ms.Write(FixedAscii("abmp10", 0x10));
        ms.Write(FixedAscii("abdata", 0x10));
        ms.Write(U32((uint)rawPayload.Length));
        ms.Write(rawPayload);
        ms.Write(FixedAscii("abimage10", 0x10));
        ms.WriteByte(2);
        ms.Write(FixedAscii("abimgdat10", 0x10));
        ms.Write(U16((ushort)"pic".Length));
        ms.Write("pic"u8);
        ms.WriteByte(0);
        ms.Write(U32((uint)pngPayload.Length));
        ms.Write(pngPayload);
        ms.Write(FixedAscii("abimgdat10", 0x10));
        ms.Write(U16((ushort)"comp.txt".Length));
        ms.Write("comp.txt"u8);
        ms.WriteByte(0);
        ms.Write(U32((uint)packedPayload.Length));
        ms.Write(packedPayload);

        var abmpFiles = await OpenAll(new QlieAbmpArchiveFormat(), "test.b", ms.ToArray());
        Assert.Equal(rawPayload, abmpFiles["test#0.dat"]);
        Assert.Equal(pngPayload, abmpFiles["pic.png"]);
        Assert.Equal("packed-1pc-payload!"u8.ToArray(), abmpFiles["comp.txt"]);

        using var ms7 = new MemoryStream();
        ms7.Write("ABMP7\0\0\0\0\0\0\0"u8);
        ms7.Write(U32((uint)rawPayload.Length));
        ms7.Write(rawPayload);
        ms7.Write(U32((uint)pngPayload.Length));
        ms7.Write(pngPayload);
        ms7.Write(U32(0));

        var abmp7Files = await OpenAll(new QlieAbmp7ArchiveFormat(), "frame.b", ms7.ToArray());
        Assert.Equal(rawPayload, abmp7Files["frame#0.dat"]);
        Assert.Equal(pngPayload, abmp7Files["frame#1.png"]);
    }

    [Fact]
    public async Task RitsHbm_DecodesRawAndCompressedFlipped()
    {
        // 2x2 BGR555: row 0 = [red, blue], row 1 = [green, white]
        int stride = 4;
        byte[] rawPixels = new byte[stride * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(rawPixels.AsSpan(0, 2), 0x7C00); // red
        BinaryPrimitives.WriteUInt16LittleEndian(rawPixels.AsSpan(2, 2), 0x001F); // blue
        BinaryPrimitives.WriteUInt16LittleEndian(rawPixels.AsSpan(4, 2), 0x03E0); // green
        BinaryPrimitives.WriteUInt16LittleEndian(rawPixels.AsSpan(6, 2), 0x7FFF); // white

        byte[] rawHbm = [.. "HBM\0"u8, .. U32(2), .. U32(2), 0, 0, 0, 0, .. rawPixels];
        var decRaw = await DecodeImage(new RitsHbmImageDecoder(), "test.hbm", rawHbm);
        var imgRaw = decRaw.Images[0];
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 0, 255, 255 }, imgRaw.Pixels.AsSpan(0, 8).ToArray());

        byte[] comp = ZlibCompress(rawPixels);
        byte[] compHbm = [.. "HBM\0"u8, .. U32(2), .. U32(2), 0x30, 0, 0, 0, .. U32((uint)comp.Length), .. comp];
        var decComp = await DecodeImage(new RitsHbmImageDecoder(), "flip.hbm", compHbm);
        var imgComp = decComp.Images[0];
        // Flipped: row 0 in rawPixels goes to bottom row (y=1)
        Assert.Equal(new byte[] { 0, 255, 0, 255, 255, 255, 255, 255 }, imgComp.Pixels.AsSpan(0, 8).ToArray());
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 0, 255, 255 }, imgComp.Pixels.AsSpan(8, 8).ToArray());
    }

    [Fact]
    public async Task Sas5Sec5_And_Sep5_RoundTrip()
    {
        byte[] plainCode = Encoding.ASCII.GetBytes("CODE-PLAIN");
        byte[] encCode = (byte[])plainCode.Clone();
        // Encrypt is exact inverse of DecryptCodeSection: compute key forward over plaintext.
        byte key = 0;
        for (int i = 0; i < encCode.Length; i++)
        {
            byte orig = encCode[i];
            byte c = (byte)(orig ^ key);
            encCode[i] = c;
            key = unchecked((byte)(key + c + 18));
        }

        byte[] dataSec = "ABCD"u8.ToArray();
        using var sec5Ms = new MemoryStream();
        sec5Ms.Write("SEC5"u8); sec5Ms.Write(U32(0));
        sec5Ms.Write("DATA"u8); sec5Ms.Write(U32((uint)dataSec.Length)); sec5Ms.Write(dataSec);
        sec5Ms.Write("CODE"u8); sec5Ms.Write(U32((uint)encCode.Length)); sec5Ms.Write(encCode);
        sec5Ms.Write("ENDS"u8); sec5Ms.Write(U32(0));
        byte[] sec5Bytes = sec5Ms.ToArray();

        var sec5Files = await OpenAll(new Sas5Sec5ArchiveFormat(), "base.sec5", sec5Bytes);
        Assert.Equal(dataSec, sec5Files["DATA"]);
        Assert.Equal(plainCode, sec5Files["CODE"]);

        // Build SEP5 patch: DATA type 2 (delta: +1, +1, +1, +1 + append '!'), CODE type 0 (unchanged)
        byte[] ctrl = [.. I32(4), .. I32(1), .. I32(0)];
        byte[] basic = [1, 1, 1, 1];
        byte[] append = [(byte)'!'];
        using var patchMs = new MemoryStream();
        patchMs.WriteByte(2); // ptype
        patchMs.WriteByte(0); // uncompressed
        patchMs.Write(U32((uint)ctrl.Length));
        patchMs.Write(U32((uint)basic.Length));
        patchMs.Write(U32((uint)append.Length));
        patchMs.Write(U32((uint)ctrl.Length));
        patchMs.Write(U32((uint)basic.Length));
        patchMs.Write(U32((uint)append.Length));
        patchMs.Write(U32(5)); // unpacked output size
        patchMs.Write(ctrl);
        patchMs.Write(basic);
        patchMs.Write(append);
        byte[] dataPatch = patchMs.ToArray();

        byte[] oldf = [.. new byte[0x18], .. "base.sec5\0"u8];
        using var sep5Ms = new MemoryStream();
        sep5Ms.Write("SEP5"u8); sep5Ms.Write(U32(0));
        sep5Ms.Write("OLDF"u8); sep5Ms.Write(U32((uint)oldf.Length)); sep5Ms.Write(oldf);
        sep5Ms.Write("DATA"u8); sep5Ms.Write(U32((uint)dataPatch.Length)); sep5Ms.Write(dataPatch);
        sep5Ms.Write("CODE"u8); sep5Ms.Write(U32(1)); sep5Ms.WriteByte(0);
        sep5Ms.Write("ENDS"u8); sep5Ms.Write(U32(0));

        var sep5Files = await OpenAll(new Sas5Sep5ArchiveFormat(), "patch.sep5", sep5Ms.ToArray(),
            WithCompanions(("base.sec5", sec5Bytes)));
        Assert.Equal("BCDE!"u8.ToArray(), sep5Files["DATA"]);
        Assert.Equal(plainCode, sep5Files["CODE"]);
    }

    [Fact]
    public async Task ShiinaRioWar0_RoundTrip()
    {
        byte[] p0 = Encoding.ASCII.GetBytes("plain-entry");
        byte[] p1Plain = Encoding.ASCII.GetBytes("ylz-literal-test");
        byte[] p1 = EncodeYlz16Literal(p1Plain);

        uint off0 = 12;
        uint off1 = off0 + (uint)p0.Length;
        uint idxOff = off1 + (uint)p1.Length;

        byte[] idx = [
            .. FixedAscii("a.txt", 0x10), .. U32(off0), .. U32((uint)p0.Length),
            .. FixedAscii("b.txt", 0x10), .. U32(off1), .. U32((uint)p1.Length),
        ];
        for (int i = 0; i < idx.Length; i += 2) { idx[i] ^= 0xFE; idx[i + 1] ^= 0xE5; }

        byte[] arc = [.. "WARC 1.0"u8, .. U32(idxOff), .. p0, .. p1, .. idx];
        var files = await OpenAll(new ShiinaRioWar0ArchiveFormat(), "old.war", arc);
        Assert.Equal(p0, files["a.txt"]);
        Assert.Equal(p1Plain, files["b.txt"]);
    }

    [Fact]
    public async Task SoftpalVafs_DecodesBgmAndTpAdpcm()
    {
        // BGM.052 with 1 stereo ADPCM chunk (256 samples/ch = 0x400 PCM bytes)
        byte[] bgmChunk = new byte[0x204];
        BinaryPrimitives.WriteInt16LittleEndian(bgmChunk.AsSpan(1, 2), 100);
        bgmChunk[3] = 1;
        BinaryPrimitives.WriteInt16LittleEndian(bgmChunk.AsSpan(0x103, 2), -100);
        byte[] bgmArc = [.. FixedAscii("VAFSH", 0x10), .. U32(0x14), .. I32(0x200), .. bgmChunk];
        var bgmFiles = await OpenAll(new SoftpalVafsArchiveFormat(), "BGM.052", bgmArc);
        byte[] bgmWav = bgmFiles["BGM#00000.wav"];
        Assert.Equal("RIFF"u8.ToArray(), bgmWav[..4]);
        Assert.Equal(44 + 0x400, bgmWav.Length);
        Assert.Equal(100, BinaryPrimitives.ReadInt16LittleEndian(bgmWav.AsSpan(44, 2)));
        Assert.Equal(-100, BinaryPrimitives.ReadInt16LittleEndian(bgmWav.AsSpan(46, 2)));
        Assert.Equal(101, BinaryPrimitives.ReadInt16LittleEndian(bgmWav.AsSpan(48, 2)));

        // TP.052 with 1 mono ADPCM chunk (0x402 -> 0x800 PCM bytes)
        byte[] tpChunk = new byte[0x402];
        BinaryPrimitives.WriteInt16LittleEndian(tpChunk.AsSpan(1, 2), 50);
        tpChunk[3] = 2;
        byte[] tpHdr = new byte[0x30];
        "VAFSH"u8.CopyTo(tpHdr);
        BinaryPrimitives.WriteUInt32LittleEndian(tpHdr.AsSpan(0x20, 4), 0x30);
        BinaryPrimitives.WriteUInt32LittleEndian(tpHdr.AsSpan(0x24, 4), 1);
        byte[] tpArc = [.. tpHdr, .. tpChunk];
        var tpFiles = await OpenAll(new SoftpalVafsArchiveFormat(), "TP.052", tpArc);
        byte[] tpWav = tpFiles["TP#00001.wav"];
        Assert.Equal(44 + 0x800, tpWav.Length);
        Assert.Equal(50, BinaryPrimitives.ReadInt16LittleEndian(tpWav.AsSpan(44, 2)));
        Assert.Equal(52, BinaryPrimitives.ReadInt16LittleEndian(tpWav.AsSpan(46, 2)));

        // TP.055 with 1 mixed layer (ctl = 0x01)
        byte[] tp55Arc = [.. tpHdr, 0x01, .. tpChunk];
        var tp55Files = await OpenAll(new SoftpalVafsArchiveFormat(), "TP.055", tp55Arc);
        Assert.Equal(44 + 0x800, tp55Files["TP#000001.wav"].Length);
        Assert.Equal(50, BinaryPrimitives.ReadInt16LittleEndian(tp55Files["TP#000001.wav"].AsSpan(44, 2)));
    }

    [Fact]
    public void UnityBinIdx_RejectsPlaintextDatabaseBins()
    {
        var format = new UnityBinIdxArchiveFormat();
        byte[] mdbData = [.. "mdb\0"u8, .. new byte[60]];
        using var mdb = new MemoryBinarySource(mdbData);
        Assert.False(format.Probe("db_localize.bin", mdb, DefaultCtx.Limits).IsMatch);
        byte[] unalignedData = [.. Enumerable.Range(0, 63).Select(i => (byte)(i * 37 + 11))];
        using var unaligned = new MemoryBinarySource(unalignedData);
        Assert.False(format.Probe("pack.bin", unaligned, DefaultCtx.Limits).IsMatch);

        // NeXAS scenario scripts can be block-aligned; their zero-padded plaintext must not
        // be mistaken for an AES-CBC Unity BIN archive.
        byte[] script = new byte[4096];
        Encoding.ASCII.GetBytes("NEXAS scenario payload").CopyTo(script, 64);
        using var scriptSource = new MemoryBinarySource(script);
        Assert.False(format.Probe("reiai03.bin", scriptSource, DefaultCtx.Limits).IsMatch);
    }

    [Fact]
    public async Task UnityBinIdx_RoundTrip()
    {
        byte[] key = Encoding.UTF8.GetBytes("0123456789ABCDEF0123456789ABCDEF");
        byte[] iv = Encoding.UTF8.GetBytes("ABCDEF0123456789");
        byte[] plain = Encoding.UTF8.GetBytes("unity-bin-payload");

        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;
        byte[] encPayload;
        using (var enc = aes.CreateEncryptor())
            encPayload = enc.TransformFinalBlock(plain, 0, plain.Length);

        // Fixmap with 3 fields: fileName, index, size
        byte[] fname = "/sub/a.txt"u8.ToArray();
        using var rec = new MemoryStream();
        rec.WriteByte(0x83);
        rec.WriteByte((byte)(0xA0 | 8)); rec.Write("fileName"u8);
        rec.WriteByte((byte)(0xA0 | fname.Length)); rec.Write(fname);
        rec.WriteByte((byte)(0xA0 | 5)); rec.Write("index"u8);
        rec.WriteByte(0x00);
        rec.WriteByte((byte)(0xA0 | 4)); rec.Write("size"u8);
        rec.WriteByte((byte)encPayload.Length);

        byte[] encRec;
        using (var enc = aes.CreateEncryptor())
            encRec = enc.TransformFinalBlock(rec.ToArray(), 0, (int)rec.Length);
        byte[] idx = [.. I32(encRec.Length), .. encRec];

        var keys = new DictionaryKeyMaterialProvider();
        keys.Set("unity_bin_key", Convert.ToHexString(key));
        keys.Set("unity_bin_iv", Convert.ToHexString(iv));
        var ctx = new OperationContext { Keys = keys }
            .WithCompanionResolver(new MapCompanionResolver(new(StringComparer.OrdinalIgnoreCase) { ["pack.idx"] = idx }));

        var files = await OpenAll(new UnityBinIdxArchiveFormat(), "pack.bin", encPayload, ctx);
        Assert.Equal(plain, files["sub/a.txt"]);
    }

    [Fact]
    public async Task UnityDsm_RoundTrip()
    {
        byte[] salt = Encoding.UTF8.GetBytes("saltは必ず8バイト以上");
        byte[] keyIv = Rfc2898DeriveBytes.Pbkdf2("pass"u8.ToArray(), salt, 1000, HashAlgorithmName.SHA1, 48);
        byte[] plain = Encoding.UTF8.GetBytes("hello-dsm-script");
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = keyIv[..32];
        aes.IV = keyIv[32..48];
        byte[] cipher;
        using (var enc = aes.CreateEncryptor())
            cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
        byte[] dsm = [0xEF, 0xBB, 0xBF, .. Encoding.ASCII.GetBytes(Convert.ToBase64String(cipher))];

        var files = await OpenAll(new UnityDsmArchiveFormat(), "data.dsm", dsm);
        Assert.Equal(plain, files["data.txt"]);
    }

    [Fact]
    public async Task UnitySpVm_RoundTrip_WithoutBinaryFormatter()
    {
        byte[] p0 = Encoding.ASCII.GetBytes("SPVM-DATA-0");
        byte[] p1 = Encoding.ASCII.GetBytes("SPVM-DATA-1!");
        byte[] dat = [.. p0, .. p1];

        // Hand-built MS-NRBF stream encoding List<SpVM.Library.LinkerInfo> with 2 elements.
        static void WriteStr(MemoryStream ms, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            int len = b.Length;
            while (len >= 0x80) { ms.WriteByte((byte)((len & 0x7F) | 0x80)); len >>= 7; }
            ms.WriteByte((byte)len);
            ms.Write(b);
        }
        using var inf = new MemoryStream();
        inf.WriteByte(0); inf.Write(I32(1)); inf.Write(I32(-1)); inf.Write(I32(1)); inf.Write(I32(0)); // Header
        inf.WriteByte(12); inf.Write(I32(2)); WriteStr(inf, "Assembly-CSharp"); // BinaryLibrary
        // Root List<LinkerInfo>
        inf.WriteByte(4); inf.Write(I32(1));
        WriteStr(inf, "System.Collections.Generic.List`1[[SpVM.Library.LinkerInfo, Assembly-CSharp]]");
        inf.Write(I32(2)); WriteStr(inf, "_items"); WriteStr(inf, "_size");
        inf.WriteByte(4); inf.WriteByte(0);
        WriteStr(inf, "SpVM.Library.LinkerInfo[]"); inf.Write(I32(2)); inf.WriteByte(8);
        inf.WriteByte(9); inf.Write(I32(3)); // ref _items -> id 3
        inf.Write(I32(2)); // _size = 2
        // BinaryArray id=3
        inf.WriteByte(7); inf.Write(I32(3)); inf.WriteByte(0); inf.Write(I32(1)); inf.Write(I32(2));
        inf.WriteByte(4); WriteStr(inf, "SpVM.Library.LinkerInfo"); inf.Write(I32(2));
        // Element 0 (ClassWithMembersAndTypes id=4)
        inf.WriteByte(5); inf.Write(I32(4)); WriteStr(inf, "SpVM.Library.LinkerInfo");
        inf.Write(I32(3));
        WriteStr(inf, "<name>k__BackingField"); WriteStr(inf, "<offset>k__BackingField"); WriteStr(inf, "<size>k__BackingField");
        inf.WriteByte(1); inf.WriteByte(0); inf.WriteByte(0);
        inf.WriteByte(8); inf.WriteByte(8); inf.Write(I32(2));
        inf.WriteByte(6); inf.Write(I32(5)); WriteStr(inf, "a.bin");
        inf.Write(I32(0)); inf.Write(I32(p0.Length));
        // Element 1 (ClassWithId id=6, metaId=4)
        inf.WriteByte(1); inf.Write(I32(6)); inf.Write(I32(4));
        inf.WriteByte(6); inf.Write(I32(7)); WriteStr(inf, "b.bin");
        inf.Write(I32(p0.Length)); inf.Write(I32(p1.Length));
        inf.WriteByte(11); // MessageEnd

        var files = await OpenAll(new UnitySpVmArchiveFormat(), "CGDAT.bytes", dat,
            WithCompanions(("CGINF.bytes", inf.ToArray())));
        Assert.Equal(p0, files["a.bin"]);
        Assert.Equal(p1, files["b.bin"]);
    }

    [Fact]
    public async Task UnityPMasterDat_RoundTrip()
    {
        static void CryptInverse(byte[] data, uint seed)
        {
            byte[] key = new byte[256];
            uint n = unchecked(seed * 2281u + 59455u);
            uint n2 = (n << 17) ^ n;
            for (int i = 0; i < 256; i++)
            {
                n >>= 5; n ^= n2; n = unchecked(n * 471u); n = unchecked(n - seed); n = unchecked(n + n2);
                n2 = unchecked(n + 87u); n ^= n2 & 91u; key[i] = (byte)n; n >>= 1;
            }
            for (int i = 0; i < data.Length; i++)
            {
                byte b = data[i];
                b ^= 0x23;
                b = unchecked((byte)(b + key[i & 0xFF]));
                b = unchecked((byte)(b - key[i % 0x2B]));
                b = unchecked((byte)(b - 0x4D));
                b ^= key[i & 0xFF];
                data[i] = b;
            }
        }

        byte[] header = new byte[0x400];
        // Seeds at 0x5C and 0xD4 are part of the 256-bucket sum defining total entry count.
        const uint nameSeed = 1u;
        const uint indexSeed = 1u;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x5C, 4), nameSeed);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xD4, 4), indexSeed);

        byte[] names = Encoding.ASCII.GetBytes("dir/file.txt\0dir/two.txt\0");
        byte[] payload = Encoding.ASCII.GetBytes("pmaster-content");
        byte[] payload2 = Encoding.ASCII.GetBytes("second-item!");
        uint firstOff = (uint)(0x400 + 32 + names.Length);
        uint secondOff = firstOff + (uint)payload.Length;
        byte[] idx = [
            .. I32(0), .. U32(firstOff), .. U32((uint)payload.Length), .. U32(0x55556666u),
            .. I32(13), .. U32(secondOff), .. U32((uint)payload2.Length), .. U32(0x77778888u),
        ];

        CryptInverse(idx, indexSeed);
        CryptInverse(names, nameSeed);
        byte[] encPayload = (byte[])payload.Clone();
        CryptInverse(encPayload, 0x55556666u);
        byte[] encPayload2 = (byte[])payload2.Clone();
        CryptInverse(encPayload2, 0x77778888u);

        byte[] arc = [.. header, .. idx, .. names, .. encPayload, .. encPayload2];
        var files = await OpenAll(new UnityPMasterDatArchiveFormat(), "data.dat", arc);
        Assert.Equal(payload, files["dir/file.txt"]);
        Assert.Equal(payload2, files["dir/two.txt"]);
    }

    [Fact]
    public async Task UnityUtage_DecodesEncryptedPng()
    {
        byte[] png = MakePng(2, 2, new SKColor(90, 120, 210, 255));
        byte[] key = Encoding.UTF8.GetBytes("InputOriginalKey");
        byte[] enc = (byte[])png.Clone();
        for (int i = 0; i < enc.Length; i++)
        {
            byte k = key[i % key.Length];
            if (enc[i] != 0 && enc[i] != k) enc[i] ^= k;
        }
        var decoded = await DecodeImage(new UnityUtageImageDecoder(), "bg.utage", enc);
        Assert.Equal(2, decoded.Images[0].Width);
        Assert.Equal(new byte[] { 90, 120, 210, 255 }, decoded.Images[0].Pixels.AsSpan(0, 4).ToArray());
    }

    [Fact]
    public async Task XuseBin_Gd_Wvb_Miko_Kotori_RoundTrip()
    {
        byte[] ogg = [.. "OggS\x00\x02\x00\x00"u8, .. new byte[12]];
        byte[] txt = Encoding.ASCII.GetBytes("xuse-data");

        // Xuse BIN
        uint binFirst = 4 + 32;
        byte[] xbin = [
            .. U32(1),
            .. U32((uint)ogg.Length), .. U32(binFirst), .. new byte[8],
            .. U32((uint)txt.Length), .. U32(binFirst + (uint)ogg.Length), .. new byte[8],
            .. ogg, .. txt
        ];
        var binFiles = await OpenAll(new XuseBinArchiveFormat(), "audio.bin", xbin);
        Assert.Equal(ogg, binFiles["audio#0000.ogg"]);
        Assert.Equal(txt, binFiles["audio#0001.bin"]);

        // Xuse GD + DLL companion
        byte[] gdData = [.. I32(1), .. ogg];
        byte[] gdDll = [.. U32(0), .. U32(4), .. U32((uint)ogg.Length)];
        var gdFiles = await OpenAll(new XuseGdArchiveFormat(), "pack.gd", gdData,
            WithCompanions(("pack.dll", gdDll)));
        Assert.Equal(ogg, gdFiles["pack#00000.ogg"]);

        // Xuse WVB
        byte[] fmtBody = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(fmtBody.AsSpan(0, 2), 1);
        byte[] pcm = [1, 2, 3, 4];
        byte[] wvbBody = [.. U32(16), .. fmtBody, .. "data"u8, .. U32((uint)pcm.Length), .. pcm];
        uint wvbOff = 9; // first_offset = 8
        byte[] wvb = [.. U32((uint)(wvbBody.Length + 8)), .. U32(wvbOff), .. wvbBody];
        var wvbFiles = await OpenAll(new XuseWvbArchiveFormat(), "voice.wvb", wvb);
        Assert.Equal("RIFF"u8.ToArray(), wvbFiles["voice#00.wav"][..4]);
        Assert.Equal("WAVEfmt "u8.ToArray(), wvbFiles["voice#00.wav"][8..16]);
        Assert.Equal(pcm, wvbFiles["voice#00.wav"][^4..]);

        // Xuse MIKO v1001
        byte[] rawName = Encoding.ASCII.GetBytes("test.txt");
        byte[] encName = rawName.Select(b => (byte)(b ^ 0x56)).ToArray();
        long ndixOff = 0x24;
        long ctifOff = ndixOff + 8 + 16;
        long nameRecOff = ctifOff + 6;
        long nameRecLen = 0x0A + encName.Length;
        long dataChunkOff = nameRecOff + nameRecLen;
        long cadrOff = dataChunkOff + 0x1E + txt.Length;

        using var miko = new MemoryStream();
        miko.Write("MIKO"u8); miko.Write(new byte[6]);
        miko.Write(U16(0x1001));
        miko.Write(I32(0)); // mode
        miko.Write(I32(1)); // count
        miko.Write(U16(0));
        miko.Write("DFNM"u8); miko.Write(I64(cadrOff)); miko.Write(U16(0));
        miko.Write("NDIX"u8); miko.Write(U16(0)); miko.Write(U32((uint)nameRecOff)); miko.Write(new byte[14]);
        miko.Write("CTIF"u8); miko.Write(U16(0));
        miko.Write(U16(0x1001)); miko.Write(U32(0)); miko.Write(U16((ushort)encName.Length)); miko.Write(U16(0)); miko.Write(encName);
        miko.Write("DATA"u8); miko.Write(new byte[0x14]); miko.Write(U32((uint)txt.Length)); miko.Write(U16(0)); miko.Write(txt);
        miko.Write("CADR"u8); miko.Write(U16(0)); miko.Write(I64(dataChunkOff)); miko.Write(new byte[4]);

        var mikoFiles = await OpenAll(new XuseMikoArchiveFormat(), "pack.arc", miko.ToArray());
        Assert.Equal(txt, mikoFiles["test.txt"]);

        // Xuse KOTORI
        byte[] kKey = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] kEnc = ogg.Select((b, i) => (byte)(b ^ kKey[i & 0x0F])).ToArray();
        byte[] kEntry = [
            .. "KOTORi"u8, .. I32(0x001A1A00), .. new byte[6], .. I32(0x0100A618), .. new byte[12],
            .. kKey, .. new byte[2], .. kEnc
        ];
        byte[] kotori = [
            .. "KOTORI"u8, .. I32(0x001A1A00), .. new byte[6], .. I32(0x0100A618), .. U16(1), .. U16(0),
            .. U32(0x1E), .. U16(0), .. kEntry
        ];
        var kotoriFiles = await OpenAll(new XuseKotoriArchiveFormat(), "audio.bin", kotori);
        Assert.Equal(ogg, kotoriFiles["audio#0000.ogg"]);
    }

    [Fact]
    public async Task XuseBg_And_XuseH_DecodeBitmaps()
    {
        // BG 640x480x8 + 1024 palette
        byte[] bg = new byte[0x4B400];
        bg[0x4B000 + 2] = 200; // palette index 0 = R=200, G=0, B=0
        var bgFiles = await OpenAll(new XuseBgArchiveFormat(), "bg00", bg);
        using (var bmp = SKBitmap.Decode(bgFiles["bg00#0000.bmp"]))
        {
            Assert.Equal(640, bmp.Width);
            Assert.Equal(480, bmp.Height);
            Assert.Equal(new SKColor(200, 0, 0, 255), bmp.GetPixel(0, 0));
        }

        // H 280x480x8 + 1-bit alpha + 1024 palette
        byte[] h = new byte[0x25480];
        h[0x25080 + 1] = 180; // palette index 0 = G=180
        // Set bit 7 at bottom row (alphaBase = 280*480 = 0x20D00) -> pixel (0, 479) transparent
        h[0x20D00] = 0x80;
        var hFiles = await OpenAll(new XuseHArchiveFormat(), "H01", h);
        using (var bmp = SKBitmap.Decode(hFiles["H01#0000.png"]))
        {
            Assert.Equal(280, bmp.Width);
            Assert.Equal(480, bmp.Height);
            Assert.Equal(0, bmp.GetPixel(0, 479).Alpha);
            Assert.Equal(255, bmp.GetPixel(1, 479).Alpha);
            Assert.Equal(180, bmp.GetPixel(1, 479).Green);
        }
    }

    [Fact]
    public async Task XuseWag_V2AndV3_RoundTrip()
    {
        static byte[] GenKey(byte[] kw)
        {
            int hash = 0;
            for (int i = 0; i < kw.Length; i++) hash = unchecked((((sbyte)kw[i] + i) ^ hash) + kw.Length);
            int keyLen = (hash & 0xFF) + 0x40;
            for (int i = 0; i < kw.Length; i++) hash = unchecked(hash + (sbyte)kw[i]);
            byte[] key = new byte[keyLen--];
            key[1] = (byte)(hash >> 8); hash &= 0x0F; key[0] = (byte)hash; key[2] = 0x46; key[3] = 0x88;
            for (int i = 4; i < keyLen; i++)
            {
                hash = unchecked(hash + ((((sbyte)kw[i % kw.Length] ^ hash) + i) & 0xFF));
                key[i] = (byte)hash;
            }
            return key;
        }
        static void XorAt(uint off, byte[] key, byte[] buf)
        {
            uint last = (uint)(key.Length - 1);
            for (uint i = 0; i < buf.Length; i++) buf[i] ^= key[(off + i) % last];
        }
        static uint IndexOffset(byte[] nameKey)
        {
            uint idx = 0x200;
            foreach (byte b in nameKey) idx = unchecked(idx + b);
            foreach (byte b in nameKey) idx = BitOperations.RotateRight(idx ^ b, 1);
            foreach (byte b in nameKey) idx = BitOperations.RotateRight(idx ^ b, 1);
            return (idx % 0x401u) + 0x4Au;
        }

        // V2
        byte[] title = Encoding.ASCII.GetBytes("TESTTITLE");
        byte[] dataKey = GenKey(title);
        string arcName = "pack.wag";
        byte[] nameKey = GenKey(Encoding.ASCII.GetBytes(arcName));
        uint idxOff = IndexOffset(nameKey);
        uint entryOff = idxOff + 16;

        byte[] payload = Encoding.ASCII.GetBytes("wag-v2-payload");
        byte[] ename = Encoding.ASCII.GetBytes("a.txt|");
        byte[] ehdr = [.. U32((uint)payload.Length), .. I32(ename.Length), .. new byte[8]];
        byte[] encHdr = (byte[])ehdr.Clone(); XorAt(entryOff, dataKey, encHdr);
        byte[] encPay = (byte[])payload.Clone(); XorAt(entryOff + 0x10, dataKey, encPay);
        byte[] encName = (byte[])ename.Clone(); XorAt((uint)(entryOff + 0x10 + payload.Length), dataKey, encName);

        byte[] idxBytes = U32(entryOff);
        byte[] idxKey = new byte[4];
        for (int i = 0; i < 4; i++) idxKey[i] = unchecked((byte)(1 + (nameKey[(i + 1) % nameKey.Length] ^ unchecked(nameKey[i % nameKey.Length] + i))));
        XorAt(idxOff, idxKey, idxBytes);

        byte[] arc = new byte[entryOff + 0x10 + payload.Length + ename.Length];
        "WAG@"u8.CopyTo(arc);
        BinaryPrimitives.WriteUInt16LittleEndian(arc.AsSpan(4, 2), 0x0200);
        title.CopyTo(arc.AsSpan(6));
        BinaryPrimitives.WriteInt32LittleEndian(arc.AsSpan(0x46, 4), 1);
        idxBytes.CopyTo(arc.AsSpan((int)idxOff));
        encHdr.CopyTo(arc.AsSpan((int)entryOff));
        encPay.CopyTo(arc.AsSpan((int)entryOff + 0x10));
        encName.CopyTo(arc.AsSpan((int)entryOff + 0x10 + payload.Length));

        var files = await OpenAll(new XuseWagArchiveFormat(), arcName, arc);
        Assert.Equal(payload, files["a.txt"]);

        // V3 ("WAG@" 0x0300 with DSET/FTAG/PICT)
        string arcName3 = "pack3.wag";
        byte[] nameKey3 = GenKey(Encoding.ASCII.GetBytes(arcName3));
        uint idxOff3 = IndexOffset(nameKey3);
        uint entryOff3 = idxOff3 + 16;
        byte[] ftagName = Encoding.ASCII.GetBytes(@"C:\dir\pic.png");
        byte[] ftagData = [.. ftagName, 0, 0];
        byte[] pictData = [.. new byte[6], .. payload];
        byte[] dsetHdr = [.. "DSET"u8, .. I32(2), 0, 0];
        byte[] ftagHdr = [.. "FTAG"u8, .. I32(ftagData.Length), 0, 0];
        byte[] pictHdr = [.. "PICT"u8, .. I32(pictData.Length), 0, 0];
        byte[] encDset = (byte[])dsetHdr.Clone(); XorAt(entryOff3, dataKey, encDset);
        uint ftOff = entryOff3 + 10;
        byte[] encFtagHdr = (byte[])ftagHdr.Clone(); XorAt(ftOff, dataKey, encFtagHdr);
        byte[] encFtagData = (byte[])ftagData.Clone(); XorAt(ftOff + 10, dataKey, encFtagData);
        uint ptOff = ftOff + 10 + (uint)ftagData.Length;
        byte[] encPictHdr = (byte[])pictHdr.Clone(); XorAt(ptOff, dataKey, encPictHdr);
        byte[] encPictData = (byte[])pictData.Clone(); XorAt(ptOff + 10, dataKey, encPictData);

        byte[] idx3 = U32(entryOff3);
        byte[] idxKey3 = new byte[4];
        for (int i = 0; i < 4; i++) idxKey3[i] = unchecked((byte)(1 + (nameKey3[(i + 1) % nameKey3.Length] ^ unchecked(nameKey3[i % nameKey3.Length] + i))));
        XorAt(idxOff3, idxKey3, idx3);

        byte[] arc3 = new byte[ptOff + 10 + pictData.Length];
        "WAG@"u8.CopyTo(arc3);
        BinaryPrimitives.WriteUInt16LittleEndian(arc3.AsSpan(4, 2), 0x0300);
        title.CopyTo(arc3.AsSpan(6));
        BinaryPrimitives.WriteInt32LittleEndian(arc3.AsSpan(0x46, 4), 1);
        idx3.CopyTo(arc3.AsSpan((int)idxOff3));
        encDset.CopyTo(arc3.AsSpan((int)entryOff3));
        encFtagHdr.CopyTo(arc3.AsSpan((int)ftOff));
        encFtagData.CopyTo(arc3.AsSpan((int)ftOff + 10));
        encPictHdr.CopyTo(arc3.AsSpan((int)ptOff));
        encPictData.CopyTo(arc3.AsSpan((int)ptOff + 10));

        var files3 = await OpenAll(new XuseWagArchiveFormat(), arcName3, arc3);
        Assert.Equal(payload, files3["dir/pic.png"]);
    }

    [Fact]
    public async Task YatagarasuPkg2_RoundTripFromWave6Schemes()
    {
        var schemeVals = Wave6Schemes.GetObjectValues("PKG/2", "KnownKeys");
        Assert.NotEmpty(schemeVals);
        uint[] key = Wave6Schemes.GetUInt32Array(schemeVals[0]);
        Assert.True(key.Length >= 8);

        byte[] payload = Encoding.ASCII.GetBytes("pkg2-test-payload!");
        uint dataOff = 8 + 0x80;
        uint totalLen = dataOff + (uint)payload.Length;

        byte[] idx = new byte[0x80];
        Encoding.ASCII.GetBytes("sub/item.txt").CopyTo(idx, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0x74, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0x78, 4), dataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0x7C, 4), 0); // full payload encrypted
        int keyByteLen = key.Length * 4;
        for (int i = 0; i < idx.Length; i++)
        {
            int ki = i % keyByteLen;
            idx[i] ^= (byte)(key[ki >> 2] >> ((ki & 3) * 8));
        }

        byte[] encPayload = (byte[])payload.Clone();
        uint mask = ((uint)payload.Length / 4u) & 7u;
        for (uint b = 0; b < encPayload.Length; b++)
            encPayload[b] ^= (byte)(key[(b >> 2) & mask] >> (int)((b & 3u) * 8u));

        byte[] arc = [.. U32(key[0] ^ totalLen), .. U32(key[0] ^ 1u), .. idx, .. encPayload];
        var files = await OpenAll(new YatagarasuPkg2ArchiveFormat(), "pack.pkg", arc);
        Assert.Equal(payload, files["sub/item.txt"]);
    }
}
