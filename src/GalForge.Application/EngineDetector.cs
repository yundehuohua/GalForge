using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;

namespace GalForge.Application;

public sealed class EngineDetector(FormatRegistry registry) : IEngineDetector
{
    private const int MaxFilesToScan = 25_000;

    public ValueTask<Result<GameInspectionReport>> InspectDirectoryAsync(string directoryPath, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return ValueTask.FromResult(Result<GameInspectionReport>.Fail(DiagnosticCode.IoError, "Directory path is empty."));
        }

        string fullPath = Path.GetFullPath(directoryPath);
        if (SafePathValidator.IsReparsePoint(fullPath))
        {
            return ValueTask.FromResult(Result<GameInspectionReport>.Fail(
                DiagnosticCode.PathValidationFailed,
                $"Selected path is a reparse point or symlink: {fullPath}",
                fullPath));
        }

        bool isSingleFile = File.Exists(fullPath);
        if (!isSingleFile && !Directory.Exists(fullPath))
        {
            return ValueTask.FromResult(Result<GameInspectionReport>.Fail(
                DiagnosticCode.IoError,
                $"Path does not exist: {fullPath}",
                fullPath));
        }

        var candidateExtensions = BuildCandidateExtensions(registry);
        var diagnostics = new List<DiagnosticMessage>();
        var items = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        var spriteMetadataPaths = new List<string>();
        int scanned = 0;

        IEnumerable<string> files = isSingleFile
            ? [fullPath]
            : Directory.EnumerateFiles(fullPath, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            });

        foreach (string file in files)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (++scanned > MaxFilesToScan)
            {
                diagnostics.Add(DiagnosticMessage.Warn(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Stopped directory scan after {MaxFilesToScan} files.",
                    fullPath));
                break;
            }

            if (SafePathValidator.IsReparsePoint(file)) continue;

            string rel = isSingleFile ? Path.GetFileName(file) : Path.GetRelativePath(fullPath, file).Replace('\\', '/');
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is ".pimg" or ".pbd" or ".ipt" or ".ast" or ".sinfo" or ".g00" or ".hg3" or ".pna")
            {
                spriteMetadataPaths.Add(rel);
            }

            if (!LooksInteresting(file, ext, candidateExtensions)) continue;

            try
            {
                using var source = new FileBinarySource(file);
                var matches = registry.ProbeAll(Path.GetFileName(file), source, context.Limits);
                if (matches.Count == 0) continue;

                var best = matches[0];
                string key = $"{best.Probe.EngineFamily}|{best.Probe.FormatId}";
                if (!items.TryGetValue(key, out var acc))
                {
                    acc = new Accumulator(best.Probe.EngineFamily, best.Probe.FormatId);
                    items[key] = acc;
                }

                acc.MaxConfidence = Math.Max(acc.MaxConfidence, best.Result.Confidence);
                acc.IsProtected |= best.Result.IsProtected;
                if (acc.Samples.Count < 5) acc.Samples.Add(rel);
                foreach (var ev in best.Result.Evidence)
                {
                    acc.Evidence.Add(ev);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                diagnostics.Add(DiagnosticMessage.Warn(DiagnosticCode.IoError, ex.Message, rel));
            }
        }

        var detected = items.Values
            .OrderByDescending(static a => a.MaxConfidence)
            .ThenBy(static a => a.EngineFamily, StringComparer.OrdinalIgnoreCase)
            .Select(static a => new EngineInspectionItem(
                a.EngineFamily,
                a.FormatId,
                a.IsProtected ? EngineSupportStatus.ProtectedResource : EngineSupportStatus.Supported,
                a.MaxConfidence,
                a.Samples.ToArray(),
                a.Evidence.Take(8).ToArray()))
            .ToArray();

        if (detected.Length == 0)
        {
            diagnostics.Add(DiagnosticMessage.Warn(
                DiagnosticCode.UnsupportedFormat,
                "No recognized Galgame archive or resource signatures were found in the selected path.",
                fullPath));
        }

        return ValueTask.FromResult(Result<GameInspectionReport>.Ok(new GameInspectionReport(
            fullPath,
            DateTimeOffset.UtcNow,
            scanned,
            detected,
            spriteMetadataPaths,
            diagnostics)));
    }

    private static HashSet<string> BuildCandidateExtensions(FormatRegistry registry)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".bgi", ".bg", ".cbg", ".sinfo", ".json", ".ctex", ".stex"
        };

        void AddAll<T>(IReadOnlyList<T> probes) where T : GalForge.Core.Archives.IFormatProbe
        {
            foreach (var p in probes)
                foreach (var ext in p.KnownExtensions)
                    if (!string.IsNullOrEmpty(ext)) set.Add(ext);
        }

        AddAll(registry.ArchiveFormats);
        AddAll(registry.ImageDecoders);
        AddAll(registry.AudioDecoders);
        AddAll(registry.SpriteMetadataReaders);
        return set;
    }

    private static bool LooksInteresting(string filePath, string ext, HashSet<string> candidateExtensions)
    {
        if (!string.IsNullOrEmpty(ext) && candidateExtensions.Contains(ext))
        {
            return true;
        }

        string name = Path.GetFileName(filePath);
        if (name.Equals("globalgamemanagers", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("resources.assets", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("data.unity3d", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("sharedassets", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("level", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.IsNullOrEmpty(ext);
    }

    private sealed class Accumulator(string engineFamily, string formatId)
    {
        public string EngineFamily { get; } = engineFamily;
        public string FormatId { get; } = formatId;
        public double MaxConfidence { get; set; }
        public bool IsProtected { get; set; }
        public List<string> Samples { get; } = new();
        public HashSet<string> Evidence { get; } = new(StringComparer.Ordinal);
    }
}
