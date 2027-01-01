using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.Studio;
using GalForge.Infrastructure.Catalog;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class GuiPhase2BlueprintTests(HeadlessAppFixture fixture)
{
    [Fact]
    public async Task StartViewShowsLiveFormatRegistryCounts()
    {
        await fixture.RunAsync((_, vm, services, _) =>
        {
            var registry = services.GetRequiredService<FormatRegistry>();
            string expected =
                $"{registry.ArchiveFormats.Count:N0} 种归档 · {registry.ImageDecoders.Count:N0} 种图像 · {registry.AudioDecoders.Count:N0} 种音频";
            Assert.Equal(expected, vm.FormatCoverageSummaryText);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task PrefillKeyFormSwitchesSchemesRightTabToEntry()
    {
        await fixture.RunAsync(async (_, _, services, dir) =>
        {
            using var catalog = new JsonSchemeCatalog(
                userOverridesPath: Path.Combine(dir, "schemes.user.json"),
                schemePacksDirectory: Path.Combine(dir, "scheme-packs"));
            await using var vm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(
                services,
                catalog,
                new RecentPathsStore(Path.Combine(dir, "recent.json")),
                new AppSettingsStore(Path.Combine(dir, "settings.json")));
            await vm.InitializeAsync();
            Assert.NotEmpty(vm.KeyedSchemes);
            vm.SchemesRightTabIndex = 2;
            vm.PrefillKeyFormFromSchemeCommand.Execute(vm.KeyedSchemes[0]);
            Assert.Equal(0, vm.SchemesRightTabIndex);
        });
    }

    [Fact]
    public async Task CorruptOverridesAndSkippedPacksSurfaceWarningsInViewModel()
    {
        await fixture.RunAsync(async (window, original, services, dir) =>
        {
            string overridesPath = Path.Combine(dir, "schemes.user.json");
            string packsDir = Path.Combine(dir, "scheme-packs");
            Directory.CreateDirectory(packsDir);
            await File.WriteAllTextAsync(overridesPath, "{broken");
            await File.WriteAllTextAsync(Path.Combine(packsDir, "broken-pack.json"), "{invalid");

            using var catalog = new JsonSchemeCatalog(userOverridesPath: overridesPath, schemePacksDirectory: packsDir);
            await using var vm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(
                services,
                catalog,
                new RecentPathsStore(Path.Combine(dir, "recent.json")),
                new AppSettingsStore(Path.Combine(dir, "settings.json")));
            window.DataContext = vm;
            try
            {
                await vm.InitializeAsync();
                Assert.True(vm.HasCorruptUserOverridesWarning);
                Assert.Contains("schemes.user.json", vm.CorruptUserOverridesWarningText, StringComparison.Ordinal);
                Assert.True(vm.HasSkippedSchemePacks);
                Assert.Contains(vm.SkippedSchemePacks, p => p.FileName == "broken-pack.json");
                Assert.True(vm.HasWarningsOrErrors);
            }
            finally
            {
                window.DataContext = original;
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StudioCheckerboardCoversWholeSurfaceAndKeepsArtboardBorder(bool fit)
    {
        await fixture.RunAsync((window, vm, _, _) =>
        {
            vm.SelectedTabIndex = 1;
            vm.StudioFitToView = fit;
            HeadlessAppFixture.Layout(window);
            var surface = window.FindControl<Border>("StudioCanvasSurface")!;
            Assert.IsType<DrawingBrush>(surface.Background);

            vm.StudioLayers.Add(new StudioLayerViewModel(new SpriteLayerDefinition(
                "L1", "body", "mem://body", 0, 0, 0, true, 1f, SpriteBlendMode.Normal)));
            HeadlessAppFixture.Layout(window);

            var image = window.FindControl<Image>(fit ? "StudioFitImage" : "StudioZoomImage")!;
            var artboard = Assert.IsType<Border>(image.Parent);
            Assert.Contains("artboard", artboard.Classes);
            Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(artboard.Background).Color.A);
            Assert.IsType<DrawingBrush>(surface.Background);

            vm.ShowCheckerboard = false;
            HeadlessAppFixture.Layout(window);
            Assert.IsAssignableFrom<ISolidColorBrush>(surface.Background);
            Assert.Equal(new Thickness(1), artboard.BorderThickness);

            vm.ShowCheckerboard = true;
            HeadlessAppFixture.Layout(window);
            Assert.IsType<DrawingBrush>(surface.Background);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ExplorerPreviewSurfaceRestoresFullPaneCheckerboardToggle()
    {
        await fixture.RunAsync((window, vm, _, _) =>
        {
            vm.HasOpenedRoot = true;
            vm.InspectorState = InspectorState.Image;
            vm.PreviewCheckerboard = true;
            HeadlessAppFixture.Layout(window);

            var surface = window.FindControl<Border>("PreviewSurface")!;
            Assert.Contains("checker", surface.Classes);

            vm.PreviewCheckerboard = false;
            HeadlessAppFixture.Layout(window);
            Assert.DoesNotContain("checker", surface.Classes);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task DestructiveCommandsFailClosedWithoutInteractionService()
    {
        await fixture.RunAsync(async (_, vm, _, _) =>
        {
            vm.InteractionService = null;
            vm.StudioLayers.Add(new StudioLayerViewModel(new SpriteLayerDefinition(
                "L1", "body", "mem://body", 0, 0, 0, true, 1f, SpriteBlendMode.Normal)));

            await vm.ClearStudioCommand.ExecuteAsync(null);
            Assert.Single(vm.StudioLayers);

            var key = new UserKeyOverride("ov-test", "Test Key", "archive.xp3", null,
                new Dictionary<string, string> { ["xp3_xor_key"] = "0x11" });
            vm.PersonalUserOverrides.Add(key);
            await vm.RemoveUserKeyOverrideCommand.ExecuteAsync(key);
            Assert.Contains(key, vm.PersonalUserOverrides);
        });
    }

    [Fact]
    public async Task RailBottomControlsRemainVisibleAndUnclippedAt960AcrossTabsAndWidths()
    {
        await fixture.RunAsync((window, vm, _, _) =>
        {
            var dataButton = window.FindControl<Button>("UserDataButton")!;
            var themeButton = window.FindControl<Button>("ThemeToggleButton")!;
            var versionButton = window.FindControl<Button>("VersionUpdateButton")!;
            var keys = new[]
            {
                PhysicalKey.Digit1, PhysicalKey.Digit2, PhysicalKey.Digit3,
                PhysicalKey.Digit4, PhysicalKey.Digit5
            };

            foreach (bool expanded in new[] { false, true })
            {
                vm.IsRailExpanded = expanded;
                HeadlessAppFixture.Layout(window);

                for (int i = 0; i < keys.Length; i++)
                {
                    HeadlessAppFixture.PressKey(window, keys[i], RawInputModifiers.Control);
                    HeadlessAppFixture.Layout(window);

                    foreach (var btn in new[] { dataButton, themeButton, versionButton })
                    {
                        Assert.True(btn.IsEffectivelyVisible, $"{btn.Name} hidden on tab {i} expanded={expanded}");
                        Assert.True(btn.Bounds.Width >= 20 && btn.Bounds.Height >= 20,
                            $"{btn.Name} too small ({btn.Bounds.Width}x{btn.Bounds.Height}) on tab {i} expanded={expanded}");
                        var br = btn.TranslatePoint(new Point(btn.Bounds.Width, btn.Bounds.Height), window);
                        Assert.NotNull(br);
                        Assert.True(br!.Value.X <= window.Bounds.Width + 1.0 && br.Value.Y <= window.Bounds.Height + 1.0,
                            $"{btn.Name} clipped ({br.Value.X},{br.Value.Y}) > ({window.Bounds.Width},{window.Bounds.Height}) on tab {i} expanded={expanded}");
                    }
                }
            }
            return Task.CompletedTask;
        }, width: 960, height: 620);
    }
}
