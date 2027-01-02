using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Studio.Tests;

public sealed class SpriteVariantTests
{
    private static SpriteLayerDefinition Layer(string id, string? group = null, bool visible = true) =>
        new(id, id, id + ".png", GroupId: group, Visible: visible);

    private static BatchExportPlan Auto(SpriteCompositionDefinition project, string template = "{name}_{index:D4}.png") =>
        BatchSpriteExporter.BuildPlan(project, template, ResourceLimits.Default, inferGroups: true);

    [Fact]
    public void ImportedPartsUseParentNamesAndKeepVariantAndEffectOrder()
    {
        var project = new SpriteCompositionDefinition("a", "hero", 20, 30,
            [new("e", "眼睛"), new("f", "表情"), new("sub", "01", ParentGroupId: "f"), new("b", "全身")],
            [Layer("background"), Layer("x", "e"), Layer("y", "e", false), Layer("normal", "sub"),
             Layer("01", "b"), Layer("foreground")]);
        var sorted = SpriteLayerOrder.ArrangeImport(project);
        Assert.Equal(["background", "01", "normal", "x", "y", "foreground"], sorted.Layers.Select(l => l.LayerId));
        Assert.Equal(Enumerable.Range(0, 6), sorted.Layers.Select(l => l.ZIndex));
        Assert.False(sorted.Layers[4].Visible);
        Assert.Same(sorted, SpriteLayerOrder.ArrangeImport(sorted));
    }

    [Fact]
    public void RepeatedNumericPatchesMoveAboveTheirBaseButUnrelatedCutsStayPut()
    {
        static SpriteLayerDefinition Cut(string id, int x, int size) => Layer(id) with
        {
            OffsetX = x,
            Metadata = new Dictionary<string, string> { ["width"] = size.ToString(), ["height"] = size.ToString() }
        };
        var sprite = new SpriteCompositionDefinition("a", "hero", 100, 80, [],
            [Cut("1", 10, 16), Cut("2", 10, 16), Cut("3", 86, 10), Cut("4", 0, 80)],
            SourceFormatId: "metadata.g00");
        var sorted = SpriteLayerOrder.ArrangeImport(sprite);
        Assert.Equal(["4", "1", "3", "2"], sorted.Layers.Select(l => l.LayerId));
        Assert.Equal(10, sorted.Layers[1].OffsetX);
    }

    [Fact]
    public void FlatPartsMultiplyWithoutMutatingTheEditorsVisibility()
    {
        var project = new SpriteCompositionDefinition("a", "hero", 20, 30, [],
            [Layer("body"), Layer("hero_eye01"), Layer("hero_eye02", visible: false),
             Layer("口1"), Layer("口2"), Layer("口3"), Layer("眼鏡", visible: false),
             Layer("shadow"), Layer("unrelated", visible: false)]);
        var plan = Auto(project);
        Assert.Equal(12, plan.TotalCombinations);
        Assert.Equal(12, plan.Items.Select(i => string.Join(",", i.ActiveLayerIds)).Distinct().Count());
        Assert.All(plan.Items, item =>
        {
            Assert.Contains("body", item.ActiveLayerIds);
            Assert.Contains("shadow", item.ActiveLayerIds);
            Assert.DoesNotContain("unrelated", item.ActiveLayerIds);
            Assert.Single(item.ActiveLayerIds, id => id.StartsWith("hero_eye"));
            Assert.Single(item.ActiveLayerIds, id => id.StartsWith("口"));
        });
        Assert.Equal(6, plan.Items.Count(i => i.ActiveLayerIds.Contains("眼鏡")));
        Assert.False(project.Layers[2].Visible);
        Assert.Single(BatchSpriteExporter.BuildPlan(project, "{index}", new()).Items);
    }

