using NAudio.Wave;

namespace GalForge.App.Audio;

/// <summary>
/// Windows-only audio preview playback service using NAudio.Wasapi + MediaFoundationReader.
/// Supports WAV/MP3/M4A/AAC/WMA natively on Windows without external binaries.
/// </summary>
public sealed class AudioPreviewService : IDisposable
{
#pragma warning disable CS0618 // WasapiOut remains supported for MediaFoundationReader stream playback
    private WasapiOut? _output;
#pragma warning restore CS0618
    private WaveStream? _reader;
    private string? _tempFile;

    public bool IsPlaying => _output?.PlaybackState == PlaybackState.Playing;

    public void PlayBytes(byte[] audioBytes, string extension)
    {
        Stop();
        string safeExt = extension.StartsWith('.') ? extension : "." + extension;
        _tempFile = Path.Combine(Path.GetTempPath(), $"galforge-audio-{Guid.NewGuid():N}{safeExt}");
        File.WriteAllBytes(_tempFile, audioBytes);

        try
        {
            _reader = new MediaFoundationReader(_tempFile);
#pragma warning disable CS0618
            _output = new WasapiOut();
#pragma warning restore CS0618
            _output.Init(_reader);
            _output.Play();
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        try { _output?.Stop(); } catch { }
        _output?.Dispose();
        _output = null;

        _reader?.Dispose();
        _reader = null;

        if (!string.IsNullOrEmpty(_tempFile) && File.Exists(_tempFile))
        {
            try { File.Delete(_tempFile); } catch { }
            _tempFile = null;
        }
    }

    public void Dispose() => Stop();
}
