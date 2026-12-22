using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class SiglusOwpAudioTests
{
    [Fact]
    public async Task SiglusOwpDecodesXor39ToOgg()
    {
        byte[] rawOgg = [.. "OggS"u8, 0x00, 0x02, .. Enumerable.Range(0, 64).Select(i => (byte)(i & 0xFF))];
        byte[] xored = rawOgg.Select(b => (byte)(b ^ 0x39)).ToArray();

        using var src = new MemoryBinarySource(xored);
        var decoder = new SiglusOwpAudioDecoder();
        var probe = decoder.Probe("bgm01.owp", src, ResourceLimits.Default);
        Assert.True(probe.IsMatch);
        Assert.True(probe.Confidence >= 0.95);
        Assert.Equal("xor:0x39", probe.VariantHint);

        var decoded = await decoder.DecodeAsync("bgm01.owp", src, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Equal("ogg", decoded.Value.ContainerFormat);
        Assert.Equal(".ogg", decoded.Value.SuggestedExtension);
        Assert.Equal(rawOgg, decoded.Value.Data);
    }

    [Fact]
    public void SiglusOwpRejectsNonOgg()
    {
        byte[] garbage = Enumerable.Range(0, 48).Select(i => (byte)(i * 7 + 3)).ToArray();
        using var src = new MemoryBinarySource(garbage);
        var probe = new SiglusOwpAudioDecoder().Probe("bgm01.owp", src, ResourceLimits.Default);
        Assert.False(probe.IsMatch);
    }

    [Fact]
    public void SiglusOwpRejectsWrongExtension()
    {
        byte[] rawOgg = [.. "OggS"u8, 0x00, 0x02, .. new byte[32]];
        using var src = new MemoryBinarySource(rawOgg);
        var probe = new SiglusOwpAudioDecoder().Probe("bgm01.bin", src, ResourceLimits.Default);
        Assert.False(probe.IsMatch);
    }
}