    [Fact]
    public void NestedPosesOnlyCombineTheirOwnPartsAndSurviveProjectRoundTrip()
    {
        var project = new SpriteCompositionDefinition("a", "hero", 20, 30,
            [new("p1", "poseA"), new("p2", "poseB"),
             new("eye", "目", ParentGroupId: "p1"), new("lip", "口", ParentGroupId: "p1"),
             new("face", "表情", ParentGroupId: "p2")],
            [Layer("common"), Layer("A", "p1"), Layer("B", "p2"),
             Layer("open", "eye"), Layer("closed", "eye"), Layer("a", "lip"), Layer("b", "lip"),
             Layer("normal", "face"), Layer("smile", "face")]);
        var saved = SpriteProjectSerializer.Deserialize(SpriteProjectSerializer.Serialize(project)).Value;
        var plan = Auto(saved, "{eye}_{lip}_{face}.png");
        Assert.Equal(6, plan.TotalCombinations);
        Assert.Empty(plan.CollisionPaths);
        Assert.Equal(["open_a_.png", "open_b_.png", "closed_a_.png", "closed_b_.png", "__normal.png", "__smile.png"],
            plan.Items.Select(i => i.RelativeOutputPath));
        Assert.All(plan.Items.Take(4), x =>
        {
            Assert.Contains("common", x.ActiveLayerIds);
            Assert.Contains("A", x.ActiveLayerIds);
            Assert.DoesNotContain("B", x.ActiveLayerIds);
        });
        Assert.Equal(["B", "common", "smile"], plan.Items.Last().ActiveLayerIds.Order());
    }

    [Fact]
    public void LinkedDiffsIncludeOnlyTheirSpecifiedBaseEvenIfItIsHidden()
    {
        static SpriteLayerDefinition Diff(string id, string basis) => Layer(id) with
            { Metadata = new Dictionary<string, string> { ["diff_id"] = basis } };
        var project = new SpriteCompositionDefinition("a", "hero", 20, 30, [],
            [Layer("A"), Layer("B", visible: false), Diff("X", "A"), Diff("Y", "B")]);
        var plan = Auto(project);
        Assert.Equal(3, plan.TotalCombinations);
        Assert.Equal(["A"], plan.Items[0].ActiveLayerIds);
        Assert.Equal(["A","X"], plan.Items[1].ActiveLayerIds);
        Assert.Equal(["B","Y"], plan.Items[2].ActiveLayerIds);
    }

    [Fact]
    public void MatchingRectanglesRequireAnUnambiguousVisibilitySignal()
    {
        var metadata = new Dictionary<string, string> { ["width"] = "10", ["height"] = "5" };
        var project = new SpriteCompositionDefinition("a", "hero", 20, 30, [],
            [Layer("A") with { Metadata = metadata }, Layer("B", visible: false) with { Metadata = metadata },
             Layer("C") with { Metadata = metadata, OffsetY = 5 }, Layer("D") with { Metadata = metadata, OffsetY = 5 }]);
        var plan = Auto(project);
        Assert.Equal(2, plan.TotalCombinations);
        Assert.Equal(["B", "C", "D"], plan.Items[1].ActiveLayerIds.Order());
    }

    [Fact]
    public void ExplicitGroupsWinAndCyclesAreBounded()
    {
        var project = new SpriteCompositionDefinition("a", "hero", 20, 30,
            [new("x", "A", true, true, ParentGroupId: "y"), new("y", "B", ParentGroupId: "x")],
            [Layer("eyes", "x"), Layer("mouth", "x"), Layer("body", "y")]);
        var plan = Auto(project);
        Assert.Equal(2, plan.TotalCombinations);
        Assert.All(plan.Items, item => Assert.Equal(2, item.ActiveLayerIds.Count));
    }

    [Fact]
    public void PoseQualifiedNamesKeepTheirOverlaysTogether()
    {
        var project = new SpriteCompositionDefinition("a", "hero", 20, 30, [],
            [Layer("poseA_body"), Layer("poseA_face1"), Layer("poseA_face2"),
             Layer("poseB_body"), Layer("poseB_face1"), Layer("poseB_face2"), Layer("shadow")]);
        var plan = Auto(project);
        Assert.Equal(4, plan.TotalCombinations);
        Assert.All(plan.Items, item =>
        {
            var pose = item.ActiveLayerIds.Where(id => id != "shadow").ToArray();
            Assert.Equal(2, pose.Length);
            Assert.Equal(pose[0][..5], pose[1][..5]);
        });
    }

    [Fact]
    public void RepeatedEmbeddedCutsUseTheLargerFrameAsAFixedBase()
    {
        static SpriteLayerDefinition Frame(int index, int width) => Layer($"cut-{index}") with
        {
            SubImageIndex = index,
            Metadata = new Dictionary<string, string> { ["width"] = width.ToString(), ["height"] = "10" }
        };
        var project = new SpriteCompositionDefinition("a", "hero", 20, 10, [],
            [Frame(0, 20), Frame(1, 5), Frame(2, 5)]);
        var plan = Auto(project);
        Assert.Equal(2, plan.TotalCombinations);
        Assert.Equal(["cut-0", "cut-2"], plan.Items.Last().ActiveLayerIds);
    }

