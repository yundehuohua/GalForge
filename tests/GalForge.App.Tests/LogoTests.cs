using System.Buffers.Binary;
using Avalonia.Platform;
using GalForge.App.Presentation;
using SkiaSharp;

namespace GalForge.App.Tests;

public sealed class LogoTests
{
    private static byte[] Asset(string name)
    {
        var loader = new StandardAssetLoader(typeof(UiFormat).Assembly);
        using var input = loader.Open(new Uri($"avares://GalForge.App/Assets/{name}"));
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        return buffer.ToArray();
    }

    [Fact]
    public void LogoIsEmbeddedTransparentRgbaPng()
    {
        var bytes = Asset("GalForgeLogo.png");
        AssertPng(bytes, 512);
        using var bmp = SKBitmap.Decode(bytes);
        Assert.NotNull(bmp);
        Assert.Equal(0, bmp.GetPixel(0, 0).Alpha);
        Assert.Equal(0, bmp.GetPixel(511, 0).Alpha);
        Assert.Equal(0, bmp.GetPixel(0, 511).Alpha);
        Assert.Equal(0, bmp.GetPixel(511, 511).Alpha);
        // Graphite tile pixel near upper-left inside the rounded tile
        var tile = bmp.GetPixel(80, 80);
        Assert.Equal(255, tile.Alpha);
        Assert.InRange(tile.Red, 0x1A, 0x24);
        Assert.InRange(tile.Green, 0x1B, 0x25);
        Assert.InRange(tile.Blue, 0x1E, 0x28);
        // Ember spark pixel at (78%, 20%)
        var spark = bmp.GetPixel(400, 102);
        Assert.Equal(255, spark.Alpha);
        Assert.True(spark.Red > 0xC0 && spark.Green > 0x55 && spark.Blue < 0x55);
    }

    [Fact]
    public void IconHasAllWindowsSizesWithCompletePixelAndMaskData()
    {
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
        var file = Asset("GalForge.ico");
        using var reader = new BinaryReader(new MemoryStream(file));
        Assert.Equal(0, reader.ReadUInt16());
        Assert.Equal(1, reader.ReadUInt16());
        Assert.Equal(sizes.Length, reader.ReadUInt16());
        int offset = 6 + sizes.Length * 16;
        foreach (int size in sizes)
        {
            Assert.Equal(size % 256, reader.ReadByte());
            Assert.Equal(size % 256, reader.ReadByte());
            Assert.Equal(0, reader.ReadUInt16());
            Assert.Equal(1, reader.ReadUInt16());
            Assert.Equal(32, reader.ReadUInt16());
            int length = reader.ReadInt32();
            Assert.Equal(offset, reader.ReadInt32());
            var frame = file.AsSpan(offset, length);
            if (size == 256) AssertPng(frame, size);
            else
            {
                Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(frame));
                Assert.Equal(size, BinaryPrimitives.ReadInt32LittleEndian(frame[4..]));
                Assert.Equal(size * 2, BinaryPrimitives.ReadInt32LittleEndian(frame[8..]));
                Assert.Equal(32, BinaryPrimitives.ReadInt16LittleEndian(frame[14..]));
                Assert.Equal(40 + 4 * size * (size + (size + 31) / 32), length);
                Assert.InRange(frame[43], 0, 5);
                Assert.Equal(255, frame[43 + 4 * (size / 2 * size + size / 2)]);
            }
            offset += length;
        }
        Assert.Equal(file.Length, offset);
    }

    private static void AssertPng(ReadOnlySpan<byte> data, int size)
    {
        Assert.True(data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }));
        Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(data[16..]));
        Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(data[20..]));
        Assert.Equal(8, data[24]);
        Assert.Equal(6, data[25]);
        Assert.True(data[^8..^4].SequenceEqual("IEND"u8));
    }
}
