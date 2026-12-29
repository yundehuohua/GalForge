// Format references: GARbro-Mod (MIT, morkt) ArcFormats/Basil/AudioWHC.cs, Cadath/AudioVWF.cs,
// Cmvs/AudioMV.cs, Cmvs/AudioMV2.cs, Crowd/AudioEOG.cs, Cyberworks/AudioTINK.cs, Eushully/AudioAOG.cs,
// Ivory/AudioCTRK.cs, Kid/AudioWAF.cs, Leaf/AudioG.cs, Leaf/AudioP16.cs, Leaf/AudioW.cs, ShiinaRio/AudioPAD.cs.
using System.IO.Compression;
using System.Numerics;

namespace GalForge.Engines.Classic;

internal static class ClassicWavHelper
{
    internal const int PcmHeaderSize = 44;

    internal static void WritePcm16WavHeader(Span<byte> dest, uint sampleRate, int channels, int pcmBytes)
        => WritePcmWavHeader(dest, sampleRate, channels, 16, pcmBytes);

    internal static void WritePcmWavHeader(Span<byte> dest, uint sampleRate, int channels, int bitsPerSample, int pcmBytes)
    {
        int blockAlign = channels * (bitsPerSample / 8);
        uint byteRate = checked(sampleRate * (uint)blockAlign);
        "RIFF"u8.CopyTo(dest[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(4, 4), checked((uint)(pcmBytes + 36)));
        "WAVEfmt "u8.CopyTo(dest.Slice(8, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(22, 2), checked((ushort)channels));
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(24, 4), sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(28, 4), byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(32, 2), checked((ushort)blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(34, 2), checked((ushort)bitsPerSample));
        "data"u8.CopyTo(dest.Slice(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(40, 4), checked((uint)pcmBytes));
    }

    internal static byte[] CreatePcmWav(ReadOnlySpan<byte> pcm, uint sampleRate, int channels, int bitsPerSample, long maxBytes)
    {
        int size = Size(checked(PcmHeaderSize + pcm.Length), maxBytes);
        byte[] wav = new byte[size];
        WritePcmWavHeader(wav, sampleRate, channels, bitsPerSample, pcm.Length);
        pcm.CopyTo(wav.AsSpan(PcmHeaderSize));
        return wav;
    }

    internal static byte[] CreateMsAdpcmWav(
        ReadOnlySpan<byte> adpcm,
        int channels,
        uint sampleRate,
        uint avgBytesPerSec,
        ushort blockAlign,
        ushort bitsPerSample,
        ReadOnlySpan<byte> extraData,
        long maxBytes)
    {
        int headerSize = checked(0x14 + 0x32 + 8); // RIFF(12) + fmt(8+0x32) + data(8) = 0x4E
        int totalSize = Size(checked(headerSize + adpcm.Length), maxBytes);
        byte[] wav = new byte[totalSize];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(adpcm.Length + 0x46)));
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 0x32);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), checked((ushort)channels));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), avgBytesPerSec);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), bitsPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(36, 2), 0x20);
        extraData[..0x20].CopyTo(wav.AsSpan(38, 0x20));
        "data"u8.CopyTo(wav.AsSpan(70, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(74, 4), checked((uint)adpcm.Length));
        adpcm.CopyTo(wav.AsSpan(78));
        return wav;
    }

    internal static uint ComputeOggCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        for (int i = 0; i < data.Length; i++)
            crc = (crc << 8) ^ OggCrcTable[((crc >> 24) ^ data[i]) & 0xFF];
        return crc;
    }

    private static readonly uint[] OggCrcTable = BuildOggCrcTable();

    private static uint[] BuildOggCrcTable()
    {
        uint[] table = new uint[256];
        const uint poly = 0x04C11DB7u;
        for (uint i = 0; i < 256; i++)
        {
            uint r = i << 24;
            for (int j = 0; j < 8; j++)
                r = (r & 0x80000000u) != 0 ? (r << 1) ^ poly : (r << 1);
            table[i] = r;
        }
        return table;
    }
}

internal static class CadathCrypto
{
    internal static void Decrypt(byte[] data, int offset, int length, uint seed = 0x3977141Bu)
    {
        if (length < 4)
            return;
        if (offset < 0 || length < 0 || offset + length > data.Length)
            throw new ArgumentOutOfRangeException(nameof(length));
        uint key = seed;
        int end = offset + (length & ~3);
        for (int i = offset; i < end; i += 4)
        {
            key = BitOperations.RotateLeft(key, 3);
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i, 4), v ^ key);
            key += seed;
        }
    }
}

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

public sealed class BasilWhcAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.basil.whc";
    public string DisplayName => "BasiL WHC Audio";
    public string EngineFamily => "BasiL";
    public IReadOnlyList<string> KnownExtensions => [".whc"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".whc", StringComparison.OrdinalIgnoreCase) || limits.MaxProbeBytes < 0x12 || source.Length <= 0x12)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            Span<byte> h = stackalloc byte[0x12];
            source.ReadExactlyAt(0, h);
            if (!TryParse(h, out _, out _, out _))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.90, ["BasiL WHC PCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length <= 0x12)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "WHC stream too short.", virtualName);
            byte[] h = new byte[0x12];
            await source.ReadExactlyAtAsync(0, h, context.CancellationToken).ConfigureAwait(false);
            if (!TryParse(h, out uint rate, out int ch, out int bps))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid WHC header.", virtualName);
            int pcmLen = Size(source.Length - 0x12, context.Limits.MaxMemoryCacheBytes);
            byte[] pcm = new byte[pcmLen];
            await source.ReadExactlyAtAsync(0x12, pcm, context.CancellationToken).ConfigureAwait(false);
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, rate, ch, bps, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)rate, ch, bps, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static bool TryParse(ReadOnlySpan<byte> h, out uint rate, out int ch, out int bps)
    {
        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(h[..2]);
        ch = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(2, 2));
        rate = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(4, 4));
        uint avg = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(8, 4));
        ushort align = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(0xC, 2));
        bps = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(0xE, 2));
        return tag == 1 && ch is 1 or 2 && bps is 8 or 16 or 24 or 32
            && rate is >= 4000 and <= 192000 && align == ch * (bps / 8) && avg == rate * align;
    }
}

public sealed class CadathVwfAudioDecoder : IAudioDecoder
{
    private static readonly ushort[] QuantizeTable =
    [
        0x0007, 0x0008, 0x0009, 0x000A, 0x000B, 0x000C, 0x000D, 0x000E,
        0x0010, 0x0011, 0x0013, 0x0015, 0x0017, 0x0019, 0x001C, 0x001F,
        0x0022, 0x0025, 0x0029, 0x002D, 0x0032, 0x0037, 0x003C, 0x0042,
        0x0049, 0x0050, 0x0058, 0x0061, 0x006B, 0x0076, 0x0082, 0x008F,
        0x009D, 0x00AD, 0x00BE, 0x00D1, 0x00E6, 0x00FD, 0x0117, 0x0133,
        0x0151, 0x0173, 0x0198, 0x01C1, 0x01EE, 0x0220, 0x0256, 0x0292,
        0x02D4, 0x031C, 0x036C, 0x03C3, 0x0424, 0x048E, 0x0502, 0x0583,
        0x0610, 0x06AB, 0x0756, 0x0812, 0x08E0, 0x09C3, 0x0ABD, 0x0BD0,
        0x0CFF, 0x0E4C, 0x0FBA, 0x114C, 0x1307, 0x14EE, 0x1706, 0x1954,
        0x1BDC, 0x1EA5, 0x21B6, 0x2515, 0x28CA, 0x2CDF, 0x315B, 0x364B,
        0x3BB9, 0x41B2, 0x4844, 0x4F7E, 0x5771, 0x602F, 0x69CE, 0x7462, 0x7FFF,
    ];

    // VWF differs from Abogado ADP at index 3 (0 instead of -1).
    private static readonly sbyte[] IncrementTable = [-1, -1, -1, 0, 2, 4, 6, 8, -1, -1, -1, 0, 2, 4, 6, 8];

    public string FormatId => "audio.cadath.vwf";
    public string DisplayName => "Cadath VWF Audio";
    public string EngineFamily => "Cadath";
    public IReadOnlyList<string> KnownExtensions => [".vwf"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x23 || source.Length < 0x23)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x1A465756)
                return FormatProbeResult.NoMatch(FormatId);
            int b1 = source.ReadInt32LE(0x13);
            int b2 = source.ReadInt32LE(0x17);
            if (b1 < 4 || b2 < 4 || 0x23L + b1 + b2 > source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["Cadath VWF ADPCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x23)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "VWF stream too short.", virtualName);
            byte[] header = new byte[0x23];
            await source.ReadExactlyAtAsync(0, header, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != 0x1A465756)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid VWF magic.", virtualName);

            int unpackedLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(5, 4));
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0xD, 4));
            short init = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x11, 2));
            int b1Len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x13, 4));
            int b2Len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x17, 4));
            if (unpackedLen <= 0 || (unpackedLen & 1) != 0 || sampleRate == 0 || b1Len < 4 || b2Len < 4)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid VWF header fields.", virtualName);

            int payloadLen = Size(checked((long)b1Len + b2Len), context.Limits.MaxMemoryCacheBytes);
            Bounds(0x23, payloadLen, source.Length);
            byte[] data = new byte[payloadLen];
            await source.ReadExactlyAtAsync(0x23, data, context.CancellationToken).ConfigureAwait(false);
            CadathCrypto.Decrypt(data, 0, b1Len);

            int sampleCount = unpackedLen >> 1;
            int outLen = Size(unpackedLen, context.Limits.MaxMemoryCacheBytes);
            byte[] bits1 = new byte[Size((sampleCount + 7) >> 3, context.Limits.MaxMemoryCacheBytes)];
            byte[] bits2 = new byte[Size((sampleCount + 1) >> 1, context.Limits.MaxMemoryCacheBytes)];
            using (var z1 = new ZLibStream(new MemoryStream(data, 4, b1Len - 4, false), CompressionMode.Decompress))
                ReadUpTo(z1, bits1);
            using (var z2 = new ZLibStream(new MemoryStream(data, b1Len + 4, b2Len - 4, false), CompressionMode.Decompress))
                ReadUpTo(z2, bits2);

            short[] decoded = new short[sampleCount];
            int src = 0;
            int sample = init;
            int quantIdx = 0;
            byte packed = 0;
            bool odd = false;
            ushort quant = QuantizeTable[0];
            for (int i = 0; i < sampleCount; i++)
            {
                int v;
                if (odd)
                    v = packed & 0x0F;
                else
                {
                    if (src >= bits2.Length) break;
                    packed = bits2[src++];
                    v = packed >> 4;
                }
                quantIdx = Math.Clamp(quantIdx + IncrementTable[v], 0, 0x58);
                int step = quant >> 3;
                if ((v & 4) != 0) step += quant;
                if ((v & 2) != 0) step += quant >> 1;
                if ((v & 1) != 0) step += quant >> 2;
                sample = v < 8 ? Math.Min(0x7FFF, sample + step) : Math.Max(-32768, sample - step);
                quant = QuantizeTable[quantIdx];
                decoded[i] = (short)sample;
                odd = !odd;
            }

            byte[] pcm = new byte[outLen];
            byte bit = 0x80;
            int signIdx = 0;
            for (int i = 0; i < sampleCount; i++)
            {
                short s = Math.Max(decoded[i], (short)0);
                if (signIdx < bits1.Length && (bit & bits1[signIdx]) != 0)
                    s = (short)-s;
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), s);
                bit >>= 1;
                if (bit == 0) { signIdx++; bit = 0x80; }
            }

            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, sampleRate, 1, 16, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, 1, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static void ReadUpTo(Stream s, byte[] buf)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int n = s.Read(buf, offset, buf.Length - offset);
            if (n <= 0) break;
            offset += n;
        }
    }
}

