using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using GalForge.Core.Catalog;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Studio;

/// <summary>Completed writes and item errors. Cancelled, unstarted items are not failures.</summary>
public sealed record BatchExportResult(int Succeeded, int Failed, bool Cancelled, IReadOnlyList<DiagnosticMessage> Diagnostics);

/// <summary>Plans a finite product of layer choices and exports it through the host's atomic writer.</summary>
public static partial class BatchSpriteExporter
{
    [GeneratedRegex(@"\{(?<key>[^{}:]+)(?::(?<format>[dD][0-9]{0,2}))?\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Device();

    private const int MaxPrefixLayers = 32;
    private const long MaxPrefixIndexBytes = 8L * 1024 * 1024;

    private static string SafeName(string name)
    {
        string safe = new string(name.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        return safe.Length == 0 || Device().IsMatch(safe) ? "_" + safe : safe;
    }

    /// <summary>
    /// Name tokens include {name}, one-based {index:D4}, {group1}, {group2}, ... in
    /// group sort order, or the group ID. An omitted optional choice yields an empty token.
    /// Counts larger than Int32.MaxValue saturate and cannot be executed.
    /// </summary>
    public static BatchExportPlan BuildPlan(SpriteCompositionDefinition definition, string filenameTemplate, ResourceLimits limits,
        bool inferGroups = false) =>
        BuildPlan(definition, filenameTemplate, limits, inferGroups, filter: null);

    public static BatchExportPlan BuildPlan(SpriteCompositionDefinition definition, string filenameTemplate, ResourceLimits limits,
        bool inferGroups, SpriteVariantFilter? filter) =>
        Plan(definition, filenameTemplate, limits, new(definition, inferGroups, filter), includeItems: true);

    /// <summary>Count combinations and name conflicts without allocating layer lists for the editor.</summary>
    public static (int TotalCombinations, int CollisionCount, bool ExceedsLimit) Summarize(
        SpriteCompositionDefinition definition, string filenameTemplate, ResourceLimits limits)
    {
        var plan = Plan(definition, filenameTemplate, limits, new(definition, false), includeItems: false);
        return (plan.TotalCombinations, plan.CollisionPaths.Count, plan.ExceedsLimit);
    }

    public static (int TotalCombinations, int CollisionCount, bool ExceedsLimit, string Groups) Summarize(
        SpriteCompositionDefinition definition, string filenameTemplate, ResourceLimits limits, bool inferGroups)
    {
        var summary = SummarizeDetailed(definition, filenameTemplate, limits, inferGroups, filter: null);
        return (summary.TotalCombinations, summary.CollisionCount, summary.ExceedsLimit, summary.Groups);
    }

    public static BatchExportSummary SummarizeDetailed(
        SpriteCompositionDefinition definition, string filenameTemplate, ResourceLimits limits,
        bool inferGroups, SpriteVariantFilter? filter = null)
    {
        var tree = new SpriteVariantTree(definition, inferGroups, filter);
        string? sample = null;
        if (tree.Count > 0)
        {
            var sampleTokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            tree.Select(0, null, sampleTokens);
            sample = FormatPath(definition.Name, filenameTemplate, 0, tree, sampleTokens);
        }
        var plan = Plan(definition, filenameTemplate, limits, tree, includeItems: false);
        return new(plan.TotalCombinations, plan.CollisionPaths.Count, plan.ExceedsLimit, tree.Description, sample);
    }

    private static string FormatPath(string compositionName, string filenameTemplate, int index,
        SpriteVariantTree tree, Dictionary<string, string> tokens) =>
        SafeName(Placeholder().Replace(filenameTemplate, match =>
        {
            string key = match.Groups["key"].Value;
            if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) return compositionName;
            if (key.Equals("index", StringComparison.OrdinalIgnoreCase))
                return (index + 1).ToString(match.Groups["format"].Value, CultureInfo.InvariantCulture);
            return tree.ResolveToken(tokens, key, match.Value);
        }));

    private static BatchExportPlan Plan(SpriteCompositionDefinition definition,
        string filenameTemplate, ResourceLimits limits, SpriteVariantTree tree, bool includeItems)
    {
        int count = tree.Count;
        if (count == 0) return new(0, [], [], false);
        if (count > limits.MaxBatchCombinations || count == int.MaxValue) return new(count, [], [], true);

        // The default template ends in a unique numeric index, even after filename sanitization.
        if (!includeItems && (count <= 1 || filenameTemplate == "{name}_{index:D4}.png"))
            return new(count, [], [], false);

        var items = new List<BatchExportItem>(includeItems ? count : 0);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collisions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int n = 0; n < count; n++)
        {
            var active = includeItems ? new List<string>() : null;
            tree.Select(n, active, tokens);

            string path = FormatPath(definition.Name, filenameTemplate, n, tree, tokens);
            if (!seen.Add(path)) collisions.Add(path);
            if (active is not null) items.Add(new(path, active));
        }
        return new(count, items, collisions.ToArray(), false);
    }

    /// <summary>
    /// Executes with the operation context's resource limits. The resolver may be called
    /// concurrently, and retains ownership of the images it supplies. When
    /// <paramref name="authorizedOverwritePaths"/> is supplied, only those relative output
    /// paths may be overwritten; all other destinations fail instead of replacing files
    /// that appeared after preflight confirmation.
    /// </summary>
    public static async ValueTask<BatchExportResult> ExecuteAsync(SpriteCompositionDefinition definition,
        BatchExportPlan plan, string outputRoot,
        Func<SpriteLayerDefinition, CancellationToken, ValueTask<Result<DecodedImage>>> imageResolver,
        ISpriteCompositor compositor, IExtractionService extractionService, SpriteRenderOptions? renderOptions = null,
        bool webp = false, OperationContext? context = null, bool overwrite = true,
        IReadOnlySet<string>? authorizedOverwritePaths = null)
    {
        context ??= OperationContext.Default;
        var errors = new ConcurrentQueue<DiagnosticMessage>();
        int succeeded = 0, failed = 0;
        var token = context.CancellationToken;
        var limits = context.Limits;
        void Report(DiagnosticMessage diagnostic)
        {
            errors.Enqueue(diagnostic);
            context.Diagnostics.Report(diagnostic);
        }

        if (plan.ExceedsLimit || Math.Max(plan.TotalCombinations, plan.Items.Count) > limits.MaxBatchCombinations)
            Report(DiagnosticMessage.Error(DiagnosticCode.ResourceLimitExceeded, "Batch exceeds the combination limit."));
        if (plan.CollisionPaths.Count > 0)
            Report(DiagnosticMessage.Error(DiagnosticCode.CollisionDetected, "Batch contains duplicate filenames.", plan.CollisionPaths[0]));
        if (!errors.IsEmpty) return new(0, 0, false, errors.ToArray());

        var opts = renderOptions ?? new();
        long baseCanvasBytes = SpriteGeometry.Fits(definition.CanvasWidth, definition.CanvasHeight)
            ? (long)definition.CanvasWidth * definition.CanvasHeight * 4
            : long.MaxValue;
        bool usePrefixCache = compositor is SkiaSpriteCompositor &&
                              plan.Items.Count >= 4 &&
                              baseCanvasBytes <= limits.MaxMemoryCacheBytes &&
                              opts.TrimPadding >= 0 &&
                              opts.MaxOutputWidth is not <= 0 &&
                              opts.MaxOutputHeight is not <= 0;

        async ValueTask<DiagnosticMessage?> EncodeAndWriteAsync(DecodedImage image, string relativeOutputPath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = webp ? compositor.EncodeWebP(image) : compositor.EncodePng(image);
            if (!bytes.IsSuccess) return bytes.Error;
            ct.ThrowIfCancellationRequested();
            bool allowOverwrite = overwrite &&
                (authorizedOverwritePaths is null || authorizedOverwritePaths.Contains(relativeOutputPath));
            var write = await extractionService.WriteBytesAtomicAsync(outputRoot, relativeOutputPath, bytes.Value, context, allowOverwrite)
                .ConfigureAwait(false);
            return write.Error;
        }

        async ValueTask<DiagnosticMessage?> ExportFullAsync(BatchExportItem item, CancellationToken ct)
        {
            var active = item.ActiveLayerIds.ToHashSet();
            var layers = definition.Layers.Where(l => active.Contains(l.LayerId)).Select(l => l with { Visible = true }).ToArray();
            var result = await compositor.RenderAsync(definition with { Layers = layers }, imageResolver, opts, ct)
                .ConfigureAwait(false);
            if (!result.IsSuccess) return result.Error;
            using var image = result.Value;
            return await EncodeAndWriteAsync(image, item.RelativeOutputPath, ct).ConfigureAwait(false);
        }

        // Reserve room for a canvas and an encoding buffer per worker on large sprites.
        long perWorker = Math.Max(1L, (long)definition.CanvasWidth * definition.CanvasHeight * 8);
        try
        {
            if (usePrefixCache)
            {
                var orderedLayers = definition.Layers.OrderBy(x => x.ZIndex).ToArray();
                var layerItems = new List<(BatchExportItem Item, SpriteLayerDefinition[] Layers)>(plan.Items.Count);
                // Prefixes are interned as (parent node, layer id) pairs. This avoids delimiter
                // collisions and avoids allocating ever-growing strings for shared prefixes.
                var prefixNodes = new Dictionary<(int Parent, string LayerId), int>();
                var prefixFreq = new List<int> { 0 };
                var prefixKeysPerItem = new List<int[]>(plan.Items.Count);
                long prefixBudget = Math.Max(0L, Math.Min(limits.MaxMemoryCacheBytes / 16, MaxPrefixIndexBytes));
                long prefixBytes = 0;
                bool prefixOverBudget = false;

                foreach (var item in plan.Items)
                {
                    token.ThrowIfCancellationRequested();
                    var active = item.ActiveLayerIds.ToHashSet();
                    var activeLayers = orderedLayers
                        .Where(l => active.Contains(l.LayerId) && l.Opacity != 0)
                        .Select(l => l with { Visible = true })
                        .ToArray();
                    layerItems.Add((item, activeLayers));

                    int maxPrefix = Math.Min(Math.Max(0, activeLayers.Length - 1), MaxPrefixLayers);
                    var keys = new int[maxPrefix];
                    int parent = 0;
                    for (int k = 0; k < maxPrefix; k++)
                    {
                        token.ThrowIfCancellationRequested();
                        var nodeKey = (Parent: parent, LayerId: activeLayers[k].LayerId);
                        if (!prefixNodes.TryGetValue(nodeKey, out int node))
                        {
                            node = prefixFreq.Count;
                            prefixNodes[nodeKey] = node;
                            prefixFreq.Add(0);
                            prefixBytes += 64;
                        }
                        parent = node;
                        keys[k] = node;
                        prefixFreq[node]++;
                    }
                    prefixBytes += 24 + keys.Length * 4L;
                    if (prefixBytes > prefixBudget)
                    {
                        prefixOverBudget = true;
                        break;
                    }
                    prefixKeysPerItem.Add(keys);
                }

                if (!prefixOverBudget)
                {
                    var groups = new Dictionary<int, (SpriteLayerDefinition[] Prefix, List<(BatchExportItem Item, SpriteLayerDefinition[] Suffix)> Entries)>();
                    var ungrouped = new List<BatchExportItem>();
                    for (int i = 0; i < layerItems.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var (item, activeLayers) = layerItems[i];
                        var keys = prefixKeysPerItem[i];
                        int bestLen = 0;
                        long bestScore = 0;
                        for (int k = 0; k < keys.Length; k++)
                        {
                            int freq = prefixFreq[keys[k]];
                            if (freq < 2) break;
                            long score = (long)freq * (k + 1);
                            if (score >= bestScore)
                            {
                                bestScore = score;
                                bestLen = k + 1;
                            }
                        }

                        if (bestLen == 0)
                        {
                            ungrouped.Add(item);
                            continue;
                        }

                        int bestKey = keys[bestLen - 1];
                        if (!groups.TryGetValue(bestKey, out var group))
                        {
                            group = (activeLayers[..bestLen], []);
                            groups[bestKey] = group;
                        }
                        group.Entries.Add((item, activeLayers[bestLen..]));
                    }

                    long workerBudget = Math.Max(1L, limits.MaxMemoryCacheBytes - baseCanvasBytes);
                    int groupWorkers = (int)Math.Clamp(workerBudget / perWorker, 1L, Math.Max(1, limits.MaxParallelism));
                    var groupParallel = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = groupWorkers };

                    foreach (var (_, (prefixLayers, entries)) in groups)
                    {
                        token.ThrowIfCancellationRequested();
                        using var baseCanvas = SkiaSpriteCompositor.CreateBlankCanvas(definition.CanvasWidth, definition.CanvasHeight);
                        DiagnosticMessage? prefixError = null;
                        try
                        {
                            var prefixRes = await SkiaSpriteCompositor.DrawLayersOntoAsync(baseCanvas, prefixLayers, imageResolver, token)
                                .ConfigureAwait(false);
                            if (!prefixRes.IsSuccess) prefixError = prefixRes.Error;
                        }
                        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                        {
                            prefixError = DiagnosticMessage.Error(DiagnosticCode.IoError, e.Message, prefixLayers[^1].LayerId);
                        }

                        if (prefixError is not null)
                        {
                            foreach (var (item, _) in entries)
                            {
                                token.ThrowIfCancellationRequested();
                                Interlocked.Increment(ref failed);
                                Report(prefixError);
                                context.Progress?.Report(new("Export", succeeded + failed, plan.Items.Count, item.RelativeOutputPath));
                            }
                            continue;
                        }

                        await Parallel.ForEachAsync(entries, groupParallel, async (entry, ct) =>
                        {
                            DiagnosticMessage? error;
                            try
                            {
                                using var canvas = SkiaSpriteCompositor.CloneCanvas(baseCanvas);
                                var drawRes = await SkiaSpriteCompositor.DrawLayersOntoAsync(canvas, entry.Suffix, imageResolver, ct)
                                    .ConfigureAwait(false);
                                if (!drawRes.IsSuccess)
                                {
                                    error = drawRes.Error;
                                }
                                else
                                {
                                    var finalized = SkiaSpriteCompositor.FinalizeCanvas(canvas, opts, ct);
                                    bool ownedFinal = !ReferenceEquals(finalized, canvas);
                                    try
                                    {
                                        error = await EncodeAndWriteAsync(finalized, entry.Item.RelativeOutputPath, ct)
                                            .ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        if (ownedFinal) finalized.Dispose();
                                    }
                                }
                            }
                            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                            {
                                error = DiagnosticMessage.Error(DiagnosticCode.IoError, e.Message, entry.Item.RelativeOutputPath);
                            }
                            if (error is null) Interlocked.Increment(ref succeeded);
                            else
                            {
                                ct.ThrowIfCancellationRequested();
                                Interlocked.Increment(ref failed);
                                Report(error);
                            }
                            context.Progress?.Report(new("Export", succeeded + failed, plan.Items.Count, entry.Item.RelativeOutputPath));
                        }).ConfigureAwait(false);
                    }

                    if (ungrouped.Count > 0)
                    {
                        int fallbackWorkers = (int)Math.Clamp(limits.MaxMemoryCacheBytes / perWorker, 1L, Math.Max(1, limits.MaxParallelism));
                        var fallbackParallel = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = fallbackWorkers };
                        await Parallel.ForEachAsync(ungrouped, fallbackParallel, async (item, ct) =>
                        {
                            DiagnosticMessage? error;
                            try { error = await ExportFullAsync(item, ct).ConfigureAwait(false); }
                            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                            {
                                error = DiagnosticMessage.Error(DiagnosticCode.IoError, e.Message, item.RelativeOutputPath);
                            }
                            if (error is null) Interlocked.Increment(ref succeeded);
                            else
                            {
                                ct.ThrowIfCancellationRequested();
                                Interlocked.Increment(ref failed);
                                Report(error);
                            }
                            context.Progress?.Report(new("Export", succeeded + failed, plan.Items.Count, item.RelativeOutputPath));
                        }).ConfigureAwait(false);
                    }

                    return new(succeeded, failed, token.IsCancellationRequested, errors.ToArray());
                }
            }

            int workers = (int)Math.Clamp(limits.MaxMemoryCacheBytes / perWorker, 1L, Math.Max(1, limits.MaxParallelism));
            var parallel = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers };
            await Parallel.ForEachAsync(plan.Items, parallel, async (item, ct) =>
            {
                DiagnosticMessage? error;
                try
                {
                    error = await ExportFullAsync(item, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                {
                    error = DiagnosticMessage.Error(DiagnosticCode.IoError, e.Message, item.RelativeOutputPath);
                }
                if (error is null) Interlocked.Increment(ref succeeded);
                else
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref failed);
                    Report(error);
                }
                context.Progress?.Report(new("Export", succeeded + failed, plan.Items.Count, item.RelativeOutputPath));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(succeeded, failed, true, errors.ToArray());
        }
        return new(succeeded, failed, token.IsCancellationRequested, errors.ToArray());
    }
}
