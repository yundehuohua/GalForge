namespace GalForge.Engines.Classic;

/// <summary>
/// Entis GLS "Music Interleaved and Orthogonal" audio. The container is a set of
/// SoundStm chunks decoded by the ERISA lossless or LOT transform.
/// </summary>
public sealed class MioAudioDecoder : IAudioDecoder
{
    private const int HeaderSize = 0x50;
    private const int MinimumProbeBytes = 0x50;

    public string FormatId => "audio.entis.mio";
    public string DisplayName => "Entis MIO Audio";
    public string EngineFamily => "Entis GLS";
    public IReadOnlyList<string> KnownExtensions => [".mio"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < MinimumProbeBytes ||
                limits.MaxProbeBytes < MinimumProbeBytes)
                return FormatProbeResult.NoMatch(FormatId);
            byte[] prefix = source.ReadBytesAt(0, MinimumProbeBytes);
            if (!prefix.AsSpan(0, 6).SequenceEqual("Entis\x1a"u8) ||
                BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(8, 4)) != 0x03000100 ||
                !prefix.AsSpan(0x10, 17).SequenceEqual("Music Interleaved"u8))
                return FormatProbeResult.NoMatch(FormatId);
            long headerLength = BinaryPrimitives.ReadInt64LittleEndian(prefix.AsSpan(0x48, 8));
            if (headerLength <= 0 || headerLength > limits.MaxProbeBytes - MinimumProbeBytes ||
                MinimumProbeBytes + headerLength > source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            byte[] header = source.ReadBytesAt(0, checked((int)(MinimumProbeBytes + headerLength)));
            if (ParseHeader(header) is not { } info)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(
                FormatId,
                0.99,
                [$"Entis MIO audio ({info.ChannelCount}ch, {info.SampleRate} Hz, {info.BitsPerSample}-bit, transform 0x{info.Transform:X8})"],
                VariantHint: $"transform:0x{info.Transform:X8};arch:{info.Architecture}");
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (source.Length < MinimumProbeBytes)
                throw new InvalidDataException("Entis MIO audio is truncated.");
            if (source.Length > context.Limits.MaxMemoryCacheBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                    "Entis MIO audio exceeds the configured decode budget.");
            byte[] data = Bytes(source, 0, source.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            if (!data.AsSpan(0, 6).SequenceEqual("Entis\x1a"u8) ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4)) != 0x03000100 ||
                !data.AsSpan(0x10, 17).SequenceEqual("Music Interleaved"u8))
                throw new InvalidDataException("Invalid Entis MIO header.");

            MioInfo info = ParseHeader(data, context.CancellationToken)
                ?? throw new InvalidDataException("Entis MIO SoundInf header not found.");
            List<MioChunk> chunks = ParseChunks(data, context)
                ?? throw new InvalidDataException("Entis MIO Stream section not found.");
            long entropyBudget = Validate(info, chunks, context.Limits, data.Length);

            byte[] pcm = DecodeChunks(data, info, chunks, entropyBudget, context.CancellationToken);
            byte[] wav = BuildWav(pcm, info.ChannelCount, (int)info.SampleRate, (int)info.BitsPerSample);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(
                    wav,
                    "wav",
                    (int)info.SampleRate,
                    info.ChannelCount,
                    (int)info.BitsPerSample,
                    ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private static MioInfo? ParseHeader(byte[] data, CancellationToken token = default)
    {
        long headerLength = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(0x48, 8));
        Require(headerLength > 0 && headerLength <= data.Length - HeaderSize && headerLength <= int.MaxValue);
        long end = HeaderSize + headerLength;
        long position = HeaderSize;
        MioInfo? info = null;
        while (position + 16 <= end)
        {
            token.ThrowIfCancellationRequested();
            string id = Encoding.ASCII.GetString(data, (int)position, 8);
            long length = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan((int)position + 8, 8));
            position += 16;
            Require(length >= 0 && length <= end - position);
            if (id == "SoundInf")
            {
                Require(length >= 40);
                info = new MioInfo(
                    BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan((int)position, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan((int)position + 4, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan((int)position + 8, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan((int)position + 12, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)position + 16, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)position + 20, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan((int)position + 24, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)position + 28, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)position + 32, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)position + 36, 4)));
            }
            position += length;
        }
        return info;
    }

    private static List<MioChunk>? ParseChunks(byte[] data, OperationContext context)
    {
        long position = HeaderSize + BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(0x48, 8));
        if (position + 16 > data.Length) return null;
        string streamId = Encoding.ASCII.GetString(data, (int)position, 8);
        long streamLength = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan((int)position + 8, 8));
        if (streamId != "Stream  " || streamLength < 0 ||
            streamLength > data.Length - position - 16)
            return null;
        position += 16;
        long streamEnd = position + streamLength;
        var chunks = new List<MioChunk>();
        while (position + 16 <= streamEnd)
        {
            string id = Encoding.ASCII.GetString(data, (int)position, 8);
            long length = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan((int)position + 8, 8));
            position += 16;
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(length >= 0 && length <= streamEnd - position);
            if (id == "SoundStm")
            {
                Require(length > 8);
                Size(chunks.Count + 1L, context.Limits.MaxEntryCount);
                Size((chunks.Count + 1L) * 64,
                    Math.Min(context.Limits.MaxIndexBytes, context.Limits.MaxMemoryCacheBytes - data.Length));
                byte flags = data[(int)position + 1];
                uint samples = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)position + 4, 4));
                Require(samples > 0 && (chunks.Count != 0 || (flags & 1) != 0));
                chunks.Add(new MioChunk(
                    flags,
                    samples,
                    (int)position + 8,
                    (int)Math.Min(length - 8, int.MaxValue)));
            }
            position += length;
        }
        Require(position == streamEnd);
        return chunks;
    }

    private static long Validate(MioInfo info, List<MioChunk> chunks, ResourceLimits limits, int encodedSize)
    {
        if (info.Version != 0x00020300)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                $"Unsupported Entis MIO version 0x{info.Version:X8}.");
        if (info.Architecture == -16)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Entis MIO Nemesis encoding is not implemented.");
        if (info.ChannelCount is not (1 or 2))
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                "Entis MIO supports only mono and stereo streams.");
        if (info.SampleRate is < 4000 or > 192000 ||
            info.BitsPerSample is not (8 or 16) ||
            (info.Transform != 0x03020000 &&
             (info.LappedDegree != 1 || info.SubbandDegree is < 2 or > 12)))
            throw new InvalidDataException("Invalid Entis MIO SoundInf parameters.");
        if (info.AllSampleCount == 0 || chunks.Count == 0)
            throw new InvalidDataException("Entis MIO contains no audio chunks.");
        long decodedBytes = checked((long)info.AllSampleCount * info.ChannelCount *
                                    Math.Max(1, info.BitsPerSample / 8));
        long totalSamples = chunks.Sum(chunk => (long)chunk.SampleCount);
        Require(totalSamples == info.AllSampleCount, "MIO chunk sample counts disagree with SoundInf.");
        Size(decodedBytes + 44, limits.MaxMemoryCacheBytes);
        // Bound both the PCM copy and the largest padded transform workspace
        // before allocating buffers from untrusted SoundStm sample counts.
        long largest = chunks.Max(chunk => chunk.SampleCount);
        long workspace;
        if (info.Transform == 0x03020000)
            workspace = largest * info.ChannelCount * (info.BitsPerSample / 8) * 3;
        else
        {
            long width = 1L << info.SubbandDegree;
            long bands = (largest + width - 1) / width;
            workspace = info.ChannelCount * (bands * (8 * width + 96) + 24 * width);
        }
        long reserved = encodedSize + chunks.Count * 64L + decodedBytes + Math.Max(decodedBytes + 44, workspace);
        Size(reserved, limits.MaxMemoryCacheBytes);
        return limits.MaxMemoryCacheBytes - reserved;
    }

    private static byte[] DecodeChunks(
        byte[] data,
        MioInfo info,
        List<MioChunk> chunks,
        long entropyBudget,
        CancellationToken cancellationToken)
    {
        var decoder = new MioDecoder(info);
        var context = new MioHuffmanContext(cancellationToken, entropyBudget);
        long totalBytes = 0;
        foreach (MioChunk chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            totalBytes = checked(totalBytes + (long)chunk.SampleCount * info.ChannelCount *
                Math.Max(1, info.BitsPerSample / 8));
        }
        byte[] pcm = new byte[totalBytes];
        int outputOffset = 0;
        foreach (MioChunk chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int chunkBytes = checked((int)((long)chunk.SampleCount * info.ChannelCount *
                Math.Max(1, info.BitsPerSample / 8)));
            byte[] decoded = new byte[chunkBytes];
            context.Attach(data, chunk.DataOffset, chunk.DataLength);
            decoder.Decode(chunk, context, decoded, cancellationToken);
            Buffer.BlockCopy(decoded, 0, pcm, outputOffset, chunkBytes);
            outputOffset += chunkBytes;
        }
        return pcm;
    }

    private static byte[] BuildWav(byte[] pcm, int channels, int sampleRate, int bitsPerSample)
    {
        const int headerLength = 44;
        byte[] wav = new byte[headerLength + pcm.Length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(wav.Length - 8));
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), (uint)sampleRate);
        int blockAlign = channels * bitsPerSample / 8;
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), (uint)(sampleRate * blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), (ushort)bitsPerSample);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), (uint)pcm.Length);
        Buffer.BlockCopy(pcm, 0, wav, headerLength, pcm.Length);
        return wav;
    }

    private static void Require(bool valid, string message = "Invalid Entis MIO structure.")
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private static int Size(long value, long limit)
    {
        Require(value >= 0);
        if (value > limit || value > Array.MaxLength)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                $"Decoded audio size {value} exceeds the configured limit.");
        return (int)value;
    }
}

