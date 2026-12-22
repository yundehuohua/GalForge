using System.Runtime.InteropServices;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using SkiaSharp;

namespace GalForge.Studio;

/// <summary>
/// Decodes encoded images (PNG/WebP/BMP/JPEG) directly into straight-alpha RGBA8888 without an
/// intermediate premultiplied bitmap conversion, preserving low-alpha RGB precision.
/// </summary>
public static class StraightAlphaImageDecoder
{
    public static Result<DecodedImage> DecodeFile(string fullPath, ResourceLimits limits, string? sourceId = null)
    {
        if (!File.Exists(fullPath))
        {
            return Result<DecodedImage>.Fail(DiagnosticCode.MissingCompanion, $"Image file not found: {fullPath}", sourceId ?? fullPath);
        }

        try
        {
            long len = new FileInfo(fullPath).Length;
            if (len > limits.MaxDecodedImageBytes)
            {
                return Result<DecodedImage>.Fail(DiagnosticCode.ResourceLimitExceeded, $"Image file exceeds limit ({len} bytes).", sourceId ?? fullPath);
            }

            using var codec = SKCodec.Create(fullPath);
            return DecodeCodec(codec, limits, sourceId ?? fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<DecodedImage>.Fail(DiagnosticCode.IoError, ex.Message, sourceId ?? fullPath);
        }
    }

    public static Result<DecodedImage> DecodeBytes(byte[] encodedBytes, ResourceLimits limits, string? sourceId = null)
    {
        ArgumentNullException.ThrowIfNull(encodedBytes);
        if (encodedBytes.LongLength > limits.MaxDecodedImageBytes)
        {
            return Result<DecodedImage>.Fail(DiagnosticCode.ResourceLimitExceeded, $"Encoded image exceeds limit ({encodedBytes.LongLength} bytes).", sourceId);
        }

        using var ms = new MemoryStream(encodedBytes, writable: false);
        using var codec = SKCodec.Create(ms);
        return DecodeCodec(codec, limits, sourceId);
    }

    private static Result<DecodedImage> DecodeCodec(SKCodec? codec, ResourceLimits limits, string? sourceId)
    {
        if (codec is null)
        {
            return Result<DecodedImage>.Fail(DiagnosticCode.MalformedData, "Failed to create image codec.", sourceId);
        }

        int w = codec.Info.Width;
        int h = codec.Info.Height;
        if (w <= 0 || h <= 0)
        {
            return Result<DecodedImage>.Fail(DiagnosticCode.MalformedData, $"Invalid image dimensions {w}x{h}.", sourceId);
        }

        if (w > limits.MaxImageDimension || h > limits.MaxImageDimension)
        {
            return Result<DecodedImage>.Fail(DiagnosticCode.ResourceLimitExceeded, $"Image dimensions {w}x{h} exceed limit {limits.MaxImageDimension}.", sourceId);
        }

        long byteCount;
        try
        {
            byteCount = checked((long)w * h * 4);
        }
        catch (OverflowException)
        {
            return Result<DecodedImage>.Fail(DiagnosticCode.ResourceLimitExceeded, "Image pixel byte count overflows.", sourceId);
        }

        if (byteCount > limits.MaxDecodedImageBytes || byteCount > int.MaxValue)
        {
            return Result<DecodedImage>.Fail(DiagnosticCode.ResourceLimitExceeded, $"Decoded image size ({byteCount} bytes) exceeds limit {limits.MaxDecodedImageBytes}.", sourceId);
        }

        var dstInfo = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        byte[] pixels = new byte[(int)byteCount];
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var result = codec.GetPixels(dstInfo, pin.AddrOfPinnedObject());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                return Result<DecodedImage>.Fail(DiagnosticCode.MalformedData, $"Codec failed with status {result}.", sourceId);
            }
        }
        finally
        {
            pin.Free();
        }

        return Result<DecodedImage>.Ok(new DecodedImage(w, h, pixels, w * 4));
    }
}
