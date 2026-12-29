using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class ClassicWave6_Batch4Tests
{
    private sealed class MapCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context) =>
            files.TryGetValue(relativePath, out var data)
                ? ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)))
                : ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, "Not found."));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePath, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>([.. files.Keys]);
    }

    private static async Task<Dictionary<string, byte[]>> OpenAll(IArchiveFormat format, string name, byte[] bytes, OperationContext? ctx = null, bool requireProbe = true)
    {
        ctx ??= Default;
        using var s = new MemoryBinarySource(bytes);
        if (requireProbe)
            Assert.True(format.Probe(name, s, ctx.Limits).IsMatch, $"{format.FormatId} failed Probe on {name}");
        var opened = await format.OpenAsync(name, s, ctx);
        Assert.True(opened.IsSuccess, $"{format.FormatId}: {opened.Error?.Message}");
        await using var session = opened.Value;
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await foreach (var entry in session.EnumerateEntriesAsync(ctx))
        {
            var src = await session.OpenEntrySourceAsync(entry.Id, ctx);
            Assert.True(src.IsSuccess, $"{format.FormatId}/{entry.NormalizedPath}: {src.Error?.Message}");
            using var data = src.Value;
            map[entry.NormalizedPath] = await data.ReadAllBytesBoundedAsync(16 * 1024 * 1024);
        }
        return map;
    }

    private static async Task<DecodedImageSet> DecodeImage(IImageDecoder decoder, string name, byte[] bytes)
    {
        using var s = new MemoryBinarySource(bytes);
        Assert.True(decoder.Probe(name, s, Default.Limits).IsMatch, $"{decoder.FormatId} failed Probe on {name}");
        var res = await decoder.DecodeAsync(name, s, Default);
        Assert.True(res.IsSuccess, $"{decoder.FormatId}: {res.Error?.Message}");
        return res.Value;
    }

    private static byte[] U16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); return b; }
    private static byte[] U16BE(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); return b; }
    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] U32BE(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
    private static byte[] I32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); return b; }
    private static byte[] I64(long v) { var b = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); return b; }
    private static byte[] FixedAscii(string text, int len) { var b = new byte[len]; Encoding.ASCII.GetBytes(text).CopyTo(b, 0); return b; }
    private static byte[] FixedUtf16(string text, int chars) { var b = new byte[chars * 2]; Encoding.Unicode.GetBytes(text).CopyTo(b, 0); return b; }

    private static byte[] ZlibCompress(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, true)) zs.Write(plain);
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

    private static byte[] HuffmanPack(byte[] plain)
    {
        // Build trivial balanced 256-leaf tree (preorder: 1 = internal, 0 + 8-bit leaf).
        var bits = new List<int>();
        void WriteBit(int b) => bits.Add(b & 1);
        void WriteByte(byte v) { for (int i = 7; i >= 0; i--) WriteBit((v >> i) & 1); }

        var codes = new string[256];
        void Build(int lo, int hi, string path)
        {
            if (lo == hi)
            {
                WriteBit(0);
                WriteByte((byte)lo);
                codes[lo] = path;
                return;
            }
            WriteBit(1);
            int mid = (lo + hi) / 2;
            Build(lo, mid, path + "0");
            Build(mid + 1, hi, path + "1");
        }
        Build(0, 255, "");

        foreach (byte b in plain)
        {
            foreach (char ch in codes[b])
                WriteBit(ch == '1' ? 1 : 0);
        }

        byte[] output = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
        {
            if (bits[i] != 0)
                output[i >> 3] |= (byte)(1 << (7 - (i & 7)));
        }
        return output;
    }

    private static byte[] MakePng(int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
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
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), 24);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = 54 + y * stride + x * 3;
                bmp[p] = b; bmp[p + 1] = g; bmp[p + 2] = r;
            }
        return bmp;
    }

    private static byte[] MakeBmp1Bit(int w, int h)
    {
        int stride = ((w + 31) / 32) * 4;
        byte[] bmp = new byte[62 + stride * h];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 62);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), w);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), h);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(58), 0x00FFFFFFu);
        return bmp;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int j = 0; j < 8; j++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    [Fact]
    public async Task LeafA_RoundTrip_RawAndLzss()
    {
        byte[] raw = "leaf-a-raw"u8.ToArray();
        byte[] packedPlain = "leaf-a-lzss!"u8.ToArray();
        byte[] packed = [.. U32((uint)packedPlain.Length), .. LzssLiterals(packedPlain)];

        byte[] entry0 = [.. FixedAscii("raw.txt", 0x17), 0, .. U32((uint)raw.Length), .. U32(0)];
        byte[] entry1 = [.. FixedAscii("cmp.txt", 0x17), 1, .. U32((uint)packed.Length), .. U32((uint)raw.Length)];
        byte[] arc = [.. U16(0xAF1E), .. U16(2), .. entry0, .. entry1, .. raw, .. packed];

        var files = await OpenAll(new LeafAArchiveFormat(), "test.a", arc);
        Assert.Equal(raw, files["raw.txt"]);
        Assert.Equal(packedPlain, files["cmp.txt"]);
    }

    [Fact]
    public async Task LeafAm_RoundTrip_WithSchemeTable()
    {
        byte key = 0x5A;
        byte[] entryName = "clip.bin\0"u8.ToArray();
        byte[] index = [.. entryName, .. U32(0), .. U32(4)];
        for (int i = 0; i < index.Length; i++) index[i] ^= key;
        byte[] expected = [0x11, 0x22, 0x33, 0x44];
        byte[] table = Wave6Schemes.GetBytesProperty("AM/Leaf", "DecryptTable")!;
        byte[] encData = new byte[expected.Length];
        for (int i = 0; i < expected.Length; i++) encData[i] = (byte)(expected[i] ^ table[i & 0xFFFF]);

        byte[] arc = [.."am00"u8, .. U32((uint)index.Length), key, .. index, .. encData];
        var files = await OpenAll(new LeafAmArchiveFormat(), "movie.am", arc);
        Assert.Equal(expected, files["clip.bin"]);
    }

    [Fact]
    public async Task LeafAr2_RoundTrip()
    {
        string entryName = "a/b.txt";
        byte[] nameBytes = Encoding.Unicode.GetBytes(entryName);
        byte nameLen = (byte)entryName.Length;
        for (int i = 0; i < nameBytes.Length; i += 2) nameBytes[i] ^= nameLen;

        byte[] plain = "ar2-payload"u8.ToArray();
        // Encrypt with the public Leaf AR2 key at keyPos = 0.
        byte[] enc = (byte[])plain.Clone();
        // Use keyPos = 0 and verify round-trip by checking DefaultKey[0..plain.Length] directly.
        byte[] k0 = [0x1D, 0x4F, 0xA2, 0x33, 0x2D, 0x17, 0x56, 0xBB, 0xCE, 0xF2, 0xC6];
        for (int i = 0; i < enc.Length; i++) enc[i] ^= k0[i];

        byte[] arc = [.."ar21"u8, .. I32(1), nameLen, .. nameBytes, .. U32(0), .. U32((uint)enc.Length), 0, 0, 0, 0, .. enc];
        var files = await OpenAll(new LeafAr2ArchiveFormat(), "data.ar2", arc);
        Assert.Equal(plain, files["a/b.txt"]);
    }

    [Fact]
    public async Task LeafPack_RoundTrip_EmbeddedAndCallerKey()
    {
        byte[] key = [0x10, 0x20, 0x30, 0x40];
        byte[] plain = "hello-leafpack"u8.ToArray();
        byte[] encData = (byte[])plain.Clone();
        for (int i = 0; i < encData.Length; i++) encData[i] = unchecked((byte)(encData[i] + key[i % key.Length]));

        uint off = (uint)(8 + key.Length);
        uint end = (uint)(off + encData.Length);
        byte[] rawIdx = [.. FixedAscii("NOTE", 8), .. FixedAscii("TXT", 3), 0, .. U32(off), .. U32((uint)encData.Length), .. U32(end)];
        for (int i = 0; i < rawIdx.Length; i++) rawIdx[i] = unchecked((byte)(rawIdx[i] + key[i % key.Length]));
        byte[] embArc = [.."LEAFPACK"u8, .. key, .. encData, .. rawIdx, .. U16(1), (byte)key.Length];

        var embFiles = await OpenAll(new LeafPackArchiveFormat(), "emb.pak", embArc);
        Assert.Equal(plain, embFiles["NOTE.TXT"]);

        // Classic variant with caller-supplied leaf_key.
        byte[] cKey = [0x01, 0x02, 0x03];
        byte[] cData = (byte[])plain.Clone();
        for (int i = 0; i < cData.Length; i++) cData[i] = unchecked((byte)(cData[i] + cKey[i % cKey.Length]));
        byte[] cIdx = [.. FixedAscii("DATA", 8), .. FixedAscii("BIN", 3), 0, .. U32(10), .. U32((uint)cData.Length), .. U32(0)];
        for (int i = 0; i < cIdx.Length; i++) cIdx[i] = unchecked((byte)(cIdx[i] + cKey[i % cKey.Length]));
        byte[] classicArc = [.."LEAFPACK"u8, .. U16(1), .. cData, .. cIdx];

        var keys = new DictionaryKeyMaterialProvider();
        keys.Set("leaf_key", Convert.ToHexString(cKey));
        var classicFiles = await OpenAll(new LeafPackArchiveFormat(), "classic.pak", classicArc, new OperationContext { Keys = keys });
        Assert.Equal(plain, classicFiles["DATA.BIN"]);
    }

    [Fact]
    public async Task LeafSdat_RoundTrip()
    {
        byte[] payload = "sdat-data"u8.ToArray();
        byte[] fnBody = [.. U32(4), .. "dir\\a.txt\0"u8];
        uint fnSize = (uint)(0x10 + fnBody.Length);
        uint packStart = (fnSize + 7u) & ~7u;
        uint dataOff = packStart + 0x14u + 8u;
        byte[] pad = new byte[packStart - fnSize];
        byte[] arc =
        [
            .."Filename    "u8, .. U32(fnSize), .. fnBody, .. pad,
            .."Pack        "u8, .. U32(0x1C), .. U32(1), .. U32(dataOff), .. U32((uint)payload.Length), .. payload
        ];

        var files = await OpenAll(new LeafSdatArchiveFormat(), "res.sdat", arc);
        Assert.Equal(payload, files["dir/a.txt"]);
    }

    [Fact]
    public async Task LeafTex_RoundTrip()
    {
        byte[] payload = [1, 2, 3, 4, 5];
        byte[] hdr = [.."TEX PACK0.02"u8, .. I32(1), .. new byte[16]];
        byte[] rec = [.. FixedAscii("tex0.bin", 0x20), .. U32(0), .. U32((uint)payload.Length)];
        byte[] arc = [.. hdr, .. rec, .. payload];
        var files = await OpenAll(new LeafTexArchiveFormat(), "pack.tex", arc);
        Assert.Equal(payload, files["tex0.bin"]);
    }

    [Fact]
    public async Task LilimAbm_ArchiveAndImage_RoundTrip()
    {
        // Mode 1 multi-frame (2x1 RGB): frame0 = (10,20,30),(40,50,60); frame1 updates pixel 0 to (100,110,120).
        byte[] hdr = new byte[0x4A];
        hdr[0] = (byte)'B'; hdr[1] = (byte)'M';
        hdr[0x1C] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x12), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x16), 1);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(0x3A), 2);
        uint f0Off = 0x4A;
        byte[] f0 = [30, 20, 10, 60, 50, 40]; // BGR24
        byte[] f1 = [0xFF, 3, 120, 110, 100, 0x00, 3]; // overwrite pixel 0, skip rest
        uint f1Off = f0Off + (uint)f0.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x42), f0Off);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x46), f1Off);
        byte[] abm = [.. hdr, .. f0, .. f1];

        var arcFiles = await OpenAll(new LilimAbmArchiveFormat(), "anim.abm", abm);
        Assert.Equal(2, arcFiles.Count);
        using (var dec0 = SKBitmap.Decode(arcFiles["anim#0000.png"]))
            Assert.Equal(new SKColor(10, 20, 30, 255), dec0.GetPixel(0, 0));
        using (var dec1 = SKBitmap.Decode(arcFiles["anim#0001.png"]))
            Assert.Equal(new SKColor(100, 110, 120, 255), dec1.GetPixel(0, 0));

        // Single-frame mode 32 ABM image.
        byte[] h32 = new byte[0x46];
        h32[0] = (byte)'B'; h32[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(h32.AsSpan(2), 999); // != file length
        BinaryPrimitives.WriteUInt32LittleEndian(h32.AsSpan(0x0A), 0x46);
        BinaryPrimitives.WriteUInt32LittleEndian(h32.AsSpan(0x12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(h32.AsSpan(0x16), 1);
        BinaryPrimitives.WriteInt16LittleEndian(h32.AsSpan(0x1C), 32);
        byte[] px32 = [0x80, 10, 0x80, 20, 0x80, 30]; // B=10,G=20,R=30,A=0x80
        using var img = await DecodeImage(new LilimAbmImageDecoder(), "pic.abm", [.. h32, .. px32]);
        Assert.Equal(new byte[] { 30, 20, 10, 0x80 }, img.Images[0].Pixels);
    }

    [Fact]
    public async Task LilimFga_RoundTrip_RawAndHuffmanScr()
    {
        byte[] raw = "fga-raw"u8.ToArray();
        byte[] scrPlain = "fga-scr!"u8.ToArray();
        byte[] scrPacked = [.. U32((uint)scrPlain.Length), .. HuffmanPack(scrPlain)];
        byte[] block = new byte[0x318];
        uint off0 = 0x318;
        uint off1 = off0 + (uint)raw.Length;
        FixedAscii("a.bin", 0x0C).CopyTo(block, 0);
        U32(off0).CopyTo(block, 0x0C);
        U32((uint)raw.Length).CopyTo(block, 0x10);
        FixedAscii("b.scr", 0x0C).CopyTo(block, 0x18);
        U32(off1).CopyTo(block, 0x18 + 0x0C);
        U32((uint)scrPacked.Length).CopyTo(block, 0x18 + 0x10);

        var files = await OpenAll(new LilimFgaArchiveFormat(), "res.fga", [.. block, .. raw, .. scrPacked]);
        Assert.Equal(raw, files["a.bin"]);
        Assert.Equal(scrPlain, files["b.scr"]);
    }

    [Fact]
    public async Task LilimImg_BmpAndPng_RoundTrip()
    {
        byte[] bmp = MakeBmp24(2, 1, 200, 100, 50);
        for (int i = 0; i < 0x20; i++) bmp[i] ^= 0xFF;
        using var bmpSet = await DecodeImage(new LilimImgBmpImageDecoder(), "a.img", bmp);
        var bp = bmpSet.Images[0].Pixels;
        Assert.Equal(new byte[] { 200, 100, 50, 255 }, bp[..4]);

        byte[] png = MakePng(2, 1, new SKColor(10, 20, 30, 255));
        for (int i = 0; i < 0x20; i++) png[i] ^= 0xFF;
        using var pngSet = await DecodeImage(new LilimImgPngImageDecoder(), "b.img", png);
        var pp = pngSet.Images[0].Pixels;
        Assert.Equal(new byte[] { 10, 20, 30, 255 }, pp[..4]);
    }

    [Fact]
    public async Task MagesGtfAndBinImage_RoundTrip()
    {
        byte[] argb = [255, 11, 22, 33, 128, 44, 55, 66]; // 2x1 ARGB32
        byte[] entry = new byte[36];
        U32BE(16 + 36).CopyTo(entry, 0);
        U32BE((uint)argb.Length).CopyTo(entry, 4);
        U16BE(2).CopyTo(entry, 16);
        U16BE(1).CopyTo(entry, 18);
        byte[] gtf = [0x02, 0x02, 0x00, 0xFF, 0, 0, 0, 0, .. U32BE(1), 0, 0, 0, 0, .. entry, .. argb];

        var files = await OpenAll(new MagesGtfArchiveFormat(), "tex.gtf", gtf);
        byte[] binBytes = files["tex_0.bin"];
        using var img = await DecodeImage(new MagesBinImageDecoder(), "tex_0.bin", binBytes);
        Assert.Equal(new byte[] { 11, 22, 33, 255, 44, 55, 66, 128 }, img.Images[0].Pixels);
    }

    [Fact]
    public async Task MagesLay_RoundTrip_WithCompanionPng()
    {
        byte[] sheet = MakePng(64, 64, new SKColor(220, 30, 40, 255));
        byte[] lay =
        [
            .. I32(1), .. I32(1),
            .. U32(1), .. I32(0), .. I32(1),
            .. BitConverter.GetBytes(-1f), .. BitConverter.GetBytes(-1f),
            .. BitConverter.GetBytes(1f), .. BitConverter.GetBytes(1f)
        ];
        var ctx = new OperationContext { CompanionResolver = new MapCompanionResolver(new() { ["cg01.png"] = sheet }) };
        var files = await OpenAll(new MagesLayArchiveFormat(), "cg01_.lay", lay, ctx);
        using var bmp = SKBitmap.Decode(files["cg01#00000001.png"]);
        Assert.Equal(1920, bmp.Width);
        Assert.Equal(1080, bmp.Height);
        Assert.Equal(new SKColor(220, 30, 40, 255), bmp.GetPixel(960, 540));
    }

    [Fact]
    public async Task MagesBinPair_RoundTrip_WithCompanionData()
    {
        byte[] data = "pair-payload"u8.ToArray();
        byte[] list = [.. U32((uint)data.Length), .. U32(0), .. U32(0), .. U32(0), .. FixedAscii("voice.bin", 0x40)];
        var ctx = new OperationContext { CompanionResolver = new MapCompanionResolver(new() { ["data.bin"] = data }) };
        var files = await OpenAll(new MagesBinPairArchiveFormat(), "list.bin", list, ctx);
        Assert.Equal(data, files["voice.bin"]);
    }

    [Fact]
    public async Task MalieLibU_RoundTrip_Nested()
    {
        byte[] payload = "libu-file"u8.ToArray();
        byte[] subHdr = [.."LIBU"u8, .. I32(0), .. I32(1), .. I32(0)];
        long subRelData = 0x10 + 0x50;
        byte[] subEntry = [.. FixedUtf16("msg.txt", 0x22), .. U32((uint)payload.Length), .. I64(subRelData)];
        byte[] subDir = [.. subHdr, .. subEntry, .. payload];

        byte[] rootHdr = [.."LIBU"u8, .. I32(0), .. I32(1), .. I32(0)];
        byte[] rootEntry = [.. FixedUtf16("sub", 0x22), .. U32((uint)subDir.Length), .. I64(0x10 + 0x50)];
        byte[] arc = [.. rootHdr, .. rootEntry, .. subDir];

        var files = await OpenAll(new MalieLibUArchiveFormat(), "test.lib", arc);
        Assert.Equal(payload, files["sub/msg.txt"]);
    }

    [Fact]
    public async Task NScripterNs2_RoundTrip_PlainAndEncrypted()
    {
        byte[] payload = "ns2-hello"u8.ToArray();
        byte[] idxBody = [.."\"a.txt\""u8, .. U32((uint)payload.Length), (byte)'e'];
        byte[] plainArc = [.. U32((uint)(4 + idxBody.Length)), .. idxBody, .. payload];
        var plainFiles = await OpenAll(new NScripterNs2ArchiveFormat(), "arc.ns2", plainArc);
        Assert.Equal(payload, plainFiles["a.txt"]);

        // Encrypted (<96 byte password) using HMAC-SHA512 + RC4 block cipher.
        string pw = "secret-key";
        byte[] key = Encoding.ASCII.GetBytes(pw);
        byte[] encArc = (byte[])plainArc.Clone();
        Wave6Batch4Helper.DecryptNs2Block(0, encArc, key);
        var keys = new DictionaryKeyMaterialProvider();
        keys.Set("ns2_password", pw);
        var encFiles = await OpenAll(new NScripterNs2ArchiveFormat(), "enc.ns2", encArc, new OperationContext { Keys = keys }, requireProbe: false);
        Assert.Equal(payload, encFiles["a.txt"]);
    }

    [Fact]
    public async Task NekoPackIta_RoundTrip()
    {
        byte[] rawName = "item.bin"u8.ToArray();
        byte[] encName = (byte[])rawName.Clone();
        uint[] tbl = new uint[0x270];
        uint k = 0x9999u;
        for (int i = 0; i < tbl.Length; i++) tbl[i] = k = unchecked(k * 0x10DCDu);
        for (int i = 0; i < encName.Length; i++)
        {
            uint v = tbl[i];
            v ^= v >> 11; v ^= (v << 7) & 0x31518A63u; v ^= (v << 15) & 0x17F1CA43u; v ^= v >> 18;
            encName[i] ^= (byte)v;
        }

        byte extra = 3;
        byte[] plain = "neko-ita"u8.ToArray();
        byte[] encData = (byte[])plain.Clone();
        k = 0x9999u + extra;
        for (int i = 0; i < tbl.Length; i++) tbl[i] = k = unchecked(k * 0x10DCDu);
        for (int i = 0; i < encData.Length; i++)
        {
            uint v = tbl[i];
            v ^= v >> 11; v ^= (v << 7) & 0x31518A63u; v ^= (v << 15) & 0x17F1CA43u; v ^= v >> 18;
            encData[i] ^= (byte)v;
        }

        uint dataOff = (uint)(0x14 + 2 + encName.Length + 8);
        byte[] arc = [.."NEKOPACK"u8, .. U32(0), .. U32(0), .. I32(1), extra, (byte)encName.Length, .. encName, .. U32(dataOff), .. U32((uint)encData.Length), .. encData];
        var files = await OpenAll(new NekoPackItaArchiveFormat(), "data.dat", arc);
        Assert.Equal(plain, files["item.bin"]);
    }

    [Fact]
    public async Task NexasTpf_RoundTrip_RawLzssAndHuffman()
    {
        byte[] p0 = "tpf-raw"u8.ToArray();
        byte[] p1Plain = "tpf-lzss"u8.ToArray();
        byte[] p1 = LzssLiterals(p1Plain);
        byte[] p2Plain = "tpf-hlz"u8.ToArray();
        byte[] p2Lz = LzssLiterals(p2Plain);
        byte[] p2 = HuffmanPack(p2Lz);

        uint off0 = 0x10 + 4 * 0x30;
        uint off1 = off0 + (uint)p0.Length;
        uint off2 = off1 + (uint)p1.Length;
        uint offEnd = off2 + (uint)p2.Length;

        byte[] Rec(string n, byte comp, uint off, uint interim, uint unp)
        {
            byte[] r = new byte[0x30];
            FixedAscii(n, 0x20).CopyTo(r, 0);
            r[0x23] = comp;
            U32(off).CopyTo(r, 0x24);
            U32(interim).CopyTo(r, 0x28);
            U32(unp).CopyTo(r, 0x2C);
            return r;
        }

        byte[] arc =
        [
            .."TPF FILE"u8, .. U32(0), .. I32(3),
            .. Rec("r.bin", 0, off0, 0, (uint)p0.Length),
            .. Rec("l.bin", 1, off1, 0, (uint)p1Plain.Length),
            .. Rec("h.bin", 2, off2, (uint)p2Lz.Length, (uint)p2Plain.Length),
            .. Rec("", 0, offEnd, 0, 0),
            .. p0, .. p1, .. p2
        ];

        var files = await OpenAll(new NexasTpfArchiveFormat(), "data.tpf", arc);
        Assert.Equal(p0, files["r.bin"]);
        Assert.Equal(p1Plain, files["l.bin"]);
        Assert.Equal(p2Plain, files["h.bin"]);
    }

    [Fact]
    public async Task NitroPlusPak_V2AndV3_RoundTrip()
    {
        byte[] payload = "nitro-pak-body-12345"u8.ToArray();
        byte[] entryName = "a.txt"u8.ToArray();
        byte[] idxV2 = [.. I32(entryName.Length), .. entryName, .. U32(0), .. U32((uint)payload.Length), .. U32((uint)payload.Length), .. I32(0), .. U32(0)];
        byte[] zIdxV2 = ZlibCompress(idxV2);
        byte[] hdrV2 = new byte[0x114];
        I32(2).CopyTo(hdrV2, 0);
        I32(1).CopyTo(hdrV2, 4);
        I32(idxV2.Length).CopyTo(hdrV2, 8);
        U32((uint)zIdxV2.Length).CopyTo(hdrV2, 0x0C);
        var filesV2 = await OpenAll(new NitroPlusPakArchiveFormat(), "v2.pak", [.. hdrV2, .. zIdxV2, .. payload]);
        Assert.Equal(payload, filesV2["a.txt"]);

        uint Key(ReadOnlySpan<byte> b) { int k = 0; foreach (byte x in b) k = unchecked(k * 0x89 + (sbyte)x); return (uint)k; }
        byte[] arcName = "pack"u8.ToArray();
        uint hKey = Key(arcName);
        uint eKey = Key(entryName);
        byte[] idxV3 = [.. I32(entryName.Length), .. entryName, .. U32(0 ^ eKey), .. U32((uint)payload.Length ^ eKey), .. U32(0 ^ eKey), .. U32(0 ^ eKey), .. U32(0 ^ eKey)];
        byte[] zIdxV3 = ZlibCompress(idxV3);
        byte[] hdrV3 = new byte[0x114];
        I32(3).CopyTo(hdrV3, 0);
        arcName.CopyTo(hdrV3, 4);
        U32(0x64).CopyTo(hdrV3, 0x104);
        U32((uint)idxV3.Length ^ hKey).CopyTo(hdrV3, 0x108);
        U32(1u ^ hKey).CopyTo(hdrV3, 0x10C);
        U32((uint)zIdxV3.Length ^ 0x64u).CopyTo(hdrV3, 0x110);
        byte[] encBody = (byte[])payload.Clone();
        uint ek = eKey;
        for (int i = 0; i < Math.Min(encBody.Length, 0x10); i++) { encBody[i] ^= (byte)ek; ek = (ek >> 8) | (ek << 24); }
        var filesV3 = await OpenAll(new NitroPlusPakArchiveFormat(), "v3.pak", [.. hdrV3, .. zIdxV3, .. encBody]);
        Assert.Equal(payload, filesV3["a.txt"]);
    }

    [Fact]
    public async Task NitroPlusNpaSg_RoundTrip()
    {
        byte[] key = [(byte)'B' ^ 0xFF, (byte)'U' ^ 0xFF, (byte)'C' ^ 0xFF, (byte)'K' ^ 0xFF, (byte)'T' ^ 0xFF, (byte)'I' ^ 0xFF, (byte)'C' ^ 0xFF, (byte)'K' ^ 0xFF];
        byte[] entryName = "sub/a.txt"u8.ToArray();
        byte[] payload = "npa-sg-body"u8.ToArray();
        byte[] idxHeader = [.. I32(1), .. I32(entryName.Length), .. entryName, .. U32((uint)payload.Length), .. I64(0)];
        long dataOff = 4 + idxHeader.Length;
        BinaryPrimitives.WriteInt64LittleEndian(idxHeader.AsSpan(idxHeader.Length - 8), dataOff);
        for (int i = 0; i < idxHeader.Length; i++) idxHeader[i] ^= key[i & 7];
        byte[] encData = (byte[])payload.Clone();
        for (int i = 0; i < encData.Length; i++) encData[i] ^= key[i & 7];

        var files = await OpenAll(new NitroPlusNpaSgArchiveFormat(), "data.npa", [.. I32(idxHeader.Length), .. idxHeader, .. encData]);
        Assert.Equal(payload, files["sub/a.txt"]);
    }

    [Fact]
    public async Task MinatoDat_RoundTrip_WithFileListAndCrc32()
    {
        string entryName = "dir/Test.txt";
        byte[] lowered = Encoding.ASCII.GetBytes(entryName.ToLowerInvariant());
        uint hash = ComputeCrc32(lowered);
        byte[] payload = "minato-crc32-body"u8.ToArray();
        byte[] packed = ZlibCompress(payload);

        uint masterKey = 0x12345678u;
        uint xorKey = hash ^ masterKey;
        byte[] encPacked = (byte[])packed.Clone();
        for (int i = 0; i + 4 <= encPacked.Length; i += 4)
        {
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(encPacked.AsSpan(i)) ^ xorKey;
            BinaryPrimitives.WriteUInt32LittleEndian(encPacked.AsSpan(i), w);
        }

        uint dataOff = 4 + 17;
        byte flags = 2;
        byte[] arc =
        [
            .. U32BE(1u ^ 0x26ACA46Eu),
            .. U32BE(hash),
            (byte)(flags ^ (byte)hash),
            .. U32BE(dataOff ^ hash),
            .. U32BE((uint)encPacked.Length ^ hash),
            .. U32BE((uint)payload.Length ^ hash),
            .. encPacked
        ];

        var keys = new DictionaryKeyMaterialProvider();
        keys.Set("minato_filelist", entryName);
        keys.Set("minato_key", $"{masterKey:X8}");
        var files = await OpenAll(new MinatoDatArchiveFormat(), "data.dat", arc, new OperationContext { Keys = keys });
        Assert.Equal(payload, files["dir/Test.txt"]);
    }

    [Fact]
    public void Batch4Formats_RejectZerosAndStandardFormats()
    {
        IArchiveFormat[] archives =
        [
            new LeafAArchiveFormat(), new LeafAmArchiveFormat(), new LeafAr2ArchiveFormat(),
            new LeafPackArchiveFormat(), new LeafSdatArchiveFormat(), new LeafTexArchiveFormat(),
            new LilimAbmArchiveFormat(), new LilimFgaArchiveFormat(), new MagesGtfArchiveFormat(),
            new MagesLayArchiveFormat(), new MagesBinPairArchiveFormat(), new MalieLibUArchiveFormat(),
            new NScripterNs2ArchiveFormat(), new NekoPackItaArchiveFormat(), new NexasTpfArchiveFormat(),
            new NitroPlusPakArchiveFormat(), new NitroPlusNpaSgArchiveFormat(), new MinatoDatArchiveFormat()
        ];
        IImageDecoder[] images =
        [
            new LilimAbmImageDecoder(), new LilimImgBmpImageDecoder(),
            new LilimImgPngImageDecoder(), new MagesBinImageDecoder()
        ];

        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            using (var e = z.CreateEntry("a.txt").Open())
                e.Write("hi"u8);
            zipBytes = ms.ToArray();
        }

        var samples = new (string Name, byte[] Data)[]
        {
            ("zero.bin", new byte[200]),
            ("zero.dat", new byte[200]),
            ("zero.a", new byte[200]),
            ("zero.abm", new byte[200]),
            ("zero.fga", new byte[200]),
            ("zero.lay", new byte[200]),
            ("list.bin", new byte[200]),
            ("zero.ns2", new byte[200]),
            ("zero.pak", new byte[200]),
            ("zero.npa", new byte[200]),
            ("a.png", MakePng(2, 2, SKColors.Red)),
            ("a.bmp", MakeBmp24(2, 2, 10, 20, 30)),
            ("mono.abm", MakeBmp1Bit(8, 2)),
            ("a.jpg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, .. "JFIF"u8, .. new byte[120]]),
            ("a.gif", [.. "GIF89a"u8, .. new byte[120]]),
            ("a.webp", [.. "RIFF"u8, .. U32(100), .. "WEBP"u8, .. new byte[96]]),
            ("a.zip", zipBytes),
            ("a.mp4", [0, 0, 0, 0x18, .. "ftypisom"u8, .. new byte[120]]),
            ("a.ogg", [.. "OggS"u8, .. new byte[120]]),
            ("a.wav", [.. "RIFF"u8, .. U32(100), .. "WAVE"u8, .. new byte[96]]),
            ("a.mp3", [.. "ID3\x03\x00\x00\x00\x00\x00\x00"u8, .. new byte[120]])
        };

        foreach (var (name, data) in samples)
        {
            using var s = new MemoryBinarySource(data);
            foreach (var a in archives)
                Assert.False(a.Probe(name, s, Default.Limits).IsMatch, $"{a.FormatId} falsely matched {name}");
            foreach (var i in images)
                Assert.False(i.Probe(name, s, Default.Limits).IsMatch, $"{i.FormatId} falsely matched {name}");
        }
    }
}
