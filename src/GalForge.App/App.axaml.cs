using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using GalForge.App.ViewModels;
using GalForge.Application;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.App;

public sealed partial class App : global::Avalonia.Application
{
    private ServiceProvider? _serviceProvider;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _serviceProvider = GalForgeServices.BuildServiceProvider();
            var updateService = new Services.AppUpdateService();
            var vm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(
                _serviceProvider, new Services.AppSettingsStore(), updateService);
            RequestedThemeVariant = vm.IsDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
            var win = new MainWindow { DataContext = vm };
            desktop.MainWindow = win;
            desktop.Exit += (_, _) =>
            {
                // MainWindow awaits vm.DisposeAsync() asynchronously on Closing to avoid UI-thread deadlocks.
                updateService.Dispose();
                _serviceProvider?.Dispose();
            };
            _ = InitializeViewModelSafeAsync(vm);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task InitializeViewModelSafeAsync(MainWindowViewModel vm)
    {
        try
        {
            await vm.InitializeAsync();
        }
        catch (OperationCanceledException) when (vm.IsClosing) { }
        catch (Exception ex)
        {
            vm.ReportError($"初始化目录或方案失败: {ex.Message}", isWarning: true);
        }
    }
}
