// Format reference: GARbro-Mod (MIT, morkt) ArcFormats/Cri/AudioHCA.cs and BigEndianReader.cs.
using System.Globalization;
using VGAudio.Codecs.CriHca;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes CRIWARE HCA to PCM16. Type 56 requires a caller-provided key code.
/// </summary>
public sealed class CriHcaAudioDecoder : IAudioDecoder
{
    private const int WavHeaderSize = 44;
    private const uint MaskedHcaSignature = 0x48434100; // "HCA\0" & 0x7F7F7F7F
    private const uint MaskedFmtSignature = 0x666D7400; // "fmt\0"
    private const uint MaskedCompSignature = 0x636F6D70; // "comp"
    private const uint MaskedDecSignature = 0x64656300; // "dec\0"
    private const uint MaskedVbrSignature = 0x76627200; // "vbr\0"
    private const uint MaskedLoopSignature = 0x6C6F6F70; // "loop"
    private const uint MaskedCiphSignature = 0x63697068; // "ciph"
    private const uint MaskedRvaSignature = 0x72766100; // "rva\0"
    private const uint MaskedAthSignature = 0x61746800; // "ath\0"

    public string FormatId => "audio.cri.hca";
    public string DisplayName => "CRI HCA Audio";
    public string EngineFamily => "CRIWARE";
    public IReadOnlyList<string> KnownExtensions => [".hca"];

