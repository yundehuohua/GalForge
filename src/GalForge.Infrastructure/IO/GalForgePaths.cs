namespace GalForge.Infrastructure.IO;

/// <summary>Read-only installation assets and per-user state have separate lifetimes.</summary>
public static class GalForgePaths
{
    public static string UserDataDirectory
    {
        get
        {
            string? primary = PrimaryDirectory(
                OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
                Environment.GetEnvironmentVariable("HOME"));
            if (primary is not null) return primary;

            string fallback = PrivateTempPath(Path.GetTempPath(), Environment.UserName);
            CreatePrivateDirectory(Path.GetDirectoryName(fallback)!);
            CreatePrivateDirectory(fallback);
            return fallback;
        }
    }

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    public static void EnsurePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        var directory = Directory.CreateDirectory(path, PrivateDirectory);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("The data directory cannot be a symbolic link.");
        SetPrivateMode(path, PrivateDirectory);
    }

    public static void SetPrivateFilePermissions(string path) => SetPrivateMode(path, PrivateFile);

    private static void SetPrivateMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, mode); }
        catch (Exception ex) when (ex is NotSupportedException or UnauthorizedAccessException ||
                                   ex is IOException { HResult: 45 or 95 or 102 })
        {
            // Shared volumes may forbid chmod or return ENOTSUP/EOPNOTSUPP.
            System.Diagnostics.Trace.TraceWarning("Cannot set private permissions: {0}", ex.Message);
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        const UnixFileMode mode = PrivateDirectory;
        var directory = OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, mode);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (!OperatingSystem.IsWindows() && File.GetUnixFileMode(path) != mode))
            throw new UnauthorizedAccessException("The temporary data directory is not private.");
    }

    private static string PrivateTempPath(string tempPath, string userName)
    {
        // Encode even domain-qualified names as a single, non-traversable path component.
        string scope = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(userName));
        return Path.Combine(tempPath, $"galforge-{scope}", "GalForge");
    }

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
        string tempPath,
        string? userName = null)
        => PrimaryDirectory(isWindows, isMacOS, localAppData, xdgDataHome, home)
           ?? PrivateTempPath(tempPath, userName ?? Environment.UserName);

    private static string? PrimaryDirectory(bool isWindows, bool isMacOS, string? localAppData,
        string? xdgDataHome, string? home)
    {
        if (isWindows)
        {
            return HasText(localAppData)
                ? Path.Combine(localAppData!, "GalForge")
                : null;
        }

        if (isMacOS)
        {
            if (HasText(localAppData))
                return Path.Combine(localAppData!, "GalForge");
            if (HasText(home))
                return Path.Combine(home!, "Library", "Application Support", "GalForge");
            return null;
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
        return null;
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