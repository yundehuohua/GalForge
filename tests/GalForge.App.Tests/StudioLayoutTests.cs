using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using GalForge.App.ViewModels;
using GalForge.Core.Studio;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class StudioLayoutTests(HeadlessAppFixture fixture)
{
    [Fact]
    public Task HideAllIncludesExclusiveLayersAndUndoesInOneStep() => fixture.RunAsync((window, vm, _, _) =>
    {
        vm.SelectedTabIndex = 1;
        HeadlessAppFixture.Layout(window);
        var hide = window.FindControl<Button>("StudioHideAllLayersButton")!;
        Assert.False(hide.IsEffectivelyEnabled);
        vm.StudioLayers.Add(new(new("body", "body", "body.png")));
        vm.StudioLayers.Add(new(new("a", "a", "a.png", Visible: false, GroupId: "face"), true));
        vm.StudioLayers.Add(new(new("b", "b", "b.png", GroupId: "face"), true));
        vm.SelectedStudioLayer = vm.StudioLayers[2];
        HeadlessAppFixture.Layout(window);
        Assert.True(hide.IsEffectivelyEnabled);
        HeadlessAppFixture.Click(window, hide);
        Assert.Equal([false, false, false], vm.StudioLayers.Select(l => l.Visible));
        Assert.Same(vm.StudioLayers[2], vm.SelectedStudioLayer);
        vm.HideAllLayersCommand.Execute(null);
        vm.UndoStudioCommand.Execute(null);
        Assert.Equal([true, false, true], vm.StudioLayers.Select(l => l.Visible));
        vm.ShowAllLayersCommand.Execute(null);
        Assert.Equal([true, true, false], vm.StudioLayers.Select(l => l.Visible));
    });

    [Fact]
    public async Task StudioRestoresPreferredWidthsAcrossTrueClampingAndComputesFitScale()
    {
        await fixture.RunAsync((window, vm, _, _) =>
        {
            vm.SelectedTabIndex = 1;
            var layer = new StudioLayerViewModel(new SpriteLayerDefinition(
                "L1", "body", "mem://body", 0, 0, 0, true, 1f, SpriteBlendMode.Normal));
            vm.StudioLayers.Add(layer);
            vm.SelectedStudioLayer = layer;
            vm.StudioPreviewBitmap = new WriteableBitmap(new PixelSize(2000, 1200), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            HeadlessAppFixture.Layout(window);

            var grid = window.FindControl<Grid>("StudioGrid")!;
            var batch = window.FindControl<Button>("StudioBatchExportButton")!;
            Assert.True(batch.IsVisible && batch.IsEnabled);
            Assert.Equal("合成全部 (1)", batch.Content);
            var layers = window.FindControl<Border>("StudioLayersPane")!;
            var props = window.FindControl<Border>("StudioPropertiesPane")!;
            var leftSplit = window.FindControl<GridSplitter>("StudioLayersSplitter")!;
            var rightSplit = window.FindControl<GridSplitter>("StudioPropertiesSplitter")!;
            var fitBox = window.FindControl<Viewbox>("StudioFitBox")!;

            // Widen both side panes so shrinking to 960px genuinely triggers clamping
            window.Width = 1920;
            window.Height = 1080;
            HeadlessAppFixture.Layout(window);

            var fromLeft = HeadlessAppFixture.Center(leftSplit, window);
            HeadlessAppFixture.Drag(window, fromLeft, fromLeft + new Vector(200, 0));
            double widenedLeft = layers.Bounds.Width;
            Assert.True(widenedLeft > 420, $"Expected widenedLeft > 420, got {widenedLeft}");

            var fromRight = HeadlessAppFixture.Center(rightSplit, window);
            HeadlessAppFixture.Drag(window, fromRight, fromRight - new Vector(140, 0));
            double widenedRight = props.Bounds.Width;
            Assert.True(widenedRight > 400, $"Expected widenedRight > 400, got {widenedRight}");

            // Shrink to min window: clamping MUST shrink combined sides to preserve center 240px
            window.Width = 960;
            window.Height = 620;
            HeadlessAppFixture.Layout(window);
            Assert.True(layers.Bounds.Width < widenedLeft);
            Assert.True(props.Bounds.Width < widenedRight);
            Assert.InRange(grid.ColumnDefinitions.Sum(c => c.ActualWidth), grid.Bounds.Width - 1.5, grid.Bounds.Width + 1.5);

            // Maximize back: exact preferred widths for BOTH panes MUST restore
            window.Width = 1920;
            window.Height = 1080;
            HeadlessAppFixture.Layout(window);
            Assert.InRange(layers.Bounds.Width - widenedLeft, -2, 2);
            Assert.InRange(props.Bounds.Width - widenedRight, -2, 2);

            // Collapse and restore side panes
            vm.ShowStudioLayersPane = false;
            vm.ShowStudioPropertiesPane = false;
            HeadlessAppFixture.Layout(window);
            Assert.False(layers.IsVisible);
            Assert.False(props.IsVisible);
            vm.ShowStudioLayersPane = true;
            vm.ShowStudioPropertiesPane = true;
            HeadlessAppFixture.Layout(window);
            Assert.InRange(layers.Bounds.Width - widenedLeft, -2, 2);
            Assert.InRange(props.Bounds.Width - widenedRight, -2, 2);

            // Double-click splitters reset defaults (240 & 276)
            HeadlessAppFixture.Click(window, leftSplit);
            HeadlessAppFixture.Click(window, leftSplit);
            Assert.InRange(layers.Bounds.Width, 238, 242);

            HeadlessAppFixture.Click(window, rightSplit);
            HeadlessAppFixture.Click(window, rightSplit);
            Assert.InRange(props.Bounds.Width, 274, 278);

            // Verify StudioFitScale reflects actual rendered Viewbox scale
            Assert.Equal(fitBox.Bounds.Width / 2000, vm.StudioFitScale, 2);
            double expectedFit = vm.StudioFitScale;
            vm.StudioZoomInCommand.Execute(null);
            HeadlessAppFixture.Layout(window);
            Assert.Equal(expectedFit * 1.25, vm.StudioZoom, 2);
        });
    }

    [Fact]
    public Task StudioVariantPanelSearchAndRedoRenderInBothThemes() => fixture.RunAsync((window, vm, _, _) =>
    {
        vm.SelectedTabIndex = 1;
        vm.StudioLayers.Add(new(new("b1", "bodyA", "b1.png", Visible: true)));
        vm.StudioLayers.Add(new(new("b2", "bodyB", "b2.png", Visible: false)));
        vm.StudioLayers.Add(new(new("f1", "face1", "f1.png", Visible: true)));
        vm.StudioLayers.Add(new(new("f2", "face2", "f2.png", Visible: false)));
        vm.StudioGroups.Add(new("g", "表情", MutuallyExclusive: true));
        vm.StudioLayers[2] = new(vm.StudioLayers[2].ToDefinition() with { GroupId = "g" }, true);
        vm.StudioLayers[3] = new(vm.StudioLayers[3].ToDefinition() with { GroupId = "g" }, true);
        vm.InferStudioGroups = true;

        var variantExpander = window.FindControl<Expander>("StudioVariantExpander")!;
        var searchBox = window.FindControl<TextBox>("StudioLayerSearchBox")!;
        var redoBtn = window.FindControl<Button>("StudioRedoButton")!;
        foreach (var variant in new[] { global::Avalonia.Styling.ThemeVariant.Dark, global::Avalonia.Styling.ThemeVariant.Light })
        {
            window.RequestedThemeVariant = variant;
            HeadlessAppFixture.Layout(window);
            Assert.True(variantExpander.IsEffectivelyVisible);
            Assert.True(searchBox.IsEffectivelyVisible);
            Assert.True(redoBtn.IsEffectivelyVisible);
        }

        vm.RandomizeStudioVariantCommand.Execute(null);
        if (vm.CanUndoStudio)
        {
            vm.UndoStudioCommand.Execute(null);
            Assert.True(vm.CanRedoStudio);
            vm.RedoStudioCommand.Execute(null);
        }
    });
}
