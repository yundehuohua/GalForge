using GalForge.Infrastructure.IO;

namespace GalForge.Core.Tests;

/// <summary>
/// Pure per-user data directory resolution for headless Linux/macOS hosts where
/// <see cref="Environment.SpecialFolder.LocalApplicationData"/> may be empty.
/// Expected values are built with <see cref="Path.Combine"/> so the tests run on any host OS.
/// </summary>
public sealed class CrossPlatformPathsTests
{
    private const string Temp = "/tmp";

    // A relative XDG_DATA_HOME value; rooted on POSIX hosts, unrooted on Windows,
    // so the "relative values are ignored" rule is exercised on any host OS.
    private static readonly string RelativeXdg =
        Path.DirectorySeparatorChar == '/' ? "relative/data" : Path.Combine("relative", "data");

    private static string Expected(params string[] parts) => Path.Combine(parts);

    // ---- Windows ----

    [Fact]
    public void Windows_UsesLocalAppData()
    {
        Assert.Equal(
            Expected("/users/alice/AppData/Local", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: true, isMacOS: false,
                localAppData: "/users/alice/AppData/Local",
                xdgDataHome: "/xdg", home: "/users/alice", tempPath: Temp));
    }

    [Fact]
    public void Windows_EmptyLocalAppData_FallsBackToTemp()
    {
        Assert.Equal(
            Expected(Temp, "galforge-74657374", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: true, isMacOS: false,
                localAppData: "", xdgDataHome: "/xdg", home: "/users/alice", tempPath: Temp, userName: "test"));
    }

    [Fact]
    public void Windows_NullLocalAppData_FallsBackToTemp()
    {
        Assert.Equal(
            Expected(Temp, "galforge-74657374", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: true, isMacOS: false,
                localAppData: null, xdgDataHome: null, home: null, tempPath: Temp, userName: "test"));
    }

    [Fact]
    public void Windows_WhitespaceLocalAppData_FallsBackToTemp()
    {
        Assert.Equal(
            Expected(Temp, "galforge-74657374", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: true, isMacOS: false,
                localAppData: "   ", xdgDataHome: null, home: null, tempPath: Temp, userName: "test"));
    }

    // ---- Linux / other ----

    [Fact]
    public void Linux_PrefersAbsoluteXdgDataHome()
    {
        string xdg = Expected("/home/alice", ".data");
        Assert.Equal(
            Expected(xdg, "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: Expected("/home/alice", ".local", "share"),
                xdgDataHome: xdg,
                home: "/home/alice", tempPath: Temp));
    }

    [Fact]
    public void Linux_RelativeXdgDataHome_IsIgnored()
    {
        Assert.Equal(
            Expected("/home/alice", ".local", "share", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: null,
                xdgDataHome: RelativeXdg,
                home: "/home/alice", tempPath: Temp));
    }

    [Fact]
    public void Linux_EmptyXdgDataHome_UsesLocalAppData()
    {
        Assert.Equal(
            Expected("/home/alice/.local/share", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: "/home/alice/.local/share",
                xdgDataHome: "",
                home: "/home/alice", tempPath: Temp));
    }

    [Fact]
    public void Linux_WhitespaceXdgDataHome_UsesLocalAppData()
    {
        Assert.Equal(
            Expected("/home/alice/.local/share", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: "/home/alice/.local/share",
                xdgDataHome: "  ",
                home: "/home/alice", tempPath: Temp));
    }

    [Fact]
    public void Linux_NoXdgNoLocalAppData_UsesHomeDotLocalShare()
    {
        Assert.Equal(
            Expected("/home/alice", ".local", "share", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: null, xdgDataHome: null,
                home: "/home/alice", tempPath: Temp));
    }

    [Fact]
    public void Linux_EmptyLocalAppData_UsesHomeDotLocalShare()
    {
        Assert.Equal(
            Expected("/home/alice", ".local", "share", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: "", xdgDataHome: null,
                home: "/home/alice", tempPath: Temp));
    }

    [Fact]
    public void Linux_AllEmpty_FallsBackToTemp()
    {
        Assert.Equal(
            Expected(Temp, "galforge-74657374", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: "", xdgDataHome: "", home: "", tempPath: Temp, userName: "test"));
    }

    [Fact]
    public void Linux_AllNull_FallsBackToTemp()
    {
        Assert.Equal(
            Expected(Temp, "galforge-74657374", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: null, xdgDataHome: null, home: null, tempPath: Temp, userName: "test"));
    }

