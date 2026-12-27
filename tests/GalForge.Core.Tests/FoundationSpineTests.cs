using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.Catalog;
using GalForge.Infrastructure.Extraction;
using GalForge.Infrastructure.IO;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Core.Tests;

public sealed class FoundationSpineTests
{
    private sealed class StopAtPreflight(CancellationTokenSource cancellation) : IProgress<OperationProgress>
    {
        public List<string> Stages { get; } = [];
        public void Report(OperationProgress progress)
        {
            Stages.Add(progress.Stage);
            if (progress.Stage == "Preparing") cancellation.Cancel();
        }
    }

    [Fact]
    public async Task CancellingDuringDestinationChecksStopsBeforeReadingOrWritingEntries()
    {
        using var services = GalForgeServices.BuildServiceProvider();
        var dir = Directory.CreateTempSubdirectory("galforge-preflight-");
        try
        {
            var input = Path.Combine(dir.FullName, "image.bin");
            await File.WriteAllBytesAsync(input, [1, 2, 3]);
            await using var vfs = (await VirtualFileSystem.OpenPathAsync(input, new FormatRegistry(), OperationContext.Default)).Value;
            using var stop = new CancellationTokenSource();
            var progress = new StopAtPreflight(stop);
            var ctx = new OperationContext { CancellationToken = stop.Token, Progress = progress };
            var output = Path.Combine(dir.FullName, "dest");
            var exporter = services.GetRequiredService<ExtractionOrchestrator>();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                exporter.ExtractNodesAsync(vfs, Enumerable.Repeat(vfs.Root, 300).ToArray(), output, new(), ctx).AsTask());
            Assert.Equal(new[] { "Preparing" }, progress.Stages);
            Assert.False(Directory.Exists(output));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task SchemeCatalogLoadsBuiltInAndUserOverrides()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-cat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string builtIn = Path.Combine(AppContext.BaseDirectory, "data", "schemes.builtin.json");
            string userPath = Path.Combine(tempDir, "schemes.user.json");
            var catalog = new JsonSchemeCatalog(builtIn, userPath);
            await catalog.ReloadAsync();

            Assert.NotEmpty(catalog.BuiltIn.Schemes);
            Assert.Contains(catalog.BuiltIn.Schemes, s => s.FormatId == "archive.xp3");

            await catalog.SaveUserOverrideAsync(new UserKeyOverride(
                "ov1", "Test Game", "archive.catsystem2.int", "SampleGame",
                new Dictionary<string, string> { ["v_code2"] = "MY_TEST_KEY" }));

            var reloaded = new JsonSchemeCatalog(builtIn, userPath);
            await reloaded.ReloadAsync();
            var kp = reloaded.BuildKeyProvider(@"D:\Games\SampleGame");
            Assert.True(kp.TryGetValue("archive.catsystem2.int", "v_code2", out var val));
            Assert.Equal("MY_TEST_KEY", val);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AtomicExtractionWritesAndCleansUpOnCancel()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new AtomicFileExtractionService();
            byte[] payload = [1, 2, 3, 4, 5];
            var ok = await svc.WriteBytesAtomicAsync(tempDir, "sub/test.bin", payload, OperationContext.Default);
            Assert.True(ok.IsSuccess);
            Assert.Equal(payload, await File.ReadAllBytesAsync(ok.Value));

            var rejected = await svc.WriteBytesAtomicAsync(tempDir, "../bad.bin", payload, OperationContext.Default);
            Assert.False(rejected.IsSuccess);
            Assert.Equal(DiagnosticCode.PathValidationFailed, rejected.Error!.Code);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await svc.WriteBytesAtomicAsync(tempDir, "sub/cancelled.bin", payload, new OperationContext { CancellationToken = cts.Token }));
            Assert.False(File.Exists(Path.Combine(tempDir, "sub", "cancelled.bin")));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SyntheticArchiveFlowsThroughVfsToEncodedPng()
    {
        // End-to-end spine verification: fake archive -> VFS -> image decoder -> PNG encoding.
        using var sp = GalForgeServices.BuildServiceProvider();
        var registry = sp.GetRequiredService<FormatRegistry>();
        registry.AddArchiveFormat(new TinySyntheticArchiveFormat());
        registry.AddImageDecoder(new TinyRawImageDecoder());

        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-vfs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Magic "GFAR" + 1 entry "dot.gfi" containing "GFIM" + 2x2 RGBA pixels.
            byte[] img = [
                (byte)'G', (byte)'F', (byte)'I', (byte)'M',
                2, 0, 2, 0,
                255, 0, 0, 255,   0, 255, 0, 255,
                0, 0, 255, 255,   255, 255, 255, 128
            ];
            byte[] arc = [(byte)'G', (byte)'F', (byte)'A', (byte)'R', .. img];
            string arcPath = Path.Combine(tempDir, "sample.gfar");
            await File.WriteAllBytesAsync(arcPath, arc);

            await using var vfs = (await VirtualFileSystem.OpenPathAsync(arcPath, registry, OperationContext.Default)).Value;
            var children = await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default);
            Assert.True(children.IsSuccess);
            var entryNode = Assert.Single(children.Value);

