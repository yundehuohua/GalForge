namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for RealLive engine .nwa audio streams (uncompressed PCM and delta/RLE levels 0..5),
/// emitting standard RIFF/WAVE PCM audio bytes.
/// </summary>
public sealed class RealLiveNwaAudioDecoder : IAudioDecoder
{
    private const int HeaderSize = 0x2C;
    private const int WavHeaderSize = 44;
    private const int BlockBufferSize = 4096;

    public string FormatId => "audio.reallive.nwa";
    public string DisplayName => "RealLive NWA Audio";
    public string EngineFamily => "RealLive";
    public IReadOnlyList<string> KnownExtensions => [".nwa"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".nwa", StringComparison.OrdinalIgnoreCase)
            || limits.MaxProbeBytes < HeaderSize
            || source.Length < HeaderSize)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }

        try
        {
            if (!TryParseHeader(source, limits, out NwaHeader header))
            {
                return FormatProbeResult.NoMatch(FormatId);
            }

            if (header.CompressionLevel >= 0)
            {
                long offsetProbeBytes = header.BlockCount == 1 ? 4L : 8L;
                if (limits.MaxProbeBytes < HeaderSize + offsetProbeBytes)
                {
                    return FormatProbeResult.NoMatch(FormatId);
                }

                long tableEnd = header.TableEnd;
                uint firstOffset = source.ReadUInt32LE(HeaderSize);
                uint lastOffset = header.BlockCount == 1
                    ? firstOffset
                    : source.ReadUInt32LE(HeaderSize + (header.BlockCount - 1L) * 4L);
                if (firstOffset < tableEnd || firstOffset >= source.Length
                    || lastOffset < firstOffset || lastOffset >= source.Length)
                {
                    return FormatProbeResult.NoMatch(FormatId);
                }
            }

            string hint = header.CompressionLevel < 0
                ? "pcm"
                : header.UseRunLength ? $"comp:{header.CompressionLevel}+rle" : $"comp:{header.CompressionLevel}";
            return new FormatProbeResult(
                FormatId,
                0.96,
                [$"RealLive NWA ({header.SampleRate}Hz {header.Channels}ch {header.BitsPerSample}bit, {hint})"],
                VariantHint: hint);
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
            if (!Path.GetExtension(virtualName).Equals(".nwa", StringComparison.OrdinalIgnoreCase))
            {
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Expected .nwa extension.", virtualName);
            }

            if (source.Length < HeaderSize || !TryParseHeader(source, context.Limits, out NwaHeader header))
            {
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid or unsupported NWA header.", virtualName);
            }

            int wavSize = Size(checked((long)WavHeaderSize + header.DataSize), context.Limits.MaxMemoryCacheBytes);
            byte[] wav = new byte[wavSize];
            WriteWavHeader(wav, header);

            if (header.CompressionLevel < 0)
            {
                await source.ReadExactlyAtAsync(HeaderSize, wav.AsMemory(WavHeaderSize, header.DataSize), context.CancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                DecodeCompressed(source, header, wav, context);
            }

            return Result<DecodedAudio>.Ok(new DecodedAudio(
                wav,
                "wav",
                SampleRate: checked((int)header.SampleRate),
                Channels: header.Channels,
                BitsPerSample: header.BitsPerSample,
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

    private static bool TryParseHeader(IBinarySource source, ResourceLimits limits, out NwaHeader header)
    {
        header = default;
        Span<byte> raw = stackalloc byte[HeaderSize];
        source.ReadExactlyAt(0, raw);

        ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(raw[0x00..]);
        ushort bps = BinaryPrimitives.ReadUInt16LittleEndian(raw[0x02..]);
        uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(raw[0x04..]);
        int compLevel = BinaryPrimitives.ReadInt32LittleEndian(raw[0x08..]);
        bool useRle = BinaryPrimitives.ReadInt32LittleEndian(raw[0x0C..]) != 0;
        int blockCount = BinaryPrimitives.ReadInt32LittleEndian(raw[0x10..]);
        int dataSize = BinaryPrimitives.ReadInt32LittleEndian(raw[0x14..]);
        int packedSize = BinaryPrimitives.ReadInt32LittleEndian(raw[0x18..]);
        int sampleCount = BinaryPrimitives.ReadInt32LittleEndian(raw[0x1C..]);
        int blockSize = BinaryPrimitives.ReadInt32LittleEndian(raw[0x20..]);
        int finalBlockSize = BinaryPrimitives.ReadInt32LittleEndian(raw[0x24..]);

        if (channels is not (1 or 2)
            || bps is not (8 or 16)
            || sampleRate is < 4000 or > 192000
            || compLevel is < -1 or > 5
            || dataSize <= 0)
        {
            return false;
        }

        int sampleBytes = bps / 8;
        int blockAlign = channels * sampleBytes;
        if (dataSize % blockAlign != 0)
        {
            return false;
        }

        if (compLevel == -1)
        {
            if (HeaderSize + (long)dataSize > source.Length)
            {
                return false;
            }

            if (sampleCount < 0 || (sampleCount > 0 && (long)sampleCount * sampleBytes != dataSize))
            {
                return false;
            }

            if (packedSize < 0)
            {
                return false;
            }

            header = new NwaHeader(channels, bps, sampleRate, compLevel, useRle, blockCount, dataSize, sampleCount, blockSize, finalBlockSize, HeaderSize);
            return true;
        }

        if (blockCount <= 0 || blockSize <= 0 || finalBlockSize < 0 || sampleCount <= 0)
        {
            return false;
        }

        if ((long)sampleCount * sampleBytes != dataSize)
        {
            return false;
        }

        long lastSamples = finalBlockSize > 0 ? finalBlockSize : blockSize;
        long totalSamples = checked((long)(blockCount - 1) * blockSize + lastSamples);
        if (totalSamples != sampleCount)
        {
            return false;
        }

        long tableBytes = checked((long)blockCount * 4L);
        if (tableBytes > limits.MaxIndexBytes)
        {
            return false;
        }

        long tableEnd = checked((long)HeaderSize + tableBytes);
        if (tableEnd >= source.Length)
        {
            return false;
        }

        if (packedSize > 0 && packedSize > source.Length)
        {
            return false;
        }

        header = new NwaHeader(channels, bps, sampleRate, compLevel, useRle, blockCount, dataSize, sampleCount, blockSize, finalBlockSize, tableEnd);
        return true;
    }

    private static void WriteWavHeader(byte[] wav, NwaHeader header)
    {
        int blockAlign = header.Channels * (header.BitsPerSample / 8);
        uint byteRate = checked(header.SampleRate * (uint)blockAlign);

        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(36 + header.DataSize)));
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));

        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), header.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), header.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), checked((ushort)blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), header.BitsPerSample);

        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), checked((uint)header.DataSize));
    }

    private static void DecodeCompressed(IBinarySource source, NwaHeader header, byte[] wav, OperationContext context)
    {
        const int OffsetChunkEntries = 4096;
        _ = Size(checked((long)header.BlockCount * 4L), context.Limits.MaxIndexBytes);

        int chunkCapacity = Math.Min(header.BlockCount, OffsetChunkEntries);
        byte[] offsetChunk = new byte[chunkCapacity * 4];
        CancellationToken ct = context.CancellationToken;
        int loadedChunkStart = -1;
        int loadedChunkCount = 0;

        int LoadOffsetChunk(int startIndex)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(header.BlockCount - startIndex, OffsetChunkEntries);
            source.ReadExactlyAt(HeaderSize + (long)startIndex * 4L, offsetChunk.AsSpan(0, count * 4));
            loadedChunkStart = startIndex;
            loadedChunkCount = count;
            return count;
        }

        uint ReadChunkOffset(int index)
        {
            if (index < loadedChunkStart || index >= loadedChunkStart + loadedChunkCount)
            {
                int chunkStart = (index / OffsetChunkEntries) * OffsetChunkEntries;
                LoadOffsetChunk(chunkStart);
            }

            return BinaryPrimitives.ReadUInt32LittleEndian(
                offsetChunk.AsSpan((index - loadedChunkStart) * 4, 4));
        }

        // Validate monotonic strictly-increasing block offsets in bounded chunks.
        long prev = header.TableEnd - 1;
        for (int start = 0; start < header.BlockCount; start += OffsetChunkEntries)
        {
            int count = LoadOffsetChunk(start);
            for (int j = 0; j < count; j++)
            {
                uint off = BinaryPrimitives.ReadUInt32LittleEndian(offsetChunk.AsSpan(j * 4, 4));
                Require(off >= header.TableEnd && off < source.Length && off > prev, "Invalid NWA block offset table.");
                prev = off;
            }
        }

        long currentOffset = ReadChunkOffset(0);
        byte[] blockBuf = new byte[BlockBufferSize];
        short[] samples = new short[2];
        int dst = WavHeaderSize;
        int sampleBytes = header.BitsPerSample / 8;

        for (int i = 0; i < header.BlockCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            long blockStart = currentOffset;
            long blockEnd;
            if (i + 1 < header.BlockCount)
            {
                currentOffset = ReadChunkOffset(i + 1);
                blockEnd = currentOffset;
            }
            else
            {
                blockEnd = source.Length;
            }

            int blockSamples = (i == header.BlockCount - 1 && header.FinalBlockSize > 0)
                ? header.FinalBlockSize
                : header.BlockSize;

            var reader = new BoundedBitReader(source, blockStart, blockEnd, blockBuf);
            for (int c = 0; c < header.Channels; c++)
            {
                samples[c] = header.BitsPerSample == 8
                    ? reader.ReadByte()
                    : reader.ReadInt16LE();
            }

            int channel = 0;
            int repeatCount = 0;
            for (int s = 0; s < blockSamples; s++)
            {
                if ((s & 0x3FF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }
                if (repeatCount == 0)
                {
                    int ctl = reader.ReadBits(3);
                    if (ctl == 7)
                    {
                        if (reader.ReadBits(1) == 1)
                        {
                            samples[channel] = 0;
                        }
                        else
                        {
                            int bits = 8;
                            int shift = 9;
                            if (header.CompressionLevel < 3)
                            {
                                bits -= header.CompressionLevel;
                                shift += header.CompressionLevel;
                            }

                            ApplyDelta(samples, channel, reader.ReadBits(bits), bits, shift);
                        }
                    }
                    else if (ctl != 0)
                    {
                        int bits;
                        int shift;
                        if (header.CompressionLevel < 3)
                        {
                            bits = 5 - header.CompressionLevel;
                            shift = 2 + ctl + header.CompressionLevel;
                        }
                        else
                        {
                            bits = 3 + header.CompressionLevel;
                            shift = 1 + ctl;
                        }

                        ApplyDelta(samples, channel, reader.ReadBits(bits), bits, shift);
                    }
                    else if (header.UseRunLength)
                    {
                        repeatCount = reader.ReadBits(1);
                        if (repeatCount == 1)
                        {
                            repeatCount = reader.ReadBits(2);
                            if (repeatCount == 3)
                            {
                                repeatCount = reader.ReadBits(8);
                            }
                        }
                    }
                }
                else
                {
                    repeatCount--;
                }

                Bounds(dst, sampleBytes, wav.Length);
                if (header.BitsPerSample == 8)
                {
                    wav[dst++] = unchecked((byte)samples[channel]);
                }
                else
                {
                    BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), samples[channel]);
                    dst += 2;
                }

                if (header.Channels == 2)
                {
                    channel ^= 1;
                }
            }
        }

        Require(dst == wav.Length, "Decoded NWA PCM length mismatch.");
    }

    private static void ApplyDelta(short[] samples, int channel, int value, int bits, int shift)
    {
        int signBit = 1 << (bits - 1);
        int mask = signBit - 1;
        short delta = unchecked((short)((value & mask) << shift));
        samples[channel] = (value & signBit) != 0
            ? unchecked((short)(samples[channel] - delta))
            : unchecked((short)(samples[channel] + delta));
    }

    private readonly record struct NwaHeader(
        ushort Channels,
        ushort BitsPerSample,
        uint SampleRate,
        int CompressionLevel,
        bool UseRunLength,
        int BlockCount,
        int DataSize,
        int SampleCount,
        int BlockSize,
        int FinalBlockSize,
        long TableEnd);

    private ref struct BoundedBitReader(IBinarySource source, long position, long end, byte[] buffer)
    {
        private long _pos = position;
        private readonly long _end = end;
        private int _bufPos;
        private int _bufLen;
        private uint _bitBuffer;
        private int _bitCount;

        public byte ReadByte()
        {
            if (_bufPos >= _bufLen)
            {
                Refill();
            }

            return buffer[_bufPos++];
        }

        public short ReadInt16LE()
        {
            byte lo = ReadByte();
            byte hi = ReadByte();
            return unchecked((short)(lo | (hi << 8)));
        }

        public int ReadBits(int count)
        {
            while (_bitCount < count)
            {
                _bitBuffer |= (uint)ReadByte() << _bitCount;
                _bitCount += 8;
            }

            int result = (int)(_bitBuffer & ((1u << count) - 1u));
            _bitBuffer >>= count;
            _bitCount -= count;
            return result;
        }

        private void Refill()
        {
            long remaining = _end - _pos;
            if (remaining <= 0)
            {
                throw new EndOfStreamException("Unexpected end of NWA compressed block.");
            }

            int toRead = (int)Math.Min(remaining, buffer.Length);
            source.ReadExactlyAt(_pos, buffer.AsSpan(0, toRead));
            _pos += toRead;
            _bufPos = 0;
            _bufLen = toRead;
        }
    }
}
