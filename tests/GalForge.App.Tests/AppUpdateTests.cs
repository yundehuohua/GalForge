using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GalForge.App.Services;

namespace GalForge.App.Tests;

public sealed class AppUpdateTests
{
    private const string ValidDownloadUrl = "https://github.com/yundehuohua/GalForge/releases/download/v1.2.0/GalForge-v1.2.0-win-x64.zip";

    [Theory]
    [InlineData("1.2.3", 1, 2, 3, null)]
    [InlineData("v1.2.3", 1, 2, 3, null)]
    [InlineData("V1.2.3+abc1234", 1, 2, 3, null)]
    [InlineData("1.2", 1, 2, 0, null)]
    [InlineData("1.2.3.4", 1, 2, 3, null)]
    [InlineData("2.0.0-beta.1+build.9", 2, 0, 0, "beta.1")]
    public void AppVersionParsesValidFormats(string raw, int maj, int min, int pat, string? pre)
    {
        Assert.True(AppVersion.TryParse(raw, out var version));
        Assert.Equal(maj, version.Major);
        Assert.Equal(min, version.Minor);
        Assert.Equal(pat, version.Patch);
        Assert.Equal(pre, version.PreRelease);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2.3.4.5")]
    [InlineData("1.2.-3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-alpha..1")]
    [InlineData("not-a-version")]
    public void AppVersionRejectsInvalidFormats(string? raw)
    {
        Assert.False(AppVersion.TryParse(raw, out _));
    }

    [Fact]
    public void AppVersionFollowsSemVerPrecedence()
    {
        Assert.True(Parse("1.2.0").CompareTo(Parse("1.1.9")) > 0);
        Assert.True(Parse("1.2.0").CompareTo(Parse("1.2.0-rc.1")) > 0);
        Assert.True(Parse("1.2.0-alpha.2").CompareTo(Parse("1.2.0-alpha.1")) > 0);
        Assert.True(Parse("1.2.0-alpha.10").CompareTo(Parse("1.2.0-alpha.2")) > 0);
        Assert.True(Parse("1.2.0-beta").CompareTo(Parse("1.2.0-alpha.1")) > 0);
        Assert.True(Parse("1.2.0-alpha.beta").CompareTo(Parse("1.2.0-alpha.1")) > 0);
        Assert.Equal(0, Parse("1.1.0+sha1").CompareTo(Parse("v1.1.0+sha2")));
    }

    [Fact]
    public void RepositoryLatestManifestIsValid()
    {
        string path = Path.Combine(FindRepoRoot(), "latest.json");
        Assert.True(File.Exists(path), "latest.json missing at repository root");
        var manifest = JsonSerializer.Deserialize<UpdateManifest>(File.ReadAllText(path, Encoding.UTF8), JsonSerializerOptions.Web);
        Assert.True(AppUpdateService.ValidateManifest(manifest, out var version, out string error), error);
        Assert.True(version.CompareTo(new AppVersion(1, 0, 0)) > 0);
        Assert.Equal(1, manifest!.SchemaVersion);
    }

    [Fact]
    public async Task CheckForUpdateReportsAvailableUpToDateAndErrors()
    {
        var manifest = MakeManifest("1.2.0", ValidDownloadUrl, new string('A', 64), 123);
        using var availableService = new AppUpdateService(
            httpHandler: new MockHandler(_ => JsonResponse(manifest)),
            currentVersion: new AppVersion(1, 1, 0));
        var avail = await availableService.CheckForUpdateAsync();
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, avail.Status);
        Assert.Equal(Parse("1.2.0"), avail.LatestVersion);

        using var upToDateService = new AppUpdateService(
            httpHandler: new MockHandler(_ => JsonResponse(manifest)),
            currentVersion: new AppVersion(1, 2, 0));
        Assert.Equal(UpdateCheckStatus.UpToDate, (await upToDateService.CheckForUpdateAsync()).Status);

        using var httpFail = new AppUpdateService(
            httpHandler: new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
            currentVersion: new AppVersion(1, 1, 0));
        Assert.Equal(UpdateCheckStatus.Failed, (await httpFail.CheckForUpdateAsync()).Status);

        using var badJson = new AppUpdateService(
            httpHandler: new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{bad json", Encoding.UTF8, "application/json")
            }),
            currentVersion: new AppVersion(1, 1, 0));
        Assert.Equal(UpdateCheckStatus.Failed, (await badJson.CheckForUpdateAsync()).Status);

