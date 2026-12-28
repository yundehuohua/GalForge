using System.Text.Json;

namespace GalForge.App.Services;

/// <summary>Replace a settings file or a user-selected export only after its complete contents are on disk.</summary>
internal static class AtomicFile
{
    public static Task WriteBytesAsync(string path, byte[] bytes, CancellationToken ct) =>
        WriteAsync(path, (stream, token) => stream.WriteAsync(bytes, token).AsTask(), ct);

    public static Task WriteJsonAsync<T>(string path, T value, CancellationToken ct) =>
        WriteAsync(path, (stream, token) => JsonSerializer.SerializeAsync(stream, value, JsonSerializerOptions.Web, token), ct);

    internal static async Task WriteAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string destination = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(destination)
            ?? throw new ArgumentException("Expected a file path.", nameof(path));
        Directory.CreateDirectory(directory);

        // Keep the temporary name short even when the destination approaches the filename limit.
        string temp = Path.Combine(directory, $".galforge-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 4096, useAsync: true);
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await write(stream, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        catch
        {
            // A cleanup error must not mask the original write or cancellation error.
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Temporary file cleanup failed: {0}", ex.Message);
            }
            throw;
        }
    }
}
