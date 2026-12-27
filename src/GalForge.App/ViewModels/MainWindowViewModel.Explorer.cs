using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.Security;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record NavigationRequest(VfsTreeNodeViewModel Target, VfsTreeNodeViewModel? Previous,
        NavigationHistoryMode History, VfsNodeId? SelectAfter = null);

    public bool HasActiveEntryFilter => HasSearchQuery || MediaFilterIndex != 0;
    public int SelectedEntryCount => _selectedFileNodes.Count > 0 ? _selectedFileNodes.Count : SelectedFileNode is null ? 0 : 1;
    public string SelectionSummaryText => SelectedEntryCount > 0 ? $"已选 {SelectedEntryCount:N0} 项" : "";
    public string PrimaryEngineBadgeText => DetectedEngines.FirstOrDefault()?.EngineFamily ?? "";
    private int EntryIndex => SelectedFileNode is { } file ? VisibleEntries.IndexOf(file) : -1;
    public string PreviewEntryPositionText => EntryIndex is >= 0 and var i ? $"{i + 1} / {VisibleEntries.Count}" : "";
    public bool CanPreviousEntry => EntryIndex > 0;
    public bool CanNextEntry => EntryIndex is >= 0 and var i && i + 1 < VisibleEntries.Count;
    public bool CanRevealSelectedInExplorer => _vfs != null && !IsMultiSelection &&
        SelectedFileNode is { Kind: not VfsNodeKind.ArchiveEntry } && !IsInsideArchive(_committedTreeNode);

    public bool TryGetSelectedHostPath(out string path)
    {
        path = "";
        if (_vfs is null || IsMultiSelection || SelectedFileNode is not { } file ||
            file.Kind == VfsNodeKind.ArchiveEntry || IsInsideArchive(_committedTreeNode) ||
            !_allCurrentEntries.Contains(file)) return false;
        if (file.Id == _vfs.Root.Id) return TryExistingPath(OpenedRootPath, out path);
        var safe = SafePathValidator.ResolveSafeFullPath(OpenedRootPath, file.DisplayPath.TrimStart('/'));
        return safe.IsSuccess && TryExistingPath(safe.Value, out path);
    }

    public bool TryGetRecentHostPath(RecentPathEntry? entry, out string path) => TryExistingPath(entry?.FullPath, out path);

    private static bool TryExistingPath(string? value, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value)) return false;
        var safe = SafePathValidator.ValidateRootPath(value);
        if (!safe.IsSuccess || !(Directory.Exists(safe.Value) || File.Exists(safe.Value))) return false;
        path = safe.Value;
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanPreviousEntry))]
    private void PreviousEntry() { if (CanPreviousEntry) SelectRow(VisibleEntries[EntryIndex - 1]); }

    [RelayCommand(CanExecute = nameof(CanNextEntry))]
    private void NextEntry() { if (CanNextEntry) SelectRow(VisibleEntries[EntryIndex + 1]); }

    private void SelectRow(VfsNode row)
    {
        _selectedFileNodes.Clear();
        SelectedFileNode = row;
        EntryListResetRequested?.Invoke(this, row);
    }

    [RelayCommand]
    private void ResetEntryFilters()
    {
        ClearEntryFilters();
        ApplyEntryFilter();
    }

    private void ClearEntryFilters()
    {
        CancelSearchDebounce();
        _suppressSearchFilter = true;
        try { SearchQuery = ""; MediaFilterIndex = 0; }
        finally { _suppressSearchFilter = false; }
    }

    private void SetTreeSelection(VfsTreeNodeViewModel? target)
    {
        _suppressTreeSelectionLoad = true;
        try { SelectedTreeNode = target; }
        finally { _suppressTreeSelectionLoad = false; }
    }

    private Task<bool> RequestNavigation(VfsTreeNodeViewModel target,
        NavigationHistoryMode mode = NavigationHistoryMode.PushCurrent, VfsNodeId? selectAfter = null)
    {
        SetTreeSelection(target);
        var task = NavigateGuardedAsync(new(target, _committedTreeNode, mode, selectAfter));
        _ = Track(task);
        return task;
    }

    partial void OnSelectedTreeNodeChanged(VfsTreeNodeViewModel? oldValue, VfsTreeNodeViewModel? newValue)
    {
        if (_suppressTreeSelectionLoad || newValue is null || IsClosing) return;
        if (newValue.IsPlaceholder) SetTreeSelection(oldValue ?? _committedTreeNode);
        else _ = RequestNavigation(newValue);
    }

    partial void OnSelectedFileNodeChanged(VfsNode? value)
    {
        if (_suppressFileSelectionPreview || IsClosing) return;
        InvalidateActivePreview();
        if (_selectedFileNodes.Count <= 1)
        {
            _selectedFileNodes.Clear();
            if (value is not null) _selectedFileNodes.Add(value);
        }
        NotifySelectionChanged();
        if (value is not null)
        {
            var cts = new CancellationTokenSource();
            _previewCts = cts;
            long seq = Volatile.Read(ref _previewSeq);
            _ = Track(PreviewNodeGuardedAsync(value, seq, cts.Token));
        }
        else
        {
            PreviewInfo = HasOpenedRoot && CurrentFolderSummary is { } summary
                ? $"{summary.Title} · {summary.Total:N0} 项"
                : "选择左侧文件以预览";
            InspectorState = HasOpenedRoot ? InspectorState.FolderSummary : InspectorState.None;
        }
    }

    public IReadOnlyList<string> GetSelectedDisplayPaths() =>
        GetEffectiveSelectedNodes().Select(static n => n.DisplayPath).ToArray();

    public void UpdateSelectedFileNodes(IReadOnlyList<VfsNode> selected)
    {
        if (_suppressFileSelectionPreview) return;
        _selectedFileNodes.Clear();
        for (int i = 0; i < selected.Count; i++)
        {
            _selectedFileNodes.Add(selected[i]);
        }
        NotifySelectionChanged();
    }

    private List<VfsNode> GetEffectiveSelectedNodes()
    {
        if (_selectedFileNodes.Count > 0) return _selectedFileNodes;
        if (SelectedFileNode is { } single) return [single];
        return [];
    }

    private void NotifySelectionChanged()
    {
        var effective = GetEffectiveSelectedNodes();
        int extractableCount = effective.Count(static n => UiFormat.IsContainer(n) || !UiFormat.IsUnavailable(n));
        int studioImageCount = effective.Count(UiFormat.CanSendToStudio);

        ExtractSelectedButtonText = extractableCount > 1
            ? $"解包选中项 ({extractableCount})…"
            : "解包选中项…";
        SendToStudioButtonText = studioImageCount > 1
            ? $"送入立绘合成 ({studioImageCount} 张)"
            : "送入立绘合成";

        OnPropertyChanged(nameof(SelectedEntryCount));
        OnPropertyChanged(nameof(SelectionSummaryText));
        OnPropertyChanged(nameof(PreviewEntryPositionText));
        OnPropertyChanged(nameof(CanRevealSelectedInExplorer));
        OnPropertyChanged(nameof(CanPreviousEntry));
        OnPropertyChanged(nameof(CanNextEntry));
        PreviousEntryCommand.NotifyCanExecuteChanged();
        NextEntryCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsMultiSelection));
        OnPropertyChanged(nameof(HasFileSelection));
        OnPropertyChanged(nameof(CanExtractSelected));
        OnPropertyChanged(nameof(CanSendSelectedToStudio));
        OnPropertyChanged(nameof(ShowInspectorActionFooter));
        OpenSelectedEntryCommand.NotifyCanExecuteChanged();
        OpenVideoExternallyCommand.NotifyCanExecuteChanged();
    }

    private bool IsInsideArchive(VfsTreeNodeViewModel? node)
    {
        for (var cur = node; cur is not null; cur = cur.Parent)
        {
            if (cur.Node.Kind == VfsNodeKind.Archive ||
                (cur.Node.Capabilities & ArchiveEntryCapabilities.NestedArchive) != 0)
            {
                return true;
            }
        }
        return false;
    }

    private VfsTreeNodeViewModel CreateTreeNode(VfsNode node, VfsTreeNodeViewModel? parent) =>
        new(node, parent, vm => Track(EnsureTreeChildrenGuardedAsync(vm)));

    private void PopulateTreeChildren(VfsTreeNodeViewModel vm, IReadOnlyList<VfsNode> children)
    {
        if (vm.IsLoaded) return;
        vm.LoadError = null;
        vm.NeedsKey = false;
        vm.Children.ReplaceAll(children.Where(UiFormat.IsContainer).Select(child => CreateTreeNode(child, vm)));
        vm.IsLoaded = true;
    }

    private async Task EnsureTreeChildrenGuardedAsync(VfsTreeNodeViewModel vm)
    {
        var vfs = _vfs;
        if (vfs is null || vm.IsLoaded || vm.IsLoading || IsClosing) return;
        vm.IsLoading = true;
        try
        {
            using var read = new BrowseActivity(this, _navCts?.Token ?? _lifetime.Token, vm.Node.Name);
            var res = await ListForBrowseAsync(vfs, vm.Node.Id, read);
            read.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(vfs, _vfs) || IsClosing) return;
            if (res.IsSuccess) PopulateTreeChildren(vm, res.Value);
            else MarkContainerFailure(vm, res.Error!);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(vfs, _vfs) && !vm.IsLoaded) vm.IsExpanded = false;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(vfs, _vfs))
                MarkContainerFailure(vm, DiagnosticMessage.Error(DiagnosticCode.IoError, ex.Message, vm.Node.DisplayPath));
        }
        finally
        {
            vm.IsLoading = false;
        }
    }

    private void MarkContainerFailure(VfsTreeNodeViewModel vm, DiagnosticMessage error)
    {
        AddDiagnostic(error);
        _containerFailures[vm.Node.Id.Value] = error;
        vm.ResetForRetry();
        vm.IsExpanded = false;
        vm.NeedsKey = UiFormat.IsKeyError(error);
        vm.LoadError = error.Code == DiagnosticCode.IoError
            ? DescribeReadFailure(error.Message)
            : UiFormat.LocalizeDiagnostic(error, vm.Node.Name);
        StatusText = vm.LoadError;
    }

    private async Task<bool> NavigateGuardedAsync(NavigationRequest request)
    {
        var (target, committedPrevious, _, _) = request;
        var vfs = _vfs;
        long seq = Interlocked.Increment(ref _navSeq);
        _navigationRead?.Cancel();
        using var nav = CancellationTokenSource.CreateLinkedTokenSource(_navCts?.Token ?? _lifetime.Token);
        _navigationRead = nav;
        using var read = new BrowseActivity(this, nav.Token, target.Node.Name);
        try
        {
            return await NavigateAsync(request, seq, read);
        }
        catch (OperationCanceledException)
        {
            if (seq == Volatile.Read(ref _navSeq) && ReferenceEquals(vfs, _vfs))
            {
                RestoreCommittedTreeSelection(target, committedPrevious);
                StatusText = "已取消读取，保留原列表";
            }
            return false;
        }
        catch (Exception ex)
        {
            if (seq == Volatile.Read(ref _navSeq) && ReferenceEquals(vfs, _vfs))
            {
                MarkContainerFailure(target, DiagnosticMessage.Error(DiagnosticCode.IoError, ex.Message, target.Node.DisplayPath));
                RestoreCommittedTreeSelection(target, committedPrevious);
            }
            return false;
        }
        finally
        {
            if (ReferenceEquals(_navigationRead, nav)) _navigationRead = null;
        }
    }

    private void RestoreCommittedTreeSelection(VfsTreeNodeViewModel failedTarget, VfsTreeNodeViewModel? committedPrevious)
    {
        if (committedPrevious is not null && ReferenceEquals(SelectedTreeNode, failedTarget))
        {
            _suppressTreeSelectionLoad = true;
            try { SelectedTreeNode = committedPrevious; }
            finally { _suppressTreeSelectionLoad = false; }
        }
        CanNavigateBack = _backStack.Count > 0;
        CanNavigateForward = _forwardStack.Count > 0;
    }

    private async Task<bool> NavigateAsync(NavigationRequest request, long seq, BrowseActivity read)
    {
        var (target, committedPrevious, _, selectAfter) = request;
        var vfs = _vfs;
        if (vfs is null) return false;
        // Single plain file opened directly as root (not a directory or archive): surface it as a 1-row list & preview it.
        IReadOnlyList<VfsNode> items;
        if (target.Parent is null && target.Node.Kind == VfsNodeKind.File && !UiFormat.IsContainer(target.Node))
        {
            items = [target.Node];
            selectAfter ??= target.Node.Id;
        }
        else
        {
            Result<IReadOnlyList<VfsNode>> res;
            target.IsLoading = true;
            try
            {
                res = await ListForBrowseAsync(vfs, target.Node.Id, read);
                read.Token.ThrowIfCancellationRequested();
            }
            finally
            {
                target.IsLoading = false;
            }
            if (seq != Volatile.Read(ref _navSeq) || !ReferenceEquals(vfs, _vfs)) return false;

            if (!res.IsSuccess)
            {
                MarkContainerFailure(target, res.Error!);
                RestoreCommittedTreeSelection(target, committedPrevious);
                var row = VisibleEntries.FirstOrDefault(n => n.Id == target.Node.Id);
                if (row is not null && !Equals(SelectedFileNode, row)) SelectedFileNode = row;
                else ShowContainerCard(target.Node, invalidateExisting: true);
                return false;
            }
            items = res.Value;
        }

        read.Token.ThrowIfCancellationRequested();
        return CommitNavigation(request with { SelectAfter = selectAfter }, items);
    }

    private bool CommitNavigation(NavigationRequest request, IReadOnlyList<VfsNode> items)
    {
        var (target, committedPrevious, historyMode, selectAfter) = request;
        _containerFailures.Remove(target.Node.Id.Value);
        PopulateTreeChildren(target, items);

        // Commit history mutations ONLY after navigation succeeds so failed/superseded targets never pollute stacks.
        switch (historyMode)
        {
            case NavigationHistoryMode.PushCurrent:
                if (committedPrevious is { IsPlaceholder: false } && !ReferenceEquals(committedPrevious, target))
                {
                    _backStack.Push(committedPrevious);
                    _forwardStack.Clear();
                }
                break;
            case NavigationHistoryMode.Back:
                if (_backStack.Count > 0 && ReferenceEquals(_backStack.Peek(), target))
                {
                    _backStack.Pop();
                    if (committedPrevious is { IsPlaceholder: false } && !ReferenceEquals(committedPrevious, target))
                    {
                        _forwardStack.Push(committedPrevious);
                    }
                }
                break;
            case NavigationHistoryMode.Forward:
                if (_forwardStack.Count > 0 && ReferenceEquals(_forwardStack.Peek(), target))
                {
                    _forwardStack.Pop();
                    if (committedPrevious is { IsPlaceholder: false } && !ReferenceEquals(committedPrevious, target))
                    {
                        _backStack.Push(committedPrevious);
                    }
                }
                break;
        }

        _committedTreeNode = target;
        if (target.Parent is { } p) p.IsExpanded = true;

        _allCurrentEntries.Clear();
        _allCurrentEntries.AddRange(items);
        _selectedFileNodes.Clear();
        CancelSearchDebounce();
        if (SearchQuery.Length > 0)
        {
            _suppressSearchFilter = true;
            try { SearchQuery = string.Empty; }
            finally { _suppressSearchFilter = false; }
        }
        ApplyEntryFilter();

        RebuildBreadcrumbs(target);
        CanNavigateUp = target.Parent is not null;
        CanNavigateBack = _backStack.Count > 0;
        CanNavigateForward = _forwardStack.Count > 0;
        var summary = BuildFolderSummary(target.Node, items, target.Parent is null ? OpenedRootPath : null);
        CurrentFolderSummary = summary;
        UpdateSuggestedJumpHint(target, summary);
        StatusText = $"{summary.Path} · {items.Count:N0} 项";

        if (selectAfter is { } sel)
        {
            var match = VisibleEntries.FirstOrDefault(n => n.Id == sel);
            if (match is not null)
            {
                SelectedFileNode = match;
                EntryListResetRequested?.Invoke(this, match);
                return true;
            }
        }

        EntryListResetRequested?.Invoke(this, null);
        SelectedFileNode = null;
        PreviewInfo = $"{summary.Title} · {summary.Total:N0} 项";
        InspectorState = InspectorState.FolderSummary;
        return true;
    }

    private void UpdateSuggestedJumpHint(VfsTreeNodeViewModel target, FolderSummary summary)
    {
        // When the current host folder has 0 archives/images/audio (e.g. installer root with collapsed subfolder)
        // but EngineDetector found sample archives inside a subfolder, offer a 1-click jump!
        if (target.Parent is null &&
            summary.Archives == 0 && summary.Images == 0 && summary.Audio == 0 &&
            DetectedEngines.Count > 0)
        {
            foreach (var eng in DetectedEngines)
            {
                string? sample = eng.SamplePaths.FirstOrDefault(static p => p.Contains('/'));
                if (!string.IsNullOrEmpty(sample))
                {
                    SuggestedJumpSamplePath = sample;
                    string dir = Path.GetDirectoryName(sample.Replace('/', Path.DirectorySeparatorChar))?.Replace('\\', '/') ?? sample;
                    SuggestedJumpLabel = $"检测到 {eng.EngineFamily} 资源位于子目录「{dir}」，点击直达";
                    return;
                }
            }
        }

        SuggestedJumpSamplePath = null;
        SuggestedJumpLabel = string.Empty;
    }

    [RelayCommand]
    public Task JumpToSamplePathAsync(string? relativePath) =>
        RunGuardedCommandAsync(async () =>
        {
            var vfs = _vfs;
            if (vfs is null || TreeRoots.Count == 0 || string.IsNullOrWhiteSpace(relativePath)) return;

            string[] segments = relativePath.Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0) return;

            SelectedTabIndex = 0;
            long jumpSeq = Interlocked.Increment(ref _navSeq);
            var current = TreeRoots[0];
            using var read = new BrowseActivity(this, _navCts?.Token ?? _lifetime.Token, relativePath);

            // Walk intermediate directories strictly; abort if any segment is missing so we never jump to the wrong folder.
            for (int i = 0; i < segments.Length - 1; i++)
            {
                if (!current.IsLoaded)
                {
                    var res = await ListForBrowseAsync(vfs, current.Node.Id, read);
                    if (jumpSeq != _navSeq || !ReferenceEquals(vfs, _vfs)) return;
                    if (!res.IsSuccess)
                    {
                        StatusText = $"无法展开样本目录「{segments[i]}」: {res.Error!.Message}";
                        return;
                    }
                    PopulateTreeChildren(current, res.Value);
                }
                var next = current.Children.FirstOrDefault(c =>
                    !c.IsPlaceholder && string.Equals(c.Name, segments[i], StringComparison.OrdinalIgnoreCase));
                if (next is null)
                {
                    StatusText = $"未能在目录树中定位样本：{relativePath}";
                    return;
                }
                current.IsExpanded = true;
                current = next;
            }

            // Resolve target file's VfsNodeId inside `current` so NavigateAsync selects & scrolls it into view.
            var listRes = await ListForBrowseAsync(vfs, current.Node.Id, read);
            if (jumpSeq != _navSeq || !ReferenceEquals(vfs, _vfs)) return;
            if (!listRes.IsSuccess)
            {
                StatusText = $"无法读取样本所在目录: {listRes.Error!.Message}";
                return;
            }

            string targetName = segments[^1];
            var targetNode = listRes.Value.FirstOrDefault(n =>
                string.Equals(n.Name, targetName, StringComparison.OrdinalIgnoreCase));
            ClearEntryFilters();
            SetTreeSelection(current);
            CommitNavigation(new(current, _committedTreeNode, NavigationHistoryMode.PushCurrent, targetNode?.Id), listRes.Value);
            if (targetNode is null) StatusText = $"已定位到所在目录，但未找到样本文件「{targetName}」";
        }, "定位样本路径");

    [RelayCommand]
    private Task JumpToSuggestedSampleAsync() => JumpToSamplePathAsync(SuggestedJumpSamplePath);

    [RelayCommand]
    private void SortBy(EntrySortColumn column)
    {
        if (SortColumn == column)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            _suppressSearchFilter = true;
            try
            {
                SortColumn = column;
                SortDescending = column == EntrySortColumn.Size;
            }
            finally { _suppressSearchFilter = false; }
            NotifySortHeaders();
            CancelSearchDebounce();
            ApplyEntryFilter();
        }
    }

    public async Task OpenEntryAsync(VfsNode node)
    {
        if (IsClosing || _vfs is null || _committedTreeNode is not { } current) return;
        if (!UiFormat.IsContainer(node))
        {
            bool isCurrentVideo = SelectedFileNode?.Id == node.Id && HasVideoPreview;
            if ((node.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0 || isCurrentVideo)
            {
                if (!Equals(SelectedFileNode, node)) SelectedFileNode = node;
                await Track(OpenVideoExternallyAsync(node));
                return;
            }
            if (Equals(SelectedFileNode, node))
            {
                if (HasAudioPreview)
                {
                    PlayAudioPreview();
                }
                else if (InspectorState is InspectorState.EngineInfo or InspectorState.None or InspectorState.FolderSummary)
                {
                    OnSelectedFileNodeChanged(node);
                }
                else if ((node.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0)
                {
                    Volatile.Write(ref _autoPlayPreviewSeq, Volatile.Read(ref _previewSeq));
                }
            }
            else
            {
                SelectedFileNode = node;
                Volatile.Write(ref _autoPlayPreviewSeq, Volatile.Read(ref _previewSeq));
            }
            return;
        }
        if (!current.IsLoaded) await Track(EnsureTreeChildrenGuardedAsync(current));
        if (!ReferenceEquals(current, _committedTreeNode) || IsClosing) return;
        var child = current.Children.FirstOrDefault(c => !c.IsPlaceholder && c.Node.Id == node.Id);
        if (child is null) return;
        if (_containerFailures.Remove(child.Node.Id.Value) || child.NeedsKey) child.ResetForRetry();
        current.IsExpanded = true;
        await RequestNavigation(child);
    }

    [RelayCommand(CanExecute = nameof(CanOpenSelectedEntry))]
    private Task OpenSelectedEntryAsync() =>
        SelectedFileNode is { } n ? RunGuardedCommandAsync(() => OpenEntryAsync(n), "打开条目") : Task.CompletedTask;
    private bool CanOpenSelectedEntry() => !IsMultiSelection && SelectedFileNode is { } n &&
        (UiFormat.IsContainer(n) || (!UiFormat.IsUnavailable(n) &&
            ((n.Capabilities & (ArchiveEntryCapabilities.PreviewAudio | ArchiveEntryCapabilities.PreviewVideo)) != 0 ||
             HasVideoPreview)));

    [RelayCommand(CanExecute = nameof(CanNavigateUp))]
    private void NavigateUp()
    {
        if (SelectedTreeNode?.Parent is not { } parent) return;
        _ = RequestNavigation(parent, selectAfter: SelectedTreeNode.Node.Id);
    }

    [RelayCommand(CanExecute = nameof(CanNavigateBack))]
    private void NavigateBack()
    {
        if (_backStack.Count == 0) return;
        var target = _backStack.Peek();
        _ = RequestNavigation(target, NavigationHistoryMode.Back);
    }

    [RelayCommand(CanExecute = nameof(CanNavigateForward))]
    private void NavigateForward()
    {
        if (_forwardStack.Count == 0) return;
        var target = _forwardStack.Peek();
        _ = RequestNavigation(target, NavigationHistoryMode.Forward);
    }

    [RelayCommand(CanExecute = nameof(CanOpenRoot))]
    private Task RefreshCurrentFolderAsync() =>
        RunGuardedCommandAsync(async () =>
        {
            if (!CanOpenRoot) return;
            var vfs = _vfs;
            if (vfs is null || SelectedTreeNode is not { IsPlaceholder: false } current) return;
            using (var read = new BrowseActivity(this, _navCts?.Token ?? _lifetime.Token, current.Node.Name))
            {
                await vfs.InvalidateArchiveAsync(current.Node.Id, read.Token);
            }
            if (!ReferenceEquals(vfs, _vfs) || !ReferenceEquals(SelectedTreeNode, current)) return;
            PruneHistoryDescendantsOf(current);
            _containerFailures.Remove(current.Node.Id.Value);
            current.ResetForRetry();
            bool ok = await RequestNavigation(current, NavigationHistoryMode.None);
            if (!ok && ReferenceEquals(vfs, _vfs) && ReferenceEquals(SelectedTreeNode, current))
            {
                // Avoid leaving invalidated VFS rows clickable after a failed refresh.
                ResetVisibleEntriesState("刷新失败，请点击刷新重试或返回上级目录");
            }
        }, "刷新当前目录");

    private void PruneHistoryDescendantsOf(VfsTreeNodeViewModel ancestor)
    {
        PruneStack(_backStack, ancestor);
        PruneStack(_forwardStack, ancestor);
        CanNavigateBack = _backStack.Count > 0;
        CanNavigateForward = _forwardStack.Count > 0;

        static void PruneStack(Stack<VfsTreeNodeViewModel> stack, VfsTreeNodeViewModel root)
        {
            if (stack.Count == 0) return;
            var kept = new List<VfsTreeNodeViewModel>(stack.Count);
            while (stack.Count > 0)
            {
                var item = stack.Pop();
                if (!IsStrictDescendantOf(item, root)) kept.Add(item);
            }
            for (int i = kept.Count - 1; i >= 0; i--) stack.Push(kept[i]);
        }

        static bool IsStrictDescendantOf(VfsTreeNodeViewModel node, VfsTreeNodeViewModel ancestor)
        {
            for (var p = node.Parent; p is not null; p = p.Parent)
            {
                if (ReferenceEquals(p, ancestor)) return true;
            }
            return false;
        }
    }

    [RelayCommand]
    private void ClearSearch()
    {
        CancelSearchDebounce();
        if (SearchQuery.Length > 0)
        {
            SearchQuery = string.Empty;
        }
    }

    [RelayCommand]
    private void NavigateToBreadcrumb(BreadcrumbSegment? seg)
    {
        if (seg is not null && !ReferenceEquals(seg.Node, SelectedTreeNode)) SelectedTreeNode = seg.Node;
    }

    private void RebuildBreadcrumbs(VfsTreeNodeViewModel target)
    {
        var chain = new List<VfsTreeNodeViewModel>();
        for (var n = target; n is not null; n = n.Parent) chain.Add(n);
        chain.Reverse();
        Breadcrumbs.Clear();
        for (int i = 0; i < chain.Count; i++)
        {
            Breadcrumbs.Add(new(chain[i], i == 0 && RootLabel.Length > 0 ? RootLabel : chain[i].Name, i == chain.Count - 1));
        }
    }

    private static FolderSummary BuildFolderSummary(VfsNode folder, IReadOnlyList<VfsNode> items, string? openedRootPath)
    {
        int dirs = 0, arch = 0, prot = 0, img = 0, aud = 0, vid = 0, txt = 0, other = 0;
        long total = 0;
        for (int i = 0; i < items.Count; i++)
        {
            var n = items[i];
            total += n.Size ?? 0;
            if (n.Kind == VfsNodeKind.Directory) dirs++;
            else if (UiFormat.IsContainer(n))
            {
                arch++;
                if (UiFormat.IsProtected(n)) prot++;
            }
            else if ((n.Capabilities & ArchiveEntryCapabilities.PreviewImage) != 0) img++;
            else if ((n.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0) aud++;
            else if ((n.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0) vid++;
            else if ((n.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0) txt++;
            else other++;
        }
        return new(folder.Name, UiFormat.FolderPath(folder, openedRootPath), items.Count, dirs, arch, prot, img, aud, vid, txt, other, UiFormat.Size(total));
    }

    private void ResetVisibleEntriesState(string emptyText = "此目录为空")
    {
        _allCurrentEntries.Clear();
        VisibleEntries.Clear();
        _selectedFileNodes.Clear();
        _suppressFileSelectionPreview = true;
        try { SelectedFileNode = null; }
        finally { _suppressFileSelectionPreview = false; }
        HasVisibleEntries = false;
        HasExtractableEntries = false;
        FilterAllLabel = "全部";
        FilterImageLabel = "图像";
        FilterAudioLabel = "音频";
        FilterVideoLabel = "视频";
        FilterTextLabel = "文本/脚本";
        FilterSpriteLabel = "立绘元数据";
        FilterArchiveLabel = "封包";
        ExtractListButtonText = "解包当前列表";
        EntryCountText = string.Empty;
        EntryEmptyText = emptyText;
        NotifySelectionChanged();
    }

    private void PromoteDetectedVideoCapability(VfsNode node)
    {
        if ((node.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0) return;
        var promoted = node with
        {
            Capabilities = node.Capabilities | ArchiveEntryCapabilities.PreviewVideo
        };
        for (int i = 0; i < _allCurrentEntries.Count; i++)
        {
            if (_allCurrentEntries[i].Id == node.Id) _allCurrentEntries[i] = promoted;
        }
        ApplyEntryFilter();
        if (_committedTreeNode is { } current)
        {
            CurrentFolderSummary = BuildFolderSummary(
                current.Node,
                _allCurrentEntries,
                current.Parent is null ? OpenedRootPath : null);
        }
    }

    private void ResetRootState()
    {
        Interlocked.Increment(ref _navSeq);
        _navCts?.Cancel();
        _navCts?.Dispose();
        _navCts = null;
        _lastOpenedRoot = null;
        OpenedRootPath = RootLabel = "";
        InspectionSummary = "尚未打开游戏目录或压缩包";
        IsEngineBannerExpanded = false;
        _suppressTreeSelectionLoad = true;
        try
        {
            SelectedTreeNode = null;
            TreeRoots.Clear();
        }
        finally
        {
            _suppressTreeSelectionLoad = false;
        }
        _committedTreeNode = null;

        DetectedEngines.Clear();
        _backStack.Clear();
        _forwardStack.Clear();
        _containerFailures.Clear();
        Breadcrumbs.Clear();
        CanNavigateBack = false;
        CanNavigateForward = false;
        CanNavigateUp = false;
        HasOpenedRoot = false;
        DiscoveredPlaintextKey = null;
        SuggestedJumpSamplePath = null;
        SuggestedJumpLabel = string.Empty;
        InvalidateRuntimeKeyState();
        ActiveProtectionHint = null;
        SelectedEngine = null;
        CurrentFolderSummary = null;
        _pendingKeyRetry = null;
        HasPendingKeyRetry = false;
        SelectedKeyScheme = null;
        ResetKeyForm();

        ClearEntryFilters();
        ResetVisibleEntriesState();
        InvalidateActivePreview();
        PreviewInfo = "选择左侧文件以预览";
        InspectorState = InspectorState.None;
    }

    [RelayCommand(CanExecute = nameof(CanOpenRoot))]
    private async Task CloseRootAsync()
    {
        if (!CanOpenRoot) return;
        var previous = Interlocked.Exchange(ref _vfs, null);
        ResetRootState();
        SelectedTabIndex = 0;
        StatusText = "就绪 — 拖入游戏目录或资源包开始浏览";
        if (previous is not null) await Track(DisposeVfsAsync(previous));
    }

    public Task<bool> OpenPathAsync(string path, bool switchToExplorer = true) =>
        OpenRootCoreAsync(path, switchToExplorer, quick: true);

    private async Task<bool> OpenRootCoreAsync(string path, bool switchToExplorer, bool quick)
    {
        if (!CanOpenRoot || string.IsNullOrWhiteSpace(path)) return false;
        CancelReads();
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        using var read = new BrowseActivity(this, cts.Token, path);
        var ct = read.Token;
        VirtualFileSystem? staged = null;
        StatusText = $"正在打开：{path}";
        try
        {
            var ctx = await WaitForReadAsync(Task.Run(() => BuildContext(path, ct, read), ct), ct);
            var opened = await WaitForReadAsync(
                VirtualFileSystem.OpenPathAsync(path, _registry, ctx, quickBrowse: quick).AsTask(), ct,
                static late => late.IsSuccess ? DisposeVfsAsync(late.Value) : Task.CompletedTask);
            if (!opened.IsSuccess)
            {
                AddDiagnostic(opened.Error!);
                StatusText = opened.Error!.Code == DiagnosticCode.IoError
                    ? DescribeReadFailure(opened.Error.Message) : $"打开失败：{opened.Error.Message}";
                return false;
            }

            staged = opened.Value;
            ct.ThrowIfCancellationRequested();
            var root = CreateTreeNode(staged.Root, null);
            IReadOnlyList<VfsNode> items;
            VfsNodeId? select = null;
            if (root.Node.Kind == VfsNodeKind.File && !UiFormat.IsContainer(root.Node))
            {
                items = [root.Node];
                select = root.Node.Id;
            }
            else
            {
                var listing = await WaitForReadAsync(staged.ListChildrenAsync(root.Node.Id, ctx).AsTask(), ct);
                ct.ThrowIfCancellationRequested();
                if (!listing.IsSuccess)
                {
                    AddDiagnostic(listing.Error!);
                    StatusText = listing.Error!.Code == DiagnosticCode.IoError
                        ? DescribeReadFailure(listing.Error.Message) : $"打开失败：{listing.Error.Message}";
                    return false;
                }
                items = listing.Value;
            }

            var reportRes = quick ? default : await WaitForReadAsync(_detector.InspectDirectoryAsync(path, ctx).AsTask(), ct);
            var discovered = await WaitForReadAsync(Task.Run(() => PlaintextConfigKeyDetector.TryScanGameFolder(path), ct), ct);
            ct.ThrowIfCancellationRequested();
            if (IsClosing || opSeq != Volatile.Read(ref _busyOpSeq)) return false;

            // Commit only after every cancellable step, without yielding between session and UI updates.
            var previous = _vfs;
            ResetRootState();
            _vfs = staged;
            staged = null;
            _navCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            if (previous is not null) _ = Track(Task.Run(() => DisposeVfsAsync(previous)));
            _lastOpenedRoot = path;
            OpenedRootPath = path;
            RootLabel = _vfs.RootLabel;
            HasOpenedRoot = true;
            if (switchToExplorer) SelectedTabIndex = 0;
            if (quick) InspectionSummary = "快速浏览 · 正在抽样识别…";
            else ApplyInspection(reportRes, quick: false);

            TreeRoots.Add(root);
            SetTreeSelection(root);
            CommitNavigation(new(root, null, NavigationHistoryMode.None, select), items);
            root.IsExpanded = true;
            if (discovered is not null)
            {
                var currentKeys = ctx.Keys;
                bool exists = currentKeys.TryGetValue(discovered.EngineId, discovered.KeyName, out _) ||
                              currentKeys.TryGetValue(discovered.EngineFamily, discovered.KeyName, out _);
                if (!exists)
                {
                    DiscoveredPlaintextKey = discovered;
                }
            }
            StatusText = $"已打开: {RootLabel}";
            var recent = new RecentPathEntry(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
                root.Node.Kind == VfsNodeKind.Directory, DateTimeOffset.UtcNow);
            RecentPaths.ReplaceAll(RecentPaths.Prepend(recent).DistinctBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase)
                .Take(RecentPathsStore.MaxEntries).ToArray());
            if (quick) _ = Track(SampleAfterOpenAsync(path, _vfs, _navCts.Token));
            _ = Track(AddRecentAsync(recent, _lifetime.Token));
            return true;
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "操作已取消";
            return false;
        }
        catch (Exception ex)
        {
            if (!IsClosing) ReportError(ex is IOException ? DescribeReadFailure(ex.Message) : $"打开失败：{ex.Message}");
            return false;
        }
        finally
        {
            if (staged is not null)
            {
                var abandoned = staged;
                _ = Task.Run(() => DisposeVfsAsync(abandoned));
            }
            EndBusyOperation(opSeq, cts);
        }
    }

    private async Task AddRecentAsync(RecentPathEntry entry, CancellationToken ct)
    {
        long revision = ++_recentRevision;
        var recent = await _recentStore.RecordOpenedAsync(entry, ct);
        if (!ct.IsCancellationRequested && revision == _recentRevision && recent.Count > 0)
            RecentPaths.ReplaceAll(recent);
    }

    private void CancelSearchDebounce()
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = null;
    }

    private void ScheduleDebouncedFilter(string value)
    {
        CancelSearchDebounce();
        if (string.IsNullOrEmpty(value) || _allCurrentEntries.Count <= 250)
        {
            ApplyEntryFilter();
            return;
        }

        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = Track(RunDebouncedFilterAsync(cts.Token));
    }

    private async Task RunDebouncedFilterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(SearchDebounceMs, ct);
            if (!ct.IsCancellationRequested) ApplyEntryFilter();
        }
        catch (OperationCanceledException) { }
    }

    private void ApplyEntryFilter()
    {
        string q = SearchQuery.Trim();
        int filter = MediaFilterIndex;
        var filtered = new List<VfsNode>(_allCurrentEntries.Count);

        int cAll = 0, cImg = 0, cAud = 0, cVid = 0, cTxt = 0, cSpr = 0, cArch = 0;
        int extractable = 0;

        for (int i = 0; i < _allCurrentEntries.Count; i++)
        {
            var n = _allCurrentEntries[i];
            if (q.Length > 0 && !n.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !n.DisplayPath.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            cAll++;
            bool isImg = (n.Capabilities & ArchiveEntryCapabilities.PreviewImage) != 0;
            bool isAud = (n.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0;
            bool isVid = (n.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0;
            bool isTxt = (n.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0;
            bool isSpr = (n.Capabilities & ArchiveEntryCapabilities.SpriteMetadata) != 0;
            bool isArch = n.Kind == VfsNodeKind.Archive || (n.Capabilities & ArchiveEntryCapabilities.NestedArchive) != 0;

            if (isImg) cImg++;
            if (isAud) cAud++;
            if (isVid) cVid++;
            if (isTxt) cTxt++;
            if (isSpr) cSpr++;
            if (isArch) cArch++;

            bool match = filter switch
            {
                1 => isImg,
                2 => isAud,
                3 => isVid,
                4 => isTxt,
                5 => isSpr,
                6 => isArch,
                _ => true
            };
            if (!match) continue;

            filtered.Add(n);
            if (UiFormat.IsListExportable(n))
            {
                extractable++;
            }
        }

        SortEntries(filtered);

        FilterAllLabel = $"全部 ({cAll:N0})";
        FilterImageLabel = $"图像 ({cImg:N0})";
        FilterAudioLabel = $"音频 ({cAud:N0})";
        FilterVideoLabel = $"视频 ({cVid:N0})";
        FilterTextLabel = $"文本/脚本 ({cTxt:N0})";
        FilterSpriteLabel = $"立绘元数据 ({cSpr:N0})";
        FilterArchiveLabel = $"封包 ({cArch:N0})";

        // A collection reset can synchronously clear the bound ListBox selection.
        var previous = SelectedFileNode;
        var selectedIds = GetEffectiveSelectedNodes().Select(n => n.Id).ToHashSet();
        var retained = filtered.Where(n => selectedIds.Contains(n.Id)).ToList();
        var primary = retained.FirstOrDefault(n => n.Id == previous?.Id) ?? retained.FirstOrDefault();
        _suppressFileSelectionPreview = true;
        try
        {
            VisibleEntries.ReplaceAll(filtered);
            _selectedFileNodes.Clear();
            _selectedFileNodes.AddRange(retained);
            SelectedFileNode = primary;
        }
        finally { _suppressFileSelectionPreview = false; }
        if (previous?.Id != primary?.Id) OnSelectedFileNodeChanged(primary);
        else NotifySelectionChanged();

        bool inArchive = IsInsideArchive(_committedTreeNode);
        HasVisibleEntries = filtered.Count > 0;
        HasExtractableEntries = extractable > 0;
        ExtractListButtonText = UiFormat.ExtractListLabel(extractable, inArchive);
        string countSuffix = UiFormat.ExtractCountLabel(extractable, inArchive);
        EntryCountText = filtered.Count == _allCurrentEntries.Count
            ? $"{_allCurrentEntries.Count:N0} 项 · {countSuffix}"
            : $"显示 {filtered.Count:N0} / {_allCurrentEntries.Count:N0} 项 · {countSuffix}";
        EntryEmptyText = _allCurrentEntries.Count == 0 ? "此目录为空"
            : q.Length > 0 ? $"没有匹配「{q}」的文件" : "当前筛选条件下没有文件";
    }

    private void SortEntries(List<VfsNode> items)
    {
        if (items.Count <= 1) return;
        int dir = SortDescending ? -1 : 1;
        items.Sort((a, b) =>
        {
            // Keep directories pinned on top for natural file-manager ergonomics.
            int rankA = a.Kind == VfsNodeKind.Directory ? 0 : 1;
            int rankB = b.Kind == VfsNodeKind.Directory ? 0 : 1;
            if (rankA != rankB) return rankA.CompareTo(rankB);

            int cmp = SortColumn switch
            {
                EntrySortColumn.Size => (a.Size ?? -1L).CompareTo(b.Size ?? -1L),
                EntrySortColumn.Type => StringComparer.OrdinalIgnoreCase.Compare(UiFormat.KindLabel(a), UiFormat.KindLabel(b)),
                _ => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name)
            };
            if (cmp != 0) return cmp * dir;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.DisplayPath, b.DisplayPath);
            return (cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.DisplayPath, b.DisplayPath)) * dir;
        });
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

    private Task<ExtractionSummary> ExtractOnWorkerAsync(VirtualFileSystem vfs, IReadOnlyList<VfsNode> files,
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

    public async Task ExtractSelectedAsync(string outputDir)
    {
        var vfs = _vfs;
        var selected = GetEffectiveSelectedNodes().ToArray();
        if (!CanOpenRoot || vfs is null || selected.Length == 0) return;

        bool hasContainer = selected.Any(UiFormat.IsContainer);
        long opSeq = BeginBusyOperation(indeterminate: hasContainer, out var cts);
        var progress = ExtractionProgress(opSeq);
        try
        {
            var path = _lastOpenedRoot;
            bool decode = DecodeImagesOnExtract, includeArchives = ExtractIncludeArchives;
            var ctx = await Task.Run(() => BuildContext(path, cts.Token, progress), cts.Token);
            var files = new List<VfsNode>();
            var seenIds = new HashSet<VfsNodeId>();
            var models = new ModelSelection();

            foreach (var sel in selected)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (!UiFormat.IsContainer(sel))
                {
                    if (!UiFormat.IsUnavailable(sel) && seenIds.Add(sel.Id))
                    {
                        files.Add(sel);
                    }
                    continue;
                }

                StatusText = $"正在收集「{sel.Name}」中的文件…";
                var collected = await CollectExtractableAsync(vfs, sel, includeArchives, ctx);
                foreach (var c in collected)
                {
                    if (seenIds.Add(c.Id) && (selected.Length == 1 || models.Include(sel, c))) files.Add(c);
                }
            }

            cts.Token.ThrowIfCancellationRequested();
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            if (files.Count == 0)
            {
                StatusText = "没有可解包的文件";
                return;
            }
            IsProgressIndeterminate = false;
            var summary = await ExtractOnWorkerAsync(vfs, files, outputDir, ctx, decode);
            progress.Complete();
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            AddDiagnostics(summary.Diagnostics);
            StatusText = $"解包完成: 成功 {summary.Succeeded:N0}, 失败 {summary.Failed:N0}";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            progress.Complete();
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "解包已取消";
        }
        finally
        {
            progress.Complete();
            EndBusyOperation(opSeq, cts);
        }
    }

    private async Task<List<VfsNode>> CollectExtractableAsync(
        VirtualFileSystem vfs,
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
            var (node, dd, ad) = queue.Dequeue();
            var res = await WaitForReadAsync(vfs.ListChildrenAsync(node.Id, ctx).AsTask(), ctx.CancellationToken);
            ctx.CancellationToken.ThrowIfCancellationRequested();
            if (!res.IsSuccess)
            {
                collectedDiagnostics.Add(res.Error!);
                if (UiFormat.IsKeyError(res.Error!)) skippedProtected++;
                continue;
            }
            foreach (var c in res.Value)
            {
                if (c.Kind == VfsNodeKind.Directory)
                {
                    if (dd < MaxCollectDirectoryDepth) queue.Enqueue((c, dd + 1, ad));
                    continue;
                }
                if (UiFormat.IsContainer(c) && !c.IsCompanionGroup && includeArchives && ad < ctx.Limits.MaxNestingDepth)
                {
                    queue.Enqueue((c, dd, ad + 1));
                    continue;
                }
                if (UiFormat.IsUnavailable(c))
                {
                    skippedUnavailable++;
                    continue;
                }
                result.Add(c);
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

    public async Task ExtractCurrentListAsync(string outputDir)
    {
        var vfs = _vfs;
        if (!CanOpenRoot || vfs is null || VisibleEntries.Count == 0) return;
        var files = VisibleEntries.Where(UiFormat.IsListExportable).ToArray();
        if (files.Length == 0) return;

        long opSeq = BeginBusyOperation(indeterminate: false, out var cts);
        var progress = ExtractionProgress(opSeq);

        try
        {
            var path = _lastOpenedRoot;
            bool decode = DecodeImagesOnExtract;
            var ctx = await Task.Run(() => BuildContext(path, cts.Token, progress), cts.Token);
            var summary = await ExtractOnWorkerAsync(vfs, files, outputDir, ctx, decode);
            progress.Complete();
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            AddDiagnostics(summary.Diagnostics);
            StatusText = $"解包完成: 成功 {summary.Succeeded:N0}, 失败 {summary.Failed:N0}";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            progress.Complete();
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "解包已取消";
        }
        finally
        {
            progress.Complete();
            EndBusyOperation(opSeq, cts);
        }
    }
}
