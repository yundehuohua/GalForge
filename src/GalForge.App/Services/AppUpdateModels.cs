namespace GalForge.App.Services;

public sealed record UpdatePackageAsset(
    string FileName,
    string DownloadUrl,
    string Sha256,
    long SizeBytes);

public sealed record UpdateManifest(
    int SchemaVersion,
    string Version,
    string? Tag,
    DateTimeOffset? PublishedAt,
    string? ReleasePageUrl,
    IReadOnlyList<string>? Notes,
    UpdatePackageAsset? WinX64);

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    AppVersion CurrentVersion,
    AppVersion? LatestVersion,
    UpdateManifest? Manifest,
    string? ErrorMessage = null);

public sealed record UpdateDownloadProgress(
    string Stage,
    long BytesReceived,
    long? TotalBytes,
    double Percent);

public sealed record PreparedUpdate(
    AppVersion Version,
    string Tag,
    string ZipPath,
    string StagingRoot,
    string PayloadRoot,
    string TargetInstallDirectory,
    bool CanApplyInPlace,
    string? CannotApplyReason);

public interface IAppUpdateService
{
    AppVersion CurrentVersion { get; }
    bool CanApplyInPlace { get; }
    string? InPlaceUnavailableReason { get; }
    string ManifestUrl { get; }

    Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default);

    Task<PreparedUpdate> DownloadAndPrepareAsync(
        UpdateManifest manifest,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default);

    void LaunchInstallerAndHandOff(PreparedUpdate prepared, int currentProcessId);

    void CleanupStagedUpdate(PreparedUpdate? prepared);
}

public sealed class NullAppUpdateService : IAppUpdateService
{
    public static readonly NullAppUpdateService Instance = new();

    private NullAppUpdateService() { }

    public AppVersion CurrentVersion => AppVersion.GetCurrent();
    public bool CanApplyInPlace => false;
    public string? InPlaceUnavailableReason => "当前环境未启用应用内更新。";
    public string ManifestUrl => AppUpdateService.DefaultManifestUrl;

    public Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default) =>
        Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.UpToDate, CurrentVersion, CurrentVersion, null));

    public Task<PreparedUpdate> DownloadAndPrepareAsync(
        UpdateManifest manifest,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default) =>
        throw new NotSupportedException("当前环境未启用应用内更新。");

    public void LaunchInstallerAndHandOff(PreparedUpdate prepared, int currentProcessId) =>
        throw new NotSupportedException("当前环境未启用应用内更新。");

    public void CleanupStagedUpdate(PreparedUpdate? prepared) { }
}
