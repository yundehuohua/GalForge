using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly DispatcherTimer _audioTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private bool _scrubbingAudio;
    private bool _seekPending;
    private double _audioPositionSeconds;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(AudioDurationLabel), nameof(CanSeekAudio))]
    private double _audioDurationSeconds;

    public bool CanSeekAudio => AudioDurationSeconds > 0 && (IsAudioPlaying || IsAudioPaused);
    public string AudioDurationLabel => AudioDurationSeconds > 0 ? AudioTime(AudioDurationSeconds) : "--:--";
    public string AudioPositionLabel => AudioTime(AudioPositionSeconds);

    private static string AudioTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : time.ToString(@"mm\:ss");
    }

    // Only user input goes through the setter. Playback updates never seek the decoder.
    public double AudioPositionSeconds
    {
        get => _audioPositionSeconds;
        set
        {
            if (!CanSeekAudio || !double.IsFinite(value)) return;
            double target = Math.Clamp(value, 0, AudioDurationSeconds);
            if (!SetAudioPosition(target)) return;
            if (_scrubbingAudio) _seekPending = true;
            else SeekAudio();
        }
    }

    private bool SetAudioPosition(double seconds)
    {
        if (!SetProperty(ref _audioPositionSeconds, seconds, nameof(AudioPositionSeconds))) return false;
        OnPropertyChanged(nameof(AudioPositionLabel));
        return true;
    }

    internal void BeginAudioScrub()
    {
        if (CanSeekAudio) _scrubbingAudio = true;
    }

    internal void EndAudioScrub()
    {
        _scrubbingAudio = false;
        if (!_seekPending) return;
        _seekPending = false;
        if (CanSeekAudio) SeekAudio();
    }

    private void SeekAudio()
    {
        try
        {
            _audioPlayer.Seek(TimeSpan.FromSeconds(AudioPositionSeconds));
        }
        catch (Exception ex)
        {
            StopAudioPreview();
            OnAudioPlaybackFailed(this, ex);
        }
    }

    private void UpdateAudioPosition(object? sender, EventArgs e)
    {
        if (!_scrubbingAudio && CanSeekAudio && _audioPlayer.IsPlaying)
            SetAudioPosition(_audioPlayer.Position.TotalSeconds);
    }

    private void SyncAudioPlayback()
    {
        // Set the new state first so a pause/resume never transiently disables the slider.
        if (_audioPlayer.IsPaused)
        {
            IsAudioPaused = true;
            IsAudioPlaying = false;
            _audioTimer.Stop();
            if (!_scrubbingAudio) SetAudioPosition(_audioPlayer.Position.TotalSeconds);
        }
        else
        {
            IsAudioPlaying = _audioPlayer.IsPlaying;
            IsAudioPaused = false;
            if (CanSeekAudio) _audioTimer.Start();
        }
    }

    private void ResetAudioTimeline(bool completed = false)
    {
        _audioTimer.Stop();
        _scrubbingAudio = _seekPending = false;
        IsAudioPlaying = IsAudioPaused = false;
        SetAudioPosition(completed ? AudioDurationSeconds : 0);
        if (!completed) AudioDurationSeconds = 0;
    }
}
