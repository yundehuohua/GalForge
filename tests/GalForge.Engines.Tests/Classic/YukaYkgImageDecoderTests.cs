using System.Buffers.Binary;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class YukaYkgImageDecoderTests
{
    private static byte[] EncodePng(int width, int height, Action<SKBitmap> draw)
    {
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        draw(bmp);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] ToGnp(byte[] png)
    {
        byte[] gnp = (byte[])png.Clone();
        gnp[1] = (byte)'G';
        gnp[3] = (byte)'P';
        return gnp;
    }

    private static byte[] BuildYkg(byte[]? color, byte[]? alpha, byte[]? regions = null, uint headerSize = 64)
    {
        uint colorOff = 0, colorLen = 0;
        uint alphaOff = 0, alphaLen = 0;
        uint regionOff = 0, regionLen = 0;
        uint pos = headerSize;

        if (color is { Length: > 0 })
        {
            colorOff = pos;
            colorLen = (uint)color.Length;
            pos += colorLen;
        }

        if (alpha is { Length: > 0 })
        {
            alphaOff = pos;
            alphaLen = (uint)alpha.Length;
            pos += alphaLen;
        }

        if (regions is { Length: > 0 })
        {
            regionOff = pos;
            regionLen = (uint)regions.Length;
            pos += regionLen;
        }

        byte[] buf = new byte[pos];
        "YKG000\0\0"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x08, 4), headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x28, 4), colorOff);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x2C, 4), colorLen);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x30, 4), alphaOff);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x34, 4), alphaLen);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x38, 4), regionOff);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x3C, 4), regionLen);

        color?.CopyTo(buf.AsSpan((int)colorOff));
        alpha?.CopyTo(buf.AsSpan((int)alphaOff));
        regions?.CopyTo(buf.AsSpan((int)regionOff));
        return buf;
    }

    private static byte[] BuildBmp24(int width, int height, byte[] topDownRgb)
    {
        int stride = (width * 3 + 3) & ~3;
        int imageSize = stride * height;
        byte[] bmp = new byte[54 + imageSize];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2, 4), (uint)bmp.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(34, 4), (uint)imageSize);

        for (int y = 0; y < height; y++)
        {
            int dstRow = 54 + (height - 1 - y) * stride;
            int srcRow = y * width * 3;
            for (int x = 0; x < width; x++)
            {
                bmp[dstRow + x * 3] = topDownRgb[srcRow + x * 3 + 2];
                bmp[dstRow + x * 3 + 1] = topDownRgb[srcRow + x * 3 + 1];
                bmp[dstRow + x * 3 + 2] = topDownRgb[srcRow + x * 3];
            }
        }

        return bmp;
    }

    [Fact]
    public async Task YukaYkg_DecodesGnpColorOnlyAndStandardPngAndExtensionless()
    {
        var decoder = new YukaYkgImageDecoder();
        byte[] png = EncodePng(2, 1, bmp =>
        {
            bmp.SetPixel(0, 0, new SKColor(200, 100, 50, 255));
            bmp.SetPixel(1, 0, new SKColor(10, 20, 30, 255));
        });

        byte[] gnpYkg = BuildYkg(ToGnp(png), null);
        using (var src = new MemoryBinarySource(gnpYkg))
        {
            Assert.True(decoder.Probe("sample_no_ext", src, Default.Limits).IsMatch);
            var res = await decoder.DecodeAsync("sample_no_ext", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal([200, 100, 50, 255, 10, 20, 30, 255], set.Images[0].Pixels);
            Assert.Equal("color", set.Metadata["ykg.kind"]);
            Assert.Equal("false", set.Metadata["ykg.hasAlpha"]);
            Assert.False(set.Metadata.ContainsKey("ykg.regions"));
        }

        byte[] pngYkg = BuildYkg(png, null);
        using (var src = new MemoryBinarySource(pngYkg))
        {
            var res = await decoder.DecodeAsync("plain.ykg", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal([200, 100, 50, 255, 10, 20, 30, 255], set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task YukaYkg_DecodesColorWithInvertedAlphaMask()
    {
        var decoder = new YukaYkgImageDecoder();
        byte[] colorGnp = ToGnp(EncodePng(3, 1, bmp =>
        {
            bmp.SetPixel(0, 0, new SKColor(10, 20, 30, 255));
            bmp.SetPixel(1, 0, new SKColor(40, 50, 60, 255));
            bmp.SetPixel(2, 0, new SKColor(70, 80, 90, 255));
        }));
        byte[] alphaGnp = ToGnp(EncodePng(3, 1, bmp =>
        {
            bmp.SetPixel(0, 0, new SKColor(255, 255, 255, 255)); // alpha -> 0
            bmp.SetPixel(1, 0, new SKColor(0, 0, 0, 255));       // alpha -> 255
            bmp.SetPixel(2, 0, new SKColor(100, 100, 100, 255)); // alpha -> 155
        }));

        byte[] regions = new byte[64];
        byte[] ykg = BuildYkg(colorGnp, alphaGnp, regions);
        using var src = new MemoryBinarySource(ykg);
        var res = await decoder.DecodeAsync("masked.ykg", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal([10, 20, 30, 0, 40, 50, 60, 255, 70, 80, 90, 155], set.Images[0].Pixels);
        Assert.Equal("color+alpha", set.Metadata["ykg.kind"]);
        Assert.Equal("true", set.Metadata["ykg.hasAlpha"]);
        Assert.Equal("2", set.Metadata["ykg.regions"]);
    }

    [Fact]
    public async Task YukaYkg_DecodesStandaloneMaskOnlyYkg()
    {
        var decoder = new YukaYkgImageDecoder();
        byte[] maskGnp = ToGnp(EncodePng(2, 1, bmp =>
        {
            bmp.SetPixel(0, 0, new SKColor(255, 255, 255, 255));
            bmp.SetPixel(1, 0, new SKColor(0, 0, 0, 255));
        }));

        byte[] ykg = BuildYkg(null, maskGnp);
        using var src = new MemoryBinarySource(ykg);
        var res = await decoder.DecodeAsync("mask_only.ykg", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal([255, 255, 255, 255, 0, 0, 0, 255], set.Images[0].Pixels);
        Assert.Equal("mask", set.Metadata["ykg.kind"]);
        Assert.Equal("true", set.Metadata["ykg.hasAlpha"]);
    }

    [Fact]
    public async Task YukaYkg_DecodesBmpPayloadWithRegionTable()
    {
        var decoder = new YukaYkgImageDecoder();
        byte[] bmp = BuildBmp24(2, 2,
        [
            255, 0, 0,   0, 255, 0,
            0, 0, 255,   12, 34, 56
        ]);
        byte[] regions = new byte[32];
        byte[] ykg = BuildYkg(bmp, null, regions);
        using var src = new MemoryBinarySource(ykg);
        var res = await decoder.DecodeAsync("anim.ykg", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal(
            [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 12, 34, 56, 255],
            set.Images[0].Pixels);
        Assert.Equal("1", set.Metadata["ykg.regions"]);
    }

    [Fact]
    public async Task YukaYkg_RejectsInvalidHeadersDimensionMismatchAndLimits()
    {
        var decoder = new YukaYkgImageDecoder();
        byte[] colorPng = EncodePng(2, 1, bmp =>
        {
            bmp.SetPixel(0, 0, new SKColor(1, 2, 3, 255));
            bmp.SetPixel(1, 0, new SKColor(4, 5, 6, 255));
        });
        byte[] valid = BuildYkg(colorPng, null);

        // MaxProbeBytes < 64
        using (var src = new MemoryBinarySource(valid))
        {
            Assert.False(decoder.Probe("a.ykg", src, new ResourceLimits { MaxProbeBytes = 63 }).IsMatch);
        }

        // Truncated header
        using (var src = new MemoryBinarySource(valid.AsMemory(0, 63)))
        {
            Assert.False(decoder.Probe("a.ykg", src, Default.Limits).IsMatch);
        }

        // headerSize < 64
        byte[] badHeaderSize = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badHeaderSize.AsSpan(0x08, 4), 60);
        using (var src = new MemoryBinarySource(badHeaderSize))
        {
            Assert.False(decoder.Probe("a.ykg", src, Default.Limits).IsMatch);
        }

        // Both data and alpha sections zero
        byte[] emptySections = new byte[64];
        "YKG000\0\0"u8.CopyTo(emptySections);
        BinaryPrimitives.WriteUInt32LittleEndian(emptySections.AsSpan(0x08, 4), 64);
        using (var src = new MemoryBinarySource(emptySections))
        {
            Assert.False(decoder.Probe("a.ykg", src, Default.Limits).IsMatch);
        }

        // Out-of-bounds section size
        byte[] oob = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(oob.AsSpan(0x2C, 4), (uint)colorPng.Length + 1);
        using (var src = new MemoryBinarySource(oob))
        {
            Assert.False(decoder.Probe("a.ykg", src, Default.Limits).IsMatch);
        }

        // Color / alpha dimension mismatch
        byte[] wrongAlpha = EncodePng(1, 1, bmp => bmp.SetPixel(0, 0, new SKColor(0, 0, 0, 255)));
        using (var src = new MemoryBinarySource(BuildYkg(colorPng, wrongAlpha)))
        {
            var res = await decoder.DecodeAsync("mismatch.ykg", src, Default);
            Assert.False(res.IsSuccess);
        }

        // MaxDecodedImageBytes limit
        using (var src = new MemoryBinarySource(valid))
        {
            var res = await decoder.DecodeAsync("big.ykg", src, new OperationContext { Limits = new() { MaxDecodedImageBytes = 4 } });
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
        }

        // MaxMemoryCacheBytes limit
        using (var src = new MemoryBinarySource(valid))
        {
            var res = await decoder.DecodeAsync("bigcache.ykg", src, new OperationContext { Limits = new() { MaxMemoryCacheBytes = 8 } });
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
        }
    }
}
