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

        var canvas = CreateBlankCanvas(composition.CanvasWidth, composition.CanvasHeight);
        var ordered = composition.Layers.OrderBy(x => x.ZIndex).ToArray();
        var draw = await DrawLayersOntoAsync(canvas, ordered, imageResolver, cancellationToken).ConfigureAwait(false);
        if (!draw.IsSuccess) return draw;
        cancellationToken.ThrowIfCancellationRequested();
        return Result<DecodedImage>.Ok(FinalizeCanvas(canvas, options, cancellationToken));
    }

    internal static DecodedImage CreateBlankCanvas(int width, int height) =>
        new(width, height, new byte[checked(width * height * 4)])
        {
            CanvasWidth = width,
            CanvasHeight = height
        };

    internal static DecodedImage CloneCanvas(DecodedImage source)
    {
        var copy = new byte[source.Pixels.Length];
        Buffer.BlockCopy(source.Pixels, 0, copy, 0, copy.Length);
        return new(source.Width, source.Height, copy)
        {
            OffsetX = source.OffsetX,
            OffsetY = source.OffsetY,
            CanvasWidth = source.CanvasWidth,
            CanvasHeight = source.CanvasHeight
        };
    }

    internal static async ValueTask<Result<DecodedImage>> DrawLayersOntoAsync(
        DecodedImage canvas,
        IReadOnlyList<SpriteLayerDefinition> layers,
        Func<SpriteLayerDefinition, CancellationToken, ValueTask<Result<DecodedImage>>> imageResolver,
        CancellationToken cancellationToken)
    {
        foreach (var layer in layers)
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
        return Result<DecodedImage>.Ok(canvas);
    }

    internal static DecodedImage FinalizeCanvas(DecodedImage canvas, SpriteRenderOptions options, CancellationToken token) =>
        Finish(canvas, options, token);

    private static void Draw(DecodedImage canvas, DecodedImage image, SpriteLayerDefinition layer,
        SpriteSourceRect crop, CancellationToken token)
    {
        int left = Math.Max(0, layer.OffsetX), top = Math.Max(0, layer.OffsetY);
        int right = (int)Math.Min(canvas.Width, (long)layer.OffsetX + crop.Width);
        int bottom = (int)Math.Min(canvas.Height, (long)layer.OffsetY + crop.Height);
        if (left >= right || top >= bottom) return;

        bool isNormal = layer.BlendMode == SpriteBlendMode.Normal;
        bool fullOpacity = layer.Opacity == 1.0f;
        double opacity = layer.Opacity;
        var target = canvas.Pixels.AsSpan();
        var pixels = image.Pixels;
        for (int y = top; y < bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            int src = (crop.Y + (y - layer.OffsetY)) * image.Stride + (crop.X + (left - layer.OffsetX)) * 4;
            int dst = y * canvas.Stride + left * 4;
            if (isNormal)
            {
                for (int x = left; x < right; x++, src += 4, dst += 4)
                {
                    byte srcA = pixels[src + 3];
                    if (srcA == 0) continue;
                    double sa = srcA * opacity / 255;
                    byte dstA = target[dst + 3];
                    if (dstA == 0 || (fullOpacity && srcA == 255))
                    {
                        target[dst] = pixels[src];
                        target[dst + 1] = pixels[src + 1];
                        target[dst + 2] = pixels[src + 2];
                        target[dst + 3] = fullOpacity ? srcA : Round(sa * 255);
                        continue;
                    }

                    double da = dstA / 255d;
                    double daFactor = da * (1 - sa);
                    double alpha = sa + daFactor;
                    double invAlpha = 1 / alpha;
                    target[dst] = Round((sa * pixels[src] + daFactor * target[dst]) * invAlpha);
                    target[dst + 1] = Round((sa * pixels[src + 1] + daFactor * target[dst + 1]) * invAlpha);
                    target[dst + 2] = Round((sa * pixels[src + 2] + daFactor * target[dst + 2]) * invAlpha);
                    target[dst + 3] = Round(alpha * 255);
                }
                continue;
            }

            for (int x = left; x < right; x++, src += 4, dst += 4)
            {
                byte srcA = pixels[src + 3];
                if (srcA == 0) continue;
                double sa = srcA * opacity / 255;
                byte dstA = target[dst + 3];
                if (dstA == 0)
                {
                    target[dst] = pixels[src];
                    target[dst + 1] = pixels[src + 1];
                    target[dst + 2] = pixels[src + 2];
                    target[dst + 3] = fullOpacity ? srcA : Round(sa * 255);
                    continue;
                }

                // Source-over, with the blend function applied only in the overlap.
                double da = dstA / 255d;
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
            int wCanvas = canvas.Width, hCanvas = canvas.Height, stride = canvas.Stride;
            top = hCanvas;
            for (int y = 0; y < hCanvas; y++)
            {
                token.ThrowIfCancellationRequested();
                int row = y * stride + 3;
                for (int x = 0; x < wCanvas; x++)
                {
                    if (pixels[row + 4 * x] == 0) continue;
                    top = y;
                    goto FoundTop;
                }
            }
            FoundTop:
            if (top == hCanvas) return new(1, 1, new byte[4]);

            bottom = top + 1;
            for (int y = hCanvas - 1; y > top; y--)
            {
                token.ThrowIfCancellationRequested();
                int row = y * stride + 3;
                for (int x = 0; x < wCanvas; x++)
                {
                    if (pixels[row + 4 * x] == 0) continue;
                    bottom = y + 1;
                    goto FoundBottom;
                }
            }
            FoundBottom:
            left = wCanvas;
            right = 0;
            for (int y = top; y < bottom; y++)
            {
                token.ThrowIfCancellationRequested();
                int row = y * stride + 3;
                for (int x = 0; x < left; x++)
                {
                    if (pixels[row + 4 * x] == 0) continue;
                    left = x;
                    break;
                }
                for (int x = wCanvas - 1; x >= right; x--)
                {
                    if (pixels[row + 4 * x] == 0) continue;
                    right = x + 1;
                    break;
                }
            }
            int pad = Math.Min(options.TrimPadding, Math.Max(wCanvas, hCanvas));
            left = Math.Max(0, left - pad);
            top = Math.Max(0, top - pad);
            right = Math.Min(wCanvas, right + pad);
            bottom = Math.Min(hCanvas, bottom + pad);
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