            var srcRes = await vfs.OpenSourceAsync(entryNode.Id, OperationContext.Default);
            Assert.True(srcRes.IsSuccess);
            await using var entrySrc = srcRes.Value;

            var decoder = registry.MatchImage(entryNode.Name, entrySrc, ResourceLimits.Default);
            Assert.NotNull(decoder);
            var decoded = await decoder!.Value.Decoder.DecodeAsync(entryNode.Name, entrySrc, OperationContext.Default);
            Assert.True(decoded.IsSuccess);
            using var imgSet = decoded.Value;
            Assert.Equal(2, imgSet.Images[0].Width);
            Assert.Equal(2, imgSet.Images[0].Height);

            var compositor = sp.GetRequiredService<GalForge.Core.Studio.ISpriteCompositor>();
            var png = compositor.EncodePng(imgSet.Images[0]);
            Assert.True(png.IsSuccess);
            Assert.True(png.Value.Length > 8);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png.Value[..4]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractionOrchestratorDisambiguatesCollidingDecodedDestinations()
    {
        using var sp = GalForgeServices.BuildServiceProvider();
        var registry = sp.GetRequiredService<FormatRegistry>();
        registry.AddArchiveFormat(new DuplicateImageArchiveFormat());
        registry.AddImageDecoder(new TinyRawImageDecoder());

        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-dup-{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempDir, "out");
        Directory.CreateDirectory(tempDir);
        try
        {
            string arcPath = Path.Combine(tempDir, "dup.dpar");
            await File.WriteAllBytesAsync(arcPath, "DPAR"u8.ToArray());

            await using var vfs = (await VirtualFileSystem.OpenPathAsync(arcPath, registry, OperationContext.Default)).Value;
            var children = (await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default)).Value;
            Assert.Equal(3, children.Count);

            var orchestrator = sp.GetRequiredService<ExtractionOrchestrator>();
            var listed = children.Select(c => c with { FormatId = "archive.xp3" }).ToList();
            string noticeName = "$$$ " + new string('x', 300);
            listed.Add(new VfsNode(
                new VfsNodeId("xp3-notice"),
                null,
                noticeName,
                noticeName,
                VfsNodeKind.File,
                12,
                ArchiveEntryCapabilities.Extract,
                "archive.xp3"));
            var summary = await orchestrator.ExtractNodesAsync(vfs, listed, outDir, new ExtractionOptions(DecodeImagesToPng: true), OperationContext.Default);
            Assert.Equal(3, summary.Succeeded);
            Assert.Equal(0, summary.Failed);
            Assert.Contains(summary.Diagnostics, d =>
                d.Severity == DiagnosticSeverity.Info && d.Message.Contains("notice", StringComparison.OrdinalIgnoreCase));
            Assert.True(File.Exists(Path.Combine(outDir, "a.gfi.png")));
            Assert.True(File.Exists(Path.Combine(outDir, "a.tlg.png")));
            Assert.True(File.Exists(Path.Combine(outDir, "a.png")));
            Assert.Equal(DuplicateImageArchiveFormat.Png, await File.ReadAllBytesAsync(Path.Combine(outDir, "a.png")));
            Assert.Contains(summary.Diagnostics, d =>
                d.Code == DiagnosticCode.CollisionDetected && d.Severity == DiagnosticSeverity.Warning);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SchemeCatalogFailedReloadPreservesPriorSnapshot()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-cat2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string builtIn = Path.Combine(tempDir, "builtin.json");
            string valid = """{"schemaVersion":1,"updatedAt":"2026-12-23","schemes":[{"schemeId":"s1","engineFamily":"T","formatId":"f1","displayName":"D","defaultStatus":"supported","extensions":[".x"],"parameters":[]}]}""";
            await File.WriteAllTextAsync(builtIn, valid);

            var catalog = new JsonSchemeCatalog(builtIn, Path.Combine(tempDir, "user.json"));
            await catalog.ReloadAsync();
            Assert.Single(catalog.BuiltIn.Schemes);

            await File.WriteAllTextAsync(builtIn, "{bad json");
            await Assert.ThrowsAnyAsync<Exception>(async () => await catalog.ReloadAsync());
            Assert.Single(catalog.BuiltIn.Schemes);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractionOrchestratorSanitizesInvalidWindowsOutputNames()
    {
        using var sp = GalForgeServices.BuildServiceProvider();
        var registry = sp.GetRequiredService<FormatRegistry>();
        registry.AddArchiveFormat(new DuplicateImageArchiveFormat());
        registry.AddImageDecoder(new TinyRawImageDecoder());

        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-safe-{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempDir, "out");
        Directory.CreateDirectory(tempDir);
        try
        {
            string arcPath = Path.Combine(tempDir, "dup.dpar");
            await File.WriteAllBytesAsync(arcPath, "DPAR"u8.ToArray());
            await using var vfs = (await VirtualFileSystem.OpenPathAsync(arcPath, registry, OperationContext.Default)).Value;
            var children = (await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default)).Value;
            VfsNode renamed = children[0] with { Name = "a?b:*.gfi", DisplayPath = "a?b:*.gfi" };

            var orchestrator = sp.GetRequiredService<ExtractionOrchestrator>();
            var summary = await orchestrator.ExtractNodesAsync(
                vfs, [renamed], outDir, new ExtractionOptions(DecodeImagesToPng: true), OperationContext.Default);
            Assert.Equal(1, summary.Succeeded);
            Assert.Equal(0, summary.Failed);
            Assert.True(File.Exists(Path.Combine(outDir, "a？b：＊.png")));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExternalToolRunnerDisablesByDefault()
    {
        var runner = new GalForge.Infrastructure.Tools.ExternalToolRunner();
        var cfg = new ExternalToolConfig("vgm", "vgmstream", Enabled: false, "C:\\missing.exe", "-o {output_file} {input}");
        var res = await runner.RunAsync(cfg, "C:\\missing.wav", Path.GetTempPath(), OperationContext.Default);
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.ExternalToolDisabled, res.Error!.Code);
    }

    private sealed class DuplicateImageArchiveFormat : IArchiveFormat
    {
        public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

        public string FormatId => "test.dpar";
        public string DisplayName => "Dup Archive";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".dpar"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
            => source.Length >= 4 && source.ReadBytesAt(0, 4).SequenceEqual("DPAR"u8.ToArray())
                ? new FormatProbeResult(FormatId, 0.99, ["DPAR"])
                : FormatProbeResult.NoMatch(FormatId);

        public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
            => ValueTask.FromResult(Result<IArchiveSession>.Ok(new Session(virtualName, source)));

        private sealed class Session(string name, IBinarySource src) : IArchiveSession
        {
            private static readonly byte[] Img =
            [
                (byte)'G', (byte)'F', (byte)'I', (byte)'M',
                1, 0, 1, 0, 10, 20, 30, 255
            ];
            public string FormatId => "test.dpar";
            public string EngineFamily => "Test";
            public string SourceName => name;
            public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

            public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
            {
                await Task.CompletedTask;
                yield return new ArchiveEntry(new ArchiveEntryId(1), "a.gfi", "a.gfi", Img.Length, Img.Length, ArchiveEntryCapabilities.Extract);
                yield return new ArchiveEntry(new ArchiveEntryId(2), "a.tlg", "a.tlg", Img.Length, Img.Length, ArchiveEntryCapabilities.Extract);
                yield return new ArchiveEntry(new ArchiveEntryId(3), "a.png", "a.png", Png.Length, Png.Length, ArchiveEntryCapabilities.Extract);
            }

            public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
                => ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(entryId.Value == 3 ? Png : Img)));

            public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
                => ValueTask.FromResult(Result<Stream>.Ok(new MemoryStream(Img, writable: false)));

            public ValueTask DisposeAsync() => src.DisposeAsync();
        }
    }

    private sealed class TinySyntheticArchiveFormat : IArchiveFormat
    {
        public string FormatId => "test.gfar";
        public string DisplayName => "Test GFAR";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".gfar"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        {
            if (source.Length < 4) return FormatProbeResult.NoMatch(FormatId);
            byte[] magic = source.ReadBytesAt(0, 4);
            return magic.SequenceEqual("GFAR"u8.ToArray())
                ? new FormatProbeResult(FormatId, 0.99, ["GFAR magic"])
                : FormatProbeResult.NoMatch(FormatId);
        }

        public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
            => ValueTask.FromResult(Result<IArchiveSession>.Ok(new Session(virtualName, source)));

        private sealed class Session(string name, IBinarySource src) : IArchiveSession
        {
            public string FormatId => "test.gfar";
            public string EngineFamily => "Test";
            public string SourceName => name;
            public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

            public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
            {
                await Task.CompletedTask;
                yield return new ArchiveEntry(new ArchiveEntryId(1), "dot.gfi", "dot.gfi", src.Length - 4, src.Length - 4,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess | ArchiveEntryCapabilities.PreviewImage);
            }

            public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
                => ValueTask.FromResult(Result<IBinarySource>.Ok(src.Slice(4, src.Length - 4)));

            public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
                => ValueTask.FromResult(Result<Stream>.Ok(src.Slice(4, src.Length - 4).OpenRead()));

            public ValueTask DisposeAsync() => src.DisposeAsync();
        }
    }

    private sealed class TinyRawImageDecoder : IImageDecoder
    {
        public string FormatId => "test.gfi";
        public string DisplayName => "Test GFI";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".gfi"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        {
            if (source.Length < 8) return FormatProbeResult.NoMatch(FormatId);
            byte[] magic = source.ReadBytesAt(0, 4);
            return magic.SequenceEqual("GFIM"u8.ToArray())
                ? new FormatProbeResult(FormatId, 0.99, ["GFIM magic"])
                : FormatProbeResult.NoMatch(FormatId);
        }

        public ValueTask<Result<DecodedImageSet>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
        {
            int w = source.ReadUInt16LE(4);
            int h = source.ReadUInt16LE(6);
            byte[] pixels = source.ReadBytesAt(8, w * h * 4);
            return ValueTask.FromResult(Result<DecodedImageSet>.Ok(new DecodedImageSet([new DecodedImage(w, h, pixels)])));
        }
    }
}
