using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.Core.Media;
using GalForge.Core.Operations;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly record struct AnimationRequest(string? Clip, string? Skin, float Time);

    private sealed class ActiveAnimationHandle(ISkeletonAnimationSession session)
    {
        public ISkeletonAnimationSession Session { get; } = session;
        public CancellationTokenSource Cts { get; } = new();
        public Task ActiveRenderTask { get; set; } = Task.CompletedTask;
        public AnimationRequest? Pending { get; set; }
    }

    private void AttachAnimationSession(ISkeletonAnimationSession session)
    {
        StopAndDisposeAnimationSession();
        _activeAnimationHandle = new ActiveAnimationHandle(session);
        _suppressAnimationRender = true;
        try
        {
            foreach (var clip in session.Animations) AnimationClips.Add(clip);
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
        if (_activeAnimationHandle is null && _animationTimer is null) return;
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

        if (_activeAnimationHandle is not { } old) return;
        _activeAnimationHandle = null;
        old.Cts.Cancel();
        _ = Track(Task.Run(async () =>
        {
            using var cancellation = old.Cts;
            using var session = old.Session;
            await old.ActiveRenderTask.ConfigureAwait(false);
        }));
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

    // UI events replace the one pending request while the worker renders the current frame.
    // Awaiting each presentation also bounds queued pixel buffers when the UI thread is busy.
    private void RenderCurrentAnimationFrame()
    {
        if (_activeAnimationHandle is not { } handle) return;
        handle.Pending = new(SelectedAnimationClip?.Name, SelectedAnimationSkin, (float)AnimationTimeSeconds);
        if (handle.ActiveRenderTask.IsCompleted)
            handle.ActiveRenderTask = RenderAnimationLoopAsync(handle);
    }

    private async Task RenderAnimationLoopAsync(ActiveAnimationHandle handle)
    {
        var ct = handle.Cts.Token;
        // Record ActiveRenderTask before a synchronous completion can trigger a selection change.
        await Task.Yield();
        while (!ct.IsCancellationRequested && handle.Pending is { } request)
        {
            handle.Pending = null;
            try
            {
                var result = await Task.Run(() => RenderAnimationFrame(handle.Session, request, ct), ct);
                if (ct.IsCancellationRequested || !ReferenceEquals(_activeAnimationHandle, handle)) return;
                if (!result.IsSuccess)
                {
                    AddDiagnostic(result.Error!);
                    StatusText = $"动画帧渲染失败：{result.Error!.Message}";
                    continue;
                }
                ReplacePreviewBitmap(BitmapInterop.CreateBitmap(result.Value));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_activeAnimationHandle, handle)) return;
                AddDiagnostic(DiagnosticMessage.Warn(DiagnosticCode.MalformedData,
                    $"动画帧渲染异常：{ex.Message}", handle.Session.DisplayName));
            }
        }
    }

    private static Result<BitmapInterop.PremulBgraFrame> RenderAnimationFrame(
        ISkeletonAnimationSession session, AnimationRequest request, CancellationToken ct)
    {
        var frame = session.RenderFrame(request.Clip, request.Skin, request.Time, 0, 0, ct);
        if (!frame.IsSuccess) return frame.MapFailure<BitmapInterop.PremulBgraFrame>();
        using var image = frame.Value;
        ct.ThrowIfCancellationRequested();
        return Result<BitmapInterop.PremulBgraFrame>.Ok(BitmapInterop.PreparePremulBgra(image, ct));
    }
}
