using GalForge.Core.Operations;
using GalForge.Infrastructure.Security;
using GalForge.Infrastructure.Vfs;

namespace GalForge.Core.Tests;

public sealed class SafePathValidatorTests
{
    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("a/../../secret.txt")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("/etc/passwd")]
    [InlineData("\\\\server\\share\\file.bin")]
    [InlineData("stream.txt:hidden")]
    [InlineData("CON")]
    [InlineData("sub/nul.png")]
    [InlineData("COM0")]
    [InlineData("sub/com0.txt")]
    [InlineData("LPT0")]
    [InlineData("sub/Lpt0.bin")]
    [InlineData("COM1.txt")]
    [InlineData("LPT9")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("bad<name>.png")]
    [InlineData("a\0b.png")]
    public void RejectsUnsafePaths(string unsafePath)
    {
        var result = SafePathValidator.NormalizeRelativePath(unsafePath);
        Assert.False(result.IsSuccess);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PathIdentityNormalizesRelativePathsAndUsesRequestedCaseRules(bool caseInsensitive)
    {
        string path = Path.GetFullPath("images/Body");
        Assert.True(SafePathValidator.PathIdentity.AreSamePath(path, "images/./other/../Body/", caseInsensitive));
        Assert.Equal(caseInsensitive, SafePathValidator.PathIdentity.AreSamePath(path, "images/body/", caseInsensitive));
        Assert.False(SafePathValidator.PathIdentity.AreSamePath(path, "images/Face", caseInsensitive));
        Assert.False(SafePathValidator.PathIdentity.AreSamePath(null, path, caseInsensitive));
        Assert.False(SafePathValidator.PathIdentity.AreSamePath(path, " ", caseInsensitive));
    }

    [Fact]
    public void PathIdentityUsesHostCaseRules()
    {
        bool insensitive = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        Assert.Equal(insensitive, SafePathValidator.PathIdentity.AreSamePath("Body", "body/"));
        Assert.Equal(insensitive, SafePathValidator.PathIdentity.Comparer.Equals("Body", "body"));
        Assert.Equal(insensitive, "Body".Equals("body", SafePathValidator.PathIdentity.Comparison));
    }

    [Fact]
    public void NormalizesValidPaths()
    {
        var res = SafePathValidator.NormalizeRelativePath(@"fgimage\char01\./smile.png");
        Assert.True(res.IsSuccess);
        Assert.Equal("fgimage/char01/smile.png", res.Value);
    }

    [Fact]
    public void DetectsCaseInsensitiveCollisions()
    {
        var collisions = SafePathValidator.DetectCaseInsensitiveCollisions([
            "img/Body.png",
            "img/body.PNG",
            "img/face.png"
        ]);
        Assert.Single(collisions);
        Assert.Equal("img/Body.png", collisions[0], ignoreCase: true);
    }

    [Fact]
    public void RejectsRootEscape()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-root-{Guid.NewGuid():N}");
        var res = SafePathValidator.ResolveSafeFullPath(root, @"..\..\escape.txt");
        Assert.False(res.IsSuccess);
    }

    [Fact]
    public void HandlesDriveRootAndRejectsDeviceNamespaceRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            var ok = SafePathValidator.ResolveSafeFullPath(@"C:\", "sub/file.png");
            Assert.True(ok.IsSuccess);
            Assert.Equal(@"C:\sub\file.png", ok.Value);
        }
        else
        {
            var ok = SafePathValidator.ResolveSafeFullPath("/", "sub/file.png");
            Assert.True(ok.IsSuccess);
            Assert.Equal("/sub/file.png", ok.Value);
        }

        var dev = SafePathValidator.ResolveSafeFullPath(@"\\?\C:\temp", "file.png");
        Assert.False(dev.IsSuccess);
    }

    [Fact]
    public async Task CompanionResolverAllowsParentRelativeInsideRootAndBlocksEscape()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-comp-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "DLL"));
            Directory.CreateDirectory(Path.Combine(root, "GameData"));
            await File.WriteAllBytesAsync(Path.Combine(root, "DLL", "key.fkey"), [1, 2, 3, 4]);
            await File.WriteAllBytesAsync(Path.Combine(root, "game.exe"), [0x4D, 0x5A]);

            var resolver = new HostCompanionResolver(root, "GameData");
            var ctx = new OperationContext();

            var ok = await resolver.TryOpenCompanionAsync("../DLL/key.fkey", ctx);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using (ok.Value)
                Assert.Equal(4, ok.Value.Length);

            var siblings = await resolver.ListSiblingsAsync("..");
            Assert.Contains("game.exe", siblings);
            Assert.Contains("DLL", siblings);

            var escape = await resolver.TryOpenCompanionAsync("../../escape.txt", ctx);
            Assert.False(escape.IsSuccess);
            Assert.Equal(DiagnosticCode.PathValidationFailed, escape.Error?.Code);

            var escapedSiblings = await resolver.ListSiblingsAsync("../..");
            Assert.Empty(escapedSiblings);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"\\?\C:\temp")]
    [InlineData(@"\\.\C:\temp")]
    [InlineData("bad\0root")]
    public async Task CompanionResolverRejectsInvalidAndDeviceNamespaceRootPaths(string badRoot)
    {
        var resolver = new HostCompanionResolver(badRoot);
        var ctx = new OperationContext();

        var open = await resolver.TryOpenCompanionAsync("file.bin", ctx);
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.PathValidationFailed, open.Error?.Code);

        Assert.Empty(await resolver.ListSiblingsAsync(""));
        Assert.Empty(await resolver.ListSiblingsAsync("sub"));
    }
}
