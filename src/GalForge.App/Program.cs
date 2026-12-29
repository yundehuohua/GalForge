using Avalonia;
using GalForge.Application;
using GalForge.Infrastructure.IO;

namespace GalForge.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        GalForgeServices.EnsureCodePagesRegistered();
        if (args is ["--check-install"])
        {
            // Exercise the actual apphost, native UI libraries and packaged XAML without
            // showing a window or loading the user's profile on a build machine.
            try
            {
                BuildAvaloniaApp().SetupWithoutStarting();
                var window = new MainWindow();
                window.Close();
                using var stream = File.OpenRead(GalForgePaths.BuiltInCatalog);
                using var data = System.Text.Json.JsonDocument.Parse(stream);
                return data.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
        if (args.Length > 0 && args[0] == "--apply-update")
            return Services.AppUpdateApplier.RunApplyUpdate(args);
        if (args.Length >= 2 && args[0] == "--post-update-cleanup")
        {
            Services.AppUpdateApplier.SchedulePostUpdateCleanup(args);
            args = [];
        }
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
