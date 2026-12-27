using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using GalForge.App.ViewModels;
using GalForge.Core.Archives;
using GalForge.Core.Vfs;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class ExplorerKeyboardTests(HeadlessAppFixture fixture)
{
    [Fact]
    public async Task ExpandedPreviewStepsEntriesAndZoomShortcutsWork()
    {
        await fixture.RunAsync((window, vm, _, tempDir) =>
        {
            // Create temp folder with 12 PNGs so Next/Prev steps through real entries
            var files = new List<string>();
            for (int i = 0; i < 12; i++)
            {
                string path = Path.Combine(tempDir, $"cg_{i:D2}.txt");
                File.WriteAllText(path, $"hello {i}");
                files.Add(path);
            }

            vm.HasOpenedRoot = true;
            vm.VisibleEntries.ReplaceAll(files.Select((p, idx) => new VfsNode(
                new VfsNodeId($"file:{idx}"),
                new VfsNodeId("root"),
                Path.GetFileName(p),
                p,
                VfsNodeKind.File,
                10,
                ArchiveEntryCapabilities.PreviewText)));
            vm.SelectedFileNode = vm.VisibleEntries[0];
            vm.InspectorState = InspectorState.Image;
            vm.PreviewBitmap = new WriteableBitmap(new PixelSize(1600, 1000), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            HeadlessAppFixture.Layout(window);

            // Ctrl+0 resets to 1:1 on Explorer
            HeadlessAppFixture.PressKey(window, PhysicalKey.Digit0, RawInputModifiers.Control);
            Assert.False(vm.PreviewFitToPane);
            Assert.Equal(1.0, vm.PreviewZoom, 3);

            // Ctrl+Minus zooms out
            HeadlessAppFixture.PressKey(window, PhysicalKey.Minus, RawInputModifiers.Control);
            Assert.InRange(vm.PreviewZoom, 0.79, 0.81);

            // F11 expands, Right arrow steps through 10 entries, Escape restores
            HeadlessAppFixture.PressKey(window, PhysicalKey.F11);
            for (int i = 0; i < 10; i++)
            {
                HeadlessAppFixture.PressKey(window, PhysicalKey.ArrowRight);
            }
            Assert.Equal(vm.VisibleEntries[10].Id, vm.SelectedFileNode?.Id);

            HeadlessAppFixture.PressKey(window, PhysicalKey.ArrowLeft);
            Assert.Equal(vm.VisibleEntries[9].Id, vm.SelectedFileNode?.Id);

            HeadlessAppFixture.PressKey(window, PhysicalKey.Escape);
            Assert.True(window.FindControl<Border>("FileBrowserPane")!.IsVisible);

            // Ctrl+F focuses SearchBox
            HeadlessAppFixture.PressKey(window, PhysicalKey.F, RawInputModifiers.Control);
            var searchBox = window.FindControl<TextBox>("SearchBox")!;
            Assert.True(searchBox.IsFocused);
        });
    }
}
