using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Core.Media;

public enum PixelFormatKind
{
    Rgba8888Straight = 0
}

/// <summary>
/// Portable decoded image owned by caller. Always carries straight-alpha RGBA8888 pixels.
/// Optional CanvasWidth/CanvasHeight and signed OffsetX/OffsetY preserve sprite placement metadata.
/// </summary>
public sealed class DecodedImage : IDisposable
{
    private byte[]? _pixels;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public PixelFormatKind Format { get; }
    public int OffsetX { get; init; }
    public int OffsetY { get; init; }
    public int? CanvasWidth { get; init; }
    public int? CanvasHeight { get; init; }
    public string? Name { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; }

    public byte[] Pixels
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _pixels!;
        }
    }

    public DecodedImage(
        int width,
        int height,
        byte[] pixels,
        int stride = 0,
        PixelFormatKind format = PixelFormatKind.Rgba8888Straight,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        int expectedMinStride = checked(width * 4);
        int actualStride = stride == 0 ? expectedMinStride : stride;
        if (actualStride < expectedMinStride)
        {
            throw new ArgumentOutOfRangeException(nameof(stride), $"Stride {actualStride} is smaller than width * 4 ({expectedMinStride}).");
        }

        long requiredBytes = checked((long)actualStride * height);
        if (pixels.LongLength < requiredBytes)
        {
            throw new ArgumentException($"Pixel buffer ({pixels.LongLength}) is smaller than required ({requiredBytes}).", nameof(pixels));
        }

        Width = width;
        Height = height;
        Stride = actualStride;
        Format = format;
        _pixels = pixels;
        Metadata = metadata ?? new Dictionary<string, string>();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pixels = null;
    }
}

public sealed class DecodedImageSet : IDisposable
{
    public IReadOnlyList<DecodedImage> Images { get; }
    public int? CanvasWidth { get; init; }
    public int? CanvasHeight { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; }

    public DecodedImageSet(
        IReadOnlyList<DecodedImage> images,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        Images = images ?? throw new ArgumentNullException(nameof(images));
        Metadata = metadata ?? new Dictionary<string, string>();
    }

    public void Dispose()
    {
        foreach (var img in Images)
        {
            img.Dispose();
        }
    }
}

public interface IImageDecoder : IFormatProbe
{
    ValueTask<Result<DecodedImageSet>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context);
}

public sealed record DecodedAudio(
    byte[] Data,
    string ContainerFormat,
    int? SampleRate = null,
    int? Channels = null,
    int? BitsPerSample = null,
    string? SuggestedExtension = null);

public interface IAudioDecoder : IFormatProbe
{
    ValueTask<Result<DecodedAudio>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context);
}

/// <summary>
/// Decoded textual representation of a proprietary script or data file
/// (for example a BGI/Ethornell DSC script decompiled to readable instructions).
/// </summary>
public sealed record DecodedText(
    string Text,
    string FormatId,
    string DisplayFormat,
    string SuggestedExtension = ".txt",
    byte[]? DecodedBytes = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public interface ITextDecoder : IFormatProbe
{
    ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context);
}
