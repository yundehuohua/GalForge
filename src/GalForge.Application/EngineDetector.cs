using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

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
        bool isSingleFile = File.Exists(fullPath);
        if (!isSingleFile && !Directory.Exists(fullPath))
        {
            return ValueTask.FromResult(Result<GameInspectionReport>.Fail(
                DiagnosticCode.IoError,
                $"Path does not exist: {fullPath}",
                fullPath));
        }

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

            string rel = isSingleFile ? Path.GetFileName(file) : Path.GetRelativePath(fullPath, file).Replace('\\', '/');
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is ".pimg" or ".pbd" or ".ipt" or ".ast" or ".sinfo" or ".g00" or ".hg3" or ".pna")
            {
                spriteMetadataPaths.Add(rel);
            }

            // Avoid opening every random tiny asset when scanning huge folders.
            if (!LooksInteresting(file, ext)) continue;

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

    private static bool LooksInteresting(string filePath, string ext)
    {
        if (ext is ".xp3" or ".tlg" or ".pimg" or ".pbd" or ".g00" or ".pck" or ".ovk" or
            ".pfs" or ".ipt" or ".ast" or ".arc" or ".wip" or ".msk" or ".pna" or
            ".int" or ".hg3" or ".psb" or ".mdf" or ".assets" or ".bundle" or ".unity3d" or
            ".asar" or ".rpa" or ".rpgmvp" or ".rpgmvo" or ".rpgmvm" or ".png_" or ".ogg_" or ".m4a_" or
            ".ctex" or ".stex")
        {
            return true;
        }

        string name = Path.GetFileName(filePath);
        return name.Equals("globalgamemanagers", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("resources.assets", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("data.unity3d", StringComparison.OrdinalIgnoreCase);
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
