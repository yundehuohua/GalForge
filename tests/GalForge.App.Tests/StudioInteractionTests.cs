using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Studio;
using GalForge.Core.Media;
using GalForge.Core.Operations;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class StudioInteractionTests(ViewModelHost host)
{
    [Fact]
    public Task MissingImportFolderReportsFailureAndLeavesStudioUsable() => host.Run(async (vm, dir) =>
    {
        await vm.ImportStudioFolderAsync(Path.Combine(dir, "disconnected"));
        Assert.False(vm.IsBusy);
        Assert.True(vm.CanImportStudio);
        Assert.Contains("磁盘连接", vm.StudioHint);
        Assert.Empty(vm.StudioLayers);
    });

    private sealed class ControlledCompositor : ISpriteCompositor
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly System.Collections.Concurrent.ConcurrentQueue<int> Offsets = new();
        public CancellationToken FirstToken { get; private set; }

        public async ValueTask<Result<DecodedImage>> RenderAsync(SpriteCompositionDefinition composition,
            Func<SpriteLayerDefinition, CancellationToken, ValueTask<Result<DecodedImage>>> imageResolver,
            SpriteRenderOptions? options = null, CancellationToken cancellationToken = default)
        {
            Offsets.Enqueue(composition.Layers[0].OffsetX);
            if (Offsets.Count == 1)
            {
                FirstToken = cancellationToken;
                Started.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            return Result<DecodedImage>.Ok(new(1, 1, [0, 0, 0, 255]));
        }

        public Result<byte[]> EncodePng(DecodedImage image) => throw new NotSupportedException();
        public Result<byte[]> EncodeWebP(DecodedImage image, float quality = 90, bool lossless = true) => throw new NotSupportedException();
    }

    [Fact]
    public Task PendingDragCoalescesWithoutCancellingCurrentFrame()
    {
        var compositor = new ControlledCompositor();
        return host.Run(async (vm, _) =>
        {
            var layer = new StudioLayerViewModel(new("a", "image", "source", SourceRect: new(4, 3, 13, 7)));
            vm.StudioLayers.Add(layer);
            vm.SelectedStudioLayer = layer;
            var render = vm.RefreshStudioPreviewAsync();
            await compositor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (int x = 1; x <= 100; x++) vm.SetSelectedLayerOffset(x, 1);
            vm.CommitStudioDragOffset(100, 1);
            Assert.False(compositor.FirstToken.IsCancellationRequested);
            Assert.Same(render, vm.RefreshStudioPreviewAsync());
            compositor.Release.TrySetResult();
            await render;
            Assert.Equal(new[] { 0, 100 }, compositor.Offsets.ToArray());
            await vm.FitStudioCanvasToLayersCommand.ExecuteAsync(null);
            Assert.Equal("13 × 7", vm.StudioCanvasDimensionText);
            Assert.Equal((0, 0), (layer.OffsetX, layer.OffsetY));
        }, compositor: compositor);
    }

    [Fact]
    public Task DragUndoDeletionAndSavePreserveAssetsAndSelection() => host.Run(async (vm, dir) =>
    {
        var path = Path.Combine(dir, "layer.png");
        await File.WriteAllBytesAsync(path, StandardImagePreviewTests.CreatePngBytes(12, 8));
        await vm.ImportStudioImagesAsync([path]);
        var layer = Assert.Single(vm.StudioLayers);
        Assert.NotNull(vm.StudioPreviewBitmap);
        Assert.True(vm.IsStudioDirty);
        Assert.False(vm.MoveSelectedLayerUpCommand.CanExecute(null));
        Assert.False(vm.AutoAlignSelectedLayerCommand.CanExecute(null));
        vm.SetSelectedLayerOffset(-3, 6);
        vm.SetSelectedLayerOffset(5, 9);
        vm.CommitStudioDragOffset(5, 9);
        vm.UndoStudioCommand.Execute(null);
        Assert.Equal((0, 0), (layer.OffsetX, layer.OffsetY));
        Assert.False(vm.CanUndoStudio);
        vm.RemoveSelectedLayerCommand.Execute(null);
        Assert.False(vm.HasStudioLayers);
        Assert.Null(vm.StudioPreviewBitmap);
        Assert.True(vm.CanUndoStudio);
        File.Delete(path);
        vm.UndoStudioCommand.Execute(null);
        await vm.RefreshStudioPreviewAsync();
        Assert.NotNull(vm.StudioPreviewBitmap);
        Assert.Same(layer, vm.SelectedStudioLayer);
        var project = Path.Combine(dir, "project.json");
        await vm.SaveStudioProjectAsync(project);
        Assert.True(File.Exists(project), vm.StatusText);
        await vm.SaveStudioProjectAsync(project);
        Assert.Single(Directory.GetFiles(Path.Combine(dir, "project_layers")));
        Assert.Same(layer, vm.SelectedStudioLayer);
        Assert.False(vm.IsStudioDirty);
        layer.OffsetX = 4;
        Assert.True(vm.IsStudioDirty);
        vm.UndoStudioCommand.Execute(null);
        Assert.False(vm.IsStudioDirty);
        layer.OffsetX = 4;
        var prompt = new TestConfirmation(false);
        vm.InteractionService = prompt;
        await vm.LoadStudioProjectAsync(project);
        await vm.ClearStudioCommand.ExecuteAsync(null);
        Assert.Equal(2, prompt.Count);
        Assert.Equal(4, vm.SelectedStudioLayer!.OffsetX);
    });

    [Fact]
    public Task SaveAsInSameDirectoryCreatesIndependentAssetsAndResaveRecoversDeletedLayers() => host.Run(async (vm, dir) =>
    {
        string sourcePng = Path.Combine(dir, "layer.png");
        await File.WriteAllBytesAsync(sourcePng, StandardImagePreviewTests.CreatePngBytes(12, 8));
        await vm.ImportStudioImagesAsync([sourcePng]);
        File.Delete(sourcePng);

        string projectA = Path.Combine(dir, "projectA.json");
        string layersA = Path.Combine(dir, "projectA_layers");
        await vm.SaveStudioProjectAsync(projectA);
        Assert.False(vm.IsStudioDirty, vm.StatusText);
        Assert.Single(Directory.GetFiles(layersA));

        // Re-saving in place after materialized layer files are removed must recover from live cache.
        Directory.Delete(layersA, recursive: true);
        await vm.SaveStudioProjectAsync(projectA);
        Assert.False(vm.IsStudioDirty, vm.StatusText);
        Assert.Single(Directory.GetFiles(layersA));

        // Save As to a different filename in the same folder must materialize its own independent layer directory.
        string projectB = Path.Combine(dir, "projectB.json");
        string layersB = Path.Combine(dir, "projectB_layers");
        await vm.SaveStudioProjectAsync(projectB);
        Assert.False(vm.IsStudioDirty, vm.StatusText);
        Assert.True(File.Exists(projectB));
        Assert.Single(Directory.GetFiles(layersB));
        string projectBJson = await File.ReadAllTextAsync(projectB);
        Assert.DoesNotContain("projectA_layers", projectBJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("projectB_layers", projectBJson, StringComparison.OrdinalIgnoreCase);

        // Removing project A and its assets must not break loading project B.
        File.Delete(projectA);
        Directory.Delete(layersA, recursive: true);
        await vm.LoadStudioProjectAsync(projectB);
        Assert.Single(vm.StudioLayers);
        Assert.NotNull(vm.StudioPreviewBitmap);

        // Loading B replaces virtual keys with relative paths. Saving to a sibling C
        // must still copy the assets, while saving B in place must not duplicate them.
        await vm.SaveStudioProjectAsync(projectB);
        Assert.Single(Directory.GetFiles(layersB));
        string projectC = Path.Combine(dir, "projectC.json");
        await vm.SaveStudioProjectAsync(projectC);
        Assert.Contains("projectC_layers", await File.ReadAllTextAsync(projectC), StringComparison.OrdinalIgnoreCase);
        File.Delete(projectB);
        Directory.Delete(layersB, recursive: true);
        await vm.LoadStudioProjectAsync(projectC);
        Assert.Single(vm.StudioLayers);
        Assert.NotNull(vm.StudioPreviewBitmap);
    });

    [Fact]
    public Task DeletingLastSavedLayerWarnsOnCloseAndUndoRestoresCleanState() => host.Run(async (vm, dir) =>
    {
        string path = Path.Combine(dir, "one.png");
        await File.WriteAllBytesAsync(path, StandardImagePreviewTests.CreatePngBytes(17, 11));
        await vm.ImportStudioImagesAsync([path]);
        var layer = Assert.Single(vm.StudioLayers);
        layer.ZIndex = 7;
        vm.StudioTitle = "Saved project";
        await vm.SaveStudioProjectAsync(Path.Combine(dir, "one.json"));
        Assert.False(vm.IsStudioDirty);

        var prompt = new TestConfirmation(false);
        vm.InteractionService = prompt;
        vm.RemoveSelectedLayerCommand.Execute(null);
        Assert.Empty(vm.StudioLayers);
        Assert.True(vm.IsStudioDirty);
        Assert.False(await vm.ConfirmCanCloseWindowAsync());
        Assert.Equal(1, prompt.Count);

        vm.UndoStudioCommand.Execute(null);
        Assert.Same(layer, vm.SelectedStudioLayer);
        Assert.Equal(7, layer.ZIndex);
        Assert.Equal("Saved project", vm.StudioTitle);
        Assert.Equal("17 × 11", vm.StudioCanvasDimensionText);
        Assert.False(vm.IsStudioDirty);
        Assert.True(await vm.ConfirmCanCloseWindowAsync());
        Assert.Equal(1, prompt.Count);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task UndoIgnoresStaleMoveWhenLayerOrDestinationDisappears(bool removeMovedLayer) =>
        host.Run(async (vm, dir) =>
        {
            string path = Path.Combine(dir, "one.png");
            await File.WriteAllBytesAsync(path, StandardImagePreviewTests.CreatePngBytes(8, 8));
            await vm.ImportStudioImagesAsync([path, path]);
            vm.MoveSelectedLayerUpCommand.Execute(null);
            vm.StudioLayers.RemoveAt(removeMovedLayer ? 0 : 1);
            var remaining = vm.SelectedStudioLayer = Assert.Single(vm.StudioLayers);
            vm.UndoStudioCommand.Execute(null);
            Assert.Same(remaining, Assert.Single(vm.StudioLayers));
            Assert.Same(remaining, vm.SelectedStudioLayer);
            Assert.False(vm.CanUndoStudio);
        });

    [Fact]
    public Task AppendMoveFitAndUndoKeepRelativePosition() => host.Run(async (vm, dir) =>
    {
        var path = Path.Combine(dir, "layer.png");
        await File.WriteAllBytesAsync(path, StandardImagePreviewTests.CreatePngBytes(10, 6));
        await vm.ImportStudioImagesAsync([path]);
        var first = vm.SelectedStudioLayer!;
        vm.CommitStudioDragOffset(-5, -2);
        var prompt = new TestConfirmation(false);
        vm.InteractionService = prompt;
        await vm.ImportStudioImagesAsync([path]);
        var second = vm.SelectedStudioLayer!;
        Assert.Equal(0, prompt.Count);
        Assert.True(vm.AutoAlignSelectedLayerCommand.CanExecute(null));
        Assert.False(vm.MoveSelectedLayerDownCommand.CanExecute(null));
        vm.MoveSelectedLayerUpCommand.Execute(null);
        Assert.Same(second, vm.StudioLayers[0]);
        vm.UndoStudioCommand.Execute(null);
        Assert.Same(first, vm.StudioLayers[0]);
        await vm.FitStudioCanvasToLayersCommand.ExecuteAsync(null);
        Assert.Equal("15 × 8", vm.StudioCanvasDimensionText);
        Assert.Equal((0, 0), (first.OffsetX, first.OffsetY));
        Assert.Equal((5, 2), (second.OffsetX, second.OffsetY));
        vm.UndoStudioCommand.Execute(null);
        Assert.Equal("10 × 6", vm.StudioCanvasDimensionText);
        Assert.Equal((-5, -2), (first.OffsetX, first.OffsetY));
    });

    [Fact]
    public Task FitScaleCanvasBudgetAndRevisionConflict() => host.Run(async (vm, dir) =>
    {
        vm.StudioFitScale = 0.02;
        vm.AdjustStudioZoom(0.25);
        Assert.Equal("1%", vm.StudioZoomText);
        vm.StudioCanvasWidth = 16384;
        vm.StudioCanvasHeight = 16384;
        Assert.Equal(8192, vm.StudioCanvasHeight);
        var path = Path.Combine(dir, "layer.png");
        await File.WriteAllBytesAsync(path, StandardImagePreviewTests.CreatePngBytes(10, 6));
        var importing = vm.ImportStudioImagesAsync([path]);
        vm.StudioTitle = "newer edit";
        await importing;
        Assert.Empty(vm.StudioLayers);
        Assert.Equal("newer edit", vm.StudioTitle);
    });

    [Fact]
    public void HistoryEvictionKeepsSharedEncodedSourceUntilRestoration()
    {
        var session = new StudioSessionManager();
        var history = new StudioUndoHistory(2);
        byte[] bytes = [1, 2, 3];
        session.ImageCache["shared"] = bytes;
        var group = new SpriteGroupDefinition("pose", "Pose");
        var layer = new StudioLayerViewModel(new("one", "1", "shared", GroupId: group.GroupId));
        var second = new StudioLayerViewModel(new("two", "2", "shared", GroupId: group.GroupId));
        history.Push(new StudioUndoHistory.Removal(layer, 0, group, 0, "title", 4, 3, null), session);
        history.Push(new StudioUndoHistory.Removal(second, 1, group, 0, "title", 4, 3, null), session);
        session.RemoveAsset("shared");
        history.Push(new StudioUndoHistory.Move(layer, 1), session);
        Assert.IsType<StudioUndoHistory.Move>(history.Pop(session));
        var restored = Assert.IsType<StudioUndoHistory.Removal>(history.Pop(session));
        Assert.Same(bytes, session.ImageCache["shared"]);
        Assert.Same(group, restored.Group);
        Assert.Equal(1, restored.Index);
        Assert.False(history.CanUndo);
    }
}
