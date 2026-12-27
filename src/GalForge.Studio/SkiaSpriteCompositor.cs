using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using SkiaSharp;

namespace GalForge.Studio;

/// <summary>
/// Composites borrowed RGBA layers into a new image. The managed canvas uses straight alpha.
/// No 8-bit premultiplication round trip is needed.
/// </summary>
public sealed class SkiaSpriteCompositor : ISpriteCompositor
{
    private static SKBitmap Bitmap(int width, int height) =>
        new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));

    /// <inheritdoc/>
    public async ValueTask<Result<DecodedImage>> RenderAsync(
        SpriteCompositionDefinition composition,
        Func<SpriteLayerDefinition, CancellationToken, ValueTask<Result<DecodedImage>>> imageResolver,
        SpriteRenderOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        if (!SpriteGeometry.Fits(composition.CanvasWidth, composition.CanvasHeight))
            return Result<DecodedImage>.Fail(DiagnosticCode.ResourceLimitExceeded, "Invalid or oversized sprite canvas.");
        if (options.TrimPadding < 0 || options.MaxOutputWidth <= 0 || options.MaxOutputHeight <= 0)
            return Result<DecodedImage>.Fail(DiagnosticCode.InvalidProject, "Invalid padding or output dimensions.");

        var canvas = new DecodedImage(composition.CanvasWidth, composition.CanvasHeight,
            new byte[checked(composition.CanvasWidth * composition.CanvasHeight * 4)])
        {
            CanvasWidth = composition.CanvasWidth,
            CanvasHeight = composition.CanvasHeight
        };
        foreach (var layer in composition.Layers.OrderBy(x => x.ZIndex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!layer.Visible || layer.Opacity == 0) continue;
            if (!SpriteGeometry.ValidLayer(layer))
                return Result<DecodedImage>.Fail(DiagnosticCode.InvalidProject, "Invalid layer parameters.", layer.LayerId);

            var result = await imageResolver(layer, cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess) return result;
            if (!SpriteGeometry.TryCrop(layer, result.Value, out var crop))
                return Result<DecodedImage>.Fail(DiagnosticCode.InvalidProject, "Source rectangle exceeds image.", layer.LayerId);
            Draw(canvas, result.Value, layer, crop, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Result<DecodedImage>.Ok(Finish(canvas, options, cancellationToken));
    }

    private static void Draw(DecodedImage canvas, DecodedImage image, SpriteLayerDefinition layer,
        SpriteSourceRect crop, CancellationToken token)
    {
        int left = Math.Max(0, layer.OffsetX), top = Math.Max(0, layer.OffsetY);
        int right = (int)Math.Min(canvas.Width, (long)layer.OffsetX + crop.Width);
        int bottom = (int)Math.Min(canvas.Height, (long)layer.OffsetY + crop.Height);
        if (left >= right || top >= bottom) return;

        var target = canvas.Pixels.AsSpan();
        var pixels = image.Pixels;
        for (int y = top; y < bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            int src = (crop.Y + (y - layer.OffsetY)) * image.Stride + (crop.X + (left - layer.OffsetX)) * 4;
            int dst = y * canvas.Stride + left * 4;
            for (int x = left; x < right; x++, src += 4, dst += 4)
            {
                if (pixels[src + 3] == 0) continue;
                double sa = pixels[src + 3] * (double)layer.Opacity / 255;
                double da = target[dst + 3] / 255d;
                if (da == 0 || (sa == 1 && layer.BlendMode == SpriteBlendMode.Normal))
                {
                    pixels.AsSpan(src, 4).CopyTo(target[dst..]);
                    target[dst + 3] = Round(sa * 255);
                    continue;
                }

                // Source-over, with the blend function applied only in the overlap.
                double alpha = sa + da * (1 - sa);
                for (int c = 0; c < 3; c++)
                {
                    double s = pixels[src + c], d = target[dst + c];
                    double blend = layer.BlendMode switch
                    {
                        SpriteBlendMode.Multiply => s * d / 255,
                        SpriteBlendMode.Screen => s + d - s * d / 255,
                        SpriteBlendMode.Add => Math.Min(255, s + d),
                        SpriteBlendMode.Overlay => d < 128 ? 2 * d * s / 255 : 255 - 2 * (255 - d) * (255 - s) / 255,
                        SpriteBlendMode.Darken => Math.Min(s, d),
                        SpriteBlendMode.Lighten => Math.Max(s, d),
                        _ => s
                    };
                    target[dst + c] = Round((sa * ((1 - da) * s + da * blend) + da * (1 - sa) * d) / alpha);
                }
                target[dst + 3] = Round(alpha * 255);
            }
        }
    }

    private static byte Round(double value) => (byte)Math.Clamp((int)(value + .5), 0, 255);

    private static DecodedImage Finish(DecodedImage canvas, SpriteRenderOptions options, CancellationToken token)
    {
        var pixels = canvas.Pixels.AsSpan();
        int left = 0, top = 0, right = canvas.Width, bottom = canvas.Height;
        if (options.TrimTransparent)
        {
            left = canvas.Width;
            top = canvas.Height;
            right = bottom = 0;
            for (int y = 0; y < canvas.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < canvas.Width; x++)
                {
                    if (pixels[y * canvas.Stride + 4 * x + 3] == 0) continue;
                    left = Math.Min(x, left);
                    top = Math.Min(y, top);
                    right = Math.Max(x + 1, right);
                    bottom = Math.Max(y + 1, bottom);
                }
            }
            if (right == 0) return new(1, 1, new byte[4]);
            int pad = Math.Min(options.TrimPadding, Math.Max(canvas.Width, canvas.Height));
            left = Math.Max(0, left - pad);
            top = Math.Max(0, top - pad);
            right = Math.Min(canvas.Width, right + pad);
            bottom = Math.Min(canvas.Height, bottom + pad);
        }

        int w = right - left, h = bottom - top;
        double scale = Math.Min(Math.Min(options.MaxOutputWidth ?? w, w) / (double)w,
            Math.Min(options.MaxOutputHeight ?? h, h) / (double)h);
        int width = Math.Max(1, (int)Math.Round(w * scale, MidpointRounding.AwayFromZero));
        int height = Math.Max(1, (int)Math.Round(h * scale, MidpointRounding.AwayFromZero));
        if (scale == 1 && width == canvas.Width && height == canvas.Height)
            return canvas;

        var output = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            if (scale == 1)
            {
                pixels.Slice((top + y) * canvas.Stride + left * 4, width * 4).CopyTo(output.AsSpan(y * width * 4));
                continue;
            }

            // Area filter in premultiplied double precision, then unassociate once.
            double y0 = (double)y * h / height, y1 = (double)(y + 1) * h / height;
            for (int x = 0; x < width; x++)
            {
                double x0 = (double)x * w / width, x1 = (double)(x + 1) * w / width;
                double a = 0, r = 0, g = 0, b = 0;
                for (int sy = (int)y0; sy < y1; sy++)
                for (int sx = (int)x0; sx < x1; sx++)
                {
                    int p = (top + sy) * canvas.Stride + (left + sx) * 4;
                    double weight = (Math.Min(sy + 1, y1) - Math.Max(sy, y0)) *
                        (Math.Min(sx + 1, x1) - Math.Max(sx, x0)) * pixels[p + 3];
                    a += weight;
                    r += weight * pixels[p];
                    g += weight * pixels[p + 1];
                    b += weight * pixels[p + 2];
                }
                if (a == 0) continue;
                int i = (y * width + x) * 4;
                output[i] = Round(r / a);
                output[i + 1] = Round(g / a);
                output[i + 2] = Round(b / a);
                output[i + 3] = Round(a / ((x1 - x0) * (y1 - y0)));
            }
        }
        return new(width, height, output) { OffsetX = left, OffsetY = top, CanvasWidth = canvas.Width, CanvasHeight = canvas.Height };
    }

    /// <inheritdoc/>
    public Result<byte[]> EncodePng(DecodedImage image) => Encode(image, false, 100, true);

    /// <inheritdoc/>
    public Result<byte[]> EncodeWebP(DecodedImage image, float quality = 90f, bool lossless = true) =>
        Encode(image, true, quality, lossless);

    private static Result<byte[]> Encode(DecodedImage image, bool webp, float quality, bool lossless)
    {
        if (!SpriteGeometry.Fits(image.Width, image.Height))
            return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, "Image exceeds encoding budget.");
        using var bitmap = Bitmap(image.Width, image.Height);
        var destination = bitmap.GetPixelSpan();
        for (int y = 0; y < image.Height; y++)
            image.Pixels.AsSpan(y * image.Stride, image.Width * 4).CopyTo(destination[(y * bitmap.RowBytes)..]);

        using var pixmap = bitmap.PeekPixels();
        using var data = webp
            ? pixmap.Encode(new SKWebpEncoderOptions(lossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy,
                Math.Clamp(quality, 0, 100)))
            : pixmap.Encode(SKEncodedImageFormat.Png, 100);
        return data is null
            ? Result<byte[]>.Fail(DiagnosticCode.IoError, "Skia could not encode the sprite.")
            : Result<byte[]>.Ok(data.ToArray());
    }
}
