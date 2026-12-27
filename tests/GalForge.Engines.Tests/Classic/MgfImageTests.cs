using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class MgfImageTests
{
    [Fact]
    public async Task DecodesWrappedPng()
    {
        byte[] png = BuildPng(2, 1, [
            0, 10, 20, 30, 255,
            40, 50, 60, 128
        ]);
        byte[] mgf = [.. "MalieGF\0"u8, .. png[8..]];
        using var source = new MemoryBinarySource(mgf);
        var decoder = new MgfImageDecoder();
        Assert.True(decoder.Probe("aa_01.mgf", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("aa_01.mgf", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((2, 1), (image.Width, image.Height));
        Assert.Equal(new byte[] {10, 20, 30, 255, 40, 50, 60, 128}, image.Pixels);
    }

    [Fact]
    public async Task ProbeRejectsPlainPngAndTruncatedData()
    {
        byte[] png = BuildPng(1, 1, [0, 1, 2, 3, 255]);
        using var plain = new MemoryBinarySource(png);
        Assert.False(new MgfImageDecoder().Probe("a.mgf", plain, Default.Limits).IsMatch);
        byte[] mgf = [.. "MalieGF\0"u8, .. png[8..]];
        using var truncated = new MemoryBinarySource(mgf[..^6]);
        Assert.False((await new MgfImageDecoder().DecodeAsync("a.mgf", truncated, Default)).IsSuccess);
    }

    private static byte[] BuildPng(int width, int height, byte[] rawScanlines)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        Chunk(ms, "IHDR"u8, ihdr);
        Chunk(ms, "IDAT"u8, Z(rawScanlines));
        Chunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void Chunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        stream.Write(len);
        stream.Write(type);
        stream.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in type) crc = Step(crc, b);
        foreach (byte b in data) crc = Step(crc, b);
        Span<byte> trailer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(trailer, ~crc);
        stream.Write(trailer);
    }

    private static uint Step(uint crc, byte value)
    {
        crc ^= value;
        for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xEDB88320u * (crc & 1));
        return crc;
    }
}
