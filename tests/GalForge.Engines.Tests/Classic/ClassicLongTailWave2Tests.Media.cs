using System.Buffers.Binary;
using System.IO.Compression;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave2Tests
{
    private static byte[] Make1x1PngRgba(byte r, byte g, byte b, byte a)
    {
        using var surface = SKSurface.Create(new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        surface.Canvas.Clear(new SKColor(r, g, b, a));
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] MakeBlackCycHeader(string packTypeTag, uint sig, int packedSize, int w, int h)
    {
        byte[] hBytes = new byte[0x40];
        BinaryPrimitives.WriteUInt32LittleEndian(hBytes.AsSpan(0, 4), sig);
        BinaryPrimitives.WriteInt32LittleEndian(hBytes.AsSpan(0x20, 4), packedSize);
        BinaryPrimitives.WriteInt32LittleEndian(hBytes.AsSpan(0x24, 4), w);
        BinaryPrimitives.WriteInt32LittleEndian(hBytes.AsSpan(0x28, 4), h);
        string tag = packTypeTag.PadRight(0x10, ' ');
        Encoding.ASCII.GetBytes(tag, hBytes.AsSpan(0x30, 0x10));
        return hBytes;
    }

    private static byte[] Make1x1UGosBmp(byte r, byte g, byte b)
    {
        // v35 == 0 literal decode with initial _bits = 0x80:
        // ReadNext() reads 0x00 -> returns 2, leaving _bits = 0x0202 (_bits & 0xFF = 2, _leadZeros[2] = 6).
        // Output word = (2u << 16) ^ (v60 >> 8), where v60 = ((input24 << 8) ^ 0x80000080u) >> 6.
        // We set pixel channels via (v60 >> 8) = ((R ^ 2) << 16) | (G << 8) | B.
        uint targetBgrx = (uint)b | ((uint)g << 8) | ((uint)(r ^ 2) << 16);
        // Solve ((input24 << 8) ^ 0x80000080u) >> 6 == (targetBgrx << 8) | 0 -> need target shifted.
        // Actually v60 >> 8 = (((input24 << 8) ^ 0x80000080u) >> 14) & 0xFFFFFF.
        // Let desired = (targetBgrx << 14) ^ 0x80000080u (note bits 0..13 become 0x80, shifted out by >> 14).
        // Better: shift only 14 bits: top 18 bits of targetBgrx fit inside input24 << 8? Wait: input24 << 8 is 32-bit, >> 14 leaves 18 bits!
        // Use simple grayscale-safe BGR values whose upper bits stay intact: B=0, G=0, R=2 (xor 2 = 0) -> v60=0 -> output [0,0,0,0] with R=2,G=0,B=0!
        // Wait: (2 << 16) ^ (v60 >> 8) with input24 = 0x800000 -> (0x80000000 ^ 0x80000080) >> 6 = 2 -> output = [2, 0, 2, 0] or [0, 0, 2, 0]!
        _ = targetBgrx;
        byte[] data = new byte[0x10 + 4];
        data[0] = (byte)'F';
        data[1] = (byte)'E';
        data[2] = 24;
        data[3] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6, 2), 1);
        data[0x10] = 0x00; // ReadNext -> 2 (v35 = 0)
        data[0x11] = 0x80;
        data[0x12] = 0x00;
        data[0x13] = 0x00;
        return data;
    }

    private static byte[] MakePict(int version, bool with512ZeroPrefix, bool withPictMagic, byte r, byte g, byte b)
    {
        var ms = new MemoryStream();
        if (withPictMagic)
            ms.Write("PICT"u8);
        else if (with512ZeroPrefix)
            ms.Write(new byte[0x200]);

        void U16Be(int v) { Span<byte> t = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(t, (ushort)v); ms.Write(t); }
        void I32Be(int v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(t, v); ms.Write(t); }

        U16Be(0); // picSize
        U16Be(0); U16Be(0); U16Be(1); U16Be(1); // frame: top, left, bottom, right
        if (version == 2)
        {
            U16Be(0x0011);
            U16Be(0x02FF);
            U16Be(0x0C00);
            ms.Write(new byte[0x18]);
            U16Be(0x009A); // DirectBitsRect
        }
        else
        {
            ms.WriteByte(0x11);
            ms.WriteByte(0x01);
            ms.WriteByte(0x9A); // DirectBitsRect
        }

        // DirectBitsRect: skip 6, bounds(0,0,1,1), version, packType=1 (uncompressed), packSize, hRes, vRes, pixelType, bpp=24, compCount=3, compSize=8, 12 reserved
        ms.Write(new byte[6]);
        U16Be(0); U16Be(0); U16Be(1); U16Be(1);
        U16Be(0); // pmVersion
        U16Be(1); // packType = uncompressed
        I32Be(0); // packSize
        I32Be(0x00480000); I32Be(0x00480000);
        U16Be(16); // pixelType = RGBDirect
        U16Be(24); // pixelSize = 24
        U16Be(3);  // cmpCount = 3
        U16Be(8);  // cmpSize = 8
        ms.Write(new byte[12]);
        // srcRect(8) + dstRect(8) + transferMode(2)
        U16Be(0); U16Be(0); U16Be(1); U16Be(1);
        U16Be(0); U16Be(0); U16Be(1); U16Be(1);
        U16Be(0);
        // 1x1 24bpp RGB pixel
        ms.WriteByte(r);
        ms.WriteByte(g);
        ms.WriteByte(b);
        if (version == 2)
        {
            if ((ms.Position & 1) != 0) ms.WriteByte(0);
            U16Be(0x00FF);
        }
        else
        {
            ms.WriteByte(0xFF);
        }
        return ms.ToArray();
    }

    private static byte[] MakePs1Tim(uint mode, int w, int h, byte[] data, ushort[]? clut = null)
    {
        var ms = new MemoryStream();
        void U32Le(uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(t, v); ms.Write(t); }
        void U16Le(int v) { Span<byte> t = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(t, (ushort)v); ms.Write(t); }

        bool hasClut = clut is not null;
        U32Le(0x10);
        U32Le(mode | (hasClut ? 8u : 0u));
        if (hasClut)
        {
            U32Le((uint)(12 + clut!.Length * 2));
            U16Le(0); U16Le(0);
            U16Le(clut.Length); U16Le(1);
            foreach (ushort c in clut) U16Le(c);
        }
        int wordWidth = mode switch
        {
            0 => (w + 3) / 4,
            1 => (w + 1) / 2,
            2 => w,
            _ => (w * 3 + 1) / 2
        };
        U32Le((uint)(12 + wordWidth * 2 * h));
        U16Le(0); U16Le(0);
        U16Le(wordWidth); U16Le(h);
        ms.Write(data);
        return ms.ToArray();
    }

    private static byte[] MakeOtemotoMag(int w, int h, byte bpp, byte[] palGrb, byte[] rawWords)
    {
        // All control bits 0 => cbuf stays 0 => always reads literal word from data2.
        int headerPos = 10; // "MAKI02  \0\x1a"
        int palOff = headerPos + 0x20;
        int bitsOff = palOff + palGrb.Length;
        int wBlocks = w / (32 / bpp);
        int ctlLen = (wBlocks * h + 7) / 8;
        int data1Off = bitsOff + ctlLen;
        int data2Off = data1Off;

        byte[] img = new byte[data2Off + rawWords.Length];
        "MAKI02  \0\x1a"u8.CopyTo(img);
        img[headerPos + 3] = bpp == 8 ? (byte)0x80 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(headerPos + 8, 2), (ushort)(w - 1));
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(headerPos + 10, 2), (ushort)(h - 1));
        BinaryPrimitives.WriteInt32LittleEndian(img.AsSpan(headerPos + 0x0C, 4), bitsOff - headerPos);
        BinaryPrimitives.WriteInt32LittleEndian(img.AsSpan(headerPos + 0x10, 4), data1Off - headerPos);
        BinaryPrimitives.WriteInt32LittleEndian(img.AsSpan(headerPos + 0x14, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(img.AsSpan(headerPos + 0x18, 4), data2Off - headerPos);
        BinaryPrimitives.WriteInt32LittleEndian(img.AsSpan(headerPos + 0x1C, 4), rawWords.Length);
        palGrb.CopyTo(img, palOff);
        rawWords.CopyTo(img, data2Off);
        return img;
    }

    private static byte[] MakeLiveMakerGal(int w, int h, int bpp, bool zlib, bool shuffled, uint key, byte[] pixelsBgr)
    {
        var body = new MemoryStream();
        void I32(int v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(t, v); body.Write(t); }
        void U32(uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(t, v); body.Write(t); }

        U32(0); // frame name len
        I32(0); // reserved
        body.Write(new byte[9]);
        I32(1); // layerCount
        I32(w); I32(h); I32(bpp);
        // layer 0 header (18 bytes) + layerNameLen(4)
        body.Write(new byte[18]);
        U32(0);

        byte[] layerData = (byte[])pixelsBgr.Clone();
        if (shuffled)
        {
            int stride = ((w * bpp + 7) / 8 + 3) & ~3;
            var tp = new LiveMakerTpRandom(key);
            var order = Enumerable.Range(0, h).ToList();
            byte[] srcOrder = new byte[layerData.Length];
            int pos = 0;
            for (int i = 0; i < h; i++)
            {
                int n = (int)(tp.GetRand32() % (uint)order.Count);
                int dstRow = order[n];
                order.RemoveAt(n);
                Buffer.BlockCopy(pixelsBgr, dstRow * stride, srcOrder, pos, stride);
                pos += stride;
            }
            layerData = srcOrder;
        }
        if (zlib)
        {
            using var zms = new MemoryStream();
            using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, true)) zs.Write(layerData);
            layerData = zms.ToArray();
        }
        I32(layerData.Length);
        body.Write(layerData);
        I32(0); // no alpha

        byte[] ext = new byte[0x28];
        BinaryPrimitives.WriteInt32LittleEndian(ext.AsSpan(0, 4), 106);
        BinaryPrimitives.WriteInt32LittleEndian(ext.AsSpan(4, 4), w);
        BinaryPrimitives.WriteInt32LittleEndian(ext.AsSpan(8, 4), h);
        BinaryPrimitives.WriteInt32LittleEndian(ext.AsSpan(0x0C, 4), bpp);
        ext[0x15] = shuffled ? (byte)1 : (byte)0;
        ext[0x16] = zlib ? (byte)0 : (byte)1;

        var ms = new MemoryStream();
        ms.Write("Gale106"u8);
        Span<byte> hl = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(hl, ext.Length);
        ms.Write(hl);
        ms.Write(ext);
        ms.Write(body.ToArray());
        return ms.ToArray();
    }

    private static byte[] Make1x1Gph()
    {
        // Minimal GPH\x1D (flags=4 default palette, width=2, height=1, stride=1).
        // Token tree: single leaf 0x00 (bit 0 + 9-bit 0). Offset tree: single leaf 0x00 (bit 0 + 8-bit 0).
        // Initial _bitCount=9, _bits starts loaded with 2 bytes swapped.
        // Feed 0s so both Huffman trees collapse to leaf 0 -> 1 literal byte 0x00 -> 2 pixels of palette index 0 (black).
        byte[] gph = new byte[10 + 6 + 8 + 8 + 4];
        "GPH\x1D"u8.CopyTo(gph);
        BinaryPrimitives.WriteUInt16LittleEndian(gph.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(gph.AsSpan(6, 4), 10);
        BinaryPrimitives.WriteInt32LittleEndian(gph.AsSpan(10, 4), gph.Length - 14);
        BinaryPrimitives.WriteUInt16LittleEndian(gph.AsSpan(14, 2), 4); // default palette
        // rect left=0, top=0, right=0, bottom=0 => w=2, h=1
        return gph;
    }

    public static IEnumerable<object[]> ImageCases()
    {
        // Batch A (9)
        // 1. ElfGccImage (G24n LZSS 1x1 BGR -> RGB)
        {
            byte[] gcc = new byte[0x14 + 4];
            "G24n"u8.CopyTo(gcc);
            BinaryPrimitives.WriteUInt16LittleEndian(gcc.AsSpan(8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(gcc.AsSpan(10, 2), 1);
            gcc[0x14] = 0x07; gcc[0x15] = 30; gcc[0x16] = 20; gcc[0x17] = 10;
            yield return ["image.elf.gcc", "a.gcc", gcc, 1, 1, new byte[] { 10, 20, 30, 255 }];
        }
        // 2. ElfGphImage (2x1 default palette index 0 -> black)
        yield return ["image.elf.gph", "a.gph", Make1x1Gph(), 2, 1, new byte[] { 0, 0, 0, 255, 0, 0, 0, 255 }];
        // 3. BlackCycDwqImage (packType 5 PNG)
        {
            byte[] png = Make1x1PngRgba(12, 34, 56, 255);
            byte[] dwq = [.. MakeBlackCycHeader("PACKTYPE=5", 0x20474E50u, png.Length, 1, 1), .. png];
            yield return ["image.blackcyc.dwq", "a.dwq", dwq, 1, 1, new byte[] { 12, 34, 56, 255 }];
        }
        // 4. UGosBmpImage (1x1 24bpp)
        yield return ["image.ugos.bmp", "tile@0,0.bmp", Make1x1UGosBmp(2, 0, 0), 1, 1, new byte[] { 2, 0, 0, 255 }];
        // 5. UGosTxtImage (tested with companion in Separate Test + included in CoveredFormatIds)
        // 6. BananaGecImage (type 0, RLE literal 1x1)
        {
            byte[] gec = new byte[0x11 + 1 + 3];
            gec[0] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(gec.AsSpan(5, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(gec.AsSpan(7, 2), 1);
            BinaryPrimitives.WriteInt32LittleEndian(gec.AsSpan(0x0D, 4), 1);
            gec[0x11] = 0x00;
            gec[0x12] = 90; gec[0x13] = 80; gec[0x14] = 70;
            yield return ["image.banana.gec", "a.gec", gec, 1, 1, new byte[] { 70, 80, 90, 255 }];
        }
        // 7. BananaMagImage (1x1 24bpp LZSS literal, no alpha)
        {
            byte[] mag = new byte[0x24 + 4];
            BinaryPrimitives.WriteInt32LittleEndian(mag.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(mag.AsSpan(0x0C, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(mag.AsSpan(0x18, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(mag.AsSpan(0x1C, 4), 1);
            mag[0x24] = 0x07; mag[0x25] = 100; mag[0x26] = 110; mag[0x27] = 120;
            yield return ["image.banana.mag", "a.mag", mag, 1, 1, new byte[] { 120, 110, 100, 255 }];
        }
        // 8. AbogadoKgImage (2x1 24bpp, no alpha)
        {
            byte[] kg = new byte[0x30 + 6];
            BinaryPrimitives.WriteUInt32LittleEndian(kg.AsSpan(0, 4), 0x0200474Bu);
            BinaryPrimitives.WriteUInt16LittleEndian(kg.AsSpan(4, 2), 2);
            BinaryPrimitives.WriteUInt16LittleEndian(kg.AsSpan(6, 2), 1);
            BinaryPrimitives.WriteInt32LittleEndian(kg.AsSpan(0x10, 4), 0x30);
            kg[0x30] = 3; kg[0x31] = 6; // B channel
            kg[0x32] = 2; kg[0x33] = 5; // G channel
            kg[0x34] = 1; kg[0x35] = 4; // R channel
            yield return ["image.abogado.kg", "a.kg", kg, 2, 1, new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 }];
        }
        // 9. MacintoshPictImage (v2 with 512-byte zero prefix)
        yield return ["image.macintosh.pict", "a.pict", MakePict(2, with512ZeroPrefix: true, withPictMagic: false, 15, 25, 35), 1, 1, new byte[] { 15, 25, 35, 255 }];

        // Batch B (8)
        // 10. OtemotoMagImage (8x1 4bpp, GRB palette!)
        {
            byte[] palGrb = new byte[16 * 3];
            palGrb[0] = 50; palGrb[1] = 40; palGrb[2] = 60; // G=50, R=40, B=60 => RGBA(40,50,60,255)
            byte[] rawWords = new byte[4]; // 8 pixels of index 0
            byte[] expected = new byte[8 * 4];
            for (int x = 0; x < 8; x++) { expected[x * 4] = 40; expected[x * 4 + 1] = 50; expected[x * 4 + 2] = 60; expected[x * 4 + 3] = 255; }
            yield return ["image.otemoto.mag", "a.mag", MakeOtemotoMag(8, 1, 4, palGrb, rawWords), 8, 1, expected];
        }
        // 11. KaasPicImage (mode 6, key 0)
        {
            byte[] pic = new byte[0x12 + 3];
            pic[0] = 6;
            BinaryPrimitives.WriteUInt16LittleEndian(pic.AsSpan(2, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(pic.AsSpan(4, 2), 1);
            // ScrambleTable[0..3] = 0x29, 0x23, 0xBE
            pic[0x12] = unchecked((byte)(30 + 0x29));
            pic[0x13] = unchecked((byte)(20 + 0x23));
            pic[0x14] = unchecked((byte)(10 + 0xBE));
            yield return ["image.kaas.pic", "a.pic", pic, 1, 1, new byte[] { 10, 20, 30, 255 }];
        }
        // 12. MebiusMcgImage (method 1, uncompressed 1x1 BGRX)
        {
            byte[] mcg = new byte[0x10 + 4];
            "MCG"u8.CopyTo(mcg);
            mcg[3] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(mcg.AsSpan(12, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(mcg.AsSpan(14, 2), 1);
            mcg[0x10] = 9; mcg[0x11] = 8; mcg[0x12] = 7; mcg[0x13] = 0;
            yield return ["image.mebius.mcg", "a.mcg", mcg, 1, 1, new byte[] { 7, 8, 9, 255 }];
        }
        // 13. DacDgcImage (flags 0, raw line 1x1)
        {
            byte[] dgc = new byte[12 + 2 + 3];
            "DGC\0"u8.CopyTo(dgc);
            BinaryPrimitives.WriteUInt16LittleEndian(dgc.AsSpan(8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(dgc.AsSpan(10, 2), 1);
            dgc[14] = 99; dgc[15] = 88; dgc[16] = 77;
            yield return ["image.dac.dgc", "a.dgc", dgc, 1, 1, new byte[] { 77, 88, 99, 255 }];
        }
        // 14. PrimelGbcImage (v1 8bpp all-zero block => (0 - 128) = 128)
        {
            byte[] gbc = new byte[0x30 + 32];
            "GBCF"u8.CopyTo(gbc);
            BinaryPrimitives.WriteUInt32LittleEndian(gbc.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(gbc.AsSpan(0x0C, 4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(gbc.AsSpan(0x10, 2), 8);
            yield return ["image.primel.gbc", "a.gbc", gbc, 1, 1, new byte[] { 128, 128, 128, 255 }];
        }
        // 15. TriangleIafImage (packType 1 uncompressed 1x1 BMP)
        {
            byte[] bmp = Make1x1Bmp(55, 66, 77);
            byte[] iaf = new byte[4 + bmp.Length + 0x0C];
            BinaryPrimitives.WriteInt32LittleEndian(iaf.AsSpan(0, 4), bmp.Length);
            bmp.CopyTo(iaf, 4);
            BinaryPrimitives.WriteInt32LittleEndian(iaf.AsSpan(4 + bmp.Length + 8, 4), bmp.Length | (1 << 30));
            yield return ["image.triangle.iaf", "a.iaf", iaf, 1, 1, new byte[] { 55, 66, 77, 255 }];
        }
        // 16. Ps1TimImage (24bpp 2x1 RGB)
        yield return ["image.ps1.tim", "a.tim", MakePs1Tim(3, 2, 1, [1, 2, 3, 4, 5, 6]), 2, 1, new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 }];
        // 17. LiveMakerGalImage (uncompressed 1x1 24bpp)
        yield return ["image.livemaker.gal", "a.gal", MakeLiveMakerGal(1, 1, 24, zlib: false, shuffled: false, key: 0, [30, 20, 10, 0]), 1, 1, new byte[] { 10, 20, 30, 255 }];
    }

    [Theory]
    [MemberData(nameof(ImageCases))]
    public async Task Wave2ImagesDecodeAndCheckLimits(string formatId, string name, byte[] data, int w, int h, byte[] expectedRgba)
    {
        var dec = Assert.Single(Wave2Formats.Values.OfType<IImageDecoder>(), d => d.FormatId == formatId);
        using var src = new MemoryBinarySource(data);
        Assert.True(dec.Probe(name, src, Default.Limits).IsMatch, formatId);
        var res = await dec.DecodeAsync(name, src, Default);
        Assert.True(res.IsSuccess, $"{formatId}: {res.Error?.Message}");
        using var set = res.Value;
        var img = Assert.Single(set.Images);
        Assert.Equal(w, img.Width);
        Assert.Equal(h, img.Height);
        Assert.Equal(expectedRgba, img.Pixels);

        using var trunc = new MemoryBinarySource(data[..Math.Max(1, data.Length / 2)]);
        Assert.False((await dec.DecodeAsync(name, trunc, Default)).IsSuccess, $"{formatId} truncated");
        var limited = new OperationContext { Limits = Default.Limits with { MaxDecodedImageBytes = 3 } };
        Assert.False((await dec.DecodeAsync(name, src, limited)).IsSuccess, $"{formatId} limit");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await dec.DecodeAsync(name, src, new() { CancellationToken = new(true) }));
    }

    [Fact]
    public async Task UGosTxtImageComposesCompanionTile()
    {
        byte[] tile = Make1x1UGosBmp(2, 0, 0);
        byte[] txt = Encoding.ASCII.GetBytes("1,1,1\ntile@0,0.bmp\n");
        var resolver = new MapResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { ["tile@0,0.bmp"] = tile });
        var dec = Assert.IsAssignableFrom<IImageDecoder>(Wave2Formats["image.ugos.txt"]);
        using var src = new MemoryBinarySource(txt);
        Assert.True(dec.Probe("cg.txt", src, Default.Limits).IsMatch);
        var res = await dec.DecodeAsync("cg.txt", src, new() { CompanionResolver = resolver });
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal(new byte[] { 2, 0, 0, 255 }, Assert.Single(set.Images).Pixels);
        Assert.False((await dec.DecodeAsync("cg.txt", src, Default)).IsSuccess);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await dec.DecodeAsync("cg.txt", src, new() { CompanionResolver = resolver, CancellationToken = new(true) }));
    }

    [Fact]
    public async Task PictVariantsTimModesAndShuffledGalDecode()
    {
        var pict = Assert.IsAssignableFrom<IImageDecoder>(Wave2Formats["image.macintosh.pict"]);
        foreach (var (ver, prefix, magic) in new[] { (1, true, false), (1, false, true), (2, false, true) })
        {
            byte[] bytes = MakePict(ver, prefix, magic, 44, 55, 66);
            using var s = new MemoryBinarySource(bytes);
            Assert.True(pict.Probe("a.pict", s, Default.Limits).IsMatch);
            var r = await pict.DecodeAsync("a.pict", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            using var set = r.Value;
            Assert.Equal(new byte[] { 44, 55, 66, 255 }, Assert.Single(set.Images).Pixels);
        }

        var tim = Assert.IsAssignableFrom<IImageDecoder>(Wave2Formats["image.ps1.tim"]);
        // 4bpp CLUT (index 0 = 0x0000 transparent, index 1 = red 0x001F)
        using (var s = new MemoryBinarySource(MakePs1Tim(0, 4, 1, [0x10, 0x00], [0x0000, 0x001F])))
        {
            var r = await tim.DecodeAsync("a.tim", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            using var set = r.Value;
            byte[] px = Assert.Single(set.Images).Pixels;
            Assert.Equal(0, px[3]); // transparent 0x0000
            Assert.Equal(255, px[4]); // red
            Assert.Equal(255, px[7]); // opaque
        }
        // 8bpp CLUT (index 1 = blue 0x7C00)
        using (var s = new MemoryBinarySource(MakePs1Tim(1, 2, 1, [0, 1], [0x0000, 0x7C00])))
        {
            var r = await tim.DecodeAsync("a.tim", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            using var set = r.Value;
            byte[] px = Assert.Single(set.Images).Pixels;
            Assert.Equal(0, px[3]);
            Assert.Equal(255, px[6]); // blue
        }
        // 16bpp ABGR1555 (transparent 0x0000, green 0x03E0)
        using (var s = new MemoryBinarySource(MakePs1Tim(2, 2, 1, [0x00, 0x00, 0xE0, 0x03])))
        {
            var r = await tim.DecodeAsync("a.tim", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            using var set = r.Value;
            byte[] px = Assert.Single(set.Images).Pixels;
            Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 255, 0, 255 }, px);
        }

        // LiveMaker GAL zlib + shuffled with KnownKeys "2011"
        uint key2011 = '2' | ('0' << 8) | ('1' << 16) | ('1' << 24);
        byte[] galPx = [1, 2, 3, 0, 4, 5, 6, 0]; // 1x2 BGR padded stride=4
        byte[] galBytes = MakeLiveMakerGal(1, 2, 24, zlib: true, shuffled: true, key2011, galPx);
        var gal = Assert.IsAssignableFrom<IImageDecoder>(Wave2Formats["image.livemaker.gal"]);
        using (var s = new MemoryBinarySource(galBytes))
        {
            var r = await gal.DecodeAsync("s.gal", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            using var set = r.Value;
            Assert.Equal(new byte[] { 3, 2, 1, 255, 6, 5, 4, 255 }, Assert.Single(set.Images).Pixels);
        }
    }

    public static IEnumerable<object[]> AudioCases()
    {
        // 1. BlackCycVawAudio (packType 0 WAV)
        {
            byte[] wav = ClassicWavHelper.CreatePcmWav([1, 2, 3, 4], 22050, 1, 16, 1024);
            byte[] vaw = [.. MakeBlackCycHeader("PACKTYPE=0", 0x20564157u, wav.Length, 0, 0), .. wav];
            yield return ["audio.blackcyc.vaw", "a.vaw", vaw, "wav", wav];
        }
        // 2. AbogadoAdpAudio (1ch 22050Hz 2 samples = 1 byte)
        {
            byte[] adp = new byte[0xC4 + 1];
            BinaryPrimitives.WriteUInt32LittleEndian(adp.AsSpan(0, 4), 22050);
            BinaryPrimitives.WriteUInt16LittleEndian(adp.AsSpan(4, 2), 1);
            BinaryPrimitives.WriteInt32LittleEndian(adp.AsSpan(0xBC, 4), 2);
            BinaryPrimitives.WriteInt32LittleEndian(adp.AsSpan(0xC0, 4), 0xC4);
            adp[0xC4] = 0x00;
            yield return ["audio.abogado.adp", "a.adp", adp, "wav", new byte[] { 0, 0, 0, 0 }];
        }
        // 3. MebiusKoeAudio (Mebinya! .koe first 4 key bytes: 0xCE, 0xC5, 0x94, 0xE8)
        {
            byte[] wav = ClassicWavHelper.CreatePcmWav([1, 2, 3, 4], 22050, 1, 16, 1024);
            byte[] enc = (byte[])wav.Clone();
            byte[] k = [0xCE, 0xC5, 0x94, 0xE8];
            for (int i = 0; i < 4; i++) enc[44 + i] ^= k[i];
            yield return ["audio.mebius.koe", "a.koe", enc, "wav", wav];
        }
    }

    [Theory]
    [MemberData(nameof(AudioCases))]
    public async Task Wave2AudiosDecodeAndCheckLimits(string formatId, string name, byte[] data, string container, byte[] expected)
    {
        var dec = Assert.Single(Wave2Formats.Values.OfType<IAudioDecoder>(), d => d.FormatId == formatId);
        using var src = new MemoryBinarySource(data);
        Assert.True(dec.Probe(name, src, Default.Limits).IsMatch, formatId);
        var res = await dec.DecodeAsync(name, src, Default);
        Assert.True(res.IsSuccess, $"{formatId}: {res.Error?.Message}");
        Assert.Equal(container, res.Value.ContainerFormat);
        if (formatId is "audio.blackcyc.vaw" or "audio.mebius.koe")
            Assert.Equal(expected, res.Value.Data);
        else
            Assert.Equal(48, res.Value.Data.Length); // 44-byte WAV header + 4 PCM bytes

        using var trunc = new MemoryBinarySource(data[..Math.Max(1, data.Length / 2)]);
        Assert.False((await dec.DecodeAsync(name, trunc, Default)).IsSuccess, $"{formatId} truncated");
        var limited = new OperationContext { Limits = Default.Limits with { MaxMemoryCacheBytes = 3 } };
        Assert.False((await dec.DecodeAsync(name, src, limited)).IsSuccess, $"{formatId} limit");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await dec.DecodeAsync(name, src, new() { CancellationToken = new(true) }));
    }
}
