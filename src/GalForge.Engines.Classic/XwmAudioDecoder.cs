using System.Runtime.InteropServices;
using GalForge.Engines.Classic;

namespace GalForge.Engines.Classic;

/// <summary>Parsed xWMA (RIFF/XWMA) container as produced by Eushully ALF and other games.</summary>
internal sealed record XwmaFile(
    ushort Channels,
    uint SampleRate,
    ushort FormatTag,
    uint AvgBytesPerSec,
    ushort BlockAlign,
    uint[] Dpds,
    byte[] Data);

internal static class XwmaRiff
{
    public static XwmaFile Parse(byte[] data)
    {
        if (data.Length < 12 ||
            !data.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !data.AsSpan(8, 4).SequenceEqual("XWMA"u8))
            throw new InvalidDataException("Not an xWMA (RIFF/XWMA) container.");

        ushort formatTag = 0, channels = 0, blockAlign = 0;
        uint sampleRate = 0, avgBytesPerSec = 0;
        uint[] dpds = [];
        byte[]? audioData = null;

        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            ReadOnlySpan<byte> id = data.AsSpan(pos, 4);
            long declared = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4));
            long size = Math.Min(declared, data.Length - pos - 8);
            if (size < 0) break;
            ReadOnlySpan<byte> body = data.AsSpan(pos + 8, (int)size);
            if (id.SequenceEqual("fmt "u8) && size >= 16)
            {
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(body);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                avgBytesPerSec = BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(body[12..]);
                if (formatTag == WmFormatNative.WaveFormatExtensible && size >= 40)
                {
                    uint subFormat = BinaryPrimitives.ReadUInt32LittleEndian(body[24..]);
                    if (subFormat is WmFormatNative.WaveFormatWmaudio2 or WmFormatNative.WaveFormatWmaudio3)
                        formatTag = (ushort)subFormat;
                }
            }
            else if (id.SequenceEqual("dpds"u8))
            {
                int count = (int)(size / 4);
                dpds = new uint[count];
                for (int i = 0; i < count; i++)
                    dpds[i] = BinaryPrimitives.ReadUInt32LittleEndian(body[(i * 4)..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                audioData = body.ToArray();
            }

            pos += 8 + (int)size + (int)(size & 1);
        }

        if (formatTag is not (WmFormatNative.WaveFormatWmaudio2 or WmFormatNative.WaveFormatWmaudio3))
            throw new InvalidDataException("xWMA format is not WMA2/WMA Pro.");
        if (channels is 0 or > 8 || sampleRate is < 4000 or > 384000 || blockAlign == 0 || avgBytesPerSec == 0)
            throw new InvalidDataException("xWMA format chunk has invalid channel/sample-rate parameters.");
        if (audioData is null || audioData.Length == 0)
            throw new InvalidDataException("xWMA container has no audio data.");

        return new XwmaFile(channels, sampleRate, formatTag, avgBytesPerSec, blockAlign, dpds, audioData);
    }
}

/// <summary>
/// Decoder for Microsoft xWMA (RIFF/XWMA) audio used by Eushully ALF archives (e.g. .XWM files).
/// The raw WMA2 packets are wrapped into an ASF/WMA container through the Windows Media
/// Format SDK (wmvcore) and decoded to 16-bit PCM WAV.
/// </summary>
public sealed class XwmAudioDecoder : IAudioDecoder
{
    private const int ProbeBytes = 64;

    public string FormatId => "audio.xwma";
    public string DisplayName => "Microsoft xWMA Audio";
    public string EngineFamily => "xWMA";
    public IReadOnlyList<string> KnownExtensions => [".xwm"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 16 || limits.MaxProbeBytes < 12) return FormatProbeResult.NoMatch(FormatId);
            int probeLen = (int)Math.Min(ProbeBytes, Math.Min(source.Length, limits.MaxProbeBytes));
            byte[] head = source.ReadBytesAt(0, probeLen);
            if (head.Length < 12 || !head.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
                !head.AsSpan(8, 4).SequenceEqual("XWMA"u8))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.97, ["Microsoft xWMA RIFF container"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (source.Length < 16) throw new InvalidDataException("xWMA file is truncated.");
            byte[] bytes = Bytes(source, 0, source.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            XwmaFile xwma = XwmaRiff.Parse(bytes);
            if (xwma.FormatTag != WmFormatNative.WaveFormatWmaudio2)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                    "xWMA with WMA Professional audio is not supported (WMA2 only).");
            if (!OperatingSystem.IsWindows())
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                    "xWMA decoding requires the Windows Media Format SDK (Windows only).");

