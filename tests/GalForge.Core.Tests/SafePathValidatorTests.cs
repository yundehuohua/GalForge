using GalForge.Infrastructure.Security;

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
        var ok = SafePathValidator.ResolveSafeFullPath(@"C:\", "sub/file.png");
        Assert.True(ok.IsSuccess);
        Assert.Equal(@"C:\sub\file.png", ok.Value);

        var dev = SafePathValidator.ResolveSafeFullPath(@"\\?\C:\temp", "file.png");
        Assert.False(dev.IsSuccess);
    }
}
