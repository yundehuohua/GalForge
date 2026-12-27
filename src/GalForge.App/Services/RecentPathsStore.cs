using System.Text.Json;
using GalForge.App.ViewModels;
using GalForge.Infrastructure.IO;

namespace GalForge.App.Services;

/// <summary>Best-effort local history. A missing drive or unwritable profile must not block opening a game.</summary>
public sealed class RecentPathsStore
{
    public const int MaxEntries = 8;
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _filePath;

    public RecentPathsStore(string? filePath = null)
    {
        _filePath = Path.GetFullPath(filePath ?? Path.Combine(GalForgePaths.UserDataDirectory, "recent.json"));
    }

    public Task<IReadOnlyList<RecentPathEntry>> LoadAsync(CancellationToken cancellationToken = default) =>
        UpdateAsync(null, cancellationToken, validatePaths: true);

    // Rendering history or recording a successful open must not wake other drives.
    public Task<IReadOnlyList<RecentPathEntry>> LoadForDisplayAsync(CancellationToken ct) => UpdateAsync(null, ct);

    public Task<IReadOnlyList<RecentPathEntry>> RecordOpenedAsync(RecentPathEntry entry, CancellationToken ct) =>
        UpdateAsync(entries => Insert(entries, entry), ct);

    private static bool Insert(List<RecentPathEntry> entries, RecentPathEntry entry)
    {
        entries.RemoveAll(e => StringComparer.OrdinalIgnoreCase.Equals(e.FullPath, entry.FullPath));
        entries.Insert(0, entry);
        if (entries.Count > MaxEntries) entries.RemoveAt(MaxEntries);
        return true;
    }

    public Task<IReadOnlyList<RecentPathEntry>> AddAsync(string path, CancellationToken cancellationToken = default) =>
        UpdateAsync(entries =>
        {
            if (Resolve(path, DateTimeOffset.UtcNow) is not { } entry) return false;
            return Insert(entries, entry);
        }, cancellationToken);

    public Task<IReadOnlyList<RecentPathEntry>> RemoveAsync(string path, CancellationToken cancellationToken = default) =>
        UpdateAsync(entries =>
        {
            if (Normalize(path) is not { } fullPath) return false;
            entries.RemoveAll(e => StringComparer.OrdinalIgnoreCase.Equals(e.FullPath, fullPath));
            return true;
        }, cancellationToken);

    public Task ClearAsync(CancellationToken cancellationToken = default) =>
        UpdateAsync(entries => { entries.Clear(); return true; }, cancellationToken);

    private async Task<IReadOnlyList<RecentPathEntry>> UpdateAsync(
        Func<List<RecentPathEntry>, bool>? edit, CancellationToken ct, bool validatePaths = false)
    {
        // Enter in call order before dispatching potentially slow drive probes to the pool.
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var entries = new List<RecentPathEntry>(MaxEntries);
                try
                {
                    ReadEntries(entries, ct, validatePaths);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
                {
                    // Start fresh on first use or after malformed JSON.
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Don't overwrite an unreadable store.
                    return entries;
                }

                ct.ThrowIfCancellationRequested();
                if (edit?.Invoke(entries) == true)
                {
                    try { Save(entries, ct); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Return the in-memory result if the profile is read-only.
                    }
                }
                return entries;
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private void ReadEntries(List<RecentPathEntry> entries, CancellationToken ct, bool validatePaths)
    {
        using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaxFileBytes) return;
        var records = JsonSerializer.Deserialize<RecentPathEntry?[]>(stream, Json);
        if (records is null) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            if (record is null || Normalize(record.FullPath) is not { } path || !seen.Add(path)) continue;
            if (!validatePaths) entries.Add(record with { FullPath = path });
            else if (Resolve(path, record.LastOpenedUtc) is { } entry)
                entries.Add(entry);
            else if (Path.GetPathRoot(path) is { } root && !Directory.Exists(root))
                entries.Add(record with { FullPath = path }); // disconnected drive or network share
            if (entries.Count == MaxEntries) break;
        }
    }

    private void Save(List<RecentPathEntry> entries, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        string temp = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, entries, Json);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, _filePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static RecentPathEntry? Resolve(string? path, DateTimeOffset openedUtc)
    {
        if (Normalize(path) is not { } fullPath) return null;
        bool isDirectory = Directory.Exists(fullPath);
        return isDirectory || File.Exists(fullPath) ? new(fullPath, isDirectory, openedUtc.ToUniversalTime()) : null;
    }
}
