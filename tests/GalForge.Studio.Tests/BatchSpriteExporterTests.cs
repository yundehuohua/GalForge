using System.Collections.Concurrent;
using GalForge.Core.Catalog;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Studio.Tests;

public class BatchSpriteExporterTests
{
    private static readonly SpriteCompositionDefinition Project = new("test", "Alice", 1, 1,
        [new("face", "Face", true, false, 5), new("body", "Body", true, true), new("extra", "Extra")],
        [new("base", "Base", "base"), new("hat", "Hat", "hat", GroupId: "extra"),
         new("hide", "Hide", "hide", Visible: false), new("a", "poseA", "a", GroupId: "body"),
         new("b", "poseB", "b", Visible: false, GroupId: "body"),
         new("x", "smile", "x", GroupId: "face"), new("y", "wink", "y", Visible: false, GroupId: "face")]);

    private static BatchExportPlan Plan(string template = "{name}_{index:D4}.png") =>
        BatchSpriteExporter.BuildPlan(Project, template, ResourceLimits.Default);

    private static ValueTask<Result<DecodedImage>> Resolve(SpriteLayerDefinition layer, CancellationToken ct) =>
        ValueTask.FromResult(Result<DecodedImage>.Ok(new(1, 1, [1, 2, 3, 255])));

    [Fact]
    public void ProductIncludesOptionalNoneHiddenAlternativesAndFixedVisibleLayers()
    {
        var plan = Plan("{name}_{group1}_{group2}.png");
        Assert.Equal(6, plan.TotalCombinations);
        Assert.Empty(plan.CollisionPaths);
        Assert.Equal("Alice_poseA_.png", plan.Items.First().RelativeOutputPath);
        Assert.Equal("Alice_poseB_wink.png", plan.Items.Last().RelativeOutputPath);
        Assert.Equal(new[] { "a", "base", "hat" }, plan.Items.First().ActiveLayerIds.Order());
        Assert.Equal(new[] { "b", "base", "hat", "y" }, plan.Items.Last().ActiveLayerIds.Order());
        Assert.Equal("Alice_0006.png", Plan().Items.Last().RelativeOutputPath);
        Assert.Equal("poseB_wink", Plan("{body}_{face}").Items.Last().RelativeOutputPath);
        Assert.Equal("_CON.png", Plan("CON.png").Items.First().RelativeOutputPath);
        Assert.Equal("a_b_c_.png", Plan("a/b:c?.png. ").Items.First().RelativeOutputPath);
    }

    [Theory]
    [InlineData("{name}_{index:D4}.png", 6)]
    [InlineData("{name}_{index:D4}.png", 5)]
    [InlineData("{body}_{face}.png", 6)]
    [InlineData("{body}.png", 6)]
    [InlineData("same.png", 6)]
    public void EditorSummaryMatchesExecutablePlan(string template, int limit)
    {
        var limits = new ResourceLimits { MaxBatchCombinations = limit };
        var plan = BatchSpriteExporter.BuildPlan(Project, template, limits);
        var summary = BatchSpriteExporter.Summarize(Project, template, limits);
        Assert.Equal((plan.TotalCombinations, plan.CollisionPaths.Count, plan.ExceedsLimit), summary);
    }

    [Fact]
    public void LimitsAreEnforcedBeforeMaterializingEvenWhenProductOverflows()
    {
        var plan = BatchSpriteExporter.BuildPlan(Project, "x", new() { MaxBatchCombinations = 5 });
        Assert.True(plan.ExceedsLimit);
        Assert.Equal(6, plan.TotalCombinations);
        Assert.Empty(plan.Items);
        var groups = Enumerable.Range(1, 100).Select(i => new SpriteGroupDefinition($"g{i}", "g", true)).ToArray();
        var layers = groups.Select(g => new SpriteLayerDefinition(g.GroupId, "x", "x", GroupId: g.GroupId)).ToArray();
        var huge = BatchSpriteExporter.BuildPlan(Project with { Groups = groups, Layers = layers }, "x", new());
        Assert.True(huge.ExceedsLimit);
        Assert.Empty(huge.Items);
        Assert.Equal(int.MaxValue, huge.TotalCombinations);
    }

