using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class LeafPxTests
{
    private static byte[] I(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] U16(int value)
    {
        byte[] bytes = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, checked((ushort)value));
        return bytes;
    }

    private static void W16(byte[] bytes, int offset, int value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), checked((ushort)value));

    private static byte[] BlockHeader(int blockWidth, int blockHeight, int type, int bits, int ox = 0, int oy = 0) =>
        [.. I(blockWidth), .. I(blockHeight), .. I(ox), .. I(oy), .. U16(type), .. U16(bits), .. new byte[12]];

    private static byte[] SingleBlock(int blockType, int bits, int blockWidth, int blockHeight,
        int width, int height, byte[] payload, int ox = 0, int oy = 0) =>
        [.. I(blockWidth), .. I(blockHeight), .. I(ox), .. I(oy), .. U16(blockType), .. U16(bits),
            .. I(width), .. I(height), .. I(0), .. payload];

    private static byte[] PaletteBlock(byte[] colors) =>
        [.. I(colors.Length / 4), .. I(0), .. I(0), .. I(0), .. U16(0), .. U16(0), .. new byte[12], .. colors];

    private static byte[] MultiBlock(int fileType, int width, int height, params byte[][] blocks)
    {
        int start = 32 + blocks.Length * 4;
        int dataLength = blocks.Sum(block => block.Length);
        byte[] file = new byte[start + dataLength];
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0, 4), blocks.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(16, 2), checked((ushort)fileType));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(20, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(24, 4), height);
        int offset = 0, pos = start;
        for (int i = 0; i < blocks.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(32 + i * 4, 4), offset);
            blocks[i].CopyTo(file, pos);
            offset += blocks[i].Length;
            pos += blocks[i].Length;
        }
        return file;
    }

    private static byte[] Type90(int width, int height, int bits, byte[][] frames, int? countOverride = null)
    {
        int frameLength = width * height * (bits == 8 ? 1 : 4);
        byte[] file = new byte[32 + frames.Length * (32 + frameLength)];
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4, 4), countOverride ?? frames.Length);
        W16(file, 16, 0x90);
        "Leaf"u8.CopyTo(file.AsSpan(20, 4));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(32, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(36, 4), height);
        W16(file, 48, 10);
        W16(file, 50, bits);
        for (int i = 0; i < frames.Length; i++)
            frames[i].CopyTo(file, 64 + i * (32 + frameLength));
        return file;
    }

    private static async Task<DecodedImageSet> Decode(byte[] file, string name = "sample.px")
    {
        var decoder = new LeafPxImageDecoder();
        using var source = new MemoryBinarySource(file);
        Assert.True(decoder.Probe(name, source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync(name, source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static async Task<DiagnosticMessage> Fail(byte[] file, string name = "sample.px")
    {
        var decoder = new LeafPxImageDecoder();
        using var source = new MemoryBinarySource(file);
        var result = await decoder.DecodeAsync(name, source, Default);
        Assert.False(result.IsSuccess);
        return result.Error!;
    }

    private static void AssertNoMatch(byte[] file, string name = "sample.px")
    {
        using var source = new MemoryBinarySource(file);
        Assert.False(new LeafPxImageDecoder().Probe(name, source, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task Type1GrayAndBgraBlocksDecodeWithReferenceAlpha()
    {
        byte[] grayFile = SingleBlock(1, 8, 2, 2, 2, 2, [10, 20, 30, 40]);
        using (var set = await Decode(grayFile))
        {
            Assert.Equal<byte[]>([10, 10, 10, 255, 20, 20, 20, 255, 30, 30, 30, 255, 40, 40, 40, 255],
                Assert.Single(set.Images).Pixels);
        }

        byte[] bgraFile = SingleBlock(1, 32, 2, 1, 2, 1, [10, 20, 30, 0, 1, 2, 3, 0x40]);
        using (var set = await Decode(bgraFile))
        {
            Assert.Equal<byte[]>([30, 20, 10, 255, 3, 2, 1, 127], Assert.Single(set.Images).Pixels);
        }
    }

    [Fact]
    public async Task Type7UsesEmbeddedPaletteAndPreservesCanvasOffsets()
    {
        byte[] palette = new byte[1024];
        new byte[] { 10, 20, 30, 0, 1, 2, 3, 0x40 }.CopyTo(palette, 0);
        byte[] file = SingleBlock(7, 8, 2, 1, 2, 1, [.. palette, 0, 1], ox: 5, oy: 7);
        using var set = await Decode(file);
        var image = Assert.Single(set.Images);
        Assert.Equal((5, 7), (image.OffsetX, image.OffsetY));
        Assert.Equal<byte[]>([30, 20, 10, 255, 3, 2, 1, 127], image.Pixels);
    }

    [Fact]
    public async Task Type4Bits32SparseRunsClipToBlockWidth()
    {
        byte[] payload =
        [
            .. I(0), .. I(0), .. I(2), 3, 2, 1, 0, 6, 5, 4, 0x40,
            .. I(4), .. I(0), .. I(1), 9, 8, 7, 0,
            .. I(-1)
        ];
        byte[] file = SingleBlock(4, 32, 2, 1, 4, 1, payload);
        using var set = await Decode(file);
        Assert.Equal<byte[]>([1, 2, 3, 255, 4, 5, 6, 127, 0, 0, 0, 0, 0, 0, 0, 0],
            Assert.Single(set.Images).Pixels);
    }

    [Theory]
    [InlineData(0x40)]
    [InlineData(0x44)]
    public async Task Type4Bits48SparseBlocksSkipHighOffsetsZeroTransparentAndClip(int fileType)
    {
        byte[] payload =
        [
            .. I(0x01000000),
            .. I(0), .. I(0), .. I(2),
            3, 2, 1, 0x40, 0x34, 0x12,
            30, 20, 10, 0, 0, 0,
            .. I(4088), .. I(0), .. I(3),
            7, 8, 9, 0x80, 0, 0,
            60, 50, 40, 0, 0, 0,
            11, 22, 33, 0x40, 0, 0,
            .. I(-1)
        ];
        byte[] block = [.. BlockHeader(2, 2, 4, 48), .. payload];
        byte[] file = MultiBlock(fileType, 4, 2, block);
        using var set = await Decode(file);
        Assert.Equal<byte[]>(
        [
            1, 2, 3, 127, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            9, 8, 7, 255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
        ], Assert.Single(set.Images).Pixels);
    }

    [Theory]
    [InlineData(0x40)]
    [InlineData(0x44)]
    public async Task Type4Bits9UsesPrecedingPaletteAndAlphaToggle(int fileType)
    {
        byte[] palette = [10, 20, 30, 0, 1, 2, 3, 0, 100, 110, 120, 0];
        const int toggle = 0x80000;
        byte[] sparse =
        [
            .. I((2 << 9) | toggle),
            0, 1,
            .. I((2 << 9) | toggle | (1022 << 21)),
            0x40, 2, 0x00, 1,
            .. I(1 << 9),
            0x80, 0,
            .. I(-1)
        ];
        byte[] file = MultiBlock(fileType, 4, 2, PaletteBlock(palette), [.. BlockHeader(2, 2, 4, 9), .. sparse]);
        using var set = await Decode(file);
        Assert.Equal<byte[]>(
        [
            30, 20, 10, 255, 3, 2, 1, 255, 0, 0, 0, 0, 0, 0, 0, 0,
            120, 110, 100, 127, 3, 2, 1, 255, 0, 0, 0, 0, 0, 0, 0, 0
        ], Assert.Single(set.Images).Pixels);
    }

    [Fact]
    public async Task Type4Bits8IsReportedAsUnsupportedVariant()
    {
        byte[] single = SingleBlock(4, 8, 1, 1, 1, 1, [.. I(-1)]);
        var singleError = await Fail(single);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, singleError.Code);
        Assert.Contains("bits 8", singleError.Message, StringComparison.OrdinalIgnoreCase);

        byte[] block = [.. BlockHeader(1, 1, 4, 8), .. I(-1)];
        byte[] multi = MultiBlock(0x40, 1, 1, block);
        var multiError = await Fail(multi);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, multiError.Code);
    }

    [Fact]
    public async Task Type0CTileTableDecodesAndRejectsBadBlocks()
    {
        byte[] block1 = new byte[66];
        block1[0] = 4;
        block1[1] = 4;
        new byte[] { 3, 2, 1, 255, 6, 5, 4, 255 }.CopyTo(block1, 2);
        new byte[] { 30, 20, 10, 128, 60, 50, 40, 255 }.CopyTo(block1, 18);
        byte[] block2 = new byte[66];
        block2[0] = 4;
        block2[1] = 3;
        new byte[] { 9, 8, 7, 255, 12, 11, 10, 255 }.CopyTo(block2, 2);

        byte[] file = new byte[32 + 4 + 66 + 66];
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4, 4), 2);
        W16(file, 16, 12);
        W16(file, 18, 32);
        W16(file, 20, 4);
        W16(file, 22, 2);
        W16(file, 28, 2);
        W16(file, 30, 1);
        W16(file, 32, 1);
        W16(file, 34, 2);
        block1.CopyTo(file, 36);
        block2.CopyTo(file, 102);

        using (var set = await Decode(file))
        {
            Assert.Equal<byte[]>(
            [
                1, 2, 3, 255, 4, 5, 6, 255, 7, 8, 9, 255, 10, 11, 12, 255,
                10, 20, 30, 128, 40, 50, 60, 255, 0, 0, 0, 0, 0, 0, 0, 0
            ], Assert.Single(set.Images).Pixels);
        }

        byte[] badId = (byte[])file.Clone();
        W16(badId, 32, 9);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(badId)).Code);

        byte[] badHeader = (byte[])file.Clone();
        badHeader[36] = 1;
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(badHeader)).Code);

        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(file[..(36 + 66 + 9)])).Code);
    }

    [Fact]
    public async Task Type90DecodesGrayAndBgraFramesAndValidatesHeader()
    {
        byte[] gray = Type90(2, 1, 8, [[10, 20], [30, 40]]);
        using (var set = await Decode(gray))
        {
            Assert.Equal(2, set.Images.Count);
            Assert.Equal<byte[]>([10, 10, 10, 255, 20, 20, 20, 255], set.Images[0].Pixels);
            Assert.Equal<byte[]>([30, 30, 30, 255, 40, 40, 40, 255], set.Images[1].Pixels);
        }

        byte[] bgra = Type90(1, 1, 32, [[3, 2, 1, 128]]);
        using (var set = await Decode(bgra))
            Assert.Equal<byte[]>([1, 2, 3, 128], Assert.Single(set.Images).Pixels);

        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(gray[..^1])).Code);

        AssertNoMatch(Type90(2, 1, 8, [[10, 20]], countOverride: 0));
        AssertNoMatch(Type90(0, 1, 8, [[], []]));
        AssertNoMatch(Type90(2, 1, 16, [[0, 0, 0, 0]]));
        byte[] noMagic = Type90(1, 1, 8, [[1]]);
        noMagic[20] = (byte)'X';
        AssertNoMatch(noMagic);
        byte[] wrongTag = Type90(1, 1, 8, [[1]]);
        W16(wrongTag, 48, 11);
        AssertNoMatch(wrongTag);
    }

    [Fact]
    public async Task ProbeAndDecodeRejectMalformedHeadersOffsetsAndTruncatedStreams()
    {
        byte[] validSingle = SingleBlock(4, 32, 1, 1, 1, 1, [.. I(0), .. I(0), .. I(1), 3, 2, 1, 0, .. I(-1)]);
        AssertNoMatch(validSingle, "sample.bin");
        AssertNoMatch(validSingle[..32]);

        byte[] tile = new byte[33];
        BinaryPrimitives.WriteInt32LittleEndian(tile.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(tile.AsSpan(4, 4), 2);
        W16(tile, 16, 12);
        W16(tile, 18, 32);
        W16(tile, 20, 2);
        W16(tile, 22, 2);
        W16(tile, 30, 1);
        AssertNoMatch(tile);

        byte[] block = [.. BlockHeader(1, 1, 4, 32), .. I(0), .. I(0), .. I(1), 3, 2, 1, 0, .. I(-1)];
        byte[] multi = MultiBlock(0x40, 1, 1, block);
        byte[] negative = (byte[])multi.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(negative.AsSpan(32, 4), -1);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(negative)).Code);
        byte[] outOfRange = (byte[])multi.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(outOfRange.AsSpan(32, 4), 4096);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(outOfRange)).Code);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(multi[..34])).Code);

        byte[] sparse32 = SingleBlock(4, 32, 2, 1, 2, 1,
            [.. I(0), .. I(0), .. I(2), 3, 2, 1, 0, 6, 5, 4, 0, .. I(-1)]);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(sparse32[..^1])).Code);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(sparse32[..^7])).Code);

        byte[] palette = [1, 2, 3, 0, 4, 5, 6, 0];
        byte[] paletteBlock = PaletteBlock(palette);
        byte[] sparse9 = [.. I(1 << 9), 0x80, 0, .. I(-1)];
        byte[] noPalette = MultiBlock(0x40, 1, 1, [.. BlockHeader(1, 1, 4, 9), .. sparse9]);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(noPalette)).Code);
        byte[] badIndex = MultiBlock(0x40, 1, 1, paletteBlock,
            [.. BlockHeader(1, 1, 4, 9), .. I(1 << 9), 0x80, 2, .. I(-1)]);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(badIndex)).Code);
        byte[] badCommand = MultiBlock(0x40, 1, 1, paletteBlock,
            [.. BlockHeader(1, 1, 4, 9), .. I(-2), .. I(-1)]);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(badCommand)).Code);
        byte[] zeroColors = MultiBlock(0x40, 1, 1, PaletteBlock([]),
            [.. BlockHeader(1, 1, 4, 9), .. I(1 << 9), 0x80, 0, .. I(-1)]);
        Assert.Equal(DiagnosticCode.MalformedData, (await Fail(zeroColors)).Code);

        byte[] huge = SingleBlock(1, 8, 1, 1, int.MaxValue, 1, [1]);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await Fail(huge)).Code);
    }
}
