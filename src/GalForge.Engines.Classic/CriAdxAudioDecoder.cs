// Format references: GARbro-Mod (MIT, morkt) ArcFormats/Cri/AudioADX.cs and Softpal/AudioBGM.cs.
namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for CRIWARE ADX v3/v4 ADPCM audio streams, emitting standard 16-bit PCM WAV.
/// </summary>
public sealed class CriAdxAudioDecoder : IAudioDecoder
{
    private const int WavHeaderSize = 44;
    private const int FrameBytes = 18;
    private const int SamplesPerFrame = 32;

    private static ReadOnlySpan<byte> CopyrightTag => "(c)CRI"u8;

    public string FormatId => "audio.cri.adx";
    public string DisplayName => "CRI ADX Audio";
    public string EngineFamily => "CRIWARE";
    public IReadOnlyList<string> KnownExtensions => [".adx"];

    private readonly record struct AdxHeader(
        int CopyrightOffset,
        int Channels,
        uint SampleRate,
        int SampleCount,
        int HighpassFrequency,
        byte Version,
        byte Flags);

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 20 || source.Length < 20)
            return FormatProbeResult.NoMatch(FormatId);

        try
        {
            if (!TryParseHeader(source, limits.MaxProbeBytes, out AdxHeader header))
                return FormatProbeResult.NoMatch(FormatId);

            return new FormatProbeResult(
                FormatId,
                0.96,
                [$"CRI ADX v{header.Version} ({header.SampleRate}Hz {header.Channels}ch)"],
                IsProtected: header.Flags != 0,
                VariantHint: $"v{header.Version}");
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 20 || !TryParseHeader(source, source.Length, out AdxHeader header))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid CRI ADX header.", virtualName);

            if (header.Flags != 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.UnsupportedVariant, "Encrypted ADX streams are not supported.", virtualName);

            long pcmBytes = checked((long)header.SampleCount * header.Channels * 2);
            int wavSize = Size(checked(WavHeaderSize + pcmBytes), context.Limits.MaxMemoryCacheBytes);
            int dataOffset = checked(4 + header.CopyrightOffset);
            int framesNeeded = checked((header.SampleCount + SamplesPerFrame - 1) / SamplesPerFrame);
            long encodedBytes = checked((long)framesNeeded * header.Channels * FrameBytes);
            Bounds(dataOffset, encodedBytes, source.Length);

            double sqrt2 = Math.Sqrt(2.0);
            double x = sqrt2 - Math.Cos(2.0 * Math.PI * header.HighpassFrequency / header.SampleRate);
            double y = sqrt2 - 1.0;
            double z = (x - Math.Sqrt((x + y) * (x - y))) / y;
            int c0 = (int)Math.Floor(z * 8192.0);
            int c1 = (int)Math.Floor(z * z * -4096.0);

            byte[] encoded = new byte[Size(encodedBytes, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(dataOffset, encoded, context.CancellationToken).ConfigureAwait(false);

            byte[] wav = new byte[wavSize];
            WriteWavHeader(wav, header.SampleRate, header.Channels, checked((int)pcmBytes));

            int[] prev0 = new int[header.Channels];
            int[] prev1 = new int[header.Channels];
            int src = 0;

            for (int f = 0; f < framesNeeded; f++)
            {
                if ((f & 0xFF) == 0)
                    context.CancellationToken.ThrowIfCancellationRequested();
                int baseSample = f * SamplesPerFrame;
                int count = Math.Min(SamplesPerFrame, header.SampleCount - baseSample);

                for (int ch = 0; ch < header.Channels; ch++)
                {
                    int scale = BinaryPrimitives.ReadInt16BigEndian(encoded.AsSpan(src, 2)) + 1;
                    int p0 = prev0[ch];
                    int p1 = prev1[ch];

                    for (int s = 0; s < count; s++)
                    {
                        byte packed = encoded[src + 2 + (s >> 1)];
                        int nibble = (s & 1) == 0 ? (packed >> 4) : (packed & 0x0F);
                        int signedNibble = (nibble & 7) - (nibble & 8);
                        int adjust = (c0 * p0 + c1 * p1) >> 12;
                        int sample = Math.Clamp(signedNibble * scale + adjust, short.MinValue, short.MaxValue);
                        int dst = WavHeaderSize + ((baseSample + s) * header.Channels + ch) * 2;
                        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)sample);
                        p1 = p0;
                        p0 = sample;
                    }

                    prev0[ch] = p0;
                    prev1[ch] = p1;
                    src += FrameBytes;
                }
            }

            return Result<DecodedAudio>.Ok(new DecodedAudio(
                wav,
                "wav",
                SampleRate: checked((int)header.SampleRate),
                Channels: header.Channels,
                BitsPerSample: 16,
                SuggestedExtension: ".wav"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }

    private static bool TryParseHeader(IBinarySource source, long maxReadEnd, out AdxHeader header)
    {
        header = default;
        if (source.ReadUInt8(0) != 0x80 || source.ReadUInt8(1) != 0x00)
            return false;

        int copyrightOffset = source.ReadUInt16BE(2);
        long dataOffset = 4L + copyrightOffset;
        if (copyrightOffset < 0x10 || dataOffset > source.Length || dataOffset > maxReadEnd)
            return false;

        Span<byte> tag = stackalloc byte[6];
        source.ReadExactlyAt(dataOffset - 6, tag);
        if (!tag.SequenceEqual(CopyrightTag))
            return false;

        byte encoding = source.ReadUInt8(4);
        byte frameSize = source.ReadUInt8(5);
        byte bps = source.ReadUInt8(6);
        int channels = source.ReadUInt8(7);
        uint sampleRate = source.ReadUInt32BE(8);
        int sampleCount = source.ReadInt32BE(12);
        int highpassFreq = source.ReadUInt16BE(16);
        byte version = source.ReadUInt8(18);
        byte flags = source.ReadUInt8(19);

        if (encoding != 3 || frameSize != FrameBytes || bps != 4)
            return false;
        if (channels is <= 0 or > 16)
            return false;
        if (sampleRate is < 4000 or > 192000 || sampleCount <= 0)
            return false;
        if (version is not (3 or 4))
            return false;

        header = new AdxHeader(copyrightOffset, channels, sampleRate, sampleCount, highpassFreq, version, flags);
        return true;
    }

    private static void WriteWavHeader(Span<byte> wav, uint sampleRate, int channels, int pcmBytes)
    {
        "RIFF"u8.CopyTo(wav[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(wav[4..8], checked((uint)(36 + pcmBytes)));
        "WAVE"u8.CopyTo(wav[8..12]);
        "fmt "u8.CopyTo(wav[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(wav[16..20], 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(wav[20..22], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wav[22..24], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(wav[24..28], sampleRate);
        ushort blockAlign = (ushort)(channels * 2);
        BinaryPrimitives.WriteUInt32LittleEndian(wav[28..32], checked(sampleRate * blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(wav[32..34], blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(wav[34..36], 16);
        "data"u8.CopyTo(wav[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(wav[40..44], (uint)pcmBytes);
    }
}

/// <summary>
/// Clean-room decoder for Softpal <c>BGM </c>-wrapped Ogg Vorbis streams (strips the 12-byte loop header).
/// </summary>
public sealed class SoftpalBgmAudioDecoder : IAudioDecoder
{
    private const int HeaderSize = 12;
    private static ReadOnlySpan<byte> BgmMagic => "BGM "u8;
    private static ReadOnlySpan<byte> OggMagic => "OggS"u8;

    public string FormatId => "audio.softpal.bgm";
    public string DisplayName => "Softpal BGM Audio";
    public string EngineFamily => "Softpal";
    public IReadOnlyList<string> KnownExtensions => [".bgm", ".ogg"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 16 || source.Length <= 16)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (Magic(source, BgmMagic, 0) && Magic(source, OggMagic, HeaderSize))
                return new FormatProbeResult(FormatId, 0.96, ["Softpal BGM (Ogg Vorbis wrapper)"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { }
        return FormatProbeResult.NoMatch(FormatId);
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length <= 16 || !Magic(source, BgmMagic, 0) || !Magic(source, OggMagic, HeaderSize))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Softpal BGM header.", virtualName);

            int oggLen = Size(source.Length - HeaderSize, context.Limits.MaxMemoryCacheBytes);
            byte[] ogg = new byte[oggLen];
            await source.ReadExactlyAtAsync(HeaderSize, ogg, context.CancellationToken).ConfigureAwait(false);
            return Result<DecodedAudio>.Ok(new DecodedAudio(ogg, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }
}
