using System.Buffers.Binary;
using GalForge.Engines.Classic;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch5Tests
{
    private static byte[] Make1x1Bmp(byte r, byte g, byte b)
    {
        byte[] bmp = new byte[58];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), 4);
        bmp[54] = b; bmp[55] = g; bmp[56] = r;
        return bmp;
    }

    private static async Task<DecodedImage> AssertImageAsync(string id, string name, byte[] data, int w, int h)
    {
        var fmt = Assert.IsAssignableFrom<IImageDecoder>(Batch5Formats[id]);
        using var src = new MemoryBinarySource(data);
        Assert.True(fmt.Probe(name, src, Default.Limits).IsMatch, $"Probe failed for {id}");
        var res = await fmt.DecodeAsync(name, src, Default);
        Assert.True(res.IsSuccess, $"{id} DecodeAsync failed: {res.Error?.Code} {res.Error?.Message}");
        var frame = res.Value.Images[0];
        Assert.Equal(w, frame.Width);
        Assert.Equal(h, frame.Height);
        Assert.Equal(w * h * 4, frame.Pixels.Length);

        using var trunc = new MemoryBinarySource(data[..Math.Max(1, Math.Min(3, data.Length - 1))]);
        Assert.False(fmt.Probe(name, trunc, Default.Limits).IsMatch, $"{id} matched truncated input");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await fmt.DecodeAsync(name, src, new OperationContext { CancellationToken = new CancellationToken(true) }));
        return frame;
    }

    private static async Task<DecodedAudio> AssertAudioAsync(string id, string name, byte[] data, string expectedFormat)
    {
        var fmt = Assert.IsAssignableFrom<IAudioDecoder>(Batch5Formats[id]);
        using var src = new MemoryBinarySource(data);
        Assert.True(fmt.Probe(name, src, Default.Limits).IsMatch, $"Probe failed for {id}");
        var res = await fmt.DecodeAsync(name, src, Default);
        Assert.True(res.IsSuccess, $"{id} DecodeAsync failed: {res.Error?.Code} {res.Error?.Message}");
        Assert.Equal(expectedFormat, res.Value.ContainerFormat);
        Assert.NotEmpty(res.Value.Data);

        using var trunc = new MemoryBinarySource(data[..Math.Max(1, Math.Min(3, data.Length - 1))]);
        Assert.False(fmt.Probe(name, trunc, Default.Limits).IsMatch, $"{id} matched truncated input");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await fmt.DecodeAsync(name, src, new OperationContext { CancellationToken = new CancellationToken(true) }));
        return res.Value;
    }

    private static byte[] BuildVitaminSbi(int w, int h, int bpp, byte[] pixelBytes, bool packed = false)
    {
        byte[] sbi = new byte[0x20 + pixelBytes.Length];
        "SBI\n"u8.CopyTo(sbi);
        sbi[4] = 1; sbi[5] = 0; sbi[6] = (byte)bpp;
        BinaryPrimitives.WriteUInt16LittleEndian(sbi.AsSpan(7), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(sbi.AsSpan(9), (ushort)h);
        BinaryPrimitives.WriteInt32LittleEndian(sbi.AsSpan(0x0B), sbi.Length);
        sbi[0x0F] = 1;
        sbi[0x10] = packed ? (byte)1 : (byte)0;
        pixelBytes.CopyTo(sbi, 0x20);
        return sbi;
    }

    [Fact]
    public async Task AllBatch5ImagesRoundTrip()
    {
        // 1. Vitamin SBI (raw 24bpp 2x1 bottom-up -> stride 8)
        byte[] sbiPx = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x00, 0x00]; // BGR
        byte[] sbi = BuildVitaminSbi(2, 1, 24, sbiPx);
        var sbiImg = await AssertImageAsync("image.vitamin.sbi", "a.cmp", sbi, 2, 1);
        Assert.Equal([0x33, 0x22, 0x11, 0xFF, 0x66, 0x55, 0x44, 0xFF], sbiImg.Pixels);

        // 2. Vitamin MFC (alpha RLE + embedded SBI)
        byte[] alphaRle = [1, 0xA5]; // 1 literal byte: pixel0 alpha=5*0x11=0x55, pixel1 alpha=0xA*0x11=0xAA
        int alphaSize = 0x18 + alphaRle.Length;
        byte[] mfc = new byte[alphaSize + sbi.Length];
        "MFC\n"u8.CopyTo(mfc);
        mfc[4] = 1; mfc[5] = 0; mfc[6] = 1; mfc[7] = 4;
        BinaryPrimitives.WriteInt32LittleEndian(mfc.AsSpan(12), alphaSize);
        alphaRle.CopyTo(mfc, 0x18);
        sbi.CopyTo(mfc, alphaSize);
        var mfcImg = await AssertImageAsync("image.vitamin.mfc", "a.mfc", mfc, 2, 1);
        Assert.Equal(0x55, mfcImg.Pixels[3]);
        Assert.Equal(0xAA, mfcImg.Pixels[7]);

        // 3. C4 GD (GD2 'b' uncompressed 640x480)
        {
            int compOff = 4 + 3 * 64 * 47;
            byte[] gd = new byte[compOff + 2 + 640 * 480 * 3];
            "GD2\x1A"u8.CopyTo(gd);
            gd[compOff] = (byte)'b';
            // Bottom-left pixel (last row in flipped image) is at offset 0 of raw data
            gd[compOff + 2] = 0x10; gd[compOff + 3] = 0x20; gd[compOff + 4] = 0x30;
            var img = await AssertImageAsync("image.c4.gd", "a.gd", gd, 640, 480);
            int bottomLeft = (479 * 640) * 4;
            Assert.Equal([0x30, 0x20, 0x10, 0xFF], img.Pixels[bottomLeft..(bottomLeft + 4)]);
        }

        // 4. C4 XexGD ('l' 640x480)
        {
            // All-zeros LZSS stream matching 640*480*3 bytes: repeat 18 bytes from ring[0] repeatedly
            using var ms = new MemoryStream();
            ms.Write([(byte)'l', 0x1A]);
            // Emit 256 zero bytes via 1-bit literal? Better: match 18 bytes per token (1+16+4=21 bits), or short test via literal/match
            int total = 640 * 480 * 3;
            int outBytes = 0;
            byte bitBuf = 0; int bits = 0;
            void WriteBit(int b)
            {
                bitBuf = (byte)((bitBuf << 1) | (b & 1));
                bits++;
                if (bits == 8) { ms.WriteByte(bitBuf); bitBuf = 0; bits = 0; }
            }
            void WriteBits(int v, int n) { for (int i = n - 1; i >= 0; i--) WriteBit((v >> i) & 1); }
            while (outBytes < total) { WriteBit(0); WriteBits(0, 16); WriteBits(15, 4); outBytes += 18; }
            if (bits > 0) ms.WriteByte((byte)(bitBuf << (8 - bits)));
            await AssertImageAsync("image.c4.xexgd", "x.gd", ms.ToArray(), 640, 480);
        }

        // 5. ScenePlayer PMP (XOR 0x21 + zlib BMP)
        {
            byte[] bmp = Make1x1Bmp(0xAA, 0x55, 0x11);
            byte[] pmp = CompressZlib(bmp).Select(b => (byte)(b ^ 0x21)).ToArray();
            var img = await AssertImageAsync("image.sceneplayer.pmp", "a.pmp", pmp, 1, 1);
            Assert.Equal([0xAA, 0x55, 0x11, 0xFF], img.Pixels);
        }

        // 6. Tactics TGF (literal chunk wrapping BMP)
        {
            byte[] bmp = Make1x1Bmp(0x12, 0x34, 0x56);
            byte[] tgf = new byte[8 + 2 + bmp.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(tgf.AsSpan(0), (uint)bmp.Length);
            BinaryPrimitives.WriteInt32LittleEndian(tgf.AsSpan(4), 58);
            tgf[8] = 1; tgf[9] = 1; // 1 chunk of 58 bytes
            bmp.CopyTo(tgf, 10);
            var img = await AssertImageAsync("image.tactics.tgf", "a.tgf", tgf, 1, 1);
            Assert.Equal([0x12, 0x34, 0x56, 0xFF], img.Pixels);
        }

        // 7. Ucom GPC (24bpp 2x1, literal RLE + 2-byte stride pad)
        {
            byte[] gpc = new byte[0x2A + 1 + 6 + 2];
            gpc[0] = (byte)'G'; gpc[1] = (byte)'P';
            BinaryPrimitives.WriteInt32LittleEndian(gpc.AsSpan(2), 0x28);
            BinaryPrimitives.WriteUInt32LittleEndian(gpc.AsSpan(6), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(gpc.AsSpan(0x0A), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(gpc.AsSpan(0x0E), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(gpc.AsSpan(0x10), 24);
            gpc[0x2A] = (1 << 1) | 0; // literal 2 pixels
            byte[] bgr = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06];
            bgr.CopyTo(gpc, 0x2B);
            var img = await AssertImageAsync("image.ucom.gpc", "a.gpc", gpc, 2, 1);
            Assert.Equal([0x03, 0x02, 0x01, 0xFF, 0x06, 0x05, 0x04, 0xFF], img.Pixels);
        }

        // 8. AdvSys GR2 (24bpp 2x1, stride 8)
        byte[] gr2 = new byte[0x10 + 8];
        "GR2_"u8.CopyTo(gr2);
        BinaryPrimitives.WriteUInt16LittleEndian(gr2.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(gr2.AsSpan(6), 1);
        BinaryPrimitives.WriteInt16LittleEndian(gr2.AsSpan(12), 3);
        gr2[0x10] = 0x10; gr2[0x11] = 0x20; gr2[0x12] = 0x30;
        gr2[0x13] = 0x40; gr2[0x14] = 0x50; gr2[0x15] = 0x60;
        var gr2Img = await AssertImageAsync("image.advsys.gr2", "a.gr2", gr2, 2, 1);
        Assert.Equal([0x30, 0x20, 0x10, 0xFF, 0x60, 0x50, 0x40, 0xFF], gr2Img.Pixels);

        // 9. AdvSys Pola (*Pola*   new version with 16-bit flag word 0xFFFF => all literals)
        {
            using var ms = new MemoryStream();
            ms.Write("*Pola*  "u8);
            Span<byte> sz = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(sz, gr2.Length);
            ms.Write(sz);
            ms.Write(new byte[8]); // pad to 20
            int p = 0;
            bool firstWord = true;
            while (p < gr2.Length)
            {
                ms.Write([0xFF, 0xFF]);
                int take = Math.Min(firstWord ? 15 : 16, gr2.Length - p);
                ms.Write(gr2, p, take);
                p += take;
                firstWord = false;
            }
            var polaImg = await AssertImageAsync("image.advsys.pola", "p.gr2", ms.ToArray(), 2, 1);
            Assert.Equal([0x30, 0x20, 0x10, 0xFF, 0x60, 0x50, 0x40, 0xFF], polaImg.Pixels);
        }

        // 10. AdvSys GWD (8bpp 2x1: len=0, count=2 -> 2 zeros)
        {
            // Bits: 3 bits len=0 (000), unary count=2 -> 1 (stops at n=1) + 1 bit extra=1 => 0b000_1_1_000 = 0x18
            byte[] stream = [0x18];
            byte[] gwd = new byte[12 + stream.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(gwd.AsSpan(0), (uint)(8 + stream.Length));
            "GWD"u8.CopyTo(gwd.AsSpan(4));
            BinaryPrimitives.WriteUInt16BigEndian(gwd.AsSpan(7), 2);
            BinaryPrimitives.WriteUInt16BigEndian(gwd.AsSpan(9), 1);
            gwd[11] = 8;
            stream.CopyTo(gwd, 12);
            var gwdImg = await AssertImageAsync("image.advsys.gwd", "a.gwd", gwd, 2, 1);
            Assert.Equal([0, 0, 0, 255, 0, 0, 0, 255], gwdImg.Pixels);
        }

        // 11. Antique GPD (24bpp 2x1 raw packedSize=-1)
        {
            byte[] gpd = new byte[0x18 + 4 + 6];
            "GPD "u8.CopyTo(gpd);
            BinaryPrimitives.WriteUInt32LittleEndian(gpd.AsSpan(8), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(gpd.AsSpan(0x0C), 1);
            BinaryPrimitives.WriteInt32LittleEndian(gpd.AsSpan(0x14), 24);
            BinaryPrimitives.WriteInt32LittleEndian(gpd.AsSpan(0x18), -1);
            gpd[0x1C] = 0x05; gpd[0x1D] = 0x10; gpd[0x1E] = 0x20;
            gpd[0x1F] = 0x30; gpd[0x20] = 0x40; gpd[0x21] = 0x50;
            var gpdImg = await AssertImageAsync("image.antique.gpd", "a.gpd", gpd, 2, 1);
            Assert.Equal([0x20, 0x10, 0x05, 0xFF, 0x50, 0x40, 0x30, 0xFF], gpdImg.Pixels);
        }

        // 12. FFA PT1 (type 0 raw LZSS literals, 2x1)
        {
            byte[] bgr = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06];
            byte[] lz = WrapLzssLiterals(bgr);
            byte[] pt1 = new byte[0x20 + lz.Length];
            BinaryPrimitives.WriteInt32LittleEndian(pt1.AsSpan(0), 0);
            BinaryPrimitives.WriteInt32LittleEndian(pt1.AsSpan(4), -1);
            BinaryPrimitives.WriteUInt32LittleEndian(pt1.AsSpan(16), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(pt1.AsSpan(20), 1);
            BinaryPrimitives.WriteInt32LittleEndian(pt1.AsSpan(24), lz.Length);
            BinaryPrimitives.WriteInt32LittleEndian(pt1.AsSpan(28), 6);
            lz.CopyTo(pt1, 0x20);
            var pt1Img = await AssertImageAsync("image.ffa.pt1", "a.pt1", pt1, 2, 1);
            Assert.Equal([0x03, 0x02, 0x01, 0xFF, 0x06, 0x05, 0x04, 0xFF], pt1Img.Pixels);
        }

        // 13. Illusion EMA BMP
        {
            byte[] bmp = Make1x1Bmp(0x77, 0x88, 0x99);
            bmp[0] = 0; bmp[1] = 0; // stripped signature
            byte[] ema = new byte[0x0D + bmp.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(ema.AsSpan(0), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(ema.AsSpan(4), 1);
            ".bmp\0"u8.CopyTo(ema.AsSpan(8));
            bmp.CopyTo(ema, 0x0D);
            var emaBmpImg = await AssertImageAsync("image.illusion.emabmp", "a.ema", ema, 1, 1);
            Assert.Equal([0x77, 0x88, 0x99, 0xFF], emaBmpImg.Pixels);
        }

        // 14. Illusion EMA TGA (32-bit channel remap: raw [B=0x44, G=0x33, R=0x22, A=0x11] -> RGBA [0x11, 0x22, 0x33, 0x44])
        {
            byte[] tga = new byte[18 + 4];
            tga[2] = 2; // uncompressed true-color
            BinaryPrimitives.WriteUInt16LittleEndian(tga.AsSpan(12), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(tga.AsSpan(14), 1);
            tga[16] = 32;
            tga[17] = 0x20; // top-down
            tga[18] = 0x44; tga[19] = 0x33; tga[20] = 0x22; tga[21] = 0x11;
            byte[] ema = new byte[0x0D + tga.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(ema.AsSpan(0), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(ema.AsSpan(4), 1);
            ".tga\0"u8.CopyTo(ema.AsSpan(8));
            tga.CopyTo(ema, 0x0D);
            var emaTgaImg = await AssertImageAsync("image.illusion.ematga", "b.ema", ema, 1, 1);
            Assert.Equal([0x11, 0x22, 0x33, 0x44], emaTgaImg.Pixels);
        }
    }

    [Fact]
    public async Task AllBatch5AudioRoundTrip()
    {
        byte[] mp3 = [0xFF, 0xFB, 0x90, 0x64, 0x01, 0x02, 0x03, 0x04];

        // 1. Macromedia EDIM (0x40010000 LE => 0x00000140 BE => offset 4 + 0x140 = 0x144)
        byte[] edim = new byte[0x144 + mp3.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(edim.AsSpan(0), 0x40010000u);
        mp3.CopyTo(edim, 0x144);
        var edimAud = await AssertAudioAsync("audio.macromedia.edim", "a.edim", edim, "mp3");
        Assert.Equal(mp3, edimAud.Data);

        // 2. Macromedia SND (encoding 0xFF, 16-bit BE PCM -> LE WAV)
        byte[] snd = new byte[78 + 4];
        BinaryPrimitives.WriteUInt16LittleEndian(snd.AsSpan(0), 0x0200);
        BinaryPrimitives.WriteUInt16BigEndian(snd.AsSpan(4), 1); // count
        BinaryPrimitives.WriteUInt16BigEndian(snd.AsSpan(6), 0x8051); // command
        BinaryPrimitives.WriteInt32BigEndian(snd.AsSpan(10), 14); // pos
        BinaryPrimitives.WriteInt32BigEndian(snd.AsSpan(18), 1); // channels=1
        BinaryPrimitives.WriteUInt16BigEndian(snd.AsSpan(22), 22050); // rate
        snd[34] = 0xFF; snd[35] = 0x3C;
        BinaryPrimitives.WriteInt32BigEndian(snd.AsSpan(36), 2); // frames=2
        BinaryPrimitives.WriteUInt16BigEndian(snd.AsSpan(62), 16); // bps=16
        snd[78] = 0x12; snd[79] = 0x34; snd[80] = 0x56; snd[81] = 0x78;
        var sndAud = await AssertAudioAsync("audio.macromedia.snd", "a.snd", snd, "wav");
        Assert.Equal([0x34, 0x12, 0x78, 0x56], sndAud.Data[44..48]);

        // 3. C4 VMD (XOR 0xE5 MP3)
        byte[] vmd = mp3.Select(b => (byte)(b ^ 0xE5)).ToArray();
        var vmdAud = await AssertAudioAsync("audio.c4.vmd", "a.vmd", vmd, "mp3");
        Assert.Equal(mp3, vmdAud.Data);

        // 4. Hypatia ADP (mono 2 samples = 1 byte)
        byte[] adp = new byte[0x11];
        "ADP1"u8.CopyTo(adp);
        BinaryPrimitives.WriteInt32LittleEndian(adp.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(adp.AsSpan(8), 22050);
        BinaryPrimitives.WriteUInt16LittleEndian(adp.AsSpan(12), 1);
        adp[0x10] = 0x80; // low=0 (+2*16=+32), high=8 (-2*16=-32 -> 0)
        var adpAud = await AssertAudioAsync("audio.hypatia.adp", "a.adp", adp, "wav");
        Assert.Equal(32, BinaryPrimitives.ReadInt16LittleEndian(adpAud.Data.AsSpan(44)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(adpAud.Data.AsSpan(46)));

        // 5. ScenePlayer PMW (XOR 0x21 + zlib WAV)
        byte[] wav = ClassicWavHelper.CreatePcmWav([1, 2, 3, 4], 22050, 1, 16, 1024);
        byte[] pmw = CompressZlib(wav).Select(b => (byte)(b ^ 0x21)).ToArray();
        var pmwAud = await AssertAudioAsync("audio.sceneplayer.pmw", "a.pmw", pmw, "wav");
        Assert.Equal(wav, pmwAud.Data);

        // 6. FFA WA1 (type 0 mono nibble + LZSS-wrapped WAV)
        {
            byte[] wa1 = new byte[0x31];
            BinaryPrimitives.WriteInt32LittleEndian(wa1.AsSpan(0), 0); // type 0
            wav.AsSpan(0, 0x2C).CopyTo(wa1.AsSpan(4));
            BinaryPrimitives.WriteInt32LittleEndian(wa1.AsSpan(0x2C), 4); // 4 bytes = 2 samples
            wa1[0x30] = 0x08; // high nibble=0 (+15), low nibble=8 (0)
            var wa1Aud = await AssertAudioAsync("audio.ffa.wa1", "a.wa1", wa1, "wav");
            Assert.Equal(44 + 4, wa1Aud.Data.Length);

            byte[] lzWav = WrapLzssLiterals(wav);
            byte[] wa1Lz = new byte[8 + lzWav.Length];
            BinaryPrimitives.WriteInt32LittleEndian(wa1Lz.AsSpan(0), lzWav.Length);
            BinaryPrimitives.WriteInt32LittleEndian(wa1Lz.AsSpan(4), wav.Length);
            lzWav.CopyTo(wa1Lz, 8);
            var wa1LzAud = await AssertAudioAsync("audio.ffa.wa1", "b.wa1", wa1Lz, "wav");
            Assert.Equal(wav, wa1LzAud.Data);
        }

        // 7. FFA WA2 (APCM 4-bit ADPCM)
        {
            byte[] wa2 = new byte[0x2D];
            "APCM"u8.CopyTo(wa2);
            BinaryPrimitives.WriteUInt32LittleEndian(wa2.AsSpan(4), (uint)(wa2.Length - 8));
            "WAVEfmt "u8.CopyTo(wa2.AsSpan(8));
            BinaryPrimitives.WriteUInt16LittleEndian(wa2.AsSpan(0x14), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(wa2.AsSpan(0x16), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(wa2.AsSpan(0x18), 22050);
            BinaryPrimitives.WriteUInt16LittleEndian(wa2.AsSpan(0x22), 16);
            BinaryPrimitives.WriteUInt32LittleEndian(wa2.AsSpan(0x28), 4); // 4 PCM bytes = 2 samples
            wa2[0x2C] = 0x08;
            var wa2Aud = await AssertAudioAsync("audio.ffa.wa2", "a.wa2", wa2, "wav");
            Assert.Equal(44 + 4, wa2Aud.Data.Length);
        }
    }
}
