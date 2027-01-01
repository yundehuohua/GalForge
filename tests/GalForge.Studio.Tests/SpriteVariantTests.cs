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
}
