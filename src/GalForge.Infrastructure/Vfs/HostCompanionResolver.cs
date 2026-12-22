using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;

namespace GalForge.Infrastructure.Vfs;

/// <summary>
/// Resolves companion sibling files strictly within an authorized host root directory.
/// </summary>
public sealed class HostCompanionResolver : ICompanionResolver
{
    private readonly string _rootDirectory;
    private readonly string _currentRelativeDir;

    public HostCompanionResolver(string rootDirectory, string currentRelativeDirectory = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _currentRelativeDir = currentRelativeDirectory.Replace('\\', '/').Trim('/');
    }

    public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(referencePath))
        {
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "Companion path is empty."));
        }

        string candidateRelative = string.IsNullOrEmpty(_currentRelativeDir)
            ? referencePath
            : $"{_currentRelativeDir}/{referencePath.TrimStart('/', '\\')}";

        // Try relative to current directory first, then relative to root if not found.
        var fullResult = SafePathValidator.ResolveSafeFullPath(_rootDirectory, candidateRelative);
        if (!fullResult.IsSuccess || !File.Exists(fullResult.Value))
        {
            var rootResult = SafePathValidator.ResolveSafeFullPath(_rootDirectory, referencePath);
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

        string rel = string.IsNullOrWhiteSpace(directoryOrEmpty) ? _currentRelativeDir : directoryOrEmpty;
        string targetDir;
        if (string.IsNullOrEmpty(rel))
        {
            targetDir = _rootDirectory;
        }
        else
        {
            var resolved = SafePathValidator.ResolveSafeFullPath(_rootDirectory, rel);
            if (!resolved.IsSuccess)
            {
                return ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            }

            targetDir = resolved.Value;
        }

        if (!Directory.Exists(targetDir))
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
}
