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

namespace GalForge.App.Tests;

[CollectionDefinition("HeadlessUi", DisableParallelization = true)]
public sealed class HeadlessUiCollection : ICollectionFixture<HeadlessAppFixture>;

public sealed class HeadlessAppFixture : IDisposable
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .WithInterFont()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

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
        Session.Dispatch(async () =>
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
            window.Show();
            try
            {
                Layout(window);
                await body(window, vm, services, tempDir);
            }
            finally
            {
                vm.InteractionService = null;
                window.Close();
                var disposeTask = vm.DisposeAsync().AsTask();
                while (!disposeTask.IsCompleted)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(5);
                }
                await disposeTask;
                Dispatcher.UIThread.RunJobs();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }, CancellationToken.None);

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
