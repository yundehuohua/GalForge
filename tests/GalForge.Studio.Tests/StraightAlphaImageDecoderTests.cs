using GalForge.Core.Operations;
using SkiaSharp;

namespace GalForge.Studio.Tests;

public sealed class StraightAlphaImageDecoderTests
{
    [Fact]
    public void PreservesLowAlphaRgbWithoutPremultiplicationLoss()
    {
        using var bmp = new SKBitmap(new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bmp.SetPixel(0, 0, new SKColor(100, 150, 200, 1));
        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 100);
        byte[] pngBytes = encoded.ToArray();

        var res = StraightAlphaImageDecoder.DecodeBytes(pngBytes, ResourceLimits.Default, "low-alpha.png");
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var img = res.Value;
        Assert.Equal((1, 1), (img.Width, img.Height));
        Assert.Equal([100, 150, 200, 1], img.Pixels);
    }

    [Fact]
    public void EnforcesDimensionAndByteLimits()
    {
        using var bmp = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 100);
        var tooSmallDim = new ResourceLimits { MaxImageDimension = 2 };
        var res = StraightAlphaImageDecoder.DecodeBytes(encoded.ToArray(), tooSmallDim);
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
    }
}