    [Fact]
    public void LargeCountsAreRejectedBeforeEnumerationAndSummaryMatches()
    {
        var project = new SpriteCompositionDefinition("a", "hero", 20, 30, [],
            Enumerable.Range(1, 80).SelectMany(i => new[] { Layer($"eye{i}"), Layer($"mouth{i}") }).ToArray());
        var plan = Auto(project);
        Assert.Empty(plan.Items);
        Assert.True(plan.ExceedsLimit);
        Assert.Equal(6400, plan.TotalCombinations);
        var summary = BatchSpriteExporter.Summarize(project, "{index}", new(), inferGroups: true);
        Assert.True(summary.ExceedsLimit);
        Assert.Equal(plan.TotalCombinations, summary.TotalCombinations);
    }

    [Fact]
    public void InspectorCoversAllModesAndResolvesOutfitScopedSelections()
    {
        var scoped = new SpriteCompositionDefinition("s", "hero", 10, 10, [],
            [Layer("b1"), Layer("b2"), Layer("f1a"), Layer("f2a"), Layer("f1b"), Layer("blush1", visible: false)])
        {
            VariantAxes =
            [
                new("dress", "服装与姿势", [new("uniform", ["b1"]) { Outfit = "u" }, new("casual", ["b2"]) { Outfit = "c" }]),
                new("face", "表情", [new("smile", ["f1a"]) { Outfit = "u" }, new("angry", ["f2a"]) { Outfit = "u" }, new("sad", ["f1b"]) { Outfit = "c" }]),
                new("blush", "脸红", [new("off", []), new("on", ["blush1"])])
            ]
        };

        var insp = SpriteVariantInspector.Inspect(scoped, inferGroups: true);
        Assert.Equal(["dress", "face", "blush"], insp.Axes.Select(a => a.Id));
        Assert.True(insp.Axes[1].ScopedByOutfit);
        Assert.Contains("dress", insp.AvailableTokens);
        Assert.Contains("face", insp.AvailableTokens);
        var active = SpriteVariantInspector.ResolveActiveManagedLayers(
            insp,
            new Dictionary<string, string> { ["dress"] = "casual", ["face"] = "sad", ["blush"] = "on" },
            activeOutfit: "c");
        Assert.Equal(["b2", "blush1", "f1b"], active.Order());

        var inferred = SpriteVariantInspector.InferSelectionFromLayers(insp,
            [Layer("b1"), Layer("b2", visible: false), Layer("f1a", visible: false), Layer("f2a"), Layer("f1b", visible: false), Layer("blush1", visible: false)]);
        Assert.Equal("uniform", inferred["dress"]);
        Assert.Equal("angry", inferred["face"]);
        Assert.Equal("off", inferred["blush"]);

        var manual = new SpriteCompositionDefinition("m", "hero", 10, 10,
            [new("expr", "表情", MutuallyExclusive: true, Required: false)],
            [Layer("body"), Layer("e1", "expr"), Layer("e2", "expr", false)]);
        var manualInsp = SpriteVariantInspector.Inspect(manual, inferGroups: false);
        var exprAxis = Assert.Single(manualInsp.Axes);
        Assert.True(exprAxis.IsOptional);
        Assert.Equal(["", "e1", "e2"], exprAxis.Options.Select(o => o.Key));

        static SpriteLayerDefinition Diff(string id, string basis) => Layer(id) with
            { Metadata = new Dictionary<string, string> { ["diff_id"] = basis } };
        var linked = new SpriteCompositionDefinition("l", "cg", 10, 10, [], [Layer("A"), Diff("X", "A")]);
        var linkedInsp = SpriteVariantInspector.Inspect(linked, inferGroups: true);
        Assert.Single(linkedInsp.Axes);
        Assert.Equal(["A", "X"], linkedInsp.Axes[0].Options.Select(o => o.Key));

        var nested = new SpriteCompositionDefinition("n", "hero", 20, 30,
            [new("p1", "poseA"), new("p2", "poseB"),
             new("eye", "目", ParentGroupId: "p1"), new("face", "表情", ParentGroupId: "p2")],
            [Layer("common"), Layer("A", "p1"), Layer("B", "p2"),
             Layer("open", "eye"), Layer("closed", "eye"), Layer("smile", "face"), Layer("cry", "face")]);
        var nestedInsp = SpriteVariantInspector.Inspect(nested, inferGroups: true);
        Assert.True(nestedInsp.Axes.Count >= 2);
        Assert.Contains(nestedInsp.Axes, a => a.ScopedByOutfit);
    }

