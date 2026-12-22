using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using SkiaSharp;

namespace GalForge.Studio;

/// <summary>
/// Registration entry point for the headless SkiaSharp sprite composition engine.
/// Track A2 (Codex gpt-6.3-astra) implements the full compositor, grouper, serializer, batch exporter, PSD writer, and auto-aligner.
/// </summary>
public static class StudioRegistration
{
    public static ISpriteCompositor CreateCompositor() => new BootstrapSkiaCompositor();
}

internal sealed class BootstrapSkiaCompositor : ISpriteCompositor
{
    public ValueTask<Result<DecodedImage>> RenderAsync(
        SpriteCompositionDefinition composition,
        Func<SpriteLayerDefinition, CancellationToken, ValueTask<Result<DecodedImage>>> imageResolver,
        SpriteRenderOptions? options = null,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Result<DecodedImage>.Fail(
            DiagnosticCode.UnsupportedVariant,
            "Full sprite compositor is being implemented in Track A2."));

    public Result<byte[]> EncodePng(DecodedImage image)
    {
        var info = new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(info);
        System.Runtime.InteropServices.Marshal.Copy(image.Pixels, 0, bmp.GetPixels(), Math.Min(image.Pixels.Length, info.BytesSize));
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data is null
            ? Result<byte[]>.Fail(DiagnosticCode.IoError, "SkiaSharp failed to encode PNG.")
            : Result<byte[]>.Ok(data.ToArray());
    }

    public Result<byte[]> EncodeWebP(DecodedImage image, float quality = 90f, bool lossless = true)
    {
        var info = new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(info);
        System.Runtime.InteropServices.Marshal.Copy(image.Pixels, 0, bmp.GetPixels(), Math.Min(image.Pixels.Length, info.BytesSize));
        using var data = bmp.Encode(SKEncodedImageFormat.Webp, lossless ? 100 : (int)Math.Clamp(quality, 1, 100));
        return data is null
            ? Result<byte[]>.Fail(DiagnosticCode.IoError, "SkiaSharp failed to encode WebP.")
            : Result<byte[]>.Ok(data.ToArray());
    }
}
