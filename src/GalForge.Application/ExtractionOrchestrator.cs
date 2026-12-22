using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;

namespace GalForge.Application;

public sealed record ExtractionOptions(
    bool DecodeImagesToPng = true,
    bool Overwrite = true,
    bool PreserveDirectoryStructure = true);

public sealed record ExtractionSummary(
    int Succeeded,
    int Failed,
    IReadOnlyList<DiagnosticMessage> Diagnostics);

public sealed class ExtractionOrchestrator(
    FormatRegistry registry,
    IExtractionService extractionService,
    ISpriteCompositor compositor)
{
    public async ValueTask<ExtractionSummary> ExtractNodesAsync(
        IVirtualFileSystem vfs,
        IReadOnlyList<VfsNode> nodes,
        string outputRoot,
        ExtractionOptions options,
        OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        ArgumentNullException.ThrowIfNull(nodes);

        var plannedPaths = nodes.Select(n => ComputeRelativeOutputPath(n, options)).ToArray();
        var collisions = extractionService.DetectCollisions(outputRoot, plannedPaths);
        var diagnostics = new List<DiagnosticMessage>();

        if (collisions.Count > 0)
        {
            foreach (var c in collisions)
            {
                diagnostics.Add(DiagnosticMessage.Warn(
                    DiagnosticCode.CollisionDetected,
                    $"Case-insensitive output path collision detected: {c}",
                    c));
            }
        }

        int succeeded = 0;
        int failed = 0;

        for (int i = 0; i < nodes.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var node = nodes[i];
            string relPath = plannedPaths[i];
            context.Progress?.Report(new OperationProgress("Extracting", i, nodes.Count, node.DisplayPath));

            var srcResult = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
            if (!srcResult.IsSuccess)
            {
                failed++;
                diagnostics.Add(srcResult.Error!);
                continue;
            }

            await using var source = srcResult.Value;
            var nodeCtx = context.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));

            bool wroteDecoded = false;
            if (options.DecodeImagesToPng)
            {
                var imgMatch = registry.MatchImage(node.Name, source, context.Limits);
                if (imgMatch is not null)
                {
                    var decoded = await imgMatch.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
                    if (decoded.IsSuccess)
                    {
                        using var set = decoded.Value;
                        if (set.Images.Count == 1)
                        {
                            var encoded = compositor.EncodePng(set.Images[0]);
                            if (encoded.IsSuccess)
                            {
                                string pngPath = Path.ChangeExtension(relPath, ".png");
                                var wr = await extractionService.WriteBytesAtomicAsync(outputRoot, pngPath, encoded.Value, context, options.Overwrite)
                                    .ConfigureAwait(false);
                                if (wr.IsSuccess) { succeeded++; wroteDecoded = true; }
                                else { failed++; diagnostics.Add(wr.Error!); wroteDecoded = true; }
                            }
                            else
                            {
                                diagnostics.Add(encoded.Error!);
                            }
                        }
                        else if (set.Images.Count > 1)
                        {
                            string baseNoExt = Path.ChangeExtension(relPath, null);
                            bool allOk = true;
                            for (int idx = 0; idx < set.Images.Count; idx++)
                            {
                                var encoded = compositor.EncodePng(set.Images[idx]);
                                if (!encoded.IsSuccess) { allOk = false; diagnostics.Add(encoded.Error!); continue; }
                                string partPath = $"{baseNoExt}_{idx:D3}.png";
                                var wr = await extractionService.WriteBytesAtomicAsync(outputRoot, partPath, encoded.Value, context, options.Overwrite)
                                    .ConfigureAwait(false);
                                if (!wr.IsSuccess) { allOk = false; diagnostics.Add(wr.Error!); }
                            }

                            if (allOk) succeeded++; else failed++;
                            wroteDecoded = true;
                        }
                    }
                    else
                    {
                        diagnostics.Add(decoded.Error!);
                    }
                }
            }

            if (!wroteDecoded)
            {
                await using var stream = source.OpenRead();
                var wr = await extractionService.WriteStreamAtomicAsync(outputRoot, relPath, stream, context, options.Overwrite)
                    .ConfigureAwait(false);
                if (wr.IsSuccess) succeeded++;
                else { failed++; diagnostics.Add(wr.Error!); }
            }
        }

        context.Progress?.Report(new OperationProgress("Completed", nodes.Count, nodes.Count));
        return new ExtractionSummary(succeeded, failed, diagnostics);
    }

    private static string ComputeRelativeOutputPath(VfsNode node, ExtractionOptions options)
    {
        if (!options.PreserveDirectoryStructure)
        {
            return node.Name;
        }

        return node.DisplayPath.Replace('\\', '/').TrimStart('/');
    }
}
