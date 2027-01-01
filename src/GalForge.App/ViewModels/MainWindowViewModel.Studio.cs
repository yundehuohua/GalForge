using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Studio;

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
        MoveSelectedLayerToBackCommand.NotifyCanExecuteChanged();
        MoveSelectedLayerToFrontCommand.NotifyCanExecuteChanged();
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

    private void ReplaceStudioBitmap(Avalonia.Media.Imaging.Bitmap? next)
    {
        var previous = StudioPreviewBitmap;
        StudioPreviewBitmap = next;
        previous?.Dispose();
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

            // Edits during the delay are already included in the snapshot below.
            _renderPending = false;
            if (StudioLayers.Count == 0)
            {
                ReplaceStudioBitmap(null);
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
                ReplaceStudioBitmap(null);
                StudioHint = $"预览合成失败: {renderOutcome.Error.Message}";
                return;
            }

            if (renderOutcome.Frame is { } frame)
            {
                ReplaceStudioBitmap(BitmapInterop.CreateBitmap(frame));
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

        var plan = BatchSpriteExporter.Summarize(BuildCurrentComposition(), BatchFilenameTemplate(webp: false),
            ResourceLimits.Default, InferStudioGroups);
        StudioBatchButtonText = plan.ExceedsLimit ? "组合超限" : $"合成全部 ({plan.TotalCombinations:N0})";
        if (plan.ExceedsLimit)
        {
            StudioBatchComboSummary = $"组合数 ({plan.TotalCombinations:N0}) 超出上限 ({ResourceLimits.Default.MaxBatchCombinations:N0})";
        }
        else if (plan.CollisionCount > 0)
        {
            StudioBatchComboSummary = $"预计 {plan.TotalCombinations:N0} 组 · 存在 {plan.CollisionCount} 处文件名冲突";
        }
        else
        {
            StudioBatchComboSummary = plan.TotalCombinations == 1 && InferStudioGroups && _studioVariantAxes is null
                ? "未识别到多组差分，仅生成 1 张。可单独送入立绘元数据以读取完整分组。"
                : (InferStudioGroups && _studioVariantAxes is not null ? "按组合表 · " : "") +
                  $"预计导出 {plan.TotalCombinations:N0} 张" + (plan.Groups.Length > 0 ? $" · {plan.Groups}" : "");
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
            int relX = targetLayer.OffsetX - baseLayer.OffsetX;
            int relY = targetLayer.OffsetY - baseLayer.OffsetY;
            var alignOutcome = await Task.Run(async () =>
            {
                var baseRes = await _studio.ResolveLayerCachedAsync(baseDef, snapshot, baseDirSnapshot, ResourceLimits.Default, ct);
                var ovRes = await _studio.ResolveLayerCachedAsync(ovDef, snapshot, baseDirSnapshot, ResourceLimits.Default, ct);
                if (!baseRes.IsSuccess || !ovRes.IsSuccess) return (AutoAlignResult?)null;
                ct.ThrowIfCancellationRequested();
                return relX != 0 || relY != 0
                    ? AlphaEdgeAutoAligner.AlignInWindow(
                        baseRes.Value, ovRes.Value,
                        relX - 128, relX + 128, relY - 128, relY + 128)
                    : AlphaEdgeAutoAligner.AlignInWindow(
                        baseRes.Value, ovRes.Value,
                        -64, Math.Max(128, baseRes.Value.Width - 2),
                        -64, Math.Max(128, baseRes.Value.Height - 2));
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
            if (InferStudioGroups) RefreshStudioBatchSummary();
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

    private bool CanMoveUp => SelectedStudioLayer is { } layer && StudioLayers.IndexOf(layer) > 0;
    private bool CanMoveDown => SelectedStudioLayer is { } layer && StudioLayers.IndexOf(layer) is >= 0 and var idx &&
        idx < StudioLayers.Count - 1;

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveSelectedLayerUp() => MoveLayerBy(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveSelectedLayerDown() => MoveLayerBy(1);

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveSelectedLayerToBack() => MoveLayerBy(-StudioLayers.Count);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveSelectedLayerToFront() => MoveLayerBy(StudioLayers.Count);

    private void MoveLayerBy(int delta)
    {
        if (SelectedStudioLayer is not { } layer) return;
        int idx = StudioLayers.IndexOf(layer);
        if (idx < 0) return;
        int destination = Math.Clamp(idx + delta, 0, StudioLayers.Count - 1);
        if (idx == destination) return;
        RecordEdit(new StudioUndoHistory.Move(layer, idx));
        StudioLayers.Move(idx, destination);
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
        if (group is not null && !StudioGroups.Any(g => g.ParentGroupId == group.GroupId) &&
            !StudioLayers.Any(l => StringComparer.OrdinalIgnoreCase.Equals(l.GroupId, group.GroupId)))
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
            _studioSourceFormatId = null;
            _studioVariantAxes = null;
            InferStudioGroups = false;
            _undo.Clear();
            _portableProjectPath = null;
            _portableSources.Clear();
        }
        SelectedStudioLayer = null;
        StudioLayers.Clear();
        StudioGroups.Clear();
        _studio.Clear();
        ReplaceStudioBitmap(null);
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
                case StudioUndoHistory.Visibility visibility:
                    foreach (var (layer, visible) in visibility.States) layer.Visible = visible;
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
        if (InferStudioGroups) ScheduleStudioBatchSummaryRefresh();
        ScheduleStudioPreviewRefresh(immediate ? 0 : StudioRefreshCoalesceMs);
    }

    [RelayCommand(CanExecute = nameof(HasStudioLayers))]
    private void ShowAllLayers() => SetAllLayersVisible(true);

    [RelayCommand(CanExecute = nameof(HasStudioLayers))]
    private void HideAllLayers() => SetAllLayersVisible(false);

    private void SetAllLayersVisible(bool show)
    {
        var seenExclusiveGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previous = StudioLayers.Select(layer => (Layer: layer, layer.Visible)).ToArray();
        bool changed = false;
        _suppressLayerRefresh = true;
        try
        {
            foreach (var (layer, wasVisible) in previous)
            {
                bool visible = show && (!layer.MutuallyExclusive || string.IsNullOrEmpty(layer.GroupId) ||
                                        seenExclusiveGroups.Add(layer.GroupId));
                if (visible == wasVisible) continue;
                layer.Visible = visible;
                changed = true;
            }
        }
        finally { _suppressLayerRefresh = false; }
        if (!changed) return;
        RecordEdit(new StudioUndoHistory.Visibility(previous));
        BumpStudioRevision();
        if (InferStudioGroups) RefreshStudioBatchSummary();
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
            if (InferStudioGroups && args.PropertyName != nameof(StudioLayerViewModel.Opacity) &&
                args.PropertyName != nameof(StudioLayerViewModel.BlendMode))
                ScheduleStudioBatchSummaryRefresh();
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
            _studioSourceFormatId = def.SourceFormatId;
            _studioVariantAxes = def.VariantAxes;
            InferStudioGroups = def.SourceFormatId is not null || def.VariantAxes is { Count: > 0 };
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
        StudioLayers.Select(l => l.ToDefinition()).ToArray(),
        SourceFormatId: _studioSourceFormatId) { VariantAxes = _studioVariantAxes };

    private void ReindexLayers()
    {
        for (int i = 0; i < StudioLayers.Count; i++) StudioLayers[i].ZIndex = i;
    }
}
