using System.Text.Json;
using GalForge.Infrastructure.IO;

namespace GalForge.App.Services;

public sealed record AppSettings(
    bool VgmstreamEnabled = false,
    string VgmstreamPath = "",
    string VgmstreamArgs = "-o {output_file} {input}",
    bool IsDarkTheme = true,
    bool IsRailExpanded = false,
    bool AutoCheckUpdates = true,
    string SkippedUpdateVersion = "",
    double AudioVolume = 1.0,
    bool AudioAutoAdvance = false,
    bool AudioLoopSingle = false,
    bool IsExplorerGalleryView = false);

public sealed class AppSettingsStore(string? filePath = null)
{
    private readonly string _path = Path.GetFullPath(filePath ?? Path.Combine(GalForgePaths.UserDataDirectory, "settings.json"));

    public AppSettings Load()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length <= 64 * 1024 && JsonSerializer.Deserialize<AppSettings>(file, JsonSerializerOptions.Web) is
                { VgmstreamPath: not null, VgmstreamArgs: not null } settings)
                return settings with { SkippedUpdateVersion = settings.SkippedUpdateVersion ?? string.Empty };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceInformation("Settings unavailable: {0}", ex.Message);
        }
        return new();
    }

    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.Run(Load, cancellationToken);

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) =>
        AtomicFile.WriteJsonAsync(_path, settings, cancellationToken);
}
