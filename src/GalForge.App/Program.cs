using Avalonia;
using GalForge.Application;

namespace GalForge.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        GalForgeServices.EnsureCodePagesRegistered();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
