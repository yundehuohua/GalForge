using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Services;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly IAppUpdateService _updateService;
    private CancellationTokenSource? _updateCts;
    private UpdateManifest? _availableUpdateManifest;
    private PreparedUpdate? _preparedUpdate;
    private long _updateOpSeq;
    internal TimeSpan AutoCheckUpdateDelay { get; set; } = TimeSpan.FromSeconds(2);

    [ObservableProperty] private bool _autoCheckUpdates = true;
    [ObservableProperty] private string _skippedUpdateVersion = string.Empty;

    [ObservableProperty] private bool _isCheckingUpdates;
    [ObservableProperty] private bool _isDownloadingUpdate;
    [ObservableProperty] private bool _isUpdateReadyToInstall;
    [ObservableProperty] private bool _hasUpdateCandidate;

    [ObservableProperty] private string _availableUpdateVersionText = string.Empty;
    [ObservableProperty] private string _availableUpdateSizeText = string.Empty;
    [ObservableProperty] private string _availableUpdatePublishedText = string.Empty;
    [ObservableProperty] private string _availableUpdatePageUrl = AppUpdateService.DefaultReleasesPageUrl;
    public ObservableCollection<string> AvailableUpdateNotes { get; } = [];
    public bool HasAvailableUpdateNotes => AvailableUpdateNotes.Count > 0;

    [ObservableProperty] private string _updateStatusText = "尚未检查更新";
    [ObservableProperty] private bool? _updateStatusOk;
    [ObservableProperty] private double _updateProgressValue;
    [ObservableProperty] private bool _isUpdateProgressIndeterminate;

    [ObservableProperty] private bool _canApplyUpdateInPlace;
    [ObservableProperty] private string _updateInPlaceHint = string.Empty;
    public bool HasUpdateInPlaceWarning => HasUpdateCandidate && !CanApplyUpdateInPlace && !string.IsNullOrEmpty(UpdateInPlaceHint);

    public string CurrentAppVersionText => _updateService.CurrentVersion.DisplayTag;
    public bool IsUpdateBusy => IsCheckingUpdates || IsDownloadingUpdate;
    public bool ShowTopBarUpdateBadge =>
        HasUpdateCandidate &&
        !string.Equals(AvailableUpdateVersionText, SkippedUpdateVersion, StringComparison.OrdinalIgnoreCase);
    public string UpdateBadgeText => $"新版本 {AvailableUpdateVersionText}";
    public string VersionFooterText =>
        ShowTopBarUpdateBadge ? $"{CurrentAppVersionText} → {AvailableUpdateVersionText}" : CurrentAppVersionText;

    public bool ShowDownloadUpdateButton => HasUpdateCandidate && !IsUpdateReadyToInstall && !IsUpdateBusy;
    public bool ShowApplyUpdateButton => IsUpdateReadyToInstall && CanApplyUpdateInPlace && !IsUpdateBusy;
    public bool ShowOpenPreparedFolderButton => IsUpdateReadyToInstall && !CanApplyUpdateInPlace && !IsUpdateBusy;
    public bool ShowSkipUpdateButton => HasUpdateCandidate && !IsUpdateReadyToInstall && !IsUpdateBusy;

    public event EventHandler? RestartForUpdateRequested;

    partial void OnAutoCheckUpdatesChanged(bool value) => SaveSettings();

    partial void OnSkippedUpdateVersionChanged(string value)
    {
        OnPropertyChanged(nameof(ShowTopBarUpdateBadge));
        OnPropertyChanged(nameof(VersionFooterText));
        SaveSettings();
    }

    partial void OnIsCheckingUpdatesChanged(bool value) => NotifyUpdateState();
    partial void OnIsDownloadingUpdateChanged(bool value) => NotifyUpdateState();
    partial void OnIsUpdateReadyToInstallChanged(bool value) => NotifyUpdateState();
    partial void OnHasUpdateCandidateChanged(bool value) => NotifyUpdateState();
    partial void OnAvailableUpdateVersionTextChanged(string value) => NotifyUpdateState();
    partial void OnCanApplyUpdateInPlaceChanged(bool value) => NotifyUpdateState();
    partial void OnUpdateInPlaceHintChanged(string value) => OnPropertyChanged(nameof(HasUpdateInPlaceWarning));

    private void NotifyUpdateState()
    {
        OnPropertyChanged(nameof(IsUpdateBusy));
        OnPropertyChanged(nameof(ShowTopBarUpdateBadge));
        OnPropertyChanged(nameof(UpdateBadgeText));
        OnPropertyChanged(nameof(VersionFooterText));
        OnPropertyChanged(nameof(ShowDownloadUpdateButton));
        OnPropertyChanged(nameof(ShowApplyUpdateButton));
        OnPropertyChanged(nameof(ShowOpenPreparedFolderButton));
        OnPropertyChanged(nameof(ShowSkipUpdateButton));
        OnPropertyChanged(nameof(HasUpdateInPlaceWarning));
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
        DownloadUpdateCommand.NotifyCanExecuteChanged();
        ApplyPreparedUpdateCommand.NotifyCanExecuteChanged();
        CancelUpdateCommand.NotifyCanExecuteChanged();
        SkipAvailableUpdateCommand.NotifyCanExecuteChanged();
    }

    private bool CanCheckForUpdates() => !IsUpdateBusy && !IsClosing;
    private bool CanDownloadUpdate() =>
        HasUpdateCandidate && _availableUpdateManifest is not null && !IsUpdateReadyToInstall && !IsUpdateBusy && !IsClosing;
    private bool CanApplyPreparedUpdate() =>
        IsUpdateReadyToInstall && CanApplyUpdateInPlace && _preparedUpdate is not null && !IsUpdateBusy && !IsClosing;
    private bool CanCancelUpdate() => IsUpdateBusy;
    private bool CanSkipAvailableUpdate() => ShowSkipUpdateButton;

    public string? GetPreparedUpdateFolderPath() => _preparedUpdate?.StagingRoot;

    private async Task RunAutoUpdateCheckAsync(CancellationToken ct)
    {
        try
        {
            if (AutoCheckUpdateDelay > TimeSpan.Zero)
                await Task.Delay(AutoCheckUpdateDelay, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || IsClosing || IsUpdateBusy)
                return;

            if (global::Avalonia.Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            {
                await Dispatcher.UIThread.InvokeAsync(() => CheckForUpdatesCoreAsync(manual: false, ct));
            }
            else
            {
                await CheckForUpdatesCoreAsync(manual: false, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceInformation("Auto update check skipped: {0}", ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesAsync() => CheckForUpdatesCoreAsync(manual: true, _lifetime.Token);

    private async Task CheckForUpdatesCoreAsync(bool manual, CancellationToken outerCt)
    {
        if (IsUpdateBusy || IsClosing)
            return;

        long seq = Interlocked.Increment(ref _updateOpSeq);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        _updateCts = cts;
        IsCheckingUpdates = true;
        UpdateStatusOk = null;
        if (manual)
            UpdateStatusText = "正在检查更新…";

        try
        {
            var result = await _updateService.CheckForUpdateAsync(cts.Token);
            if (IsClosing || seq != Volatile.Read(ref _updateOpSeq))
                return;

            switch (result.Status)
            {
                case UpdateCheckStatus.UpdateAvailable when result.Manifest is { } manifest && result.LatestVersion is { } latest:
                {
                    string versionTag = string.IsNullOrWhiteSpace(manifest.Tag) ? latest.DisplayTag : manifest.Tag.Trim();
                    bool versionChanged = !string.Equals(AvailableUpdateVersionText, versionTag, StringComparison.OrdinalIgnoreCase);
                    if (versionChanged && _preparedUpdate is not null)
                    {
                        _updateService.CleanupStagedUpdate(_preparedUpdate);
                        _preparedUpdate = null;
                        IsUpdateReadyToInstall = false;
                    }

                    _availableUpdateManifest = manifest;
                    AvailableUpdateVersionText = versionTag;
                    AvailableUpdateSizeText = manifest.WinX64 is { SizeBytes: > 0 } asset ? FormatSize(asset.SizeBytes) : string.Empty;
                    AvailableUpdatePublishedText = manifest.PublishedAt is { } published
                        ? published.ToLocalTime().ToString("yyyy-MM-dd")
                        : string.Empty;
                    AvailableUpdatePageUrl = string.IsNullOrWhiteSpace(manifest.ReleasePageUrl)
                        ? AppUpdateService.DefaultReleasesPageUrl
                        : manifest.ReleasePageUrl;

                    AvailableUpdateNotes.Clear();
                    if (manifest.Notes is not null)
                    {
                        foreach (string note in manifest.Notes)
                        {
                            if (!string.IsNullOrWhiteSpace(note))
                                AvailableUpdateNotes.Add(note.Trim());
                        }
                    }
                    OnPropertyChanged(nameof(HasAvailableUpdateNotes));

                    CanApplyUpdateInPlace = _updateService.CanApplyInPlace;
                    UpdateInPlaceHint = _updateService.InPlaceUnavailableReason ?? string.Empty;
                    HasUpdateCandidate = true;
                    UpdateStatusOk = true;
                    UpdateStatusText = IsUpdateReadyToInstall
                        ? $"新版本 {versionTag} 已下载并校验完成"
                        : $"发现新版本 {versionTag}";
                    break;
                }

                case UpdateCheckStatus.UpToDate:
                {
                    if (_preparedUpdate is not null)
                    {
                        _updateService.CleanupStagedUpdate(_preparedUpdate);
                        _preparedUpdate = null;
                    }
                    _availableUpdateManifest = null;
                    IsUpdateReadyToInstall = false;
                    HasUpdateCandidate = false;
                    AvailableUpdateVersionText = string.Empty;
                    AvailableUpdateSizeText = string.Empty;
                    AvailableUpdatePublishedText = string.Empty;
                    AvailableUpdateNotes.Clear();
                    OnPropertyChanged(nameof(HasAvailableUpdateNotes));
                    if (manual)
                    {
                        UpdateStatusOk = true;
                        UpdateStatusText = $"当前已是最新版本（{CurrentAppVersionText}）";
                    }
                    break;
                }

                case UpdateCheckStatus.Failed:
                {
                    if (manual)
                    {
                        UpdateStatusOk = false;
                        UpdateStatusText = $"检查更新失败：{result.ErrorMessage ?? "未知错误"}";
                    }
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (manual && !IsClosing && seq == Volatile.Read(ref _updateOpSeq))
            {
                UpdateStatusOk = null;
                UpdateStatusText = "已取消检查更新";
            }
        }
        catch (Exception ex)
        {
            if (manual && !IsClosing && seq == Volatile.Read(ref _updateOpSeq))
            {
                UpdateStatusOk = false;
                UpdateStatusText = $"检查更新失败：{ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_updateCts, cts))
                _updateCts = null;
            if (seq == Volatile.Read(ref _updateOpSeq))
                IsCheckingUpdates = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanDownloadUpdate))]
    private async Task DownloadUpdateAsync()
    {
        if (!CanDownloadUpdate() || _availableUpdateManifest is not { } manifest)
            return;

        long seq = Interlocked.Increment(ref _updateOpSeq);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _updateCts = cts;
        IsDownloadingUpdate = true;
        IsUpdateReadyToInstall = false;
        UpdateProgressValue = 0;
        IsUpdateProgressIndeterminate = false;
        UpdateStatusOk = null;
        UpdateStatusText = "正在连接 GitHub 下载更新包…";

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (IsClosing || seq != Volatile.Read(ref _updateOpSeq))
                return;
            ApplyUpdateDownloadProgress(p);
        });

        try
        {
            if (_preparedUpdate is not null)
            {
                _updateService.CleanupStagedUpdate(_preparedUpdate);
                _preparedUpdate = null;
            }

            var prepared = await _updateService.DownloadAndPrepareAsync(manifest, progress, cts.Token);
            if (IsClosing || seq != Volatile.Read(ref _updateOpSeq))
            {
                _updateService.CleanupStagedUpdate(prepared);
                return;
            }

            _preparedUpdate = prepared;
            CanApplyUpdateInPlace = prepared.CanApplyInPlace;
            UpdateInPlaceHint = prepared.CannotApplyReason ?? string.Empty;
            IsUpdateReadyToInstall = true;
            UpdateProgressValue = 100;
            IsUpdateProgressIndeterminate = false;
            UpdateStatusOk = true;
            UpdateStatusText = prepared.CanApplyInPlace
                ? $"更新包 {prepared.Tag} 已下载并通过 SHA-256 校验与启动自检，可立即重启更新。"
                : $"更新包 {prepared.Tag} 已下载并校验完成。{prepared.CannotApplyReason}";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!IsClosing && seq == Volatile.Read(ref _updateOpSeq))
            {
                UpdateProgressValue = 0;
                IsUpdateProgressIndeterminate = false;
                UpdateStatusOk = null;
                UpdateStatusText = "已取消下载更新";
            }
        }
        catch (Exception ex)
        {
            if (!IsClosing && seq == Volatile.Read(ref _updateOpSeq))
            {
                UpdateProgressValue = 0;
                IsUpdateProgressIndeterminate = false;
                UpdateStatusOk = false;
                UpdateStatusText = $"下载或校验更新失败：{ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_updateCts, cts))
                _updateCts = null;
            if (seq == Volatile.Read(ref _updateOpSeq))
                IsDownloadingUpdate = false;
        }
    }

    private void ApplyUpdateDownloadProgress(UpdateDownloadProgress p)
    {
        switch (p.Stage)
        {
            case "downloading":
                IsUpdateProgressIndeterminate = p.TotalBytes is not > 0;
                UpdateProgressValue = p.Percent;
                UpdateStatusText = p.TotalBytes is > 0
                    ? $"正在下载更新包… {FormatSize(p.BytesReceived)} / {FormatSize(p.TotalBytes)} ({p.Percent:0}%)"
                    : $"正在下载更新包… {FormatSize(p.BytesReceived)}";
                break;
            case "verifying":
                IsUpdateProgressIndeterminate = true;
                UpdateStatusText = "正在校验 SHA-256 完整性…";
                break;
            case "extracting":
                IsUpdateProgressIndeterminate = true;
                UpdateStatusText = "正在安全解压更新包…";
                break;
            case "validating":
                IsUpdateProgressIndeterminate = true;
                UpdateStatusText = "正在执行新版本启动自检…";
                break;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelUpdate))]
    private void CancelUpdate() => _updateCts?.Cancel();

    [RelayCommand(CanExecute = nameof(CanSkipAvailableUpdate))]
    private void SkipAvailableUpdate()
    {
        if (string.IsNullOrWhiteSpace(AvailableUpdateVersionText))
            return;
        SkippedUpdateVersion = AvailableUpdateVersionText;
        UpdateStatusOk = null;
        UpdateStatusText = $"已跳过 {AvailableUpdateVersionText} 的启动提醒（仍可随时手动更新）";
    }

    [RelayCommand(CanExecute = nameof(CanApplyPreparedUpdate))]
    private async Task ApplyPreparedUpdateAsync()
    {
        if (!CanApplyPreparedUpdate() || _preparedUpdate is not { } prepared)
            return;

        if (IsStudioDirty || IsBusy)
        {
            string warning = (IsStudioDirty ? "立绘项目有未保存的修改。" : "") + (IsBusy ? "正在进行的任务将被取消。" : "");
            bool confirmed;
            try
            {
                confirmed = await ConfirmAsync("重启并更新", warning + "确定立即重启并安装更新吗？", "重启并更新");
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                UpdateStatusOk = false;
                UpdateStatusText = $"无法确认重启更新：{ex.Message}";
                return;
            }
            if (!confirmed)
                return;
        }

        if (IsClosing || _preparedUpdate is not { } currentPrepared)
            return;

        // Transfer ownership to the updater helper before marking closing so disposal keeps staging intact.
        _preparedUpdate = null;
        try
        {
            _updateService.LaunchInstallerAndHandOff(currentPrepared, Environment.ProcessId);
        }
        catch (Exception ex)
        {
            _preparedUpdate = currentPrepared;
            UpdateStatusOk = false;
            UpdateStatusText = $"启动更新安装程序失败：{ex.Message}";
            return;
        }

        MarkClosing();
        RestartForUpdateRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ReleaseUpdateResources()
    {
        Interlocked.Increment(ref _updateOpSeq);
        try { _updateCts?.Cancel(); } catch { }
        _updateCts = null;

        if (_preparedUpdate is { } prepared)
        {
            _preparedUpdate = null;
            _updateService.CleanupStagedUpdate(prepared);
        }
    }
}
