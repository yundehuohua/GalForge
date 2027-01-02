using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;

namespace GalForge.Application;

public sealed class EngineDetector(FormatRegistry registry) : IEngineDetector
{
    private const int MaxFilesToScan = 25_000;

    public ValueTask<Result<GameInspectionReport>> InspectDirectoryAsync(string directoryPath, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        return new(Task.Run(() => InspectDirectory(directoryPath, context, quick: false), context.CancellationToken));
    }

    // Short, interruptible sample for the desktop shell. CLI and explicit inspections retain the full scan.
    public Task<Result<GameInspectionReport>> SampleAsync(string path, OperationContext context) =>
        Task.Run(() => InspectDirectory(path, context, quick: true), context.CancellationToken);

    private Result<GameInspectionReport> InspectDirectory(string directoryPath, OperationContext context, bool quick)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return Result<GameInspectionReport>.Fail(DiagnosticCode.IoError, "Directory path is empty.");
        }

        var rootCheck = SafePathValidator.ValidateRootPath(directoryPath);
        if (!rootCheck.IsSuccess)
        {
            return rootCheck.MapFailure<GameInspectionReport>();
        }

        string fullPath = rootCheck.Value;

        bool isSingleFile = File.Exists(fullPath);
        if (!isSingleFile && !Directory.Exists(fullPath))
        {
            return Result<GameInspectionReport>.Fail(
                DiagnosticCode.IoError,
                $"Path does not exist: {fullPath}",
                fullPath);
        }

        var candidateExtensions = BuildCandidateExtensions(registry);
        var diagnostics = new List<DiagnosticMessage>();
        var items = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        var spriteMetadataPaths = new List<string>();
        var matchedMediaExtCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var matchedDirExtMagicCount = new Dictionary<(string Dir, string Ext, uint Magic), int>();
        int scanned = 0, probes = 0;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        IEnumerable<string> files = isSingleFile ? [fullPath]
            : quick ? SamplePaths(fullPath, context.CancellationToken)
            : Directory.EnumerateFiles(fullPath, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            });

        Span<byte> head = stackalloc byte[4];
        foreach (string file in files)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (quick && (probes >= 24 ||
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds > 1500)) break;
            if (scanned >= MaxFilesToScan)
            {
                diagnostics.Add(DiagnosticMessage.Warn(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Stopped directory scan after {MaxFilesToScan} files.",
                    fullPath));
                break;
            }
            scanned++;

            if ((scanned & 127) == 1)
                context.Progress?.Report(new("browse.inspect", scanned, CurrentItem: Path.GetFileName(file)));

            string rel = isSingleFile ? Path.GetFileName(file) : Path.GetRelativePath(fullPath, file).Replace('\\', '/');
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is ".pimg" or ".pbd" or ".ipt" or ".sinfo" or ".stand" or ".g00" or ".hg3" or ".pna" or ".atx" or ".s25" or ".wip" or ".anm" or ".mng" or ".dzi" or ".pgd" or ".gyu" or ".rct" or ".rc8" or ".lsf" or ".lay" or ".plt" or ".abm" or ".mca" or ".tan")
            {
                spriteMetadataPaths.Add(rel);
            }

            if (!LooksInteresting(file, ext, candidateExtensions)) continue;

            bool isSingleMediaExt = SingleMediaExtensions.Contains(ext);
            if (isSingleMediaExt && matchedMediaExtCount.TryGetValue(ext, out int mediaHits) && mediaHits >= MaxMatchedSingleMediaPerExt)
            {
                continue;
            }

            string dir = isSingleMediaExt ? string.Empty : (Path.GetDirectoryName(rel) ?? string.Empty).Replace('\\', '/').ToLowerInvariant();

            try
            {
                if (SafePathValidator.IsReparsePoint(file)) continue;
                probes++;
                using var source = new FileBinarySource(file);
                (string Dir, string Ext, uint Magic)? magicKey = null;
                if (!isSingleMediaExt && !string.IsNullOrEmpty(ext) &&
                    context.Limits.MaxProbeBytes >= 4 && source.Length >= 4)
                {
                    if (source.ReadAt(0, head) == 4)
                    {
                        uint first4 = (uint)(head[0] | (head[1] << 8) | (head[2] << 16) | (head[3] << 24));
                        magicKey = (dir, ext, first4);
                        if (matchedDirExtMagicCount.TryGetValue(magicKey.Value, out int dirHits) &&
                            dirHits >= MaxMatchedGenericPerDirExtMagic)
                        {
                            continue;
                        }
                    }
                }

                var matches = registry.ProbeAll(Path.GetFileName(file), source, context.Limits);
                if (matches.Count == 0)
                {
                    // Keep identification-only evidence out of the archive/decoder registries.
                    if (ext == ".rct" && context.Limits.MaxProbeBytes >= 8 && source.Length >= 20 &&
                        source.ReadUInt64LE(0) == 0x303053549A925A98UL)
                    {
                        RecordUnsupported(items, "Majiro", "image.majiro.rct.ts00", rel,
                            "已识别 TS00 图像，暂不支持预览或转换。");
                    }
                    continue;
                }

                if (matches.Any(m => m.Probe is ISpriteMetadataReader) && !spriteMetadataPaths.Contains(rel))
                {
                    spriteMetadataPaths.Add(rel);
                }

                var best = matches[0];
                if (best.Result.Confidence >= 0.90)
                {
                    if (isSingleMediaExt)
                    {
                        matchedMediaExtCount[ext] = matchedMediaExtCount.GetValueOrDefault(ext) + 1;
                    }
                    else if (magicKey.HasValue)
                    {
                        matchedDirExtMagicCount[magicKey.Value] = matchedDirExtMagicCount.GetValueOrDefault(magicKey.Value) + 1;
                    }
                }
                string key = $"{best.Probe.EngineFamily}|{best.Probe.FormatId}";
                if (!items.TryGetValue(key, out var acc))
                {
                    acc = new Accumulator(best.Probe.EngineFamily, best.Probe.FormatId);
                    items[key] = acc;
                }

                acc.MaxConfidence = Math.Max(acc.MaxConfidence, best.Result.Confidence);
                acc.IsProtected |= best.Result.IsProtected;
                acc.Unsupported |= best.Result.IsUnsupportedVariant;
                acc.HasReader |= !best.Result.IsUnsupportedVariant;
                if (acc.Samples.Count < 5) acc.Samples.Add(rel);
                foreach (var ev in best.Result.Evidence)
                {
                    acc.Evidence.Add(ev);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!isSingleFile && !Directory.Exists(fullPath))
                    return Result<GameInspectionReport>.Fail(DiagnosticCode.IoError, ex.Message, fullPath);
                diagnostics.Add(DiagnosticMessage.Warn(DiagnosticCode.IoError, ex.Message, rel));
            }
        }

        var detected = items.Values
            .OrderByDescending(static a => a.MaxConfidence)
            .ThenBy(static a => a.EngineFamily, StringComparer.OrdinalIgnoreCase)
            .Select(static a => new EngineInspectionItem(
                a.EngineFamily,
                a.FormatId,
                a.Unsupported ? (a.HasReader ? EngineSupportStatus.PartiallySupported : EngineSupportStatus.UnsupportedVariant) :
                    a.IsProtected ? EngineSupportStatus.ProtectedResource : EngineSupportStatus.Supported,
                a.MaxConfidence,
                a.Samples.ToArray(),
                a.Evidence.Take(8).ToArray()))
            .ToArray();

        if (!quick && detected.Length == 0)
        {
            diagnostics.Add(DiagnosticMessage.Warn(
                DiagnosticCode.UnsupportedFormat,
                "No recognized Galgame archive or resource signatures were found in the selected path.",
                fullPath));
        }

        return Result<GameInspectionReport>.Ok(new GameInspectionReport(
            fullPath,
            DateTimeOffset.UtcNow,
            scanned,
            detected,
            spriteMetadataPaths,
            diagnostics));
    }

    private static IEnumerable<string> SamplePaths(string root, CancellationToken ct)
    {
        // Count directories too: a recursive EnumerateFiles can walk an entire empty tree
        // before yielding the first path at which the caller could check cancellation.
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline,
            MaxRecursionDepth = 2,
            RecurseSubdirectories = true,
            IgnoreInaccessible = true
        };
        int left = 512;
        foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos("*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (item is FileInfo) yield return item.FullName;
            if (--left == 0) yield break;
        }
    }

    private static void RecordUnsupported(Dictionary<string, Accumulator> items, string family, string format,
        string path, string evidence)
    {
        string key = $"{family}|{format}";
        if (!items.TryGetValue(key, out var item))
        {
            item = new Accumulator(family, format) { Unsupported = true, MaxConfidence = 0.85 };
            item.Evidence.Add(evidence);
            items.Add(key, item);
        }
        if (item.Samples.Count < 5) item.Samples.Add(path);
    }

    private static HashSet<string> BuildCandidateExtensions(FormatRegistry registry)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".bgi", ".bg", ".cbg", ".sinfo", ".json", ".ctex", ".stex", ".rct"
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

    private const int MaxMatchedSingleMediaPerExt = 5;
    private const int MaxMatchedGenericPerDirExtMagic = 16;

    private static readonly HashSet<string> SingleMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".g00", ".tlg", ".hg3", ".wip", ".pna", ".elg", ".crx", ".agf",
        ".pgd", ".gyu", ".rct", ".rc8", ".owp", ".nwa", ".ovk", ".hzc", ".g01", ".mio",
        ".pb3", ".pgx", ".qnt", ".eri", ".wcg", ".psd", ".tga", ".dds", ".mgf", ".s25",
        ".ggp", ".gg", ".gg0", ".gg1", ".gg2", ".gg3", ".ggd", ".drg", ".dgd",
        ".s5i", ".rip", ".sia", ".rha"
    };

    private static readonly HashSet<string> ExtraContainerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".arc", ".pac", ".dat", ".pak", ".bin", ".pck", ".xp3", ".ypf", ".pack",
        ".paz", ".war", ".cpz", ".afa", ".chs", ".yks", ".cpk", ".grp", ".mrg",
        ".xfl", ".iar", ".gar", ".mif", ".pd", ".rio",
        ".npa", ".npk", ".alf", ".aai", ".g2", ".004", ".gaf", ".lib", ".cpn",
        ".rgssad", ".rgss2a", ".rgss3a", ".idx"
    };

    private static bool IsVolumeOrNumberedExtension(string ext)
    {
        if (ext.Length == 4 && ext[0] == '.' &&
            char.IsAsciiDigit(ext[1]) && char.IsAsciiDigit(ext[2]) && char.IsAsciiDigit(ext[3]))
        {
            return true;
        }

        if (ext.Length == 5 && ext.StartsWith(".paz", StringComparison.OrdinalIgnoreCase) &&
            char.IsAsciiLetterOrDigit(ext[4]))
        {
            return true;
        }

        if (ext.Length == 4 && ext.StartsWith(".ac", StringComparison.OrdinalIgnoreCase) &&
            char.IsAsciiDigit(ext[3]))
        {
            return true;
        }

        return false;
    }

    private static bool LooksInteresting(string filePath, string ext, HashSet<string> candidateExtensions)
    {
        if (filePath.EndsWith(".atlas.txt", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(ext) &&
            (candidateExtensions.Contains(ext) || ExtraContainerExtensions.Contains(ext) || IsVolumeOrNumberedExtension(ext)))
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
        public bool Unsupported { get; set; }
        public bool HasReader { get; set; }
        public List<string> Samples { get; } = new();
        public HashSet<string> Evidence { get; } = new(StringComparer.Ordinal);
    }
}