internal sealed class MvBitReader(byte[] data, int offset)
{
    private int _pos = offset;
    private int _bits;
    private int _count;

    public int GetBits(int count)
    {
        int v = 0;
        while (count-- > 0)
        {
            if (_count == 0)
            {
                if (_pos + 4 > data.Length) return -1;
                _bits = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(_pos, 4));
                _pos += 4;
                _count = 32;
            }
            v = (v << 1) | (_bits & 1);
            _bits >>= 1;
            _count--;
        }
        return v;
    }

    public int GetCount()
    {
        int n = 0;
        while (true)
        {
            int b = GetBits(1);
            if (b <= 0) return b < 0 ? -1 : n;
            n++;
            if (n > 31) return -1;
        }
    }

    public static short Clamp(int s) => s > 0x7FFF ? (short)0x7FFF : s < -0x7FFF ? (short)-0x7FFF : (short)s;
}

public sealed class CmvsMvAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.cmvs.mv";
    public string DisplayName => "CMVS MV Audio";
    public string EngineFamily => "CMVS";
    public IReadOnlyList<string> KnownExtensions => [".mv"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x12 || source.Length < 0x12)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x53564B4D) // "MKVS"
                return FormatProbeResult.NoMatch(FormatId);
            int ch = source.ReadUInt8(0xC);
            if (ch is < 1 or > 8)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["CMVS MKVS Audio"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x12)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "MV stream too short.", virtualName);
            byte[] buf = new byte[Size(source.Length, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0, buf, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4)) != 0x53564B4D)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid MV magic.", virtualName);

            int channelSize = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(4, 4));
            uint sampleRate = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0xA, 2));
            int channels = buf[0xC];
            int samples = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0xE, 4));
            if (channelSize <= 0 || sampleRate == 0 || channels is < 1 or > 8 || samples < 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid MV header fields.", virtualName);

            int blockAlign = channels * 2;
            byte[] pcm = new byte[Size((long)channelSize * blockAlign, context.Limits.MaxMemoryCacheBytes)];
            var bits = new MvBitReader(buf, 0x12);
            int[] pre1 = new int[0x400];
            int[] pre2 = new int[0x400];
            int[] pre3 = new int[0x140 * channels];
            int pre2Idx = 0;
            int dstBlock = 0;

            for (int i = 0; i < samples && dstBlock < pcm.Length; i++)
            {
                if ((i & 0x3F) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                for (int c = 0; c < channels; c++)
                {
                    int count = bits.GetBits(10);
                    int scaleIdx = bits.GetBits(10);
                    if (count < 0 || scaleIdx < 0) goto Done;
                    int v32 = (int)SampleTable[scaleIdx];
                    Array.Clear(pre1);
                    for (int j = 0; j < count && j < pre1.Length; j++)
                    {
                        int bc = bits.GetCount();
                        if (bc < 0) goto Done;
                        if (bc != 0)
                        {
                            int coef = bits.GetBits(bc);
                            if (coef < 0) goto Done;
                            if (coef < (1 << (bc - 1)))
                                coef += 1 - (1 << bc);
                            pre1[j] = v32 * coef;
                        }
                        else
                        {
                            int skip = bits.GetBits(3);
                            if (skip < 0) goto Done;
                            j += skip;
                        }
                    }

                    int pre3Idx = 0;
                    for (int n = 0; n < 10; n++)
                    {
                        int c1Idx = 0;
                        for (int j = 0; j < 64; j++)
                        {
                            int p1Idx = pre3Idx;
                            int sum = 0;
                            for (int k = 0; k < 32; k++)
                                sum += Coef1Table[c1Idx++] * pre1[p1Idx++] >> 10;
                            pre2[pre2Idx + j] = sum;
                        }
                        int c2Idx = 0;
                        for (int j = 0; j < 0x20; j++)
                        {
                            int x = 0;
                            int m = pre2Idx + j;
                            for (int k = 0; k < 0x10; k++)
                            {
                                int coef = Coef2Table[c2Idx++] * pre2[m & 0x3FF] >> 10;
                                x += ((~k & 2) - 1) * coef;
                                m += (~(k << 6) & 0x40) | 0x20;
                            }
                            pre3[pre3Idx++] = x;
                        }
                        pre2Idx = ((ushort)pre2Idx - 0x40) & 0x3FF;
                    }

                    // Interleave channels properly (matches mono, fixes stereo bug in reference).
                    int dst = dstBlock + c * 2;
                    for (int j = 0; j < 0x140 && dst + 2 <= pcm.Length; j++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(dst, 2), MvBitReader.Clamp(pre3[j] >> 1));
                        dst += blockAlign;
                    }
                }
                dstBlock += 0x140 * blockAlign;
            }
        Done:
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, sampleRate, channels, 16, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, channels, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static readonly uint[] SampleTable = BuildSampleTable();
    private static uint[] BuildSampleTable()
    {
        uint[] raw =
        [
            1, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 4, 4, 5, 6, 7, 8, 9,
            0x0A, 0x0B, 0x0D, 0x0F, 0x11, 0x13, 0x15, 0x18, 0x1C, 0x1F, 0x24, 0x29, 0x2E, 0x34, 0x3B, 0x43,
            0x4C, 0x57, 0x62, 0x6F, 0x7E, 0x8F, 0x0A2, 0x0B8, 0x0D1, 0x0ED, 0x10C, 0x130, 0x159, 0x187, 0x1BB,
            0x1F6, 0x23A, 0x286, 0x2DC, 0x33E, 0x3AC, 0x42A, 0x4B8, 0x55A, 0x611, 0x6E0, 0x7CB, 0x8D5, 0x0A03,
            0x0B59, 0x0CDD, 0x0E95, 0x1087, 0x12BC, 0x153C, 0x1812, 0x1B48, 0x1EED, 0x230D, 0x27BB, 0x2D09,
            0x330B, 0x39DC, 0x4195, 0x4A56, 0x5442, 0x5F81, 0x6C40, 0x7AB3, 0x8B13, 0x9DA4, 0x0B2AE, 0x0CA87,
            0x0E590, 0x10434, 0x126EF, 0x14E4C, 0x17AEB, 0x1AD7E, 0x1E6D2, 0x227CC, 0x27173, 0x2C4EE, 0x3238D,
            0x38ECE, 0x4085F, 0x4922B, 0x52E5A, 0x5DF62, 0x6A80C, 0x78B7D, 0x88D4B, 0x9B181, 0x0AFCB8,
            0x0C7424, 0x0E1DAC, 0x100000, 0x1222B4, 0x148E61, 0x174CC4, 0x1A68E6, 0x1DEF4C, 0x021EE24,
            0x0267582, 0x02B979E, 0x0316920, 0x0380171, 0x03F7B1A, 0x047F42F, 0x0518EC8,
            0x005C7189, 0x0068C83E, 0x0076C48E, 0x00869EBE, 0x00989697, 0x00ACF464, 0x00C40A17, 0x00DE3494,
            0x00FBDD22, 0x011D7B16, 0x014395B5, 0x016EC64D, 0x019FBAA7, 0x01D737BC, 0x02161CD0, 0x025D66F3,
            0x02AE34FC, 0x0309CC0D, 0x03719CA9, 0x03E74889, 0x046CA921, 0x0503D71B, 0x05AF32C0, 0x06716D8A,
            0x074D94FB, 0x08471EE1, 0x0961F74A, 0x0AA29043, 0x0C0DF3C3, 0x0DA9D7EB, 0x0F7CB605, 0x118DE48F,
            0x13E5B4C1, 0x168D9405, 0x199031E4, 0x1CF9AB08, 0x20D7B9F2, 0x2539EE3E, 0x2A31EB3C, 0x2FD3AEE5,
            0x3635E252, 0x3D7234E4, 0x45A5C3A0, 0x4EF18E50, 0x597AFC4E, 0x656C72FE, 0x72F60068, 0x824E1C92,
            0x93B284A6, 0xA7693360, 0xBDC17A9E, 0xD7154285, 0xF3CA7345, 0x14548F1D, 0x39368323, 0x6304B60B,
            0x92675D44, 0xC81D21C8, 0x04FE1F40, 0x49FF4989, 0x98364650, 0xF0DDCA35, 0x555A8B0B, 0xC740DB1A,
            0x485B03F6, 0xDAB07A77, 0x808E08CC, 0x3C8F0F8E, 0x11A80301, 0x03324EC0, 0x14F9CFAE, 0x4B4C1A53,
            0xAB09CB36, 0x39BA26C6, 0xFDA157D3, 0xFDD9A61D, 0x42700A59, 0xD48492BE, 0xBE6F1A63, 0x0BE8E730,
            0xCA3BD5C8, 0x0877D150, 0xD7AF6E22, 0x4B3C9B45, 0x790E7F24, 0x7A01B8AE, 0x6A446813, 0x69C79196,
            0x9CBFA29E, 0x2C361E40, 0x46AEBB45, 0x20E28C1F, 0xF69421D6, 0x0B7FFF6C, 0xAC6D2545, 0x3061FD29,
            0xFA0281CC, 0x791D22E1, 0x2C6CA27E, 0xA395FE02, 0x816A6624, 0x7E765BA6, 0x6BE83C9E, 0x36D9EE16,
            0xEC0ADC7A, 0xBC19516B, 0x004C1DC9, 0x3FFFDB91, 0x36CD9D5F, 0xDB83CB83, 0x680D3C3A, 0x62665333,
            0xA6C432FE, 0x7316DA81, 0x74147C83, 0xD4028D70, 0x4B7804F0, 0x345C419E, 0x9F6EFD39, 0x6CAFF339,
            0x67086BEA, 0x63A5F955, 0x65848E7B, 0xC5B6EFEF, 0x610F9314, 0xCBE1A360, 0x8CAA6A87, 0x5E8F23A2,
            0x7CBAC282, 0xF7CAEDB8, 0x16A3E37E, 0xC430E23C, 0x0BCAAD8E, 0xA638B9A5, 0x998455D9, 0xEE20E8F1,
            0x7C4226CE, 0xD49A7152, 0x4829DC77, 0x13434BF5, 0xB07ACE02, 0x58D0ECCF, 0xB724B5AC, 0xD5C48581,
            0x4DDF847F, 0xC1A2CBDE, 0xAAF9A261, 0x8A3CC828, 0x819ECA65, 0x6BD8DCBC, 0x7E8BA111, 0x8AF96278,
            0xF23C6AD9, 0x64EE47B6, 0x896763F7, 0xA75E2F54, 0x7BC8B5BB, 0x5C8B914C, 0xD8C8442D, 0x0898814F,
            0xC5CBCE4B, 0x0EEC7CF0, 0xDE872E53, 0xCA8FEFF0, 0xCAF14963, 0x9301470C, 0xF7F9BE55, 0xEEDD91D7,
            0xBEAE2B5F, 0x18C51C24, 0xE0E2027C, 0x89641700, 0x06A53454, 0x7EFCA69E, 0x041D80AE, 0xCEEC5354,
            0xA93DA54C, 0x69FBCBF4, 0xA8DD9914, 0x18239314, 0x45E66D10, 0xE4AD08E8, 0x25BDE2A0, 0x289C3F50,
            0x0C445120, 0xCA29BE38, 0xB32BDF40, 0x2E668E30, 0x3C220C80, 0x3FB63840, 0xB605D1A0, 0xC7D85340,
            0x1CF90F40, 0xFC81FE00, 0xA6BDAA80, 0xF523F640, 0xB5AB4A80, 0xF1AFFA40, 0x6906E880, 0x0BE74AC0,
            0x384A5880, 0x0133C880, 0xE2293C00, 0x0B819180, 0x0475A980, 0xD05D4700, 0x333C9700, 0x409BF280,
            0x3515DE00, 0xE29F7D00, 0xE2C72400, 0x88E93700, 0x703D4500, 0xC6771000, 0x6D335200, 0x16D6F000,
            0x07D2F200, 0x9A0BEA00, 0x8C1F4A00, 0x22092C00, 0xD5107C00, 0x8A20AC00, 0xDDBFC000, 0x07CE7800,
        ];
        uint[] table = new uint[0x400];
        Array.Copy(raw, 0, table, 0x192, raw.Length);
        return table;
    }

    // Exact 64x32 synthesis coefficient table from reference AudioMV.cs.
    internal static readonly short[] Coef1Table =
    [
        724, -724, -724, 724, 724, -724, -724, 724, 724, -724, -724, 724, 724, -724, -724, 724,
        724, -724, -724, 724, 724, -724, -724, 724, 724, -724, -724, 724, 724, -724, -724, 724,
        687, -822, -526, 925, 344, -993, -150, 1022, -50, -1012, 248, 964, -437, -878, 609, 758,
        -758, -609, 878, 437, -964, -248, 1012, 50, -1022, 150, 993, -344, -925, 526, 822, -687,
        649, -903, -297, 1019, -100, -979, 482, 791, -791, -482, 979, 100, -1019, 297, 903, -649,
        -649, 903, 297, -1019, 100, 979, -482, -791, 791, 482, -979, -100, 1019, -297, -903, 649,
        609, -964, -50, 993, -526, -687, 925, 150, -1012, 437, 758, -878, -248, 1022, -344, -822,
        822, 344, -1022, 248, 878, -758, -437, 1012, -150, -925, 687, 526, -993, 50, 964, -609,
        568, -1004, 199, 851, -851, -199, 1004, -568, -568, 1004, -199, -851, 851, 199, -1004, 568,
        568, -1004, 199, 851, -851, -199, 1004, -568, -568, 1004, -199, -851, 851, 199, -1004, 568,
        526, -1022, 437, 609, -1012, 344, 687, -993, 248, 758, -964, 150, 822, -925, 50, 878,
        -878, -50, 925, -822, -150, 964, -758, -248, 993, -687, -344, 1012, -609, -437, 1022, -526,
        482, -1019, 649, 297, -979, 791, 100, -903, 903, -100, -791, 979, -297, -649, 1019, -482,
        -482, 1019, -649, -297, 979, -791, -100, 903, -903, 100, 791, -979, 297, 649, -1019, 482,
        437, -993, 822, -50, -758, 1012, -526, -344, 964, -878, 150, 687, -1022, 609, 248, -925,
        925, -248, -609, 1022, -687, -150, 878, -964, 344, 526, -1012, 758, 50, -822, 993, -437,
        391, -946, 946, -391, -391, 946, -946, 391, 391, -946, 946, -391, -391, 946, -946, 391,
        391, -946, 946, -391, -391, 946, -946, 391, 391, -946, 946, -391, -391, 946, -946, 391,
        344, -878, 1012, -687, 50, 609, -993, 925, -437, -248, 822, -1022, 758, -150, -526, 964,
        -964, 526, 150, -758, 1022, -822, 248, 437, -925, 993, -609, -50, 687, -1012, 878, -344,
        297, -791, 1019, -903, 482, 100, -649, 979, -979, 649, -100, -482, 903, -1019, 791, -297,
        -297, 791, -1019, 903, -482, -100, 649, -979, 979, -649, 100, 482, -903, 1019, -791, 297,
        248, -687, 964, -1012, 822, -437, -50, 526, -878, 1022, -925, 609, -150, -344, 758, -993,
        993, -758, 344, 150, -609, 925, -1022, 878, -526, 50, 437, -822, 1012, -964, 687, -248,
        199, -568, 851, -1004, 1004, -851, 568, -199, -199, 568, -851, 1004, -1004, 851, -568, 199,
        199, -568, 851, -1004, 1004, -851, 568, -199, -199, 568, -851, 1004, -1004, 851, -568, 199,
        150, -437, 687, -878, 993, -1022, 964, -822, 609, -344, 50, 248, -526, 758, -925, 1012,
        -1012, 925, -758, 526, -248, -50, 344, -609, 822, -964, 1022, -993, 878, -687, 437, -150,
        100, -297, 482, -649, 791, -903, 979, -1019, 1019, -979, 903, -791, 649, -482, 297, -100,
        -100, 297, -482, 649, -791, 903, -979, 1019, -1019, 979, -903, 791, -649, 482, -297, 100,
        50, -150, 248, -344, 437, -526, 609, -687, 758, -822, 878, -925, 964, -993, 1012, -1022,
        1022, -1012, 993, -964, 925, -878, 822, -758, 687, -609, 526, -437, 344, -248, 150, -50,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        -50, 150, -248, 344, -437, 526, -609, 687, -758, 822, -878, 925, -964, 993, -1012, 1022,
        -1022, 1012, -993, 964, -925, 878, -822, 758, -687, 609, -526, 437, -344, 248, -150, 50,
        -100, 297, -482, 649, -791, 903, -979, 1019, -1019, 979, -903, 791, -649, 482, -297, 100,
        100, -297, 482, -649, 791, -903, 979, -1019, 1019, -979, 903, -791, 649, -482, 297, -100,
        -150, 437, -687, 878, -993, 1022, -964, 822, -609, 344, -50, -248, 526, -758, 925, -1012,
        1012, -925, 758, -526, 248, 50, -344, 609, -822, 964, -1022, 993, -878, 687, -437, 150,
        -199, 568, -851, 1004, -1004, 851, -568, 199, 199, -568, 851, -1004, 1004, -851, 568, -199,
        -199, 568, -851, 1004, -1004, 851, -568, 199, 199, -568, 851, -1004, 1004, -851, 568, -199,
        -248, 687, -964, 1012, -822, 437, 50, -526, 878, -1022, 925, -609, 150, 344, -758, 993,
        -993, 758, -344, -150, 609, -925, 1022, -878, 526, -50, -437, 822, -1012, 964, -687, 248,
        -297, 791, -1019, 903, -482, -100, 649, -979, 979, -649, 100, 482, -903, 1019, -791, 297,
        297, -791, 1019, -903, 482, 100, -649, 979, -979, 649, -100, -482, 903, -1019, 791, -297,
        -344, 878, -1012, 687, -50, -609, 993, -925, 437, 248, -822, 1022, -758, 150, 526, -964,
        964, -526, -150, 758, -1022, 822, -248, -437, 925, -993, 609, 50, -687, 1012, -878, 344,
        -391, 946, -946, 391, 391, -946, 946, -391, -391, 946, -946, 391, 391, -946, 946, -391,
        -391, 946, -946, 391, 391, -946, 946, -391, -391, 946, -946, 391, 391, -946, 946, -391,
        -437, 993, -822, 50, 758, -1012, 526, 344, -964, 878, -150, -687, 1022, -609, -248, 925,
        -925, 248, 609, -1022, 687, 150, -878, 964, -344, -526, 1012, -758, -50, 822, -993, 437,
        -482, 1019, -649, -297, 979, -791, -100, 903, -903, 100, 791, -979, 297, 649, -1019, 482,
        482, -1019, 649, 297, -979, 791, 100, -903, 903, -100, -791, 979, -297, -649, 1019, -482,
        -526, 1022, -437, -609, 1012, -344, -687, 993, -248, -758, 964, -150, -822, 925, -50, -878,
        878, 50, -925, 822, 150, -964, 758, 248, -993, 687, 344, -1012, 609, 437, -1022, 526,
        -568, 1004, -199, -851, 851, 199, -1004, 568, 568, -1004, 199, 851, -851, -199, 1004, -568,
        -568, 1004, -199, -851, 851, 199, -1004, 568, 568, -1004, 199, 851, -851, -199, 1004, -568,
        -609, 964, 50, -993, 526, 687, -925, -150, 1012, -437, -758, 878, 248, -1022, 344, 822,
        -822, -344, 1022, -248, -878, 758, 437, -1012, 150, 925, -687, -526, 993, -50, -964, 609,
        -649, 903, 297, -1019, 100, 979, -482, -791, 791, 482, -979, -100, 1019, -297, -903, 649,
        649, -903, -297, 1019, -100, -979, 482, 791, -791, -482, 979, 100, -1019, 297, 903, -649,
        -687, 822, 526, -925, -344, 993, 150, -1022, 50, 1012, -248, -964, 437, 878, -609, -758,
        758, 609, -878, -437, 964, 248, -1012, -50, 1022, -150, -993, 344, 925, -526, -822, 687,
        -724, 724, 724, -724, -724, 724, 724, -724, -724, 724, 724, -724, -724, 724, 724, -724,
        -724, 724, 724, -724, -724, 724, 724, -724, -724, 724, 724, -724, -724, 724, 724, -724,
        -758, 609, 878, -437, -964, 248, 1012, -50, -1022, -150, 993, 344, -925, -526, 822, 687,
        -687, -822, 526, 925, -344, -993, 150, 1022, 50, -1012, -248, 964, 437, -878, -609, 758,
        -791, 482, 979, -100, -1019, -297, 903, 649, -649, -903, 297, 1019, 100, -979, -482, 791,
        791, -482, -979, 100, 1019, 297, -903, -649, 649, 903, -297, -1019, -100, 979, 482, -791,
        -822, 344, 1022, 248, -878, -758, 437, 1012, 150, -925, -687, 526, 993, 50, -964, -609,
        609, 964, -50, -993, -526, 687, 925, -150, -1012, -437, 758, 878, -248, -1022, -344, 822,
        -851, 199, 1004, 568, -568, -1004, -199, 851, 851, -199, -1004, -568, 568, 1004, 199, -851,
        -851, 199, 1004, 568, -568, -1004, -199, 851, 851, -199, -1004, -568, 568, 1004, 199, -851,
        -878, 50, 925, 822, -150, -964, -758, 248, 993, 687, -344, -1012, -609, 437, 1022, 526,
        -526, -1022, -437, 609, 1012, 344, -687, -993, -248, 758, 964, 150, -822, -925, -50, 878,
        -903, -100, 791, 979, 297, -649, -1019, -482, 482, 1019, 649, -297, -979, -791, 100, 903,
        903, 100, -791, -979, -297, 649, 1019, 482, -482, -1019, -649, 297, 979, 791, -100, -903,
        -925, -248, 609, 1022, 687, -150, -878, -964, -344, 526, 1012, 758, -50, -822, -993, -437,
        437, 993, 822, 50, -758, -1012, -526, 344, 964, 878, 150, -687, -1022, -609, 248, 925,
        -946, -391, 391, 946, 946, 391, -391, -946, -946, -391, 391, 946, 946, 391, -391, -946,
        -946, -391, 391, 946, 946, 391, -391, -946, -946, -391, 391, 946, 946, 391, -391, -946,
        -964, -526, 150, 758, 1022, 822, 248, -437, -925, -993, -609, 50, 687, 1012, 878, 344,
        -344, -878, -1012, -687, -50, 609, 993, 925, 437, -248, -822, -1022, -758, -150, 526, 964,
        -979, -649, -100, 482, 903, 1019, 791, 297, -297, -791, -1019, -903, -482, 100, 649, 979,
        979, 649, 100, -482, -903, -1019, -791, -297, 297, 791, 1019, 903, 482, -100, -649, -979,
        -993, -758, -344, 150, 609, 925, 1022, 878, 526, 50, -437, -822, -1012, -964, -687, -248,
        248, 687, 964, 1012, 822, 437, -50, -526, -878, -1022, -925, -609, -150, 344, 758, 993,
        -1004, -851, -568, -199, 199, 568, 851, 1004, 1004, 851, 568, 199, -199, -568, -851, -1004,
        -1004, -851, -568, -199, 199, 568, 851, 1004, 1004, 851, 568, 199, -199, -568, -851, -1004,
        -1012, -925, -758, -526, -248, 50, 344, 609, 822, 964, 1022, 993, 878, 687, 437, 150,
        -150, -437, -687, -878, -993, -1022, -964, -822, -609, -344, -50, 248, 526, 758, 925, 1012,
        -1019, -979, -903, -791, -649, -482, -297, -100, 100, 297, 482, 649, 791, 903, 979, 1019,
        1019, 979, 903, 791, 649, 482, 297, 100, -100, -297, -482, -649, -791, -903, -979, -1019,
        -1022, -1012, -993, -964, -925, -878, -822, -758, -687, -609, -526, -437, -344, -248, -150, -50,
        50, 150, 248, 344, 437, 526, 609, 687, 758, 822, 878, 925, 964, 993, 1012, 1022,
        -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024,
        -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024, -1024,
        -1022, -1012, -993, -964, -925, -878, -822, -758, -687, -609, -526, -437, -344, -248, -150, -50,
        50, 150, 248, 344, 437, 526, 609, 687, 758, 822, 878, 925, 964, 993, 1012, 1022,
        -1019, -979, -903, -791, -649, -482, -297, -100, 100, 297, 482, 649, 791, 903, 979, 1019,
        1019, 979, 903, 791, 649, 482, 297, 100, -100, -297, -482, -649, -791, -903, -979, -1019,
        -1012, -925, -758, -526, -248, 50, 344, 609, 822, 964, 1022, 993, 878, 687, 437, 150,
        -150, -437, -687, -878, -993, -1022, -964, -822, -609, -344, -50, 248, 526, 758, 925, 1012,
        -1004, -851, -568, -199, 199, 568, 851, 1004, 1004, 851, 568, 199, -199, -568, -851, -1004,
        -1004, -851, -568, -199, 199, 568, 851, 1004, 1004, 851, 568, 199, -199, -568, -851, -1004,
        -993, -758, -344, 150, 609, 925, 1022, 878, 526, 50, -437, -822, -1012, -964, -687, -248,
        248, 687, 964, 1012, 822, 437, -50, -526, -878, -1022, -925, -609, -150, 344, 758, 993,
        -979, -649, -100, 482, 903, 1019, 791, 297, -297, -791, -1019, -903, -482, 100, 649, 979,
        979, 649, 100, -482, -903, -1019, -791, -297, 297, 791, 1019, 903, 482, -100, -649, -979,
        -964, -526, 150, 758, 1022, 822, 248, -437, -925, -993, -609, 50, 687, 1012, 878, 344,
        -344, -878, -1012, -687, -50, 609, 993, 925, 437, -248, -822, -1022, -758, -150, 526, 964,
        -946, -391, 391, 946, 946, 391, -391, -946, -946, -391, 391, 946, 946, 391, -391, -946,
        -946, -391, 391, 946, 946, 391, -391, -946, -946, -391, 391, 946, 946, 391, -391, -946,
        -925, -248, 609, 1022, 687, -150, -878, -964, -344, 526, 1012, 758, -50, -822, -993, -437,
        437, 993, 822, 50, -758, -1012, -526, 344, 964, 878, 150, -687, -1022, -609, 248, 925,
        -903, -100, 791, 979, 297, -649, -1019, -482, 482, 1019, 649, -297, -979, -791, 100, 903,
        903, 100, -791, -979, -297, 649, 1019, 482, -482, -1019, -649, 297, 979, 791, -100, -903,
        -878, 50, 925, 822, -150, -964, -758, 248, 993, 687, -344, -1012, -609, 437, 1022, 526,
        -526, -1022, -437, 609, 1012, 344, -687, -993, -248, 758, 964, 150, -822, -925, -50, 878,
        -851, 199, 1004, 568, -568, -1004, -199, 851, 851, -199, -1004, -568, 568, 1004, 199, -851,
        -851, 199, 1004, 568, -568, -1004, -199, 851, 851, -199, -1004, -568, 568, 1004, 199, -851,
        -822, 344, 1022, 248, -878, -758, 437, 1012, 150, -925, -687, 526, 993, 50, -964, -609,
        609, 964, -50, -993, -526, 687, 925, -150, -1012, -437, 758, 878, -248, -1022, -344, 822,
        -791, 482, 979, -100, -1019, -297, 903, 649, -649, -903, 297, 1019, 100, -979, -482, 791,
        791, -482, -979, 100, 1019, 297, -903, -649, 649, 903, -297, -1019, -100, 979, 482, -791,
        -758, 609, 878, -437, -964, 248, 1012, -50, -1022, -150, 993, 344, -925, -526, 822, 687,
        -687, -822, 526, 925, -344, -993, 150, 1022, 50, -1012, -248, 964, 437, -878, -609, 758,
    ];

    private static readonly short[] Coef2Table =
    [
        0, 0, -3, 7, 31, -80, -102, 585, 1172, 585, -102, -80, 31, 7, -3, 0,
        0, 0, -3, 8, 31, -86, -93, 614, 1171, 556, -111, -74, 32, 6, -3, 0,
        0, 0, -3, 9, 30, -91, -82, 643, 1169, 527, -119, -69, 32, 5, -3, 0,
        0, 0, -3, 10, 29, -97, -71, 671, 1166, 499, -126, -63, 32, 4, -3, 0,
        0, 0, -3, 11, 28, -102, -58, 700, 1161, 470, -132, -57, 32, 3, -2, 0,
        0, 0, -3, 12, 27, -108, -45, 728, 1154, 442, -138, -52, 32, 3, -2, 0,
        0, 0, -3, 13, 25, -113, -31, 756, 1147, 413, -142, -46, 32, 2, -2, 0,
        0, 0, -3, 14, 23, -118, -16, 783, 1138, 385, -146, -41, 31, 1, -2, 0,
        0, 0, -3, 15, 22, -123, -1, 810, 1127, 358, -149, -36, 31, 1, -2, 0,
        0, 0, -3, 16, 20, -128, 15, 836, 1115, 331, -152, -31, 30, 0, -2, 0,
        0, -1, -3, 17, 17, -132, 33, 862, 1102, 304, -154, -26, 29, 0, -2, 0,
        0, -1, -3, 18, 15, -136, 51, 887, 1088, 278, -155, -21, 29, 0, -2, 0,
        0, -1, -3, 20, 12, -140, 70, 911, 1073, 252, -155, -17, 28, 0, -2, 0,
        0, -1, -2, 21, 9, -144, 90, 934, 1056, 227, -155, -12, 27, -1, -1, 0,
        0, -1, -2, 22, 6, -147, 111, 957, 1038, 202, -154, -8, 26, -1, -1, 0,
        0, -1, -2, 23, 2, -149, 133, 979, 1020, 178, -153, -4, 25, -1, -1, 0,
        0, -1, -2, 24, 0, -151, 155, 1000, 1000, 155, -151, 0, 24, -2, -1, 0,
        0, -1, -1, 25, -4, -153, 178, 1020, 979, 133, -149, 2, 23, -2, -1, 0,
        0, -1, -1, 26, -8, -154, 202, 1038, 957, 111, -147, 6, 22, -2, -1, 0,
        0, -1, -1, 27, -12, -155, 227, 1056, 934, 90, -144, 9, 21, -2, -1, 0,
        0, -2, 0, 28, -17, -155, 252, 1073, 911, 70, -140, 12, 20, -3, -1, 0,
        0, -2, 0, 29, -21, -155, 278, 1088, 887, 51, -136, 15, 18, -3, -1, 0,
        0, -2, 0, 29, -26, -154, 304, 1102, 862, 33, -132, 17, 17, -3, -1, 0,
        0, -2, 0, 30, -31, -152, 331, 1115, 836, 15, -128, 20, 16, -3, 0, 0,
        0, -2, 1, 31, -36, -149, 358, 1127, 810, -1, -123, 22, 15, -3, 0, 0,
        0, -2, 1, 31, -41, -146, 385, 1138, 783, -16, -118, 23, 14, -3, 0, 0,
        0, -2, 2, 32, -46, -142, 413, 1147, 756, -31, -113, 25, 13, -3, 0, 0,
        0, -2, 3, 32, -52, -138, 442, 1154, 728, -45, -108, 27, 12, -3, 0, 0,
        0, -2, 3, 32, -57, -132, 470, 1161, 700, -58, -102, 28, 11, -3, 0, 0,
        0, -3, 4, 32, -63, -126, 499, 1166, 671, -71, -97, 29, 10, -3, 0, 0,
        0, -3, 5, 32, -69, -119, 527, 1169, 643, -82, -91, 30, 9, -3, 0, 0,
        0, -3, 6, 32, -74, -111, 556, 1171, 614, -93, -86, 31, 8, -3, 0, 0,
    ];
}

