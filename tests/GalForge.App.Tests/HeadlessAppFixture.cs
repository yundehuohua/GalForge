using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using GalForge.App.Audio;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Application;
using Microsoft.Extensions.DependencyInjection;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace GalForge.App.Tests;

[CollectionDefinition("HeadlessUi", DisableParallelization = true)]
public sealed class HeadlessUiCollection : ICollectionFixture<HeadlessAppFixture>;

public sealed class HeadlessAppFixture : IDisposable
{
    public static AppBuilder BuildAvaloniaApp() => ClaimUiDispatcherFirst(
        AppBuilder.Configure<App>()
            .WithInterFont()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }));

    internal static AppBuilder ClaimUiDispatcherFirst(AppBuilder builder)
    {
        var runtime = builder.RuntimePlatformServicesInitializer
            ?? throw new InvalidOperationException("Avalonia runtime platform initializer is not configured.");
        return builder.UseRuntimePlatformSubsystem(() =>
        {
            Dispatcher.UIThread.VerifyAccess();
            runtime();
        }, builder.RuntimePlatformServicesName ?? string.Empty);
    }

    internal static async Task DispatchWithBootstrapRetryAsync(HeadlessUnitTestSession session, Func<Task> action)
    {
        const int maxBootstrapAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            bool entered = false;
            try
            {
                await session.Dispatch<int>(async () =>
                {
                    entered = true;
                    await action();
                    return 0;
                }, CancellationToken.None);
                return;
            }
            catch (InvalidOperationException ex) when (!entered && attempt < maxBootstrapAttempts && IsHeadlessBootstrapRace(ex))
            {
                await Task.Delay(10);
            }
        }
    }

    private static bool IsHeadlessBootstrapRace(InvalidOperationException ex) =>
        ex.StackTrace is { } trace &&
        trace.Contains("EnsureIsolatedApplication", StringComparison.Ordinal) &&
        trace.Contains("Dispatcher.VerifyAccess", StringComparison.Ordinal);

    public Task DispatchAsync(Func<Task> action) => DispatchWithBootstrapRetryAsync(Session, action);

    public HeadlessUnitTestSession Session { get; }

    public HeadlessAppFixture()
    {
        GalForgeServices.EnsureCodePagesRegistered();
        Session = HeadlessUnitTestSession.StartNew(typeof(HeadlessAppFixture));
    }

    public void Dispose() => Session.Dispose();

    public Task RunAsync(Action<MainWindow, MainWindowViewModel, ServiceProvider, string> body, double width = 1360, double height = 860) =>
        RunAsync((window, vm, services, dir) =>
        {
            body(window, vm, services, dir);
            return Task.CompletedTask;
        }, width, height);

    public Task RunAsync(Func<MainWindow, MainWindowViewModel, ServiceProvider, string, Task> body,
        double width = 1360, double height = 860, AudioPreviewService? audio = null) =>
        DispatchAsync(async () =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "GalForgeTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            using var services = GalForgeServices.BuildServiceProvider();
            var recent = new RecentPathsStore(Path.Combine(tempDir, "recent.json"));
            var settings = new AppSettingsStore(Path.Combine(tempDir, "settings.json"));
            var vm = audio is null
                ? ActivatorUtilities.CreateInstance<MainWindowViewModel>(services, recent, settings)
                : ActivatorUtilities.CreateInstance<MainWindowViewModel>(services, recent, settings, audio);
            await vm.LoadSettingsAsync();
            var window = new MainWindow { DataContext = vm, Width = width, Height = height };
            bool windowClosed = false;
            window.Closed += (_, _) => windowClosed = true;
            window.Show();
            try
            {
                Layout(window);
                await body(window, vm, services, tempDir);
            }
            finally
            {
                vm.InteractionService = null;
                if (!windowClosed) window.Close();
                var disposeTask = vm.DisposeAsync().AsTask();
                long deadline = Environment.TickCount64 + 5_000;
                while ((!disposeTask.IsCompleted || !windowClosed) && Environment.TickCount64 < deadline)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(5);
                }
                await disposeTask;
                Dispatcher.UIThread.RunJobs();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        });

    public static void Layout(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    public static Point Center(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    public static void Click(Window window, Control control)
    {
        var p = Center(control, window);
        window.MouseMove(p);
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Layout(window);
    }

    public static void Drag(Window window, Point from, Point to, MouseButton button = MouseButton.Left)
    {
        var mods = button switch
        {
            MouseButton.Middle => RawInputModifiers.MiddleMouseButton,
            MouseButton.Right => RawInputModifiers.RightMouseButton,
            _ => RawInputModifiers.LeftMouseButton
        };
        window.MouseMove(from);
        window.MouseDown(from, button);
        window.MouseMove(to, mods);
        window.MouseUp(to, button);
        Layout(window);
    }

    public static void PressKey(Window window, PhysicalKey key, RawInputModifiers mods = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, mods);
        window.KeyReleaseQwerty(key, mods);
        Layout(window);
    }
}
