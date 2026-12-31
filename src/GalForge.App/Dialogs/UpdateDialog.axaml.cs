using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using GalForge.App.Services;
using GalForge.App.ViewModels;

namespace GalForge.App.Dialogs;

public sealed partial class UpdateDialog : Window
{
    private MainWindowViewModel? _boundVm;

    public UpdateDialog()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Closed += OnClosed;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.RestartForUpdateRequested -= OnRestartForUpdateRequested;

        _boundVm = DataContext as MainWindowViewModel;
        if (_boundVm is not null)
            _boundVm.RestartForUpdateRequested += OnRestartForUpdateRequested;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.RestartForUpdateRequested -= OnRestartForUpdateRequested;
            _boundVm = null;
        }
    }

    private void OnRestartForUpdateRequested(object? sender, EventArgs e) => Close();

    private void OnOpenReleasePage(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        string candidate = string.IsNullOrWhiteSpace(vm.AvailableUpdatePageUrl)
            ? AppUpdateService.DefaultReleasesPageUrl
            : vm.AvailableUpdatePageUrl;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            !AppUpdateService.IsTrustedReleasePageUri(uri))
        {
            uri = new Uri(AppUpdateService.DefaultReleasesPageUrl);
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            vm.UpdateStatusOk = false;
            vm.UpdateStatusText = $"无法打开浏览器：{ex.Message}";
        }
    }

    private void OnOpenPreparedFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm ||
            vm.GetPreparedUpdateFolderPath() is not { } dir ||
            !Directory.Exists(dir))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe")
            {
                ArgumentList = { dir },
                UseShellExecute = false
            });
        }
        catch (Exception ex)
        {
            vm.UpdateStatusOk = false;
            vm.UpdateStatusText = $"无法打开目录：{ex.Message}";
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is MainWindowViewModel { IsUpdateBusy: true } vm)
        {
            if (vm.IsDownloadingUpdate) e.Cancel = true;
            vm.CancelUpdateCommand.Execute(null);
        }
        base.OnClosing(e);
    }
}
