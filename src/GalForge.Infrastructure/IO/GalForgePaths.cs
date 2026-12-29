namespace GalForge.Infrastructure.IO;

/// <summary>Read-only installation assets and per-user state have separate lifetimes.</summary>
public static class GalForgePaths
{
    public static string UserDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GalForge");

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
            // and normal development builds still keep their data beside the DLL.
            if (app.Name.Equals("runtime", StringComparison.OrdinalIgnoreCase) && app.Parent is { } parent &&
                (File.Exists(Path.Combine(parent.FullName, "GalForge.exe")) ||
                 File.Exists(Path.Combine(parent.FullName, "galforge-cli.exe"))))
                return parent.FullName;
            return app.FullName;
        }
    }
}
