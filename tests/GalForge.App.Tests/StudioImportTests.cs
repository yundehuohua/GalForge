using GalForge.App.ViewModels;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class StudioImportTests(ViewModelHost host)
{
    [Fact]
    public Task PreviewLimitDoesNotDropLayersOnImport() => host.Run(async (vm, dir) =>
    {
        string file = Path.Combine(dir, "frames.png");
        await File.WriteAllTextAsync(file, "synthetic");
        Assert.True(await vm.OpenPathAsync(file));
        await ViewModelHost.WaitForPreview(vm);
        Assert.Equal(32, vm.PreviewSubImageCount);
        Assert.Contains("33", vm.PreviewNote);
        vm.NextPreviewFrameCommand.Execute(null);
        Assert.Contains("[2/33]", vm.PreviewInfo);
        Assert.Contains("偏移(1,0)", vm.PreviewInfo);

        await vm.SendSelectedToStudioAsync();
        Assert.Equal(33, vm.StudioLayers.Count);
        Assert.Equal(32, vm.StudioLayers[^1].OffsetX);
        Assert.Equal(33, vm.StudioPreviewBitmap!.PixelSize.Width);
        Assert.Equal(1, vm.SelectedTabIndex);
        Assert.Contains("已送入立绘合成", vm.StatusText);
        var first = vm.StudioLayers[0];
        vm.InteractionService = new TestConfirmation(false);
        await vm.SendSelectedToStudioAsync();
        Assert.Same(first, vm.StudioLayers[0]);
        Assert.Contains("已保留画布", vm.StatusText);
        Assert.False(vm.IsBusy);
    }, configure: registry => registry.AddImageDecoder(new FrameDecoder(33)));

    [Fact]
    public Task EmptyDecoderResultFallsBackToStandardImageOnImport() => host.Run(async (vm, dir) =>
    {
        var file = Path.Combine(dir, "frames.png");
        await File.WriteAllBytesAsync(file, StandardImagePreviewTests.CreatePngBytes(7, 8));
        Assert.True(await vm.OpenPathAsync(file));
        await ViewModelHost.WaitForPreview(vm);
        Assert.Equal(InspectorState.Error, vm.InspectorState);
        await vm.SendSelectedToStudioAsync();
        Assert.Single(vm.StudioLayers);
        Assert.Equal("7 × 8", vm.StudioCanvasDimensionText);
        Assert.NotNull(vm.StudioPreviewBitmap);
        Assert.False(vm.IsBusy);
    }, configure: registry => registry.AddImageDecoder(new FrameDecoder(0)));

    [Fact]
    public Task MultiSelectionPreservesOrderAndExportsSharedAssets() => host.Run(async (vm, dir) =>
    {
        var input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(input, "a.png"), StandardImagePreviewTests.CreatePngBytes(7, 2));
        await File.WriteAllBytesAsync(Path.Combine(input, "b.png"), StandardImagePreviewTests.CreatePngBytes(3, 8));
        Assert.True(await vm.OpenPathAsync(input));
        var a = vm.VisibleEntries.Single(n => n.Name == "a.png");
        var b = vm.VisibleEntries.Single(n => n.Name == "b.png");
        vm.UpdateSelectedFileNodes([b, a]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal(new[] { "b.png", "a.png" }, vm.StudioLayers.Select(l => l.DisplayName));
        Assert.Same(vm.StudioLayers[1], vm.SelectedStudioLayer);
        Assert.Equal("7 × 8", vm.StudioCanvasDimensionText);
        vm.StudioLayers.Add(new StudioLayerViewModel(new SpriteLayerDefinition(
            "duplicate", "hidden copy", vm.StudioLayers[0].SourceRef, ZIndex: 2, Visible: false)));
        var psd = Path.Combine(dir, "result.psd");
        await vm.ExportStudioPsdAsync(psd);
        Assert.True(File.Exists(psd), vm.StatusText);
        Assert.True((await File.ReadAllBytesAsync(psd)).AsSpan().StartsWith("8BPS"u8));
        Assert.Contains("3 层", vm.StatusText);
        vm.BatchTemplate = "output_{index:D2}.png";
        await vm.BatchExportStudioAsync(dir, webp: true);
        Assert.True(File.Exists(Path.Combine(dir, "output_01.webp")), vm.StatusText);
        Assert.False(vm.IsBusy);
    });

    [Fact]
    public Task ManifestPreservesGroupsAndSharedCompanionAfterClosingSource() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(input, "face.png"), StandardImagePreviewTests.CreatePngBytes(2, 2));
        await File.WriteAllTextAsync(Path.Combine(input, "layers.png"), "manifest");
        Assert.True(await vm.OpenPathAsync(input));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "layers.png")]);
        await vm.SendSelectedToStudioAsync();
        Assert.Single(vm.StudioGroups);
        Assert.Equal(2, vm.StudioLayers.Count);
        Assert.Equal(vm.StudioLayers[0].SourceRef, vm.StudioLayers[1].SourceRef);
        Assert.Equal(2, vm.StudioLayers[1].OffsetX);
        await vm.CloseRootCommand.ExecuteAsync(null);
        File.Delete(Path.Combine(input, "face.png"));
        await vm.RefreshStudioPreviewAsync();
        Assert.NotNull(vm.StudioPreviewBitmap);
        Assert.Equal(4, vm.StudioPreviewBitmap.PixelSize.Width);
    }, configure: registry => registry.AddSpriteMetadataReader(new ManifestReader()));

    [Fact]
    public Task KirikiriMetadataResolvesTlgFallbackAndDirectSlicesLoadSiblingOffsets() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        var basePng = StandardImagePreviewTests.CreatePngBytes(20, 30);
        var facePng = StandardImagePreviewTests.CreatePngBytes(8, 6);
        await File.WriteAllBytesAsync(Path.Combine(input, "hero_8818.tlg"), basePng);
        await File.WriteAllBytesAsync(Path.Combine(input, "hero_9120.tlg"), facePng);
        await File.WriteAllTextAsync(Path.Combine(input, "hero.txt"),
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\n" +
            "0\tbody\t0\t0\t20\t30\t8818\n" +
            "0\tface\t7\t11\t8\t6\t9120\n");

        // 1. Sending the metadata file resolves hero_8818.tlg / hero_9120.tlg even though the default ref ends in .png.
        Assert.True(await vm.OpenPathAsync(input));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "hero.txt")]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal(2, vm.StudioLayers.Count);
        Assert.Equal((0, 0), (vm.StudioLayers[0].OffsetX, vm.StudioLayers[0].OffsetY));
        Assert.Equal((7, 11), (vm.StudioLayers[1].OffsetX, vm.StudioLayers[1].OffsetY));
        Assert.Equal("20 × 30", vm.StudioCanvasDimensionText);

        // 2. Directly selecting the raw slice files auto-applies their exact coordinates from sibling hero.txt.
        vm.InteractionService = new TestConfirmation(true);
        await vm.ClearStudioCommand.ExecuteAsync(null);
        Assert.Empty(vm.StudioLayers);
        var body = vm.VisibleEntries.Single(n => n.Name == "hero_8818.tlg");
        var face = vm.VisibleEntries.Single(n => n.Name == "hero_9120.tlg");
        vm.UpdateSelectedFileNodes([body, face]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal(2, vm.StudioLayers.Count);
        Assert.Equal((0, 0), (vm.StudioLayers[0].OffsetX, vm.StudioLayers[0].OffsetY));
        Assert.Equal((7, 11), (vm.StudioLayers[1].OffsetX, vm.StudioLayers[1].OffsetY));
        Assert.Equal("20 × 30", vm.StudioCanvasDimensionText);
    }, configure: registry => registry.AddImageDecoder(new PngBytesAsTlgDecoder()));

    [Fact]
    public Task TitlePbdResolvesExtensionlessLayerFilenameAndOrdersForegroundAboveBackground() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(input, "title_bg0.png"), StandardImagePreviewTests.CreatePngBytes(16, 9));
        await File.WriteAllBytesAsync(Path.Combine(input, "title_logo.png"), StandardImagePreviewTests.CreatePngBytes(8, 4));
        await File.WriteAllBytesAsync(Path.Combine(input, "title_bg0_logo.pbd"), PreviewPipelineTests.BuildNs0Pbd(
            1920, 1080,
            (1, "logo", "title_logo", 0, 0, 1920, 1080),
            (2, "bg0", "title_bg0", 0, 0, 1920, 1080)));

        Assert.True(await vm.OpenPathAsync(input));
        var pbdNode = vm.VisibleEntries.Single(n => n.Name == "title_bg0_logo.pbd");
        Assert.Equal("立绘元数据", GalForge.App.Presentation.UiFormat.KindLabel(pbdNode));
        Assert.False(pbdNode.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage));

        vm.UpdateSelectedFileNodes([pbdNode]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal("1920 × 1080", vm.StudioCanvasDimensionText);
        Assert.Equal(["bg0", "logo"], vm.StudioLayers.Select(l => l.DisplayName));
        Assert.NotEqual("title_bg0", vm.StudioLayers[0].SourceRef);
        Assert.NotEqual("title_logo", vm.StudioLayers[1].SourceRef);
    });

    [Fact]
    public Task KirikiriNs0PbdDirectAndSiblingSliceAlignment() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(input, "hero_8818.tlg"), StandardImagePreviewTests.CreatePngBytes(100, 220));
        await File.WriteAllBytesAsync(Path.Combine(input, "hero_9120.tlg"), StandardImagePreviewTests.CreatePngBytes(40, 30));
        await File.WriteAllBytesAsync(Path.Combine(input, "hero.pbd"), PreviewPipelineTests.BuildNs0Pbd(
            200, 300,
            (9120, "face", "hero_9120", 120, 85, 40, 30),
            (8818, "body", "hero_8818", 40, 20, 100, 220)));
        // Non-coordinate obfuscated .sinfo must be skipped in favor of sibling hero.pbd.
        await File.WriteAllBytesAsync(Path.Combine(input, "hero.sinfo"),
            PreviewPipelineTests.WrapKirikiriMode1("name,value\r\nface,1\r\n"));

        Assert.True(await vm.OpenPathAsync(input));
        var pbdNode = vm.VisibleEntries.Single(n => n.Name == "hero.pbd");
        vm.UpdateSelectedFileNodes([pbdNode]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal("200 × 300", vm.StudioCanvasDimensionText);
        Assert.Equal(["body", "face"], vm.StudioLayers.Select(l => l.DisplayName));
        Assert.Equal((40, 20), (vm.StudioLayers[0].OffsetX, vm.StudioLayers[0].OffsetY));
        Assert.Equal((120, 85), (vm.StudioLayers[1].OffsetX, vm.StudioLayers[1].OffsetY));

        // Multi-selecting raw slices pulls exact coordinates from sibling hero.pbd.
        vm.InteractionService = new TestConfirmation(true);
        await vm.ClearStudioCommand.ExecuteAsync(null);
        var body = vm.VisibleEntries.Single(n => n.Name == "hero_8818.tlg");
        var face = vm.VisibleEntries.Single(n => n.Name == "hero_9120.tlg");
        vm.UpdateSelectedFileNodes([body, face]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal("200 × 300", vm.StudioCanvasDimensionText);
        Assert.Equal((40, 20), (vm.StudioLayers[0].OffsetX, vm.StudioLayers[0].OffsetY));
        Assert.Equal((120, 85), (vm.StudioLayers[1].OffsetX, vm.StudioLayers[1].OffsetY));

        // Adding slices one by one also keeps exact canvas size (no offsetX + canvasW inflation).
        await vm.ClearStudioCommand.ExecuteAsync(null);
        vm.UpdateSelectedFileNodes([body]);
        await vm.SendSelectedToStudioAsync();
        vm.UpdateSelectedFileNodes([face]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal("200 × 300", vm.StudioCanvasDimensionText);
        Assert.Equal((40, 20), (vm.StudioLayers[0].OffsetX, vm.StudioLayers[0].OffsetY));
        Assert.Equal((120, 85), (vm.StudioLayers[1].OffsetX, vm.StudioLayers[1].OffsetY));
    }, configure: registry => registry.AddImageDecoder(new PngBytesAsTlgDecoder()));

    private sealed class PngBytesAsTlgDecoder : IImageDecoder
    {
        public string FormatId => "test.tlg.alias";
        public string DisplayName => "Test TLG";
        public string EngineFamily => "Kirikiri";
        public IReadOnlyList<string> KnownExtensions => [".tlg"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            virtualName.EndsWith(".tlg", StringComparison.OrdinalIgnoreCase)
                ? new(FormatId, 1, ["Test TLG"])
                : FormatProbeResult.NoMatch(FormatId);

        public async ValueTask<Result<DecodedImageSet>> DecodeAsync(
            string virtualName, IBinarySource source, OperationContext context)
        {
            byte[] bytes = await source.ReadAllBytesBoundedAsync(context.Limits.MaxDecodedImageBytes, context.CancellationToken);
            var decoded = GalForge.Studio.StraightAlphaImageDecoder.DecodeBytes(bytes, context.Limits, virtualName);
            return decoded.IsSuccess
                ? Result<DecodedImageSet>.Ok(new([decoded.Value]))
                : decoded.MapFailure<DecodedImageSet>();
        }
    }

    private sealed class ManifestReader : ISpriteMetadataReader
    {
        public string FormatId => "test.manifest";
        public string DisplayName => "Test manifest";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".png"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            virtualName == "layers.png" ? new(FormatId, 1, ["Synthetic manifest"]) : FormatProbeResult.NoMatch(FormatId);

        public ValueTask<Result<IReadOnlyList<SpriteCompositionDefinition>>> ReadAsync(
            string virtualName, IBinarySource source, OperationContext context) =>
            ValueTask.FromResult(Result<IReadOnlyList<SpriteCompositionDefinition>>.Ok([
                new("sprite", "Sprite", 4, 2, [new("face", "Face", true)],
                    [new("a", "left", "face.png", GroupId: "face"),
                     new("b", "right", "face.png", OffsetX: 2, Visible: false, GroupId: "face")])
            ]));
    }

    private sealed class FrameDecoder(int count) : IImageDecoder
    {
        public string FormatId => "test.frames";
        public string DisplayName => "Synthetic frames";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".png"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            new(FormatId, 1, ["Synthetic frames"]);

        public ValueTask<Result<DecodedImageSet>> DecodeAsync(
            string virtualName, IBinarySource source, OperationContext context)
        {
            var frames = Enumerable.Range(0, count)
                .Select(i => new DecodedImage(1, 1, [1, 2, 3, 255]) { OffsetX = i }).ToArray();
            return ValueTask.FromResult(Result<DecodedImageSet>.Ok(new(frames) { CanvasWidth = count, CanvasHeight = 1 }));
        }
    }
}