            byte[] wav = XwmaWmConverter.ConvertToWav(xwma, context.CancellationToken);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(wav, "wav", (int)xwma.SampleRate, xwma.Channels, 16, ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException or COMException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }
}

/// <summary>
/// Rebuilds an ASF/WMA stream from xWMA packets with the Windows Media Format SDK and
/// decodes it to 16-bit PCM WAV. Algorithm follows the public xWMA→ASF→WMA→WAV pipeline
/// (WMAEncodeRS xwma_decode.rs): pick the installed WMA2 encoder profile for the stream's
/// rate/channels/bitrate, patch the WAVEFORMATEX to the xWMA packet layout, write the
/// pre-compressed packets with IWMWriterAdvanced, then read uncompressed samples back.
/// </summary>
internal static class XwmaWmConverter
{
    public static byte[] ConvertToWav(XwmaFile xwma, CancellationToken ct)
    {
        string asfPath = Path.Combine(Path.GetTempPath(), $"galforge-xwma-{Guid.NewGuid():N}.wma");
        try
        {
            BuildAsf(xwma, asfPath, ct);
            return DecodeAsf(asfPath, ct);
        }
        finally
        {
            try { if (File.Exists(asfPath)) File.Delete(asfPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void BuildAsf(XwmaFile x, string path, CancellationToken ct)
    {
        IWmProfileManager? manager = null;
        IWmProfile? profile = null;
        IWmStreamConfig? streamConfig = null;
        IWmWriter? writer = null;
        try
        {
            WmFormatNative.Check(WmFormatNative.WMCreateProfileManager(out manager));
            var codecInfo = (IWmCodecInfo3)manager;
            Guid audio = WmFormatNative.WmMediaTypeAudio;

            int codecCount = 0;
            codecInfo.GetCodecInfoCount(ref audio, out codecCount);
            int targetBitrateKbps = (int)((x.AvgBytesPerSec * 8u + 100u) / 1000u);
            int bestScore = int.MinValue, bestCodec = -1, bestFormat = -1;
            byte[] vbrDisabled = new byte[4];
            byte[] onePass = BitConverter.GetBytes(1);

            for (int codecIndex = 0; codecIndex < codecCount; codecIndex++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    codecInfo.SetCodecEnumerationSetting(ref audio, codecIndex, "_VBRENABLED",
                        WmFormatNative.WmtTypeBool, vbrDisabled, 4);
                }
                catch (COMException)
                {
                    // Not every codec exposes _VBRENABLED; keep enumerating its formats.
                }
                try
                {
                    codecInfo.SetCodecEnumerationSetting(ref audio, codecIndex, "_NUMPASSES",
                        WmFormatNative.WmtTypeDword, onePass, 4);
                }
                catch (COMException)
                {
                    // WMA2 rejects _NUMPASSES; the setting is optional for enumeration.
                }

                int formatCount;
                try { codecInfo.GetCodecFormatCount(ref audio, codecIndex, out formatCount); }
                catch (COMException) { continue; }

                for (int formatIndex = 0; formatIndex < formatCount; formatIndex++)
                {
                    IWmStreamConfig? candidate = null;
                    try
                    {
                        codecInfo.GetCodecFormat(ref audio, codecIndex, formatIndex, out candidate);
                        WaveFormatEx wf = ReadWaveFormat((IWmMediaProps)candidate);
                        if (wf.wFormatTag != WmFormatNative.WaveFormatWmaudio2) continue;

                        int formatKbps = (wf.nAvgBytesPerSec & 0x7FFFFF00u) == 0x7FFFFF00u
                            ? (int)(wf.nAvgBytesPerSec & 0xFF)
                            : (int)((wf.nAvgBytesPerSec * 8u + 100u) / 1000u);
                        int score = -Math.Abs(formatKbps - targetBitrateKbps) * 50;
                        if (formatKbps == targetBitrateKbps) score += 100000;
                        score += wf.nSamplesPerSec == x.SampleRate
                            ? 1000
                            : -Math.Abs((int)wf.nSamplesPerSec - (int)x.SampleRate) / 50;
                        score += wf.nChannels == x.Channels ? 100 : -10;
                        score += wf.wBitsPerSample == 16 ? 10 : 0;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestCodec = codecIndex;
                            bestFormat = formatIndex;
                        }
                    }
                    catch (COMException) { }
                    catch (InvalidDataException) { }
                    finally
                    {
                        if (candidate is not null) ReleaseCom(candidate);
                    }
                }
            }

            if (bestCodec < 0)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                    "No WMA2 encoder profile (WMA Standard codec) is available on this system.");

            codecInfo.GetCodecFormat(ref audio, bestCodec, bestFormat, out streamConfig);
            var mediaProps = (IWmMediaProps)streamConfig;
            {
                WmMediaType mediaType = GetMediaType(mediaProps, out IntPtr mediaBuffer);
                try
                {
                    if (mediaType.pbFormat == IntPtr.Zero || mediaType.cbFormat < (uint)Marshal.SizeOf<WaveFormatEx>())
                        throw new InvalidDataException("Windows Media profile has no WAVEFORMATEX.");
                    WaveFormatEx wf = Marshal.PtrToStructure<WaveFormatEx>(mediaType.pbFormat);
                    wf.nSamplesPerSec = x.SampleRate;
                    wf.nAvgBytesPerSec = x.AvgBytesPerSec;
                    wf.nBlockAlign = x.BlockAlign;
                    Marshal.StructureToPtr(wf, mediaType.pbFormat, false);
                    mediaProps.SetMediaType(ref mediaType);
                }
                finally
                {
                    Marshal.FreeHGlobal(mediaBuffer);
                }
            }
            streamConfig.SetStreamNumber(1);

            manager.CreateEmptyProfile(WmFormatNative.WmtVer90, out profile);
            profile.AddStream(streamConfig);

            WmFormatNative.Check(WmFormatNative.WMCreateWriter(IntPtr.Zero, out writer));
            writer.SetProfile(profile);
            writer.SetOutputFilename(path);
            writer.BeginWriting();
            var advanced = (IWmWriterAdvanced)writer;

            int blockAlign = x.BlockAlign;
            ulong denom = (ulong)x.Channels * 2UL * x.SampleRate;
            ulong prevBytes = 0;
            int index = 0;
            for (int offset = 0; offset < x.Data.Length; offset += blockAlign, index++)
            {
                ct.ThrowIfCancellationRequested();
                int length = Math.Min(blockAlign, x.Data.Length - offset);
                uint cumulative = index < x.Dpds.Length
                    ? x.Dpds[index]
                    : (uint)Math.Min(uint.MaxValue, prevBytes + (ulong)length);
                ulong start = (ulong)((UInt128)prevBytes * 10_000_000UL / denom);
                ulong end = (ulong)((UInt128)cumulative * 10_000_000UL / denom);
                ulong duration = end > start ? end - start : 0;

                writer.AllocateSample((uint)length, out INssBuffer sample);
                try
                {
                    sample.GetBuffer(out IntPtr buffer);
                    Marshal.Copy(x.Data, offset, buffer, length);
                    sample.SetLength((uint)length);
                    advanced.WriteStreamSample(1, start, 0, duration, WmFormatNative.WmSfCleanpoint, sample);
                }
                finally
                {
                    ReleaseCom(sample);
                }
                prevBytes = cumulative;
            }
            writer.EndWriting();
        }
        finally
        {
            ReleaseCom(writer);
            ReleaseCom(streamConfig);
            ReleaseCom(profile);
            ReleaseCom(manager);
        }
    }

    private static byte[] DecodeAsf(string path, CancellationToken ct)
    {
        IWmSyncReader? reader = null;
        try
        {
            WmFormatNative.Check(WmFormatNative.WMCreateSyncReader(IntPtr.Zero, 0, out reader));
            reader.Open(path);
            reader.SetReadStreamSamples(1, false);

            WaveFormatEx pcmFormat = default;
            bool foundPcm = false;
            reader.GetOutputCount(out uint outputCount);
            for (uint output = 0; output < outputCount && !foundPcm; output++)
            {
                uint formatCount = 0;
                try { reader.GetOutputFormatCount(output, out formatCount); }
                catch (COMException) { continue; }
                for (uint format = 0; format < formatCount; format++)
                {
                    IWmMediaProps? props = null;
                    try
                    {
                        reader.GetOutputFormat(output, format, out props);
                        WaveFormatEx wf = ReadWaveFormat(props);
                        if (wf.wFormatTag == 1 && wf.nChannels is >= 1 and <= 8 &&
                            wf.nSamplesPerSec is >= 4000 and <= 384000 &&
                            wf.wBitsPerSample is 8 or 16 or 24 or 32)
                        {
                            pcmFormat = wf;
                            foundPcm = true;
                            break;
                        }
                    }
                    catch (COMException) { }
                    catch (InvalidDataException) { }
                    finally
                    {
                        if (props is not null) ReleaseCom(props);
                    }
                }
            }
            if (!foundPcm)
                throw new InvalidDataException("The reconstructed WMA stream did not expose a PCM output format.");

            using var pcmStream = new MemoryStream();
            byte[] scratch = new byte[64 * 1024];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int hr = reader.GetNextSample(0, out INssBuffer? sample, out _, out _, out _, out _, out _);
                if (hr == WmFormatNative.NS_E_NO_MORE_SAMPLES) break;
                WmFormatNative.Check(hr);
                if (sample is null) continue;
                try
                {
                    sample.GetBufferAndLength(out IntPtr buffer, out uint length);
                    int remaining = (int)length;
                    int readOffset = 0;
                    while (remaining > 0)
                    {
                        int part = Math.Min(remaining, scratch.Length);
                        Marshal.Copy(IntPtr.Add(buffer, readOffset), scratch, 0, part);
                        pcmStream.Write(scratch, 0, part);
                        readOffset += part;
                        remaining -= part;
                    }
                }
                finally
                {
                    ReleaseCom(sample);
                }
            }
            return BuildWav(pcmStream.ToArray(), pcmFormat.nChannels, (int)pcmFormat.nSamplesPerSec, pcmFormat.wBitsPerSample);
        }
        finally
        {
            if (reader is not null)
            {
                try { reader.Close(); } catch (COMException) { }
            }
            ReleaseCom(reader);
        }
    }

