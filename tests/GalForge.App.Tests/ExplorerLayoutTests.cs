using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using GalForge.App.ViewModels;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class ExplorerLayoutTests(HeadlessAppFixture fixture)
{
    [Fact]
    public async Task PreviewUsesAvailableSpaceAndKeepsTheSplitAcrossVisibilityAndWindowChanges()
    {
        await fixture.RunAsync((window, vm, _, _) =>
        {
            vm.HasOpenedRoot = true;
            vm.InspectorState = InspectorState.Image;
            vm.PreviewBitmap = new WriteableBitmap(new PixelSize(1600, 1088), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            HeadlessAppFixture.Layout(window);

            var grid = window.FindControl<Grid>("ExplorerGrid")!;
            var preview = window.FindControl<Border>("InspectorPane")!;
            var splitter = window.FindControl<GridSplitter>("InspectorSplitter")!;
            var browser = window.FindControl<Border>("FileBrowserPane")!;
            var engineStrip = window.FindControl<Border>("EngineStripBar")!;
            var fit = window.FindControl<Viewbox>("PreviewFitBox")!;
            var scroll = window.FindControl<ScrollViewer>("PreviewScroller")!;

            double initial = preview.Bounds.Width;
            window.Width = 2560;
            window.Height = 1380;
            HeadlessAppFixture.Layout(window);
            Assert.True(preview.Bounds.Width > 1.8 * initial);
            Assert.InRange(preview.Bounds.Width / (preview.Bounds.Width + browser.Bounds.Width), 0.46, 0.50);

            double original = preview.Bounds.Width;
            var from = HeadlessAppFixture.Center(splitter, window);
            HeadlessAppFixture.Drag(window, from, from - new Vector(180, 0));
            Assert.InRange(preview.Bounds.Width - original, 175, 185);
            double dragged = preview.Bounds.Width;

            vm.ShowInspectorPane = false;
            HeadlessAppFixture.Layout(window);
            Assert.Equal(0, grid.ColumnDefinitions[4].ActualWidth);
            vm.ShowInspectorPane = true;
            HeadlessAppFixture.Layout(window);
            Assert.InRange(preview.Bounds.Width - dragged, -2, 2);

            window.Width = 960;
            window.Height = 620;
            HeadlessAppFixture.Layout(window);
            Assert.True(browser.Bounds.Width >= 319);
            Assert.True(preview.Bounds.Width >= 259);
            Assert.InRange(grid.ColumnDefinitions.Sum(c => c.ActualWidth), grid.Bounds.Width - 1.5, grid.Bounds.Width + 1.5);

            window.Width = 2560;
            window.Height = 1380;
            HeadlessAppFixture.Layout(window);
            Assert.InRange(preview.Bounds.Width - dragged, -2, 2);

            // Double-click splitter resets default 13:12 split
            HeadlessAppFixture.Click(window, splitter);
            HeadlessAppFixture.Click(window, splitter);
            Assert.InRange(preview.Bounds.Width / (preview.Bounds.Width + browser.Bounds.Width), 0.46, 0.50);

            double fitted = fit.Bounds.Width / 1600;
            Assert.Equal(fitted, vm.PreviewFitScale, 2);
            window.MouseWheel(HeadlessAppFixture.Center(fit, window), new Vector(0, 1));
            HeadlessAppFixture.Layout(window);
            Assert.Equal(fitted * 1.15, vm.PreviewZoom, 2);
            Assert.True(scroll.Extent.Width >= scroll.Viewport.Width);

            // Expand hides browser, tree, and engine strip
            HeadlessAppFixture.Click(window, window.FindControl<Button>("ExpandPreviewButton")!);
            Assert.True(vm.PreviewFitToPane);
            Assert.Equal(grid.Bounds.Width, preview.Bounds.Width, 1);
            Assert.False(browser.IsVisible);
            Assert.False(engineStrip.IsVisible);

            HeadlessAppFixture.PressKey(window, PhysicalKey.Escape);
            Assert.True(browser.IsVisible);
            Assert.True(engineStrip.IsVisible);

            vm.ShowTreePane = false;
            HeadlessAppFixture.Layout(window);
            Assert.False(window.FindControl<Border>("ExplorerTreePane")!.IsVisible);

            HeadlessAppFixture.PressKey(window, PhysicalKey.F11);
            Assert.False(browser.IsVisible);
            HeadlessAppFixture.PressKey(window, PhysicalKey.F11);
            Assert.True(browser.IsVisible);
            Assert.False(window.FindControl<Border>("ExplorerTreePane")!.IsVisible);

            // Narrow toolbar fits inside 320px min width and Inspector never duplicates Extract button
            window.Width = 960;
            window.Height = 620;
            HeadlessAppFixture.Layout(window);
            var searchBox = window.FindControl<TextBox>("SearchBox")!;
            Assert.True(searchBox.Bounds.Right <= browser.Bounds.Width + 1);
            var inspectorBar = window.FindControl<Border>("InspectorActionBar")!;
            Assert.DoesNotContain("解包选中项", string.Join(" ", inspectorBar.ToString()));
        });
    }
}
