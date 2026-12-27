using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using GalForge.App.ViewModels;
using GalForge.Core.Studio;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class StudioPointerTests(HeadlessAppFixture fixture)
{
    [Fact]
    public async Task StudioSpacePanNeverMovesLayerInFitModeAndDeleteUndoWork()
    {
        await fixture.RunAsync((window, vm, _, _) =>
        {
            vm.SelectedTabIndex = 1;
            var layer = new StudioLayerViewModel(new SpriteLayerDefinition(
                "L1", "body", "mem://body", 10, 20, 0, true, 1.0f, SpriteBlendMode.Normal));
            vm.StudioLayers.Add(layer);
            vm.SelectedStudioLayer = layer;
            vm.StudioPreviewBitmap = new WriteableBitmap(new PixelSize(2400, 1600), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            vm.StudioFitToView = true;
            HeadlessAppFixture.Layout(window);

            var surface = window.FindControl<Border>("StudioCanvasSurface")!;
            var center = HeadlessAppFixture.Center(surface, window);

            // Space+LeftDrag in Fit mode MUST NOT move the layer
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            HeadlessAppFixture.Drag(window, center, center + new Vector(60, 40), MouseButton.Left);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            HeadlessAppFixture.Layout(window);
            Assert.Equal(10, layer.OffsetX);
            Assert.Equal(20, layer.OffsetY);

            // Zoomed mode: Middle-drag pans StudioScroller
            vm.StudioFitToView = false;
            vm.StudioZoom = 1.0;
            HeadlessAppFixture.Layout(window);
            var scroller = window.FindControl<ScrollViewer>("StudioScroller")!;
            scroller.Offset = new Vector(200, 200);
            HeadlessAppFixture.Layout(window);
            HeadlessAppFixture.Drag(window, center, center - new Vector(70, 50), MouseButton.Middle);
            Assert.True(scroller.Offset.X > 255, $"Expected X > 255, got {scroller.Offset.X}");
            Assert.True(scroller.Offset.Y > 235, $"Expected Y > 235, got {scroller.Offset.Y}");

            // Plain left-drag moves layer in Studio
            HeadlessAppFixture.Drag(window, center, center + new Vector(30, 15), MouseButton.Left);
            Assert.NotEqual(10, layer.OffsetX);

            // Delete removes layer ONLY when StudioLayersList is focused; Ctrl+Z restores it
            var list = window.FindControl<ListBox>("StudioLayersList")!;
            var item = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(0));
            HeadlessAppFixture.Click(window, item);
            HeadlessAppFixture.PressKey(window, PhysicalKey.Delete);
            Assert.Empty(vm.StudioLayers);

            window.Focus();
            HeadlessAppFixture.Layout(window);
            HeadlessAppFixture.PressKey(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Single(vm.StudioLayers);
        });
    }
}
