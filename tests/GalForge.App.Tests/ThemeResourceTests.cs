using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class ThemeResourceTests(HeadlessAppFixture fixture)
{
    private static readonly string[] RequiredBrushes =
    [
        "GF.BaseBrush",
        "GF.ChromeBrush",
        "GF.RailBrush",
        "GF.SurfaceBrush",
        "GF.SurfaceSubtleBrush",
        "GF.CardBrush",
        "GF.PopupBrush",
        "GF.CanvasBrush",
        "GF.HoverBrush",
        "GF.PressedBrush",
        "GF.SelectedBrush",
        "GF.SelectedInactiveBrush",
        "GF.AccentHairlineBrush",
        "GF.FocusRingBrush",
        "GF.BorderSubtleBrush",
        "GF.BorderBrush",
        "GF.BorderStrongBrush",
        "GF.ControlBorderBrush",
        "GF.TextPrimaryBrush",
        "GF.TextSecondaryBrush",
        "GF.TextMutedBrush",
        "GF.AccentBrush",
        "GF.AccentHoverBrush",
        "GF.AccentPressedBrush",
        "GF.OnAccentBrush",
        "GF.AccentTextBrush",
        "GF.AccentSubtleBrush",
        "GF.SuccessFgBrush",
        "GF.SuccessBgBrush",
        "GF.WarningFgBrush",
        "GF.WarningBgBrush",
        "GF.DangerFgBrush",
        "GF.DangerBgBrush",
        "GF.InfoFgBrush",
        "GF.InfoBgBrush",
        "GF.KindFolderBrush",
        "GF.KindArchiveBrush",
        "GF.KindImageBrush",
        "GF.KindAudioBrush",
        "GF.KindVideoBrush",
        "GF.KindTextBrush",
        "GF.CheckerboardBrush",
        "GF.OverlayBrush",
        "GF.DropScrimBrush",
        "GF.DangerScrimBrush",
        "GF.FloatingBarBrush"
    ];

    [Fact]
    public async Task AllGraphiteAndEmberTokensResolveInDarkAndLightThemes()
    {
        await fixture.RunAsync((window, _, _, _) =>
        {
            var app = global::Avalonia.Application.Current!;
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                app.RequestedThemeVariant = variant;
                HeadlessAppFixture.Layout(window);
                foreach (string key in RequiredBrushes)
                {
                    Assert.True(app.TryFindResource(key, variant, out var res), $"Missing {key} in {variant}");
                    Assert.IsAssignableFrom<IBrush>(res);
                }
            }
            app.RequestedThemeVariant = ThemeVariant.Dark;
        });
    }

    [Fact]
    public void AppAxamlContainsNoGradients()
    {
        string repoRoot = FindRepoRoot();
        string appDir = Path.Combine(repoRoot, "src", "GalForge.App");
        var files = Directory.EnumerateFiles(appDir, "*.axaml", SearchOption.AllDirectories);
        foreach (string file in files)
        {
            string text = File.ReadAllText(file);
            Assert.DoesNotContain("LinearGradientBrush", text, StringComparison.Ordinal);
            Assert.DoesNotContain("RadialGradientBrush", text, StringComparison.Ordinal);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GalForge.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("GalForge.sln not found.");
    }
}
