using System.Buffers.Binary;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class PropellerMgrImageTests
{
    [Fact]
    public void DecompressHandlesLiteralsAndOverlappingBackReference()
    {
        byte[] input = [0x00, (byte)'A', 0x20, 0x00];
        byte[] output = new byte[3];
        int written = PropellerMgrImageDecoder.Decompress(input, output);
        Assert.Equal(3, written);
        Assert.Equal("AAA"u8.ToArray(), output);
    }

    [Fact]
    public async Task DecodesMultiFrameMgrToRgba()
    {
        byte[] bmp0 = BuildBmp(2, 2, 0x80);
        byte[] bmp1 = BuildBmp(2, 2, 0xFF);
        byte[] mgr = BuildMgr([bmp0, bmp1]);
        using var src = new MemoryBinarySource(mgr);
        var decoder = new PropellerMgrImageDecoder();

        Assert.True(decoder.Probe("cg01.mgr", src, ResourceLimits.Default).IsMatch);
        Assert.False(decoder.Probe("cg01.bin", src, ResourceLimits.Default).IsMatch);

        var result = await decoder.DecodeAsync("cg01.mgr", src, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal(2, set.Images.Count);
        Assert.Equal(2, set.Images[0].Width);
        Assert.Equal(2, set.Images[0].Height);
        Assert.Equal("cg01#0000", set.Images[0].Name);
        Assert.Equal("cg01#0001", set.Images[1].Name);
        byte[] rgba = set.Images[0].Pixels;
        // BMP bottom-up BGRA: output row 0 comes from the last stored row (row=0x60)
        Assert.Equal(0x12, rgba[0]);
        Assert.Equal(0x26, rgba[1]);
        Assert.Equal(0x63, rgba[2]);
        Assert.Equal(0x80, rgba[3]);
        Assert.Equal(0xFF, set.Images[1].Pixels[3]);
    }

    [Fact]
    public async Task DecodesSingleFrameMgr()
    {
        byte[] mgr = BuildMgr([BuildBmp(3, 1, 0xFF)]);
        using var src = new MemoryBinarySource(mgr);
        var result = await new PropellerMgrImageDecoder().DecodeAsync("solo.mgr", src, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal(3, image.Width);
        Assert.Equal(1, image.Height);
        Assert.Equal("solo", image.Name);
    }

    [Fact]
    public async Task DecodesMgrWithMaximum256Frames()
    {
        byte[] frame = BuildBmp(1, 1, 0xFF);
        byte[] mgr = BuildMgr(Enumerable.Repeat(frame, 256).ToArray());
        using var src = new MemoryBinarySource(mgr);
        var decoder = new PropellerMgrImageDecoder();
        Assert.True(decoder.Probe("big.mgr", src, ResourceLimits.Default).IsMatch);
        var result = await decoder.DecodeAsync("big.mgr", src, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal(256, set.Images.Count);
        Assert.Equal("big#0255", set.Images[255].Name);
    }

    [Fact]
    public void RejectsGarbageAndTruncatedFrames()
    {
        using var garbage = new MemoryBinarySource(Enumerable.Range(0, 128).Select(i => (byte)(i * 11 + 5)).ToArray());
        Assert.False(new PropellerMgrImageDecoder().Probe("x.mgr", garbage, ResourceLimits.Default).IsMatch);

        byte[] mgr = BuildMgr([BuildBmp(2, 2, 0xFF)]);
        byte[] truncated = mgr[..^4];
        using var src = new MemoryBinarySource(truncated);
        Assert.False(new PropellerMgrImageDecoder().Probe("x.mgr", src, ResourceLimits.Default).IsMatch);
    }

    private static byte[] BuildMgr(byte[][] bmps)
    {
        var frames = new List<byte[]>();
        foreach (byte[] bmp in bmps)
        {
            byte[] packed = CompressLiterals(bmp);
            byte[] frame = new byte[8 + packed.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)bmp.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), (uint)packed.Length);
            packed.CopyTo(frame, 8);
            frames.Add(frame);
        }

        using var ms = new MemoryStream();
        ms.Write(BitConverter.GetBytes((ushort)frames.Count));
        if (frames.Count > 1)
        {
            int first = 2 + frames.Count * 4;
            int offset = first;
            foreach (byte[] frame in frames)
            {
                ms.Write(BitConverter.GetBytes((uint)offset));
                offset += frame.Length;
            }
        }
        foreach (byte[] frame in frames) ms.Write(frame);
        return ms.ToArray();
    }

    private static byte[] CompressLiterals(byte[] data)
    {
        using var ms = new MemoryStream();
        for (int pos = 0; pos < data.Length; pos += 32)
        {
            int count = Math.Min(32, data.Length - pos);
            ms.WriteByte((byte)(count - 1));
            ms.Write(data, pos, count);
        }
        return ms.ToArray();
    }

    private static byte[] BuildBmp(int width, int height, byte alpha)
    {
        int pixelBytes = width * height * 4;
        byte[] bmp = new byte[54 + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2), (uint)bmp.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(34), (uint)pixelBytes);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                // Bottom-up rows; first stored row is the bottom row. Distinct values per row.
                int p = 54 + (y * width + x) * 4;
                byte row = (byte)(0x30 * (y + 1));
                bmp[p] = (byte)(row + 0x03);
                bmp[p + 1] = (byte)(0x20 + row / 0x10);
                bmp[p + 2] = (byte)(0x10 + row / 0x30);
                bmp[p + 3] = alpha;
            }
        }
        return bmp;
    }
}
