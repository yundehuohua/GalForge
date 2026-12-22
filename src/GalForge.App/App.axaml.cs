using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.Studio;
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
        _serviceProvider = GalForgeServices.BuildServiceProvider();
        var vm = new MainWindowViewModel(
            _serviceProvider.GetRequiredService<FormatRegistry>(),
            _serviceProvider.GetRequiredService<EngineDetector>(),
            _serviceProvider.GetRequiredService<ExtractionOrchestrator>(),
            _serviceProvider.GetRequiredService<IExtractionService>(),
            _serviceProvider.GetRequiredService<IExternalToolRunner>(),
            _serviceProvider.GetRequiredService<ISchemeCatalog>(),
            _serviceProvider.GetRequiredService<ISpriteCompositor>());

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var win = new MainWindow { DataContext = vm };
            desktop.MainWindow = win;
            desktop.Exit += (_, _) =>
            {
                _ = vm.DisposeAsync().AsTask();
                _serviceProvider?.Dispose();
            };
            _ = vm.InitializeAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
