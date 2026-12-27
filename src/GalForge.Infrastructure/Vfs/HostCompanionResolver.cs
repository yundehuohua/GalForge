using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;

namespace GalForge.Infrastructure.Vfs;

/// <summary>
/// Resolves companion sibling files strictly within an authorized host root directory.
/// </summary>
public sealed class HostCompanionResolver : ICompanionResolver, IHostCompanionDirectory
{
    private readonly string _rootDirectory;
    private readonly string _currentRelativeDir;
    private readonly bool _strictRelative;

    public HostCompanionResolver(string rootDirectory, string currentRelativeDirectory = "")
        : this(rootDirectory, currentRelativeDirectory, strictRelative: false) { }

    public HostCompanionResolver(string rootDirectory, string currentRelativeDirectory, bool strictRelative)
    {
        _strictRelative = strictRelative;
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        if (rootDirectory.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            rootDirectory.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            _rootDirectory = rootDirectory;
        }
        else
        {
            try
            {
                _rootDirectory = Path.GetFullPath(rootDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                _rootDirectory = rootDirectory;
            }
        }
        _currentRelativeDir = currentRelativeDirectory.Replace('\\', '/').Trim('/');
    }

    public string? HostDirectory
    {
        get
        {
            try
            {
                string combined = string.IsNullOrEmpty(_currentRelativeDir)
                    ? _rootDirectory
                    : Path.Combine(_rootDirectory, _currentRelativeDir.Replace('/', Path.DirectorySeparatorChar));
                string full = Path.GetFullPath(combined);
                return Directory.Exists(full) ? full : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }
    }

    public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        var rootValidation = SafePathValidator.ValidateRootPath(_rootDirectory);
        if (!rootValidation.IsSuccess)
        {
            return ValueTask.FromResult(rootValidation.MapFailure<IBinarySource>());
        }
        if (SafePathValidator.IsReparsePoint(_rootDirectory))
        {
            return ValueTask.FromResult(Result<IBinarySource>.Fail(
                DiagnosticCode.PathValidationFailed,
                "Root directory is a reparse point or symlink.",
                _rootDirectory));
        }
        string validatedRoot = rootValidation.Value;

        if (string.IsNullOrWhiteSpace(referencePath))
        {
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "Companion path is empty."));
        }

        // Try relative to current directory first (allowing '..' only while staying inside root), then relative to root.
        Result<string> fullResult = default!;
        bool foundCandidate = false;
        if (TryCombineRelativeWithinRoot(_currentRelativeDir, referencePath, out string? combined) &&
            !string.IsNullOrEmpty(combined))
        {
            fullResult = SafePathValidator.ResolveSafeFullPath(validatedRoot, combined);
            foundCandidate = fullResult.IsSuccess && File.Exists(fullResult.Value);
        }

        if (!foundCandidate)
        {
            if (_strictRelative)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.MissingCompanion, $"Missing relative companion: {referencePath}", referencePath));
            var rootResult = SafePathValidator.ResolveSafeFullPath(validatedRoot, referencePath);
            if (!rootResult.IsSuccess)
            {
                return ValueTask.FromResult(rootResult.MapFailure<IBinarySource>());
            }

            if (!File.Exists(rootResult.Value))
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"Companion file not found: {referencePath}",
                    referencePath));
            }

            fullResult = rootResult;
        }

        try
        {
            IBinarySource source = new FileBinarySource(fullResult.Value);
            return ValueTask.FromResult(Result<IBinarySource>.Ok(source));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, ex.Message, referencePath));
        }
    }

    public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rootValidation = SafePathValidator.ValidateRootPath(_rootDirectory);
        if (!rootValidation.IsSuccess || SafePathValidator.IsReparsePoint(_rootDirectory))
        {
            return ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }
        string validatedRoot = rootValidation.Value;

        string targetDir;
        if (string.IsNullOrWhiteSpace(directoryOrEmpty))
        {
            if (string.IsNullOrEmpty(_currentRelativeDir))
            {
                targetDir = validatedRoot;
            }
            else
            {
                var curResolved = SafePathValidator.ResolveSafeFullPath(validatedRoot, _currentRelativeDir);
                if (!curResolved.IsSuccess)
                {
                    return ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
                }
                targetDir = curResolved.Value;
            }
        }
        else if (TryCombineRelativeWithinRoot(_currentRelativeDir, directoryOrEmpty, out string? combined))
        {
            if (string.IsNullOrEmpty(combined))
            {
                targetDir = validatedRoot;
            }
            else
            {
                var resolved = SafePathValidator.ResolveSafeFullPath(validatedRoot, combined);
                if (!resolved.IsSuccess)
                {
                    return ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
                }
                targetDir = resolved.Value;
            }
        }
        else
        {
            return ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        if (!Directory.Exists(targetDir) || SafePathValidator.IsReparsePoint(targetDir))
        {
            return ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        string[] names = Directory.EnumerateFileSystemEntries(targetDir)
            .Select(Path.GetFileName)
            .Where(static n => !string.IsNullOrEmpty(n))
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray()!;

        return ValueTask.FromResult<IReadOnlyList<string>>(names);
    }

    private static bool TryCombineRelativeWithinRoot(string baseRelativeDir, string referencePath, out string? normalizedWithinRoot)
    {
        normalizedWithinRoot = null;
        if (referencePath.Contains('\0') ||
            Path.IsPathRooted(referencePath) ||
            referencePath.StartsWith('/') ||
            referencePath.StartsWith('\\') ||
            referencePath.Contains(':'))
        {
            return false;
        }

        var segments = new List<string>(baseRelativeDir.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (string seg in referencePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                if (segments.Count == 0) return false;
                segments.RemoveAt(segments.Count - 1);
            }
            else
            {
                segments.Add(seg);
            }
        }

        normalizedWithinRoot = string.Join('/', segments);
        return true;
    }
}
