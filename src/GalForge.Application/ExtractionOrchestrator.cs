using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;

namespace GalForge.Application;

public sealed record ExtractionOptions(
    bool DecodeImagesToPng = true,
    bool Overwrite = true,
    bool PreserveDirectoryStructure = true,
    bool DecodeAudioToStandard = true);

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

        var diagnostics = new List<DiagnosticMessage>();
        var reservedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int succeeded = 0;
        int failed = 0;

        for (int i = 0; i < nodes.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var node = nodes[i];
            string relPath = ComputeRelativeOutputPath(node, options);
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

            bool handled = false;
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
                            string pngPath = Path.ChangeExtension(relPath, ".png");
                            if (!TryReserve(outputRoot, pngPath, reservedDestinations, diagnostics, out _))
                            {
                                failed++;
                                handled = true;
                            }
                            else
                            {
                                var encoded = compositor.EncodePng(set.Images[0]);
                                if (encoded.IsSuccess)
                                {
                                    var wr = await extractionService.WriteBytesAtomicAsync(outputRoot, pngPath, encoded.Value, context, options.Overwrite)
                                        .ConfigureAwait(false);
                                    if (wr.IsSuccess) succeeded++;
                                    else { failed++; diagnostics.Add(wr.Error!); }
                                    handled = true;
                                }
                                else
                                {
                                    diagnostics.Add(encoded.Error!);
                                }
                            }
                        }
                        else if (set.Images.Count > 1)
                        {
                            string baseNoExt = Path.ChangeExtension(relPath, null);
                            bool allOk = true;
                            for (int idx = 0; idx < set.Images.Count; idx++)
                            {
                                string partPath = $"{baseNoExt}_{idx:D3}.png";
                                if (!TryReserve(outputRoot, partPath, reservedDestinations, diagnostics, out _))
                                {
                                    allOk = false;
                                    continue;
                                }

                                var encoded = compositor.EncodePng(set.Images[idx]);
                                if (!encoded.IsSuccess) { allOk = false; diagnostics.Add(encoded.Error!); continue; }
                                var wr = await extractionService.WriteBytesAtomicAsync(outputRoot, partPath, encoded.Value, context, options.Overwrite)
                                    .ConfigureAwait(false);
                                if (!wr.IsSuccess) { allOk = false; diagnostics.Add(wr.Error!); }
                            }

                            if (allOk) succeeded++; else failed++;
                            handled = true;
                        }
                    }
                    else
                    {
                        diagnostics.Add(decoded.Error!);
                    }
                }
            }

            if (!handled && options.DecodeAudioToStandard)
            {
                var audioMatch = registry.MatchAudio(node.Name, source, context.Limits);
                if (audioMatch is not null)
                {
                    var decoded = await audioMatch.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
                    if (decoded.IsSuccess)
                    {
                        string rawExt = decoded.Value.SuggestedExtension ?? "." + decoded.Value.ContainerFormat;
                        string normExt = rawExt.StartsWith('.') ? rawExt : "." + rawExt;
                        string audioPath = Path.ChangeExtension(relPath, normExt);
                        if (!TryReserve(outputRoot, audioPath, reservedDestinations, diagnostics, out _))
                        {
                            failed++;
                            handled = true;
                        }
                        else
                        {
                            var wr = await extractionService.WriteBytesAtomicAsync(outputRoot, audioPath, decoded.Value.Data, context, options.Overwrite)
                                .ConfigureAwait(false);
                            if (wr.IsSuccess) succeeded++;
                            else { failed++; diagnostics.Add(wr.Error!); }
                            handled = true;
                        }
                    }
                    else
                    {
                        diagnostics.Add(decoded.Error!);
                    }
                }
            }

            if (!handled)
            {
                if (!TryReserve(outputRoot, relPath, reservedDestinations, diagnostics, out _))
                {
                    failed++;
                    continue;
                }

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

    private bool TryReserve(
        string outputRoot,
        string relativePath,
        HashSet<string> reserved,
        List<DiagnosticMessage> diagnostics,
        out string fullPath)
    {
        var validated = extractionService.ValidateDestinationPath(outputRoot, relativePath);
        if (!validated.IsSuccess)
        {
            fullPath = string.Empty;
            diagnostics.Add(validated.Error!);
            return false;
        }

        fullPath = validated.Value;
        if (!reserved.Add(fullPath))
        {
            diagnostics.Add(DiagnosticMessage.Error(
                DiagnosticCode.CollisionDetected,
                $"Skipped duplicate destination within extraction batch (prevented silent overwrite): {relativePath}",
                relativePath));
            return false;
        }

        return true;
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
