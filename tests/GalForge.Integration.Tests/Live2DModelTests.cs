using System.Text;
using System.IO.Compression;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Integration.Tests;

public sealed class Live2DModelTests
{
    private static readonly OperationContext Ctx = OperationContext.Default;
    private static readonly FormatRegistry Registry = new FormatRegistry().AddArchiveFormat(new Live2DModelFormat());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManifestResolvesRelativeAssetsOnceAndReportsMissingFiles(bool modern)
    {
        var dir = Directory.CreateTempSubdirectory("galforge-live2d-");
        try
        {
            string file = Path.Combine(dir.FullName, modern ? "a.model3.json" : "a.model.json");
            string model = modern ? "a.moc3" : "a.moc";
            string manifest = modern
                ? """{"FileReferences":{"Moc":"a.moc3","Textures":["img/a.png","./img/a.png"],"Motions":{"Idle":[{"File":"idle.motion3.json","Sound":"x.wav"}]}}}"""
                : """{"model":"a.moc","textures":["img/a.png","./img/a.png"],"motions":{"Idle":[{"file":"idle.mtn","sound":"x.wav"}]}}""";
            File.WriteAllText(file, manifest, Encoding.UTF8);
            File.WriteAllText(Path.Combine(dir.FullName, model), modern ? "MOC3data" : "moc-data");
            File.WriteAllBytes(Path.Combine(dir.CreateSubdirectory("img").FullName, "a.png"), [1,2,3]);
            await using var fs = (await VirtualFileSystem.OpenPathAsync(file, Registry, Ctx)).Value;
            Assert.True(fs.Root.IsCompanionGroup);
            var nodes = (await fs.ListChildrenAsync(fs.Root.Id, Ctx)).Value;
            Assert.Equal(5, nodes.Count);
            Assert.All(nodes, n => Assert.Equal(VfsNodeKind.ArchiveEntry, n.Kind));
            Assert.Equal(2, nodes.Count(x => x.Metadata!.ContainsKey("unavailableReason")));
            await using var direct = (await VirtualFileSystem.OpenPathAsync(Path.Combine(dir.FullName, model), Registry, Ctx)).Value;
            var byModel = (await direct.ListChildrenAsync(direct.Root.Id, Ctx)).Value;
            Assert.Equal(nodes.Select(n => n.DisplayPath).Order(), byModel.Select(n => n.DisplayPath).Order());
            var tex = nodes.Single(x => x.DisplayPath == "img/a.png");
            using (var input = (await fs.OpenSourceAsync(tex.Id, Ctx)).Value)
                Assert.Equal((byte[])[1,2,3], input.ReadBytesAt(0, 3));
            File.WriteAllBytes(Path.Combine(dir.FullName, "img", "a.png"), [1]);
            Assert.False((await fs.OpenSourceAsync(tex.Id, Ctx)).IsSuccess);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task OptionalManifestCannotBlockStandaloneModelWhenOverBudget()
    {
        var dir = Directory.CreateTempSubdirectory("galforge-optional-");
        try
        {
            string model = Path.Combine(dir.FullName, "a.moc3");
            File.WriteAllText(model, "MOC3test");
            File.WriteAllBytes(Path.Combine(dir.FullName, "a01.png"), [1]);
            File.WriteAllBytes(Path.Combine(dir.FullName, "a02.png"), [2]);
            File.WriteAllText(Path.Combine(dir.FullName, "a.model3.json"),
                """{"FileReferences":{"Moc":"a.moc3","Textures":["x.png","y.png"]}}""");
            var ctx = new OperationContext { Limits = new() { MaxEntryCount = 2 } };
            await using var fs = (await VirtualFileSystem.OpenPathAsync(model, Registry, ctx)).Value;
            var only = Assert.Single((await fs.ListChildrenAsync(fs.Root.Id, ctx)).Value);
            Assert.Equal("a.moc3", only.Name);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingTextureNeverFallsBackToAnotherModelOrHostRoot(bool archive)
    {
        var dir = Directory.CreateTempSubdirectory("galforge-relative-");
        try
        {
            var root = dir.CreateSubdirectory("data");
            var a = root.CreateSubdirectory("A");
            var b = root.CreateSubdirectory("B/img");
            File.WriteAllText(Path.Combine(a.FullName, "a.model3.json"),
                """{"FileReferences":{"Moc":"a.moc3","Textures":["img/tex.png"]}}""");
            File.WriteAllText(Path.Combine(a.FullName, "a.moc3"), "MOC3test");
            File.WriteAllBytes(Path.Combine(b.FullName, "tex.png"), [1]);
            var zip = Path.Combine(dir.FullName, "test.zip");
            ZipFile.CreateFromDirectory(root.FullName, zip);
            var wrong = (archive ? dir : root).CreateSubdirectory("img");
            File.WriteAllBytes(Path.Combine(wrong.FullName, "tex.png"), [2]);
            var registry = new FormatRegistry().AddArchiveFormat(new Live2DModelFormat()).AddArchiveFormat(new ZipGameArchiveFormat());
            await using var fs = (await VirtualFileSystem.OpenPathAsync(archive ? zip : root.FullName, registry, Ctx)).Value;
            var nodes = (await fs.ListChildrenAsync(fs.Root.Id, Ctx)).Value;
            if (!archive)
                nodes = (await fs.ListChildrenAsync(nodes.Single(x => x.Name == "A").Id, Ctx)).Value;
            var manifest = nodes.Single(x => x.Name == "a.model3.json");
            var group = (await fs.ListChildrenAsync(manifest.Id, Ctx)).Value;
            Assert.True(group.Single(x => x.Name == "tex.png").Metadata!.ContainsKey("unavailableReason"));
            Assert.False(group.Single(x => x.Name == "a.moc3").Metadata!.ContainsKey("unavailableReason"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ModelGroupsOnlyItsNumberedTexturesAndMatchingMotion()
    {
        var dir = Directory.CreateTempSubdirectory("galforge-model-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "BM162A.MOC3"), "MOC3test");
            foreach (string name in new[] { "BM162A01.PNG", "BM162A02.png", "BM162A.MOTION3.JSON", "BM162B01.PNG", "BM162A11a.PNG" })
                File.WriteAllBytes(Path.Combine(dir.FullName, name), [123,125]);
            await using var fs = (await VirtualFileSystem.OpenPathAsync(dir.FullName, Registry, Ctx)).Value;
            var root = (await fs.ListChildrenAsync(fs.Root.Id, Ctx)).Value;
            var group = Assert.Single(root, x => x.IsCompanionGroup);
            var nodes = (await fs.ListChildrenAsync(group.Id, Ctx)).Value;
            Assert.Equal(4, nodes.Count);
            Assert.All(nodes, n => Assert.False(n.IsCompanionGroup));
            var model = nodes.Single(n => n.Metadata!["live2d.role"] == "model");
            using var stream = (await fs.OpenSourceAsync(model.Id, Ctx)).Value;
            Assert.Equal("MOC3test"u8.ToArray(), stream.ReadBytesAt(0, 8));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("""{"FileReferences":{"Moc":"../escape.moc3"}}""", DiagnosticCode.PathValidationFailed)]
    [InlineData("""{"FileReferences":{"Moc":"C:/escape.moc3"}}""", DiagnosticCode.PathValidationFailed)]
    [InlineData("""{"FileReferences":{"Moc":"file.exe"}}""", DiagnosticCode.MalformedData)]
    [InlineData("""{"FileReferences":{"Moc":"x.moc3","Textures":{}}}""", DiagnosticCode.MalformedData)]
    [InlineData("""{"FileReferences":{"Moc":"x.moc3","Textures":["x.png"]}}""", DiagnosticCode.ResourceLimitExceeded)]
    public async Task InvalidOrOversizedManifestNeverOpensAssets(string json, DiagnosticCode expected)
    {
        var format = new Live2DModelFormat();
        using var src = new MemoryBinarySource(Encoding.UTF8.GetBytes(json));
        Assert.False(format.Probe("a.model3.json", src, new() { MaxProbeBytes = 0 }).IsMatch);
        var ctx = new OperationContext { Limits = new() { MaxEntryCount = 2 } };
        Assert.Equal(expected, (await format.OpenAsync("a.model3.json", src, ctx)).Error?.Code);
    }
}