public sealed class CmvsMv2AudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.cmvs.mv2";
    public string DisplayName => "CMVS MV2 Audio";
    public string EngineFamily => "CMVS";
    public IReadOnlyList<string> KnownExtensions => [".mv2"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x12 || source.Length < 0x12)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x5832564D) // "MV2X"
                return FormatProbeResult.NoMatch(FormatId);
            int ch = source.ReadUInt8(0xC);
            if (ch is < 1 or > 8)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["CMVS MV2X Audio"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x12)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "MV2 stream too short.", virtualName);
            byte[] buf = new byte[Size(source.Length, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0, buf, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4)) != 0x5832564D)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid MV2 magic.", virtualName);

            int channelSize = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(4, 4));
            uint sampleRate = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0xA, 2));
            int channels = buf[0xC];
            int shiftParam = buf[0xD];
            int samples = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0xE, 4));
            if (channelSize <= 0 || sampleRate == 0 || channels is < 1 or > 8 || samples < 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid MV2 header fields.", virtualName);

            int blockAlign = channels * 2;
            byte[] pcm = new byte[Size((long)channelSize * blockAlign, context.Limits.MaxMemoryCacheBytes)];
            var bits = new MvBitReader(buf, 0x12);
            int[] pre1 = new int[0x400];
            int[] pre2 = new int[0x400 * channels];
            int[] pre3 = new int[0x140 * channels];
            int pre2Idx = 0;
            int dstPos = 0;
            int shift = Math.Clamp(6 - shiftParam, 0, 31);

            for (int i = 0; i < samples && dstPos < pcm.Length; i++)
            {
                if ((i & 0x3F) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                for (int c = 0; c < channels; c++)
                {
                    int n1 = bits.GetBits(10);
                    int n2 = bits.GetBits(9);
                    if (n1 < 0 || n2 < 0) goto Done;
                    Array.Clear(pre1, 0, Math.Min(0x400, Math.Max(0x140, n1)));
                    int scale = SampleTable[n2];
                    for (int j = 0; j < n1 && j < pre1.Length; j++)
                    {
                        int bc = bits.GetCount();
                        if (bc < 0) goto Done;
                        if (bc > 0)
                        {
                            int coef = bits.GetBits(bc);
                            if (coef < 0) goto Done;
                            if (coef < (1 << (bc - 1)))
                                coef += 1 - (1 << bc);
                            pre1[j] = scale * coef;
                        }
                        else
                        {
                            int skip = bits.GetBits(3);
                            if (skip < 0) goto Done;
                            j += skip;
                        }
                    }

                    int t = 0;
                    for (int j = 0; j < 10; j++)
                    {
                        int idx2 = pre2Idx + (c << 10);
                        int c1Idx = 0;
                        for (int row = 0; row < 64; row++)
                        {
                            int p1Idx = t;
                            int sum = 0;
                            for (int k = 0; k < 32; k++)
                                sum += CmvsMvAudioDecoder.Coef1Table[c1Idx++] * pre1[p1Idx++] >> 10;
                            pre2[idx2 + row] = sum;
                        }
                        for (int row = 0; row < 0x20; row++)
                        {
                            int m = idx2 + row;
                            int c2Idx = row;
                            int x = 0;
                            for (int k = 0; k < 4; k++)
                            {
                                x += pre2[m & 0x3FF] * Coef2Table[c2Idx] >> 10; c2Idx += 32; m += 96;
                                x += pre2[m & 0x3FF] * Coef2Table[c2Idx] >> 10; c2Idx += 32; m += 32;
                                x -= pre2[m & 0x3FF] * Coef2Table[c2Idx] >> 10; c2Idx += 32; m += 96;
                                x -= pre2[m & 0x3FF] * Coef2Table[c2Idx] >> 10; c2Idx += 32; m += 32;
                            }
                            pre3[t + row] = x;
                        }
                        pre2Idx = ((ushort)pre2Idx - 0x40) & 0x3FF;
                        t += 0x20;
                    }

                    int dst = dstPos + 2 * c;
                    for (int j = 0; j < 0x140 && dst + 2 <= pcm.Length; j++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(dst, 2), MvBitReader.Clamp(pre3[j] >> shift));
                        dst += blockAlign;
                    }
                }
                dstPos += 0x140 * blockAlign;
            }
        Done:
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, sampleRate, channels, 16, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, channels, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static readonly int[] SampleTable = BuildMv2SampleTable();
    private static int[] BuildMv2SampleTable()
    {
        int[] t = new int[512];
        int[] nonZero =
        [
            1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 4, 4, 5, 6, 6, 7, 8, 10, 11, 12, 14, 16,
            18, 20, 23, 26, 29, 33, 38, 42,
            48, 54, 61, 69, 78, 88, 100, 113,
            128, 144, 163, 184, 207, 234, 265, 299,
            337, 381, 430, 486, 548, 619, 699, 789,
            891, 1006, 1136, 1282, 1448, 1634, 1845, 2083,
            2352, 2655, 2998, 3385, 3821, 4314, 4870, 5499,
            6208, 7009, 7912, 8933, 10085, 11386, 12854, 14512,
            16384, 18496, 20882, 23575, 26615, 30048, 33923, 38298,
            43237, 48813, 55108, 62216, 70239, 79298, 89524, 101070,
            114104, 128820, 145433, 164189, 185363, 209269, 236257, 266726,
            301124, 339958, 383801, 433297, 489178, 552264, 623487, 703894,
            794672, 897156, 1012857, 1143480, 1290948, 1457434, 1645392, 1857589,
            -47447340, 47512876, -47447340, 47512876, -47447340, 47512876, -47447340, 47512876,
            -47447340, 47512876, -47447340, 47512876, -47447340, 47512876, -47447340, 47512876,
            -53869905, 60685810, -65076904, 67043178, -66256946, 63176952, -57475509, 49676897,
            -39846646, 28640110, -16188356, 3277812, 9894914, -22543391, 34536547, -45022410,
            -59178359, 66846423, -64094308, 51839458, -31523607, 6554579, 19528709, -42531961,
            59243895, -66780887, 64159844, -51773922, 31589143, -6489043, -19463173, 42597497,
            -63176095, 65142734, -44958222, 9831325, 28703756, -57539850, 67043080, -53805400,
            22545206, 16317442, -49675410, 66387531, -60555414, 34472623, 3341343, -39910460,
            -65797576, 55771335, -12976979, -37223444, 65863112, -55705799, 13042515, 37288980,
            -65797576, 55771335, -12976979, -37223444, 65863112, -55705799, 13042515, 37288980,
            -66977266, 39911861, 22608908, -65076561, 49676536, 9894972, -60619978, 57540658,
            -3212142, -53869667, 63242090, -16188150, -45022239, 66387624, -28574305, -34470914,
            -66780702, 19464841, 51903533, -59178908, -6552697, 64224489, -42467625, -31587333,
            66846238, -19399305, -51837997, 59244444, 6618233, -64158953, 42533161, 31652869,
            -65076811, -3275978, 66387210, -22479374, -57539644, 45023382, 39975938, -60620552,
            -16252003, 67042719, -9765551, -63175826, 34472280, 49740812, -53870542, -28638239,
            -61996665, -25623630, 62062201, 25689166, -61996665, -25623630, 62062201, 25689166,
            -61996665, -25623630, 62062201, 25689166, -61996665, -25623630, 62062201, 25689166,
            -57540264, -45022220, 39911474, 60685343, -16187829, -66976970, -9829642, 63241714,
            34536508, -49676138, -53869570, 28639480, 65141859, -3211873, -66321745, -22543506,
            -51838679, -59177989, 6554082, 64224631, 42597421, -31522916, -66780281, -19463401,
            51904215, 59243525, -6488546, -64159095, -42531885, 31588452, 66845817, 19528937,
            -45022984, -66321468, -28638410, 34537422, 67042450, 39976035, -22478998, -65076490,
            -49675295, 9830744, 60685727, 57605122, 3341810, -53870155, -63175692, -16252241,
            -37224249, -65797293, -55770132, -13041096, 37289785, 65862829, 55835668, 13106632,
            -37224249, -65797293, -55770132, -13041096, 37289785, 65862829, 55835668, 13106632,
            -28639082, -57539921, -66976799, -53869628, -22543775, 16252978, 49741298, 66387043,
            60685324, 34536714, -3211512, -39911080, -63175882, -65076226, -45022354, -9829963,
            -19464092, -42532382, -59178217, -66780205, -64158725, -51838073, -31587703, -6553303,
            19529628, 42597918, 59243753, 66845741, 64224261, 51903609, 31653239, 6618839,
            -9830350, -22544136, -34471499, -45022623, -53869834, -60619922, -65076284, -66976780,
            -66321410, -63175711, -57539683, -49675466, -39910737, -28638706, -16252584, -3276650,
        ];
        Array.Copy(nonZero, 0, t, 136, nonZero.Length);
        return t;
    }

    private static readonly short[] Coef2Table =
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -2, -2, -2, -2, -2, -2, -2, -2, -2, -3, -3, -3,
        -3, -3, -3, -3, -3, -3, -3, -3, -3, -3, -3, -3, -3, -2, -2, -2,
        -2, -1, -1, -1, 0, 0, 0, 0, 1, 1, 2, 3, 3, 4, 5, 6,
        7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 20, 21, 22, 23,
        24, 25, 26, 27, 28, 29, 29, 30, 31, 31, 32, 32, 32, 32, 32, 32,
        31, 31, 30, 29, 28, 27, 25, 23, 22, 20, 17, 15, 12, 9, 6, 2,
        0, -4, -8, -12, -17, -21, -26, -31, -36, -41, -46, -52, -57, -63, -69, -74,
        -80, -86, -91, -97, -102, -108, -113, -118, -123, -128, -132, -136, -140, -144, -147, -149,
        -151, -153, -154, -155, -155, -155, -154, -152, -149, -146, -142, -138, -132, -126, -119, -111,
        -102, -93, -82, -71, -58, -45, -31, -16, -1, 15, 33, 51, 70, 90, 111, 133,
        155, 178, 202, 227, 252, 278, 304, 331, 358, 385, 413, 442, 470, 499, 527, 556,
        585, 614, 643, 671, 700, 728, 756, 783, 810, 836, 862, 887, 911, 934, 957, 979,
        1000, 1020, 1038, 1056, 1073, 1088, 1102, 1115, 1127, 1138, 1147, 1154, 1161, 1166, 1169, 1171,
        1172, 1171, 1169, 1166, 1161, 1154, 1147, 1138, 1127, 1115, 1102, 1088, 1073, 1056, 1038, 1020,
        1000, 979, 957, 934, 911, 887, 862, 836, 810, 783, 756, 728, 700, 671, 643, 614,
        585, 556, 527, 499, 470, 442, 413, 385, 358, 331, 304, 278, 252, 227, 202, 178,
        155, 133, 111, 90, 70, 51, 33, 15, -1, -16, -31, -45, -58, -71, -82, -93,
        -102, -111, -119, -126, -132, -138, -142, -146, -149, -152, -154, -155, -155, -155, -154, -153,
        -151, -149, -147, -144, -140, -136, -132, -128, -123, -118, -113, -108, -102, -97, -91, -86,
        -80, -74, -69, -63, -57, -52, -46, -41, -36, -31, -26, -21, -17, -12, -8, -4,
        0, 2, 6, 9, 12, 15, 17, 20, 22, 23, 25, 27, 28, 29, 30, 31,
        31, 32, 32, 32, 32, 32, 32, 31, 31, 30, 29, 29, 28, 27, 26, 25,
        24, 23, 22, 21, 20, 18, 17, 16, 15, 14, 13, 12, 11, 10, 9, 8,
        7, 6, 5, 4, 3, 3, 2, 1, 1, 0, 0, 0, 0, -1, -1, -1,
        -2, -2, -2, -2, -3, -3, -3, -3, -3, -3, -3, -3, -3, -3, -3, -3,
        -3, -3, -3, -3, -2, -2, -2, -2, -2, -2, -2, -2, -2, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];
}

