using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using GalForge.App.Interaction;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Infrastructure.Catalog;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class ShellInteractionTests(HeadlessAppFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartupAppliesSavedSettingsAndReleasesShellEvenIfCatalogIsCorrupt(bool corrupt) =>
        fixture.RunAsync(async (window, original, services, dir) =>
        {
            var settings = new AppSettingsStore(Path.Combine(dir, "startup.json"));
            await settings.SaveAsync(new AppSettings(IsDarkTheme: false, IsRailExpanded: true, AutoCheckUpdates: false));
            string overrides = Path.Combine(dir, "overrides.json");
            if (corrupt) await File.WriteAllTextAsync(overrides, "{");
            var catalog = new JsonSchemeCatalog(userOverridesPath: overrides);
            await using var vm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(services,
                catalog,
                new RecentPathsStore(Path.Combine(dir, "recent.json")), settings);
            try
            {
                var startup = vm.InitializeAsync();
                window.DataContext = vm;
                await startup;
                HeadlessAppFixture.Layout(window);
                Assert.False(vm.IsInitializing);
                Assert.True(vm.CanOpenRoot);
                Assert.False(vm.AutoCheckUpdates);
                Assert.Equal(ThemeVariant.Light, global::Avalonia.Application.Current!.RequestedThemeVariant);
                if (corrupt)
                {
                    Assert.True(vm.HasWarningsOrErrors);
                    Assert.True(vm.HasCorruptUserOverridesWarning);
                    Assert.NotEmpty(Directory.GetFiles(dir, "overrides.json.corrupt-*.bak"));
                    await Assert.ThrowsAsync<InvalidDataException>(() =>
                        catalog.SaveUserOverrideAsync(new GalForge.Core.Catalog.UserKeyOverride(
                            "new-1", "New Key", "archive.xp3", null,
                            new Dictionary<string, string> { ["xp3_xor_key"] = "0x42" })).AsTask());
                    Assert.Equal("{", await File.ReadAllTextAsync(overrides));
                }
                var shell = window.FindControl<Grid>("ShellGrid")!;
                Assert.True(shell.IsEffectivelyVisible);
                Assert.Equal(168, shell.ColumnDefinitions[0].ActualWidth, 1);
            }
            finally { window.DataContext = original; }
        });

    [Fact]
    public async Task RailToggleTabShortcutsThemeColorsAndStatusBarThemeButtonWorkAcrossAllTabs()
    {
        await fixture.RunAsync((window, vm, _, _) =>
        {
            var shell = window.FindControl<Grid>("ShellGrid")!;
            var overlay = window.FindControl<Panel>("GlobalDropOverlay")!;
            var themeButton = window.FindControl<Button>("ThemeToggleButton")!;
            var dataButton = window.FindControl<Button>("UserDataButton")!;
            var app = global::Avalonia.Application.Current!;

            Assert.False(vm.IsRailExpanded);
            Assert.Equal(48, shell.ColumnDefinitions[0].ActualWidth, 1);

            vm.ToggleRailExpandedCommand.Execute(null);
            HeadlessAppFixture.Layout(window);
            Assert.True(vm.IsRailExpanded);
            Assert.Equal(168, shell.ColumnDefinitions[0].ActualWidth, 1);

            var keys = new[]
            {
                PhysicalKey.Digit1, PhysicalKey.Digit2, PhysicalKey.Digit3,
                PhysicalKey.Digit4, PhysicalKey.Digit5
            };
            for (int i = 0; i < keys.Length; i++)
            {
                HeadlessAppFixture.PressKey(window, keys[i], RawInputModifiers.Control);
                Assert.Equal(i, vm.SelectedTabIndex);
                Assert.True(dataButton.IsEffectivelyVisible);
                Assert.True(dataButton.Bounds.Width > 0);

                // Status bar theme toggle stays visible and unclipped on every tab
                Assert.True(themeButton.IsEffectivelyVisible);
                Assert.True(themeButton.Bounds.Width >= 20 && themeButton.Bounds.Height >= 20);
                var pt = themeButton.TranslatePoint(new Point(themeButton.Bounds.Width, themeButton.Bounds.Height), window);
                Assert.NotNull(pt);
                Assert.True(pt!.Value.X <= window.Bounds.Width + 1);

                vm.SetDragOverlay(new DropDecision(DropActionKind.OpenRoot, [], "松开以打开", "测试"));
                HeadlessAppFixture.Layout(window);
                Assert.True(overlay.IsVisible, $"GlobalDropOverlay should be visible on tab {i}");
                vm.SetDragOverlay(null);
                HeadlessAppFixture.Layout(window);
                Assert.False(overlay.IsVisible);
            }

            // Theme switch actually updates resolved GF.SurfaceBrush color
            Assert.True(app.TryFindResource("GF.SurfaceBrush", ThemeVariant.Dark, out var darkRes));
            Assert.True(app.TryFindResource("GF.SurfaceBrush", ThemeVariant.Light, out var lightRes));
            var darkColor = Assert.IsAssignableFrom<ISolidColorBrush>(darkRes).Color;
            var lightColor = Assert.IsAssignableFrom<ISolidColorBrush>(lightRes).Color;
            Assert.NotEqual(darkColor, lightColor);
            vm.ToggleThemeCommand.Execute(null);
            HeadlessAppFixture.Layout(window);
            Assert.Equal(ThemeVariant.Light, app.RequestedThemeVariant);
        });
    }

    [Fact]
    public async Task HiddenOwnerConfirmationFailsClosed()
    {
        bool confirmed = true;
        await fixture.Session.Dispatch(async () =>
        {
            var hidden = new Window();
            var svc = new WindowInteractionService(hidden);
            confirmed = await svc.ConfirmAsync("删除", "确认？", "删除");
        }, CancellationToken.None);
        Assert.False(confirmed);
    }
}
