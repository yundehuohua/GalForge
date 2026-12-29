// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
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
