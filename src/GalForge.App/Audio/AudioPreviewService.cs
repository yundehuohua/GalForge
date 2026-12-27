using NAudio.Wave;
using NVorbis;

namespace GalForge.App.Audio;

/// <summary>
/// Windows audio preview and built-in WAV export service.
/// Plays Ogg Vorbis in-memory via pure-C# NVorbis (MIT), WAV in-memory via WaveFileReader,
/// and MP3/M4A/AAC/WMA/FLAC via Windows MediaFoundationReader + WasapiOut.
/// </summary>
public sealed class AudioPreviewService : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Func<IWavePlayer> _createPlayer;
    private IWavePlayer? _output;
    private EventHandler<StoppedEventArgs>? _stopped;
    private long _generation;
    private bool _disposed;
    private WaveStream? _reader;
    private VorbisReader? _vorbisReader;
    private MemoryStream? _memStream;
    private string? _tempFile;

#pragma warning disable CS0618 // WasapiOut remains supported for stream/sample playback
    public AudioPreviewService() : this(static () => new WasapiOut()) { }
#pragma warning restore CS0618

    internal AudioPreviewService(Func<IWavePlayer> createPlayer) => _createPlayer = createPlayer;

    /// <summary>Raised once on natural completion, on the caller's context when available.</summary>
    public event EventHandler? PlaybackEnded;

    public event EventHandler<Exception>? PlaybackFailed;

    public bool IsPaused
    {
        get { lock (_gate) return _output?.PlaybackState == PlaybackState.Paused; }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_output?.PlaybackState == PlaybackState.Playing) _output.Pause();
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_output?.PlaybackState == PlaybackState.Paused) _output.Play();
        }
    }

    public bool IsPlaying
    {
        get { lock (_gate) return _output?.PlaybackState == PlaybackState.Playing; }
    }

    public void PlayBytes(byte[] audioBytes, string extension)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ReleasePlayback(stop: true);
            try
            {
                var source = OpenSource(audioBytes, NormalizeExt(extension));
                var output = _output = _createPlayer();
                output.Init(source);
                long generation = _generation;
                var context = SynchronizationContext.Current;
                _stopped = (_, args) =>
                {
                    // Stop/Dispose can join the playback thread. Never wait for _gate on that thread.
                    void Finish(object? _) => FinishPlayback(generation, args);
                    if (context is not null) context.Post(Finish, null);
                    else ThreadPool.QueueUserWorkItem(Finish);
                };
                output.PlaybackStopped += _stopped;
                output.Play();
            }
            catch
            {
                ReleasePlayback(stop: true);
                throw;
            }
        }
    }

    private IWaveProvider OpenSource(byte[] audioBytes, string safeExt)
    {
        if (safeExt == ".ogg" || LooksLikeOgg(audioBytes))
        {
            _memStream = new MemoryStream(audioBytes, writable: false);
            _vorbisReader = new VorbisReader(_memStream, closeOnDispose: false);
            if (_vorbisReader.Channels <= 0 || _vorbisReader.SampleRate <= 0)
                throw new InvalidDataException("Invalid Ogg Vorbis channel count or sample rate.");
            return new VorbisSampleProvider(_vorbisReader).ToWaveProvider();
        }

        if (safeExt == ".wav")
        {
            _memStream = new MemoryStream(audioBytes, writable: false);
            return _reader = new WaveFileReader(_memStream);
        }

        _tempFile = Path.Combine(Path.GetTempPath(), $"galforge-audio-{Guid.NewGuid():N}{safeExt}");
        File.WriteAllBytes(_tempFile, audioBytes);
        return _reader = new MediaFoundationReader(_tempFile);
    }

    private void FinishPlayback(long generation, StoppedEventArgs args)
    {
        lock (_gate)
        {
            if (generation != _generation) return;
            ReleasePlayback(stop: false);
        }
        if (args.Exception is null) PlaybackEnded?.Invoke(this, EventArgs.Empty);
        else PlaybackFailed?.Invoke(this, args.Exception);
    }

    public static byte[] ConvertToWavBytes(byte[] audioBytes, string extension, long maxOutputBytes = 256L * 1024 * 1024)
    {
        string safeExt = NormalizeExt(extension);
        if (safeExt == ".wav")
        {
            if (audioBytes.LongLength > maxOutputBytes)
            {
                throw new InvalidDataException($"WAV data exceeds output limit ({maxOutputBytes} bytes).");
            }
            return audioBytes;
        }

        if (safeExt == ".ogg" || LooksLikeOgg(audioBytes))
        {
            using var inMs = new MemoryStream(audioBytes, writable: false);
            using var vorbis = new VorbisReader(inMs, closeOnDispose: false);
            if (vorbis.Channels <= 0 || vorbis.SampleRate <= 0)
            {
                throw new InvalidDataException("Invalid Ogg Vorbis channel count or sample rate.");
            }
            var pcmFormat = new WaveFormat(vorbis.SampleRate, 16, vorbis.Channels);
            return EncodeSampleProviderToWav(new VorbisSampleProvider(vorbis), pcmFormat, maxOutputBytes);
        }

        string tempIn = Path.Combine(Path.GetTempPath(), $"galforge-conv-{Guid.NewGuid():N}{safeExt}");
        try
        {
            File.WriteAllBytes(tempIn, audioBytes);
            using var reader = new MediaFoundationReader(tempIn);
            var pcmFormat = new WaveFormat(reader.WaveFormat.SampleRate, 16, reader.WaveFormat.Channels);
            return EncodeSampleProviderToWav(reader.ToSampleProvider(), pcmFormat, maxOutputBytes);
        }
        finally
        {
            try { if (File.Exists(tempIn)) File.Delete(tempIn); } catch { }
        }
    }

    private static byte[] EncodeSampleProviderToWav(ISampleProvider source, WaveFormat pcmFormat, long maxOutputBytes)
    {
        using var outMs = new MemoryStream();
        using (var wrapper = new LeaveOpenStream(outMs))
        using (var writer = new WaveFileWriter(wrapper, pcmFormat))
        {
            float[] floatBuf = new float[4096];
            long writtenBytes = 0;
            while (true)
            {
                int read = source.Read(floatBuf.AsSpan());
                if (read <= 0) break;
                writtenBytes += read * 2L;
                if (writtenBytes > maxOutputBytes)
                {
                    throw new InvalidDataException($"Converted WAV exceeds limit ({maxOutputBytes} bytes).");
                }
                writer.WriteSamples(floatBuf, 0, read);
            }
        }
        if (outMs.Length > maxOutputBytes) throw new InvalidDataException("WAV exceeds output limit.");
        return outMs.ToArray();
    }

    private static string NormalizeExt(string extension)
    {
        string trimmed = string.IsNullOrWhiteSpace(extension) ? ".bin" : extension.Trim().ToLowerInvariant();
        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }

    private static bool LooksLikeOgg(ReadOnlySpan<byte> data)
        => data.Length >= 5 && data[0] == (byte)'O' && data[1] == (byte)'g' && data[2] == (byte)'g' && data[3] == (byte)'S' && data[4] == 0x00;

    public void Stop()
    {
        lock (_gate) ReleasePlayback(stop: true);
    }

    private void ReleasePlayback(bool stop)
    {
        ++_generation;
        if (_output is { } output)
        {
            _output = null;
            output.PlaybackStopped -= _stopped;
            _stopped = null;
            if (stop)
            {
                try { output.Stop(); } catch { /* Device may have been unplugged. */ }
            }
            output.Dispose();
        }

        _reader?.Dispose();
        _reader = null;
        _vorbisReader?.Dispose();
        _vorbisReader = null;
        _memStream?.Dispose();
        _memStream = null;
        if (_tempFile is { } tempFile)
        {
            try { File.Delete(tempFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _tempFile = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleasePlayback(stop: true);
            PlaybackEnded = null;
            PlaybackFailed = null;
        }
    }

    private sealed class VorbisSampleProvider(VorbisReader reader) : ISampleProvider
    {
        private float[] _scratch = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(reader.SampleRate, reader.Channels);

        public int Read(float[] buffer, int offset, int count) => reader.ReadSamples(buffer, offset, count);

        public int Read(Span<float> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (_scratch.Length < buffer.Length) _scratch = new float[buffer.Length];
            int read = reader.ReadSamples(_scratch, 0, buffer.Length);
            if (read > 0) _scratch.AsSpan(0, read).CopyTo(buffer);
            return read;
        }
    }

    private sealed class LeaveOpenStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing) { }
    }
}
