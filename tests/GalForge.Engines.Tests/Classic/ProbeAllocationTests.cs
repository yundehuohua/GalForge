namespace GalForge.Engines.Tests.Classic;

public sealed class ProbeAllocationTests
{
    [Fact]
    public void RepeatedMissesReuseImmutableResultsPerFormat()
    {
        using var source = new MemoryBinarySource(Array.Empty<byte>());
        var image = new TlgImageDecoder();
        var archive = new ZipGameArchiveFormat();
        var first = image.Probe("sample", source, Default.Limits);
        Assert.False(first.IsMatch);
        Assert.Same(first, image.Probe("other.tlg", source, Default.Limits));
        Assert.Equal(image.FormatId, first.FormatId);
        var other = archive.Probe("other.zip", source, Default.Limits);
        Assert.Equal(archive.FormatId, other.FormatId);
        Assert.NotSame(first, other);
    }
}
