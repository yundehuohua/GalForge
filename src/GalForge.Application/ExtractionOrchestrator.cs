using GalForge.Core.Catalog;
using GalForge.Core.Media;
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
    internal bool HasConversions => DecodeImagesToPng || DecodeAudioToStandard || DecodeScriptsToText;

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

        var output = new ExtractionOutput(extractionService, outputRoot, options, context);
        if (options.HasConversions) output.Prepare(nodes);

        int succeeded = 0;
        int failed = 0;

        for (int i = 0; i < nodes.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var node = nodes[i];
            context.Progress?.Report(new OperationProgress("Extracting", i, nodes.Count, node.DisplayPath));

            if (string.Equals(node.FormatId, "archive.xp3", StringComparison.Ordinal)
                && node.Name.StartsWith("$$$", StringComparison.Ordinal))
            {
                output.Diagnostics.Add(DiagnosticMessage.Info("Skipped XP3 protected-archive notice entry.", node.Name));
                continue;
            }

            if (await ExtractFileIsolatedAsync(vfs, node, i, options, output, context).ConfigureAwait(false))
                succeeded++;
            else
                failed++;
        }

        context.Progress?.Report(new OperationProgress("Completed", nodes.Count, nodes.Count));
        return new ExtractionSummary(succeeded, failed, output.Diagnostics);
    }

    // Entry sources may decode lazily, so opening or copying a damaged one can throw as well.
    private async ValueTask<bool> ExtractFileIsolatedAsync(
        IVirtualFileSystem vfs, VfsNode node, int index, ExtractionOptions options,
        ExtractionOutput output, OperationContext context)
    {
        try
        {
            return await ExtractFileAsync(vfs, node, index, options, output, context).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.Diagnostics.Add(UnexpectedFailure(ex, node));
            return false;
        }
    }

    private async ValueTask<bool> ExtractFileAsync(
        IVirtualFileSystem vfs, VfsNode node, int index, ExtractionOptions options,
        ExtractionOutput output, OperationContext context)
    {
        var opened = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
        if (!opened.IsSuccess)
        {
            output.Diagnostics.Add(opened.Error!);
            return false;
        }

        await using var source = opened.Value;
        string relative = output.RelativePath(node);
        if (!options.HasConversions)
            return await output.WriteOriginalAsync(relative, source).ConfigureAwait(false);

        using var prefix = ProbeSource.Wrap(source, context.Limits);
        var probe = prefix ?? source;
        var nodeContext = context.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));

        // A failed decoder allows the next format or the original bytes. Once a destination
        // fails, stop for this source so we don't silently report a successful raw export.
        if (options.DecodeImagesToPng && registry.MatchImage(node.Name, probe, context.Limits) is { } image)
        {
            var decoded = await DecodeIsolatedAsync(node,
                () => image.Decoder.DecodeAsync(node.Name, source, nodeContext)).ConfigureAwait(false);
            if (decoded.IsSuccess)
            {
                using var set = decoded.Value;
                var outcome = await WriteImagesAsync(set.Images, relative, index, output, context.CancellationToken)
                    .ConfigureAwait(false);
                if (outcome != ImageOutcome.Fallback) return outcome == ImageOutcome.Written;
            }
            else
            {
                output.Diagnostics.Add(decoded.Error!);
            }
        }

        if (options.DecodeAudioToStandard && registry.MatchAudio(node.Name, probe, context.Limits) is { } audio)
        {
            var decoded = await DecodeIsolatedAsync(node,
                () => audio.Decoder.DecodeAsync(node.Name, source, nodeContext)).ConfigureAwait(false);
            if (!decoded.IsSuccess &&
                audio.Decoder.FormatId == "audio.cri.hca" &&
                decoded.Error is { Code: DiagnosticCode.KeyRequired } &&
                vfs is VirtualFileSystem hostVfs)
            {
                var recovered = await AutomaticOfflineArchiveKeyRecovery.TryRecoverHcaKeyAsync(
                    hostVfs.TryGetHostAnchorPath(node.Id), hostVfs.HostRootPath, source, nodeContext).ConfigureAwait(false);
                if (recovered is { } key)
                {
                    OperationContext retryContext = AutomaticOfflineArchiveKeyRecovery.WithRecoveredKey(nodeContext, key);
                    var retried = await DecodeIsolatedAsync(node,
                        () => audio.Decoder.DecodeAsync(node.Name, source, retryContext)).ConfigureAwait(false);
                    if (retried.IsSuccess)
                    {
                        decoded = retried;
                        output.Diagnostics.Add(DiagnosticMessage.Info(
                            "已自动离线恢复 CRIWARE HCA 密钥（仅当前会话有效）。", node.DisplayPath));
                    }
                }
            }
            if (decoded.IsSuccess)
            {
                string extension = decoded.Value.SuggestedExtension ?? "." + decoded.Value.ContainerFormat;
                if (!extension.StartsWith('.')) extension = "." + extension;
                if (!output.TryReserveConverted(index, ConvertedCandidates(relative, extension), out var path))
                    return false;
                return await output.WriteConvertedAsync(path, decoded.Value.Data).ConfigureAwait(false);
            }
            output.Diagnostics.Add(decoded.Error!);
        }

        if (options.DecodeScriptsToText && registry.MatchText(node.Name, probe, context.Limits) is { } text)
        {
            var decoded = await DecodeIsolatedAsync(node,
                () => text.Decoder.DecodeAsync(node.Name, source, nodeContext)).ConfigureAwait(false);
            if (decoded.IsSuccess)
            {
                string extension = decoded.Value.SuggestedExtension;
                if (string.IsNullOrWhiteSpace(extension)) extension = ".txt";
                if (!extension.StartsWith('.')) extension = "." + extension;
                if (!output.TryReserveConverted(index, TextCandidates(relative, extension), out var path))
                    return false;
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(decoded.Value.Text);
                return await output.WriteConvertedAsync(path, bytes).ConfigureAwait(false);
            }
            output.Diagnostics.Add(decoded.Error!);
        }

        return await output.WriteOriginalAsync(relative, source).ConfigureAwait(false);
    }

    private static DiagnosticMessage UnexpectedFailure(Exception ex, VfsNode node) =>
        DiagnosticMessage.Error(ex switch
        {
            OutOfMemoryException => DiagnosticCode.ResourceLimitExceeded,
            UnauthorizedAccessException or (IOException and not EndOfStreamException) => DiagnosticCode.IoError,
            _ => DiagnosticCode.MalformedData
        }, ex.Message, node.DisplayPath);

    /// <summary>Turns an unexpected decoder exception into a failure so the original bytes can still be exported.</summary>
    private static async ValueTask<Result<T>> DecodeIsolatedAsync<T>(VfsNode node, Func<ValueTask<Result<T>>> decode)
    {
        try
        {
            return await decode().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Result<T>.Fail(UnexpectedFailure(ex, node));
        }
    }

    private enum ImageOutcome { Fallback, Written, Failed }

    private async ValueTask<ImageOutcome> WriteImagesAsync(
        IReadOnlyList<DecodedImage> images, string relative, int index,
        ExtractionOutput output, CancellationToken cancellationToken)
    {
        if (images.Count == 0) return ImageOutcome.Fallback;

        bool single = images.Count == 1;
        bool allWritten = true;
        for (int frame = 0; frame < images.Count; frame++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = single ? ConvertedCandidates(relative, ".png") : MultiImageCandidates(relative, frame);
            if (!output.TryReserveConverted(index, candidates, out var path))
            {
                allWritten = false;
                continue;
            }

            var encoded = compositor.EncodePng(images[frame]);
            if (!encoded.IsSuccess)
            {
                output.Diagnostics.Add(encoded.Error!);
                // Never append a raw fallback to a partially exported sequence.
                if (single) return ImageOutcome.Fallback;
                allWritten = false;
                continue;
            }

            if (!await output.WriteConvertedAsync(path, encoded.Value).ConfigureAwait(false))
                allWritten = false;
        }

        return allWritten ? ImageOutcome.Written : ImageOutcome.Failed;
    }

    private static IEnumerable<string> MultiImageCandidates(string relPath, int index)
    {
        string baseNoExt = Path.ChangeExtension(relPath, null);
        yield return $"{baseNoExt}_{index:D3}.png";
        yield return $"{relPath}_{index:D3}.png";
        for (int suffix = 2; suffix <= 999; suffix++) yield return $"{relPath}_{index:D3}_{suffix}.png";
    }

    private static IEnumerable<string> ConvertedCandidates(string relPath, string extension)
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
}
