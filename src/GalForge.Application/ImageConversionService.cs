using System.IO.Enumeration;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;
using GalForge.Infrastructure.Vfs;
using SkiaSharp;

namespace GalForge.Application;

public sealed class ImageConversionService(FormatRegistry registry)
{
    public async Task<Result<ImageConvertSummary>> ConvertFileAsync(
        string inputPath,
        string outputPath,
        string? formatId = null,
        ImageEncodeOptions? options = null,
        bool overwrite = false,
        OperationContext? context = null)
    {
        context ??= OperationContext.Default;
        context.CancellationToken.ThrowIfCancellationRequested();

        var inputCheck = SafePathValidator.ValidateRootPath(inputPath);
        if (!inputCheck.IsSuccess) return inputCheck.MapFailure<ImageConvertSummary>();
        string fullInput = inputCheck.Value;
        if (!File.Exists(fullInput))
            return Result<ImageConvertSummary>.Fail(DiagnosticCode.PathValidationFailed, "Source image does not exist.", inputPath);

        var destCheck = ValidateOutputFilePath(outputPath);
        if (!destCheck.IsSuccess) return destCheck.MapFailure<ImageConvertSummary>();
        string destination = destCheck.Value;

        if (SafePathValidator.PathIdentity.AreSamePath(fullInput, destination))
            return Result<ImageConvertSummary>.Fail(DiagnosticCode.PathValidationFailed,
                "Output would overwrite the input image.", destination);

        var encoderRes = ResolveEncoder(formatId ?? Path.GetExtension(destination));
        if (!encoderRes.IsSuccess) return encoderRes.MapFailure<ImageConvertSummary>();
        var encoder = encoderRes.Value;

        if (!overwrite && File.Exists(destination))
            return Result<ImageConvertSummary>.Fail(DiagnosticCode.CollisionDetected,
                "Output already exists. Enable overwrite to replace it.", destination);

        options ??= new ImageEncodeOptions();
        var canvasCheck = ValidateCanvasOptions(options, context.Limits);
        if (!canvasCheck.IsSuccess) return canvasCheck.MapFailure<ImageConvertSummary>();

        try
        {
            context.Progress?.Report(new("convert.decode", 0, 1, Path.GetFileName(fullInput)));
            var decodedRes = await DecodeFileAsync(fullInput, context).ConfigureAwait(false);
            if (!decodedRes.IsSuccess) return decodedRes.MapFailure<ImageConvertSummary>();

            using var decodedSet = decodedRes.Value;
            var frames = WrapFramesWithOverrides(decodedSet, options);

            context.Progress?.Report(new("convert.encode", 0, 1, encoder.FormatId));
            var encodedRes = await encoder.EncodeAsync(frames, options, context).ConfigureAwait(false);
            if (!encodedRes.IsSuccess) return encodedRes.MapFailure<ImageConvertSummary>();

            byte[] payload = encodedRes.Value;
            var writeRes = await WriteAtomicAsync(destination, payload, overwrite, context).ConfigureAwait(false);
            if (!writeRes.IsSuccess) return writeRes.MapFailure<ImageConvertSummary>();

            int maxW = frames.Max(static f => f.Width);
            int maxH = frames.Max(static f => f.Height);
            return Result<ImageConvertSummary>.Ok(new ImageConvertSummary(
                encoder.FormatId, destination, maxW, maxH, frames.Count, payload.LongLength));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException)
        {
            return Result<ImageConvertSummary>.Fail(DiagnosticCode.IoError, ex.Message, outputPath);
        }
    }

    public async Task<Result<IReadOnlyList<ImageConvertSummary>>> ConvertDirectoryAsync(
        string inputDir,
        string outputTarget,
        string? formatId = null,
        ImageEncodeOptions? options = null,
        bool multiFrame = false,
        bool overwrite = false,
        OperationContext? context = null)
    {
        context ??= OperationContext.Default;
        context.CancellationToken.ThrowIfCancellationRequested();

        var rootCheck = SafePathValidator.ValidateRootPath(inputDir);
        if (!rootCheck.IsSuccess) return rootCheck.MapFailure<IReadOnlyList<ImageConvertSummary>>();
        string fullRoot = rootCheck.Value;
        if (!Directory.Exists(fullRoot))
            return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.PathValidationFailed, "Source directory does not exist.", inputDir);

