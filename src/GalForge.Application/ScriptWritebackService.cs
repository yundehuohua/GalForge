using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Extraction;
using GalForge.Infrastructure.Security;
using BatchResult = GalForge.Core.Operations.Result<GalForge.Core.Media.ScriptBatchResult>;

namespace GalForge.Application;

public sealed class ScriptWritebackService
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly AtomicFileExtractionService _writer;

    public ScriptWritebackService(IReadOnlyList<ITextEncoder> encoders)
        : this(encoders, new AtomicFileExtractionService()) { }

    public ScriptWritebackService(IReadOnlyList<ITextEncoder> encoders, AtomicFileExtractionService writer)
    {
        Encoders = encoders;
        _writer = writer;
    }

    public IReadOnlyList<ITextEncoder> Encoders { get; }

    public ITextEncoder? FindEncoder(string formatIdOrExtension)
    {
        var result = Resolve(formatIdOrExtension);
        return result.IsSuccess ? result.Value : null;
    }

    private Result<ITextEncoder> Resolve(string key)
    {
        string name = key.Trim();
        var encoder = Encoders.FirstOrDefault(e => string.Equals(name, e.FormatId, StringComparison.OrdinalIgnoreCase));
        if (encoder is not null) return Result<ITextEncoder>.Ok(encoder);
        string extension = "." + name.TrimStart('.');
        var matches = Encoders.Where(e => e.SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)).ToArray();
        return matches.Length switch
        {
            1 => Result<ITextEncoder>.Ok(matches[0]),
            0 => Result<ITextEncoder>.Fail(DiagnosticCode.UnsupportedFormat, $"Unknown script format '{key}'."),
            _ => Result<ITextEncoder>.Fail(DiagnosticCode.AmbiguousMatch,
                $"Specify a format ID for '{key}': {string.Join(", ", matches.Select(e => e.FormatId))}.")
        };
    }

    private static bool NeedsTemplate(ITextEncoder encoder, ScriptEncodeOptions options) =>
        encoder.RequiresOriginalTemplate || encoder.FormatId == "text.bgi" &&
        string.Equals(options.Variant, "v1", StringComparison.OrdinalIgnoreCase);

    public Task<Result<ScriptEncodeSummary>> EncodeFileAsync(string inputPath, string outputPath,
        string formatIdOrExtension, string? originalTemplatePath, ScriptEncodeOptions options,
        bool overwrite, OperationContext context) =>
        EncodeFileAsync(inputPath, outputPath, formatIdOrExtension, originalTemplatePath, options,
            overwrite, context, context.Limits.MaxExtractionBytes);

    private async Task<Result<ScriptEncodeSummary>> EncodeFileAsync(string inputPath, string outputPath,
        string formatIdOrExtension, string? originalTemplatePath, ScriptEncodeOptions options,
        bool overwrite, OperationContext context, long outputRemaining)
    {
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        var resolved = Resolve(formatIdOrExtension);
        if (!resolved.IsSuccess) return resolved.MapFailure<ScriptEncodeSummary>();
        var encoder = resolved.Value;
        var source = SafePathValidator.ValidateRootPath(inputPath);
        if (!source.IsSuccess) return source.MapFailure<ScriptEncodeSummary>();
        if (!File.Exists(source.Value))
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.PathValidationFailed, "Script text file not found.", inputPath);

        var output = SafePathValidator.ValidateRootPath(outputPath);
        if (!output.IsSuccess) return output.MapFailure<ScriptEncodeSummary>();
        string? directory = Path.GetDirectoryName(output.Value);
        if (directory is null || Path.EndsInDirectorySeparator(outputPath) || Directory.Exists(output.Value))
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.PathValidationFailed, "Choose a separate output file.", outputPath);
        string fileName = Path.GetFileName(output.Value);
        var destination = SafePathValidator.ResolveSafeFullPath(directory, fileName);
        if (!destination.IsSuccess) return destination.MapFailure<ScriptEncodeSummary>();

        if (originalTemplatePath is not null)
        {
            var check = SafePathValidator.ValidateRootPath(originalTemplatePath);
            if (!check.IsSuccess) return check.MapFailure<ScriptEncodeSummary>();
            originalTemplatePath = check.Value;
        }
        if (SafePathValidator.PathIdentity.AreSamePath(destination.Value, source.Value) ||
            SafePathValidator.PathIdentity.AreSamePath(destination.Value, originalTemplatePath))
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.PathValidationFailed,
                "Output would overwrite the input text or original template.", destination.Value);
        if (!overwrite && File.Exists(destination.Value))
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.CollisionDetected, "Output already exists.", outputPath);
        if (originalTemplatePath is null ? NeedsTemplate(encoder, options) : !File.Exists(originalTemplatePath))
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.MissingCompanion, "Original template not found.", originalTemplatePath);

        try
        {
            context.Progress?.Report(new("script.read", 0, 1, Path.GetFileName(source.Value)));
            long memory = context.Limits.MaxMemoryCacheBytes;
            long fileLimit = Math.Min(Array.MaxLength, context.Limits.MaxExtractionBytes);
            var input = await ReadBoundedAsync(source.Value, Math.Min(memory, fileLimit), token).ConfigureAwait(false);
            if (!input.IsSuccess) return input.MapFailure<ScriptEncodeSummary>();
            int skip = input.Value.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            memory -= input.Value.LongLength + 2L * Utf8.GetCharCount(input.Value.AsSpan(skip));
            if (memory < 0)
                return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.ResourceLimitExceeded,
                    "Decoded script exceeds the working memory limit.", source.Value);
            string text = Utf8.GetString(input.Value.AsSpan(skip));
            ReadOnlyMemory<byte>? template = null;
            if (originalTemplatePath is not null)
            {
                var original = await ReadBoundedAsync(originalTemplatePath, Math.Min(memory, fileLimit), token).ConfigureAwait(false);
                if (!original.IsSuccess) return original.MapFailure<ScriptEncodeSummary>();
                template = original.Value;
                memory -= original.Value.LongLength;
            }

            context.Progress?.Report(new("script.encode", 0, 1, encoder.FormatId));
            var encodingContext = new OperationContext
            {
                Limits = context.Limits with { MaxMemoryCacheBytes = memory },
                CancellationToken = token, Progress = context.Progress, Diagnostics = context.Diagnostics,
                CompanionResolver = context.CompanionResolver, Keys = context.Keys, TempDirectory = context.TempDirectory
            };
            var encoded = await encoder.EncodeAsync(text, template, options, encodingContext).ConfigureAwait(false);
            if (!encoded.IsSuccess) return Result<ScriptEncodeSummary>.Fail(encoded.Error! with { Source = source.Value });
            if (encoded.Value.LongLength > outputRemaining)
                return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.ResourceLimitExceeded,
                    "Script output exceeds the remaining extraction limit.", destination.Value);
            if (encoded.Value.LongLength > memory)
                return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.ResourceLimitExceeded,
                    "Script output exceeds the working memory limit.", destination.Value);
            int count = CountEntries(text, encoder);
            using var stream = new PayloadStream(encoded.Value, fileName, context.Progress);
            var write = await _writer.WriteStreamAtomicAsync(directory, fileName, stream, context, overwrite).ConfigureAwait(false);
            if (!write.IsSuccess)
            {
                if (!overwrite && File.Exists(destination.Value))
                    return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.CollisionDetected, "Output already exists.", outputPath);
                return write.MapFailure<ScriptEncodeSummary>();
            }
            return Result<ScriptEncodeSummary>.Ok(new(encoder.FormatId, write.Value, count, encoded.Value.LongLength));
        }
        catch (DecoderFallbackException)
        {
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.MalformedData, "Expected UTF-8 script text.", inputPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.IoError, ex.Message, inputPath);
        }
    }

    private static async Task<Result<byte[]>> ReadBoundedAsync(string path, long limit, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = stream.Length;
        if (length > limit)
            return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, "Script input exceeds the remaining size limit.", path);
        byte[] bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (stream.Length != length)
            return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, "Script input changed size during the read.", path);
        return Result<byte[]>.Ok(bytes);
    }

    private sealed class PayloadStream(byte[] bytes, string name, IProgress<OperationProgress>? progress)
        : MemoryStream(bytes, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count > 0) progress?.Report(new("script.write", Position, Length, name));
            return count;
        }
    }

    private static int CountEntries(string text, ITextEncoder encoder)
    {
        bool bgi = encoder.FormatId == "text.bgi";
        if (bgi && text.AsSpan().TrimStart().StartsWith("{"))
        {
            try
            {
                using var json = JsonDocument.Parse(text);
                return json.RootElement.EnumerateObject().Sum(b =>
                    b.Value.ValueKind == JsonValueKind.Object ? b.Value.EnumerateObject().Count() : 0);
            }
            catch (JsonException)
            {
                return 0;
            }
        }
        bool bytecode = bgi && text.AsSpan().TrimStart().StartsWith("; BGI/");
        int count = 0;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (bytecode ? line.TrimStart().StartsWith("push_string(") : !line.IsWhiteSpace() && line[0] != '#')
                count++;
        }
        return count;
    }

    public async Task<Result<IReadOnlyList<ScriptEncodeSummary>>> EncodeDirectoryAsync(string inputDir, string outputDir,
        string formatIdOrExtension, string? originalTemplateDir, ScriptEncodeOptions options,
        bool overwrite, OperationContext context)
    {
        var result = await EncodeDirectoryDetailedAsync(inputDir, outputDir, formatIdOrExtension, originalTemplateDir,
            options, overwrite, context).ConfigureAwait(false);
        if (!result.IsSuccess) return result.MapFailure<IReadOnlyList<ScriptEncodeSummary>>();
        return result.Value.Failed.Count == 0
            ? Result<IReadOnlyList<ScriptEncodeSummary>>.Ok(result.Value.Succeeded)
            : Result<IReadOnlyList<ScriptEncodeSummary>>.Fail(result.Value.Failed[0].Error);
    }

    public async Task<BatchResult> EncodeDirectoryDetailedAsync(string inputDir, string outputDir,
        string formatIdOrExtension, string? originalTemplateDir, ScriptEncodeOptions options,
        bool overwrite, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var resolved = Resolve(formatIdOrExtension);
        if (!resolved.IsSuccess) return resolved.MapFailure<ScriptBatchResult>();
        var encoder = resolved.Value;
        var source = SafePathValidator.ValidateRootPath(inputDir);
        if (!source.IsSuccess) return BatchResult.Fail(source.Error!);
        var output = SafePathValidator.ValidateRootPath(outputDir);
        if (!output.IsSuccess) return BatchResult.Fail(output.Error!);
        string root = Path.TrimEndingDirectorySeparator(source.Value);
        string target = Path.TrimEndingDirectorySeparator(output.Value);
        if (!Directory.Exists(root) || File.Exists(target) || SafePathValidator.PathIdentity.AreSamePath(root, target))
            return BatchResult.Fail(DiagnosticCode.PathValidationFailed, "Choose separate input and output directories.");
        if (originalTemplateDir is not null)
        {
            var check = SafePathValidator.ValidateRootPath(originalTemplateDir);
            if (!check.IsSuccess) return BatchResult.Fail(check.Error!);
            originalTemplateDir = check.Value;
        }
        if (originalTemplateDir is null ? NeedsTemplate(encoder, options) : !Directory.Exists(originalTemplateDir))
            return BatchResult.Fail(DiagnosticCode.MissingCompanion, "Original template directory not found.", originalTemplateDir);

        try
        {
            context.Progress?.Report(new("script.scan", 0));
            var files = new FileSystemEnumerable<string>(root, static (ref FileSystemEntry entry) => entry.ToFullPath(),
                new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory &&
                    (entry.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                     encoder.FormatId == "text.bgi" && entry.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)),
                ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    return !SafePathValidator.PathIdentity.AreSamePath(target, entry.ToFullPath());
                }
            };
            var plan = new List<(string Relative, string Input, string Output, string? Template)>();
            var protectedPaths = new HashSet<string>(SafePathValidator.PathIdentity.Comparer);
            foreach (string input in files)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (plan.Count >= context.Limits.MaxEntryCount)
                    return BatchResult.Fail(DiagnosticCode.ResourceLimitExceeded, "Too many input scripts.", root);
                var relative = SafePathValidator.NormalizeRelativePath(Path.GetRelativePath(root, input));
                if (!relative.IsSuccess) return BatchResult.Fail(relative.Error!);
                string stem = Path.ChangeExtension(relative.Value, null);
                string originalExt = Path.GetExtension(stem);
                bool hasExtension = encoder.SupportedExtensions.Contains(originalExt, StringComparer.OrdinalIgnoreCase);
                string name = hasExtension ? stem : stem + OutputExtension(encoder, options, input);
                string? template = null;
                if (originalTemplateDir is not null)
                {
                    bool exactFirst = encoder.FormatId == "text.bgi" && !hasExtension;
                    IEnumerable<string> names = hasExtension ? [stem] : encoder.SupportedExtensions.Select(ext => stem + ext);
                    if (exactFirst) names = names.Prepend(stem);
                    foreach (string candidate in names)
                    {
                        var check = SafePathValidator.ResolveSafeFullPath(originalTemplateDir, candidate);
                        if (!check.IsSuccess) return BatchResult.Fail(check.Error!);
                        if (!File.Exists(check.Value)) continue;
                        if (template is not null)
                            return BatchResult.Fail(DiagnosticCode.AmbiguousMatch, "Multiple original templates match.", relative.Value);
                        template = check.Value;
                        name = candidate;
                        if (candidate == stem) break;
                    }
                    if (template is null)
                        return BatchResult.Fail(DiagnosticCode.MissingCompanion, "No matching original template.", relative.Value);
                }
                var dest = SafePathValidator.ResolveSafeFullPath(target, name);
                if (!dest.IsSuccess) return BatchResult.Fail(dest.Error!);
                protectedPaths.Add(input);
                if (template is not null) protectedPaths.Add(template);
                plan.Add((relative.Value, input, dest.Value, template));
                context.Progress?.Report(new("script.scan", plan.Count, CurrentItem: relative.Value));
            }
            if (plan.Count == 0) return BatchResult.Fail(DiagnosticCode.MalformedData, "No script text files found.", root);
            var seen = new HashSet<string>(SafePathValidator.PathIdentity.Comparer);
            foreach (var item in plan)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (protectedPaths.Contains(item.Output))
                    return BatchResult.Fail(DiagnosticCode.PathValidationFailed,
                        "Batch output would overwrite an input text or original template.", item.Output);
                if (!seen.Add(item.Output) || !overwrite && File.Exists(item.Output) || Directory.Exists(item.Output))
                    return BatchResult.Fail(DiagnosticCode.CollisionDetected, "Duplicate or existing output path.", item.Output);
            }
            plan.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Relative, b.Relative));
            var succeeded = new List<ScriptEncodeSummary>(plan.Count);
            var failed = new List<ScriptBatchFailure>();
            var skipped = new List<string>();
            var fileContext = context.WithProgress(null);
            long outputRemaining = context.Limits.MaxExtractionBytes;
            for (int i = 0; i < plan.Count; i++)
            {
                var item = plan[i];
                context.Progress?.Report(new("script.batch", i, plan.Count, item.Relative));
                var result = await EncodeFileAsync(item.Input, item.Output, encoder.FormatId, item.Template,
                    options, overwrite, fileContext, outputRemaining).ConfigureAwait(false);
                context.CancellationToken.ThrowIfCancellationRequested();
                if (result.IsSuccess)
                {
                    outputRemaining -= result.Value.OutputBytes;
                    succeeded.Add(result.Value);
                    continue;
                }

                var error = result.Error!;
                failed.Add(new(item.Relative, item.Input, error));
                if (error.Code == DiagnosticCode.ResourceLimitExceeded &&
                    (outputRemaining <= 0 || error.Message.Contains("extraction limit", StringComparison.OrdinalIgnoreCase) ||
                     error.Message.Contains("extraction size limit", StringComparison.OrdinalIgnoreCase) ||
                     error.Message.Contains("output limit", StringComparison.OrdinalIgnoreCase)))
                {
                    for (int j = i + 1; j < plan.Count; j++) skipped.Add(plan[j].Relative);
                    break;
                }
            }
            context.Progress?.Report(new("script.batch", plan.Count, plan.Count));
            return BatchResult.Ok(new ScriptBatchResult(succeeded, failed, skipped));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return BatchResult.Fail(DiagnosticCode.IoError, ex.Message, inputDir);
        }
    }

    private static string OutputExtension(ITextEncoder encoder, ScriptEncodeOptions options, string input) =>
        encoder.FormatId == "text.bgi" ? options.Variant?.ToLowerInvariant() switch
        {
            "bitmap-db" => ".gdb",
            "scenario-db" => ".sdb",
            "bsi" => ".bsi",
            _ when input.EndsWith(".json", StringComparison.OrdinalIgnoreCase) => ".bsi",
            _ => encoder.DefaultExtension
        } : encoder.DefaultExtension;
}
