// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

/// <summary>
/// Decoder for Ogg Vorbis streams XOR-obfuscated with the 4-byte little-endian file length.
/// </summary>
public sealed class SizeXorOggAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.classic.sizexorogg";
    public string DisplayName => "Size-XOR Ogg Vorbis";
    public string EngineFamily => "Classic";
    public IReadOnlyList<string> KnownExtensions => [".bgm", ".ogg"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 36 || source.Length is < 36 or > int.MaxValue)
            return FormatProbeResult.NoMatch(FormatId);

        try
        {
            int len = (int)Math.Min(source.Length, Math.Min(limits.MaxProbeBytes, 300));
            byte[] buf = new byte[len];
            source.ReadExactlyAt(0, buf);
            Span<byte> key = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(key, (uint)source.Length);
            for (int i = 0; i < buf.Length; i++)
                buf[i] ^= key[i & 3];

            if (!buf.AsSpan(0, 4).SequenceEqual("OggS"u8) || buf[4] != 0 || buf[5] != 0x02)
                return FormatProbeResult.NoMatch(FormatId);
            if (BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(6, 8)) != 0)
                return FormatProbeResult.NoMatch(FormatId);
            if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(18, 4)) != 0)
                return FormatProbeResult.NoMatch(FormatId);
            int segCount = buf[26];
            int payloadOffset = 27 + segCount;
            if (payloadOffset + 7 > buf.Length)
                return FormatProbeResult.NoMatch(FormatId);
            if (!buf.AsSpan(payloadOffset, 7).SequenceEqual("\x01vorbis"u8))
                return FormatProbeResult.NoMatch(FormatId);

            return new FormatProbeResult(FormatId, 0.96, ["Size-XOR Ogg Vorbis"], IsProtected: true);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length is < 36 or > int.MaxValue)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Size-XOR Ogg length.", virtualName);
            int size = Size(source.Length, context.Limits.MaxMemoryCacheBytes);
            byte[] data = new byte[size];
            await source.ReadExactlyAtAsync(0, data, context.CancellationToken).ConfigureAwait(false);
            Span<byte> key = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(key, (uint)source.Length);
            for (int i = 0; i < data.Length; i++)
                data[i] ^= key[i & 3];
            if (!data.AsSpan(0, 4).SequenceEqual("OggS"u8))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Decrypted stream is not valid Ogg.", virtualName);
            return Result<DecodedAudio>.Ok(new DecodedAudio(data, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }
}

