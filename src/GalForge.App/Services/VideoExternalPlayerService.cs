using System.Diagnostics;
using GalForge.Core.IO;
using GalForge.Core.Media;

namespace GalForge.App.Services;

public sealed record PreparedVideoFile(
    string Path,
    string FormatId,
    string DisplayName,
    string Extension,
    long Length);

/// <summary>
/// Materializes an archive entry in a private temp directory with a player-friendly extension,
/// then hands it to the operating system's associated external player. The temp copy is kept
/// briefly because media players open files asynchronously after the launcher returns.
/// </summary>
public sealed class VideoExternalPlayerService
{
    private const string FilePrefix = "gfvid-";
    private readonly string _tempDirectory;
    private readonly string _trustedTempRoot;
    private readonly TimeSpan _retention;

    private static readonly HashSet<string> AllowedTempExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".3gp", ".3g2", ".mkv", ".webm", ".avi", ".wmv", ".asf",
        ".mpg", ".mpeg", ".mpe", ".m2v", ".mpv", ".vob", ".ts", ".m2ts", ".mts", ".flv", ".amv",
        ".rm", ".rmvb", ".bik", ".bk2", ".usm", ".ogv", ".ogm", ".bin",
        ".f4v", ".m1v", ".m2p", ".sfd", ".pss", ".pmf", ".psmf", ".thp",
        ".mjp", ".mjpg", ".mjpeg", ".smk", ".fli", ".flc", ".y4m", ".ivf", ".nsv", ".mei"
    };

    public VideoExternalPlayerService()
        : this(Path.Combine(Path.GetTempPath(), "GalForge", "video-preview"), TimeSpan.FromDays(1))
    {
    }

    internal VideoExternalPlayerService(string tempDirectory, TimeSpan retention)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempDirectory);
        if (retention < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retention));
        _tempDirectory = Path.GetFullPath(tempDirectory);
        _trustedTempRoot = TrimPath(Path.GetTempPath());
        if (!IsUnderDirectory(_tempDirectory, _trustedTempRoot))
            throw new ArgumentException("The video preview directory must stay under the system temp root.", nameof(tempDirectory));
        _retention = retention;
    }

    internal string TempDirectory => _tempDirectory;

    public async Task<PreparedVideoFile> PrepareAsync(
        IBinarySource source,
        string virtualName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        EnsureTrustedDirectory();
        CleanupExpiredFiles(DateTimeOffset.UtcNow);

        byte[] head = new byte[(int)Math.Min(4096, Math.Max(0, source.Length))];
        int read = head.Length == 0
            ? 0
            : await source.ReadAtAsync(0, head.AsMemory(), cancellationToken).ConfigureAwait(false);
        var format = VideoFormatSniffer.Detect(virtualName, head.AsSpan(0, read));
        string extension = format?.CanonicalExtension ?? ".bin";
        string formatId = format?.FormatId ?? "video.unknown";
        string displayName = format?.DisplayName ?? $"视频 ({extension[1..].ToUpperInvariant()})";

        string path = Path.Combine(_tempDirectory, $"{FilePrefix}{Guid.NewGuid():N}{extension}");
        try
        {
            await using var input = source.OpenRead();
            await using var output = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await input.CopyToAsync(output, 128 * 1024, cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return new PreparedVideoFile(path, formatId, displayName, extension, source.Length);
        }
        catch
        {
            DeletePrepared(path);
            throw;
        }
    }

    public void Launch(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) throw new FileNotFoundException("The prepared video file no longer exists.", path);

        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            start = new ProcessStartInfo(path) { UseShellExecute = true };
        }
        else
        {
            start = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open")
            {
                UseShellExecute = false
            };
            start.ArgumentList.Add(path);
        }

        Process? process = Process.Start(start);
        if (process is null)
        {
            if (!OperatingSystem.IsWindows())
                throw new InvalidOperationException("The operating system did not start an external player.");
        }
        else
        {
            process.Dispose();
        }
    }

    internal bool DeletePrepared(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(fullPath), _tempDirectory, StringComparison.OrdinalIgnoreCase) ||
            !IsUnderDirectory(fullPath, _trustedTempRoot) ||
            !IsOwnedTempFile(fullPath) ||
            !IsTrustedDirectoryPath())
        {
            return false;
        }
        try
        {
            if (!File.Exists(fullPath)) return false;
            FileAttributes attributes = File.GetAttributes(fullPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            File.Delete(fullPath);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal int CleanupExpiredFiles(DateTimeOffset now)
    {
        if (!Directory.Exists(_tempDirectory) || !IsTrustedDirectoryPath()) return 0;
        int removed = 0;
        DateTime cutoff = now.UtcDateTime - _retention;
        foreach (string path in Directory.EnumerateFiles(_tempDirectory))
        {
            if (!IsOwnedTempFile(path)) continue;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                File.Delete(path);
                removed++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    private static bool IsOwnedTempFile(string path)
    {
        string fileName = Path.GetFileName(path);
        string stem = Path.GetFileNameWithoutExtension(fileName);
        if (!stem.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase) ||
            stem.Length != FilePrefix.Length + 32)
        {
            return false;
        }
        for (int i = FilePrefix.Length; i < stem.Length; i++)
        {
            if (!Uri.IsHexDigit(stem[i])) return false;
        }
        string ext = Path.GetExtension(fileName);
        return AllowedTempExtensions.Contains(ext);
    }

    private void EnsureTrustedDirectory()
    {
        if (!IsTrustedDirectoryPath())
            throw new InvalidOperationException("The video preview directory contains an untrusted reparse point.");
        Directory.CreateDirectory(_tempDirectory);
        if (!IsTrustedDirectoryPath())
            throw new InvalidOperationException("The video preview directory changed to an untrusted reparse point.");
    }

    private bool IsTrustedDirectoryPath()
    {
        string currentPath = _tempDirectory;
        while (!string.IsNullOrEmpty(currentPath))
        {
            if (Directory.Exists(currentPath))
            {
                FileAttributes attributes = File.GetAttributes(currentPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
            }
            if (string.Equals(TrimPath(currentPath), _trustedTempRoot, StringComparison.OrdinalIgnoreCase)) break;
            currentPath = Path.GetDirectoryName(currentPath) ?? string.Empty;
        }
        return IsUnderDirectory(_tempDirectory, _trustedTempRoot);
    }

    private static bool IsUnderDirectory(string path, string directory)
    {
        string normalizedPath = TrimPath(Path.GetFullPath(path));
        string normalizedDirectory = TrimPath(Path.GetFullPath(directory));
        return normalizedPath.StartsWith(
            normalizedDirectory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

}
