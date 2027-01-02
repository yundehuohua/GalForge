using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Audio;
using GalForge.App.Collections;
using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxDiagnosticsCount = 500;
    private const int SearchDebounceMs = 140;
    private const int StudioRefreshCoalesceMs = 24;
    private const int MaxCollectDirectoryDepth = 64;
    private const int TabCount = 5;

    private readonly FormatRegistry _registry;
    private readonly EngineDetector _detector;
    private readonly GlobalSearchService _globalSearchService;
    private readonly ThumbnailCacheService _thumbnailCache;
    private readonly ExtractionOrchestrator _extractor;
    private readonly IExtractionService _extractionService;
    private readonly IExternalToolRunner _externalToolRunner;
    private readonly ISchemeCatalog _catalog;
    private readonly ISpriteCompositor _compositor;
    private readonly IRuntimeKeyExtractor _runtimeKeyExtractor;
    private readonly RecentPathsStore _recentStore;
    // Store operations are serialized, but their UI continuations may arrive out of order.
    private long _recentRevision;
    private readonly AppSettingsStore _settingsStore;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<Task> _background = [];
    private TaskCompletionSource? _busyCompletion;
    private Task<bool>? _closeCheck;
    private Task? _disposeTask;
    public IUserInteractionService? InteractionService { get; set; }
    public bool IsClosing { get; private set; }
    public bool CanOpenRoot => !IsBusy && !IsClosing && !IsInitializing;

    [ObservableProperty]
    private bool _isInitializing;

    partial void OnIsInitializingChanged(bool value) => NotifyOperationAvailability();

    [ObservableProperty] private bool _isRailExpanded;
    [ObservableProperty] private string _dragOverlayTitle = "松开鼠标以打开";
    [ObservableProperty] private string _dragOverlaySubtitle = "支持游戏目录、资源封包、图像或元数据";
    [ObservableProperty] private bool _isDragRejected;
    private readonly ForwardingDiagnosticSink _diagSink;

    private VirtualFileSystem? _vfs;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _navCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _batchSummaryDebounceCts;
    private CancellationTokenSource? _studioRenderCts;
    private long _busyOpSeq;
    private long _previewSeq;
    private long _autoPlayPreviewSeq;
    private long _studioRenderSeq;
    private int _disposed;
    private string? _lastOpenedRoot;
    private readonly StudioSessionManager _studio = new();
    private readonly SemaphoreSlim _studioSaveGate = new(1, 1);
    private bool _suppressLayerRefresh;
    private bool _suppressTreeSelectionLoad;
    private bool _suppressFileSelectionPreview;
    private bool _suppressSearchFilter;
    private readonly AudioPreviewService _audioPlayer;
    private readonly Services.VideoExternalPlayerService _videoPlayer = new();
    public GlobalSearchDialogViewModel GlobalSearchDialogVm { get; }
    private ActiveAnimationHandle? _activeAnimationHandle;
    private readonly object _disposeLock = new();
    private DispatcherTimer? _animationTimer;
    private bool _suppressAnimationRender;
    private byte[]? _currentAudioBytes;
    private string? _currentAudioExt;
    public string CurrentAudioSuggestedExtension => _currentAudioExt ?? ".ogg";
    public string CurrentAudioBaseName => Path.GetFileNameWithoutExtension(SelectedFileNode?.Name ?? "audio");

    // Tab navigation (explicit clamping so Avalonia selection never drops to -1 / blank page)
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ThemeLabel), nameof(SelectedThemeIndex))] private bool _isDarkTheme = true;
    public string ThemeLabel => IsDarkTheme ? "暗色" : "亮色";
    public int SelectedThemeIndex
    {
        get => IsDarkTheme ? 0 : 1;
        set
        {
            if (value is 0 or 1) IsDarkTheme = value == 0;
        }
    }
    public string FormatCoverageSummaryText =>
        $"{_registry.ArchiveFormats.Count:N0} 种归档 · {_registry.ImageDecoders.Count:N0} 种图像 · {_registry.AudioDecoders.Count:N0} 种音频";
    [ObservableProperty] private bool _isDragOver;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowDragHintInHeader))] private bool _hasOpenedRoot;
    public bool ShowDragHintInHeader => !HasOpenedRoot && !IsBusy;
    [ObservableProperty] private string _rootLabel = string.Empty;
    [ObservableProperty] private string _openedRootPath = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FooterText))] private string _statusText = "就绪 — 拖入游戏目录或资源包开始浏览";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowIndeterminateProgress))] private bool _isProgressIndeterminate;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowDragHintInHeader))] private bool _isBusy;

    // Recent opened paths
    public BulkObservableCollection<RecentPathEntry> RecentPaths { get; } = [];
    public bool HasRecentPaths => RecentPaths.Count > 0;

    // Explorer layout toggles (useful on narrow windows)
    [ObservableProperty] private bool _showTreePane = true;
    [ObservableProperty] private bool _showInspectorPane = true;
    [ObservableProperty] private bool _isEngineBannerExpanded;

    // Explorer navigation, sorting, filtering & multi-selection
    private enum NavigationHistoryMode { PushCurrent, Back, Forward, None }
    private long _navSeq;
    private VfsTreeNodeViewModel? _committedTreeNode;
    private readonly Stack<VfsTreeNodeViewModel> _backStack = new();
    private readonly Stack<VfsTreeNodeViewModel> _forwardStack = new();
    private readonly Dictionary<string, DiagnosticMessage> _containerFailures = new(StringComparer.Ordinal);
    private readonly List<VfsNode> _selectedFileNodes = [];
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; } = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NavigateUpCommand))] private bool _canNavigateUp;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NavigateBackCommand))] private bool _canNavigateBack;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NavigateForwardCommand))] private bool _canNavigateForward;
    [ObservableProperty] private string _entryCountText = string.Empty;
    [ObservableProperty] private string _entryEmptyText = "此目录为空";
    [ObservableProperty] private bool _hasVisibleEntries;
    [ObservableProperty] private bool _hasExtractableEntries;
    [ObservableProperty] private string _extractListButtonText = "解包当前列表";
    [ObservableProperty] private string _extractSelectedButtonText = "解包选中项…";
    [ObservableProperty] private string _sendToStudioButtonText = "送入立绘合成";
    [ObservableProperty] private bool _extractIncludeArchives = true;
    [ObservableProperty] private EntrySortColumn _sortColumn = EntrySortColumn.Name;
    [ObservableProperty] private bool _sortDescending;

    public string SortNameHeader => SortColumn == EntrySortColumn.Name ? (SortDescending ? "名称 ▼" : "名称 ▲") : "名称";
    public string SortTypeHeader => SortColumn == EntrySortColumn.Type ? (SortDescending ? "类型 ▼" : "类型 ▲") : "类型";
    public string SortSizeHeader => SortColumn == EntrySortColumn.Size ? (SortDescending ? "大小 ▼" : "大小 ▲") : "大小";

    // Filter chip labels with live counts
    [ObservableProperty] private string _filterAllLabel = "全部";
    [ObservableProperty] private string _filterImageLabel = "图像";
    [ObservableProperty] private string _filterAudioLabel = "音频";
    [ObservableProperty] private string _filterVideoLabel = "视频";
    [ObservableProperty] private string _filterTextLabel = "文本/脚本";
    [ObservableProperty] private string _filterSpriteLabel = "立绘元数据";
    [ObservableProperty] private string _filterArchiveLabel = "封包";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowImageFilter))] private bool _hasImageEntries;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowAudioFilter))] private bool _hasAudioEntries;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowVideoFilter))] private bool _hasVideoEntries;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTextFilter))] private bool _hasTextEntries;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSpriteFilter))] private bool _hasSpriteEntries;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowArchiveFilter))] private bool _hasArchiveEntries;
    public bool ShowImageFilter => HasImageEntries || MediaFilterIndex == 1;
    public bool ShowAudioFilter => HasAudioEntries || MediaFilterIndex == 2;
    public bool ShowVideoFilter => HasVideoEntries || MediaFilterIndex == 3;
    public bool ShowTextFilter => HasTextEntries || MediaFilterIndex == 4;
    public bool ShowSpriteFilter => HasSpriteEntries || MediaFilterIndex == 5;
    public bool ShowArchiveFilter => HasArchiveEntries || MediaFilterIndex == 6;

    // Smart jump hint when root/current folder has no direct archives but scan found samples inside subfolders
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSuggestedJump))] private string? _suggestedJumpSamplePath;
    [ObservableProperty] private string _suggestedJumpLabel = string.Empty;
    public bool HasSuggestedJump => !string.IsNullOrEmpty(SuggestedJumpSamplePath);

    public bool HasSelection => _selectedFileNodes.Count > 0 || SelectedFileNode is not null;
    public bool IsMultiSelection => _selectedFileNodes.Count > 1;
    public bool CanExtractSelected => !IsBusy && GetEffectiveSelectedNodes().Any(static n =>
        UiFormat.IsContainer(n) || !UiFormat.IsUnavailable(n));
    public bool CanExtractCurrentList => !IsBusy && HasExtractableEntries;
    public bool HasFileSelection => SelectedFileNode is { } n && !UiFormat.IsContainer(n) &&
        !UiFormat.IsUnavailable(n);
    public bool CanSendSelectedToStudio => !IsBusy && GetEffectiveSelectedNodes().Any(UiFormat.CanSendToStudio);
    public bool CanBatchComposeSelectedMetadata => !IsBusy && _vfs is not null && GetEffectiveSelectedNodes().Any(UiFormat.IsSpriteMetadata);
    [ObservableProperty] private string _batchComposeSelectedButtonText = "批量合成立绘…";
    public bool ShowInspectorActionFooter => HasFileSelection || IsMultiSelection;
    public bool HasSearchQuery => !string.IsNullOrEmpty(SearchQuery);

    // Explorer & Inspector state
    [ObservableProperty] private string _inspectionSummary = "尚未打开游戏目录或压缩包";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSearchQuery))] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _mediaFilterIndex;
    [ObservableProperty] private VfsTreeNodeViewModel? _selectedTreeNode;
    [ObservableProperty] private VfsNode? _selectedFileNode;
    [ObservableProperty] private Bitmap? _previewBitmap;
    [ObservableProperty] private string _previewText = string.Empty;
    [ObservableProperty] private string _previewInfo = "选择左侧文件以预览";
    [ObservableProperty] private bool _decodeImagesOnExtract = true;
    [ObservableProperty] private bool _hasAudioPreview;
    [ObservableProperty] private string _audioStatus = string.Empty;
    [ObservableProperty] private bool _hasVideoPreview;
    [ObservableProperty] private string _videoStatus = string.Empty;
    [ObservableProperty] private bool _isVideoOpening;
    [ObservableProperty] private bool _videoRequiresSpecializedPlayer;
    [ObservableProperty] private InspectorState _inspectorState = InspectorState.None;
    [ObservableProperty] private ProtectionHint? _activeProtectionHint;
    [ObservableProperty] private FolderSummary? _currentFolderSummary;
    [ObservableProperty] private EngineInspectionItem? _selectedEngine;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewZoomText))] private bool _previewFitToPane = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewZoomText))] private double _previewZoom = 1.0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewZoomText))] private double _previewFitScale = 1.0;
    public string PreviewZoomText => $"{(PreviewFitToPane ? PreviewFitScale : PreviewZoom) * 100:0}%";
    [ObservableProperty] private bool _previewCheckerboard = true;
    [ObservableProperty] private bool _previewTruncated;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewTextWrapping))] private bool _previewTextWrap = true;
    public Avalonia.Media.TextWrapping PreviewTextWrapping => PreviewTextWrap ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap;
    [ObservableProperty] private string _previewHex = string.Empty;
    [ObservableProperty] private string? _previewNote;
    [ObservableProperty] private string _previewErrorText = string.Empty;

    // Interactive skeletal animation preview (Live2D Cubism & Spine)
    public ObservableCollection<AnimationClipInfo> AnimationClips { get; } = [];
    public ObservableCollection<string> AnimationSkins { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AnimationPlayButtonLabel))] private bool _hasAnimationPreview;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AnimationPlayButtonLabel))] private bool _isAnimationPlaying;
    [ObservableProperty] private AnimationClipInfo? _selectedAnimationClip;
    [ObservableProperty] private string? _selectedAnimationSkin;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AnimationTimeLabel))] private double _animationTimeSeconds;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AnimationTimeLabel), nameof(HasAnimationDuration))] private double _animationDurationSeconds;
    public bool HasAnimationDuration => AnimationDurationSeconds > 0.001;
    public string AnimationPlayButtonLabel => IsAnimationPlaying ? "暂停" : "播放";
    public string AnimationTimeLabel => $"{AnimationTimeSeconds:0.00}s / {AnimationDurationSeconds:0.00}s";

    // Multi-frame preview support (for .g00 / .pimg / .hg3 / .crx decoded image sets)
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewSubImageLabel), nameof(HasMultiplePreviewFrames)),
     NotifyCanExecuteChangedFor(nameof(PrevPreviewFrameCommand)), NotifyCanExecuteChangedFor(nameof(NextPreviewFrameCommand))]
    private int _previewSubImageIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewSubImageLabel), nameof(HasMultiplePreviewFrames)),
     NotifyCanExecuteChangedFor(nameof(PrevPreviewFrameCommand)), NotifyCanExecuteChangedFor(nameof(NextPreviewFrameCommand))]
    private int _previewSubImageCount;
    public bool HasMultiplePreviewFrames => PreviewSubImageCount > 1;
    public string PreviewSubImageLabel => PreviewSubImageCount > 1 ? $"{PreviewSubImageIndex + 1} / {PreviewSubImageCount}" : string.Empty;

    public ObservableCollection<VfsTreeNodeViewModel> TreeRoots { get; } = [];
    public BulkObservableCollection<VfsNode> VisibleEntries { get; } = [];
    private readonly List<VfsNode> _allCurrentEntries = [];
    public BulkObservableCollection<EngineInspectionItem> DetectedEngines { get; } = [];
    public event EventHandler<VfsNode?>? EntryListResetRequested;

    // Sprite Studio state
    [ObservableProperty] private string _studioTitle = "未加载立绘项目";
    [ObservableProperty] private int _studioCanvasWidth = 1024;
    [ObservableProperty] private int _studioCanvasHeight = 1024;
    [ObservableProperty] private Bitmap? _studioPreviewBitmap;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RemoveSelectedLayerCommand), nameof(ResetSelectedLayerOffsetCommand),
        nameof(MoveSelectedLayerUpCommand), nameof(MoveSelectedLayerDownCommand),
        nameof(MoveSelectedLayerToBackCommand), nameof(MoveSelectedLayerToFrontCommand))]
    private StudioLayerViewModel? _selectedStudioLayer;
    [ObservableProperty] private bool _trimOnExport = true;
    [ObservableProperty] private int _studioTrimPadding;
    [ObservableProperty] private bool _limitStudioExportSize;
    [ObservableProperty] private int _studioMaxExportWidth = 2048;
    [ObservableProperty] private int _studioMaxExportHeight = 2048;
    [ObservableProperty] private bool _psdExportVisibleOnly;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StudioZoomText))] private double _studioZoom = 1.0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StudioZoomText))] private double _studioFitScale = 1.0;
    public string StudioZoomText => $"{(StudioFitToView ? StudioFitScale : StudioZoom) * 100:0}%";
    [ObservableProperty] private bool _showStudioLayersPane = true;
    [ObservableProperty] private bool _showStudioPropertiesPane = true;
    [ObservableProperty] private bool _isStudioDirty;
    public string StudioCanvasDimensionText => $"{StudioCanvasWidth} × {StudioCanvasHeight}";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StudioZoomText))] private bool _studioFitToView = true;
    [ObservableProperty] private bool _showCheckerboard = true;
    public bool HasStudioLayers => StudioLayers.Count > 0;
    public int StudioLayerCount => StudioLayers.Count;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasStudioLayerFilter))]
    private string _studioLayerSearchQuery = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasStudioLayerFilter))]
    private bool _showOnlyVisibleStudioLayers;
    public bool HasStudioLayerFilter => !string.IsNullOrWhiteSpace(StudioLayerSearchQuery) || ShowOnlyVisibleStudioLayers;
    public string StudioLayerCountText => HasStudioLayerFilter
        ? $"{FilteredStudioLayers.Count}/{StudioLayers.Count}"
        : $"{StudioLayers.Count}";
    [ObservableProperty] private string _studioHint = "可从资源浏览器点击「送入立绘合成」，或导入 PNG 图层 / 目录(智能分组)";
    [ObservableProperty] private string _batchTemplate = "{name}_{index:D4}.png";
    [ObservableProperty] private string _studioBatchComboSummary = string.Empty;
    [ObservableProperty] private string _studioBatchSampleName = string.Empty;
    [ObservableProperty] private bool _inferStudioGroups;
    [ObservableProperty] private string _studioBatchButtonText = "合成全部";
    public bool HasStudioVariantAxes => StudioVariantAxes.Count > 0;
    public bool HasActiveBatchSubsetFilter => StudioVariantAxes.Any(a => a.HasSubsetFilter);
    private string? _studioSourceFormatId;
    private IReadOnlyList<SpriteVariantAxis>? _studioVariantAxes;
    private SpriteVariantInspection? _studioVariantInspection;
    private bool _suppressVariantApply;
    private readonly Random _variantRandom = new();
    [ObservableProperty] private bool _hasPendingAlign;
    [ObservableProperty] private string _alignResultText = string.Empty;
    private (StudioLayerViewModel Layer, long Revision, int PrevX, int PrevY, int NewX, int NewY, long? AppliedRevision)? _pendingAlign;
    public IReadOnlyList<SpriteBlendMode> BlendModes { get; } = Enum.GetValues<SpriteBlendMode>();
    public BulkObservableCollection<StudioLayerViewModel> StudioLayers { get; } = [];
    public BulkObservableCollection<StudioLayerViewModel> FilteredStudioLayers { get; } = [];
    public ObservableCollection<SpriteGroupDefinition> StudioGroups { get; } = [];
    public ObservableCollection<StudioVariantAxisViewModel> StudioVariantAxes { get; } = [];
    public ObservableCollection<StudioTemplateTokenViewModel> StudioTemplateTokens { get; } = [];

    // Schemes & Keys state
    public BulkObservableCollection<SchemeCatalogEntry> BuiltInSchemes { get; } = [];
    public BulkObservableCollection<SchemeCatalogEntry> FilteredBuiltInSchemes { get; } = [];
    public BulkObservableCollection<SchemeCatalogEntry> KeyedSchemes { get; } = [];
    public BulkObservableCollection<UserKeyOverride> UserOverrides { get; } = [];
    public bool HasUserOverrides => UserOverrides.Count > 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSchemeSearchQuery))] private string _schemeSearchQuery = string.Empty;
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

    // Runtime key extraction state
    public BulkObservableCollection<RuntimeKeyCandidateView> RuntimeKeyCandidates { get; } = [];
    public bool HasRuntimeKeyCandidates => RuntimeKeyCandidates.Count > 0;
    [ObservableProperty] private string _runtimeKeyStatus = string.Empty;
    [ObservableProperty] private bool _isExtractingRuntimeKey;
    [ObservableProperty] private int _runtimeKeyDelaySeconds = 8;
    [ObservableProperty] private string _runtimeKeyArguments = string.Empty;
    private CancellationTokenSource? _runtimeKeyCts;
    private long _runtimeKeySeq;
    private RuntimeKeyContext? _runtimeKeyContext;
    private bool _suppressKeySchemeHintClear;
    public bool ShowCancelButton => IsBusy || IsExtractingRuntimeKey || BrowseStatus != null;

    private sealed record RuntimeKeyContext(
        long Seq,
        string GameFolder,
        string FormatId,
        string KeyName,
        string EngineFamily,
        VfsNodeId? NodeId);

    // External Tools state (disabled by default)
    [ObservableProperty] private bool _vgmstreamEnabled;
    [ObservableProperty] private string _vgmstreamPath = string.Empty;
    [ObservableProperty] private string _vgmstreamArgs = "-o {output_file} {input}";
    [ObservableProperty] private string _externalToolsNote = "默认禁用外部工具。仅在用户显式启用并指定可信可执行文件路径时才会调用。";

    public MainWindowViewModel(
        FormatRegistry registry,
        EngineDetector detector,
        ExtractionOrchestrator extractor,
        IExtractionService extractionService,
        IExternalToolRunner externalToolRunner,
        ISchemeCatalog catalog,
        ISpriteCompositor compositor,
        IRuntimeKeyExtractor runtimeKeyExtractor,
        ArchiveRepackService repackService,
        ImageConversionService imageConversionService,
        ScriptWritebackService? scriptWritebackService = null,
        RecentPathsStore? recentStore = null,
        AppSettingsStore? settingsStore = null,
        AudioPreviewService? audioPlayer = null,
        IAppUpdateService? updateService = null,
        GlobalSearchService? globalSearchService = null,
        ThumbnailCacheService? thumbnailCache = null)
    {
        _updateService = updateService ?? NullAppUpdateService.Instance;
        CanApplyUpdateInPlace = _updateService.CanApplyInPlace;
        UpdateInPlaceHint = _updateService.InPlaceUnavailableReason ?? string.Empty;
        _recentStore = recentStore ?? new();
        _settingsStore = settingsStore ?? new();
        _registry = registry;
        _globalSearchService = globalSearchService ?? new GlobalSearchService(registry);
        _thumbnailCache = thumbnailCache ?? new ThumbnailCacheService(registry);
        _repackService = repackService;
        _imageConversionService = imageConversionService;
        _previewLoader = new ResourcePreviewLoader(registry);
        _detector = detector;
        GlobalSearchDialogVm = new GlobalSearchDialogViewModel(
            _globalSearchService,
            () => _lastOpenedRoot,
            GetCurrentContainerSegments,
            GetCurrentLocationLabel,
            (root, ct) => BuildContext(root, ct),
            NavigateToGlobalSearchHitAsync);
        _extractor = extractor;
        _extractionService = extractionService;
        _externalToolRunner = externalToolRunner;
        _catalog = catalog;
        _compositor = compositor;
        _runtimeKeyExtractor = runtimeKeyExtractor;
        _diagSink = new ForwardingDiagnosticSink(this);
        SelectedRepackWriter = registry.ArchiveWriters.FirstOrDefault();
        SelectedImageEncoder = registry.ImageEncoders.FirstOrDefault();
        if (scriptWritebackService is not null)
            AttachScriptWritebackService(scriptWritebackService);

        _audioPlayer = audioPlayer ?? new AudioPreviewService();
        _audioTimer.Tick += UpdateAudioPosition;
        _audioPlayer.PlaybackEnded += OnAudioPlaybackEnded;
        _audioPlayer.PlaybackFailed += OnAudioPlaybackFailed;
        DetectedEngines.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(PrimaryEngineBadgeText));
            OnPropertyChanged(nameof(PrimaryEngineStatus));
            OnPropertyChanged(nameof(HasPrimaryEngine));
        };

        StudioLayers.CollectionChanged += (_, e) =>
        {
            UpdateLayerSubscriptions(e);
            OnPropertyChanged(nameof(HasStudioLayers));
            OnPropertyChanged(nameof(StudioLayerCount));
            NotifyStudioCommands();
            if (!_suppressLayerRefresh)
            {
                RefreshFilteredStudioLayers();
                BumpStudioRevision();
                RebuildStudioVariantAxes();
                RefreshStudioBatchSummary();
            }
            else
            {
                OnPropertyChanged(nameof(StudioLayerCountText));
            }
            ShowAllLayersCommand.NotifyCanExecuteChanged();
            HideAllLayersCommand.NotifyCanExecuteChanged();
            SoloSelectedLayerCommand.NotifyCanExecuteChanged();
        };
        StudioGroups.CollectionChanged += (_, _) =>
        {
            if (_suppressLayerRefresh) return;
            BumpStudioRevision();
            RebuildStudioVariantAxes();
            RefreshStudioBatchSummary();
        };
        UpdateDiagnosticResult();
        Diagnostics.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasDiagnostics));
            ClearDiagnosticsCommand.NotifyCanExecuteChanged();
        };
        FilteredDiagnostics.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFilteredDiagnostics));
        UserOverrides.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasUserOverrides));
        RuntimeKeyCandidates.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRuntimeKeyCandidates));
        RecentPaths.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRecentPaths));
    }

    private bool _settingsLoaded;

    internal async Task LoadSettingsAsync()
    {
        if (_settingsLoaded) return;
        var settings = await _settingsStore.LoadAsync(_lifetime.Token);
        if (!IsClosing) ApplySettings(settings);
    }

    private void ApplySettings(AppSettings settings)
    {
        _settingsLoaded = false;
        IsRailExpanded = settings.IsRailExpanded;
        IsDarkTheme = settings.IsDarkTheme;
        VgmstreamEnabled = settings.VgmstreamEnabled;
        VgmstreamPath = settings.VgmstreamPath;
        VgmstreamArgs = settings.VgmstreamArgs;
        AutoCheckUpdates = settings.AutoCheckUpdates;
        SkippedUpdateVersion = settings.SkippedUpdateVersion;
        AudioVolumePercent = Math.Clamp(settings.AudioVolume * 100.0, 0.0, 100.0);
        _audioPlayer.Volume = (float)EffectiveAudioVolume;
        AudioLoopSingle = settings.AudioLoopSingle;
        AudioAutoAdvance = !settings.AudioLoopSingle && settings.AudioAutoAdvance;
        IsExplorerGalleryView = settings.IsExplorerGalleryView;
        _settingsLoaded = true;
    }

    public Task InitializeAsync() => Track(InitializeCoreAsync());

    private async Task InitializeCoreAsync()
    {
        if (IsClosing || IsInitializing) return;
        var ct = _lifetime.Token;
        IsInitializing = true;
        try
        {
            _ = Track(LoadRecentAsync(ct));
            // ReloadAsync probes and opens files synchronously before its first read.
            var catalog = Task.Run(() => _catalog.ReloadAsync(ct).AsTask(), ct);
            await Task.WhenAll(LoadSettingsAsync(), catalog);
            if (IsClosing) return;
            RefreshCatalogCollections();
            RefreshSchemePacks();
            SyncCatalogHealthWarnings();
            if (AutoCheckUpdates && _updateService is not NullAppUpdateService)
                _ = Track(RunAutoUpdateCheckAsync(ct));
        }
        finally
        {
            IsInitializing = false;
        }
    }

    private async Task LoadRecentAsync(CancellationToken ct)
    {
        long revision = _recentRevision;
        var recent = await _recentStore.LoadForDisplayAsync(ct);
        if (!ct.IsCancellationRequested && revision == _recentRevision && RecentPaths.Count == 0)
            RecentPaths.ReplaceAll(recent);
    }

    private Task Track(Task task)
    {
        lock (_background) _background.Add(task);
        _ = task.ContinueWith(t =>
        {
            if (t.Exception is { } ex) Trace.TraceError("Background task failed: {0}", ex);
            lock (_background) _background.Remove(t);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    [RelayCommand]
    private void ToggleRailExpanded() => IsRailExpanded = !IsRailExpanded;

    public void SetDragOverlay(DropDecision? decision)
    {
        IsDragRejected = decision?.Kind == DropActionKind.Rejected;
        DragOverlayTitle = decision?.OverlayTitle ?? "松开鼠标以打开";
        DragOverlaySubtitle = decision?.OverlaySubtitle ?? "支持游戏目录、资源封包、图像或元数据";
        IsDragOver = decision is { Kind: not DropActionKind.None };
    }

    public async Task HandleDropDecisionAsync(DropDecision decision)
    {
        SetDragOverlay(null);
        if (decision.Kind == DropActionKind.Rejected) StatusText = decision.OverlayTitle;
        if (!CanOpenRoot) return;
        if (decision.Kind == DropActionKind.OpenRoot && decision.Paths.Count == 1)
            await OpenPathAsync(decision.Paths[0]);
        else if (decision.Kind == DropActionKind.ImportStudioImages)
            await ImportStudioImagesAsync(decision.Paths);
    }

    private Task<bool> ConfirmAsync(string title, string message, string confirmText, bool defaultWhenNoService = false) =>
        InteractionService?.ConfirmAsync(title, message, confirmText, _lifetime.Token) ?? Task.FromResult(defaultWhenNoService);

    public Task<bool> ConfirmCanCloseWindowAsync()
    {
        if (IsClosing) return Task.FromResult(true);
        if (_closeCheck is { IsCompleted: false }) return _closeCheck;
        return _closeCheck = CheckCloseAsync();
    }

    private async Task<bool> CheckCloseAsync()
    {
        if (IsStudioDirty || IsBusy)
        {
            string warning = (IsStudioDirty ? "立绘项目有未保存的修改。" : "") + (IsBusy ? "正在进行的任务将被取消。" : "");
            try
            {
                if (!await ConfirmAsync("确认关闭", warning + "确定关闭窗口吗？", "关闭", defaultWhenNoService: true)) return false;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                ReportError($"无法确认关闭：{ex.Message}");
                return false;
            }
        }
        MarkClosing();
        return true;
    }

    private void MarkClosing()
    {
        if (IsClosing) return;
        IsClosing = true;
        OnPropertyChanged(nameof(IsClosing));
        NotifyOperationAvailability();
    }

    private void NotifyOperationAvailability()
    {
        OnPropertyChanged(nameof(CanOpenRoot));
        RepackCommand.NotifyCanExecuteChanged();
        ConvertImageCommand.NotifyCanExecuteChanged();
        CloseRootCommand.NotifyCanExecuteChanged();
        RefreshCurrentFolderCommand.NotifyCanExecuteChanged();
        OpenRecentPathCommand.NotifyCanExecuteChanged();
        NotifyStudioCommands();
        NotifyAudioCommands();
        NotifyVideoCommands();
        NotifyUpdateState();
    }

    public void ReportError(string message, bool isWarning = false, DiagnosticCode code = DiagnosticCode.IoError)
    {
        StatusText = message;
        AddDiagnostic(isWarning
            ? DiagnosticMessage.Warn(code, message)
            : DiagnosticMessage.Error(code, message));
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value != 0) PauseActiveMediaOnBackground();
        if (value != 2) RevealKeyPassword = false;
        if (value < 0 || value >= TabCount)
        {
            SelectedTabIndex = Math.Clamp(value, 0, TabCount - 1);
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasActiveEntryFilter));
        if (_suppressSearchFilter) return;
        ScheduleDebouncedFilter(value);
    }

    partial void OnMediaFilterIndexChanged(int value)
    {
        OnPropertyChanged(nameof(HasActiveEntryFilter));
        OnPropertyChanged(nameof(ShowImageFilter));
        OnPropertyChanged(nameof(ShowAudioFilter));
        OnPropertyChanged(nameof(ShowVideoFilter));
        OnPropertyChanged(nameof(ShowTextFilter));
        OnPropertyChanged(nameof(ShowSpriteFilter));
        OnPropertyChanged(nameof(ShowArchiveFilter));
        if (_suppressSearchFilter) return;
        CancelSearchDebounce();
        ApplyEntryFilter();
    }

    partial void OnSortColumnChanged(EntrySortColumn value)
    {
        if (_suppressSearchFilter) return;
        NotifySortHeaders();
        CancelSearchDebounce();
        ApplyEntryFilter();
    }

    partial void OnSortDescendingChanged(bool value)
    {
        if (_suppressSearchFilter) return;
        NotifySortHeaders();
        CancelSearchDebounce();
        ApplyEntryFilter();
    }

    partial void OnSchemeSearchQueryChanged(string value) => ApplySchemeFilter();
    partial void OnDiagnosticsFilterIndexChanged(int value) => ApplyDiagnosticsFilter();
    partial void OnStudioTitleChanged(string value) => BumpStudioRevision();
    partial void OnBatchTemplateChanged(string value) => ScheduleStudioBatchSummaryRefresh();
    partial void OnStudioLayerSearchQueryChanged(string value) => RefreshFilteredStudioLayers();
    partial void OnShowOnlyVisibleStudioLayersChanged(bool value) => RefreshFilteredStudioLayers();
    partial void OnInferStudioGroupsChanged(bool value)
    {
        if (!_suppressLayerRefresh)
        {
            RebuildStudioVariantAxes();
            RefreshStudioBatchSummary();
        }
    }
    partial void OnSelectedStudioLayerChanged(StudioLayerViewModel? value)
    {
        _dragLayer = null;
        ClearPendingAlign();
        NotifyStudioCommands();
    }

    partial void OnStudioCanvasWidthChanged(int value)
    {
        OnPropertyChanged(nameof(StudioCanvasDimensionText));
        int clamped = Math.Clamp(value, 1, Math.Min(16384, MaxCanvasPixels / StudioCanvasHeight));
        if (clamped != value)
        {
            StudioCanvasWidth = clamped;
            return;
        }
        BumpStudioRevision();
        if (!_suppressLayerRefresh && StudioLayers.Count > 0) ScheduleStudioPreviewRefresh(120);
    }

    partial void OnStudioCanvasHeightChanged(int value)
    {
        OnPropertyChanged(nameof(StudioCanvasDimensionText));
        int clamped = Math.Clamp(value, 1, Math.Min(16384, MaxCanvasPixels / StudioCanvasWidth));
        if (clamped != value)
        {
            StudioCanvasHeight = clamped;
            return;
        }
        BumpStudioRevision();
        if (!_suppressLayerRefresh && StudioLayers.Count > 0) ScheduleStudioPreviewRefresh(120);
    }

    partial void OnHasExtractableEntriesChanged(bool value) => OnPropertyChanged(nameof(CanExtractCurrentList));

    partial void OnIsBusyChanged(bool value)
    {
        NotifyOperationAvailability();
        OnPropertyChanged(nameof(ShowCancelButton));
        OnPropertyChanged(nameof(CanExtractSelected));
        OnPropertyChanged(nameof(CanExtractCurrentList));
        OnPropertyChanged(nameof(CanSendSelectedToStudio));
        OnPropertyChanged(nameof(CanBatchComposeSelectedMetadata));
        if (!value) IsProgressIndeterminate = false;
    }

    partial void OnIsExtractingRuntimeKeyChanged(bool value) => OnPropertyChanged(nameof(ShowCancelButton));

    private void NotifySortHeaders()
    {
        OnPropertyChanged(nameof(SortNameHeader));
        OnPropertyChanged(nameof(SortTypeHeader));
        OnPropertyChanged(nameof(SortSizeHeader));
    }

    private long _savedStudioRevision;
    private SpriteCompositionDefinition? _savedComposition;
    private void BumpStudioRevision()
    {
        IsStudioDirty = _studio.BumpRevision() != _savedStudioRevision;
        if (_pendingAlign is not null) ClearPendingAlign();
    }

    private void MarkStudioSaved()
    {
        _savedComposition = HasStudioLayers ? BuildCurrentComposition() : null;
        _savedStudioRevision = _studio.Revision;
        IsStudioDirty = false;
    }

    [RelayCommand]
    private void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    [RelayCommand]
    private void ToggleTreePane() => ShowTreePane = !ShowTreePane;

    [RelayCommand]
    private void ToggleInspectorPane() => ShowInspectorPane = !ShowInspectorPane;

    [RelayCommand]
    private void ToggleEngineBanner() => IsEngineBannerExpanded = !IsEngineBannerExpanded;

    [RelayCommand]
    private void ShowDiagnostics() => SelectedTabIndex = 4;

    [RelayCommand]
    private void CancelActiveOperation()
    {
        CancelReads();
        _activeCts?.Cancel();
        _runtimeKeyCts?.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanOpenRoot))]
    private Task OpenRecentPathAsync(RecentPathEntry? entry) =>
        entry is null ? Task.CompletedTask : RunGuardedCommandAsync(() => OpenPathAsync(entry.FullPath, switchToExplorer: true), "打开最近项目");

    [RelayCommand]
    private Task RemoveRecentPathAsync(RecentPathEntry? entry) =>
        entry is null ? Task.CompletedTask : RunGuardedCommandAsync(async () =>
        {
            long revision = ++_recentRevision;
            var updated = await _recentStore.RemoveAsync(entry.FullPath, _lifetime.Token);
            if (!IsClosing && revision == _recentRevision) RecentPaths.ReplaceAll(updated);
        }, "移除最近记录");

    [RelayCommand]
    private Task ClearRecentPathsAsync() =>
        RunGuardedCommandAsync(async () =>
        {
            long revision = ++_recentRevision;
            await _recentStore.ClearAsync(_lifetime.Token);
            if (!IsClosing && revision == _recentRevision) RecentPaths.Clear();
        }, "清空最近记录");

    private Task RunGuardedCommandAsync(Func<Task> action, string contextLabel) =>
        IsClosing ? Task.CompletedTask : Track(RunGuardedCoreAsync(action, contextLabel));

    private async Task RunGuardedCoreAsync(Func<Task> action, string contextLabel)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            // Expected cancellation from user or superseded request.
        }
        catch (Exception ex)
        {
            ReportError($"{contextLabel} 失败: {ex.Message}");
        }
    }

    private long BeginBusyOperation(bool indeterminate, out CancellationTokenSource cts)
    {
        if (!CanOpenRoot) throw new InvalidOperationException("当前任务正在进行中或窗口正在关闭");
        _busyCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Track(_busyCompletion.Task);
        cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _activeCts = cts;
        long seq = Interlocked.Increment(ref _busyOpSeq);
        IsBusy = true;
        IsProgressIndeterminate = indeterminate;
        ProgressValue = 0;
        return seq;
    }

    private void EndBusyOperation(long opSeq, CancellationTokenSource cts)
    {
        if (ReferenceEquals(_activeCts, cts))
        {
            _activeCts = null;
            _busyCompletion?.TrySetResult();
            _busyCompletion = null;
        }
        cts.Dispose();
        if (opSeq == Volatile.Read(ref _busyOpSeq))
        {
            IsProgressIndeterminate = false;
            IsBusy = false;
        }
    }

    private OperationContext BuildContext(string? gameFolder, CancellationToken ct, IProgress<OperationProgress>? progress = null) => new()
    {
        CancellationToken = ct,
        Progress = progress,
        Diagnostics = _diagSink,
        Keys = _catalog.BuildKeyProvider(gameFolder)
    };

    private static string FormatSize(long? bytes) => UiFormat.Size(bytes);

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock) return new(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        if (global::Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
            ReleaseUiResources();
        else
            await Dispatcher.UIThread.InvokeAsync(ReleaseUiResources);

        Task[] pending;
        lock (_background) pending = [.. _background];
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Trace.TraceError("Shutdown: {0}", ex); }
        await _studioSaveGate.WaitAsync().ConfigureAwait(false);
        _undo.Clear();
        _savedComposition = null;
        _studio.Clear();
        _studioSaveGate.Dispose();
        _lifetime.Dispose();
        if (Interlocked.Exchange(ref _vfs, null) is { } vfs)
            await DisposeVfsAsync(vfs).ConfigureAwait(false);
    }

    private static async Task DisposeVfsAsync(VirtualFileSystem vfs)
    {
        try { await vfs.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { Trace.TraceError("VFS disposal: {0}", ex); }
    }

    private void ReleaseUiResources()
    {
        Interlocked.Exchange(ref _disposed, 1);
        MarkClosing();
        _lifetime.Cancel();
        Interlocked.Increment(ref _busyOpSeq);
        Interlocked.Increment(ref _previewSeq);
        Interlocked.Increment(ref _studioRenderSeq);
        Interlocked.Increment(ref _navSeq);

        _audioTimer.Tick -= UpdateAudioPosition;
        ResetAudioTimeline();
        _audioPlayer.PlaybackEnded -= OnAudioPlaybackEnded;
        _audioPlayer.PlaybackFailed -= OnAudioPlaybackFailed;

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = null;

        _batchSummaryDebounceCts?.Cancel();
        _batchSummaryDebounceCts?.Dispose();
        _batchSummaryDebounceCts = null;

        _studioRenderCts?.Cancel();
        _studioRenderCts?.Dispose();
        _studioRenderCts = null;

        _navCts?.Cancel();
        _navCts?.Dispose();
        _navCts = null;

        _activeCts?.Cancel();
        _runtimeKeyCts?.Cancel();
        GlobalSearchDialogVm.CancelActiveSearch();
        CancelGalleryThumbnails(clearCache: true, clearRows: true);
        _thumbnailCache.Dispose();
        ResetTextPreviewState();
        ReleaseUpdateResources();
        IsBusy = false;

        try { _audioPlayer.Dispose(); }
        catch (Exception ex) { Trace.TraceError("Audio disposal: {0}", ex); }
        foreach (var layer in _trackedLayers)
        {
            layer.PropertyChanging -= LayerChanging;
            layer.PropertyChanged -= LayerChanged;
        }
        _trackedLayers.Clear();
        _currentAudioBytes = _convertedWav = null;
        HasAudioPreview = false;
        StopAndDisposeAnimationSession();
        _previewSubFrames = [];
        ReplacePreviewBitmap(null);
        ReplaceStudioBitmap(null);
    }
}
