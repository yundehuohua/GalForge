using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Extraction;
using GalForge.Infrastructure.Security;
using BatchResult = GalForge.Core.Operations.Result<System.Collections.Generic.IReadOnlyList<GalForge.Core.Media.ScriptEncodeSummary>>;

namespace GalForge.Application;

public sealed class ScriptWritebackService(IReadOnlyList<ITextEncoder> encoders)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly AtomicFileExtractionService _writer = new();

    public IReadOnlyList<ITextEncoder> Encoders { get; } = encoders;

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

    public async Task<Result<ScriptEncodeSummary>> EncodeFileAsync(string inputPath, string outputPath,
        string formatIdOrExtension, string? originalTemplatePath, ScriptEncodeOptions options,
        bool overwrite, OperationContext context)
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
        if (directory is null || Path.EndsInDirectorySeparator(outputPath) || Directory.Exists(output.Value) ||
            PathComparer.Equals(source.Value, output.Value))
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.PathValidationFailed, "Choose a separate output file.", outputPath);
        string fileName = Path.GetFileName(output.Value);
        var destination = SafePathValidator.ResolveSafeFullPath(directory, fileName);
        if (!destination.IsSuccess) return destination.MapFailure<ScriptEncodeSummary>();
        if (!overwrite && File.Exists(destination.Value))
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.CollisionDetected, "Output already exists.", outputPath);

        if (originalTemplatePath is not null)
        {
            var check = SafePathValidator.ValidateRootPath(originalTemplatePath);
            if (!check.IsSuccess) return check.MapFailure<ScriptEncodeSummary>();
            originalTemplatePath = check.Value;
        }
        if (originalTemplatePath is null ? NeedsTemplate(encoder, options) : !File.Exists(originalTemplatePath))
            return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.MissingCompanion, "Original template not found.", originalTemplatePath);

        try
        {
            long budget = Math.Min(Array.MaxLength, Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes));
            if (new FileInfo(source.Value).Length > budget ||
                originalTemplatePath is not null && new FileInfo(originalTemplatePath).Length > budget)
                return Result<ScriptEncodeSummary>.Fail(DiagnosticCode.ResourceLimitExceeded, "Script input exceeds the size limit.");

            context.Progress?.Report(new("script.read", 0, 1, Path.GetFileName(source.Value)));
            byte[] input = await File.ReadAllBytesAsync(source.Value, token).ConfigureAwait(false);
            string text = Utf8.GetString(input.AsSpan(input.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0));
            ReadOnlyMemory<byte>? template = null;
            if (originalTemplatePath is not null)
                template = await File.ReadAllBytesAsync(originalTemplatePath, token).ConfigureAwait(false);

            context.Progress?.Report(new("script.encode", 0, 1, encoder.FormatId));
            var encoded = await encoder.EncodeAsync(text, template, options, context).ConfigureAwait(false);
            if (!encoded.IsSuccess) return Result<ScriptEncodeSummary>.Fail(encoded.Error! with { Source = source.Value });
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
            using var json = JsonDocument.Parse(text);
            return json.RootElement.EnumerateObject().Sum(b => b.Value.EnumerateObject().Count());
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

    public async Task<BatchResult> EncodeDirectoryAsync(string inputDir, string outputDir,
        string formatIdOrExtension, string? originalTemplateDir, ScriptEncodeOptions options,
        bool overwrite, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var resolved = Resolve(formatIdOrExtension);
        if (!resolved.IsSuccess) return resolved.MapFailure<IReadOnlyList<ScriptEncodeSummary>>();
        var encoder = resolved.Value;
        var source = SafePathValidator.ValidateRootPath(inputDir);
        if (!source.IsSuccess) return BatchResult.Fail(source.Error!);
        var output = SafePathValidator.ValidateRootPath(outputDir);
        if (!output.IsSuccess) return BatchResult.Fail(output.Error!);
        string root = Path.TrimEndingDirectorySeparator(source.Value);
        string target = Path.TrimEndingDirectorySeparator(output.Value);
        if (!Directory.Exists(root) || File.Exists(target) || PathComparer.Equals(root, target))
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
                    return !PathComparer.Equals(target, entry.ToFullPath());
                }
            };
            var plan = new List<(string Relative, string Input, string Output, string? Template)>();
            var seen = new HashSet<string>(PathComparer);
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
                    IEnumerable<string> names = hasExtension ? [stem] : encoder.SupportedExtensions.Select(ext => stem + ext);
                    foreach (string candidate in names)
                    {
                        var check = SafePathValidator.ResolveSafeFullPath(originalTemplateDir, candidate);
                        if (!check.IsSuccess) return BatchResult.Fail(check.Error!);
                        if (!File.Exists(check.Value)) continue;
                        if (template is not null)
                            return BatchResult.Fail(DiagnosticCode.AmbiguousMatch, "Multiple original templates match.", relative.Value);
                        template = check.Value;
                        name = candidate;
                    }
                    if (template is null)
                        return BatchResult.Fail(DiagnosticCode.MissingCompanion, "No matching original template.", relative.Value);
                }
                var dest = SafePathValidator.ResolveSafeFullPath(target, name);
                if (!dest.IsSuccess) return BatchResult.Fail(dest.Error!);
                if (!seen.Add(dest.Value) || !overwrite && File.Exists(dest.Value) || Directory.Exists(dest.Value))
                    return BatchResult.Fail(DiagnosticCode.CollisionDetected, "Duplicate or existing output path.", dest.Value);
                plan.Add((relative.Value, input, dest.Value, template));
                context.Progress?.Report(new("script.scan", plan.Count, CurrentItem: relative.Value));
            }
            if (plan.Count == 0) return BatchResult.Fail(DiagnosticCode.MalformedData, "No script text files found.", root);
            plan.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Relative, b.Relative));
            var summaries = new List<ScriptEncodeSummary>(plan.Count);
            var fileContext = context.WithProgress(null);
            foreach (var item in plan)
            {
                context.Progress?.Report(new("script.batch", summaries.Count, plan.Count, item.Relative));
                var result = await EncodeFileAsync(item.Input, item.Output, encoder.FormatId, item.Template,
                    options, overwrite, fileContext).ConfigureAwait(false);
                if (!result.IsSuccess) return BatchResult.Fail(result.Error!);
                summaries.Add(result.Value);
            }
            context.Progress?.Report(new("script.batch", plan.Count, plan.Count));
            return BatchResult.Ok(summaries);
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
