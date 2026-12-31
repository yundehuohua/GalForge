using GalForge.App.Services;
using GalForge.Application;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Builds a sanitized Markdown report for public issue reports. Reads at most 64 header
    /// bytes of the selected file (via the open VFS, or directly for a local file) and never
    /// throws when nothing is selected or the file cannot be read.
    /// </summary>
    public async Task<string> BuildSanitizedDiagnosticReportAsync(CancellationToken cancellationToken = default)
    {
        // Capture all UI-owned state synchronously before the first await.
        var node = SelectedFileNode;
        var vfs = _vfs;
        string? hostRoot = _lastOpenedRoot;
        string version = AppVersion.GetCurrent().ToString();
        string? fileName = node is not null ? SanitizedDiagnosticReportBuilder.BareFileName(node.Name) : null;
        long? fileLength = node?.Size;
        string inspectionSummary = SanitizedDiagnosticReportBuilder.RedactPaths(InspectionSummary);
        var detectedEngines = DetectedEngines.Take(SanitizedDiagnosticReportBuilder.MaxProbeCandidates).ToArray();
        var diagnostics = Diagnostics.Take(SanitizedDiagnosticReportBuilder.MaxDiagnosticMessages).ToArray();
        byte[] header = [];
        IReadOnlyList<SanitizedDiagnosticReportBuilder.Candidate> candidates = [];

        if (node is not null && node.Kind != VfsNodeKind.Directory && fileName is { Length: > 0 })
        {
            try
            {
                (header, long? actualLength, var probed) =
                    await ReadDiagnosticHeaderAsync(vfs, node, hostRoot, cancellationToken).ConfigureAwait(false);
                fileLength ??= actualLength;
                candidates = probed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Keep whatever metadata was collected; the report must still be produced.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Unreadable or vanished files must not break report generation.
            }
        }

        return SanitizedDiagnosticReportBuilder.Build(new()
        {
            Version = version,
            FileName = fileName,
            FileLength = fileLength,
            Header = header,
            Candidates = candidates,
            InspectionSummary = inspectionSummary,
            DetectedEngines = detectedEngines,
            Diagnostics = diagnostics
        });
    }

    /// <summary>Report without any file header read; safe to call when no VFS access is desired.</summary>
    public string BuildSanitizedDiagnosticReport()
    {
        var node = SelectedFileNode;
        return SanitizedDiagnosticReportBuilder.Build(new()
        {
            Version = AppVersion.GetCurrent().ToString(),
            FileName = node is not null ? SanitizedDiagnosticReportBuilder.BareFileName(node.Name) : null,
            FileLength = node?.Size,
            InspectionSummary = SanitizedDiagnosticReportBuilder.RedactPaths(InspectionSummary),
            DetectedEngines = DetectedEngines.Take(SanitizedDiagnosticReportBuilder.MaxProbeCandidates).ToArray(),
            Diagnostics = Diagnostics.Take(SanitizedDiagnosticReportBuilder.MaxDiagnosticMessages).ToArray()
        });
    }

    private async Task<(byte[] Header, long? Length, IReadOnlyList<SanitizedDiagnosticReportBuilder.Candidate> Candidates)>
        ReadDiagnosticHeaderAsync(VirtualFileSystem? vfs, VfsNode node, string? hostRoot, CancellationToken cancellationToken)
    {
        const int cap = SanitizedDiagnosticReportBuilder.MaxHeaderBytes;
        if (vfs is not null)
        {
            var context = BuildContext(hostRoot, cancellationToken);
            var opened = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
            if (opened.IsSuccess)
            {
                await using var source = opened.Value;
                var buffer = new byte[(int)Math.Min(cap, Math.Max(0, source.Length))];
                int read = buffer.Length == 0 ? 0
                    : await source.ReadAtAsync(0, buffer, cancellationToken).ConfigureAwait(false);
                var header = buffer.AsMemory(0, read);
                var candidates = SanitizedDiagnosticReportBuilder.ProbeCandidates(
                    _registry, node.Name, header, source.Length, context.Limits);
                return (buffer[..read], source.Length, candidates);
            }
        }

        // No open VFS (or the node vanished): fall back to a bounded direct read for local files.
        string? hostPath = node.Kind == VfsNodeKind.File ? hostRoot : null;
        if (hostPath is { Length: > 0 } && File.Exists(hostPath))
        {
            using var stream = new FileStream(hostPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[cap];
            int read = await stream.ReadAsync(buffer.AsMemory(0, cap), cancellationToken).ConfigureAwait(false);
            var header = buffer.AsMemory(0, read);
            var candidates = SanitizedDiagnosticReportBuilder.ProbeCandidates(
                _registry, node.Name, header, stream.Length);
            return (buffer[..read], stream.Length, candidates);
        }

        return ([], null, []);
    }
}