    [Fact]
    public void VariantFilterSubsetsCombinationsAndPreviewsSampleFileName()
    {
        var project = new SpriteCompositionDefinition("s", "hero", 10, 10, [],
            [Layer("b1"), Layer("b2"), Layer("f1a"), Layer("f2a"), Layer("f1b"), Layer("blush1", visible: false)])
        {
            VariantAxes =
            [
                new("dress", "服装与姿势", [new("uniform", ["b1"]) { Outfit = "u" }, new("casual", ["b2"]) { Outfit = "c" }]),
                new("face", "表情", [new("smile", ["f1a"]) { Outfit = "u" }, new("angry", ["f2a"]) { Outfit = "u" }, new("sad", ["f1b"]) { Outfit = "c" }]),
                new("blush", "脸红", [new("off", []), new("on", ["blush1"])])
            ]
        };

        var filter = new SpriteVariantFilter(new Dictionary<string, IReadOnlySet<string>>
        {
            ["dress"] = new HashSet<string>(["uniform", "casual"]),
            ["face"] = new HashSet<string>(["angry"]),
            ["blush"] = new HashSet<string>(["off"])
        });
        var summary = BatchSpriteExporter.SummarizeDetailed(project, "{name}_{dress}_{face}_{blush}.png", ResourceLimits.Default, true, filter);
        Assert.Equal(1, summary.TotalCombinations);
        Assert.Equal("hero_uniform_angry_off.png", summary.SampleFileName);

        var emptyFilter = new SpriteVariantFilter(new Dictionary<string, IReadOnlySet<string>>
        {
            ["face"] = new HashSet<string>()
        });
        var emptyPlan = BatchSpriteExporter.BuildPlan(project, "{name}_{index:D4}.png", ResourceLimits.Default, true, emptyFilter);
        Assert.Equal(0, emptyPlan.TotalCombinations);
        Assert.Empty(emptyPlan.Items);

        // Bringing an over-limit sprite cleanly under the combination limit via subset filtering.
        var huge = new SpriteCompositionDefinition("a", "hero", 20, 30, [],
            Enumerable.Range(1, 80).SelectMany(i => new[] { Layer($"eye{i}"), Layer($"mouth{i}") }).ToArray());
        var hugeInsp = SpriteVariantInspector.Inspect(huge, inferGroups: true);
        Assert.Equal(2, hugeInsp.Axes.Count);
        var smallFilter = new SpriteVariantFilter(new Dictionary<string, IReadOnlySet<string>>
        {
            [hugeInsp.Axes[0].Id] = new HashSet<string>(hugeInsp.Axes[0].Options.Take(2).Select(o => o.Key)),
            [hugeInsp.Axes[1].Id] = new HashSet<string>(hugeInsp.Axes[1].Options.Take(3).Select(o => o.Key))
        });
        var reduced = BatchSpriteExporter.BuildPlan(huge, "{name}_{index:D4}.png", ResourceLimits.Default, true, smallFilter);
        Assert.False(reduced.ExceedsLimit);
        Assert.Equal(6, reduced.TotalCombinations);
    }

