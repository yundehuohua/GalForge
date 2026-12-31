using System.Buffers.Binary;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using NVorbis;

namespace GalForge.Engines.Modern;

/// <summary>
/// Decodes FMOD FSB5 audio banks found in Unity .resource files and standalone .fsb files.
/// FMOD Vorbis (codec 0x0F) is reconstructed into an Ogg stream with the bundled setup
/// codebooks and transcoded to 16-bit PCM WAV; uncompressed PCM 8/16/24/32-bit and
/// 32-bit float variants are wrapped as WAV directly.
/// </summary>
public sealed class Fsb5AudioDecoder : IAudioDecoder, IFormatProbeHints
{
    public const int CodecPcm8 = 0x01;
    public const int CodecPcm16 = 0x02;
    public const int CodecPcm24 = 0x03;
    public const int CodecPcm32 = 0x04;
    public const int CodecPcmFloat = 0x05;
    public const int CodecVorbis = 0x0F;

    private const int MinHeaderLength = 60;
    private const int MaxSampleHeaderBytes = 16 * 1024 * 1024;
    private const int MaxSubsongs = 1_000_000;
    private const int MaxChannels = 8;

    private static readonly int[] ChannelTable = [1, 2, 6, 8];
    private static readonly int[] RateTable =
        [4000, 8000, 11000, 11025, 16000, 22050, 24000, 32000, 44100, 48000, 96000];

    public string FormatId => "audio.fsb5";
    public string DisplayName => "FMOD FSB5 Audio";
    public string EngineFamily => "FMOD";
    public FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FSB5"u8) with { MinLength = MinHeaderLength };
    public IReadOnlyList<string> KnownExtensions => [".fsb"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < MinHeaderLength) return FormatProbeResult.NoMatch(FormatId);
            Span<byte> head = stackalloc byte[MinHeaderLength];
            if (source.ReadAt(0, head) != MinHeaderLength) return FormatProbeResult.NoMatch(FormatId);
            if (!head[..4].SequenceEqual("FSB5"u8)) return FormatProbeResult.NoMatch(FormatId);
            if (!TryParseBankHeader(head, source.Length, out var header)) return FormatProbeResult.NoMatch(FormatId);

            if (!IsSupportedCodec(header.Codec))
            {
                return new FormatProbeResult(
                    FormatId,
                    0.9,
                    [$"FSB5 v{header.Version} bank with unsupported codec 0x{header.Codec:X2}"],
                    VariantHint: $"codec-0x{header.Codec:X2}") { IsUnsupportedVariant = true };
            }

