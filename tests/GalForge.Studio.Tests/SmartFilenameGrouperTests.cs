namespace GalForge.Studio.Tests;

public class SmartFilenameGrouperTests
{
    [Fact]
    public void GroupsChoicesByCharacterAndPartAndSortsByDepth()
    {
        string[] names = ["ch01_body_01", "ch01_body_02", "ch01_dress01", "ch01_face_smile",
            "ch01_face_sad", "ch01_blush", "ch01_acc_hat", "ch02_body_01"];
        var project = SmartFilenameGrouper.GroupFiles("cast", names.Select(n => (n + ".png", 100, 80)).ToArray());
        var layers = project.Layers;
        Assert.Equal((100, 80), (project.CanvasWidth, project.CanvasHeight));
        Assert.Equal(8, layers.Select(l => l.LayerId).Distinct().Count());
        Assert.Equal(layers[0].GroupId, layers[1].GroupId);
        Assert.NotEqual(layers[0].GroupId, layers[7].GroupId);
        Assert.Contains(project.Groups, g => g.GroupId == layers[0].GroupId && g.MutuallyExclusive && g.Required);
        Assert.True(layers[0].Visible);
        Assert.False(layers[1].Visible);
        Assert.Equal(layers[3].GroupId, layers[4].GroupId);
        Assert.Contains(project.Groups, g => g.GroupId == layers[3].GroupId && !g.Required);
        Assert.Contains(project.Groups, g => g.GroupId == layers[6].GroupId && !g.MutuallyExclusive);
        Assert.True(layers[0].ZIndex < layers[2].ZIndex && layers[2].ZIndex < layers[3].ZIndex);
        Assert.True(layers[3].ZIndex < layers[5].ZIndex && layers[5].ZIndex < layers[6].ZIndex);
    }

    [Fact]
    public void RecognizesPosesStandsJapaneseAndQualifiedOverlays()
    {
        string[] names = ["stand_01_a", "stand_02_b", "hero_poseA", "hero_poseB", "hero_poseA_blush",
            "hero_poseB_blush", "葵_素体01", "葵_衣装02", "葵_表情_笑顔", "葵_頬染め", "葵_リボン"];
        var layers = SmartFilenameGrouper.GroupFiles("actors", names.Select(n => (n + ".png", 1, 1)).ToArray()).Layers;
        Assert.Equal(layers[0].GroupId, layers[1].GroupId);
        Assert.Equal(layers[2].GroupId, layers[3].GroupId);
        Assert.NotEqual(layers[4].GroupId, layers[5].GroupId);
        Assert.Equal(layers[4].ZIndex, layers[9].ZIndex);
        Assert.True(layers.Skip(6).Select(l => l.ZIndex).SequenceEqual(layers.Skip(6).Select(l => l.ZIndex).Order()));
        Assert.Equal("葵_表情_笑顔.png", layers[8].SourceRef);
    }

    [Fact]
    public void RejectsMismatchedCanvases() =>
        Assert.Throws<ArgumentException>(() => SmartFilenameGrouper.GroupFiles("bad", [("x", 1, 2), ("y", 2, 1)]));
}
