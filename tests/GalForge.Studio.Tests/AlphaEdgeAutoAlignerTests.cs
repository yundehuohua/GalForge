using GalForge.Core.Media;

namespace GalForge.Studio.Tests;

public class AlphaEdgeAutoAlignerTests
{
    private static DecodedImage Make(int width, int height, Func<int, int, (int Color, int Alpha)> pixel)
    {
        int stride = 4 * width + 8;
        byte[] data = new byte[stride * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            var (color, alpha) = pixel(x, y);
            int offset = y * stride + x * 4;
            data[offset] = (byte)color;
            data[offset + 1] = (byte)(color >> 8);
            data[offset + 2] = (byte)(color >> 16);
            data[offset + 3] = (byte)alpha;
        }
        return new(width, height, data, stride);
    }

    [Theory]
    [InlineData(19, 13, 41, 32)]
    [InlineData(93, 65, 76, 81)]
    [InlineData(-9, 17, 72, 67)]
    [InlineData(35, -11, 110, 89)]
    [InlineData(128, 127, 64, 66)]
    [InlineData(0, 0, 32, 32)]
    public void FindsExactTranslationOfCroppedTexture(int dx, int dy, int w, int h)
    {
        var random = new Random(770);
        int[] colors = Enumerable.Range(0, 224 * 224).Select(_ => random.Next(1 << 24)).ToArray();
        (int, int) Texture(int x, int y) => x < 0 || y < 0 ? (0, 0) : (colors[y * 224 + x], 255);
        using var basis = Make(224, 224, Texture);
        using var overlay = Make(w, h, (x, y) => Texture(x + dx, y + dy));
        var result = AlphaEdgeAutoAligner.Align(basis, overlay);
        Assert.False(result.IsAmbiguous, result.ToString());
        Assert.Equal((dx, dy), (result.OffsetX, result.OffsetY));
        Assert.InRange(result.Confidence, .8, 1);
    }

    [Fact]
    public void UsesAlphaEdgesAndIgnoresInvisibleRgb()
    {
        static int Alpha(int x, int y) => (x - 35) * (x - 35) + (y - 27) * (y - 27) < 100 ||
            x is > 42 and < 50 && y is > 21 and < 40 ? 180 : 0;
        using var basis = Make(80, 80, (x, y) => (Alpha(x, y) > 0 ? 0 : x * 537, Alpha(x, y)));
        using var overlay = Make(44, 40, (x, y) => (0, Alpha(x + 16, y + 10)));
        var result = AlphaEdgeAutoAligner.Align(basis, overlay, 32);
        Assert.False(result.IsAmbiguous, result.ToString());
        Assert.Equal((16, 10), (result.OffsetX, result.OffsetY));
    }

    [Fact]
    public void RejectsRepeatingTilesEvenWhenOnlyOneMatchHasFullOverlap()
    {
        using var tiles = Make(36, 36, (x, y) => ((x % 12 * 17 + y % 12 * 313) * 1901, 255));
        var result = AlphaEdgeAutoAligner.Align(tiles, tiles, 18);
        Assert.True(result.IsAmbiguous, result.ToString());
        Assert.InRange(result.Confidence, 0, .3);
    }

    [Fact]
    public void RejectsFlatTransparentSparseAndRepeatedMatches()
    {
        using var flat = Make(32, 32, (_, _) => (0xabcdef, 255));
        using var blank = Make(32, 32, (x, y) => (x * y * 33, 0));
        using var sparse = Make(32, 32, (x, y) => (0, x == 5 && y == 5 ? 255 : 0));
        using var stripes = Make(32, 32, (x, y) => (x % 4 == 0 ? 0xffffff : 0, 255));
        using var checker = Make(32, 32, (x, y) => ((x + y) % 2 == 0 ? 0xffffff : 0, 255));
        foreach (var (a, b) in new[] { (flat, stripes), (stripes, flat), (blank, blank), (stripes, blank),
            (sparse, sparse), (checker, checker), (stripes, stripes) })
        {
            var result = AlphaEdgeAutoAligner.Align(a, b);
            Assert.True(result.IsAmbiguous, result.ToString());
            Assert.InRange(result.Confidence, 0, .3);
            Assert.NotEmpty(result.DiagnosticNote);
        }
    }

    [Fact]
    public void AlignInWindowFindsOffsetBeyondDefaultRadius()
    {
        var random = new Random(901);
        const int baseW = 512, baseH = 600, dx = 260, dy = 290, ow = 96, oh = 88;
        int[] colors = Enumerable.Range(0, baseW * baseH).Select(_ => random.Next(1 << 24)).ToArray();
        (int, int) Texture(int x, int y) => (colors[y * baseW + x], 255);
        using var basis = Make(baseW, baseH, Texture);
        using var overlay = Make(ow, oh, (x, y) => Texture(x + dx, y + dy));
        var result = AlphaEdgeAutoAligner.AlignInWindow(basis, overlay, -64, baseW - 2, -64, baseH - 2);
        Assert.False(result.IsAmbiguous, result.ToString());
        Assert.Equal((dx, dy), (result.OffsetX, result.OffsetY));
        Assert.InRange(result.Confidence, .8, 1);
    }
}