    [Fact]
    public async Task RefusesCaseInsensitiveCollisionsAndExcessivePlansBeforeRendering()
    {
        var definition = Project with { Layers = Project.Layers.Select(l => l.LayerId == "b" ? l with { DisplayName = "POSEA" } : l).ToArray() };
        var plan = BatchSpriteExporter.BuildPlan(definition, "{body}_{face}.png", new());
        Assert.Equal(3, plan.CollisionPaths.Count);
        var output = new FakeWriter();
        foreach (var invalid in new[] { plan, Plan() with { ExceedsLimit = true } })
        {
            var result = await BatchSpriteExporter.ExecuteAsync(definition, invalid, "out", Resolve, new SkiaSpriteCompositor(), output);
            Assert.Equal(0, result.Succeeded);
            Assert.Equal(invalid.ExceedsLimit ? DiagnosticCode.ResourceLimitExceeded : DiagnosticCode.CollisionDetected,
                Assert.Single(result.Diagnostics).Code);
        }
        Assert.Empty(output.Files);
    }

    [Fact]
    public async Task RendersSelectedLayersAndUsesBoundedAtomicWrites()
    {
        var output = new FakeWriter();
        var calls = new ConcurrentBag<string>();
        var result = await BatchSpriteExporter.ExecuteAsync(Project, Plan(), "out", (layer, ct) =>
        {
            calls.Add(layer.LayerId);
            return Resolve(layer, ct);
        }, new SkiaSpriteCompositor(), output, context: new() { Limits = new() { MaxParallelism = 2 } });
        Assert.Equal((6, 0, false), (result.Succeeded, result.Failed, result.Cancelled));
        Assert.InRange(output.Peak, 1, 2);
        Assert.Equal(3, calls.Count(x => x == "b"));
        Assert.Equal(2, calls.Count(x => x == "y"));
        Assert.DoesNotContain("hide", calls);
        Assert.Equal(6, output.Files.Count);
        Assert.All(output.Files.Values, bytes => Assert.Equal(new byte[] { 137, 80, 78, 71 }, bytes[..4]));
    }