// Standard AIFF / AIFC audio (MAGIC, decodes PCM/float to 16-bit PCM WAV)
public sealed class AiffAudioDecoder : IAudioDecoder, IFormatProbeHints
{
    public string FormatId => "audio.standard.aiff";
    public string DisplayName => "AIFF Audio";
    public string EngineFamily => "Standard";
    public FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FORM"u8) with { MinLength = 12 };
    public IReadOnlyList<string> KnownExtensions => [".aif", ".aiff"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 12 || limits.MaxProbeBytes < 12) return FormatProbeResult.NoMatch(FormatId);
            byte[] head = source.ReadBytesAt(0, 12);
            if (!head.AsSpan(0, 4).SequenceEqual("FORM"u8)) return FormatProbeResult.NoMatch(FormatId);
            var form = head.AsSpan(8, 4);
            if (!form.SequenceEqual("AIFF"u8) && !form.SequenceEqual("AIFC"u8)) return FormatProbeResult.NoMatch(FormatId);
            uint formSize = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4, 4));
            if (formSize < 4) return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.95, ["AIFF audio container"]);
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
            int len = Size(source.Length, context.Limits.MaxMemoryCacheBytes);
            Require(len >= 12, "Truncated AIFF header.");
            byte[] data = Bytes(source, 0, len, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            Require(data.AsSpan(0, 4).SequenceEqual("FORM"u8), "Invalid AIFF FORM header.");
            bool isAifc = data.AsSpan(8, 4).SequenceEqual("AIFC"u8);
            Require(isAifc || data.AsSpan(8, 4).SequenceEqual("AIFF"u8), "Invalid AIFF form type.");

            int channels = 0, sampleSize = 0;
            uint sampleRate = 0, numFrames = 0;
            uint compType = 0x4E4F4E45u; // 'NONE'
            int ssndOffset = -1, ssndLength = 0;
            bool hasComm = false;

            int pos = 12;
            while (pos + 8 <= data.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                uint chunkId = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 4, 4));
                pos += 8;
                Require(pos + (long)chunkSize <= data.Length, "Truncated AIFF chunk.");
                if (chunkId == 0x434F4D4Du) // 'COMM'
                {
                    Require(chunkSize >= 18, "Truncated AIFF COMM chunk.");
                    channels = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                    numFrames = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 2, 4));
                    sampleSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 6, 2));
                    double rate = DecodeIeee80(data.AsSpan(pos + 8, 10));
                    Require(channels is >= 1 and <= 8, "Invalid AIFF channel count.");
                    Require(sampleSize is 8 or 16 or 24 or 32, "Unsupported AIFF bit depth.");
                    Require(rate is >= 1.0 and <= 384000.0, "Invalid AIFF sample rate.");
                    sampleRate = (uint)Math.Round(rate);
                    if (isAifc && chunkSize >= 22)
                        compType = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 18, 4));
                    hasComm = true;
                }
                else if (chunkId == 0x53534E44u) // 'SSND'
                {
                    Require(chunkSize >= 8, "Truncated AIFF SSND chunk.");
                    uint dataOff = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
                    long relStart = 8L + dataOff;
                    Require(relStart <= chunkSize, "Invalid AIFF SSND offset.");
                    ssndOffset = checked(pos + (int)relStart);
                    ssndLength = (int)(chunkSize - relStart);
                }
                pos = checked(pos + (int)chunkSize + (int)(chunkSize & 1));
            }

            Require(hasComm && ssndOffset >= 0, "AIFF missing COMM or SSND chunk.");
            bool littleEndianPcm = compType == 0x736F7774u; // 'sowt'
            bool float32 = compType is 0x666C3332u or 0x464C3332u; // 'fl32'/'FL32'
            if (compType != 0x4E4F4E45u && !littleEndianPcm && !float32)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported AIFC codec 0x{compType:X8}.");
            if (float32) Require(sampleSize == 32, "Invalid AIFF float32 bit depth.");

            int bytesPerSample = sampleSize / 8;
            long totalSamples = Math.Min((long)ssndLength / bytesPerSample, checked((long)numFrames * channels));
            if (numFrames == 0) totalSamples = ssndLength / bytesPerSample;
            Require(totalSamples > 0, "AIFF contains no audio samples.");
            int pcmBytes = Size(checked(totalSamples * 2), context.Limits.MaxMemoryCacheBytes);
            byte[] pcm16 = new byte[pcmBytes];
            int src = ssndOffset;
            for (long i = 0; i < totalSamples; i++, src += bytesPerSample)
            {
                if ((i & 0xFFFF) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                short sample;
                if (float32)
                {
                    float f = BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(src, 4));
                    sample = (short)Math.Clamp(Math.Round(f * 32767.0f), short.MinValue, short.MaxValue);
                }
                else if (bytesPerSample == 1)
                {
                    sample = (short)((sbyte)data[src] << 8);
                }
                else if (bytesPerSample == 2)
                {
                    sample = littleEndianPcm
                        ? BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(src, 2))
                        : BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(src, 2));
                }
                else if (bytesPerSample == 3)
                {
                    sample = littleEndianPcm
                        ? BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(src + 1, 2))
                        : BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(src, 2));
                }
                else
                {
                    int v = littleEndianPcm
                        ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(src, 4))
                        : BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(src, 4));
                    sample = (short)(v >> 16);
                }
                BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan((int)(i * 2), 2), sample);
            }

            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm16, sampleRate, channels, 16, context.Limits.MaxMemoryCacheBytes);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(wav, "wav", (int)sampleRate, channels, 16, ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private static double DecodeIeee80(ReadOnlySpan<byte> b)
    {
        int exp = ((b[0] & 0x7F) << 8) | b[1];
        ulong mant = BinaryPrimitives.ReadUInt64BigEndian(b.Slice(2, 8));
        if (exp == 0 && mant == 0) return 0;
        if (exp == 0x7FFF) return 0;
        exp -= 16383;
        double value = mant * Math.Pow(2.0, exp - 63);
        return (b[0] & 0x80) != 0 ? -value : value;
    }
}

// Creative Voice VOC audio (MAGIC, decodes U8/S16/mu-law to 16-bit PCM WAV)
public sealed class VocAudioDecoder : IAudioDecoder, IFormatProbeHints
{
    private static ReadOnlySpan<byte> VocMagic => "Creative Voice File\x1A"u8;