            return new FormatProbeResult(
                FormatId,
                0.97,
                [$"FSB5 v{header.Version} bank ({CodecName(header.Codec)}, {header.SubsongCount} sample(s))"],
                VariantHint: header.Codec == CodecVorbis ? "vorbis" : "pcm");
        }
        catch (Exception ex) when (BadInput(ex))
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (source.Length < MinHeaderLength)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "FSB5 bank is truncated.", virtualName);

            byte[] head = source.ReadBytesAt(0, MinHeaderLength);
            if (!head.AsSpan(0, 4).SequenceEqual("FSB5"u8))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid FSB5 signature.", virtualName);
            if (!TryParseBankHeader(head, source.Length, out var header))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "FSB5 header is malformed.", virtualName);
            if (!IsSupportedCodec(header.Codec))
            {
                return Result<DecodedAudio>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"FSB5 codec 0x{header.Codec:X2} is not supported.",
                    virtualName);
            }

            if (!TryParseFirstSample(source, header, out var sample, out long streamOffset, out long streamSize))
            {
                return Result<DecodedAudio>.Fail(
                    DiagnosticCode.MalformedData,
                    "FSB5 sample header is malformed or truncated.",
                    virtualName);
            }

            if (header.Codec == CodecVorbis)
            {
                return await DecodeVorbisAsync(
                    virtualName, source, header, sample, streamOffset, streamSize, context).ConfigureAwait(false);
            }

            return DecodePcm(virtualName, source, header, sample, streamOffset, streamSize, context);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticCode code = ex is Fsb5DecodeException fsb ? fsb.Code : DiagnosticCode.MalformedData;
            string message = ex is Fsb5DecodeException
                ? ex.Message
                : $"FSB5 audio could not be decoded: {ex.Message}";
            return Result<DecodedAudio>.Fail(code, message, virtualName);
        }
    }

    internal static bool TryParseBankHeader(
        ReadOnlySpan<byte> head, long sourceLength, out Fsb5BankHeader header)
    {
        header = default;
        if (head.Length < MinHeaderLength || !head[..4].SequenceEqual("FSB5"u8)) return false;

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(4, 4));
        uint subsongs = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(8, 4));
        uint sampleHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(12, 4));
        uint nameTableSize = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(16, 4));
        uint sampleDataSize = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(20, 4));
        uint codec = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(24, 4));

        if (version > 1) return false;
        if (subsongs == 0 || subsongs > MaxSubsongs) return false;
        if (sampleHeaderSize == 0 || sampleHeaderSize > MaxSampleHeaderBytes) return false;
        if (nameTableSize > MaxSampleHeaderBytes || sampleDataSize == 0) return false;

        int baseHeaderSize = version == 0 ? 0x40 : 0x3C;
        uint flags = version == 1 ? BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(32, 4)) : 0;

        long totalLength;
        try
        {
            totalLength = baseHeaderSize + (long)sampleHeaderSize + nameTableSize + sampleDataSize;
        }
        catch (OverflowException)
        {
            return false;
        }

        if (totalLength <= baseHeaderSize || totalLength > sourceLength) return false;

        header = new Fsb5BankHeader(
            (int)version,
            (int)subsongs,
            (int)sampleHeaderSize,
            nameTableSize,
            sampleDataSize,
            (int)codec,
            flags,
            baseHeaderSize);
        return true;
    }

    private static bool TryParseFirstSample(
        IBinarySource source,
        Fsb5BankHeader bank,
        out Fsb5Sample sample,
        out long streamOffset,
        out long streamSize)
    {
        sample = default;
        streamOffset = 0;
        streamSize = 0;

        byte[] headerBytes = source.ReadBytesAt(bank.BaseHeaderSize, bank.SampleHeaderSize);
        int pos = 0;
        long firstDataOffset = -1;
        long secondDataOffset = -1;

        for (int i = 0; i < bank.SubsongCount; i++)
        {
            if (!TryReadSample(headerBytes, ref pos, out var current)) return false;
            if (i == 0)
            {
                sample = current;
                firstDataOffset = current.DataOffset;
            }
            else if (i == 1)
            {
                secondDataOffset = current.DataOffset;
            }
        }

        if (firstDataOffset < 0 || sample.NumSamples <= 0) return false;
        if (sample.Channels is < 1 or > MaxChannels) return false;
        if (sample.SampleRate is < 4000 or > 384000) return false;

        if (bank.SubsongCount > 1)
        {
            if (secondDataOffset <= firstDataOffset) return false;
            streamSize = secondDataOffset - firstDataOffset;
        }
        else
        {
            streamSize = bank.DataSize - firstDataOffset;
        }

        if (streamSize <= 0) return false;
        streamOffset = bank.BaseHeaderSize + bank.SampleHeaderSize + bank.NameTableSize + firstDataOffset;
        return streamOffset >= 0 && streamOffset + streamSize <= source.Length;
    }

    private static bool TryReadSample(
        byte[] headerBytes,
        ref int pos,
        out Fsb5Sample sample)
    {
        sample = default;
        if (pos < 0 || pos + 8 > headerBytes.Length) return false;

        ulong mode = BinaryPrimitives.ReadUInt64LittleEndian(headerBytes.AsSpan(pos, 8));
        long numSamples = (long)((mode >> 34) & 0x3FFFFFFF);
        long dataOffset = (long)(((mode >> 7) & 0x07FFFFFF) << 5);
        int channels = ChannelTable[(int)((mode >> 5) & 0x03)];
        int rateCode = (int)((mode >> 1) & 0x0F);
        int sampleRate = rateCode < RateTable.Length ? RateTable[rateCode] : 0;
        uint setupId = 0;
        uint layers = 1;
        int headerSize = 8;

        if ((mode & 0x01) != 0)
        {
            while (true)
            {
                if (pos + headerSize + 4 > headerBytes.Length) return false;
                uint flag = BinaryPrimitives.ReadUInt32LittleEndian(headerBytesAsSpan(headerBytes, pos + headerSize));
                int type = (int)((flag >> 25) & 0x7F);
                int size = (int)((flag >> 1) & 0xFFFFFF);
                bool hasMore = (flag & 0x01) != 0;
                int valuePos = pos + headerSize + 4;
                if (valuePos + size > headerBytes.Length) return false;

                switch (type)
                {
                    case 0x01 when size >= 1:
                        channels = headerBytes[valuePos];
                        break;
                    case 0x02 when size >= 4:
                        sampleRate = BinaryPrimitives.ReadInt32LittleEndian(headerBytesAsSpan(headerBytes, valuePos));
                        break;
                    case 0x0B when size >= 4:
                        setupId = BinaryPrimitives.ReadUInt32LittleEndian(headerBytesAsSpan(headerBytes, valuePos));
                        break;
                    case 0x0E when size >= 4:
                        layers = BinaryPrimitives.ReadUInt32LittleEndian(headerBytesAsSpan(headerBytes, valuePos));
                        break;
                }

                headerSize += 4 + size;
                if (!hasMore) break;
            }
        }

        pos += headerSize;
        if (layers > 1)
        {
            long totalChannels = (long)channels * layers;
            if (totalChannels > MaxChannels) return false;
            channels = (int)totalChannels;
        }

        sample = new Fsb5Sample(numSamples, channels, sampleRate, setupId, dataOffset);
        return true;
    }

    private static ReadOnlySpan<byte> headerBytesAsSpan(byte[] bytes, int offset)
        => bytes.AsSpan(offset);

    private static Result<DecodedAudio> DecodePcm(
        string virtualName,
        IBinarySource source,
        Fsb5BankHeader bank,
        Fsb5Sample sample,
        long streamOffset,
        long streamSize,
        OperationContext context)
    {
        int bitsPerSample;
        int bytesPerSample;
        switch (bank.Codec)
        {
            case CodecPcm8:
                bitsPerSample = 8;
                bytesPerSample = 1;
                break;
            case CodecPcm16:
                bitsPerSample = 16;
                bytesPerSample = 2;
                break;
            case CodecPcm24:
                bitsPerSample = 24;
                bytesPerSample = 3;
                break;
            case CodecPcm32:
                bitsPerSample = 32;
                bytesPerSample = 4;
                break;
            case CodecPcmFloat:
                bitsPerSample = 32;
                bytesPerSample = 4;
                break;
            default:
                return Result<DecodedAudio>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"FSB5 codec 0x{bank.Codec:X2} is not supported.",
                    virtualName);
        }

        long blockAlign = (long)sample.Channels * bytesPerSample;
        long expectedBytes = sample.NumSamples * blockAlign;
        long dataLength = Math.Min(streamSize, expectedBytes);
        dataLength -= dataLength % blockAlign;
        if (dataLength <= 0)
        {
            return Result<DecodedAudio>.Fail(
                DiagnosticCode.MalformedData,
                "FSB5 PCM payload is empty or invalid.",
                virtualName);
        }

        long maxBytes = context.Limits.MaxMemoryCacheBytes;
        if (dataLength + 44 > maxBytes)
        {
            return Result<DecodedAudio>.Fail(
                DiagnosticCode.ResourceLimitExceeded,
                "Decoded FSB5 PCM audio exceeds the memory budget.",
                virtualName);
        }

        byte[] raw = ReadRange(source, streamOffset, dataLength, maxBytes);
        if (bank.Codec == CodecPcmFloat)
        {
            byte[] pcm16 = ConvertFloatToPcm16(raw, (bank.Flags & 0x01) != 0);
            byte[] wav = BuildWav(pcm16, sample.Channels, sample.SampleRate, 16, isFloat: false);
            return Result<DecodedAudio>.Ok(new DecodedAudio(
                wav, "wav", sample.SampleRate, sample.Channels, 16, ".wav"));
        }

        byte[] pcm;
        bool bigEndian = (bank.Flags & 0x01) != 0;
        if (bank.Codec == CodecPcm24)
        {
            pcm = ConvertPcm24ToPcm16(raw, bigEndian);
            bitsPerSample = 16;
        }
        else if (bank.Codec == CodecPcm32)
        {
            pcm = ConvertPcm32ToPcm16(raw, bigEndian);
            bitsPerSample = 16;
        }
        else if (bitsPerSample == 16 && bigEndian)
        {
            pcm = SwapBytes(raw, 2);
        }
        else
        {
            pcm = raw;
        }

        byte[] wavBytes = BuildWav(pcm, sample.Channels, sample.SampleRate, bitsPerSample, isFloat: false);
        return Result<DecodedAudio>.Ok(new DecodedAudio(
            wavBytes, "wav", sample.SampleRate, sample.Channels, bitsPerSample, ".wav"));
    }

    private static async ValueTask<Result<DecodedAudio>> DecodeVorbisAsync(
        string virtualName,
        IBinarySource source,
        Fsb5BankHeader bank,
        Fsb5Sample sample,
        long streamOffset,
        long streamSize,
        OperationContext context)
    {
        if (sample.SetupId == 0 ||
            !Fsb5VorbisCodebooks.TryGet(sample.SetupId, out byte[] setup))
        {
            return Result<DecodedAudio>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"FSB5 Vorbis setup codebook 0x{sample.SetupId:X8} is not bundled.",
                virtualName);
        }

        if (setup.Length < 8 || setup[0] != 0x05)
        {
            return Result<DecodedAudio>.Fail(
                DiagnosticCode.MalformedData,
                "FSB5 Vorbis setup packet is invalid.",
                virtualName);
        }

        long maxBytes = context.Limits.MaxMemoryCacheBytes;
        long decodedBytes;
        try
        {
            decodedBytes = checked(sample.NumSamples * sample.Channels * 2L);
        }
        catch (OverflowException)
        {
            return Result<DecodedAudio>.Fail(
                DiagnosticCode.ResourceLimitExceeded,
                "Decoded FSB5 Vorbis audio exceeds the memory budget.",
                virtualName);
        }

        if (decodedBytes <= 0 || decodedBytes + 44 > maxBytes)
        {
            return Result<DecodedAudio>.Fail(
                DiagnosticCode.ResourceLimitExceeded,
                "Decoded FSB5 Vorbis audio exceeds the memory budget.",
                virtualName);
        }

        byte[] stream = ReadRange(source, streamOffset, streamSize, maxBytes);
        List<(int Offset, int Length)> packets = ReadVorbisPackets(stream);
        if (packets.Count == 0)
        {
            return Result<DecodedAudio>.Fail(
                DiagnosticCode.MalformedData,
                "FSB5 Vorbis stream contains no audio packets.",
                virtualName);
        }

        return await Task.Run(
            () => DecodeVorbisCore(virtualName, stream, packets, setup, sample, context, maxBytes),
            context.CancellationToken).ConfigureAwait(false);
    }

    private static Result<DecodedAudio> DecodeVorbisCore(
        string virtualName,
        byte[] stream,
        List<(int Offset, int Length)> packets,
        byte[] setup,
        Fsb5Sample sample,
        OperationContext context,
        long maxBytes)
    {
        try
        {
            byte[] ogg = BuildVorbisOgg(
                stream,
                packets,
                setup,
                sample.Channels,
                sample.SampleRate,
                sample.NumSamples);
            byte[] wav = TranscodeOggToWav(
                ogg, sample, context.CancellationToken, maxBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(
                wav, "wav", sample.SampleRate, sample.Channels, 16, ".wav"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticCode code = ex is Fsb5DecodeException fsb ? fsb.Code : DiagnosticCode.MalformedData;
            string message = ex is Fsb5DecodeException
                ? ex.Message
                : $"FSB5 Vorbis audio could not be decoded: {ex.Message}";
            return Result<DecodedAudio>.Fail(code, message, virtualName);
        }
    }

    private static List<(int Offset, int Length)> ReadVorbisPackets(byte[] stream)
    {
        var packets = new List<(int Offset, int Length)>();
        int pos = 0;
        while (pos + 2 <= stream.Length)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(stream.AsSpan(pos, 2));
            pos += 2;
            if (length == 0 || length == 0xFFFF) break;
            if (pos + length > stream.Length) break;
            packets.Add((pos, length));
            pos += length;
            if (packets.Count > 1_000_000)
            {
                throw new Fsb5DecodeException(
                    DiagnosticCode.ResourceLimitExceeded,
                    "FSB5 Vorbis packet count exceeds the decode budget.");
            }
        }

        return packets;
    }

    internal static byte[] BuildVorbisOgg(
        byte[] stream,
        IReadOnlyList<(int Offset, int Length)> packets,
        byte[] setup,
        int channels,
        int sampleRate,
        long totalSamples)
    {
        byte[] ident = BuildIdentificationPacket(channels, sampleRate);
        byte[] comment = BuildCommentPacket();
        uint[] crcTable = OggCrc.Table;

        using var ogg = new MemoryStream();
        uint serial = 0x47414C46; // "GALF"
        int sequence = 0;

        WriteFixedPage(ogg, 0x02, 0, serial, sequence++, [ident], crcTable);
        WriteFixedPage(ogg, 0x00, 0, serial, sequence++, [comment, setup], crcTable);

        byte[] lacing = new byte[255];
        int lacingCount = 0;
        using var payload = new MemoryStream(64 * 1024);
        bool startsContinued = false;
        bool lastSegmentWas255 = false;
        long lastPageStart = -1;
        int lastPageLength = 0;

        void FlushPage(long granule, bool endOfStream)
        {
            if (lacingCount == 0) return;
            byte flags = (byte)((startsContinued ? 0x01 : 0x00) | (endOfStream ? 0x04 : 0x00));
            var (start, length) = WriteOggPage(
                ogg,
                flags,
                granule,
                serial,
                sequence++,
                lacing.AsSpan(0, lacingCount),
                payload.GetBuffer().AsSpan(0, (int)payload.Length),
                crcTable);
            lastPageStart = start;
            lastPageLength = length;
            lacingCount = 0;
            payload.SetLength(0);
            startsContinued = false;
        }

        foreach (var (offset, length) in packets)
        {
            int pos = offset;
            int remaining = length;
            while (true)
            {
                int segmentLength = Math.Min(255, remaining);
                if (lacingCount == 255)
                {
                    FlushPage(0, endOfStream: false);
                    startsContinued = lastSegmentWas255;
                }

                lacing[lacingCount++] = (byte)segmentLength;
                if (segmentLength > 0)
                {
                    payload.Write(stream, pos, segmentLength);
                    pos += segmentLength;
                    remaining -= segmentLength;
                }

                lastSegmentWas255 = segmentLength == 255;
                if (segmentLength < 255) break;
            }

            if (lacingCount >= 128 || payload.Length >= 48 * 1024)
            {
                FlushPage(0, endOfStream: false);
            }
        }

        if (lacingCount > 0)
        {
            FlushPage(totalSamples, endOfStream: true);
        }
        else if (lastPageStart >= 0)
        {
            FinalizeLastPage(ogg, lastPageStart, lastPageLength, totalSamples, crcTable);
        }

        return ogg.ToArray();
    }

    private static byte[] BuildIdentificationPacket(int channels, int sampleRate)
    {
        byte[] ident = new byte[30];
        ident[0] = 0x01;
        "vorbis"u8.CopyTo(ident.AsSpan(1));
        BinaryPrimitives.WriteUInt32LittleEndian(ident.AsSpan(7, 4), 0);
        ident[11] = (byte)channels;
        BinaryPrimitives.WriteUInt32LittleEndian(ident.AsSpan(12, 4), (uint)sampleRate);
        ident[28] = (11 << 4) | 8;
        ident[29] = 1;
        return ident;
    }

    private static byte[] BuildCommentPacket()
    {
        byte[] comment = new byte[25];
        comment[0] = 0x03;
        "vorbis"u8.CopyTo(comment.AsSpan(1));
        BinaryPrimitives.WriteUInt32LittleEndian(comment.AsSpan(7, 4), 9);
        "vgmstream"u8.CopyTo(comment.AsSpan(11));
        BinaryPrimitives.WriteUInt32LittleEndian(comment.AsSpan(20, 4), 0);
        comment[24] = 1;
        return comment;
    }

    private static void WriteFixedPage(
        Stream output,
        byte flags,
        long granule,
        uint serial,
        int sequence,
        IReadOnlyList<byte[]> packets,
        uint[] crcTable)
    {
        var lacing = new List<byte>(32);
        int dataLength = 0;
        foreach (byte[] packet in packets)
        {
            int remaining = packet.Length;
            while (remaining >= 255)
            {
                lacing.Add(255);
                remaining -= 255;
            }
            lacing.Add((byte)remaining);
            dataLength += packet.Length;
        }

        if (lacing.Count > 255)
        {
            throw new Fsb5DecodeException(
                DiagnosticCode.MalformedData,
                "FSB5 Vorbis header packet is too large for one Ogg page.");
        }

        byte[] page = new byte[27 + lacing.Count + dataLength];
        WriteOggHeader(page, flags, granule, serial, sequence, lacing.Count);
        lacing.CopyTo(page, 27);
        int dataPos = 27 + lacing.Count;
        foreach (byte[] packet in packets)
        {
            packet.CopyTo(page, dataPos);
            dataPos += packet.Length;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(
            page.AsSpan(22, 4), OggCrc.Compute(page, crcTable));
        output.Write(page, 0, page.Length);
    }

    private static (long Start, int Length) WriteOggPage(
        Stream output,
        byte flags,
        long granule,
        uint serial,
        int sequence,
        ReadOnlySpan<byte> lacing,
        ReadOnlySpan<byte> payload,
        uint[] crcTable)
    {
        byte[] page = new byte[27 + lacing.Length + payload.Length];
        WriteOggHeader(page, flags, granule, serial, sequence, lacing.Length);
        lacing.CopyTo(page.AsSpan(27));
        payload.CopyTo(page.AsSpan(27 + lacing.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(
            page.AsSpan(22, 4), OggCrc.Compute(page, crcTable));
        long start = output.Position;
        output.Write(page, 0, page.Length);
        return (start, page.Length);
    }

    private static void WriteOggHeader(
        Span<byte> page,
        byte flags,
        long granule,
        uint serial,
        int sequence,
        int segmentCount)
    {
        "OggS"u8.CopyTo(page[..4]);
        page[4] = 0;
        page[5] = flags;
        BinaryPrimitives.WriteUInt64LittleEndian(page.Slice(6, 8), (ulong)granule);
        BinaryPrimitives.WriteUInt32LittleEndian(page.Slice(14, 4), serial);
        BinaryPrimitives.WriteUInt32LittleEndian(page.Slice(18, 4), unchecked((uint)sequence));
        page[26] = (byte)segmentCount;
        page.Slice(22, 4).Clear();
    }

    private static void FinalizeLastPage(
        MemoryStream ogg,
        long start,
        int length,
        long granule,
        uint[] crcTable)
    {
        byte[] buffer = ogg.GetBuffer();
        int offset = (int)start;
        buffer[offset + 5] |= 0x04;
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(offset + 6, 8), (ulong)granule);
        buffer.AsSpan(offset + 22, 4).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(offset + 22, 4),
            OggCrc.Compute(buffer.AsSpan(offset, length), crcTable));
    }

    private static byte[] TranscodeOggToWav(
        byte[] ogg,
        Fsb5Sample sample,
        CancellationToken cancellationToken,
        long maxBytes)
    {
        using var oggStream = new MemoryStream(ogg, writable: false);
        using var reader = new VorbisReader(oggStream, closeOnDispose: false);
        int channels = reader.Channels;
        int sampleRate = reader.SampleRate;
        if (channels is < 1 or > MaxChannels || sampleRate is < 4000 or > 384000)
        {
            throw new Fsb5DecodeException(
                DiagnosticCode.MalformedData,
                "FSB5 Vorbis stream reported an invalid channel count or sample rate.");
        }

        long framesToWrite = sample.NumSamples;
        long pcmBytes;
        try
        {
            pcmBytes = checked(framesToWrite * channels * 2L);
        }
        catch (OverflowException)
        {
            throw new Fsb5DecodeException(
                DiagnosticCode.ResourceLimitExceeded,
                "Decoded FSB5 Vorbis audio exceeds the memory budget.");
        }

        if (pcmBytes <= 0 || pcmBytes + 44 > maxBytes)
        {
            throw new Fsb5DecodeException(
                DiagnosticCode.ResourceLimitExceeded,
                "Decoded FSB5 Vorbis audio exceeds the memory budget.");
        }

        using var wav = new MemoryStream((int)Math.Min(pcmBytes + 44, 8L * 1024 * 1024));
        wav.Write(new byte[44]);

        float[] samples = new float[4096 * channels];
        byte[] pcm16 = new byte[samples.Length * 2];
        long writtenFrames = 0;

        while (writtenFrames < framesToWrite)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = reader.ReadSamples(samples, 0, samples.Length);
            if (read <= 0) break;

            int availableFrames = read / channels;
            if (availableFrames <= 0) break;
            int frames = (int)Math.Min(availableFrames, framesToWrite - writtenFrames);
            int sampleCount = frames * channels;
            for (int i = 0; i < sampleCount; i++)
            {
                float value = samples[i];
                if (float.IsNaN(value)) value = 0f;
                int pcm = Math.Clamp((int)MathF.Round(value * 32767f), -32768, 32767);
                BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), (short)pcm);
            }

            wav.Write(pcm16, 0, sampleCount * 2);
            writtenFrames += frames;
        }

        if (writtenFrames == 0)
        {
            throw new Fsb5DecodeException(
                DiagnosticCode.MalformedData,
                "FSB5 Vorbis stream produced no decodable samples.");
        }

        long dataLength = writtenFrames * channels * 2;
        if (dataLength > int.MaxValue - 44)
        {
            throw new Fsb5DecodeException(
                DiagnosticCode.ResourceLimitExceeded,
                "Decoded FSB5 Vorbis audio exceeds the memory budget.");
        }

        byte[] result = wav.GetBuffer();
        int finalLength = (int)(44 + dataLength);
        WriteWavHeader(result.AsSpan(0, 44), (int)dataLength, channels, sampleRate, 16, isFloat: false);
        wav.SetLength(finalLength);
        return wav.ToArray();
    }

    private static byte[] ConvertFloatToPcm16(byte[] raw, bool bigEndian)
    {
        int sampleCount = raw.Length / 4;
        byte[] pcm16 = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            ReadOnlySpan<byte> bytes = raw.AsSpan(i * 4, 4);
            float value = bigEndian
                ? BinaryPrimitives.ReadSingleBigEndian(bytes)
                : BinaryPrimitives.ReadSingleLittleEndian(bytes);
            if (float.IsNaN(value)) value = 0f;
            int pcm = Math.Clamp((int)MathF.Round(value * 32767f), -32768, 32767);
            BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), (short)pcm);
        }

        return pcm16;
    }

    private static byte[] ConvertPcm24ToPcm16(byte[] raw, bool bigEndian)
    {
        int sampleCount = raw.Length / 3;
        byte[] pcm16 = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            int pos = i * 3;
            short value = bigEndian
                ? (short)((raw[pos] << 8) | raw[pos + 1])
                : (short)((raw[pos + 2] << 8) | raw[pos + 1]);
            BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), value);
        }

        return pcm16;
    }

    private static byte[] ConvertPcm32ToPcm16(byte[] raw, bool bigEndian)
    {
        int sampleCount = raw.Length / 4;
        byte[] pcm16 = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            int value = bigEndian
                ? BinaryPrimitives.ReadInt32BigEndian(raw.AsSpan(i * 4, 4))
                : BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(i * 4, 4));
            BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), (short)(value >> 16));
        }

        return pcm16;
    }

    private static byte[] SwapBytes(byte[] raw, int width)
    {
        int count = raw.Length / width;
        byte[] swapped = new byte[count * width];
        for (int i = 0; i < count; i++)
        {
            int src = i * width;
            int dst = src;
            for (int b = 0; b < width; b++)
            {
                swapped[dst + b] = raw[src + width - 1 - b];
            }
        }

        return swapped;
    }

    private static byte[] BuildWav(
        ReadOnlySpan<byte> pcm,
        int channels,
        int sampleRate,
        int bitsPerSample,
        bool isFloat)
    {
        int bytesPerSample = bitsPerSample / 8;
        int blockAlign = channels * bytesPerSample;
        int dataLength = pcm.Length - pcm.Length % blockAlign;
        byte[] wav = new byte[44 + dataLength];
        WriteWavHeader(wav.AsSpan(0, 44), dataLength, channels, sampleRate, bitsPerSample, isFloat);
        pcm[..dataLength].CopyTo(wav.AsSpan(44));
        return wav;
    }

    private static void WriteWavHeader(
        Span<byte> header,
        int dataLength,
        int channels,
        int sampleRate,
        int bitsPerSample,
        bool isFloat)
    {
        int blockAlign = channels * (bitsPerSample / 8);
        "RIFF"u8.CopyTo(header[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), 36 + dataLength);
        "WAVE"u8.CopyTo(header.Slice(8, 4));
        "fmt "u8.CopyTo(header.Slice(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(20, 2), (short)(isFloat ? 3 : 1));
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(22, 2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28, 4), sampleRate * blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(32, 2), (short)blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(34, 2), (short)bitsPerSample);
        "data"u8.CopyTo(header.Slice(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(40, 4), dataLength);
    }

    private static byte[] ReadRange(IBinarySource source, long offset, long length, long maxBytes)
    {
        if (length <= 0 || length > maxBytes || length > int.MaxValue)
        {
            throw new Fsb5DecodeException(
                DiagnosticCode.ResourceLimitExceeded,
                "FSB5 audio payload exceeds the decode budget.");
        }

        byte[] buffer = new byte[(int)length];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = source.ReadAt(offset + total, buffer.AsSpan(total));
            if (read <= 0)
            {
                throw new Fsb5DecodeException(
                    DiagnosticCode.MalformedData,
                    "FSB5 audio payload is truncated.");
            }
            total += read;
        }

        return buffer;
    }

    private static bool IsSupportedCodec(int codec)
        => codec is CodecPcm8 or CodecPcm16 or CodecPcm24 or CodecPcm32 or CodecPcmFloat or CodecVorbis;

    private static string CodecName(int codec) => codec switch
    {
        CodecPcm8 => "PCM8",
        CodecPcm16 => "PCM16",
        CodecPcm24 => "PCM24",
        CodecPcm32 => "PCM32",
        CodecPcmFloat => "PCMFloat",
        CodecVorbis => "Vorbis",
        _ => $"0x{codec:X2}"
    };

    private static bool BadInput(Exception ex)
        => ex is InvalidDataException or EndOfStreamException or IOException
            or ArgumentException or OverflowException or IndexOutOfRangeException;

    internal readonly record struct Fsb5BankHeader(
        int Version,
        int SubsongCount,
        int SampleHeaderSize,
        long NameTableSize,
        long DataSize,
        int Codec,
        uint Flags,
        int BaseHeaderSize);

    internal readonly record struct Fsb5Sample(
        long NumSamples,
        int Channels,
        int SampleRate,
        uint SetupId,
        long DataOffset);

    private sealed class Fsb5DecodeException(DiagnosticCode code, string message) : Exception(message)
    {
        public DiagnosticCode Code { get; } = code;
    }

    internal static class OggCrc
    {
        internal static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint value = i << 24;
                for (int bit = 0; bit < 8; bit++)
                {
                    value = (value & 0x80000000) != 0
                        ? (value << 1) ^ 0x04C11DB7
                        : value << 1;
                }
                table[i] = value;
            }

            return table;
        }

        internal static uint Compute(ReadOnlySpan<byte> data, uint[] table)
        {
            uint crc = 0;
            foreach (byte value in data)
            {
                byte index = (byte)(((crc >> 24) & 0xFF) ^ value);
                crc = (crc << 8) ^ table[index];
            }

            return crc;
        }
    }
}

internal static class Fsb5VorbisCodebooks
{
    private const string ResourceName = "GalForge.Fsb5VorbisCodebooks.bin";
    private static readonly Lazy<byte[]> Table = new(Load);

    internal static bool TryGet(uint setupId, out byte[] setup)
    {
        setup = [];
        byte[] data = Table.Value;
        if (data.Length < 12 || !data.AsSpan(0, 4).SequenceEqual("FSBC"u8)) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4)) != 1) return false;

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
        if (count == 0 || 12L + (long)count * 12 > data.Length) return false;

        for (int i = 0; i < count; i++)
        {
            int entry = 12 + i * 12;
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entry, 4));
            if (id != setupId) continue;
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entry + 4, 4));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entry + 8, 4));
            if (size == 0 || (long)offset + size > data.Length) return false;
            setup = data.AsSpan((int)offset, (int)size).ToArray();
            return true;
        }

        return false;
    }

    private static byte[] Load()
    {
        using Stream? stream = typeof(Fsb5VorbisCodebooks).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null) return [];
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
