using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using GalForge.Infrastructure.IO;

namespace GalForge.App.Services;

public sealed class AppUpdateService : IAppUpdateService, IDisposable
{
    public const string DefaultManifestUrl = "https://raw.githubusercontent.com/yundehuohua/GalForge/main/latest.json";
    public const string DefaultReleasesPageUrl = "https://github.com/yundehuohua/GalForge/releases";

    public const int MaxManifestBytes = 256 * 1024;
    public const long MaxPackageBytes = 512L * 1024 * 1024;
    public const long MaxExtractedBytes = 1024L * 1024 * 1024;
    public const int MaxExtractedEntries = 4096;
    private const int MaxRedirects = 5;
    private const int CopyBufferSize = 80 * 1024;
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StaleStageAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan SelfCheckTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _installDirectory;
    private readonly bool _isPackagedInstall;
    private readonly string _updatesDirectory;
    private readonly Func<string, CancellationToken, Task<bool>> _verifyStagedExecutable;

    public AppVersion CurrentVersion { get; }
    public string ManifestUrl { get; }
    public bool CanApplyInPlace { get; }
    public string? InPlaceUnavailableReason { get; }

    public AppUpdateService(
        HttpMessageHandler? httpHandler = null,
        AppVersion? currentVersion = null,
        string? manifestUrl = null,
        string? installDirectory = null,
        bool? isPackagedInstall = null,
        string? updatesDirectory = null,
        Func<string, CancellationToken, Task<bool>>? verifyStagedExecutable = null)
    {
        CurrentVersion = currentVersion ?? AppVersion.GetCurrent();
        ManifestUrl = ResolveManifestUrl(manifestUrl);
        _installDirectory = Path.GetFullPath(installDirectory ?? GalForgePaths.InstallationDirectory);
        _isPackagedInstall = isPackagedInstall ?? GalForgePaths.IsPackagedDesktopInstall;
        _updatesDirectory = Path.GetFullPath(updatesDirectory ?? GalForgePaths.UpdatesDirectory);
        _verifyStagedExecutable = verifyStagedExecutable ?? DefaultVerifyStagedExecutableAsync;

        if (!_isPackagedInstall)
        {
            CanApplyInPlace = false;
            InPlaceUnavailableReason = "当前不是独立发布的桌面版目录（例如从源码运行），无法自动替换程序文件；可下载更新包或前往 Release 页面手动更新。";
        }
        else
        {
            CanApplyInPlace = true;
            InPlaceUnavailableReason = null;
        }

        if (httpHandler is not null)
        {
            _http = new HttpClient(httpHandler, disposeHandler: false);
            _ownsHttp = true;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            _http = new HttpClient(handler, disposeHandler: true);
            _ownsHttp = true;
        }

        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.Clear();
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GalForge", CurrentVersion.ToString()));
    }

