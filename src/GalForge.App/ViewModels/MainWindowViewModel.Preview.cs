using CommunityToolkit.Mvvm.ComponentModel;
using System.Text;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Audio;
using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using SkiaSharp;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int MaxPreviewSubFrames = 32;
    private const long MaxPreviewSubFramesBytes = 96L * 1024 * 1024;
    private const int MaxPreviewDimension = 16384;
    private const int OversizedPreviewTargetWidth = 2048;

    private sealed record PreviewLoadOutcome(
        InspectorState State,
        string Info,
        BitmapInterop.PremulBgraFrame[]? Frames = null,
        string[]? FrameMeta = null,
        Bitmap? StandardBitmap = null,
        byte[]? AudioBytes = null,
        string? AudioExt = null,
        string? AudioStatus = null,
        string? VideoStatus = null,
        VideoFormatInfo? VideoFormat = null,
        string? Text = null,
        bool Truncated = false,
        string? Hex = null,
        string? Note = null,
        string? ErrorText = null,
        DiagnosticMessage? Diagnostic = null,
        ISkeletonAnimationSession? AnimationSession = null);

    private byte[]? _convertedWav;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AudioPlayButtonLabel))] private bool _isAudioPlaying;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AudioPlayButtonLabel))] private bool _isAudioPaused;
    public string AudioPlayButtonLabel => IsAudioPlaying ? "暂停" : IsAudioPaused ? "继续" : "播放";
    public bool CanExportAudio => HasAudioPreview && CanOpenRoot;
    public bool CanOpenVideoExternally => HasVideoPreview && CanOpenRoot && !IsMultiSelection && !IsVideoOpening &&
        !VideoRequiresSpecializedPlayer;
    public bool CanConvertSelectedAudio => CanExportAudio && VgmstreamEnabled && VgmstreamValidationOk != false &&
        !string.IsNullOrWhiteSpace(VgmstreamPath) && !string.IsNullOrWhiteSpace(VgmstreamArgs);

    partial void OnHasAudioPreviewChanged(bool value) => NotifyAudioCommands();
    partial void OnHasVideoPreviewChanged(bool value) => NotifyVideoCommands();
    partial void OnIsVideoOpeningChanged(bool value) => NotifyVideoCommands();
    partial void OnVideoRequiresSpecializedPlayerChanged(bool value) => NotifyVideoCommands();
    partial void OnShowInspectorPaneChanged(bool value)
    {
        if (!value) PauseActiveMediaOnBackground();
    }

    private void NotifyAudioCommands()
    {
        OnPropertyChanged(nameof(CanExportAudio));
        OnPropertyChanged(nameof(CanConvertSelectedAudio));
        ToggleAudioPlaybackCommand.NotifyCanExecuteChanged();
        ConvertSelectedAudioWithToolCommand.NotifyCanExecuteChanged();
    }

    private void NotifyVideoCommands()
    {
        OnPropertyChanged(nameof(CanOpenVideoExternally));
        OpenVideoExternallyCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanOpenVideoExternally))]
    private Task OpenVideoExternally() =>
        SelectedFileNode is { } node
            ? RunGuardedCommandAsync(() => OpenVideoExternallyAsync(node), "用外部播放器打开视频")
            : Task.CompletedTask;

    public void PauseActiveMediaOnBackground()
    {
        Volatile.Write(ref _autoPlayPreviewSeq, 0);
        if (IsAudioPlaying) ToggleAudioPlayback();
        _animationTimer?.Stop();
        IsAnimationPlaying = false;
    }

    [RelayCommand(CanExecute = nameof(HasAudioPreview))]
    private void ToggleAudioPlayback()
    {
        if (!HasAudioPreview) return;
        try
        {
            if (IsAudioPlaying) _audioPlayer.Pause();
            else if (IsAudioPaused) _audioPlayer.Resume();
            else { PlayAudioPreview(); return; }
            IsAudioPlaying = _audioPlayer.IsPlaying;
            IsAudioPaused = _audioPlayer.IsPaused;
            AudioStatus = IsAudioPaused ? "已暂停" : "正在播放";
        }
        catch (Exception ex) { StopAudioPreview(); OnAudioPlaybackFailed(this, ex); }
    }

    private void OnAudioPlaybackFailed(object? sender, Exception ex)
    {
        long seq = Volatile.Read(ref _previewSeq);
        void Apply()
        {
            if (IsClosing || seq != _previewSeq || !HasAudioPreview || _audioPlayer.IsPlaying || _audioPlayer.IsPaused) return;
            IsAudioPlaying = IsAudioPaused = false;
            AudioStatus = $"播放失败：{ex.Message}";
            AddDiagnostic(DiagnosticMessage.Warn(DiagnosticCode.IoError, AudioStatus, SelectedFileNode?.Name));
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private void OnAudioPlaybackEnded(object? sender, EventArgs e)
    {
        long seq = Volatile.Read(ref _previewSeq);
        void Apply()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (seq != Volatile.Read(ref _previewSeq) || _audioPlayer.IsPlaying || !HasAudioPreview) return;
            if (_audioPlayer.IsPaused) return;
            IsAudioPlaying = IsAudioPaused = false;
            AudioStatus = $"播放完毕 ({_currentAudioExt})";
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply, DispatcherPriority.Background);
    }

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
        var bmp = BitmapInterop.CreateBitmap(_previewSubFrames[index]);
        var old = PreviewBitmap;
        PreviewBitmap = bmp;
        old?.Dispose();
        PreviewSubImageIndex = index;
        if (index < _previewSubFrameMeta.Length)
        {
            PreviewInfo = _previewSubFrameMeta[index];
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
        var old = PreviewBitmap;
        PreviewBitmap = null;
        old?.Dispose();
        _previewSubFrames = [];
        _previewSubFrameMeta = [];
        PreviewSubImageIndex = 0;
        PreviewSubImageCount = 0;
        PreviewZoom = 1.0;
        PreviewFitToPane = true;
        PreviewText = string.Empty;
        PreviewHex = string.Empty;
        PreviewNote = null;
        PreviewErrorText = string.Empty;
        PreviewTruncated = false;
        _audioPlayer.Stop();
        _convertedWav = null;
        IsAudioPlaying = IsAudioPaused = false;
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
            VideoFormatInfo? known = node.Name.EndsWith(".mei", StringComparison.OrdinalIgnoreCase)
                ? new VideoFormatInfo("video.entis.mei", "Entis MEI 视频", ".mei", true, RequiresSpecializedPlayer: true)
                : null;
            ApplyVideoPreviewState(known, node.Size);
            InspectorState = InspectorState.Video;
            return;
        }

        InspectorState = InspectorState.Loading;

        var path = _lastOpenedRoot;
        var outcome = await Task.Run(() => LoadPreviewOnWorkerAsync(vfs, node, BuildContext(path, ct), ct), ct);

        if (!IsCurrent())
        {
            outcome.StandardBitmap?.Dispose();
            outcome.AnimationSession?.Dispose();
            return;
        }

        if (outcome.Diagnostic is not null)
        {
            AddDiagnostic(outcome.Diagnostic);
        }

        PreviewInfo = outcome.Info;
        PreviewNote = outcome.Note;

        switch (outcome.State)
        {
            case InspectorState.Image:
                if (outcome.AnimationSession is { } animSession)
                {
                    AttachAnimationSession(animSession);
                }
                if (outcome.Frames is { Length: > 0 } frames)
                {
                    _previewSubFrames = frames;
                    _previewSubFrameMeta = outcome.FrameMeta ?? [];
                    PreviewSubImageCount = frames.Length;
                    SelectPreviewFrame(0);
                    // Release duplicate managed buffer for single-frame images once WriteableBitmap is created.
                    if (frames.Length == 1)
                    {
                        _previewSubFrames = [];
                        _previewSubFrameMeta = [];
                    }
                }
                else if (outcome.StandardBitmap is { } bmp)
                {
                    PreviewBitmap = bmp;
                }
                InspectorState = InspectorState.Image;
                break;

            case InspectorState.Audio:
                _currentAudioBytes = outcome.AudioBytes;
                _currentAudioExt = outcome.AudioExt;
                HasAudioPreview = outcome.AudioBytes is not null;
                AudioStatus = outcome.AudioStatus ?? string.Empty;
                InspectorState = InspectorState.Audio;
                if (Volatile.Read(ref _autoPlayPreviewSeq) == seq)
                {
                    Volatile.Write(ref _autoPlayPreviewSeq, 0);
                    PlayAudioPreview();
                }
                break;

            case InspectorState.Video:
                ApplyVideoPreviewState(outcome.VideoFormat, node.Size);
                InspectorState = InspectorState.Video;
                PromoteDetectedVideoCapability(node);
                break;

            case InspectorState.Text:
                PreviewText = outcome.Text ?? string.Empty;
                PreviewTruncated = outcome.Truncated;
                InspectorState = InspectorState.Text;
                break;

            case InspectorState.Binary:
                PreviewHex = outcome.Hex ?? string.Empty;
                InspectorState = InspectorState.Binary;
                break;

            case InspectorState.Error:
                PreviewErrorText = outcome.ErrorText ?? "无法读取资源";
                InspectorState = InspectorState.Error;
                break;
        }
    }

    private async Task<PreviewLoadOutcome> LoadPreviewOnWorkerAsync(
        VirtualFileSystem vfs,
        VfsNode node,
        OperationContext ctx,
        CancellationToken ct)
    {
        string defaultInfo = $"{node.Name} ({FormatSize(node.Size)}) · {node.FormatId ?? "原始文件"}";
        DiagnosticMessage? diagnostic = null;
        string? note = null;

        var srcRes = await vfs.OpenSourceAsync(node.Id, ctx).ConfigureAwait(false);
        if (!srcRes.IsSuccess)
        {
            ct.ThrowIfCancellationRequested();
            return new PreviewLoadOutcome(
                InspectorState.Error,
                defaultInfo,
                ErrorText: UiFormat.LocalizeDiagnostic(srcRes.Error!, node.Name),
                Diagnostic: srcRes.Error!);
        }

        await using var source = srcRes.Value;
        ct.ThrowIfCancellationRequested();

        int videoPrefixLength = (int)Math.Min(4096, Math.Max(0, source.Length));
        if (videoPrefixLength > 0)
        {
            byte[] videoPrefix = new byte[videoPrefixLength];
            int videoRead = await source.ReadAtAsync(0, videoPrefix.AsMemory(), ct).ConfigureAwait(false);
            var video = GalForge.Core.Media.VideoFormatSniffer.Detect(
                node.Name,
                videoPrefix.AsSpan(0, videoRead));
            if (video is not null)
            {
                string videoInfo = video.RequiresSpecializedPlayer
                    ? $"{video.DisplayName} · {FormatSize(node.Size)} · 当前仅支持识别与原样解包"
                    : $"{video.DisplayName} · {FormatSize(node.Size)} · 原样读取，不转码";
                return new PreviewLoadOutcome(
                    InspectorState.Video,
                    videoInfo,
                    VideoStatus: videoInfo,
                    VideoFormat: video,
                    Note: video.RequiresSpecializedPlayer
                        ? "该视频使用专有容器，系统通用播放器无法直接解码；可解包保留原文件，或使用专用工具转换。"
                        : "视频在系统默认外部播放器中播放；内部预览不内嵌解码器。");
            }
        }

        var nodeCtx = ctx.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));

        // 0. Interactive skeletal animation models (Live2D Cubism 3/4/5 & Spine 3.x/4.x)
        var animMatch = _registry.MatchAnimation(node.Name, source, ctx.Limits);
        if (animMatch is not null)
        {
            var openedAnim = await animMatch.Value.Provider.OpenAnimationAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
            if (openedAnim.IsSuccess)
            {
                var session = openedAnim.Value;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    string? firstClip = session.Animations.Count > 0 ? session.Animations[0].Name : null;
                    string? firstSkin = session.SkinsOrExpressions.Count > 0 ? session.SkinsOrExpressions[0] : null;
                    var frameRes = session.RenderFrame(firstClip, firstSkin, 0f, 0, 0, ct);
                    if (frameRes.IsSuccess)
                    {
                        using var rendered = frameRes.Value;
                        var bgra = BitmapInterop.PreparePremulBgra(rendered, ct);
                        string animInfo = $"{node.Name} · {session.EngineFamily} 骨骼动画 · {rendered.Width}×{rendered.Height} · {session.Animations.Count} 动作";
                        string? animNote = node.IsCompanionGroup
                            ? "提示：双击该模型可进入资源组目录查看/提取原始贴图与动作文件。"
                            : null;
                        return new PreviewLoadOutcome(
                            InspectorState.Image,
                            animInfo,
                            Frames: [bgra],
                            FrameMeta: [animInfo],
                            Note: animNote,
                            AnimationSession: session);
                    }
                    session.Dispose();
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }
            else if (node.IsCompanionGroup)
            {
                // Live2D v2 (.moc/.model.json) or broken manifest falls back cleanly to container info card.
                return new PreviewLoadOutcome(
                    InspectorState.Binary,
                    defaultInfo,
                    Hex: string.Empty,
                    Note: $"此资源组暂不支持骨骼渲染（{openedAnim.Error?.Message}）；双击可进入查看原始资源。");
            }
        }

        // 1. Custom image decoder -> zero-PNG-roundtrip direct BGRA frame(s) (bounded multi-frame support)
        var imgDec = _registry.MatchImage(node.Name, source, ctx.Limits);
        if (imgDec is not null)
        {
            var dec = await imgDec.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
            if (dec.IsSuccess)
            {
                using var set = dec.Value;
                ct.ThrowIfCancellationRequested();

                var frames = new List<BitmapInterop.PremulBgraFrame>(Math.Min(set.Images.Count, MaxPreviewSubFrames));
                var metas = new List<string>(Math.Min(set.Images.Count, MaxPreviewSubFrames));
                long totalBytes = 0;

                for (int i = 0; i < set.Images.Count && frames.Count < MaxPreviewSubFrames; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var img = set.Images[i];
                    long est = (long)img.Width * img.Height * 4;
                    if (img.Width <= 0 || img.Height <= 0 || img.Width > MaxPreviewDimension || img.Height > MaxPreviewDimension)
                    {
                        if (frames.Count == 0)
                        {
                            return new PreviewLoadOutcome(
                                InspectorState.Error,
                                defaultInfo,
                                ErrorText: $"图像尺寸 {img.Width}×{img.Height} 超出预览上限（{MaxPreviewDimension}px），请直接解包查看。");
                        }
                        break;
                    }
                    if (totalBytes + est > MaxPreviewSubFramesBytes)
                    {
                        if (frames.Count == 0)
                        {
                            return new PreviewLoadOutcome(
                                InspectorState.Error,
                                defaultInfo,
                                ErrorText: $"图像尺寸 {img.Width}×{img.Height}（{FormatSize(est)}）超出预览内存预算（{FormatSize(MaxPreviewSubFramesBytes)}），请直接解包查看。");
                        }
                        break;
                    }

                    frames.Add(BitmapInterop.PreparePremulBgra(img, ct));
                    totalBytes += est;
                    string label = set.Images.Count > 1
                        ? $"{node.Name} [{i + 1}/{set.Images.Count}] · {img.Width}×{img.Height} · 偏移({img.OffsetX},{img.OffsetY})"
                        : $"{node.Name} · {img.Width}×{img.Height} · 偏移({img.OffsetX},{img.OffsetY})";
                    metas.Add(label);
                }

                if (frames.Count == 0)
                {
                    return new PreviewLoadOutcome(
                        InspectorState.Error,
                        defaultInfo,
                        ErrorText: "图像不包含可预览的帧。");
                }

                string? subNote = frames.Count < set.Images.Count
                    ? $"此图像包含 {set.Images.Count} 个子图，预览仅载入前 {frames.Count} 个；解包或送入立绘合成可查看全部。"
                    : null;

                return new PreviewLoadOutcome(
                    InspectorState.Image,
                    metas[0],
                    Frames: frames.ToArray(),
                    FrameMeta: metas.ToArray(),
                    Note: subNote);
            }

            ct.ThrowIfCancellationRequested();
            diagnostic = dec.Error!;
            note = $"图像解码失败：{dec.Error!.Message}";
        }

        // 2. Standard image formats natively decoded by Avalonia (dimension-checked before full decode)
        string ext = Path.GetExtension(node.Name).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif" && source.Length <= 64L * 1024 * 1024)
        {
            try
            {
                byte[] bytes = await source.ReadAllBytesBoundedAsync(64L * 1024 * 1024, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                int origW = 0, origH = 0;
                // SKCodec.Create(Stream) takes ownership of the stream and closes it when the codec is
                // disposed, so probe dimensions from a dedicated stream and keep the bitmap stream alive.
                using (var probeStream = new MemoryStream(bytes, writable: false))
                using (var codec = SKCodec.Create(probeStream))
                {
                    if (codec is not null)
                    {
                        origW = codec.Info.Width;
                        origH = codec.Info.Height;
                    }
                }

                using var ms = new MemoryStream(bytes, writable: false);
                ms.Position = 0;
                long decodedBytes = (long)origW * origH * 4;
                Bitmap bmp;
                string? stdNote = null;
                if (origW > 0 && origH > 0 &&
                    (decodedBytes > MaxPreviewSubFramesBytes || origW > MaxPreviewDimension || origH > MaxPreviewDimension))
                {
                    bmp = origW >= origH
                        ? Bitmap.DecodeToWidth(ms, OversizedPreviewTargetWidth)
                        : Bitmap.DecodeToHeight(ms, OversizedPreviewTargetWidth);
                    stdNote = $"原图尺寸 {origW}×{origH} 较大，预览已自动缩放至 {bmp.PixelSize.Width}×{bmp.PixelSize.Height} 以节省内存；解包将保留原图。";
                }
                else
                {
                    bmp = new Bitmap(ms);
                }

                if (ct.IsCancellationRequested)
                {
                    bmp.Dispose();
                    ct.ThrowIfCancellationRequested();
                }

                string dimText = origW > 0 && origH > 0 ? $"{origW}×{origH}" : $"{bmp.PixelSize.Width}×{bmp.PixelSize.Height}";
                return new PreviewLoadOutcome(
                    InspectorState.Image,
                    $"{node.Name} · {dimText} ({FormatSize(node.Size)})",
                    StandardBitmap: bmp,
                    Note: stdNote);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new PreviewLoadOutcome(
                    InspectorState.Error,
                    defaultInfo,
                    ErrorText: $"标准图像预览失败：{ex.Message}",
                    Diagnostic: diagnostic);
            }
        }

        // 3. Audio preview
        var audioDec = _registry.MatchAudio(node.Name, source, ctx.Limits);
        if (audioDec is not null)
        {
            var adec = await audioDec.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (adec.IsSuccess)
            {
                string suggestedExt = adec.Value.SuggestedExtension ?? "." + adec.Value.ContainerFormat;
                string audioStatus = $"已解码音频 ({adec.Value.ContainerFormat}) · {FormatSize(adec.Value.Data.Length)}";
                return new PreviewLoadOutcome(
                    InspectorState.Audio,
                    $"{node.Name} · {audioStatus}",
                    AudioBytes: adec.Value.Data,
                    AudioExt: suggestedExt,
                    AudioStatus: audioStatus);
            }

            diagnostic ??= adec.Error!;
            note ??= $"音频解码提示：{adec.Error!.Message}";
        }

        if (ext is ".wav" or ".mp3" or ".m4a" or ".aac" or ".wma" or ".ogg" or ".hca" or ".adx" or ".wem" && source.Length <= 64L * 1024 * 1024)
        {
            byte[] raw = await source.ReadAllBytesBoundedAsync(64L * 1024 * 1024, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            string audioStatus = $"音频 ({ext}) · {FormatSize(raw.Length)}";
            return new PreviewLoadOutcome(
                InspectorState.Audio,
                $"{node.Name} · {audioStatus}",
                AudioBytes: raw,
                AudioExt: ext,
                AudioStatus: audioStatus);
        }

        // 4. Proprietary script / structured text decoders (e.g. BGI/Ethornell DSC scripts)
        var textDec = _registry.MatchText(node.Name, source, ctx.Limits);
        if (textDec is not null)
        {
            var tdec = await textDec.Value.Decoder.DecodeAsync(node.Name, source, nodeCtx).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (tdec.IsSuccess)
            {
                const int maxPreviewChars = 256 * 1024;
                string decoded = tdec.Value.Text;
                bool truncated = decoded.Length > maxPreviewChars;
                int end = truncated && char.IsHighSurrogate(decoded[maxPreviewChars - 1]) ? maxPreviewChars - 1 : maxPreviewChars;
                string text = truncated ? decoded[..end] : decoded;
                string sourceInfo = tdec.Value.DecodedBytes is { Length: > 0 } decodedBytes
                    ? $"{FormatSize(decodedBytes.Length)} 解码后"
                    : FormatSize(node.Size);
                return new PreviewLoadOutcome(
                    InspectorState.Text,
                    $"{node.Name} · {tdec.Value.DisplayFormat} · {sourceInfo}",
                    Text: text,
                    Truncated: truncated,
                    Note: truncated ? $"仅预览解码后前 {end:N0} 个字符，请解包获取完整文本" : null);
            }

            diagnostic ??= tdec.Error!;
            note ??= $"脚本解码提示：{tdec.Error!.Message}";
        }

        // 5. Text preview
        if ((node.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0 ||
            ext is ".txt" or ".json" or ".ks" or ".xml" or ".ini" or ".ast" or ".ipt" or ".sinfo" or ".rpy")
        {
            long readLen = Math.Min(source.Length, 256 * 1024);
            byte[] bytes = new byte[readLen];
            await source.ReadExactlyAtAsync(0, bytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            string text = DecodeTextSmart(bytes, source.Length > readLen, out string encName);
            return new PreviewLoadOutcome(
                InspectorState.Text,
                $"{node.Name} · 编码={encName} · {FormatSize(node.Size)}",
                Text: text,
                Truncated: source.Length > readLen,
                Note: source.Length > readLen ? UiFormat.TextPreviewLimit(readLen) : null);
        }

        // 6. Fallback: bounded hex peek (512 B)
        int peek = (int)Math.Min(source.Length, 512);
        var head = new byte[peek];
        if (peek > 0) await source.ReadExactlyAtAsync(0, head, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new PreviewLoadOutcome(
            InspectorState.Binary,
            defaultInfo,
            Hex: UiFormat.HexDump(head),
            Note: note,
            Diagnostic: diagnostic);
    }

    private void ApplyVideoPreviewState(VideoFormatInfo? format, long? size)
    {
        if (format is { RequiresSpecializedPlayer: true })
        {
            VideoRequiresSpecializedPlayer = true;
            HasVideoPreview = true;
            VideoStatus = $"{format.DisplayName} · {FormatSize(size)} · 当前仅支持识别与原样解包";
            PreviewNote = "该视频使用专有容器，系统通用播放器无法直接解码；可解包保留原文件，或使用专用工具转换。";
            return;
        }

        VideoRequiresSpecializedPlayer = false;
        HasVideoPreview = true;
        VideoStatus = format is null
            ? $"视频 · {FormatSize(size)} · 原样读取，不转码"
            : $"{format.DisplayName} · {FormatSize(size)} · 原样读取，不转码";
        PreviewNote = "视频在系统默认外部播放器中播放；内部预览不内嵌解码器。";
    }

    private async Task OpenVideoExternallyAsync(VfsNode node)
    {
        var vfs = _vfs;
        bool isCurrentVideo = SelectedFileNode?.Id == node.Id && HasVideoPreview;
        if (IsClosing || IsVideoOpening || vfs is null ||
            ((node.Capabilities & ArchiveEntryCapabilities.PreviewVideo) == 0 && !isCurrentVideo))
        {
            return;
        }
        if (isCurrentVideo && VideoRequiresSpecializedPlayer)
        {
            StatusText = $"{node.Name} 为专有视频容器，当前仅支持识别与解包";
            return;
        }

        long seq = Volatile.Read(ref _previewSeq);
        string? gameFolder = _lastOpenedRoot;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            _previewCts?.Token ?? _lifetime.Token,
            _lifetime.Token);
        CancellationToken token = linkedCts.Token;
        IsVideoOpening = true;
        VideoStatus = "正在准备外部播放…";
        string? preparedPath = null;
        try
        {
            var preparedResult = await Task.Run(async () =>
            {
                var context = BuildContext(gameFolder, token);
                var sourceResult = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!sourceResult.IsSuccess)
                    throw new InvalidOperationException(UiFormat.LocalizeDiagnostic(sourceResult.Error!, node.Name));
                await using var source = sourceResult.Value;
                int headLength = (int)Math.Min(4096, Math.Max(0, source.Length));
                byte[] head = new byte[headLength];
                int read = headLength == 0
                    ? 0
                    : await source.ReadAtAsync(0, head.AsMemory(), token).ConfigureAwait(false);
                VideoFormatInfo? format = VideoFormatSniffer.Detect(node.Name, head.AsSpan(0, read));
                if (format is { RequiresSpecializedPlayer: true })
                    return (Prepared: (PreparedVideoFile?)null, Format: format);
                PreparedVideoFile preparedFile =
                    await _videoPlayer.PrepareAsync(source, node.Name, token).ConfigureAwait(false);
                return (Prepared: (PreparedVideoFile?)preparedFile, Format: format);
            }, token).ConfigureAwait(true);

            if (preparedResult.Prepared is null)
            {
                if (!IsClosing && seq == Volatile.Read(ref _previewSeq) && SelectedFileNode?.Id == node.Id)
                {
                    ApplyVideoPreviewState(preparedResult.Format, node.Size);
                    InspectorState = InspectorState.Video;
                    StatusText = $"{node.Name} 为专有视频容器，当前仅支持识别与解包";
                }
                return;
            }

            PreparedVideoFile prepared = preparedResult.Prepared;
            preparedPath = prepared.Path;

            if (IsClosing || token.IsCancellationRequested || seq != Volatile.Read(ref _previewSeq) ||
                SelectedFileNode?.Id != node.Id)
            {
                _videoPlayer.DeletePrepared(preparedPath);
                return;
            }

            _videoPlayer.Launch(prepared.Path);
            preparedPath = null;
            VideoStatus = $"{prepared.DisplayName} · {FormatSize(prepared.Length)} · 已交给外部播放器";
            StatusText = $"已用外部播放器打开 {node.Name}";
        }
        catch (OperationCanceledException)
        {
            if (preparedPath is not null) _videoPlayer.DeletePrepared(preparedPath);
        }
        catch (Exception ex)
        {
            if (preparedPath is not null) _videoPlayer.DeletePrepared(preparedPath);
            bool stillCurrent = !IsClosing && seq == Volatile.Read(ref _previewSeq) &&
                                SelectedFileNode?.Id == node.Id;
            if (stillCurrent)
            {
                VideoStatus = $"无法打开外部播放器：{ex.Message}";
                ReportError($"打开视频失败 ({node.Name}): {ex.Message}", isWarning: true);
            }
            else
            {
                AddDiagnostic(DiagnosticMessage.Warn(
                    DiagnosticCode.IoError,
                    $"打开视频失败 ({node.Name}): {ex.Message}",
                    node.Name));
            }
        }
        finally
        {
            IsVideoOpening = false;
        }
    }

    private sealed class ActiveAnimationHandle(ISkeletonAnimationSession session)
    {
        public ISkeletonAnimationSession Session { get; } = session;
        public CancellationTokenSource Cts { get; } = new();
        public readonly object RequestLock = new();
        public Task ActiveRenderTask = Task.CompletedTask;
        public (string? Clip, string? Skin, float Time, long PreviewSeq) LatestRequest;
        public int RenderBusy;
        public int RenderPending;
        public int Retired;
    }

    private void AttachAnimationSession(ISkeletonAnimationSession session)
    {
        StopAndDisposeAnimationSession();
        _activeAnimationHandle = new ActiveAnimationHandle(session);
        _suppressAnimationRender = true;
        try
        {
            AnimationClips.Clear();
            foreach (var clip in session.Animations) AnimationClips.Add(clip);
            AnimationSkins.Clear();
            foreach (var skin in session.SkinsOrExpressions) AnimationSkins.Add(skin);

            SelectedAnimationClip = AnimationClips.Count > 0 ? AnimationClips[0] : null;
            SelectedAnimationSkin = AnimationSkins.Count > 0 ? AnimationSkins[0] : null;
            AnimationTimeSeconds = 0;
            AnimationDurationSeconds = SelectedAnimationClip?.DurationSeconds ?? 0;
            HasAnimationPreview = true;
            IsAnimationPlaying = false;
        }
        finally
        {
            _suppressAnimationRender = false;
        }
    }

    private void StopAndDisposeAnimationSession()
    {
        if (_animationTimer is not null)
        {
            _animationTimer.Stop();
            _animationTimer.Tick -= OnAnimationTimerTick;
            _animationTimer = null;
        }
        IsAnimationPlaying = false;
        HasAnimationPreview = false;
        _suppressAnimationRender = true;
        try
        {
            AnimationClips.Clear();
            AnimationSkins.Clear();
            SelectedAnimationClip = null;
            SelectedAnimationSkin = null;
            AnimationTimeSeconds = 0;
            AnimationDurationSeconds = 0;
        }
        finally
        {
            _suppressAnimationRender = false;
        }

        var old = Interlocked.Exchange(ref _activeAnimationHandle, null);
        if (old is not null)
            RetireAnimationHandle(old);
    }

    private void RetireAnimationHandle(ActiveAnimationHandle handle)
    {
        Volatile.Write(ref handle.Retired, 1);
        try { handle.Cts.Cancel(); }
        catch (ObjectDisposedException) { }

        Task retireTask = Task.Run(async () =>
        {
            try
            {
                Task inFlight;
                lock (handle.RequestLock) inFlight = handle.ActiveRenderTask;
                await inFlight.ConfigureAwait(false);
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Animation retirement: {0}", ex); }
            finally
            {
                handle.Session.Dispose();
                handle.Cts.Dispose();
            }
        });

        _ = Track(retireTask);
    }

    partial void OnSelectedAnimationClipChanged(AnimationClipInfo? value)
    {
        if (_suppressAnimationRender) return;
        _suppressAnimationRender = true;
        AnimationDurationSeconds = value?.DurationSeconds ?? 0;
        if (_animationTimer is not null)
        {
            _animationTimer.Interval = TimeSpan.FromSeconds(1.0 / Math.Clamp(value?.DefaultFps ?? 30f, 10f, 60f));
            if (!HasAnimationDuration) { _animationTimer.Stop(); IsAnimationPlaying = false; }
        }
        AnimationTimeSeconds = 0;
        _suppressAnimationRender = false;
        RenderCurrentAnimationFrame();
    }

    partial void OnSelectedAnimationSkinChanged(string? value)
    {
        if (_suppressAnimationRender) return;
        RenderCurrentAnimationFrame();
    }

    partial void OnAnimationTimeSecondsChanged(double value)
    {
        if (_suppressAnimationRender) return;
        RenderCurrentAnimationFrame();
    }

    [RelayCommand]
    private void ToggleAnimationPlayback()
    {
        if (_activeAnimationHandle is null) return;
        if (IsAnimationPlaying)
        {
            _animationTimer?.Stop();
            IsAnimationPlaying = false;
            return;
        }

        if (AnimationDurationSeconds <= 0.001) return;

        float fps = Math.Clamp(SelectedAnimationClip?.DefaultFps ?? 30f, 10f, 60f);
        if (_animationTimer is null)
        {
            _animationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.0 / fps) };
            _animationTimer.Tick += OnAnimationTimerTick;
        }
        else
        {
            _animationTimer.Interval = TimeSpan.FromSeconds(1.0 / fps);
        }

        IsAnimationPlaying = true;
        _animationTimer.Start();
    }

    [RelayCommand]
    private void StepAnimationPrev()
    {
        if (_activeAnimationHandle is null || AnimationDurationSeconds <= 0.001) return;
        if (IsAnimationPlaying) ToggleAnimationPlayback();
        double dt = 1.0 / Math.Clamp(SelectedAnimationClip?.DefaultFps ?? 30f, 10f, 60f);
        double next = AnimationTimeSeconds - dt;
        if (next < 0) next = AnimationDurationSeconds;
        AnimationTimeSeconds = next;
    }

    [RelayCommand]
    private void StepAnimationNext()
    {
        if (_activeAnimationHandle is null || AnimationDurationSeconds <= 0.001) return;
        if (IsAnimationPlaying) ToggleAnimationPlayback();
        double dt = 1.0 / Math.Clamp(SelectedAnimationClip?.DefaultFps ?? 30f, 10f, 60f);
        double next = AnimationTimeSeconds + dt;
        if (next > AnimationDurationSeconds) next = 0;
        AnimationTimeSeconds = next;
    }

    private void OnAnimationTimerTick(object? sender, EventArgs e)
    {
        if (_activeAnimationHandle is null || !IsAnimationPlaying || AnimationDurationSeconds <= 0.001)
        {
            _animationTimer?.Stop();
            IsAnimationPlaying = false;
            return;
        }

        double dt = _animationTimer?.Interval.TotalSeconds ?? (1.0 / 30.0);
        double next = AnimationTimeSeconds + dt;
        if (next > AnimationDurationSeconds) next -= AnimationDurationSeconds;
        _suppressAnimationRender = true;
        AnimationTimeSeconds = next;
        _suppressAnimationRender = false;
        RenderCurrentAnimationFrame();
    }

    private void RenderCurrentAnimationFrame()
    {
        var handle = _activeAnimationHandle;
        if (handle is null || Volatile.Read(ref handle.Retired) != 0) return;

        var req = (SelectedAnimationClip?.Name, SelectedAnimationSkin, (float)AnimationTimeSeconds, Volatile.Read(ref _previewSeq));
        lock (handle.RequestLock)
        {
            handle.LatestRequest = req;
            Volatile.Write(ref handle.RenderPending, 1);
            if (Interlocked.Exchange(ref handle.RenderBusy, 1) != 0)
                return;

            handle.ActiveRenderTask = Task.Run(() => RunAnimationRenderLoop(handle));
        }
    }

    private void RunAnimationRenderLoop(ActiveAnimationHandle handle)
    {
        try
        {
            while (Volatile.Read(ref handle.Retired) == 0 && !handle.Cts.IsCancellationRequested)
            {
                if (Interlocked.Exchange(ref handle.RenderPending, 0) == 0)
                    break;

                (string? Clip, string? Skin, float Time, long PreviewSeq) req;
                lock (handle.RequestLock)
                    req = handle.LatestRequest;

                try
                {
                    var res = handle.Session.RenderFrame(req.Clip, req.Skin, req.Time, 0, 0, handle.Cts.Token);
                    if (Volatile.Read(ref handle.Retired) != 0 || handle.Cts.IsCancellationRequested)
                    {
                        if (res.IsSuccess) res.Value.Dispose();
                        break;
                    }

                    if (!res.IsSuccess)
                    {
                        var err = res.Error!;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (Volatile.Read(ref _disposed) != 0 || req.PreviewSeq != Volatile.Read(ref _previewSeq) || !ReferenceEquals(_activeAnimationHandle, handle))
                                return;
                            AddDiagnostic(err);
                            StatusText = $"动画帧渲染失败：{err.Message}";
                        }, DispatcherPriority.Background);
                        continue;
                    }

                    using var img = res.Value;
                    var frame = BitmapInterop.PreparePremulBgra(img);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (Volatile.Read(ref _disposed) != 0 || req.PreviewSeq != Volatile.Read(ref _previewSeq) || !ReferenceEquals(_activeAnimationHandle, handle))
                            return;
                        var bmp = BitmapInterop.CreateBitmap(frame);
                        var old = PreviewBitmap;
                        PreviewBitmap = bmp;
                        old?.Dispose();
                    }, DispatcherPriority.Render);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (Volatile.Read(ref handle.Retired) == 0 && !handle.Cts.IsCancellationRequested)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (Volatile.Read(ref _disposed) != 0 || req.PreviewSeq != Volatile.Read(ref _previewSeq) || !ReferenceEquals(_activeAnimationHandle, handle))
                                return;
                            AddDiagnostic(DiagnosticMessage.Warn(DiagnosticCode.MalformedData, $"动画帧渲染异常：{ex.Message}", handle.Session.DisplayName));
                        }, DispatcherPriority.Background);
                    }
                    break;
                }
            }
        }
        finally
        {
            bool restart = false;
            lock (handle.RequestLock)
            {
                Interlocked.Exchange(ref handle.RenderBusy, 0);
                if (Volatile.Read(ref handle.Retired) == 0 &&
                    !handle.Cts.IsCancellationRequested &&
                    Volatile.Read(ref handle.RenderPending) != 0 &&
                    Interlocked.Exchange(ref handle.RenderBusy, 1) == 0)
                {
                    handle.ActiveRenderTask = Task.Run(() => RunAnimationRenderLoop(handle));
                    restart = true;
                }
            }
            _ = restart;
        }
    }

    private void ShowContainerCard(VfsNode node, bool invalidateExisting = true)
    {
        if (invalidateExisting)
        {
            InvalidateActivePreview();
        }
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

    [RelayCommand(CanExecute = nameof(CanConvertSelectedAudio))]
    private Task ConvertSelectedAudioWithToolAsync() =>
        RunGuardedCommandAsync(async () =>
        {
            if (!CanConvertSelectedAudio || _currentAudioBytes is null || string.IsNullOrEmpty(_currentAudioExt)) return;
            if (ValidateToolSettings(VgmstreamPath, VgmstreamArgs) is { } error)
            {
                VgmstreamValidationOk = false;
                VgmstreamValidationText = AudioStatus = error;
                NotifyAudioCommands();
                return;
            }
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
            if (!sourceExt.StartsWith('.') || !sourceExt.Skip(1).All(char.IsAsciiLetterOrDigit)) sourceExt = ".bin";
            long opSeq = BeginBusyOperation(true, out var cts);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, _previewCts?.Token ?? default);
            var ct = linked.Token;
            string inputFile = Path.Combine(tempRoot, "input" + sourceExt);
            string outputDir = Path.Combine(tempRoot, "out");
            try
            {
                Directory.CreateDirectory(tempRoot);
                await File.WriteAllBytesAsync(inputFile, sourceBytes, ct);
                ct.ThrowIfCancellationRequested();
                if (!VgmstreamEnabled || config.ExecutablePath != VgmstreamPath || config.ArgumentsTemplate != VgmstreamArgs) return;
                var res = await _externalToolRunner.RunAsync(config, inputFile, outputDir, BuildContext(_lastOpenedRoot, ct));
                ct.ThrowIfCancellationRequested();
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
                    var converted = await StudioSessionManager.ReadFileBoundedAsync(wav, 256L * 1024 * 1024, ct);
                    ct.ThrowIfCancellationRequested();
                    if (seq != Volatile.Read(ref _previewSeq)) return;
                    if (!converted.IsSuccess)
                    {
                        AddDiagnostic(converted.Error!);
                        AudioStatus = converted.Error!.Message;
                        return;
                    }
                    _convertedWav = converted.Value;
                    AudioStatus = $"转换完成 ({FormatSize(_convertedWav.Length)}) — 可点击播放";
                    if (SelectedTabIndex == 0 && ShowInspectorPane) PlayAudioPreview();
                }
                else
                {
                    AudioStatus = "外部工具未生成 WAV 输出文件";
                }
            }
            finally
            {
                EndBusyOperation(opSeq, cts);
                try { Directory.Delete(tempRoot, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }, "外部音频转换");

    public async Task ExportCurrentAudioAsync(string outputPath, bool convertToWav)
    {
        if (!CanExportAudio || _currentAudioBytes is null || string.IsNullOrEmpty(_currentAudioExt)) return;
        byte[] bytes = _currentAudioBytes;
        string ext = _currentAudioExt;
        long previewSeq = Volatile.Read(ref _previewSeq);
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        try
        {
            if (convertToWav)
            {
                AudioStatus = "正在转换为 WAV…";
                byte[] wav = _convertedWav ?? await Task.Run(() => AudioPreviewService.ConvertToWavBytes(bytes, ext), cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                await WriteFileAtomicallyAsync(outputPath, wav, cts.Token);
                if (previewSeq == Volatile.Read(ref _previewSeq))
                {
                    AudioStatus = $"已导出 WAV ({FormatSize(wav.Length)})";
                }
                if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = $"音频已转为 WAV：{outputPath}";
            }
            else
            {
                await WriteFileAtomicallyAsync(outputPath, bytes, cts.Token);
                if (previewSeq == Volatile.Read(ref _previewSeq))
                {
                    AudioStatus = $"已保存音频 ({ext}, {FormatSize(bytes.Length)})";
                }
                if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = $"音频已保存：{outputPath}";
            }
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "音频导出已取消";
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }
    }

    [RelayCommand]
    private void PlayAudioPreview()
    {
        if (_currentAudioBytes is null || string.IsNullOrEmpty(_currentAudioExt)) return;
        try
        {
            string ext = _convertedWav is null ? _currentAudioExt : ".wav";
            _audioPlayer.PlayBytes(_convertedWav ?? _currentAudioBytes, ext);
            IsAudioPaused = false;
            IsAudioPlaying = _audioPlayer.IsPlaying;
            AudioStatus = $"正在播放 ({ext})";
        }
        catch (Exception ex)
        {
            IsAudioPlaying = IsAudioPaused = false;
            AudioStatus = $"播放失败（可配置并启用外部 vgmstream-cli 转换）: {ex.Message}";
            AddDiagnostic(DiagnosticMessage.Warn(DiagnosticCode.UnsupportedVariant, AudioStatus, SelectedFileNode?.Name));
        }
    }

    [RelayCommand]
    private void StopAudioPreview()
    {
        _audioPlayer.Stop();
        IsAudioPlaying = IsAudioPaused = false;
        if (HasAudioPreview) AudioStatus = $"已停止 ({_currentAudioExt})";
    }

    private static string DecodeTextSmart(byte[] bytes, bool truncated, out string encodingName)
    {
        // A non-final decoder buffers any incomplete UTF-8 sequence at the preview boundary.
        string Utf8(int offset, bool strict)
        {
            var decoder = new UTF8Encoding(false, strict).GetDecoder();
            char[] chars = new char[bytes.Length];
            int count = decoder.GetChars(bytes, offset, bytes.Length - offset, chars, 0, flush: !truncated);
            return new string(chars, 0, count);
        }
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encodingName = "UTF-8 BOM";
            return Utf8(3, false);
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
            string s = Utf8(0, true);
            encodingName = "UTF-8";
            return s;
        }
        catch (DecoderFallbackException)
        {
            encodingName = "Shift-JIS (CP932)";
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }
}
