using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.Security;

namespace GalForge.Application;

// Reservations and the user's overwrite decision belong to a single sequential batch.
// Preflight protects raw names from conversions. The writer still validates every write.
internal sealed class ExtractionOutput(
    IExtractionService service,
    string outputRoot,
    ExtractionOptions options,
    OperationContext context)
{
    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rawBatchPaths = new(StringComparer.OrdinalIgnoreCase);
    private string?[]? _rawPaths;
    private bool _allowOverwrite = options.Overwrite;

    public List<DiagnosticMessage> Diagnostics { get; } = [];

    public void Prepare(IReadOnlyList<VfsNode> nodes)
    {
        _rawPaths = new string?[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var node = nodes[i];
            if ((i & 127) == 0)
                context.Progress?.Report(new OperationProgress("Preparing", i, nodes.Count, node.DisplayPath));

            var validated = service.ValidateDestinationPath(outputRoot, RelativePath(node));
            if (!validated.IsSuccess) continue;
            _rawPaths[i] = validated.Value;
            _rawBatchPaths.Add(validated.Value);
        }
    }

    public async ValueTask<bool> WriteOriginalAsync(string relative, IBinarySource source)
    {
        var validated = service.ValidateDestinationPath(outputRoot, relative);
        if (!validated.IsSuccess)
        {
            Diagnostics.Add(validated.Error!);
            return false;
        }
        if (!_reserved.Add(validated.Value))
        {
            ReportDuplicate(relative);
            return false;
        }

        await using var stream = source.OpenRead();
        bool overwrite = await OverwriteForAsync(relative).ConfigureAwait(false);
        var result = await service.WriteStreamAtomicAsync(outputRoot, relative, stream, context, overwrite)
            .ConfigureAwait(false);
        return RecordWrite(result);
    }

    public async ValueTask<bool> WriteConvertedAsync(string relative, ReadOnlyMemory<byte> bytes)
    {
        bool overwrite = await OverwriteForAsync(relative).ConfigureAwait(false);
        var result = await service.WriteBytesAtomicAsync(outputRoot, relative, bytes, context, overwrite)
            .ConfigureAwait(false);
        return RecordWrite(result);
    }

    private bool RecordWrite(Result<string> result)
    {
        if (!result.IsSuccess) Diagnostics.Add(result.Error!);
        return result.IsSuccess;
    }

    private async ValueTask<bool> OverwriteForAsync(string relative)
    {
        var ct = context.CancellationToken;
        ct.ThrowIfCancellationRequested();
        if (_allowOverwrite || options.ConfirmBatchOverwrite is null) return _allowOverwrite;

        // Don't enable overwrite on a new path in case another process creates it before the write.
        if (!File.Exists(Path.Combine(outputRoot, relative))) return false;
        if (!await options.ConfirmBatchOverwrite(relative, ct).ConfigureAwait(false))
            throw new OperationCanceledException("Output overwrite declined.", ct);

        ct.ThrowIfCancellationRequested();
        _allowOverwrite = true;
        return true;
    }

    public bool TryReserveConverted(int index, IEnumerable<string> candidates, out string chosenRelativePath)
    {
        string? ownRawFullPath = _rawPaths?[index];
        chosenRelativePath = string.Empty;
        string first = string.Empty;
        DiagnosticMessage? invalid = null;
        bool skippedCollision = false;
        foreach (string candidate in candidates)
        {
            if (first.Length == 0) first = candidate;
            var validated = service.ValidateDestinationPath(outputRoot, candidate);
            if (!validated.IsSuccess)
            {
                invalid ??= validated.Error!;
                continue;
            }
            bool belongsToAnotherSource = _rawBatchPaths.Contains(validated.Value) &&
                !string.Equals(validated.Value, ownRawFullPath, StringComparison.OrdinalIgnoreCase);
            if (belongsToAnotherSource || !_reserved.Add(validated.Value))
            {
                skippedCollision = true;
                continue;
            }
            chosenRelativePath = candidate;
            if (skippedCollision)
            {
                Diagnostics.Add(DiagnosticMessage.Warn(
                    DiagnosticCode.CollisionDetected,
                    $"Destination {first} is already used in this batch; converted output saved as {candidate}.",
                    candidate));
            }
            return true;
        }
        if (invalid is not null) Diagnostics.Add(invalid);
        else ReportDuplicate(first);
        return false;
    }

    private void ReportDuplicate(string relative) =>
        Diagnostics.Add(DiagnosticMessage.Error(
            DiagnosticCode.CollisionDetected,
            $"Skipped duplicate destination within extraction batch (prevented silent overwrite): {relative}",
            relative));

    public string RelativePath(VfsNode node) =>
        SanitizeOutputRelativePath(options.PreserveDirectoryStructure ? node.DisplayPath : node.Name);

    private static string SanitizeOutputRelativePath(string relativePath)
    {
        string[] segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        int count = 0;
        foreach (string segment in segments)
        {
            if (segment != ".") segments[count++] = SanitizeSegment(segment);
        }
        return count == 0 ? "_" : string.Join('/', segments, 0, count);
    }

    private static string SanitizeSegment(string segment)
    {
        string cleaned = segment.TrimEnd('.', ' ');
        if (cleaned.Length == 0) return "_";

        // Most archive names are already valid. Only copy segments that need substitutions.
        char[]? buffer = null;
        for (int i = 0; i < cleaned.Length; i++)
        {
            char replacement = cleaned[i] switch
            {
                '<' => '＜',
                '>' => '＞',
                ':' => '：',
                '"' => '＂',
                '|' => '｜',
                '?' => '？',
                '*' => '＊',
                < ' ' => '_',
                _ => cleaned[i]
            };
            if (replacement == cleaned[i]) continue;
            buffer ??= cleaned.ToCharArray();
            buffer[i] = replacement;
        }

        if (buffer is not null) cleaned = new string(buffer);
        return SafePathValidator.IsReservedDeviceName(cleaned) ? "_" + cleaned : cleaned;
    }
}