public sealed class CrowdEogAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.crowd.eog";
    public string DisplayName => "Crowd EOG Audio";
    public string EngineFamily => "Crowd";
    public IReadOnlyList<string> KnownExtensions => [".eog", ".amb"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 12 || source.Length < 12)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x004D5243) // "CRM\0"
                return FormatProbeResult.NoMatch(FormatId);
            if (source.ReadUInt32LE(8) != 0x5367674F) // "OggS"
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["Crowd EOG (Ogg Vorbis)"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 12 || source.ReadUInt32LE(0) != 0x004D5243 || source.ReadUInt32LE(8) != 0x5367674F)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Crowd EOG header.", virtualName);
            byte[] ogg = new byte[Size(source.Length - 8, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(8, ogg, context.CancellationToken).ConfigureAwait(false);
            return Result<DecodedAudio>.Ok(new DecodedAudio(ogg, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}

public sealed class CyberworksTinkAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.cyberworks.tink";
    public string DisplayName => "Cyberworks TINK Audio";
    public string EngineFamily => "Cyberworks";
    public IReadOnlyList<string> KnownExtensions => [".tink", ".j0", ".k0", ".u0"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 16 || source.Length < 16)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            uint s0 = source.ReadUInt32LE(0);
            uint sC = source.ReadUInt32LE(0xC);
            if (s0 is 0x6B6E6954 or 0x676E6F53 || sC is 0x6B6E6954 or 0x676E6F53) // "Tink" / "Song"
                return new FormatProbeResult(FormatId, 0.94, ["Cyberworks TINK Ogg"], IsProtected: true);
            return FormatProbeResult.NoMatch(FormatId);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 16)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "TINK stream too short.", virtualName);
            uint s0 = source.ReadUInt32LE(0);
            uint sC = source.ReadUInt32LE(0xC);
            bool hasLeadingMagic = s0 is 0x6B6E6954 or 0x676E6F53;
            if (!hasLeadingMagic && sC is not (0x6B6E6954 or 0x676E6F53))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid TINK header.", virtualName);

            string? rawKey = null;
            context.Keys?.TryGetValue("cyberworks", "tink_key", out rawKey);
            byte[]? key = TryGetHexKey(rawKey);
            if (key is null || key.Length < 2)
                return Result<DecodedAudio>.Fail(DiagnosticCode.KeyRequired, "Cyberworks TINK audio requires 'tink_key' hex key material.", virtualName);

            long payloadOffset = hasLeadingMagic ? 0x10 : 0x04;
            int outLen = Size(source.Length - payloadOffset + 4, context.Limits.MaxMemoryCacheBytes);
            byte[] data = new byte[outLen];
            data[0] = (byte)'O'; data[1] = (byte)'g'; data[2] = (byte)'g'; data[3] = (byte)'S';
            if (hasLeadingMagic)
            {
                await source.ReadExactlyAtAsync(0x10, data.AsMemory(4), context.CancellationToken).ConfigureAwait(false);
            }
            else
            {
                await source.ReadExactlyAtAsync(0x04, data.AsMemory(4, 0x0C), context.CancellationToken).ConfigureAwait(false);
                if (data.Length > 0x10)
                    await source.ReadExactlyAtAsync(0x10, data.AsMemory(0x10), context.CancellationToken).ConfigureAwait(false);
            }

            int cryptEnd = Math.Min(0xE1F, data.Length);
            int k = 0;
            for (int i = 4; i < cryptEnd; i++)
            {
                data[i] ^= key[k++];
                if (k >= key.Length) k = 1;
            }
            return Result<DecodedAudio>.Ok(new DecodedAudio(data, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static byte[]? TryGetHexKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string cleaned = raw.Replace(" ", "").Replace("-", "").Replace(":", "");
        if (cleaned.Length < 4 || (cleaned.Length & 1) != 0) return null;
        try { return Convert.FromHexString(cleaned); }
        catch (FormatException) { return null; }
    }
}

public sealed class EushullyAogAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.eushully.aog";
    public string DisplayName => "Eushully AOG Audio";
    public string EngineFamily => "Eushully";
    public IReadOnlyList<string> KnownExtensions => [".aog"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x18 || source.Length < 0x18)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x47474F41 || source.ReadUInt32LE(0x14) != 0x5367674F)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["Eushully AOGG (Ogg Vorbis)"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x18 || source.ReadUInt32LE(0) != 0x47474F41 || source.ReadUInt32LE(0x14) != 0x5367674F)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Eushully AOGG header.", virtualName);
            byte[] ogg = new byte[Size(source.Length - 0x14, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0x14, ogg, context.CancellationToken).ConfigureAwait(false);
            return Result<DecodedAudio>.Ok(new DecodedAudio(ogg, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}

public sealed class IvoryCtrkAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.ivory.ctrk";
    public string DisplayName => "Ivory cTRK Audio";
    public string EngineFamily => "Ivory";
    public IReadOnlyList<string> KnownExtensions => [".trk", ".ctrk"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x24 || source.Length < 0x24)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            uint s0 = source.ReadUInt32LE(0);
            int off = s0 == 0x20585066 ? 8 : 0; // "fPX "
            if (off + 0x24 > source.Length || off + 0x24 > limits.MaxProbeBytes)
                return FormatProbeResult.NoMatch(FormatId);
            if (source.ReadUInt32LE(off) != 0x4B525463) // "cTRK"
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["Ivory cTRK Audio"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            int startOff = source.ReadUInt32LE(0) == 0x20585066 ? 8 : 0;
            if (source.Length < startOff + 0x24)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "cTRK stream too short.", virtualName);
            byte[] h = new byte[0x24];
            await source.ReadExactlyAtAsync(startOff, h, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(0, 4)) != 0x4B525463)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid cTRK magic.", virtualName);

            int totalChunk = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(4, 4));
            int hdrLen = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(0xC, 4));
            int sampleCount = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(0x10, 4));
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(0x14, 4));
            int channels = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x1A, 2));
            int bits = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x1C, 2));
            int type = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x1E, 2));
            if (hdrLen < 0x20 || totalChunk < hdrLen || channels is < 1 or > 8 || sampleRate == 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid cTRK header fields.", virtualName);

            long dataOffset = checked(startOff + hdrLen);
            int dataLen = Size(checked(totalChunk - hdrLen), context.Limits.MaxMemoryCacheBytes);
            Bounds(dataOffset, dataLen, source.Length);

            if (type == 0)
            {
                if (bits is not (8 or 16 or 24 or 32))
                    return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid cTRK PCM bit depth.", virtualName);
                byte[] pcm = new byte[dataLen];
                await source.ReadExactlyAtAsync(dataOffset, pcm, context.CancellationToken).ConfigureAwait(false);
                byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, sampleRate, channels, bits, context.Limits.MaxMemoryCacheBytes);
                return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, channels, bits, ".wav"));
            }
            if (type == 3)
            {
                byte[] ogg = new byte[dataLen];
                await source.ReadExactlyAtAsync(dataOffset, ogg, context.CancellationToken).ConfigureAwait(false);
                return Result<DecodedAudio>.Ok(new DecodedAudio(ogg, "ogg", SuggestedExtension: ".ogg"));
            }
            if (type != 2)
                return Result<DecodedAudio>.Fail(DiagnosticCode.UnsupportedVariant, $"Unsupported cTRK audio type ({type}).", virtualName);

            if (sampleCount < 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid cTRK sample count.", virtualName);

            byte[] encoded = new byte[dataLen];
            await source.ReadExactlyAtAsync(dataOffset, encoded, context.CancellationToken).ConfigureAwait(false);
            int blockAlign = checked(2 * channels);
            byte[] outPcm = new byte[Size(checked((long)sampleCount * blockAlign), context.Limits.MaxMemoryCacheBytes)];
            int[] refs = new int[channels];
            int bitPos = 0;
            int totalBits = encoded.Length * 8;

            int GetBits(int count)
            {
                if (bitPos + count > totalBits) return -1;
                int v = 0;
                for (int i = 0; i < count; i++, bitPos++)
                    v = (v << 1) | ((encoded[bitPos >> 3] >> (7 - (bitPos & 7))) & 1);
                return v;
            }

            int dstBlock = 0;
            int remaining = sampleCount;
            while (remaining > 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int blockCount = Math.Min(remaining, 28);
                remaining -= blockCount;
                for (int c = 0; c < channels; c++)
                {
                    int sample = refs[c];
                    int first = GetBits(8);
                    int shift = GetBits(4);
                    int firstShift = GetBits(4);
                    if (first < 0 || shift < 0 || firstShift < 0)
                        return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated cTRK block header.", virtualName);
                    int diff = first << ((firstShift & 7) + 1);
                    sample = (firstShift & 8) != 0 ? Math.Max(-32768, sample - diff) : Math.Min(0x7FFF, sample + diff);

                    int dst = dstBlock + 2 * c;
                    for (int i = 0; i < blockCount; i++)
                    {
                        int nibble = GetBits(4);
                        if (nibble < 0)
                            return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated cTRK sample stream.", virtualName);
                        if ((nibble & 8) != 0)
                            sample = Math.Max(-32768, sample - (((((nibble & 7) ^ 7) + 1) & 0xFF) << shift));
                        else
                            sample = Math.Min(0x7FFF, sample + ((nibble & 7) << shift));
                        BinaryPrimitives.WriteInt16LittleEndian(outPcm.AsSpan(dst, 2), (short)sample);
                        dst += blockAlign;
                    }
                    refs[c] = sample;
                }
                dstBlock += blockCount * blockAlign;
            }

            byte[] outWav = ClassicWavHelper.CreatePcmWav(outPcm, sampleRate, channels, 16, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(outWav, "wav", (int)sampleRate, channels, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}

public sealed class KidWafAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.kid.waf";
    public string DisplayName => "KID WAF Audio";
    public string EngineFamily => "KID";
    public IReadOnlyList<string> KnownExtensions => [".waf"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x38 || source.Length < 0x38)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x00464157) // "WAF\0"
                return FormatProbeResult.NoMatch(FormatId);
            int ch = source.ReadUInt16LE(6);
            uint rate = source.ReadUInt32LE(8);
            int adpcmLen = source.ReadInt32LE(0x34);
            if (ch is < 1 or > 2 || rate == 0 || adpcmLen < 0 || 0x38L + adpcmLen > source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["KID WAF MS-ADPCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x38)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "WAF stream too short.", virtualName);
            byte[] h = new byte[0x38];
            await source.ReadExactlyAtAsync(0, h, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(0, 4)) != 0x00464157)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid WAF magic.", virtualName);
            ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(6, 2));
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(8, 4));
            uint avgBytes = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(0xC, 4));
            ushort blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x10, 2));
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x12, 2));
            int adpcmLen = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(0x34, 4));
            if (channels is < 1 or > 2 || sampleRate == 0 || blockAlign == 0 || adpcmLen < 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid WAF header fields.", virtualName);

            Bounds(0x38, adpcmLen, source.Length);
            byte[] adpcm = new byte[Size(adpcmLen, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0x38, adpcm, context.CancellationToken).ConfigureAwait(false);
            byte[] wav = ClassicWavHelper.CreateMsAdpcmWav(adpcm, channels, sampleRate, avgBytes, blockAlign, bits, h.AsSpan(0x14, 0x20), context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, channels, bits, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}

public sealed class LeafGAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.leaf.g";
    public string DisplayName => "Leaf G Ogg Audio";
    public string EngineFamily => "Leaf";
    public IReadOnlyList<string> KnownExtensions => [".g"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".g", StringComparison.OrdinalIgnoreCase) || limits.MaxProbeBytes < 0x1C || source.Length < 0x1C)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            Span<byte> h = stackalloc byte[0x1C];
            source.ReadExactlyAt(0, h);
            if (h[..4].SequenceEqual("OggS"u8) || h[..4].SequenceEqual("RIFF"u8))
                return FormatProbeResult.NoMatch(FormatId);
            if (h[4] != 0 || h[5] != 2 || BinaryPrimitives.ReadInt64LittleEndian(h.Slice(6, 8)) != 0 || h[0x1A] == 0)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.90, ["Leaf G (stripped Ogg Vorbis)"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            byte[] raw = new byte[Size(source.Length, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0, raw, context.CancellationToken).ConfigureAwait(false);
            if (raw.Length < 0x1C || raw[4] != 0 || raw[5] != 2 || BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(6, 8)) != 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Leaf G header.", virtualName);

            using var output = new MemoryStream(Math.Min(raw.Length + 64, checked((int)Math.Min(int.MaxValue, context.Limits.MaxMemoryCacheBytes))));
            byte[] page = new byte[0x10000];
            int pos = 0;
            int state = 0; // 0=Header, 1=Comment, 2=Setup, 3=Payload, 4=Broken

            while (pos < raw.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int take = Math.Min(0x1B, raw.Length - pos);
                Buffer.BlockCopy(raw, pos, page, 0, take);
                pos += take;
                int pageLen = take;
                if (take < 0x1B)
                {
                    output.Write(page, 0, pageLen);
                    break;
                }
                "OggS"u8.CopyTo(page.AsSpan(0, 4));
                int segCount = page[0x1A];
                if (segCount == 0)
                {
                    UpdatePageCrc(page, pageLen);
                    output.Write(page, 0, pageLen);
                    continue;
                }
                int segRead = Math.Min(segCount, raw.Length - pos);
                Buffer.BlockCopy(raw, pos, page, pageLen, segRead);
                pos += segRead;
                pageLen += segRead;
                if (segRead < segCount)
                {
                    UpdatePageCrc(page, pageLen);
                    output.Write(page, 0, pageLen);
                    break;
                }

                int segSize = 0;
                for (int i = 0; i < segCount; i++) segSize += page[0x1B + i];

                if (state == 0 && pos + 2 <= raw.Length && segSize >= 2)
                {
                    byte id = raw[pos++];
                    byte next = raw[pos++];
                    page[pageLen++] = id;
                    segSize -= 2;
                    if (id == 1)
                    {
                        "vorbis"u8.CopyTo(page.AsSpan(pageLen, 6));
                        pageLen += 6;
                        page[0x1B] = (byte)(page[0x1B] + 5);
                        state = 1;
                    }
                    else { page[pageLen++] = next; state = 4; }
                }
                else if (state == 1 && pos + 2 <= raw.Length && segSize >= 2)
                {
                    byte id = raw[pos++];
                    byte next = raw[pos++];
                    page[pageLen++] = id;
                    segSize -= 2;
                    if (id == 3)
                    {
                        "vorbis"u8.CopyTo(page.AsSpan(pageLen, 6));
                        pageLen += 6;
                        int commentRest = Math.Max(0, page[0x1B] - 2);
                        int copyC = Math.Min(commentRest, raw.Length - pos);
                        Buffer.BlockCopy(raw, pos, page, pageLen, copyC);
                        pos += copyC;
                        pageLen += copyC;
                        segSize -= copyC;
                        page[0x1B] = (byte)(page[0x1B] + 5);
                        state = 2;
                        if (segSize > 0 && pos + 2 <= raw.Length && segSize >= 2)
                        {
                            byte id2 = raw[pos++];
                            byte next2 = raw[pos++];
                            page[pageLen++] = id2;
                            segSize -= 2;
                            if (id2 == 5)
                            {
                                "vorbis"u8.CopyTo(page.AsSpan(pageLen, 6));
                                pageLen += 6;
                                page[0x1B + segCount - 1] = (byte)(page[0x1B + segCount - 1] + 5);
                                state = 3;
                            }
                            else { page[pageLen++] = next2; state = 4; }
                        }
                    }
                    else { page[pageLen++] = next; state = 4; }
                }
                else if (state == 2 && pos + 2 <= raw.Length && segSize >= 2)
                {
                    byte id = raw[pos++];
                    byte next = raw[pos++];
                    page[pageLen++] = id;
                    segSize -= 2;
                    if (id == 5)
                    {
                        "vorbis"u8.CopyTo(page.AsSpan(pageLen, 6));
                        pageLen += 6;
                        page[0x1B + segCount - 1] = (byte)(page[0x1B + segCount - 1] + 5);
                        state = 3;
                    }
                    else { page[pageLen++] = next; state = 4; }
                }

                int rem = Math.Clamp(segSize, 0, raw.Length - pos);
                if (pageLen + rem > page.Length)
                    return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Leaf G Ogg page overflow.", virtualName);
                Buffer.BlockCopy(raw, pos, page, pageLen, rem);
                pos += rem;
                pageLen += rem;
                UpdatePageCrc(page, pageLen);
                if (output.Length + pageLen > context.Limits.MaxMemoryCacheBytes)
                    return Result<DecodedAudio>.Fail(DiagnosticCode.ResourceLimitExceeded, "Leaf G output exceeds memory limit.", virtualName);
                output.Write(page, 0, pageLen);
            }

            return Result<DecodedAudio>.Ok(new DecodedAudio(output.ToArray(), "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static void UpdatePageCrc(byte[] page, int length)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(0x16, 4), 0);
        uint crc = ClassicWavHelper.ComputeOggCrc32(page.AsSpan(0, length));
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(0x16, 4), crc);
    }
}

public sealed class LeafP16AudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.leaf.p16";
    public string DisplayName => "Leaf P16 Raw PCM";
    public string EngineFamily => "Leaf";
    public IReadOnlyList<string> KnownExtensions => [".p16"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".p16", StringComparison.OrdinalIgnoreCase)
            || source.Length < 2 || (source.Length & 1) != 0)
            return FormatProbeResult.NoMatch(FormatId);
        return new FormatProbeResult(FormatId, 0.85, ["Leaf P16 (44.1kHz mono PCM16)"]);
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 2 || (source.Length & 1) != 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid P16 PCM length.", virtualName);
            byte[] pcm = new byte[Size(source.Length, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0, pcm, context.CancellationToken).ConfigureAwait(false);
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, 44100, 1, 16, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", 44100, 1, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}

public sealed class LeafWAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.leaf.w";
    public string DisplayName => "Leaf W Audio";
    public string EngineFamily => "Leaf";
    public IReadOnlyList<string> KnownExtensions => [".w"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".w", StringComparison.OrdinalIgnoreCase) || limits.MaxProbeBytes < 0x12 || source.Length < 0x12)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            Span<byte> h = stackalloc byte[0x12];
            source.ReadExactlyAt(0, h);
            if (!TryParse(h, source.Length, out _, out _, out _, out _))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.90, ["Leaf W PCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x12)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Leaf W stream too short.", virtualName);
            byte[] h = new byte[0x12];
            await source.ReadExactlyAtAsync(0, h, context.CancellationToken).ConfigureAwait(false);
            if (!TryParse(h, source.Length, out uint rate, out int ch, out int bps, out uint pcmSize))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Leaf W header.", virtualName);
            byte[] pcm = new byte[Size(pcmSize, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0x12, pcm, context.CancellationToken).ConfigureAwait(false);
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, rate, ch, bps, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)rate, ch, bps, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static bool TryParse(ReadOnlySpan<byte> h, long length, out uint rate, out int ch, out int bps, out uint pcmSize)
    {
        ch = h[0];
        int align = h[1];
        rate = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(2, 2));
        bps = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(4, 2));
        uint avg = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(6, 4));
        pcmSize = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(0xA, 4));
        return pcmSize > 0 && avg > 0 && bps >= 8 && ch is >= 1 and <= 8
            && (uint)align * rate == avg && (long)pcmSize + 0x12 == length;
    }
}

