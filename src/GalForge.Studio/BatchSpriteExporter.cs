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
    public static BatchExportPlan BuildPlan(SpriteCompositionDefinition definition, string filenameTemplate, ResourceLimits limits) =>
        Plan(definition, filenameTemplate, limits, includeItems: true);

    /// <summary>Count combinations and name conflicts without allocating layer lists for the editor.</summary>
    public static (int TotalCombinations, int CollisionCount, bool ExceedsLimit) Summarize(
        SpriteCompositionDefinition definition, string filenameTemplate, ResourceLimits limits)
    {
        var plan = Plan(definition, filenameTemplate, limits, includeItems: false);
        return (plan.TotalCombinations, plan.CollisionPaths.Count, plan.ExceedsLimit);
    }

    private static BatchExportPlan Plan(SpriteCompositionDefinition definition,
        string filenameTemplate, ResourceLimits limits, bool includeItems)
    {
        var groups = definition.Groups.Where(g => g.MutuallyExclusive).OrderBy(g => g.SortOrder).ToArray();
        var byGroup = definition.Layers.ToLookup(l => l.GroupId);
        var choices = groups.Select(g => byGroup[g.GroupId].ToArray()).ToArray();
        var sizes = choices.Select((layers, i) => layers.Length + (groups[i].Required ? 0 : 1)).ToArray();
        if (sizes.Contains(0)) return new(0, [], [], false);
        long count = 1;
        foreach (int size in sizes)
        {
            count *= size;
            if (count > int.MaxValue) return new(int.MaxValue, [], [], true);
        }
        if (count > limits.MaxBatchCombinations) return new((int)count, [], [], true);

        // The default template ends in a unique numeric index, even after filename sanitization.
        if (!includeItems && (count <= 1 || filenameTemplate == "{name}_{index:D4}.png"))
            return new((int)count, [], [], false);

        string[]? fixedIds = null;
        if (includeItems)
        {
            var exclusive = groups.Select(g => g.GroupId).ToHashSet();
            fixedIds = definition.Layers.Where(l => l.Visible && (l.GroupId is null || !exclusive.Contains(l.GroupId)))
                .Select(l => l.LayerId).ToArray();
        }
        var items = new List<BatchExportItem>(includeItems ? (int)count : 0);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collisions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int n = 0; n < count; n++)
        {
            var active = fixedIds is null ? null : new List<string>(fixedIds);
            int remainder = n;
            // Mixed radix enumeration avoids building intermediate Cartesian products.
            for (int i = groups.Length - 1; i >= 0; i--)
            {
                int choice = remainder % sizes[i] - (groups[i].Required ? 0 : 1);
                remainder /= sizes[i];
                var layer = choice < 0 ? null : choices[i][choice];
                if (layer != null) active?.Add(layer.LayerId);
                tokens[groups[i].GroupId] = tokens[$"group{i + 1}"] = layer?.DisplayName ?? "";
            }

            string path = SafeName(Placeholder().Replace(filenameTemplate, match =>
            {
                string key = match.Groups["key"].Value;
                if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) return definition.Name;
                if (key.Equals("index", StringComparison.OrdinalIgnoreCase))
                    return (n + 1).ToString(match.Groups["format"].Value, CultureInfo.InvariantCulture);
                return tokens.GetValueOrDefault(key, match.Value);
            }));
            if (!seen.Add(path)) collisions.Add(path);
            if (active is not null) items.Add(new(path, active));
        }
        return new((int)count, items, collisions.ToArray(), false);
    }

    /// <summary>
    /// Executes with the operation context's resource limits. The resolver may be called
    /// concurrently, and retains ownership of the images it supplies.
    /// </summary>
    public static async ValueTask<BatchExportResult> ExecuteAsync(SpriteCompositionDefinition definition,
        BatchExportPlan plan, string outputRoot,
        Func<SpriteLayerDefinition, CancellationToken, ValueTask<Result<DecodedImage>>> imageResolver,
        ISpriteCompositor compositor, IExtractionService extractionService, SpriteRenderOptions? renderOptions = null,
        bool webp = false, OperationContext? context = null)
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

        async ValueTask<DiagnosticMessage?> Export(BatchExportItem item, CancellationToken ct)
        {
            var active = item.ActiveLayerIds.ToHashSet();
            var layers = definition.Layers.Where(l => active.Contains(l.LayerId)).Select(l => l with { Visible = true }).ToArray();
            var result = await compositor.RenderAsync(definition with { Layers = layers }, imageResolver, renderOptions, ct)
                .ConfigureAwait(false);
            if (!result.IsSuccess) return result.Error;
            using var image = result.Value;
            ct.ThrowIfCancellationRequested();
            var bytes = webp ? compositor.EncodeWebP(image) : compositor.EncodePng(image);
            if (!bytes.IsSuccess) return bytes.Error;
            ct.ThrowIfCancellationRequested();
            var write = await extractionService.WriteBytesAtomicAsync(outputRoot, item.RelativeOutputPath, bytes.Value, context)
                .ConfigureAwait(false);
            return write.Error;
        }

        var parallel = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Max(1, limits.MaxParallelism) };
        try
        {
            await Parallel.ForEachAsync(plan.Items, parallel, async (item, ct) =>
            {
                DiagnosticMessage? error;
                try
                {
                    error = await Export(item, ct).ConfigureAwait(false);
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