        using var huge = new AppUpdateService(
            httpHandler: new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[AppUpdateService.MaxManifestBytes + 1])
            }),
            currentVersion: new AppVersion(1, 1, 0));
        Assert.Equal(UpdateCheckStatus.Failed, (await huge.CheckForUpdateAsync()).Status);
    }

    [Theory]
    [InlineData("http://github.com/yundehuohua/GalForge/releases/download/v1.2.0/a.zip")]
    [InlineData("https://evil.example.com/yundehuohua/GalForge/releases/download/v1.2.0/a.zip")]
    [InlineData("https://github.com/other/repo/releases/download/v1.2.0/a.zip")]
    [InlineData("https://user:pass@github.com/yundehuohua/GalForge/releases/download/v1.2.0/a.zip")]
    [InlineData("https://127.0.0.1/a.zip")]
    public void ManifestValidationRejectsUntrustedDownloadUrls(string url)
    {
        var manifest = MakeManifest("1.2.0", url, new string('A', 64), 10);
        Assert.False(AppUpdateService.ValidateManifest(manifest, out _, out _));
    }

    [Fact]
    public async Task RedirectValidationAllowsGithubAssetCdnAndRejectsUntrustedHost()
    {
        using var temp = new TempDir();
        byte[] zipBytes = CreateDesktopZip(wrapped: true, marker: "redirect-ok");
        string sha = Convert.ToHexString(SHA256.HashData(zipBytes));
        var manifest = MakeManifest("1.2.0", ValidDownloadUrl, sha, zipBytes.Length);

        var okHandler = new MockHandler(req =>
        {
            if (req.RequestUri!.Host == "github.com")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://objects.githubusercontent.com/github-production-release-asset/pkg.zip");
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
        });

        using var okService = new AppUpdateService(
            httpHandler: okHandler,
            currentVersion: new AppVersion(1, 1, 0),
            installDirectory: temp.CreateSub("install"),
            isPackagedInstall: true,
            updatesDirectory: temp.CreateSub("updates"),
            verifyStagedExecutable: (_, _) => Task.FromResult(true));
        CreateDesktopLayout(Path.Combine(temp.Root, "install"), "old");

        var prepared = await okService.DownloadAndPrepareAsync(manifest);
        Assert.True(File.Exists(Path.Combine(prepared.PayloadRoot, "data", "marker.txt")));
        Assert.Equal("redirect-ok", File.ReadAllText(Path.Combine(prepared.PayloadRoot, "data", "marker.txt")));
        Assert.True(prepared.CanApplyInPlace);

        var badHandler = new MockHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://attacker.invalid/pkg.zip");
            return r;
        });
        string badUpdates = temp.CreateSub("updates-bad");
        using var badService = new AppUpdateService(
            httpHandler: badHandler,
            currentVersion: new AppVersion(1, 1, 0),
            installDirectory: Path.Combine(temp.Root, "install"),
            isPackagedInstall: true,
            updatesDirectory: badUpdates,
            verifyStagedExecutable: (_, _) => Task.FromResult(true));
        await Assert.ThrowsAsync<InvalidDataException>(() => badService.DownloadAndPrepareAsync(manifest));
        Assert.Empty(Directory.GetDirectories(badUpdates));
    }

    [Fact]
    public async Task DownloadSupportsFlatZipAndCleansUpOnErrorsAndCancellation()
    {
        using var temp = new TempDir();
        string installDir = temp.CreateSub("install");
        CreateDesktopLayout(installDir, "old");
        string updatesDir = temp.CreateSub("updates");

        // Happy path: flat zip layout
        byte[] flatZip = CreateDesktopZip(wrapped: false, marker: "flat-ok");
        string flatSha = Convert.ToHexString(SHA256.HashData(flatZip));
        using (var svc = CreateZipService(flatZip, installDir, updatesDir, (_, _) => Task.FromResult(true)))
        {
            var prepared = await svc.DownloadAndPrepareAsync(MakeManifest("1.2.0", ValidDownloadUrl, flatSha, flatZip.Length));
            Assert.Equal("flat-ok", File.ReadAllText(Path.Combine(prepared.PayloadRoot, "data", "marker.txt")));
            svc.CleanupStagedUpdate(prepared);
            Assert.Empty(Directory.GetDirectories(updatesDir));
        }

        // SHA-256 mismatch
        using (var svc = CreateZipService(flatZip, installDir, updatesDir, (_, _) => Task.FromResult(true)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                svc.DownloadAndPrepareAsync(MakeManifest("1.2.0", ValidDownloadUrl, new string('0', 64), flatZip.Length)));
            Assert.Empty(Directory.GetDirectories(updatesDir));
        }

        // Size mismatch
        using (var svc = CreateZipService(flatZip, installDir, updatesDir, (_, _) => Task.FromResult(true)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                svc.DownloadAndPrepareAsync(MakeManifest("1.2.0", ValidDownloadUrl, flatSha, flatZip.Length + 10)));
            Assert.Empty(Directory.GetDirectories(updatesDir));
        }

        // Zip Slip traversal entry
        byte[] slipZip = CreateDesktopZip(wrapped: false, marker: "slip", extraEntry: "../evil.txt");
        string slipSha = Convert.ToHexString(SHA256.HashData(slipZip));
        using (var svc = CreateZipService(slipZip, installDir, updatesDir, (_, _) => Task.FromResult(true)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                svc.DownloadAndPrepareAsync(MakeManifest("1.2.0", ValidDownloadUrl, slipSha, slipZip.Length)));
            Assert.Empty(Directory.GetDirectories(updatesDir));
        }

        // Missing required desktop layout file
        byte[] incompleteZip = CreateDesktopZip(wrapped: false, marker: "inc", omitLicense: true);
        string incompleteSha = Convert.ToHexString(SHA256.HashData(incompleteZip));
        using (var svc = CreateZipService(incompleteZip, installDir, updatesDir, (_, _) => Task.FromResult(true)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                svc.DownloadAndPrepareAsync(MakeManifest("1.2.0", ValidDownloadUrl, incompleteSha, incompleteZip.Length)));
            Assert.Empty(Directory.GetDirectories(updatesDir));
        }

        // Failed pre-flight executable self-check
        using (var svc = CreateZipService(flatZip, installDir, updatesDir, (_, _) => Task.FromResult(false)))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svc.DownloadAndPrepareAsync(MakeManifest("1.2.0", ValidDownloadUrl, flatSha, flatZip.Length)));
            Assert.Empty(Directory.GetDirectories(updatesDir));
        }

        // Cancellation cleans up staging directory
        using (var svc = CreateZipService(flatZip, installDir, updatesDir, (_, _) => Task.FromResult(true)))
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                svc.DownloadAndPrepareAsync(MakeManifest("1.2.0", ValidDownloadUrl, flatSha, flatZip.Length), ct: cts.Token));
            Assert.Empty(Directory.GetDirectories(updatesDir));
        }
    }

    [Fact]
    public void ApplierSwapsPreservesUserFilesRollsBackAndGuardsDelete()
    {
        using var temp = new TempDir();
        string source = temp.CreateSub("source");
        string target = temp.CreateSub("target");
        string updates = temp.CreateSub("updates");
        string allowedStage = temp.CreateSub(Path.Combine("updates", "stage-1"));
        string outsideDir = temp.CreateSub("outside");

        CreateDesktopLayout(source, "new-version");
        CreateDesktopLayout(target, "old-version");
        File.WriteAllText(Path.Combine(target, "keep-me.txt"), "user-data");

        // Rollback verification on injected mid-swap error
        string errorLog = Path.Combine(updates, "error.log");
        var failed = AppUpdateApplier.ApplyDirectorySwap(
            source, target, waitProcessId: null, errorLogPath: errorLog,
            beforeMoveNewHook: _ => throw new IOException("simulated failure"));
        Assert.False(failed.Succeeded);
        Assert.Equal("old-version", File.ReadAllText(Path.Combine(target, "data", "marker.txt")));
        Assert.Equal("user-data", File.ReadAllText(Path.Combine(target, "keep-me.txt")));
        Assert.True(File.Exists(errorLog));
        Assert.Empty(Directory.GetDirectories(target, ".galforge-update-*"));

        // Happy path swap
        var ok = AppUpdateApplier.ApplyDirectorySwap(source, target);
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(target, "data", "marker.txt")));
        Assert.Equal("user-data", File.ReadAllText(Path.Combine(target, "keep-me.txt")));
        Assert.Empty(Directory.GetDirectories(target, ".galforge-update-*"));

        // Path-traversal guard on update directory cleanup
        Assert.False(AppUpdateApplier.TryDeleteAllowedUpdateDirectory(updates, updates));
        Assert.False(AppUpdateApplier.TryDeleteAllowedUpdateDirectory(outsideDir, updates));
        Assert.True(Directory.Exists(outsideDir));
        Assert.True(AppUpdateApplier.TryDeleteAllowedUpdateDirectory(allowedStage, updates));
        Assert.False(Directory.Exists(allowedStage));
    }

    [Fact]
    public void ApplierHandlesOptionalCliAndReadmeIntroductionAndUpgradeWithRollback()
    {
        using var temp = new TempDir();
        string legacyTarget = temp.CreateSub("legacy-target");
        string sourceV130 = temp.CreateSub("source-v130");
        string sourceV131 = temp.CreateSub("source-v131");
        string updates = temp.CreateSub("updates");
        string errorLog = Path.Combine(updates, "error.log");

        CreateDesktopLayout(legacyTarget, "v1.2.0");
        File.WriteAllText(Path.Combine(legacyTarget, "keep-me.txt"), "user-data");

        CreateDesktopLayout(sourceV130, "v1.3.0");
        File.WriteAllText(Path.Combine(sourceV130, "galforge-cli.exe"), "cli-1.3.0");
        File.WriteAllText(Path.Combine(sourceV130, "README.txt"), "readme-1.3.0");

        // 1a. Upgrade legacy 3-item layout -> rollback must remove newly introduced optional files
        var legacyRollback = AppUpdateApplier.ApplyDirectorySwap(
            sourceV130, legacyTarget, errorLogPath: errorLog,
            beforeMoveNewHook: _ => throw new IOException("simulated failure"));
        Assert.False(legacyRollback.Succeeded);
        Assert.Equal("v1.2.0", File.ReadAllText(Path.Combine(legacyTarget, "data", "marker.txt")));
        Assert.False(File.Exists(Path.Combine(legacyTarget, "galforge-cli.exe")));
        Assert.False(File.Exists(Path.Combine(legacyTarget, "README.txt")));
        Assert.Equal("user-data", File.ReadAllText(Path.Combine(legacyTarget, "keep-me.txt")));
        Assert.Empty(Directory.GetDirectories(legacyTarget, ".galforge-update-*"));

        // 1b. Upgrade legacy 3-item layout -> success installs optional files and preserves user files
        var legacyOk = AppUpdateApplier.ApplyDirectorySwap(sourceV130, legacyTarget);
        Assert.True(legacyOk.Succeeded, legacyOk.ErrorMessage);
        Assert.Equal("v1.3.0", File.ReadAllText(Path.Combine(legacyTarget, "data", "marker.txt")));
        Assert.Equal("cli-1.3.0", File.ReadAllText(Path.Combine(legacyTarget, "galforge-cli.exe")));
        Assert.Equal("readme-1.3.0", File.ReadAllText(Path.Combine(legacyTarget, "README.txt")));
        Assert.Equal("user-data", File.ReadAllText(Path.Combine(legacyTarget, "keep-me.txt")));

        CreateDesktopLayout(sourceV131, "v1.3.1");
        File.WriteAllText(Path.Combine(sourceV131, "galforge-cli.exe"), "cli-1.3.1");
        File.WriteAllText(Path.Combine(sourceV131, "README.txt"), "readme-1.3.1");

        // 2a. Subsequent upgrade -> rollback must restore previous optional files
        var upgradeRollback = AppUpdateApplier.ApplyDirectorySwap(
            sourceV131, legacyTarget, errorLogPath: errorLog,
            beforeMoveNewHook: _ => throw new IOException("simulated failure"));
        Assert.False(upgradeRollback.Succeeded);
        Assert.Equal("v1.3.0", File.ReadAllText(Path.Combine(legacyTarget, "data", "marker.txt")));
        Assert.Equal("cli-1.3.0", File.ReadAllText(Path.Combine(legacyTarget, "galforge-cli.exe")));
        Assert.Equal("readme-1.3.0", File.ReadAllText(Path.Combine(legacyTarget, "README.txt")));
        Assert.Equal("user-data", File.ReadAllText(Path.Combine(legacyTarget, "keep-me.txt")));

        // 2b. Subsequent upgrade -> success replaces optional files and preserves user files
        var upgradeOk = AppUpdateApplier.ApplyDirectorySwap(sourceV131, legacyTarget);
        Assert.True(upgradeOk.Succeeded, upgradeOk.ErrorMessage);
        Assert.Equal("v1.3.1", File.ReadAllText(Path.Combine(legacyTarget, "data", "marker.txt")));
        Assert.Equal("cli-1.3.1", File.ReadAllText(Path.Combine(legacyTarget, "galforge-cli.exe")));
        Assert.Equal("readme-1.3.1", File.ReadAllText(Path.Combine(legacyTarget, "README.txt")));
        Assert.Equal("user-data", File.ReadAllText(Path.Combine(legacyTarget, "keep-me.txt")));
        Assert.Empty(Directory.GetDirectories(legacyTarget, ".galforge-update-*"));
    }

    private static AppUpdateService CreateZipService(
        byte[] zipBytes,
        string installDir,
        string updatesDir,
        Func<string, CancellationToken, Task<bool>> verify) =>
        new(
            httpHandler: new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) }),
            currentVersion: new AppVersion(1, 1, 0),
            installDirectory: installDir,
            isPackagedInstall: true,
            updatesDirectory: updatesDir,
            verifyStagedExecutable: verify);

    private static UpdateManifest MakeManifest(string version, string downloadUrl, string sha256, long sizeBytes) =>
        new(1, version, $"v{version}", DateTimeOffset.UtcNow, "https://github.com/yundehuohua/GalForge/releases/tag/v" + version,
            ["Test note"], new UpdatePackageAsset($"GalForge-v{version}-win-x64.zip", downloadUrl, sha256, sizeBytes));

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web), Encoding.UTF8, "application/json")
        };

    private static AppVersion Parse(string raw)
    {
        Assert.True(AppVersion.TryParse(raw, out var v), raw);
        return v;
    }

    private static void CreateDesktopLayout(string root, string marker)
    {
        Directory.CreateDirectory(Path.Combine(root, "runtime"));
        Directory.CreateDirectory(Path.Combine(root, "data", "licenses"));
        File.WriteAllText(Path.Combine(root, "GalForge.exe"), marker);
        File.WriteAllText(Path.Combine(root, "runtime", "GalForge.App.dll"), marker);
        File.WriteAllText(Path.Combine(root, "runtime", "GalForge.App.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(root, "runtime", "GalForge.App.deps.json"), "{}");
        File.WriteAllText(Path.Combine(root, "runtime", "hostfxr.dll"), marker);
        File.WriteAllText(Path.Combine(root, "runtime", "coreclr.dll"), marker);
        File.WriteAllText(Path.Combine(root, "data", "schemes.builtin.json"), "{}");
        File.WriteAllText(Path.Combine(root, "data", "licenses", "LICENSE"), "MIT");
        File.WriteAllText(Path.Combine(root, "data", "licenses", "THIRD_PARTY_NOTICES.md"), "Notices");
        File.WriteAllText(Path.Combine(root, "data", "marker.txt"), marker);
    }

    private static byte[] CreateDesktopZip(bool wrapped, string marker, string? extraEntry = null, bool omitLicense = false)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            string prefix = wrapped ? "GalForge-v1.2.0-win-x64/" : "";
            AddEntry(archive, prefix + "GalForge.exe", marker);
            AddEntry(archive, prefix + "runtime/GalForge.App.dll", marker);
            AddEntry(archive, prefix + "runtime/GalForge.App.runtimeconfig.json", "{}");
            AddEntry(archive, prefix + "runtime/GalForge.App.deps.json", "{}");
            AddEntry(archive, prefix + "runtime/hostfxr.dll", marker);
            AddEntry(archive, prefix + "runtime/coreclr.dll", marker);
            AddEntry(archive, prefix + "data/schemes.builtin.json", "{}");
            if (!omitLicense)
                AddEntry(archive, prefix + "data/licenses/LICENSE", "MIT");
            AddEntry(archive, prefix + "data/licenses/THIRD_PARTY_NOTICES.md", "Notices");
            AddEntry(archive, prefix + "data/marker.txt", marker);
            if (extraEntry is not null)
                AddEntry(archive, extraEntry, "evil");
        }
        return ms.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GalForge.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("GalForge.sln not found.");
    }

    private sealed class MockHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("GalForge-UpdateTest-").FullName;
        public string CreateSub(string relative) => Directory.CreateDirectory(Path.Combine(Root, relative)).FullName;
        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }
}
