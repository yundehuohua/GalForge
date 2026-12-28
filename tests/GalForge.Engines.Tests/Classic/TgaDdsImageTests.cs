using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class TgaDdsImageTests
{
    [Fact]
    public async Task TgaDecodesBottomUpAndRle()
    {
        byte[] tga = [
            0, 0, 2, 0,0,0,0,0, 0,0, 0,0, 2,0, 2,0, 24, 0,
            0,0,255, 0,255,0,
            255,0,0, 255,255,255
        ];
        byte[] expected = [
            0,0,255,255, 255,255,255,255,
            255,0,0,255, 0,255,0,255
        ];
        await Check(new TgaImageDecoder(), "a.tga", tga, expected);

        byte[] rle = [
            0, 0, 10, 0,0,0,0,0, 0,0, 0,0, 2,0, 1,0, 32, 0x28,
            0x81, 10,20,30,40
        ];
        await Check(new TgaImageDecoder(), "b.tga", rle, [30,20,10,40, 30,20,10,40]);

        byte[] mapped = [
            0, 1, 1, 0,0, 2,0, 24, 0,0, 0,0, 2,0, 1,0, 8, 0,
            0,0,255, 255,0,0,
            1, 0
        ];
        await Check(new TgaImageDecoder(), "c.tga", mapped, [0,0,255,255, 255,0,0,255]);
    }

    [Fact]
    public async Task TgaHandlesGenuineAndOmittedImageIdFields()
    {
        var decoder = new TgaImageDecoder();

        // 1. Standard TGA with genuine 4-byte Image ID ("TEST") at offsets 18..21.
        byte[] genuine = [
            4, 0, 10, 0,0,0,0,0, 0,0, 0,0, 2,0, 1,0, 32, 0x28,
            (byte)'T', (byte)'E', (byte)'S', (byte)'T',
            0x81, 10, 20, 30, 40
        ];
        await Check(decoder, "genuine.tga", genuine, [30,20,10,40, 30,20,10,40]);

        // 2. Non-standard RLE TGA declaring idLength=1 with pixel data starting immediately at offset 18 (fails at 19).
        byte[] omittedRle = [
            1, 0, 10, 0,0,0,0,0, 0,0, 0,0, 2,0, 2,0, 32, 0x28,
            0x83, 10, 20, 30, 40
        ];
        await Check(decoder, "omitted_rle.tga", omittedRle, [
            30,20,10,40, 30,20,10,40,
            30,20,10,40, 30,20,10,40
        ]);

        // 3. Non-standard RLE TGA (idLength=1) where offset 19 accidentally terminates early leaving trailing bytes,
        //    while offset 18 decodes cleanly to exact EOF with no TGA v2.0 footer.
        byte[] misalignedEarly = [
            1, 0, 10, 0,0,0,0,0, 0,0, 0,0, 4,0, 1,0, 32, 0x28,
            0x00, 0x83, 0x10, 0x20, 0xFF,
            0x02, 1,2,3,4, 5,6,7,8, 9,10,11,12
        ];
        await Check(decoder, "misaligned_early.tga", misalignedEarly, [
            0x20, 0x10, 0x83, 0xFF,
            3, 2, 1, 4,
            7, 6, 5, 8,
            11, 10, 9, 12
        ]);

        // 4. Non-standard uncompressed TGA declaring idLength=1 with exact payload length from offset 18.
        byte[] omittedRaw = [
            1, 0, 2, 0,0,0,0,0, 0,0, 0,0, 2,0, 1,0, 24, 0x20,
            0,0,255, 0,255,0
        ];
        await Check(decoder, "omitted_raw.tga", omittedRaw, [255,0,0,255, 0,255,0,255]);

        // 5. Genuinely corrupt/truncated RLE TGA with idLength=1 still fails.
        byte[] corrupt = [
            1, 0, 10, 0,0,0,0,0, 0,0, 0,0, 2,0, 2,0, 32, 0x28,
            0x85, 10, 20, 30
        ];
        using var badSrc = new MemoryBinarySource(corrupt);
        Assert.False((await decoder.DecodeAsync("corrupt.tga", badSrc, OperationContext.Default)).IsSuccess);
    }

    [Fact]
    public async Task DdsDecodesDxt1Dxt5AndUncompressed()
    {
        // DXT1 block: color0 = red (0xF800), color1 = blue (0x001F), all indices 0.
        byte[] dxt1 = Dds(16, 4, 4, fourCc: 0x31545844u, data: [0x00,0xF8, 0x1F,0x00, 0,0,0,0]);
        byte[][] red = Enumerable.Repeat(new byte[] {255,0,0,255}, 16).ToArray();
        await Check(new DdsImageDecoder(), "a.dds", dxt1, Join(red));

        // DXT5: alpha body (a0=200,a1=100, all indices 0) then standard 4-color block (red).
        byte[] dxt5 = Dds(16, 4, 4, fourCc: 0x35545844u,
            data: [200,100, 0,0,0,0,0,0, 0x00,0xF8, 0x1F,0x00, 0,0,0,0]);
        byte[][] redA = Enumerable.Repeat(new byte[] {255,0,0,200}, 16).ToArray();
        await Check(new DdsImageDecoder(), "b.dds", dxt5, Join(redA));

        // Uncompressed 32-bit A8R8G8B8 pixel 0xFF332211.
        byte[] raw = Dds(32, 1, 1, fourCc: 0, data: [0x11,0x22,0x33,0xFF],
            flags: 0x41, rMask: 0x00FF0000, gMask: 0x0000FF00, bMask: 0x000000FF, aMask: 0xFF000000);
        await Check(new DdsImageDecoder(), "c.dds", raw, [0x33,0x22,0x11,0xFF]);

        byte[] truncated = dxt1[..^1];
        using var bad = new MemoryBinarySource(truncated);
        Assert.False((await new DdsImageDecoder().DecodeAsync("a.dds", bad, Default)).IsSuccess);
    }

    private static async Task Check(IImageDecoder decoder, string path, byte[] file, byte[] pixels)
    {
        using var source = new MemoryBinarySource(file);
        Assert.True(decoder.Probe(path, source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync(path, source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal(pixels, set.Images[0].Pixels);
    }

    private static byte[] Join(byte[][] pixels) => pixels.SelectMany(static p => p).ToArray();

    private static byte[] Dds(int bpp, int width, int height, uint fourCc, byte[] data,
        uint flags = 0x04, uint rMask = 0, uint gMask = 0, uint bMask = 0, uint aMask = 0)
    {
        var header = new byte[128];
        "DDS "u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 124);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0x1007);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), height);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(76), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(80), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(84), fourCc);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(88), bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(92), rMask);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), gMask);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100), bMask);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(104), aMask);
        return [.. header, .. data];
    }
}
