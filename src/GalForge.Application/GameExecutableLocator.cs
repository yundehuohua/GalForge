namespace GalForge.Application;

public static class GameExecutableLocator
{
    private static readonly string[] HelperPrefixes =
    [
        "unins", "vcredist", "dxsetup", "redist", "setup", "crash"
    ];

    public static string? TryFindPrimaryExecutable(string folderOrFile)
    {
        string? folder = Directory.Exists(folderOrFile)
            ? folderOrFile
            : Path.GetDirectoryName(folderOrFile);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;

        try
        {
            return Directory.EnumerateFiles(folder, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(path =>
                {
                    string name = Path.GetFileNameWithoutExtension(path);
                    return !HelperPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                })
                .OrderByDescending(path =>
                {
                    try { return new FileInfo(path).Length; }
                    catch { return 0L; }
                })
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