    [Fact]
    public void Linux_WhitespaceHome_FallsBackToTemp()
    {
        Assert.Equal(
            Expected(Temp, "galforge-74657374", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: null, xdgDataHome: null, home: "   ", tempPath: Temp, userName: "test"));
    }

    [Fact]
    public void Linux_RelativeXdgAndNoHome_FallsBackToTemp()
    {
        Assert.Equal(
            Expected(Temp, "galforge-74657374", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: false,
                localAppData: null, xdgDataHome: RelativeXdg, home: null, tempPath: Temp, userName: "test"));
    }

    // ---- macOS ----

    [Fact]
    public void MacOs_PrefersLocalAppData()
    {
        Assert.Equal(
            Expected("/Users/alice/Library/Application Support", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: true,
                localAppData: "/Users/alice/Library/Application Support",
                xdgDataHome: "/xdg", home: "/Users/alice", tempPath: Temp));
    }

    [Fact]
    public void MacOs_EmptyLocalAppData_UsesHomeLibraryApplicationSupport()
    {
        Assert.Equal(
            Expected("/Users/alice", "Library", "Application Support", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: true,
                localAppData: "", xdgDataHome: null,
                home: "/Users/alice", tempPath: Temp));
    }

    [Fact]
    public void MacOs_NullLocalAppData_UsesHomeLibraryApplicationSupport()
    {
        Assert.Equal(
            Expected("/Users/alice", "Library", "Application Support", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: true,
                localAppData: null, xdgDataHome: null,
                home: "/Users/alice", tempPath: Temp));
    }

    [Fact]
    public void MacOs_IgnoresXdgDataHome()
    {
        Assert.Equal(
            Expected("/Users/alice", "Library", "Application Support", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: true,
                localAppData: null, xdgDataHome: "/xdg/data",
                home: "/Users/alice", tempPath: Temp));
    }

    [Fact]
    public void MacOs_NoLocalAppDataNoHome_FallsBackToTemp()
    {
        Assert.Equal(
            Expected(Temp, "galforge-74657374", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: true,
                localAppData: null, xdgDataHome: "/xdg/data", home: null, tempPath: Temp, userName: "test"));
    }

    [Fact]
    public void MacOs_AllEmpty_FallsBackToTemp()
    {
        Assert.Equal(
            Expected(Temp, "galforge-74657374", "GalForge"),
            GalForgePaths.ResolveUserDataDirectory(
                isWindows: false, isMacOS: true,
                localAppData: "", xdgDataHome: "", home: "  ", tempPath: Temp, userName: "test"));
    }

    [Fact]
    public void TempFallback_IsStablePerUserAndCannotEscapeTemp()
    {
        static string Resolve(string user) =>
            GalForgePaths.ResolveUserDataDirectory(false, false, null, null, null, Temp, user);

        Assert.Equal(Resolve("one"), Resolve("one"));
        Assert.NotEqual(Resolve("one"), Resolve("two"));
        string path = Resolve("../other");
        Assert.Equal(Path.GetFullPath(Temp), Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(path))));
        Assert.DoesNotContain("..", path);
    }

    [Fact]
    public void PrivateStateTightensExistingDirectoryAndFileModes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string directory = Path.Combine(root.FullName, "private");
            string file = Path.Combine(directory, "state.json");
            GalForgePaths.EnsurePrivateDirectory(directory);
            Assert.True(Directory.Exists(directory));
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(owner | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
                File.SetUnixFileMode(directory, owner | UnixFileMode.UserExecute | UnixFileMode.OtherRead);
            }
            GalForgePaths.EnsurePrivateDirectory(directory);
            File.WriteAllText(file, "data");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(file, owner | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            GalForgePaths.SetPrivateFilePermissions(file);
            Assert.Equal("data", File.ReadAllText(file));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(owner | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
                Assert.Equal(owner, File.GetUnixFileMode(file));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    // ---- Live environment sanity ----

    [Fact]
    public void UserDataDirectory_IsRootedAndEndsWithGalForge()
    {
        string dir = GalForgePaths.UserDataDirectory;
        Assert.True(Path.IsPathFullyQualified(dir), $"Expected rooted path, got '{dir}'.");
        Assert.Equal("GalForge", Path.GetFileName(dir));
    }
}