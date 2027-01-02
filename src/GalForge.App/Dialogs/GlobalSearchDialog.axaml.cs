using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using GalForge.App.ViewModels;
using GalForge.Application;

namespace GalForge.App.Dialogs;

public sealed partial class GlobalSearchDialog : Window
{
    public GlobalSearchDialog()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            ViewModel?.RefreshLocationContext();
            QueryBox.Focus();
            QueryBox.SelectAll();
        };
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        QueryBox.AddHandler(KeyDownEvent, OnQueryKeyDown, RoutingStrategies.Tunnel);
        ResultsList.AddHandler(KeyDownEvent, OnResultsKeyDown, RoutingStrategies.Tunnel);
    }

    private GlobalSearchDialogViewModel? ViewModel => DataContext as GlobalSearchDialogViewModel;

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (ViewModel is { IsSearching: true } vm) vm.CancelActiveSearch();
        else Close();
    }

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ViewModel is not { } vm) return;
        e.Handled = true;
        if (vm.StartSearchCommand.CanExecute(null)) vm.StartSearchCommand.Execute(null);
    }

    private void OnResultsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ViewModel is not { } vm) return;
        e.Handled = true;
        if (vm.NavigateSelectedHitCommand.CanExecute(null)) vm.NavigateSelectedHitCommand.Execute(null);
    }

    private void OnResultDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is not { } vm || e.Source is not Visual visual ||
            visual.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not GlobalSearchHit hit) return;
        e.Handled = true;
        if (vm.NavigateToHitCommand.CanExecute(hit)) vm.NavigateToHitCommand.Execute(hit);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        ViewModel?.CancelActiveSearch();
        base.OnClosing(e);
    }
}
