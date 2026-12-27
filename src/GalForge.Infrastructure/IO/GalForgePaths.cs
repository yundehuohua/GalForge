namespace GalForge.Infrastructure.IO;

/// <summary>Read-only installation assets and per-user state have separate lifetimes.</summary>
public static class GalForgePaths
{
    public static string UserDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GalForge");

    public static string BuiltInCatalog => Path.Combine(InstallationDirectory, "data", "schemes.builtin.json");

    private static string InstallationDirectory
    {
        get
        {
            var app = new DirectoryInfo(AppContext.BaseDirectory);
            // Published Windows host lives one level above the managed DLL. CLI, tests
            // and normal development builds still keep their data beside the DLL.
            if (app.Name.Equals("runtime", StringComparison.OrdinalIgnoreCase) && app.Parent is { } parent &&
                File.Exists(Path.Combine(parent.FullName, "GalForge.exe")))
                return parent.FullName;
            return app.FullName;
        }
    }
}
