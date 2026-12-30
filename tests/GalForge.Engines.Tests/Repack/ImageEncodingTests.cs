using System.Buffers.Binary;
using System.Diagnostics;
using GalForge.Application;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace GalForge.Engines.Tests.Repack;

public sealed class ImageEncodingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("GalForge-ImgEnc-");
    private readonly ServiceProvider _services = GalForgeServices.BuildServiceProvider();
    private FormatRegistry Registry => _services.GetRequiredService<FormatRegistry>();
    private ImageConversionService Service => _services.GetRequiredService<ImageConversionService>();
    private string PathInRoot(string name) => Path.Combine(_root.FullName, name);

    public void Dispose()
    {
        _services.Dispose();
        _root.Delete(recursive: true);
    }

    private static DecodedImage MakeImage(
        int width,
        int height,
        bool transparent = false,
        int offsetX = 0,
        int offsetY = 0,
        int? canvasWidth = null,
        int? canvasHeight = null,
        int seed = 1,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        var pixels = new byte[width * height * 4];
        var rng = new Random(seed);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                pixels[i] = (byte)((x * 17 + y * 31 + rng.Next(0, 12)) & 255);
                pixels[i + 1] = (byte)((x * 23 + y * 13 + rng.Next(0, 12)) & 255);
                pixels[i + 2] = (byte)((x * 7 + y * 41 + rng.Next(0, 12)) & 255);
                pixels[i + 3] = transparent
                    ? ((x + y) % 5 == 0 ? (byte)0 : (x + y) % 3 == 0 ? (byte)128 : (byte)255)
                    : (byte)255;
            }
        }
        return new DecodedImage(width, height, pixels, metadata: metadata)
        {
            OffsetX = offsetX,
            OffsetY = offsetY,
            CanvasWidth = canvasWidth,
            CanvasHeight = canvasHeight
        };
    }

    private static DecodedImage MakeSolidImage(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }
        return new DecodedImage(width, height, pixels);
    }

    private static byte[] EncodeStandard(DecodedImage image, SKEncodedImageFormat format, bool losslessWebp = true)
    {
        if (format == SKEncodedImageFormat.Bmp)
            return EncodeBmp24(image);
        var info = new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(info);
        image.Pixels.AsSpan().CopyTo(bmp.GetPixelSpan());
        using var pixmap = bmp.PeekPixels();
        using var data = format == SKEncodedImageFormat.Webp
            ? pixmap.Encode(new SKWebpEncoderOptions(losslessWebp ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy, 100))
            : pixmap.Encode(format, 100);
        Assert.NotNull(data);
        return data!.ToArray();
    }

    private static byte[] EncodeBmp24(DecodedImage image)
    {
        int w = image.Width, h = image.Height;
        int stride = (w * 3 + 3) & ~3;
        int pixelBytes = stride * h;
        byte[] bmp = new byte[54 + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), w);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), h);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), pixelBytes);
        for (int y = 0; y < h; y++)
        {
            int srcRow = (h - 1 - y) * image.Stride;
            int dstRow = 54 + y * stride;
            for (int x = 0; x < w; x++)
            {
                bmp[dstRow + x * 3] = image.Pixels[srcRow + x * 4 + 2];
                bmp[dstRow + x * 3 + 1] = image.Pixels[srcRow + x * 4 + 1];
                bmp[dstRow + x * 3 + 2] = image.Pixels[srcRow + x * 4];
            }
        }
        return bmp;
    }

    private async Task<DecodedImageSet> RoundTripAsync(
        string formatId,
        string virtualName,
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions? options = null,
        Action<byte[]>? inspectBytes = null)
    {
        var encoder = Assert.Single(Registry.ImageEncoders, e => e.FormatId == formatId);
        var encoded = await encoder.EncodeAsync(frames, options ?? new ImageEncodeOptions(), OperationContext.Default);
        Assert.True(encoded.IsSuccess, encoded.Error?.Message);
        byte[] bytes = encoded.Value;
        inspectBytes?.Invoke(bytes);

        using var source = new MemoryBinarySource(bytes);
        var match = Registry.MatchImage(virtualName, source, ResourceLimits.Default);
        Assert.NotNull(match);
        Assert.Equal(formatId, match!.Value.Decoder.FormatId);
        var decoded = await match.Value.Decoder.DecodeAsync(virtualName, source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        return decoded.Value;
    }

    [Fact]
    public void RegistersAllSixEncodersAndResolvesByIdOrExtension()
    {
        Assert.Equal(6, Registry.ImageEncoders.Count);
        Assert.Equal("image.tlg", Registry.FindImageEncoder("IMAGE.TLG")?.FormatId);
        Assert.Equal("image.tlg", Registry.FindImageEncoder(".tlg")?.FormatId);
        Assert.Equal("image.catsystem2.hg3", Registry.FindImageEncoder(".HG3")?.FormatId);
        Assert.Equal("image.bgi", Registry.FindImageEncoder(".cbg")?.FormatId);
        Assert.Equal("image.bgi", Registry.FindImageEncoder("bgi")?.FormatId);
        Assert.Equal("image.advhd.pna", Registry.FindImageEncoder(".pna")?.FormatId);
        Assert.Equal("image.advhd.wip", Registry.FindImageEncoder(".wip")?.FormatId);
        Assert.Equal("image.g00", Registry.FindImageEncoder(".g00")?.FormatId);
        Assert.Null(Registry.FindImageEncoder(".unknown"));
        Assert.Null(Registry.FindImageEncoder(""));
        Assert.Single(Registry.EncodersForExtension(".cbg"));
        Assert.Empty(Registry.EncodersForExtension(".xyz"));
    }

    [Theory]
    [InlineData(1, 1, false, true)]
    [InlineData(1, 1, true, true)]
    [InlineData(17, 13, false, true)]
    [InlineData(17, 13, true, true)]
    [InlineData(17, 13, true, false)]
    public async Task Tlg5RoundTripsPixelExact(int w, int h, bool alpha, bool compress)
    {
        using var src = MakeImage(w, h, transparent: alpha);
        using var decoded = await RoundTripAsync("image.tlg", "test.tlg", [src], new ImageEncodeOptions(Compress: compress));
        Assert.Single(decoded.Images);
        Assert.Equal(src.Pixels, decoded.Images[0].Pixels);
    }

    [Fact]
    public async Task Tlg5Mode1RollbackPreservesSlidingWindowForNextBlock()
    {
        // Top 4 rows: high-entropy random noise forcing mode=1 (raw) fallback.
        // Bottom 4 rows: solid zeros forcing mode=0 (LZSS) compression using window state.
        const int w = 32, h = 8;
        var pixels = new byte[w * h * 4];
        var rng = new Random(42);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                pixels[i] = (byte)rng.Next(256);
                pixels[i + 1] = (byte)rng.Next(256);
                pixels[i + 2] = (byte)rng.Next(256);
                pixels[i + 3] = 255;
            }
        }
        // Bottom 4 rows repeat row 3 so vertical delta is all zeros (compresses tightly via LZSS).
        for (int y = 4; y < 8; y++)
            Array.Copy(pixels, 3 * w * 4, pixels, y * w * 4, w * 4);

        using var src = new DecodedImage(w, h, pixels);
        bool sawMode1 = false;
        bool sawMode0 = false;
        using var decoded = await RoundTripAsync("image.tlg", "rollback.tlg", [src], new ImageEncodeOptions(Compress: true), bytes =>
        {
            int blockCount = 1 + (h - 1) / 4;
            int offset = 24 + 4 * blockCount;
            for (int b = 0; b < blockCount; b++)
            {
                for (int k = 0; k < 3; k++)
                {
                    byte mode = bytes[offset];
                    uint len = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 1));
                    if (b == 0 && mode == 1) sawMode1 = true;
                    if (b == 1 && mode == 0) sawMode0 = true;
                    offset += 5 + (int)len;
                }
            }
        });

        Assert.True(sawMode1, "Expected noisy block 0 to fall back to mode=1.");
        Assert.True(sawMode0, "Expected flat block 1 to compress with mode=0.");
        Assert.Equal(src.Pixels, decoded.Images[0].Pixels);
    }

    [Fact]
    public async Task Tlg0TagsAndXorKeyRoundTrip()
    {
        var metadata = new Dictionary<string, string> { ["label"] = "hero" };
        using var src = MakeImage(11, 9, transparent: true, offsetX: -12, offsetY: 7, metadata: metadata);
        var opts = new ImageEncodeOptions(
            Compress: true,
            Variant: "tlg0",
            ExtraOptions: new Dictionary<string, string> { ["tlg_xor_key"] = "0xAA" });

        using var decoded = await RoundTripAsync("image.tlg", "sprite.tlg", [src], opts, bytes =>
        {
            Assert.Equal((byte)'T' ^ 0xAA, bytes[0]);
            Assert.Equal((byte)'L' ^ 0xAA, bytes[1]);
        });

        var img = decoded.Images[0];
        Assert.Equal(src.Pixels, img.Pixels);
        Assert.Equal((-12, 7), (img.OffsetX, img.OffsetY));
        Assert.Equal("hero", img.Metadata["label"]);

        var encoder = Assert.Single(Registry.ImageEncoders, e => e.FormatId == "image.tlg");
        var badKey = await encoder.EncodeAsync([src], new ImageEncodeOptions(
            ExtraOptions: new Dictionary<string, string> { ["tlg_xor_key"] = "not-hex" }), OperationContext.Default);
        Assert.False(badKey.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, badKey.Error!.Code);
    }

    [Theory]
    [InlineData(1, 1, false, "std", true)]
    [InlineData(1, 1, true, "std", true)]
    [InlineData(17, 13, false, "std", true)]
    [InlineData(17, 13, true, "std", true)]
    [InlineData(17, 13, true, "std", false)]
    [InlineData(17, 13, true, "png", true)]
    public async Task Hg3SingleFrameRoundTripsPixelExact(int w, int h, bool alpha, string variant, bool compress)
    {
        using var src = MakeImage(w, h, transparent: alpha, offsetX: -8, offsetY: 9, canvasWidth: 64, canvasHeight: 48);
        using var decoded = await RoundTripAsync("image.catsystem2.hg3", "a.hg3", [src], new ImageEncodeOptions(compress, variant));
        var img = Assert.Single(decoded.Images);
        Assert.Equal(src.Pixels, img.Pixels);
        Assert.Equal((-8, 9), (img.OffsetX, img.OffsetY));
        Assert.Equal((64, 48), (img.CanvasWidth, img.CanvasHeight));
    }

    [Fact]
    public async Task Hg3AllZeroAndMultiFrameRoundTripWithMetadataReader()
    {
        using var zero = MakeSolidImage(16, 12, 0, 0, 0, 255);
        using var decodedZero = await RoundTripAsync("image.catsystem2.hg3", "zero.hg3", [zero], new ImageEncodeOptions(Compress: true, Variant: "std"));
        Assert.Equal(zero.Pixels, decodedZero.Images[0].Pixels);

        using var f0 = MakeImage(15, 11, transparent: true, offsetX: -3, offsetY: 4, canvasWidth: 40, canvasHeight: 30, seed: 1);
        using var f1 = MakeImage(9, 7, transparent: false, offsetX: 10, offsetY: 12, canvasWidth: 40, canvasHeight: 30, seed: 2);
        byte[]? rawHg3 = null;
        using var decodedMulti = await RoundTripAsync("image.catsystem2.hg3", "multi.hg3", [f0, f1], new ImageEncodeOptions(true, "std"), b => rawHg3 = b);
        Assert.Equal(2, decodedMulti.Images.Count);
        Assert.Equal(f0.Pixels, decodedMulti.Images[0].Pixels);
        Assert.Equal(f1.Pixels, decodedMulti.Images[1].Pixels);
        Assert.Equal((-3, 4), (decodedMulti.Images[0].OffsetX, decodedMulti.Images[0].OffsetY));
        Assert.Equal((10, 12), (decodedMulti.Images[1].OffsetX, decodedMulti.Images[1].OffsetY));

        using var source = new MemoryBinarySource(rawHg3!);
        var meta = await new Hg3SpriteMetadataReader().ReadAsync("multi.hg3", source, OperationContext.Default);
        Assert.True(meta.IsSuccess, meta.Error?.Message);
        Assert.Equal(2, Assert.Single(meta.Value).Layers.Count);
    }

    [Theory]
    [InlineData(1, 1, false, "cbg1")]
    [InlineData(1, 1, true, "cbg1")]
    [InlineData(17, 13, false, "cbg1")]
    [InlineData(17, 13, true, "cbg1")]
    [InlineData(17, 13, true, "raw")]
    [InlineData(17, 13, true, "raw-delta")]
    public async Task BgiCbgRoundTripsPixelExact(int w, int h, bool alpha, string variant)
    {
        using var src = MakeImage(w, h, transparent: alpha);
        string ext = variant == "cbg1" ? "a.cbg" : "a.bgi";
        using var decoded = await RoundTripAsync("image.bgi", ext, [src], new ImageEncodeOptions(Compress: variant == "cbg1", Variant: variant));
        Assert.Equal(src.Pixels, decoded.Images[0].Pixels);
    }

    [Fact]
    public async Task BgiCbgSingleSymbolSolidColorRoundTrips()
    {
        using var solid = MakeSolidImage(1, 1, 0, 0, 0, 0);
        using var decoded1 = await RoundTripAsync("image.bgi", "solid1.cbg", [solid], new ImageEncodeOptions(Compress: true, Variant: "cbg1"));
        Assert.Equal(solid.Pixels, decoded1.Images[0].Pixels);

        using var solidZero = MakeSolidImage(16, 16, 0, 0, 0, 255);
        using var decoded2 = await RoundTripAsync("image.bgi", "solid2.cbg", [solidZero], new ImageEncodeOptions(Compress: true, Variant: "cbg1"));
        Assert.Equal(solidZero.Pixels, decoded2.Images[0].Pixels);
    }

    [Fact]
    public async Task PnaMultiFrameStoresPremultipliedPngAndRoundTrips()
    {
        var pixels0 = new byte[]
        {
            200, 100, 50, 255,
            200, 100, 50, 0,
            200, 100, 50, 128,
            0, 255, 100, 255
        };
        using var f0 = new DecodedImage(2, 2, pixels0) { OffsetX = -5, OffsetY = 6, CanvasWidth = 32, CanvasHeight = 24 };
        using var f1 = MakeImage(5, 3, transparent: false, offsetX: 8, offsetY: 9, canvasWidth: 32, canvasHeight: 24, seed: 7);
        byte[]? rawPna = null;
        using var decoded = await RoundTripAsync("image.advhd.pna", "sprite.pna", [f0, f1], inspectBytes: bytes =>
        {
            rawPna = bytes;
            int pngLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(20 + 36));
            int pngOffset = 20 + 40 * 2;
            byte[] embedded = bytes.AsSpan(pngOffset, pngLen).ToArray();
            var (_, _, rawRgba) = PngImageReader.Decode(embedded, unpremultiply: false, ResourceLimits.Default, CancellationToken.None);
            // Verify premultiplied RGB bytes directly in the embedded PNG.
            Assert.Equal([200, 100, 50, 255], rawRgba.AsSpan(0, 4).ToArray());
            Assert.Equal([0, 0, 0, 0], rawRgba.AsSpan(4, 4).ToArray());
            byte pr = (byte)((200 * 128 + 127) / 255);
            byte pg = (byte)((100 * 128 + 127) / 255);
            byte pb = (byte)((50 * 128 + 127) / 255);
            Assert.Equal([pr, pg, pb, 128], rawRgba.AsSpan(8, 4).ToArray());
        });

        Assert.Equal(2, decoded.Images.Count);
        Assert.Equal((32, 24), (decoded.CanvasWidth, decoded.CanvasHeight));
        Assert.Equal((-5, 6), (decoded.Images[0].OffsetX, decoded.Images[0].OffsetY));
        Assert.Equal([200, 100, 50, 255], decoded.Images[0].Pixels.AsSpan(0, 4).ToArray());
        Assert.Equal([0, 0, 0, 0], decoded.Images[0].Pixels.AsSpan(4, 4).ToArray());
        Assert.Equal(f1.Pixels, decoded.Images[1].Pixels);

        using var source = new MemoryBinarySource(rawPna!);
        var meta = await new PnaSpriteMetadataReader().ReadAsync("sprite.pna", source, OperationContext.Default);
        Assert.True(meta.IsSuccess, meta.Error?.Message);
        Assert.Equal(2, Assert.Single(meta.Value).Layers.Count);
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(17, 13, true)]
    [InlineData(17, 13, false)]
    public async Task WipSingleAndMultiFrameRoundTripPixelExact(int w, int h, bool compress)
    {
        using var f0 = MakeImage(w, h, transparent: false, offsetX: -2, offsetY: 5, seed: 11);
        using var f1 = MakeSolidImage(w, h, 40, 80, 120);
        using var decoded = await RoundTripAsync("image.advhd.wip", "frames.wip", [f0, f1], new ImageEncodeOptions(Compress: compress));
        Assert.Equal(2, decoded.Images.Count);
        Assert.Equal(f0.Pixels, decoded.Images[0].Pixels);
        Assert.Equal((-2, 5), (decoded.Images[0].OffsetX, decoded.Images[0].OffsetY));
        Assert.Equal(f1.Pixels, decoded.Images[1].Pixels);
    }

    [Theory]
    [InlineData(1, 1, false, null, true)]
    [InlineData(17, 13, false, "type0", true)]
    [InlineData(17, 13, false, "type0", false)]
    [InlineData(17, 13, true, null, true)]
    [InlineData(17, 13, true, "type2", false)]
    public async Task G00SingleFrameRoundTripsPixelExact(int w, int h, bool alpha, string? variant, bool compress)
    {
        using var src = MakeImage(w, h, transparent: alpha);
        bool expectType0 = variant == "type0" || (variant is null && !alpha);
        using var decoded = await RoundTripAsync("image.g00", "c.g00", [src], new ImageEncodeOptions(compress, variant), bytes =>
        {
            Assert.Equal(expectType0 ? (byte)0 : (byte)2, bytes[0]);
        });
        Assert.Single(decoded.Images);
        Assert.Equal(src.Pixels, decoded.Images[0].Pixels);
    }

    [Fact]
    public async Task G00MultiFrameType2RoundTripsWithMetadataReader()
    {
        using var f0 = MakeImage(13, 9, transparent: true, offsetX: -4, offsetY: 6, canvasWidth: 50, canvasHeight: 40, seed: 3);
        using var f1 = MakeImage(7, 5, transparent: false, offsetX: 20, offsetY: 15, canvasWidth: 50, canvasHeight: 40, seed: 4);
        byte[]? rawG00 = null;
        using var decoded = await RoundTripAsync("image.g00", "cuts.g00", [f0, f1], new ImageEncodeOptions(true), b =>
        {
            rawG00 = b;
            Assert.Equal((byte)2, b[0]);
        });
        Assert.Equal(2, decoded.Images.Count);
        Assert.Equal(f0.Pixels, decoded.Images[0].Pixels);
        Assert.Equal(f1.Pixels, decoded.Images[1].Pixels);
        Assert.Equal((-4, 6), (decoded.Images[0].OffsetX, decoded.Images[0].OffsetY));
        Assert.Equal((20, 15), (decoded.Images[1].OffsetX, decoded.Images[1].OffsetY));

        using var source = new MemoryBinarySource(rawG00!);
        var meta = await new G00SpriteMetadataReader().ReadAsync("cuts.g00", source, OperationContext.Default);
        Assert.True(meta.IsSuccess, meta.Error?.Message);
        Assert.Equal(2, Assert.Single(meta.Value).Layers.Count);
    }

    [Fact]
    public async Task EncodersValidateEmptyMultiFrameVariantAndLimits()
    {
        var tlg = Assert.Single(Registry.ImageEncoders, e => e.FormatId == "image.tlg");
        var g00 = Assert.Single(Registry.ImageEncoders, e => e.FormatId == "image.g00");
        using var img = MakeImage(4, 4);

        Assert.Equal(DiagnosticCode.MalformedData, (await tlg.EncodeAsync([], new(), OperationContext.Default)).Error?.Code);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await tlg.EncodeAsync([img, img], new(), OperationContext.Default)).Error?.Code);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await tlg.EncodeAsync([img], new(Variant: "bad"), OperationContext.Default)).Error?.Code);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await g00.EncodeAsync([img, img], new(Variant: "type0"), OperationContext.Default)).Error?.Code);

        var tightDim = new OperationContext { Limits = new() { MaxImageDimension = 2 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await tlg.EncodeAsync([img], new(), tightDim)).Error?.Code);
        var tightMem = new OperationContext { Limits = new() { MaxDecodedImageBytes = 16 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await tlg.EncodeAsync([img], new(), tightMem)).Error?.Code);
    }

    [Fact]
    public async Task ServiceConvertsStandardAndProprietaryInputsWithOverrides()
    {
        using var src = MakeImage(15, 11, transparent: true);
        string pngPath = PathInRoot("in.png");
        string webpPath = PathInRoot("in.webp");
        string bmpPath = PathInRoot("in.bmp");
        string jpgPath = PathInRoot("in.jpg");
        File.WriteAllBytes(pngPath, EncodeStandard(src, SKEncodedImageFormat.Png));
        File.WriteAllBytes(webpPath, EncodeStandard(src, SKEncodedImageFormat.Webp, losslessWebp: true));
        using var opaque = MakeImage(15, 11, transparent: false);
        File.WriteAllBytes(bmpPath, EncodeStandard(opaque, SKEncodedImageFormat.Bmp));
        File.WriteAllBytes(jpgPath, EncodeStandard(opaque, SKEncodedImageFormat.Jpeg));

        string tlgOut = PathInRoot("out.tlg");
        var resPng = await Service.ConvertFileAsync(pngPath, tlgOut, options: new(OffsetX: -3, OffsetY: 5));
        Assert.True(resPng.IsSuccess, resPng.Error?.Message);
        Assert.Equal("image.tlg", resPng.Value.FormatId);
        using (var source = new FileBinarySource(tlgOut))
        {
            using var decoded = (await new TlgImageDecoder().DecodeAsync("out.tlg", source, OperationContext.Default)).Value;
            Assert.Equal(src.Pixels, decoded.Images[0].Pixels);
            Assert.Equal((-3, 5), (decoded.Images[0].OffsetX, decoded.Images[0].OffsetY));
        }

        // Proprietary -> proprietary conversion (TLG -> HG-3 with canvas override).
        string hg3Out = PathInRoot("out.hg3");
        var resHg3 = await Service.ConvertFileAsync(tlgOut, hg3Out, options: new(CanvasWidth: 32, CanvasHeight: 24));
        Assert.True(resHg3.IsSuccess, resHg3.Error?.Message);
        using (var source = new FileBinarySource(hg3Out))
        {
            using var decoded = (await new Hg3ImageDecoder().DecodeAsync("out.hg3", source, OperationContext.Default)).Value;
            Assert.Equal(src.Pixels, decoded.Images[0].Pixels);
            Assert.Equal((-3, 5), (decoded.Images[0].OffsetX, decoded.Images[0].OffsetY));
            Assert.Equal((32, 24), (decoded.Images[0].CanvasWidth, decoded.Images[0].CanvasHeight));
        }

        // WebP, BMP, JPEG inputs decode cleanly (lossless WebP may zero RGB where A == 0).
        string webpOut = PathInRoot("webp.tlg");
        Assert.True((await Service.ConvertFileAsync(webpPath, webpOut)).IsSuccess);
        using (var source = new FileBinarySource(webpOut))
        {
            using var decoded = (await new TlgImageDecoder().DecodeAsync("webp.tlg", source, OperationContext.Default)).Value;
            var actual = decoded.Images[0].Pixels;
            Assert.Equal(src.Pixels.Length, actual.Length);
            for (int i = 0; i < actual.Length; i += 4)
            {
                Assert.Equal(src.Pixels[i + 3], actual[i + 3]);
                if (src.Pixels[i + 3] > 0)
                {
                    Assert.Equal(src.Pixels[i], actual[i]);
                    Assert.Equal(src.Pixels[i + 1], actual[i + 1]);
                    Assert.Equal(src.Pixels[i + 2], actual[i + 2]);
                }
            }
        }

        string bmpOut = PathInRoot("bmp.wip");
        Assert.True((await Service.ConvertFileAsync(bmpPath, bmpOut)).IsSuccess);
        using (var source = new FileBinarySource(bmpOut))
        {
            using var decoded = (await new WipImageDecoder().DecodeAsync("bmp.wip", source, OperationContext.Default)).Value;
            Assert.Equal(opaque.Pixels, decoded.Images[0].Pixels);
        }

        string jpgOut = PathInRoot("jpg.g00");
        var jpgRes = await Service.ConvertFileAsync(jpgPath, jpgOut);
        Assert.True(jpgRes.IsSuccess, jpgRes.Error?.Message);
        Assert.Equal((15, 11), (jpgRes.Value.Width, jpgRes.Value.Height));
    }

    [Fact]
    public async Task ServiceProtectsExistingOutputAndCleansUpTempOnRaceCancelOrFailure()
    {
        using var src = MakeImage(64, 48, transparent: true);
        string pngPath = PathInRoot("src.png");
        File.WriteAllBytes(pngPath, EncodeStandard(src, SKEncodedImageFormat.Png));
        string target = PathInRoot("out.tlg");

        Assert.True((await Service.ConvertFileAsync(pngPath, target)).IsSuccess);
        byte[] original = File.ReadAllBytes(target);
        var denied = await Service.ConvertFileAsync(pngPath, target, overwrite: false);
        Assert.Equal(DiagnosticCode.CollisionDetected, denied.Error?.Code);
        Assert.Equal(original, File.ReadAllBytes(target));

        // Mid-write race when target appears before move.
        string raceTarget = PathInRoot("race.tlg");
        var raceCtx = new OperationContext
        {
            Progress = new InlineProgress(p =>
            {
                if (p.Stage == "convert.write" && !File.Exists(raceTarget))
                    File.WriteAllText(raceTarget, "other");
            })
        };
        var raceRes = await Service.ConvertFileAsync(pngPath, raceTarget, overwrite: false, context: raceCtx);
        Assert.Equal(DiagnosticCode.CollisionDetected, raceRes.Error?.Code);
        Assert.Equal("other", File.ReadAllText(raceTarget));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp"));

        // Encoder failure preserves existing file.
        var failRes = await Service.ConvertFileAsync(pngPath, target, options: new(Variant: "bad"), overwrite: true);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, failRes.Error?.Code);
        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp"));

        // Cancellation preserves existing file and cleans up temporary file.
        using var cts = new CancellationTokenSource();
        var cancelCtx = new OperationContext
        {
            CancellationToken = cts.Token,
            Progress = new InlineProgress(p =>
            {
                if (p.Stage == "convert.write") cts.Cancel();
            })
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service.ConvertFileAsync(pngPath, target, overwrite: true, context: cancelCtx));
        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp"));
    }

    [Fact]
    public async Task ServiceBatchAndMultiFrameDirectoryConversionSkipNonImagesAndLinks()
    {
        string inputDir = _root.CreateSubdirectory("in").FullName;
        string subDir = Directory.CreateDirectory(Path.Combine(inputDir, "sub")).FullName;
        string outsideDir = _root.CreateSubdirectory("outside").FullName;

        using var f0 = MakeImage(9, 7, transparent: false, seed: 1);
        using var f1 = MakeImage(11, 5, transparent: false, seed: 2);
        File.WriteAllBytes(Path.Combine(inputDir, "a.png"), EncodeStandard(f0, SKEncodedImageFormat.Png));
        File.WriteAllBytes(Path.Combine(subDir, "b.png"), EncodeStandard(f1, SKEncodedImageFormat.Png));
        File.WriteAllText(Path.Combine(inputDir, "notes.txt"), "skip me");
        File.WriteAllBytes(Path.Combine(outsideDir, "secret.png"), EncodeStandard(f0, SKEncodedImageFormat.Png));

        string link = Path.Combine(inputDir, "linked");
        bool createdLink = false;
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", @"/d /c mklink /J in\linked outside")
            {
                WorkingDirectory = _root.FullName,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            await process.WaitForExitAsync();
            createdLink = process.ExitCode == 0;
        }
        else
        {
            Directory.CreateSymbolicLink(link, outsideDir);
            createdLink = true;
        }

        try
        {
            string outDir = PathInRoot("batch-out");
            var batch = await Service.ConvertDirectoryAsync(inputDir, outDir, formatId: "image.tlg", multiFrame: false);
            Assert.True(batch.IsSuccess, batch.Error?.Message);
            Assert.Equal(2, batch.Value.Count);
            Assert.True(File.Exists(Path.Combine(outDir, "a.tlg")));
            Assert.True(File.Exists(Path.Combine(outDir, "sub", "b.tlg")));
            Assert.False(File.Exists(Path.Combine(outDir, "linked", "secret.tlg")));

            string multiOut = PathInRoot("merged.hg3");
            var multi = await Service.ConvertDirectoryAsync(inputDir, multiOut, multiFrame: true);
            Assert.True(multi.IsSuccess, multi.Error?.Message);
            Assert.Single(multi.Value);
            Assert.Equal(2, multi.Value[0].FrameCount);
            using (var source = new FileBinarySource(multiOut))
            {
                using var decoded = (await new Hg3ImageDecoder().DecodeAsync("merged.hg3", source, OperationContext.Default)).Value;
                Assert.Equal(2, decoded.Images.Count);
                Assert.Equal(f0.Pixels, decoded.Images[0].Pixels);
                Assert.Equal(f1.Pixels, decoded.Images[1].Pixels);
            }

            // Single-frame encoder rejects multi-frame directory conversion.
            var rejected = await Service.ConvertDirectoryAsync(inputDir, PathInRoot("merged.tlg"), multiFrame: true);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, rejected.Error?.Code);
        }
        finally
        {
            if (createdLink && Directory.Exists(link))
                Directory.Delete(link, recursive: false);
        }
    }

    [Fact]
    public async Task BatchProgressCountsFilesWithoutResettingForEveryWrite()
    {
        string input = _root.CreateSubdirectory("batch").FullName;
        string output = Path.Combine(input, "generated");
        Directory.CreateDirectory(output);
        using var image = MakeImage(8, 6);
        var png = EncodeStandard(image, SKEncodedImageFormat.Png);
        foreach (string name in new[] { "a.png", "b.png", "generated/previous.png" })
            await File.WriteAllBytesAsync(Path.Combine(input, name), png);

        var steps = new List<OperationProgress>();
        var context = new OperationContext { Progress = new InlineProgress(steps.Add) };
        var result = await Service.ConvertDirectoryAsync(input, output, "image.tlg", context: context);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, result.Value.Count);
        var batch = steps.Where(p => p.Stage != "convert.scan").ToList();
        Assert.All(batch, p => Assert.Equal("convert.batch", p.Stage));
        Assert.Equal(new long[] { 0, 1, 2 }, batch.Select(p => p.Completed));
        Assert.All(batch, p => Assert.Equal(2, p.Total));
        Assert.False(File.Exists(Path.Combine(output, "generated", "previous.tlg")));
    }

    [Fact]
    public async Task MergedInputLimitAppliesToAllFramesBeforeEncoding()
    {
        string input = _root.CreateSubdirectory("multi").FullName;
        using var frame = MakeImage(5, 4);
        var png = EncodeStandard(frame, SKEncodedImageFormat.Png);
        await File.WriteAllBytesAsync(PathInRoot("a.png"), png);
        await File.WriteAllBytesAsync(PathInRoot("b.png"), png);
        string source = Path.Combine(input, "pair.pna");
        var seed = await Service.ConvertDirectoryAsync(_root.FullName, source, multiFrame: true);
        Assert.True(seed.IsSuccess, seed.Error?.Message);
        Assert.Equal(2, Assert.Single(seed.Value).FrameCount);

        var stages = new List<string>();
        var context = new OperationContext
        {
            Limits = new ResourceLimits { MaxEntryCount = 1 },
            Progress = new InlineProgress(p => stages.Add(p.Stage))
        };
        string destination = PathInRoot("result.hg3");
        var result = await Service.ConvertDirectoryAsync(input, destination, multiFrame: true, context: context);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, result.Error?.Code);
        Assert.DoesNotContain("convert.encode", stages);
        Assert.False(File.Exists(destination));
    }

    private sealed class InlineProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }
}
