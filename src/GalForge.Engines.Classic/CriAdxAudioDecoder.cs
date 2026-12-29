// Format references: GARbro-Mod (MIT, morkt) ArcFormats/Cri/AudioADX.cs and Softpal/AudioBGM.cs.
using System.Globalization;
using VGAudio.Codecs.CriAdx;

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

            CriAdxKey? key = null;
            if (header.Flags is 8 or 9)
            {
                if (!context.Keys.TryGetValue(FormatId, "adx_key", out string? value))
                    context.Keys.TryGetValue(EngineFamily, "adx_key", out value);
                if (string.IsNullOrWhiteSpace(value))
                    return KeyError(virtualName, header.Flags, DiagnosticCode.KeyRequired);
                key = ParseKey(value, header.Flags);
                if (key is null)
                    return KeyError(virtualName, header.Flags, DiagnosticCode.ProtectedResource);
            }
            else if (header.Flags != 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.UnsupportedVariant,
                    $"Unsupported ADX flags {header.Flags}.", virtualName);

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

            // ADX interleaves complete frames. Treat the stream as one sequence so
            // VGAudio advances the key once per frame, including silent frames.
            if (key is not null)
            {
                CriAdxEncryption.EncryptDecrypt([encoded], key, header.Flags, FrameBytes);
                context.CancellationToken.ThrowIfCancellationRequested();
            }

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
                    // ADX has no authentication tag. Reject impossible scales only.
                    if (key is not null && scale is < 1 or > 0x2000)
                        return KeyError(virtualName, header.Flags, DiagnosticCode.ProtectedResource);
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

    private Result<DecodedAudio> KeyError(string name, byte type, DiagnosticCode code)
    {
        string message = code == DiagnosticCode.KeyRequired
            ? $"ADX type {type} requires an adx_key."
            : $"Invalid adx_key or damaged ADX type {type} stream.";
        string hint = type == 8 ? "Type 8 passphrase" : "Type 9 unsigned key code";
        return Result<DecodedAudio>.Fail(code, message, name, requirement: new ProtectionRequirement(
            FormatId, DisplayName, message, [new ProtectionParameterSpec("adx_key", "ADX key",
                $"{hint} or start,mult,inc (decimal or 0x-prefixed).", IsSecret: true)]));
    }

    private static CriAdxKey? ParseKey(string value, byte type)
    {
        static bool Number(string input, out ulong n)
        {
            var text = input.AsSpan().Trim();
            bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            return ulong.TryParse(hex ? text[2..] : text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out n);
        }

        if (value.Contains(','))
        {
            string[] parts = value.Split(',', 4);
            if (parts.Length != 3 || !Number(parts[0], out ulong seed) ||
                !Number(parts[1], out ulong mult) || !Number(parts[2], out ulong inc) ||
                (seed | mult | inc) is 0 or > 0x7fff)
                return null;
            return new CriAdxKey((int)seed, (int)mult, (int)inc);
        }
        if (type == 9)
            return Number(value, out ulong code) && code != 0 ? new CriAdxKey(code) : null;
        return value.All(ch => ch is >= ' ' and <= '~') ? new CriAdxKey(value) : null;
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
