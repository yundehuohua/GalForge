using SkiaSharp;

namespace GalForge.Engines.Classic;

internal enum Hg3EmbeddedKind
{
    Jpeg,
    Webp,
    Png
}

/// <summary>
/// Decodes plaintext embedded JPEG, WebP, and PNG payloads and optional zlib-compressed
/// img_al/imgal alpha planes found inside CatSystem2 HG-3 frames.
/// </summary>
internal static class Hg3Embedded
{
    internal static bool IsStandardSliceTag(ReadOnlySpan<byte> sig)
    {
        if (!sig.StartsWith("img"u8) || sig[3] is < (byte)'0' or > (byte)'9')
            return false;
        int i = 4;
        while (i < 8 && sig[i] is >= (byte)'0' and <= (byte)'9')
            i++;
        while (i < 8)
        {
            if (sig[i] != 0) return false;
            i++;
        }
        return true;
    }

    internal static Hg3EmbeddedKind? GetEmbeddedKind(ReadOnlySpan<byte> sig)
    {
        if (sig.SequenceEqual("img_jpg\0"u8) || sig.SequenceEqual("img_jpeg"u8) || sig.SequenceEqual("imgjpg\0\0"u8))
            return Hg3EmbeddedKind.Jpeg;
        if (sig.SequenceEqual("img_webp"u8) || sig.SequenceEqual("img_wbp\0"u8) || sig.SequenceEqual("imgwebp\0"u8))
            return Hg3EmbeddedKind.Webp;
        if (sig.SequenceEqual("img_png\0"u8) || sig.SequenceEqual("imgpng\0\0"u8))
            return Hg3EmbeddedKind.Png;
        return null;
    }

    internal static bool IsAlphaTag(ReadOnlySpan<byte> sig) =>
        sig.SequenceEqual("img_al\0\0"u8) || sig.SequenceEqual("imgal\0\0\0"u8);

    internal static byte[] DecodeImage(
        Hg3EmbeddedKind kind,
        byte[] payload,
        int expectedWidth,
        int expectedHeight,
        int expectedBytes,
        long remainingImageBudget,
        ResourceLimits limits,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(payload.Length > 0, "HG-3 embedded image payload is empty.");

        return kind switch
        {
            Hg3EmbeddedKind.Jpeg => DecodeWithSkia(
                payload, SKEncodedImageFormat.Jpeg, "JPEG",
                expectedWidth, expectedHeight, expectedBytes, ct),
            Hg3EmbeddedKind.Webp => DecodeWithSkia(
                payload, SKEncodedImageFormat.Webp, "WebP",
                expectedWidth, expectedHeight, expectedBytes, ct),
            Hg3EmbeddedKind.Png => DecodePng(
                payload, expectedWidth, expectedHeight, expectedBytes, remainingImageBudget, limits, ct),
            _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported HG-3 embedded image kind: {kind}.")
        };
    }

    internal static void ApplyAlpha(
        byte[] pixels,
        byte[] alphaTagPayload,
        int width,
        int height,
        long budget,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(alphaTagPayload.Length >= 8, "Truncated HG-3 alpha tag header.");
        uint packedLength = BinaryPrimitives.ReadUInt32LittleEndian(alphaTagPayload.AsSpan(0, 4));
        uint originalLength = BinaryPrimitives.ReadUInt32LittleEndian(alphaTagPayload.AsSpan(4, 4));
        Require(packedLength > 0 && 8L + packedLength == alphaTagPayload.Length,
            "HG-3 alpha payload length mismatch.");

        long expectedAlphaBytes = checked((long)width * height);
        Require(originalLength == expectedAlphaBytes,
            "HG-3 alpha uncompressed size does not match frame dimensions.");
        Size(alphaTagPayload.LongLength + packedLength + originalLength, budget);

        byte[] alpha = Inflate(alphaTagPayload[8..], originalLength, budget);
        for (int i = 0; i < alpha.Length; i++)
        {
            if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            pixels[i * 4 + 3] = alpha[i];
        }
    }

    internal static string EncodingName(Hg3EmbeddedKind kind, bool hasAlpha)
    {
        string baseName = kind switch
        {
            Hg3EmbeddedKind.Jpeg => "jpeg",
            Hg3EmbeddedKind.Webp => "webp",
            Hg3EmbeddedKind.Png => "png",
            _ => "embedded"
        };
        return hasAlpha ? baseName + "+alpha" : baseName;
    }

