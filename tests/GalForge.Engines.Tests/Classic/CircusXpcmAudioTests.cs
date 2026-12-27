using System.Buffers.Binary;
using System.IO.Compression;

namespace GalForge.Engines.Tests.Classic;

public class CircusXpcmAudioTests
{
    [Fact]
    public async Task RawPcmVariantDecodesToWav()
    {
        byte[] pcm = [0x10, 0x00, 0xF0, 0xFF, 0x20, 0x00, 0xE0, 0xFF, 0x30, 0x00, 0x00, 0x00];
        byte[] xpcm = BuildRawPcm(pcm, channels: 1, sampleRate: 22050, bits: 16);
        using var source = new MemoryBinarySource(xpcm);
        var decoder = new CircusXpcmAudioDecoder();

        Assert.True(decoder.Probe("001.pcm", source, ResourceLimits.Default).IsMatch);
        var result = await decoder.DecodeAsync("001.pcm", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("wav", result.Value.ContainerFormat);
        Assert.Equal(".wav", result.Value.SuggestedExtension);
        Assert.Equal(22050, result.Value.SampleRate);
        Assert.Equal(1, result.Value.Channels);
        byte[] wav = result.Value.Data;
        Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
        Assert.Equal("WAVE"u8.ToArray(), wav[8..12]);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22)));
        Assert.Equal(22050u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal((uint)pcm.Length, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40)));
        Assert.Equal(pcm, wav[44..]);
    }

    [Fact]
    public async Task OggVariantReturnsVorbisPayloadUnchanged()
    {
        byte[] payload = StandardMagicAudioTestsOgg();
        byte[] xpcm = BuildOgg(payload);
        using var source = new MemoryBinarySource(xpcm);
        var decoder = new CircusXpcmAudioDecoder();

        Assert.True(decoder.Probe("001.pcm", source, ResourceLimits.Default).IsMatch);
        var result = await decoder.DecodeAsync("001.pcm", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("ogg", result.Value.ContainerFormat);
        Assert.Equal(".ogg", result.Value.SuggestedExtension);
        Assert.Equal(payload, result.Value.Data);
    }

    [Fact]
    public async Task ZlibVariantDecompressesToWav()
    {
        byte[] pcm = [.. Enumerable.Range(0, 64).Select(i => (byte)(i * 3 + 1))];
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(pcm);
            compressed = ms.ToArray();
        }
        byte[] xpcm = BuildZlibPcm(compressed, channels: 2, sampleRate: 44100, bits: 16);
        using var source = new MemoryBinarySource(xpcm);
        var decoder = new CircusXpcmAudioDecoder();

        Assert.True(decoder.Probe("0000.pcm", source, ResourceLimits.Default).IsMatch);
        var result = await decoder.DecodeAsync("0000.pcm", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("wav", result.Value.ContainerFormat);
        Assert.Equal(44100, result.Value.SampleRate);
        Assert.Equal(2, result.Value.Channels);
        Assert.Equal(pcm, result.Value.Data[44..]);
    }

    [Fact]
    public async Task RejectsGarbageXpcm()
    {
        byte[] garbage = [.. "XPCM"u8, .. new byte[40]];
        using var source = new MemoryBinarySource(garbage);
        var decoder = new CircusXpcmAudioDecoder();
        Assert.False(decoder.Probe("001.pcm", source, ResourceLimits.Default).IsMatch);
        Assert.False((await decoder.DecodeAsync("001.pcm", source, OperationContext.Default)).IsSuccess);
    }

    private static byte[] BuildRawPcm(byte[] pcm, int channels, int sampleRate, int bits)
    {
        byte[] data = new byte[28 + pcm.Length];
        "XPCM"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)pcm.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), (uint)(sampleRate * channels * bits / 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(24), (ushort)(channels * bits / 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26), (ushort)bits);
        pcm.CopyTo(data, 28);
        return data;
    }

    private static byte[] BuildOgg(byte[] payload)
    {
        byte[] data = new byte[16 + payload.Length];
        "XPCM"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 123456);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 0x0505);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), (uint)payload.Length);
        payload.CopyTo(data, 16);
        return data;
    }

    private static byte[] BuildZlibPcm(byte[] compressed, int channels, int sampleRate, int bits)
    {
        byte[] data = new byte[32 + compressed.Length];
        "XPCM"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 0x0303);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), (uint)(sampleRate * channels * bits / 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(24), (ushort)(channels * bits / 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26), (ushort)bits);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28), (uint)compressed.Length);
        compressed.CopyTo(data, 32);
        return data;
    }

    private static byte[] StandardMagicAudioTestsOgg()
    {
        byte[] data = new byte[128];
        "OggS"u8.CopyTo(data);
        data[4] = 0;
        data[5] = 2;
        "\x01vorbis"u8.CopyTo(data.AsSpan(28));
        for (int i = 40; i < data.Length; i++) data[i] = (byte)(i * 13 + 5);
        return data;
    }
}
