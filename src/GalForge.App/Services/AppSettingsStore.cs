using System.Text.Json;
using GalForge.Infrastructure.IO;

namespace GalForge.App.Services;

public sealed record AppSettings(
    bool VgmstreamEnabled = false,
    string VgmstreamPath = "",
    string VgmstreamArgs = "-o {output_file} {input}",
    bool IsDarkTheme = true,
    bool IsRailExpanded = false);

public sealed class AppSettingsStore(string? filePath = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path = Path.GetFullPath(filePath ?? Path.Combine(GalForgePaths.UserDataDirectory, "settings.json"));

    public AppSettings Load()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length <= 64 * 1024 && JsonSerializer.Deserialize<AppSettings>(file, Json) is
                { VgmstreamPath: not null, VgmstreamArgs: not null } settings)
                return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceInformation("Settings unavailable: {0}", ex.Message);
        }
        return new();
    }

    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.Run(Load, cancellationToken);

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(settings, Json), cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
