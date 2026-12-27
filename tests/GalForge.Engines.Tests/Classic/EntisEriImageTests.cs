namespace GalForge.Engines.Tests.Classic;

public class EntisEriImageTests
{
    private static byte[] Chunk(string tag, byte[] body) =>
        [.. Encoding.ASCII.GetBytes(tag), .. L(body.Length), .. body];

    private static byte[] Build(int width, int height, int kind, int depth, byte[] bits,
        byte[]? palette = null, bool shared = false)
    {
        byte[] info = [.. I(0x20100), .. I(0x03020000), .. I(-1), .. I(kind), .. I(width), .. I(height),
            .. I(depth), .. new byte[24], .. I(1), .. new byte[12]];
        byte[] stream = [.. palette == null ? Array.Empty<byte>() : Chunk("Palette ", palette),
            .. Chunk("ImageFrm", [1, 0, (byte)(shared ? 1 : 0), 0, .. bits])];
        byte[] body = [.. Chunk("Header  ", Chunk("ImageInf", info)), .. Chunk("Stream  ", stream)];
        return [.. "Entis\x1a"u8, .. new byte[10], .. "Entis Rasterized Image"u8, .. new byte[18], .. L(body.Length), .. body];
    }

    // Independent bit writer for run-length gamma fixtures.
    private static byte[] Pack(string prefix, params int[] literals)
    {
        static string Gamma(int n) => string.Concat(Convert.ToString(n, 2)[1..].Select(ch => "1" + ch)) + "0";
        string str = prefix + "1" + Gamma(literals.Length) +
            string.Concat(literals.Select(n => (n < 0 ? "1" : "0") + Gamma(Math.Abs(n))));
        str = str.PadRight((str.Length + 7) / 8 * 8, '0');
        return Enumerable.Range(0, str.Length / 8).Select(i => Convert.ToByte(str.Substring(i * 8, 8), 2)).ToArray();
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(-2, true)]
    public async Task PlaneOrderAlphaColorPredictorAndOrientation(int height, bool shared)
    {
        // Operation 7 adds the blue residual to both other color channels.
        var file = Build(2, height, 0x04000001, 32,
            Pack(shared ? "01110" : "00111", 1,1,1,1, 2,2,2,2, 3,3,3,3, -1,1,1,-1), shared: shared);
        using var source = new MemoryBinarySource(file);
        using var set = (await new EntisEriImageDecoder().DecodeAsync("image.eri", source, Default)).Value;
        byte[] first = [4,3,1,255, 8,6,2,0];
        byte[] last = [8,6,2,0, 16,12,4,0];
        Assert.Equal((byte[])(height > 0 ? [.. last, .. first] : [.. first, .. last]), set.Images.Single().Pixels);
    }

    [Fact]
    public async Task SharedRunCrossesPartialTiles()
    {
        var file = Build(3, -1, 2, 8, Pack("0", 1,2,3,4,5,6,7,8), shared: true);
        using var source = new MemoryBinarySource(file);
        using var set = (await new EntisEriImageDecoder().DecodeAsync("image.eri", source, Default)).Value;
        Assert.Equal(new byte[] {1,1,1,255, 3,3,3,255, 8,8,8,255}, set.Images.Single().Pixels);
    }

    [Fact]
    public async Task IndexedPixelsAreNotPredicted()
    {
        var file = Build(2, -1, 0x01000001, 8, Pack("0", 1,1,1,1), [0,0,0,0, 3,2,1,255]);
        using var source = new MemoryBinarySource(file);
        using var set = (await new EntisEriImageDecoder().DecodeAsync("image.eri", source, Default)).Value;
        Assert.Equal(new byte[] {1,2,3,255, 1,2,3,255}, set.Images.Single().Pixels);
    }