internal sealed record MioInfo(
    int Version,
    int Transform,
    int Architecture,
    int ChannelCount,
    uint SampleRate,
    uint BlocksetCount,
    int SubbandDegree,
    uint AllSampleCount,
    uint LappedDegree,
    uint BitsPerSample);

internal sealed record MioChunk(byte Flags, uint SampleCount, int DataOffset, int DataLength);

internal sealed class MioDecoder
{
    private const int LosslessEri = 0x03020000;
    private const int LotEri = 5;
    private const int LotEriMss = 0x105;
    private const int RunlengthGamma = -1;
    private const int RunlengthHuffman = -4;
    private const int LeadBlockFlag = 1;
    private static readonly int[] FrequencyWidth = [-6, -6, -5, -4, -3, -2, -1];

    private readonly MioInfo _info;
    private readonly int _subbandSize;
    private readonly int _channels;
    private readonly int _blockSize;
    private readonly int _lappedSamples;
    private readonly int[] _frequencyPoint = new int[7];
    private readonly float[] _matrix;
    private readonly float[] _internal;
    private readonly float[] _work;
    private readonly float[] _weightTable;
    private readonly float[] _lastDct;
    private readonly int[] _buffer1;
    private int[] _buffer2 = [];
    private sbyte[] _buffer3 = [];
    private byte[] _buffer4 = [];
    private byte[] _division = [];
    private byte[] _rotations = [];
    private int[] _weights = [];
    private int[] _coefficients = [];
    private MioErisa.Revolve[] _revolve = [];
    private int _degree;
    private int _degreeCount;
    private int _nextDivision;
    private int _nextWeight;
    private int _nextCoefficient;
    private int _nextSource;
    private int _lastDctOffset;
    private int _bufferLength;

