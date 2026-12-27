using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Application;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.Security;
using GalForge.Studio;
using SkiaSharp;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int MaxCanvasPixels = 512 * 1024 * 1024 / 4;
    private readonly StudioUndoHistory _undo = new();
    private StudioLayerViewModel? _dragLayer;
    private Task _renderLoop = Task.CompletedTask;
    private bool _renderPending;
    private int _renderDelay;
    public bool CanImportStudio => CanOpenRoot;
    public bool CanExportStudio => CanImportStudio && HasStudioLayers;
    public bool CanUndoStudio => !IsClosing && _undo.CanUndo;
    public bool CanFitStudioCanvas => CanExportStudio;
    public bool CanApplyPendingAlign => _pendingAlign is { AppliedRevision: null } p && p.Revision == _studio.Revision;
    public bool CanRevertPendingAlign => _pendingAlign is { AppliedRevision: { } rev } && rev == _studio.Revision;
    private bool CanAutoAlign => StudioLayers.Count >= 2 && SelectedStudioLayer is not null && !IsClosing;

    private void NotifyStudioCommands()
    {
        OnPropertyChanged(nameof(CanImportStudio));
        OnPropertyChanged(nameof(CanExportStudio));
        OnPropertyChanged(nameof(CanFitStudioCanvas));
        OnPropertyChanged(nameof(CanUndoStudio));
        ClearStudioCommand.NotifyCanExecuteChanged();
        FitStudioCanvasToLayersCommand.NotifyCanExecuteChanged();
        UndoStudioCommand.NotifyCanExecuteChanged();
        AutoAlignSelectedLayerCommand.NotifyCanExecuteChanged();
        MoveSelectedLayerUpCommand.NotifyCanExecuteChanged();
        MoveSelectedLayerDownCommand.NotifyCanExecuteChanged();
        NotifyAlignCommands();
    }

    private void NotifyAlignCommands()
    {
        OnPropertyChanged(nameof(CanApplyPendingAlign));
        OnPropertyChanged(nameof(CanRevertPendingAlign));
        ApplyPendingAlignCommand.NotifyCanExecuteChanged();
        RevertPendingAlignCommand.NotifyCanExecuteChanged();
    }

    private void RecordEdit(StudioUndoHistory.Edit edit)
    {
        _undo.Push(edit, _studio);
        OnPropertyChanged(nameof(CanUndoStudio));
        UndoStudioCommand.NotifyCanExecuteChanged();
    }

    private void SetCanvasSize(int width, int height)
    {
        // Shrink first, so switching from portrait to landscape never clamps against the old height.
        StudioCanvasHeight = Math.Min(StudioCanvasHeight, Math.Max(1, height));
        StudioCanvasWidth = width;
        StudioCanvasHeight = height;
    }

    private bool CanCommitImport(long revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsClosing && revision == _studio.Revision) return true;
        StudioHint = "导入期间画布已修改，已保留当前编辑，请重新导入";
        return false;
    }

    private async Task<bool> ConfirmReplaceAsync(long revision, CancellationToken ct)
    {
        if (!CanCommitImport(revision, ct)) return false;
        if ((IsStudioDirty || HasStudioLayers) &&
            !await ConfirmAsync("替换立绘项目", "当前画布及其撤销记录将被替换，未保存的修改将丢失。", "替换")) return false;
        return CanCommitImport(revision, ct);
    }

    // Coalesce requests while one render is in flight. Dragging never cancels an otherwise usable frame.
    private void ScheduleStudioPreviewRefresh(int delayMs = StudioRefreshCoalesceMs)
    {
        if (IsClosing) return;
        _renderDelay = _renderPending ? Math.Min(_renderDelay, delayMs) : delayMs;
        _renderPending = true;
        if (!_renderLoop.IsCompleted) return;
        _studioRenderCts ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _renderLoop = Track(RenderLoopAsync(_studioRenderCts.Token));
    }

    [RelayCommand]
    public Task RefreshStudioPreviewAsync()
    {
        ScheduleStudioPreviewRefresh(0);
        return _renderLoop;
    }

    private async Task RenderLoopAsync(CancellationToken ct)
    {
        while (_renderPending && !ct.IsCancellationRequested)
        {
            int delay = _renderDelay;
            _renderPending = false;
            await RunStudioPreviewAsync(_studioRenderSeq, delay, ct);
        }
    }

    private async Task RunStudioPreviewAsync(long seq, int delayMs, CancellationToken ct)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct);
            }

            if (seq != Volatile.Read(ref _studioRenderSeq) || ct.IsCancellationRequested) return;

            if (StudioLayers.Count == 0)
            {
                var oldEmpty = StudioPreviewBitmap;
                StudioPreviewBitmap = null;
                oldEmpty?.Dispose();
                return;
            }

            var comp = BuildCurrentComposition();
            var snapshot = _studio.CreateSnapshot();
            string? baseDirSnapshot = _studio.AuthorizedBaseDir;

            var renderOutcome = await Task.Run(async () =>
            {
                var res = await _compositor.RenderAsync(
                    comp,
                    (l, token) => _studio.ResolveLayerCachedAsync(l, snapshot, baseDirSnapshot, ResourceLimits.Default, token),
                    new SpriteRenderOptions(TrimTransparent: false),
                    ct).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return (Frame: (BitmapInterop.PremulBgraFrame?)null, Error: res.Error);
                }

                using var decoded = res.Value;
                var frame = BitmapInterop.PreparePremulBgra(decoded, ct);
                return (Frame: (BitmapInterop.PremulBgraFrame?)frame, Error: (DiagnosticMessage?)null);
            }, ct);

            if (seq != Volatile.Read(ref _studioRenderSeq) || ct.IsCancellationRequested) return;

            if (renderOutcome.Error is not null)
            {
                AddDiagnostic(renderOutcome.Error);
                var oldStale = StudioPreviewBitmap;
                StudioPreviewBitmap = null;
                oldStale?.Dispose();
                StudioHint = $"预览合成失败: {renderOutcome.Error.Message}";
                return;
            }

            if (renderOutcome.Frame is { } frame)
            {
                var bmp = BitmapInterop.CreateBitmap(frame);
                var old = StudioPreviewBitmap;
                StudioPreviewBitmap = bmp;
                old?.Dispose();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (seq == Volatile.Read(ref _studioRenderSeq))
            {
                ReportError($"立绘预览渲染失败: {ex.Message}");
            }
        }
    }

    private void ScheduleStudioBatchSummaryRefresh()
    {
        _batchSummaryDebounceCts?.Cancel();
        _batchSummaryDebounceCts?.Dispose();
        if (StudioLayers.Count == 0)
        {
            _batchSummaryDebounceCts = null;
            StudioBatchComboSummary = string.Empty;
            return;
        }
        var cts = new CancellationTokenSource();
        _batchSummaryDebounceCts = cts;
        _ = Track(RunDebouncedBatchSummaryAsync(cts.Token));
    }

    private async Task RunDebouncedBatchSummaryAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(150, ct);
            if (!ct.IsCancellationRequested) RefreshStudioBatchSummary();
        }
        catch (OperationCanceledException) { }
    }

    private void RefreshStudioBatchSummary()
    {
        if (StudioLayers.Count == 0)
        {
            StudioBatchComboSummary = string.Empty;
            return;
        }

        string tpl = string.IsNullOrWhiteSpace(BatchTemplate) ? "{name}_{index:D4}.png" : BatchTemplate.Trim();
        var plan = BatchSpriteExporter.BuildPlan(BuildCurrentComposition(), tpl, ResourceLimits.Default);
        if (plan.ExceedsLimit)
        {
            StudioBatchComboSummary = $"组合数 ({plan.TotalCombinations:N0}) 超出上限 ({ResourceLimits.Default.MaxBatchCombinations:N0})";
        }
        else if (plan.CollisionPaths.Count > 0)
        {
            StudioBatchComboSummary = $"预计 {plan.TotalCombinations:N0} 组 · 存在 {plan.CollisionPaths.Count} 处文件名冲突";
        }
        else
        {
            StudioBatchComboSummary = $"预计导出 {plan.TotalCombinations:N0} 张差分组合";
        }
    }

    private void ClearPendingAlign()
    {
        AlignResultText = string.Empty;
        if (_pendingAlign is null && !HasPendingAlign) return;
        _pendingAlign = null;
        HasPendingAlign = false;
        NotifyAlignCommands();
    }

    public async Task SendSelectedToStudioAsync()
    {
        var vfs = _vfs;
        if (!CanImportStudio || vfs is null) return;

        var candidates = GetEffectiveSelectedNodes().Where(UiFormat.CanSendToStudio).ToArray();
        if (candidates.Length == 0)
        {
            StatusText = "请先选择图像或立绘元数据文件";
            return;
        }

        // Batch send when user multi-selected >= 2 image files in Explorer.
        if (candidates.Length > 1)
        {
            await SendMultipleNodesToStudioAsync(vfs, candidates);
            return;
        }

        var node = candidates[0];
        long revision = _studio.Revision;
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        var rootPath = _lastOpenedRoot;

        StatusText = $"正在载入到立绘合成: {node.Name}";
        try
        {
            var ctx = await Task.Run(() => BuildContext(rootPath, ct), ct);
            var srcRes = await Task.Run(() => vfs.OpenSourceAsync(node.Id, ctx).AsTask(), ct);
            if (!srcRes.IsSuccess)
            {
                AddDiagnostic(srcRes.Error!);
                return;
            }

            await using var source = srcRes.Value;
            ct.ThrowIfCancellationRequested();
            var nodeCtx = ctx.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));

            // 1. Sprite metadata readers
            var metaMatch = await Task.Run(() => _registry.MatchSpriteMetadata(node.Name, source, ctx.Limits), ct);
            if (metaMatch is not null)
            {
                var metaRes = await Task.Run(() => metaMatch.Value.Reader.ReadAsync(node.Name, source, nodeCtx).AsTask(), ct);
                if (metaRes.IsSuccess && metaRes.Value.Count > 0)
                {
                    var def = metaRes.Value[0];
                    var diagList = new List<DiagnosticMessage>();
                    var newCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

                    var (rewrittenLayers, cachedCount) = await Task.Run(async () =>
                    {
                        DecodedImageSet? selfDecodedSet = null;
                        try
                        {
                            var imgMatch = _registry.MatchImage(node.Name, source, ctx.Limits);
                            if (imgMatch is not null)
                            {
                                var selfDec = await imgMatch.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
                                if (selfDec.IsSuccess) selfDecodedSet = selfDec.Value;
                            }

                            int count = 0;
                            var rewritten = new List<SpriteLayerDefinition>(def.Layers.Count);
                            foreach (var layer in def.Layers)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (string.IsNullOrEmpty(layer.SourceRef))
                                {
                                    rewritten.Add(layer);
                                    continue;
                                }

                                if (selfDecodedSet is not null &&
                                    layer.SubImageIndex is >= 0 && layer.SubImageIndex < selfDecodedSet.Images.Count &&
                                    (string.Equals(layer.SourceRef, node.Name, StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(Path.GetFileName(layer.SourceRef), node.Name, StringComparison.OrdinalIgnoreCase)))
                                {
                                    string uniqueKey = StudioSessionManager.MakeVfsKey(vfs.SessionId, node.Id.Value, layer.SubImageIndex.Value);
                                    if (!newCache.ContainsKey(uniqueKey))
                                    {
                                        var enc = _compositor.EncodePng(selfDecodedSet.Images[layer.SubImageIndex.Value]);
                                        if (enc.IsSuccess)
                                        {
                                            newCache[uniqueKey] = enc.Value;
                                            count++;
                                        }
                                    }
                                    rewritten.Add(layer with { SourceRef = uniqueKey });
                                    continue;
                                }

                                if (nodeCtx.CompanionResolver is null)
                                {
                                    rewritten.Add(layer);
                                    continue;
                                }

                                var norm = SafePathValidator.NormalizeRelativePath(layer.SourceRef);
                                if (!norm.IsSuccess)
                                {
                                    diagList.Add(norm.Error!);
                                    rewritten.Add(layer);
                                    continue;
                                }

                                int subIdx = layer.SubImageIndex is >= 0 ? layer.SubImageIndex.Value : 0;
                                string compKey = StudioSessionManager.MakeVfsCompanionKey(vfs.SessionId, node.Id.Value, norm.Value, subIdx);
                                if (!newCache.ContainsKey(compKey))
                                {
                                    var compOpen = await nodeCtx.CompanionResolver.TryOpenCompanionAsync(norm.Value, nodeCtx).ConfigureAwait(false);
                                    if (!compOpen.IsSuccess)
                                    {
                                        diagList.Add(DiagnosticMessage.Warn(
                                            DiagnosticCode.MissingCompanion,
                                            $"立绘元数据引用的图层未能解析: {layer.SourceRef}",
                                            node.Name));
                                        rewritten.Add(layer);
                                        continue;
                                    }

                                    await using var compSrc = compOpen.Value;
                                    var compImgMatch = _registry.MatchImage(norm.Value, compSrc, ctx.Limits);
                                    if (compImgMatch is not null)
                                    {
                                        var compDec = await compImgMatch.Value.Decoder.DecodeAsync(norm.Value, compSrc, nodeCtx).ConfigureAwait(false);
                                        if (compDec.IsSuccess)
                                        {
                                            using var compSet = compDec.Value;
                                            int idxClamped = subIdx < compSet.Images.Count ? subIdx : 0;
                                            var enc = _compositor.EncodePng(compSet.Images[idxClamped]);
                                            if (enc.IsSuccess)
                                            {
                                                newCache[compKey] = enc.Value;
                                                count++;
                                            }
                                            rewritten.Add(layer with { SourceRef = compKey });
                                            continue;
                                        }
                                    }

                                    if (compSrc.Length <= ctx.Limits.MaxDecodedImageBytes)
                                    {
                                        newCache[compKey] = await compSrc.ReadAllBytesBoundedAsync(ctx.Limits.MaxDecodedImageBytes, ct).ConfigureAwait(false);
                                        count++;
                                    }
                                }

                                rewritten.Add(layer with { SourceRef = compKey });
                            }

                            return (rewritten, count);
                        }
                        finally
                        {
                            selfDecodedSet?.Dispose();
                        }
                    }, ct);

                    if (opSeq != Volatile.Read(ref _busyOpSeq) || !CanCommitImport(revision, ct)) return;
                    if (!await ConfirmReplaceAsync(revision, ct)) return;
                    AddDiagnostics(diagList);
                    _studio.Clear();
                    foreach (var kv in newCache) _studio.ImageCache[kv.Key] = kv.Value;
                    LoadComposition(def with { Layers = rewrittenLayers }, baseDir: null);
                    SelectedTabIndex = 1;
                    StudioHint = $"已加载元数据: {node.Name}（{StudioLayers.Count} 层，已解析 {cachedCount} 张贴图）";
                    await RefreshStudioPreviewAsync();
                    return;
                }
            }

            // 2. Multi-layer or single decoded custom image
            var imgDec = await Task.Run(() => _registry.MatchImage(node.Name, source, ctx.Limits), ct);
            if (imgDec is not null)
            {
                var multiResult = await Task.Run(async () =>
                {
                    var dec = await imgDec.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
                    if (!dec.IsSuccess) return (Success: false, Width: 0, Height: 0, Layers: (List<SpriteLayerDefinition>?)null, Cache: (Dictionary<string, byte[]>?)null);

                    using var set = dec.Value;
                    ct.ThrowIfCancellationRequested();
                    int w = set.CanvasWidth ?? set.Images[0].Width;
                    int h = set.CanvasHeight ?? set.Images[0].Height;
                    var layers = new List<SpriteLayerDefinition>(set.Images.Count);
                    var cache = new Dictionary<string, byte[]>(set.Images.Count, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < set.Images.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var img = set.Images[i];
                        var enc = _compositor.EncodePng(img);
                        if (!enc.IsSuccess) continue;
                        string key = StudioSessionManager.MakeVfsKey(vfs.SessionId, node.Id.Value, i);
                        cache[key] = enc.Value;
                        layers.Add(new SpriteLayerDefinition(
                            $"layer_{i}", img.Name ?? $"{node.Name}_{i}", key, img.OffsetX, img.OffsetY, i, true));
                    }
                    return (Success: true, Width: Math.Max(1, w), Height: Math.Max(1, h), Layers: (List<SpriteLayerDefinition>?)layers, Cache: (Dictionary<string, byte[]>?)cache);
                }, ct);

                if (opSeq != Volatile.Read(ref _busyOpSeq) || !CanCommitImport(revision, ct)) return;
                if (multiResult.Success && multiResult.Layers is { Count: > 0 } layers && multiResult.Cache is { } cache)
                {
                    if (layers.Count > 1)
                    {
                        if (!await ConfirmReplaceAsync(revision, ct)) return;
                        _studio.Clear();
                        foreach (var kv in cache) _studio.ImageCache[kv.Key] = kv.Value;
                        LoadComposition(new("studio-active", node.Name, multiResult.Width, multiResult.Height, [], layers), null);
                    }
                    else
                    {
                        var def = layers[0] with { LayerId = Guid.NewGuid().ToString("N"), ZIndex = StudioLayers.Count };
                        _studio.ImageCache.TryAdd(def.SourceRef, cache[def.SourceRef]);
                        if (!HasStudioLayers)
                        {
                            SetCanvasSize(multiResult.Width, multiResult.Height);
                            StudioTitle = node.Name;
                        }
                        var added = new StudioLayerViewModel(def);
                        StudioLayers.Add(added);
                        SelectedStudioLayer = added;
                    }
                    SelectedTabIndex = 1;
                    StudioHint = $"已载入图像: {node.Name}（当前共 {StudioLayers.Count} 层）";
                    await RefreshStudioPreviewAsync();
                    return;
                }
            }

            // 3. Standard single image appended as layer
            var singleOutcome = await Task.Run(async () =>
            {
                byte[] bytes = await source.ReadAllBytesBoundedAsync(ctx.Limits.MaxDecodedImageBytes, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var decoded = StraightAlphaImageDecoder.DecodeBytes(bytes, ctx.Limits, node.Name);
                if (!decoded.IsSuccess)
                {
                    return (Success: false, Bytes: (byte[]?)null, Width: 0, Height: 0, Error: decoded.Error);
                }
                using var img = decoded.Value;
                return (Success: true, Bytes: (byte[]?)bytes, Width: img.Width, Height: img.Height, Error: (DiagnosticMessage?)null);
            }, ct);

            if (opSeq != Volatile.Read(ref _busyOpSeq) || !CanCommitImport(revision, ct)) return;
            if (!singleOutcome.Success || singleOutcome.Bytes is null)
            {
                if (singleOutcome.Error is not null)
                {
                    AddDiagnostic(singleOutcome.Error);
                    StatusText = singleOutcome.Error.Message;
                }
                return;
            }

            string singleKey = StudioSessionManager.MakeVfsKey(vfs.SessionId, node.Id.Value);
            _studio.ImageCache[singleKey] = singleOutcome.Bytes;

            _suppressLayerRefresh = true;
            try
            {
                if (StudioLayers.Count == 0)
                {
                    SetCanvasSize(singleOutcome.Width, singleOutcome.Height);
                    StudioTitle = node.Name;
                }
                else
                {
                    StudioCanvasWidth = Math.Clamp(Math.Max(StudioCanvasWidth, singleOutcome.Width), 1, 16384);
                    StudioCanvasHeight = Math.Clamp(Math.Max(StudioCanvasHeight, singleOutcome.Height), 1, 16384);
                }

                var added = new StudioLayerViewModel(new SpriteLayerDefinition(
                    Guid.NewGuid().ToString("N")[..8], node.Name, singleKey, 0, 0, StudioLayers.Count, true));
                StudioLayers.Add(added);
                SelectedStudioLayer = added;
            }
            finally
            {
                _suppressLayerRefresh = false;
            }

            BumpStudioRevision();
            RefreshStudioBatchSummary();
            SelectedTabIndex = 1;
            StudioHint = $"已添加图层「{node.Name}」（当前共 {StudioLayers.Count} 层）";
            await RefreshStudioPreviewAsync();
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "已取消载入立绘";
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }
    }

    private async Task SendMultipleNodesToStudioAsync(VirtualFileSystem vfs, VfsNode[] nodes)
    {
        long revision = _studio.Revision;
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        var rootPath = _lastOpenedRoot;
        StatusText = $"正在批量送入 {nodes.Length} 张图像到立绘合成…";

        try
        {
            var outcome = await Task.Run(async () =>
            {
                var ctx = BuildContext(rootPath, ct);
                var added = new List<(string Key, string Name, byte[] Bytes, int Width, int Height, int OffX, int OffY)>();
                var diags = new List<DiagnosticMessage>();
                int skippedMetadata = 0;

                foreach (var n in nodes)
                {
                    ct.ThrowIfCancellationRequested();
                    var srcRes = await vfs.OpenSourceAsync(n.Id, ctx).ConfigureAwait(false);
                    if (!srcRes.IsSuccess)
                    {
                        diags.Add(srcRes.Error!);
                        continue;
                    }

                    await using var src = srcRes.Value;
                    var nodeCtx = ctx.WithCompanionResolver(vfs.CreateCompanionResolver(n.Id));
                    var imgDec = _registry.MatchImage(n.Name, src, ctx.Limits);
                    if (imgDec is not null)
                    {
                        var dec = await imgDec.Value.Decoder.DecodeAsync(n.Name, src, nodeCtx).ConfigureAwait(false);
                        if (dec.IsSuccess)
                        {
                            using var set = dec.Value;
                            for (int i = 0; i < set.Images.Count; i++)
                            {
                                ct.ThrowIfCancellationRequested();
                                var frame = set.Images[i];
                                var enc = _compositor.EncodePng(frame);
                                if (!enc.IsSuccess) continue;
                                string key = StudioSessionManager.MakeVfsKey(vfs.SessionId, n.Id.Value, i);
                                string displayName = set.Images.Count > 1
                                    ? (frame.Name ?? $"{n.Name}_{i}")
                                    : n.Name;
                                added.Add((key, displayName, enc.Value, frame.Width, frame.Height, frame.OffsetX, frame.OffsetY));
                            }
                            continue;
                        }
                        diags.Add(dec.Error!);
                        continue;
                    }

                    var metaMatch = _registry.MatchSpriteMetadata(n.Name, src, ctx.Limits);
                    if (metaMatch is not null)
                    {
                        skippedMetadata++;
                        continue;
                    }

                    byte[] bytes = await src.ReadAllBytesBoundedAsync(ctx.Limits.MaxDecodedImageBytes, ct).ConfigureAwait(false);
                    var std = StraightAlphaImageDecoder.DecodeBytes(bytes, ctx.Limits, n.Name);
                    if (!std.IsSuccess)
                    {
                        diags.Add(std.Error!);
                        continue;
                    }
                    using var img = std.Value;
                    string singleKey = StudioSessionManager.MakeVfsKey(vfs.SessionId, n.Id.Value);
                    added.Add((singleKey, n.Name, bytes, img.Width, img.Height, 0, 0));
                }

                return (added, diags, skippedMetadata);
            }, ct);

            if (opSeq != Volatile.Read(ref _busyOpSeq) || !CanCommitImport(revision, ct)) return;
            AddDiagnostics(outcome.diags);
            if (outcome.added.Count == 0)
            {
                StatusText = outcome.skippedMetadata > 0
                    ? "立绘元数据请单独选中后再送入，以完整加载其图层与分组结构"
                    : "选中的文件中没有可载入的图像";
                return;
            }

            _suppressLayerRefresh = true;
            try
            {
                foreach (var item in outcome.added)
                {
                    _studio.ImageCache[item.Key] = item.Bytes;
                    if (StudioLayers.Count == 0)
                    {
                        SetCanvasSize(item.Width, item.Height);
                        StudioTitle = Path.GetFileNameWithoutExtension(item.Name);
                    }
                    else
                    {
                        StudioCanvasWidth = Math.Clamp(Math.Max(StudioCanvasWidth, item.Width), 1, 16384);
                        StudioCanvasHeight = Math.Clamp(Math.Max(StudioCanvasHeight, item.Height), 1, 16384);
                    }

                    StudioLayers.Add(new StudioLayerViewModel(new SpriteLayerDefinition(
                        Guid.NewGuid().ToString("N")[..8], item.Name, item.Key, item.OffX, item.OffY, StudioLayers.Count, true)));
                }
                SelectedStudioLayer = StudioLayers.LastOrDefault();
            }
            finally
            {
                _suppressLayerRefresh = false;
            }

            BumpStudioRevision();
            RefreshStudioBatchSummary();
            SelectedTabIndex = 1;
            StudioHint = outcome.skippedMetadata > 0
                ? $"已批量添加 {outcome.added.Count} 张图层（另有 {outcome.skippedMetadata} 个立绘元数据文件已跳过，请单选送入以加载完整分组）"
                : $"已批量添加 {outcome.added.Count} 张图层（当前共 {StudioLayers.Count} 层），可在画布上直接拖拽调整位置";
            await RefreshStudioPreviewAsync();
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "已取消批量载入立绘";
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }
    }

    public async Task ImportStudioImagesAsync(IReadOnlyList<string> filePaths)
    {
        if (!CanImportStudio || filePaths.Count == 0) return;
        long revision = _studio.Revision;
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        try
        {
            var loaded = await Task.Run(async () =>
            {
                var items = new List<(string FullPath, string Name, byte[] Bytes, int Width, int Height)>(filePaths.Count);
                var errors = new List<DiagnosticMessage>();
                foreach (string fp in filePaths)
                {
                    ct.ThrowIfCancellationRequested();
                    string full = Path.GetFullPath(fp);
                    var readRes = await StudioSessionManager.ReadFileBoundedAsync(full, ResourceLimits.Default.MaxDecodedImageBytes, ct).ConfigureAwait(false);
                    if (!readRes.IsSuccess)
                    {
                        errors.Add(readRes.Error!);
                        continue;
                    }

                    byte[] bytes = readRes.Value;
                    var dec = StraightAlphaImageDecoder.DecodeBytes(bytes, ResourceLimits.Default, full);
                    if (!dec.IsSuccess)
                    {
                        errors.Add(dec.Error!);
                        continue;
                    }
                    using var img = dec.Value;
                    items.Add((full, Path.GetFileName(fp), bytes, img.Width, img.Height));
                }
                return (items, errors);
            }, ct);

            if (opSeq != Volatile.Read(ref _busyOpSeq) || !CanCommitImport(revision, ct)) return;
            AddDiagnostics(loaded.errors);
            if (loaded.items.Count == 0) return;

            _suppressLayerRefresh = true;
            try
            {
                foreach (var item in loaded.items)
                {
                    string key = StudioSessionManager.MakeLocalKey(item.FullPath);
                    _studio.ImageCache[key] = item.Bytes;

                    if (StudioLayers.Count == 0)
                    {
                        SetCanvasSize(item.Width, item.Height);
                        StudioTitle = Path.GetFileNameWithoutExtension(item.FullPath);
                    }
                    else
                    {
                        StudioCanvasWidth = Math.Clamp(Math.Max(StudioCanvasWidth, item.Width), 1, 16384);
                        StudioCanvasHeight = Math.Clamp(Math.Max(StudioCanvasHeight, item.Height), 1, 16384);
                    }

                    StudioLayers.Add(new StudioLayerViewModel(new SpriteLayerDefinition(
                        Guid.NewGuid().ToString("N")[..8],
                        item.Name,
                        key,
                        0,
                        0,
                        StudioLayers.Count,
                        true)));
                }
            }
            finally
            {
                _suppressLayerRefresh = false;
            }

            BumpStudioRevision();
            RefreshStudioBatchSummary();
            SelectedStudioLayer = StudioLayers.LastOrDefault();
            StudioHint = $"已导入 {loaded.items.Count} 张图层。可在画布直接拖拽，或用方向键微调 1px（Shift+方向键 10px）。";
            await RefreshStudioPreviewAsync();
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "已取消导入图层";
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }
    }

    public async Task ImportStudioFolderAsync(string folderPath)
    {
        if (!CanImportStudio || string.IsNullOrWhiteSpace(folderPath)) return;
        long revision = _studio.Revision;
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        string[]? fallbackFiles = null;
        try
        {
            var rootCheck = await Task.Run(() => SafePathValidator.ValidateRootPath(folderPath), ct);
            if (!rootCheck.IsSuccess)
            {
                AddDiagnostic(rootCheck.Error!);
                StudioHint = rootCheck.Error!.Message;
                return;
            }
            var scan = await Task.Run(() =>
            {
                var results = new List<(string FilePath, int Width, int Height)>();
                foreach (string f in Directory.EnumerateFiles(rootCheck.Value, "*",
                             new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Path.GetExtension(f).ToLowerInvariant() is not (".png" or ".webp" or ".bmp" or ".jpg" or ".jpeg"))
                        continue;
                    using var codec = SKCodec.Create(f);
                    if (codec is not null && codec.Info.Width > 0 && codec.Info.Height > 0)
                    {
                        results.Add((f, codec.Info.Width, codec.Info.Height));
                    }
                }
                results.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.FilePath, right.FilePath));
                return results.ToArray();
            }, ct);

            if (opSeq != Volatile.Read(ref _busyOpSeq) || !CanCommitImport(revision, ct)) return;
            if (scan.Length == 0)
            {
                StudioHint = "所选目录中没有可解码的图片文件";
                return;
            }

            bool sameCanvas = scan.All(f => f.Width == scan[0].Width && f.Height == scan[0].Height);
            if (!sameCanvas || scan.Length == 1)
            {
                fallbackFiles = scan.Select(f => f.FilePath).ToArray();
            }
            else
            {
                var loaded = await Task.Run(async () =>
                {
                    var relFiles = new List<(string FilePath, int Width, int Height)>(scan.Length);
                    var cache = new Dictionary<string, byte[]>(scan.Length, StringComparer.OrdinalIgnoreCase);
                    var errors = new List<DiagnosticMessage>();
                    foreach (var item in scan)
                    {
                        ct.ThrowIfCancellationRequested();
                        var readRes = await StudioSessionManager.ReadFileBoundedAsync(item.FilePath, ResourceLimits.Default.MaxDecodedImageBytes, ct).ConfigureAwait(false);
                        if (!readRes.IsSuccess)
                        {
                            errors.Add(readRes.Error!);
                            continue;
                        }
                        string rel = Path.GetRelativePath(rootCheck.Value, item.FilePath).Replace('\\', '/');
                        cache[rel] = readRes.Value;
                        relFiles.Add((rel, item.Width, item.Height));
                    }
                    return (relFiles, cache, errors);
                }, ct);

                if (opSeq != Volatile.Read(ref _busyOpSeq) || !CanCommitImport(revision, ct)) return;
                AddDiagnostics(loaded.errors);
                if (loaded.relFiles.Count == 0 || !await ConfirmReplaceAsync(revision, ct)) return;

                _studio.Clear();
                foreach (var kv in loaded.cache) _studio.ImageCache[kv.Key] = kv.Value;

                string name = Path.GetFileName(rootCheck.Value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var def = SmartFilenameGrouper.GroupFiles(string.IsNullOrEmpty(name) ? "sprite" : name, loaded.relFiles);
                LoadComposition(def, rootCheck.Value);
                await RefreshStudioPreviewAsync();
                StudioHint = $"智能分组完成：{def.Groups.Count} 组，{def.Layers.Count} 层";
            }
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "已取消智能分组导入";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq))
            {
                StudioHint = DescribeReadFailure(ex.Message);
                ReportError(StudioHint);
            }
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }

        if (fallbackFiles is not null && revision == _studio.Revision) await ImportStudioImagesAsync(fallbackFiles);
    }

    // Keep portable file names separate from live sources so Save As cannot invalidate an undo entry.
    private string? _portableProjectPath;
    private readonly Dictionary<(string Layer, string Source), string> _portableSources = [];

    public Task SaveStudioProjectAsync(string outputPath) =>
        IsClosing ? Task.CompletedTask : Track(SaveStudioProjectCoreAsync(outputPath));

    private async Task SaveStudioProjectCoreAsync(string outputPath)
    {
        if (!CanExportStudio || string.IsNullOrWhiteSpace(outputPath)) return;
        await _studioSaveGate.WaitAsync(_lifetime.Token);
        try
        {
            if (IsClosing || StudioLayers.Count == 0) return;
            long rev = _studio.Revision;
            var snapshotComp = BuildCurrentComposition();
            var cacheSnapshot = _studio.CreateSnapshot();
            string? baseDirSnapshot = _studio.AuthorizedBaseDir;
            string fullOutputPath = Path.GetFullPath(outputPath);
            string? destination = Path.GetDirectoryName(fullOutputPath);
            var liveLayers = snapshotComp.Layers;
            Dictionary<(string Layer, string Source), string>? portableSourcesSnapshot =
                !string.IsNullOrEmpty(destination) &&
                StringComparer.OrdinalIgnoreCase.Equals(fullOutputPath, _portableProjectPath)
                    ? new Dictionary<(string Layer, string Source), string>(_portableSources)
                    : null;
            bool saveAs = _portableProjectPath is not null && portableSourcesSnapshot is null;

            var saved = await Task.Run(async () =>
            {
                var saveComp = snapshotComp;
                var saveBaseDir = baseDirSnapshot;
                if (portableSourcesSnapshot is not null && !string.IsNullOrEmpty(destination))
                {
                    var reusedLayers = new SpriteLayerDefinition[liveLayers.Count];
                    bool canReuse = true;
                    for (int i = 0; i < liveLayers.Count; i++)
                    {
                        var layer = liveLayers[i];
                        if (portableSourcesSnapshot.TryGetValue((layer.LayerId, layer.SourceRef), out var relative) &&
                            SafePathValidator.ResolveSafeFullPath(destination, relative) is { IsSuccess: true } safe &&
                            File.Exists(safe.Value))
                        {
                            reusedLayers[i] = layer with { SourceRef = relative };
                        }
                        else if (StudioSessionManager.IsVirtualKey(layer.SourceRef) &&
                                 cacheSnapshot.ContainsKey(layer.SourceRef))
                        {
                            reusedLayers[i] = layer;
                        }
                        else
                        {
                            canReuse = false;
                            break;
                        }
                    }

                    if (canReuse)
                    {
                        // Reuse existing materialized assets on in-place saves; missing or new virtual assets re-materialize from cache.
                        saveComp = saveComp with { Layers = reusedLayers };
                        saveBaseDir = destination;
                    }
                }

                return await _studio.SaveProjectSnapshotAsync(
                    fullOutputPath,
                    saveComp,
                    _extractionService,
                    BuildContext(null, _lifetime.Token),
                    cacheSnapshot,
                    saveBaseDir,
                    copyRelativeAssets: saveAs).ConfigureAwait(false);
            }, _lifetime.Token);
            if (!saved.IsSuccess)
            {
                AddDiagnostic(saved.Error!);
                StatusText = $"保存项目失败（已中止，避免覆盖或损坏）: {saved.Error!.Message}";
                return;
            }

            if (_studio.Revision == rev)
            {
                _portableProjectPath = fullOutputPath;
                _portableSources.Clear();
                for (int i = 0; i < liveLayers.Count; i++)
                    _portableSources[(liveLayers[i].LayerId, liveLayers[i].SourceRef)] = saved.Value.Composition.Layers[i].SourceRef;
                MarkStudioSaved();
                StatusText = $"项目已安全保存（含可移植图层路径）: {outputPath}";
            }
            else
            {
                StatusText = $"项目快照已保存至 {outputPath}（保存期间检测到新的编辑，已保留当前画布状态与原目录绑定）";
            }
        }
        finally
        {
            _studioSaveGate.Release();
        }
    }

    public async Task LoadStudioProjectAsync(string projectPath)
    {
        if (!CanImportStudio) return;
        long revision = _studio.Revision;
        long opSeq = BeginBusyOperation(true, out var cts);
        try
        {
            var loaded = await SpriteProjectSerializer.LoadFromFileAsync(projectPath, cts.Token);
            if (!loaded.IsSuccess)
            {
                AddDiagnostic(loaded.Error!);
                StatusText = $"打开项目失败: {loaded.Error!.Message}";
                return;
            }
            if (!await ConfirmReplaceAsync(revision, cts.Token)) return;
            _studio.Clear();
            LoadComposition(loaded.Value, Path.GetDirectoryName(Path.GetFullPath(projectPath)));
            _portableProjectPath = Path.GetFullPath(projectPath);
            MarkStudioSaved();
            await RefreshStudioPreviewAsync();
            StatusText = $"已打开项目: {loaded.Value.Name}";
        }
        catch (OperationCanceledException) { StatusText = "打开项目已取消"; }
        finally { EndBusyOperation(opSeq, cts); }
    }

    public async Task ExportStudioPsdAsync(string outputPath)
    {
        if (!CanExportStudio) return;
        var comp = BuildCurrentComposition();
        var cacheSnapshot = _studio.CreateSnapshot();
        string? baseDirSnapshot = _studio.AuthorizedBaseDir;

        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        StatusText = "正在导出分层 PSD…";
        try
        {
            var result = await Task.Run(async () =>
            {
                var mergedRes = await _compositor.RenderAsync(
                    comp,
                    (l, token) => StudioSessionManager.ResolveLayerFromSnapshotAsync(l, cacheSnapshot, baseDirSnapshot, ResourceLimits.Default, token),
                    new SpriteRenderOptions(TrimTransparent: false),
                    ct).ConfigureAwait(false);
                if (!mergedRes.IsSuccess)
                {
                    return (Bytes: (byte[]?)null, LayerCount: 0, Error: mergedRes.Error, Stage: "PSD 合并渲染失败");
                }

                using var merged = mergedRes.Value;
                var resolved = new List<(SpriteLayerDefinition Layer, DecodedImage Image)>(comp.Layers.Count);
                try
                {
                    foreach (var layer in comp.Layers)
                    {
                        ct.ThrowIfCancellationRequested();
                        var r = await StudioSessionManager.ResolveLayerFromSnapshotAsync(layer, cacheSnapshot, baseDirSnapshot, ResourceLimits.Default, ct).ConfigureAwait(false);
                        if (!r.IsSuccess)
                        {
                            return (Bytes: (byte[]?)null, LayerCount: 0, Error: r.Error, Stage: "PSD 图层读取失败");
                        }
                        resolved.Add((layer, r.Value));
                    }

                    ct.ThrowIfCancellationRequested();
                    var psd = PsdWriter.WritePsd(comp, resolved, merged, usePackBitsRle: true);
                    if (!psd.IsSuccess)
                    {
                        return (Bytes: (byte[]?)null, LayerCount: 0, Error: psd.Error, Stage: "PSD 导出失败");
                    }

                    return (Bytes: (byte[]?)psd.Value, LayerCount: resolved.Count, Error: (DiagnosticMessage?)null, Stage: string.Empty);
                }
                finally
                {
                    foreach (var (_, img) in resolved) img.Dispose();
                }
            }, ct);

            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            if (result.Error is not null || result.Bytes is null)
            {
                if (result.Error is not null) AddDiagnostic(result.Error);
                StatusText = $"{result.Stage}: {result.Error?.Message}";
                return;
            }

            await WriteFileAtomicallyAsync(outputPath, result.Bytes, ct);
            StatusText = $"分层 PSD 已导出: {outputPath}（{result.LayerCount} 层，{FormatSize(result.Bytes.Length)}）";
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "PSD 导出已取消";
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }
    }

    public async Task BatchExportStudioAsync(string outputDirectory, bool webp)
    {
        if (!CanExportStudio) return;
        var comp = BuildCurrentComposition();
        string desiredExt = webp ? ".webp" : ".png";
        string tpl = string.IsNullOrWhiteSpace(BatchTemplate)
            ? $"{{name}}_{{index:D4}}{desiredExt}"
            : BatchTemplate.Trim();
        // Always normalize the final extension so output filenames match the selected encoder.
        string currentExt = Path.GetExtension(tpl);
        if (!string.Equals(currentExt, desiredExt, StringComparison.OrdinalIgnoreCase))
        {
            tpl = string.IsNullOrEmpty(currentExt)
                ? tpl + desiredExt
                : tpl[..^currentExt.Length] + desiredExt;
        }

        var plan = BatchSpriteExporter.BuildPlan(comp, tpl, ResourceLimits.Default);

        if (plan.ExceedsLimit)
        {
            StatusText = $"批量组合数 ({plan.TotalCombinations}) 超出上限 ({ResourceLimits.Default.MaxBatchCombinations})";
            return;
        }
        if (plan.TotalCombinations == 0)
        {
            StatusText = "当前图层与分组条件下没有可导出的组合（请检查分组是否为空或已隐藏）。";
            return;
        }
        if (plan.CollisionPaths.Count > 0)
        {
            StatusText = $"检测到文件名冲突（请调整模板）: {string.Join(", ", plan.CollisionPaths.Take(5))}";
            return;
        }

        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        var progress = new ThrottledProgress(p =>
        {
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            IsProgressIndeterminate = false;
            ProgressValue = (p.Fraction ?? 0) * 100.0;
            StatusText = $"批量导出 {p.Completed:N0}/{p.Total:N0}: {p.CurrentItem}";
        });

        try
        {
            var cacheSnapshot = _studio.CreateSnapshot();
            string? baseDirSnapshot = _studio.AuthorizedBaseDir;
            foreach (var layer in comp.Layers)
            {
                ct.ThrowIfCancellationRequested();
                if (cacheSnapshot.ContainsKey(layer.SourceRef) || string.IsNullOrEmpty(baseDirSnapshot)) continue;
                var safe = SafePathValidator.ResolveSafeFullPath(baseDirSnapshot, layer.SourceRef);
                if (!safe.IsSuccess) continue;
                var readRes = await StudioSessionManager.ReadFileBoundedAsync(safe.Value, ResourceLimits.Default.MaxDecodedImageBytes, ct);
                if (readRes.IsSuccess)
                {
                    cacheSnapshot[layer.SourceRef] = readRes.Value;
                }
            }

            IsProgressIndeterminate = false;
            var ctx = BuildContext(_lastOpenedRoot, ct, progress);
            var res = await BatchSpriteExporter.ExecuteAsync(
                comp,
                plan,
                outputDirectory,
                (l, token) => _studio.ResolveLayerCachedAsync(l, cacheSnapshot, baseDirSnapshot, ResourceLimits.Default, token),
                _compositor,
                _extractionService,
                new SpriteRenderOptions(TrimTransparent: TrimOnExport),
                webp: webp,
                context: ctx);

            progress.Complete();
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            AddDiagnostics(res.Diagnostics);
            StatusText = res.Cancelled
                ? $"批量导出已取消（已完成 {res.Succeeded:N0}）"
                : $"批量导出完成: 成功 {res.Succeeded:N0}/{plan.TotalCombinations:N0}, 失败 {res.Failed:N0}";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            progress.Complete();
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "批量导出已取消";
        }
        finally
        {
            progress.Complete();
            EndBusyOperation(opSeq, cts);
        }
    }

    [RelayCommand(CanExecute = nameof(CanAutoAlign))]
    private Task AutoAlignSelectedLayerAsync() =>
        RunGuardedCommandAsync(async () =>
        {
            var targetLayer = SelectedStudioLayer;
            if (targetLayer is null || StudioLayers.Count < 2)
            {
                AlignResultText = "需要至少 2 个图层并选中待对齐图层";
                return;
            }

            var baseLayer = StudioLayers.OrderBy(l => l.ZIndex).FirstOrDefault(l => !ReferenceEquals(l, targetLayer));
            if (baseLayer is null) return;

            long rev = _studio.Revision;
            var baseDef = baseLayer.ToDefinition();
            var ovDef = targetLayer.ToDefinition();
            var snapshot = _studio.CreateSnapshot();
            string? baseDirSnapshot = _studio.AuthorizedBaseDir;

            ClearPendingAlign();
            var ct = _lifetime.Token;
            AlignResultText = "正在计算边缘对齐…";
            var alignOutcome = await Task.Run(async () =>
            {
                var baseRes = await _studio.ResolveLayerCachedAsync(baseDef, snapshot, baseDirSnapshot, ResourceLimits.Default, ct);
                var ovRes = await _studio.ResolveLayerCachedAsync(ovDef, snapshot, baseDirSnapshot, ResourceLimits.Default, ct);
                if (!baseRes.IsSuccess || !ovRes.IsSuccess) return (AutoAlignResult?)null;
                ct.ThrowIfCancellationRequested();
                return AlphaEdgeAutoAligner.Align(baseRes.Value, ovRes.Value);
            }, ct);

            if (IsClosing || _studio.Revision != rev || !StudioLayers.Contains(targetLayer) || !ReferenceEquals(SelectedStudioLayer, targetLayer))
            {
                ClearPendingAlign();
                return;
            }

            if (alignOutcome is not { } res)
            {
                AlignResultText = "无法读取基准层或目标层像素";
                return;
            }

            // Translate base-image-local offset into canvas coordinates using the base layer's placement.
            int canvasX = Math.Clamp(baseLayer.OffsetX + res.OffsetX, -32768, 32768);
            int canvasY = Math.Clamp(baseLayer.OffsetY + res.OffsetY, -32768, 32768);

            _pendingAlign = (targetLayer, rev, targetLayer.OffsetX, targetLayer.OffsetY, canvasX, canvasY, null);
            HasPendingAlign = true;
            NotifyAlignCommands();
            AlignResultText = res.IsAmbiguous
                ? $"歧义/低置信度 ({res.Confidence:F2}): 建议 ({canvasX},{canvasY}) — {res.DiagnosticNote}（未自动应用）"
                : $"建议偏移 ({canvasX},{canvasY}) · 置信度 {res.Confidence:F2} — 点击「应用对齐」确认";
        }, "自动对齐");

    [RelayCommand(CanExecute = nameof(CanApplyPendingAlign))]
    private Task ApplyPendingAlignAsync() =>
        RunGuardedCommandAsync(async () =>
        {
            if (_pendingAlign is not { } p) return;
            if (p.AppliedRevision is { } appliedRev && _studio.Revision == appliedRev)
            {
                return;
            }
            if (!StudioLayers.Contains(p.Layer) || _studio.Revision != p.Revision)
            {
                ClearPendingAlign();
                AlignResultText = "图层已变更，请重新计算自动对齐";
                return;
            }
            RecordEdit(new StudioUndoHistory.Offset(p.Layer, p.PrevX, p.PrevY));
            _suppressLayerRefresh = true;
            try
            {
                p.Layer.OffsetX = p.NewX;
                p.Layer.OffsetY = p.NewY;
            }
            finally
            {
                _suppressLayerRefresh = false;
            }
            BumpStudioRevision();
            _pendingAlign = p with { AppliedRevision = _studio.Revision };
            HasPendingAlign = true;
            NotifyAlignCommands();
            AlignResultText = $"已应用偏移 ({p.NewX},{p.NewY}) — 可点击「撤销」恢复";
            await RefreshStudioPreviewAsync();
        }, "应用对齐");

    [RelayCommand(CanExecute = nameof(CanRevertPendingAlign))]
    private Task RevertPendingAlignAsync() =>
        RunGuardedCommandAsync(async () =>
        {
            if (_pendingAlign is not { } p) return;
            if (!CanRevertPendingAlign || !StudioLayers.Contains(p.Layer)) return;
            UndoStudio();
            AlignResultText = "已撤销对齐";
            await RefreshStudioPreviewAsync();
        }, "撤销对齐");

    public void AdjustStudioZoom(double factor, double? fitBaseScale = null)
    {
        double baseZoom = StudioFitToView ? fitBaseScale ?? StudioFitScale : StudioZoom;
        if (!double.IsFinite(baseZoom * factor)) return;
        StudioFitToView = false;
        StudioZoom = Math.Clamp(baseZoom * factor, 0.01, 8.0);
    }

    [RelayCommand]
    private void StudioZoomIn() => AdjustStudioZoom(1.25);

    [RelayCommand]
    private void StudioZoomOut() => AdjustStudioZoom(1.0 / 1.25);

    [RelayCommand]
    private void StudioZoomReset()
    {
        StudioFitToView = false;
        StudioZoom = 1.0;
    }

    public async Task ExportStudioImageAsync(string outputPath, bool webp)
    {
        if (!CanExportStudio) return;
        var comp = BuildCurrentComposition();
        var snapshot = _studio.CreateSnapshot();
        string? baseDirSnapshot = _studio.AuthorizedBaseDir;
        bool trim = TrimOnExport;

        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        try
        {
            var outcome = await Task.Run(async () =>
            {
                var res = await _compositor.RenderAsync(
                    comp,
                    (l, token) => _studio.ResolveLayerCachedAsync(l, snapshot, baseDirSnapshot, ResourceLimits.Default, token),
                    new SpriteRenderOptions(TrimTransparent: trim),
                    ct).ConfigureAwait(false);
                if (!res.IsSuccess) return (Bytes: (byte[]?)null, Width: 0, Height: 0, Error: res.Error);

                using var img = res.Value;
                ct.ThrowIfCancellationRequested();
                var encoded = webp ? _compositor.EncodeWebP(img) : _compositor.EncodePng(img);
                return encoded.IsSuccess
                    ? (Bytes: (byte[]?)encoded.Value, Width: img.Width, Height: img.Height, Error: (DiagnosticMessage?)null)
                    : (Bytes: (byte[]?)null, Width: 0, Height: 0, Error: encoded.Error);
            }, ct);

            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            if (outcome.Error is not null || outcome.Bytes is null)
            {
                if (outcome.Error is not null)
                {
                    AddDiagnostic(outcome.Error);
                    StatusText = $"导出失败: {outcome.Error.Message}";
                }
                return;
            }

            await WriteFileAtomicallyAsync(outputPath, outcome.Bytes, ct);
            StatusText = $"立绘已导出: {outputPath} ({outcome.Width}×{outcome.Height})";
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "立绘导出已取消";
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }
    }

    private bool CanMoveUp => SelectedStudioLayer is { } layer && StudioLayers.IndexOf(layer) > 0;
    private bool CanMoveDown => SelectedStudioLayer is { } layer && StudioLayers.IndexOf(layer) is >= 0 and var idx &&
        idx < StudioLayers.Count - 1;

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveSelectedLayerUp() { if (CanMoveUp) MoveLayer(-1); }

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveSelectedLayerDown() { if (CanMoveDown) MoveLayer(1); }

    private void MoveLayer(int delta)
    {
        var layer = SelectedStudioLayer!;
        int idx = StudioLayers.IndexOf(layer);
        RecordEdit(new StudioUndoHistory.Move(layer, idx));
        StudioLayers.Move(idx, idx + delta);
        SelectedStudioLayer = layer;
        ReindexLayers();
        RefreshStudioBatchSummary();
        ScheduleStudioPreviewRefresh(0);
    }

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedLayer))]
    private void RemoveSelectedLayer()
    {
        if (SelectedStudioLayer is not { } target) return;
        int idx = StudioLayers.IndexOf(target);
        if (idx < 0) return;
        var group = StudioGroups.FirstOrDefault(g => StringComparer.OrdinalIgnoreCase.Equals(g.GroupId, target.GroupId));
        RecordEdit(new StudioUndoHistory.Removal(target, idx, group, group is null ? -1 : StudioGroups.IndexOf(group),
            StudioTitle, StudioCanvasWidth, StudioCanvasHeight, _studio.AuthorizedBaseDir));
        ClearPendingAlign();
        StudioLayers.RemoveAt(idx);
        if (group is not null && !StudioLayers.Any(l => StringComparer.OrdinalIgnoreCase.Equals(l.GroupId, group.GroupId)))
            StudioGroups.Remove(group);
        if (!StudioLayers.Any(l => StringComparer.OrdinalIgnoreCase.Equals(l.SourceRef, target.SourceRef)))
            _studio.RemoveAsset(target.SourceRef);
        if (!HasStudioLayers)
        {
            ResetStudio(keepUndo: true);
            return;
        }
        ReindexLayers();
        SelectedStudioLayer = StudioLayers[Math.Min(idx, StudioLayers.Count - 1)];
        StudioHint = $"已移除图层「{target.DisplayName}」（剩余 {StudioLayers.Count} 层）";
        ScheduleStudioPreviewRefresh(0);
    }

    private bool CanRemoveSelectedLayer() => SelectedStudioLayer is not null;

    [RelayCommand(CanExecute = nameof(HasStudioLayers))]
    private async Task ClearStudioAsync()
    {
        long revision = _studio.Revision;
        if ((HasStudioLayers || IsStudioDirty) &&
            !await ConfirmAsync("清空立绘画布", "当前图层和撤销记录将被清空，确定继续吗？", "清空")) return;
        if (!IsClosing && revision == _studio.Revision) ResetStudio(keepUndo: false);
    }

    private void ResetStudio(bool keepUndo)
    {
        Interlocked.Increment(ref _studioRenderSeq);
        _renderPending = false;
        _dragLayer = null;
        ClearPendingAlign();
        if (!keepUndo)
        {
            _undo.Clear();
            _portableProjectPath = null;
            _portableSources.Clear();
        }
        SelectedStudioLayer = null;
        StudioLayers.Clear();
        StudioGroups.Clear();
        _studio.Clear();
        var old = StudioPreviewBitmap;
        StudioPreviewBitmap = null;
        old?.Dispose();
        _suppressLayerRefresh = true;
        try
        {
            StudioTitle = "未加载立绘项目";
            SetCanvasSize(1024, 1024);
        }
        finally { _suppressLayerRefresh = false; }
        StudioFitToView = true;
        StudioZoom = StudioFitScale = 1;
        StudioHint = keepUndo ? "已移除最后一个图层，可撤销" : "已清空立绘画布，可重新送入或导入图层";
        // An undoable deletion must retain the saved composition for comparison on undo.
        if (keepUndo) BumpStudioRevision();
        else MarkStudioSaved();
        NotifyStudioCommands();
    }

    [RelayCommand(CanExecute = nameof(CanUndoStudio))]
    private void UndoStudio()
    {
        if (!CanUndoStudio || _undo.Pop(_studio) is not { } edit) return;
        _dragLayer = null;
        ClearPendingAlign();
        _suppressLayerRefresh = true;
        try
        {
            switch (edit)
            {
                case StudioUndoHistory.Removal removed:
                    if (!HasStudioLayers)
                    {
                        StudioTitle = removed.Title;
                        SetCanvasSize(removed.Width, removed.Height);
                        _studio.AuthorizedBaseDir = removed.BaseDir;
                    }
                    if (removed.Group is { } group && !StudioGroups.Contains(group))
                        StudioGroups.Insert(Math.Min(removed.GroupIndex, StudioGroups.Count), group);
                    StudioLayers.Insert(Math.Min(removed.Index, StudioLayers.Count), removed.Layer);
                    SelectedStudioLayer = removed.Layer;
                    if (StudioLayers.Count > 1) ReindexLayers();
                    break;
                case StudioUndoHistory.Move move:
                    int currentIdx = StudioLayers.IndexOf(move.Layer);
                    if (currentIdx < 0 || move.Index < 0 || move.Index >= StudioLayers.Count || currentIdx == move.Index)
                    {
                        NotifyStudioCommands();
                        return;
                    }
                    StudioLayers.Move(currentIdx, move.Index);
                    SelectedStudioLayer = move.Layer;
                    ReindexLayers();
                    break;
                case StudioUndoHistory.Offset offset:
                    offset.Layer.OffsetX = offset.X;
                    offset.Layer.OffsetY = offset.Y;
                    SelectedStudioLayer = offset.Layer;
                    break;
                case StudioUndoHistory.Fit fit:
                    SetCanvasSize(fit.Width, fit.Height);
                    foreach (var point in fit.Positions)
                    {
                        point.Layer.OffsetX = point.X;
                        point.Layer.OffsetY = point.Y;
                    }
                    break;
            }
        }
        finally { _suppressLayerRefresh = false; }
        BumpStudioRevision();
        NotifyStudioCommands();
        RefreshStudioBatchSummary();
        ScheduleStudioPreviewRefresh(0);
        if (_savedComposition is { } saved && saved.Name == StudioTitle &&
            saved.CanvasWidth == StudioCanvasWidth && saved.CanvasHeight == StudioCanvasHeight &&
            saved.Groups.SequenceEqual(StudioGroups) && saved.Layers.SequenceEqual(StudioLayers.Select(l => l.ToDefinition())))
            MarkStudioSaved();
        StudioHint = "已撤销上一步编辑";
    }

    [RelayCommand(CanExecute = nameof(CanFitStudioCanvas))]
    private async Task FitStudioCanvasToLayersAsync()
    {
        if (!CanFitStudioCanvas) return;
        long revision = _studio.Revision;
        var layers = StudioLayers.Select(l => l.ToDefinition()).ToArray();
        var cache = _studio.CreateSnapshot();
        string? baseDir = _studio.AuthorizedBaseDir;
        long op = BeginBusyOperation(true, out var cts);
        var ct = cts.Token;
        try
        {
            var bounds = await Task.Run(async () =>
            {
                long left = long.MaxValue, top = long.MaxValue, right = long.MinValue, bottom = long.MinValue;
                foreach (var layer in layers)
                {
                    ct.ThrowIfCancellationRequested();
                    int width, height;
                    if (layer.SourceRect is { } rect) (width, height) = (rect.Width, rect.Height);
                    else
                    {
                        var image = await _studio.ResolveLayerCachedAsync(layer, cache, baseDir, ResourceLimits.Default, ct);
                        if (!image.IsSuccess) throw new InvalidDataException(image.Error!.Message);
                        (width, height) = (image.Value.Width, image.Value.Height);
                    }
                    if (width <= 0 || height <= 0) throw new InvalidDataException("图层尺寸无效");
                    left = Math.Min(left, layer.OffsetX);
                    top = Math.Min(top, layer.OffsetY);
                    right = Math.Max(right, (long)layer.OffsetX + width);
                    bottom = Math.Max(bottom, (long)layer.OffsetY + height);
                }
                return (left, top, width: right - left, height: bottom - top);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (revision != _studio.Revision || IsClosing) return;
            if (bounds.width > 16384 || bounds.height > 16384 || bounds.width * bounds.height > MaxCanvasPixels)
            {
                StudioHint = "图层范围超过画布尺寸或 512 MiB 像素上限，已保留原画布";
                return;
            }
            if (bounds.left == 0 && bounds.top == 0 && bounds.width == StudioCanvasWidth && bounds.height == StudioCanvasHeight) return;
            RecordEdit(new StudioUndoHistory.Fit(StudioCanvasWidth, StudioCanvasHeight,
                StudioLayers.Select(l => new StudioUndoHistory.Offset(l, l.OffsetX, l.OffsetY)).ToArray()));
            _suppressLayerRefresh = true;
            try
            {
                foreach (var layer in StudioLayers)
                {
                    layer.OffsetX = (int)(layer.OffsetX - bounds.left);
                    layer.OffsetY = (int)(layer.OffsetY - bounds.top);
                }
                SetCanvasSize((int)bounds.width, (int)bounds.height);
            }
            finally { _suppressLayerRefresh = false; }
            BumpStudioRevision();
            StudioFitToView = true;
            StudioHint = $"已调整画布至 {StudioCanvasDimensionText}";
            await RefreshStudioPreviewAsync();
        }
        catch (OperationCanceledException) { StudioHint = "已取消调整画布"; }
        catch (Exception ex) { ReportError($"调整画布失败：{ex.Message}"); }
        finally { EndBusyOperation(op, cts); }
    }

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedLayer))]
    private void ResetSelectedLayerOffset()
    {
        if (SelectedStudioLayer is not { } layer) return;
        SetSelectedLayerOffset(0, 0, immediate: true);
    }

    public void CommitStudioDragOffset(int x, int y)
    {
        SetSelectedLayerOffset(x, y, immediate: true);
        _dragLayer = null;
    }

    public void SetSelectedLayerOffset(int x, int y, bool immediate = false)
    {
        if (SelectedStudioLayer is not { } layer) return;
        int cx = Math.Clamp(x, -32768, 32768);
        int cy = Math.Clamp(y, -32768, 32768);
        if (layer.OffsetX == cx && layer.OffsetY == cy)
        {
            if (immediate) _dragLayer = null;
            return;
        }
        if (!ReferenceEquals(layer, _dragLayer)) RecordEdit(new StudioUndoHistory.Offset(layer, layer.OffsetX, layer.OffsetY));
        _dragLayer = immediate ? null : layer;
        ClearPendingAlign();
        _suppressLayerRefresh = true;
        try
        {
            layer.OffsetX = cx;
            layer.OffsetY = cy;
        }
        finally
        {
            _suppressLayerRefresh = false;
        }
        BumpStudioRevision();
        ScheduleStudioPreviewRefresh(immediate ? 0 : StudioRefreshCoalesceMs);
    }

    [RelayCommand(CanExecute = nameof(HasStudioLayers))]
    private void ShowAllLayers()
    {
        var seenExclusiveGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _suppressLayerRefresh = true;
        try
        {
            foreach (var layer in StudioLayers)
            {
                if (layer.MutuallyExclusive && !string.IsNullOrEmpty(layer.GroupId))
                {
                    if (seenExclusiveGroups.Add(layer.GroupId)) layer.Visible = true;
                    else layer.Visible = false;
                }
                else
                {
                    layer.Visible = true;
                }
            }
        }
        finally
        {
            _suppressLayerRefresh = false;
        }
        BumpStudioRevision();
        ScheduleStudioPreviewRefresh(0);
    }

    public Task NudgeSelectedLayerAsync(int dx, int dy)
    {
        if (SelectedStudioLayer is not { } layer) return Task.CompletedTask;
        SetSelectedLayerOffset(layer.OffsetX + dx, layer.OffsetY + dy, immediate: true);
        return Task.CompletedTask;
    }

    private readonly HashSet<StudioLayerViewModel> _trackedLayers = [];

    private void UpdateLayerSubscriptions(NotifyCollectionChangedEventArgs change)
    {
        if (change.Action == NotifyCollectionChangedAction.Move) return;
        if (change.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var layer in _trackedLayers) Detach(layer);
            _trackedLayers.Clear();
            foreach (var layer in StudioLayers) Attach(layer);
            return;
        }
        if (change.OldItems is not null)
            foreach (StudioLayerViewModel layer in change.OldItems)
                if (_trackedLayers.Remove(layer)) Detach(layer);
        if (change.NewItems is not null)
            foreach (StudioLayerViewModel layer in change.NewItems) Attach(layer);

        void Attach(StudioLayerViewModel layer)
        {
            if (!_trackedLayers.Add(layer)) return;
            layer.PropertyChanging += LayerChanging;
            layer.PropertyChanged += LayerChanged;
        }

        void Detach(StudioLayerViewModel layer)
        {
            layer.PropertyChanging -= LayerChanging;
            layer.PropertyChanged -= LayerChanged;
        }
    }

    private void LayerChanging(object? sender, PropertyChangingEventArgs args)
    {
        if (_suppressLayerRefresh || IsClosing || sender is not StudioLayerViewModel layer) return;
        if (args.PropertyName is nameof(StudioLayerViewModel.OffsetX) or nameof(StudioLayerViewModel.OffsetY))
            RecordEdit(new StudioUndoHistory.Offset(layer, layer.OffsetX, layer.OffsetY));
    }

    private void LayerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_suppressLayerRefresh || IsClosing || sender is not StudioLayerViewModel layer) return;
        if (args.PropertyName == nameof(StudioLayerViewModel.Visible) &&
            layer.Visible && layer.MutuallyExclusive && !string.IsNullOrEmpty(layer.GroupId))
        {
            _suppressLayerRefresh = true;
            try
            {
                foreach (var sibling in StudioLayers)
                {
                    if (!ReferenceEquals(sibling, layer) &&
                        string.Equals(sibling.GroupId, layer.GroupId, StringComparison.OrdinalIgnoreCase))
                    {
                        sibling.Visible = false;
                    }
                }
            }
            finally
            {
                _suppressLayerRefresh = false;
            }
        }
        if (args.PropertyName is nameof(StudioLayerViewModel.Visible) or
            nameof(StudioLayerViewModel.OffsetX) or
            nameof(StudioLayerViewModel.OffsetY) or
            nameof(StudioLayerViewModel.Opacity) or
            nameof(StudioLayerViewModel.BlendMode))
        {
            if (args.PropertyName is nameof(StudioLayerViewModel.OffsetX) or nameof(StudioLayerViewModel.OffsetY))
            {
                ClearPendingAlign();
            }
            BumpStudioRevision();
            int delay = args.PropertyName is nameof(StudioLayerViewModel.Opacity) or nameof(StudioLayerViewModel.OffsetX) or nameof(StudioLayerViewModel.OffsetY)
                ? StudioRefreshCoalesceMs
                : 0;
            ScheduleStudioPreviewRefresh(delay);
        }
    }

    private void LoadComposition(SpriteCompositionDefinition def, string? baseDir)
    {
        Interlocked.Increment(ref _studioRenderSeq);
        _undo.Clear();
        _portableProjectPath = null;
        _portableSources.Clear();
        _savedComposition = null;
        ClearPendingAlign();
        BumpStudioRevision();
        _studio.AuthorizedBaseDir = baseDir;
        _suppressLayerRefresh = true;
        try
        {
            StudioTitle = def.Name;
            SetCanvasSize(def.CanvasWidth, def.CanvasHeight);
            StudioGroups.Clear();
            foreach (var g in def.Groups) StudioGroups.Add(g);
            var exclSet = def.Groups.Where(g => g.MutuallyExclusive).Select(g => g.GroupId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            StudioLayers.ReplaceAll(def.Layers
                .OrderBy(x => x.ZIndex)
                .Select(l => new StudioLayerViewModel(l, l.GroupId is not null && exclSet.Contains(l.GroupId))));
            SelectedStudioLayer = StudioLayers.FirstOrDefault();
        }
        finally
        {
            _suppressLayerRefresh = false;
        }
        RefreshStudioBatchSummary();
    }

    private SpriteCompositionDefinition BuildCurrentComposition() => new(
        "studio-active",
        StudioTitle,
        Math.Clamp(StudioCanvasWidth, 1, 16384),
        Math.Clamp(StudioCanvasHeight, 1, 16384),
        StudioGroups.ToArray(),
        StudioLayers.Select(l => l.ToDefinition()).ToArray());

    private void ReindexLayers()
    {
        for (int i = 0; i < StudioLayers.Count; i++) StudioLayers[i].ZIndex = i;
    }
}
