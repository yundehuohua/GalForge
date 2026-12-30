using System.IO.Compression;
using SkiaSharp;

namespace GalForge.Engines.Classic;

public abstract class ImageEncoderBase(
    string formatId,
    string displayName,
    string engineFamily,
    string defaultExtension,
    string[] supportedExtensions,
    bool supportsCompression,
    bool supportsMultiFrame,
    string[] supportedVariants) : IImageEncoder
{
    public string FormatId => formatId;
    public string DisplayName => displayName;
    public string EngineFamily => engineFamily;
    public string DefaultExtension => defaultExtension;
    public IReadOnlyList<string> SupportedExtensions { get; } = supportedExtensions;
    public bool SupportsCompression => supportsCompression;
    public bool SupportsMultiFrame => supportsMultiFrame;
    public IReadOnlyList<string> SupportedVariants { get; } = supportedVariants;

    public ValueTask<Result<byte[]>> EncodeAsync(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        OperationContext context)
    {
        context ??= OperationContext.Default;
        context.CancellationToken.ThrowIfCancellationRequested();

        if (frames is null || frames.Count == 0)
            return ValueTask.FromResult(Result<byte[]>.Fail(DiagnosticCode.MalformedData, "No image frames to encode."));
        if (frames.Count > 1 && !SupportsMultiFrame)
            return ValueTask.FromResult(Result<byte[]>.Fail(DiagnosticCode.UnsupportedVariant,
                $"{DisplayName} does not support multi-frame encoding."));

        options ??= new ImageEncodeOptions();
        string? variant = string.IsNullOrWhiteSpace(options.Variant)
            ? null
            : options.Variant.Trim().ToLowerInvariant();
        if (variant is not null && !SupportedVariants.Contains(variant, StringComparer.OrdinalIgnoreCase))
            return ValueTask.FromResult(Result<byte[]>.Fail(DiagnosticCode.UnsupportedVariant,
                $"Unsupported variant '{options.Variant}' for {DisplayName}."));

        if (frames.Count > context.Limits.MaxEntryCount)
            return ValueTask.FromResult(Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded,
                $"Frame count {frames.Count} exceeds the configured limit {context.Limits.MaxEntryCount}."));

        try
        {
            ValidateCanvasOverride(options.CanvasWidth, "canvas width", context.Limits);
            ValidateCanvasOverride(options.CanvasHeight, "canvas height", context.Limits);

            long used = 0;
            foreach (var frame in frames)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (frame is null)
                    throw new InvalidDataException("Image frame entry cannot be null.");
                used += Pixels(frame.Width, frame.Height, context.Limits, used);
                ValidateCanvasOverride(frame.CanvasWidth, "frame canvas width", context.Limits);
                ValidateCanvasOverride(frame.CanvasHeight, "frame canvas height", context.Limits);
            }

            byte[] encoded = EncodeCore(frames, options, variant, context);
            context.CancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Result<byte[]>.Ok(encoded));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FormatFailure ex)
        {
            return ValueTask.FromResult(Result<byte[]>.Fail(ex.Code, ex.Message));
        }
        catch (OverflowException ex)
        {
            return ValueTask.FromResult(Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded,
                $"{DisplayName}: {ex.Message}"));
        }
        catch (InvalidDataException ex)
        {
            return ValueTask.FromResult(Result<byte[]>.Fail(DiagnosticCode.MalformedData, ex.Message));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return ValueTask.FromResult(Result<byte[]>.Fail(DiagnosticCode.IoError, ex.Message));
        }
    }

    protected abstract byte[] EncodeCore(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        string? variant,
        OperationContext context);

    private static void ValidateCanvasOverride(int? value, string label, ResourceLimits limits)
    {
        if (!value.HasValue) return;
        Require(value.Value > 0, $"Invalid {label}: {value.Value}.");
        Size(value.Value, limits.MaxImageDimension);
    }

    protected static bool HasTransparency(DecodedImage frame)
    {
        var pixels = frame.Pixels;
        int w = frame.Width, h = frame.Height, stride = frame.Stride;
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                if (pixels[row + x * 4 + 3] < 255)
                    return true;
            }
        }
        return false;
    }

    protected static int ResolveOffsetX(DecodedImage frame, ImageEncodeOptions options) =>
        options.OffsetX ?? frame.OffsetX;

    protected static int ResolveOffsetY(DecodedImage frame, ImageEncodeOptions options) =>
        options.OffsetY ?? frame.OffsetY;

    protected static (int Width, int Height) ResolveCanvasSize(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        ResourceLimits limits)
    {
        int cw = options.CanvasWidth
            ?? frames.Select(f => f.CanvasWidth).FirstOrDefault(v => v.HasValue)
            ?? Math.Max(1, frames.Max(f => Math.Max(f.Width, checked(ResolveOffsetX(f, options) + f.Width))));
        int ch = options.CanvasHeight
            ?? frames.Select(f => f.CanvasHeight).FirstOrDefault(v => v.HasValue)
            ?? Math.Max(1, frames.Max(f => Math.Max(f.Height, checked(ResolveOffsetY(f, options) + f.Height))));
        Pixels(cw, ch, limits);
        return (cw, ch);
    }

    protected static byte[] EncodePng(DecodedImage frame, bool premultiply, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        var dstSpan = bitmap.GetPixelSpan();
        int dstStride = bitmap.RowBytes;
        int srcStride = frame.Stride;
        int width = frame.Width;
        int height = frame.Height;
        var src = frame.Pixels;

        if (!premultiply)
        {
            for (int y = 0; y < height; y++)
            {
                if ((y & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                src.AsSpan(y * srcStride, width * 4).CopyTo(dstSpan.Slice(y * dstStride, width * 4));
            }
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                if ((y & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                var srcRow = src.AsSpan(y * srcStride, width * 4);
                var dstRow = dstSpan.Slice(y * dstStride, width * 4);
                for (int x = 0; x < width; x++)
                {
                    int i = x * 4;
                    byte a = srcRow[i + 3];
                    if (a == 0)
                    {
                        dstRow[i] = 0;
                        dstRow[i + 1] = 0;
                        dstRow[i + 2] = 0;
                        dstRow[i + 3] = 0;
                    }
                    else if (a == 255)
                    {
                        dstRow[i] = srcRow[i];
                        dstRow[i + 1] = srcRow[i + 1];
                        dstRow[i + 2] = srcRow[i + 2];
                        dstRow[i + 3] = 255;
                    }
                    else
                    {
                        dstRow[i] = (byte)((srcRow[i] * a + 127) / 255);
                        dstRow[i + 1] = (byte)((srcRow[i + 1] * a + 127) / 255);
                        dstRow[i + 2] = (byte)((srcRow[i + 2] * a + 127) / 255);
                        dstRow[i + 3] = a;
                    }
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        using var pixmap = bitmap.PeekPixels();
        using var encoded = pixmap.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded is null)
            throw new InvalidDataException("SkiaSharp could not encode PNG image data.");
        return encoded.ToArray();
    }

    protected static byte[] CompressZlib(ReadOnlySpan<byte> data, bool compress)
    {
        if (data.IsEmpty)
            return [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01];
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, compress ? CompressionLevel.Optimal : CompressionLevel.NoCompression, leaveOpen: true))
        {
            zlib.Write(data);
        }
        return ms.ToArray();
    }
}