        var targetCheck = SafePathValidator.ValidateRootPath(outputTarget);
        if (!targetCheck.IsSuccess) return targetCheck.MapFailure<IReadOnlyList<ImageConvertSummary>>();

        options ??= new ImageEncodeOptions();
        var canvasCheck = ValidateCanvasOptions(options, context.Limits);
        if (!canvasCheck.IsSuccess) return canvasCheck.MapFailure<IReadOnlyList<ImageConvertSummary>>();

        try
        {
            return multiFrame
                ? await MergeFramesAsync(fullRoot, outputTarget, formatId, options, overwrite, context).ConfigureAwait(false)
                : await ConvertBatchAsync(fullRoot, targetCheck.Value, formatId, options, overwrite, context).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException)
        {
            return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.IoError, ex.Message, outputTarget);
        }
    }

    private async Task<Result<IReadOnlyList<ImageConvertSummary>>> MergeFramesAsync(
        string fullRoot, string outputTarget, string? formatId, ImageEncodeOptions options,
        bool overwrite, OperationContext context)
    {
        var destCheck = ValidateOutputFilePath(outputTarget);
        if (!destCheck.IsSuccess) return destCheck.MapFailure<IReadOnlyList<ImageConvertSummary>>();
        string destination = destCheck.Value;

        var encoderRes = ResolveEncoder(formatId ?? Path.GetExtension(destination));
        if (!encoderRes.IsSuccess) return encoderRes.MapFailure<IReadOnlyList<ImageConvertSummary>>();
        var encoder = encoderRes.Value;
        if (!encoder.SupportsMultiFrame)
            return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.UnsupportedVariant,
                $"{encoder.DisplayName} does not support multi-frame encoding.");

        if (!overwrite && File.Exists(destination))
            return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.CollisionDetected,
                "Output already exists. Enable overwrite to replace it.", destination);

        var scanRes = CollectDecodableImages(fullRoot, skipFile: destination, skipDirectory: null, context);
        if (!scanRes.IsSuccess) return scanRes.MapFailure<IReadOnlyList<ImageConvertSummary>>();
        var items = scanRes.Value;

        var ownedSets = new List<DecodedImageSet>(items.Count);
        try
        {
            var mergedFrames = new List<DecodedImage>();
            long totalDecodedBytes = 0;

            for (int i = 0; i < items.Count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var (relPath, fullPath) = items[i];
                context.Progress?.Report(new("convert.decode", i, items.Count, relPath));

                var decodedRes = await DecodeFileAsync(fullPath, context).ConfigureAwait(false);
                if (!decodedRes.IsSuccess) return decodedRes.MapFailure<IReadOnlyList<ImageConvertSummary>>();
                var set = decodedRes.Value;
                ownedSets.Add(set);

                if (set.Images.Count > context.Limits.MaxEntryCount - mergedFrames.Count)
                    return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.ResourceLimitExceeded,
                        $"Merged frame count exceeds the configured limit ({context.Limits.MaxEntryCount}).", fullPath);

                foreach (var frame in set.Images)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    long frameBytes = frame.Pixels.LongLength;
                    if (frameBytes > context.Limits.MaxDecodedImageBytes - totalDecodedBytes)
                        return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.ResourceLimitExceeded,
                            "Merged decoded image bytes exceed the configured limit.", fullPath);
                    totalDecodedBytes += frameBytes;
                }

                mergedFrames.AddRange(WrapFramesWithOverrides(set, options));
            }

            context.Progress?.Report(new("convert.encode", 0, 1, encoder.FormatId));
            var encodedRes = await encoder.EncodeAsync(mergedFrames, options, context).ConfigureAwait(false);
            if (!encodedRes.IsSuccess) return encodedRes.MapFailure<IReadOnlyList<ImageConvertSummary>>();

            byte[] payload = encodedRes.Value;
            var writeRes = await WriteAtomicAsync(destination, payload, overwrite, context).ConfigureAwait(false);
            if (!writeRes.IsSuccess) return writeRes.MapFailure<IReadOnlyList<ImageConvertSummary>>();

            var summary = new ImageConvertSummary(
                encoder.FormatId,
                destination,
                mergedFrames.Max(static f => f.Width),
                mergedFrames.Max(static f => f.Height),
                mergedFrames.Count,
                payload.LongLength);
            return Result<IReadOnlyList<ImageConvertSummary>>.Ok([summary]);
        }
        finally
        {
            foreach (var set in ownedSets)
                set.Dispose();
        }
    }

    private async Task<Result<IReadOnlyList<ImageConvertSummary>>> ConvertBatchAsync(
        string fullRoot, string outRoot, string? formatId, ImageEncodeOptions options,
        bool overwrite, OperationContext context)
    {
        if (File.Exists(outRoot))
            return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.PathValidationFailed,
                "Expected an output directory path for batch conversion.", outRoot);

        var encoderRes = ResolveEncoder(formatId ?? string.Empty);
        if (!encoderRes.IsSuccess) return encoderRes.MapFailure<IReadOnlyList<ImageConvertSummary>>();
        var encoder = encoderRes.Value;

        var scanRes = CollectDecodableImages(fullRoot, skipFile: null, skipDirectory: outRoot, context);
        if (!scanRes.IsSuccess) return scanRes.MapFailure<IReadOnlyList<ImageConvertSummary>>();
        var items = scanRes.Value;

        var plan = new List<(string RelativePath, string InputPath, string OutputPath)>(items.Count);
        var inputs = items.Select(static item => item.FullPath).ToHashSet(SafePathValidator.PathIdentity.Comparer);
        var seenDestinations = new HashSet<string>(SafePathValidator.PathIdentity.Comparer);
        foreach (var (relPath, fullPath) in items)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string destRel = Path.ChangeExtension(relPath, encoder.DefaultExtension);
            var safeDest = SafePathValidator.ResolveSafeFullPath(outRoot, destRel);
            if (!safeDest.IsSuccess) return safeDest.MapFailure<IReadOnlyList<ImageConvertSummary>>();
            string destFull = safeDest.Value;
            if (inputs.Contains(destFull))
                return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.PathValidationFailed,
                    "Batch output would overwrite an input image.", destFull);
            if (!seenDestinations.Add(destFull))
                return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.CollisionDetected,
                    $"Duplicate output path '{destRel}'.", destFull);
            if (!overwrite && File.Exists(destFull))
                return Result<IReadOnlyList<ImageConvertSummary>>.Fail(DiagnosticCode.CollisionDetected,
                    $"Output already exists. Enable overwrite to replace it.", destFull);
            plan.Add((relPath, fullPath, destFull));
        }

        // A batch has one progress scale. Per-file byte counts would reset it on each image.
        var fileContext = context.WithProgress(null);
        var summaries = new List<ImageConvertSummary>(plan.Count);
        for (int i = 0; i < plan.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var (relPath, inputPath, destPath) = plan[i];
            context.Progress?.Report(new("convert.batch", i, plan.Count, relPath));

            var singleRes = await ConvertFileAsync(inputPath, destPath, encoder.FormatId, options, overwrite, fileContext)
                .ConfigureAwait(false);
            if (!singleRes.IsSuccess) return singleRes.MapFailure<IReadOnlyList<ImageConvertSummary>>();
            summaries.Add(singleRes.Value);
        }

        context.Progress?.Report(new("convert.batch", plan.Count, plan.Count));
        return Result<IReadOnlyList<ImageConvertSummary>>.Ok(summaries);
    }

    private Result<IImageEncoder> ResolveEncoder(string formatIdOrExtension)
    {
        if (string.IsNullOrWhiteSpace(formatIdOrExtension))
            return Result<IImageEncoder>.Fail(DiagnosticCode.UnsupportedFormat, "Specify an output image format.");

        var encoder = registry.FindImageEncoder(formatIdOrExtension);
        if (encoder is not null) return Result<IImageEncoder>.Ok(encoder);

        var choices = registry.EncodersForExtension(formatIdOrExtension).Select(static e => e.FormatId).ToArray();
        return choices.Length > 1
            ? Result<IImageEncoder>.Fail(DiagnosticCode.AmbiguousMatch,
                $"Specify a format for '{formatIdOrExtension}': {string.Join(", ", choices)}.")
            : Result<IImageEncoder>.Fail(DiagnosticCode.UnsupportedFormat,
                $"Unknown image format '{formatIdOrExtension}'.");
    }

    private static Result<string> ValidateOutputFilePath(string outputPath)
    {
        var target = SafePathValidator.ValidateRootPath(outputPath);
        if (!target.IsSuccess) return target;
        string? directory = Path.GetDirectoryName(target.Value);
        if (directory is null || Directory.Exists(target.Value) || Path.EndsInDirectorySeparator(outputPath))
            return Result<string>.Fail(DiagnosticCode.PathValidationFailed, "Expected an output file path.", outputPath);
        return SafePathValidator.ResolveSafeFullPath(directory, Path.GetFileName(target.Value));
    }

    private static Result ValidateCanvasOptions(ImageEncodeOptions options, ResourceLimits limits)
    {
        if (options.CanvasWidth is int cw)
        {
            if (cw <= 0) return Result.Fail(DiagnosticCode.MalformedData, $"Canvas width must be positive, got {cw}.");
            if (cw > limits.MaxImageDimension)
                return Result.Fail(DiagnosticCode.ResourceLimitExceeded,
                    $"Canvas width {cw} exceeds the configured limit {limits.MaxImageDimension}.");
        }
        if (options.CanvasHeight is int ch)
        {
            if (ch <= 0) return Result.Fail(DiagnosticCode.MalformedData, $"Canvas height must be positive, got {ch}.");
            if (ch > limits.MaxImageDimension)
                return Result.Fail(DiagnosticCode.ResourceLimitExceeded,
                    $"Canvas height {ch} exceeds the configured limit {limits.MaxImageDimension}.");
        }
        return Result.Ok();
    }

    private Result<List<(string RelativePath, string FullPath)>> CollectDecodableImages(
        string root,
        string? skipFile,
        string? skipDirectory,
        OperationContext context)
    {
        var items = new List<(string RelativePath, string FullPath)>();
        if (SafePathValidator.PathIdentity.AreSamePath(root, skipDirectory))
            return Result<List<(string, string)>>.Fail(DiagnosticCode.PathValidationFailed,
                "Choose an output directory different from the input directory.", root);

        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };

        context.Progress?.Report(new("convert.scan", 0));
        var files = new FileSystemEnumerable<FileInfo>(root,
            static (ref FileSystemEntry entry) => (FileInfo)entry.ToFileSystemInfo(), enumeration)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                return skipDirectory is null || !SafePathValidator.PathIdentity.AreSamePath(entry.ToFullPath(), skipDirectory);
            }
        };
        foreach (var file in files)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (SafePathValidator.PathIdentity.AreSamePath(file.FullName, skipFile)) continue;

            var relRes = SafePathValidator.NormalizeRelativePath(Path.GetRelativePath(root, file.FullName));
            if (!relRes.IsSuccess) return relRes.MapFailure<List<(string, string)>>();

            bool decodable;
            try
            {
                using var source = new FileBinarySource(file.FullName);
                decodable = IsDecodableImage(file.Name, source, context.Limits);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (!decodable) continue;
            if (items.Count >= context.Limits.MaxEntryCount)
                return Result<List<(string, string)>>.Fail(DiagnosticCode.ResourceLimitExceeded,
                    "Input exceeds the configured file count limit.", file.FullName);

            items.Add((relRes.Value, file.FullName));
            context.Progress?.Report(new("convert.scan", items.Count, CurrentItem: relRes.Value));
        }

        context.CancellationToken.ThrowIfCancellationRequested();
        if (items.Count == 0)
            return Result<List<(string, string)>>.Fail(DiagnosticCode.MalformedData, "No decodable images found.", root);

        items.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
        return Result<List<(string, string)>>.Ok(items);
    }

    private bool IsDecodableImage(string fileName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length <= 0) return false;
        // The scan only needs a yes/no answer. Avoid probing every engine for ordinary images.
        return SniffStandardImage(source) is not null || registry.MatchImage(fileName, source, limits) is not null;
    }

    private static string? SniffStandardImage(IBinarySource source)
    {
        if (source.Length < 12) return null;
        Span<byte> head = stackalloc byte[(int)Math.Min(64, source.Length)];
        int read = source.ReadAt(0, head);
        return StandardImageSniffer.Detect(head[..read]);
    }

    private async ValueTask<Result<DecodedImageSet>> DecodeFileAsync(string fullInputPath, OperationContext context)
    {
        string fileName = Path.GetFileName(fullInputPath);
        string? parentDir = Path.GetDirectoryName(fullInputPath);
        var decodeContext = context.CompanionResolver is null && parentDir is not null
            ? context.WithCompanionResolver(new HostCompanionResolver(parentDir))
            : context;

        using var source = new FileBinarySource(fullInputPath);
        if (registry.MatchImage(fileName, source, context.Limits) is { } match)
            return await match.Decoder.DecodeAsync(fileName, source, decodeContext).ConfigureAwait(false);

        if (SniffStandardImage(source) is not null)
            return DecodeStandardImage(fileName, source, context.Limits, context.CancellationToken);

        return Result<DecodedImageSet>.Fail(DiagnosticCode.UnsupportedFormat,
            $"Unsupported input image format: '{fileName}'.", fullInputPath);
    }

    private static Result<DecodedImageSet> DecodeStandardImage(
        string fileName,
        IBinarySource source,
        ResourceLimits limits,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Length > limits.MaxMemoryCacheBytes || source.Length > Array.MaxLength)
            return Result<DecodedImageSet>.Fail(DiagnosticCode.ResourceLimitExceeded,
                $"Image file exceeds the configured memory limit ({source.Length} bytes).", fileName);

        // Keep the validated file handle open and let the codec read it incrementally.
        using var stream = source.OpenRead();
        using var codec = SKCodec.Create(stream);
        if (codec is null)
            return Result<DecodedImageSet>.Fail(DiagnosticCode.MalformedData, "Failed to decode image header.", fileName);

        int width = codec.Info.Width;
        int height = codec.Info.Height;
        if (width <= 0 || height <= 0)
            return Result<DecodedImageSet>.Fail(DiagnosticCode.MalformedData, $"Invalid image dimensions {width}x{height}.", fileName);
        if (width > limits.MaxImageDimension || height > limits.MaxImageDimension)
            return Result<DecodedImageSet>.Fail(DiagnosticCode.ResourceLimitExceeded,
                $"Image dimensions {width}x{height} exceed limit {limits.MaxImageDimension}.", fileName);

        long requiredBytes;
        try { requiredBytes = checked((long)width * height * 4); }
        catch (OverflowException)
        {
            return Result<DecodedImageSet>.Fail(DiagnosticCode.ResourceLimitExceeded, "Image pixel buffer overflows.", fileName);
        }

        if (requiredBytes > limits.MaxDecodedImageBytes || requiredBytes > Array.MaxLength)
            return Result<DecodedImageSet>.Fail(DiagnosticCode.ResourceLimitExceeded,
                $"Decoded image size ({requiredBytes} bytes) exceeds limit {limits.MaxDecodedImageBytes}.", fileName);

        var pixels = new byte[(int)requiredBytes];
        SKAlphaType targetAlpha = codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul;
        var targetInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, targetAlpha);
        SKCodecResult result = codec.GetPixels(targetInfo, pixels);
        if (result == SKCodecResult.InvalidConversion && targetAlpha == SKAlphaType.Unpremul)
        {
            result = codec.GetPixels(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), pixels);
            if (result == SKCodecResult.Success)
                Unpremultiply(pixels, ct);
        }

        ct.ThrowIfCancellationRequested();
        if (result != SKCodecResult.Success)
            return Result<DecodedImageSet>.Fail(DiagnosticCode.MalformedData, $"Failed to decode image ({result}).", fileName);

        return Result<DecodedImageSet>.Ok(new DecodedImageSet([new DecodedImage(width, height, pixels) { Name = fileName }]));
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

    private static IReadOnlyList<DecodedImage> WrapFramesWithOverrides(DecodedImageSet set, ImageEncodeOptions options)
    {
        if (options.OffsetX is null && options.OffsetY is null &&
            options.CanvasWidth is null && options.CanvasHeight is null &&
            set.CanvasWidth is null && set.CanvasHeight is null)
            return set.Images;

        var result = new List<DecodedImage>(set.Images.Count);
        foreach (var f in set.Images)
        {
            result.Add(new DecodedImage(f.Width, f.Height, f.Pixels, f.Stride, f.Format, f.Metadata)
            {
                OffsetX = options.OffsetX ?? f.OffsetX,
                OffsetY = options.OffsetY ?? f.OffsetY,
                CanvasWidth = options.CanvasWidth ?? f.CanvasWidth ?? set.CanvasWidth,
                CanvasHeight = options.CanvasHeight ?? f.CanvasHeight ?? set.CanvasHeight,
                Name = f.Name
            });
        }
        return result;
    }

    private static async Task<Result> WriteAtomicAsync(
        string destination,
        byte[] payload,
        bool overwrite,
        OperationContext context)
    {
        string directory = Path.GetDirectoryName(destination)!;
        string? temporary = null;
        try
        {
            var rechecked = SafePathValidator.ValidateRootPath(destination);
            if (!rechecked.IsSuccess) return Result.Fail(rechecked.Error!);

            Directory.CreateDirectory(directory);
            string candidate = Path.Combine(directory, $".galforge-{Guid.NewGuid():N}.tmp");
            await using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 65536, FileOptions.Asynchronous))
            {
                temporary = candidate;
                string fileName = Path.GetFileName(destination);
                int written = 0;
                while (written < payload.Length)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    int chunk = Math.Min(65536, payload.Length - written);
                    await output.WriteAsync(payload.AsMemory(written, chunk), context.CancellationToken).ConfigureAwait(false);
                    written += chunk;
                    context.Progress?.Report(new("convert.write", written, payload.Length, fileName));
                }
                if (payload.Length == 0)
                    context.Progress?.Report(new("convert.write", 0, 0, fileName));
                await output.FlushAsync(context.CancellationToken).ConfigureAwait(false);
            }

            rechecked = SafePathValidator.ValidateRootPath(destination);
            if (!rechecked.IsSuccess) return Result.Fail(rechecked.Error!);
            context.CancellationToken.ThrowIfCancellationRequested();

            if (!overwrite && File.Exists(destination))
                return Result.Fail(DiagnosticCode.CollisionDetected,
                    "Output already exists. Enable overwrite to replace it.", destination);

            try
            {
                File.Move(temporary, destination, overwrite);
            }
            catch (IOException) when (!overwrite && File.Exists(destination))
            {
                return Result.Fail(DiagnosticCode.CollisionDetected,
                    "Output already exists. Enable overwrite to replace it.", destination);
            }

            temporary = null;
            return Result.Ok();
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    context.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.IoError, ex.Message, temporary));
                }
            }
        }
    }
}
