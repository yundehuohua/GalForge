using System.Buffers.Binary;
using System.Security.Cryptography;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch1Tests
{
    private static IImageDecoder GetImage(string id)
    {
        var (_, _, images, _) = CollectBatch1();
        return images.Single(i => i.FormatId == id);
    }

    private static IAudioDecoder GetAudio(string id)
    {
        var (_, _, _, audio) = CollectBatch1();
        return audio.Single(a => a.FormatId == id);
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

    private static byte[] Make1x1Png(byte r, byte g, byte b, byte a)
    {
        using var surface = SKSurface.Create(new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        surface.Canvas.Clear(new SKColor(r, g, b, a));
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static async Task<DecodedImage> DecodeImageAsync(
        string id, string name, byte[] data, OperationContext? ctx = null)
    {
        ctx ??= Default;
        var dec = GetImage(id);
        using var src = new MemoryBinarySource(data);
        Assert.True(dec.Probe(name, src, ctx.Limits).IsMatch, $"Probe failed for {id} ({name}).");
        Assert.False(dec.Probe(name, src, new ResourceLimits { MaxProbeBytes = 0 }).IsMatch);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await dec.DecodeAsync(name, src, new OperationContext { Keys = ctx.Keys, CancellationToken = new CancellationToken(true) }));
        if (data.Length > 4)
        {
            using var trunc = new MemoryBinarySource(data[..Math.Min(4, data.Length - 1)]);
            Assert.False(dec.Probe(name, trunc, ctx.Limits).IsMatch, $"Truncated input matched {id}.");
        }
        var res = await dec.DecodeAsync(name, src, ctx);
        Assert.True(res.IsSuccess, $"{id} decode failed: {res.Error?.Code} {res.Error?.Message}");
        return res.Value.Images[0];
    }

    [Fact]
    public async Task BellDaCp_KurumiGra_MasysAg_ScoopScp_RoundTrip()
    {
        byte[] bmp = Make1x1Bmp(12, 34, 56);

        // 1. BellDa CP (MSB-first LZSS literals: ctl = 0xFF before every 8 bytes)
        var cpMs = new MemoryStream();
        cpMs.Write("CP"u8);
        for (int i = 0; i < bmp.Length; i += 8)
        {
            cpMs.WriteByte(0xFF);
            cpMs.Write(bmp, i, Math.Min(8, bmp.Length - i));
        }
        var cpImg = await DecodeImageAsync("image.bellda.cp", "a.cp", cpMs.ToArray());
        Assert.Equal([12, 34, 56, 255], cpImg.Pixels);

        // 2. Kurumi GRA
        byte[] zBmp = ZlibCompress(bmp);
        for (int i = 0; i < zBmp.Length; i++) zBmp[i] ^= (i & 1) == 0 ? (byte)0x5A : (byte)0xA5;
        byte[] gra = new byte[0x20 + zBmp.Length];
        "Virgin Snow Compressed Data 1.0"u8.CopyTo(gra);
        zBmp.CopyTo(gra, 0x20);
        var graImg = await DecodeImageAsync("image.kurumi.gra", "a.gra", gra);
        Assert.Equal([12, 34, 56, 255], graImg.Pixels);

        // 3. Masys AG (2x1 with alpha)
        byte[] s1 = [0xFF]; // all bits = 1 -> read from s5
        byte[] s5 = [30, 20, 10, 60, 50, 40]; // B,G,R for px0 & px1
        byte[] alpha = [0x40, 0x20]; // alpha 255, ~127
        byte[] ag = new byte[0x3F + s1.Length + s5.Length + alpha.Length];
        "AGd\0"u8.CopyTo(ag);
        BinaryPrimitives.WriteUInt32LittleEndian(ag.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(ag.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ag.AsSpan(0x0C, 4), 0x3F);
        BinaryPrimitives.WriteInt32LittleEndian(ag.AsSpan(0x10, 4), s1.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(ag.AsSpan(0x2C, 4), (uint)(0x3F + s1.Length));
        BinaryPrimitives.WriteInt32LittleEndian(ag.AsSpan(0x30, 4), s5.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(ag.AsSpan(0x34, 4), (uint)(0x3F + s1.Length + s5.Length));
        BinaryPrimitives.WriteInt32LittleEndian(ag.AsSpan(0x38, 4), alpha.Length);
        s1.CopyTo(ag, 0x3F);
        s5.CopyTo(ag, 0x3F + s1.Length);
        alpha.CopyTo(ag, 0x3F + s1.Length + s5.Length);
        var agImg = await DecodeImageAsync("image.masys.ag", "a.ag", ag);
        Assert.Equal([10, 20, 30, 255, 40, 50, 60, 127], agImg.Pixels);

        // 4. Scoop SCP
        var scpMs = new MemoryStream();
        scpMs.Write("SCPz"u8);
        Span<byte> t4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(t4, (uint)bmp.Length ^ 0x65641538u);
        scpMs.Write(t4);
        // 58 literal bytes: 31 literals per 0x00000001 control word.
        byte prev = 0x7F;
        for (int i = 0; i < bmp.Length; i++)
        {
            if (i == 0 || i == 31)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(t4, 0x00000001u);
                scpMs.Write(t4);
            }
            scpMs.WriteByte((byte)(bmp[i] ^ prev));
            prev = bmp[i];
        }
        var scpImg = await DecodeImageAsync("image.scoop.scp", "a.scp", scpMs.ToArray());
        Assert.Equal([12, 34, 56, 255], scpImg.Pixels);
    }

    [Fact]
    public async Task SeraphimImages_CfCtCbCx_RoundTrip()
    {
        // CF (1x1 BGR)
        byte[] cf = [(byte)'C', (byte)'F', 0, 0, 1, 0, 2, 0, 1, 0, 1, 0, 4, 0, 0, 0, 2, 30, 20, 10];
        var cfImg = await DecodeImageAsync("image.seraphim.cf", "a.cts", cf);
        Assert.Equal([10, 20, 30, 255], cfImg.Pixels);
        Assert.Equal(1, cfImg.OffsetX);
        Assert.Equal(2, cfImg.OffsetY);

        // CT (1x1 BGR + alpha 0x32 => ~127 = 128)
        byte[] ct = [(byte)'C', (byte)'T', 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 4, 0, 0, 0, 2, 30, 20, 10, 0, 0, 0, 0, 0, 0x00];
        var ctImg = await DecodeImageAsync("image.seraphim.ct", "a.cts", ct);
        Assert.Equal([10, 20, 30, 255], ctImg.Pixels);

        // CB (1x1 indexed RGB palette)
        byte[] cb = [(byte)'C', (byte)'B', 1, 0, 0, 0, 0, 0, 1, 0, 1, 0, 2, 0, 0, 0, 10, 20, 30, 0, 0];
        var cbImg = await DecodeImageAsync("image.seraphim.cb", "a.cb", cb);
        Assert.Equal([10, 20, 30, 255], cbImg.Pixels);

        // CX (1x1 BGRA)
        byte[] cx = [(byte)'C', (byte)'X', 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 5, 0, 0, 0, 3, 30, 20, 10, 200];
        var cxImg = await DecodeImageAsync("image.seraphim.cx", "a.cts", cx);
        Assert.Equal([10, 20, 30, 200], cxImg.Pixels);
    }

    [Fact]
    public async Task SuccubusGhp2AndGhp3_RoundTrip()
    {
        // 2x1 2-color image: px0 = color0 (10,20,30), px1 = color1 (40,50,60)
        // GHP2: ReadPos2()=0 (0,00 = 3b), pix0=0 (1b), ctl=2,1 (skip=5 -> 3b), ReadPos2()=1 (0,00 = 3b), pix1=1 (1b), ctl=2,1 (3b)
        var bw2 = new GhpBitWriter();
        bw2.WriteBits(0, 3); // initial ReadPos2()
        bw2.WriteBits(0, 1); // pix0 = 0
        bw2.WriteBits(2, 2); bw2.WriteBits(1, 1); // skip = 5
        bw2.WriteBits(0, 3); // next pos = 1 -> (1, 0)
        bw2.WriteBits(1, 1); // pix1 = 1
        bw2.WriteBits(2, 2); bw2.WriteBits(1, 1); // skip = 5 -> end chunk 2
        byte[] bs2 = bw2.ToArray();
        byte[] ghp2 = new byte[0x28 + 6 + bs2.Length];
        "GHP2"u8.CopyTo(ghp2);
        BinaryPrimitives.WriteUInt16LittleEndian(ghp2.AsSpan(0x0C, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(ghp2.AsSpan(0x0E, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ghp2.AsSpan(0x10, 2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(ghp2.AsSpan(0x14, 4), 0x28);
        BinaryPrimitives.WriteInt32LittleEndian(ghp2.AsSpan(0x18, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(ghp2.AsSpan(0x1C, 4), 0x2E);
        byte[] pal = [10, 20, 30, 40, 50, 60];
        pal.CopyTo(ghp2, 0x28);
        bs2.CopyTo(ghp2, 0x2E);
        var img2 = await DecodeImageAsync("image.succubus.gh", "a.gh", ghp2);
        Assert.Equal([10, 20, 30, 255, 40, 50, 60, 255], img2.Pixels);

        // GHP3: pix0=0 (1b), ctl=2,1 (step=5 -> 3b), ReadPos3()=1 (0,00 = 3b), pix1=1 (1b), ctl=2,1 (step=5 -> count=2 break)
        var bw3 = new GhpBitWriter();
        bw3.WriteBits(0, 1);
        bw3.WriteBits(2, 2); bw3.WriteBits(1, 1);
        bw3.WriteBits(0, 3);
        bw3.WriteBits(1, 1);
        bw3.WriteBits(2, 2); bw3.WriteBits(1, 1);
        byte[] bs3 = bw3.ToArray();
        byte[] ghp3 = new byte[0x28 + 6 + bs3.Length];
        "GHP3"u8.CopyTo(ghp3);
        BinaryPrimitives.WriteUInt16LittleEndian(ghp3.AsSpan(0x0C, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(ghp3.AsSpan(0x0E, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ghp3.AsSpan(0x10, 2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(ghp3.AsSpan(0x18, 4), 0x28);
        BinaryPrimitives.WriteInt32LittleEndian(ghp3.AsSpan(0x20, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(ghp3.AsSpan(0x24, 4), 0x2E);
        pal.CopyTo(ghp3, 0x28);
        bs3.CopyTo(ghp3, 0x2E);
        var img3 = await DecodeImageAsync("image.succubus.gh", "b.gh", ghp3);
        Assert.Equal([10, 20, 30, 255, 40, 50, 60, 255], img3.Pixels);
    }

    private sealed class GhpBitWriter
    {
        private readonly List<int> _bits = [];
        public void WriteBits(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                _bits.Add((value >> i) & 1);
        }
        public byte[] ToArray()
        {
            int words = Math.Max(1, (_bits.Count + 31) / 32);
            byte[] buf = new byte[words * 4];
            for (int i = 0; i < _bits.Count; i++)
            {
                if (_bits[i] == 0) continue;
                int wordIdx = i / 32;
                int bitInWord = 31 - (i % 32);
                uint w = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(wordIdx * 4, 4));
                w |= 1u << bitInWord;
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(wordIdx * 4, 4), w);
            }
            return buf;
        }
    }

    [Fact]
    public async Task DogenzakaRc4Png_MixwillPb00_BrunsEencEenzUm3_RoundTrip()
    {
        // Dogenzaka RC4 PNG
        byte[] png = Make1x1Png(55, 66, 77, 200);
        byte[] rc4Key = SHA1.HashData("Hlk9D28p"u8)[..16];
        byte[] encPng = (byte[])png.Clone();
        DogenzakaRc4PngImage.Rc4InPlace(encPng, rc4Key, CancellationToken.None);
        var rc4Img = await DecodeImageAsync("image.dogenzaka.rc4png", "pic.a", encPng);
        Assert.Equal([55, 66, 77, 200], rc4Img.Pixels);

        // Mixwill PB00 (24bpp & 32bpp)
        byte[] pb24 = new byte[0x20 + 6];
        "PB00"u8.CopyTo(pb24);
        BinaryPrimitives.WriteInt32LittleEndian(pb24.AsSpan(4, 4), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(pb24.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(pb24.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(pb24.AsSpan(16, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(pb24.AsSpan(20, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(pb24.AsSpan(24, 4), 2);
        pb24[0x20] = 0; pb24[0x21] = 10;
        pb24[0x22] = 0; pb24[0x23] = 20;
        pb24[0x24] = 0; pb24[0x25] = 30;
        var pb24Img = await DecodeImageAsync("image.mixwill.pb00", "a.pb", pb24);
        Assert.Equal([10, 20, 30, 255], pb24Img.Pixels);

        byte[] pb32 = new byte[0x20 + 8];
        "PB00"u8.CopyTo(pb32);
        BinaryPrimitives.WriteInt32LittleEndian(pb32.AsSpan(4, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(pb32.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(pb32.AsSpan(12, 4), 1);
        for (int i = 0; i < 4; i++) BinaryPrimitives.WriteInt32LittleEndian(pb32.AsSpan(16 + i * 4, 4), 2);
        pb32[0x20] = 0; pb32[0x21] = 10;
        pb32[0x22] = 0; pb32[0x23] = 20;
        pb32[0x24] = 0; pb32[0x25] = 30;
        pb32[0x26] = 0; pb32[0x27] = 128;
        var pb32Img = await DecodeImageAsync("image.mixwill.pb00", "b.pb", pb32);
        Assert.Equal([10, 20, 30, 128], pb32Img.Pixels);

        // Bruns EENC & EENZ
        uint key = 0x11223344u;
        byte[] eencBody = (byte[])png.Clone();
        BrunsEencImage.DecryptInPlace(eencBody, key, CancellationToken.None);
        byte[] eenc = new byte[8 + eencBody.Length];
        "EENC"u8.CopyTo(eenc);
        BinaryPrimitives.WriteUInt32LittleEndian(eenc.AsSpan(4, 4), key ^ 0xDEADBEEFu);
        eencBody.CopyTo(eenc, 8);
        var eencImg = await DecodeImageAsync("image.bruns.eenc", "a.brs", eenc);
        Assert.Equal([55, 66, 77, 200], eencImg.Pixels);

        byte[] zPng = ZlibCompress(png);
        BrunsEencImage.DecryptInPlace(zPng, key, CancellationToken.None);
        byte[] eenz = new byte[8 + zPng.Length];
        "EENZ"u8.CopyTo(eenz);
        BinaryPrimitives.WriteUInt32LittleEndian(eenz.AsSpan(4, 4), key ^ 0xDEADBEEFu);
        zPng.CopyTo(eenz, 8);
        var eenzImg = await DecodeImageAsync("image.bruns.eenc", "b.brs", eenz);
        Assert.Equal([55, 66, 77, 200], eenzImg.Pixels);

        // Bruns UM3 audio
        byte[] ogg = new byte[32];
        "OggS\0\x02"u8.CopyTo(ogg);
        ogg[26] = 1;
        ogg[27] = 4;
        "data"u8.CopyTo(ogg.AsSpan(28));
        byte[] um3 = ogg.Select(b => (byte)(b ^ 0xFF)).ToArray();
        var um3Dec = GetAudio("audio.bruns.um3");
        using var um3Src = new MemoryBinarySource(um3);
        Assert.True(um3Dec.Probe("bgm.um3", um3Src, Default.Limits).IsMatch);
        var um3Res = await um3Dec.DecodeAsync("bgm.um3", um3Src, Default);
        Assert.True(um3Res.IsSuccess, um3Res.Error?.Message);
        Assert.Equal("ogg", um3Res.Value.ContainerFormat);
        Assert.Equal(".ogg", um3Res.Value.SuggestedExtension);
        Assert.Equal(ogg, um3Res.Value.Data);
    }

    [Fact]
    public async Task StudioJikkenshitsuImages_DatGrcGrd_AndCipherRoundTrip()
    {
        // Verify SjCrypto Encrypt/Decrypt exact round-trip
        byte[] sample = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] cipher = (byte[])sample.Clone();
        SjCrypto.EncryptInPlace(cipher, SjCrypto.GiinOyakoKey, CancellationToken.None);
        Assert.NotEqual(sample, cipher);
        SjCrypto.DecryptInPlace(cipher, SjCrypto.GiinOyakoKey, CancellationToken.None);
        Assert.Equal(sample, cipher);

        // 1. DAT/SPEED (2x1 encrypted with alpha, 16-byte key)
        byte[] customKey = [5, 7, 3, 9, 2, 4, 6, 8, 1, 11, 12, 13, 14, 15, 1, 2];
        byte[] pal = [30, 20, 10, 0, 60, 50, 40, 0]; // BGRX: color0=RGB(10,20,30), color1=RGB(40,50,60)
        byte[] colorPlain = [0, 1, 0, 0, 0, 0, 0, 0]; // 8 bytes aligned
        SjCrypto.EncryptInPlace(colorPlain, customKey, CancellationToken.None);
        byte[] dat = new byte[0x26 + pal.Length + colorPlain.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(0, 2), 0x09); // flags: encrypted(8) | 1
        dat[2] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(0x16, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(0x18, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(0x1E, 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(dat.AsSpan(0x22, 4), colorPlain.Length);
        pal.CopyTo(dat, 0x26);
        colorPlain.CopyTo(dat, 0x26 + pal.Length);

        using (var s = new MemoryBinarySource(dat))
        {
            var dec = GetImage("image.studiojikkenshitsu.dat");
            Assert.True(dec.Probe("bg.dat", s, Default.Limits).IsProtected);
            var wrong = await dec.DecodeAsync("bg.dat", s, WithKey("sj_key", "1,1,1,1"));
            Assert.False(wrong.IsSuccess);
            Assert.Equal(DiagnosticCode.ProtectedResource, wrong.Error?.Code);
        }
        var datImg = await DecodeImageAsync("image.studiojikkenshitsu.dat", "bg.dat", dat,
            WithKey("sj_key", string.Join(",", customKey)));
        Assert.Equal([10, 20, 30, 255, 40, 50, 60, 255], datImg.Pixels);

        // 2. GRC (4x1 plain)
        byte[] grc = new byte[0x20 + 0x400 + 1 + 1 + 4];
        grc[0] = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(grc.AsSpan(4, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(grc.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(grc.AsSpan(8, 4), 0x421);
        BinaryPrimitives.WriteInt32LittleEndian(grc.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(grc.AsSpan(16, 4), 0x422);
        BinaryPrimitives.WriteInt32LittleEndian(grc.AsSpan(20, 4), 4);
        pal.CopyTo(grc, 0x20);
        grc[0x420] = 0; // row ctl
        grc[0x421] = 0; // all literals
        grc[0x422] = 0; grc[0x423] = 1; grc[0x424] = 0; grc[0x425] = 1;
        var grcImg = await DecodeImageAsync("image.studiojikkenshitsu.grc", "sp.grc", grc);
        Assert.Equal([10, 20, 30, 255, 40, 50, 60, 255, 10, 20, 30, 255, 40, 50, 60, 255], grcImg.Pixels);

        // 3. GRD/SJ (2x1 24bpp encrypted + disambiguation vs Tmr-Hiro & Silky GRD)
        byte[] dib = new byte[0x28 + 6];
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0, 4), 0x28);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), 1);
        dib[0x28] = 30; dib[0x29] = 20; dib[0x2A] = 10;
        dib[0x2B] = 60; dib[0x2C] = 50; dib[0x2D] = 40;
        byte[] lzDib = EncodeLzssAllLiterals(dib);
        int pad = (8 - (lzDib.Length % 8)) % 8;
        byte[] grdPacked = new byte[lzDib.Length + pad];
        lzDib.CopyTo(grdPacked, 0);
        SjCrypto.EncryptInPlace(grdPacked, SjCrypto.GiinOyakoKey, CancellationToken.None);
        byte[] sjGrd = new byte[0x18 + grdPacked.Length];
        "GRD "u8.CopyTo(sjGrd);
        sjGrd[4] = 24;
        sjGrd[5] = 0x80; // encrypted
        BinaryPrimitives.WriteUInt16LittleEndian(sjGrd.AsSpan(6, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(sjGrd.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(sjGrd.AsSpan(0x0C, 4), grdPacked.Length);
        grdPacked.CopyTo(sjGrd, 0x18);
        var sjGrdImg = await DecodeImageAsync("image.studiojikkenshitsu.grd", "cg.grd", sjGrd);
        Assert.Equal([10, 20, 30, 255, 40, 50, 60, 255], sjGrdImg.Pixels);

        var tmrGrdDec = GetImage("image.tmrhiro.grd");
        var silkyGrdDec = new SilkyGrdImageDecoder();
        using (var s = new MemoryBinarySource(sjGrd))
        {
            Assert.False(tmrGrdDec.Probe("cg.grd", s, Default.Limits).IsMatch);
            Assert.False(silkyGrdDec.Probe("cg.grd", s, Default.Limits).IsMatch);
        }
        byte[] cmpGrd = new byte[32];
        "CMP_"u8.CopyTo(cmpGrd);
        using (var s = new MemoryBinarySource(cmpGrd))
        {
            Assert.False(GetImage("image.studiojikkenshitsu.grd").Probe("cg.grd", s, Default.Limits).IsMatch);
            Assert.False(tmrGrdDec.Probe("cg.grd", s, Default.Limits).IsMatch);
        }
    }

    [Fact]
    public async Task SviuGbp_Methods1_2_3_RoundTrip()
    {
        // Method 1: 2x1 24bpp
        byte[] b1Bits = [0, 0, 0];
        byte[] b1Data = [30, 30, 20, 30, 10, 30]; // delta: px0=(10,20,30), px1=(40,50,60)
        byte[] gbp1 = BuildGbp(1, 2, 1, 24, [1, 1, 1], b1Bits, [2, 2, 2], b1Data);
        var img1 = await DecodeImageAsync("image.sviu.gbp", "m1.gbp", gbp1);
        Assert.Equal([10, 20, 30, 255, 40, 50, 60, 255], img1.Pixels);

        // Method 2: 2x1 32bpp
        byte[] b2Bits = [0, 0, 0, 0];
        byte[] b2Data = [30, 30, 20, 30, 10, 30, 128, 200];
        byte[] gbp2 = BuildGbp(2, 2, 1, 32, [1, 1, 1, 1], b2Bits, [2, 2, 2, 2], b2Data);
        var img2 = await DecodeImageAsync("image.sviu.gbp", "m2.gbp", gbp2);
        Assert.Equal([10, 20, 30, 128, 40, 50, 60, 200], img2.Pixels);

        // Method 3: 2x2 24bpp constant blocks (B=30, G=20, R=10)
        byte[] MakeM3Bits(byte val)
        {
            byte[] buf = new byte[14];
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), 1); // blockBitsLen
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 1); // blockDataLen
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), 0); // chunkCount
            buf[12] = 0x80; // constant 8x8 block
            buf[13] = val;
            return buf;
        }
        byte[] m3Bits = [.. MakeM3Bits(30), .. MakeM3Bits(20), .. MakeM3Bits(10)];
        byte[] gbp3 = BuildGbp(3, 2, 2, 24, [14, 14, 14], m3Bits, [0, 0, 0], []);
        var img3 = await DecodeImageAsync("image.sviu.gbp", "m3.gbp", gbp3);
        Assert.Equal(2, img3.Width);
        Assert.Equal(2, img3.Height);
        Assert.Equal([10, 20, 30, 255], img3.Pixels[..4]);
        Assert.Equal([10, 20, 30, 255], img3.Pixels[12..16]);
    }

    private static byte[] BuildGbp(int method, int w, int h, int bpp, int[] bitLens, byte[] bitPayload, int[] dataLens, byte[] dataPayload)
    {
        int ch = bpp / 8;
        int headerSize = 0x14;
        int dataOffset = headerSize + 4 * ch + bitPayload.Length;
        byte[] buf = new byte[dataOffset + 4 * ch + dataPayload.Length + 0x13];
        "GYBP"u8.CopyTo(buf);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), dataOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x0C, 2), (ushort)method);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x0E, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x10, 2), (ushort)h);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x12, 2), (ushort)bpp);
        for (int i = 0; i < ch; i++)
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(headerSize + i * 4, 4), bitLens[i]);
        bitPayload.CopyTo(buf, headerSize + 4 * ch);
        for (int i = 0; i < ch; i++)
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(dataOffset + i * 4, 4), dataLens[i]);
        dataPayload.CopyTo(buf, dataOffset + 4 * ch);
        // Trailing 19-byte key stays zero so header decrypt is identity.
        return buf;
    }

    [Fact]
    public async Task TmrHiroGrd_PackTypes1_A1_A2_RoundTrip()
    {
        // PackType 1 (RLE, 1x1 32bpp RGBA=(10,20,30,200))
        byte[] grd1 = BuildTmrGrd(1, 32, [1, 200], [1, 10], [1, 20], [1, 30]);
        var img1 = await DecodeImageAsync("image.tmrhiro.grd", "a.grd", grd1);
        Assert.Equal([10, 20, 30, 200], img1.Pixels);

        // PackType 0xA1 (Huffman + RLE, 1x1 24bpp RGB=(10,20,30))
        byte[] grdA1 = BuildTmrGrd(0xA1, 24, [],
            EncodeTmrHuffman([1, 10]), EncodeTmrHuffman([1, 20]), EncodeTmrHuffman([1, 30]));
        var imgA1 = await DecodeImageAsync("image.tmrhiro.grd", "b.grd", grdA1);
        Assert.Equal([10, 20, 30, 255], imgA1.Pixels);

        // PackType 0xA2 (Huffman + LZ77, 1x1 24bpp RGB=(10,20,30))
        byte[] MakeLz(byte v) => [0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0, 0, 0, v];
        byte[] grdA2 = BuildTmrGrd(0xA2, 24, [],
            EncodeTmrHuffman(MakeLz(10)), EncodeTmrHuffman(MakeLz(20)), EncodeTmrHuffman(MakeLz(30)));
        var imgA2 = await DecodeImageAsync("image.tmrhiro.grd", "c.grd", grdA2);
        Assert.Equal([10, 20, 30, 255], imgA2.Pixels);

        using var s = new MemoryBinarySource(grd1);
        Assert.False(GetImage("image.studiojikkenshitsu.grd").Probe("a.grd", s, Default.Limits).IsMatch);
    }

    private static byte[] BuildTmrGrd(int packType, int bpp, byte[] a, byte[] r, byte[] g, byte[] b)
    {
        byte[] buf = new byte[0x20 + a.Length + r.Length + g.Length + b.Length];
        buf[0] = 1;
        buf[1] = (byte)packType;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), 640);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), 480);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), (ushort)bpp);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), 0); // left
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10, 2), 1); // right
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), 0); // top
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), 1); // bottom
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x10, 4), a.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x14, 4), r.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x18, 4), g.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x1C, 4), b.Length);
        int pos = 0x20;
        a.CopyTo(buf, pos); pos += a.Length;
        r.CopyTo(buf, pos); pos += r.Length;
        g.CopyTo(buf, pos); pos += g.Length;
        b.CopyTo(buf, pos);
        return buf;
    }

    private static byte[] EncodeTmrHuffman(byte[] data)
    {
        uint[] freqs = new uint[256];
        foreach (byte b in data) freqs[b]++;
        var nodes = new (uint Freq, int Left, int Right)[0x200];
        var tree = new List<int>(0x100);
        for (int i = 0; i < 0x100; i++)
        {
            nodes[i] = (freqs[i], -1, -1);
            int idx = 0;
            while (idx < tree.Count && nodes[tree[idx]].Freq <= freqs[i]) idx++;
            tree.Insert(idx, i);
        }
        int last = 0x100;
        while (tree.Count > 1)
        {
            int l = tree[0]; tree.RemoveAt(0);
            int r = tree[0]; tree.RemoveAt(0);
            nodes[last] = (nodes[l].Freq + nodes[r].Freq, l, r);
            int idx = 0;
            while (idx < tree.Count && nodes[tree[idx]].Freq <= nodes[last].Freq) idx++;
            tree.Insert(idx, last++);
        }
        var codes = new List<int>[256];
        void Walk(int node, List<int> path)
        {
            if (node <= 0xFF) { codes[node] = [.. path]; return; }
            path.Add(0); Walk(nodes[node].Left, path); path.RemoveAt(path.Count - 1);
            path.Add(1); Walk(nodes[node].Right, path); path.RemoveAt(path.Count - 1);
        }
        Walk(0x1FE, []);

        var bits = new List<int>();
        foreach (byte b in data) bits.AddRange(codes[b]);
        byte[] packed = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i] != 0) packed[i >> 3] |= (byte)(1 << (i & 7));

        byte[] buf = new byte[8 + 1024 + packed.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), packed.Length);
        for (int i = 0; i < 256; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8 + i * 4, 4), freqs[i]);
        packed.CopyTo(buf, 8 + 1024);
        return buf;
    }
}
