using System.Buffers.Binary;
using NAudio.Wave;

namespace GalForge.App.Audio;

/// <summary>
/// Clean-room decoder for common compressed RIFF/WAVE formats (MS-ADPCM, IMA/DVI ADPCM,
/// ITU-T G.711 A-law and mu-law) into 16-bit signed linear PCM so WasapiOut can play and
/// seek them in memory without temp files or external codecs.
/// </summary>
internal static class WavPcmDecoder
{
    private const ushort FormatMsAdpcm = 0x0002;
    private const ushort FormatALaw = 0x0006;
    private const ushort FormatMuLaw = 0x0007;
    private const ushort FormatImaAdpcm = 0x0011;

    private static readonly int[] MsAdaptationTable =
    [
        230, 230, 230, 230, 307, 409, 512, 614,
        768, 614, 512, 409, 307, 230, 230, 230
    ];

    private static readonly int[] ImaIndexTable =
    [
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8
    ];

    private static readonly int[] ImaStepTable =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230,
        253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963,
        1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327,
        3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487,
        12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    ];

    internal static bool IsDirectPlayableWaveFormat(WaveFormat format)
        => format.Encoding is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat
           && format.Channels > 0
           && format.SampleRate > 0
           && format.BitsPerSample is 8 or 16 or 24 or 32;

    internal static bool TryDecodeToPcm16(
        byte[] wavBytes,
        out byte[] pcmBytes,
        out WaveFormat pcmFormat,
        long maxOutputBytes = 256L * 1024 * 1024)
    {
        pcmBytes = [];
        pcmFormat = new WaveFormat();
        if (maxOutputBytes <= 0 || !TryParseChunks(wavBytes, out var fmt, out var data, out uint factFrames))
            return false;
        if (fmt.Length < 16 || data.Length == 0)
            return false;

        ushort formatTag = U16(fmt, 0);
        ushort channels = U16(fmt, 2);
        uint sampleRateU = U32(fmt, 4);
        ushort blockAlign = U16(fmt, 12);
        ushort bitsPerSample = U16(fmt, 14);
        if (sampleRateU == 0 || sampleRateU > int.MaxValue)
            return false;
        int sampleRate = (int)sampleRateU;

        return formatTag switch
        {
            FormatMsAdpcm => DecodeMsAdpcm(fmt, data, factFrames, channels, sampleRate, blockAlign, bitsPerSample, maxOutputBytes, out pcmBytes, out pcmFormat),
            FormatImaAdpcm => DecodeImaAdpcm(fmt, data, factFrames, channels, sampleRate, blockAlign, bitsPerSample, maxOutputBytes, out pcmBytes, out pcmFormat),
            FormatALaw => DecodeG711(data, channels, sampleRate, bitsPerSample, isALaw: true, maxOutputBytes, out pcmBytes, out pcmFormat),
            FormatMuLaw => DecodeG711(data, channels, sampleRate, bitsPerSample, isALaw: false, maxOutputBytes, out pcmBytes, out pcmFormat),
            _ => false
        };
    }

    internal static byte[] WrapPcm16AsWav(byte[] pcmBytes, WaveFormat pcmFormat, long maxOutputBytes)
    {
        long totalLength = checked(44L + pcmBytes.LongLength);
        if (totalLength > maxOutputBytes || pcmBytes.LongLength > uint.MaxValue - 36)
            throw new InvalidDataException($"Converted WAV exceeds limit ({maxOutputBytes} bytes).");

        byte[] wav = new byte[totalLength];
        Span<byte> header = wav.AsSpan(0, 44);
        "RIFF"u8.CopyTo(header[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), (uint)(36L + pcmBytes.LongLength));
        "WAVE"u8.CopyTo(header.Slice(8, 4));
        "fmt "u8.CopyTo(header.Slice(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(22, 2), (ushort)pcmFormat.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(24, 4), (uint)pcmFormat.SampleRate);
        ushort blockAlign = checked((ushort)(pcmFormat.Channels * 2));
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(28, 4), checked((uint)(pcmFormat.SampleRate * blockAlign)));
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(32, 2), blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(34, 2), 16);
        "data"u8.CopyTo(header.Slice(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(40, 4), (uint)pcmBytes.LongLength);
        pcmBytes.CopyTo(wav, 44);
        return wav;
    }

    private static bool TryParseChunks(
        byte[] wav,
        out ReadOnlySpan<byte> fmt,
        out ReadOnlySpan<byte> data,
        out uint factFrames)
    {
        fmt = default;
        data = default;
        factFrames = 0;

        if (wav.Length < 12) return false;
        ReadOnlySpan<byte> span = wav;
        if (!span[..4].SequenceEqual("RIFF"u8) || !span.Slice(8, 4).SequenceEqual("WAVE"u8))
            return false;

        bool hasFmt = false;
        bool hasData = false;
        int pos = 12;
        while (pos + 8 <= span.Length)
        {
            ReadOnlySpan<byte> id = span.Slice(pos, 4);
            uint chunkLenU = U32(span, pos + 4);
            int payloadPos = pos + 8;
            long avail = span.Length - payloadPos;
            int chunkLen = chunkLenU <= avail ? (int)chunkLenU : (int)avail;

            if (id.SequenceEqual("fmt "u8) && !hasFmt)
            {
                if (chunkLenU > avail) return false;
                fmt = span.Slice(payloadPos, chunkLen);
                hasFmt = true;
            }
            else if (id.SequenceEqual("fact"u8) && chunkLen >= 4 && factFrames == 0)
            {
                factFrames = U32(span, payloadPos);
            }
            else if (id.SequenceEqual("data"u8) && !hasData)
            {
                data = span.Slice(payloadPos, chunkLen);
                hasData = true;
            }

            if (chunkLenU > avail) break;
            long next = (long)payloadPos + chunkLenU + (chunkLenU & 1);
            if (next > span.Length) break;
            pos = (int)next;
        }

        return hasFmt && hasData;
    }

    private static bool DecodeMsAdpcm(
        ReadOnlySpan<byte> fmt,
        ReadOnlySpan<byte> data,
        uint factFrames,
        int channels,
        int sampleRate,
        int blockAlign,
        int bitsPerSample,
        long maxOutputBytes,
        out byte[] pcmBytes,
        out WaveFormat pcmFormat)
    {
        pcmBytes = [];
        pcmFormat = new WaveFormat();
        if (channels is not (1 or 2) || bitsPerSample != 4 || blockAlign < 7 * channels || fmt.Length < 22)
            return false;

        int samplesPerBlock = U16(fmt, 18);
        int numCoef = U16(fmt, 20);
        if (samplesPerBlock < 2 || numCoef < 1 || fmt.Length < 22 + numCoef * 4)
            return false;

        Span<short> coef1 = numCoef <= 64 ? stackalloc short[numCoef] : new short[numCoef];
        Span<short> coef2 = numCoef <= 64 ? stackalloc short[numCoef] : new short[numCoef];
        for (int i = 0; i < numCoef; i++)
        {
            coef1[i] = I16(fmt, 22 + i * 4);
            coef2[i] = I16(fmt, 24 + i * 4);
        }

        long upperFrames = ComputeMsAdpcmMaxFrames(data.Length, blockAlign, channels, samplesPerBlock);
        if (upperFrames <= 0) return false;
        long targetCapFrames = factFrames > 0 ? Math.Min(upperFrames, factFrames) : upperFrames;
        long maxBytes;
        try { maxBytes = checked(targetCapFrames * channels * 2); }
        catch (OverflowException) { return false; }
        if (maxBytes > maxOutputBytes || maxBytes > Array.MaxLength)
            return false;

        byte[] output = new byte[(int)maxBytes];
        int dst = 0;
        long framesWritten = 0;
        Span<int> pred = stackalloc int[2];
        Span<int> delta = stackalloc int[2];
        Span<int> s1 = stackalloc int[2];
        Span<int> s2 = stackalloc int[2];

        for (int blockOff = 0; blockOff < data.Length && framesWritten < targetCapFrames; blockOff += blockAlign)
        {
            int blockLen = Math.Min(blockAlign, data.Length - blockOff);
            if (blockLen < 7 * channels) break;

            int p = blockOff;
            for (int c = 0; c < channels; c++)
            {
                pred[c] = data[p++];
                if ((uint)pred[c] >= (uint)numCoef) return false;
            }
            for (int c = 0; c < channels; c++) { delta[c] = I16(data, p); p += 2; }
            for (int c = 0; c < channels; c++) { s1[c] = I16(data, p); p += 2; }
            for (int c = 0; c < channels; c++) { s2[c] = I16(data, p); p += 2; }

            for (int c = 0; c < channels && dst + 2 <= output.Length; c++, dst += 2)
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), (short)s2[c]);
            framesWritten++;
            if (framesWritten >= targetCapFrames) break;

            for (int c = 0; c < channels && dst + 2 <= output.Length; c++, dst += 2)
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), (short)s1[c]);
            framesWritten++;

            long nibblesNeeded = Math.Min(samplesPerBlock - 2L, targetCapFrames - framesWritten) * channels;
            long produced = 0;
            int blockEnd = blockOff + blockLen;
            while (p < blockEnd && produced < nibblesNeeded)
            {
                byte packed = data[p++];
                for (int shift = 4; shift >= 0 && produced < nibblesNeeded; shift -= 4)
                {
                    int c = channels == 1 ? 0 : (int)(produced & 1);
                    int nibble = (packed >> shift) & 0x0F;
                    int signedNibble = nibble >= 8 ? nibble - 16 : nibble;
                    // Windows MS-ADPCM uses arithmetic right shift (>> 8), not division toward zero.
                    int next = ((s1[c] * coef1[pred[c]] + s2[c] * coef2[pred[c]]) >> 8) + signedNibble * delta[c];
                    next = Math.Clamp(next, short.MinValue, short.MaxValue);
                    s2[c] = s1[c];
                    s1[c] = next;
                    delta[c] = Math.Max(16, (MsAdaptationTable[nibble] * delta[c]) >> 8);
                    BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), (short)next);
                    dst += 2;
                    produced++;
                }
            }

            framesWritten += produced / channels;
        }

        if (dst == 0) return false;
        int finalBytes = (int)(Math.Min(framesWritten, targetCapFrames) * channels * 2);
        pcmBytes = finalBytes == output.Length ? output : output[..finalBytes];
        pcmFormat = new WaveFormat(sampleRate, 16, channels);
        return true;
    }

    private static long ComputeMsAdpcmMaxFrames(int dataLength, int blockAlign, int channels, int samplesPerBlock)
    {
        long frames = 0;
        for (int off = 0; off < dataLength; off += blockAlign)
        {
            int blen = Math.Min(blockAlign, dataLength - off);
            if (blen < 7 * channels) break;
            long payloadNibbles = (long)(blen - 7 * channels) * 2;
            long blockFrames = 2 + Math.Min(samplesPerBlock - 2L, payloadNibbles / channels);
            frames = checked(frames + blockFrames);
        }
        return frames;
    }

    private static bool DecodeImaAdpcm(
        ReadOnlySpan<byte> fmt,
        ReadOnlySpan<byte> data,
        uint factFrames,
        int channels,
        int sampleRate,
        int blockAlign,
        int bitsPerSample,
        long maxOutputBytes,
        out byte[] pcmBytes,
        out WaveFormat pcmFormat)
    {
        pcmBytes = [];
        pcmFormat = new WaveFormat();
        if (channels is not (1 or 2) || bitsPerSample != 4 || blockAlign < 4 * channels)
            return false;

        int samplesPerBlock = fmt.Length >= 20 ? U16(fmt, 18) : 0;
        long upperFrames = ComputeImaAdpcmMaxFrames(data.Length, blockAlign, channels, samplesPerBlock);
        if (upperFrames <= 0) return false;
        long targetCapFrames = factFrames > 0 ? Math.Min(upperFrames, factFrames) : upperFrames;
        long maxBytes;
        try { maxBytes = checked(targetCapFrames * channels * 2); }
        catch (OverflowException) { return false; }
        if (maxBytes > maxOutputBytes || maxBytes > Array.MaxLength)
            return false;

        byte[] output = new byte[(int)maxBytes];
        int dst = 0;
        long framesWritten = 0;
        Span<int> predictor = stackalloc int[2];
        Span<int> stepIndex = stackalloc int[2];
        Span<short> leftBatch = stackalloc short[8];
        Span<short> rightBatch = stackalloc short[8];

        for (int blockOff = 0; blockOff < data.Length && framesWritten < targetCapFrames; blockOff += blockAlign)
        {
            int blockLen = Math.Min(blockAlign, data.Length - blockOff);
            if (blockLen < 4 * channels) break;

            int p = blockOff;
            for (int c = 0; c < channels; c++)
            {
                predictor[c] = I16(data, p);
                stepIndex[c] = Math.Clamp((int)data[p + 2], 0, 88);
                p += 4;
            }

            for (int c = 0; c < channels; c++, dst += 2)
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), (short)predictor[c]);
            framesWritten++;
            int blockFrames = 1;
            int blockFrameLimit = samplesPerBlock > 0 ? samplesPerBlock : int.MaxValue;
            int blockEnd = blockOff + blockLen;

            if (channels == 1)
            {
                while (p < blockEnd && blockFrames < blockFrameLimit && framesWritten < targetCapFrames)
                {
                    byte packed = data[p++];
                    for (int shift = 0; shift <= 4 && blockFrames < blockFrameLimit && framesWritten < targetCapFrames; shift += 4)
                    {
                        short sample = DecodeImaNibble((packed >> shift) & 0x0F, ref predictor[0], ref stepIndex[0]);
                        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), sample);
                        dst += 2;
                        blockFrames++;
                        framesWritten++;
                    }
                }
            }
            else
            {
                while (p + 8 <= blockEnd && blockFrames < blockFrameLimit && framesWritten < targetCapFrames)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        byte packed = data[p + i];
                        leftBatch[i * 2] = DecodeImaNibble(packed & 0x0F, ref predictor[0], ref stepIndex[0]);
                        leftBatch[i * 2 + 1] = DecodeImaNibble((packed >> 4) & 0x0F, ref predictor[0], ref stepIndex[0]);
                    }
                    for (int i = 0; i < 4; i++)
                    {
                        byte packed = data[p + 4 + i];
                        rightBatch[i * 2] = DecodeImaNibble(packed & 0x0F, ref predictor[1], ref stepIndex[1]);
                        rightBatch[i * 2 + 1] = DecodeImaNibble((packed >> 4) & 0x0F, ref predictor[1], ref stepIndex[1]);
                    }
                    p += 8;

                    for (int i = 0; i < 8 && blockFrames < blockFrameLimit && framesWritten < targetCapFrames; i++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), leftBatch[i]);
                        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst + 2, 2), rightBatch[i]);
                        dst += 4;
                        blockFrames++;
                        framesWritten++;
                    }
                }

                // Handle partial trailing stereo words safely when block length is not 8-byte aligned.
                int rem = blockEnd - p;
                if (rem >= 2 && rem < 8 && blockFrames < blockFrameLimit && framesWritten < targetCapFrames)
                {
                    int perChannel = rem / 2;
                    for (int i = 0; i < perChannel; i++)
                    {
                        byte packed = data[p + i];
                        leftBatch[i * 2] = DecodeImaNibble(packed & 0x0F, ref predictor[0], ref stepIndex[0]);
                        leftBatch[i * 2 + 1] = DecodeImaNibble((packed >> 4) & 0x0F, ref predictor[0], ref stepIndex[0]);
                    }
                    for (int i = 0; i < perChannel; i++)
                    {
                        byte packed = data[p + perChannel + i];
                        rightBatch[i * 2] = DecodeImaNibble(packed & 0x0F, ref predictor[1], ref stepIndex[1]);
                        rightBatch[i * 2 + 1] = DecodeImaNibble((packed >> 4) & 0x0F, ref predictor[1], ref stepIndex[1]);
                    }
                    for (int i = 0; i < perChannel * 2 && blockFrames < blockFrameLimit && framesWritten < targetCapFrames; i++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), leftBatch[i]);
                        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst + 2, 2), rightBatch[i]);
                        dst += 4;
                        blockFrames++;
                        framesWritten++;
                    }
                }
            }
        }

        if (dst == 0) return false;
        int finalBytes = (int)(Math.Min(framesWritten, targetCapFrames) * channels * 2);
        pcmBytes = finalBytes == output.Length ? output : output[..finalBytes];
        pcmFormat = new WaveFormat(sampleRate, 16, channels);
        return true;
    }

    private static long ComputeImaAdpcmMaxFrames(int dataLength, int blockAlign, int channels, int samplesPerBlock)
    {
        long frames = 0;
        for (int off = 0; off < dataLength; off += blockAlign)
        {
            int blen = Math.Min(blockAlign, dataLength - off);
            if (blen < 4 * channels) break;
            long payloadFrames = (long)(blen - 4 * channels) * 2 / channels;
            long blockFrames = 1 + payloadFrames;
            if (samplesPerBlock > 0 && blockFrames > samplesPerBlock)
                blockFrames = samplesPerBlock;
            frames = checked(frames + blockFrames);
        }
        return frames;
    }

    private static short DecodeImaNibble(int nibble, ref int predictor, ref int stepIndex)
    {
        int step = ImaStepTable[stepIndex];
        int diff = step >> 3;
        if ((nibble & 1) != 0) diff += step >> 2;
        if ((nibble & 2) != 0) diff += step >> 1;
        if ((nibble & 4) != 0) diff += step;
        predictor = (nibble & 8) != 0 ? predictor - diff : predictor + diff;
        predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
        stepIndex = Math.Clamp(stepIndex + ImaIndexTable[nibble], 0, 88);
        return (short)predictor;
    }

    private static bool DecodeG711(
        ReadOnlySpan<byte> data,
        int channels,
        int sampleRate,
        int bitsPerSample,
        bool isALaw,
        long maxOutputBytes,
        out byte[] pcmBytes,
        out WaveFormat pcmFormat)
    {
        pcmBytes = [];
        pcmFormat = new WaveFormat();
        if (channels is < 1 or > 8 || bitsPerSample != 8)
            return false;

        int alignedLen = data.Length - (data.Length % channels);
        if (alignedLen <= 0) return false;
        long outBytes = (long)alignedLen * 2;
        if (outBytes > maxOutputBytes || outBytes > Array.MaxLength)
            return false;

        byte[] output = new byte[(int)outBytes];
        for (int i = 0; i < alignedLen; i++)
        {
            short sample = isALaw ? DecodeALaw(data[i]) : DecodeMuLaw(data[i]);
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), sample);
        }

        pcmBytes = output;
        pcmFormat = new WaveFormat(sampleRate, 16, channels);
        return true;
    }

    private static short DecodeALaw(byte value)
    {
        value ^= 0x55;
        int t = (value & 0x0F) << 4;
        int seg = (value & 0x70) >> 4;
        switch (seg)
        {
            case 0:
                t += 8;
                break;
            case 1:
                t += 0x108;
                break;
            default:
                t += 0x108;
                t <<= seg - 1;
                break;
        }
        return (short)((value & 0x80) != 0 ? t : -t);
    }

    private static short DecodeMuLaw(byte value)
    {
        value = (byte)~value;
        int t = ((value & 0x0F) << 3) + 0x84;
        t <<= (value & 0x70) >> 4;
        return (short)((value & 0x80) != 0 ? 0x84 - t : t - 0x84);
    }

    private static ushort U16(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(offset, 2));
    private static short I16(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadInt16LittleEndian(b.Slice(offset, 2));
    private static uint U32(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(offset, 4));
}
