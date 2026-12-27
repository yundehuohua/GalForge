using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using GalForge.App.ViewModels;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class PreviewPanTests(HeadlessAppFixture fixture)
{
    [Fact]
    public async Task ZoomedImagePansWithLeftDragAndIgnoresHorizontalWheel()
    {
        await fixture.RunAsync((window, vm, _, _) =>
        {
            vm.HasOpenedRoot = true;
            vm.InspectorState = InspectorState.Image;
            vm.PreviewBitmap = new WriteableBitmap(new PixelSize(2400, 1600), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            vm.PreviewFitToPane = false;
            vm.PreviewZoom = 1.0;
            HeadlessAppFixture.Layout(window);

            var surface = window.FindControl<Border>("PreviewSurface")!;
            var scroller = window.FindControl<ScrollViewer>("PreviewScroller")!;
            Assert.True(scroller.Extent.Width > scroller.Viewport.Width);

            double beforeZoom = vm.PreviewZoom;
            window.MouseWheel(HeadlessAppFixture.Center(surface, window), new Vector(1, 0));
            HeadlessAppFixture.Layout(window);
            Assert.Equal(beforeZoom, vm.PreviewZoom, 4);

            scroller.Offset = new Vector(200, 200);
            HeadlessAppFixture.Layout(window);
            var start = HeadlessAppFixture.Center(surface, window);
            HeadlessAppFixture.Drag(window, start, start - new Vector(80, 60));
            Assert.True(scroller.Offset.X > 260, $"Expected X > 260, got {scroller.Offset.X}");
            Assert.True(scroller.Offset.Y > 240, $"Expected Y > 240, got {scroller.Offset.Y}");
        });
    }
}
