using System.Buffers.Binary;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class Hg3EmbeddedTests
{
    private static byte[] Tag(string name, byte[] payload, bool isLast)
    {
        byte[] nameBytes = new byte[8];
        byte[] ascii = Encoding.ASCII.GetBytes(name);
        Assert.True(ascii.Length <= 8);
        ascii.CopyTo(nameBytes, 0);
        int step = isLast ? 0 : checked(16 + payload.Length);
        return [.. nameBytes, .. I(step), .. I(payload.Length), .. payload];
    }

    private static byte[] StdInfo(int w, int h, int depth, int offsetX = 0, int offsetY = 0, int? canvasW = null, int? canvasH = null)
    {
        return
        [
            .. I(w), .. I(h), .. I(depth),
            .. I(offsetX), .. I(offsetY),
            .. I(canvasW ?? w), .. I(canvasH ?? h),
            .. new byte[12]
        ];
    }

    private static byte[] Frame(int id, bool isLast, params (string Name, byte[] Payload)[] tags)
    {
        using var body = new MemoryStream();
        for (int i = 0; i < tags.Length; i++)
        {
            body.Write(Tag(tags[i].Name, tags[i].Payload, i == tags.Length - 1));
        }
        byte[] payload = body.ToArray();
        int next = isLast ? 0 : checked(8 + payload.Length);
        return [.. I(next), .. I(id), .. payload];
    }

    private static byte[] Hg3(params (int Id, (string Name, byte[] Payload)[] Tags)[] frames)
    {
        using var file = new MemoryStream();
        file.Write("HG-3"u8);
        file.Write(I(12));
        file.Write(I(0x300));
        for (int i = 0; i < frames.Length; i++)
        {
            file.Write(Frame(frames[i].Id, i == frames.Length - 1, frames[i].Tags));
        }
        return file.ToArray();
    }

    private static byte[] AlphaTag(byte[] alpha, uint? overridePackedLen = null, uint? overrideOrigLen = null)
    {
        byte[] packed = Z(alpha);
        uint packedLen = overridePackedLen ?? (uint)packed.Length;
        uint origLen = overrideOrigLen ?? (uint)alpha.Length;
        return [.. I((int)packedLen), .. I((int)origLen), .. packed];
    }

    private static byte[] EncodeRgba(int width, int height, byte[] rgba, SKEncodedImageFormat format, bool losslessWebp = false)
    {
        SKAlphaType alphaType = format == SKEncodedImageFormat.Jpeg ? SKAlphaType.Opaque : SKAlphaType.Unpremul;
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, alphaType));
        Span<byte> dest = bitmap.GetPixelSpan();
        for (int y = 0; y < height; y++)
            rgba.AsSpan(y * width * 4, width * 4).CopyTo(dest[(y * bitmap.RowBytes)..]);
        using var pixmap = bitmap.PeekPixels();
        using SKData? data = losslessWebp
            ? pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 100))
            : pixmap.Encode(format, 100);
        Assert.NotNull(data);
        return data!.ToArray();
    }

    private static byte[] SolidRgba(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }
        return rgba;
    }

    private static byte[] StandardSliceBody1x1()
    {
        // Interleaved bit pairs yield 2,4,6,1 => signed deltas +1,+2,+3,-1 => RGBA [3,2,1,255].
        byte[] values = Z([0, 0, 20, 98]);
        byte[] commands = Z([9, 1]);
        return [.. I(0), .. I(1), .. I(values.Length), .. I(4), .. I(commands.Length), .. I(2), .. values, .. commands];
    }

    private static void AssertRgbNear(byte expectedR, byte expectedG, byte expectedB, ReadOnlySpan<byte> actual, int index, int tolerance = 4)
    {
        Assert.InRange(Math.Abs(actual[index] - expectedR), 0, tolerance);
        Assert.InRange(Math.Abs(actual[index + 1] - expectedG), 0, tolerance);
        Assert.InRange(Math.Abs(actual[index + 2] - expectedB), 0, tolerance);
    }

    [Fact]
    public async Task SmallFramesMayHaveZeroPaddingAfterAllFourPlanes()
    {
        byte[] data = new byte[1024];
        data[2] = 20;
        data[3] = 98;
        byte[] commands = Z([1, 8, 0, 0, 1, 0]);
        byte[] MakeFrame()
        {
            var packed = Z(data);
            byte[] body = [.. I(0), .. I(1), .. I(packed.Length), .. I(1024), .. I(commands.Length), .. I(6),
                .. packed, .. commands];
            return Hg3((0, [("stdinfo", StdInfo(1, 1, 32)), ("img0000", body)]));
        }
        var decoder = new Hg3ImageDecoder();
        using var source = new MemoryBinarySource(MakeFrame());
        using var set = (await decoder.DecodeAsync("x.hg3", source, Default)).Value;
        Assert.Equal(new byte[] {3,2,1,255}, set.Images.Single().Pixels);
        var low = new OperationContext { Limits = new() { MaxMemoryCacheBytes = 1500 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("x.hg3", source, low)).Error?.Code);
        data[^1] = 1;
        using var bad = new MemoryBinarySource(MakeFrame());
        Assert.False((await decoder.DecodeAsync("x.hg3", bad, Default)).IsSuccess);
    }

    [Fact]
    public async Task JpegImgModeExchangesRedAndBlue()
    {
        var jpeg = EncodeRgba(2, 2, SolidRgba(2, 2, 30, 60, 220), SKEncodedImageFormat.Jpeg);
        byte[] file = Hg3((0, [("stdinfo", StdInfo(2, 2, 24)), ("img_jpg", jpeg), ("imgmode", I(1))]));
        using var source = new MemoryBinarySource(file);
        using var set = (await new Hg3ImageDecoder().DecodeAsync("a.hg3", source, Default)).Value;
        AssertRgbNear(220, 60, 30, set.Images.Single().Pixels, 0);
    }

    [Fact]
    public async Task EmbeddedJpegPlainOpaque()
    {
        byte[] jpeg = EncodeRgba(4, 2, SolidRgba(4, 2, 220, 40, 120), SKEncodedImageFormat.Jpeg);
        byte[] file = Hg3((7, [
            ("stdinfo", StdInfo(4, 2, 24, -3, 5, 16, 12)),
            ("cptype", I(0)),
            ("img_jpg", jpeg)
        ]));

        var decoder = new Hg3ImageDecoder();
        using var source = new MemoryBinarySource(file);
        Assert.True(decoder.Probe("bg.hg3", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("bg.hg3", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal("7", image.Name);
        Assert.Equal((4, 2, -3, 5), (image.Width, image.Height, image.OffsetX, image.OffsetY));
        Assert.Equal((16, 12), (image.CanvasWidth, image.CanvasHeight));
        Assert.Equal((16, 12), (set.CanvasWidth, set.CanvasHeight));
        Assert.Equal("jpeg", image.Metadata["hg3.encoding"]);
        for (int i = 0; i < image.Pixels.Length; i += 4)
        {
            AssertRgbNear(220, 40, 120, image.Pixels, i);
            Assert.Equal(255, image.Pixels[i + 3]);
        }

        var sprite = Assert.Single((await new Hg3SpriteMetadataReader().ReadAsync("bg.hg3", source, Default)).Value);
        Assert.Equal((-3, 5, 0), (sprite.Layers[0].OffsetX, sprite.Layers[0].OffsetY, sprite.Layers[0].SubImageIndex));
    }

    [Theory]
    [InlineData("img_al", 32, false)]
    [InlineData("imgal", 24, true)]
    public async Task EmbeddedJpegWithAlphaTagAndOrderIndependence(string alphaTagName, int depth, bool alphaFirst)
    {
        byte[] jpeg = EncodeRgba(3, 2, SolidRgba(3, 2, 30, 180, 230), SKEncodedImageFormat.Jpeg);
        byte[] alpha = [0, 64, 128, 192, 240, 255];
        (string, byte[])[] tags = alphaFirst
            ? [("stdinfo", StdInfo(3, 2, depth, 2, -4, 10, 8)), (alphaTagName, AlphaTag(alpha)), ("img_jpg", jpeg)]
            : [("stdinfo", StdInfo(3, 2, depth, 2, -4, 10, 8)), ("img_jpg", jpeg), (alphaTagName, AlphaTag(alpha))];
        byte[] file = Hg3((12, tags));

        using var source = new MemoryBinarySource(file);
        var result = await new Hg3ImageDecoder().DecodeAsync("ch.hg3", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal("jpeg+alpha", image.Metadata["hg3.encoding"]);
        for (int i = 0; i < alpha.Length; i++)
        {
            AssertRgbNear(30, 180, 230, image.Pixels, i * 4);
            Assert.Equal(alpha[i], image.Pixels[i * 4 + 3]);
        }
    }

    [Theory]
    [InlineData("img_webp")]
    [InlineData("img_wbp")]
    [InlineData("imgwebp")]
    public async Task EmbeddedWebpLosslessWithAlphaExactPixels(string tagName)
    {
        // Odd width (3x2) exercises row alignment; use zero RGB on fully transparent pixel for deterministic round-trip.
        byte[] expected =
        [
            0, 0, 0, 0,       255, 10, 20, 100,   15, 200, 40, 200,
            40, 50, 240, 255, 210, 180, 30, 255,  90, 20, 150, 128
        ];
        byte[] webp = EncodeRgba(3, 2, expected, SKEncodedImageFormat.Webp, losslessWebp: true);
        byte[] file = Hg3((3, [
            ("stdinfo", StdInfo(3, 2, 32, -1, 6, 8, 8)),
            (tagName, webp)
        ]));

        using var source = new MemoryBinarySource(file);
        var result = await new Hg3ImageDecoder().DecodeAsync("sp.hg3", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal("webp", image.Metadata["hg3.encoding"]);
        Assert.Equal(expected, image.Pixels);
    }

    [Fact]
    public async Task EmbeddedWebpWithAlphaTagOverridesAlpha()
    {
        byte[] rgb =
        [
            20, 40, 60, 255,   200, 100, 50, 255,
            10, 220, 30, 255,  240, 230, 15, 255
        ];
        byte[] alpha = [255, 12, 180, 0];
        byte[] webp = EncodeRgba(2, 2, rgb, SKEncodedImageFormat.Webp, losslessWebp: true);
        byte[] file = Hg3((1, [
            ("stdinfo", StdInfo(2, 2, 32)),
            ("img_webp", webp),
            ("img_al", AlphaTag(alpha))
        ]));

        using var source = new MemoryBinarySource(file);
        var result = await new Hg3ImageDecoder().DecodeAsync("w.hg3", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal("webp+alpha", image.Metadata["hg3.encoding"]);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(rgb[i * 4], image.Pixels[i * 4]);
            Assert.Equal(rgb[i * 4 + 1], image.Pixels[i * 4 + 1]);
            Assert.Equal(rgb[i * 4 + 2], image.Pixels[i * 4 + 2]);
            Assert.Equal(alpha[i], image.Pixels[i * 4 + 3]);
        }
    }

    [Fact]
    public async Task EmbeddedPngExactPixels()
    {
        byte[] expected =
        [
            10, 20, 30, 0,    250, 40, 60, 80,
            30, 200, 90, 160, 110, 120, 240, 255
        ];
        byte[] png = EncodeRgba(2, 2, expected, SKEncodedImageFormat.Png);
        byte[] file = Hg3((5, [
            ("stdinfo", StdInfo(2, 2, 32, 4, 8, 12, 12)),
            ("img_png", png)
        ]));

        using var source = new MemoryBinarySource(file);
        var result = await new Hg3ImageDecoder().DecodeAsync("p.hg3", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal("png", image.Metadata["hg3.encoding"]);
        Assert.Equal(expected, image.Pixels);
    }

    [Fact]
    public async Task MultiFrameMixedSliceJpegAndWebpPreservesOffsetsAndCanvas()
    {
        byte[] jpeg = EncodeRgba(2, 2, SolidRgba(2, 2, 190, 50, 40), SKEncodedImageFormat.Jpeg);
        byte[] alpha = [10, 90, 170, 250];
        byte[] webpExpected =
        [
            10, 20, 30, 255, 40, 50, 60, 120,
            70, 80, 90, 200, 100, 110, 120, 255,
            130, 140, 150, 40, 160, 170, 180, 255
        ];
        byte[] webp = EncodeRgba(3, 2, webpExpected, SKEncodedImageFormat.Webp, losslessWebp: true);

        byte[] file = Hg3(
            (10, [("stdinfo", StdInfo(1, 1, 32, -5, 7, 20, 15)), ("img0000", StandardSliceBody1x1())]),
            (20, [("stdinfo", StdInfo(2, 2, 32, 3, -2, 30, 25)), ("img_jpg", jpeg), ("img_al", AlphaTag(alpha))]),
            (30, [("stdinfo", StdInfo(3, 2, 32, 1, 4, 16, 12)), ("img_webp", webp)]));

        using var source = new MemoryBinarySource(file);
        var result = await new Hg3ImageDecoder().DecodeAsync("mix.hg3", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal(3, set.Images.Count);
        Assert.Equal((30, 25), (set.CanvasWidth, set.CanvasHeight));

        Assert.Equal("10", set.Images[0].Name);
        Assert.Equal((-5, 7), (set.Images[0].OffsetX, set.Images[0].OffsetY));
        Assert.Equal((20, 15), (set.Images[0].CanvasWidth, set.Images[0].CanvasHeight));
        Assert.Equal([3, 2, 1, 255], set.Images[0].Pixels);

        Assert.Equal("20", set.Images[1].Name);
        Assert.Equal((3, -2), (set.Images[1].OffsetX, set.Images[1].OffsetY));
        Assert.Equal((30, 25), (set.Images[1].CanvasWidth, set.Images[1].CanvasHeight));
        Assert.Equal("jpeg+alpha", set.Images[1].Metadata["hg3.encoding"]);
        for (int i = 0; i < 4; i++)
        {
            AssertRgbNear(190, 50, 40, set.Images[1].Pixels, i * 4);
            Assert.Equal(alpha[i], set.Images[1].Pixels[i * 4 + 3]);
        }

        Assert.Equal("30", set.Images[2].Name);
        Assert.Equal((1, 4), (set.Images[2].OffsetX, set.Images[2].OffsetY));
        Assert.Equal((16, 12), (set.Images[2].CanvasWidth, set.Images[2].CanvasHeight));
        Assert.Equal("webp", set.Images[2].Metadata["hg3.encoding"]);
        Assert.Equal(webpExpected, set.Images[2].Pixels);

        var sprite = Assert.Single((await new Hg3SpriteMetadataReader().ReadAsync("mix.hg3", source, Default)).Value);
        Assert.Equal(3, sprite.Layers.Count);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(i, sprite.Layers[i].SubImageIndex);
            Assert.Equal(set.Images[i].OffsetX, sprite.Layers[i].OffsetX);
            Assert.Equal(set.Images[i].OffsetY, sprite.Layers[i].OffsetY);
        }
    }

    [Fact]
    public async Task RejectsMalformedMismatchedAndMixedFrames()
    {
        var decoder = new Hg3ImageDecoder();
        byte[] jpeg2x2 = EncodeRgba(2, 2, SolidRgba(2, 2, 200, 100, 50), SKEncodedImageFormat.Jpeg);
        byte[] webp2x2 = EncodeRgba(2, 2, SolidRgba(2, 2, 200, 100, 50), SKEncodedImageFormat.Webp, losslessWebp: true);

        byte[] badRiff = [.. webp2x2];
        BinaryPrimitives.WriteUInt32LittleEndian(badRiff.AsSpan(4, 4), (uint)badRiff.Length);

        byte[] badAlphaZlib = AlphaTag([1, 2, 3, 4]);
        badAlphaZlib[^1] ^= 0xFF;

        (byte[] File, DiagnosticCode Code)[] cases =
        [
            // Truncated container
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 24)), ("img_jpg", jpeg2x2)]))[..^1], DiagnosticCode.MalformedData),
            // Wrong format inside img_jpg (WebP bytes)
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", webp2x2)])), DiagnosticCode.MalformedData),
            // Wrong format inside img_webp (JPEG bytes)
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_webp", jpeg2x2)])), DiagnosticCode.MalformedData),
            // Bad WebP RIFF size
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_webp", badRiff)])), DiagnosticCode.MalformedData),
            // Dimension mismatch vs stdinfo
            (Hg3((0, [("stdinfo", StdInfo(3, 2, 24)), ("img_jpg", jpeg2x2)])), DiagnosticCode.MalformedData),
            // Empty embedded payload
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 24)), ("img_jpg", [])])), DiagnosticCode.MalformedData),
            // Alpha header truncated
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", jpeg2x2), ("img_al", [1, 2, 3])])), DiagnosticCode.MalformedData),
            // Alpha packedLen mismatch
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", jpeg2x2), ("img_al", AlphaTag([1, 2, 3, 4], overridePackedLen: 1))])), DiagnosticCode.MalformedData),
            // Alpha origLen mismatch
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", jpeg2x2), ("img_al", AlphaTag([1, 2, 3, 4], overrideOrigLen: 5))])), DiagnosticCode.MalformedData),
            // Alpha corrupt checksum
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", jpeg2x2), ("img_al", badAlphaZlib)])), DiagnosticCode.MalformedData),
            // Orphan alpha tag
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_al", AlphaTag([1, 2, 3, 4]))])), DiagnosticCode.MalformedData),
            // Duplicate embedded tag
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", jpeg2x2), ("img_webp", webp2x2)])), DiagnosticCode.MalformedData),
            // Duplicate alpha tag
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", jpeg2x2), ("img_al", AlphaTag([1, 2, 3, 4])), ("imgal", AlphaTag([1, 2, 3, 4]))])), DiagnosticCode.MalformedData),
            // Duplicate stdinfo tag
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 24)), ("stdinfo", StdInfo(2, 2, 24)), ("img_jpg", jpeg2x2)])), DiagnosticCode.MalformedData),
            // Mixed standard slice and embedded image
            (Hg3((0, [("stdinfo", StdInfo(1, 1, 32)), ("img0000", StandardSliceBody1x1()), ("img_webp", EncodeRgba(1, 1, SolidRgba(1, 1, 1, 2, 3), SKEncodedImageFormat.Webp, true))])), DiagnosticCode.MalformedData),
            // Invalid tag step (shorter than 16 + payload)
            ([.. "HG-3"u8, .. I(12), .. I(0x300), .. I(0), .. I(0), .. "stdinfo\0"u8, .. I(20), .. I(40), .. StdInfo(2, 2, 24), .. "img_jpg\0"u8, .. I(0), .. I(jpeg2x2.Length), .. jpeg2x2], DiagnosticCode.MalformedData),
            // Invalid tag step (points past frame end)
            ([.. "HG-3"u8, .. I(12), .. I(0x300), .. I(0), .. I(0), .. "stdinfo\0"u8, .. I(56 + 16 + jpeg2x2.Length + 4), .. I(40), .. StdInfo(2, 2, 24), .. "img_jpg\0"u8, .. I(0), .. I(jpeg2x2.Length), .. jpeg2x2], DiagnosticCode.MalformedData),
            // Wrong format inside img_png
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_png", jpeg2x2)])), DiagnosticCode.MalformedData),
            // Unsupported bit depth
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 16)), ("img_jpg", jpeg2x2)])), DiagnosticCode.MalformedData),
            // Frame with no supported image tags
            (Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("cptype", I(0))])), DiagnosticCode.UnsupportedVariant),
        ];

        foreach (var (file, expectedCode) in cases)
        {
            using var source = new MemoryBinarySource(file);
            var result = await decoder.DecodeAsync("bad.hg3", source, Default);
            Assert.False(result.IsSuccess);
            Assert.Equal(expectedCode, result.Error!.Code);
        }
    }

    [Fact]
    public async Task EnforcesBudgetsAndCancellation()
    {
        var decoder = new Hg3ImageDecoder();
        byte[] jpeg = EncodeRgba(2, 2, SolidRgba(2, 2, 100, 150, 200), SKEncodedImageFormat.Jpeg);
        byte[] alpha = AlphaTag([10, 20, 30, 40]);
        byte[] single = Hg3((0, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", jpeg), ("img_al", alpha)]));
        byte[] multi = Hg3(
            (0, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", jpeg)]),
            (1, [("stdinfo", StdInfo(2, 2, 32)), ("img_jpg", jpeg)]));

        using var singleSrc = new MemoryBinarySource(single);
        using var multiSrc = new MemoryBinarySource(multi);

        // Single frame exceeds MaxDecodedImageBytes (2*2*4 = 16 bytes)
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
            (await decoder.DecodeAsync("a.hg3", singleSrc, new() { Limits = new() { MaxDecodedImageBytes = 15 } })).Error!.Code);

        // Cumulative frames exceed MaxDecodedImageBytes (32 bytes needed)
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
            (await decoder.DecodeAsync("a.hg3", multiSrc, new() { Limits = new() { MaxDecodedImageBytes = 31 } })).Error!.Code);

        // Dimension limit
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
            (await decoder.DecodeAsync("a.hg3", singleSrc, new() { Limits = new() { MaxImageDimension = 1 } })).Error!.Code);

        // Memory cache limit for embedded payload
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
            (await decoder.DecodeAsync("a.hg3", singleSrc, new() { Limits = new() { MaxMemoryCacheBytes = jpeg.Length - 1 } })).Error!.Code);

        // Memory cache limit for uncompressed alpha buffer (compressed streams fit, 4096-byte alpha does not)
        byte[] jpeg64 = EncodeRgba(64, 64, SolidRgba(64, 64, 100, 150, 200), SKEncodedImageFormat.Jpeg);
        byte[] alpha4096Raw = new byte[64 * 64];
        Array.Fill(alpha4096Raw, (byte)0x80);
        byte[] alpha4096Tag = AlphaTag(alpha4096Raw);
        int alphaBudget = Math.Max(jpeg64.Length, alpha4096Tag.Length);
        Assert.True(alphaBudget < alpha4096Raw.Length);
        byte[] largeAlphaFrame = Hg3((0, [("stdinfo", StdInfo(64, 64, 32)), ("img_jpg", jpeg64), ("img_al", alpha4096Tag)]));
        using var largeAlphaSrc = new MemoryBinarySource(largeAlphaFrame);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
            (await decoder.DecodeAsync("a.hg3", largeAlphaSrc, new() { Limits = new() { MaxMemoryCacheBytes = alphaBudget } })).Error!.Code);

        // Entry/tag count limit
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
            (await decoder.DecodeAsync("a.hg3", singleSrc, new() { Limits = new() { MaxEntryCount = 2 } })).Error!.Code);

        // Pre-cancelled token propagates OperationCanceledException
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await decoder.DecodeAsync("a.hg3", singleSrc, new() { CancellationToken = cts.Token }));
    }

    [Fact]
    public async Task AllowsTagAlignmentPaddingBetweenStdInfoAndEmbeddedImage()
    {
        byte[] stdInfo = StdInfo(2, 2, 24);
        byte[] jpeg = EncodeRgba(2, 2, SolidRgba(2, 2, 15, 180, 90), SKEncodedImageFormat.Jpeg);
        byte[] paddedStdInfo = [.. "stdinfo\0"u8, .. I(16 + stdInfo.Length + 8), .. I(stdInfo.Length), .. stdInfo, .. new byte[8]];
        byte[] file = [.. "HG-3"u8, .. I(12), .. I(0x300), .. I(0), .. I(0), .. paddedStdInfo, .. Tag("img_jpg", jpeg, isLast: true)];

        using var source = new MemoryBinarySource(file);
        var result = await new Hg3ImageDecoder().DecodeAsync("pad.hg3", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        AssertRgbNear(15, 180, 90, image.Pixels, 0);
        Assert.Equal(255, image.Pixels[3]);
    }
}
