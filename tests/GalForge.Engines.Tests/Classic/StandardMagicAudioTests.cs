namespace GalForge.Engines.Tests.Classic;

public class StandardMagicAudioTests
{
    [Fact]
    public async Task DecodesExtensionlessOggVorbisAsPassthrough()
    {
        byte[] ogg = OggSample();
        using var source = new MemoryBinarySource(ogg);
        var decoder = new StandardMagicAudioDecoder();

        Assert.True(decoder.Probe("inr-A01-0003", source, ResourceLimits.Default).IsMatch);
        var result = await decoder.DecodeAsync("inr-A01-0003", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("ogg", result.Value.ContainerFormat);
        Assert.Equal(".ogg", result.Value.SuggestedExtension);
        Assert.Equal(ogg, result.Value.Data);
    }

    [Fact]
    public async Task DetectsWavFlacAndId3Mp3ByMagic()
    {
        byte[] wav = [.. "RIFF"u8, 36, 0, 0, 0, .. "WAVEfmt "u8, .. new byte[32]];
        byte[] flac = [.. "fLaC"u8, .. new byte[48]];
        byte[] mp3 = [.. "ID3"u8, 4, 0, 0, 0, 0, 0, 0, .. new byte[40]];
        var decoder = new StandardMagicAudioDecoder();

        foreach (var (bytes, extension, container) in new[]
                 {
                     (wav, ".wav", "wav"),
                     (flac, ".flac", "flac"),
                     (mp3, ".mp3", "mp3")
                 })
        {
            using var source = new MemoryBinarySource(bytes);
            Assert.True(decoder.Probe("track_01", source, ResourceLimits.Default).IsMatch);
            var result = await decoder.DecodeAsync("track_01", source, OperationContext.Default);
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal(container, result.Value.ContainerFormat);
            Assert.Equal(extension, result.Value.SuggestedExtension);
            Assert.Equal(bytes, result.Value.Data);
        }
    }

    [Fact]
    public async Task RejectsOggWithoutVorbisAndUnrelatedData()
    {
        byte[] opus = [.. "OggS"u8, 0, 2, .. new byte[20], .. "OpusHead"u8, .. new byte[32]];
        byte[] random = Enumerable.Range(0, 64).Select(i => (byte)(i * 7 + 1)).ToArray();
        var decoder = new StandardMagicAudioDecoder();
        foreach (byte[] bytes in new[] { opus, random })
        {
            using var source = new MemoryBinarySource(bytes);
            Assert.False(decoder.Probe("voice_01", source, ResourceLimits.Default).IsMatch);
            var result = await decoder.DecodeAsync("voice_01", source, OperationContext.Default);
            Assert.False(result.IsSuccess);
        }
    }

    private static byte[] OggSample()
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