    internal sealed class HcaHeader
    {
        internal int Version;
        internal int DataOffset;
        internal int Channels;
        internal uint SampleRate;
        internal uint BlockCount;
        internal int BlockSize;
        internal int EncoderDelay;
        internal int Padding;
        internal byte[] R = new byte[8];
        internal int R9;
        internal int CipherType;
        internal int AthType;
        internal float RvaVolume = 1.0f;
    }

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 16 || source.Length < 16)
            return FormatProbeResult.NoMatch(FormatId);

        try
        {
            Span<byte> prefix = stackalloc byte[8];
            source.ReadExactlyAt(0, prefix);
            if ((BinaryPrimitives.ReadUInt32BigEndian(prefix) & 0x7F7F7F7Fu) != MaskedHcaSignature)
                return FormatProbeResult.NoMatch(FormatId);
            int readLen = BinaryPrimitives.ReadUInt16BigEndian(prefix[6..]);
            if (readLen < 16 || readLen > source.Length || readLen > limits.MaxProbeBytes)
                return FormatProbeResult.NoMatch(FormatId);
            byte[] buf = source.ReadBytesAt(0, readLen);
            if (!TryParseHeader(buf, source.Length, out HcaHeader? header) || header is null)
                return FormatProbeResult.NoMatch(FormatId);

            return new FormatProbeResult(
                FormatId,
                0.96,
                [$"CRI HCA v{header.Version >> 8}.{header.Version & 0xFF} ({header.SampleRate}Hz {header.Channels}ch)"],
                IsProtected: header.CipherType == 56,
                VariantHint: $"ciph{header.CipherType}");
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
            if (source.Length < 16)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "CRI HCA stream is too short.", virtualName);

            int hdrProbeLen = BinaryPrimitives.ReadUInt16BigEndian(source.ReadBytesAt(6, 2));
            Bounds(0, hdrProbeLen, source.Length);
            Size(hdrProbeLen, context.Limits.MaxMetadataBytes);
            byte[] hdrBuf = new byte[hdrProbeLen];
            await source.ReadExactlyAtAsync(0, hdrBuf, context.CancellationToken).ConfigureAwait(false);
            if (!TryParseHeader(hdrBuf, source.Length, out HcaHeader? header) || header is null)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid CRI HCA header.", virtualName);

            if (header.CipherType is not (0 or 1 or 56))
                return Result<DecodedAudio>.Fail(DiagnosticCode.UnsupportedVariant, $"Unsupported CRI HCA cipher type ({header.CipherType}).", virtualName);
            if (header.AthType is not (0 or 1))
                return Result<DecodedAudio>.Fail(DiagnosticCode.UnsupportedVariant, $"Unsupported CRI HCA ATH type ({header.AthType}).", virtualName);

            long encodedBytes = checked((long)header.BlockCount * header.BlockSize);
            Bounds(header.DataOffset, encodedBytes, source.Length);

            int blockAlign = checked(header.Channels * 2);
            long endSample = (long)header.BlockCount * 1024 - header.Padding;
            Require(endSample > header.EncoderDelay, "Invalid HCA delay or padding.");
            long pcmBytes = checked((endSample - header.EncoderDelay) * blockAlign);
            int wavSize = Size(checked(WavHeaderSize + pcmBytes), context.Limits.MaxMemoryCacheBytes);

            Size((long)wavSize + header.BlockSize, context.Limits.MaxMemoryCacheBytes);

            // Only key material supplied by the caller for this operation is read here.
            // Never store the code or include it in diagnostics.
            CriHcaKey? suppliedKey = null;
            if (header.CipherType == 56)
            {
                if (!context.Keys.TryGetValue(FormatId, "hca_key", out string? value))
                    context.Keys.TryGetValue(EngineFamily, "hca_key", out value);
                if (string.IsNullOrWhiteSpace(value))
                    return KeyError(virtualName, DiagnosticCode.KeyRequired, "HCA type 56 requires an authorized hca_key.");
                if (!TryReadKeyCode(value, out ulong code))
                    return KeyError(virtualName, DiagnosticCode.ProtectedResource, "Invalid hca_key. Enter an unsigned decimal or 0x-prefixed hexadecimal key code.");
                suppliedKey = new CriHcaKey(code);
            }
            var frameInfo = new HcaInfo { FrameSize = header.BlockSize, EncryptionType = header.CipherType };
            byte[] athTable = BuildAthTable(header.AthType, header.SampleRate);
            byte[]? cipherTable = header.CipherType == 1 ? BuildType1Table() : null;
            HcaChannel[] channels = CreateChannels(header);

            byte[] wav = new byte[wavSize];
            ClassicWavHelper.WritePcm16WavHeader(wav, header.SampleRate, header.Channels, checked((int)pcmBytes));

            byte[] block = new byte[header.BlockSize];
            int dst = WavHeaderSize;
            for (uint b = 0; b < header.BlockCount; b++)
            {
                if ((b & 0x3F) == 0)
                    context.CancellationToken.ThrowIfCancellationRequested();

                await source.ReadExactlyAtAsync(header.DataOffset + (long)b * header.BlockSize, block,
                    context.CancellationToken).ConfigureAwait(false);
                if (ComputeChecksum(block) != 0)
                    return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "CRI HCA block checksum mismatch.", virtualName);

                if (suppliedKey is not null)
                    CriHcaEncryption.DecryptFrame(frameInfo, block, suppliedKey);
                else if (cipherTable is not null)
                    for (int i = 0; i < block.Length - 2; i++)
                        block[i] = cipherTable[block[i]];

                // Entropy decoding can peek into the padding, but the final
                // consumed position must still be within this frame.
                Require(DecodeBlockPayload(header, channels, block, athTable),
                    "HCA frame data is truncated or invalid.");
                float vol = header.RvaVolume;
                long baseSample = b * 1024L;
                int from = (int)Math.Max(0, header.EncoderDelay - baseSample);
                int to = (int)Math.Min(1024, endSample - baseSample);
                for (int k = from; k < to; k++)
                for (int c = 0; c < channels.Length; c++)
                {
                    int sample = (int)(channels[c].Samples[k] * vol * 0x7FFF);
                    if (sample > 0x7FFF) sample = 0x7FFF;
                    else if (sample < -0x7FFF) sample = -0x7FFF;
                    BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)sample);
                    dst += 2;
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

    private Result<DecodedAudio> KeyError(string name, DiagnosticCode code, string message) =>
        Result<DecodedAudio>.Fail(code, message, name, requirement: new ProtectionRequirement(
            FormatId, DisplayName, message, [new ProtectionParameterSpec("hca_key", "HCA key code",
                "Unsigned decimal or 0x-prefixed hexadecimal code supplied by the content owner.", IsSecret: true)]));

    internal static bool TryReadKeyCode(string value, out ulong code)
    {
        var text = value.AsSpan().Trim();
        bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return ulong.TryParse(hex ? text[2..] : text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
            CultureInfo.InvariantCulture, out code) && code != 0;
    }

    internal static bool TryParseHeader(byte[] data, long totalLength, out HcaHeader? header)
    {
        header = null;
        if (data.Length < 8)
            return false;

        if ((BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0, 4)) & 0x7F7F7F7Fu) != MaskedHcaSignature)
            return false;

        ushort version = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4, 2));
        ushort dataOffset = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6, 2));
        if (dataOffset < 16 || dataOffset > totalLength || dataOffset > data.Length)
            return false;

        var h = new HcaHeader { Version = version, DataOffset = dataOffset };
        bool hasFmt = false;
        bool hasComp = false;
        int? ciphType = null;
        int? athType = null;

        int pos = 8;
        while (pos + 4 <= dataOffset)
        {
            uint sig = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4)) & 0x7F7F7F7Fu;
            pos += 4;
            switch (sig)
            {
                case MaskedFmtSignature:
                    if (pos + 12 > dataOffset || hasFmt) return false;
                    uint fmt = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
                    h.Channels = (int)(fmt >> 24);
                    h.SampleRate = fmt & 0xFFFFFFu;
                    h.BlockCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 4, 4));
                    h.EncoderDelay = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 8));
                    h.Padding = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 10));
                    pos += 12;
                    hasFmt = true;
                    continue;
                case MaskedCompSignature:
                    if (pos + 12 > dataOffset || hasComp) return false;
                    h.BlockSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                    Buffer.BlockCopy(data, pos + 2, h.R, 0, 8);
                    pos += 12;
                    hasComp = true;
                    continue;
                case MaskedDecSignature:
                    // Legacy dec headers store the last band index, not the count.
                    if (pos + 8 > dataOffset || hasComp) return false;
                    h.BlockSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
                    int totalBands = data[pos + 4] + 1;
                    int baseBands = data[pos + 7] == 0 ? totalBands : data[pos + 5] + 1;
                    if (totalBands > 128 || baseBands > totalBands) return false;
                    h.R[0] = data[pos + 2];
                    h.R[1] = data[pos + 3];
                    h.R[2] = (byte)(data[pos + 6] >> 4);
                    h.R[3] = (byte)(data[pos + 6] & 15);
                    h.R[4] = (byte)totalBands;
                    h.R[5] = (byte)baseBands;
                    h.R[6] = (byte)(totalBands - baseBands);
                    pos += 8;
                    hasComp = true;
                    continue;
                case MaskedVbrSignature:
                    if (pos + 4 > dataOffset) return false;
                    pos += 4;
                    continue;
                case MaskedLoopSignature:
                    if (pos + 12 > dataOffset) return false;
                    pos += 12;
                    continue;
                case MaskedCiphSignature:
                    if (pos + 2 > dataOffset || ciphType.HasValue) return false;
                    ciphType = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                    pos += 2;
                    continue;
                case MaskedRvaSignature:
                    if (pos + 4 > dataOffset) return false;
                    h.RvaVolume = BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(pos, 4));
                    pos += 4;
                    continue;
                case MaskedAthSignature:
                    if (pos + 2 > dataOffset) return false;
                    athType = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                    pos += 2;
                    continue;
                default:
                    pos = dataOffset;
                    break;
            }
        }

        if (!hasFmt || !hasComp)
            return false;
        if (h.BlockSize < 8 || h.Channels is < 1 or > 16 || h.SampleRate == 0 || !float.IsFinite(h.RvaVolume))
            return false;
        if (h.R[4] > 0x80 || h.R[5] + h.R[6] > h.R[4])
            return false;

        h.CipherType = ciphType ?? 0;
        h.AthType = athType ?? (h.Version < 0x200 ? 1 : 0);
        if (h.R[7] > 0)
        {
            int t = h.R[4] - (h.R[5] + h.R[6]);
            h.R9 = t > 0 ? t / h.R[7] + ((t % h.R[7]) != 0 ? 1 : 0) : 0;
        }
        if (h.R[2] == 0)
            h.R[2] = 1;
        if (h.R[5] + h.R[6] + h.R9 > 0x80)
            return false;

        header = h;
        return true;
    }

    internal static HcaChannel[] CreateChannels(HcaHeader header)
    {
        byte[] chTypes = InitChannelTypes(header.Channels, header.R);
        var channels = new HcaChannel[header.Channels];
        for (int c = 0; c < channels.Length; c++)
            channels[c] = new HcaChannel(chTypes[c], header.R[5], header.R[6]);
        return channels;
    }

    internal static bool DecodeBlockPayload(HcaHeader header, HcaChannel[] channels, byte[] block, byte[] athTable)
        => DecodeBlockPayload(header, channels, block, athTable, out _, out _, out _);

    private static bool DecodeBlockPayload(HcaHeader header, HcaChannel[] channels, byte[] block, byte[] athTable,
        out int consumedBits, out int noiseLevel, out bool frameEmpty)
    {
        var bits = new HcaBitReader(block, block.Length - 2);
        noiseLevel = 0;
        frameEmpty = false;
        if (bits.GetBits(16) == 0xFFFF)
        {
            noiseLevel = bits.GetBits(9);
            int boundary = bits.GetBits(7);
            int t = (noiseLevel << 8) - boundary;
            for (int c = 0; c < channels.Length; c++)
                if (!channels[c].Decode1(bits, header.R9, t, athTable))
                {
                    consumedBits = bits.Position;
                    return false;
                }
            for (int i = 0; i < 8; i++)
            {
                for (int c = 0; c < channels.Length; c++)
                    channels[c].Decode2(bits);
                for (int c = 0; c < channels.Length; c++)
                    channels[c].Decode3(header.R9, header.R[7], header.R[6] + header.R[5], header.R[4]);
                for (int c = 0; c < channels.Length - 1; c++)
                    channels[c].Decode4(i, header.R[4] - header.R[5], header.R[5], header.R[6], channels[c + 1]);
                for (int c = 0; c < channels.Length; c++)
                    channels[c].Decode5(i);
            }
            if (noiseLevel == 0)
            {
                frameEmpty = true;
                for (int c = 0; c < channels.Length; c++)
                {
                    if (channels[c].ScaleFactorDeltaBits == 0) continue;
                    frameEmpty = false;
                    break;
                }
            }
        }
        else
        {
            if (block.AsSpan(0, block.Length - 2).IndexOfAnyExcept((byte)0) >= 0)
            {
                consumedBits = bits.Position;
                return false;
            }
            frameEmpty = true;
            for (int c = 0; c < channels.Length; c++)
                Array.Clear(channels[c].Samples);
        }
        consumedBits = bits.Position;
        return !bits.Overrun;
    }

    internal static bool ValidateDecryptedFrame(HcaHeader header, byte[] block, out int consumedBits) =>
        ValidateDecryptedFrame(
            header,
            CreateChannels(header),
            BuildAthTable(header.AthType, header.SampleRate),
            block,
            out consumedBits,
            out _);

    internal static bool ValidateDecryptedFrame(
        HcaHeader header,
        HcaChannel[] channels,
        byte[] athTable,
        byte[] block,
        out int consumedBits,
        out bool frameEmpty)
    {
        for (int c = 0; c < channels.Length; c++)
            channels[c].ResetOverlap();
        bool ok = DecodeBlockPayload(header, channels, block, athTable,
            out consumedBits, out int noiseLevel, out frameEmpty);
        if (!ok) return false;
        int remainingBits = block.Length * 8 - consumedBits;
        if (!(remainingBits is >= 16 and <= 128) && !frameEmpty &&
            !(noiseLevel == 0 && remainingBits >= 16))
        {
            return false;
        }
        if (frameEmpty) return true;

        // A wrong key can occasionally produce a syntactically valid bitstream.
        // Real decoded audio rarely saturates on a large fraction of samples,
        // whereas random spectral coefficients clip almost constantly.
        long total = 0;
        long clipped = 0;
        float volume = header.RvaVolume;
        for (int c = 0; c < channels.Length; c++)
        {
            float[] samples = channels[c].Samples;
            for (int i = 0; i < samples.Length; i++)
            {
                total++;
                float value = samples[i] * volume * 0x7FFF;
                if (value >= 32760f || value <= -32760f) clipped++;
            }
        }
        return total == 0 || clipped * 5 <= total;
    }

    private static byte[] InitChannelTypes(int channelCount, byte[] r)
    {
        byte[] types = new byte[16];
        int step = channelCount / r[2];
        if (r[6] != 0 && step > 1)
        {
            int c = 0;
            for (int i = 0; i < r[2] && c < 16; i++, c += step)
            {
                switch (step)
                {
                    case 2:
                    case 3:
                        if (c + 1 < 16) { types[c] = 1; types[c + 1] = 2; }
                        break;
                    case 4:
                        if (r[3] == 0 && c + 3 < 16) { types[c + 2] = 1; types[c + 3] = 2; }
                        if (c + 1 < 16) { types[c] = 1; types[c + 1] = 2; }
                        break;
                    case 5:
                        if (r[3] <= 2 && c + 4 < 16) { types[c + 3] = 1; types[c + 4] = 2; }
                        if (c + 1 < 16) { types[c] = 1; types[c + 1] = 2; }
                        break;
                    case 6:
                    case 7:
                        if (c + 5 < 16) { types[c + 4] = 1; types[c + 5] = 2; }
                        if (c + 1 < 16) { types[c] = 1; types[c + 1] = 2; }
                        break;
                    case 8:
                        if (c + 7 < 16) { types[c + 6] = 1; types[c + 7] = 2; }
                        if (c + 5 < 16) { types[c + 4] = 1; types[c + 5] = 2; }
                        if (c + 1 < 16) { types[c] = 1; types[c + 1] = 2; }
                        break;
                }
            }
        }
        return types;
    }

    private static byte[] BuildType1Table()
    {
        byte[] table = new byte[256];

        for (int i = 1, v = 0; i < 255; i++)
        {
            v = (v * 13 + 11) & 0xFF;
            if (v is 0 or 0xFF)
                v = (v * 13 + 11) & 0xFF;
            table[i] = (byte)v;
        }
        table[0] = 0;
        table[255] = 255;
        return table;
    }

    internal static byte[] BuildAthTable(int type, uint sampleRate)
    {
        byte[] table = new byte[0x80];
        if (type == 0)
            return table;

        uint v = 0;
        for (int i = 0; i < 0x80; i++, v += sampleRate)
        {
            uint idx = v >> 13;
            if (idx >= 0x28E)
            {
                Array.Fill(table, (byte)0xFF, i, table.Length - i);
                break;
            }
            table[i] = AthList[idx];
            v += sampleRate;
        }
        return table;
    }

    public static ushort ComputeChecksum(ReadOnlySpan<byte> data, ushort sum = 0)
    {
        for (int i = 0; i < data.Length; i++)
            sum = (ushort)((sum << 8) ^ CheckSumTable[(sum >> 8) ^ data[i]]);
        return sum;
    }

    internal sealed class HcaBitReader(byte[] data, int length)
    {
        private int _bitPos;
        private readonly int _bitLength = length * 8;
        public int Position => _bitPos;
        public bool Overrun => _bitPos > _bitLength;

        public int Peek(int count)
        {
            if (count <= 0) return 0;
            int pos = _bitPos;
            if (pos >= 0 && pos + count <= _bitLength && count <= 24)
            {
                int bytePos = pos >> 3;
                int shift = pos & 7;
                uint word = (uint)data[bytePos] << 24;
                if (bytePos + 1 < data.Length) word |= (uint)data[bytePos + 1] << 16;
                if (bytePos + 2 < data.Length) word |= (uint)data[bytePos + 2] << 8;
                if (bytePos + 3 < data.Length) word |= data[bytePos + 3];
                return (int)((word << shift) >> (32 - count));
            }
            int val = 0;
            for (int i = 0; i < count; i++, pos++)
            {
                val <<= 1;
                if (pos >= 0 && pos < _bitLength)
                    val |= (data[pos >> 3] >> (7 - (pos & 7))) & 1;
            }
            return val;
        }

        public int GetBits(int count)
        {
            int val = Peek(count);
            _bitPos += count;
            return val;
        }

        public void Seek(int offset) => _bitPos = Math.Max(0, _bitPos + offset);
    }

    internal sealed class HcaChannel(int type, int r06, int r07)
    {
        private readonly float[] _block = new float[0x80];
        private readonly float[] _base = new float[0x80];
        private readonly sbyte[] _value = new sbyte[0x80];
        private readonly sbyte[] _scale = new sbyte[0x80];
        private readonly sbyte[] _value2 = new sbyte[8];
        private readonly float[] _sample1 = new float[0x80];
        private readonly float[] _sample2 = new float[0x80];
        private readonly float[] _sample3 = new float[0x80];
        private readonly int _valuePtr = r06 + r07;
        private readonly int _count = Math.Min(0x80, type == 2 ? r06 : r06 + r07);
        public readonly float[] Samples = new float[8 * 0x80];
        public int ScaleFactorDeltaBits { get; private set; }

        public void ResetOverlap() => Array.Clear(_sample3);

        public bool Decode1(HcaBitReader bits, int a, int b, byte[] ath)
        {
            int v = bits.GetBits(3);
            ScaleFactorDeltaBits = v;
            if (v >= 6)
            {
                for (int i = 0; i < _count; i++)
                    _value[i] = (sbyte)bits.GetBits(6);
            }
            else if (v != 0)
            {
                int v1 = bits.GetBits(6);
                int v2 = (1 << v) - 1;
                int v3 = v2 >> 1;
                if (_count > 0) _value[0] = (sbyte)v1;
                for (int i = 1; i < _count; i++)
                {
                    int v4 = bits.GetBits(v);
                    v1 = v4 != v2 ? v1 + v4 - v3 : bits.GetBits(6);
                    if ((uint)v1 >= 64u) return false;
                    _value[i] = (sbyte)v1;
                }
            }
            else
            {
                Array.Clear(_value);
            }

            if (type == 2)
            {
                v = bits.Peek(4);
                _value2[0] = (sbyte)v;
                if (v < 15)
                {
                    for (int i = 0; i < 8; i++)
                        _value2[i] = (sbyte)bits.GetBits(4);
                }
            }
            else
            {
                for (int i = 0; i < a && _valuePtr + i < 0x80; i++)
                    _value[_valuePtr + i] = (sbyte)bits.GetBits(6);
            }

            for (int i = 0; i < _count; i++)
            {
                v = _value[i];
                if (v != 0)
                {
                    v = ath[i] + ((b + i) >> 8) - ((v * 5) >> 1) + 1;
                    v = v < 0 ? 15 : v >= 0x39 ? 1 : ScaleTable1[v];
                }
                _scale[i] = (sbyte)v;
            }
            for (int i = _count; i < 0x80; i++)
                _scale[i] = 0;
            for (int i = 0; i < _count; i++)
            {
                int idx = Math.Clamp((int)_value[i], 0, 63);
                _base[i] = Decode1Value[idx] * Decode1Scale[_scale[i] & 0xF];
            }
            return true;
        }

        public void Decode2(HcaBitReader bits)
        {
            for (int i = 0; i < _count; i++)
            {
                int scale = _scale[i] & 0xF;
                int bitSize = Decode2Table1[scale];
                int v = bits.GetBits(bitSize);
                float f;
                if (scale < 8)
                {
                    int idx = (scale << 4) + v;
                    bits.Seek(Decode2Table2[idx] - bitSize);
                    f = Decode2Table3[idx];
                }
                else
                {
                    v = (1 - ((v & 1) << 1)) * (v >> 1);
                    if (v == 0)
                        bits.Seek(-1);
                    f = v;
                }
                _block[i] = _base[i] * f;
            }
            for (int i = _count; i < 0x80; i++)
                _block[i] = 0;
        }

        public void Decode3(int a, int b, int c, int d)
        {
            if (type != 2 && b != 0)
            {
                for (int i = 0, k = c, l = c - 1; i < a && _valuePtr + i < 0x80; i++)
                for (int j = 0; j < b && k < d && k < 0x80; j++, l++)
                {
                    if (l < 0 || l >= 0x80) continue;
                    int diff = Math.Clamp(_value[_valuePtr + i] - _value[l], 0, 63);
                    _block[k++] = Decode3Table[diff] * _block[l];
                }
                _block[0x7F] = 0;
            }
        }

        public void Decode4(int index, int a, int b, int c, HcaChannel next)
        {
            if (type == 1 && c != 0)
            {
                int v2 = next._value2[index & 7];
                if (v2 is < 0 or >= 80) return;
                float f1 = Decode4Table[v2];
                float f2 = f1 - 2.0f;
                for (int i = 0; i < a && b + i < 0x80; i++)
                {
                    int bi = b + i;
                    next._block[bi] = _block[bi] * f2;
                    _block[bi] *= f1;
                }
            }
        }

        public void Decode5(int index)
        {
            float[] src = _block;
            float[] dst = _sample1;
            for (int i = 0; i < 7; i++)
            {
                int count1 = 1 << i;
                int count2 = 0x40 >> i;
                int d1 = 0;
                int d2 = count2;
                int s = 0;
                for (int j = 0; j < count1; j++)
                {
                    for (int k = 0; k < count2; k++)
                    {
                        float a = src[s++];
                        float b = src[s++];
                        dst[d1++] = a + b;
                        dst[d2++] = a - b;
                    }
                    d1 += count2;
                    d2 += count2;
                }
                (src, dst) = (dst, src);
            }

            src = _sample1;
            dst = _block;
            for (int i = 0; i < 7; i++)
            {
                int count1 = 0x40 >> i;
                int count2 = 1 << i;
                int l1 = 0;
                int l2 = 0;
                int s1 = 0;
                int s2 = count2;
                int d1 = 0;
                int d2 = count2 * 2 - 1;
                for (int j = 0; j < count1; j++)
                {
                    for (int k = 0; k < count2; k++)
                    {
                        float a = src[s1++];
                        float b = src[s2++];
                        float c = Decode5Table1[i, l1++];
                        float d = Decode5Table2[i, l2++];
                        dst[d1++] = a * c - b * d;
                        dst[d2--] = a * d + b * c;
                    }
                    s1 += count2;
                    s2 += count2;
                    d1 += count2;
                    d2 += count2 * 3;
                }
                (src, dst) = (dst, src);
            }

            Array.Copy(src, _sample2, 0x80);
            int wBase = index * 0x80;
            int w = 0;
            int tbl = 0;
            int p1 = 0x40;
            int p2 = 0;
            for (int i = 0; i < 0x40; i++)
                Samples[wBase + w++] = _sample2[p1++] * Decode5Table3[tbl++] + _sample3[p2++];
            for (int i = 0; i < 0x40; i++)
                Samples[wBase + w++] = Decode5Table3[tbl++] * _sample2[--p1] - _sample3[p2++];
            p1 = 0x3F;
            p2 = 0;
            for (int i = 0; i < 0x40; i++)
                _sample3[p2++] = _sample2[p1--] * Decode5Table3[--tbl];
            for (int i = 0; i < 0x40; i++)
                _sample3[p2++] = _sample2[++p1] * Decode5Table3[--tbl];
        }
    }

    private static readonly byte[] AthList =
    [
        0x78,0x5F,0x56,0x51,0x4E,0x4C,0x4B,0x49,0x48,0x48,0x47,0x46,0x46,0x45,0x45,0x45,
        0x44,0x44,0x44,0x44,0x43,0x43,0x43,0x43,0x43,0x43,0x42,0x42,0x42,0x42,0x42,0x42,
        0x42,0x42,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x40,0x40,0x40,0x40,
        0x40,0x40,0x40,0x40,0x40,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,
        0x3F,0x3F,0x3F,0x3E,0x3E,0x3E,0x3E,0x3E,0x3E,0x3D,0x3D,0x3D,0x3D,0x3D,0x3D,0x3D,
        0x3C,0x3C,0x3C,0x3C,0x3C,0x3C,0x3C,0x3C,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,
        0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,
        0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3B,0x3C,0x3C,0x3C,0x3C,0x3C,0x3C,0x3C,0x3C,
        0x3D,0x3D,0x3D,0x3D,0x3D,0x3D,0x3D,0x3D,0x3E,0x3E,0x3E,0x3E,0x3E,0x3E,0x3E,0x3F,
        0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,0x3F,
        0x3F,0x3F,0x3F,0x3F,0x40,0x40,0x40,0x40,0x40,0x40,0x40,0x40,0x40,0x40,0x40,0x40,
        0x40,0x40,0x40,0x40,0x40,0x40,0x40,0x40,0x40,0x41,0x41,0x41,0x41,0x41,0x41,0x41,
        0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,
        0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x42,0x42,0x42,0x42,0x42,0x42,0x42,0x42,0x42,
        0x42,0x42,0x42,0x42,0x42,0x42,0x42,0x42,0x42,0x42,0x42,0x42,0x42,0x43,0x43,0x43,
        0x43,0x43,0x43,0x43,0x43,0x43,0x43,0x43,0x43,0x43,0x43,0x43,0x43,0x43,0x44,0x44,
        0x44,0x44,0x44,0x44,0x44,0x44,0x44,0x44,0x44,0x44,0x44,0x44,0x45,0x45,0x45,0x45,
        0x45,0x45,0x45,0x45,0x45,0x45,0x45,0x45,0x46,0x46,0x46,0x46,0x46,0x46,0x46,0x46,
        0x46,0x46,0x47,0x47,0x47,0x47,0x47,0x47,0x47,0x47,0x47,0x47,0x48,0x48,0x48,0x48,
        0x48,0x48,0x48,0x48,0x49,0x49,0x49,0x49,0x49,0x49,0x49,0x49,0x4A,0x4A,0x4A,0x4A,
        0x4A,0x4A,0x4A,0x4A,0x4B,0x4B,0x4B,0x4B,0x4B,0x4B,0x4B,0x4C,0x4C,0x4C,0x4C,0x4C,
        0x4C,0x4D,0x4D,0x4D,0x4D,0x4D,0x4D,0x4E,0x4E,0x4E,0x4E,0x4E,0x4E,0x4F,0x4F,0x4F,
        0x4F,0x4F,0x4F,0x50,0x50,0x50,0x50,0x50,0x51,0x51,0x51,0x51,0x51,0x52,0x52,0x52,
        0x52,0x52,0x53,0x53,0x53,0x53,0x54,0x54,0x54,0x54,0x54,0x55,0x55,0x55,0x55,0x56,
        0x56,0x56,0x56,0x57,0x57,0x57,0x57,0x57,0x58,0x58,0x58,0x59,0x59,0x59,0x59,0x5A,
        0x5A,0x5A,0x5A,0x5B,0x5B,0x5B,0x5B,0x5C,0x5C,0x5C,0x5D,0x5D,0x5D,0x5D,0x5E,0x5E,
        0x5E,0x5F,0x5F,0x5F,0x60,0x60,0x60,0x61,0x61,0x61,0x61,0x62,0x62,0x62,0x63,0x63,
        0x63,0x64,0x64,0x64,0x65,0x65,0x66,0x66,0x66,0x67,0x67,0x67,0x68,0x68,0x68,0x69,
        0x69,0x6A,0x6A,0x6A,0x6B,0x6B,0x6B,0x6C,0x6C,0x6D,0x6D,0x6D,0x6E,0x6E,0x6F,0x6F,
        0x70,0x70,0x70,0x71,0x71,0x72,0x72,0x73,0x73,0x73,0x74,0x74,0x75,0x75,0x76,0x76,
        0x77,0x77,0x78,0x78,0x78,0x79,0x79,0x7A,0x7A,0x7B,0x7B,0x7C,0x7C,0x7D,0x7D,0x7E,
        0x7E,0x7F,0x7F,0x80,0x80,0x81,0x81,0x82,0x83,0x83,0x84,0x84,0x85,0x85,0x86,0x86,
        0x87,0x88,0x88,0x89,0x89,0x8A,0x8A,0x8B,0x8C,0x8C,0x8D,0x8D,0x8E,0x8F,0x8F,0x90,
        0x90,0x91,0x92,0x92,0x93,0x94,0x94,0x95,0x95,0x96,0x97,0x97,0x98,0x99,0x99,0x9A,
        0x9B,0x9B,0x9C,0x9D,0x9D,0x9E,0x9F,0xA0,0xA0,0xA1,0xA2,0xA2,0xA3,0xA4,0xA5,0xA5,
        0xA6,0xA7,0xA7,0xA8,0xA9,0xAA,0xAA,0xAB,0xAC,0xAD,0xAE,0xAE,0xAF,0xB0,0xB1,0xB1,
        0xB2,0xB3,0xB4,0xB5,0xB6,0xB6,0xB7,0xB8,0xB9,0xBA,0xBA,0xBB,0xBC,0xBD,0xBE,0xBF,
        0xC0,0xC1,0xC1,0xC2,0xC3,0xC4,0xC5,0xC6,0xC7,0xC8,0xC9,0xC9,0xCA,0xCB,0xCC,0xCD,
        0xCE,0xCF,0xD0,0xD1,0xD2,0xD3,0xD4,0xD5,0xD6,0xD7,0xD8,0xD9,0xDA,0xDB,0xDC,0xDD,
        0xDE,0xDF,0xE0,0xE1,0xE2,0xE3,0xE4,0xE5,0xE6,0xE7,0xE8,0xE9,0xEA,0xEB,0xED,0xEE,
        0xEF,0xF0,0xF1,0xF2,0xF3,0xF4,0xF5,0xF7,0xF8,0xF9,0xFA,0xFB,0xFC,0xFD,0xFF,0xFF,
    ];

    private static readonly byte[] ScaleTable1 =
    [
        0x0E,0x0E,0x0E,0x0E,0x0E,0x0E,0x0D,0x0D,0x0D,0x0D,0x0D,0x0D,0x0C,0x0C,0x0C,0x0C,
        0x0C,0x0C,0x0B,0x0B,0x0B,0x0B,0x0B,0x0B,0x0A,0x0A,0x0A,0x0A,0x0A,0x0A,0x0A,0x09,
        0x09,0x09,0x09,0x09,0x09,0x08,0x08,0x08,0x08,0x08,0x08,0x07,0x06,0x06,0x05,0x04,
        0x04,0x04,0x03,0x03,0x03,0x02,0x02,0x02,0x02,0x00,0x00,0x00,0x00,0x00,0x00,0x00,
    ];

    private static readonly float[] Decode1Value =
    [
        1.588383e-7f, 2.116414e-7f, 2.819978e-7f, 3.757431e-7f, 5.006523e-7f, 6.670855e-7f, 8.888464e-7f, 1.184328e-6f,
        1.578037e-6f, 2.102628e-6f, 2.80161e-6f, 3.732956e-6f, 4.973912e-6f, 6.627403e-6f, 8.830567e-6f, 1.176613e-5f,
        1.567758e-5f, 2.088932e-5f, 2.783361e-5f, 3.708641e-5f, 4.941514e-5f, 6.584233e-5f, 8.773047e-5f, 0.0001168949f,
        0.0001557546f, 0.0002075325f, 0.0002765231f, 0.0003684484f, 0.0004909326f, 0.0006541346f, 0.0008715902f, 0.001161335f,
        0.001547401f, 0.002061807f, 0.002747219f, 0.003660484f, 0.004877347f, 0.006498737f, 0.008659128f, 0.0115377f,
        0.01537321f, 0.02048377f, 0.02729324f, 0.0363664f, 0.04845578f, 0.06456406f, 0.08602725f, 0.1146255f,
        0.1527307f, 0.2035034f, 0.2711546f, 0.3612952f, 0.4814015f, 0.641435f, 0.8546689f, 1.138789f,
        1.517359f, 2.021779f, 2.693884f, 3.589418f, 4.782658f, 6.372569f, 8.491017f, 11.31371f,
    ];

    private static readonly float[] Decode1Scale =
    [
        0, 2.0f / 3, 2.0f / 5, 2.0f / 7, 2.0f / 9, 2.0f / 11, 2.0f / 13, 2.0f / 15,
        2.0f / 31, 2.0f / 63, 2.0f / 127, 2.0f / 255, 2.0f / 511, 2.0f / 1023, 2.0f / 2047, 2.0f / 4095,
    ];

    private static readonly byte[] Decode2Table1 = [0, 2, 3, 3, 4, 4, 4, 4, 5, 6, 7, 8, 9, 10, 11, 12];

    private static readonly byte[] Decode2Table2 =
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        1, 1, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        2, 2, 2, 2, 2, 2, 3, 3, 0, 0, 0, 0, 0, 0, 0, 0,
        2, 2, 3, 3, 3, 3, 3, 3, 0, 0, 0, 0, 0, 0, 0, 0,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 4, 4,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 4, 4, 4, 4, 4, 4,
        3, 3, 3, 3, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4,
        3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4,
    ];

    private static readonly float[] Decode2Table3 =
    [
        0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,
        0,  0,  1, -1,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,
        0,  0,  1,  1, -1, -1,  2, -2,  0,  0,  0,  0,  0,  0,  0,  0,
        0,  0,  1, -1,  2, -2,  3, -3,  0,  0,  0,  0,  0,  0,  0,  0,
        0,  0,  1,  1, -1, -1,  2,  2, -2, -2,  3,  3, -3, -3,  4, -4,
        0,  0,  1,  1, -1, -1,  2,  2, -2, -2,  3, -3,  4, -4,  5, -5,
        0,  0,  1,  1, -1, -1,  2, -2,  3, -3,  4, -4,  5, -5,  6, -6,
        0,  0,  1, -1,  2, -2,  3, -3,  4, -4,  5, -5,  6, -6,  7, -7,
    ];

    private static readonly float[] Decode3Table =
    [
        1, 1.332433f, 1.775376f, 2.365569f, 3.151962f, 4.199776f, 5.595919f, 7.456184f,
        9.934862f, 13.23753f, 17.63812f, 23.50161f, 31.31431f, 41.72420f, 55.59468f, 74.07616f,
        98.70149f, 131.5131f, 175.2323f, 233.4852f, 311.1033f, 414.5242f, 552.3255f, 735.9365f,
        980.5858f, 1306.564f, 1740.909f, 2319.644f, 3090.769f, 4118.241f, 5487.278f, 7311.428f,
        9741.984f, 12980.54f, 17295.69f, 23045.34f, 30706.36f, 40914.16f, 54515.36f, 72638.03f,
        96785.28f, 128959.9f, 171830.3f, 228952.3f, 305063.5f, 406476.5f, 541602.6f, 721648.9f,
        961548.4f, 1281198f, 1707111f, 2274610f, 3030764f, 4038288f, 5380747f, 7169482f,
        9552851f, 1.272853e+7f, 1.695991e+7f, 2.259793e+7f, 3.011022e+7f, 4.011984e+7f, 5.345698e+7f, 0,
    ];

    private static readonly float[] Decode4Table =
    [
        2.0f, 1.857143f, 1.714286f, 1.571429f, 1.428571f, 1.285714f, 1.142857f, 1,
        0.8571429f, 0.7142857f, 0.5714286f, 0.4285714f, 0.2857143f, 0.1428571f, 0, 0,
        0, 1.870663e-8f, 2.492532e-8f, 3.321131e-8f, 4.425183e-8f, 5.896258e-8f, 7.856367e-8f, 1.046808e-7f,
        1.394801e-7f, 1.858478e-7f, 2.476297e-7f, 3.299498e-7f, 4.396359e-7f, 5.857852e-7f, 7.805192e-7f, 1.039989e-6f,
        1.385715e-6f, 1.846372e-6f, 2.460167e-6f, 3.278006e-6f, 4.367722e-6f, 5.819695e-6f, 7.754351e-6f, 1.033215e-5f,
        1.376689e-5f, 1.834346e-5f, 2.444142e-5f, 3.256654e-5f, 4.339272e-5f, 5.781787e-5f, 7.703841e-5f, 0.0001026485f,
        0.0001367722f, 0.0001822397f, 0.0002428221f, 0.0003235441f, 0.0004311007f, 0.0005744126f, 0.000765366f, 0.001019799f,
        0.001358813f, 0.001810526f, 0.002412404f, 0.003214366f, 0.004282926f, 0.00570671f, 0.007603806f, 0.01013156f,
        0.01349962f, 0.01798733f, 0.02396691f, 0.03193429f, 0.04255028f, 0.05669538f, 0.07554277f, 0.1006556f,
        0.1341169f, 0.1787017f, 0.2381079f, 0.3172627f, 0.4227312f, 0.5632608f, 0.7505071f, 0,
    ];

    private static readonly float[,] Decode5Table1 =
    {
        {
            0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f,
            0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f,
            0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f,
            0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f,
            0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f,
            0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f,
            0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f,
            0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f, 0.08166019f,
        },
        {
            0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f,
            0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f,
            0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f,
            0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f,
            0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f,
            0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f,
            0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f,
            0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f, 0.9807853f, 0.8314696f,
        },
        {
            0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f, 0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f,
            0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f, 0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f,
            0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f, 0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f,
            0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f, 0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f,
            0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f, 0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f,
            0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f, 0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f,
            0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f, 0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f,
            0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f, 0.9951847f, 0.9569404f, 0.8819213f, 0.7730104f,
        },
        {
            0.9987954f, 0.9891765f, 0.9700313f, 0.9415441f, 0.9039893f, 0.8577286f, 0.8032075f, 0.7409511f,
            0.9987954f, 0.9891765f, 0.9700313f, 0.9415441f, 0.9039893f, 0.8577286f, 0.8032075f, 0.7409511f,
            0.9987954f, 0.9891765f, 0.9700313f, 0.9415441f, 0.9039893f, 0.8577286f, 0.8032075f, 0.7409511f,
            0.9987954f, 0.9891765f, 0.9700313f, 0.9415441f, 0.9039893f, 0.8577286f, 0.8032075f, 0.7409511f,
            0.9987954f, 0.9891765f, 0.9700313f, 0.9415441f, 0.9039893f, 0.8577286f, 0.8032075f, 0.7409511f,
            0.9987954f, 0.9891765f, 0.9700313f, 0.9415441f, 0.9039893f, 0.8577286f, 0.8032075f, 0.7409511f,
            0.9987954f, 0.9891765f, 0.9700313f, 0.9415441f, 0.9039893f, 0.8577286f, 0.8032075f, 0.7409511f,
            0.9987954f, 0.9891765f, 0.9700313f, 0.9415441f, 0.9039893f, 0.8577286f, 0.8032075f, 0.7409511f,
        },
        {
            0.9996988f, 0.9972904f, 0.9924796f, 0.9852777f, 0.9757021f, 0.9637761f, 0.9495282f, 0.9329928f,
            0.9142098f, 0.8932243f, 0.870087f, 0.8448536f, 0.8175848f, 0.7883464f, 0.7572088f, 0.7242471f,
            0.9996988f, 0.9972904f, 0.9924796f, 0.9852777f, 0.9757021f, 0.9637761f, 0.9495282f, 0.9329928f,
            0.9142098f, 0.8932243f, 0.870087f, 0.8448536f, 0.8175848f, 0.7883464f, 0.7572088f, 0.7242471f,
            0.9996988f, 0.9972904f, 0.9924796f, 0.9852777f, 0.9757021f, 0.9637761f, 0.9495282f, 0.9329928f,
            0.9142098f, 0.8932243f, 0.870087f, 0.8448536f, 0.8175848f, 0.7883464f, 0.7572088f, 0.7242471f,
            0.9996988f, 0.9972904f, 0.9924796f, 0.9852777f, 0.9757021f, 0.9637761f, 0.9495282f, 0.9329928f,
            0.9142098f, 0.8932243f, 0.870087f, 0.8448536f, 0.8175848f, 0.7883464f, 0.7572088f, 0.7242471f,
        },
        {
            0.9999247f, 0.9993224f, 0.9981181f, 0.9963126f, 0.993907f, 0.9909027f, 0.9873014f, 0.9831055f,
            0.9783174f, 0.97294f, 0.9669765f, 0.9604305f, 0.953306f, 0.9456073f, 0.937339f, 0.9285061f,
            0.9191139f, 0.909168f, 0.8986745f, 0.8876396f, 0.8760701f, 0.8639728f, 0.8513552f, 0.8382247f,
            0.8245893f, 0.8104572f, 0.7958369f, 0.7807372f, 0.7651672f, 0.7491364f, 0.7326543f, 0.7157308f,
            0.9999247f, 0.9993224f, 0.9981181f, 0.9963126f, 0.993907f, 0.9909027f, 0.9873014f, 0.9831055f,
            0.9783174f, 0.97294f, 0.9669765f, 0.9604305f, 0.953306f, 0.9456073f, 0.937339f, 0.9285061f,
            0.9191139f, 0.909168f, 0.8986745f, 0.8876396f, 0.8760701f, 0.8639728f, 0.8513552f, 0.8382247f,
            0.8245893f, 0.8104572f, 0.7958369f, 0.7807372f, 0.7651672f, 0.7491364f, 0.7326543f, 0.7157308f,
        },
        {
            0.9999812f, 0.9998306f, 0.9995294f, 0.9990777f, 0.9984756f, 0.997723f, 0.9968203f, 0.9957674f,
            0.9945646f, 0.9932119f, 0.9917098f, 0.9900582f, 0.9882576f, 0.9863081f, 0.9842101f, 0.9819639f,
            0.9795698f, 0.9770281f, 0.9743394f, 0.9715039f, 0.9685221f, 0.9653944f, 0.9621214f, 0.9587035f,
            0.9551412f, 0.951435f, 0.9475856f, 0.9435934f, 0.9394592f, 0.9351835f, 0.9307669f, 0.9262102f,
            0.921514f, 0.9166791f, 0.911706f, 0.9065957f, 0.9013488f, 0.8959662f, 0.8904487f, 0.8847971f,
            0.8790122f, 0.873095f, 0.8670462f, 0.860867f, 0.854558f, 0.8481203f, 0.841555f, 0.8348629f,
            0.8280451f, 0.8211025f, 0.8140363f, 0.8068476f, 0.7995372f, 0.7921066f, 0.7845566f, 0.7768885f,
            0.7691033f, 0.7612024f, 0.7531868f, 0.7450578f, 0.7368166f, 0.7284644f, 0.7200025f, 0.7114322f,
        },
    };

    private static readonly float[,] Decode5Table2 =
    {
        {
            -0.03382476f,  0.03382476f,  0.03382476f, -0.03382476f,  0.03382476f, -0.03382476f, -0.03382476f,  0.03382476f,
             0.03382476f, -0.03382476f, -0.03382476f,  0.03382476f, -0.03382476f,  0.03382476f,  0.03382476f, -0.03382476f,
             0.03382476f, -0.03382476f, -0.03382476f,  0.03382476f, -0.03382476f,  0.03382476f,  0.03382476f, -0.03382476f,
            -0.03382476f,  0.03382476f,  0.03382476f, -0.03382476f,  0.03382476f, -0.03382476f, -0.03382476f,  0.03382476f,
             0.03382476f, -0.03382476f, -0.03382476f,  0.03382476f, -0.03382476f,  0.03382476f,  0.03382476f, -0.03382476f,
            -0.03382476f,  0.03382476f,  0.03382476f, -0.03382476f,  0.03382476f, -0.03382476f, -0.03382476f,  0.03382476f,
            -0.03382476f,  0.03382476f,  0.03382476f, -0.03382476f,  0.03382476f, -0.03382476f, -0.03382476f,  0.03382476f,
             0.03382476f, -0.03382476f, -0.03382476f,  0.03382476f, -0.03382476f,  0.03382476f,  0.03382476f, -0.03382476f,
        },
        {
            -0.1950903f, -0.5555702f,  0.1950903f,  0.5555702f,  0.1950903f,  0.5555702f, -0.1950903f, -0.5555702f,
             0.1950903f,  0.5555702f, -0.1950903f, -0.5555702f, -0.1950903f, -0.5555702f,  0.1950903f,  0.5555702f,
             0.1950903f,  0.5555702f, -0.1950903f, -0.5555702f, -0.1950903f, -0.5555702f,  0.1950903f,  0.5555702f,
            -0.1950903f, -0.5555702f,  0.1950903f,  0.5555702f,  0.1950903f,  0.5555702f, -0.1950903f, -0.5555702f,
             0.1950903f,  0.5555702f, -0.1950903f, -0.5555702f, -0.1950903f, -0.5555702f,  0.1950903f,  0.5555702f,
            -0.1950903f, -0.5555702f,  0.1950903f,  0.5555702f,  0.1950903f,  0.5555702f, -0.1950903f, -0.5555702f,
            -0.1950903f, -0.5555702f,  0.1950903f,  0.5555702f,  0.1950903f,  0.5555702f, -0.1950903f, -0.5555702f,
             0.1950903f,  0.5555702f, -0.1950903f, -0.5555702f, -0.1950903f, -0.5555702f,  0.1950903f,  0.5555702f,
        },
        {
            -0.09801714f, -0.2902847f, -0.4713967f, -0.6343933f,  0.09801714f,  0.2902847f,  0.4713967f,  0.6343933f,
             0.09801714f,  0.2902847f,  0.4713967f,  0.6343933f, -0.09801714f, -0.2902847f, -0.4713967f, -0.6343933f,
             0.09801714f,  0.2902847f,  0.4713967f,  0.6343933f, -0.09801714f, -0.2902847f, -0.4713967f, -0.6343933f,
            -0.09801714f, -0.2902847f, -0.4713967f, -0.6343933f,  0.09801714f,  0.2902847f,  0.4713967f,  0.6343933f,
             0.09801714f,  0.2902847f,  0.4713967f,  0.6343933f, -0.09801714f, -0.2902847f, -0.4713967f, -0.6343933f,
            -0.09801714f, -0.2902847f, -0.4713967f, -0.6343933f,  0.09801714f,  0.2902847f,  0.4713967f,  0.6343933f,
            -0.09801714f, -0.2902847f, -0.4713967f, -0.6343933f,  0.09801714f,  0.2902847f,  0.4713967f,  0.6343933f,
             0.09801714f,  0.2902847f,  0.4713967f,  0.6343933f, -0.09801714f, -0.2902847f, -0.4713967f, -0.6343933f,
        },
        {
            -0.04906768f, -0.1467305f, -0.2429802f, -0.3368899f, -0.4275551f, -0.5141028f, -0.5956993f, -0.671559f,
             0.04906768f,  0.1467305f,  0.2429802f,  0.3368899f,  0.4275551f,  0.5141028f,  0.5956993f,  0.671559f,
             0.04906768f,  0.1467305f,  0.2429802f,  0.3368899f,  0.4275551f,  0.5141028f,  0.5956993f,  0.671559f,
            -0.04906768f, -0.1467305f, -0.2429802f, -0.3368899f, -0.4275551f, -0.5141028f, -0.5956993f, -0.671559f,
             0.04906768f,  0.1467305f,  0.2429802f,  0.3368899f,  0.4275551f,  0.5141028f,  0.5956993f,  0.671559f,
            -0.04906768f, -0.1467305f, -0.2429802f, -0.3368899f, -0.4275551f, -0.5141028f, -0.5956993f, -0.671559f,
            -0.04906768f, -0.1467305f, -0.2429802f, -0.3368899f, -0.4275551f, -0.5141028f, -0.5956993f, -0.671559f,
             0.04906768f,  0.1467305f,  0.2429802f,  0.3368899f,  0.4275551f,  0.5141028f,  0.5956993f,  0.671559f,
        },
        {
            -0.02454123f, -0.07356457f, -0.1224107f, -0.1709619f, -0.2191012f, -0.2667128f, -0.3136818f, -0.3598951f,
            -0.4052413f, -0.4496113f, -0.4928982f, -0.5349976f, -0.5758082f, -0.6152316f, -0.6531729f, -0.6895406f,
             0.02454123f,  0.07356457f,  0.1224107f,  0.1709619f,  0.2191012f,  0.2667128f,  0.3136818f,  0.3598951f,
             0.4052413f,  0.4496113f,  0.4928982f,  0.5349976f,  0.5758082f,  0.6152316f,  0.6531729f,  0.6895406f,
             0.02454123f,  0.07356457f,  0.1224107f,  0.1709619f,  0.2191012f,  0.2667128f,  0.3136818f,  0.3598951f,
             0.4052413f,  0.4496113f,  0.4928982f,  0.5349976f,  0.5758082f,  0.6152316f,  0.6531729f,  0.6895406f,
            -0.02454123f, -0.07356457f, -0.1224107f, -0.1709619f, -0.2191012f, -0.2667128f, -0.3136818f, -0.3598951f,
            -0.4052413f, -0.4496113f, -0.4928982f, -0.5349976f, -0.5758082f, -0.6152316f, -0.6531729f, -0.6895406f,
        },
        {
            -0.01227154f,-0.03680722f, -0.06132074f,-0.08579731f, -0.1102222f, -0.1345807f, -0.1588582f, -0.1830399f,
            -0.2071114f, -0.2310581f, -0.2548656f, -0.2785197f, -0.3020059f, -0.3253103f, -0.3484187f, -0.3713172f,
            -0.393992f, -0.4164295f, -0.4386162f, -0.4605387f, -0.4821838f, -0.5035384f, -0.5245897f, -0.545325f,
            -0.5657318f, -0.5857978f, -0.6055111f, -0.6248595f, -0.6438316f, -0.6624158f, -0.680601f, -0.6983762f,
             0.01227154f,  0.03680722f,  0.06132074f,  0.08579731f,  0.1102222f,  0.1345807f,  0.1588582f,  0.1830399f,
             0.2071114f,  0.2310581f,  0.2548656f,  0.2785197f,  0.3020059f,  0.3253103f,  0.3484187f,  0.3713172f,
             0.393992f,  0.4164295f,  0.4386162f,  0.4605387f,  0.4821838f,  0.5035384f,  0.5245897f,  0.545325f,
             0.5657318f,  0.5857978f,  0.6055111f,  0.6248595f,  0.6438316f,  0.6624158f,  0.680601f,  0.6983762f,
        },
        {
            -0.006135885f, -0.01840673f, -0.0306748f, -0.04293826f, -0.05519525f, -0.06744392f, -0.07968244f, -0.09190895f,
            -0.1041216f, -0.1163186f, -0.1284981f, -0.1406582f, -0.1527972f, -0.1649131f, -0.1770042f, -0.1890687f,
            -0.2011046f, -0.2131103f, -0.2250839f, -0.2370236f, -0.2489276f, -0.2607941f, -0.2726214f, -0.2844075f,
            -0.2961509f, -0.3078496f, -0.319502f, -0.3311063f, -0.3426607f, -0.3541635f, -0.365613f, -0.3770074f,
            -0.388345f, -0.3996242f, -0.4108432f, -0.4220003f, -0.4330938f, -0.4441221f, -0.4550836f, -0.4659765f,
            -0.4767992f, -0.4875502f, -0.4982277f, -0.5088301f, -0.519356f, -0.5298036f, -0.5401714f, -0.550458f,
            -0.5606616f, -0.5707808f, -0.5808139f, -0.5907597f, -0.6006165f, -0.6103828f, -0.6200572f, -0.6296383f,
            -0.6391245f, -0.6485144f, -0.6578067f, -0.6669999f, -0.6760927f, -0.6850837f, -0.6939715f, -0.7027547f,
        },
    };

    private static readonly float[] Decode5Table3 =
    [
        0.0006905338f, 0.001976235f, 0.003673865f, 0.00572424f, 0.008096703f, 0.01077318f, 0.01374252f, 0.01699786f,
        0.02053526f, 0.0243529f, 0.02845052f, 0.03282909f, 0.03749062f, 0.0424379f, 0.04767443f, 0.0532043f,
        0.05903211f, 0.06516288f, 0.07160201f, 0.07835522f, 0.08542849f, 0.09282802f, 0.1005602f, 0.1086314f,
        0.1170481f, 0.125817f, 0.1349443f, 0.1444365f, 0.1542995f, 0.1645391f, 0.1751607f, 0.1861692f,
        0.1975687f, 0.209363f, 0.2215546f, 0.2341454f, 0.247136f, 0.2605258f, 0.2743127f, 0.2884932f,
        0.3030619f, 0.3180117f, 0.3333333f, 0.3490153f, 0.3650438f, 0.3814027f, 0.3980731f, 0.4150335f,
        0.4322598f, 0.449725f, 0.4673996f, 0.4852512f, 0.5032449f, 0.5213438f, 0.5395085f, 0.5576978f,
        0.5758689f, 0.593978f, 0.6119806f, 0.6298314f, 0.647486f, 0.6649002f, 0.6820312f, 0.6988376f,
        -0.7152804f, -0.7313231f, -0.7469321f, -0.7620773f, -0.7767318f, -0.7908728f, -0.8044813f, -0.817542f,
        -0.8300441f, -0.8419802f, -0.8533467f, -0.8641438f, -0.8743748f, -0.8840462f, -0.8931671f, -0.9017491f,
        -0.9098061f, -0.9173537f, -0.924409f, -0.9309903f, -0.937117f, -0.942809f, -0.9480868f, -0.9529709f,
        -0.9574819f, -0.9616405f, -0.9654669f, -0.9689808f, -0.9722016f, -0.975148f, -0.977838f, -0.980289f,
        -0.9825177f, -0.9845399f, -0.9863706f, -0.9880241f, -0.9895141f, -0.9908532f, -0.9920534f, -0.9931263f,
        -0.9940821f, -0.994931f, -0.9956822f, -0.9963443f, -0.9969255f, -0.9974333f, -0.9978746f, -0.9982561f,
        -0.9985837f, -0.9988629f, -0.9990991f, -0.999297f, -0.999461f, -0.9995952f, -0.9997034f, -0.9997891f,
        -0.9998555f, -0.9999056f, -0.9999419f, -0.9999672f, -0.9999836f, -0.9999933f, -0.999998f, -0.9999998f,
    ];

    private static readonly ushort[] CheckSumTable =
    [
        0x0000, 0x8005, 0x800F, 0x000A, 0x801B, 0x001E, 0x0014, 0x8011,
        0x8033, 0x0036, 0x003C, 0x8039, 0x0028, 0x802D, 0x8027, 0x0022,
        0x8063, 0x0066, 0x006C, 0x8069, 0x0078, 0x807D, 0x8077, 0x0072,
        0x0050, 0x8055, 0x805F, 0x005A, 0x804B, 0x004E, 0x0044, 0x8041,
        0x80C3, 0x00C6, 0x00CC, 0x80C9, 0x00D8, 0x80DD, 0x80D7, 0x00D2,
        0x00F0, 0x80F5, 0x80FF, 0x00FA, 0x80EB, 0x00EE, 0x00E4, 0x80E1,
        0x00A0, 0x80A5, 0x80AF, 0x00AA, 0x80BB, 0x00BE, 0x00B4, 0x80B1,
        0x8093, 0x0096, 0x009C, 0x8099, 0x0088, 0x808D, 0x8087, 0x0082,
        0x8183, 0x0186, 0x018C, 0x8189, 0x0198, 0x819D, 0x8197, 0x0192,
        0x01B0, 0x81B5, 0x81BF, 0x01BA, 0x81AB, 0x01AE, 0x01A4, 0x81A1,
        0x01E0, 0x81E5, 0x81EF, 0x01EA, 0x81FB, 0x01FE, 0x01F4, 0x81F1,
        0x81D3, 0x01D6, 0x01DC, 0x81D9, 0x01C8, 0x81CD, 0x81C7, 0x01C2,
        0x0140, 0x8145, 0x814F, 0x014A, 0x815B, 0x015E, 0x0154, 0x8151,
        0x8173, 0x0176, 0x017C, 0x8179, 0x0168, 0x816D, 0x8167, 0x0162,
        0x8123, 0x0126, 0x012C, 0x8129, 0x0138, 0x813D, 0x8137, 0x0132,
        0x0110, 0x8115, 0x811F, 0x011A, 0x810B, 0x010E, 0x0104, 0x8101,
        0x8303, 0x0306, 0x030C, 0x8309, 0x0318, 0x831D, 0x8317, 0x0312,
        0x0330, 0x8335, 0x833F, 0x033A, 0x832B, 0x032E, 0x0324, 0x8321,
        0x0360, 0x8365, 0x836F, 0x036A, 0x837B, 0x037E, 0x0374, 0x8371,
        0x8353, 0x0356, 0x035C, 0x8359, 0x0348, 0x834D, 0x8347, 0x0342,
        0x03C0, 0x83C5, 0x83CF, 0x03CA, 0x83DB, 0x03DE, 0x03D4, 0x83D1,
        0x83F3, 0x03F6, 0x03FC, 0x83F9, 0x03E8, 0x83ED, 0x83E7, 0x03E2,
        0x83A3, 0x03A6, 0x03AC, 0x83A9, 0x03B8, 0x83BD, 0x83B7, 0x03B2,
        0x0390, 0x8395, 0x839F, 0x039A, 0x838B, 0x038E, 0x0384, 0x8381,
        0x0280, 0x8285, 0x828F, 0x028A, 0x829B, 0x029E, 0x0294, 0x8291,
        0x82B3, 0x02B6, 0x02BC, 0x82B9, 0x02A8, 0x82AD, 0x82A7, 0x02A2,
        0x82E3, 0x02E6, 0x02EC, 0x82E9, 0x02F8, 0x82FD, 0x82F7, 0x02F2,
        0x02D0, 0x82D5, 0x82DF, 0x02DA, 0x82CB, 0x02CE, 0x02C4, 0x82C1,
        0x8243, 0x0246, 0x024C, 0x8249, 0x0258, 0x825D, 0x8257, 0x0252,
        0x0270, 0x8275, 0x827F, 0x027A, 0x826B, 0x026E, 0x0264, 0x8261,
        0x0220, 0x8225, 0x822F, 0x022A, 0x823B, 0x023E, 0x0234, 0x8231,
        0x8213, 0x0216, 0x021C, 0x8219, 0x0208, 0x820D, 0x8207, 0x0202,
    ];
}