    private static WaveFormatEx ReadWaveFormat(IWmMediaProps props)
    {
        WmMediaType mediaType = GetMediaType(props, out IntPtr buffer);
        try
        {
            if (mediaType.pbFormat == IntPtr.Zero || mediaType.cbFormat < 16)
                throw new InvalidDataException("Windows Media stream profile has no WAVEFORMATEX.");
            return Marshal.PtrToStructure<WaveFormatEx>(mediaType.pbFormat);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static WmMediaType GetMediaType(IWmMediaProps props, out IntPtr buffer)
    {
        int size = 0;
        props.GetMediaType(IntPtr.Zero, ref size);
        if (size <= 0) throw new InvalidDataException("Windows Media profile media type size is invalid.");
        buffer = Marshal.AllocHGlobal(size);
        int actual = size;
        props.GetMediaType(buffer, ref actual);
        return Marshal.PtrToStructure<WmMediaType>(buffer);
    }

    private static void ReleaseCom(object? value)
    {
        if (value is null) return;
        try
        {
            if (OperatingSystem.IsWindows() && Marshal.IsComObject(value))
                Marshal.FinalReleaseComObject(value);
        }
        catch (ArgumentException) { }
    }

    private static byte[] BuildWav(byte[] pcm, int channels, int sampleRate, int bits)
    {
        int blockAlign = channels * ((bits + 7) / 8);
        int dataLength = pcm.Length - pcm.Length % blockAlign;
        using var ms = new MemoryStream(44 + dataLength);
        using var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        w.Write("RIFF"u8);
        w.Write(36 + dataLength);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * blockAlign);
        w.Write((short)blockAlign);
        w.Write((short)bits);
        w.Write("data"u8);
        w.Write(dataLength);
        w.Write(pcm, 0, dataLength);
        w.Flush();
        return ms.ToArray();
    }
}
