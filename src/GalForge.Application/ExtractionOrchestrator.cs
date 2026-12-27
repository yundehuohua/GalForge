using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;

namespace GalForge.Application;

public sealed record ExtractionOptions(
    bool DecodeImagesToPng = true,
    bool Overwrite = true,
    bool PreserveDirectoryStructure = true,
    bool DecodeAudioToStandard = true,
    bool DecodeScriptsToText = true)
{
    // Optional interactive policy for callers that default to no overwrite.
    public Func<string, CancellationToken, Task<bool>>? ConfirmBatchOverwrite { get; init; }
}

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
        context.CancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<DiagnosticMessage>();
        bool allowOverwrite = options.Overwrite;
        async ValueTask<bool> OverwriteForAsync(string relative)
        {
            var ct = context.CancellationToken;
            ct.ThrowIfCancellationRequested();
            if (allowOverwrite || options.ConfirmBatchOverwrite is null) return allowOverwrite;
            // Only ask for destinations already validated and reserved for this batch.
            // Leave overwrite off for new files so a concurrent creation is not clobbered.
            if (!File.Exists(Path.Combine(outputRoot, relative))) return false;
            if (!await options.ConfirmBatchOverwrite(relative, ct).ConfigureAwait(false))
                throw new OperationCanceledException("Output overwrite declined.", ct);
            ct.ThrowIfCancellationRequested();
            return allowOverwrite = true;
        }
        var reservedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? rawBatchPaths = null;
        string?[]? rawPaths = null;
        if (options.DecodeImagesToPng || options.DecodeAudioToStandard || options.DecodeScriptsToText)
        {
            rawPaths = new string?[nodes.Count];
            rawBatchPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < nodes.Count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = nodes[i];
                if ((i & 127) == 0)
                    context.Progress?.Report(new OperationProgress("Preparing", i, nodes.Count, item.DisplayPath));
                var rawValidated = extractionService.ValidateDestinationPath(outputRoot, ComputeRelativeOutputPath(item, options));
                if (rawValidated.IsSuccess)
                {
                    rawPaths[i] = rawValidated.Value;
                    rawBatchPaths.Add(rawValidated.Value);
                }
            }
        }

        int succeeded = 0;
        int failed = 0;

        for (int i = 0; i < nodes.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var node = nodes[i];
            string relPath = ComputeRelativeOutputPath(node, options);
            context.Progress?.Report(new OperationProgress("Extracting", i, nodes.Count, node.DisplayPath));

            if (string.Equals(node.FormatId, "archive.xp3", StringComparison.Ordinal)
                && node.Name.StartsWith("$$$", StringComparison.Ordinal))
            {
                diagnostics.Add(DiagnosticMessage.Info("Skipped XP3 protected-archive notice entry.", node.Name));
                continue;
            }

            var srcResult = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
            if (!srcResult.IsSuccess)
            {
                failed++;
                diagnostics.Add(srcResult.Error!);
                continue;
            }

            await using var source = srcResult.Value;
            using var prefix = options.DecodeImagesToPng || options.DecodeAudioToStandard || options.DecodeScriptsToText
                ? ProbeSource.Wrap(source, context.Limits) : null;
            var probeSource = prefix ?? source;
            var nodeCtx = context.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));
            // This is only a collision hint. Actual writes still revalidate the destination.
            var rawFull = rawPaths?[i];

            bool handled = false;
            if (options.DecodeImagesToPng)
            {
                var imgMatch = registry.MatchImage(node.Name, probeSource, context.Limits);
                if (imgMatch is not null)
                {
                    var decoded = await imgMatch.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
                    if (decoded.IsSuccess)
                    {
                        using var set = decoded.Value;
                        if (set.Images.Count == 1)
                        {
                            if (!TryReserveConverted(outputRoot, SingleImageCandidates(relPath), rawFull,
                                reservedDestinations, rawBatchPaths, diagnostics, out string chosenPng))
                            {
                                failed++;
                                handled = true;
                            }
                            else
                            {
                                var encoded = compositor.EncodePng(set.Images[0]);
                                if (encoded.IsSuccess)
                                {
                                    var wr = await extractionService.WriteBytesAtomicAsync(outputRoot, chosenPng, encoded.Value, context, await OverwriteForAsync(chosenPng).ConfigureAwait(false))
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
                            bool allOk = true;
                            for (int idx = 0; idx < set.Images.Count; idx++)
                            {
                                if (!TryReserveConverted(outputRoot, MultiImageCandidates(relPath, idx), rawFull,
                                    reservedDestinations, rawBatchPaths, diagnostics, out string partPath))
                                {
                                    allOk = false;
                                    continue;
                                }

                                var encoded = compositor.EncodePng(set.Images[idx]);
                                if (!encoded.IsSuccess) { allOk = false; diagnostics.Add(encoded.Error!); continue; }
                                var wr = await extractionService.WriteBytesAtomicAsync(outputRoot, partPath, encoded.Value, context, await OverwriteForAsync(partPath).ConfigureAwait(false))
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
                var audioMatch = registry.MatchAudio(node.Name, probeSource, context.Limits);
                if (audioMatch is not null)
                {
                    var decoded = await audioMatch.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
                    if (decoded.IsSuccess)
                    {
                        string rawExt = decoded.Value.SuggestedExtension ?? "." + decoded.Value.ContainerFormat;
                        string normExt = rawExt.StartsWith('.') ? rawExt : "." + rawExt;
                        if (!TryReserveConverted(outputRoot, AudioCandidates(relPath, normExt), rawFull,
                            reservedDestinations, rawBatchPaths, diagnostics, out string chosenAudio))
                        {
                            failed++;
                            handled = true;
                        }
                        else
                        {
                            var wr = await extractionService.WriteBytesAtomicAsync(outputRoot, chosenAudio, decoded.Value.Data, context, await OverwriteForAsync(chosenAudio).ConfigureAwait(false))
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

            if (!handled && options.DecodeScriptsToText)
            {
                var textMatch = registry.MatchText(node.Name, probeSource, context.Limits);
                if (textMatch is not null)
                {
                    var decoded = await textMatch.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
                    if (decoded.IsSuccess)
                    {
                        string suggested = decoded.Value.SuggestedExtension;
                        if (string.IsNullOrWhiteSpace(suggested)) suggested = ".txt";
                        if (!suggested.StartsWith('.')) suggested = "." + suggested;
                        if (!TryReserveConverted(outputRoot, TextCandidates(relPath, suggested), rawFull,
                            reservedDestinations, rawBatchPaths, diagnostics, out string chosenText))
                        {
                            failed++;
                            handled = true;
                        }
                        else
                        {
                            byte[] textBytes = System.Text.Encoding.UTF8.GetBytes(decoded.Value.Text);
                            var wr = await extractionService.WriteBytesAtomicAsync(
                                outputRoot,
                                chosenText,
                                textBytes,
                                context,
                                await OverwriteForAsync(chosenText).ConfigureAwait(false)).ConfigureAwait(false);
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
                var wr = await extractionService.WriteStreamAtomicAsync(outputRoot, relPath, stream, context, await OverwriteForAsync(relPath).ConfigureAwait(false))
                    .ConfigureAwait(false);
                if (wr.IsSuccess) succeeded++;
                else { failed++; diagnostics.Add(wr.Error!); }
            }
        }

        context.Progress?.Report(new OperationProgress("Completed", nodes.Count, nodes.Count));
        return new ExtractionSummary(succeeded, failed, diagnostics);
    }

    private bool TryReserveConverted(
        string outputRoot,
        IEnumerable<string> candidates,
        string? ownRawFullPath,
        HashSet<string> reserved,
        HashSet<string>? rawBatchPaths,
        List<DiagnosticMessage> diagnostics,
        out string chosenRelativePath)
    {
        chosenRelativePath = string.Empty;
        string first = string.Empty;
        DiagnosticMessage? invalid = null;
        bool skippedCollision = false;
        foreach (string candidate in candidates)
        {
            if (first.Length == 0) first = candidate;
            var validated = extractionService.ValidateDestinationPath(outputRoot, candidate);
            if (!validated.IsSuccess)
            {
                invalid ??= validated.Error!;
                continue;
            }
            if (reserved.Contains(validated.Value))
            {
                skippedCollision = true;
                continue;
            }
            if (rawBatchPaths is not null && rawBatchPaths.Contains(validated.Value) &&
                !string.Equals(validated.Value, ownRawFullPath, StringComparison.OrdinalIgnoreCase))
            {
                skippedCollision = true;
                continue;
            }
            reserved.Add(validated.Value);
            chosenRelativePath = candidate;
            if (skippedCollision)
            {
                diagnostics.Add(DiagnosticMessage.Warn(
                    DiagnosticCode.CollisionDetected,
                    $"Destination {first} is already used in this batch; converted output saved as {candidate}.",
                    candidate));
            }
            return true;
        }
        if (invalid is not null)
            diagnostics.Add(invalid);
        else
            diagnostics.Add(DiagnosticMessage.Error(
                DiagnosticCode.CollisionDetected,
                $"Skipped duplicate destination within extraction batch (prevented silent overwrite): {first}",
                first));
        return false;
    }

    private static IEnumerable<string> SingleImageCandidates(string relPath)
    {
        yield return Path.ChangeExtension(relPath, ".png");
        yield return relPath + ".png";
        for (int suffix = 2; suffix <= 999; suffix++) yield return $"{relPath}_{suffix}.png";
    }

    private static IEnumerable<string> MultiImageCandidates(string relPath, int index)
    {
        string baseNoExt = Path.ChangeExtension(relPath, null);
        yield return $"{baseNoExt}_{index:D3}.png";
        yield return $"{relPath}_{index:D3}.png";
        for (int suffix = 2; suffix <= 999; suffix++) yield return $"{relPath}_{index:D3}_{suffix}.png";
    }

    private static IEnumerable<string> AudioCandidates(string relPath, string extension)
    {
        yield return Path.ChangeExtension(relPath, extension);
        yield return relPath + extension;
        for (int suffix = 2; suffix <= 999; suffix++) yield return $"{relPath}_{suffix}{extension}";
    }

    private static IEnumerable<string> TextCandidates(string relPath, string extension)
    {
        yield return relPath + extension;
        yield return relPath + ".decoded" + extension;
        for (int suffix = 2; suffix <= 999; suffix++) yield return $"{relPath}.decoded{suffix}{extension}";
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
        string raw = options.PreserveDirectoryStructure
            ? node.DisplayPath.Replace('\\', '/').TrimStart('/')
            : node.Name;
        return SanitizeOutputRelativePath(raw);
    }

    private static string SanitizeOutputRelativePath(string relativePath)
    {
        string[] segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>(segments.Length);
        foreach (string segment in segments)
        {
            if (segment == ".") continue;
            var chars = new char[segment.Length];
            for (int i = 0; i < segment.Length; i++)
            {
                char ch = segment[i];
                chars[i] = ch switch
                {
                    '<' => '＜',
                    '>' => '＞',
                    ':' => '：',
                    '"' => '＂',
                    '|' => '｜',
                    '?' => '？',
                    '*' => '＊',
                    < ' ' => '_',
                    _ => ch
                };
            }

            string cleaned = new string(chars).TrimEnd('.', ' ');
            if (cleaned.Length == 0 || cleaned is "." or "..")
                cleaned = "_";
            string stem = cleaned.Split('.', 2)[0];
            if (ReservedDeviceNames.Contains(stem))
                cleaned = "_" + cleaned;
            safe.Add(cleaned);
        }
        return safe.Count == 0 ? "_" : string.Join('/', safe);
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };
}
