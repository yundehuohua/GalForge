using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Audio;
using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private byte[]? _convertedWav;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AudioPlayButtonLabel), nameof(CanSeekAudio))] private bool _isAudioPlaying;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AudioPlayButtonLabel), nameof(CanSeekAudio))] private bool _isAudioPaused;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AudioVolumeLabel), nameof(EffectiveAudioVolume), nameof(IsAudioEffectivelyMuted))] private double _audioVolumePercent = 100.0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AudioVolumeLabel), nameof(EffectiveAudioVolume), nameof(IsAudioEffectivelyMuted))] private bool _isAudioMuted;
    [ObservableProperty] private bool _audioLoopSingle;
    [ObservableProperty] private bool _audioAutoAdvance;
    public double EffectiveAudioVolume => IsAudioMuted ? 0.0 : Math.Clamp(AudioVolumePercent / 100.0, 0.0, 1.0);
    public bool IsAudioEffectivelyMuted => IsAudioMuted || AudioVolumePercent <= 0.1;
    public string AudioVolumeLabel => IsAudioMuted ? "静音" : $"{Math.Round(Math.Clamp(AudioVolumePercent, 0, 100)):0}%";
    public string AudioVolumeIconKey => IsAudioEffectivelyMuted ? "Icon.VolumeMute" : "Icon.Volume";
    public bool CanPreviousAudioEntry => FindAdjacentAudioNode(-1) is not null;
    public bool CanNextAudioEntry => FindAdjacentAudioNode(1) is not null;
    public string AudioPlayButtonLabel => IsAudioPlaying ? "暂停" : IsAudioPaused ? "继续" : "播放";
    public bool CanExportAudio => HasAudioPreview && CanOpenRoot;
    public bool CanOpenVideoExternally => HasVideoPreview && CanOpenRoot && !IsMultiSelection && !IsVideoOpening &&
        !VideoRequiresSpecializedPlayer;
    public bool CanConvertSelectedAudio => CanExportAudio && VgmstreamEnabled && VgmstreamValidationOk != false &&
        !string.IsNullOrWhiteSpace(VgmstreamPath) && !string.IsNullOrWhiteSpace(VgmstreamArgs);

    partial void OnAudioVolumePercentChanged(double value)
    {
        double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.0, 100.0) : 100.0;
        if (Math.Abs(clamped - value) > 0.0001)
        {
            AudioVolumePercent = clamped;
            return;
        }
        if (clamped > 0.0 && IsAudioMuted) IsAudioMuted = false;
        _audioPlayer.Volume = (float)EffectiveAudioVolume;
        OnPropertyChanged(nameof(AudioVolumeIconKey));
        SaveSettings();
    }

    partial void OnIsAudioMutedChanged(bool value)
    {
        _audioPlayer.Volume = (float)EffectiveAudioVolume;
        OnPropertyChanged(nameof(AudioVolumeIconKey));
    }

    partial void OnAudioLoopSingleChanged(bool value)
    {
        if (value && AudioAutoAdvance) AudioAutoAdvance = false;
        SaveSettings();
    }

    partial void OnAudioAutoAdvanceChanged(bool value)
    {
        if (value && AudioLoopSingle) AudioLoopSingle = false;
        SaveSettings();
    }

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
        OnPropertyChanged(nameof(CanPreviousAudioEntry));
        OnPropertyChanged(nameof(CanNextAudioEntry));
        ToggleAudioPlaybackCommand.NotifyCanExecuteChanged();
        ConvertSelectedAudioWithToolCommand.NotifyCanExecuteChanged();
        PreviousAudioEntryCommand.NotifyCanExecuteChanged();
        NextAudioEntryCommand.NotifyCanExecuteChanged();
    }

    private VfsNode? FindAdjacentAudioNode(int direction)
    {
        int start = EntryIndex;
        if (start < 0 || VisibleEntries.Count <= 1) return null;
        for (int i = start + direction; (uint)i < (uint)VisibleEntries.Count; i += direction)
        {
            var candidate = VisibleEntries[i];
            if ((candidate.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0 &&
                !UiFormat.IsContainer(candidate) &&
                !UiFormat.IsUnavailable(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    [RelayCommand]
    private void ToggleAudioMute() => IsAudioMuted = !IsAudioMuted;

    [RelayCommand(CanExecute = nameof(CanPreviousAudioEntry))]
    private void PreviousAudioEntry() => StepToAdjacentAudio(-1, autoPlay: true);

    [RelayCommand(CanExecute = nameof(CanNextAudioEntry))]
    private void NextAudioEntry() => StepToAdjacentAudio(1, autoPlay: true);

    private void StepToAdjacentAudio(int direction, bool autoPlay)
    {
        if (FindAdjacentAudioNode(direction) is not { } next) return;
        SelectRow(next);
        if (autoPlay)
            Volatile.Write(ref _autoPlayPreviewSeq, Volatile.Read(ref _previewSeq));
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
            SyncAudioPlayback();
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
            ResetAudioTimeline();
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
            if (SelectedTabIndex == 0 && ShowInspectorPane)
            {
                if (AudioLoopSingle)
                {
                    PlayAudioPreview();
                    return;
                }
                if (AudioAutoAdvance)
                {
                    if (FindAdjacentAudioNode(1) is { } next)
                    {
                        SelectRow(next);
                        Volatile.Write(ref _autoPlayPreviewSeq, Volatile.Read(ref _previewSeq));
                        return;
                    }
                    ResetAudioTimeline(completed: true);
                    AudioStatus = $"列表播放完毕 ({_currentAudioExt})";
                    return;
                }
            }
            ResetAudioTimeline(completed: true);
            AudioStatus = $"播放完毕 ({_currentAudioExt})";
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply, DispatcherPriority.Background);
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
                if (!sourceResult.IsSuccess)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException(UiFormat.LocalizeDiagnostic(sourceResult.Error!, node.Name));
                }
                await using var source = sourceResult.Value;
                token.ThrowIfCancellationRequested();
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
                await AtomicFile.WriteBytesAsync(outputPath, wav, cts.Token);
                if (previewSeq == Volatile.Read(ref _previewSeq))
                {
                    AudioStatus = $"已导出 WAV ({FormatSize(wav.Length)})";
                }
                if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = $"音频已转为 WAV：{outputPath}";
            }
            else
            {
                await AtomicFile.WriteBytesAsync(outputPath, bytes, cts.Token);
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
            ResetAudioTimeline();
            AudioDurationSeconds = Math.Max(0, _audioPlayer.Duration.TotalSeconds);
            SyncAudioPlayback();
            AudioStatus = $"正在播放 ({ext})";
        }
        catch (Exception ex)
        {
            ResetAudioTimeline();
            AudioStatus = $"播放失败（可配置并启用外部 vgmstream-cli 转换）: {ex.Message}";
            AddDiagnostic(DiagnosticMessage.Warn(DiagnosticCode.UnsupportedVariant, AudioStatus, SelectedFileNode?.Name));
        }
    }

    [RelayCommand]
    private void StopAudioPreview()
    {
        _audioPlayer.Stop();
        ResetAudioTimeline();
        if (HasAudioPreview) AudioStatus = $"已停止 ({_currentAudioExt})";
    }
}
