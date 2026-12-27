using GalForge.Core.Catalog;
using GalForge.Core.Operations;

namespace GalForge.Application;

/// <summary>
/// Performs bounded, read-only key recovery when the VFS opens a supported archive without
/// an explicit key. Recovered keys are used only to retry the current open operation; they
/// are never launched with the game or persisted to the user scheme catalog.
/// </summary>
internal static class AutomaticOfflineArchiveKeyRecovery
{
    private const int MaxCandidates = 4;
    private const int MaxCandidateLength = 1024 * 1024;
    private static readonly string[] Xp3KeyNames = ["xp3_xor_key", "xp3_cxdec_scheme"];
    private static readonly string[] SiglusKeyNames = ["siglus_key"];

    public static bool ShouldAttempt(
        DiagnosticMessage? error,
        string? formatId,
        string? engineFamily,
        OperationContext context,
        string? hostPath)
    {
        if (error is null ||
            error.Code is not (DiagnosticCode.KeyRequired or DiagnosticCode.ProtectedResource))
        {
            return false;
        }

        string[] keyNames;
        if (string.Equals(formatId, "archive.xp3", StringComparison.OrdinalIgnoreCase))
            keyNames = Xp3KeyNames;
        else if (string.Equals(formatId, "archive.siglus.pck", StringComparison.OrdinalIgnoreCase))
            keyNames = SiglusKeyNames;
        else
            return false;

        if (string.IsNullOrWhiteSpace(hostPath) || !File.Exists(hostPath)) return false;
        return !HasExplicitKey(context, formatId!, engineFamily, keyNames);
    }

    public static async ValueTask<IReadOnlyList<KeyValuePair<string, string>>> TryRecoverAsync(
        string hostPath,
        string hostRoot,
        string formatId,
        string engineFamily,
        OperationContext context)
    {
        try
        {
            string archiveFullPath = Path.GetFullPath(hostPath);
            string rootFullPath = Path.GetFullPath(hostRoot);
            if (!IsSameOrChild(archiveFullPath, rootFullPath)) return [];

            string recoveryRoot = FindRecoveryRoot(archiveFullPath, rootFullPath);
            string executable = GameExecutableLocator.TryFindPrimaryExecutable(recoveryRoot) ?? string.Empty;
            string keyName = formatId.Equals("archive.xp3", StringComparison.OrdinalIgnoreCase)
                ? "xp3_xor_key"
                : "siglus_key";
            var request = new RuntimeKeyExtractionRequest(
                recoveryRoot,
                executable,
                archiveFullPath,
                formatId,
                keyName,
                engineFamily,
                Mode: RuntimeKeyExtractionMode.Offline);
            var result = await new RuntimeKeyExtractor()
                .ExtractOfflineForArchiveAsync(request, context)
                .ConfigureAwait(false);
            if (!result.IsSuccess) return [];

            var recovered = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (RuntimeKeyCandidate candidate in result.Value.Candidates)
            {
                if (!candidate.Verified ||
                    string.IsNullOrWhiteSpace(candidate.Value) ||
                    candidate.Value.Length > MaxCandidateLength)
                {
                    continue;
                }

                string? recoveredKeyName = KeyNameFor(formatId, candidate.Value);
                if (recoveredKeyName is null) continue;
                string identity = $"{recoveredKeyName}\0{candidate.Value}";
                if (!seen.Add(identity)) continue;
                recovered.Add(new KeyValuePair<string, string>(recoveredKeyName, candidate.Value));
                if (recovered.Count >= MaxCandidates) break;
            }

            return recovered;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidDataException or ArgumentException
                                       or NotSupportedException or OverflowException)
        {
            return [];
        }
    }

    public static OperationContext WithRecoveredKey(
        OperationContext context,
        KeyValuePair<string, string> recovered)
    {
        return new OperationContext
        {
            CancellationToken = context.CancellationToken,
            Progress = context.Progress,
            Limits = context.Limits,
            CompanionResolver = context.CompanionResolver,
            Diagnostics = context.Diagnostics,
            Keys = new OverlayKeyMaterialProvider(context.Keys, recovered.Key, recovered.Value),
            TempDirectory = context.TempDirectory
        };
    }

    private static bool HasExplicitKey(
        OperationContext context,
        string formatId,
        string? engineFamily,
        IReadOnlyList<string> keyNames)
    {
        foreach (string keyName in keyNames)
        {
            if (context.Keys.TryGetValue(formatId, keyName, out string? value) &&
                !string.IsNullOrWhiteSpace(value))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(engineFamily) &&
                context.Keys.TryGetValue(engineFamily, keyName, out value) &&
                !string.IsNullOrWhiteSpace(value))
            {
                return true;
            }
        }

        return false;
    }

    private static string? KeyNameFor(string formatId, string value)
    {
        if (formatId.Equals("archive.xp3", StringComparison.OrdinalIgnoreCase))
        {
            return value.TrimStart().StartsWith('{')
                ? "xp3_cxdec_scheme"
                : "xp3_xor_key";
        }

        if (formatId.Equals("archive.siglus.pck", StringComparison.OrdinalIgnoreCase))
            return "siglus_key";
        return null;
    }

    private static string FindRecoveryRoot(string archivePath, string hostRoot)
    {
        string archiveDirectory = Path.GetDirectoryName(archivePath) ?? hostRoot;
        string current = archiveDirectory;
        for (int depth = 0; depth < 3; depth++)
        {
            if (LooksLikeGameRoot(current)) return current;
            if (!IsSameOrChild(archiveDirectory, hostRoot) ||
                string.Equals(current, hostRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) || !IsSameOrChild(parent, hostRoot)) break;
            current = parent;
        }

        return archiveDirectory;
    }

    private static bool LooksLikeGameRoot(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) ||
            !Directory.Exists(directory))
        {
            return false;
        }

        if (File.Exists(Path.Combine(directory, "Gameexe.dat")) ||
            File.Exists(Path.Combine(directory, "暗号.dat")) ||
            File.Exists(Path.Combine(directory, "angou.dat")) ||
            File.Exists(Path.Combine(directory, "key.txt")))
        {
            return true;
        }

        try
        {
            return Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly)
                .Any(path => !IsHelperExecutable(Path.GetFileName(path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSameOrChild(string candidate, string root)
    {
        string relative = Path.GetRelativePath(root, candidate);
        return relative == "." ||
               (!relative.StartsWith("..", StringComparison.Ordinal) &&
                !Path.IsPathRooted(relative));
    }

    private static bool IsHelperExecutable(string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        return stem.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("vcredist", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("dxsetup", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("redist", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("crash", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class OverlayKeyMaterialProvider(
        IKeyMaterialProvider fallback,
        string keyName,
        string value) : IKeyMaterialProvider
    {
        public bool TryGetValue(string engineId, string requestedKeyName, out string? result)
        {
            if (string.Equals(requestedKeyName, keyName, StringComparison.OrdinalIgnoreCase))
            {
                result = value;
                return true;
            }

            return fallback.TryGetValue(engineId, requestedKeyName, out result);
        }
    }
}
