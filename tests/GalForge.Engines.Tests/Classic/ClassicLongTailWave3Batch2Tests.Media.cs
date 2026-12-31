using System.Buffers.Binary;
using System.IO.Compression;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch2Tests
{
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

    private static byte[] Make1x1Jpeg(byte r, byte g, byte b)
    {
        using var surface = SKSurface.Create(new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Opaque));
        surface.Canvas.Clear(new SKColor(r, g, b, 255));
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 100);
        return data.ToArray();
    }

    private static async Task<DecodedImage> DecodeImageAsync(
        string formatId, string fileName, byte[] data, OperationContext? ctx = null, bool skipTrunc = false)
    {
        ctx ??= Default;
        var dec = (IImageDecoder)Track2Formats[formatId];
        using (var ps = new MemoryBinarySource(data))
            Assert.True(dec.Probe(fileName, ps, ctx.Limits).IsMatch, $"{formatId} failed positive probe for {fileName}");

        if (!skipTrunc && data.Length > 4)
        {
            using var ts = new MemoryBinarySource(data[..(data.Length / 2)]);
            if (dec.Probe(fileName, ts, ctx.Limits).IsMatch)
            {
                var tr = await dec.DecodeAsync(fileName, ts, ctx);
                // Must fail cleanly rather than throw unhandled exception.
                Assert.False(tr.IsSuccess && tr.Value.Images.Count == 0);
            }
        }

        using var src = new MemoryBinarySource(data);
        var result = await dec.DecodeAsync(fileName, src, ctx);
        Assert.True(result.IsSuccess, $"{formatId} DecodeAsync failed: {result.Error?.Message}");
        Assert.NotEmpty(result.Value.Images);
        return result.Value.Images[0];
    }

    [Fact]
    public async Task AllTrack2ImagesAndAudioRoundTrip()
    {
        // 1. image.lambda.cls (24bpp raw + 24bpp RLE compressed)
        {
            byte[] cls = new byte[0x88 + 3];
            "CLS_TEXFILE\0"u8.CopyTo(cls);
            BinaryPrimitives.WriteUInt32LittleEndian(cls.AsSpan(0x14, 4), 0x18);
            int fo = 0x18;
            BinaryPrimitives.WriteUInt16LittleEndian(cls.AsSpan(fo + 4, 2), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(cls.AsSpan(fo + 0x1C, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(cls.AsSpan(fo + 0x20, 4), 1);
            cls[fo + 0x30] = 0; // uncompressed
            cls[fo + 0x31] = 4; // 24bpp (3 channels)
            BinaryPrimitives.WriteInt32LittleEndian(cls.AsSpan(fo + 0x48, 4), 0x70);
            BinaryPrimitives.WriteInt32LittleEndian(cls.AsSpan(fo + 0x58, 4), 3);
            cls[0x88] = 10; cls[0x89] = 20; cls[0x8A] = 30; // B, G, R
            var img = await DecodeImageAsync("image.lambda.cls", "t.cls", cls);
            Assert.Equal((1, 1), (img.Width, img.Height));
            Assert.Equal([30, 20, 10, 255], img.Pixels);
        }

        // 2. image.slg.alb (uncompressed PH dict wrapping PNG)
        {
            byte[] png = Make1x1Png(11, 22, 33, 255);
            byte[] alb = BuildAlb1(png);
            var img = await DecodeImageAsync("image.slg.alb", "t.alb", alb);
            Assert.Equal((1, 1), (img.Width, img.Height));
            Assert.Equal([11, 22, 33, 255], img.Pixels);
        }

        // 3. image.slg.tig (LCG encrypted PNG)
        {
            byte[] png = Make1x1Png(44, 55, 66, 255);
            byte[] tig = (byte[])png.Clone();
            var rng = new SlgLcg(0x7F7F7F7Fu);
            for (int i = 0; i < tig.Length; i++) tig[i] = unchecked((byte)(tig[i] + rng.NextByte()));
            var img = await DecodeImageAsync("image.slg.tig", "t.tig", tig);
            Assert.Equal([44, 55, 66, 255], img.Pixels);
        }

        // 4. image.slg.tic (LCG encrypted JPEG)
        {
            byte[] jpg = Make1x1Jpeg(200, 10, 10);
            byte[] tic = (byte[])jpg.Clone();
            var rng = new SlgLcg(0x7F7F7F7Fu);
            for (int i = 0; i < tic.Length; i++) tic[i] = unchecked((byte)(tic[i] + rng.NextByte()));
            var img = await DecodeImageAsync("image.slg.tic", "t.tic", tic);
            Assert.Equal((1, 1), (img.Width, img.Height));
            Assert.True(img.Pixels[0] > 170);
        }

        // 5. image.slg.tim (mutually exclusive with image.ps1.tim)
        {
            byte[] hdr = new byte[1024];
            hdr[18] = 0x12; hdr[42] = 0x34; hdr[98] = 0x56; hdr[118] = 0x78;
            uint seed = 0x78563412u;
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x248, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x29C, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x2BA, 4), 3);
            "TIM Data Ver 1.00\0"u8.CopyTo(hdr.AsSpan(0x2DE));
            var rng = new SlgLcg(seed);
            for (int i = 512; i < 1024; i++) hdr[i] = unchecked((byte)(hdr[i] + rng.NextByte()));
            byte[] pix = [5, 10, 15]; // B, G, R
            for (int i = 0; i < pix.Length; i++) pix[i] = unchecked((byte)(pix[i] + rng.NextByte()));
            byte[] slgTim = [.. hdr, .. pix];
            var img = await DecodeImageAsync("image.slg.tim", "s.tim", slgTim);
            Assert.Equal([15, 10, 5, 255], img.Pixels);

            // Mutual exclusion with Ps1TimImage:
            var ps1Tim = new Ps1TimImage();
            using (var s = new MemoryBinarySource(slgTim))
                Assert.False(ps1Tim.Probe("s.tim", s, Default.Limits).IsMatch);
            byte[] realPs1Tim = [0x10, 0, 0, 0, 2, 0, 0, 0, 14, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0x1F, 0x00];
            using (var s = new MemoryBinarySource(realPs1Tim))
            {
                Assert.True(ps1Tim.Probe("p.tim", s, Default.Limits).IsMatch);
                Assert.False(Track2Formats["image.slg.tim"].Probe("p.tim", s, Default.Limits).IsMatch);
            }
        }

        // 6. image.valkyria.mg2 (V1 plain header + PNG)
        {
            byte[] png = Make1x1Png(77, 88, 99, 255);
            byte[] enc = (byte[])png.Clone();
            int thresh = enc.Length / 5;
            for (int i = 0; i < thresh; i++) enc[i] ^= (byte)i;
            byte[] mg2 = [.. "MICOCG00"u8.ToArray(), .. BitConverter.GetBytes(enc.Length), .. BitConverter.GetBytes(0), .. enc];
            var img = await DecodeImageAsync("image.valkyria.mg2", "v.mg2", mg2);
            Assert.Equal([77, 88, 99, 255], img.Pixels);
        }

        // 7. image.ice.ibm (TPW-packed BMP)
        {
            byte[] bmp = Make1x1Bmp(12, 34, 56);
            byte[] ibm = BuildTpw(bmp);
            var img = await DecodeImageAsync("image.ice.ibm", "i.ibm", ibm);
            Assert.Equal([12, 34, 56, 255], img.Pixels);
        }

        // 8. image.livemaker.galx (mutually exclusive with image.livemaker.gal)
        {
            byte[] galx = BuildGalX200(frameCount: 1, 1, 1, 24, comp: 0, [0x01, 0x02, 0x03]);
            var img = await DecodeImageAsync("image.livemaker.galx", "g.gal", galx);
            Assert.Equal([0x03, 0x02, 0x01, 255], img.Pixels);

            var gal10x = new LiveMakerGalImage();
            using (var s = new MemoryBinarySource(galx))
                Assert.False(gal10x.Probe("g.gal", s, Default.Limits).IsMatch);
            byte[] fakeGal106 = new byte[0x40];
            "Gale106"u8.CopyTo(fakeGal106);
            BinaryPrimitives.WriteInt32LittleEndian(fakeGal106.AsSpan(7, 4), 0x28);
            BinaryPrimitives.WriteInt32LittleEndian(fakeGal106.AsSpan(11, 4), 106);
            BinaryPrimitives.WriteInt32LittleEndian(fakeGal106.AsSpan(15, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(fakeGal106.AsSpan(19, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(fakeGal106.AsSpan(23, 4), 24);
            using (var s = new MemoryBinarySource(fakeGal106))
                Assert.False(Track2Formats["image.livemaker.galx"].Probe("g.gal", s, Default.Limits).IsMatch);
        }

        // 9. image.pandora.xl24
        {
            byte[] xl24 = [.. "XL24\0\0\0\0"u8.ToArray(), .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(1u),
                0xFF, 0xAA, 0xBB, 0xCC]; // fill row with BGR=(AA,BB,CC)
            var img = await DecodeImageAsync("image.pandora.xl24", "x.xl24", xl24);
            Assert.Equal([0xCC, 0xBB, 0xAA, 255], img.Pixels);
        }

        // 10. image.eternity.sgf (with "A " alpha block)
        {
            byte[] sgf = BuildSgf1x1(b: 10, g: 20, r: 30, a: 128);
            var img = await DecodeImageAsync("image.eternity.sgf", "e.sgf", sgf);
            Assert.Equal([30, 20, 10, 128], img.Pixels);
        }

        // 11. image.ism.isg (type 0x10 RLE + type 0x21 LZSS + type 0x34 overlay companion)
        {
            byte[] baseIsg = BuildIsg4x4(type: 0x10, colorIndex: 1, palR: 90, palG: 80, palB: 70);
            var img10 = await DecodeImageAsync("image.ism.isg", "base.isg", baseIsg);
            Assert.Equal((4, 4), (img10.Width, img10.Height));
            Assert.Equal([90, 80, 70, 255], img10.Pixels[..4]);

            byte[] isg21 = BuildIsg4x4(type: 0x21, colorIndex: 1, palR: 10, palG: 20, palB: 30);
            var img21 = await DecodeImageAsync("image.ism.isg", "lz.isg", isg21);
            Assert.Equal([10, 20, 30, 255], img21.Pixels[..4]);

            byte[] ovlPixels = Enumerable.Repeat((byte)2, 16).ToArray();
            byte[] ovlLz = EncodeLzss2048Literals(ovlPixels);
            var ms = new MemoryStream();
            byte[] hdr = new byte[0x30];
            "ISM IMAGEFILE\0"u8.CopyTo(hdr);
            hdr[0x10] = 0x34;
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x1D, 2), 4);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x1F, 2), 4);
            ms.Write(hdr);
            byte[] baseNameField = new byte[0x10];
            "base.isg"u8.CopyTo(baseNameField);
            ms.Write(baseNameField);
            ms.Write(BitConverter.GetBytes(1)); // count
            ms.Write(BitConverter.GetBytes(ovlLz.Length));
            ms.Write(ovlLz); // 4x4 -> ovlCtlSize = 0, then packed overlay LZSS stream
            var ovlCtx = new OperationContext { CompanionResolver = new DictResolver(new() { ["base.isg"] = baseIsg }) };
            var img34 = await DecodeImageAsync("image.ism.isg", "ovl.isg", ms.ToArray(), ovlCtx, skipTrunc: true);
            Assert.Equal([90, 80, 70, 255], img34.Pixels[..4]);
        }

        // 12. image.scrplayer.img2 (real Huffman bitstream from ScrPlayerTables)
        {
            byte[] img2 = BuildScrPlayerImg2(1, 1);
            var img = await DecodeImageAsync("image.scrplayer.img2", "a.i", img2, skipTrunc: true);
            Assert.Equal((1, 1), (img.Width, img.Height));
            Assert.Equal(255, img.Pixels[3]);
        }

        // 13. image.scrplayer.img (real reversed-byte Huffman bitstream from ScrPlayerTables)
        {
            byte[] img1 = BuildScrPlayerImg(1, 1);
            var img = await DecodeImageAsync("image.scrplayer.img", "a.img", img1, skipTrunc: true);
            Assert.Equal((1, 1), (img.Width, img.Height));
            Assert.Equal(255, img.Pixels[3]);
        }

        // 14. image.tanaka.bc (24bpp)
        {
            byte[] tx = BuildTx04Raw(3, 1, [4, 8, 12]);
            byte[] bc = new byte[0x36 + tx.Length];
            "BC"u8.CopyTo(bc);
            BinaryPrimitives.WriteUInt32LittleEndian(bc.AsSpan(0x0A, 4), 0x36);
            BinaryPrimitives.WriteInt32LittleEndian(bc.AsSpan(0x12, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(bc.AsSpan(0x16, 4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(bc.AsSpan(0x1C, 2), 24);
            tx.CopyTo(bc, 0x36);
            var img = await DecodeImageAsync("image.tanaka.bc", "b.bc", bc);
            Assert.Equal([12, 8, 4, 255], img.Pixels);
        }

        // 15. image.csware.b5 (BGR555 literal)
        {
            ushort bgr555 = 0x8000 | (31 << 10); // pure red
            byte[] b5 = [.. "b5w\0"u8.ToArray(), .. BitConverter.GetBytes((ushort)1), .. BitConverter.GetBytes((ushort)1),
                .. BitConverter.GetBytes(bgr555)];
            var img = await DecodeImageAsync("image.csware.b5", "t.b5", b5);
            Assert.Equal([255, 0, 0, 255], img.Pixels);
        }

        // 16. image.csware.bpc (8bpp)
        {
            byte[] bpc = new byte[0x28 + 1024 + 6 + 1];
            BinaryPrimitives.WriteUInt32LittleEndian(bpc.AsSpan(0, 4), 0x28);
            BinaryPrimitives.WriteUInt32LittleEndian(bpc.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(bpc.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(bpc.AsSpan(0x0E, 2), 8);
            // Palette index 1 = RGB(100, 150, 200) stored as BGRX
            bpc[0x28 + 4] = 200; bpc[0x28 + 5] = 150; bpc[0x28 + 6] = 100;
            BinaryPrimitives.WriteInt32LittleEndian(bpc.AsSpan(0x28 + 1024, 4), 1);
            bpc[0x28 + 1024 + 4] = 0xFE; // ctl byte != pixel 1
            bpc[0x28 + 1024 + 5] = 1;
            var img = await DecodeImageAsync("image.csware.bpc", "t.bpc", bpc);
            Assert.Equal([100, 150, 200, 255], img.Pixels);
        }

        // 17. image.csware.gdt (single-plane 8x1 solid color 15)
        {
            byte[] planeData = [0x21, 0xFF]; // ctl=0x21 (fill 0xFF x1 byte), 0xFF (end)
            byte[] gdt = new byte[0x10 + 8 + planeData.Length * 4];
            "DA1\0"u8.CopyTo(gdt);
            gdt[9] = 1; // width = 8
            BinaryPrimitives.WriteUInt16LittleEndian(gdt.AsSpan(0x0C, 2), 1);
            gdt[0x0F] = 0x40; // no palette (Gray4), single mode
            for (int p = 0; p < 4; p++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(gdt.AsSpan(0x10 + p * 2, 2), (ushort)planeData.Length);
                planeData.CopyTo(gdt, 0x18 + p * planeData.Length);
            }
            var img = await DecodeImageAsync("image.csware.gdt", "t.gdt", gdt);
            Assert.Equal((8, 1), (img.Width, img.Height));
            Assert.Equal([255, 255, 255, 255], img.Pixels[..4]);
        }

        // 18. image.mokopro.nnnn + 19. audio.mokopro.nnnn (3-way mutual exclusion!)
        {
            byte[] bmp = Make1x1Bmp(64, 128, 192);
            byte[] nBmp = BuildMokoNnnn(bmp);
            byte[] ogg = [.. "OggS"u8.ToArray(), .. new byte[28]];
            byte[] nOgg = BuildMokoNnnn(ogg);
            byte[] nArc = BuildMokoNnnn(Payload);

            using (var s = new MemoryBinarySource(nBmp))
            {
                Assert.True(Track2Formats["image.mokopro.nnnn"].Probe("a.dat", s, Default.Limits).IsMatch);
                Assert.False(Track2Formats["audio.mokopro.nnnn"].Probe("a.dat", s, Default.Limits).IsMatch);
                Assert.False(Track2Formats["archive.mokopro.nnnn"].Probe("a.dat", s, Default.Limits).IsMatch);
            }
            using (var s = new MemoryBinarySource(nOgg))
            {
                Assert.False(Track2Formats["image.mokopro.nnnn"].Probe("a.dat", s, Default.Limits).IsMatch);
                Assert.True(Track2Formats["audio.mokopro.nnnn"].Probe("a.dat", s, Default.Limits).IsMatch);
                Assert.False(Track2Formats["archive.mokopro.nnnn"].Probe("a.dat", s, Default.Limits).IsMatch);
            }
            using (var s = new MemoryBinarySource(nArc))
            {
                Assert.False(Track2Formats["image.mokopro.nnnn"].Probe("a.dat", s, Default.Limits).IsMatch);
                Assert.False(Track2Formats["audio.mokopro.nnnn"].Probe("a.dat", s, Default.Limits).IsMatch);
                Assert.True(Track2Formats["archive.mokopro.nnnn"].Probe("a.dat", s, Default.Limits).IsMatch);
            }

            var decodedBmp = await DecodeImageAsync("image.mokopro.nnnn", "b.dat", nBmp);
            Assert.Equal([64, 128, 192, 255], decodedBmp.Pixels);

            var audioDec = (IAudioDecoder)Track2Formats["audio.mokopro.nnnn"];
            using var oggSrc = new MemoryBinarySource(nOgg);
            var audioRes = await audioDec.DecodeAsync("a.dat", oggSrc, Default);
            Assert.True(audioRes.IsSuccess);
            Assert.Equal("ogg", audioRes.Value.ContainerFormat);
            Assert.Equal(".ogg", audioRes.Value.SuggestedExtension);
            Assert.Equal(ogg, audioRes.Value.Data);
        }
    }

    // --- Media fixture helpers ---
    private static byte[] BuildAlb1(byte[] payload)
    {
        var ms = new MemoryStream();
        ms.Write("ALB1"u8);
        ms.Write(new byte[4]);
        ms.Write(BitConverter.GetBytes(payload.Length));
        ms.Write(new byte[4]);
        // Single uncompressed PH chunk with identity dictionary (d0[i] = i).
        ms.Write("PH"u8);
        ms.Write(BitConverter.GetBytes((ushort)512));
        ms.Write(BitConverter.GetBytes((ushort)payload.Length));
        ms.WriteByte(0); // not packed
        ms.WriteByte(0); // marker unused
        for (int i = 0; i < 256; i++) { ms.WriteByte((byte)i); ms.WriteByte(0); }
        ms.Write(payload);
        return ms.ToArray();
    }

    private static byte[] BuildSgf1x1(byte b, byte g, byte r, byte a)
    {
        // Header (0x20) + color block (8 bytes: size + BGRX + 4 bytes mask1=0xFFFFFFFF -> keep seed pixel) + alpha block.
        byte[] header = new byte[0x20];
        "SG"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2, 2), 100);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), 1); // hasAlpha
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x0C, 2), 1); // blockSize
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x14, 4), 0x20); // dataOffset
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x1C, 4), 0x2C); // alphaOffset

        byte[] colorBlk = [12, 0, 0, 0, b, g, r, 0, 0xFF, 0xFF, 0xFF, 0xFF];
        byte[] alphaHdr = new byte[0x14];
        "A "u8.CopyTo(alphaHdr);
        BinaryPrimitives.WriteUInt16LittleEndian(alphaHdr.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(alphaHdr.AsSpan(0x10, 4), 0x14);
        byte[] alphaBlk = [12, 0, 0, 0, a, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF];
        return [.. header, .. colorBlk, .. alphaHdr, .. alphaBlk];
    }

    private static byte[] BuildIsg4x4(byte type, byte colorIndex, byte palR, byte palG, byte palB)
    {
        byte[] pixels = Enumerable.Repeat(colorIndex, 16).ToArray();
        byte[] packed = type == 0x21 ? EncodeLzss2048Literals(pixels) : [0x01, pixels[0], 14]; // RLE: repeat 2+14=16
        byte[] pal = new byte[1024];
        pal[colorIndex * 4] = palB;
        pal[colorIndex * 4 + 1] = palG;
        pal[colorIndex * 4 + 2] = palR;
        byte[] hdr = new byte[0x30];
        "ISM IMAGEFILE\0"u8.CopyTo(hdr);
        hdr[0x10] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x11, 4), (uint)packed.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x15, 4), (uint)pixels.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x1D, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x1F, 2), 4);
        return [.. hdr, .. pal, .. packed];
    }

    private static byte[] EncodeLzss2048Literals(byte[] data)
    {
        var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += 8)
        {
            ms.WriteByte(0); // all literals (MSB flag 0)
            ms.Write(data, i, Math.Min(8, data.Length - i));
        }
        return ms.ToArray();
    }

    private static (int Code, int Len) FindHuffmanCode(byte[] table, byte targetSymbol)
    {
        int entries = table.Length / 2;
        for (int i = 0; i < entries; i++)
        {
            int len = table[i * 2];
            int sym = table[i * 2 + 1];
            if (sym == targetSymbol && len > 0)
                return (i & ((1 << len) - 1), len);
        }
        throw new InvalidOperationException($"Symbol 0x{targetSymbol:X2} not found in table.");
    }

    private static byte[] BuildScrPlayerImg2(int w, int h)
    {
        // Symbol 129 = RgbBit(0,129)=0, RgbBit(1,129)=0, RgbBit(2,129)=0 -> exact 0 delta pixel.
        var (ctlCode, ctlLen) = FindHuffmanCode(ScrPlayerTables.IControlTable1, 129);
        // Write LSB-first bits (ctlCode then PosTable24 code 0b101 (len=3, sym=1) -> OffsetTable (0,1) -> rows[1] = extraRow).
        int bitBuf = ctlCode | (5 << ctlLen);
        int bitCount = ctlLen + 3;
        var body = new MemoryStream();
        while (bitCount > 0)
        {
            body.WriteByte((byte)(bitBuf & 0xFF));
            bitBuf >>= 8;
            bitCount -= 8;
        }
        byte[] hdr = new byte[0x20];
        "IMG2"u8.CopyTo(hdr);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x0C, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x0E, 2), (ushort)h);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x10, 2), 24);
        return [.. hdr, .. body.ToArray()];
    }

    private static byte[] BuildScrPlayerImg(int w, int h)
    {
        var (ctlCode, ctlLen) = FindHuffmanCode(ScrPlayerTables.ImgControlTable1, 129);
        // PosTable24 index 1 -> len=1, sym=0.
        int bitBuf = ctlCode | (1 << ctlLen);
        int bitCount = ctlLen + 1;
        byte[] body = new byte[(bitCount + 7) / 8];
        for (int i = 0; i < body.Length; i++)
        {
            byte v = (byte)((bitBuf >> (i * 8)) & 0xFF);
            // Reverse bits because ImgBitStream passes each input byte through ReverseByteMap.
            int rev = 0;
            for (int b = 0; b < 8; b++)
                if (((v >> b) & 1) != 0) rev |= 1 << (7 - b);
            body[i] = (byte)rev;
        }
        byte[] hdr = new byte[0x18];
        "IMG "u8.CopyTo(hdr);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x0C, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x0E, 2), (ushort)h);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(0x10, 2), 24);
        return [.. hdr, .. body];
    }
}
