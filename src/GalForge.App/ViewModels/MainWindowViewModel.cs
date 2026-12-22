using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Audio;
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
    private string? _lastOpenedRoot;
    private readonly StudioSessionManager _studio = new();
    private readonly SemaphoreSlim _studioSaveGate = new(1, 1);
    private bool _suppressLayerRefresh;
    private bool _suppressTreeSelectionLoad;
    private readonly AudioPreviewService _audioPlayer = new();
    private byte[]? _currentAudioBytes;
    private string? _currentAudioExt;

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isDarkTheme = true;
    [ObservableProperty] private string _statusText = "就绪 — 拖入游戏目录或资源包开始浏览";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _isBusy;

    // Explorer state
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
    [ObservableProperty] private double _studioZoom = 1.0;
    [ObservableProperty] private bool _showCheckerboard = true;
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
    public ObservableCollection<UserKeyOverride> UserOverrides { get; } = [];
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

    partial void OnSelectedTreeNodeChanged(VfsTreeNodeViewModel? value)
    {
        if (!_suppressTreeSelectionLoad && value is not null)
        {
            _ = LoadTreeNodeChildrenGuardedAsync(value);
        }
    }

    partial void OnSelectedFileNodeChanged(VfsNode? value)
    {
        Interlocked.Increment(ref _previewSeq);
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        if (value is not null)
        {
            var cts = new CancellationTokenSource();
            _previewCts = cts;
            long seq = Volatile.Read(ref _previewSeq);
            _ = PreviewNodeGuardedAsync(value, seq, cts.Token);
        }
    }

    private async Task LoadTreeNodeChildrenGuardedAsync(VfsTreeNodeViewModel vm)
    {
        try
        {
            await LoadTreeNodeChildrenAsync(vm);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ReportError($"展开目录失败: {ex.Message}");
        }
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
            var rootVm = new VfsTreeNodeViewModel(_vfs.Root);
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

            await LoadTreeNodeChildrenAsync(rootVm);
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
    }

    private async Task PreviewNodeAsync(VfsNode node, long seq, CancellationToken ct)
    {
        if (_vfs is null || node.Kind == VfsNodeKind.Directory) return;

        bool IsCurrent() => seq == Volatile.Read(ref _previewSeq) && !ct.IsCancellationRequested;

        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
        PreviewText = string.Empty;
        _audioPlayer.Stop();
        _currentAudioBytes = null;
        _currentAudioExt = null;
        HasAudioPreview = false;
        AudioStatus = string.Empty;
        PreviewInfo = $"{node.Name} ({FormatSize(node.Size)}) · {node.FormatId ?? "原始文件"}";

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
            PreviewInfo = $"无法读取: {srcRes.Error!.Message}";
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
                    return;
                }
            }
            else
            {
                AddDiagnostic(dec.Error!);
                PreviewInfo = $"图像解码失败: {dec.Error!.Message}";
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
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (IsCurrent()) PreviewInfo = $"标准图像预览失败: {ex.Message}";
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
                return;
            }
            AddDiagnostic(adec.Error!);
            PreviewInfo = $"音频解码提示: {adec.Error!.Message}";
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
            PreviewInfo = $"{node.Name} · 编码={encName} · {FormatSize(node.Size)}";
        }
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
                _vfs, files, outputDir, new ExtractionOptions(DecodeImagesToPng: DecodeImagesOnExtract), ctx);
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
    public async Task RefreshStudioPreviewAsync()
    {
        if (StudioLayers.Count == 0)
        {
            StudioPreviewBitmap?.Dispose();
            StudioPreviewBitmap = null;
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

        StudioPreviewBitmap?.Dispose();
        using var ms = new MemoryStream(png.Value, writable: false);
        StudioPreviewBitmap = new Bitmap(ms);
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
    private async Task AddUserKeyOverrideAsync()
    {
        if (string.IsNullOrWhiteSpace(NewOverrideKeyName) || string.IsNullOrWhiteSpace(NewOverrideKeyValue))
        {
            StatusText = "请输入密钥名称和密钥值";
            return;
        }

        var ov = new UserKeyOverride(
            Guid.NewGuid().ToString("N")[..12],
            string.IsNullOrWhiteSpace(NewOverrideLabel) ? NewOverrideEngineId : NewOverrideLabel.Trim(),
            NewOverrideEngineId.Trim(),
            string.IsNullOrWhiteSpace(NewOverrideFolderMatch) ? null : NewOverrideFolderMatch.Trim(),
            new Dictionary<string, string> { [NewOverrideKeyName.Trim()] = NewOverrideKeyValue.Trim() });

        await _catalog.SaveUserOverrideAsync(ov);
        NewOverrideKeyValue = string.Empty;
        RefreshCatalogCollections();
        StatusText = $"已保存密钥覆盖: {ov.Label}";
    }

    [RelayCommand]
    private async Task RemoveUserKeyOverrideAsync(UserKeyOverride? item)
    {
        if (item is null) return;
        await _catalog.RemoveUserOverrideAsync(item.Id);
        RefreshCatalogCollections();
        StatusText = $"已移除密钥覆盖: {item.Label}";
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
        foreach (var s in _catalog.BuiltIn.Schemes) BuiltInSchemes.Add(s);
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

    private static string FormatSize(long? bytes)
    {
        if (!bytes.HasValue) return "-";
        double b = bytes.Value;
        string[] units = ["B", "KB", "MB", "GB"];
        int u = 0;
        while (b >= 1024 && u < units.Length - 1) { b /= 1024; u++; }
        return $"{b:0.#} {units[u]}";
    }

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
        PreviewBitmap?.Dispose();
        StudioPreviewBitmap?.Dispose();
        _activeCts?.Dispose();
        _studioSaveGate.Dispose();
        if (_vfs is not null) await _vfs.DisposeAsync();
    }
}
