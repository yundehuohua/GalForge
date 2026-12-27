using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class BgiAudioTests
{
    [Fact]
    public async Task DecodesBgiBwAudioWrapperToOgg()
    {
        byte[] ogg = [.. "OggS"u8, 0x00, 0x02, .. Enumerable.Range(0, 96).Select(i => (byte)(i * 7 + 3))];
        byte[] bw = BuildBw(ogg);
        var decoder = new BgiAudioDecoder();
        using var source = new MemoryBinarySource(bw);

        Assert.True(decoder.Probe("se_000", source, ResourceLimits.Default).IsMatch);
        var result = await decoder.DecodeAsync("se_000", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("ogg", result.Value.ContainerFormat);
        Assert.Equal(".ogg", result.Value.SuggestedExtension);
        Assert.Equal(44100, result.Value.SampleRate);
        Assert.Equal(2, result.Value.Channels);
        Assert.Equal(ogg, result.Value.Data);
    }

    [Fact]
    public void DoesNotTreatBwAudioAsBsiText()
    {
        byte[] bw = BuildBw([.. "OggS"u8, 0x00, 0x02, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77]);
        using var source = new MemoryBinarySource(bw);

        Assert.False(new BgiTextDecoder().Probe("se_001", source, ResourceLimits.Default).IsMatch);
    }

    [Fact]
    public async Task RejectsBwWrapperWithoutOggPayload()
    {
        byte[] bw = BuildBw([1, 2, 3, 4, 5, 6, 7, 8]);
        using var source = new MemoryBinarySource(bw);

        Assert.False(new BgiAudioDecoder().Probe("se_000", source, ResourceLimits.Default).IsMatch);
        var result = await new BgiAudioDecoder().DecodeAsync("se_000", source, OperationContext.Default);
        Assert.False(result.IsSuccess);
    }

    private static byte[] BuildBw(byte[] ogg)
    {
        byte[] data = new byte[0x40 + ogg.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0x40);
        "bw  "u8.CopyTo(data.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x08), (uint)ogg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x0C), (uint)ogg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x10), 44100);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x14), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x30), 3);
        ogg.CopyTo(data, 0x40);
        return data;
    }
}