    private static byte[] DecodeWithSkia(
        byte[] payload,
        SKEncodedImageFormat expectedFormat,
        string formatName,
        int expectedWidth,
        int expectedHeight,
        int expectedBytes,
        CancellationToken ct)
    {
        ValidateMagic(payload, expectedFormat, formatName);

        using var stream = new MemoryStream(payload, writable: false);
        using var codec = SKCodec.Create(stream);
        Require(codec is not null, $"Invalid HG-3 embedded {formatName} stream.");
        Require(codec!.EncodedFormat == expectedFormat,
            $"HG-3 embedded image format mismatch: expected {formatName}, got {codec.EncodedFormat}.");

        if (codec.EncodedOrigin != SKEncodedOrigin.TopLeft)
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                $"Unsupported HG-3 embedded {formatName} orientation: {codec.EncodedOrigin}.");
        }
        if (codec.FrameCount > 1)
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                $"Animated HG-3 embedded {formatName} images are not supported.");
        }

        SKImageInfo sourceInfo = codec.Info;
        Require(sourceInfo.Width > 0 && sourceInfo.Height > 0,
            $"Invalid HG-3 embedded {formatName} dimensions.");
        Require(sourceInfo.Width == expectedWidth && sourceInfo.Height == expectedHeight,
            $"HG-3 embedded {formatName} dimensions ({sourceInfo.Width}x{sourceInfo.Height}) do not match stdinfo ({expectedWidth}x{expectedHeight}).");

        ct.ThrowIfCancellationRequested();
        var pixels = new byte[expectedBytes];
        SKAlphaType targetAlpha = sourceInfo.AlphaType == SKAlphaType.Opaque
            ? SKAlphaType.Opaque
            : SKAlphaType.Unpremul;
        var targetInfo = new SKImageInfo(expectedWidth, expectedHeight, SKColorType.Rgba8888, targetAlpha);
        SKCodecResult result = codec.GetPixels(targetInfo, pixels);
        bool needsUnpremultiply = false;
        if (result == SKCodecResult.InvalidConversion && targetAlpha == SKAlphaType.Unpremul)
        {
            var premulInfo = new SKImageInfo(expectedWidth, expectedHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
            result = codec.GetPixels(premulInfo, pixels);
            needsUnpremultiply = true;
        }
        ct.ThrowIfCancellationRequested();
        Require(result == SKCodecResult.Success,
            $"Failed to decode HG-3 embedded {formatName} image: {result}.");

        if (needsUnpremultiply)
            Unpremultiply(pixels, ct);

        return pixels;
    }

    private static byte[] DecodePng(
        byte[] payload,
        int expectedWidth,
        int expectedHeight,
        int expectedBytes,
        long remainingImageBudget,
        ResourceLimits limits,
        CancellationToken ct)
    {
        var (w, h, rgba) = PngImageReader.Decode(
            payload,
            unpremultiply: false,
            limits with { MaxDecodedImageBytes = remainingImageBudget },
            ct);
        Require(w == expectedWidth && h == expectedHeight && rgba.Length == expectedBytes,
            $"HG-3 embedded PNG dimensions ({w}x{h}) do not match stdinfo ({expectedWidth}x{expectedHeight}).");
        return rgba;
    }

    private static void ValidateMagic(byte[] payload, SKEncodedImageFormat expectedFormat, string formatName)
    {
        if (expectedFormat == SKEncodedImageFormat.Jpeg)
        {
            Require(payload.Length >= 4 && payload[0] == 0xFF && payload[1] == 0xD8 && payload[2] == 0xFF,
                $"Invalid HG-3 embedded {formatName} signature.");
            return;
        }

        if (expectedFormat == SKEncodedImageFormat.Webp)
        {
            Require(payload.Length >= 12
                && payload.AsSpan(0, 4).SequenceEqual("RIFF"u8)
                && payload.AsSpan(8, 4).SequenceEqual("WEBP"u8),
                $"Invalid HG-3 embedded {formatName} signature.");
            uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4, 4));
            Require(8L + riffSize == payload.Length,
                "HG-3 embedded WebP RIFF size mismatch.");
        }
    }

    private static void Unpremultiply(byte[] rgba, CancellationToken ct)
    {
        for (int i = 0; i < rgba.Length; i += 4)
        {
            if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            byte a = rgba[i + 3];
            if (a == 0)
            {
                rgba[i] = 0;
                rgba[i + 1] = 0;
                rgba[i + 2] = 0;
            }
            else if (a < 255)
            {
                rgba[i] = (byte)Math.Min(255, (rgba[i] * 255 + a / 2) / a);
                rgba[i + 1] = (byte)Math.Min(255, (rgba[i + 1] * 255 + a / 2) / a);
                rgba[i + 2] = (byte)Math.Min(255, (rgba[i + 2] * 255 + a / 2) / a);
            }
        }
    }
}
