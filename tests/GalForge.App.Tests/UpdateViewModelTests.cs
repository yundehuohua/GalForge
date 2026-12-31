using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using GalForge.App.Dialogs;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Infrastructure.IO;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class UpdateViewModelTests(ViewModelHost host)
{
    [Fact]
    public async Task AutoCheckLeavesDispatcherResponsiveWhileHttpHandlerStarts()
    {
        using var handler = new SlowStartHandler();
        using var service = new AppUpdateService(httpHandler: handler);
        await host.Run(async (vm, _) =>
        {
            vm.AutoCheckUpdateDelay = TimeSpan.FromMilliseconds(10);
            await vm.InitializeAsync();
            Assert.True(await handler.DispatcherResponded.Task.WaitAsync(TimeSpan.FromSeconds(5)),
                "The UI dispatcher was blocked during HTTP startup.");
            await WaitUntilAsync(() => !vm.IsCheckingUpdates);
        }, updateService: service);
    }

    private sealed class SlowStartHandler : HttpMessageHandler
    {
        public TaskCompletionSource<bool> DispatcherResponded { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // Simulate synchronous proxy discovery before SendAsync returns its first task.
            var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(() => heartbeat.TrySetResult(), DispatcherPriority.Input);
            DispatcherResponded.TrySetResult(heartbeat.Task.Wait(TimeSpan.FromSeconds(2), ct));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }

    [Fact]
    public async Task ClosingDuringAutoCheckCancelsRequestAndCompletesShutdown()
    {
        using var handler = new PendingHandler();
        using var service = new AppUpdateService(httpHandler: handler);
        await host.Run(async (vm, _) =>
        {
            vm.AutoCheckUpdateDelay = TimeSpan.Zero;
            await vm.InitializeAsync();
            var token = await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(token.IsCancellationRequested);
            Assert.False(vm.HasUpdateCandidate);
        }, updateService: service);
    }

    private sealed class PendingHandler : HttpMessageHandler
    {
        public TaskCompletionSource<CancellationToken> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Started.TrySetResult(ct);
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        }
    }

    [Fact]
    public Task AutoCheckDiscoversUpdateAndSkipPersistsWithoutHidingManualCheck()
    {
        var fake = new FakeUpdateService(new AppVersion(1, 1, 0), canApplyInPlace: true)
        {
            CheckResult = NewUpdateResult("1.2.0")
        };

        return host.Run(async (vm, dir) =>
        {
            vm.AutoCheckUpdateDelay = TimeSpan.Zero;
            await vm.InitializeAsync();
            await WaitUntilAsync(() => vm.HasUpdateCandidate);

            Assert.True(vm.ShowTopBarUpdateBadge);
            Assert.Equal("v1.1.0 → v1.2.0", vm.VersionFooterText);

            vm.SkipAvailableUpdateCommand.Execute(null);
            Assert.False(vm.ShowTopBarUpdateBadge);
            Assert.Equal("v1.2.0", vm.SkippedUpdateVersion);

            await vm.CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.True(vm.HasUpdateCandidate);
            Assert.False(vm.ShowTopBarUpdateBadge);

            await vm.DisposeAsync();
            var saved = new AppSettingsStore(Path.Combine(dir, "settings.json")).Load();
            Assert.Equal("v1.2.0", saved.SkippedUpdateVersion);
        }, updateService: fake);
    }

    [Fact]
    public Task AutoCheckFailureIsSilent()
    {
        var fake = new FakeUpdateService(new AppVersion(1, 1, 0), canApplyInPlace: true)
        {
            CheckResult = new UpdateCheckResult(UpdateCheckStatus.Failed, new AppVersion(1, 1, 0), null, null, "offline")
        };

        return host.Run(async (vm, _) =>
        {
            vm.AutoCheckUpdateDelay = TimeSpan.Zero;
            await vm.InitializeAsync();
            await WaitUntilAsync(() => fake.CheckCalls > 0 && !vm.IsCheckingUpdates);

            Assert.False(vm.HasUpdateCandidate);
            Assert.Equal(0, vm.ErrorCount);
            Assert.Null(vm.UpdateStatusOk);
        }, updateService: fake);
    }

    [Fact]
    public Task DownloadAndApplyHonorsDirtyConfirmationAndTransfersStagingOwnership()
    {
        var fake = new FakeUpdateService(new AppVersion(1, 1, 0), canApplyInPlace: true)
        {
            CheckResult = NewUpdateResult("1.2.0")
        };

        return host.Run(async (vm, dir) =>
        {
            await vm.CheckForUpdatesCommand.ExecuteAsync(null);
            await vm.DownloadUpdateCommand.ExecuteAsync(null);
            Assert.True(vm.IsUpdateReadyToInstall);
            Assert.True(vm.ShowApplyUpdateButton);
            Assert.Equal(100, vm.UpdateProgressValue);

            vm.StudioTitle = "Unsaved";
            var prompt = new TestConfirmation(false);
            vm.InteractionService = prompt;
            bool restartRaised = false;
            vm.RestartForUpdateRequested += (_, _) => restartRaised = true;

            await vm.ApplyPreparedUpdateCommand.ExecuteAsync(null);
            Assert.False(restartRaised);
            Assert.False(vm.IsClosing);
            Assert.Equal(0, fake.LaunchCalls);
            Assert.Equal(0, fake.CleanupCalls);

            vm.InteractionService = new TestConfirmation(true);
            await vm.ApplyPreparedUpdateCommand.ExecuteAsync(null);
            Assert.True(restartRaised);
            Assert.True(vm.IsClosing);
            Assert.Equal(1, fake.LaunchCalls);

            await vm.DisposeAsync();
            Assert.Equal(0, fake.CleanupCalls);
        }, updateService: fake);
    }

    [Fact]
    public Task DisposeCleansUpDownloadedUpdateWhenNotApplied()
    {
        var fake = new FakeUpdateService(new AppVersion(1, 1, 0), canApplyInPlace: true)
        {
            CheckResult = NewUpdateResult("1.2.0")
        };

        return host.Run(async (vm, _) =>
        {
            await vm.CheckForUpdatesCommand.ExecuteAsync(null);
            await vm.DownloadUpdateCommand.ExecuteAsync(null);
            Assert.True(vm.IsUpdateReadyToInstall);

            await vm.DisposeAsync();
            Assert.Equal(1, fake.CleanupCalls);
        }, updateService: fake);
    }

    [Fact]
    public Task ReadOnlyInstallDisablesApplyAndShowsOpenFolderButton()
    {
        var fake = new FakeUpdateService(new AppVersion(1, 1, 0), canApplyInPlace: false)
        {
            CheckResult = NewUpdateResult("1.2.0")
        };

        return host.Run(async (vm, _) =>
        {
            await vm.CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.True(vm.HasUpdateInPlaceWarning);

            await vm.DownloadUpdateCommand.ExecuteAsync(null);
            Assert.True(vm.IsUpdateReadyToInstall);
            Assert.False(vm.ShowApplyUpdateButton);
            Assert.True(vm.ShowOpenPreparedFolderButton);
            Assert.False(vm.ApplyPreparedUpdateCommand.CanExecute(null));
        }, updateService: fake);
    }

    private static UpdateCheckResult NewUpdateResult(string version)
    {
        AppVersion.TryParse(version, out var parsed);
        var manifest = new UpdateManifest(
            1, version, $"v{version}", new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero),
            "https://github.com/yundehuohua/GalForge/releases/tag/v" + version,
            ["新增应用内更新检查"],
            new UpdatePackageAsset($"GalForge-v{version}-win-x64.zip",
                $"https://github.com/yundehuohua/GalForge/releases/download/v{version}/GalForge-v{version}-win-x64.zip",
                new string('A', 64), 1024));
        return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, new AppVersion(1, 1, 0), parsed, manifest);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate())
            await Task.Delay(10, cts.Token);
    }

    internal sealed class FakeUpdateService(AppVersion current, bool canApplyInPlace) : IAppUpdateService
    {
        public AppVersion CurrentVersion => current;
        public bool CanApplyInPlace => canApplyInPlace;
        public string? InPlaceUnavailableReason => canApplyInPlace ? null : "只读目录";
        public string ManifestUrl => AppUpdateService.DefaultManifestUrl;
        public required UpdateCheckResult CheckResult { get; init; }
        public int CheckCalls { get; private set; }
        public int LaunchCalls { get; private set; }
        public int CleanupCalls { get; private set; }

        public Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
        {
            CheckCalls++;
            return Task.FromResult(CheckResult);
        }

        public Task<PreparedUpdate> DownloadAndPrepareAsync(
            UpdateManifest manifest,
            IProgress<UpdateDownloadProgress>? progress = null,
            CancellationToken ct = default)
        {
            progress?.Report(new UpdateDownloadProgress("downloading", 512, 1024, 50));
            progress?.Report(new UpdateDownloadProgress("verifying", 1024, 1024, 100));
            string staging = Path.Combine(Path.GetTempPath(), "GalForge-FakeStage");
            return Task.FromResult(new PreparedUpdate(
                new AppVersion(1, 2, 0),
                "v1.2.0",
                Path.Combine(staging, "package.zip"),
                staging,
                staging,
                Path.Combine(Path.GetTempPath(), "GalForge-FakeTarget"),
                canApplyInPlace,
                InPlaceUnavailableReason));
        }

        public void LaunchInstallerAndHandOff(PreparedUpdate prepared, int currentProcessId) => LaunchCalls++;
        public void CleanupStagedUpdate(PreparedUpdate? prepared) => CleanupCalls++;
    }
}