    [Fact]
    public async Task ErinaDecodesFirstOrderBgraAndIndependentOperation()
    {
        // Marker, direct planar operation, four blue samples, then zeros for G, R and A.
        var data = Erina(0x04000001, 32, "0" + "00000000" +
            "00000001" + "00000010" + "00000011" + "00000100" +
            "00000000" + "1110100"); // gamma(12)
        using var source = new MemoryBinarySource(data);
        var decoded = await new EntisEriImageDecoder().DecodeAsync("a.eri", source, Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        using var set = decoded.Value;
        Assert.Equal((byte[])[0,0,1,0, 0,0,2,0, 0,0,3,0, 0,0,4,0], set.Images.Single().Pixels);
    }

    [Fact]
    public void ErinaEscapesAdaptAndRescaleWithoutLosingTheNextSymbol()
    {
        // First symbol 42, left child 42, then the heavier right child.
        // After rescaling, left is still escape. Its literal is 23.
        var reader = new EntisEriImageDecoder.GammaRuns(
            BitBytes("00101010" + "0" + new string('1', 33000) + "0" + "00010111"), 0);
        var tree = new ErinaTree();
        for (int i = 0; i < 33002; i++) Assert.Equal(42, tree.Read(reader));
        Assert.Equal(23, tree.Read(reader));
    }

    [Fact]
    public async Task SharedErinaOperationsAreVariableLengthAndPrecedeMarker()
    {
        // First block is direct. Escape selects horizontal + vertical prediction for block two.
        const string operations = "00000000" + "1" + "11000000";
        string ones = "00000001" + "00000001" + "0" + new string('1', 21);
        byte[] data = Erina(1, 24, operations + "0" + ones, 4, shared: true);
        var decoder = new EntisEriImageDecoder();
        using var source = new MemoryBinarySource(data);
        using var set = (await decoder.DecodeAsync("two.eri", source, Default)).Value;
        byte[] expected = [1, 1, 1, 2, 1, 1, 2, 4];
        Assert.Equal(expected.SelectMany(v => new byte[] { v,v,v,255 }).ToArray(), set.Images.Single().Pixels);

        using var shortTable = new MemoryBinarySource(Erina(1, 24, "00000000", 4, shared: true));
        Assert.False((await decoder.DecodeAsync("short.eri", shortTable, Default)).IsSuccess);
        long scratch = 258L * 5376 + 12 + 18 + 4 + BitBytes(operations + "0" + ones).Length;
        var limited = new OperationContext { Limits = new() { MaxMemoryCacheBytes = scratch + 1 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("two.eri", source, limited)).Error?.Code);
    }

    [Fact]
    public async Task ErinaGrayscaleRunAndInvalidStreams()
    {
        // One positive residual then three zeroes. Prediction propagates the 1.
        using var source = new MemoryBinarySource(Erina(2, 8, "0" + "00000001" + "00000000" + "110"));
        var decoder = new EntisEriImageDecoder();
        using var output = (await decoder.DecodeAsync("gray.eri", source, Default)).Value;
        Assert.Equal((byte[])[1,1,1,255, 1,1,1,255, 1,1,1,255, 1,1,1,255], output.Images.Single().Pixels);
        using var shared = new MemoryBinarySource(Erina(2, 8, "0" + "00000001" + "00000000" + "110", shared: true));
        using var gray = (await decoder.DecodeAsync("shared.eri", shared, Default)).Value;
        Assert.Equal(output.Images.Single().Pixels, gray.Images.Single().Pixels);
        foreach (var malformed in new[] { "1", "0", "0" + "00000000" + "10110" })
        {
            using var bad = new MemoryBinarySource(Erina(2, 8, malformed));
            Assert.False((await decoder.DecodeAsync("bad.eri", bad, Default)).IsSuccess);
        }
        var small = new OperationContext { Limits = new() { MaxMemoryCacheBytes = 1024 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("gray.eri", source, small)).Error?.Code);
    }

    private static byte[] BitBytes(string text)
    {
        string padded = text.PadRight((text.Length + 7) / 8 * 8, '0');
        return Enumerable.Range(0, padded.Length / 8).Select(i => Convert.ToByte(padded.Substring(i * 8, 8), 2)).ToArray();
    }

    private static byte[] Erina(int kind, int depth, string bits, int width = 2, bool shared = false)
    {
        byte[] file = Build(width, -2, kind, depth, BitBytes(bits), shared: shared);
        int info = file.AsSpan().IndexOf("ImageInf"u8) + 16;
        I(0x20200).CopyTo(file, info);
        I(-4).CopyTo(file, info + 8);
        int frame = file.AsSpan().IndexOf("ImageFrm"u8) + 16;
        file[frame] = file[frame + 3] = 8;
        return file;
    }

    [Fact]
    public async Task ArithmeticZeroRunUsesOneValueAndThreeRepeats()
    {
        byte[] data = Build(2, -2, 2, 8, [0,0,0,1,0xbd,0,0]);
        var h = data.AsSpan().IndexOf("ImageInf"u8) + 16;
        I(0x20200).CopyTo(data, h);
        I(-16).CopyTo(data, h + 8);
        var frame = data.AsSpan().IndexOf("ImageFrm"u8) + 16;
        data[frame] = 16;
        data[frame + 3] = 8;
        using var source = new MemoryBinarySource(data);
        using var images = (await new EntisEriImageDecoder().DecodeAsync("gray.eri", source, Default)).Value;
        Assert.Equal(Enumerable.Repeat(new byte[] {0,0,0,255}, 4).SelectMany(x => x).ToArray(),
            images.Images.Single().Pixels);
    }

    [Fact]
    public async Task NoaArithmeticLiteralAndRepeat()
    {
        // A, escape, repeat the most recent byte four times. Uncompressed length = 5.
        byte[] file = [.. Encoding.ASCII.GetBytes("Entis\u001a".PadRight(16, '\0')),
            .. Encoding.ASCII.GetBytes("ERISA-Archive".PadRight(48, '\0')), .. "DirEntry"u8, .. L(46),
            .. I(1), .. L(5), .. I(0), .. I(unchecked((int)0x80000010)), .. L(62), .. L(0),
            .. I(0), .. I(2), 97,0, .. "filedata"u8, .. L(12),
            0,0,0x41,0xbd,3,4,0x6a,0x80, .. I(0)];
        using var source = new MemoryBinarySource(file);
        await using var session = (await new EntisNoaArchiveFormat().OpenAsync("test.noa", source, Default)).Value;
        using var raw = (await session.OpenEntrySourceAsync(new(0), Default)).Value;
        Assert.Equal("AAAAA"u8.ToArray(), raw.ReadBytesAt(0, 5));
        var low = new OperationContext { Limits = new() { MaxMemoryCacheBytes = 16 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(0), low)).Error?.Code);
        file[^12] = 1;
        using var invalid = new MemoryBinarySource(file);
        await using var broken = (await new EntisNoaArchiveFormat().OpenAsync("test.noa", invalid, Default)).Value;
        Assert.False((await broken.OpenEntrySourceAsync(new(0), Default)).IsSuccess);
    }

    [Fact]
    public async Task RejectsShortRunsAndResourceExhaustion()
    {
        var decoder = new EntisEriImageDecoder();
        using var source = new MemoryBinarySource(Build(2, 2, 2, 8, [0xff]));
        Assert.False(decoder.Probe("x.eri", source, new() { MaxProbeBytes = 50 }).IsMatch);
        Assert.False((await decoder.DecodeAsync("x.eri", source, Default)).IsSuccess);
        var tiny = new OperationContext { Limits = new() { MaxDecodedImageBytes = 15 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("x.eri", source, tiny)).Error?.Code);
        using var oversized = new MemoryBinarySource(Build(2, 2, 2, 8, Pack("0", 1,2,3,4,5)));
        Assert.False((await decoder.DecodeAsync("x.eri", oversized, Default)).IsSuccess);
    }
}
