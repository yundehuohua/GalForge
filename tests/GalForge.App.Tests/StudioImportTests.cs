using GalForge.App.ViewModels;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using SkiaSharp;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class StudioImportTests(ViewModelHost host)
{
    [Theory]
    [InlineData("hero")]
    [InlineData("hero_0")]
    public Task OutfitTableSelectsWholeBundlesAndSurvivesReopening(string stem) => host.Run(async (vm, dir) =>
    {
        var colors = new[] { SKColors.Blue, SKColors.Red, SKColors.Yellow, SKColors.White, SKColors.Green };
        for (int i = 0; i < colors.Length; i++)
        {
            using var bitmap = new SKBitmap(i >= 3 ? 4 : 1, 1);
            bitmap.Erase(colors[i]);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(Path.Combine(dir, $"{stem}_{i}.png"), png.ToArray());
        }
        // The table is in front-to-back order. Identical aliases must not emit
        // duplicates, and an incomplete expression must not emit a bare body.
        var table = Path.Combine(dir, stem + ".txt");
        await File.WriteAllTextAsync(table,
            "#layer_type\tname\tleft\ttop\twidth\theight\tvisible\tlayer_id\tgroup_layer_id\n" +
            "0\t髪\t2\t0\t1\t1\t0\t2\n" +
            "0\t01　ベース　02\t1\t0\t1\t1\t0\t1\n" +
            "2\t表情差分\t0\t0\t0\t0\t0\t10\n" +
            "0\t01\t1\t0\t1\t1\t0\t0\t10\n" +
            "0\tコート\t0\t0\t4\t1\t1\t3\n" +
            "0\tコート腕\t0\t0\t4\t1\t0\t4\n");
        var info = Path.Combine(dir, "hero_info.txt");
        await File.WriteAllTextAsync(info,
            "dress\tcoat\tdiff\t1\tコート\ndress\tcoat\tdiff\t1\t髪\n" +
            "dress\talias\tdiff\t1\tコート\ndress\talias\tdiff\t1\t髪\n" +
            "dress\tcoat\tdiff\t2\tコート腕\ndress\tcoat\tdiff\t2\t髪\n" +
            "face\t01\tbase\t表情差分/01\nface\t02\tbase\t01　ベース　02\n" +
            "face\t03\tbase\t表情差分/01\nface\t03\tbase\tmissing\n");
        Assert.True(await vm.OpenPathAsync(dir));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == stem + ".txt")]);
        await vm.SendSelectedToStudioAsync();
        Assert.Contains("按组合表", vm.StudioBatchComboSummary);
        Assert.Equal("合成全部 (4)", vm.StudioBatchButtonText);
        Assert.Equal(["3", "0", "2"], vm.StudioLayers.Where(l => l.Visible).Select(l => l.LayerId));

        string project = Path.Combine(dir, "portable.json");
        await vm.SaveStudioProjectAsync(project);
        await vm.CloseRootCommand.ExecuteAsync(null);
        File.Delete(info);
        vm.InteractionService = new TestConfirmation(true);
        await vm.ClearStudioCommand.ExecuteAsync(null);
        await vm.LoadStudioProjectAsync(project);
        Assert.Equal("合成全部 (4)", vm.StudioBatchButtonText);
        vm.BatchTemplate = "{dress}_{face}.png";
        string output = Path.Combine(dir, "output");
        await vm.BatchExportStudioAsync(output, webp: false);
        Assert.Equal(4, Directory.GetFiles(output, "*.png").Length);
        for (int pose = 1; pose <= 2; pose++)
        for (int face = 1; face <= 2; face++)
        {
            using var bitmap = SKBitmap.Decode(Path.Combine(output, $"coat_{pose}_0{face}.png"));
            Assert.Equal(colors[pose + 2], bitmap.GetPixel(0, 0));
            Assert.Equal(colors[face - 1], bitmap.GetPixel(1, 0));
            Assert.Equal(colors[2], bitmap.GetPixel(2, 0));
        }
    });

    [Theory]
    [InlineData("hero_a_0")]
    [InlineData("hero_a")]
    public Task PbdSinfoPairsMouthWithFaceEvenAfterHidingAllLayers(string stem) => host.Run(async (vm, dir) =>
    {
        var colors = new[] { SKColors.White, SKColors.Green, SKColors.Blue, SKColors.Red,
            SKColors.Yellow, SKColors.Black, SKColors.Pink, SKColors.Purple };
        for (int i = 0; i < colors.Length; i++)
        {
            using var bitmap = new SKBitmap(i < 2 ? 5 : i < 4 ? 2 : 1, 1);
            bitmap.Erase(colors[i]);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(Path.Combine(dir, $"part{i}.png"), png.ToArray());
        }
        await File.WriteAllBytesAsync(Path.Combine(dir, stem + ".pbd"), PreviewPipelineTests.BuildNs0Pbd(5, 1,
            (7, "pin", "part7.png", 4, 0, 1, 1), (6, "cheek", "part6.png", 3, 0, 1, 1),
            (5, "mouth_B", "part5.png", 2, 0, 1, 1), (4, "mouth_A", "part4.png", 2, 0, 1, 1),
            (3, "B", "part3.png", 1, 0, 2, 1), (2, "A", "part2.png", 1, 0, 2, 1),
            (1, "■服２", "part1.png", 0, 0, 5, 1), (0, "■服１", "part0.png", 0, 0, 5, 1)));
        await File.WriteAllBytesAsync(Path.Combine(dir, "hero_a.sinfo"), PreviewPipelineTests.WrapKirikiriMode1(
            "dress\tcoat\tdiff\ta\t■服１\ndress\tcoat\tdiff\tb\t■服２\ndress\tcoat\tdiff\tb\tpin\n" +
            "face\t01\tA\nface\t02\tB\naddgroup\tm\nadd\tm00\tdummy\nadd\tm02\tmouth_B\nadd\tm01\tmouth_A\n" +
            "addgroup\th\nadd\th1\tcheek\nadd\th0\tdummy\n"));
        Assert.True(await vm.OpenPathAsync(dir));
        var node = vm.VisibleEntries.Single(n => n.Name == stem + ".pbd");
        vm.SelectedFileNode = node;
        vm.UpdateSelectedFileNodes([node]);
        await ViewModelHost.WaitForPreview(vm);
        Assert.Contains("组合表：服装与姿势 × 2 · 表情 × 2 · 脸红 × 2", vm.PreviewText);
        await vm.SendSelectedToStudioAsync();
        Assert.Contains("按组合表", vm.StudioBatchComboSummary);
        Assert.Equal("合成全部 (8)", vm.StudioBatchButtonText);
        var project = Path.Combine(dir, "saved.json");
        await vm.SaveStudioProjectAsync(project);
        vm.InteractionService = new TestConfirmation(true);
        await vm.LoadStudioProjectAsync(project);
        Assert.Equal("合成全部 (8)", vm.StudioBatchButtonText);
        vm.HideAllLayersCommand.Execute(null);
        vm.BatchTemplate = "{dress}_{face}_{blush}.png";
        string output = Path.Combine(dir, "out");
        await vm.BatchExportStudioAsync(output, webp: false);
        Assert.Equal(8, Directory.GetFiles(output, "*.png").Length);
        for (int pose = 0; pose < 2; pose++)
        for (int face = 0; face < 2; face++)
        for (int blush = 0; blush < 2; blush++)
        {
            using var pixels = SKBitmap.Decode(Path.Combine(output, $"coat_{(char)('a' + pose)}_0{face + 1}_h{blush}.png"));
            Assert.Equal(colors[pose], pixels.GetPixel(0, 0));
            Assert.Equal(colors[2 + face], pixels.GetPixel(1, 0));
            Assert.Equal(colors[4 + face], pixels.GetPixel(2, 0));
            Assert.Equal(colors[blush == 0 ? pose : 6], pixels.GetPixel(3, 0));
            Assert.Equal(colors[pose == 0 ? pose : 7], pixels.GetPixel(4, 0));
        }
        Assert.All(vm.StudioLayers, l => Assert.False(l.Visible));
    });

    [Fact]
    public Task SinfoRestrictsFaceCodesToTheirOutfitAndMatchesUniqueMouthNames() => host.Run(async (vm, dir) =>
    {
        var names = new[] { "mouth_B", "mouth_A", "B", "A", "jacket", "coat" };
        var pixels = StandardImagePreviewTests.CreatePngBytes(2, 2);
        foreach (var name in names) await File.WriteAllBytesAsync(Path.Combine(dir, name + ".png"), pixels);
        await File.WriteAllBytesAsync(Path.Combine(dir, "hero_2.pbd"), PreviewPipelineTests.BuildNs0Pbd(2, 2,
            names.Select((name, i) => (i, name, name + ".png", 0, 0, 2, 2)).ToArray()));
        await File.WriteAllTextAsync(Path.Combine(dir, "hero.sinfo"),
            "dress\tcoat\tdiff\ta\tcoat\ndress\tjacket\tdiff\tb\tjacket\n" +
            "face\t01@jacket\tB\nface\t01@coat\tA\nface\t02@coat\tB\naddgroup\tm\n" +
            "add\tm01@coat\tmouth_A１\nadd\tm01@jacket\tmouth_B\nadd\tm02@coat\tmouth_B\n");
        Assert.True(await vm.OpenPathAsync(dir));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "hero_2.pbd")]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal(["coat", "A", "mouth_A"], vm.StudioLayers.Where(l => l.Visible).Select(l => l.DisplayName));
        Assert.Equal("合成全部 (3)", vm.StudioBatchButtonText);
        vm.BatchTemplate = "{dress}_{face}.png";
        string output = Path.Combine(dir, "out");
        await vm.BatchExportStudioAsync(output, webp: false);
        Assert.Equal(["coat_a_01.png", "coat_a_02.png", "jacket_b_01.png"],
            Directory.GetFiles(output).Select(Path.GetFileName).Order());
    });

    [Fact]
    public Task BrokenFaceBundlesDoNotLeaveVisibleOverlaysOnEveryExpression() => host.Run(async (vm, dir) =>
    {
        var colors = new[] { SKColors.White, SKColors.Blue, SKColors.Red, SKColors.Black, SKColors.Black, SKColors.Black };
        for (int i = 0; i < colors.Length; i++)
        {
            using var bitmap = new SKBitmap(1, 1);
            bitmap.Erase(colors[i]);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(Path.Combine(dir, $"hero_{i}.png"), png.ToArray());
        }
        await File.WriteAllTextAsync(Path.Combine(dir, "hero.txt"),
            "#layer_type\tname\tleft\ttop\twidth\theight\tvisible\tlayer_id\n" +
            "0\tduplicate\t0\t0\t1\t1\t1\t5\n0\tduplicate\t0\t0\t1\t1\t0\t4\n" +
            "0\tpartial\t0\t0\t1\t1\t1\t3\n0\tred\t0\t0\t1\t1\t0\t2\n" +
            "0\tblue\t0\t0\t1\t1\t1\t1\n0\tbody\t0\t0\t1\t1\t1\t0\n");
        await File.WriteAllTextAsync(Path.Combine(dir, "hero_info.txt"),
            "dress\tcoat\tbase\tbody\nface\t01\tbase\tblue\nface\t02\tbase\tred\n" +
            "face\t03\tbase\tmissing\nface\t03\tbase\tpartial\nface\t04\tbase\tduplicate\n");
        Assert.True(await vm.OpenPathAsync(dir));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "hero.txt")]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal("合成全部 (2)", vm.StudioBatchButtonText);
        Assert.Equal(["0", "1"], vm.StudioLayers.Where(l => l.Visible).Select(l => l.LayerId));
        var output = Path.Combine(dir, "out");
        await vm.BatchExportStudioAsync(output, webp: false);
        for (int i = 1; i <= 2; i++)
        {
            using var bitmap = SKBitmap.Decode(Path.Combine(output, $"hero_{i:D4}.png"));
            Assert.Equal(colors[i], bitmap.GetPixel(0, 0));
        }
    });

    [Fact]
    public Task ExplicitOrderAndManualOverridesSurviveSaveAndUndo() => host.Run(async (vm, dir) =>
    {
        await File.WriteAllBytesAsync(Path.Combine(dir, "part.png"), StandardImagePreviewTests.CreatePngBytes(2, 2));
        await File.WriteAllTextAsync(Path.Combine(dir, "ordered.json"), """
            {"width":2,"height":2,"layers":[
              {"name":"body","source":"part.png","z":30},
              {"name":"face","source":"part.png","z":10},
              {"name":"eyes","source":"part.png","z":20}]}
            """);
        Assert.True(await vm.OpenPathAsync(dir));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "ordered.json")]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal(["face", "eyes", "body"], vm.StudioLayers.Select(l => l.DisplayName));
        vm.SelectedStudioLayer = vm.StudioLayers[^1];
        vm.MoveSelectedLayerToBackCommand.Execute(null);
        Assert.Equal(["body", "face", "eyes"], vm.StudioLayers.Select(l => l.DisplayName));
        vm.UndoStudioCommand.Execute(null);
        Assert.Equal(["face", "eyes", "body"], vm.StudioLayers.Select(l => l.DisplayName));
        vm.SelectedStudioLayer = vm.StudioLayers[0];
        vm.MoveSelectedLayerToFrontCommand.Execute(null);
        Assert.Equal(["eyes", "body", "face"], vm.StudioLayers.Select(l => l.DisplayName));
        string path = Path.Combine(dir, "saved.json");
        await vm.SaveStudioProjectAsync(path);
        vm.InteractionService = new TestConfirmation(true);
        await vm.LoadStudioProjectAsync(path);
        Assert.Equal(["eyes", "body", "face"], vm.StudioLayers.Select(l => l.DisplayName));
    });

    [Fact]
    public Task AppendedExpressionDrawsAboveSparseSourceDepths() => host.Run(async (vm, dir) =>
    {
        var body = Path.Combine(dir, "body.png");
        var face = Path.Combine(dir, "face.png");
        await File.WriteAllBytesAsync(body, StandardImagePreviewTests.CreatePngBytes(6, 10));
        await File.WriteAllBytesAsync(face, StandardImagePreviewTests.CreatePngBytes(2, 2));
        await vm.ImportStudioImagesAsync([body]);
        vm.StudioLayers[0].ZIndex = 100;
        await vm.ImportStudioImagesAsync([face]);
        Assert.True(vm.StudioLayers[1].ZIndex > vm.StudioLayers[0].ZIndex);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BodyNeverCoversFaceInPreviewOrBatch(bool bodyFirst) => host.Run(async (vm, dir) =>
    {
        var colors = new[] { SKColors.White, SKColors.Blue, SKColors.Red };
        for (int i = 0; i < colors.Length; i++)
        {
            using var bitmap = new SKBitmap(i == 0 ? 6 : 2, i == 0 ? 10 : 2);
            bitmap.Erase(colors[i]);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(Path.Combine(dir, $"hero_{i}.png"), png.ToArray());
        }
        var rows = new[]
        {
            (0, "body", "hero_0", 0, 0, 6, 10),
            (1, "表情01", "hero_1", 2, 1, 2, 2),
            (2, "表情02", "hero_2", 2, 1, 2, 2)
        };
        if (!bodyFirst) Array.Reverse(rows);
        await File.WriteAllBytesAsync(Path.Combine(dir, "hero.pbd"), PreviewPipelineTests.BuildNs0Pbd(6, 10, rows));
        Assert.True(await vm.OpenPathAsync(dir));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "hero.pbd")]);
        await vm.SendSelectedToStudioAsync();
        var output = Path.Combine(dir, "out");
        await vm.BatchExportStudioAsync(output, webp: false);
        var faces = new List<SKColor>();
        foreach (string file in Directory.GetFiles(output, "*.png"))
        {
            using var bitmap = SKBitmap.Decode(file);
            Assert.Equal(colors[0], bitmap.GetPixel(2, 8));
            faces.Add(bitmap.GetPixel(2, 1));
        }
        Assert.Equal(2, faces.Count);
        Assert.Contains(SKColors.Blue, faces);
        Assert.Contains(SKColors.Red, faces);
        Assert.Equal("body", vm.StudioLayers[0].DisplayName);
        using var pixels = Assert.IsType<Avalonia.Media.Imaging.WriteableBitmap>(vm.StudioPreviewBitmap).Lock();
        int pixel = System.Runtime.InteropServices.Marshal.ReadInt32(pixels.Address, pixels.RowBytes + 2 * 4);
        Assert.Contains(new SKColor((uint)pixel), faces);
    });

    [Fact]
    public Task MetadataExportsEveryEyeAndMouthPairAtItsOffsetAndProtectsExistingFiles() => host.Run(async (vm, dir) =>
    {
        var input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(dir, "output")).FullName;
        var colors = new[] { SKColors.White, SKColors.Blue, SKColors.Red, SKColors.Green, SKColors.Yellow };
        for (int i = 0; i < colors.Length; i++)
        {
            using var bitmap = new SKBitmap(i == 0 ? 3 : 1, 1);
            bitmap.Erase(colors[i]);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(Path.Combine(input, $"hero_{i}.png"), png.ToArray());
        }
        await File.WriteAllTextAsync(Path.Combine(input, "hero.json"), """
            {"width":3,"height":1,"layers":[
              {"layer_id":0,"name":"body"},
              {"layer_id":10,"name":"目","layers":[
                {"layer_id":1,"name":"open","left":1},{"layer_id":2,"name":"closed","left":1,"visible":false}]},
              {"layer_id":11,"name":"嘴型","layers":[
                {"layer_id":3,"name":"a","left":2},{"layer_id":4,"name":"b","left":2,"visible":false}]}]}
            """);
        Assert.True(await vm.OpenPathAsync(input));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "hero.json")]);
        await vm.SendSelectedToStudioAsync();
        Assert.True(vm.InferStudioGroups, vm.StatusText);
        Assert.Equal("合成全部 (4)", vm.StudioBatchButtonText);
        Assert.Contains("目", vm.StudioBatchComboSummary);
        var visible = vm.StudioLayers.Select(l => l.Visible).ToArray();
        await vm.BatchExportStudioAsync(output, webp: false);
        Assert.Equal(4, Directory.GetFiles(output, "*.png").Length);
        for (int i = 0; i < 4; i++)
        {
            using var bitmap = SKBitmap.Decode(Path.Combine(output, $"hero_{i + 1:D4}.png"));
            Assert.Equal(colors[0], bitmap.GetPixel(0, 0));
            Assert.Equal(colors[1 + i / 2], bitmap.GetPixel(1, 0));
            Assert.Equal(colors[3 + i % 2], bitmap.GetPixel(2, 0));
        }
        Assert.Equal(visible, vm.StudioLayers.Select(l => l.Visible));
        var first = Path.Combine(output, "hero_0001.png");
        await File.WriteAllTextAsync(first, "preserve");
        vm.InteractionService = new TestConfirmation(false);
        await vm.BatchExportStudioAsync(output, webp: false);
        Assert.Equal("preserve", await File.ReadAllTextAsync(first));
        Assert.False(vm.IsBusy);
        await vm.BatchExportStudioAsync(output, webp: true);
        Assert.Equal(4, Directory.GetFiles(output, "*.webp").Length);
        vm.InferStudioGroups = false;
        Assert.Equal("合成全部 (1)", vm.StudioBatchButtonText);
    });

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
        Assert.True(vm.InferStudioGroups);
        Assert.Equal(["body", "face"], vm.StudioLayers.Select(l => l.DisplayName));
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

    [Fact]
    public Task VariantPickerSubsetFilterRenderOptionsAndPsdVisibleOnlyWorkEndToEnd() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "in")).FullName;
        string output = Directory.CreateDirectory(Path.Combine(dir, "out")).FullName;
        await WriteSolidPng(Path.Combine(input, "hero_0.png"), 12, 12, SKColors.Blue);
        await WriteSolidPng(Path.Combine(input, "hero_1.png"), 12, 12, SKColors.Green);
        await WriteSolidPng(Path.Combine(input, "hero_2.png"), 4, 4, SKColors.Red);
        await WriteSolidPng(Path.Combine(input, "hero_3.png"), 4, 4, SKColors.Yellow);
        await File.WriteAllTextAsync(Path.Combine(input, "hero.txt"),
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\n" +
            "0\tbodyA\t0\t0\t12\t12\t0\t1\n" +
            "0\tbodyB\t0\t0\t12\t12\t1\t0\n" +
            "0\tface1\t4\t4\t4\t4\t2\t1\n" +
            "0\tface2\t4\t4\t4\t4\t3\t0\n");
        await File.WriteAllTextAsync(Path.Combine(input, "hero_info.txt"),
            "dress\tu1\tdiff\tp1\tbodyA\n" +
            "dress\tu2\tdiff\tp1\tbodyB\n" +
            "face\tf1\tbase\tface1\n" +
            "face\tf2\tbase\tface2\n");

        Assert.True(await vm.OpenPathAsync(input));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "hero.txt")]);
        await vm.SendSelectedToStudioAsync();
        Assert.True(vm.HasStudioVariantAxes);
        Assert.Equal(["dress", "face"], vm.StudioVariantAxes.Select(a => a.Id));
        Assert.Contains(vm.StudioTemplateTokens, t => t.Token == "{dress}");
        Assert.Contains(vm.StudioTemplateTokens, t => t.Token == "{face}");

        var dressAxis = vm.StudioVariantAxes.Single(a => a.Id == "dress");
        dressAxis.NextOptionCommand.Execute(null);
        Assert.True(vm.StudioLayers.Single(l => l.DisplayName == "bodyB").Visible);
        Assert.False(vm.StudioLayers.Single(l => l.DisplayName == "bodyA").Visible);
        Assert.True(vm.CanUndoStudio);
        vm.UndoStudioCommand.Execute(null);
        Assert.True(vm.StudioLayers.Single(l => l.DisplayName == "bodyA").Visible);
        Assert.True(vm.CanRedoStudio);
        vm.RedoStudioCommand.Execute(null);
        Assert.True(vm.StudioLayers.Single(l => l.DisplayName == "bodyB").Visible);

        vm.BatchTemplate = "{name}.png";
        vm.InsertBatchTokenCommand.Execute("{dress}");
        vm.InsertBatchTokenCommand.Execute("{face}");
        Assert.Equal("{name}_{dress}_{face}.png", vm.BatchTemplate);

        // Subset filter: only u2 + f2 -> 1 image.
        dressAxis.SelectOnlyCurrentForBatchCommand.Execute(null);
        var faceAxis = vm.StudioVariantAxes.Single(a => a.Id == "face");
        faceAxis.FilteredBatchChoices.Single(c => c.Key == "f1").IsIncludedInBatch = false;
        Assert.True(vm.HasActiveBatchSubsetFilter);
        Assert.Equal("合成所选 (1)", vm.StudioBatchButtonText);
        Assert.Contains("hero_u2_p1_f2.png", vm.StudioBatchSampleName);

        vm.TrimOnExport = true;
        vm.StudioTrimPadding = 2;
        vm.LimitStudioExportSize = true;
        vm.StudioMaxExportWidth = 16;
        vm.StudioMaxExportHeight = 16;
        await vm.BatchExportStudioAsync(output, webp: false);
        var files = Directory.GetFiles(output, "*.png");
        var exported = Assert.Single(files);
        Assert.Equal("hero_u2_p1_f2.png", Path.GetFileName(exported));

        vm.PsdExportVisibleOnly = true;
        string psdVis = Path.Combine(dir, "vis.psd");
        await vm.ExportStudioPsdAsync(psdVis);
        Assert.True(File.Exists(psdVis));
        Assert.Contains("2 层", vm.StatusText);

        vm.PsdExportVisibleOnly = false;
        string psdAll = Path.Combine(dir, "all.psd");
        await vm.ExportStudioPsdAsync(psdAll);
        Assert.Contains("4 层", vm.StatusText);
    });

    [Fact]
    public Task LayerSearchSoloAndRedoPreserveDeletedAssets() => host.Run(async (vm, dir) =>
    {
        string a = Path.Combine(dir, "a.png");
        string b = Path.Combine(dir, "b.png");
        await WriteSolidPng(a, 4, 4, SKColors.Red);
        await WriteSolidPng(b, 4, 4, SKColors.Blue);
        await vm.ImportStudioImagesAsync([a, b]);
        Assert.Equal(2, vm.FilteredStudioLayers.Count);

        vm.StudioLayerSearchQuery = "b.png";
        Assert.Single(vm.FilteredStudioLayers);
        Assert.Equal("1/2", vm.StudioLayerCountText);
        vm.ClearStudioLayerFilterCommand.Execute(null);
        Assert.Equal(2, vm.FilteredStudioLayers.Count);

        vm.SelectedStudioLayer = vm.StudioLayers[0];
        vm.SoloSelectedLayerCommand.Execute(null);
        Assert.Equal([true, false], vm.StudioLayers.Select(l => l.Visible));
        vm.ShowOnlyVisibleStudioLayers = true;
        Assert.Single(vm.FilteredStudioLayers);
        vm.ShowOnlyVisibleStudioLayers = false;

        vm.RemoveSelectedLayerCommand.Execute(null);
        Assert.Single(vm.StudioLayers);
        vm.UndoStudioCommand.Execute(null);
        Assert.Equal(2, vm.StudioLayers.Count);
        vm.RedoStudioCommand.Execute(null);
        Assert.Single(vm.StudioLayers);
        vm.UndoStudioCommand.Execute(null);
        Assert.Equal(2, vm.StudioLayers.Count);
        await vm.RefreshStudioPreviewAsync();
        Assert.NotNull(vm.StudioPreviewBitmap);
    });

    [Fact]
    public Task BatchComposeSelectedMetadataExportsEachCharacterAndSkipsBroken() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "chars")).FullName;
        string output = Directory.CreateDirectory(Path.Combine(dir, "out")).FullName;
        await WriteSolidPng(Path.Combine(input, "alice_0.png"), 6, 6, SKColors.Red);
        await File.WriteAllTextAsync(Path.Combine(input, "alice.txt"),
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\n0\tbody\t0\t0\t6\t6\t0\t1\n");
        await WriteSolidPng(Path.Combine(input, "bob_0.png"), 6, 6, SKColors.Green);
        await File.WriteAllTextAsync(Path.Combine(input, "bob.txt"),
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\n0\tbody\t0\t0\t6\t6\t0\t1\n");
        await File.WriteAllTextAsync(Path.Combine(input, "broken.txt"),
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\n0\tbody\t0\t0\t6\t6\t0\t1\n");

        Assert.True(await vm.OpenPathAsync(input));
        var selected = vm.VisibleEntries.Where(n => n.Name is "alice.txt" or "bob.txt" or "broken.txt").ToArray();
        vm.UpdateSelectedFileNodes(selected);
        Assert.True(vm.CanBatchComposeSelectedMetadata);
        await vm.BatchComposeSelectedMetadataAsync(output, webp: false);

        Assert.True(Directory.Exists(Path.Combine(output, "alice")));
        Assert.True(Directory.Exists(Path.Combine(output, "bob")));
        Assert.Single(Directory.GetFiles(Path.Combine(output, "alice"), "*.png"));
        Assert.Single(Directory.GetFiles(Path.Combine(output, "bob"), "*.png"));
        Assert.Contains("2/3", vm.StatusText);
    });

    [Fact]
    public Task BatchComposePreflightMatchesResolvedFoldersAndOnlyOverwritesAuthorizedFiles() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "chars")).FullName;
        string output = Directory.CreateDirectory(Path.Combine(dir, "out")).FullName;
        await WriteSolidPng(Path.Combine(input, "hero_0.png"), 4, 4, SKColors.Blue);
        await File.WriteAllTextAsync(Path.Combine(input, "pack_one.pack"), "multi");
        await File.WriteAllTextAsync(Path.Combine(input, "empty.pack"), "single");

        string authorizedDir = Directory.CreateDirectory(Path.Combine(output, "hero.v2")).FullName;
        string authorizedFile = Path.Combine(authorizedDir, "hero.v2_0001.png");
        await File.WriteAllTextAsync(authorizedFile, "old-authorized");
        await File.WriteAllTextAsync(Path.Combine(authorizedDir, "unrelated.txt"), "keep-unrelated");
        string guessedDir = Directory.CreateDirectory(Path.Combine(output, "pack_one")).FullName;
        await File.WriteAllTextAsync(Path.Combine(guessedDir, "hero_0001.png"), "keep-guessed");

        Assert.True(await vm.OpenPathAsync(input));
        vm.UpdateSelectedFileNodes([
            vm.VisibleEntries.Single(n => n.Name == "pack_one.pack"),
            vm.VisibleEntries.Single(n => n.Name == "empty.pack")]);
        Assert.True(vm.CanBatchComposeSelectedMetadata);

        var decline = new TestConfirmation(false);
        vm.InteractionService = decline;
        await vm.BatchComposeSelectedMetadataAsync(output, webp: false);
        Assert.Equal(1, decline.Count);
        Assert.Contains("已取消", vm.StatusText);
        Assert.Equal("old-authorized", await File.ReadAllTextAsync(authorizedFile));
        Assert.False(Directory.Exists(Path.Combine(output, "_CON")));
        Assert.False(Directory.Exists(Path.Combine(output, "empty_2")));
        Assert.False(Directory.Exists(Path.Combine(output, "empty_3")));
        Assert.False(vm.IsBusy);

        var confirm = new TestConfirmation(true) { Pending = new() };
        vm.InteractionService = confirm;
        var running = vm.BatchComposeSelectedMetadataAsync(output, webp: false);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            while (confirm.Count == 0) await Task.Delay(5, timeout.Token);
        // Created after preflight: not part of the authorized set, so it must survive this run.
        string lateDir = Directory.CreateDirectory(Path.Combine(output, "empty_3")).FullName;
        string lateFile = Path.Combine(lateDir, "other_0001.png");
        await File.WriteAllTextAsync(lateFile, "late-unauthorized");
        confirm.Pending.SetResult(true);
        await running;

        Assert.Equal(1, confirm.Count);
        Assert.True(Directory.Exists(Path.Combine(output, "_CON")));
        Assert.Single(Directory.GetFiles(Path.Combine(output, "_CON"), "*.png"));
        Assert.True(Directory.Exists(Path.Combine(output, "empty_2")));
        Assert.Single(Directory.GetFiles(Path.Combine(output, "empty_2"), "*.png"));
        Assert.True(Directory.Exists(Path.Combine(output, "empty_3")));
        byte[] overwritten = await File.ReadAllBytesAsync(authorizedFile);
        Assert.NotEqual("old-authorized", System.Text.Encoding.UTF8.GetString(overwritten));
        Assert.True(overwritten.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 }));
        Assert.Equal("keep-unrelated", await File.ReadAllTextAsync(Path.Combine(authorizedDir, "unrelated.txt")));
        Assert.Equal("keep-guessed", await File.ReadAllTextAsync(Path.Combine(guessedDir, "hero_0001.png")));
        Assert.Equal("late-unauthorized", await File.ReadAllTextAsync(lateFile));
        Assert.Contains("3/5", vm.StatusText);
        Assert.Contains("跳过 1", vm.StatusText);
        Assert.Contains("失败 1", vm.StatusText);
        Assert.False(vm.IsBusy);
    }, configure: registry => registry.AddSpriteMetadataReader(new MultiCompositionReader()));

    [Fact]
    public Task BatchExportOnlyOverwritesFilesConfirmedAtPreflight() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        string output = Directory.CreateDirectory(Path.Combine(dir, "output")).FullName;
        await WriteSolidPng(Path.Combine(input, "hero_0.png"), 3, 1, SKColors.White);
        await WriteSolidPng(Path.Combine(input, "hero_1.png"), 1, 1, SKColors.Blue);
        await WriteSolidPng(Path.Combine(input, "hero_2.png"), 1, 1, SKColors.Red);
        await WriteSolidPng(Path.Combine(input, "hero_3.png"), 1, 1, SKColors.Green);
        await WriteSolidPng(Path.Combine(input, "hero_4.png"), 1, 1, SKColors.Yellow);
        await File.WriteAllTextAsync(Path.Combine(input, "hero.json"), """
            {"width":3,"height":1,"layers":[
              {"layer_id":0,"name":"body"},
              {"layer_id":10,"name":"目","layers":[
                {"layer_id":1,"name":"open","left":1},{"layer_id":2,"name":"closed","left":1,"visible":false}]},
              {"layer_id":11,"name":"嘴型","layers":[
                {"layer_id":3,"name":"a","left":2},{"layer_id":4,"name":"b","left":2,"visible":false}]}]}
            """);
        Assert.True(await vm.OpenPathAsync(input));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "hero.json")]);
        await vm.SendSelectedToStudioAsync();
        Assert.True(vm.InferStudioGroups, vm.StatusText);
        Assert.Equal("合成全部 (4)", vm.StudioBatchButtonText);

        string confirmed = Path.Combine(output, "hero_0001.png");
        await File.WriteAllTextAsync(confirmed, "old-confirmed");

        var confirm = new TestConfirmation(true) { Pending = new() };
        vm.InteractionService = confirm;
        var running = vm.BatchExportStudioAsync(output, webp: false);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            while (confirm.Count == 0) await Task.Delay(5, timeout.Token);
        // Created after preflight: not part of the confirmed set, so it must survive this run.
        string late = Path.Combine(output, "hero_0002.png");
        await File.WriteAllTextAsync(late, "late-unauthorized");
        confirm.Pending.SetResult(true);
        await running;

        Assert.Equal(1, confirm.Count);
        byte[] overwritten = await File.ReadAllBytesAsync(confirmed);
        Assert.NotEqual("old-confirmed", System.Text.Encoding.UTF8.GetString(overwritten));
        Assert.True(overwritten.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 }));
        Assert.Equal("late-unauthorized", await File.ReadAllTextAsync(late));
        using (var third = SKBitmap.Decode(Path.Combine(output, "hero_0003.png")))
            Assert.Equal(SKColors.White, third.GetPixel(0, 0));
        using (var fourth = SKBitmap.Decode(Path.Combine(output, "hero_0004.png")))
            Assert.Equal(SKColors.White, fourth.GetPixel(0, 0));
        Assert.Contains("成功 3/4", vm.StatusText);
        Assert.Contains("失败 1", vm.StatusText);
        Assert.False(vm.IsBusy);
    });

    [Fact]
    public Task ArtemisPosPngIsDetectedAndResolvesSiblingFacesAcrossPatchPfs() => host.Run(async (vm, dir) =>
    {
        byte[] bodyPng = CreateSolidPosPng(240, 480, 100, 50, SKColors.Blue);
        byte[] face1Png = CreateSolidPosPng(80, 60, 180, 120, SKColors.Red);
        byte[] face2Png = CreateSolidPosPng(80, 60, 180, 120, SKColors.Yellow);

        string basePfs = Path.Combine(dir, "sample.pfs");
        string patchPfs = Path.Combine(dir, "sample.pfs.010");
        await File.WriteAllBytesAsync(basePfs, BuildSimplePfs6([
            ("image/fg/abc/z2/a0001.png", face1Png),
            ("image/fg/abc/z2/a0002.png", face2Png),
        ]));
        await File.WriteAllBytesAsync(patchPfs, BuildSimplePfs6([
            ("image/fg/abc/z2/abc_z2a0800.png", bodyPng),
        ]));

        Assert.True(await vm.OpenPathAsync(patchPfs), vm.StatusText);
        var entry = Assert.Single(vm.VisibleEntries);
        Assert.True(entry.Capabilities.HasFlag(ArchiveEntryCapabilities.SpriteMetadata));
        Assert.Equal("立绘图像", GalForge.App.Presentation.UiFormat.KindLabel(entry));
        Assert.True(vm.HasSpriteEntries);

        vm.UpdateSelectedFileNodes([entry]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal(3, vm.StudioLayers.Count);
        Assert.Equal(2, vm.StudioVariantAxes.Count);

        string outDir = Directory.CreateDirectory(Path.Combine(dir, "exported")).FullName;
        vm.BatchTemplate = "{name}_{dress}_{face}.png";
        await vm.BatchExportStudioAsync(outDir, webp: false);
        Assert.Equal(2, Directory.GetFiles(outDir, "*.png").Length);
    });

    [Fact]
    public Task ComposeSiblingDiffsAssemblesEventCgPatchesAndPreservesOffsets() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "cg")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(input, "ev_01_a.png"), CreateSolidPosPng(100, 80, 0, 0, SKColors.Navy));
        await File.WriteAllBytesAsync(Path.Combine(input, "ev_01_b.png"), CreateSolidPosPng(20, 20, 40, 30, SKColors.Red));
        await File.WriteAllBytesAsync(Path.Combine(input, "ev_02_a.png"), CreateSolidPosPng(100, 80, 0, 0, SKColors.Green));

        Assert.True(await vm.OpenPathAsync(input));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "ev_01_a.png")]);
        Assert.True(vm.CanComposeSiblingDiffs);
        await vm.ComposeSiblingDiffsForSelectedAsync();
        Assert.Equal(2, vm.StudioLayers.Count);
        var patch = vm.StudioLayers.Single(l => l.DisplayName == "ev_01_b");
        Assert.Equal((40, 30), (patch.OffsetX, patch.OffsetY));
    });

    [Fact]
    public Task DualArchiveAndSpriteMetadataLayContainerImportsIntoStudio() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "mages")).FullName;
        await WriteSolidPng(Path.Combine(input, "CHR_A.png"), 64, 64, SKColors.Purple);
        using (var ms = new MemoryStream())
        {
            void I32(int v) => ms.Write(BitConverter.GetBytes(v));
            void U32(uint v) => ms.Write(BitConverter.GetBytes(v));
            void F32(float v) => I32(BitConverter.SingleToInt32Bits(v));
            I32(3); I32(3);
            U32(0x00000001u); I32(0); I32(1);
            U32(0x20000001u); I32(1); I32(1);
            U32(0x40000100u); I32(2); I32(1);
            for (int i = 0; i < 3; i++) { F32(-1f); F32(-1f); F32(1f); F32(1f); }
            await File.WriteAllBytesAsync(Path.Combine(input, "CHR_A_.lay"), ms.ToArray());
        }

        Assert.True(await vm.OpenPathAsync(input));
        var layNode = vm.VisibleEntries.Single(n => n.Name == "CHR_A_.lay");
        Assert.True(layNode.Capabilities.HasFlag(ArchiveEntryCapabilities.NestedArchive));
        Assert.True(layNode.Capabilities.HasFlag(ArchiveEntryCapabilities.SpriteMetadata));
        Assert.True(vm.HasSpriteEntries);
        Assert.Equal("立绘容器", GalForge.App.Presentation.UiFormat.KindLabel(layNode));

        vm.UpdateSelectedFileNodes([layNode]);
        Assert.True(vm.CanSendSelectedToStudio);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal(3, vm.StudioLayers.Count);
        Assert.Equal(2, vm.StudioVariantAxes.Count);
    });

    private sealed class MultiCompositionReader : ISpriteMetadataReader
    {
        public string FormatId => "test.multi-composition";
        public string DisplayName => "Test multi composition";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".pack"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            virtualName.EndsWith(".pack", StringComparison.OrdinalIgnoreCase)
                ? new(FormatId, 1, ["Synthetic multi manifest"])
                : FormatProbeResult.NoMatch(FormatId);

        public ValueTask<Result<IReadOnlyList<SpriteCompositionDefinition>>> ReadAsync(
            string virtualName, IBinarySource source, OperationContext context)
        {
            static SpriteCompositionDefinition Comp(string id, string name, params SpriteLayerDefinition[] layers) =>
                new(id, name, 4, 4, [], layers);
            SpriteLayerDefinition Body() => new("body", "body", "hero_0.png");
            IReadOnlyList<SpriteCompositionDefinition> result = virtualName == "pack_one.pack"
                ?
                [
                    Comp("hero", "hero.v2", Body()),
                    Comp("device", "CON", Body()),
                    Comp("empty-skip", "empty"),
                    Comp("empty-keep", "empty", Body())
                ]
                : [Comp("other", "other", Body())];
            return ValueTask.FromResult(Result<IReadOnlyList<SpriteCompositionDefinition>>.Ok(result));
        }
    }

    private static byte[] CreateSolidPosPng(int w, int h, int ox, int oy, SKColor color)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(color);
        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 100);
        byte[] png = encoded.ToArray();
        // Inject tEXt comment=pos,ox,oy,w,h right after IHDR (byte 33).
        byte[] payload = System.Text.Encoding.Latin1.GetBytes($"comment\0pos,{ox},{oy},{w},{h}");
        using var ms = new MemoryStream();
        ms.Write(png, 0, 33);
        Span<byte> buf = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)payload.Length);
        ms.Write(buf);
        byte[] tag = System.Text.Encoding.ASCII.GetBytes("tEXt");
        ms.Write(tag);
        ms.Write(payload);
        uint crc = uint.MaxValue;
        foreach (byte b in tag) { crc ^= b; for (int t = 0; t < 8; t++) crc = (crc >> 1) ^ (0xedb88320u * (crc & 1)); }
        foreach (byte b in payload) { crc ^= b; for (int t = 0; t < 8; t++) crc = (crc >> 1) ^ (0xedb88320u * (crc & 1)); }
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf, ~crc);
        ms.Write(buf);
        ms.Write(png, 33, png.Length - 33);
        return ms.ToArray();
    }

    private static byte[] BuildSimplePfs6(IReadOnlyList<(string Path, byte[] Data)> files)
    {
        using var indexBody = new MemoryStream();
        indexBody.Write(BitConverter.GetBytes(files.Count));
        long indexLen = 4;
        foreach (var (p, _) in files)
            indexLen += 4 + System.Text.Encoding.UTF8.GetByteCount(p) + 4 + 8;

        long dataOff = 7 + indexLen;
        foreach (var (p, data) in files)
        {
            byte[] pathBytes = System.Text.Encoding.UTF8.GetBytes(p);
            indexBody.Write(BitConverter.GetBytes(pathBytes.Length));
            indexBody.Write(pathBytes);
            indexBody.Write(new byte[4]); // 4 reserved bytes in pf6 index entry
            indexBody.Write(BitConverter.GetBytes((uint)dataOff));
            indexBody.Write(BitConverter.GetBytes((uint)data.Length));
            dataOff += data.Length;
        }
        byte[] idxBytes = indexBody.ToArray();
        using var ms = new MemoryStream();
        ms.Write("pf6"u8);
        ms.Write(BitConverter.GetBytes((uint)idxBytes.Length));
        ms.Write(idxBytes);
        foreach (var (_, data) in files) ms.Write(data);
        return ms.ToArray();
    }

    private static async Task WriteSolidPng(string path, int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(color);
        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 100);
        await File.WriteAllBytesAsync(path, encoded.ToArray());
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
