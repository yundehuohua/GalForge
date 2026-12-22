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
#pragma warning disable CS0618 // WasapiOut remains supported for stream/sample playback
    private WasapiOut? _output;
#pragma warning restore CS0618
    private WaveStream? _reader;
    private VorbisReader? _vorbisReader;
    private MemoryStream? _memStream;
    private string? _tempFile;

    public bool IsPlaying => _output?.PlaybackState == PlaybackState.Playing;

    public void PlayBytes(byte[] audioBytes, string extension)
    {
        Stop();
        string safeExt = NormalizeExt(extension);
        bool isOgg = safeExt == ".ogg" || LooksLikeOgg(audioBytes);

        try
        {
            if (isOgg)
            {
                _memStream = new MemoryStream(audioBytes, writable: false);
                _vorbisReader = new VorbisReader(_memStream, closeOnDispose: false);
                if (_vorbisReader.Channels <= 0 || _vorbisReader.SampleRate <= 0)
                {
                    throw new InvalidDataException("Invalid Ogg Vorbis channel count or sample rate.");
                }
                var provider = new VorbisSampleProvider(_vorbisReader);
#pragma warning disable CS0618
                _output = new WasapiOut();
#pragma warning restore CS0618
                _output.Init(provider);
                _output.Play();
                return;
            }

            if (safeExt == ".wav")
            {
                _memStream = new MemoryStream(audioBytes, writable: false);
                _reader = new WaveFileReader(_memStream);
#pragma warning disable CS0618
                _output = new WasapiOut();
#pragma warning restore CS0618
                _output.Init(_reader);
                _output.Play();
                return;
            }

            _tempFile = Path.Combine(Path.GetTempPath(), $"galforge-audio-{Guid.NewGuid():N}{safeExt}");
            File.WriteAllBytes(_tempFile, audioBytes);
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
        try { _output?.Stop(); } catch { }
        _output?.Dispose();
        _output = null;

        _reader?.Dispose();
        _reader = null;

        _vorbisReader?.Dispose();
        _vorbisReader = null;

        _memStream?.Dispose();
        _memStream = null;

        if (!string.IsNullOrEmpty(_tempFile) && File.Exists(_tempFile))
        {
            try { File.Delete(_tempFile); } catch { }
            _tempFile = null;
        }
    }

    public void Dispose() => Stop();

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
