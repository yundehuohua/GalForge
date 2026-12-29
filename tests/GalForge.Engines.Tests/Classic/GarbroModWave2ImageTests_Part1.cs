using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class GarbroModWave2ImageTests_Part1
{
    private static byte[] MakeBmp2x2(byte r, byte g, byte b)
    {
        using var bmp = new SKBitmap(2, 2, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(new SKColor(r, g, b, 255));
        // Build clean 24bpp BMP (2x2, stride=8, total=54+16=70)
        byte[] buf = new byte[70];
        "BM"u8.CopyTo(buf.AsSpan(0, 2));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(2, 4), buf.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(18, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(22, 4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(28, 2), 24);
        for (int y = 0; y < 2; y++)
        for (int x = 0; x < 2; x++)
        {
            int o = 54 + y * 8 + x * 3;
            buf[o] = b; buf[o + 1] = g; buf[o + 2] = r;
        }
        return buf;
    }

    private static byte[] EncodeImage(SKEncodedImageFormat fmt, int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(fmt, 100);
        return data.ToArray();
    }

    private static byte[] MakeLzssLiterals(byte[] raw)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < raw.Length; i += 8)
        {
            int n = Math.Min(8, raw.Length - i);
            byte flag = (byte)((1 << n) - 1);
            ms.WriteByte(flag);
            ms.Write(raw, i, n);
        }
        return ms.ToArray();
    }

    private static byte[] MakeQnt2x2(byte r, byte g, byte b)
    {
        byte[] rawRgb = new byte[12];
        for (int i = 0; i < 4; i++) { rawRgb[i * 3] = b; rawRgb[i * 3 + 1] = g; rawRgb[i * 3 + 2] = r; }
        byte[] z = Z(rawRgb);
        byte[] qnt = new byte[0x44 + z.Length];
        "QNT\0"u8.CopyTo(qnt.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(qnt.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(qnt.AsSpan(8, 4), 0x44);
        BinaryPrimitives.WriteUInt32LittleEndian(qnt.AsSpan(0x14, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(qnt.AsSpan(0x18, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(qnt.AsSpan(0x1C, 4), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(qnt.AsSpan(0x24, 4), (uint)z.Length);
        Buffer.BlockCopy(z, 0, qnt, 0x44, z.Length);
        return qnt;
    }

    private sealed class DictResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context)
        {
            if (files.TryGetValue(relativePath.Replace('\\', '/'), out byte[]? data))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, relativePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativeDirectory, CancellationToken cancellationToken)
            => ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToList());
    }

    [Fact]
    public void Part1Decoders_RejectAllZeroBuffers()
    {
        IImageDecoder[] decoders =
        [
            new AliceDcfImageDecoder(), new ArtemisNekoPngImageDecoder(), new YuRisYdgImageDecoder(),
            new MalieDziImageDecoder(), new MnoVioletDifImageDecoder(),
            new QlieArgbImageDecoder(), new RealLiveG00JpegImageDecoder(), new AzSysTyp1ImageDecoder(),
            new CmvsPsbImageDecoder(), new SilkyMmoImageDecoder(), new SilkyGrdImageDecoder(),
            new SilkyIgfImageDecoder(), new SilkyMfgImageDecoder(), new SilkyRmskImageDecoder(),
            new SilkyZitImageDecoder(), new BasilBcfImageDecoder(), new BasilNg3ImageDecoder(),
            new BlackRainbowBmdImageDecoder(), new BlackRainbowBmzImageDecoder(), new CadathCgfImageDecoder(),
            new EushullyGpImageDecoder(),
        ];
        using var zeros = new MemoryBinarySource(new byte[200]);
        foreach (var d in decoders)
        foreach (var ext in d.KnownExtensions)
            Assert.False(d.Probe("sample" + ext, zeros, Default.Limits).IsMatch, d.FormatId);
    }

    [Fact]
    public async Task ArtemisNekoPng_And_YuRisYdg_Decode()
    {
        byte[] webp = EncodeImage(SKEncodedImageFormat.Webp, 2, 2, new SKColor(200, 100, 50, 255));
        using var ms = new MemoryStream();
        byte[] hdr = new byte[0x40];
        int off = 0x40;
        for (int i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(i * 4, 4), off);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(32 + i * 4, 4), webp.Length);
            off += webp.Length;
        }
        ms.Write(hdr);
        for (int i = 0; i < 8; i++)
        {
            byte[] slice = (byte[])webp.Clone();
            for (int j = 0; j < 16; j++) slice[j] += (byte)(0x77 * j);
            ms.Write(slice);
        }
        var neko = new ArtemisNekoPngImageDecoder();
        using (var s = new MemoryBinarySource(ms.ToArray()))
        {
            Assert.True(neko.Probe("a.png", s, Default.Limits).IsMatch);
            var r = await neko.DecodeAsync("a.png", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(2, r.Value.Images[0].Width);
            Assert.Equal(16, r.Value.Images[0].Height);
        }

        // YU-RIS YDG with QOI slice (1x1 red pixel)
        byte[] qoi = [.. "qoif"u8, 0, 0, 0, 1, 0, 0, 0, 1, 4, 0, 0xFF, 255, 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 1];
        byte[] ydg = new byte[0x30 + 4 + 16 + qoi.Length];
        "YDG\0YU-RIS"u8.CopyTo(ydg.AsSpan(0, 10));
        BinaryPrimitives.WriteInt32LittleEndian(ydg.AsSpan(0x10, 4), 0x30);
        BinaryPrimitives.WriteUInt16LittleEndian(ydg.AsSpan(0x20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ydg.AsSpan(0x22, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(ydg.AsSpan(0x30, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ydg.AsSpan(0x34, 4), 0x30 + 20);
        BinaryPrimitives.WriteUInt32LittleEndian(ydg.AsSpan(0x38, 4), (uint)qoi.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(ydg.AsSpan(0x3C, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(ydg.AsSpan(0x3E, 2), 1);
        Buffer.BlockCopy(qoi, 0, ydg, 0x30 + 20, qoi.Length);
        var ydgDec = new YuRisYdgImageDecoder();
        using (var s = new MemoryBinarySource(ydg))
        {
            Assert.True(ydgDec.Probe("a.ydg", s, Default.Limits).IsMatch);
            var r = await ydgDec.DecodeAsync("a.ydg", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)255, r.Value.Images[0].Pixels[0]);
        }
    }

    [Fact]
    public async Task QlieArgb_AzSysTyp1_And_G00Jpeg_Decode()
    {
        byte[] jpeg = EncodeImage(SKEncodedImageFormat.Jpeg, 2, 2, new SKColor(120, 60, 30, 255));
        byte[] mask = EncodeImage(SKEncodedImageFormat.Png, 2, 2, new SKColor(80, 80, 80, 255));
        byte[] argb = new byte[0x19 + jpeg.Length + mask.Length];
        "ARGBSaveData1\0"u8.CopyTo(argb.AsSpan(0, 14));
        argb[0x10] = 3;
        BinaryPrimitives.WriteUInt32LittleEndian(argb.AsSpan(0x11, 4), (uint)jpeg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(argb.AsSpan(0x15, 4), (uint)mask.Length);
        Buffer.BlockCopy(jpeg, 0, argb, 0x19, jpeg.Length);
        Buffer.BlockCopy(mask, 0, argb, 0x19 + jpeg.Length, mask.Length);
        var argbDec = new QlieArgbImageDecoder();
        using (var s = new MemoryBinarySource(argb))
        {
            Assert.True(argbDec.Probe("a.argb", s, Default.Limits).IsMatch);
            var r = await argbDec.DecodeAsync("a.argb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(80, r.Value.Images[0].Pixels[3]);
        }

        // RealLive G00 JPEG
        byte[] g00Key =
        [
            0x45, 0x0C, 0x85, 0xC0, 0x75, 0x14, 0xE5, 0x5D, 0x8B, 0x55, 0xEC, 0xC0, 0x5B, 0x8B, 0xC3, 0x8B,
            0x81, 0xFF, 0x00, 0x00, 0x04, 0x00, 0x85, 0xFF, 0x6A, 0x00, 0x76, 0xB0, 0x43, 0x00, 0x76, 0x49,
            0x00, 0x8B, 0x7D, 0xE8, 0x8B, 0x75, 0xA1, 0xE0, 0x0C, 0x85, 0xC0, 0xC0, 0x75, 0x78, 0x30, 0x44,
            0x00, 0x85, 0xFF, 0x76, 0x37, 0x81, 0x1D, 0xD0, 0xFF, 0x00, 0x00, 0x75, 0x44, 0x8B, 0xB0, 0x43,
            0x45, 0xF8, 0x8D, 0x55, 0xFC, 0x52, 0x00, 0x76, 0x68, 0x00, 0x00, 0x04, 0x00, 0x6A, 0x43, 0x8B,
            0xB1, 0x43, 0x00, 0x6A, 0x05, 0xFF, 0x50, 0xFF, 0xD3, 0xA1, 0xE0, 0x04, 0x00, 0x56, 0x15, 0x2C,
            0x44, 0x00, 0x85, 0xC0, 0x74, 0x09, 0xC3, 0xA1, 0x5F, 0x5E, 0x33, 0x8B, 0xE5, 0x5D, 0xE0, 0x30,
            0x04, 0x00, 0x81, 0xC6, 0x00, 0x00, 0x81, 0xEF, 0x04, 0x00, 0x85, 0x30, 0x44, 0x00, 0x00, 0x00,
            0x5D, 0xC3, 0x8B, 0x55, 0xF8, 0x8D, 0x5E, 0x5B, 0x4D, 0xFC, 0x51, 0xC4, 0x04, 0x5F, 0x8B, 0xE5,
            0x43, 0x00, 0xEB, 0xD8, 0x8B, 0x45, 0xFF, 0x15, 0xE8, 0x83, 0xC0, 0x57, 0x56, 0x52, 0x2C, 0xB1,
            0x01, 0x00, 0x8B, 0x7D, 0xE8, 0x89, 0x00, 0xE8, 0x45, 0xF4, 0x8B, 0x20, 0x50, 0x6A, 0x47, 0x28,
            0x00, 0x50, 0x53, 0xFF, 0x15, 0x34, 0xE4, 0x6A, 0xB1, 0x43, 0x00, 0x0C, 0x8B, 0x45, 0x00, 0x6A,
            0x8B, 0x4D, 0xEC, 0x89, 0x08, 0x8A, 0x85, 0xC0, 0x45, 0xF0, 0x84, 0x8B, 0x45, 0x10, 0x74, 0x05,
            0xF5, 0x28, 0x01, 0x00, 0x83, 0xC4, 0x52, 0x6A, 0x08, 0x89, 0x45, 0x83, 0xC2, 0x20, 0x00, 0xE8,
            0xE8, 0xF4, 0xFB, 0xFF, 0xFF, 0x8B, 0x8B, 0x5D, 0x45, 0x0C, 0x83, 0xC0, 0x74, 0xC5, 0xF8, 0x53,
            0xC4, 0x08, 0x85, 0xC0, 0x75, 0x56, 0x30, 0x44, 0x8B, 0x1D, 0xD0, 0xF0, 0xA1, 0xE0, 0x00, 0x83,
        ];
        byte[] g00 = new byte[5 + jpeg.Length];
        g00[0] = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(g00.AsSpan(1, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(g00.AsSpan(3, 2), 2);
        for (int i = 0; i < jpeg.Length; i++) g00[5 + i] = (byte)(jpeg[i] ^ g00Key[i & 0xFF]);
        var g00Dec = new RealLiveG00JpegImageDecoder();
        using (var s = new MemoryBinarySource(g00))
        {
            Assert.True(g00Dec.Probe("a.g00", s, Default.Limits).IsMatch);
            var r = await g00Dec.DecodeAsync("a.g00", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(2, r.Value.Images[0].Width);
        }

        // AZ System TYP1 single-stream 32bpp
        byte[] z = Z([10, 20, 30, 255]);
        byte[] typ1 = new byte[0x0E + z.Length];
        "TYP1"u8.CopyTo(typ1.AsSpan(0, 4));
        typ1[4] = 32;
        BinaryPrimitives.WriteUInt16LittleEndian(typ1.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(typ1.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(typ1.AsSpan(0x0A, 4), (uint)z.Length);
        Buffer.BlockCopy(z, 0, typ1, 0x0E, z.Length);
        var typ1Dec = new AzSysTyp1ImageDecoder();
        using (var s = new MemoryBinarySource(typ1))
        {
            Assert.True(typ1Dec.Probe("a.cpb", s, Default.Limits).IsMatch);
            var r = await typ1Dec.DecodeAsync("a.cpb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)30, r.Value.Images[0].Pixels[0]);
        }
    }

    [Fact]
    public async Task DziReadsEachGridOnceAndChecksTheTotalBudget()
    {
        var resolver = new DictResolver(new()
        {
            ["tex/red.png"] = EncodeImage(SKEncodedImageFormat.Png, 1, 1, new SKColor(200, 0, 0)),
            ["tex/green.png"] = EncodeImage(SKEncodedImageFormat.Png, 1, 1, new SKColor(0, 150, 0))
        });
        var decoder = new MalieDziImageDecoder();
        using var input = new MemoryBinarySource("DZI\n257,1\n2\n2,1\n,red\n1,1\ngreen\n"u8.ToArray());
        var result = await decoder.DecodeAsync("a.dzi", input, Default.WithCompanionResolver(resolver));
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal(2, set.Images.Count);
        Assert.Equal(257, set.Images[0].Width);
        Assert.Equal(200, set.Images[0].Pixels[1024]);
        Assert.Equal(256, set.Images[1].Width);
        Assert.Equal(150, set.Images[1].Pixels[1]);
        var small = new OperationContext { CompanionResolver = resolver, Limits = new ResourceLimits { MaxDecodedImageBytes = 2048 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.dzi", input, small)).Error?.Code);
        using var broken = new MemoryBinarySource("DZI\n1,1\n2\n1,1\nred\n"u8.ToArray());
        Assert.False((await decoder.DecodeAsync("a.dzi", broken, Default.WithCompanionResolver(resolver))).IsSuccess);
    }

    [Fact]
    public async Task CompanionFormats_AliceDcf_MalieDzi_MnoVioletDif_And_CmvsPsb()
    {
        // AliceSoft DCF (standalone fallback returns embedded QNT)
        byte[] qnt = MakeQnt2x2(10, 20, 30);
        byte[] baseName = Encoding.Latin1.GetBytes("b");
        byte rShift = (byte)(((baseName[0] >> 2) | (baseName[0] << 6)) & 0xFF); // rot right by (1%7+1)=2
        byte[] dcf = new byte[0x1C + 1 + 8 + qnt.Length];
        "dcf "u8.CopyTo(dcf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dcf.AsSpan(4, 4), 0x15);
        BinaryPrimitives.WriteInt32LittleEndian(dcf.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dcf.AsSpan(0x0C, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(dcf.AsSpan(0x10, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(dcf.AsSpan(0x14, 4), 24);
        BinaryPrimitives.WriteInt32LittleEndian(dcf.AsSpan(0x18, 4), 1);
        dcf[0x1C] = rShift;
        "dcgd"u8.CopyTo(dcf.AsSpan(0x1D, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dcf.AsSpan(0x21, 4), (uint)qnt.Length);
        Buffer.BlockCopy(qnt, 0, dcf, 0x25, qnt.Length);
        var dcfDec = new AliceDcfImageDecoder();
        using (var s = new MemoryBinarySource(dcf))
        {
            Assert.True(dcfDec.Probe("a.dcf", s, Default.Limits).IsMatch);
            var r = await dcfDec.DecodeAsync("a.dcf", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            using var result = r.Value;
            using var original = new MemoryBinarySource(qnt);
            using var expected = (await new AliceQntImageDecoder().DecodeAsync("a.qnt", original, Default)).Value;
            Assert.Equal(expected.Images[0].Pixels, result.Images[0].Pixels);
            using var truncated = new MemoryBinarySource(dcf[..^1]);
            Assert.False((await dcfDec.DecodeAsync("a.dcf", truncated, Default)).IsSuccess);
        }

        // Malie DZI with companion tile resolver
        byte[] pngTile = EncodeImage(SKEncodedImageFormat.Png, 2, 2, new SKColor(50, 150, 250, 255));
        byte[] dzi = Encoding.ASCII.GetBytes("DZI\r\n2,2\r\n1\r\n1,1\r\ntile0\r\n");
        var dziDec = new MalieDziImageDecoder();
        using (var s = new MemoryBinarySource(dzi))
        {
            Assert.True(dziDec.Probe("a.dzi", s, Default.Limits).IsMatch);
            var ctx = new OperationContext { CompanionResolver = new DictResolver(new() { ["tex/tile0.png"] = pngTile }) };
            var r = await dziDec.DecodeAsync("a.dzi", s, ctx);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)50, r.Value.Images[0].Pixels[0]);
            byte[] mgf = [.. "MalieGF\0"u8, .. pngTile[8..]];
            var mgfCtx = Default.WithCompanionResolver(new DictResolver(new() { ["tex/tile0.mgf"] = mgf }));
            using var padded = new MemoryBinarySource("DZI\n3,3\n1\n1,1\ntile0\n"u8.ToArray());
            var mgfResult = await dziDec.DecodeAsync("a.dzi", padded, mgfCtx);
            Assert.True(mgfResult.IsSuccess, mgfResult.Error?.Message);
            using var tiled = mgfResult.Value;
            Assert.Equal(3, tiled.Images[0].Width);
            Assert.Equal(50, tiled.Images[0].Pixels[0]);
            Assert.Equal(0, tiled.Images[0].Pixels[^1]);
            var missing = await dziDec.DecodeAsync("a.dzi", s, Default);
            Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error?.Code);
        }

        // M no Violet DIF missing companion reports MissingCompanion
        byte[] dif = new byte[0x7C + 10];
        "dif\0base\0"u8.CopyTo(dif.AsSpan(0, 9));
        BinaryPrimitives.WriteInt32LittleEndian(dif.AsSpan(0x68, 4), 5);
        BinaryPrimitives.WriteInt32LittleEndian(dif.AsSpan(0x6C, 4), 8);
        BinaryPrimitives.WriteInt32LittleEndian(dif.AsSpan(0x70, 4), 5);
        BinaryPrimitives.WriteInt32LittleEndian(dif.AsSpan(0x78, 4), 1);
        var difDec = new MnoVioletDifImageDecoder();
        using (var s = new MemoryBinarySource(dif))
        {
            Assert.True(difDec.Probe("a.dif", s, Default.Limits).IsMatch);
            var missing = await difDec.DecodeAsync("a.dif", s, Default);
            Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error?.Code);
        }

        // CMVS PSBP method 2 (1x1 BGR24)
        byte[] psb = new byte[0x14 + 24 + 6 + 0x13];
        "PSBP"u8.CopyTo(psb.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(psb.AsSpan(4, 4), 0x14);
        BinaryPrimitives.WriteUInt16LittleEndian(psb.AsSpan(0x0C, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(psb.AsSpan(0x0E, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(psb.AsSpan(0x10, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(psb.AsSpan(0x12, 2), 24);
        // Bit lengths = 1 each (3 bytes total); data lengths = 1 each (3 bytes total)
        BinaryPrimitives.WriteInt32LittleEndian(psb.AsSpan(0x14, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(psb.AsSpan(0x18, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(psb.AsSpan(0x1C, 4), 1);
        // bit flags all 0 at 0x20..0x22
        BinaryPrimitives.WriteInt32LittleEndian(psb.AsSpan(0x23, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(psb.AsSpan(0x27, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(psb.AsSpan(0x2B, 4), 1);
        psb[0x2F] = 11; psb[0x30] = 22; psb[0x31] = 33; // B, G, R
        // Tail is all zero -> header decryption is identity!
        var psbDec = new CmvsPsbImageDecoder();
        using (var s = new MemoryBinarySource(psb))
        {
            Assert.True(psbDec.Probe("a.psb", s, Default.Limits).IsMatch);
            var r = await psbDec.DecodeAsync("a.psb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)33, r.Value.Images[0].Pixels[0]);
            Assert.Equal((byte)22, r.Value.Images[0].Pixels[1]);
            Assert.Equal((byte)11, r.Value.Images[0].Pixels[2]);
        }
    }

    [Fact]
    public async Task SilkyAndClassic1_AllDecodeRoundTrip()
    {
        // Silky GRD
        byte[] bmp = MakeBmp2x2(200, 100, 50);
        byte[] grdLz = MakeLzssLiterals(bmp);
        byte[] grd = new byte[12 + grdLz.Length];
        "CMP_"u8.CopyTo(grd.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(grd.AsSpan(8, 4), (uint)bmp.Length);
        Buffer.BlockCopy(grdLz, 0, grd, 12, grdLz.Length);
        using (var s = new MemoryBinarySource(grd))
        {
            var d = new SilkyGrdImageDecoder();
            Assert.True(d.Probe("a.grd", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.grd", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)200, r.Value.Images[0].Pixels[0]);
        }

        // Silky IGF (unpacked 24bpp 1x1)
        byte[] igf = new byte[0x14 + 3];
        "ZEUS"u8.CopyTo(igf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(igf.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(igf.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(igf.AsSpan(0x10, 4), 24);
        igf[0x14] = 5; igf[0x15] = 10; igf[0x16] = 15;
        using (var s = new MemoryBinarySource(igf))
        {
            var d = new SilkyIgfImageDecoder();
            Assert.True(d.Probe("a.igf", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.igf", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)15, r.Value.Images[0].Pixels[0]);
        }

        // Silky MFG (MFG_ 1x1 32bpp)
        byte[] mfg = new byte[0x14 + 4];
        "MFG_"u8.CopyTo(mfg.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(mfg.AsSpan(4, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(mfg.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mfg.AsSpan(0xC, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mfg.AsSpan(0x10, 4), 4);
        mfg[0x14] = 1; mfg[0x15] = 2; mfg[0x16] = 3; mfg[0x17] = 255;
        using (var s = new MemoryBinarySource(mfg))
        {
            var d = new SilkyMfgImageDecoder();
            Assert.True(d.Probe("a.mfp", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.mfp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)3, r.Value.Images[0].Pixels[0]);
        }

        // Silky ZIT (0x1803 1x1)
        byte[] zit = new byte[0x13];
        BinaryPrimitives.WriteUInt32LittleEndian(zit.AsSpan(0, 4), 0x1803545Au);
        BinaryPrimitives.WriteUInt16LittleEndian(zit.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(zit.AsSpan(10, 2), 1);
        zit[0x10] = 4; zit[0x11] = 5; zit[0x12] = 6;
        using (var s = new MemoryBinarySource(zit))
        {
            var d = new SilkyZitImageDecoder();
            Assert.True(d.Probe("a.zit", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.zit", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)6, r.Value.Images[0].Pixels[0]);
        }

        // Silky RMSK (1x1 literal 0xAA: bit 1 + 0xAA)
        byte[] rmsk = new byte[0x10];
        "Rmsk"u8.CopyTo(rmsk.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(rmsk.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(rmsk.AsSpan(10, 2), 1);
        rmsk[0x0E] = 0b1_1010101; rmsk[0x0F] = 0b0_0000000;
        using (var s = new MemoryBinarySource(rmsk))
        {
            var d = new SilkyRmskImageDecoder();
            Assert.True(d.Probe("a.msk", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.msk", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)0xAA, r.Value.Images[0].Pixels[0]);
        }

        // BasiL BCF (1x1 24bpp literals)
        byte[] bcf = new byte[0x20 + 3 + 1];
        "BCF\0"u8.CopyTo(bcf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(bcf.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bcf.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bcf.AsSpan(8, 4), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(bcf.AsSpan(0x10, 4), 0x20);
        BinaryPrimitives.WriteUInt32LittleEndian(bcf.AsSpan(0x14, 4), 0x23);
        bcf[0x20] = 7; bcf[0x21] = 8; bcf[0x22] = 9;
        using (var s = new MemoryBinarySource(bcf))
        {
            var d = new BasilBcfImageDecoder();
            Assert.True(d.Probe("a.bcf", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.bcf", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)9, r.Value.Images[0].Pixels[0]);
        }

        // BasiL NG3 (1x1 indexed literal ctl=1, idx=5)
        byte[] ng3 = new byte[0xC + 768 + 2];
        "NG3\0"u8.CopyTo(ng3.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(ng3.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ng3.AsSpan(8, 4), 1);
        ng3[0xC + 5 * 3] = 10; ng3[0xC + 5 * 3 + 1] = 20; ng3[0xC + 5 * 3 + 2] = 30;
        ng3[^2] = 1; ng3[^1] = 5;
        using (var s = new MemoryBinarySource(ng3))
        {
            var d = new BasilNg3ImageDecoder();
            Assert.True(d.Probe("a.ng3", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.ng3", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)30, r.Value.Images[0].Pixels[0]);
        }

        // BlackRainbow BMD
        byte[] bmdLz = MakeLzssLiterals([10, 20, 30, 200]);
        byte[] bmd = new byte[0x14 + bmdLz.Length];
        "_BMD"u8.CopyTo(bmd.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(bmd.AsSpan(4, 4), (uint)bmdLz.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bmd.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bmd.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bmd.AsSpan(0x10, 4), 1);
        Buffer.BlockCopy(bmdLz, 0, bmd, 0x14, bmdLz.Length);
        using (var s = new MemoryBinarySource(bmd))
        {
            var d = new BlackRainbowBmdImageDecoder();
            Assert.True(d.Probe("a.bmd", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.bmd", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)30, r.Value.Images[0].Pixels[0]);
            Assert.Equal((byte)200, r.Value.Images[0].Pixels[3]);
        }

        // BlackRainbow BMZ
        byte[] zBmp = Z(bmp);
        byte[] bmz = new byte[8 + zBmp.Length];
        "ZLC3"u8.CopyTo(bmz.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(bmz.AsSpan(4, 4), (uint)bmp.Length);
        Buffer.BlockCopy(zBmp, 0, bmz, 8, zBmp.Length);
        using (var s = new MemoryBinarySource(bmz))
        {
            var d = new BlackRainbowBmzImageDecoder();
            Assert.True(d.Probe("a.bmz", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.bmz", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)200, r.Value.Images[0].Pixels[0]);
        }

        // Cadath CGF (method 3 zlib delta, 1x1 24bpp)
        byte[] chB = Z([11]); byte[] chG = Z([22]); byte[] chR = Z([33]);
        using (var ms = new MemoryStream())
        {
            ms.Write("CGF\x1A"u8); ms.WriteByte(3); ms.WriteByte(24);
            ms.Write(BitConverter.GetBytes((ushort)1)); ms.Write(BitConverter.GetBytes((ushort)1));
            foreach (var ch in new[] { chB, chG, chR })
            {
                ms.Write(BitConverter.GetBytes(4 + ch.Length));
                ms.Write(BitConverter.GetBytes(1));
                ms.Write(ch);
            }
            using var s = new MemoryBinarySource(ms.ToArray());
            var d = new CadathCgfImageDecoder();
            Assert.True(d.Probe("a.cgf", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.cgf", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)33, r.Value.Images[0].Pixels[0]);
        }

        // Eushully GP (method 0, 1x1 24bpp RGB)
        byte[] gp = new byte[0x0D + 3];
        gp[0] = 0; gp[1] = 0; gp[4] = 24;
        BinaryPrimitives.WriteInt32LittleEndian(gp.AsSpan(5, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(gp.AsSpan(9, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(gp.AsSpan(11, 2), 1);
        gp[0x0D] = 44; gp[0x0E] = 55; gp[0x0F] = 66;
        using (var s = new MemoryBinarySource(gp))
        {
            var d = new EushullyGpImageDecoder();
            Assert.True(d.Probe("a.gpcf", s, Default.Limits).IsMatch);
            var r = await d.DecodeAsync("a.gpcf", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal((byte)44, r.Value.Images[0].Pixels[0]);
        }
    }
}
