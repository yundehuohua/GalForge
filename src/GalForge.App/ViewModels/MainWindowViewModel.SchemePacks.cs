using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.Core.Catalog;
using GalForge.Core.Vfs;
using GalForge.Engines.Classic;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public ObservableCollection<SchemePackSummary> InstalledSchemePacks { get; } = [];
    public bool HasInstalledSchemePacks => InstalledSchemePacks.Count > 0;
    [ObservableProperty] private string _schemePackStatusText = string.Empty;

    private ISchemePackCatalog? PackCatalog => _catalog as ISchemePackCatalog;

    private static void SyncExternalSchemeOverlay(IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> engineSchemes)
    {
        if (engineSchemes.Count == 0)
            ExternalSchemeOverlay.Clear();
        else
            ExternalSchemeOverlay.ApplyPacks(engineSchemes);
    }

    private static void EnsurePackOverlaySubscription(ISchemePackCatalog packCatalog)
    {
        packCatalog.EngineSchemesChanged -= SyncExternalSchemeOverlay;
        packCatalog.EngineSchemesChanged += SyncExternalSchemeOverlay;
    }

    public void RefreshSchemePacks()
    {
        InstalledSchemePacks.Clear();
        if (PackCatalog is not { } packCatalog)
        {
            OnPropertyChanged(nameof(HasInstalledSchemePacks));
            SchemePackStatusText = "当前方案目录不支持外部社区方案包。";
            return;
        }

        EnsurePackOverlaySubscription(packCatalog);
        IReadOnlyList<SchemePackSummary> packs = packCatalog.GetInstalledPacks();
        foreach (SchemePackSummary pack in packs)
        {
            InstalledSchemePacks.Add(pack);
        }
        OnPropertyChanged(nameof(HasInstalledSchemePacks));
        SyncExternalSchemeOverlay(packCatalog.GetInstalledEngineSchemes());

        SchemePackStatusText = packs.Count == 0
            ? "尚未安装外部社区方案包。"
            : $"已安装 {packs.Count} 个外部社区方案包（目录条目 {packs.Sum(static p => p.CatalogSchemeCount)}，密钥覆盖 {packs.Sum(static p => p.OverrideCount)}，引擎方案 {packs.Sum(static p => p.EngineSchemeCount)}）。";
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

        EnsurePackOverlaySubscription(packCatalog);
        var res = await Task.Run(() => packCatalog.ImportPack(filePath, overwrite));
        if (IsClosing) return;
        if (!res.IsSuccess)
        {
            AddDiagnostic(res.Error!);
            SchemePackStatusText = $"导入社区方案包失败：{res.Error!.Message}";
            StatusText = SchemePackStatusText;
            return;
        }

        RefreshSchemePacks();
        RefreshCatalogCollections();
        if (_vfs is not null)
        {
            VfsNodeId? retryNode = _pendingKeyRetry ?? ActiveProtectionHint?.NodeId;
            if (retryNode is { } invalidatedNode)
            {
                await _vfs.InvalidateArchiveAsync(invalidatedNode);
            }
        }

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

            EnsurePackOverlaySubscription(packCatalog);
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
            SchemePackStatusText = res.Value
                ? $"已移除社区方案包「{pack.Name}」（{pack.PackId}）。"
                : $"未找到社区方案包「{pack.PackId}」。";
            StatusText = SchemePackStatusText;
        }, "移除社区方案包");
}
