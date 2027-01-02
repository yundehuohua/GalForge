using System.Diagnostics;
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
    private IWaveProvider? _source;
    private TimeSpan _duration;
    private TimeSpan _offset;
    private readonly Stopwatch _clock = new();
    private EventHandler<StoppedEventArgs>? _stopped;
    private long _generation;
    private float _volume = 1.0f;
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
        get { lock (_gate) return _source is not null && (_output is null || _output.PlaybackState == PlaybackState.Paused); }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_output?.PlaybackState != PlaybackState.Playing) return;
            _output.Pause();
            _clock.Stop();
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_output is null && _source is not null) StartOutput(_source);
            else if (_output?.PlaybackState == PlaybackState.Paused)
            {
                _output.Play();
                _clock.Start();
            }
        }
    }

    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set => Volatile.Write(ref _volume, float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 1f);
    }

    public bool IsPlaying
    {
        get { lock (_gate) return _output?.PlaybackState == PlaybackState.Playing; }
    }

    public TimeSpan Duration
    {
        get { lock (_gate) return _duration; }
    }

    public TimeSpan Position
    {
        get
        {
            lock (_gate)
            {
                // Readers can be several buffers ahead. Prefer the device's playback cursor.
                var elapsed = _clock.Elapsed;
                if (_output is IWavePosition device)
                {
                    try
                    {
                        int rate = device.OutputWaveFormat.AverageBytesPerSecond;
                        if (rate > 0) elapsed = TimeSpan.FromSeconds((double)device.GetPosition() / rate);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                    {
                        // A device may disappear before PlaybackStopped arrives.
                    }
                }
                return TimeSpan.FromTicks(Math.Clamp(_offset.Ticks + elapsed.Ticks, 0, _duration.Ticks));
            }
        }
    }

    public void Seek(TimeSpan target)
    {
        lock (_gate)
        {
            if (_source is null || _duration <= TimeSpan.Zero) return;
            bool paused = IsPaused;
            target = TimeSpan.FromTicks(Math.Clamp(target.Ticks, 0, _duration.Ticks));
            try
            {
                // Flush pre-buffered audio and finish outstanding reads before changing decoder
                // position. Reuse the open source, including any Media Foundation temp file.
                ReleaseOutput(stop: true);
                if (_vorbisReader is { } vorbis)
                {
                    long sample = (long)(target.TotalSeconds * vorbis.SampleRate);
                    vorbis.SamplePosition = Math.Clamp(sample, 0, Math.Max(0, vorbis.TotalSamples - 1));
                    _offset = vorbis.TimePosition;
                }
                else if (_reader is { } reader)
                {
                    reader.CurrentTime = target;
                    _offset = reader.CurrentTime;
                }

                // Paused seeks leave the decoder ready without briefly starting the device.
                if (!paused) StartOutput(_source);
            }
            catch
            {
                ReleasePlayback(stop: true);
                throw;
            }
        }
    }

    public void PlayBytes(byte[] audioBytes, string extension)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ReleasePlayback(stop: true);
            try
            {
                IWaveProvider rawSource = OpenSource(audioBytes, NormalizeExt(extension));
                _duration = GetDuration();
                _source = new VolumeScalingWaveProvider(rawSource, () => Volatile.Read(ref _volume));
                StartOutput(_source);
            }
            catch
            {
                ReleasePlayback(stop: true);
                throw;
            }
        }
    }

    private TimeSpan GetDuration()
    {
        try
        {
            if (_vorbisReader is not null) return _vorbisReader.TotalTime;
            if (_reader is { CanSeek: true }) return _reader.TotalTime;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ArithmeticException)
        {
            // Keep sequential playback available if the stream has no usable duration.
        }
        return TimeSpan.Zero;
    }

    private void StartOutput(IWaveProvider source)
    {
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
        _clock.Restart();
    }

    private IWaveProvider OpenSource(byte[] audioBytes, string safeExt)
    {
        safeExt = ResolveContainer(audioBytes, safeExt);
        if (safeExt == ".ogg")
        {
            _memStream = new MemoryStream(audioBytes, writable: false);
            _vorbisReader = new VorbisReader(_memStream, closeOnDispose: false);
            if (_vorbisReader.Channels <= 0 || _vorbisReader.SampleRate <= 0)
                throw new InvalidDataException("Invalid Ogg Vorbis channel count or sample rate.");
            return new VorbisSampleProvider(_vorbisReader).ToWaveProvider();
        }

        if (safeExt == ".wav")
        {
            var ms = new MemoryStream(audioBytes, writable: false);
            WaveFileReader wavReader;
            try
            {
                wavReader = new WaveFileReader(ms);
            }
            catch
            {
                ms.Dispose();
                throw;
            }

            if (WavPcmDecoder.IsDirectPlayableWaveFormat(wavReader.WaveFormat))
            {
                _memStream = ms;
                return _reader = wavReader;
            }

            wavReader.Dispose();
            ms.Dispose();
            if (WavPcmDecoder.TryDecodeToPcm16(audioBytes, out byte[] pcmBytes, out WaveFormat pcmFormat))
            {
                _memStream = new MemoryStream(pcmBytes, writable: false);
                return _reader = new RawSourceWaveStream(_memStream, pcmFormat);
            }

            safeExt = ".wav";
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
        string safeExt = ResolveContainer(audioBytes, NormalizeExt(extension));
        if (safeExt == ".wav")
        {
            using (var ms = new MemoryStream(audioBytes, writable: false))
            using (var wavReader = new WaveFileReader(ms))
            {
                if (WavPcmDecoder.IsDirectPlayableWaveFormat(wavReader.WaveFormat))
                {
                    if (audioBytes.LongLength > maxOutputBytes)
                    {
                        throw new InvalidDataException($"WAV data exceeds output limit ({maxOutputBytes} bytes).");
                    }
                    return audioBytes;
                }
            }

            if (maxOutputBytes >= 44 &&
                WavPcmDecoder.TryDecodeToPcm16(audioBytes, out byte[] pcmBytes, out WaveFormat pcmFormat, maxOutputBytes - 44))
            {
                return WavPcmDecoder.WrapPcm16AsWav(pcmBytes, pcmFormat, maxOutputBytes);
            }

            safeExt = ".wav";
        }

        if (safeExt == ".ogg")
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

    /// <summary>Prefers the actual container signature, since game assets are often misnamed.</summary>
    private static string ResolveContainer(ReadOnlySpan<byte> data, string extension)
        => LooksLikeOgg(data) ? ".ogg" : LooksLikeWav(data) ? ".wav" : extension;

    private static bool LooksLikeOgg(ReadOnlySpan<byte> data)
        => data.Length >= 5 && data[0] == (byte)'O' && data[1] == (byte)'g' && data[2] == (byte)'g' && data[3] == (byte)'S' && data[4] == 0x00;

    private static bool LooksLikeWav(ReadOnlySpan<byte> data)
        => data.Length >= 12 && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
           && data[8] == (byte)'W' && data[9] == (byte)'A' && data[10] == (byte)'V' && data[11] == (byte)'E';

    public void Stop()
    {
        lock (_gate) ReleasePlayback(stop: true);
    }

    private void ReleaseOutput(bool stop)
    {
        ++_generation;
        _clock.Reset();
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
    }

    private void ReleasePlayback(bool stop)
    {
        ReleaseOutput(stop);
        _source = null;
        _offset = _duration = TimeSpan.Zero;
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

    internal sealed class VolumeScalingWaveProvider(IWaveProvider inner, Func<float> getVolume) : IWaveProvider
    {
        public WaveFormat WaveFormat => inner.WaveFormat;

        public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            if (read > 0) ApplyVolume(buffer[..read]);
            return read;
        }

        private void ApplyVolume(Span<byte> data)
        {
            float vol = getVolume();
            if (vol >= 0.999f) return;
            var format = inner.WaveFormat;
            if (vol <= 0.0001f)
            {
                // Unsigned 8-bit PCM silence is the midpoint (128), not zero.
                if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 8)
                    data.Fill(128);
                else
                    data.Clear();
                return;
            }
            if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
            {
                for (int i = 0; i + 4 <= data.Length; i += 4)
                {
                    float sample = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(data.Slice(i, 4)) * vol;
                    System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(data.Slice(i, 4), sample);
                }
            }
            else if (format.Encoding == WaveFormatEncoding.Pcm)
            {
                switch (format.BitsPerSample)
                {
                    case 16:
                        for (int i = 0; i + 2 <= data.Length; i += 2)
                        {
                            short sample = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(data.Slice(i, 2));
                            int scaled = Math.Clamp((int)Math.Round(sample * vol), short.MinValue, short.MaxValue);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(data.Slice(i, 2), (short)scaled);
                        }
                        break;
                    case 24:
                        for (int i = 0; i + 3 <= data.Length; i += 3)
                        {
                            int sample = data[i] | (data[i + 1] << 8) | ((sbyte)data[i + 2] << 16);
                            int scaled = Math.Clamp((int)Math.Round(sample * vol), -8388608, 8388607);
                            data[i] = (byte)(scaled & 0xFF);
                            data[i + 1] = (byte)((scaled >> 8) & 0xFF);
                            data[i + 2] = (byte)((scaled >> 16) & 0xFF);
                        }
                        break;
                    case 32:
                        for (int i = 0; i + 4 <= data.Length; i += 4)
                        {
                            int sample = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.Slice(i, 4));
                            long scaled = (long)Math.Round(sample * (double)vol);
                            int clamped = (int)Math.Clamp(scaled, int.MinValue, int.MaxValue);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.Slice(i, 4), clamped);
                        }
                        break;
                    case 8:
                        for (int i = 0; i < data.Length; i++)
                        {
                            int centered = data[i] - 128;
                            data[i] = (byte)Math.Clamp((int)Math.Round(centered * vol) + 128, 0, 255);
                        }
                        break;
                }
            }
        }
    }
}
