using GalForge.Studio;

namespace GalForge.Studio.Tests;

public sealed class SpriteDiffSetAssemblerTests
{
    [Fact]
    public void StrongSignalRejectsUnrelatedFlatSelections()
    {
        var inputs = new SpriteDiffLayerInput[]
        {
            new("k1", "b.png", 10, 10),
            new("k2", "a.png", 10, 10),
        };
        Assert.False(SpriteDiffSetAssembler.TryAssembleSelection("b", inputs, requireStrongSignal: true, out _));
    }

    [Fact]
    public void AssemblesOffsetEventCgDiffsAndClustersRegions()
    {
        var inputs = new SpriteDiffLayerInput[]
        {
            new("k_base", "ev_01_a.png", 1280, 720, 0, 0, 1280, 720, HasOffset: true),
            new("k_d1", "ev_01_b.png", 200, 150, 100, 100, 1280, 720, HasOffset: true),
            new("k_d2", "ev_01_c.png", 200, 150, 105, 102, 1280, 720, HasOffset: true),
            new("k_d3", "ev_01_d.png", 100, 80, 900, 500, 1280, 720, HasOffset: true),
        };

        Assert.True(SpriteDiffSetAssembler.TryAssembleSelection("ev_01", inputs, requireStrongSignal: true, out var comp));
        Assert.NotNull(comp);
        Assert.Equal((1280, 720), (comp!.CanvasWidth, comp.CanvasHeight));
        Assert.Equal(2, comp.Groups.Count);
        Assert.All(comp.Groups, g => Assert.True(g.MutuallyExclusive));
        Assert.True(comp.Layers.Single(l => l.DisplayName == "ev_01_a").Visible);
        Assert.All(comp.Layers.Where(l => l.DisplayName != "ev_01_a"), l => Assert.False(l.Visible));

        // Base clean CG + 2 diff clusters: 1 * (1 + 2) * (1 + 1) = 6 combinations
        var plan = BatchSpriteExporter.BuildPlan(comp, "{name}_{index:D4}.png", Core.Operations.ResourceLimits.Default, inferGroups: true);
        Assert.Equal(6, plan.TotalCombinations);
    }

    [Fact]
    public void FindsSiblingDiffNamesByNaturalStem()
    {
        string[] all = ["ev_01_a.png", "ev_01_b.png", "ev_01_c.png", "ev_02_a.png", "bg01.png"];
        var found = SpriteDiffSetAssembler.FindSiblingDiffNames("ev_01_a.png", all);
        Assert.Equal(["ev_01_a.png", "ev_01_b.png", "ev_01_c.png"], found);
    }

    [Fact]
    public void AssemblesSameCanvasExplicitBaseAndAlphanumericOverlays()
    {
        string[] all = ["char01A_base", "char01A_001", "char01A_504", "char01A_504a", "char01B_base", "char01B_001"];
        var found = SpriteDiffSetAssembler.FindSiblingDiffNames("char01A_504a", all);
        Assert.Equal(["char01A_001", "char01A_504", "char01A_504a", "char01A_base"], found);

        var inputs = new SpriteDiffLayerInput[]
        {
            new("k_base", "char01A_base", 800, 600),
            new("k_001", "char01A_001", 800, 600),
            new("k_504", "char01A_504", 800, 600),
            new("k_504a", "char01A_504a", 800, 600),
        };
        Assert.True(SpriteDiffSetAssembler.TryAssembleSelection("char01A_504a", inputs, requireStrongSignal: true, out var comp));
        Assert.NotNull(comp);

        var baseLayer = Assert.Single(comp!.Layers, l => l.DisplayName == "char01A_base");
        Assert.Null(baseLayer.GroupId);
        Assert.True(baseLayer.Visible);

        var diffGroup = Assert.Single(comp.Groups);
        Assert.True(diffGroup.MutuallyExclusive);
        var overlays = comp.Layers.Where(l => l.DisplayName != "char01A_base").ToArray();
        Assert.Equal(3, overlays.Length);
        Assert.All(overlays, l => Assert.Equal(diffGroup.GroupId, l.GroupId));
        Assert.Single(overlays, l => l.Visible);
        Assert.Equal("char01A_001", overlays.Single(l => l.Visible).DisplayName);

        var plan = BatchSpriteExporter.BuildPlan(comp, "{name}_{index:D4}.png", Core.Operations.ResourceLimits.Default, inferGroups: true);
        Assert.True(plan.TotalCombinations <= 4);
    }
}