public sealed class ShiinaRioPadAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.shiinario.pad";
    public string DisplayName => "ShiinaRio PAD Audio";
    public string EngineFamily => "ShiinaRio";
    public IReadOnlyList<string> KnownExtensions => [".pad"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x2C || source.Length < 0x2C)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x00444150) // "PAD\0"
                return FormatProbeResult.NoMatch(FormatId);
            int ch = source.ReadUInt16LE(0x16);
            int pcmSize = source.ReadInt32LE(0x28);
            if (ch is < 1 or > 2 || pcmSize < 0)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["ShiinaRio PAD ADPCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x2C)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "PAD stream too short.", virtualName);
            byte[] header = new byte[0x2C];
            await source.ReadExactlyAtAsync(0, header, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != 0x00444150)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid PAD magic.", virtualName);

            int channels = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x16, 2));
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x18, 4));
            int pcmSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x28, 4));
            if (channels is < 1 or > 2 || sampleRate == 0 || pcmSize < 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid PAD header fields.", virtualName);

            byte[] input = new byte[Size(source.Length - 0x2C, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0x2C, input, context.CancellationToken).ConfigureAwait(false);

            int totalOut = Size(checked((long)0x2C + pcmSize), context.Limits.MaxMemoryCacheBytes);
            byte[] wav = new byte[totalOut];
            Buffer.BlockCopy(header, 0, wav, 0, 0x2C);
            "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(pcmSize + 0x24)));

            double[] f0 = [0.0, 0.9375, 1.796875, 1.53125, 1.90625];
            double[] f1 = [0.0, 0.0, -0.8125, -0.859375, -0.9375];
            double[] leftSamples = new double[28];
            double[] rightSamples = new double[28];
            double lPrev1 = 0, lPrev2 = 0, rPrev1 = 0, rPrev2 = 0;

            int src = 0;
            int dst = 0x2C;
            int outEnd = 0x2C + pcmSize;
            while (src < input.Length && dst < outEnd)
            {
                byte marker = input[src++];
                if (marker == 0xFF)
                    break;
                if (src >= input.Length)
                    return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated PAD block.", virtualName);
                int c0 = input[src++];
                int filtL = Math.Clamp(c0 >> 4, 0, 4);
                int shiftL = c0 & 0x0F;
                int filtR = 0, shiftR = 0;
                if (channels == 2)
                {
                    if (src + 2 > input.Length)
                        return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated stereo PAD block header.", virtualName);
                    int next = input[src + 1];
                    shiftR = next & 0x0F;
                    filtR = Math.Clamp(next >> 4, 0, 4);
                    src += 2;
                }
                if (src + 14 * channels > input.Length)
                    return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated PAD block payload.", virtualName);

                for (int i = 0; i < 14; i++)
                {
                    int b = input[src++];
                    int s0 = (b & 0x0F) << 12;
                    if ((s0 & 0x8000) != 0) s0 |= ~0xFFFF;
                    int s1 = (b & 0xF0) << 8;
                    if ((s1 & 0x8000) != 0) s1 |= ~0xFFFF;
                    leftSamples[i * 2] = s0 >> shiftL;
                    leftSamples[i * 2 + 1] = s1 >> shiftL;
                }
                if (channels == 2)
                {
                    for (int i = 0; i < 14; i++)
                    {
                        int b = input[src++];
                        int s0 = (b & 0x0F) << 12;
                        if ((s0 & 0x8000) != 0) s0 |= ~0xFFFF;
                        int s1 = (b & 0xF0) << 8;
                        if ((s1 & 0x8000) != 0) s1 |= ~0xFFFF;
                        rightSamples[i * 2] = s0 >> shiftR;
                        rightSamples[i * 2 + 1] = s1 >> shiftR;
                    }
                }
                for (int i = 0; i < 28 && dst + 2 <= outEnd; i++)
                {
                    double lVal = leftSamples[i] + lPrev1 * f0[filtL] + lPrev2 * f1[filtL];
                    lPrev2 = lPrev1;
                    lPrev1 = lVal;
                    BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)Math.Clamp(lVal + 0.5, short.MinValue, short.MaxValue));
                    dst += 2;
                    if (channels == 2 && dst + 2 <= outEnd)
                    {
                        double rVal = rightSamples[i] + rPrev1 * f0[filtR] + rPrev2 * f1[filtR];
                        rPrev2 = rPrev1;
                        rPrev1 = rVal;
                        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)Math.Clamp(rVal + 0.5, short.MinValue, short.MaxValue));
                        dst += 2;
                    }
                }
            }

            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, channels, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}