    public static bool IsTrustedDownloadUri(Uri uri, bool isRedirect = false)
    {
        if (!uri.IsAbsoluteUri ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.IsLoopback)
        {
            return false;
        }

        if (isRedirect)
        {
            return uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                   uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsolutePath.StartsWith("/yundehuohua/GalForge/releases/download/", StringComparison.OrdinalIgnoreCase);
        }

        return uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("github-releases.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTrustedReleasePageUri(Uri uri) =>
        uri.IsAbsoluteUri &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        !uri.IsLoopback &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith("/yundehuohua/GalForge/releases", StringComparison.OrdinalIgnoreCase);

    public static bool ValidateManifest(UpdateManifest? manifest, out AppVersion parsedVersion, out string error)
    {
        parsedVersion = default;
        if (manifest is null)
        {
            error = "更新清单为空。";
            return false;
        }

        if (manifest.SchemaVersion != 1)
        {
            error = $"不支持的更新清单版本：{manifest.SchemaVersion}。";
            return false;
        }

        if (!AppVersion.TryParse(manifest.Version, out parsedVersion))
        {
            error = $"更新清单中的版本号无效：{manifest.Version}。";
            return false;
        }

        if (manifest.WinX64 is not { } asset)
        {
            error = "更新清单缺少 Windows x64 安装包信息。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(asset.FileName) ||
            !asset.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            asset.FileName.Contains('/') || asset.FileName.Contains('\\') ||
            asset.FileName.Contains(':') || asset.FileName.Contains("..", StringComparison.Ordinal) ||
            asset.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !string.Equals(asset.FileName, Path.GetFileName(asset.FileName), StringComparison.Ordinal))
        {
            error = "更新包文件名不合法。";
            return false;
        }

        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var downloadUri) ||
            !IsTrustedDownloadUri(downloadUri, isRedirect: false))
        {
            error = "更新包下载地址不在受信任的 GitHub HTTPS 域名白名单内。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(asset.Sha256) ||
            asset.Sha256.Length != 64 ||
            !IsAllAsciiHex(asset.Sha256))
        {
            error = "更新包 SHA-256 校验值格式无效。";
            return false;
        }

        if (asset.SizeBytes < 0 || asset.SizeBytes > MaxPackageBytes)
        {
            error = "更新包声明大小超出允许范围。";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        if (!Uri.TryCreate(ManifestUrl, UriKind.Absolute, out var manifestUri) ||
            !string.Equals(manifestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(manifestUri.UserInfo))
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, null, null, "更新清单地址无效（必须为 HTTPS）。");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ManifestTimeout);

        try
        {
            using var response = await SendWithValidatedRedirectsAsync(
                manifestUri, isDownload: false, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    CurrentVersion,
                    null,
                    null,
                    $"服务器返回 {(int)response.StatusCode} {response.ReasonPhrase}");
            }

            if (response.Content.Headers.ContentLength is > MaxManifestBytes)
                throw new InvalidDataException("更新清单超过允许的大小限制。");

            byte[] payload = await ReadBoundedBytesAsync(response.Content, MaxManifestBytes, timeoutCts.Token)
                .ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(payload, JsonSerializerOptions.Web);

            if (!ValidateManifest(manifest, out var latestVersion, out string error))
                throw new InvalidDataException(error);

            string safePageUrl = DefaultReleasesPageUrl;
            if (!string.IsNullOrWhiteSpace(manifest!.ReleasePageUrl) &&
                Uri.TryCreate(manifest.ReleasePageUrl, UriKind.Absolute, out var pageUri) &&
                IsTrustedReleasePageUri(pageUri))
            {
                safePageUrl = pageUri.AbsoluteUri;
            }

            var normalized = manifest with { ReleasePageUrl = safePageUrl };
            var status = latestVersion.CompareTo(CurrentVersion) > 0
                ? UpdateCheckStatus.UpdateAvailable
                : UpdateCheckStatus.UpToDate;

            return new UpdateCheckResult(status, CurrentVersion, latestVersion, normalized);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, null, null, "检查更新超时。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, null, null, ex.Message);
        }
    }

    public async Task<PreparedUpdate> DownloadAndPrepareAsync(
        UpdateManifest manifest,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!ValidateManifest(manifest, out var latestVersion, out string validationError))
            throw new InvalidDataException(validationError);

        var asset = manifest.WinX64!;
        var downloadUri = new Uri(asset.DownloadUrl, UriKind.Absolute);
        CleanupStaleStagingDirectories();

        Directory.CreateDirectory(_updatesDirectory);
        string stagingRoot = Path.Combine(_updatesDirectory, $"stage-{latestVersion}-{Guid.NewGuid():N}");
        string zipPath = Path.Combine(stagingRoot, "package.zip");
        string extractedDir = Path.Combine(stagingRoot, "extracted");
        Directory.CreateDirectory(stagingRoot);

        try
        {
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(DownloadTimeout);
                using var response = await SendWithValidatedRedirectsAsync(
                    downloadUri, isDownload: true, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                long? expectedTotal = asset.SizeBytes > 0 ? asset.SizeBytes : response.Content.Headers.ContentLength;
                if (expectedTotal is > MaxPackageBytes)
                    throw new InvalidDataException("更新包大小超出允许范围。");

                await using var netStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token)
                    .ConfigureAwait(false);
                await using var outFile = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    CopyBufferSize, useAsync: true);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                byte[] buffer = new byte[CopyBufferSize];
                long received = 0;
                long lastReportedBytes = 0;
                long lastReportTicks = Stopwatch.GetTimestamp();

                progress?.Report(new UpdateDownloadProgress("downloading", 0, expectedTotal, 0));

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    received += read;
                    if (received > MaxPackageBytes)
                        throw new InvalidDataException("下载的更新包超出允许的最大体积。");

                    hasher.AppendData(buffer, 0, read);
                    await outFile.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);

                    long now = Stopwatch.GetTimestamp();
                    if (received - lastReportedBytes >= 128 * 1024 ||
                        Stopwatch.GetElapsedTime(lastReportTicks, now) >= TimeSpan.FromMilliseconds(50))
                    {
                        double pct = expectedTotal is > 0 ? Math.Clamp(received * 100.0 / expectedTotal.Value, 0, 100) : 0;
                        progress?.Report(new UpdateDownloadProgress("downloading", received, expectedTotal, pct));
                        lastReportedBytes = received;
                        lastReportTicks = now;
                    }
                }

                await outFile.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

                if (asset.SizeBytes > 0 && received != asset.SizeBytes)
                    throw new InvalidDataException($"下载大小与清单不符（预期 {asset.SizeBytes} 字节，实际 {received} 字节）。");

                progress?.Report(new UpdateDownloadProgress("verifying", received, expectedTotal, 100));
                string actualSha = Convert.ToHexString(hasher.GetHashAndReset());
                if (!string.Equals(actualSha, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新包 SHA-256 校验失败，已自动丢弃下载文件。");
            }

            ct.ThrowIfCancellationRequested();
            progress?.Report(new UpdateDownloadProgress("extracting", 0, null, 100));
            ExtractZipSafely(zipPath, extractedDir, ct);

            string payloadRoot = LocatePayloadRoot(extractedDir);

            progress?.Report(new UpdateDownloadProgress("validating", 0, null, 100));
            string stagedExe = Path.Combine(payloadRoot, "GalForge.exe");
            bool verified = await _verifyStagedExecutable(stagedExe, ct).ConfigureAwait(false);
            if (!verified)
                throw new InvalidOperationException("新版本程序启动自检（--check-install）未通过，已放弃更新。");

            var (canApply, reason) = EvaluateInstallDirectoryWritability();
            string tag = string.IsNullOrWhiteSpace(manifest.Tag) ? latestVersion.DisplayTag : manifest.Tag.Trim();

            return new PreparedUpdate(
                latestVersion,
                tag,
                zipPath,
                stagingRoot,
                payloadRoot,
                _installDirectory,
                canApply,
                reason);
        }
        catch
        {
            AppUpdateApplier.TryDeleteAllowedUpdateDirectory(stagingRoot, _updatesDirectory);
            throw;
        }
    }

    public void LaunchInstallerAndHandOff(PreparedUpdate prepared, int currentProcessId)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (!prepared.CanApplyInPlace)
            throw new InvalidOperationException(prepared.CannotApplyReason ?? "当前目录无法执行应用内自动替换。");

        string helperExe = Path.Combine(prepared.PayloadRoot, "GalForge.exe");
        if (!File.Exists(helperExe))
            throw new FileNotFoundException("暂存的新版本程序不存在。", helperExe);

        var startInfo = new ProcessStartInfo(helperExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = prepared.PayloadRoot
        };
        startInfo.ArgumentList.Add("--apply-update");
        startInfo.ArgumentList.Add("--pid");
        startInfo.ArgumentList.Add(currentProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--source");
        startInfo.ArgumentList.Add(prepared.PayloadRoot);
        startInfo.ArgumentList.Add("--target");
        startInfo.ArgumentList.Add(prepared.TargetInstallDirectory);
        startInfo.ArgumentList.Add("--cleanup-dir");
        startInfo.ArgumentList.Add(prepared.StagingRoot);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动更新安装辅助进程。");
    }

    public void CleanupStagedUpdate(PreparedUpdate? prepared)
    {
        if (prepared is null)
            return;
        AppUpdateApplier.TryDeleteAllowedUpdateDirectory(prepared.StagingRoot, _updatesDirectory);
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }

    private (bool CanApply, string? Reason) EvaluateInstallDirectoryWritability()
    {
        if (!_isPackagedInstall)
            return (false, InPlaceUnavailableReason);

        string probePath = Path.Combine(_installDirectory, $".galforge-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }
            File.Delete(probePath);
            return (true, null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            try { if (File.Exists(probePath)) File.Delete(probePath); } catch { }
            return (false, "当前程序目录没有写入权限（例如位于 Program Files），无法自动替换；请打开更新包目录或前往 Release 页面手动替换。");
        }
    }

    private void CleanupStaleStagingDirectories()
    {
        try
        {
            if (!Directory.Exists(_updatesDirectory))
                return;

            DateTime cutoff = DateTime.UtcNow - StaleStageAge;
            foreach (var dir in Directory.EnumerateDirectories(_updatesDirectory, "stage-*"))
            {
                try
                {
                    if (Directory.GetCreationTimeUtc(dir) < cutoff)
                        AppUpdateApplier.TryDeleteAllowedUpdateDirectory(dir, _updatesDirectory);
                }
                catch { }
            }
        }
        catch { }
    }

    private async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        Uri initialUri,
        bool isDownload,
        HttpCompletionOption completion,
        CancellationToken ct)
    {
        Uri current = initialUri;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await _http.SendAsync(request, completion, ct).ConfigureAwait(false);

            if (!IsRedirectStatus(response.StatusCode))
                return response;

            Uri? location = response.Headers.Location;
            response.Dispose();

            if (location is null)
                throw new InvalidDataException("更新服务器返回了无效的重定向响应。");

            if (hop == MaxRedirects)
                throw new InvalidDataException("更新请求重定向次数过多。");

            Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
            bool trusted = isDownload
                ? IsTrustedDownloadUri(next, isRedirect: true)
                : IsTrustedManifestRedirectUri(next);
            if (!trusted)
                throw new InvalidDataException("重定向目标不在受信任的 GitHub HTTPS 域名内。");

            current = next;
        }

        throw new InvalidDataException("更新请求重定向次数过多。");
    }

    private static bool IsTrustedManifestRedirectUri(Uri uri) =>
        uri.IsAbsoluteUri &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        !uri.IsLoopback &&
        (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    private static bool IsRedirectStatus(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            if (ms.Length + read > maxBytes)
                throw new InvalidDataException("更新清单超过允许的大小限制。");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static void ExtractZipSafely(string zipPath, string destinationDir, CancellationToken ct)
    {
        Directory.CreateDirectory(destinationDir);
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDir));
        string rootWithSep = rootFull + Path.DirectorySeparatorChar;

        long totalExtracted = 0;
        int entryCount = 0;
        byte[] buffer = new byte[CopyBufferSize];

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            entryCount++;
            if (entryCount > MaxExtractedEntries)
                throw new InvalidDataException("更新包内文件数量超出限制。");

            // Reject UNIX symlinks embedded in zip entries.
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException($"更新包包含禁止的符号链接条目：{entry.FullName}");

            string rawName = entry.FullName.Replace('\\', '/');
            if (rawName.Length == 0 || rawName.StartsWith('/') || rawName.Contains(':'))
                throw new InvalidDataException($"更新包包含非法路径：{entry.FullName}");

            bool isDirectory = rawName.EndsWith('/');
            string trimmed = isDirectory ? rawName.TrimEnd('/') : rawName;
            if (trimmed.Length == 0)
                continue;

            string[] segments = trimmed.Split('/');
            foreach (string seg in segments)
            {
                if (seg.Length == 0 || seg is "." or ".." || seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException($"更新包包含非法路径段：{entry.FullName}");
            }

            string targetPath = Path.GetFullPath(Path.Combine(rootFull, Path.Combine(segments)));
            if (!targetPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"更新包条目越界：{entry.FullName}");

            if (isDirectory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            if (entry.Length < 0 || totalExtracted + entry.Length > MaxExtractedBytes)
                throw new InvalidDataException("更新包解压体积超出允许上限。");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var entryStream = entry.Open();
            using var outStream = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = entryStream.Read(buffer, 0, buffer.Length);
                if (read == 0)
                    break;
                totalExtracted += read;
                if (totalExtracted > MaxExtractedBytes)
                    throw new InvalidDataException("更新包解压体积超出允许上限。");
                outStream.Write(buffer, 0, read);
            }
        }
    }

    private static string LocatePayloadRoot(string extractedDir)
    {
        if (AppUpdateApplier.HasValidDesktopLayout(extractedDir))
            return extractedDir;

        var topDirs = Directory.GetDirectories(extractedDir);
        var topFiles = Directory.GetFiles(extractedDir);
        if (topFiles.Length == 0 && topDirs.Length == 1 && AppUpdateApplier.HasValidDesktopLayout(topDirs[0]))
            return topDirs[0];

        throw new InvalidDataException("更新包目录结构不完整，缺少必要程序文件。");
    }

    private static async Task<bool> DefaultVerifyStagedExecutableAsync(string exePath, CancellationToken ct)
    {
        if (!File.Exists(exePath))
            return false;

        var psi = new ProcessStartInfo(exePath)
        {
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--check-install");
        psi.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";

        using var process = Process.Start(psi);
        if (process is null)
            return false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SelfCheckTimeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested)
                throw;
            return false;
        }
    }

    private static string ResolveManifestUrl(string? explicitUrl)
    {
        if (!string.IsNullOrWhiteSpace(explicitUrl))
            return explicitUrl.Trim();

        string? env = Environment.GetEnvironmentVariable("GALFORGE_UPDATE_MANIFEST_URL");
        if (!string.IsNullOrWhiteSpace(env) &&
            Uri.TryCreate(env.Trim(), UriKind.Absolute, out var envUri) &&
            string.Equals(envUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(envUri.UserInfo))
        {
            return envUri.AbsoluteUri;
        }

        return DefaultManifestUrl;
    }

    private static bool IsAllAsciiHex(string value)
    {
        foreach (char ch in value)
        {
            if (!char.IsAsciiHexDigit(ch))
                return false;
        }
        return value.Length > 0;
    }
}
