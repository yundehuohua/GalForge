using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using SkiaSharp;

namespace GalForge.Studio.Tests;

public class SkiaSpriteCompositorTests
{
    private readonly ISpriteCompositor compositor = StudioRegistration.CreateCompositor();

    private static SpriteLayerDefinition Layer(string id = "a") => new(id, id, id);
    private static SpriteCompositionDefinition Canvas(int width, int height, params SpriteLayerDefinition[] layers) =>
        new("test", "test", width, height, [], layers);
    private static ValueTask<Result<DecodedImage>> Image(DecodedImage image) =>
        ValueTask.FromResult(Result<DecodedImage>.Ok(image));

    [Fact]
    public async Task FullSizeRenderOwnsItsCanvasAndPreservesPlacementMetadata()
    {
        using var layer = new DecodedImage(1, 1, [42, 2, 3, 1]);
        var scene = Canvas(2, 1, Layer() with { OffsetX = 1 });
        using var first = (await compositor.RenderAsync(scene, (_, _) => Image(layer))).Value;
        using var second = (await compositor.RenderAsync(scene, (_, _) => Image(layer), new(true, 1))).Value;
        Assert.Equal(2, first.CanvasWidth);
        Assert.Equal(1, first.CanvasHeight);
        Assert.Equal(0, second.OffsetX);
        Assert.Equal(8, first.Stride);
        first.Pixels[4] = 0;
        Assert.Equal(42, layer.Pixels[0]);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 42, 2, 3, 1 }, second.Pixels);
    }

    [Theory]
    [InlineData(SpriteBlendMode.Normal, 192, 128, 64)]
    [InlineData(SpriteBlendMode.Multiply, 48, 64, 48)]
    [InlineData(SpriteBlendMode.Screen, 208, 192, 208)]
    [InlineData(SpriteBlendMode.Add, 255, 255, 255)]
    [InlineData(SpriteBlendMode.Overlay, 96, 128, 161)]
    [InlineData(SpriteBlendMode.Darken, 64, 128, 64)]
    [InlineData(SpriteBlendMode.Lighten, 192, 128, 192)]
    public async Task OpaqueBlendsMatchHandCalculatedChannels(SpriteBlendMode mode, byte r, byte g, byte b)
    {
        var project = Canvas(1, 1, Layer(), Layer("b") with { BlendMode = mode });
        var result = await compositor.RenderAsync(project, (layer, _) =>
            Image(new(1, 1, layer.LayerId == "a" ? [64, 128, 192, 255] : [192, 128, 64, 255])));
        Assert.Equal(new byte[] { r, g, b, 255 }, result.Value.Pixels);
    }

    [Fact]
    public async Task StraightAlphaSurvivesRenderingAndEncodingEvenWhenPremultiplicationWouldLoseRgb()
    {
        Assert.IsType<SkiaSpriteCompositor>(compositor);
        using var source = new DecodedImage(1, 2, [131, 67, 29, 1, 9, 9, 9, 9, 201, 91, 7, 127, 8, 8, 8, 8], 8);
        byte[] expected = [131, 67, 29, 1, 201, 91, 7, 127];
        using var rendered = (await compositor.RenderAsync(Canvas(1, 2, Layer()), (_, _) => Image(source))).Value;
        Assert.Equal(expected, rendered.Pixels);
        var png = compositor.EncodePng(source).Value;
        var webp = compositor.EncodeWebP(source).Value;
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        Assert.Equal("RIFF"u8.ToArray(), webp[..4]);
        Assert.Equal("WEBPVP8L"u8.ToArray(), webp[8..16]);
        Assert.Equal("WEBP"u8.ToArray(), compositor.EncodeWebP(source, 50, false).Value[8..12]);
        foreach (var data in new[] { png, webp })
        {
            using var codec = SKCodec.Create(new MemoryStream(data));
            using var decoded = SKBitmap.Decode(codec, new SKImageInfo(1, 2, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            Assert.Equal(expected, decoded.Bytes);
        }
    }

    [Fact]
    public async Task SourceOverAppliesOpacityBeforeRounding()
    {
        var project = Canvas(1, 1, Layer(), Layer("b") with { Opacity = .5f });
        var result = await compositor.RenderAsync(project, (l, _) =>
            Image(new(1, 1, l.LayerId == "a" ? [0, 0, 255, 128] : [255, 0, 0, 128])));
        Assert.Equal(new byte[] { 102, 0, 153, 160 }, result.Value.Pixels);
    }

    [Fact]
    public async Task StableZOrderSkipsInvisibleLayersAndClipsSignedCrops()
    {
        var project = Canvas(2, 1,
            Layer("first") with { ZIndex = 1 }, Layer("hidden") with { Visible = false },
            Layer("crop") with { ZIndex = 1, OffsetX = -1, OffsetY = -1, SourceRect = new(1, 0, 2, 2) },
            Layer("last") with { ZIndex = -2 }, Layer("off") with { OffsetX = int.MaxValue });
        var calls = new List<string>();
        var result = await compositor.RenderAsync(project, (l, _) =>
        {
            calls.Add(l.LayerId);
            return Image(l.LayerId switch
            {
                "first" => new(2, 1, [9, 8, 7, 255, 6, 5, 4, 255]),
                "crop" => new(3, 2, [1,2,3,255, 4,5,6,255, 7,8,9,255, 3,3,3,255, 2,2,2,255, 1,1,1,255]),
                _ => new(1, 1, [255, 0, 0, 255])
            });
        });
        Assert.Equal(new[] { "last", "off", "first", "crop" }, calls);
        Assert.Equal(new byte[] { 1, 1, 1, 255, 6, 5, 4, 255 }, result.Value.Pixels);
    }

    [Fact]
    public async Task TrimClampsPaddingAndHandlesAnEmptyCanvas()
    {
        var result = await compositor.RenderAsync(Canvas(8, 6, Layer() with { OffsetX = 5, OffsetY = 0 }),
            (_, _) => Image(new(1, 1, [5, 6, 7, 8])), new(true, 1));
        using var image = result.Value;
        Assert.Equal((3, 2, 4, 0), (image.Width, image.Height, image.OffsetX, image.OffsetY));
        Assert.Equal(new byte[] { 5, 6, 7, 8 }, image.Pixels[4..8]);
        var empty = (await compositor.RenderAsync(Canvas(9, 9), (_, _) => throw new Exception(), new(true, 4))).Value;
        Assert.Equal((1, 1), (empty.Width, empty.Height));
        Assert.Equal(new byte[4], empty.Pixels);
    }

    [Fact]
    public async Task DownscaleIsProportionalAndFiltersInAssociatedAlpha()
    {
        using var image = (await compositor.RenderAsync(Canvas(4, 2, Layer()),
            (_, _) => Image(new(1, 1, [211, 37, 9, 255])), new(MaxOutputWidth: 3, MaxOutputHeight: 1))).Value;
        Assert.Equal((2, 1), (image.Width, image.Height));
        Assert.Equal(new byte[] { 211, 37, 9, 64, 0, 0, 0, 0 }, image.Pixels);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(30001, 1)]
    [InlineData(30000, 30000)]
    public async Task RefusesOversizedCanvasBeforeResolution(int w, int h)
    {
        var result = await compositor.RenderAsync(Canvas(w, h, Layer()), (_, _) => throw new Exception());
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, result.Error?.Code);
    }

    [Fact]
    public async Task RejectsBadOpacityAndCropsWithoutOverflow()
    {
        foreach (var layer in new[] { Layer() with { Opacity = float.NaN }, Layer() with { Opacity = 2 },
            Layer() with { SourceRect = new(int.MaxValue, 0, 2, 2) }, Layer() with { SourceRect = new(0, -1, 1, 1) } })
        {
            var result = await compositor.RenderAsync(Canvas(2, 2, layer), (_, _) => Image(new(2, 2, new byte[16])));
            Assert.Equal(DiagnosticCode.InvalidProject, result.Error?.Code);
        }
    }
}
