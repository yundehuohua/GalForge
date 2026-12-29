using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Security;

namespace GalForge.Application;

public sealed class ArchiveRepackService(FormatRegistry registry)
{
    public async Task<Result<ArchiveRepackSummary>> RepackAsync(
        string inputDirectory, string outputPath, string? formatId = null,
        ArchiveWriteOptions? options = null, bool overwrite = false, OperationContext? context = null)
    {
        context ??= OperationContext.Default;
        context.CancellationToken.ThrowIfCancellationRequested();
        var root = SafePathValidator.ValidateRootPath(inputDirectory);
        if (!root.IsSuccess) return root.MapFailure<ArchiveRepackSummary>();
        if (!Directory.Exists(root.Value))
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.PathValidationFailed, "Source directory does not exist.", inputDirectory);

        var target = SafePathValidator.ValidateRootPath(outputPath);
        if (!target.IsSuccess) return target.MapFailure<ArchiveRepackSummary>();
        string? directory = Path.GetDirectoryName(target.Value);
        if (directory is null || Directory.Exists(target.Value) || Path.EndsInDirectorySeparator(outputPath))
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.PathValidationFailed, "Expected an output file path.", outputPath);
        var safe = SafePathValidator.ResolveSafeFullPath(directory, Path.GetFileName(target.Value));
        if (!safe.IsSuccess) return safe.MapFailure<ArchiveRepackSummary>();
        string destination = safe.Value;
        if (!overwrite && File.Exists(destination))
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.CollisionDetected,
                "Output already exists. Enable overwrite to replace it.", destination);

        string key = formatId ?? Path.GetExtension(destination);
        var writer = registry.FindArchiveWriter(key);
        if (writer is null)
        {
            var choices = registry.WritersForExtension(key).Select(w => w.FormatId).ToArray();
            return choices.Length > 1
                ? Result<ArchiveRepackSummary>.Fail(DiagnosticCode.AmbiguousMatch,
                    $"Specify a format for '{key}': {string.Join(", ", choices)}.")
                : Result<ArchiveRepackSummary>.Fail(DiagnosticCode.UnsupportedFormat, $"Unknown archive format '{key}'.");
        }

        string? temporary = null;
        try
        {
            var scan = CollectEntries(root.Value, destination, context);
            if (!scan.IsSuccess) return scan.MapFailure<ArchiveRepackSummary>();
            context.CancellationToken.ThrowIfCancellationRequested();
            // A long scan may have outlived the original destination directory.
            var rechecked = SafePathValidator.ValidateRootPath(destination);
            if (!rechecked.IsSuccess) return rechecked.MapFailure<ArchiveRepackSummary>();
            Directory.CreateDirectory(directory);
            string candidate = Path.Combine(directory, $".galforge-{Guid.NewGuid():N}.tmp");
            options ??= new();
            var extra = options.ExtraOptions is { } existing ? new Dictionary<string, string>(existing) : [];
            extra["OutputPath"] = destination;
            ArchiveRepackSummary summary;
            await using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 65536, FileOptions.Asynchronous))
            {
                temporary = candidate;
                var written = await writer.WriteAsync(scan.Value, output, options with { ExtraOptions = extra }, context)
                    .ConfigureAwait(false);
                if (!written.IsSuccess) return written;
                await output.FlushAsync(context.CancellationToken).ConfigureAwait(false);
                summary = written.Value with { OutputPath = destination, OutputBytes = output.Length };
            }

            rechecked = SafePathValidator.ValidateRootPath(destination);
            if (!rechecked.IsSuccess) return rechecked.MapFailure<ArchiveRepackSummary>();
            context.CancellationToken.ThrowIfCancellationRequested();
            // Keep the no-overwrite guarantee if another process created the target during packing.
            File.Move(temporary, destination, overwrite);
            temporary = null;
            return Result<ArchiveRepackSummary>.Ok(summary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException)
        {
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.IoError, ex.Message, outputPath);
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

    private static Result<List<ArchiveWriteEntry>> CollectEntries(string root, string destination, OperationContext context)
    {
        var entries = new List<ArchiveWriteEntry>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        context.Progress?.Report(new("pack.scan", 0));
        foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos("*", enumeration))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (item is not FileInfo file) continue;
            if (file.FullName.Equals(destination, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                continue;

            if (entries.Count >= context.Limits.MaxEntryCount || file.Length > context.Limits.MaxExtractionBytes - total)
                return Result<List<ArchiveWriteEntry>>.Fail(DiagnosticCode.ResourceLimitExceeded,
                    "Input exceeds the configured file count or byte limit.", file.FullName);
            var path = SafePathValidator.NormalizeRelativePath(Path.GetRelativePath(root, file.FullName));
            if (!path.IsSuccess) return path.MapFailure<List<ArchiveWriteEntry>>();
            if (!paths.Add(path.Value))
                return Result<List<ArchiveWriteEntry>>.Fail(DiagnosticCode.CollisionDetected,
                    $"Duplicate archive path '{path.Value}'.", file.FullName);
            total += file.Length;
            entries.Add(new(path.Value, file.FullName, file.Length));
            context.Progress?.Report(new("pack.scan", entries.Count, CurrentItem: path.Value));
        }
        context.CancellationToken.ThrowIfCancellationRequested();
        if (entries.Count == 0)
            return Result<List<ArchiveWriteEntry>>.Fail(DiagnosticCode.MalformedData, "No files to pack.", root);
        entries.Sort(static (x, y) => StringComparer.OrdinalIgnoreCase.Compare(x.RelativePath, y.RelativePath));
        return Result<List<ArchiveWriteEntry>>.Ok(entries);
    }
}
