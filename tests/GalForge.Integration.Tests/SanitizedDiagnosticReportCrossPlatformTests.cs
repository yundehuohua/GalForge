using GalForge.Application;
using GalForge.Core.Operations;

namespace GalForge.Integration.Tests;

public sealed class SanitizedDiagnosticReportCrossPlatformTests
{
    private const string WindowsProfile = @"C:\Users\MySecretUser";
    private const string UnixProfile = "/home/mysecretuser";
    private const string UserName = "MySecretUser";

    [Theory]
    [InlineData("https://alice:secret@example.com/dl/file.zip?token=xyz#top", "https://example.com/dl/file.zip")]
    [InlineData("http://token@127.0.0.1:8080/api?key=123", "http://127.0.0.1:8080/api")]
    [InlineData("http://u:p@[::1]:8080/a?b=c", "http://[::1]:8080/a")]
    [InlineData("https://github.com/org/repo/blob/main/home/alice/file.cs", "https://github.com/org/repo/blob/main/home/alice/file.cs")]
    [InlineData("http://localhost:8080/Users/docs/guide.html", "http://localhost:8080/Users/docs/guide.html")]
    public void RedactPathsSanitizesHttpUrlsWithoutTouchingCleanOnes(string raw, string expected)
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(raw, null, null);
        Assert.Equal(expected, redacted);
        Assert.Equal(expected, SanitizedDiagnosticReportBuilder.RedactPaths(redacted, null, null));
        Assert.DoesNotContain("secret", redacted);
        Assert.DoesNotContain("token=", redacted);
        Assert.DoesNotContain("key=123", redacted);
    }

    [Fact]
    public void RedactPathsPreservesTrailingProsePunctuationAfterSanitizedUrls()
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(
            "See https://alice:secret@example.com/dl/file.zip?token=xyz, then https://u:p@example.com/a#frag.",
            null,
            null);
        Assert.Equal("See https://example.com/dl/file.zip, then https://example.com/a.", redacted);
        Assert.Equal(redacted, SanitizedDiagnosticReportBuilder.RedactPaths(redacted, null, null));

        string wrapped = SanitizedDiagnosticReportBuilder.RedactPaths(
            "(https://u:p@example.com/x?y=1) [https://u:p@example.com/x?y=1}",
            null,
            null);
        Assert.Equal("(https://example.com/x) [https://example.com/x}", wrapped);
        Assert.Equal(wrapped, SanitizedDiagnosticReportBuilder.RedactPaths(wrapped, null, null));
    }

    [Fact]
    public void ProfileFallbackScrubsCustomProfileRootMissedByPathClassification()
    {
        const string customProfile = "/data/profiles/mysecretuser";
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(
            "root /data/profiles/mysecretuser/save.dat",
            customProfile,
            UserName);
        Assert.Equal("root <path>/save.dat", redacted);
        Assert.Equal(redacted, SanitizedDiagnosticReportBuilder.RedactPaths(redacted, customProfile, UserName));
        Assert.DoesNotContain("mysecretuser", redacted, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"C:\Users\MySecretUser", WindowsProfile, "<path>")]
    [InlineData(@"C:\Users\MySecretUser\Games\Title\save.dat", WindowsProfile, "<path>/save.dat")]
    [InlineData(@"D:\Profiles\MySecretUser", @"D:\Profiles\MySecretUser", "<path>")]
    [InlineData(@"D:\Profiles\MySecretUser\Games\save.dat", @"D:\Profiles\MySecretUser", "<path>/save.dat")]
    [InlineData("/home/mysecretuser", UnixProfile, "<path>")]
    [InlineData("/home/mysecretuser/Games/save.dat", UnixProfile, "<path>/save.dat")]
    public void RedactPathsScrubsCurrentUserProfileAcrossPlatformLayouts(string raw, string profile, string expected)
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(raw, profile, UserName);
        Assert.Equal(expected, redacted);
        Assert.Equal(expected, SanitizedDiagnosticReportBuilder.RedactPaths(redacted, profile, UserName));
        Assert.DoesNotContain("MySecretUser", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mysecretuser", redacted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProfileFallbackMatchesBothSeparatorsAndCasing()
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(
            @"root c:/users/mysecretuser/save.dat and C:\USERS\MYSECRETUSER",
            WindowsProfile,
            null);
        Assert.DoesNotContain("mysecretuser", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<path>/save.dat", redacted);
        Assert.Equal(redacted, SanitizedDiagnosticReportBuilder.RedactPaths(redacted, WindowsProfile, null));
    }

    [Theory]
    [InlineData("user=MySecretUser", "user=<path>")]
    [InlineData("username=MySecretUser", "username=<path>")]
    [InlineData("owner=MySecretUser", "owner=<path>")]
    [InlineData("author=MySecretUser", "author=<path>")]
    [InlineData("home=MySecretUser", "home=<path>")]
    [InlineData("account=MySecretUser", "account=<path>")]
    [InlineData("owner=mysecretuser, user=MySecretUser", "owner=<path>, user=<path>")]
    [InlineData("owner=\"MySecretUser\"", "owner=\"<path>\"")]
    public void RedactPathsScrubsUserNameAfterIdentityPrefixes(string raw, string expected)
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(raw, null, UserName);
        Assert.Equal(expected, redacted);
        Assert.Equal(expected, SanitizedDiagnosticReportBuilder.RedactPaths(redacted, null, UserName));
        Assert.DoesNotContain("MySecretUser", redacted, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"logs \MySecretUser\save", @"logs \<path>\save")]
    [InlineData("logs /mysecretuser/save", "logs /<path>/save")]
    [InlineData(@"path \MySecretUser", @"path \<path>")]
    public void RedactPathsScrubsUserNameInPathAdjacentContexts(string raw, string expected)
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(raw, null, UserName);
        Assert.Equal(expected, redacted);
        Assert.Equal(expected, SanitizedDiagnosticReportBuilder.RedactPaths(redacted, null, UserName));
    }

    [Fact]
    public void ShortTwoCharacterUserNameDoesNotClobberProse()
    {
        const string shortUser = "Jo";
        const string text = "A user named Jo opened /Jo/game.dat with owner=Jo and user=Jo.";
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(text, null, shortUser);
        Assert.Equal(text, redacted);
        Assert.Equal(text, SanitizedDiagnosticReportBuilder.RedactPaths(redacted, null, shortUser));
    }

    [Theory]
    [InlineData(@"C:\Users\MySecretUser\Games\Title\data.xp3", "<path>/data.xp3")]
    [InlineData(@"\\FILESRV\Share\MySecretUser\arc.bin", "<path>/arc.bin")]
    [InlineData("/Users/mysecretuser/games/a.pck", "<path>/a.pck")]
    [InlineData("/home/mysecretuser/games/b.dat", "<path>/b.dat")]
    [InlineData("file:///C:/Users/MySecretUser/game.xp3", "<path>/game.xp3")]
    [InlineData("file:///home/mysecretuser/game.xp3", "<path>/game.xp3")]
    [InlineData(@"at X in C:\Users\MySecretUser\project\a.cs:line 42", "at X in <path>/a.cs:line 42")]
    [InlineData("在 Foo.Bar() 位置 /home/mysecretuser/项目/a.cs:行号 42", "在 Foo.Bar() 位置 <path>/a.cs:行号 42")]
    public void RedactPathsHandlesWindowsUncUnixFileUriAndStackTraces(string raw, string expected)
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(raw, WindowsProfile, UserName);
        Assert.Equal(expected, redacted);
        Assert.Equal(expected, SanitizedDiagnosticReportBuilder.RedactPaths(redacted, WindowsProfile, UserName));
        Assert.DoesNotContain("MySecretUser", redacted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReportRedactsUrlCredentialsInDiagnosticMessages()
    {
        string report = SanitizedDiagnosticReportBuilder.Build(new()
        {
            Version = "1.2.2",
            FileName = "data.xp3",
            Diagnostics =
            [
                DiagnosticMessage.Warn(
                    DiagnosticCode.IoError,
                    "下载失败 https://alice:secret@example.com/dl/file.zip?token=xyz#top")
            ]
        });

        Assert.Contains("https://example.com/dl/file.zip", report);
        Assert.DoesNotContain("alice", report);
        Assert.DoesNotContain("secret", report);
        Assert.DoesNotContain("token", report);
    }
}
