using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ResourcePreviewLoader _previewLoader;
    private PreviewFrame[] _previewSubFrames = [];

    public void AdjustPreviewZoom(double factor)
    {
        double baseZoom = PreviewFitToPane ? PreviewFitScale : PreviewZoom;
        PreviewFitToPane = false;
        PreviewZoom = Math.Clamp(baseZoom * factor, 0.01, 8.0);
    }

    [RelayCommand]
    private void PreviewZoomIn() => AdjustPreviewZoom(1.25);

    [RelayCommand]
    private void PreviewZoomOut() => AdjustPreviewZoom(0.8);

    [RelayCommand]
    private void PreviewZoomReset()
    {
        PreviewFitToPane = false;
        PreviewZoom = 1.0;
    }

    [RelayCommand(CanExecute = nameof(CanPrevPreviewFrame))]
    private void PrevPreviewFrame()
    {
        if (PreviewSubImageIndex > 0) SelectPreviewFrame(PreviewSubImageIndex - 1);
    }

    private bool CanPrevPreviewFrame() => PreviewSubImageCount > 1 && PreviewSubImageIndex > 0;

    [RelayCommand(CanExecute = nameof(CanNextPreviewFrame))]
    private void NextPreviewFrame()
    {
        if (PreviewSubImageIndex < PreviewSubImageCount - 1) SelectPreviewFrame(PreviewSubImageIndex + 1);
    }

    private bool CanNextPreviewFrame() => PreviewSubImageCount > 1 && PreviewSubImageIndex < PreviewSubImageCount - 1;

    private void SelectPreviewFrame(int index)
    {
        if (index < 0 || index >= _previewSubFrames.Length) return;
        var frame = _previewSubFrames[index];
        ReplacePreviewBitmap(BitmapInterop.CreateBitmap(frame.Pixels));
        PreviewSubImageIndex = index;
        PreviewInfo = frame.Label;
    }

    private void ReplacePreviewBitmap(Bitmap? next)
    {
        var previous = PreviewBitmap;
        PreviewBitmap = next;
        previous?.Dispose();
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
                PreviewErrorText = $"预览失败：{ex.Message}";
                InspectorState = InspectorState.Error;
                ReportError($"预览失败 ({node.Name}): {ex.Message}");
            }
        }
    }

    private void InvalidateActivePreview()
    {
        Interlocked.Increment(ref _previewSeq);
        Volatile.Write(ref _autoPlayPreviewSeq, 0);
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        ResetPreviewMedia();
    }

    private void ResetPreviewMedia()
    {
        StopAndDisposeAnimationSession();
        ReplacePreviewBitmap(null);
        _previewSubFrames = [];
        PreviewSubImageIndex = 0;
        PreviewSubImageCount = 0;
        PreviewZoom = 1.0;
        PreviewFitToPane = true;
        PreviewText = string.Empty;
        PreviewHex = string.Empty;
        PreviewNote = null;
        PreviewErrorText = string.Empty;
        PreviewTruncated = false;
        ResetTextPreviewState();
        _audioPlayer.Stop();
        _convertedWav = null;
        ResetAudioTimeline();
        _currentAudioBytes = null;
        _currentAudioExt = null;
        HasAudioPreview = false;
        AudioStatus = string.Empty;
        HasVideoPreview = false;
        VideoRequiresSpecializedPlayer = false;
        VideoStatus = string.Empty;
    }

    private async Task PreviewNodeAsync(VfsNode node, long seq, CancellationToken ct)
    {
        var vfs = _vfs;
        if (vfs is null) return;

        bool IsCurrent() => seq == Volatile.Read(ref _previewSeq) && !ct.IsCancellationRequested && ReferenceEquals(vfs, _vfs);

        PreviewInfo = $"{node.Name} ({FormatSize(node.Size)}) · {node.ContentFormatId ?? node.FormatId ?? "原始文件"}";

        if (node.Kind == VfsNodeKind.Directory)
        {
            PreviewInfo = $"{node.Name} · 目录 · {node.DisplayPath}";
            InspectorState = InspectorState.Directory;
            return;
        }

        if (UiFormat.IsContainer(node))
        {
            // Live2D companion groups (.moc3 / .model3.json) render interactively on single-click;
            // double-clicking still enters the virtual folder to inspect/extract raw textures & motions.
            if (!node.IsCompanionGroup)
            {
                ShowContainerCard(node, invalidateExisting: false);
                return;
            }
        }

        if (UiFormat.IsUnavailable(node))
        {
            PreviewErrorText = node.Metadata!.TryGetValue("unavailableReason", out string? reason)
                ? reason
                : "此条目不可读取。";
            PreviewInfo = $"{node.Name} · 不可提取";
            InspectorState = InspectorState.Error;
            return;
        }

        if ((node.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0)
        {
            bool isMei = string.Equals(node.ContentFormatId ?? node.FormatId, "video.entis.mei", StringComparison.OrdinalIgnoreCase) ||
                         node.Name.EndsWith(".mei", StringComparison.OrdinalIgnoreCase);
            VideoFormatInfo? known = isMei
                ? new VideoFormatInfo("video.entis.mei", "Entis MEI 视频", ".mei", true, RequiresSpecializedPlayer: true)
                : null;
            ApplyVideoPreviewState(known, node.Size);
            InspectorState = InspectorState.Video;
            return;
        }

        InspectorState = InspectorState.Loading;

        var path = _lastOpenedRoot;
        var outcome = await Task.Run(() => _previewLoader.LoadAsync(vfs, node, BuildContext(path, ct)), ct);
        if (!IsCurrent())
        {
            outcome.Discard();
            return;
        }
        ApplyPreview(node, outcome, seq);
    }

    private void ApplyPreview(VfsNode node, ResourcePreview outcome, long seq)
    {
        switch (outcome)
        {
            case ResourcePreview.Frames frames:
                if (frames.Animation is { } session) AttachAnimationSession(session);
                PreviewNote = frames.Note;
                _previewSubFrames = frames.Items;
                PreviewSubImageCount = frames.Items.Length;
                SelectPreviewFrame(0);
                // Single frames need no second copy once the native bitmap owns the pixels.
                if (frames.Items.Length == 1) _previewSubFrames = [];
                InspectorState = InspectorState.Image;
                break;

            case ResourcePreview.Image image:
                ReplacePreviewBitmap(image.Bitmap);
                PreviewNote = image.Note;
                PreviewInfo = image.Info;
                InspectorState = InspectorState.Image;
                break;

            case ResourcePreview.Audio audio:
                _currentAudioBytes = audio.Bytes;
                _currentAudioExt = audio.Extension;
                HasAudioPreview = true;
                AudioStatus = audio.Status;
                PreviewInfo = $"{node.Name} · {audio.Status}";
                InspectorState = InspectorState.Audio;
                if (Volatile.Read(ref _autoPlayPreviewSeq) == seq)
                {
                    Volatile.Write(ref _autoPlayPreviewSeq, 0);
                    PlayAudioPreview();
                }
                break;

            case ResourcePreview.Video video:
                ApplyVideoPreviewState(video.Format, node.Size);
                PreviewInfo = VideoStatus;
                InspectorState = InspectorState.Video;
                PromoteDetectedVideoCapability(node);
                break;

            case ResourcePreview.Text text:
                PreviewInfo = text.Info;
                PreviewNote = text.Note;
                PreviewText = text.Content;
                PreviewTruncated = text.Truncated;
                AttachTextPreviewState(node, text);
                InspectorState = InspectorState.Text;
                break;

            case ResourcePreview.Binary binary:
                if (binary.Diagnostic is not null) AddDiagnostic(binary.Diagnostic);
                PreviewNote = binary.Note;
                PreviewHex = binary.Hex;
                InspectorState = InspectorState.Binary;
                break;

            case ResourcePreview.Error error:
                if (error.Diagnostic is not null) AddDiagnostic(error.Diagnostic);
                PreviewErrorText = error.Message;
                InspectorState = InspectorState.Error;
                break;
        }
    }

    private void ShowContainerCard(VfsNode node, bool invalidateExisting = true)
    {
        if (invalidateExisting)
        {
            InvalidateActivePreview();
        }
        bool failed = _containerFailures.TryGetValue(node.Id.Value, out var failure);
        PreviewInfo = $"{node.Name} · {UiFormat.Size(node.Size)} · {node.ContentFormatId ?? node.FormatId ?? "封包"}";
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
        // Cancel any in-flight file preview and clear row selection so clicking the previous file re-previews cleanly.
        InvalidateActivePreview();
        _suppressFileSelectionPreview = true;
        try
        {
            SelectedFileNode = null;
            _selectedFileNodes.Clear();
        }
        finally
        {
            _suppressFileSelectionPreview = false;
        }
        NotifySelectionChanged();

        ShowInspectorPane = true;
        SelectedEngine = item;
        PreviewInfo = $"{item.EngineFamily} · {item.FormatId} · {UiFormat.StatusLabel(item.Status)}";
        if (item.Requirement is not null || item.Status == EngineSupportStatus.ProtectedResource)
        {
            ActiveProtectionHint = BuildProtectionHint(null, item.FormatId, item.EngineFamily, item.FormatId, null, item.Requirement);
        }
        else
        {
            ActiveProtectionHint = null;
        }
        InspectorState = InspectorState.EngineInfo;
    }
}