    [Fact]
    public async Task PrefixCachedBatchExportMatchesDirectRenderPixelForPixel()
    {
        var images = new Dictionary<string, GalForge.Core.Media.DecodedImage>
        {
            ["bodyA"] = MakeRect(16, 16, 2, 2, 12, 12, 40, 80, 200, 255),
            ["bodyB"] = MakeRect(16, 16, 2, 2, 12, 12, 200, 80, 40, 255),
            ["shade"] = MakeRect(16, 16, 4, 4, 8, 8, 180, 160, 140, 150),
            ["f1"] = MakeRect(8, 8, 1, 1, 4, 4, 255, 220, 60, 210),
            ["f2"] = MakeRect(8, 8, 2, 2, 3, 3, 60, 240, 180, 180),
            ["f3"] = MakeRect(8, 8, 0, 0, 6, 6, 240, 90, 220, 255)
        };
        var comp = new SpriteCompositionDefinition("p", "hero", 16, 16, [],
        [
            new("bodyA", "bodyA", "bodyA", ZIndex: 0),
            new("bodyB", "bodyB", "bodyB", ZIndex: 0),
            new("shade", "shade", "shade", ZIndex: 1, Opacity: 0.65f, BlendMode: SpriteBlendMode.Multiply),
            new("f1", "f1", "f1", OffsetX: 4, OffsetY: 4, ZIndex: 2, Opacity: 0.85f),
            new("f2", "f2", "f2", OffsetX: 4, OffsetY: 4, ZIndex: 2),
            new("f3", "f3", "f3", OffsetX: 4, OffsetY: 4, ZIndex: 2, BlendMode: SpriteBlendMode.Normal)
        ])
        {
            VariantAxes =
            [
                new("dress", "服装", [new("A", ["bodyA", "shade"]), new("B", ["bodyB", "shade"])]),
                new("face", "表情", [new("f1", ["f1"]), new("f2", ["f2"]), new("f3", ["f3"])])
            ]
        };

        var compositor = new SkiaSpriteCompositor();
        var store = new MemoryExtractionService();
        var opts = new SpriteRenderOptions(TrimTransparent: true, TrimPadding: 2, MaxOutputWidth: 12, MaxOutputHeight: 12);
        var plan = BatchSpriteExporter.BuildPlan(comp, "{dress}_{face}.png", ResourceLimits.Default, true);
        Assert.Equal(6, plan.TotalCombinations);

        var res = await BatchSpriteExporter.ExecuteAsync(
            comp, plan, "out",
            (l, _) => ValueTask.FromResult(Result<GalForge.Core.Media.DecodedImage>.Ok(images[l.SourceRef])),
            compositor, store, opts, webp: false);
        Assert.Equal(6, res.Succeeded);
        Assert.Equal(0, res.Failed);

        foreach (var item in plan.Items)
        {
            var active = item.ActiveLayerIds.ToHashSet();
            var layers = comp.Layers.Where(l => active.Contains(l.LayerId)).Select(l => l with { Visible = true }).ToArray();
            var expectedRes = await compositor.RenderAsync(comp with { Layers = layers },
                (l, _) => ValueTask.FromResult(Result<GalForge.Core.Media.DecodedImage>.Ok(images[l.SourceRef])), opts);
            Assert.True(expectedRes.IsSuccess);
            using var expected = expectedRes.Value;
            var actualRes = StraightAlphaImageDecoder.DecodeBytes(store.Files[item.RelativeOutputPath], ResourceLimits.Default, item.RelativeOutputPath);
            Assert.True(actualRes.IsSuccess);
            using var actual = actualRes.Value;
            Assert.Equal(expected.Width, actual.Width);
            Assert.Equal(expected.Height, actual.Height);
            Assert.Equal(expected.Pixels, actual.Pixels);
        }
    }

    private static GalForge.Core.Media.DecodedImage MakeRect(int w, int h, int rx, int ry, int rw, int rh, byte r, byte g, byte b, byte a)
    {
        var pixels = new byte[w * h * 4];
        for (int y = ry; y < ry + rh; y++)
        for (int x = rx; x < rx + rw; x++)
        {
            int i = (y * w + x) * 4;
            pixels[i] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }
        return new(w, h, pixels);
    }

    private sealed class MemoryExtractionService : GalForge.Core.Catalog.IExtractionService
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Result<string> ValidateDestinationPath(string outputRoot, string relativePath) => Result<string>.Ok(relativePath);
        public IReadOnlyList<string> DetectCollisions(string outputRoot, IEnumerable<string> relativePaths) => [];
        public ValueTask<Result<string>> WriteStreamAtomicAsync(string outputRoot, string relativePath, Stream content, OperationContext context, bool overwrite = true) =>
            throw new NotSupportedException();
        public ValueTask<Result<string>> WriteBytesAtomicAsync(string outputRoot, string relativePath, ReadOnlyMemory<byte> content, OperationContext context, bool overwrite = true)
        {
            Files[relativePath] = content.ToArray();
            return ValueTask.FromResult(Result<string>.Ok(relativePath));
        }
    }
}
