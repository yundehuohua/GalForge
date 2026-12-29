using System.Buffers.Binary;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class KidTim2Tests
{
    private const byte ImageType16 = 1;
    private const byte ImageType24 = 2;
    private const byte ImageType32 = 3;
    private const byte ImageType4 = 4;
    private const byte ImageType8 = 5;

    [Fact]
    public async Task DecodesSinglePictureTim2AndKlz()
    {
        byte[] tim = Tim2(0, Picture(1, 1, ImageType32, [1, 2, 3, 64]));

        using (DecodedImageSet direct = await Decode(tim, "single.tm2"))
        {
            DecodedImage image = Assert.Single(direct.Images);
            Assert.Equal((1, 1), (image.Width, image.Height));
            Assert.Equal([1, 2, 3, 128], image.Pixels);
            Assert.Null(image.Name);
        }

        foreach (byte[] klz in new[] { KlzLiteral(tim), KlzRaw(tim) })
        {
            using DecodedImageSet wrapped = await Decode(klz, "single.klz");
            DecodedImage image = Assert.Single(wrapped.Images);
            Assert.Equal([1, 2, 3, 128], image.Pixels);
            Assert.Null(image.Name);
        }
    }

    [Fact]
    public async Task DecodesMultiPictureTim2AndFormats()
    {
        byte[] palette = new byte[256 * 4];
        new byte[] { 9, 8, 7, 64 }.CopyTo(palette, 2 * 4);
        byte[] tim = Tim2(0,
            Picture(2, 1, ImageType32, [10, 20, 30, 64, 40, 50, 60, 128]),
            Picture(1, 2, ImageType24, [1, 2, 3, 4, 5, 6]),
            Picture(1, 1, ImageType8, [2], colors: 256, palette: palette, paletteType: 0x80));

        using DecodedImageSet set = await Decode(tim, "multi.tm2");
        Assert.Equal(3, set.Images.Count);
        Assert.Equal(["multi#0000", "multi#0001", "multi#0002"], set.Images.Select(image => image.Name));
        Assert.Equal((2, 1), (set.Images[0].Width, set.Images[0].Height));
        Assert.Equal([10, 20, 30, 128, 40, 50, 60, 255], set.Images[0].Pixels);
        Assert.Equal((1, 2), (set.Images[1].Width, set.Images[1].Height));
        Assert.Equal([1, 2, 3, 255, 4, 5, 6, 255], set.Images[1].Pixels);
        Assert.Equal((1, 1), (set.Images[2].Width, set.Images[2].Height));
        Assert.Equal([9, 8, 7, 128], set.Images[2].Pixels);
    }

    [Fact]
    public async Task DecodesAlignedTim2And4BitPalette()
    {
        byte[] palette = new byte[16 * 4];
        new byte[] { 11, 12, 13, 128 }.CopyTo(palette, 4);
        new byte[] { 21, 22, 23, 64 }.CopyTo(palette, 8);
        byte[] tim = Tim2(1,
            Picture(1, 1, ImageType16, [0x1F, 0x00]),
            Picture(2, 1, ImageType4, [0x21], colors: 16, palette: palette));

        using DecodedImageSet set = await Decode(tim, "aligned.tm2");
        Assert.Equal(2, set.Images.Count);
        Assert.Equal([255, 0, 0, 255], set.Images[0].Pixels);
        Assert.Equal([11, 12, 13, 255, 21, 22, 23, 128], set.Images[1].Pixels);
    }

    [Fact]
    public async Task DecodesMultipleConcatenatedTim2sInsideKlz()
    {
        byte[] first = Tim2(0, Picture(1, 1, ImageType32, [1, 2, 3, 64]));
        byte[] second = Tim2(0,
            Picture(1, 1, ImageType32, [4, 5, 6, 128]),
            Picture(1, 1, ImageType32, [7, 8, 9, 64]));
        byte[] stream = [.. first, .. new byte[16], .. second, .. new byte[8]];

        foreach (byte[] klz in new[] { KlzLiteral(stream), KlzRaw(stream) })
        {
            using DecodedImageSet set = await Decode(klz, "bundle.klz");
            Assert.Equal(3, set.Images.Count);
            Assert.Equal(["bundle#0000", "bundle#0001", "bundle#0002"], set.Images.Select(image => image.Name));
            Assert.Equal([1, 2, 3, 128], set.Images[0].Pixels);
            Assert.Equal([4, 5, 6, 255], set.Images[1].Pixels);
            Assert.Equal([7, 8, 9, 128], set.Images[2].Pixels);
        }
    }

    [Fact]
    public async Task RejectsPictureBoundsAndHeaderCorruption()
    {
        byte[] valid = Picture(1, 1, ImageType32, [1, 2, 3, 64]);
        byte[][] cases =
        [
            Tim2(0, Picture(1, 1, ImageType32, [1, 2, 3, 64], totalSize: 50)),
            Tim2(0, valid)[..^1],
            [.. Tim2(0, valid), 0x42, .. Tim2(0, valid)],
            Tim2(0, valid, valid)[..^1],
            Tim2(0, Picture(1, 1, ImageType32, [1, 2, 3, 64], imageSize: 3, totalSize: 51)),
            Tim2(0, Picture(1, 1, ImageType32, [1, 2, 3, 64], headerSize: 40)),
            Tim2(0, Picture(1, 1, 6, [1, 2, 3, 64])),
            Tim2(0, Picture(1, 1, ImageType8, [2], colors: 256, palette: new byte[1024], totalSize: 53)),
        ];

        foreach (byte[] data in cases)
        {
            var result = await TryDecode(data, "bad.tm2");
            Assert.False(result.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, result.Error?.Code);
        }

        byte[] paletteTruncated = Tim2(0, Picture(1, 1, ImageType8, [2], colors: 256, palette: new byte[1024]));
        paletteTruncated = paletteTruncated[..^10];
        var paletteResult = await TryDecode(paletteTruncated, "palette.tm2");
        Assert.False(paletteResult.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, paletteResult.Error?.Code);

        byte[] invalidAlignment = Tim2(0, valid);
        invalidAlignment[5] = 2;
        using (var source = new MemoryBinarySource(invalidAlignment))
            Assert.False(new KidKlzImageDecoder().Probe("bad.tm2", source, OperationContext.Default.Limits).IsMatch);
        Assert.False((await TryDecode(invalidAlignment, "bad.tm2")).IsSuccess);

        byte[] zeroCount = Tim2WithCount(0, 0, valid);
        using (var source = new MemoryBinarySource(zeroCount))
            Assert.False(new KidKlzImageDecoder().Probe("zero.tm2", source, OperationContext.Default.Limits).IsMatch);
        Assert.False((await TryDecode(zeroCount, "zero.tm2")).IsSuccess);

        byte[] truncatedTrailingTim2 = [.. Tim2(0, valid), .. "TIM2"u8, 4, 0, 1, 0];
        var trailingResult = await TryDecode(truncatedTrailingTim2, "trailing.tm2");
        Assert.False(trailingResult.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, trailingResult.Error?.Code);
    }

    [Fact]
    public async Task EnforcesFrameCountAcrossTim2AndKlz()
    {
        byte[] picture = Picture(1, 1, ImageType32, [1, 2, 3, 64]);
        byte[] twoPictures = Tim2(0, picture, picture);
        var limitOne = new OperationContext { Limits = new ResourceLimits { MaxEntryCount = 1 } };

        var direct = await TryDecode(twoPictures, "two.tm2", limitOne);
        Assert.False(direct.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, direct.Error?.Code);

        byte[] klz = KlzLiteral([.. Tim2(0, picture), .. Tim2(0, picture)]);
        var wrapped = await TryDecode(klz, "two.klz", limitOne);
        Assert.False(wrapped.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, wrapped.Error?.Code);

        byte[] declaredThree = Tim2WithCount(0, 3, picture, picture);
        var limitTwo = new OperationContext { Limits = new ResourceLimits { MaxEntryCount = 2 } };
        var countResult = await TryDecode(declaredThree, "three.tm2", limitTwo);
        Assert.False(countResult.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, countResult.Error?.Code);
    }

    [Fact]
    public async Task EnforcesCumulativePixelBudgetAcrossFramesAndKlz()
    {
        byte[] twoByTwo = Picture(2, 2, ImageType32, new byte[16]);
        byte[] twoPictures = Tim2(0, twoByTwo, twoByTwo);
        var tight = new OperationContext { Limits = new ResourceLimits { MaxDecodedImageBytes = 31 } };

        var direct = await TryDecode(twoPictures, "budget.tm2", tight);
        Assert.False(direct.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, direct.Error?.Code);

        byte[] klz = KlzLiteral([.. Tim2(0, twoByTwo), .. Tim2(0, twoByTwo)]);
        var wrapped = await TryDecode(klz, "budget.klz", tight);
        Assert.False(wrapped.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, wrapped.Error?.Code);

        var exact = new OperationContext { Limits = new ResourceLimits { MaxDecodedImageBytes = 32 } };
        using DecodedImageSet set = await Decode(twoPictures, "budget.tm2", exact);
        Assert.Equal(2, set.Images.Count);
    }

    [Fact]
    public async Task HonorsCancellationForTim2AndKlz()
    {
        byte[] picture = Picture(1, 1, ImageType32, [1, 2, 3, 64]);
        byte[] tim = Tim2(0, picture, picture);
        byte[] klz = KlzLiteral([.. tim, .. tim]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var context = new OperationContext { CancellationToken = cts.Token };

        using var timSource = new MemoryBinarySource(tim);
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await new KidKlzImageDecoder().DecodeAsync("cancel.tm2", timSource, context));

        using var klzSource = new MemoryBinarySource(klz);
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await new KidKlzImageDecoder().DecodeAsync("cancel.klz", klzSource, context));
    }

    private static async Task<DecodedImageSet> Decode(byte[] data, string name, OperationContext? context = null)
    {
        var result = await TryDecode(data, name, context);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static async Task<Result<DecodedImageSet>> TryDecode(byte[] data, string name, OperationContext? context = null)
    {
        using var source = new MemoryBinarySource(data);
        return await new KidKlzImageDecoder().DecodeAsync(name, source, context ?? OperationContext.Default);
    }

    private static byte[] Tim2(int alignment, params byte[][] pictures) =>
        Tim2WithCount(alignment, pictures.Length, pictures);

    private static byte[] Tim2WithCount(int alignment, int count, params byte[][] pictures)
    {
        int first = alignment == 1 ? 128 : 16;
        byte[] file = new byte[first + pictures.Sum(picture => picture.Length)];
        "TIM2"u8.CopyTo(file);
        file[4] = 4;
        file[5] = (byte)alignment;
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(6), (ushort)count);
        int offset = first;
        foreach (byte[] picture in pictures)
        {
            picture.CopyTo(file, offset);
            offset += picture.Length;
        }
        return file;
    }

    private static byte[] Picture(
        int width,
        int height,
        byte type,
        byte[] payload,
        int colors = 0,
        byte[]? palette = null,
        byte paletteType = 0,
        int headerSize = 48,
        int? totalSize = null,
        int? imageSize = null)
    {
        int paletteSize = palette?.Length ?? 0;
        int total = totalSize ?? checked(headerSize + payload.Length + paletteSize);
        byte[] header = new byte[headerSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)paletteSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)(imageSize ?? payload.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), (ushort)headerSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), (ushort)colors);
        header[16] = 0;
        header[17] = 1;
        header[18] = paletteType;
        header[19] = type;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22), (ushort)height);

        using var output = new MemoryStream();
        output.Write(header);
        output.Write(payload);
        if (palette is not null) output.Write(palette);
        if (total > output.Length) output.Write(new byte[total - (int)output.Length]);
        return output.ToArray();
    }

    private static byte[] KlzLiteral(byte[] output)
    {
        var compressed = new List<byte>();
        for (int offset = 0; offset < output.Length; offset += 8)
        {
            int count = Math.Min(8, output.Length - offset);
            compressed.Add(0);
            for (int i = 0; i < count; i++) compressed.Add(output[offset + i]);
        }
        Assert.True(compressed.Count <= 0x4000);

        using var result = new MemoryStream();
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(value, (uint)output.Length);
        result.Write(value);
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)compressed.Count);
        result.Write(length);
        result.Write(compressed.ToArray());
        return result.ToArray();
    }

    private static byte[] KlzRaw(byte[] output)
    {
        using var result = new MemoryStream();
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(value, (uint)output.Length);
        result.Write(value);
        Span<byte> length = stackalloc byte[2];
        for (int offset = 0; offset < output.Length; offset += 0x4000)
        {
            int count = Math.Min(0x4000, output.Length - offset);
            BinaryPrimitives.WriteUInt16BigEndian(length, 0x4001);
            result.Write(length);
            result.Write(output, offset, count);
        }
        return result.ToArray();
    }
}
