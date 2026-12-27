using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class MioAudioTests
{
    [Fact]
    public async Task DecodesSyntheticLosslessMioToWav()
    {
        byte[] mio = BuildMio();
        var decoder = new MioAudioDecoder();
        using var source = new MemoryBinarySource(mio);

        Assert.True(decoder.Probe("bgm01.mio", source, ResourceLimits.Default).IsMatch);
        var result = await decoder.DecodeAsync("bgm01.mio", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        DecodedAudio audio = result.Value;
        Assert.Equal("wav", audio.ContainerFormat);
        Assert.Equal(".wav", audio.SuggestedExtension);
        Assert.Equal(44100, audio.SampleRate);
        Assert.Equal(1, audio.Channels);
        Assert.Equal(8, audio.BitsPerSample);
        Assert.Equal(44 + 16, audio.Data.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(audio.Data, 0, 4));
        Assert.True(audio.Data.AsSpan(44).IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public async Task DecodesSyntheticLossless16BitMioToWav()
    {
        byte[] mio = BuildMio(bits: 16);
        using var source = new MemoryBinarySource(mio);

        var result = await new MioAudioDecoder().DecodeAsync("bgm02.mio", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(16, result.Value.BitsPerSample);
        Assert.Equal(44 + 32, result.Value.Data.Length);
        Assert.True(result.Value.Data.AsSpan(44).IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public async Task RejectsMioWithNemesisArchitecture()
    {
        byte[] mio = BuildMio(architecture: -16);
        using var source = new MemoryBinarySource(mio);

        Assert.True(new MioAudioDecoder().Probe("bgm01.mio", source, ResourceLimits.Default).IsMatch);
        var result = await new MioAudioDecoder().DecodeAsync("bgm01.mio", source, OperationContext.Default);
        Assert.False(result.IsSuccess);
    }

    private static byte[] BuildMio(int architecture = -4, int bits = 8)
    {
        byte[] data = new byte[0xb3];
        "Entis\x1a"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 0x03000100);
        "Music Interleaved and Orthogonal"u8.CopyTo(data.AsSpan(0x10));

        "Header  "u8.CopyTo(data.AsSpan(0x40));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0x48, 8), 0x38);
        "SoundInf"u8.CopyTo(data.AsSpan(0x50));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0x58, 8), 40);
        int info = 0x60;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(info, 4), 0x00020300);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(info + 4, 4), 0x03020000);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(info + 8, 4), architecture);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(info + 12, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(info + 16, 4), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(info + 20, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(info + 24, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(info + 28, 4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(info + 32, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(info + 36, 4), (uint)bits);

        "Stream  "u8.CopyTo(data.AsSpan(0x88));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0x90, 8), 27);
        "SoundStm"u8.CopyTo(data.AsSpan(0x98));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0xa0, 8), 11);
        data[0xa8] = 1;
        data[0xa9] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0xac, 4), 16);
        // First symbol 0 occupies eight zero bits; gamma(16) is 101010100.
        data[0xb0] = 0x00;
        data[0xb1] = 0xaa;
        data[0xb2] = bits == 16 ? (byte)0x80 : (byte)0x00;
        return data;
    }
}