[Collection("HeadlessUi")]
public sealed class UpdateDialogUiTests(HeadlessAppFixture host)
{
    [Fact]
    public Task UpdateDialogAndMainWindowButtonsBindUpdateState() => host.RunAsync(async (window, origVm, services, dir) =>
    {
        var fake = new UpdateViewModelTests.FakeUpdateService(new AppVersion(1, 1, 0), canApplyInPlace: true)
        {
            CheckResult = new UpdateCheckResult(
                UpdateCheckStatus.UpdateAvailable,
                new AppVersion(1, 1, 0),
                new AppVersion(1, 2, 0),
                new UpdateManifest(
                    1, "1.2.0", "v1.2.0", DateTimeOffset.UtcNow,
                    "https://github.com/yundehuohua/GalForge/releases/tag/v1.2.0",
                    ["修复已知问题并提升性能"],
                    new UpdatePackageAsset("GalForge-v1.2.0-win-x64.zip",
                        "https://github.com/yundehuohua/GalForge/releases/download/v1.2.0/GalForge-v1.2.0-win-x64.zip",
                        new string('B', 64), 2048)))
        };

        await using var updateVm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(
            services,
            new RecentPathsStore(Path.Combine(dir, "u-recent.json")),
            new AppSettingsStore(Path.Combine(dir, "u-settings.json")),
            fake);

        var badgeButton = window.FindControl<Button>("UpdateBadgeButton")!;
        var versionButton = window.FindControl<Button>("VersionUpdateButton")!;

        try
        {
            window.DataContext = updateVm;
            HeadlessAppFixture.Layout(window);
            Assert.False(badgeButton.IsVisible);
            Assert.True(versionButton.IsEffectivelyVisible);

            await updateVm.CheckForUpdatesCommand.ExecuteAsync(null);
            HeadlessAppFixture.Layout(window);
            Assert.True(badgeButton.IsVisible);
            Assert.Equal("v1.1.0 → v1.2.0", updateVm.VersionFooterText);

            var dialog = new UpdateDialog { DataContext = updateVm };
            var closed = dialog.ShowDialog(window);
            try
            {
                HeadlessAppFixture.Layout(dialog);
                var notes = dialog.FindControl<ItemsControl>("NotesList")!;
                Assert.Equal(1, notes.ItemCount);
                var download = dialog.FindControl<Button>("DownloadUpdateButton")!;
                Assert.True(download.IsVisible);
                Assert.True(download.IsEffectivelyEnabled);
            }
            finally { dialog.Close(); }
            await closed;
        }
        finally
        {
            window.DataContext = origVm;
            HeadlessAppFixture.Layout(window);
        }
    });
}
