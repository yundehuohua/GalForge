using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.Studio;
using GalForge.Infrastructure.Catalog;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.App.Tests;

[CollectionDefinition("ViewModels", DisableParallelization = true)]
public sealed class ViewModelCollection : ICollectionFixture<ViewModelHost>;

public sealed class ViewModelHost : IDisposable
{
    public static AppBuilder BuildAvaloniaApp() => HeadlessAppFixture.ClaimUiDispatcherFirst(
        AppBuilder.Configure<global::Avalonia.Application>()
            .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }));

    private readonly HeadlessUnitTestSession _session = HeadlessUnitTestSession.StartNew(typeof(ViewModelHost));

    public Task Run(Func<MainWindowViewModel, string, Task> test, IExternalToolRunner? runner = null,
        ISpriteCompositor? compositor = null, Action<FormatRegistry>? configure = null,
        IAppUpdateService? updateService = null) => HeadlessAppFixture.DispatchWithBootstrapRetryAsync(_session, async () =>
    {
        var dir = Directory.CreateTempSubdirectory("GalForge-VM-");
        try
        {
            string path = dir.FullName;
            var services = new ServiceCollection().AddGalForge()
                .AddSingleton<ISchemeCatalog>(new JsonSchemeCatalog(userOverridesPath: Path.Combine(path, "overrides.json")));
            if (runner is not null) services.AddSingleton(runner);
            if (compositor is not null) services.AddSingleton(compositor);
            using var provider = services.BuildServiceProvider();
            configure?.Invoke(provider.GetRequiredService<FormatRegistry>());
            await using (var vm = updateService is null
                ? ActivatorUtilities.CreateInstance<MainWindowViewModel>(provider,
                    new RecentPathsStore(Path.Combine(path, "recent.json")), new AppSettingsStore(Path.Combine(path, "settings.json")))
                : ActivatorUtilities.CreateInstance<MainWindowViewModel>(provider,
                    new RecentPathsStore(Path.Combine(path, "recent.json")), new AppSettingsStore(Path.Combine(path, "settings.json")),
                    updateService))
            {
                await vm.LoadSettingsAsync();
                await test(vm, path);
            }
            Dispatcher.UIThread.RunJobs();
        }
        finally { dir.Delete(true); }
    });

    public static async Task WaitForPreview(MainWindowViewModel vm)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (vm.InspectorState == InspectorState.Loading) await Task.Delay(5, timeout.Token);
    }

    public void Dispose() => _session.Dispose();
}

internal sealed class TestConfirmation(bool result) : IUserInteractionService
{
    public int Count { get; private set; }
    public TaskCompletionSource<bool>? Pending { get; set; }
    public Task<bool> ConfirmAsync(string title, string message, string confirmText, CancellationToken cancellationToken = default)
    {
        Count++;
        return Pending?.Task ?? Task.FromResult(result);
    }
}

[Collection("ViewModels")]
public sealed class ViewModelLifecycleTests(ViewModelHost host)
{
    [Fact]
    public Task ClosingSharesPromptAndCanRetryAfterDecline() => host.Run(async (vm, _) =>
    {
        vm.StudioTitle = "Edited";
        var prompt = new TestConfirmation(true) { Pending = new() };
        vm.InteractionService = prompt;
        var first = vm.ConfirmCanCloseWindowAsync();
        Assert.Same(first, vm.ConfirmCanCloseWindowAsync());
        prompt.Pending.SetResult(false);
        Assert.False(await first);
        Assert.True(vm.CanOpenRoot);
        prompt.Pending = null;
        Assert.True(await vm.ConfirmCanCloseWindowAsync());
        Assert.True(vm.IsClosing);
        Assert.False(vm.CanOpenRoot);
        Assert.True(await vm.ConfirmCanCloseWindowAsync());
        Assert.Equal(2, prompt.Count);
    });

    [Fact]
    public Task OffThreadDisposeClearsBitmapOnUiThreadAndFlushesSettings() => host.Run(async (vm, dir) =>
    {
        string file = Path.Combine(dir, "art.png");
        await File.WriteAllBytesAsync(file, StandardImagePreviewTests.CreatePngBytes(4, 4));
        Assert.True(await vm.OpenPathAsync(file));
        await ViewModelHost.WaitForPreview(vm);
        Assert.NotNull(vm.PreviewBitmap);
        bool onUi = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.PreviewBitmap)) onUi = Dispatcher.UIThread.CheckAccess();
        };
        vm.ToggleThemeCommand.Execute(null);
        vm.ToggleRailExpandedCommand.Execute(null);
        await Task.WhenAll(Task.Run(async () => await vm.DisposeAsync()), Task.Run(async () => await vm.DisposeAsync()));
        Assert.True(onUi);
        Assert.Null(vm.PreviewBitmap);
        var saved = new AppSettingsStore(Path.Combine(dir, "settings.json")).Load();
        Assert.False(saved.IsDarkTheme);
        Assert.True(saved.IsRailExpanded);
    });
}
