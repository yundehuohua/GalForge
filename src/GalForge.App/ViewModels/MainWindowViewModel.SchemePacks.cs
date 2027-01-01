using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public ObservableCollection<SchemePackSummary> InstalledSchemePacks { get; } = [];
    public bool HasInstalledSchemePacks => InstalledSchemePacks.Count > 0;
    public ObservableCollection<SkippedSchemePack> SkippedSchemePacks { get; } = [];
    public bool HasSkippedSchemePacks => SkippedSchemePacks.Count > 0;
    [ObservableProperty] private string _schemePackStatusText = string.Empty;

    private ISchemePackCatalog? PackCatalog => _catalog as ISchemePackCatalog;

    public void RefreshSchemePacks()
    {
        InstalledSchemePacks.Clear();
        SkippedSchemePacks.Clear();
        if (PackCatalog is not { } packCatalog)
        {
            OnPropertyChanged(nameof(HasInstalledSchemePacks));
            OnPropertyChanged(nameof(HasSkippedSchemePacks));
            SchemePackStatusText = "当前方案目录不支持外部社区方案包。";
            return;
        }

        IReadOnlyList<SchemePackSummary> packs = packCatalog.GetInstalledPacks();
        foreach (SchemePackSummary pack in packs)
        {
            InstalledSchemePacks.Add(pack);
        }
        IReadOnlyList<SkippedSchemePack> skipped = packCatalog.GetSkippedPacks();
        foreach (SkippedSchemePack bad in skipped)
        {
            SkippedSchemePacks.Add(bad);
        }
        OnPropertyChanged(nameof(HasInstalledSchemePacks));
        OnPropertyChanged(nameof(HasSkippedSchemePacks));

        string skippedSuffix = skipped.Count == 0 ? string.Empty : $"；已跳过 {skipped.Count} 个无效方案包";
        SchemePackStatusText = packs.Count == 0
            ? $"尚未安装外部社区方案包{skippedSuffix}。"
            : $"已安装 {packs.Count} 个外部社区方案包（目录条目 {packs.Sum(static p => p.CatalogSchemeCount)}，密钥覆盖 {packs.Sum(static p => p.OverrideCount)}，引擎方案 {packs.Sum(static p => p.EngineSchemeCount)}）{skippedSuffix}。";
    }

    public async Task ImportSchemePackAsync(string filePath, bool overwrite = false)
    {
        if (IsClosing) return;
        if (PackCatalog is not { } packCatalog)
        {
            SchemePackStatusText = "当前方案目录不支持导入外部社区方案包。";
            StatusText = SchemePackStatusText;
            return;
        }

        SchemePackCollision? collision = null;
        var res = await Task.Run(() => packCatalog.ImportPack(filePath, overwrite, out collision));
        if (IsClosing) return;
        if (!overwrite && res.Error?.Code == DiagnosticCode.CollisionDetected && collision is not null && InteractionService is not null)
        {
            string prompt = $"已安装「{collision.Installed.Name}」（{collision.Installed.PackId} v{collision.Installed.Version}）。" +
                            $"确定使用「{collision.Incoming.Name}」v{collision.Incoming.Version} 覆盖吗？";
            if (!await ConfirmAsync("更新社区方案包", prompt, "覆盖") || IsClosing) return;
            res = await Task.Run(() => packCatalog.ImportPack(filePath, overwrite: true));
            if (IsClosing) return;
        }
        if (!res.IsSuccess)
        {
            AddDiagnostic(res.Error!);
            SchemePackStatusText = $"导入社区方案包失败：{res.Error!.Message}";
            StatusText = SchemePackStatusText;
            return;
        }

        RefreshSchemePacks();
        RefreshCatalogCollections();
        await InvalidatePackArchivesAsync();

        SchemePackSummary summary = res.Value.Summary;
        string action = res.Value.ReplacedExisting ? "已更新" : "已导入";
        SchemePackStatusText = $"{action}社区方案包「{summary.Name}」（{summary.PackId} v{summary.Version}）。";
        StatusText = SchemePackStatusText;
    }

    [RelayCommand]
    private Task RemoveSchemePackAsync(SchemePackSummary? pack) =>
        pack is null ? Task.CompletedTask : RunGuardedCommandAsync(async () =>
        {
            if (PackCatalog is not { } packCatalog)
            {
                SchemePackStatusText = "当前方案目录不支持移除外部社区方案包。";
                StatusText = SchemePackStatusText;
                return;
            }

            if (!await ConfirmAsync("移除社区方案包", $"确定移除社区方案包「{pack.Name}」（{pack.PackId} v{pack.Version}）吗？", "移除"))
            {
                return;
            }

            var res = await Task.Run(() => packCatalog.RemovePack(pack.PackId));
            if (IsClosing) return;
            if (!res.IsSuccess)
            {
                AddDiagnostic(res.Error!);
                SchemePackStatusText = $"移除社区方案包失败：{res.Error!.Message}";
                StatusText = SchemePackStatusText;
                return;
            }

            RefreshSchemePacks();
            RefreshCatalogCollections();
            if (res.Value) await InvalidatePackArchivesAsync();
            SchemePackStatusText = res.Value
                ? $"已移除社区方案包「{pack.Name}」（{pack.PackId}）。"
                : $"未找到社区方案包「{pack.PackId}」。";
            StatusText = SchemePackStatusText;
        }, "移除社区方案包");

    private async Task InvalidatePackArchivesAsync()
    {
        var vfs = _vfs;
        if (vfs is null) return;
        var ids = new HashSet<VfsNodeId>();
        if (_pendingKeyRetry is { } retry) ids.Add(retry);
        if (ActiveProtectionHint?.NodeId is { } hinted) ids.Add(hinted);
        var current = _committedTreeNode;
        VfsTreeNodeViewModel? refresh = null;
        var pending = new Stack<VfsTreeNodeViewModel>(TreeRoots);
        while (pending.TryPop(out var node))
        {
            if (node.IsArchive && node.IsLoaded)
            {
                // Invalidating an outer archive also closes its nested sessions.
                ids.Add(node.Node.Id);
                for (var ancestor = current; ancestor is not null; ancestor = ancestor.Parent)
                    if (ancestor == node) refresh = node;
                PruneHistoryDescendantsOf(node);
                node.IsExpanded = false;
                node.ResetForRetry();
            }
            else if (node.IsDirectory)
            {
                foreach (var child in node.Children) pending.Push(child);
            }
        }

        foreach (var id in ids)
        {
            if (IsClosing || _vfs != vfs) return;
            await vfs.InvalidateArchiveAsync(id);
        }

        if (refresh is null || IsClosing || _vfs != vfs || current != _committedTreeNode) return;
        if (!await RequestNavigation(refresh, NavigationHistoryMode.None) && _vfs == vfs && current == _committedTreeNode)
            ResetVisibleEntriesState("方案包已变更，请重新打开封包。");
    }
}
