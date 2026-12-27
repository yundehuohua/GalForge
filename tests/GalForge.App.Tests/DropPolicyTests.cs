using GalForge.App.Services;

namespace GalForge.App.Tests;

public sealed class DropPolicyTests
{
    [Fact]
    public void DecisionsRespectPageExistenceAndBusyState()
    {
        var dir = Directory.CreateTempSubdirectory("GalForge-Drop-");
        try
        {
            string[] images = [Path.Combine(dir.FullName, "a.PNG"), Path.Combine(dir.FullName, "b.tiff")];
            foreach (string file in images) File.WriteAllBytes(file, []);
            Assert.Equal(DropActionKind.None, DropPolicy.Evaluate([], 1, false).Kind);
            Assert.Equal("当前任务正在进行中", DropPolicy.Evaluate([], 1, true).OverlayTitle);
            Assert.Equal(DropActionKind.Rejected, DropPolicy.Evaluate(images, 0, false).Kind);
            Assert.Equal(DropActionKind.OpenRoot, DropPolicy.Evaluate([images[0]], 0, false).Kind);
            Assert.Equal(DropActionKind.OpenRoot, DropPolicy.Evaluate([dir.FullName], 1, false).Kind);
            Assert.Equal(DropActionKind.Rejected, DropPolicy.Evaluate([dir.FullName, images[1]], 1, false).Kind);
            var decision = DropPolicy.Evaluate(images, 1, false);
            Assert.Equal(DropActionKind.ImportStudioImages, decision.Kind);
            Assert.Equal("将追加 2 张图片到当前画布", decision.OverlaySubtitle);
            File.Delete(images[0]);
            Assert.Equal(DropActionKind.Rejected, DropPolicy.Evaluate(images, 1, false).Kind);
        }
        finally { dir.Delete(true); }
    }
}
