namespace GalForge.Engines.Tests.Classic;

public class EushullyAgfImageTests
{
    private static byte[] Build(int depth, byte[] color, byte[] palette, byte[]? alpha = null)
    {
        byte[] header = [.. new byte[16], .. I(40), .. I(2), .. I(2), 1, 0, (byte)depth, 0, .. new byte[24], .. palette];
        int n = header.Length, m = color.Length;
        byte[] opacity = alpha == null ? [] :
            [.. "ACIF"u8, .. I(2), .. I(0), .. I(4), .. I(2), .. I(2), .. I(4), .. I(4), .. I(4), .. alpha];
        return [.. "ACGF"u8, .. I(alpha == null ? 1 : 2), .. I(0), .. I(n), .. I(n), .. I(n),
            .. header, .. I(m), .. I(m), .. I(m), .. color, .. opacity];
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public async Task BottomUpIndicesWithTopDownOpacity(int depth)
    {
        byte[] data = Build(depth, depth == 4 ? [0x10,0,0,0, 0x01,0,0,0] : [1,0,0,0, 0,1,0,0],
            [3,2,1,0, 6,5,4,0], [0,64,192,255]);
        using var source = new MemoryBinarySource(data);
        using var set = (await new EushullyAgfImageDecoder().DecodeAsync("a.agf", source, Default)).Value;
        Assert.Equal((byte[])[1,2,3,0, 4,5,6,64, 4,5,6,192, 1,2,3,255], set.Images.Single().Pixels);
    }

    [Fact]
    public async Task HandlesPaddedRgbAndBoundedLiteralStream()
    {
        byte[] data = Build(24, [3,2,1,6,5,4,0,0, 9,8,7,12,11,10,0,0], []);
        Array.Clear(data, 0, 4);
        byte[] packed = [.. data[..88], .. I(18), 255, .. data[92..100], 255, .. data[100..]];
        var decoder = new EushullyAgfImageDecoder();
        foreach (var bytes in new[] { data, packed })
        {
            using var source = new MemoryBinarySource(bytes);
            Assert.False(decoder.Probe("a.dat", source, Default.Limits).IsMatch);
            using var set = (await decoder.DecodeAsync("a.agf", source, Default)).Value;
            Assert.Equal((byte[])[7,8,9,255, 10,11,12,255, 1,2,3,255, 4,5,6,255], set.Images.Single().Pixels);
            var small = new OperationContext { Limits = new() { MaxDecodedImageBytes = 15 } };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.agf", source, small)).Error?.Code);
        }
    }

    [Fact]
    public async Task RejectsMissingPaletteInvalidLengthsAndTruncatedSections()
    {
        byte[] file = Build(8, new byte[8], new byte[4], new byte[4]);
        byte[] huge = (byte[])file.Clone();
        I(int.MaxValue).CopyTo(huge, 20);
        foreach (byte[] bad in new[] { Build(8, new byte[8], []), huge, file[..^1], file[..82], file[..^30] })
        {
            using var source = new MemoryBinarySource(bad);
            Assert.False((await new EushullyAgfImageDecoder().DecodeAsync("x.agf", source, Default)).IsSuccess);
        }
    }
}
