using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Audio;
using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.Security;
using GalForge.Studio;
using SkiaSharp;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly FormatRegistry _registry;
    private readonly EngineDetector _detector;
    private readonly ExtractionOrchestrator _extractor;
    private readonly IExtractionService _extractionService;
    private readonly IExternalToolRunner _externalToolRunner;
    private readonly ISchemeCatalog _catalog;
    private readonly ISpriteCompositor _compositor;
    private readonly ListDiagnosticSink _diagSink = new();

    private VirtualFileSystem? _vfs;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _previewCts;
    private long _previewSeq;
    private long _autoPlayPreviewSeq;
    private string? _lastOpenedRoot;
    private readonly StudioSessionManager _studio = new();
    private readonly SemaphoreSlim _studioSaveGate = new(1, 1);
    private bool _suppressLayerRefresh;
    private bool _suppressTreeSelectionLoad;
    private readonly AudioPreviewService _audioPlayer = new();
    private byte[]? _currentAudioBytes;
    private string? _currentAudioExt;
    public string CurrentAudioSuggestedExtension => _currentAudioExt ?? ".ogg";
    public string CurrentAudioBaseName => Path.GetFileNameWithoutExtension(SelectedFileNode?.Name ?? "audio");

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ThemeLabel))] private bool _isDarkTheme = true;
    public string ThemeLabel => IsDarkTheme ? "暗色" : "亮色";
    [ObservableProperty] private bool _isDragOver;
    [ObservableProperty] private bool _hasOpenedRoot;
    [ObservableProperty] private string _rootLabel = string.Empty;
    [ObservableProperty] private string _openedRootPath = string.Empty;
    [ObservableProperty] private string _statusText = "就绪 — 拖入游戏目录或资源包开始浏览";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _isBusy;

    // Explorer navigation & list chrome
    private long _navSeq;
    private bool _suppressHistory;
    private VfsNodeId? _selectAfterNavigate;
    private readonly Stack<VfsTreeNodeViewModel> _backStack = new();
    private readonly Dictionary<string, DiagnosticMessage> _containerFailures = new(StringComparer.Ordinal);
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; } = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NavigateUpCommand))] private bool _canNavigateUp;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NavigateBackCommand))] private bool _canNavigateBack;
    [ObservableProperty] private string _entryCountText = string.Empty;
    [ObservableProperty] private string _entryEmptyText = "此目录为空";
    [ObservableProperty] private bool _hasVisibleEntries;
    [ObservableProperty] private bool _hasExtractableEntries;
    [ObservableProperty] private string _extractListButtonText = "解包当前列表";
    [ObservableProperty] private bool _extractIncludeArchives = true;
    public bool HasSelection => SelectedFileNode is not null;
    public bool HasFileSelection => SelectedFileNode is { } n && !UiFormat.IsContainer(n);

    // Explorer & Inspector state
    [ObservableProperty] private string _inspectionSummary = "尚未打开游戏目录或压缩包";
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _mediaFilterIndex;
    [ObservableProperty] private VfsTreeNodeViewModel? _selectedTreeNode;
    [ObservableProperty] private VfsNode? _selectedFileNode;
    [ObservableProperty] private Bitmap? _previewBitmap;
    [ObservableProperty] private string _previewText = string.Empty;
    [ObservableProperty] private string _previewInfo = "选择左侧文件以预览";
    [ObservableProperty] private bool _decodeImagesOnExtract = true;
    [ObservableProperty] private bool _hasAudioPreview;
    [ObservableProperty] private string _audioStatus = string.Empty;
    [ObservableProperty] private InspectorState _inspectorState = InspectorState.None;
    [ObservableProperty] private ProtectionHint? _activeProtectionHint;
    [ObservableProperty] private FolderSummary? _currentFolderSummary;
    [ObservableProperty] private EngineInspectionItem? _selectedEngine;
    [ObservableProperty] private bool _previewFitToPane = true;
    [ObservableProperty] private bool _previewCheckerboard = true;
    [ObservableProperty] private bool _previewTruncated;
    [ObservableProperty] private string _previewHex = string.Empty;
    [ObservableProperty] private string? _previewNote;
    [ObservableProperty] private string _previewErrorText = string.Empty;

    public ObservableCollection<VfsTreeNodeViewModel> TreeRoots { get; } = [];
    public ObservableCollection<VfsNode> VisibleEntries { get; } = [];
    private readonly List<VfsNode> _allCurrentEntries = [];
    public ObservableCollection<EngineInspectionItem> DetectedEngines { get; } = [];

    // Sprite Studio state
    [ObservableProperty] private string _studioTitle = "未加载立绘项目";
    [ObservableProperty] private int _studioCanvasWidth = 1024;
    [ObservableProperty] private int _studioCanvasHeight = 1024;
    [ObservableProperty] private Bitmap? _studioPreviewBitmap;
    [ObservableProperty] private StudioLayerViewModel? _selectedStudioLayer;
    [ObservableProperty] private bool _trimOnExport = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StudioZoomText))] private double _studioZoom = 1.0;
    public string StudioZoomText => $"{StudioZoom * 100:0}%";
    [ObservableProperty] private bool _studioFitToView = true;
    [ObservableProperty] private bool _showCheckerboard = true;
    public bool HasStudioLayers => StudioLayers.Count > 0;
    [ObservableProperty] private string _studioHint = "可从资源浏览器点击「送入立绘合成」，或导入 PNG 图层 / 目录(智能分组)";
    [ObservableProperty] private string _batchTemplate = "{name}_{index:D4}.png";
    [ObservableProperty] private bool _hasPendingAlign;
    [ObservableProperty] private string _alignResultText = string.Empty;
    private (StudioLayerViewModel Layer, int PrevX, int PrevY, int NewX, int NewY)? _pendingAlign;
    public IReadOnlyList<SpriteBlendMode> BlendModes { get; } = Enum.GetValues<SpriteBlendMode>();
    public ObservableCollection<StudioLayerViewModel> StudioLayers { get; } = [];
    public ObservableCollection<SpriteGroupDefinition> StudioGroups { get; } = [];

    // Schemes & Keys state
    public ObservableCollection<SchemeCatalogEntry> BuiltInSchemes { get; } = [];
    public ObservableCollection<SchemeCatalogEntry> KeyedSchemes { get; } = [];
    public ObservableCollection<UserKeyOverride> UserOverrides { get; } = [];
    public bool HasUserOverrides => UserOverrides.Count > 0;
    [ObservableProperty] private SchemeCatalogEntry? _selectedKeyScheme;
    [ObservableProperty] private string _keyFormContext = string.Empty;
    [ObservableProperty] private string _keyFormatHint = string.Empty;
    [ObservableProperty] private string _selectedKeyGuide = string.Empty;
    private string? _keyFormatHintRaw;
    [ObservableProperty] private string? _keyValidationError;
    [ObservableProperty] private bool _revealKeyPassword;
    [ObservableProperty] private bool _hasPendingKeyRetry;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDiscoveredPlaintextKey), nameof(DiscoveredPlaintextKeySummary))]
    private DiscoveredPlaintextKey? _discoveredPlaintextKey;
    public bool HasDiscoveredPlaintextKey => DiscoveredPlaintextKey is not null;
    public string DiscoveredPlaintextKeySummary => DiscoveredPlaintextKey is { } k
        ? $"在 {k.RelativePath} 中检测到 {k.EngineFamily} 明文密钥配置（{k.KeyName}），可一键导入到本地密钥库。"
        : string.Empty;
    private VfsNodeId? _pendingKeyRetry;
    public event EventHandler? KeyEntryFocusRequested;
    [ObservableProperty] private string _newOverrideLabel = string.Empty;
    [ObservableProperty] private string _newOverrideEngineId = "archive.catsystem2.int";
    [ObservableProperty] private string _newOverrideFolderMatch = string.Empty;
    [ObservableProperty] private string _newOverrideKeyName = "v_code2";
    [ObservableProperty] private string _newOverrideKeyValue = string.Empty;

    // External Tools state (disabled by default)
    [ObservableProperty] private bool _vgmstreamEnabled;
    [ObservableProperty] private string _vgmstreamPath = string.Empty;
    [ObservableProperty] private string _vgmstreamArgs = "-o {output_file} {input}";
    [ObservableProperty] private string _externalToolsNote = "默认禁用外部工具。仅在用户显式启用并指定可信可执行文件路径时才会调用。";

    // Diagnostics state
    public ObservableCollection<DiagnosticMessage> Diagnostics { get; } = [];
    [ObservableProperty] private int _errorCount;
    [ObservableProperty] private int _warningCount;
    public bool HasDiagnostics => Diagnostics.Count > 0;
    public bool HasWarningsOrErrors => ErrorCount + WarningCount > 0;
    public string DiagnosticsBadgeText => ErrorCount > 0 ? $"{ErrorCount} 错误" : $"{WarningCount} 警告";

    public MainWindowViewModel(
        FormatRegistry registry,
        EngineDetector detector,
        ExtractionOrchestrator extractor,
        IExtractionService extractionService,
        IExternalToolRunner externalToolRunner,
        ISchemeCatalog catalog,
        ISpriteCompositor compositor)
    {
        _registry = registry;
        _detector = detector;
        _extractor = extractor;
        _extractionService = extractionService;
        _externalToolRunner = externalToolRunner;
        _catalog = catalog;
        _compositor = compositor;
        StudioLayers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasStudioLayers));
        Diagnostics.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasDiagnostics));
        UserOverrides.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasUserOverrides));
    }

    public async Task InitializeAsync()
    {
        await _catalog.ReloadAsync();
        RefreshCatalogCollections();
    }

    public void ReportError(string message, bool isWarning = false)
    {
        StatusText = message;
        AddDiagnostic(isWarning
            ? DiagnosticMessage.Warn(DiagnosticCode.IoError, message)
            : DiagnosticMessage.Error(DiagnosticCode.IoError, message));
    }

    partial void OnSearchQueryChanged(string value) => ApplyEntryFilter();
    partial void OnMediaFilterIndexChanged(int value) => ApplyEntryFilter();
    partial void OnStudioTitleChanged(string value) => BumpStudioRevision();
    partial void OnStudioCanvasWidthChanged(int value) => BumpStudioRevision();
    partial void OnStudioCanvasHeightChanged(int value) => BumpStudioRevision();

    private void BumpStudioRevision() => _studio.BumpRevision();

    partial void OnSelectedTreeNodeChanged(VfsTreeNodeViewModel? oldValue, VfsTreeNodeViewModel? newValue)
    {
        if (_suppressTreeSelectionLoad || newValue is null || newValue.IsPlaceholder) return;
        bool push = !_suppressHistory && oldValue is { IsPlaceholder: false } && !ReferenceEquals(oldValue, newValue);
        _ = NavigateGuardedAsync(newValue, oldValue, push);
    }

    partial void OnSelectedFileNodeChanged(VfsNode? value)
    {
        Interlocked.Increment(ref _previewSeq);
        Volatile.Write(ref _autoPlayPreviewSeq, 0);
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasFileSelection));
        OpenSelectedEntryCommand.NotifyCanExecuteChanged();
        if (value is not null)
        {
            var cts = new CancellationTokenSource();
            _previewCts = cts;
            long seq = Volatile.Read(ref _previewSeq);
            _ = PreviewNodeGuardedAsync(value, seq, cts.Token);
        }
        else
        {
            ResetPreviewMedia();
            InspectorState = HasOpenedRoot ? InspectorState.FolderSummary : InspectorState.None;
        }
    }

    private VfsTreeNodeViewModel CreateTreeNode(VfsNode node, VfsTreeNodeViewModel? parent) =>
        new(node, parent, EnsureTreeChildrenGuardedAsync);

    private void PopulateTreeChildren(VfsTreeNodeViewModel vm, IReadOnlyList<VfsNode> children)
    {
        if (vm.IsLoaded) return;
        vm.Children.Clear();
        foreach (var c in children.Where(UiFormat.IsContainer))
        {
            vm.Children.Add(CreateTreeNode(c, vm));
        }
        vm.IsLoaded = true;
    }

    private async Task EnsureTreeChildrenGuardedAsync(VfsTreeNodeViewModel vm)
    {
        if (_vfs is null || vm.IsLoaded || vm.IsLoading) return;
        vm.IsLoading = true;
        try
        {
            var ctx = BuildContext(_lastOpenedRoot, _activeCts?.Token ?? CancellationToken.None);
            var res = await _vfs.ListChildrenAsync(vm.Node.Id, ctx);
            if (res.IsSuccess) PopulateTreeChildren(vm, res.Value);
            else MarkContainerFailure(vm, res.Error!);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ReportError($"展开目录失败: {ex.Message}");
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
        vm.Children.Clear();
        vm.IsExpanded = false;
        vm.NeedsKey = UiFormat.IsKeyError(error);
        vm.LoadError = UiFormat.LocalizeDiagnostic(error, vm.Node.Name);
        StatusText = vm.LoadError;
    }

    private async Task NavigateGuardedAsync(VfsTreeNodeViewModel target, VfsTreeNodeViewModel? previous, bool push)
    {
        try
        {
            await NavigateAsync(target, previous, push);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ReportError($"打开目录失败: {ex.Message}");
        }
    }

    private async Task NavigateAsync(VfsTreeNodeViewModel target, VfsTreeNodeViewModel? previous, bool pushHistory)
    {
        if (_vfs is null) return;
        long seq = Interlocked.Increment(ref _navSeq);
        var ctx = BuildContext(_lastOpenedRoot, _activeCts?.Token ?? CancellationToken.None);
        Result<IReadOnlyList<VfsNode>> res;
        target.IsLoading = true;
        try
        {
            res = await _vfs.ListChildrenAsync(target.Node.Id, ctx);
        }
        finally
        {
            target.IsLoading = false;
        }
        if (seq != Volatile.Read(ref _navSeq)) return;

        if (!res.IsSuccess)
        {
            MarkContainerFailure(target, res.Error!);
            if (previous is not null && ReferenceEquals(SelectedTreeNode, target))
            {
                _suppressTreeSelectionLoad = true;
                try { SelectedTreeNode = previous; }
                finally { _suppressTreeSelectionLoad = false; }
            }
            var row = VisibleEntries.FirstOrDefault(n => n.Id == target.Node.Id);
            if (row is not null && !Equals(SelectedFileNode, row)) SelectedFileNode = row;
            else ShowContainerCard(target.Node);
            return;
        }

        _containerFailures.Remove(target.Node.Id.Value);
        PopulateTreeChildren(target, res.Value);
        if (pushHistory && previous is not null) _backStack.Push(previous);
        if (target.Parent is { } p) p.IsExpanded = true;

        _allCurrentEntries.Clear();
        _allCurrentEntries.AddRange(res.Value);
        if (SearchQuery.Length > 0) SearchQuery = string.Empty;
        else ApplyEntryFilter();

        RebuildBreadcrumbs(target);
        CanNavigateUp = target.Parent is not null;
        CanNavigateBack = _backStack.Count > 0;
        CurrentFolderSummary = BuildFolderSummary(target.Node, res.Value);
        StatusText = $"{target.Node.DisplayPath} · {res.Value.Count:N0} 项";

        if (_selectAfterNavigate is { } sel)
        {
            _selectAfterNavigate = null;
            SelectedFileNode = VisibleEntries.FirstOrDefault(n => n.Id == sel);
        }
        else
        {
            SelectedFileNode = null;
            InspectorState = InspectorState.FolderSummary;
        }
    }

    public async Task OpenEntryAsync(VfsNode node)
    {
        if (_vfs is null || SelectedTreeNode is not { } current) return;
        if (!UiFormat.IsContainer(node))
        {
            if (Equals(SelectedFileNode, node) && HasAudioPreview)
            {
                PlayAudioPreview();
            }
            else if (!Equals(SelectedFileNode, node))
            {
                SelectedFileNode = node;
                Volatile.Write(ref _autoPlayPreviewSeq, Volatile.Read(ref _previewSeq));
            }
            else if ((node.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0)
            {
                Volatile.Write(ref _autoPlayPreviewSeq, Volatile.Read(ref _previewSeq));
            }
            return;
        }
        if (!current.IsLoaded) await EnsureTreeChildrenGuardedAsync(current);
        var child = current.Children.FirstOrDefault(c => !c.IsPlaceholder && c.Node.Id == node.Id);
        if (child is null) return;
        if (_containerFailures.Remove(child.Node.Id.Value) || child.NeedsKey) child.ResetForRetry();
        current.IsExpanded = true;
        SelectedTreeNode = child;
    }

    [RelayCommand(CanExecute = nameof(CanOpenSelectedEntry))]
    private Task OpenSelectedEntryAsync() => SelectedFileNode is { } n ? OpenEntryAsync(n) : Task.CompletedTask;
    private bool CanOpenSelectedEntry() => SelectedFileNode is { } n && UiFormat.IsContainer(n);

    [RelayCommand(CanExecute = nameof(CanNavigateUp))]
    private void NavigateUp()
    {
        if (SelectedTreeNode?.Parent is not { } parent) return;
        _selectAfterNavigate = SelectedTreeNode.Node.Id;
        SelectedTreeNode = parent;
    }

    [RelayCommand(CanExecute = nameof(CanNavigateBack))]
    private void NavigateBack()
    {
        if (_backStack.Count == 0) return;
        var target = _backStack.Pop();
        _suppressHistory = true;
        try { SelectedTreeNode = target; }
        finally { _suppressHistory = false; }
        CanNavigateBack = _backStack.Count > 0;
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

    private static FolderSummary BuildFolderSummary(VfsNode folder, IReadOnlyList<VfsNode> items)
    {
        int dirs = 0, arch = 0, prot = 0, img = 0, aud = 0, txt = 0, other = 0;
        long total = 0;
        foreach (var n in items)
        {
            total += n.Size ?? 0;
            if (n.Kind == VfsNodeKind.Directory) dirs++;
            else if (UiFormat.IsContainer(n))
            {
                arch++;
                if (UiFormat.IsProtected(n)) prot++;
            }
            else if ((n.Capabilities & ArchiveEntryCapabilities.PreviewImage) != 0) img++;
            else if ((n.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0) aud++;
            else if ((n.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0) txt++;
            else other++;
        }
        return new(folder.Name, folder.DisplayPath, items.Count, dirs, arch, prot, img, aud, txt, other, UiFormat.Size(total));
    }

    private async Task PreviewNodeGuardedAsync(VfsNode node, long seq, CancellationToken ct)
    {
        try
        {
            await PreviewNodeAsync(node, seq, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (seq == Volatile.Read(ref _previewSeq))
            {
                ReportError($"预览失败 ({node.Name}): {ex.Message}");
            }
        }
    }

    [RelayCommand]
    private void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    [RelayCommand]
    private void CancelActiveOperation() => _activeCts?.Cancel();

    public async Task OpenPathAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        CancelActiveOperation();
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;

        IsBusy = true;
        StatusText = $"正在分析: {path}";
        _lastOpenedRoot = path;

        try
        {
            if (_vfs is not null)
            {
                await _vfs.DisposeAsync();
                _vfs = null;
            }

            TreeRoots.Clear();
            VisibleEntries.Clear();
            _allCurrentEntries.Clear();
            DetectedEngines.Clear();
            _backStack.Clear();
            _containerFailures.Clear();
            Breadcrumbs.Clear();
            CanNavigateBack = false;
            CanNavigateUp = false;
            HasOpenedRoot = false;
            DiscoveredPlaintextKey = null;
            InspectorState = InspectorState.None;

            var ctx = BuildContext(path, ct);
            var reportRes = await _detector.InspectDirectoryAsync(path, ctx);
            if (reportRes.IsSuccess)
            {
                var r = reportRes.Value;
                foreach (var item in r.DetectedEngines) DetectedEngines.Add(item);
                foreach (var d in r.Diagnostics) AddDiagnostic(d);
                InspectionSummary = r.DetectedEngines.Count > 0
                    ? $"已扫描 {r.FilesScanned} 个文件 · 识别到 {r.DetectedEngines.Count} 类引擎特征 · 立绘元数据候选 {r.SpriteMetadataPaths.Count} 项"
                    : $"已扫描 {r.FilesScanned} 个文件 · 未识别到已知签名";
            }
            else
            {
                AddDiagnostic(reportRes.Error!);
                InspectionSummary = reportRes.Error!.Message;
            }

            var vfsRes = await VirtualFileSystem.OpenPathAsync(path, _registry, ctx);
            if (!vfsRes.IsSuccess)
            {
                AddDiagnostic(vfsRes.Error!);
                StatusText = $"打开失败: {vfsRes.Error!.Message}";
                return;
            }

            _vfs = vfsRes.Value;
            RootLabel = _vfs.RootLabel;
            OpenedRootPath = path;
            HasOpenedRoot = true;
            var rootVm = CreateTreeNode(_vfs.Root, null);
            TreeRoots.Add(rootVm);

            _suppressTreeSelectionLoad = true;
            try
            {
                SelectedTreeNode = rootVm;
            }
            finally
            {
                _suppressTreeSelectionLoad = false;
            }

            await NavigateAsync(rootVm, previous: null, pushHistory: false);
            rootVm.IsExpanded = true;
            var discovered = PlaintextConfigKeyDetector.TryScanGameFolder(path);
            if (discovered is not null)
            {
                var currentKeys = _catalog.BuildKeyProvider(path);
                bool exists = currentKeys.TryGetValue(discovered.EngineId, discovered.KeyName, out _) ||
                              currentKeys.TryGetValue(discovered.EngineFamily, discovered.KeyName, out _);
                if (!exists)
                {
                    DiscoveredPlaintextKey = discovered;
                }
            }
            StatusText = $"已打开: {_vfs.RootLabel}";
        }
        catch (OperationCanceledException)
        {
            StatusText = "操作已取消";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task LoadTreeNodeChildrenAsync(VfsTreeNodeViewModel vm)
    {
        if (_vfs is null) return;
        var ctx = BuildContext(_lastOpenedRoot, _activeCts?.Token ?? CancellationToken.None);

        var res = await _vfs.ListChildrenAsync(vm.Node.Id, ctx);
        if (!res.IsSuccess)
        {
            AddDiagnostic(res.Error!);
            StatusText = res.Error!.Message;
            return;
        }

        if (!vm.IsLoaded)
        {
            vm.Children.Clear();
            foreach (var child in res.Value.Where(c => c.Kind is VfsNodeKind.Directory or VfsNodeKind.Archive))
            {
                vm.Children.Add(new VfsTreeNodeViewModel(child));
            }
            vm.IsLoaded = true;
        }

        _allCurrentEntries.Clear();
        _allCurrentEntries.AddRange(res.Value);
        ApplyEntryFilter();
    }

    private void ApplyEntryFilter()
    {
        VisibleEntries.Clear();
        string q = SearchQuery.Trim();
        foreach (var n in _allCurrentEntries)
        {
            if (q.Length > 0 && !n.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !n.DisplayPath.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool match = MediaFilterIndex switch
            {
                1 => (n.Capabilities & ArchiveEntryCapabilities.PreviewImage) != 0,
                2 => (n.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0,
                3 => (n.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0,
                4 => (n.Capabilities & ArchiveEntryCapabilities.SpriteMetadata) != 0,
                5 => n.Kind == VfsNodeKind.Archive || (n.Capabilities & ArchiveEntryCapabilities.NestedArchive) != 0,
                _ => true
            };
            if (match) VisibleEntries.Add(n);
        }

        int extractable = VisibleEntries.Count(n => n.Kind is VfsNodeKind.File or VfsNodeKind.ArchiveEntry);
        HasVisibleEntries = VisibleEntries.Count > 0;
        HasExtractableEntries = extractable > 0;
        ExtractListButtonText = $"解包当前列表 ({extractable:N0})";
        EntryCountText = VisibleEntries.Count == _allCurrentEntries.Count
            ? $"{_allCurrentEntries.Count:N0} 项 · 可解包文件 {extractable:N0}"
            : $"显示 {VisibleEntries.Count:N0} / {_allCurrentEntries.Count:N0} 项 · 可解包文件 {extractable:N0}";
        EntryEmptyText = _allCurrentEntries.Count == 0 ? "此目录为空"
            : q.Length > 0 ? $"没有匹配「{q}」的文件" : "当前筛选条件下没有文件";
    }

    private void ResetPreviewMedia()
    {
        var old = PreviewBitmap;
        PreviewBitmap = null;
        old?.Dispose();
        PreviewText = string.Empty;
        PreviewHex = string.Empty;
        PreviewNote = null;
        PreviewTruncated = false;
        _audioPlayer.Stop();
        _currentAudioBytes = null;
        _currentAudioExt = null;
        HasAudioPreview = false;
        AudioStatus = string.Empty;
    }

    private async Task PreviewNodeAsync(VfsNode node, long seq, CancellationToken ct)
    {
        if (_vfs is null) return;

        bool IsCurrent() => seq == Volatile.Read(ref _previewSeq) && !ct.IsCancellationRequested;

        ResetPreviewMedia();
        PreviewInfo = $"{node.Name} ({FormatSize(node.Size)}) · {node.FormatId ?? "原始文件"}";

        if (node.Kind == VfsNodeKind.Directory)
        {
            PreviewInfo = $"{node.Name} · 目录 · {node.DisplayPath}";
            InspectorState = InspectorState.Directory;
            return;
        }

        if (UiFormat.IsContainer(node))
        {
            ShowContainerCard(node);
            return;
        }

        InspectorState = InspectorState.Loading;

        var ctx = BuildContext(_lastOpenedRoot, ct);
        var srcRes = await _vfs.OpenSourceAsync(node.Id, ctx);
        if (!IsCurrent())
        {
            if (srcRes.IsSuccess) await srcRes.Value.DisposeAsync();
            return;
        }

        if (!srcRes.IsSuccess)
        {
            AddDiagnostic(srcRes.Error!);
            PreviewErrorText = UiFormat.LocalizeDiagnostic(srcRes.Error!, node.Name);
            InspectorState = InspectorState.Error;
            return;
        }

        await using var source = srcRes.Value;
        var nodeCtx = ctx.WithCompanionResolver(_vfs.CreateCompanionResolver(node.Id));

        // 1. Custom image decoder
        var imgDec = _registry.MatchImage(node.Name, source, ctx.Limits);
        if (imgDec is not null)
        {
            var dec = await imgDec.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx);
            if (!IsCurrent())
            {
                if (dec.IsSuccess) dec.Value.Dispose();
                return;
            }

            if (dec.IsSuccess)
            {
                using var set = dec.Value;
                var first = set.Images[0];
                var png = _compositor.EncodePng(first);
                if (png.IsSuccess)
                {
                    using var ms = new MemoryStream(png.Value, writable: false);
                    var bmp = new Bitmap(ms);
                    if (!IsCurrent()) { bmp.Dispose(); return; }
                    PreviewBitmap = bmp;
                    PreviewInfo = $"{node.Name} · {first.Width}×{first.Height} · 偏移({first.OffsetX},{first.OffsetY}) · 层数={set.Images.Count}";
                    InspectorState = InspectorState.Image;
                    return;
                }
            }
            else
            {
                AddDiagnostic(dec.Error!);
                PreviewNote = $"图像解码失败：{dec.Error!.Message}";
            }
        }

        // 2. Standard image formats natively decoded by Avalonia
        string ext = Path.GetExtension(node.Name).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif" && source.Length <= 64L * 1024 * 1024)
        {
            try
            {
                byte[] bytes = await source.ReadAllBytesBoundedAsync(64L * 1024 * 1024, ct);
                if (!IsCurrent()) return;
                using var ms = new MemoryStream(bytes, writable: false);
                var bmp = new Bitmap(ms);
                if (!IsCurrent()) { bmp.Dispose(); return; }
                PreviewBitmap = bmp;
                PreviewInfo = $"{node.Name} · {bmp.PixelSize.Width}×{bmp.PixelSize.Height} ({FormatSize(node.Size)})";
                InspectorState = InspectorState.Image;
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (IsCurrent())
                {
                    PreviewErrorText = $"标准图像预览失败：{ex.Message}";
                    InspectorState = InspectorState.Error;
                }
                return;
            }
        }

        // 3. Audio preview
        var audioDec = _registry.MatchAudio(node.Name, source, ctx.Limits);
        if (audioDec is not null)
        {
            var adec = await audioDec.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx);
            if (!IsCurrent()) return;
            if (adec.IsSuccess)
            {
                _currentAudioBytes = adec.Value.Data;
                _currentAudioExt = adec.Value.SuggestedExtension ?? "." + adec.Value.ContainerFormat;
                HasAudioPreview = true;
                AudioStatus = $"已解码音频 ({adec.Value.ContainerFormat}) · {FormatSize(_currentAudioBytes.Length)}";
                PreviewInfo = $"{node.Name} · {AudioStatus}";
                InspectorState = InspectorState.Audio;
                if (Volatile.Read(ref _autoPlayPreviewSeq) == seq)
                {
                    Volatile.Write(ref _autoPlayPreviewSeq, 0);
                    PlayAudioPreview();
                }
                return;
            }
            AddDiagnostic(adec.Error!);
            PreviewNote = $"音频解码提示：{adec.Error!.Message}";
        }

        if (ext is ".wav" or ".mp3" or ".m4a" or ".aac" or ".wma" or ".ogg" or ".hca" or ".adx" or ".wem" && source.Length <= 64L * 1024 * 1024)
        {
            byte[] raw = await source.ReadAllBytesBoundedAsync(64L * 1024 * 1024, ct);
            if (!IsCurrent()) return;
            _currentAudioBytes = raw;
            _currentAudioExt = ext;
            HasAudioPreview = true;
            AudioStatus = $"音频 ({ext}) · {FormatSize(_currentAudioBytes.Length)}";
            PreviewInfo = $"{node.Name} · {AudioStatus}";
            InspectorState = InspectorState.Audio;
            if (Volatile.Read(ref _autoPlayPreviewSeq) == seq)
            {
                Volatile.Write(ref _autoPlayPreviewSeq, 0);
                PlayAudioPreview();
            }
            return;
        }

        // 4. Text preview
        if ((node.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0 || ext is ".txt" or ".json" or ".ks" or ".xml" or ".ini" or ".ast" or ".ipt" or ".sinfo" or ".rpy")
        {
            long readLen = Math.Min(source.Length, 256 * 1024);
            byte[] bytes = new byte[readLen];
            await source.ReadExactlyAtAsync(0, bytes, ct);
            if (!IsCurrent()) return;
            PreviewText = DecodeTextSmart(bytes, out string encName);
            PreviewTruncated = source.Length > readLen;
            PreviewInfo = $"{node.Name} · 编码={encName} · {FormatSize(node.Size)}";
            InspectorState = InspectorState.Text;
            return;
        }

        // 5. Fallback: bounded hex peek (512 B)
        int peek = (int)Math.Min(source.Length, 512);
        var head = new byte[peek];
        if (peek > 0) await source.ReadExactlyAtAsync(0, head, ct);
        if (!IsCurrent()) return;
        PreviewHex = UiFormat.HexDump(head);
        InspectorState = InspectorState.Binary;
    }

    private void ShowContainerCard(VfsNode node)
    {
        bool failed = _containerFailures.TryGetValue(node.Id.Value, out var failure);
        PreviewInfo = $"{node.Name} · {UiFormat.Size(node.Size)} · {node.FormatId ?? "封包"}";
        if (failed && !UiFormat.IsKeyError(failure!))
        {
            PreviewErrorText = UiFormat.LocalizeDiagnostic(failure!, node.Name);
            InspectorState = InspectorState.Error;
        }
        else if (failed || UiFormat.IsProtected(node))
        {
            ActiveProtectionHint = BuildProtectionHint(node.Id, node.Name, node.EngineFamily, node.FormatId, failure);
            InspectorState = InspectorState.ProtectedArchive;
        }
        else
        {
            InspectorState = InspectorState.Archive;
        }
    }

    private ProtectionHint BuildProtectionHint(
        VfsNodeId? nodeId,
        string nodeName,
        string? family,
        string? formatIdHint,
        DiagnosticMessage? failure,
        ProtectionRequirement? requirement = null)
    {
        var req = failure?.Requirement ?? requirement;
        string formatId = req?.EngineId ?? formatIdHint ?? "unknown";
        var scheme = BuiltInSchemes.FirstOrDefault(s => string.Equals(s.FormatId, formatId, StringComparison.OrdinalIgnoreCase));
        var reqParam = req?.RequiredParameters.FirstOrDefault();
        var catParam = scheme?.Parameters.FirstOrDefault(p => reqParam is null || string.Equals(p.KeyName, reqParam.KeyName, StringComparison.OrdinalIgnoreCase))
                       ?? scheme?.Parameters.FirstOrDefault();
        string keyName = reqParam?.KeyName ?? catParam?.KeyName ?? "key";
        string engine = family ?? scheme?.EngineFamily ?? "未知引擎";
        string hint = UiFormat.LocalizeFormatHint(catParam?.FormatHint ?? reqParam?.FormatHint);

        var keys = _catalog.BuildKeyProvider(_lastOpenedRoot);
        bool configured = keys.TryGetValue(formatId, keyName, out _) || keys.TryGetValue(engine, keyName, out _);

        string explanation = failure?.Code switch
        {
            DiagnosticCode.ProtectedResource => $"已找到 {keyName}，但格式不正确或与该封包不匹配（需要 {hint}）。请检查后重新保存。",
            DiagnosticCode.KeyRequired => $"「{nodeName}」是 {scheme?.DisplayName ?? engine} 加密封包，读取文件列表需要密钥参数 {keyName}，当前尚未为此游戏配置。",
            _ => configured
                ? "检测到加密标记，且已为此游戏保存密钥。双击该封包或点击下方「重试」即可尝试打开。"
                : "检测到加密标记。若该游戏需要密钥，请先填写后再打开。"
        };

        var siblings = _allCurrentEntries
            .Where(n => (nodeId is null || n.Id != nodeId.Value) &&
                        (n.Kind == VfsNodeKind.Directory ||
                         (UiFormat.IsContainer(n) && !UiFormat.IsProtected(n) && !_containerFailures.ContainsKey(n.Id.Value))))
            .Take(4)
            .Select(n => n.Kind == VfsNodeKind.Directory ? n.Name + "/" : n.Name)
            .ToArray();
        string? suggestion = siblings.Length > 0
            ? $"不需要密钥也能用：同目录下的 {string.Join("、", siblings)} 未加密，可直接双击进入浏览、预览和解包。"
            : null;

        return new ProtectionHint(
            nodeId,
            nodeName,
            engine,
            formatId,
            req?.SchemeName ?? scheme?.DisplayName ?? formatId,
            keyName,
            catParam?.DisplayName ?? keyName,
            hint,
            explanation,
            configured,
            suggestion,
            failure is null ? null : $"{failure.Code}: {failure.Message}",
            scheme?.KeyGuide);
    }

    [RelayCommand]
    private void ShowEngineDetails(EngineInspectionItem? item)
    {
        if (item is null) return;
        SelectedEngine = item;
        if (item.Requirement is not null || item.Status == EngineSupportStatus.ProtectedResource)
        {
            ActiveProtectionHint = BuildProtectionHint(null, item.FormatId, item.EngineFamily, item.FormatId, null, item.Requirement);
        }
        InspectorState = InspectorState.EngineInfo;
    }

    [RelayCommand]
    private void ShowDiagnostics() => SelectedTabIndex = 4;

    [RelayCommand]
    private void GoToKeySettings(ProtectionHint? hint)
    {
        hint ??= ActiveProtectionHint;
        if (hint is null) return;
        string folder = Path.GetFileName((_lastOpenedRoot ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        SelectedKeyScheme = KeyedSchemes.FirstOrDefault(s => string.Equals(s.FormatId, hint.FormatId, StringComparison.OrdinalIgnoreCase));
        NewOverrideEngineId = hint.FormatId;
        NewOverrideKeyName = hint.KeyName;
        NewOverrideFolderMatch = folder;
        NewOverrideLabel = string.IsNullOrEmpty(folder) ? hint.SchemeName : $"{folder} · {hint.EngineFamily}";
        NewOverrideKeyValue = string.Empty;
        RevealKeyPassword = false;
        _keyFormatHintRaw = SelectedKeyScheme?.Parameters.FirstOrDefault(p => p.KeyName == hint.KeyName)?.FormatHint;
        KeyFormatHint = hint.FormatHint;
        SelectedKeyGuide = hint.KeyGuide ?? SelectedKeyScheme?.KeyGuide ?? string.Empty;
        KeyFormContext = hint.NodeId is null
            ? $"正在为 {hint.EngineFamily}（{hint.FormatId}）填写 {hint.KeyName}"
            : $"正在为「{hint.NodeName}」（{hint.EngineFamily}）填写 {hint.KeyName}";
        _pendingKeyRetry = hint.NodeId;
        HasPendingKeyRetry = false;
        SelectedTabIndex = 2;
        KeyEntryFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void PrefillKeyFormFromScheme(SchemeCatalogEntry? entry)
    {
        if (entry is null) return;
        SelectedKeyScheme = entry;
        RevealKeyPassword = false;
        KeyFormContext = $"为 {entry.DisplayName} 填写 {entry.Parameters.FirstOrDefault()?.KeyName}";
        _pendingKeyRetry = null;
        HasPendingKeyRetry = false;
        KeyEntryFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedKeySchemeChanged(SchemeCatalogEntry? value)
    {
        SelectedKeyGuide = value?.KeyGuide ?? string.Empty;
        if (value?.Parameters.FirstOrDefault() is not { } p) return;
        NewOverrideEngineId = value.FormatId;
        NewOverrideKeyName = p.KeyName;
        _keyFormatHintRaw = p.FormatHint;
        KeyFormatHint = UiFormat.LocalizeFormatHint(p.FormatHint);
        ValidateKeyValue();
    }

    partial void OnNewOverrideKeyValueChanged(string value) => ValidateKeyValue();

    private void ValidateKeyValue()
    {
        KeyValidationError = null;
        if (string.IsNullOrWhiteSpace(NewOverrideKeyValue)) return;
        if (UiFormat.TryGetHexLength(_keyFormatHintRaw, out int len))
        {
            string norm = UiFormat.NormalizeHex(NewOverrideKeyValue);
            if (norm.Length != len || !norm.All(Uri.IsHexDigit))
            {
                KeyValidationError = $"需要 {len} 位十六进制字符，当前为 {norm.Length} 位" + (norm.All(Uri.IsHexDigit) ? "" : "（含非十六进制字符）");
            }
        }
    }

    [RelayCommand]
    private async Task RetryProtectedArchiveAsync()
    {
        var id = _pendingKeyRetry ?? ActiveProtectionHint?.NodeId;
        _pendingKeyRetry = null;
        HasPendingKeyRetry = false;
        SelectedTabIndex = 0;
        if (id is null) return;
        var node = _allCurrentEntries.FirstOrDefault(n => n.Id == id.Value);
        if (node is not null) await OpenEntryAsync(node);
        else StatusText = "请在资源列表中重新双击该封包以重试";
    }

    [RelayCommand]
    private async Task ConvertSelectedAudioWithToolAsync()
    {
        if (_currentAudioBytes is null || string.IsNullOrEmpty(_currentAudioExt)) return;
        long seq = Volatile.Read(ref _previewSeq);
        byte[] sourceBytes = _currentAudioBytes;
        string sourceExt = _currentAudioExt;
        var config = new ExternalToolConfig(
            "vgmstream",
            "vgmstream-cli",
            VgmstreamEnabled,
            VgmstreamPath,
            VgmstreamArgs,
            TimeoutSeconds: 60);

        string tempRoot = Path.Combine(Path.GetTempPath(), $"galforge-tool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string inputFile = Path.Combine(tempRoot, "input" + sourceExt);
        string outputDir = Path.Combine(tempRoot, "out");
        try
        {
            await File.WriteAllBytesAsync(inputFile, sourceBytes);
            var res = await _externalToolRunner.RunAsync(config, inputFile, outputDir, BuildContext(_lastOpenedRoot, CancellationToken.None));
            if (seq != Volatile.Read(ref _previewSeq)) return;

            if (!res.IsSuccess)
            {
                AddDiagnostic(res.Error!);
                AudioStatus = res.Error!.Message;
                return;
            }

            string? wav = res.Value.OutputFiles.FirstOrDefault(f => f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            if (wav is not null && File.Exists(wav))
            {
                byte[] converted = await File.ReadAllBytesAsync(wav);
                if (seq != Volatile.Read(ref _previewSeq)) return;
                _currentAudioBytes = converted;
                _currentAudioExt = ".wav";
                AudioStatus = $"转换完成 ({FormatSize(_currentAudioBytes.Length)}) — 可点击播放";
                PlayAudioPreview();
            }
            else
            {
                AudioStatus = "外部工具未生成 WAV 输出文件";
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private const int MaxCollectDirectoryDepth = 64;

    public async Task ExtractSelectedAsync(string outputDir)
    {
        if (_vfs is null || SelectedFileNode is not { } sel) return;
        CancelActiveOperation();
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        IsBusy = true;
        ProgressValue = 0;
        try
        {
            var progress = new Progress<OperationProgress>(p =>
            {
                ProgressValue = (p.Fraction ?? 0) * 100.0;
                StatusText = $"解包中 {p.Completed}/{p.Total}: {p.CurrentItem}";
            });
            var ctx = BuildContext(_lastOpenedRoot, _activeCts.Token, progress);
            IReadOnlyList<VfsNode> files;
            if (!UiFormat.IsContainer(sel))
            {
                files = [sel];
            }
            else
            {
                StatusText = $"正在收集「{sel.Name}」中的文件…";
                files = await CollectExtractableAsync(sel, ExtractIncludeArchives, ctx);
            }
            if (files.Count == 0)
            {
                StatusText = "没有可解包的文件";
                return;
            }
            var summary = await _extractor.ExtractNodesAsync(
                _vfs, files, outputDir,
                new ExtractionOptions(DecodeImagesToPng: DecodeImagesOnExtract, DecodeAudioToStandard: DecodeImagesOnExtract),
                ctx);
            foreach (var d in summary.Diagnostics) AddDiagnostic(d);
            StatusText = $"解包完成: 成功 {summary.Succeeded}, 失败 {summary.Failed}";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            StatusText = "解包已取消";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<List<VfsNode>> CollectExtractableAsync(VfsNode root, bool includeArchives, OperationContext ctx)
    {
        var result = new List<VfsNode>();
        var queue = new Queue<(VfsNode Node, int DirDepth, int ArchiveDepth)>();
        queue.Enqueue((root, 0, root.Kind == VfsNodeKind.Directory ? 0 : 1));
        int cap = ctx.Limits.MaxEntryCount;
        int skipped = 0;
        while (queue.Count > 0)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var (node, dd, ad) = queue.Dequeue();
            var res = await _vfs!.ListChildrenAsync(node.Id, ctx);
            if (!res.IsSuccess)
            {
                AddDiagnostic(res.Error!);
                if (UiFormat.IsKeyError(res.Error!)) skipped++;
                continue;
            }
            foreach (var c in res.Value)
            {
                if (c.Kind == VfsNodeKind.Directory)
                {
                    if (dd < MaxCollectDirectoryDepth) queue.Enqueue((c, dd + 1, ad));
                    continue;
                }
                if (UiFormat.IsContainer(c) && includeArchives && ad < ctx.Limits.MaxNestingDepth)
                {
                    queue.Enqueue((c, dd, ad + 1));
                    continue;
                }
                result.Add(c);
                if (result.Count >= cap)
                {
                    AddDiagnostic(DiagnosticMessage.Warn(
                        DiagnosticCode.ResourceLimitExceeded,
                        $"已达到单次解包上限 {cap:N0} 个文件，其余未包含",
                        root.DisplayPath));
                    return result;
                }
            }
        }
        if (skipped > 0)
        {
            AddDiagnostic(DiagnosticMessage.Warn(
                DiagnosticCode.KeyRequired,
                $"已跳过 {skipped} 个需要密钥的封包（详见上方诊断）",
                root.DisplayPath));
        }
        return result;
    }

    public async Task ExtractCurrentListAsync(string outputDir)
    {
        if (_vfs is null || VisibleEntries.Count == 0) return;
        var files = VisibleEntries.Where(n => n.Kind is VfsNodeKind.File or VfsNodeKind.ArchiveEntry).ToArray();
        if (files.Length == 0) return;

        CancelActiveOperation();
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        IsBusy = true;
        ProgressValue = 0;

        try
        {
            var progress = new Progress<OperationProgress>(p =>
            {
                ProgressValue = (p.Fraction ?? 0) * 100.0;
                StatusText = $"解包中 {p.Completed}/{p.Total}: {p.CurrentItem}";
            });
            var ctx = BuildContext(_lastOpenedRoot, _activeCts.Token, progress);
            var summary = await _extractor.ExtractNodesAsync(
                _vfs, files, outputDir,
                new ExtractionOptions(DecodeImagesToPng: DecodeImagesOnExtract, DecodeAudioToStandard: DecodeImagesOnExtract),
                ctx);
            foreach (var d in summary.Diagnostics) AddDiagnostic(d);
            StatusText = $"解包完成: 成功 {summary.Succeeded}, 失败 {summary.Failed}";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            StatusText = "解包已取消";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task SendSelectedToStudioAsync()
    {
        if (SelectedFileNode is null || _vfs is null) return;
        var node = SelectedFileNode;
        var ctx = BuildContext(_lastOpenedRoot, CancellationToken.None);
        var srcRes = await _vfs.OpenSourceAsync(node.Id, ctx);
        if (!srcRes.IsSuccess)
        {
            AddDiagnostic(srcRes.Error!);
            return;
        }

        await using var source = srcRes.Value;
        var nodeCtx = ctx.WithCompanionResolver(_vfs.CreateCompanionResolver(node.Id));

        // Check sprite metadata readers first.
        var metaMatch = _registry.MatchSpriteMetadata(node.Name, source, ctx.Limits);
        if (metaMatch is not null)
        {
            var metaRes = await metaMatch.Value.Reader.ReadAsync(node.Name, source, nodeCtx);
            if (metaRes.IsSuccess && metaRes.Value.Count > 0)
            {
                var def = metaRes.Value[0];
                _studio.Clear();
                DecodedImageSet? selfDecodedSet = null;
                try
                {
                    var imgMatch = _registry.MatchImage(node.Name, source, ctx.Limits);
                    if (imgMatch is not null)
                    {
                        var selfDec = await imgMatch.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx);
                        if (selfDec.IsSuccess) selfDecodedSet = selfDec.Value;
                    }

                    int cachedCount = 0;
                    var rewrittenLayers = new List<SpriteLayerDefinition>(def.Layers.Count);
                    foreach (var layer in def.Layers)
                    {
                        if (string.IsNullOrEmpty(layer.SourceRef))
                        {
                            rewrittenLayers.Add(layer);
                            continue;
                        }

                        if (selfDecodedSet is not null &&
                            layer.SubImageIndex is >= 0 && layer.SubImageIndex < selfDecodedSet.Images.Count &&
                            (string.Equals(layer.SourceRef, node.Name, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(Path.GetFileName(layer.SourceRef), node.Name, StringComparison.OrdinalIgnoreCase)))
                        {
                            string uniqueKey = StudioSessionManager.MakeVfsKey(_vfs.SessionId, node.Id.Value, layer.SubImageIndex.Value);
                            if (!_studio.ImageCache.ContainsKey(uniqueKey))
                            {
                                var enc = _compositor.EncodePng(selfDecodedSet.Images[layer.SubImageIndex.Value]);
                                if (enc.IsSuccess)
                                {
                                    _studio.ImageCache[uniqueKey] = enc.Value;
                                    cachedCount++;
                                }
                            }
                            rewrittenLayers.Add(layer with { SourceRef = uniqueKey });
                            continue;
                        }

                        if (nodeCtx.CompanionResolver is null)
                        {
                            rewrittenLayers.Add(layer);
                            continue;
                        }

                        var norm = SafePathValidator.NormalizeRelativePath(layer.SourceRef);
                        if (!norm.IsSuccess)
                        {
                            AddDiagnostic(norm.Error!);
                            rewrittenLayers.Add(layer);
                            continue;
                        }

                        int subIdx = layer.SubImageIndex is >= 0 ? layer.SubImageIndex.Value : 0;
                        string compKey = StudioSessionManager.MakeVfsCompanionKey(_vfs.SessionId, node.Id.Value, norm.Value, subIdx);
                        if (!_studio.ImageCache.ContainsKey(compKey))
                        {
                            var compOpen = await nodeCtx.CompanionResolver.TryOpenCompanionAsync(norm.Value, nodeCtx);
                            if (!compOpen.IsSuccess)
                            {
                                AddDiagnostic(DiagnosticMessage.Warn(
                                    DiagnosticCode.MissingCompanion,
                                    $"立绘元数据引用的图层未能解析: {layer.SourceRef}",
                                    node.Name));
                                rewrittenLayers.Add(layer);
                                continue;
                            }

                            await using var compSrc = compOpen.Value;
                            var compImgMatch = _registry.MatchImage(norm.Value, compSrc, ctx.Limits);
                            if (compImgMatch is not null)
                            {
                                var compDec = await compImgMatch.Value.Decoder.DecodeAsync(norm.Value, compSrc, nodeCtx);
                                if (compDec.IsSuccess)
                                {
                                    using var compSet = compDec.Value;
                                    int idxClamped = subIdx < compSet.Images.Count ? subIdx : 0;
                                    var enc = _compositor.EncodePng(compSet.Images[idxClamped]);
                                    if (enc.IsSuccess)
                                    {
                                        _studio.ImageCache[compKey] = enc.Value;
                                        cachedCount++;
                                    }
                                    rewrittenLayers.Add(layer with { SourceRef = compKey });
                                    continue;
                                }
                            }

                            if (compSrc.Length <= ctx.Limits.MaxDecodedImageBytes)
                            {
                                _studio.ImageCache[compKey] = await compSrc.ReadAllBytesBoundedAsync(ctx.Limits.MaxDecodedImageBytes);
                                cachedCount++;
                            }
                        }

                        rewrittenLayers.Add(layer with { SourceRef = compKey });
                    }

                    LoadComposition(def with { Layers = rewrittenLayers }, baseDir: null);
                    SelectedTabIndex = 1;
                    StudioHint = $"已加载元数据: {node.Name}（{StudioLayers.Count} 层，已解析 {cachedCount} 张贴图）";
                    await RefreshStudioPreviewAsync();
                    return;
                }
                finally
                {
                    selfDecodedSet?.Dispose();
                }
            }
        }

        // Multi-layer or single decoded image.
        var imgDec = _registry.MatchImage(node.Name, source, ctx.Limits);
        if (imgDec is not null)
        {
            var dec = await imgDec.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx);
            if (dec.IsSuccess)
            {
                using var set = dec.Value;
                int w = set.CanvasWidth ?? set.Images[0].Width;
                int h = set.CanvasHeight ?? set.Images[0].Height;
                StudioLayers.Clear();
                _studio.Clear();
                for (int i = 0; i < set.Images.Count; i++)
                {
                    var img = set.Images[i];
                    var enc = _compositor.EncodePng(img);
                    if (!enc.IsSuccess) continue;
                    string key = StudioSessionManager.MakeVfsKey(_vfs.SessionId, node.Id.Value, i);
                    _studio.ImageCache[key] = enc.Value;
                    StudioLayers.Add(CreateTrackedLayer(new SpriteLayerDefinition(
                        $"layer_{i}", img.Name ?? $"{node.Name}_{i}", key, img.OffsetX, img.OffsetY, i, true)));
                }
                StudioCanvasWidth = Math.Max(1, w);
                StudioCanvasHeight = Math.Max(1, h);
                StudioTitle = node.Name;
                BumpStudioRevision();
                SelectedTabIndex = 1;
                await RefreshStudioPreviewAsync();
                return;
            }
        }

        byte[] pngBytes = await source.ReadAllBytesBoundedAsync(ctx.Limits.MaxDecodedImageBytes);
        var decodedSingle = StraightAlphaImageDecoder.DecodeBytes(pngBytes, ctx.Limits, node.Name);
        if (!decodedSingle.IsSuccess)
        {
            AddDiagnostic(decodedSingle.Error!);
            StatusText = decodedSingle.Error!.Message;
            return;
        }

        using var singleImg = decodedSingle.Value;
        string singleKey = StudioSessionManager.MakeVfsKey(_vfs.SessionId, node.Id.Value);
        _studio.ImageCache[singleKey] = pngBytes;

        StudioLayers.Add(CreateTrackedLayer(new SpriteLayerDefinition(
            Guid.NewGuid().ToString("N")[..8], node.Name, singleKey, 0, 0, StudioLayers.Count, true)));
        StudioCanvasWidth = Math.Max(StudioCanvasWidth, singleImg.Width);
        StudioCanvasHeight = Math.Max(StudioCanvasHeight, singleImg.Height);
        StudioTitle = node.Name;
        BumpStudioRevision();
        SelectedTabIndex = 1;
        await RefreshStudioPreviewAsync();
    }

    public async Task ImportStudioImagesAsync(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0) return;
        foreach (string fp in filePaths)
        {
            string full = Path.GetFullPath(fp);
            var readRes = await StudioSessionManager.ReadFileBoundedAsync(full, ResourceLimits.Default.MaxDecodedImageBytes);
            if (!readRes.IsSuccess)
            {
                AddDiagnostic(readRes.Error!);
                continue;
            }

            byte[] bytes = readRes.Value;
            var dec = StraightAlphaImageDecoder.DecodeBytes(bytes, ResourceLimits.Default, full);
            if (!dec.IsSuccess)
            {
                AddDiagnostic(dec.Error!);
                continue;
            }
            using var img = dec.Value;
            string key = StudioSessionManager.MakeLocalKey(full);
            _studio.ImageCache[key] = bytes;

            if (StudioLayers.Count == 0)
            {
                StudioCanvasWidth = img.Width;
                StudioCanvasHeight = img.Height;
                StudioTitle = Path.GetFileNameWithoutExtension(full);
            }

            StudioLayers.Add(CreateTrackedLayer(new SpriteLayerDefinition(
                Guid.NewGuid().ToString("N")[..8],
                Path.GetFileName(fp),
                key,
                0,
                0,
                StudioLayers.Count,
                true)));
            BumpStudioRevision();
        }

        SelectedStudioLayer = StudioLayers.LastOrDefault();
        StudioHint = $"已导入 {filePaths.Count} 张图层。可用方向键微调 1px（Shift+方向键 10px）。";
        await RefreshStudioPreviewAsync();
    }

    public async Task ImportStudioFolderAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var rootCheck = SafePathValidator.ValidateRootPath(folderPath);
        if (!rootCheck.IsSuccess)
        {
            AddDiagnostic(rootCheck.Error!);
            StudioHint = rootCheck.Error!.Message;
            return;
        }

        var imgFiles = Directory.EnumerateFiles(rootCheck.Value, "*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(static f => !SafePathValidator.IsReparsePoint(f) &&
                               Path.GetExtension(f).ToLowerInvariant() is ".png" or ".webp" or ".bmp" or ".jpg" or ".jpeg")
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f =>
            {
                using var codec = SKCodec.Create(f);
                return codec is null ? (FilePath: f, Width: 0, Height: 0) : (FilePath: f, codec.Info.Width, codec.Info.Height);
            })
            .Where(static x => x.Width > 0 && x.Height > 0)
            .ToArray();

        if (imgFiles.Length == 0)
        {
            StudioHint = "所选目录中没有可解码的图片文件";
            return;
        }

        bool sameCanvas = imgFiles.All(f => f.Width == imgFiles[0].Width && f.Height == imgFiles[0].Height);
        if (!sameCanvas)
        {
            await ImportStudioImagesAsync(imgFiles.Select(f => f.FilePath).ToArray());
            StudioHint = "图片画布尺寸不一致，已按普通图层导入（可使用自动对齐）。";
            return;
        }

        _studio.Clear();
        var relFiles = new List<(string FilePath, int Width, int Height)>(imgFiles.Length);
        foreach (var item in imgFiles)
        {
            var readRes = await StudioSessionManager.ReadFileBoundedAsync(item.FilePath, ResourceLimits.Default.MaxDecodedImageBytes);
            if (!readRes.IsSuccess)
            {
                AddDiagnostic(readRes.Error!);
                continue;
            }
            string rel = Path.GetRelativePath(rootCheck.Value, item.FilePath).Replace('\\', '/');
            _studio.ImageCache[rel] = readRes.Value;
            relFiles.Add((rel, item.Width, item.Height));
        }

        if (relFiles.Count == 0) return;

        string name = Path.GetFileName(rootCheck.Value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var def = SmartFilenameGrouper.GroupFiles(string.IsNullOrEmpty(name) ? "sprite" : name, relFiles);
        LoadComposition(def, rootCheck.Value);
        await RefreshStudioPreviewAsync();
        StudioHint = $"智能分组完成：{def.Groups.Count} 组，{def.Layers.Count} 层";
    }

    public async Task SaveStudioProjectAsync(string outputPath)
    {
        if (StudioLayers.Count == 0) return;
        await _studioSaveGate.WaitAsync();
        try
        {
            if (StudioLayers.Count == 0) return;
            long rev = _studio.Revision;
            var snapshotComp = BuildCurrentComposition();
            var cacheSnapshot = _studio.CreateSnapshot();
            string? baseDirSnapshot = _studio.AuthorizedBaseDir;
            var saved = await _studio.SaveProjectSnapshotAsync(
                outputPath,
                snapshotComp,
                _extractionService,
                BuildContext(null, CancellationToken.None),
                cacheSnapshot,
                baseDirSnapshot);
            if (!saved.IsSuccess)
            {
                AddDiagnostic(saved.Error!);
                StatusText = $"保存项目失败（已中止，避免覆盖或损坏）: {saved.Error!.Message}";
                return;
            }

            if (_studio.Revision == rev)
            {
                LoadComposition(saved.Value.Composition, saved.Value.SavedBaseDir);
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
        var loaded = await SpriteProjectSerializer.LoadFromFileAsync(projectPath);
        if (!loaded.IsSuccess)
        {
            AddDiagnostic(loaded.Error!);
            StatusText = $"打开项目失败: {loaded.Error!.Message}";
            return;
        }

        await _studioSaveGate.WaitAsync();
        try
        {
            BumpStudioRevision();
            _studio.Clear();
            LoadComposition(loaded.Value, Path.GetDirectoryName(Path.GetFullPath(projectPath)));
        }
        finally
        {
            _studioSaveGate.Release();
        }
        await RefreshStudioPreviewAsync();
        StatusText = $"已打开项目: {loaded.Value.Name}";
    }

    public async Task ExportStudioPsdAsync(string outputPath)
    {
        if (StudioLayers.Count == 0) return;
        var comp = BuildCurrentComposition();
        var cacheSnapshot = _studio.CreateSnapshot();
        var mergedRes = await _compositor.RenderAsync(
            comp,
            (l, ct) => StudioSessionManager.ResolveLayerFromSnapshotAsync(l, cacheSnapshot, _studio.AuthorizedBaseDir, ResourceLimits.Default, ct),
            new SpriteRenderOptions(TrimTransparent: false));
        if (!mergedRes.IsSuccess)
        {
            AddDiagnostic(mergedRes.Error!);
            StatusText = $"PSD 合并渲染失败: {mergedRes.Error!.Message}";
            return;
        }

        using var merged = mergedRes.Value;
        var resolved = new List<(SpriteLayerDefinition Layer, DecodedImage Image)>();
        try
        {
            foreach (var layer in comp.Layers)
            {
                var r = await StudioSessionManager.ResolveLayerFromSnapshotAsync(layer, cacheSnapshot, _studio.AuthorizedBaseDir, ResourceLimits.Default, CancellationToken.None);
                if (!r.IsSuccess)
                {
                    AddDiagnostic(r.Error!);
                    StatusText = $"PSD 图层读取失败: {r.Error!.Message}";
                    return;
                }
                resolved.Add((layer, r.Value));
            }

            var psd = PsdWriter.WritePsd(comp, resolved, merged, usePackBitsRle: true);
            if (!psd.IsSuccess)
            {
                AddDiagnostic(psd.Error!);
                StatusText = $"PSD 导出失败: {psd.Error!.Message}";
                return;
            }

            await File.WriteAllBytesAsync(outputPath, psd.Value);
            StatusText = $"分层 PSD 已导出: {outputPath}（{resolved.Count} 层，{FormatSize(psd.Value.Length)}）";
        }
        finally
        {
            foreach (var (_, img) in resolved) img.Dispose();
        }
    }

    public async Task BatchExportStudioAsync(string outputDirectory, bool webp)
    {
        if (StudioLayers.Count == 0) return;
        var comp = BuildCurrentComposition();
        string tpl = string.IsNullOrWhiteSpace(BatchTemplate) ? (webp ? "{name}_{index:D4}.webp" : "{name}_{index:D4}.png") : BatchTemplate.Trim();
        var plan = BatchSpriteExporter.BuildPlan(comp, tpl, ResourceLimits.Default);

        if (plan.ExceedsLimit)
        {
            StatusText = $"批量组合数 ({plan.TotalCombinations}) 超出上限 ({ResourceLimits.Default.MaxBatchCombinations})";
            return;
        }
        if (plan.CollisionPaths.Count > 0)
        {
            StatusText = $"检测到文件名冲突（请调整模板）: {string.Join(", ", plan.CollisionPaths.Take(5))}";
            return;
        }

        var cacheSnapshot = _studio.CreateSnapshot();
        string? baseDirSnapshot = _studio.AuthorizedBaseDir;
        foreach (var layer in comp.Layers)
        {
            if (cacheSnapshot.ContainsKey(layer.SourceRef) || string.IsNullOrEmpty(baseDirSnapshot)) continue;
            var safe = SafePathValidator.ResolveSafeFullPath(baseDirSnapshot, layer.SourceRef);
            if (!safe.IsSuccess) continue;
            var readRes = await StudioSessionManager.ReadFileBoundedAsync(safe.Value, ResourceLimits.Default.MaxDecodedImageBytes);
            if (readRes.IsSuccess)
            {
                cacheSnapshot[layer.SourceRef] = readRes.Value;
            }
        }

        CancelActiveOperation();
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        IsBusy = true;
        ProgressValue = 0;

        try
        {
            var progress = new Progress<OperationProgress>(p =>
            {
                ProgressValue = (p.Fraction ?? 0) * 100.0;
                StatusText = $"批量导出 {p.Completed}/{p.Total}: {p.CurrentItem}";
            });
            var ctx = BuildContext(_lastOpenedRoot, _activeCts.Token, progress);
            var res = await BatchSpriteExporter.ExecuteAsync(
                comp,
                plan,
                outputDirectory,
                (l, ct) => StudioSessionManager.ResolveLayerFromSnapshotAsync(l, cacheSnapshot, baseDirSnapshot, ResourceLimits.Default, ct),
                _compositor,
                _extractionService,
                new SpriteRenderOptions(TrimTransparent: TrimOnExport),
                webp: webp,
                context: ctx);

            foreach (var d in res.Diagnostics) AddDiagnostic(d);
            StatusText = res.Cancelled
                ? $"批量导出已取消（已完成 {res.Succeeded}）"
                : $"批量导出完成: 成功 {res.Succeeded}/{plan.TotalCombinations}, 失败 {res.Failed}";
            ProgressValue = 100;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AutoAlignSelectedLayerAsync()
    {
        if (SelectedStudioLayer is null || StudioLayers.Count < 2)
        {
            AlignResultText = "需要至少 2 个图层并选中待对齐图层";
            return;
        }

        var baseLayer = StudioLayers.OrderBy(l => l.ZIndex).FirstOrDefault(l => !ReferenceEquals(l, SelectedStudioLayer));
        if (baseLayer is null) return;

        var snapshot = _studio.CreateSnapshot();
        var baseRes = await StudioSessionManager.ResolveLayerFromSnapshotAsync(baseLayer.ToDefinition(), snapshot, _studio.AuthorizedBaseDir, ResourceLimits.Default, CancellationToken.None);
        var ovRes = await StudioSessionManager.ResolveLayerFromSnapshotAsync(SelectedStudioLayer.ToDefinition(), snapshot, _studio.AuthorizedBaseDir, ResourceLimits.Default, CancellationToken.None);
        if (!baseRes.IsSuccess || !ovRes.IsSuccess)
        {
            AlignResultText = "无法读取基准层或目标层像素";
            return;
        }

        using var baseImg = baseRes.Value;
        using var ovImg = ovRes.Value;
        var res = AlphaEdgeAutoAligner.Align(baseImg, ovImg);
        _pendingAlign = (SelectedStudioLayer, SelectedStudioLayer.OffsetX, SelectedStudioLayer.OffsetY, res.OffsetX, res.OffsetY);
        HasPendingAlign = true;
        AlignResultText = res.IsAmbiguous
            ? $"歧义/低置信度 ({res.Confidence:F2}): 建议 ({res.OffsetX},{res.OffsetY}) — {res.DiagnosticNote}（未自动应用）"
            : $"建议偏移 ({res.OffsetX},{res.OffsetY}) · 置信度 {res.Confidence:F2} — 点击「应用对齐」确认";
    }

    [RelayCommand]
    private async Task ApplyPendingAlignAsync()
    {
        if (_pendingAlign is not { } p) return;
        p.Layer.OffsetX = p.NewX;
        p.Layer.OffsetY = p.NewY;
        HasPendingAlign = false;
        AlignResultText = $"已应用偏移 ({p.NewX},{p.NewY})";
        await RefreshStudioPreviewAsync();
    }

    [RelayCommand]
    private async Task RevertPendingAlignAsync()
    {
        if (_pendingAlign is not { } p) return;
        p.Layer.OffsetX = p.PrevX;
        p.Layer.OffsetY = p.PrevY;
        _pendingAlign = null;
        HasPendingAlign = false;
        AlignResultText = "已撤销对齐";
        await RefreshStudioPreviewAsync();
    }

    [RelayCommand]
    private void StudioZoomIn()
    {
        StudioFitToView = false;
        StudioZoom = Math.Clamp(StudioZoom * 1.25, 0.1, 8);
    }

    [RelayCommand]
    private void StudioZoomOut()
    {
        StudioFitToView = false;
        StudioZoom = Math.Clamp(StudioZoom / 1.25, 0.1, 8);
    }

    [RelayCommand]
    private void StudioZoomReset()
    {
        StudioFitToView = false;
        StudioZoom = 1.0;
    }

    [RelayCommand]
    public async Task RefreshStudioPreviewAsync()
    {
        if (StudioLayers.Count == 0)
        {
            var oldEmpty = StudioPreviewBitmap;
            StudioPreviewBitmap = null;
            oldEmpty?.Dispose();
            return;
        }

        var comp = BuildCurrentComposition();
        var snapshot = _studio.CreateSnapshot();
        var res = await _compositor.RenderAsync(
            comp,
            (l, ct) => StudioSessionManager.ResolveLayerFromSnapshotAsync(l, snapshot, _studio.AuthorizedBaseDir, ResourceLimits.Default, ct),
            new SpriteRenderOptions(TrimTransparent: false));
        if (!res.IsSuccess)
        {
            AddDiagnostic(res.Error!);
            StudioHint = $"预览合成提示: {res.Error!.Message}";
            return;
        }

        using var decoded = res.Value;
        var png = _compositor.EncodePng(decoded);
        if (!png.IsSuccess)
        {
            AddDiagnostic(png.Error!);
            return;
        }

        var old = StudioPreviewBitmap;
        using var ms = new MemoryStream(png.Value, writable: false);
        StudioPreviewBitmap = new Bitmap(ms);
        old?.Dispose();
    }

    public async Task ExportStudioImageAsync(string outputPath, bool webp)
    {
        if (StudioLayers.Count == 0) return;
        var comp = BuildCurrentComposition();
        var snapshot = _studio.CreateSnapshot();
        var res = await _compositor.RenderAsync(
            comp,
            (l, ct) => StudioSessionManager.ResolveLayerFromSnapshotAsync(l, snapshot, _studio.AuthorizedBaseDir, ResourceLimits.Default, ct),
            new SpriteRenderOptions(TrimTransparent: TrimOnExport));
        if (!res.IsSuccess)
        {
            AddDiagnostic(res.Error!);
            StatusText = $"导出失败: {res.Error!.Message}";
            return;
        }

        using var img = res.Value;
        var encoded = webp ? _compositor.EncodeWebP(img) : _compositor.EncodePng(img);
        if (!encoded.IsSuccess)
        {
            AddDiagnostic(encoded.Error!);
            return;
        }

        await File.WriteAllBytesAsync(outputPath, encoded.Value);
        StatusText = $"立绘已导出: {outputPath} ({img.Width}×{img.Height})";
    }

    [RelayCommand]
    private void MoveSelectedLayerUp()
    {
        if (SelectedStudioLayer is null) return;
        int idx = StudioLayers.IndexOf(SelectedStudioLayer);
        if (idx <= 0) return;
        StudioLayers.Move(idx, idx - 1);
        ReindexLayers();
        BumpStudioRevision();
        _ = RefreshStudioPreviewAsync();
    }

    [RelayCommand]
    private void MoveSelectedLayerDown()
    {
        if (SelectedStudioLayer is null) return;
        int idx = StudioLayers.IndexOf(SelectedStudioLayer);
        if (idx < 0 || idx >= StudioLayers.Count - 1) return;
        StudioLayers.Move(idx, idx + 1);
        ReindexLayers();
        BumpStudioRevision();
        _ = RefreshStudioPreviewAsync();
    }

    public async Task NudgeSelectedLayerAsync(int dx, int dy)
    {
        if (SelectedStudioLayer is null) return;
        SelectedStudioLayer.OffsetX += dx;
        SelectedStudioLayer.OffsetY += dy;
        await RefreshStudioPreviewAsync();
    }

    [RelayCommand]
    private async Task ImportDiscoveredPlaintextKeyAsync()
    {
        if (DiscoveredPlaintextKey is not { } key) return;
        var ov = new UserKeyOverride(
            Guid.NewGuid().ToString("N")[..12],
            key.Label,
            key.EngineId,
            key.MatchGameFolder,
            new Dictionary<string, string> { [key.KeyName] = key.KeyValue });
        await _catalog.SaveUserOverrideAsync(ov);
        DiscoveredPlaintextKey = null;
        RefreshCatalogCollections();
        StatusText = $"已从 {key.RelativePath} 自动导入密钥（{key.EngineFamily}）";
    }

    public async Task ImportSystemJsonAsync(string filePath)
    {
        var parsed = PlaintextConfigKeyDetector.TryReadSystemJsonFile(filePath, _lastOpenedRoot);
        if (!parsed.IsSuccess)
        {
            AddDiagnostic(parsed.Error!);
            StatusText = $"导入 System.json 失败：{parsed.Error!.Message}";
            return;
        }

        var key = parsed.Value;
        var ov = new UserKeyOverride(
            Guid.NewGuid().ToString("N")[..12],
            key.Label,
            key.EngineId,
            key.MatchGameFolder,
            new Dictionary<string, string> { [key.KeyName] = key.KeyValue });
        await _catalog.SaveUserOverrideAsync(ov);
        if (DiscoveredPlaintextKey is not null &&
            string.Equals(DiscoveredPlaintextKey.EngineId, key.EngineId, StringComparison.OrdinalIgnoreCase))
        {
            DiscoveredPlaintextKey = null;
        }
        RefreshCatalogCollections();
        StatusText = $"已从 System.json 导入密钥：{ov.Label}";
    }

    public async Task ImportKeyOverridesJsonAsync(string filePath)
    {
        var res = await _catalog.ImportUserOverridesAsync(filePath);
        if (!res.IsSuccess)
        {
            AddDiagnostic(res.Error!);
            StatusText = $"导入密钥方案失败：{res.Error!.Message}";
            return;
        }

        RefreshCatalogCollections();
        StatusText = $"已导入 {res.Value} 条密钥方案到本地 schemes.user.json";
    }

    public async Task ExportKeyOverridesJsonAsync(string outputPath)
    {
        var res = await _catalog.ExportUserOverridesAsync(outputPath);
        if (!res.IsSuccess)
        {
            AddDiagnostic(res.Error!);
            StatusText = $"导出密钥方案失败：{res.Error!.Message}";
            return;
        }

        StatusText = $"已导出 {res.Value} 条密钥方案：{outputPath}";
    }

    [RelayCommand]
    private async Task AddUserKeyOverrideAsync()
    {
        if (string.IsNullOrWhiteSpace(NewOverrideKeyName) || string.IsNullOrWhiteSpace(NewOverrideKeyValue))
        {
            StatusText = "请输入密钥名称和密钥值";
            return;
        }

        ValidateKeyValue();
        if (KeyValidationError is not null)
        {
            StatusText = $"密钥格式不正确：{KeyValidationError}";
            return;
        }

        string value = UiFormat.TryGetHexLength(_keyFormatHintRaw, out _)
            ? UiFormat.NormalizeHex(NewOverrideKeyValue)
            : NewOverrideKeyValue.Trim();

        var ov = new UserKeyOverride(
            Guid.NewGuid().ToString("N")[..12],
            string.IsNullOrWhiteSpace(NewOverrideLabel) ? NewOverrideEngineId : NewOverrideLabel.Trim(),
            NewOverrideEngineId.Trim(),
            string.IsNullOrWhiteSpace(NewOverrideFolderMatch) ? null : NewOverrideFolderMatch.Trim(),
            new Dictionary<string, string> { [NewOverrideKeyName.Trim()] = value });

        await _catalog.SaveUserOverrideAsync(ov);
        NewOverrideKeyValue = string.Empty;
        RevealKeyPassword = false;
        RefreshCatalogCollections();
        StatusText = $"已保存密钥覆盖: {ov.Label}";
        if (_pendingKeyRetry is not null)
        {
            HasPendingKeyRetry = true;
            StatusText += " — 点击「返回资源解包并重试打开」";
        }
    }

    [RelayCommand]
    private async Task RemoveUserKeyOverrideAsync(UserKeyOverride? item)
    {
        if (item is null) return;
        await _catalog.RemoveUserOverrideAsync(item.Id);
        RefreshCatalogCollections();
        StatusText = $"已移除密钥覆盖: {item.Label}";
    }

    public async Task ExportCurrentAudioAsync(string outputPath, bool convertToWav)
    {
        if (_currentAudioBytes is null || string.IsNullOrEmpty(_currentAudioExt)) return;
        byte[] bytes = _currentAudioBytes;
        string ext = _currentAudioExt;
        IsBusy = true;
        try
        {
            if (convertToWav)
            {
                AudioStatus = "正在转换为 WAV…";
                byte[] wav = await Task.Run(() => AudioPreviewService.ConvertToWavBytes(bytes, ext));
                await File.WriteAllBytesAsync(outputPath, wav);
                AudioStatus = $"已导出 WAV ({FormatSize(wav.Length)})";
                StatusText = $"音频已转为 WAV：{outputPath}";
            }
            else
            {
                await File.WriteAllBytesAsync(outputPath, bytes);
                AudioStatus = $"已保存音频 ({ext}, {FormatSize(bytes.Length)})";
                StatusText = $"音频已保存：{outputPath}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void PlayAudioPreview()
    {
        if (_currentAudioBytes is null || string.IsNullOrEmpty(_currentAudioExt)) return;
        try
        {
            _audioPlayer.PlayBytes(_currentAudioBytes, _currentAudioExt);
            AudioStatus = $"正在播放 ({_currentAudioExt})";
        }
        catch (Exception ex)
        {
            AudioStatus = $"播放失败（可配置并启用外部 vgmstream-cli 转换）: {ex.Message}";
            AddDiagnostic(DiagnosticMessage.Warn(DiagnosticCode.UnsupportedVariant, AudioStatus, SelectedFileNode?.Name));
        }
    }

    [RelayCommand]
    private void StopAudioPreview()
    {
        _audioPlayer.Stop();
        if (HasAudioPreview) AudioStatus = $"已停止 ({_currentAudioExt})";
    }

    [RelayCommand]
    private void ClearDiagnostics()
    {
        _diagSink.Clear();
        Diagnostics.Clear();
        RecountDiagnostics();
    }

    private void AttachLayerHandler(StudioLayerViewModel layer)
    {
        layer.PropertyChanged += (_, args) =>
        {
            if (_suppressLayerRefresh) return;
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
                BumpStudioRevision();
                _ = RefreshStudioPreviewAsync();
            }
        };
    }

    private void LoadComposition(SpriteCompositionDefinition def, string? baseDir)
    {
        BumpStudioRevision();
        _studio.AuthorizedBaseDir = baseDir;
        StudioTitle = def.Name;
        StudioCanvasWidth = Math.Max(1, def.CanvasWidth);
        StudioCanvasHeight = Math.Max(1, def.CanvasHeight);
        StudioGroups.Clear();
        foreach (var g in def.Groups) StudioGroups.Add(g);
        var exclSet = def.Groups.Where(g => g.MutuallyExclusive).Select(g => g.GroupId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        StudioLayers.Clear();
        foreach (var l in def.Layers.OrderBy(x => x.ZIndex))
        {
            StudioLayers.Add(CreateTrackedLayer(l, l.GroupId is not null && exclSet.Contains(l.GroupId)));
        }
        SelectedStudioLayer = StudioLayers.FirstOrDefault();
    }

    private SpriteCompositionDefinition BuildCurrentComposition() => new(
        "studio-active",
        StudioTitle,
        Math.Max(1, StudioCanvasWidth),
        Math.Max(1, StudioCanvasHeight),
        StudioGroups.ToArray(),
        StudioLayers.Select(l => l.ToDefinition()).ToArray());

    private void ReindexLayers()
    {
        for (int i = 0; i < StudioLayers.Count; i++) StudioLayers[i].ZIndex = i;
    }

    private void RefreshCatalogCollections()
    {
        BuiltInSchemes.Clear();
        KeyedSchemes.Clear();
        foreach (var s in _catalog.BuiltIn.Schemes)
        {
            BuiltInSchemes.Add(s);
            if (s.Parameters.Count > 0) KeyedSchemes.Add(s);
        }
        UserOverrides.Clear();
        foreach (var u in _catalog.UserOverrides) UserOverrides.Add(u);
    }

    private OperationContext BuildContext(string? gameFolder, CancellationToken ct, IProgress<OperationProgress>? progress = null) => new()
    {
        CancellationToken = ct,
        Progress = progress,
        Diagnostics = _diagSink,
        Keys = _catalog.BuildKeyProvider(gameFolder)
    };

    private void AddDiagnostic(DiagnosticMessage d)
    {
        _diagSink.Report(d);
        Diagnostics.Insert(0, d);
        while (Diagnostics.Count > 500) Diagnostics.RemoveAt(Diagnostics.Count - 1);
        RecountDiagnostics();
    }

    private void RecountDiagnostics()
    {
        ErrorCount = Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        WarningCount = Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);
        OnPropertyChanged(nameof(HasWarningsOrErrors));
        OnPropertyChanged(nameof(DiagnosticsBadgeText));
    }

    private static string DecodeTextSmart(byte[] bytes, out string encodingName)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encodingName = "UTF-8 BOM";
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            encodingName = "UTF-16 LE";
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            encodingName = "UTF-16 BE";
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            var utf8Strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            string s = utf8Strict.GetString(bytes);
            encodingName = "UTF-8";
            return s;
        }
        catch (DecoderFallbackException)
        {
            encodingName = "Shift-JIS (CP932)";
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }

    private static string FormatSize(long? bytes) => UiFormat.Size(bytes);

    private StudioLayerViewModel CreateTrackedLayer(SpriteLayerDefinition def, bool mutuallyExclusive = false)
    {
        var vm = new StudioLayerViewModel(def, mutuallyExclusive);
        AttachLayerHandler(vm);
        return vm;
    }

    public async ValueTask DisposeAsync()
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _audioPlayer.Dispose();
        var oldPreview = PreviewBitmap;
        PreviewBitmap = null;
        oldPreview?.Dispose();
        var oldStudio = StudioPreviewBitmap;
        StudioPreviewBitmap = null;
        oldStudio?.Dispose();
        _activeCts?.Dispose();
        _studioSaveGate.Dispose();
        if (_vfs is not null) await _vfs.DisposeAsync();
    }
}
