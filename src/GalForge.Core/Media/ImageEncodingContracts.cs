using GalForge.Core.Operations;

namespace GalForge.Core.Media;

public sealed record ImageEncodeOptions(
    bool Compress = true,
    string? Variant = null,
    int? OffsetX = null,
    int? OffsetY = null,
    int? CanvasWidth = null,
    int? CanvasHeight = null,
    IReadOnlyDictionary<string, string>? ExtraOptions = null);

public sealed record ImageConvertSummary(
    string FormatId,
    string OutputPath,
    int Width,
    int Height,
    int FrameCount,
    long OutputBytes);

public interface IImageEncoder
{
    string FormatId { get; }
    string DisplayName { get; }
    string EngineFamily { get; }
    string DefaultExtension { get; }
    IReadOnlyList<string> SupportedExtensions { get; }
    bool SupportsCompression { get; }
    bool SupportsMultiFrame { get; }
    IReadOnlyList<string> SupportedVariants { get; }

    ValueTask<Result<byte[]>> EncodeAsync(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        OperationContext context);
}
