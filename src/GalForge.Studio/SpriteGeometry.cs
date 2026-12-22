using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Studio;

internal static class SpriteGeometry
{
    public static bool Fits(int width, int height) =>
        width is > 0 and <= 30_000 && height is > 0 and <= 30_000 &&
        checked((long)width * height * 4) <= ResourceLimits.Default.MaxDecodedImageBytes;

    public static bool ValidLayer(SpriteLayerDefinition layer) =>
        layer.Opacity is >= 0 and <= 1 && Enum.IsDefined(layer.BlendMode) &&
        layer.SourceRect is null or { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 };

    public static bool TryCrop(SpriteLayerDefinition layer, DecodedImage image, out SpriteSourceRect crop)
    {
        crop = layer.SourceRect ?? new SpriteSourceRect(0, 0, image.Width, image.Height);
        return ValidLayer(layer) && crop.X <= image.Width - crop.Width && crop.Y <= image.Height - crop.Height;
    }
}
