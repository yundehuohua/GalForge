using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using GalForge.App.Presentation;
using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class LevelInspectionTests(ViewModelHost host)
{
    [Fact]
    public Task DirectoryNavigationScansOnlyDirectFilesAndRefreshInvalidatesOnlyThatLevel()
    {
        var probe = new RecordingProbe();
        return host.Run(async (vm, dir) =>
        {
            var root = Directory.CreateDirectory(Path.Combine(dir, "game"));
            var child = root.CreateSubdirectory("images");
            var grandchild = child.CreateSubdirectory("more");
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "root.asset"), "root");
            await File.WriteAllTextAsync(Path.Combine(child.FullName, "child.asset"), "child");
            await File.WriteAllTextAsync(Path.Combine(grandchild.FullName, "grandchild.asset"), "grandchild");
            await File.WriteAllTextAsync(Path.Combine(dir, "parent.asset"), "outside");

            Assert.True(await vm.OpenPathAsync(root.FullName));
            Assert.Equal(["root.asset"], probe.Files.ToArray());
            Assert.Contains("root.asset", Assert.Single(vm.DetectedEngines).SamplePaths);

            await vm.OpenEntryAsync(vm.VisibleEntries.Single(n => n.Name == "images"));
            Assert.Equal(["root.asset", "child.asset"], probe.Files.ToArray());
            Assert.Contains("child.asset", Assert.Single(vm.DetectedEngines).SamplePaths);
            Assert.Equal(1, vm.CurrentFolderSummary?.Images);
            await File.WriteAllTextAsync(Path.Combine(child.FullName, "second.asset"), "new");
            await vm.RefreshCurrentFolderCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.CurrentFolderSummary?.Images);
            Assert.Equal(4, probe.Files.Count);
            Assert.Equal(1, probe.Files.Count(n => n == "root.asset"));
            Assert.DoesNotContain("grandchild.asset", probe.Files);
            Assert.DoesNotContain("parent.asset", probe.Files);

            vm.NavigateUpCommand.Execute(null);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!vm.VisibleEntries.Any(n => n.Name == "root.asset")) await Task.Delay(5, timeout.Token);
            Assert.Equal(4, probe.Files.Count);
            Assert.Contains("root.asset", Assert.Single(vm.DetectedEngines).SamplePaths);
        }, configure: registry => registry.AddImageDecoder(probe));
    }

    [Fact]
    public Task ArchiveSniffsLateAndMisnamedFilesWithoutEnteringNestedArchives() => host.Run(async (vm, dir) =>
    {
        var image = StandardImagePreviewTests.CreatePngBytes(7, 5);
        string file = Path.Combine(dir, "outer.zip");
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            for (int i = 0; i < 32; i++) Write(archive, $"unknown{i}", [1, 2, 3, 4]);
            Write(archive, "late", image);
            Write(archive, "normal.png", image);
            Write(archive, "wrong.mp4", image);
            using var stream = new MemoryStream();
            using (var inner = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                Write(inner, "hidden", image);
            Write(archive, "nested.bin", stream.ToArray());
        }

        Assert.True(await vm.OpenPathAsync(file), vm.StatusText);
        Assert.Equal(36, vm.VisibleEntries.Count);
        Assert.Equal("image.png", vm.VisibleEntries.Single(n => n.Name == "normal.png").ContentFormatId);
        Assert.Equal(3, vm.CurrentFolderSummary?.Images);
        Assert.Equal(0, vm.CurrentFolderSummary?.Videos);
        var nested = vm.VisibleEntries.Single(n => n.Name == "nested.bin");
        Assert.True(UiFormat.IsContainer(nested));
        Assert.DoesNotContain(vm.DetectedEngines, item => item.SamplePaths.Contains("hidden"));
        var misnamed = vm.VisibleEntries.Single(n => n.Name == "wrong.mp4");
        Assert.Equal("图像", UiFormat.KindLabel(misnamed));
        Assert.Equal("image.standard.magic", misnamed.ContentFormatId);
        vm.MediaFilterIndex = 3;
        Assert.Empty(vm.VisibleEntries);
        await vm.JumpToSamplePathAsync("wrong.mp4");
        Assert.Same(misnamed, vm.SelectedFileNode);
        await ViewModelHost.WaitForPreview(vm);
        Assert.Equal(InspectorState.Image, vm.InspectorState);
        await vm.OpenEntryAsync(nested);
        Assert.Equal("hidden", Assert.Single(vm.VisibleEntries).Name);
        Assert.Equal(1, vm.CurrentFolderSummary?.Images);
        Assert.Contains(vm.DetectedEngines, item => item.SamplePaths.Contains("hidden"));
        Assert.DoesNotContain(vm.DetectedEngines, item => item.SamplePaths.Contains("late"));
    });

    [Fact]
    public Task DecryptedProtectedXp3EntriesAreFullyInspected() => host.Run(async (vm, dir) =>
    {
        var image = StandardImagePreviewTests.CreatePngBytes(5, 4);
        string xp3Path = Path.Combine(dir, "protected.xp3");
        await File.WriteAllBytesAsync(xp3Path, BuildXorProtectedXp3("cg_no_ext", image, key: 0xAA));

        Assert.True(await vm.OpenPathAsync(xp3Path), vm.StatusText);
        var entry = Assert.Single(vm.VisibleEntries);
        Assert.Equal("cg_no_ext", entry.Name);
        Assert.Equal("true", entry.Metadata?.GetValueOrDefault("xp3.protected"));
        Assert.Equal("image.standard.magic", entry.ContentFormatId);
        Assert.True(entry.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage));
        Assert.Equal(1, vm.CurrentFolderSummary?.Images);
        Assert.DoesNotContain("跳过", vm.InspectionSummary);
        Assert.Contains(vm.DetectedEngines, item => item.SamplePaths.Contains("cg_no_ext"));
    });

    [Fact]
    public Task SingleMisnamedFileAndExtensionlessMeiArchiveEntryAreDetected() => host.Run(async (vm, dir) =>
    {
        string misnamed = Path.Combine(dir, "wrong.mp4");
        await File.WriteAllBytesAsync(misnamed, StandardImagePreviewTests.CreatePngBytes(6, 3));

        Assert.True(await vm.OpenPathAsync(misnamed), vm.StatusText);
        var row = Assert.Single(vm.VisibleEntries);
        Assert.Equal("image.standard.magic", row.FormatId);
        Assert.True(row.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage));
        Assert.False(row.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewVideo));
        Assert.Contains("当前文件", vm.InspectionSummary);
        await ViewModelHost.WaitForPreview(vm);
        Assert.Equal(InspectorState.Image, vm.InspectorState);

        await vm.RefreshCurrentFolderCommand.ExecuteAsync(null);
        Assert.Contains("当前文件", vm.InspectionSummary);
        Assert.Contains(vm.DetectedEngines, item => item.FormatId == "image.standard.magic");

        string zipPath = Path.Combine(dir, "mei.zip");
        byte[] mei = new byte[128];
        "Entis\x1a"u8.CopyTo(mei);
        "Moving Entis Image"u8.CopyTo(mei.AsSpan(16));
        "Header  "u8.CopyTo(mei.AsSpan(64));
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            Write(archive, "opening.bin", mei);

        Assert.True(await vm.OpenPathAsync(zipPath), vm.StatusText);
        var movie = Assert.Single(vm.VisibleEntries);
        Assert.Equal("video.entis.mei", movie.ContentFormatId);
        Assert.True(movie.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewVideo));
        vm.SelectedFileNode = movie;
        await ViewModelHost.WaitForPreview(vm);
        Assert.Equal(InspectorState.Video, vm.InspectorState);
        Assert.True(vm.VideoRequiresSpecializedPlayer);
        Assert.False(vm.CanOpenVideoExternally);
    });

    [Fact]
    public Task ArtemisScenarioAstIsClassifiedAsTextNotSpriteMetadata() => host.Run(async (vm, dir) =>
    {
        const string scenario = """
            astver = 2.0
            astname = "ast"
            ast = {
                ["0061_00001"] = {
                    {"savetitle", text="Common Route"},
                    {"bg", speed=80000, file="bg01a", path=":bg/", x2=0, y2=360, x=0, y=-360, ax=1280, ay=720, bx=-640, by=-360},
                    {"bgm", file="bgm01"},
                    {"text"},
                    text = { ja = { { name = {"A"}, "「……」", {"rt2"} } } },
                    linknext = "0061_00002",
                    line = 22,
                },
            }
            """;
        const string ipt = """sprite={ file="eye.png", x=-3, y=4, width=6, height=7 }""";
        const string panelAst = """{storage='eye.png', left:-3, top:4, width:6, height:7}""";

        byte[] scenarioBytes = Encoding.UTF8.GetBytes(scenario);
        byte[] iptBytes = Encoding.UTF8.GetBytes(ipt);
        byte[] panelAstBytes = Encoding.UTF8.GetBytes(panelAst);

        string zipPath = Path.Combine(dir, "sample.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            Write(archive, "script/01_common58.ast", scenarioBytes);
            Write(archive, "sprite/hero.ipt", iptBytes);
        }

        Assert.True(await vm.OpenPathAsync(zipPath), vm.StatusText);
        var astNode = vm.VisibleEntries.Single(n => n.DisplayPath == "script/01_common58.ast");
        Assert.True(astNode.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewText));
        Assert.False(astNode.Capabilities.HasFlag(ArchiveEntryCapabilities.SpriteMetadata));
        Assert.Equal("text.nscripter", astNode.ContentFormatId);
        Assert.Equal("文本", UiFormat.KindLabel(astNode));
        Assert.False(UiFormat.CanSendToStudio(astNode));

        var iptNode = vm.VisibleEntries.Single(n => n.DisplayPath == "sprite/hero.ipt");
        Assert.True(iptNode.Capabilities.HasFlag(ArchiveEntryCapabilities.SpriteMetadata));
        Assert.Equal("立绘元数据", UiFormat.KindLabel(iptNode));
        Assert.True(UiFormat.CanSendToStudio(iptNode));

        string hostDir = Path.Combine(dir, "host");
        Directory.CreateDirectory(Path.Combine(hostDir, "script"));
        Directory.CreateDirectory(Path.Combine(hostDir, "sprite"));
        await File.WriteAllBytesAsync(Path.Combine(hostDir, "script", "01_common58.ast"), scenarioBytes);
        await File.WriteAllBytesAsync(Path.Combine(hostDir, "sprite", "hero.ipt"), iptBytes);
        await File.WriteAllBytesAsync(Path.Combine(hostDir, "sprite", "panel.ast"), panelAstBytes);

        using var provider = GalForgeServices.BuildServiceProvider();
        var detector = provider.GetRequiredService<EngineDetector>();
        var report = await detector.InspectDirectoryAsync(hostDir, OperationContext.Default);
        Assert.True(report.IsSuccess, report.Error?.Message);
        Assert.Contains("sprite/hero.ipt", report.Value.SpriteMetadataPaths);
        Assert.Contains("sprite/panel.ast", report.Value.SpriteMetadataPaths);
        Assert.DoesNotContain("script/01_common58.ast", report.Value.SpriteMetadataPaths);
    });

    private static byte[] BuildXorProtectedXp3(string name, byte[] plain, byte key)
    {
        static byte[] I(int v) => BitConverter.GetBytes(v);
        static byte[] L(long v) => BitConverter.GetBytes(v);
        static byte[] Chunk(string tag, byte[] data) => [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];

        uint a = 1, b = 0;
        foreach (byte v in plain)
        {
            a = (a + v) % 65521;
            b = (b + a) % 65521;
        }
        uint adler = (b << 16) | a;

        byte[] enc = new byte[plain.Length];
        for (int i = 0; i < plain.Length; i++) enc[i] = (byte)(plain[i] ^ key);

        byte[] nameBytes = Encoding.Unicode.GetBytes(name);
        byte[] info =
        [
            .. I(int.MinValue),
            .. L(plain.Length),
            .. L(enc.Length),
            .. BitConverter.GetBytes((ushort)name.Length),
            .. nameBytes
        ];
        byte[] segm = [.. I(0), .. L(19), .. L(plain.Length), .. L(enc.Length)];
        byte[] index = Chunk("File", [.. Chunk("info", info), .. Chunk("segm", segm), .. Chunk("adlr", I(unchecked((int)adler)))]);
        long indexOffset = 19 + enc.Length;
        return [88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1, .. L(indexOffset), .. enc, 0, .. L(index.Length), .. index];
    }

    private static void Write(ZipArchive archive, string name, byte[] data)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(data);
    }

    private sealed class RecordingProbe : IImageDecoder
    {
        public ConcurrentQueue<string> Files { get; } = new();
        public string FormatId => "test.asset";
        public string DisplayName => "Asset";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".asset"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        {
            if (!virtualName.EndsWith(".asset", StringComparison.Ordinal)) return FormatProbeResult.NoMatch(FormatId);
            Files.Enqueue(virtualName);
            return new(FormatId, 1, ["Test"]);
        }

        public ValueTask<Result<DecodedImageSet>> DecodeAsync(
            string virtualName, IBinarySource source, OperationContext context) => throw new NotSupportedException();
    }
}
