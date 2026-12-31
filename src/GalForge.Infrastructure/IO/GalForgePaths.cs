namespace GalForge.Infrastructure.IO;

/// <summary>Read-only installation assets and per-user state have separate lifetimes.</summary>
public static class GalForgePaths
{
    public static string UserDataDirectory => ResolveUserDataDirectory(
        OperatingSystem.IsWindows(),
        OperatingSystem.IsMacOS(),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
        Environment.GetEnvironmentVariable("HOME"),
        Path.GetTempPath());

    /// <summary>
    /// Pure per-user data directory resolution. Headless Linux/macOS hosts may report an
    /// empty <see cref="Environment.SpecialFolder.LocalApplicationData"/>, so fall back to
    /// the platform convention (XDG / ~/Library/Application Support) and finally to temp.
    /// </summary>
    public static string ResolveUserDataDirectory(
        bool isWindows,
        bool isMacOS,
        string? localAppData,
        string? xdgDataHome,
        string? home,
        string tempPath)
    {
        if (isWindows)
        {
            return HasText(localAppData)
                ? Path.Combine(localAppData!, "GalForge")
                : Path.Combine(tempPath, "GalForge");
        }

        if (isMacOS)
        {
            if (HasText(localAppData))
                return Path.Combine(localAppData!, "GalForge");
            if (HasText(home))
                return Path.Combine(home!, "Library", "Application Support", "GalForge");
            return Path.Combine(tempPath, "GalForge");
        }

        // XDG base directory spec: XDG_DATA_HOME must be absolute; relative values are ignored.
        // Accept POSIX-rooted values even when running on a Windows host (pure resolution).
        if (HasText(xdgDataHome) &&
            (xdgDataHome![0] == '/' || Path.IsPathFullyQualified(xdgDataHome)))
            return Path.Combine(xdgDataHome!, "GalForge");
        if (HasText(localAppData))
            return Path.Combine(localAppData!, "GalForge");
        if (HasText(home))
            return Path.Combine(home!, ".local", "share", "GalForge");
        return Path.Combine(tempPath, "GalForge");
    }

    private static bool HasText(string? value) => !string.IsNullOrWhiteSpace(value);

    public static string UpdatesDirectory => Path.Combine(UserDataDirectory, "updates");

    public static string BuiltInCatalog => Path.Combine(InstallationDirectory, "data", "schemes.builtin.json");

    public static bool IsPackagedDesktopInstall
    {
        get
        {
            var app = new DirectoryInfo(AppContext.BaseDirectory);
            return app.Name.Equals("runtime", StringComparison.OrdinalIgnoreCase) &&
                   app.Parent is { } parent &&
                   File.Exists(Path.Combine(parent.FullName, "GalForge.exe")) &&
                   File.Exists(Path.Combine(parent.FullName, "data", "schemes.builtin.json"));
        }
    }

    public static string InstallationDirectory
    {
        get
        {
            var app = new DirectoryInfo(AppContext.BaseDirectory);
            // Published Windows host lives one level above the managed DLL. CLI, tests
            // and normal development builds still keep their data beside the DLL. The
            // extensionless galforge-cli host covers Linux/macOS CLI distributions.
            if (app.Name.Equals("runtime", StringComparison.OrdinalIgnoreCase) && app.Parent is { } parent &&
                (File.Exists(Path.Combine(parent.FullName, "GalForge.exe")) ||
                 File.Exists(Path.Combine(parent.FullName, "galforge-cli.exe")) ||
                 File.Exists(Path.Combine(parent.FullName, "galforge-cli"))))
                return parent.FullName;
            return app.FullName;
        }
    }
}