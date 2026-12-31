using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch3Tests
{
    private static byte[] Make1x1Bmp24(byte r, byte g, byte b)
    {
        byte[] bmp = new byte[58];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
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

    private static async Task<DecodedImage> DecodeSingleImageAsync(
        string formatId, string name, byte[] data, OperationContext? ctx = null)
    {
        var dec = Track3Images[formatId];
        var context = ctx ?? DefaultCtx;
        using var src = new MemoryBinarySource(data);
        Assert.True(dec.Probe(name, src, context.Limits).IsMatch, $"{formatId} failed to probe {name}");
        Assert.False(dec.Probe(name, src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
        Assert.False(dec.Probe(name, src, new ResourceLimits { MaxImageDimension = 1 }).IsMatch && data.Length > 0 && name.Contains("2x2"));
        var res = await dec.DecodeAsync(name, src, context);
        Assert.True(res.IsSuccess, $"{formatId} decode failed: {res.Error?.Code} {res.Error?.Message}");
        Assert.Single(res.Value.Images);
        return res.Value.Images[0];
    }

    private static async Task<DecodedAudio> DecodeAudioAsync(
        string formatId, string name, byte[] data, OperationContext? ctx = null)
    {
        var dec = Track3Audio[formatId];
        var context = ctx ?? DefaultCtx;
        using var src = new MemoryBinarySource(data);
        Assert.True(dec.Probe(name, src, context.Limits).IsMatch, $"{formatId} failed to probe {name}");
        Assert.False(dec.Probe(name, src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
        var res = await dec.DecodeAsync(name, src, context);
        Assert.True(res.IsSuccess, $"{formatId} decode failed: {res.Error?.Code} {res.Error?.Message}");
        return res.Value;
    }

    [Fact]
    public async Task TailImagesRoundTrip()
    {
        // CFP (REB , 2x1: left=(0x12,0x34,0x56), right=(0x78,0x9A,0xBC))
        byte[] cfp = new byte[0x1C + 6];
        "REB "u8.CopyTo(cfp);
        BinaryPrimitives.WriteUInt32LittleEndian(cfp.AsSpan(0x14, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(cfp.AsSpan(0x18, 4), 1);
        // src1=B hi, src2=B lo, src3=G hi, src4=G lo, src5=R hi, src6=R lo
        cfp[0x1C + 0] = 0x75; cfp[0x1C + 1] = 0x86; // B: p0=0x56, p1=0x78
        cfp[0x1C + 2] = 0x93; cfp[0x1C + 3] = 0xA4; // G: p0=0x34, p1=0x9A
        cfp[0x1C + 4] = 0x71; cfp[0x1C + 5] = 0x82; // R: p0=0x12, p1=0x78
        var img1 = await DecodeSingleImageAsync("image.tail.cfp", "a.cfp", cfp);
        Assert.Equal([0x12, 0x34, 0x56, 0xFF, 0x78, 0x9A, 0x78, 0xFF], img1.Pixels);

        // CFP2 (REB2, 1x1)
        byte[] cfp2 = [.. "REB2"u8, .. new byte[12], 0x36, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0x30, 0x20, 0x10, 0x80];
        var img2 = await DecodeSingleImageAsync("image.tail.cfp2", "b.cfp", cfp2);
        Assert.Equal([0x10, 0x20, 0x30, 0x80], img2.Pixels);
    }

    [Fact]
    public async Task TopCatSpdImageRoundTrip()
    {
        byte[] MakeSpdHeader(string sig, uint method, uint bpp, uint w, uint h, uint unpacked)
        {
            byte[] hdr = new byte[0x14];
            Encoding.ASCII.GetBytes(sig).CopyTo(hdr, 0);
            uint dw1 = unchecked(((bpp << 16) | method) + ((unpacked << 4) & 0xFFFFu));
            uint dw2 = unchecked(w + ((unpacked << 2) & 0x137Fu));
            uint dw3 = unchecked(h + ((unpacked >> 2) & 0xF731u));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), dw1);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), dw2);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), dw3);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(16, 4), unpacked);
            return hdr;
        }

        // 1. LZ 24bpp (1x1 BGR=(10,20,30) => RGBA=(30,20,10,255))
        byte[] spdLz = [.. MakeSpdHeader("SPDC", 1, 24, 1, 1, 3), 0x07, 10, 20, 30];
        Assert.Equal([30, 20, 10, 255], (await DecodeSingleImageAsync("image.topcat.spd", "lz.spd", spdLz)).Pixels);

        // 2. SPDC differential 24bpp (2x1: pixel0=(10,20,30), pixel1=literal 3-bit prefix 111 + R=60,G=50,B=40)
        uint litBits = (0b111u << 24) | (60u << 16) | (50u << 8) | 40u; // 27 MSB-first bits, padded with 5 zero bits
        byte[] spdC = [.. MakeSpdHeader("SPDC", 0x101, 24, 2, 1, 6), 10, 20, 30,
            (byte)(litBits >> 19), (byte)(litBits >> 11), (byte)(litBits >> 3), (byte)(litBits << 5)];
        var imgC = await DecodeSingleImageAsync("image.topcat.spd", "c.spd", spdC);
        Assert.Equal([30, 20, 10, 255, 60, 50, 40, 255], imgC.Pixels);

        // 3. JPEG mode 0x103
        using var bmp = new SKBitmap(new SKImageInfo(2, 2, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bmp.Erase(new SKColor(200, 100, 50));
        using var jpegData = bmp.Encode(SKEncodedImageFormat.Jpeg, 95);
        byte[] jpeg = jpegData.ToArray();
        for (int i = 0; i < 0x3C; i += 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(jpeg.AsSpan(i, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(jpeg.AsSpan(i, 4), unchecked(v - 0xA8961EF1u));
        }
        byte[] spdJpg = [.. MakeSpdHeader("SPDC", 0x103, 24, 2, 2, (uint)jpeg.Length), 0, 0, 0, 0, .. jpeg];
        var imgJ = await DecodeSingleImageAsync("image.topcat.spd", "j_2x2.spd", spdJpg);
        Assert.Equal(2, imgJ.Width);
        Assert.Equal(2, imgJ.Height);
    }

    [Fact]
    public async Task ActgsPb6AndHexenhausImgdRoundTrip()
    {
        // PB6 8bpp, 24bpp (R,G,B), 32bpp (A,R,G,B)
        byte[] pb8 = new byte[54 + 0x400 + 2];
        "PB6"u8.CopyTo(pb8);
        BinaryPrimitives.WriteUInt16LittleEndian(pb8.AsSpan(18, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(pb8.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pb8.AsSpan(28, 2), 8);
        // Palette entry 1 = BGR(5,10,15); entry 0 = (0,0,0) => transparent
        pb8[54 + 4] = 5; pb8[54 + 5] = 10; pb8[54 + 6] = 15;
        pb8[54 + 0x400] = 0; pb8[54 + 0x401] = 1;
        Assert.Equal([0, 0, 0, 0, 15, 10, 5, 255], (await DecodeSingleImageAsync("image.actgs.pb6", "p8.pb6", pb8)).Pixels);

        byte[] pb24 = new byte[54 + 4];
        "PB6"u8.CopyTo(pb24);
        BinaryPrimitives.WriteUInt16LittleEndian(pb24.AsSpan(18, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(pb24.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pb24.AsSpan(28, 2), 24);
        pb24[54] = 0x82; pb24[55] = 100; pb24[56] = 150; pb24[57] = 200; // fill 2 RGB pixels
        Assert.Equal([100, 150, 200, 255, 100, 150, 200, 255], (await DecodeSingleImageAsync("image.actgs.pb6", "p24.pb6", pb24)).Pixels);

        byte[] pb32 = new byte[54 + 5];
        "PB6"u8.CopyTo(pb32);
        BinaryPrimitives.WriteUInt16LittleEndian(pb32.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pb32.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pb32.AsSpan(28, 2), 32);
        pb32[54] = 0x01; pb32[55] = 0x77; pb32[56] = 11; pb32[57] = 22; pb32[58] = 33; // A,R,G,B
        Assert.Equal([11, 22, 33, 0x77], (await DecodeSingleImageAsync("image.actgs.pb6", "p32.pb6", pb32)).Pixels);

        // Hexenhaus IMGD with CNTR footer
        byte[] cntr = [.. "CNTR"u8, .. BitConverter.GetBytes(12), .. BitConverter.GetBytes(-5), 0, 0];
        byte[] imgd = [.. "IMGD"u8, .. BitConverter.GetBytes(SamplePng.Length + cntr.Length), 0, 0, 0, 0, 0, 0, 0, 0, .. SamplePng, .. cntr];
        var hImg = await DecodeSingleImageAsync("image.hexenhaus.imgd", "s_2x2.imgd", imgd);
        Assert.Equal(2, hImg.Width);
        Assert.Equal(12, hImg.OffsetX);
        Assert.Equal(-5, hImg.OffsetY);
    }

    [Fact]
    public async Task MarblePrsAndYpImagesRoundTrip()
    {
        // PRS (YB, 24bpp, 1x1 literal BGR=(10,20,30))
        byte[] prs = [.. "YB"u8, 0, 3, .. BitConverter.GetBytes(4), 0, 0, 0, 0, 1, 0, 1, 0, 0x00, 10, 20, 30];
        Assert.Equal([30, 20, 10, 255], (await DecodeSingleImageAsync("image.marble.prs", "a.prs", prs)).Pixels);

        // YP (1x1 BMP wrapped in MSB-first literal-only stream)
        byte[] bmp = Make1x1Bmp24(210, 120, 30);
        using var ypMs = new MemoryStream();
        for (int i = 0; i < bmp.Length; i += 8)
        {
            ypMs.WriteByte(0); // all 8 literals
            int take = Math.Min(8, bmp.Length - i);
            ypMs.Write(bmp, i, take);
        }
        byte[] ypBody = ypMs.ToArray();
        byte[] yp = [(byte)'Y', (byte)'P', (byte)bmp.Length, (byte)(bmp.Length >> 8), (byte)(bmp.Length >> 16),
            (byte)ypBody.Length, (byte)(ypBody.Length >> 8), (byte)(ypBody.Length >> 16), .. ypBody];
        var ypImg = await DecodeSingleImageAsync("image.marble.yp", "b.yp", yp);
        Assert.Equal([210, 120, 30, 255], ypImg.Pixels);
    }

    [Fact]
    public async Task VnMakerPngAbelImagesAndAoiAgfRoundTrip()
    {
        // 1. VnMaker PNG
        byte[] vnKey = [0x0A, 0x2B, 0x36, 0x6F, 0x0B];
        byte[] encPng = SamplePng.Select((b, i) => (byte)(b ^ vnKey[i % vnKey.Length])).ToArray();
        var vnImg = await DecodeSingleImageAsync("image.vnmaker.png", "v_2x2.png", encPng);
        Assert.Equal(2, vnImg.Width);
        Assert.Equal([255, 0, 0, 255], vnImg.Pixels[..4]);

        // 2. Abel CBF v0/v1/v2/v3 + optional .alp companion
        byte[] cbf0 = [.. "CBF0"u8, .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(24), .. BitConverter.GetBytes(1), 0, 0, 0, 0, 30, 20, 10];
        byte[] alp = [.. "ALP1"u8, 0, 0, 0, 0, .. BitConverter.GetBytes(1), 0, 0, 0, 0, 0x80, 1];
        var alpRes = new MapCompanionResolver(new(StringComparer.OrdinalIgnoreCase) { ["a.alp"] = alp });
        Assert.Equal([10, 20, 30, 0x80], (await DecodeSingleImageAsync("image.abel.cbf", "a.cbf", cbf0, new OperationContext { CompanionResolver = alpRes })).Pixels);

        byte[] cbf2 = [.. "CBF2"u8, .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(24), .. BitConverter.GetBytes(1), 0, 0, 0, 0, 30, 20, 10, 1];
        Assert.Equal([10, 20, 30, 255], (await DecodeSingleImageAsync("image.abel.cbf", "b.cbf", cbf2)).Pixels);

        byte[] cbf3Lz = LzssLiteralsOnly([30, 20, 10, 1]);
        byte[] cbf3 = [.. "CBF3"u8, .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(24), .. BitConverter.GetBytes(1), 0, 0, 0, 0, 0, 0, 0, 0, .. cbf3Lz];
        Assert.Equal([10, 20, 30, 255], (await DecodeSingleImageAsync("image.abel.cbf", "c.cbf", cbf3)).Pixels);

        // 3. Abel GPS (v0 raw + GP2 LZSS)
        byte[] bmp = Make1x1Bmp24(99, 88, 77);
        byte[] gps0 = new byte[0x29 + bmp.Length];
        "GPS\0"u8.CopyTo(gps0);
        gps0[0x10] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(gps0.AsSpan(0x11, 4), bmp.Length);
        bmp.CopyTo(gps0, 0x29);
        Assert.Equal([99, 88, 77, 255], (await DecodeSingleImageAsync("image.abel.gps", "a.gps", gps0)).Pixels);

        byte[] bmpLz = LzssLiteralsOnly(bmp);
        byte[] gp2 = new byte[0x29 + bmpLz.Length];
        "GP2\0"u8.CopyTo(gp2);
        gp2[0x10] = 2;
        BinaryPrimitives.WriteInt32LittleEndian(gp2.AsSpan(0x11, 4), -1 - bmp.Length);
        bmpLz.CopyTo(gp2, 0x29);
        Assert.Equal([99, 88, 77, 255], (await DecodeSingleImageAsync("image.abel.gps", "b.gp2", gp2)).Pixels);

        // 4. Aoi AGF v1 & v2 differential base blend
        byte[] baseAgf = new byte[0x80 + 12];
        "AGF\0"u8.CopyTo(baseAgf);
        BinaryPrimitives.WriteInt32LittleEndian(baseAgf.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(baseAgf.AsSpan(0x0C, 4), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(baseAgf.AsSpan(0x1C, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(baseAgf.AsSpan(0x20, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(baseAgf.AsSpan(0x80, 4), (2u << 8) | 1u); // op1: 2 pixels
        baseAgf[0x84] = 1; baseAgf[0x85] = 2; baseAgf[0x86] = 3; baseAgf[0x87] = 255; // BGRA
        baseAgf[0x88] = 4; baseAgf[0x89] = 5; baseAgf[0x8A] = 6; baseAgf[0x8B] = 255;
        Assert.Equal([3, 2, 1, 255, 6, 5, 4, 255], (await DecodeSingleImageAsync("image.aoi.agf", "base.agf", baseAgf)).Pixels);

        byte[] baseNameUtf16 = Encoding.Unicode.GetBytes("base.agf\0");
        byte[] overAgf = new byte[0x80 + 12 + baseNameUtf16.Length];
        "AGF\0"u8.CopyTo(overAgf);
        BinaryPrimitives.WriteInt32LittleEndian(overAgf.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(overAgf.AsSpan(0x10, 4), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(overAgf.AsSpan(0x1C, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(overAgf.AsSpan(0x20, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(overAgf.AsSpan(0x54, 4), 0x10);
        BinaryPrimitives.WriteUInt32LittleEndian(overAgf.AsSpan(0x6C, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(overAgf.AsSpan(0x80, 4), (2u << 8) | 1u);
        // Pixel 0 transparent zero -> takes base; Pixel 1 explicit
        overAgf[0x88] = 9; overAgf[0x89] = 8; overAgf[0x8A] = 7; overAgf[0x8B] = 200;
        baseNameUtf16.CopyTo(overAgf, 0x8C);
        var agfRes = new MapCompanionResolver(new(StringComparer.OrdinalIgnoreCase) { ["base.agf"] = baseAgf });
        Assert.Equal([3, 2, 1, 255, 7, 8, 9, 200], (await DecodeSingleImageAsync("image.aoi.agf", "over.agf", overAgf, new OperationContext { CompanionResolver = agfRes })).Pixels);
    }

    [Fact]
    public async Task Track3AudioDecodersRoundTrip()
    {
        // 1. Anchor FCD plaintext + encrypted Mk2Blowfish
        byte[] ogg = [.. "OggS\0\x02"u8, .. new byte[20], 1, 4, .. "vorb"u8];
        byte[] fcdPlain = [.. "FCD\0"u8, 0, 2, 0, 0, 0, 0, 0, 0x0C, .. ogg];
        var a1 = await DecodeAudioAsync("audio.anchor.fcd", "p.fcd", fcdPlain);
        Assert.Equal("ogg", a1.ContainerFormat);
        Assert.Equal(ogg, a1.Data);

        byte[] epkCtx = Wave6Schemes.GetBytesProperty("FPD", "EpkContext")!;
        byte[] md5Add = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        byte[] salt = Enumerable.Range(0, 12).Select(i => (byte)(i + 0x20)).ToArray();
        byte[] fcdKey = MD5.HashData([.. salt, .. md5Add]);
        byte[] encOgg = (byte[])ogg.Clone();
        new Mk2BlowfishCipher(fcdKey, epkCtx).EncryptInPlace(encOgg);
        byte[] fcdEnc = [.. "FCD\0"u8, 0, 2, 0, 1, 0, 0, 0, 0x1C, 0, 0, 0, 2, .. salt, .. encOgg];
        var a1Enc = await DecodeAudioAsync("audio.anchor.fcd", "e.fcd", fcdEnc,
            WithKeys(("fcd_md5_addition", Convert.ToHexString(md5Add))));
        Assert.Equal(ogg, a1Enc.Data);

        using (var src = new MemoryBinarySource(fcdEnc))
        {
            var missing = await Track3Audio["audio.anchor.fcd"].DecodeAsync("e.fcd", src, DefaultCtx);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, missing.Error!.Code);
        }

        // 2. Marble WADY (mode 1 mono + mode 2 mono)
        byte[] wady1 = new byte[0x30 + 2];
        "WADY"u8.CopyTo(wady1);
        wady1[5] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(wady1.AsSpan(0x0C, 4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wady1.AsSpan(0x22, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wady1.AsSpan(0x24, 4), 22050);
        wady1[0x30] = 0x80; wady1[0x31] = 0x01;
        var w1 = await DecodeAudioAsync("audio.marble.wady", "a.way", wady1);
        Assert.Equal("wav", w1.ContainerFormat);
        Assert.Equal(22050, w1.SampleRate);
        Assert.Equal(44 + 4, w1.Data.Length);

        byte[] wady2 = new byte[0x30 + 11];
        "WADY"u8.CopyTo(wady2);
        BinaryPrimitives.WriteInt32LittleEndian(wady2.AsSpan(0x0C, 4), 99); // triggers mode 2
        BinaryPrimitives.WriteUInt16LittleEndian(wady2.AsSpan(0x22, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wady2.AsSpan(0x24, 4), 44100);
        BinaryPrimitives.WriteInt32LittleEndian(wady2.AsSpan(0x34, 4), 1); // count = 1
        BinaryPrimitives.WriteInt16LittleEndian(wady2.AsSpan(0x38, 2), 100); // initial sample
        wady2[0x3A] = (1 << 1) | 1; // delta idx 1
        var w2 = await DecodeAudioAsync("audio.marble.wady", "b.way", wady2);
        Assert.Equal("wav", w2.ContainerFormat);
        Assert.Equal(44 + 4, w2.Data.Length);

        // 3. VnMaker MP3 & OGG
        byte[] vnKey = [0x0A, 0x2B, 0x36, 0x6F, 0x0B];
        byte[] mp3Plain = [.. "ID3\x03\x00\x00\x00\x00\x00\x00"u8, 0xFF, 0xFB, 0x90, 0x00, 1, 2, 3, 4];
        byte[] mp3Enc = mp3Plain.Select((b, i) => (byte)(b ^ vnKey[i % vnKey.Length])).ToArray();
        var am = await DecodeAudioAsync("audio.vnmaker.mp3", "t.mp3", mp3Enc);
        Assert.Equal("mp3", am.ContainerFormat);
        Assert.Equal(mp3Plain, am.Data);

        byte[] oggEnc = ogg.Select((b, i) => (byte)(b ^ vnKey[i % vnKey.Length])).ToArray();
        var ao = await DecodeAudioAsync("audio.vnmaker.ogg", "t.ogg", oggEnc);
        Assert.Equal("ogg", ao.ContainerFormat);
        Assert.Equal(ogg, ao.Data);
    }
}
