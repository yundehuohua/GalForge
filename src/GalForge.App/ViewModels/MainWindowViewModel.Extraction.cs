using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private enum ExtractionScope { Selection, CurrentList }

    public Task ExtractSelectedAsync(string outputDir) =>
        ExtractAsync(outputDir, ExtractionScope.Selection);

    public Task ExtractCurrentListAsync(string outputDir) =>
        ExtractAsync(outputDir, ExtractionScope.CurrentList);

    private async Task ExtractAsync(string outputDir, ExtractionScope scope)
    {
        if (!CanOpenRoot || _vfs is not { } vfs) return;

        // Only explicit selections expand containers. The current list can include
        // companion manifests as ordinary files.
        var nodes = scope == ExtractionScope.Selection
            ? GetEffectiveSelectedNodes().ToArray()
            : VisibleEntries.Where(UiFormat.IsListExportable).ToArray();
        if (nodes.Length == 0) return;

        var path = _lastOpenedRoot;
        bool decode = DecodeImagesOnExtract;
        bool includeArchives = ExtractIncludeArchives;
        bool collecting = scope == ExtractionScope.Selection && nodes.Any(UiFormat.IsContainer);
        long opSeq = BeginBusyOperation(collecting, out var cts);
        var progress = ExtractionProgress(opSeq);
        try
        {
            var ctx = await Task.Run(() => BuildContext(path, cts.Token, progress), cts.Token);
            IReadOnlyList<VfsNode> files = scope == ExtractionScope.Selection
                ? await CollectSelectionAsync(vfs, nodes, includeArchives, ctx)
                : nodes;

            cts.Token.ThrowIfCancellationRequested();
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            if (files.Count == 0)
            {
                StatusText = "没有可解包的文件";
                return;
            }
            IsProgressIndeterminate = false;
            var summary = await ExtractOnWorkerAsync(vfs, files, outputDir, ctx, decode);
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            AddDiagnostics(summary.Diagnostics);
            StatusText = $"解包完成: 成功 {summary.Succeeded:N0}, 失败 {summary.Failed:N0}";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "解包已取消";
        }
        finally
        {
            progress.Complete();
            EndBusyOperation(opSeq, cts);
        }
    }

    private async Task<IReadOnlyList<VfsNode>> CollectSelectionAsync(
        IVirtualFileSystem vfs, VfsNode[] selected, bool includeArchives, OperationContext ctx)
    {
        var files = new List<VfsNode>();
        var seenIds = new HashSet<VfsNodeId>();
        var models = new ModelSelection();

        foreach (var node in selected)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            if (!UiFormat.IsContainer(node))
            {
                if (!UiFormat.IsUnavailable(node) && seenIds.Add(node.Id))
                {
                    files.Add(node);
                }
                continue;
            }

            StatusText = $"正在收集「{node.Name}」中的文件…";
            var collected = await CollectExtractableAsync(vfs, node, includeArchives, ctx);
            foreach (var child in collected)
            {
                if (seenIds.Add(child.Id) && (selected.Length == 1 || models.Include(node, child)))
                    files.Add(child);
            }
        }
        return files;
    }

    private async Task<List<VfsNode>> CollectExtractableAsync(
        IVirtualFileSystem vfs,
        VfsNode root,
        bool includeArchives,
        OperationContext ctx)
    {
        var result = new List<VfsNode>();
        var collectedDiagnostics = new List<DiagnosticMessage>();
        var queue = new Queue<(VfsNode Node, int DirDepth, int ArchiveDepth)>();
        queue.Enqueue((root, 0, root.Kind == VfsNodeKind.Directory ? 0 : 1));
        int cap = ctx.Limits.MaxEntryCount;
        int skippedProtected = 0;
        int skippedUnavailable = 0;

        while (queue.Count > 0)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var (node, directoryDepth, archiveDepth) = queue.Dequeue();
            var listing = await WaitForReadAsync(vfs.ListChildrenAsync(node.Id, ctx).AsTask(), ctx.CancellationToken);
            ctx.CancellationToken.ThrowIfCancellationRequested();
            if (!listing.IsSuccess)
            {
                collectedDiagnostics.Add(listing.Error!);
                if (UiFormat.IsKeyError(listing.Error!)) skippedProtected++;
                continue;
            }
            foreach (var child in listing.Value)
            {
                if (child.Kind == VfsNodeKind.Directory)
                {
                    if (directoryDepth < MaxCollectDirectoryDepth)
                        queue.Enqueue((child, directoryDepth + 1, archiveDepth));
                    continue;
                }
                if (UiFormat.IsContainer(child) && !child.IsCompanionGroup &&
                    includeArchives && archiveDepth < ctx.Limits.MaxNestingDepth)
                {
                    queue.Enqueue((child, directoryDepth, archiveDepth + 1));
                    continue;
                }
                if (UiFormat.IsUnavailable(child))
                {
                    skippedUnavailable++;
                    continue;
                }
                result.Add(child);
                if (result.Count >= cap)
                {
                    collectedDiagnostics.Add(DiagnosticMessage.Warn(
                        DiagnosticCode.ResourceLimitExceeded,
                        $"已达到单次解包上限 {cap:N0} 个文件，其余未包含",
                        root.DisplayPath));
                    AddDiagnostics(collectedDiagnostics);
                    return result;
                }
            }
        }
        if (skippedProtected > 0)
        {
            collectedDiagnostics.Add(DiagnosticMessage.Warn(
                DiagnosticCode.KeyRequired,
                $"已跳过 {skippedProtected} 个需要密钥的封包（详见上方诊断）",
                root.DisplayPath));
        }
        if (skippedUnavailable > 0)
        {
            collectedDiagnostics.Add(DiagnosticMessage.Warn(
                DiagnosticCode.MalformedData,
                $"已跳过 {skippedUnavailable} 个不可提取的条目（详见上方诊断）",
                root.DisplayPath));
        }
        AddDiagnostics(collectedDiagnostics);
        return result;
    }

    // A manifest and a model can both refer to the same source files via different virtual node IDs.
    internal sealed class ModelSelection
    {
        private readonly Dictionary<VfsNodeId, HashSet<string>> _paths = new();

        public bool Include(VfsNode group, VfsNode member)
        {
            if (!group.IsCompanionGroup || group.ParentId is not { } parent) return true;
            if (!_paths.TryGetValue(parent, out var seen))
                _paths[parent] = seen = new(StringComparer.OrdinalIgnoreCase);
            string path = group.DisplayPath.Replace('\\', '/');
            return seen.Add(path[..(path.LastIndexOf('/') + 1)] + member.DisplayPath.Replace('\\', '/'));
        }
    }

    private ThrottledProgress ExtractionProgress(long opSeq) => new(p =>
    {
        if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
        IsProgressIndeterminate = p.Stage == "Preparing" || p.Total is null;
        if (!IsProgressIndeterminate) ProgressValue = (p.Fraction ?? 0) * 100;
        StatusText = p.Stage switch
        {
            "Preparing" => $"正在检查输出路径 {p.Completed:N0}/{p.Total:N0} · {p.CurrentItem}",
            "browse.index" => $"正在读取封包索引 · {p.CurrentItem}",
            "browse.entries" or "browse.directory" => $"正在收集文件 · {p.Completed:N0} 项 · {p.CurrentItem}",
            _ => $"解包中 {p.Completed:N0}/{p.Total:N0} · {p.CurrentItem}"
        };
    });

    private Task<ExtractionSummary> ExtractOnWorkerAsync(IVirtualFileSystem vfs, IReadOnlyList<VfsNode> files,
        string outputDir, OperationContext context, bool decode)
    {
        var options = new ExtractionOptions(DecodeImagesToPng: decode, Overwrite: false,
            DecodeAudioToStandard: decode, DecodeScriptsToText: decode)
        {
            ConfirmBatchOverwrite = (path, ct) => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                InteractionService?.ConfirmAsync("存在同名文件",
                    $"「{path}」已存在。继续将覆盖本批次所有同名文件。取消会停止导出，已写出的文件会保留。",
                    "覆盖同名文件", ct) ?? Task.FromResult(false))
        };
        return Task.Run(() => _extractor.ExtractNodesAsync(vfs, files, outputDir, options, context).AsTask(),
            context.CancellationToken);
    }
}