    public string FormatId => "audio.creative.voc";
    public string DisplayName => "Creative Voice VOC";
    public string EngineFamily => "Creative";
    public FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(VocMagic) with { MinLength = 0x1A };
    public IReadOnlyList<string> KnownExtensions => [".voc"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 0x1A || limits.MaxProbeBytes < 0x1A) return FormatProbeResult.NoMatch(FormatId);
            byte[] header = source.ReadBytesAt(0, 0x1A);
            if (!header.AsSpan(0, 20).SequenceEqual(VocMagic)) return FormatProbeResult.NoMatch(FormatId);
            int headerSize = U16(header, 0x14);
            if (headerSize < 0x1A || headerSize >= source.Length) return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.95, ["Creative Voice File header"]);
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
            Require(source.Length >= 0x1A, "Truncated VOC header.");
            byte[] header = Bytes(source, 0, 0x1A, 0x1A, context.CancellationToken);
            Require(header.AsSpan(0, 20).SequenceEqual(VocMagic), "Invalid VOC signature.");
            int headerSize = U16(header, 0x14);
            Require(headerSize >= 0x1A && headerSize < source.Length, "Invalid VOC data offset.");

            uint sampleRate = 0;
            int channels = 0, bitsPerSample = 0, codec = -1;
            bool formatRead = false;
            using var rawPcm = new MemoryStream();
            long pos = headerSize;
            long maxBytes = context.Limits.MaxMemoryCacheBytes;

            while (pos < source.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int blockType = source.ReadUInt8(pos++);
                if (blockType == 0) break;
                Bounds(pos, 3, source.Length);
                byte[] szBuf = source.ReadBytesAt(pos, 3);
                pos += 3;
                int blockSize = szBuf[0] | (szBuf[1] << 8) | (szBuf[2] << 16);
                Bounds(pos, blockSize, source.Length);

                switch (blockType)
                {
                    case 1:
                        Require(blockSize >= 2, "Truncated VOC type 1 block.");
                        uint freq1 = source.ReadUInt8(pos);
                        codec = source.ReadUInt8(pos + 1);
                        Require(freq1 < 256, "Invalid VOC frequency divisor.");
                        channels = 1;
                        sampleRate = 1000000u / (256u - freq1);
                        bitsPerSample = 8;
                        formatRead = true;
                        AppendBytes(source, pos + 2, blockSize - 2, rawPcm, maxBytes, context.CancellationToken);
                        break;
                    case 2:
                        AppendBytes(source, pos, blockSize, rawPcm, maxBytes, context.CancellationToken);
                        break;
                    case 8:
                        Require(blockSize >= 4, "Truncated VOC type 8 block.");
                        uint freq8 = source.ReadUInt16LE(pos);
                        codec = source.ReadUInt8(pos + 2);
                        channels = source.ReadUInt8(pos + 3) + 1;
                        Require(freq8 < 65536 && channels > 0, "Invalid VOC type 8 format.");
                        sampleRate = 256000000u / ((uint)channels * (65536u - freq8));
                        bitsPerSample = 8;
                        formatRead = true;
                        break;
                    case 9:
                        Require(blockSize >= 12, "Truncated VOC type 9 block.");
                        sampleRate = source.ReadUInt32LE(pos);
                        bitsPerSample = source.ReadUInt8(pos + 4);
                        channels = source.ReadUInt8(pos + 5) + 1;
                        codec = source.ReadUInt16LE(pos + 6);
                        formatRead = true;
                        AppendBytes(source, pos + 12, blockSize - 12, rawPcm, maxBytes, context.CancellationToken);
                        break;
                }
                if (codec is not (-1 or 0 or 4 or 7))
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported VOC codec {codec}.");
                if (codec == 4) bitsPerSample = 16;
                pos += blockSize;
            }

            Require(formatRead && channels > 0 && sampleRate > 0 && rawPcm.Length > 0, "VOC contains no audio data.");
            byte[] raw = rawPcm.ToArray();
            byte[] pcm16;
            if (codec == 4 || bitsPerSample == 16)
            {
                Require((raw.Length & 1) == 0, "Truncated 16-bit VOC PCM.");
                pcm16 = raw;
            }
            else if (codec == 7)
            {
                int outLen = Size(checked((long)raw.Length * 2), maxBytes);
                pcm16 = new byte[outLen];
                for (int i = 0; i < raw.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), DecodeMuLaw(raw[i]));
            }
            else
            {
                int outLen = Size(checked((long)raw.Length * 2), maxBytes);
                pcm16 = new byte[outLen];
                for (int i = 0; i < raw.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), (short)((raw[i] - 128) << 8));
            }

            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm16, sampleRate, channels, 16, maxBytes);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(wav, "wav", (int)sampleRate, channels, 16, ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private static void AppendBytes(IBinarySource s, long offset, int size, MemoryStream dst, long maxBytes, CancellationToken ct)
    {
        if (size <= 0) return;
        Require(dst.Length + size <= maxBytes, "VOC audio exceeds memory limit.");
        dst.Write(Bytes(s, offset, size, maxBytes, ct));
    }

    private static short DecodeMuLaw(byte value)
    {
        byte u = (byte)~value;
        int sign = u & 0x80;
        int exponent = (u >> 4) & 0x07;
        int mantissa = u & 0x0F;
        int sample = ((mantissa << 3) + 0x84) << exponent;
        sample -= 0x84;
        return (short)(sign != 0 ? -sample : sample);
    }
}
