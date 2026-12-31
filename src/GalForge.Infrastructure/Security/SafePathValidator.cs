using GalForge.Core.Operations;

namespace GalForge.Infrastructure.Security;

public static class SafePathValidator
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly char[] InvalidSegmentChars = ['<', '>', ':', '"', '|', '?', '*'];

    public static class PathIdentity
    {
        private static bool CaseInsensitive => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

        public static StringComparer Comparer => CaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        public static StringComparison Comparison => CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public static bool AreSamePath(string? a, string? b) => AreSamePath(a, b, Comparer);

        public static bool AreSamePath(string? a, string? b, bool caseInsensitive) =>
            AreSamePath(a, b, caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private static bool AreSamePath(string? a, string? b, StringComparer comparer)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return comparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)));
        }
    }

    public static bool IsReservedDeviceName(ReadOnlySpan<char> segment)
    {
        int dot = segment.IndexOf('.');
        var stem = dot < 0 ? segment : segment[..dot];
        return ReservedDeviceNames.GetAlternateLookup<ReadOnlySpan<char>>().Contains(stem);
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    public static Result<string> NormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return Result<string>.Fail(DiagnosticCode.PathValidationFailed, "Relative path is empty.");
        }

        if (relativePath.Contains('\0'))
        {
            return Result<string>.Fail(DiagnosticCode.PathValidationFailed, "Path contains null byte.", relativePath);
        }

        // Reject drive prefixes, UNC paths, device paths, rooted paths, and alternate data streams.
        if (Path.IsPathRooted(relativePath) ||
            relativePath.StartsWith('/') ||
            relativePath.StartsWith('\\') ||
            relativePath.Contains(':'))
        {
            return Result<string>.Fail(
                DiagnosticCode.PathValidationFailed,
                "Path must be relative and must not contain drive letters, UNC prefixes, or alternate data streams.",
                relativePath);
        }

        string unified = relativePath.Replace('\\', '/');
        string[] rawSegments = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            return Result<string>.Fail(DiagnosticCode.PathValidationFailed, "Path has no valid segments.", relativePath);
        }

        var normalized = new List<string>(rawSegments.Length);
        foreach (string seg in rawSegments)
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                return Result<string>.Fail(
                    DiagnosticCode.PathValidationFailed,
                    "Path traversal segment '..' is not allowed.",
                    relativePath);
            }

            if (seg.EndsWith('.') || seg.EndsWith(' '))
            {
                return Result<string>.Fail(
                    DiagnosticCode.PathValidationFailed,
                    $"Path segment '{seg}' ends with a trailing dot or space, which is unsafe on Windows.",
                    relativePath);
            }

            if (seg.Any(c => c < 0x20 || InvalidSegmentChars.Contains(c)))
            {
                return Result<string>.Fail(
                    DiagnosticCode.PathValidationFailed,
                    $"Path segment '{seg}' contains invalid Windows characters.",
                    relativePath);
            }

            if (IsReservedDeviceName(seg))
            {
                return Result<string>.Fail(
                    DiagnosticCode.PathValidationFailed,
                    $"Path segment '{seg}' uses a reserved Windows device name.",
                    relativePath);
            }

            normalized.Add(seg);
        }

        if (normalized.Count == 0)
        {
            return Result<string>.Fail(DiagnosticCode.PathValidationFailed, "Path resolves to empty after normalization.", relativePath);
        }

        return Result<string>.Ok(string.Join('/', normalized));
    }

    public static Result<string> ValidateRootPath(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || rootDirectory.Contains('\0'))
        {
            return Result<string>.Fail(DiagnosticCode.PathValidationFailed, "Root directory is empty or invalid.");
        }

        if (rootDirectory.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            rootDirectory.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return Result<string>.Fail(DiagnosticCode.PathValidationFailed, "Device namespace root paths are not supported.");
        }

        string fullRootRaw;
        try
        {
            fullRootRaw = Path.GetFullPath(rootDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Result<string>.Fail(DiagnosticCode.PathValidationFailed, $"Root directory is invalid: {ex.Message}");
        }

        var rootReparseCheck = CheckRootNoReparsePoint(fullRootRaw);
        if (!rootReparseCheck.IsSuccess)
        {
            return rootReparseCheck.MapFailure<string>();
        }

        return Result<string>.Ok(fullRootRaw);
    }

    public static Result<string> ResolveSafeFullPath(string rootDirectory, string relativePath)
    {
        var rootRes = ValidateRootPath(rootDirectory);
        if (!rootRes.IsSuccess)
        {
            return rootRes;
        }

        string fullRootRaw = rootRes.Value;

        var relResult = NormalizeRelativePath(relativePath);
        if (!relResult.IsSuccess)
        {
            return relResult;
        }

        string fullRootWithSep = EnsureTrailingSeparator(fullRootRaw);
        string combined = Path.GetFullPath(Path.Combine(fullRootWithSep, relResult.Value.Replace('/', Path.DirectorySeparatorChar)));

        if (!combined.StartsWith(fullRootWithSep, PathIdentity.Comparison))
        {
            return Result<string>.Fail(
                DiagnosticCode.PathValidationFailed,
                "Resolved destination path escapes the authorized root directory.",
                relativePath);
        }

        var reparseCheck = CheckNoEscapingReparsePoint(fullRootWithSep, combined);
        if (!reparseCheck.IsSuccess)
        {
            return reparseCheck.MapFailure<string>();
        }

        return Result<string>.Ok(combined);
    }

    public static IReadOnlyList<string> DetectCaseInsensitiveCollisions(IEnumerable<string> relativePaths)
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var collisions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in relativePaths)
        {
            var norm = NormalizeRelativePath(raw);
            string key = norm.IsSuccess ? norm.Value : raw;
            if (!seen.TryAdd(key, raw))
            {
                collisions.Add(key);
            }
        }

        return collisions.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool IsMacOsSystemSymlink(string path)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        string? expectedName = path switch
        {
            "/var" => "var",
            "/tmp" => "tmp",
            "/etc" => "etc",
            _ => null
        };
        if (expectedName is null) return false;
        try
        {
            string? target = new DirectoryInfo(path).LinkTarget;
            return target is not null &&
                   (string.Equals(target, $"private/{expectedName}", StringComparison.Ordinal) ||
                    string.Equals(target, $"/private/{expectedName}", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static Result CheckRootNoReparsePoint(string fullRoot)
    {
        string? root = Path.GetPathRoot(fullRoot);
        if (string.IsNullOrEmpty(root))
        {
            return Result.Fail(DiagnosticCode.PathValidationFailed, "Root directory has no valid filesystem root.");
        }

        string rest = fullRoot.Length > root.Length ? fullRoot[root.Length..] : string.Empty;
        string current = root;
        foreach (string part in rest.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!Directory.Exists(current) && !File.Exists(current)) break;
            if (IsReparsePoint(current) && !IsMacOsSystemSymlink(current))
            {
                return Result.Fail(
                    DiagnosticCode.PathValidationFailed,
                    $"Root path crosses a reparse point or symlink: {current}",
                    fullRoot);
            }
        }

        return Result.Ok();
    }

    private static Result CheckNoEscapingReparsePoint(string fullRootWithSep, string combinedFullPath)
    {
        string current = fullRootWithSep;
        string relative = combinedFullPath[fullRootWithSep.Length..];
        if (string.IsNullOrEmpty(relative)) return Result.Ok();

        string[] parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current))
            {
                return Result.Ok();
            }

            if (IsReparsePoint(current))
            {
                return Result.Fail(
                    DiagnosticCode.PathValidationFailed,
                    $"Destination path crosses a reparse point or symlink: {current}",
                    combinedFullPath);
            }
        }

        return Result.Ok();
    }

    private static string EnsureTrailingSeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }
}
