using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Studio.Tests;

public class SpriteProjectSerializerTests
{
    private static readonly SpriteCompositionDefinition Project = new("id", "葵", 40, 22,
        [new("face", "表情", true)], [new("a", "笑顔", "絵.png", -4, 3, 1, false, .35f,
            SpriteBlendMode.Lighten, "face", new(1, 2, 3, 4), 2)], Metadata: new Dictionary<string, string> { ["tag"] = "試" });

    [Fact]
    public void RoundTripsTheTypedDefinition()
    {
        var json = SpriteProjectSerializer.Serialize(Project);
        var result = SpriteProjectSerializer.Deserialize(json);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(Project.Layers.Single(), result.Value.Layers.Single());
        Assert.Equal(Project.Groups.Single(), result.Value.Groups.Single());
        Assert.Equal("試", result.Value.Metadata!["tag"]);
        Assert.Equal(json, SpriteProjectSerializer.Serialize(result.Value));
    }

    [Fact]
    public void RejectsMalformedMissingOrUnsupportedSchemaAndInvalidData()
    {
        var json = SpriteProjectSerializer.Serialize(Project);
        foreach (string invalid in new[] { "{", "null", "{}", "[]", json.Replace("\"schemaVersion\": 1,", ""),
            json.Replace("\"layers\": [", "\"layers\": [null,"), json.Replace("\"groups\": [", "\"groups\": [null,"),
            json.Replace("lighten", "invalid"), json.Replace("\"canvasWidth\": 40", "\"canvasWidth\": \"40\""),
            SpriteProjectSerializer.Serialize(Project with { SchemaVersion = 2 }),
            SpriteProjectSerializer.Serialize(Project with { CanvasHeight = 30001 }),
            SpriteProjectSerializer.Serialize(Project with { CanvasWidth = 0 }) })
            Assert.Equal(DiagnosticCode.InvalidProject, SpriteProjectSerializer.Deserialize(invalid).Error?.Code);
    }

    [Fact]
    public async Task FileSaveReplacesAtomicallyAndCancelledSaveLeavesPreviousFile()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "project.json");
            await SpriteProjectSerializer.SaveToFileAsync(path, Project);
            await SpriteProjectSerializer.SaveToFileAsync(path, Project with { Name = "second" });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                SpriteProjectSerializer.SaveToFileAsync(path, Project, new(true)).AsTask());
            Assert.Equal("second", (await SpriteProjectSerializer.LoadFromFileAsync(path)).Value.Name);
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }
}