    public MioDecoder(MioInfo info)
    {
        _info = info;
        _channels = info.ChannelCount;
        if (info.Transform == LosslessEri)
        {
            if (info.Architecture != RunlengthHuffman ||
                info.BitsPerSample is not (8 or 16))
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                    "Unsupported Entis MIO lossless encoding.");
            _subbandSize = 0;
            _blockSize = 1;
            _lappedSamples = 1;
            _matrix = [];
            _internal = [];
            _work = [];
            _weightTable = [];
            _lastDct = [];
            _buffer1 = [];
            return;
        }
        if (info.Transform is not (LotEri or LotEriMss))
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                $"Unsupported Entis MIO transform 0x{info.Transform:X8}.");
        if (info.Architecture is not (RunlengthGamma or RunlengthHuffman))
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                $"Unsupported Entis MIO entropy architecture {info.Architecture}.");
        if (info.BitsPerSample != 16 ||
            info.SubbandDegree is < 8 or > 12 ||
            info.LappedDegree != 1)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                "Entis MIO LOT transform requires 16-bit, lapped=1 and subband degree 8..12.");

        _subbandSize = 1 << info.SubbandDegree;
        _blockSize = _channels * _subbandSize;
        _lappedSamples = _blockSize * (int)info.LappedDegree;
        _matrix = new float[_blockSize];
        _internal = new float[_blockSize];
        _work = new float[_subbandSize];
        _weightTable = new float[_subbandSize];
        _lastDct = new float[_lappedSamples];
        _buffer1 = new int[_blockSize];
        InitializeDegree(info.SubbandDegree);
    }

    public void Decode(MioChunk chunk, MioHuffmanContext context, byte[] destination,
        CancellationToken cancellationToken)
    {
        if (_info.Transform == LosslessEri)
        {
            if (_info.BitsPerSample == 8) DecodePcm8(chunk, context, destination, cancellationToken);
            else DecodePcm16(chunk, context, destination, cancellationToken);
            return;
        }
        DecodeDct(chunk, context, destination, cancellationToken);
    }

    private void DecodePcm8(MioChunk chunk, MioHuffmanContext context, byte[] destination,
        CancellationToken cancellationToken)
    {
        int samples = checked((int)chunk.SampleCount);
        int bytes = checked(samples * _channels);
        if (_buffer3.Length < bytes) _buffer3 = new sbyte[bytes];
        if ((chunk.Flags & LeadBlockFlag) != 0) context.Prepare();
        int decoded = context.Decode(_buffer3, bytes);
        if (decoded < bytes)
            throw new InvalidDataException("Truncated Entis MIO lossless 8-bit chunk.");
        int source = 0;
        for (int channel = 0; channel < _channels; channel++)
        {
            int output = channel;
            sbyte accumulator = 0;
            for (int i = 0; i < samples; i++, output += _channels)
            {
                if ((i & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                accumulator += _buffer3[source++];
                destination[output] = (byte)accumulator;
            }
        }
    }

    private void DecodePcm16(MioChunk chunk, MioHuffmanContext context, byte[] destination,
        CancellationToken cancellationToken)
    {
        int samples = checked((int)chunk.SampleCount);
        int all = checked(samples * _channels);
        int bytes = checked(all * 2);
        if (_buffer3.Length < bytes)
        {
            _buffer3 = new sbyte[bytes];
            _buffer4 = new byte[bytes];
        }
        if ((chunk.Flags & LeadBlockFlag) != 0) context.Prepare();
        int decoded = context.Decode(_buffer3, bytes);
        if (decoded < bytes)
            throw new InvalidDataException("Truncated Entis MIO lossless 16-bit chunk.");
        for (int channel = 0; channel < _channels; channel++)
        {
            int channelBytes = channel * samples * 2;
            int highOffset = channelBytes;
            int lowOffset = channelBytes + samples;
            for (int i = 0; i < samples; i++)
            {
                int low = _buffer3[lowOffset + i];
                int high = _buffer3[highOffset + i] ^ (low >> 8);
                int index = channelBytes + i * 2;
                _buffer4[index] = (byte)low;
                _buffer4[index + 1] = (byte)high;
            }
        }
        for (int channel = 0; channel < _channels; channel++)
        {
            int source = channel * samples * 2;
            int output = channel * 2;
            short value = 0;
            short delta = 0;
            for (int i = 0; i < samples; i++, source += 2, output += _channels * 2)
            {
                if ((i & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                delta += BinaryPrimitives.ReadInt16LittleEndian(_buffer4.AsSpan(source, 2));
                value += delta;
                BinaryPrimitives.WriteInt16LittleEndian(destination.AsSpan(output, 2), value);
            }
        }
    }

    private void DecodeDct(MioChunk chunk, MioHuffmanContext context, byte[] destination,
        CancellationToken cancellationToken)
    {
        int width = _subbandSize;
        int sampleSlots = checked((int)((chunk.SampleCount + (uint)width - 1) & ~((uint)width - 1)));
        int subbands = sampleSlots >> _info.SubbandDegree;
        int allSamples = checked(sampleSlots * _channels);
        bool stereo = _info.Transform == LotEriMss && _channels == 2;
        // MSS shares a division, weight and coefficient across both channels.
        int streams = stereo ? 1 : _channels;
        int allSubbands = checked(subbands * streams);
        if (sampleSlots > _bufferLength)
        {
            _buffer2 = new int[allSamples];
            _buffer3 = new sbyte[checked(allSamples * 2)];
            _division = new byte[allSubbands];
            // Up to eight subdivisions plus one overlap boundary per band.
            _weights = new int[checked(allSubbands * 9)];
            _coefficients = new int[_weights.Length];
            if (stereo) _rotations = new byte[_weights.Length];
            _bufferLength = sampleSlots;
        }
        if (context.GetABit() != 0)
            throw new InvalidDataException("Invalid Entis MIO DCT stream marker.");
        int[] previousDivision = new int[streams];
        Array.Fill(previousDivision, -1);
        _nextDivision = _nextWeight = _nextCoefficient = 0;

        void ReadParameters(bool boundary)
        {
            if (stereo) _rotations[_nextWeight] = (byte)context.GetNBits(boundary ? 2 : 4);
            _weights[_nextWeight++] = (int)context.GetNBits(32);
            _coefficients[_nextCoefficient++] = (int)context.GetNBits(16);
        }

        for (int subband = 0; subband < subbands; subband++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int channel = 0; channel < streams; channel++)
            {
                int division = (int)context.GetNBits(2);
                Require(_info.SubbandDegree - division >= 6, "Invalid MIO frequency division.");
                _division[_nextDivision++] = (byte)division;
                bool changed = division != previousDivision[channel];
                if (changed && subband != 0) ReadParameters(true);
                previousDivision[channel] = division;
                for (int i = 0; i < (1 << division); i++)
                    ReadParameters(changed && i == 0);
            }
        }
        for (int channel = 0; channel < streams; channel++)
            ReadParameters(true);
        if (context.GetABit() != 0)
            throw new InvalidDataException("Invalid Entis MIO DCT parameter marker.");
        if ((chunk.Flags & LeadBlockFlag) != 0) context.Prepare();
        int decoded = context.Decode(_buffer3, checked(allSamples * 2));
        if (decoded < allSamples * 2)
            throw new InvalidDataException("Truncated Entis MIO DCT entropy stream.");
        int high = 0;
        int low = allSamples;
        int columns = stereo ? width * 2 : width;
        for (int i = 0; i < columns; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int target = i;
            for (int j = 0; j < allSubbands; j++, target += columns)
            {
                int lowByte = _buffer3[low++];
                int highByte = _buffer3[high++] ^ (lowByte >> 8);
                _buffer2[target] = (lowByte & 0xFF) | (highByte << 8);
            }
        }

        _nextDivision = 0;
        _nextWeight = 0;
        _nextCoefficient = 0;
        _nextSource = 0;
        uint[] remaining = new uint[streams];
        int[] destinations = new int[streams];
        Array.Fill(previousDivision, -1);
        for (int channel = 0; channel < streams; channel++)
        {
            remaining[channel] = chunk.SampleCount;
            destinations[channel] = channel * 2;
        }
        int currentDivision = -1;
        for (int subband = 0; subband < subbands; subband++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int channel = 0; channel < streams; channel++)
            {
                int division = _division[_nextDivision++];
                int blockCount = 1 << division;
                _lastDctOffset = width * (int)_info.LappedDegree * channel;
                bool lead = false;
                if (previousDivision[channel] != division)
                {
                    if (subband != 0)
                    {
                        if (currentDivision != previousDivision[channel])
                        {
                            InitializeDegree(_info.SubbandDegree - previousDivision[channel]);
                            currentDivision = previousDivision[channel];
                        }
                        uint samples = Math.Min(remaining[channel], (uint)_degreeCount);
                        if (stereo) DecodeStereo(Block.Post, destination, destinations[channel], samples);
                        else DecodePostBlock(destination, destinations[channel], samples);
                        remaining[channel] -= samples;
                        destinations[channel] += checked((int)samples * _channels * 2);
                    }
                    previousDivision[channel] = division;
                    lead = true;
                }
                if (currentDivision != division)
                {
                    InitializeDegree(_info.SubbandDegree - division);
                    currentDivision = division;
                }
                for (int block = 0; block < blockCount; block++)
                {
                    if (lead)
                    {
                        if (stereo) DecodeStereo(Block.Lead, destination, 0, 0);
                        else DecodeLeadBlock();
                        lead = false;
                    }
                    else
                    {
                        uint samples = Math.Min(remaining[channel], (uint)_degreeCount);
                        if (stereo) DecodeStereo(Block.Internal, destination, destinations[channel], samples);
                        else DecodeInternalBlock(destination, destinations[channel], samples);
                        remaining[channel] -= samples;
                        destinations[channel] += checked((int)samples * _channels * 2);
                    }
                }
            }
        }
        if (subbands > 0)
        {
            for (int channel = 0; channel < streams; channel++)
            {
                _lastDctOffset = width * (int)_info.LappedDegree * channel;
                if (currentDivision != previousDivision[channel])
                {
                    InitializeDegree(_info.SubbandDegree - previousDivision[channel]);
                    currentDivision = previousDivision[channel];
                }
                uint samples = Math.Min(remaining[channel], (uint)_degreeCount);
                if (stereo) DecodeStereo(Block.Post, destination, destinations[channel], samples);
                else DecodePostBlock(destination, destinations[channel], samples);
                remaining[channel] -= samples;
                destinations[channel] += checked((int)samples * _channels * 2);
            }
        }
    }

    private enum Block { Lead, Internal, Post }

    // GARbro-Mod Entis/MioDecoder.cs, DecodeSoundDCT_MSS. Boundary blocks
    // carry only odd bins. Interior blocks rotate even and odd pairs separately.
    private void DecodeStereo(Block block, byte[] destination, int offset, uint samples)
    {
        int rotation = _rotations[_nextWeight];
        int weight = _weights[_nextWeight++];
        int coefficient = _coefficients[_nextCoefficient++];
        int n = _degreeCount;
        for (int channel = 0; channel < 2; channel++)
        {
            if (block == Block.Internal)
            {
                Quantumize(_matrix, channel * n, _buffer2, _nextSource, n, weight, coefficient);
                _nextSource += n;
            }
            else
            {
                for (int i = 0; i < n; i += 2)
                {
                    _buffer1[i] = 0;
                    _buffer1[i + 1] = _buffer2[_nextSource++];
                }
                Quantumize(_matrix, channel * n, _buffer1, 0, n, weight, coefficient);
            }
        }

        void Rotate(int code, int start, int step)
        {
            float sin = (float)Math.Sin(code * Math.PI / 8);
            float cos = (float)Math.Cos(code * Math.PI / 8);
            for (int i = start; i < n; i += step)
            {
                float a = _matrix[i], b = _matrix[n + i];
                _matrix[i] = a * cos - b * sin;
                _matrix[n + i] = a * sin + b * cos;
            }
        }

        if (block == Block.Internal)
        {
            Rotate(rotation >> 2, 0, 2);
            Rotate(rotation & 3, 1, 2);
        }
        else Rotate(rotation, 0, 1);

        for (int channel = 0; channel < 2; channel++)
        {
            int p = channel * n;
            MioErisa.OddGivensInverse(_matrix, p, _revolve, _degree);
            if (block != Block.Internal)
                for (int i = p; i < p + n; i += 2)
                    _matrix[i] = block == Block.Lead ? _matrix[i + 1] : -_matrix[i + 1];
            MioErisa.FastIPlot(_matrix, p, _degree);
            if (block != Block.Lead)
                MioErisa.FastILot(_work, _lastDct, p, _matrix, p, _degree);
            if (block != Block.Post)
                Array.Copy(_matrix, p, _lastDct, p, n);
            if (block == Block.Lead || samples == 0) continue;
            Array.Copy(_work, 0, _matrix, p, n);
            MioErisa.FastIDct(_internal, _matrix, p, 1, _work, _degree);
            MioErisa.RoundR32ToWord(destination, offset + channel * 2, 2, _internal, (int)samples);
        }
    }

    private void DecodeInternalBlock(byte[] destination, int destinationIndex, uint samples)
    {
        int weight = _weights[_nextWeight++];
        int coefficient = _coefficients[_nextCoefficient++];
        Quantumize(_matrix, 0, _buffer2, _nextSource, _degreeCount, weight, coefficient);
        _nextSource += _degreeCount;
        MioErisa.OddGivensInverse(_matrix, 0, _revolve, _degree);
        MioErisa.FastIPlot(_matrix, 0, _degree);
        MioErisa.FastILot(_work, _lastDct, _lastDctOffset, _matrix, 0, _degree);
        Array.Copy(_matrix, 0, _lastDct, _lastDctOffset, _degreeCount);
        Array.Copy(_work, 0, _matrix, 0, _degreeCount);
        MioErisa.FastIDct(_internal, _matrix, 0, 1, _work, _degree);
        if (samples != 0)
            MioErisa.RoundR32ToWord(destination, destinationIndex, _channels, _internal, (int)samples);
    }

    private void DecodeLeadBlock()
    {
        int weight = _weights[_nextWeight++];
        int coefficient = _coefficients[_nextCoefficient++];
        int half = _degreeCount / 2;
        for (int i = 0; i < half; i++)
        {
            _buffer1[i * 2] = 0;
            _buffer1[i * 2 + 1] = _buffer2[_nextSource++];
        }
        Quantumize(_lastDct, _lastDctOffset, _buffer1, 0, _degreeCount, weight, coefficient);
        MioErisa.OddGivensInverse(_lastDct, _lastDctOffset, _revolve, _degree);
        for (int i = 0; i < _degreeCount; i += 2)
            _lastDct[_lastDctOffset + i] = _lastDct[_lastDctOffset + i + 1];
        MioErisa.FastIPlot(_lastDct, _lastDctOffset, _degree);
    }

    private void DecodePostBlock(byte[] destination, int destinationIndex, uint samples)
    {
        int weight = _weights[_nextWeight++];
        int coefficient = _coefficients[_nextCoefficient++];
        int half = _degreeCount / 2;
        for (int i = 0; i < half; i++)
        {
            _buffer1[i * 2] = 0;
            _buffer1[i * 2 + 1] = _buffer2[_nextSource++];
        }
        Quantumize(_matrix, 0, _buffer1, 0, _degreeCount, weight, coefficient);
        MioErisa.OddGivensInverse(_matrix, 0, _revolve, _degree);
        for (int i = 0; i < _degreeCount; i += 2) _matrix[i] = -_matrix[i + 1];
        MioErisa.FastIPlot(_matrix, 0, _degree);
        MioErisa.FastILot(_work, _lastDct, _lastDctOffset, _matrix, 0, _degree);
        Array.Copy(_work, 0, _matrix, 0, _degreeCount);
        MioErisa.FastIDct(_internal, _matrix, 0, 1, _work, _degree);
        if (samples != 0)
            MioErisa.RoundR32ToWord(destination, destinationIndex, _channels, _internal, (int)samples);
    }

    private void InitializeDegree(int degree)
    {
        _revolve = MioErisa.CreateRevolve(degree);
        int point = 0;
        for (int i = 0; i < 7; i++)
        {
            int width = 1 << (degree + FrequencyWidth[i]);
            _frequencyPoint[i] = point + width / 2;
            point += width;
        }
        _degree = degree;
        _degreeCount = 1 << degree;
    }

    private void Quantumize(float[] destination, int destinationStart, int[] source,
        int sourceStart, int count, int weightCode, int coefficient)
    {
        double scale = Math.Sqrt(2.0 / count);
        double coefficientScale = scale * coefficient;
        double[] ratio = new double[7];
        for (int i = 0; i < 6; i++)
            ratio[i] = 1.0 / Math.Pow(2.0, (((weightCode >> (i * 5)) & 0x1F) - 15) * 0.5);
        ratio[6] = 1.0;
        int position = 0;
        for (; position < _frequencyPoint[0]; position++) _weightTable[position] = (float)ratio[0];
        for (int j = 1; j < 7; j++)
        {
            double previous = ratio[j - 1];
            double slope = (ratio[j] - previous) / (_frequencyPoint[j] - _frequencyPoint[j - 1]);
            while (position < _frequencyPoint[j])
            {
                _weightTable[position] = (float)(slope * (position - _frequencyPoint[j - 1]) + previous);
                position++;
            }
        }
        while (position < count) _weightTable[position++] = (float)ratio[6];
        float oddWeight = (float)((((weightCode >> 30) & 0x03) + 0x02) / 2.0);
        for (int i = 15; i < count; i += 16) _weightTable[i] *= oddWeight;
        _weightTable[count - 1] = Math.Max(1, coefficient);
        for (int i = 0; i < count; i++)
            destination[destinationStart + i] =
                (float)(coefficientScale / _weightTable[i] * source[sourceStart + i]);
    }
}
