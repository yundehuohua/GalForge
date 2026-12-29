using System.Buffers.Binary;
using GalForge.App.Audio;
using NAudio.Wave;

namespace GalForge.App.Tests;

public sealed class WavPcmDecoderTests
{
    private static readonly short[] StandardCoef1 = [256, 512, 0, 192, 240, 460, 392];
    private static readonly short[] StandardCoef2 = [0, -256, 0, 64, 0, -208, -232];

    private sealed class RecordingPlayer : IWavePlayer
    {
        public IWaveProvider? Source { get; private set; }
        public WaveFormat OutputWaveFormat => Source?.WaveFormat ?? new WaveFormat();
        public PlaybackState PlaybackState { get; private set; }
        public float Volume { get; set; }
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;

        public void Init(IWaveProvider waveProvider) => Source = waveProvider;
        public void Play() => PlaybackState = PlaybackState.Playing;
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop()
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        }
        public void Dispose() { }
    }

    private static byte[] BuildRiffWave(byte[] fmt, byte[] data, uint? factFrames = null)
    {
        using var ms = new MemoryStream();
        ms.Write("RIFF"u8);
        ms.Write(BitConverter.GetBytes(0u));
        ms.Write("WAVE"u8);

        WriteChunk(ms, "fmt "u8, fmt);
        if (factFrames is uint frames)
            WriteChunk(ms, "fact"u8, BitConverter.GetBytes(frames));
        WriteChunk(ms, "data"u8, data);

        byte[] result = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)(result.Length - 8));
        return result;
    }

    private static void WriteChunk(Stream ms, ReadOnlySpan<byte> id, ReadOnlySpan<byte> payload)
    {
        ms.Write(id);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)payload.Length);
        ms.Write(lenBuf);
        ms.Write(payload);
        if ((payload.Length & 1) != 0)
            ms.WriteByte(0);
    }

    private static byte[] BuildMsAdpcmFmt(int channels, int sampleRate, int blockAlign, int samplesPerBlock, int? numCoefOverride = null)
    {
        int numCoef = numCoefOverride ?? StandardCoef1.Length;
        byte[] fmt = new byte[22 + numCoef * 4];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), 0x0002);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), (uint)(sampleRate * blockAlign / samplesPerBlock));
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), (ushort)(4 + numCoef * 4));
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(18, 2), (ushort)samplesPerBlock);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(20, 2), (ushort)numCoef);
        for (int i = 0; i < numCoef; i++)
        {
            short c1 = i < StandardCoef1.Length ? StandardCoef1[i] : (short)0;
            short c2 = i < StandardCoef2.Length ? StandardCoef2[i] : (short)0;
            BinaryPrimitives.WriteInt16LittleEndian(fmt.AsSpan(22 + i * 4, 2), c1);
            BinaryPrimitives.WriteInt16LittleEndian(fmt.AsSpan(24 + i * 4, 2), c2);
        }
        return fmt;
    }

    private static byte[] BuildMsAdpcmBlock(int channels, byte[] predictors, short[] deltas, short[] s1, short[] s2, byte[] nibbles)
    {
        var block = new List<byte>();
        for (int c = 0; c < channels; c++) block.Add(predictors[c]);
        for (int c = 0; c < channels; c++) block.AddRange(BitConverter.GetBytes(deltas[c]));
        for (int c = 0; c < channels; c++) block.AddRange(BitConverter.GetBytes(s1[c]));
        for (int c = 0; c < channels; c++) block.AddRange(BitConverter.GetBytes(s2[c]));
        block.AddRange(nibbles);
        return block.ToArray();
    }

    private static byte[] BuildImaAdpcmFmt(int channels, int sampleRate, int blockAlign, int samplesPerBlock)
    {
        byte[] fmt = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), 0x0011);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), (uint)(sampleRate * blockAlign / samplesPerBlock));
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(18, 2), (ushort)samplesPerBlock);
        return fmt;
    }

    [Fact]
    public void DecodesMsAdpcmMonoAndStereoToPcm16WithExactDurationAndSeek()
    {
        // Mono: predictor 0 (coef1=256, coef2=0), delta=100, s1=1000, s2=500, nibbles=0x1F (+1, -1)
        // Next sample 0: ((1000 * 256) >> 8) + 1 * 100 = 1100; delta = max(16, (230 * 100) >> 8) = 89
        // Next sample 1: ((1100 * 256) >> 8) + (-1) * 89 = 1011
        byte[] monoBlock = BuildMsAdpcmBlock(1, [0], [100], [1000], [500], [0x1F]);
        byte[] monoWav = BuildRiffWave(BuildMsAdpcmFmt(1, 8000, monoBlock.Length, 4), monoBlock, factFrames: 4);

        Assert.True(WavPcmDecoder.TryDecodeToPcm16(monoWav, out byte[] monoPcm, out WaveFormat monoFmt));
        Assert.Equal(WaveFormatEncoding.Pcm, monoFmt.Encoding);
        Assert.Equal(8000, monoFmt.SampleRate);
        Assert.Equal(1, monoFmt.Channels);
        Assert.Equal(16, monoFmt.BitsPerSample);
        Assert.Equal(new short[] { 500, 1000, 1100, 1011 }, Enumerable.Range(0, 4).Select(i => BinaryPrimitives.ReadInt16LittleEndian(monoPcm.AsSpan(i * 2, 2))).ToArray());

        // Also verify audio preview playback, pause/resume, seek, and WAV export on multi-block stereo MS-ADPCM.
        byte[] stereoBlock0 = BuildMsAdpcmBlock(2, [0, 0], [100, 100], [200, -200], [100, -100], [0x00, 0x00]);
        // Use 2 blocks -> 8 frames; trim via fact to 6 frames.
        byte[] stereoWav = BuildRiffWave(
            BuildMsAdpcmFmt(2, 4, stereoBlock0.Length, 4),
            [.. stereoBlock0, .. stereoBlock0],
            factFrames: 6);
        Assert.True(WavPcmDecoder.TryDecodeToPcm16(stereoWav, out byte[] stereoPcm, out WaveFormat stereoFmt));
        Assert.Equal(6 * 2 * 2, stereoPcm.Length);
        Assert.Equal(2, stereoFmt.Channels);
        Assert.Equal(new short[] { 100, -100, 200, -200, 200, -200, 200, -200, 100, -100, 200, -200 },
            Enumerable.Range(0, 12).Select(i => BinaryPrimitives.ReadInt16LittleEndian(stereoPcm.AsSpan(i * 2, 2))).ToArray());

        var players = new List<RecordingPlayer>();
        using var preview = new AudioPreviewService(() =>
        {
            var p = new RecordingPlayer();
            players.Add(p);
            return p;
        });
        preview.PlayBytes(stereoWav, ".wav");
        Assert.True(preview.IsPlaying);
        Assert.Equal(WaveFormatEncoding.Pcm, players[^1].Source!.WaveFormat.Encoding);
        Assert.Equal(16, players[^1].Source!.WaveFormat.BitsPerSample);
        Assert.Equal(1.5, preview.Duration.TotalSeconds, 3);

        preview.Pause();
        preview.Seek(TimeSpan.FromSeconds(0.5));
        Assert.True(preview.IsPaused);
        Assert.Equal(0.5, preview.Position.TotalSeconds, 3);
        preview.Resume();
        Assert.True(preview.IsPlaying);

        byte[] exported = AudioPreviewService.ConvertToWavBytes(monoWav, ".wav");
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(exported.AsSpan(20, 2)));
        Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(exported.AsSpan(34, 2)));
        Assert.Equal(44 + monoPcm.Length, exported.Length);
    }

    [Fact]
    public void DecodesImaAdpcmMonoAndStereoToPcm16()
    {
        // Mono: header pred=0, stepIndex=0 (step=7), byte=0x80 -> low nibble 0 (+0), high nibble 8 (-0)
        // Use byte=0x81 -> low nibble 1 (+step>>2 = +1 => pred=1, idx=0), high nibble 8 (-step>>3 = -0 => pred=1, idx=0)
        byte[] monoData = [0x00, 0x00, 0x00, 0x00, 0x81];
        byte[] monoWav = BuildRiffWave(BuildImaAdpcmFmt(1, 8000, monoData.Length, 3), monoData);
        Assert.True(WavPcmDecoder.TryDecodeToPcm16(monoWav, out byte[] monoPcm, out WaveFormat monoFmt));
        Assert.Equal(8000, monoFmt.SampleRate);
        Assert.Equal(1, monoFmt.Channels);
        Assert.Equal(new short[] { 0, 1, 1 },
            Enumerable.Range(0, 3).Select(i => BinaryPrimitives.ReadInt16LittleEndian(monoPcm.AsSpan(i * 2, 2))).ToArray());

        // Stereo: 4-byte left header (pred=100, idx=0), 4-byte right header (pred=-100, idx=0),
        // then 4 bytes left (8 nibbles = 0) + 4 bytes right (8 nibbles = 0).
        byte[] stereoData =
        [
            0x64, 0x00, 0x00, 0x00,
            0x9C, 0xFF, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00
        ];
        byte[] stereoWav = BuildRiffWave(BuildImaAdpcmFmt(2, 8000, stereoData.Length, 9), stereoData);
        Assert.True(WavPcmDecoder.TryDecodeToPcm16(stereoWav, out byte[] stereoPcm, out WaveFormat stereoFmt));
        Assert.Equal(2, stereoFmt.Channels);
        Assert.Equal(9 * 2 * 2, stereoPcm.Length);
        Assert.Equal(100, BinaryPrimitives.ReadInt16LittleEndian(stereoPcm.AsSpan(0, 2)));
        Assert.Equal(-100, BinaryPrimitives.ReadInt16LittleEndian(stereoPcm.AsSpan(2, 2)));
        Assert.Equal(100, BinaryPrimitives.ReadInt16LittleEndian(stereoPcm.AsSpan(4, 2)));
        Assert.Equal(-100, BinaryPrimitives.ReadInt16LittleEndian(stereoPcm.AsSpan(6, 2)));

        var player = new RecordingPlayer();
        using var preview = new AudioPreviewService(() => player);
        preview.PlayBytes(stereoWav, ".wav");
        Assert.Equal(WaveFormatEncoding.Pcm, player.Source!.WaveFormat.Encoding);
        preview.Seek(TimeSpan.FromSeconds(0.0005));
        Assert.True(preview.IsPlaying);
    }

    [Fact]
    public void DecodesALawAndMuLawToPcm16()
    {
        byte[] alawFmt =
        [
            0x06, 0x00, 0x01, 0x00,
            0x40, 0x1F, 0x00, 0x00,
            0x40, 0x1F, 0x00, 0x00,
            0x01, 0x00, 0x08, 0x00
        ];
        byte[] alawWav = BuildRiffWave(alawFmt, [0xD5, 0x55, 0x2A]);
        Assert.True(WavPcmDecoder.TryDecodeToPcm16(alawWav, out byte[] alawPcm, out WaveFormat alawFmtOut));
        Assert.Equal(WaveFormatEncoding.Pcm, alawFmtOut.Encoding);
        Assert.Equal(6, alawPcm.Length);
        Assert.Equal(8, BinaryPrimitives.ReadInt16LittleEndian(alawPcm.AsSpan(0, 2)));
        Assert.Equal(-8, BinaryPrimitives.ReadInt16LittleEndian(alawPcm.AsSpan(2, 2)));

        byte[] mulawFmt = (byte[])alawFmt.Clone();
        mulawFmt[0] = 0x07;
        byte[] mulawWav = BuildRiffWave(mulawFmt, [0xFF, 0x7F, 0x00]);
        Assert.True(WavPcmDecoder.TryDecodeToPcm16(mulawWav, out byte[] mulawPcm, out WaveFormat mulawFmtOut));
        Assert.Equal(WaveFormatEncoding.Pcm, mulawFmtOut.Encoding);
        Assert.Equal(6, mulawPcm.Length);
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(mulawPcm.AsSpan(0, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(mulawPcm.AsSpan(2, 2)));

        byte[] exported = AudioPreviewService.ConvertToWavBytes(mulawWav, ".wav");
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(exported.AsSpan(20, 2)));
        Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(exported.AsSpan(34, 2)));
        Assert.Equal(50, exported.Length);
    }

    [Fact]
    public void RejectsInvalidMsAdpcmPredictorTruncatedBlockAndOversizedOutput()
    {
        // Predictor index 7 >= numCoef (7)
        byte[] badPredBlock = BuildMsAdpcmBlock(1, [7], [100], [0], [0], [0x00]);
        byte[] badPredWav = BuildRiffWave(BuildMsAdpcmFmt(1, 8000, badPredBlock.Length, 4), badPredBlock);
        Assert.False(WavPcmDecoder.TryDecodeToPcm16(badPredWav, out _, out _));

        // Truncated block (< 7 bytes for mono)
        byte[] truncWav = BuildRiffWave(BuildMsAdpcmFmt(1, 8000, 16, 4), [1, 2, 3]);
        Assert.False(WavPcmDecoder.TryDecodeToPcm16(truncWav, out _, out _));

        // Exceeds maxOutputBytes
        byte[] validBlock = BuildMsAdpcmBlock(1, [0], [100], [10], [5], [0x00]);
        byte[] validWav = BuildRiffWave(BuildMsAdpcmFmt(1, 8000, validBlock.Length, 4), validBlock);
        Assert.False(WavPcmDecoder.TryDecodeToPcm16(validWav, out _, out _, maxOutputBytes: 4));
    }
}
