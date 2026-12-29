using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class ClassicWave6_Batch1Tests
{
    private static readonly IFormatProbe[] AllProbes =
    [
        new AstArcArchiveFormat(),
        new AvcDatArchiveFormat(),
        new IksNpsrArchiveFormat(),
        new SystemEpsilonPackDatArchiveFormat(),
        new SPackArchiveFormat(),
        new AzSysEncryptedArchiveFormat(),
        new AzSysIsaacArchiveFormat(),
        new AdobeAirArchiveFormat(),
        new ArtemisMjaArchiveFormat(),
        new BishopPkArchiveFormat(),
        new CatSystemBinV1ArchiveFormat(),
        new CatSystemDatArchiveFormat(),
        new CatSystemPidaV1ArchiveFormat(),
        new CircusDatArchiveFormat(),
        new CircusVcPakArchiveFormat(),
        new CircusVcPacArchiveFormat(),
        new PvnsPbzArchiveFormat(),
        new CriSpcArchiveFormat(),
        new AiffAudioDecoder(),
        new VocAudioDecoder(),
        new EgnImageDecoder(),
        new KtxImageDecoder(),
        new SzddBitmapImageDecoder(),
        new LzsBitmapImageDecoder(),
        new MbObfuscatedBitmapImageDecoder(),
        new SpritePicImageDecoder(),
        new PnxXorPngImageDecoder(),
        new PsmObfuscatedPngImageDecoder(),
        new PtiCustomBitmapImageDecoder(),
        new BishopGsaImageDecoder(),
        new CriGxtImageDecoder(),
        new CriXtxImageDecoder()
    ];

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

    private static byte[] MakeJpeg(int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private static byte[] MakeWebp(int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Webp, 90);
        return data.ToArray();
    }

    private static byte[] MakeZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = zip.CreateEntry("a.txt");
            using var st = e.Open();
            st.Write("hello"u8);
        }
        return ms.ToArray();
    }

    private static byte[] MakeWav()
    {
        byte[] wav = new byte[48];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), 40);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28), 88200);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40), 4);
        return wav;
    }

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

    private static async Task<DecodedImageSet> DecodeImage(IImageDecoder d, string name, byte[] bytes, ICompanionResolver? resolver = null)
    {
        using var s = new MemoryBinarySource(bytes);
        Assert.True(d.Probe(name, s, Default.Limits).IsMatch, $"{d.FormatId} failed Probe on {name}");
        var res = await d.DecodeAsync(name, s, new OperationContext { CompanionResolver = resolver });
        Assert.True(res.IsSuccess, $"{d.FormatId}: {res.Error?.Message}");
        return res.Value;
    }

    private static async Task<DecodedAudio> DecodeAudio(IAudioDecoder d, string name, byte[] bytes)
    {
        using var s = new MemoryBinarySource(bytes);
        Assert.True(d.Probe(name, s, Default.Limits).IsMatch, $"{d.FormatId} failed Probe on {name}");
        var res = await d.DecodeAsync(name, s, Default);
        Assert.True(res.IsSuccess, $"{d.FormatId}: {res.Error?.Message}");
        return res.Value;
    }

    private static byte[] DeflateRaw(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            ds.Write(data);
        return ms.ToArray();
    }

    private static byte[] ZlibCompress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zs.Write(data);
        return ms.ToArray();
    }

    private static byte[] EncodeLzssLiterals(byte[] data)
    {
        var outBytes = new List<byte>();
        for (int i = 0; i < data.Length; i += 8)
        {
            int n = Math.Min(8, data.Length - i);
            outBytes.Add((byte)((1 << n) - 1));
            for (int j = 0; j < n; j++) outBytes.Add(data[i + j]);
        }
        return [.. outBytes];
    }

    private static uint ComputeAdler32(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        foreach (byte v in data) { a = (a + v) % 65521; b = (b + a) % 65521; }
        return (b << 16) | a;
    }

    private static byte[] MakeDxt5SolidBlock(byte r, byte g, byte b, byte a)
    {
        byte[] block = new byte[16];
        block[0] = a;
        block[1] = a;
        // All 16 3-bit alpha indices = 0 -> alpha = a.
        ushort rgb565 = (ushort)(((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3));
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(8, 2), rgb565);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(10, 2), rgb565);
        // All 16 2-bit color indices = 0 -> color0.
        return block;
    }

    private static JsonDocument LoadWave6SchemesDoc()
    {
        using var stream = typeof(PvnsPbzArchiveFormat).Assembly.GetManifestResourceStream("GalForge.Wave6Schemes.json");
        Assert.NotNull(stream);
        return JsonDocument.Parse(stream);
    }

    [Fact]
    public void AllFormats_UniqueIdsAndRejectZerosAndStandardFormats()
    {
        Assert.Equal(32, AllProbes.Length);
        Assert.Equal(32, AllProbes.Select(p => p.FormatId).Distinct(StringComparer.Ordinal).Count());

        var samples = new (string Name, byte[] Bytes)[]
        {
            ("zero.bin", new byte[200]),
            ("zero.dat", new byte[200]),
            ("zero.arc", new byte[200]),
            ("zero.pac", new byte[200]),
            ("zero.spc", new byte[200]),
            ("zero.bmp", new byte[200]),
            ("sample.png", MakePng(4, 4, new SKColor(20, 40, 60, 255))),
            ("sample.bmp", MakeBmp24(4, 4, 20, 40, 60)),
            ("sample.jpg", MakeJpeg(4, 4, new SKColor(20, 40, 60, 255))),
            ("sample.gif", [.."GIF89a"u8, ..new byte[194]]),
            ("sample.webp", MakeWebp(4, 4, new SKColor(20, 40, 60, 255))),
            ("sample.zip", MakeZip()),
            ("sample.mp4", [0, 0, 0, 0x18, .."ftypmp42"u8, ..new byte[188]]),
            ("sample.ogg", [.."OggS"u8, 0, 2, ..new byte[20], 1, 7, .."\x01vorbis"u8, ..new byte[160]]),
            ("sample.wav", MakeWav()),
            ("sample.mp3", [.."ID3"u8, 3, 0, 0, 0, 0, 0, 10, ..new byte[190]])
        };

        foreach (var probe in AllProbes)
        {
            foreach (var (name, bytes) in samples)
            {
                using var s = new MemoryBinarySource(bytes);
                Assert.False(probe.Probe(name, s, Default.Limits).IsMatch,
                    $"{probe.FormatId} falsely matched {name}");
            }
        }
    }

    [Fact]
    public async Task AstArc_RoundTripsV1AndV2()
    {
        var fmt = new AstArcArchiveFormat();
        byte[] name = "hello.txt"u8.ToArray();
        byte[] payload = "AST V2 payload!"u8.ToArray();
        byte[] xoredPayload = payload.Select(b => (byte)(b ^ 0xFF)).ToArray();
        byte[] packed = EncodeLzssLiterals(xoredPayload);
        int dataOff = 8 + 9 + name.Length;

        var ms = new MemoryStream();
        ms.Write("ARC2"u8);
        ms.Write(BitConverter.GetBytes(1));
        ms.Write(BitConverter.GetBytes(dataOff));
        ms.Write(BitConverter.GetBytes(payload.Length));
        ms.WriteByte((byte)name.Length);
        ms.Write(name.Select(b => (byte)(b ^ 0xFF)).ToArray());
        ms.Write(packed);

        var files = await OpenAll(fmt, "test.arc", ms.ToArray());
        Assert.Equal(payload, files["hello.txt"]);

        var ms1 = new MemoryStream();
        ms1.Write("ARC1"u8);
        ms1.Write(BitConverter.GetBytes(1));
        ms1.Write(BitConverter.GetBytes(dataOff));
        ms1.Write(BitConverter.GetBytes(payload.Length));
        ms1.WriteByte((byte)name.Length);
        ms1.Write(name);
        ms1.Write(payload);

        var files1 = await OpenAll(fmt, "plain.arc", ms1.ToArray());
        Assert.Equal(payload, files1["hello.txt"]);
    }

    [Fact]
    public async Task AvcDat_RoundTripsUsingSchemeOffset()
    {
        byte[] key = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
        // Matches scheme entry with KeyOffset=0, HeaderOffset=8.
        const int keyOff = 0, hdrOff = 8;
        byte[] pass = "TESTKEY!"u8.ToArray();
        int idxRel = 0x80;
        int dataRel = idxRel + 0x114;
        byte[] payload = "avc-entry-bytes"u8.ToArray();
        byte[] buf = new byte[hdrOff + dataRel + payload.Length];
        for (int i = 0; i < 8; i++) buf[keyOff + i] = (byte)(pass[i] ^ key[i]);
        byte[] tag = "ARCHIVE\0"u8.ToArray();
        for (int i = 0; i < 8; i++) buf[hdrOff + i] = (byte)(tag[i] ^ key[i]);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(hdrOff + 0x10), idxRel);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(hdrOff + 0x14), 0x114);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(hdrOff + 0x20), 1);
        for (int i = 0x10; i < 0x24; i++) buf[hdrOff + i] ^= key[i & 7];

        byte[] entry = new byte[0x114];
        "a.bin"u8.CopyTo(entry.AsSpan(1));
        BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x108), (uint)dataRel);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x10C), (uint)payload.Length);
        for (int i = 0; i < entry.Length; i++) buf[hdrOff + idxRel + i] = (byte)(entry[i] ^ key[(idxRel + i) & 7]);
        for (int i = 0; i < payload.Length; i++) buf[hdrOff + dataRel + i] = (byte)(payload[i] ^ key[(dataRel + i) & 7]);

        var files = await OpenAll(new AvcDatArchiveFormat(), "data.dat", buf);
        Assert.Equal(payload, files["a.bin"]);
    }

    [Fact]
    public async Task IksNpsr_RoundTrips()
    {
        byte[] payload = "iks-secret"u8.ToArray();
        byte[] buf = new byte[0x10 + 0x28 + payload.Length];
        "NPSR"u8.CopyTo(buf);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), 1);
        buf[0x10] = 5;
        "a.txt"u8.CopyTo(buf.AsSpan(0x11));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10 + 0x1C), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10 + 0x20), 0x38);
        for (int i = 0; i < payload.Length; i++) buf[0x38 + i] = (byte)(payload[i] ^ 0x66);

        var files = await OpenAll(new IksNpsrArchiveFormat(), "data.bin", buf);
        Assert.Equal(payload, files["a.txt"]);
    }

    [Fact]
    public async Task SystemEpsilonPackDat_RoundTripsPlainEncryptedAndScript()
    {
        byte[] plain = "abcd1234"u8.ToArray();
        byte[] encPlain = (byte[])plain.Clone();
        uint key = (uint)encPlain.Length >> 2;
        key ^= key << (((int)key & 7) + 8);
        for (int p = 0; p + 4 <= encPlain.Length; p += 4)
        {
            uint val = BinaryPrimitives.ReadUInt32LittleEndian(encPlain.AsSpan(p, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(encPlain.AsSpan(p, 4), val ^ key);
            key = BitOperations.RotateLeft(key, (int)(val % 24));
        }
        byte[] scr = (byte[])plain.Clone();
        for (int i = 0; i < scr.Length; i++) scr[i] ^= 0xFF;

        byte[] buf = new byte[0x10 + 0x60 + encPlain.Length + scr.Length];
        "PACKDAT."u8.CopyTo(buf);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8), 2);
        "data.bin"u8.CopyTo(buf.AsSpan(0x10));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10 + 0x20), 0x70);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10 + 0x24), 0x10000);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10 + 0x28), (uint)encPlain.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10 + 0x2C), (uint)encPlain.Length);
        "test.s"u8.CopyTo(buf.AsSpan(0x40));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x40 + 0x20), (uint)(0x70 + encPlain.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x40 + 0x28), (uint)scr.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x40 + 0x2C), (uint)scr.Length);
        encPlain.CopyTo(buf.AsSpan(0x70));
        scr.CopyTo(buf.AsSpan(0x70 + encPlain.Length));

        var files = await OpenAll(new SystemEpsilonPackDatArchiveFormat(), "pack.pak", buf);
        Assert.Equal(plain, files["data.bin"]);
        Assert.Equal(plain, files["test.s"]);
    }

    [Fact]
    public async Task SPack_RoundTripsMethods0_1_2()
    {
        byte[] p0 = "rawdata!"u8.ToArray();
        byte[] p1 = p0.Select(b => (byte)~b).ToArray();
        byte[] p2 = new byte[4 + p0.Length]; // control word = 0 => 8 literals
        p0.CopyTo(p2.AsSpan(4));
        int dataSize = p0.Length + p1.Length + p2.Length;
        byte[] buf = new byte[0x18 + dataSize + 3 * 0x38];
        "SPack\0"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), (uint)dataSize);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x10), 3);
        p0.CopyTo(buf.AsSpan(0x18));
        p1.CopyTo(buf.AsSpan(0x18 + p0.Length));
        p2.CopyTo(buf.AsSpan(0x18 + p0.Length + p1.Length));

        void WriteEnt(int i, string n, int off, int unp, int pk, byte method)
        {
            int p = 0x18 + dataSize + i * 0x38;
            Encoding.ASCII.GetBytes(n).CopyTo(buf.AsSpan(p));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(p + 0x20), (uint)off);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(p + 0x24), (uint)unp);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(p + 0x28), (uint)pk);
            buf[p + 0x2C] = method;
        }
        WriteEnt(0, "m0.bin", 0, p0.Length, p0.Length, 0);
        WriteEnt(1, "m1.bin", p0.Length, p0.Length, p1.Length, 1);
        WriteEnt(2, "m2.bin", p0.Length + p1.Length, p0.Length, p2.Length, 2);

        var files = await OpenAll(new SPackArchiveFormat(), "s.dat", buf);
        Assert.Equal(p0, files["m0.bin"]);
        Assert.Equal(p0, files["m1.bin"]);
        Assert.Equal(p0, files["m2.bin"]);
    }

    [Fact]
    public async Task AzSysEncrypted_RoundTripsWithFixedContentKey()
    {
        // Use scheme with explicit ContentKey == IndexKey (3740152942u) from Wave6Schemes.
        const uint key = 3740152942u;
        static void XorStream(byte[] d, long off, uint k)
        {
            ulong h = unchecked((ulong)k * 0x9E370001UL);
            if ((off & 0x3F) != 0) h = BitOperations.RotateLeft(h, (int)off);
            for (int i = 0; i < d.Length; i++) { d[i] ^= (byte)h; h = BitOperations.RotateLeft(h, 1); }
        }

        byte[] payload = "az-encrypted-body"u8.ToArray();
        byte[] rawIdx = new byte[0x30];
        BinaryPrimitives.WriteUInt32LittleEndian(rawIdx.AsSpan(0), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(rawIdx.AsSpan(4), (uint)payload.Length);
        "item.txt"u8.CopyTo(rawIdx.AsSpan(0x10));
        byte[] zIdx = ZlibCompress(rawIdx);
        byte[] idxBlock = new byte[4 + zIdx.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(idxBlock, ComputeAdler32(zIdx));
        zIdx.CopyTo(idxBlock.AsSpan(4));

        byte[] hdr = new byte[0x30];
        "ARC\0"u8.CopyTo(hdr);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12), (uint)idxBlock.Length);

        byte[] encPayload = (byte[])payload.Clone();
        XorStream(hdr, 0, key);
        XorStream(idxBlock, 0x30, key);
        XorStream(encPayload, 0x30 + idxBlock.Length, key);

        byte[] arc = [.. hdr, .. idxBlock, .. encPayload];
        var files = await OpenAll(new AzSysEncryptedArchiveFormat(), "enc.arc", arc);
        Assert.Equal(payload, files["item.txt"]);
    }

    [Fact]
    public async Task AzSysIsaac_RoundTrips()
    {
        // Minimal self-contained round-trip using a matching seed for archive length and entry length.
        byte[] payload = "isaac-payload!"u8.ToArray();
        byte[] rawIdx = new byte[0x30];
        BinaryPrimitives.WriteUInt32LittleEndian(rawIdx.AsSpan(0), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(rawIdx.AsSpan(4), (uint)payload.Length);
        "data.txt"u8.CopyTo(rawIdx.AsSpan(0x10));
        byte[] zIdx = ZlibCompress(rawIdx);
        uint totalLen = (uint)(0x30 + zIdx.Length + payload.Length);

        byte[] hdr = new byte[0x30];
        "ARC\0"u8.CopyTo(hdr);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12), (uint)zIdx.Length);

        var arcCipher = new AzSysIsaacArchiveFormat.AzIsaacCipher(totalLen);
        arcCipher.Decrypt(hdr, 0, hdr.Length, 0);
        arcCipher.Decrypt(zIdx, 0, zIdx.Length, 0x30);
        byte[] encPayload = (byte[])payload.Clone();
        new AzSysIsaacArchiveFormat.AzIsaacCipher((uint)payload.Length).Decrypt(encPayload, 0, encPayload.Length, 0);

        byte[] arc = [.. hdr, .. zIdx, .. encPayload];
        var files = await OpenAll(new AzSysIsaacArchiveFormat(), "isaac.arc", arc);
        Assert.Equal(payload, files["data.txt"]);
    }

    [Fact]
    public async Task AdobeAir_RoundTrips()
    {
        byte[] payload = "adobe-air-content"u8.ToArray();
        byte[] packed = DeflateRaw(payload);
        var idx = new List<byte> { 0x0A, 0x0B, 0x01 };
        byte[] name = "file.txt"u8.ToArray();
        idx.Add((byte)((name.Length << 1) | 1));
        idx.AddRange(name);
        idx.AddRange([0x09, 0x05, 0x01, 0x04, 4, 0x04, (byte)packed.Length, 0x01]);
        byte[] packedIdx = DeflateRaw([.. idx]);
        int indexPos = 4 + packed.Length;
        byte[] buf = new byte[indexPos + packedIdx.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)indexPos);
        packed.CopyTo(buf.AsSpan(4));
        packedIdx.CopyTo(buf.AsSpan(indexPos));

        var files = await OpenAll(new AdobeAirArchiveFormat(), "pack.dat", buf);
        Assert.Equal(payload, files["file.txt"]);
    }

    [Fact]
    public async Task ArtemisMja_RoundTrips()
    {
        byte[] png = MakePng(2, 2, new SKColor(255, 0, 0, 255));
        byte[] buf = new byte[8 + 4 + png.Length];
        "MJA0"u8.CopyTo(buf);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), (uint)png.Length);
        png.CopyTo(buf.AsSpan(12));

        var files = await OpenAll(new ArtemisMjaArchiveFormat(), "anim.mja", buf);
        Assert.Equal(png, files["anim#0000.png"]);
    }

    [Fact]
    public async Task BishopPk_RoundTrips()
    {
        byte[] payload = "bishop-pk-data"u8.ToArray();
        byte[] buf = new byte[0x0C + 0x230 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, 0x4B508E8Cu);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), 1);
        "entry.bin"u8.CopyTo(buf.AsSpan(0x0C));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x0C + 0x204), 0x23C);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x0C + 0x208), (uint)payload.Length);
        payload.CopyTo(buf.AsSpan(0x23C));

        var files = await OpenAll(new BishopPkArchiveFormat(), "test.pk", buf);
        Assert.Equal(payload, files["entry.bin"]);
    }

    [Fact]
    public async Task CatSystemBinV1_RoundTrips()
    {
        byte[] payload = "catsys-binv1"u8.ToArray();
        byte[] name = Encoding.Unicode.GetBytes("a.txt");
        int dataOff = 8 + 1 + name.Length + 4 + 1;
        byte[] buf = new byte[dataOff + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, 0x40674461u);
        buf[8] = (byte)name.Length;
        name.CopyTo(buf.AsSpan(9));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(9 + name.Length), (uint)dataOff);
        buf[9 + name.Length + 4] = 0;
        for (int i = 0; i < payload.Length; i++)
        {
            byte key = unchecked((byte)((dataOff + i) * 0x9D + i * 0x773));
            buf[dataOff + i] = unchecked((byte)(payload[i] + key));
        }

        var files = await OpenAll(new CatSystemBinV1ArchiveFormat(), "test.bin", buf);
        Assert.Equal(payload, files["a.txt"]);
    }

    [Fact]
    public async Task CatSystemDat_CsPack1_RoundTrips()
    {
        const string alpha = "_0123456789abcdefghijklmnopqrstuvwxyz_";
        static uint Pack6(string s)
        {
            uint v = 0;
            foreach (char c in s) v = v * 40 + (uint)alpha.IndexOf(c);
            return v;
        }
        byte[] payload = "cspack-v1"u8.ToArray();
        uint w0 = Pack6("ab____");
        uint w1 = Pack6("__txt_");
        uint dataOff = 24;
        uint nextOff = dataOff + (uint)payload.Length;
        uint w2 = w0 ^ w1 ^ nextOff;

        byte[] buf = new byte[dataOff + payload.Length];
        "CsPack1\0"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), dataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), w0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16), w1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20), w2);
        payload.CopyTo(buf.AsSpan((int)dataOff));

        var files = await OpenAll(new CatSystemDatArchiveFormat(), "test.dat", buf);
        Assert.Equal(payload, files["ab.txt"]);
    }

    [Fact]
    public async Task CatSystemPidaV1_RoundTrips()
    {
        byte[] png = MakePng(2, 2, new SKColor(0, 255, 0, 255));
        byte[] name = Encoding.Unicode.GetBytes("img.png");
        int dataBase = 8 + 1 + name.Length + 12 + 1;
        byte[] buf = new byte[dataBase + png.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, 0x6DF22373u);
        int p = 8;
        buf[p++] = (byte)name.Length;
        name.CopyTo(buf.AsSpan(p)); p += name.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(p), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p + 4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p + 6), 2);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(p + 8), 5);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(p + 10), 7);
        png.CopyTo(buf.AsSpan(dataBase));

        var files = await OpenAll(new CatSystemPidaV1ArchiveFormat(), "imgs.pida", buf);
        Assert.Equal(png, files["img.png"]);
    }

    [Fact]
    public async Task CircusDat_V2RoundTrips()
    {
        byte[] payload = "circus-v2"u8.ToArray();
        var ms = new MemoryStream();
        ms.Write(payload);
        long idxOff = ms.Position;
        void WriteEntry(string n, int off, int sz)
        {
            byte[] nb = Encoding.ASCII.GetBytes(n);
            ms.WriteByte((byte)nb.Length);
            ms.Write(nb);
            ms.Write(BitConverter.GetBytes(sz));
            ms.Write(BitConverter.GetBytes(0));
            ms.Write(BitConverter.GetBytes(off));
        }
        WriteEntry("a.bin", 0, payload.Length);
        WriteEntry("b.bin", 0, payload.Length);
        ms.Write(BitConverter.GetBytes((int)idxOff));
        ms.Write(BitConverter.GetBytes(2));

        var files = await OpenAll(new CircusDatArchiveFormat(), "data.dat", ms.ToArray());
        Assert.Equal(payload, files["a.bin"]);
    }

    [Fact]
    public async Task CircusVcPakAndPac_RoundTrip()
    {
        // VC PAK (retail) with .cs entry
        byte[] sig = [0x82, 0x75, 0x82, 0x62, 0x90, 0xBB, 0x95, 0x69, 0x94, 0xC5];
        byte[] plainCs = "script!"u8.ToArray();
        byte[] encCs = plainCs.Select(b => (byte)(unchecked((byte)(b + 1)) ^ 0x24)).ToArray();
        byte[] name = "a.cs"u8.ToArray();
        byte[] idx = new byte[0x10 + name.Length + 1];
        BinaryPrimitives.WriteInt32LittleEndian(idx.AsSpan(4), name.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(8), (uint)(0x20 + idx.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(12), (uint)encCs.Length);
        name.CopyTo(idx.AsSpan(0x10));
        for (int i = 0; i < idx.Length; i++) idx[i] ^= 0x58;

        byte[] pak = new byte[0x20 + idx.Length + encCs.Length];
        sig.CopyTo(pak);
        BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(0x18), 1u ^ 0x58585858u);
        BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(0x1C), (uint)idx.Length ^ 0x58585858u);
        idx.CopyTo(pak.AsSpan(0x20));
        encCs.CopyTo(pak.AsSpan(0x20 + idx.Length));

        var pakFiles = await OpenAll(new CircusVcPakArchiveFormat(), "test.pak", pak);
        Assert.Equal(plainCs, pakFiles["a.cs"]);

        // VC PAC
        byte[] payload = "vc-pac-data"u8.ToArray();
        byte[] pac = new byte[0x20 + 0x38 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pac, 1);
        BinaryPrimitives.WriteInt32LittleEndian(pac.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(pac.AsSpan(8), 0x58);
        BinaryPrimitives.WriteUInt32LittleEndian(pac.AsSpan(0x0C), (uint)pac.Length);
        "item.dat"u8.CopyTo(pac.AsSpan(0x20));
        BinaryPrimitives.WriteUInt32LittleEndian(pac.AsSpan(0x40), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pac.AsSpan(0x44), 0);
        payload.CopyTo(pac.AsSpan(0x58));

        var pacFiles = await OpenAll(new CircusVcPacArchiveFormat(), "test.pac", pac);
        Assert.Equal(payload, pacFiles["item.dat"]);
    }

    [Fact]
    public async Task PvnsPbz_RoundTripsUsingWave6Scheme()
    {
        using var doc = LoadWave6SchemesDoc();
        var first = doc.RootElement.GetProperty("Schemes").GetProperty("PBZ").GetProperty("KnownSchemes")
            .EnumerateObject().First().Value;
        byte[] arcKey = [.. first.GetProperty("ArcKey").EnumerateArray().Select(e => (byte)e.GetInt32())];
        static void Encrypt(byte[] d, byte[] k)
        {
            for (int i = 0; i < d.Length; i++) d[i] = (byte)(unchecked((byte)(d[i] - 0x80)) ^ k[i % k.Length]);
        }

        byte[] payload = "pbz-body-123"u8.ToArray();
        byte[] name = "hello.txt"u8.ToArray();
        int entrySize = 0x18 + name.Length;
        byte[] idx = new byte[entrySize];
        BinaryPrimitives.WriteInt32LittleEndian(idx, entrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(8), 0);
        name.CopyTo(idx.AsSpan(0x18));
        Encrypt(idx, arcKey);
        byte[] encPayload = (byte[])payload.Clone();
        Encrypt(encPayload, arcKey);

        byte[] buf = new byte[0x10 + idx.Length + encPayload.Length];
        "PBZ1"u8.CopyTo(buf);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), (uint)idx.Length);
        idx.CopyTo(buf.AsSpan(0x10));
        encPayload.CopyTo(buf.AsSpan(0x10 + idx.Length));

        var files = await OpenAll(new PvnsPbzArchiveFormat(), "test.pbz", buf);
        Assert.Equal(payload, files["hello.txt"]);
    }

    [Fact]
    public async Task CriSpc_RoundTripsSingleXtx()
    {
        byte[] raw = new byte[0x40];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, 0x10);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4), 0x20);
        "xtx\0"u8.CopyTo(raw.AsSpan(0x10));
        byte[] packed = EncodeLzssLiterals(raw);
        byte[] buf = new byte[4 + packed.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)raw.Length);
        packed.CopyTo(buf.AsSpan(4));

        var files = await OpenAll(new CriSpcArchiveFormat(), "tex.spc", buf);
        Assert.True(files.ContainsKey("tex#0000.xtx"));
        Assert.Equal(raw.AsSpan(0x10, 0x20).ToArray(), files["tex#0000.xtx"]);
    }

    [Fact]
    public async Task AiffAudio_RoundTrips16BitPcm()
    {
        // Build minimal mono 44100Hz 16-bit big-endian AIFF with 4 samples.
        byte[] ssnd = new byte[8 + 8];
        BinaryPrimitives.WriteInt16BigEndian(ssnd.AsSpan(8, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(ssnd.AsSpan(10, 2), -1000);
        BinaryPrimitives.WriteInt16BigEndian(ssnd.AsSpan(12, 2), 2000);
        BinaryPrimitives.WriteInt16BigEndian(ssnd.AsSpan(14, 2), -2000);

        byte[] comm = new byte[18];
        BinaryPrimitives.WriteUInt16BigEndian(comm.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(comm.AsSpan(2, 4), 4);
        BinaryPrimitives.WriteUInt16BigEndian(comm.AsSpan(6, 2), 16);
        // 44100.0 in IEEE 80-bit big-endian extended: exp=0x400E, mant=0xAC44000000000000
        BinaryPrimitives.WriteUInt16BigEndian(comm.AsSpan(8, 2), 0x400E);
        BinaryPrimitives.WriteUInt64BigEndian(comm.AsSpan(10, 8), 0xAC44000000000000UL);

        int formSize = 4 + (8 + comm.Length) + (8 + ssnd.Length);
        byte[] aiff = new byte[8 + formSize];
        "FORM"u8.CopyTo(aiff);
        BinaryPrimitives.WriteUInt32BigEndian(aiff.AsSpan(4, 4), (uint)formSize);
        "AIFFCOMM"u8.CopyTo(aiff.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(aiff.AsSpan(16, 4), (uint)comm.Length);
        comm.CopyTo(aiff.AsSpan(20));
        "SSND"u8.CopyTo(aiff.AsSpan(20 + comm.Length));
        BinaryPrimitives.WriteUInt32BigEndian(aiff.AsSpan(24 + comm.Length, 4), (uint)ssnd.Length);
        ssnd.CopyTo(aiff.AsSpan(28 + comm.Length));

        var audio = await DecodeAudio(new AiffAudioDecoder(), "tone.aiff", aiff);
        Assert.Equal("wav", audio.ContainerFormat);
        Assert.Equal(44100, audio.SampleRate);
        Assert.Equal(1, audio.Channels);
        Assert.Equal(16, audio.BitsPerSample);
        Assert.Equal(1000, BinaryPrimitives.ReadInt16LittleEndian(audio.Data.AsSpan(44, 2)));
        Assert.Equal(-1000, BinaryPrimitives.ReadInt16LittleEndian(audio.Data.AsSpan(46, 2)));
    }

    [Fact]
    public async Task VocAudio_RoundTripsU8AndMuLaw()
    {
        byte[] voc = new byte[0x1A + 4 + 2 + 4 + 1];
        "Creative Voice File\x1A"u8.CopyTo(voc);
        BinaryPrimitives.WriteUInt16LittleEndian(voc.AsSpan(0x14, 2), 0x1A);
        BinaryPrimitives.WriteUInt16LittleEndian(voc.AsSpan(0x16, 2), 0x010A);
        BinaryPrimitives.WriteUInt16LittleEndian(voc.AsSpan(0x18, 2), 0x1129);
        voc[0x1A] = 1; // Sound data block
        voc[0x1B] = 6; // size = 2 + 4 samples
        voc[0x1E] = 156; // 1000000 / (256 - 156) = 10000 Hz
        voc[0x1F] = 0;   // unsigned 8-bit PCM
        voc[0x20] = 128; voc[0x21] = 255; voc[0x22] = 0; voc[0x23] = 128;
        voc[0x24] = 0; // terminator

        var audio = await DecodeAudio(new VocAudioDecoder(), "voice.voc", voc);
        Assert.Equal("wav", audio.ContainerFormat);
        Assert.Equal(10000, audio.SampleRate);
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(audio.Data.AsSpan(44, 2)));
        Assert.True(BinaryPrimitives.ReadInt16LittleEndian(audio.Data.AsSpan(46, 2)) > 30000);
        Assert.True(BinaryPrimitives.ReadInt16LittleEndian(audio.Data.AsSpan(48, 2)) < -30000);
    }

    [Fact]
    public async Task EgnImage_RoundTripsMode0Bmp()
    {
        byte[] bmp = MakeBmp24(2, 2, 10, 200, 30);
        // Header: ~(0x80 | 0 | 0) in byte 0, 24-bit BE unpacked size in bytes 1..3 (mode 0, flag 0).
        byte[] hdr = [0x80, (byte)(bmp.Length >> 16), (byte)(bmp.Length >> 8), (byte)bmp.Length];
        for (int i = 0; i < 4; i++) hdr[i] = (byte)~hdr[i];
        var body = new List<byte>();
        for (int i = 0; i < bmp.Length; i += 8)
        {
            int n = Math.Min(8, bmp.Length - i);
            body.Add(0xFF); // MSB-first read shifted right: bit 7 is first, then 6..0; all 1s = all literals.
            for (int j = 0; j < n; j++) body.Add(bmp[i + j]);
        }
        byte[] egn = [.. hdr, .. body];

        var set = await DecodeImage(new EgnImageDecoder(), "img.egn", egn);
        Assert.Equal(2, set.Images[0].Width);
        Assert.Equal(10, set.Images[0].Pixels[0]);
        Assert.Equal(200, set.Images[0].Pixels[1]);
        Assert.Equal(30, set.Images[0].Pixels[2]);
    }

    [Fact]
    public async Task KtxImage_RoundTripsRgbaAndDxt5()
    {
        byte[] ktxMagic = [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x31, 0x31, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];
        // Uncompressed 2x2 RGBA8
        byte[] rgbaPixels = [255, 0, 0, 255, 0, 255, 0, 128, 0, 0, 255, 255, 255, 255, 255, 255];
        byte[] ktx = new byte[68 + rgbaPixels.Length];
        ktxMagic.CopyTo(ktx);
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(12), 0x04030201u);
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(16), 0x1401u); // GL_UNSIGNED_BYTE
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(24), 0x1908u); // GL_RGBA
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(28), 0x8058u); // GL_RGBA8
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(32), 0x1908u);
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(36), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(40), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(56), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ktx.AsSpan(64), (uint)rgbaPixels.Length);
        rgbaPixels.CopyTo(ktx.AsSpan(68));

        var set = await DecodeImage(new KtxImageDecoder(), "t.ktx", ktx);
        Assert.Equal(2, set.Images[0].Width);
        Assert.Equal(rgbaPixels, set.Images[0].Pixels);

        // Compressed 4x4 DXT5
        byte[] dxtBlock = MakeDxt5SolidBlock(0, 255, 0, 180);
        byte[] ktxDxt = new byte[68 + dxtBlock.Length];
        ktxMagic.CopyTo(ktxDxt);
        BinaryPrimitives.WriteUInt32LittleEndian(ktxDxt.AsSpan(12), 0x04030201u);
        BinaryPrimitives.WriteUInt32LittleEndian(ktxDxt.AsSpan(28), 0x83F3u); // GL_COMPRESSED_RGBA_S3TC_DXT5_EXT
        BinaryPrimitives.WriteUInt32LittleEndian(ktxDxt.AsSpan(36), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(ktxDxt.AsSpan(40), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(ktxDxt.AsSpan(56), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ktxDxt.AsSpan(64), (uint)dxtBlock.Length);
        dxtBlock.CopyTo(ktxDxt.AsSpan(68));

        var setDxt = await DecodeImage(new KtxImageDecoder(), "dxt.ktx", ktxDxt);
        Assert.Equal(4, setDxt.Images[0].Width);
        Assert.Equal(180, setDxt.Images[0].Pixels[3]);
        Assert.True(setDxt.Images[0].Pixels[1] >= 250);
    }

    [Fact]
    public async Task SzddBitmap_RoundTrips()
    {
        byte[] bmp = MakeBmp24(2, 2, 12, 34, 56);
        byte[] packed = EncodeLzssLiterals(bmp);
        byte[] buf = new byte[14 + packed.Length];
        new byte[] { 0x53, 0x5A, 0x44, 0x44, 0x88, 0xF0, 0x27, 0x33, (byte)'A', (byte)'p' }.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(10), (uint)bmp.Length);
        packed.CopyTo(buf.AsSpan(14));

        var set = await DecodeImage(new SzddBitmapImageDecoder(), "a.bm_", buf);
        Assert.Equal(2, set.Images[0].Width);
        Assert.Equal(12, set.Images[0].Pixels[0]);
        Assert.Equal(34, set.Images[0].Pixels[1]);
        Assert.Equal(56, set.Images[0].Pixels[2]);
    }

    [Fact]
    public async Task LzsBitmap_RoundTripsCompressedAndRaw()
    {
        byte[] bmp = MakeBmp24(2, 2, 99, 88, 77);
        byte[] rawStream = new byte[12 + bmp.Length];
        bmp.CopyTo(rawStream.AsSpan(12));
        var packed = new List<byte>();
        for (int i = 0; i < rawStream.Length; i += 8)
        {
            int n = Math.Min(8, rawStream.Length - i);
            packed.Add(0xFF);
            for (int j = 0; j < n; j++) packed.Add(rawStream[i + j]);
        }
        byte[] buf = new byte[0x10 + packed.Count];
        "LZSS"u8.CopyTo(buf);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8), rawStream.Length);
        buf[12] = 1;
        packed.ToArray().CopyTo(buf.AsSpan(0x10));

        var set = await DecodeImage(new LzsBitmapImageDecoder(), "a.lzs", buf);
        Assert.Equal(99, set.Images[0].Pixels[0]);
        Assert.Equal(88, set.Images[0].Pixels[1]);
        Assert.Equal(77, set.Images[0].Pixels[2]);

        byte[] uncomp = new byte[0x1C + bmp.Length];
        "LZSS"u8.CopyTo(uncomp);
        BinaryPrimitives.WriteInt32LittleEndian(uncomp.AsSpan(8), 12 + bmp.Length);
        bmp.CopyTo(uncomp.AsSpan(0x1C));
        var setRaw = await DecodeImage(new LzsBitmapImageDecoder(), "b.lzs", uncomp);
        Assert.Equal(99, setRaw.Images[0].Pixels[0]);
    }

    [Fact]
    public async Task SimpleObfuscatedImages_RoundTrip_Mb_Pic_Pnx_Psm_Pti()
    {
        byte[] bmp = MakeBmp24(2, 2, 100, 150, 200);
        byte[] png = MakePng(2, 2, new SKColor(100, 150, 200, 255));

        // MB
        byte[] mb = (byte[])bmp.Clone();
        mb[0] = (byte)'M'; mb[1] = (byte)'B';
        var mbSet = await DecodeImage(new MbObfuscatedBitmapImageDecoder(), "a.bmp", mb);
        Assert.Equal(100, mbSet.Images[0].Pixels[0]);

        // PIC
        byte[] pic = (byte[])bmp.Clone();
        "PIC\0"u8.CopyTo(pic);
        pic[4] = pic[5] = pic[6] = pic[7] = pic[8] = pic[9] = 0;
        var picSet = await DecodeImage(new SpritePicImageDecoder(), "a.pic", pic);
        Assert.Equal(100, picSet.Images[0].Pixels[0]);

        // PNX (XOR 0x5A)
        byte[] pnx = png.Select(b => (byte)(b ^ 0x5A)).ToArray();
        var pnxSet = await DecodeImage(new PnxXorPngImageDecoder(), "a.pnx", pnx);
        Assert.Equal(100, pnxSet.Images[0].Pixels[0]);

        // PSM
        byte[] psm = (byte[])png.Clone();
        psm[0] = 0xED;
        var psmSet = await DecodeImage(new PsmObfuscatedPngImageDecoder(), "a.psm", psm);
        Assert.Equal(100, psmSet.Images[0].Pixels[0]);

        // PTI
        byte[] pti = new byte[bmp.Length + 2];
        Buffer.BlockCopy(bmp, 0, pti, 0, 0x0E);
        pti[0x0E] = pti[0x0F] = 0;
        Buffer.BlockCopy(bmp, 0x0E, pti, 0x10, bmp.Length - 0x0E);
        var ptiSet = await DecodeImage(new PtiCustomBitmapImageDecoder(), "a.pti", pti);
        Assert.Equal(100, ptiSet.Images[0].Pixels[0]);
    }

    [Fact]
    public async Task BishopGsa_RoundTripsV3AndOddWidthV4()
    {
        // Build 2x2 V3 GSA with raw 8-bit op (code 7) for each plane: B=30, G=120, R=210.
        var bits = new List<bool>();
        void WriteLsb(int v, int count)
        {
            for (int i = 0; i < count; i++) bits.Add(((v >> i) & 1) != 0);
        }
        foreach (int val in new[] { 30, 120, 210 })
        {
            WriteLsb(7, 3);
            for (int i = 0; i < 4; i++) WriteLsb(val, 8);
        }
        byte[] stream = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) stream[i >> 3] |= (byte)(1 << (i & 7));

        byte[] gsa = new byte[0xD8 + stream.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(gsa, 0x4D428E8Cu);
        BinaryPrimitives.WriteInt32LittleEndian(gsa.AsSpan(0xC0), 3);
        BinaryPrimitives.WriteInt32LittleEndian(gsa.AsSpan(0xC4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(gsa.AsSpan(0xC8), 2);
        stream.CopyTo(gsa.AsSpan(0xD8));

        var set = await DecodeImage(new BishopGsaImageDecoder(), "bg.gsa", gsa);
        Assert.Equal(2, set.Images[0].Width);
        Assert.Equal(210, set.Images[0].Pixels[0]);
        Assert.Equal(120, set.Images[0].Pixels[1]);
        Assert.Equal(30, set.Images[0].Pixels[2]);
        Assert.Equal(255, set.Images[0].Pixels[3]);

        // Odd-width 3x1 V4 should not throw out-of-range.
        var bits4 = new List<bool>();
        void WriteLsb4(int v, int count)
        {
            for (int i = 0; i < count; i++) bits4.Add(((v >> i) & 1) != 0);
        }
        foreach (int val in new[] { 200, 10, 20, 30 }) // A, B, G, R
        {
            for (int bx = 0; bx < 2; bx++)
            {
                WriteLsb4(7, 3);
                for (int i = 0; i < 4; i++) WriteLsb4(val, 8);
            }
        }
        byte[] s4 = new byte[(bits4.Count + 7) / 8];
        for (int i = 0; i < bits4.Count; i++)
            if (bits4[i]) s4[i >> 3] |= (byte)(1 << (i & 7));
        byte[] gsa4 = new byte[0xD8 + s4.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(gsa4, 0x4D428E8Cu);
        BinaryPrimitives.WriteInt32LittleEndian(gsa4.AsSpan(0xC0), 4);
        BinaryPrimitives.WriteInt32LittleEndian(gsa4.AsSpan(0xC4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(gsa4.AsSpan(0xC8), 1);
        s4.CopyTo(gsa4.AsSpan(0xD8));

        var set4 = await DecodeImage(new BishopGsaImageDecoder(), "odd.gsa", gsa4);
        Assert.Equal(3, set4.Images[0].Width);
        Assert.Equal(1, set4.Images[0].Height);
        Assert.Equal(200, set4.Images[0].Pixels[3]);
    }

    [Fact]
    public async Task CriGxt_RoundTripsUbc3LinearAndSwizzled()
    {
        byte[] block = MakeDxt5SolidBlock(255, 0, 0, 200);
        foreach (uint texType in new[] { 0x60000000u, 0x00000000u })
        {
            byte[] gxt = new byte[0x40 + 16];
            BinaryPrimitives.WriteUInt32LittleEndian(gxt, 0x00545847u);
            BinaryPrimitives.WriteInt32LittleEndian(gxt.AsSpan(4), 0x10000003);
            BinaryPrimitives.WriteUInt32LittleEndian(gxt.AsSpan(0x20), 0x40);
            BinaryPrimitives.WriteUInt32LittleEndian(gxt.AsSpan(0x24), 16);
            BinaryPrimitives.WriteUInt32LittleEndian(gxt.AsSpan(0x30), texType);
            BinaryPrimitives.WriteUInt32LittleEndian(gxt.AsSpan(0x34), 0x87000000u);
            BinaryPrimitives.WriteUInt16LittleEndian(gxt.AsSpan(0x38), 4);
            BinaryPrimitives.WriteUInt16LittleEndian(gxt.AsSpan(0x3A), 4);
            block.CopyTo(gxt.AsSpan(0x40));

            var set = await DecodeImage(new CriGxtImageDecoder(), "t.gxt", gxt);
            Assert.Equal(4, set.Images[0].Width);
            Assert.True(set.Images[0].Pixels[0] >= 250);
            Assert.Equal(200, set.Images[0].Pixels[3]);
        }
    }

    [Fact]
    public async Task CriXtx_RoundTripsFormat0_1_2()
    {
        // Format 0: ARGB8888 4x4 solid
        byte[] xtx0 = new byte[0x20 + 4 * 4 * 4];
        "xtx\0"u8.CopyTo(xtx0);
        xtx0[4] = 0;
        BinaryPrimitives.WriteInt32BigEndian(xtx0.AsSpan(8), 4);
        BinaryPrimitives.WriteInt32BigEndian(xtx0.AsSpan(12), 4);
        BinaryPrimitives.WriteInt32BigEndian(xtx0.AsSpan(16), 4);
        BinaryPrimitives.WriteInt32BigEndian(xtx0.AsSpan(20), 4);
        for (int p = 0x20; p < xtx0.Length; p += 4)
        {
            xtx0[p] = 220; xtx0[p + 1] = 10; xtx0[p + 2] = 20; xtx0[p + 3] = 30;
        }
        var s0 = await DecodeImage(new CriXtxImageDecoder(), "f0.xtx", xtx0);
        Assert.Equal(new byte[] { 10, 20, 30, 220 }, s0.Images[0].Pixels[..4]);

        // Format 1: RGB565 4x4 solid pure blue (0x001F)
        byte[] xtx1 = new byte[0x20 + 4 * 4 * 2];
        "xtx\0"u8.CopyTo(xtx1);
        xtx1[4] = 1;
        BinaryPrimitives.WriteInt32BigEndian(xtx1.AsSpan(8), 4);
        BinaryPrimitives.WriteInt32BigEndian(xtx1.AsSpan(12), 4);
        BinaryPrimitives.WriteInt32BigEndian(xtx1.AsSpan(16), 4);
        BinaryPrimitives.WriteInt32BigEndian(xtx1.AsSpan(20), 4);
        for (int p = 0x20; p < xtx1.Length; p += 2)
            BinaryPrimitives.WriteUInt16BigEndian(xtx1.AsSpan(p, 2), 0x001F);
        var s1 = await DecodeImage(new CriXtxImageDecoder(), "f1.xtx", xtx1);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, s1.Images[0].Pixels[..4]);

        // Format 2: DXT5 4x4 with 16-bit byte-swapped block
        byte[] block = MakeDxt5SolidBlock(0, 0, 255, 190);
        byte[] xtx2 = new byte[0x20 + 16];
        "xtx\0"u8.CopyTo(xtx2);
        xtx2[4] = 2;
        BinaryPrimitives.WriteInt32BigEndian(xtx2.AsSpan(8), 4);
        BinaryPrimitives.WriteInt32BigEndian(xtx2.AsSpan(12), 4);
        BinaryPrimitives.WriteInt32BigEndian(xtx2.AsSpan(16), 4);
        BinaryPrimitives.WriteInt32BigEndian(xtx2.AsSpan(20), 4);
        for (int i = 0; i < 16; i += 2)
        {
            xtx2[0x20 + i] = block[i + 1];
            xtx2[0x20 + i + 1] = block[i];
        }
        var s2 = await DecodeImage(new CriXtxImageDecoder(), "f2.xtx", xtx2);
        Assert.Equal(190, s2.Images[0].Pixels[3]);
        Assert.True(s2.Images[0].Pixels[2] >= 250);
    }
}