    [Fact]
    public async Task ContinuesPastResolverFailuresAndCollectsDiagnostics()
    {
        var output = new FakeWriter();
        var result = await BatchSpriteExporter.ExecuteAsync(Project, Plan("{index}.webp"), "out", (layer, ct) =>
            layer.LayerId == "a" ? ValueTask.FromResult(Result<DecodedImage>.Fail(DiagnosticCode.MissingCompanion, "missing"))
                : Resolve(layer, ct), new SkiaSpriteCompositor(), output, webp: true);
        Assert.Equal((3, 3), (result.Succeeded, result.Failed));
        Assert.Equal(3, result.Diagnostics.Count);
        Assert.All(output.Files.Values, bytes => Assert.Equal("WEBP"u8.ToArray(), bytes[8..12]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationStopsBeforeAnyWrite(bool cancelBefore)
    {
        using var cts = new CancellationTokenSource();
        if (cancelBefore) cts.Cancel();
        var output = new FakeWriter();
        var result = await BatchSpriteExporter.ExecuteAsync(Project, Plan(), "out", (layer, ct) =>
        {
            cts.Cancel();
            return Resolve(layer, ct);
        }, new SkiaSpriteCompositor(), output, context: new() { CancellationToken = cts.Token });
        Assert.True(result.Cancelled);
        Assert.Equal(0, result.Failed);
        Assert.Empty(output.Files);
    }

    [Fact]
    public async Task CountsRejectedAtomicWritesAndReportsTheOriginalDiagnostic()
    {
        var sink = new ListDiagnosticSink();
        var output = new FakeWriter { Reject = "Alice_0004.png" };
        var result = await BatchSpriteExporter.ExecuteAsync(Project, Plan(), "out", Resolve,
            new SkiaSpriteCompositor(), output, context: new() { Diagnostics = sink });
        Assert.Equal((5, 1, false), (result.Succeeded, result.Failed, result.Cancelled));
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal(output.Reject, error.Source);
        Assert.Equal(DiagnosticCode.IoError, error.Code);
        Assert.Equal(error, Assert.Single(sink.Snapshot()));
    }

    [Fact]
    public async Task SharedPrefixCacheStaysActiveWithinBudgetAndFallsBackOverBudget()
    {
        var cached = new FakeWriter();
        var cachedCalls = new ConcurrentBag<string>();
        var cachedResult = await BatchSpriteExporter.ExecuteAsync(Project, Plan(), "out", (layer, ct) =>
        {
            cachedCalls.Add(layer.LayerId);
            return Resolve(layer, ct);
        }, new SkiaSpriteCompositor(), cached);
        Assert.Equal((6, 0, false), (cachedResult.Succeeded, cachedResult.Failed, cachedResult.Cancelled));
        Assert.Equal(1, cachedCalls.Count(x => x == "base"));

        var fallback = new FakeWriter();
        var fallbackCalls = new ConcurrentBag<string>();
        var fallbackResult = await BatchSpriteExporter.ExecuteAsync(Project, Plan(), "out", (layer, ct) =>
        {
            fallbackCalls.Add(layer.LayerId);
            return Resolve(layer, ct);
        }, new SkiaSpriteCompositor(), fallback,
            context: new() { Limits = new() { MaxMemoryCacheBytes = 8, MaxParallelism = 1 } });
        Assert.Equal((6, 0, false), (fallbackResult.Succeeded, fallbackResult.Failed, fallbackResult.Cancelled));
        Assert.Equal(6, fallbackCalls.Count(x => x == "base"));
        Assert.Equal(cached.Files.Count, fallback.Files.Count);
        foreach (var (name, bytes) in cached.Files)
            Assert.Equal(bytes, fallback.Files[name]);
    }

    [Fact]
    public async Task PrefixCacheDoesNotConfuseLayerIdsContainingSeparators()
    {
        var colors = new Dictionary<string, byte[]>
        {
            ["a"] = [255, 0, 0, 255],
            ["b"] = [0, 255, 0, 255],
            ["c"] = [0, 0, 255, 255],
            ["d"] = [255, 255, 0, 255],
            ["a\0b"] = [255, 0, 255, 255]
        };
        var layers = new[]
        {
            new SpriteLayerDefinition("a", "a", "a", ZIndex: 0),
            new SpriteLayerDefinition("b", "b", "b", ZIndex: 1),
            new SpriteLayerDefinition("c", "c", "c", ZIndex: 2),
            new SpriteLayerDefinition("d", "d", "d", ZIndex: 3),
            new SpriteLayerDefinition("a\0b", "ab", "ab", ZIndex: 4)
        };
        var definition = new SpriteCompositionDefinition("sep", "Sep", 1, 1, [], layers);
        var plan = new BatchExportPlan(4,
            [new("one.png", ["a", "b"]), new("two.png", ["a", "c"]),
             new("three.png", ["a\0b"]), new("four.png", ["a", "d"])],
            [], false);
        var output = new FakeWriter();
        var result = await BatchSpriteExporter.ExecuteAsync(definition, plan, "out",
            (layer, _) => ValueTask.FromResult(Result<DecodedImage>.Ok(new(1, 1, colors[layer.LayerId]))),
            new SkiaSpriteCompositor(), output);
        Assert.Equal((4, 0, false), (result.Succeeded, result.Failed, result.Cancelled));
        using var three = SkiaSharp.SKBitmap.Decode(output.Files["three.png"]);
        var threePixel = three.GetPixel(0, 0);
        Assert.Equal((255, 0, 255), ((int)threePixel.Red, (int)threePixel.Green, (int)threePixel.Blue));
        using var one = SkiaSharp.SKBitmap.Decode(output.Files["one.png"]);
        var onePixel = one.GetPixel(0, 0);
        Assert.Equal((0, 255, 0), ((int)onePixel.Red, (int)onePixel.Green, (int)onePixel.Blue));
    }

    [Fact]
    public async Task PrefixCacheCapsPrefixDepthWithoutDroppingLayers()
    {
        const int fixedLayers = 40;
        var colors = new Dictionary<string, byte[]>();
        var layers = new List<SpriteLayerDefinition>();
        for (int i = 0; i < fixedLayers; i++)
        {
            string id = $"l{i}";
            colors[id] = [0, 0, 0, 255];
            layers.Add(new SpriteLayerDefinition(id, id, id, ZIndex: i));
        }
        var topColors = new[] { (255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 0) };
        var items = new List<BatchExportItem>();
        for (int i = 0; i < 4; i++)
        {
            string id = $"top{i}";
            colors[id] = [(byte)topColors[i].Item1, (byte)topColors[i].Item2, (byte)topColors[i].Item3, 255];
            layers.Add(new SpriteLayerDefinition(id, id, id, ZIndex: fixedLayers + i));
            var active = Enumerable.Range(0, fixedLayers).Select(n => $"l{n}").Append(id).ToArray();
            items.Add(new BatchExportItem($"top{i}.png", active));
        }
        var definition = new SpriteCompositionDefinition("deep", "Deep", 1, 1, [], layers);
        var output = new FakeWriter();
        var result = await BatchSpriteExporter.ExecuteAsync(definition, new BatchExportPlan(4, items, [], false), "out",
            (layer, _) => ValueTask.FromResult(Result<DecodedImage>.Ok(new(1, 1, colors[layer.LayerId]))),
            new SkiaSpriteCompositor(), output);
        Assert.Equal((4, 0, false), (result.Succeeded, result.Failed, result.Cancelled));
        for (int i = 0; i < 4; i++)
        {
            using var bitmap = SkiaSharp.SKBitmap.Decode(output.Files[$"top{i}.png"]);
            var pixel = bitmap.GetPixel(0, 0);
            Assert.Equal(topColors[i], ((int)pixel.Red, (int)pixel.Green, (int)pixel.Blue));
        }
    }

    [Fact]
    public async Task PrefixPlanningHonorsCancellationBeforeResolvingAnyLayer()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var output = new FakeWriter();
        int calls = 0;
        var result = await BatchSpriteExporter.ExecuteAsync(Project, Plan(), "out", (layer, ct) =>
        {
            Interlocked.Increment(ref calls);
            return Resolve(layer, ct);
        }, new SkiaSpriteCompositor(), output, context: new() { CancellationToken = cts.Token });
        Assert.True(result.Cancelled);
        Assert.Equal((0, 0), (result.Succeeded, result.Failed));
        Assert.Equal(0, calls);
        Assert.Empty(output.Files);
    }

    private sealed class FakeWriter : IExtractionService
    {
        public ConcurrentDictionary<string, byte[]> Files { get; } = new();
        public string? Reject { get; init; }
        public int Peak { get; private set; }
        private int inFlight;
        public async ValueTask<Result<string>> WriteBytesAtomicAsync(string outputRoot, string relativePath,
            ReadOnlyMemory<byte> data, OperationContext context, bool overwrite = true)
        {
            lock (Files) Peak = Math.Max(Peak, ++inFlight);
            await Task.Delay(5, context.CancellationToken);
            lock (Files) inFlight--;
            if (relativePath == Reject) return Result<string>.Fail(DiagnosticCode.IoError, "write failed", relativePath);
            Files[relativePath] = data.ToArray();
            return Result<string>.Ok(relativePath);
        }

        public Result<string> ValidateDestinationPath(string root, string path) => throw new NotSupportedException();
        public IReadOnlyList<string> DetectCollisions(string root, IEnumerable<string> paths) => throw new NotSupportedException();
        public ValueTask<Result<string>> WriteStreamAtomicAsync(string root, string path, Stream source, OperationContext context,
            bool overwrite = true) => throw new NotSupportedException();
    }
}
