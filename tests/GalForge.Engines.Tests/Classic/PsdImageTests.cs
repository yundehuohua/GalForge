using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class PsdImageTests
{
    [Fact]
    public async Task DecodesRawRgbComposite()
    {
        byte[] psd = BuildPsd(channels: 4, [
            [1, 2, 3, 4],
            [5, 6, 7, 8],
            [9, 10, 11, 12],
            [13, 14, 15, 16]
        ], compression: 0);
        using var source = new MemoryBinarySource(psd);
        var decoder = new PsdImageDecoder();
        Assert.True(decoder.Probe("art.psd", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("art.psd", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((4, 1), (image.Width, image.Height));
        Assert.Equal(new byte[]
        {
            1, 5, 9, 13,
            2, 6, 10, 14,
            3, 7, 11, 15,
            4, 8, 12, 16
        }, image.Pixels);
    }

    [Fact]
    public async Task DecodesPackBitsRle()
    {
        // 4x1 RGB: R = literal 1,2,3,4; G = repeat 9,9,9,9; B = repeat 7,7,8,8.
        byte[] rle = [3, 1, 2, 3, 4, 0xFD, 9, 0xFF, 7, 0xFF, 8];
        byte[] psd = BuildPsd(channels: 3, [], compression: 1, rle: rle, rowCounts: [5, 2, 4]);
        using var source = new MemoryBinarySource(psd);
        var result = await new PsdImageDecoder().DecodeAsync("art.psd", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal(new byte[]
        {
            1, 9, 7, 255,
            2, 9, 7, 255,
            3, 9, 8, 255,
            4, 9, 8, 255
        }, set.Images[0].Pixels);
    }

    [Fact]
    public async Task RejectsUnsupportedModeAndTruncatedRle()
    {
        byte[] psd = BuildPsd(3, [[1, 2, 3, 4], [0, 0, 0, 0], [0, 0, 0, 0]], compression: 0);
        byte[] rotated = (byte[])psd.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(rotated.AsSpan(24, 2), 4); // CMYK
        using var badMode = new MemoryBinarySource(rotated);
        Assert.False(new PsdImageDecoder().Probe("art.psd", badMode, Default.Limits).IsMatch);
        Assert.False((await new PsdImageDecoder().DecodeAsync("art.psd", badMode, Default)).IsSuccess);

        byte[] rle = [0x03, 1, 2, 3];
        byte[] broken = BuildPsd(3, [], compression: 1, rle: rle, rowCounts: [4, 2, 2]);
        using var badRle = new MemoryBinarySource(broken);
        Assert.False((await new PsdImageDecoder().DecodeAsync("art.psd", badRle, Default)).IsSuccess);
    }

    private static byte[] BuildPsd(int channels, byte[][] planes, int compression, byte[]? rle = null, ushort[]? rowCounts = null)
    {
        using var ms = new MemoryStream();
        ms.Write("8BPS"u8);
        WriteU16(ms, 1);
        ms.Write(new byte[6]);
        WriteU16(ms, (ushort)channels);
        WriteU32(ms, 1); // height
        WriteU32(ms, 4); // width
        WriteU16(ms, 8); // depth
        WriteU16(ms, 3); // RGB
        WriteU32(ms, 0); // color mode data
        WriteU32(ms, 0); // image resources
        WriteU32(ms, 0); // layer and mask info
        WriteU16(ms, (ushort)compression);
        if (compression == 0)
        {
            foreach (byte[] plane in planes) ms.Write(plane);
        }
        else
        {
            foreach (ushort count in rowCounts!) WriteU16(ms, count);
            ms.Write(rle!);
        }
        return ms.ToArray();
    }

    private static void WriteU16(Stream s, ushort value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, value);
        s.Write(b);
    }

    private static void WriteU32(Stream s, uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        s.Write(b);
    }
}
