namespace GalForge.Engines.Tests.Classic;

public class ImageTests
{
    private static async Task Check(IImageDecoder decoder, string path, byte[] file, byte[] pixels,
        int x = 0, int y = 0, OperationContext? context = null, ISpriteMetadataReader? reader = null)
    {
        using var source = new MemoryBinarySource(file);
        Assert.True(decoder.Probe(path, source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync(path, source, context ?? Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var images = result.Value;
        var image = images.Images[0];
        Assert.Equal(pixels, image.Pixels);
        Assert.Equal((x, y), (image.OffsetX, image.OffsetY));
        if (reader != null)
        {
            var definition = Assert.Single((await reader.ReadAsync(path, source, Default)).Value);
            Assert.Equal(images.Images.Count, definition.Layers.Count);
            Assert.Equal(x, definition.Layers[0].OffsetX);
            Assert.Equal(y, definition.Layers[0].OffsetY);
            Assert.Equal(0, definition.Layers[0].SubImageIndex);
        }
        using var truncated = new MemoryBinarySource(file.AsMemory(0, file.Length - 1));
        Assert.False((await decoder.DecodeAsync(path, truncated, Default)).IsSuccess);
        if (reader != null) Assert.False((await reader.ReadAsync(path, truncated, Default)).IsSuccess);
        var limits = new OperationContext { Limits = new() { MaxDecodedImageBytes = 3 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync(path, source, limits)).Error!.Code);
    }

    [Fact]
    public async Task Tlg5AndWrapper()
    {
        byte[] raw = [.. "TLG5.0\0raw\x1a"u8, 4, .. I(2), .. I(1), .. I(1), .. I(29),
            1, .. I(2), 10, 1, 0, .. I(3), 0, 20, 2, 1, .. I(2), 30, 3, 1, .. I(2), 128, 255];
        byte[] pixels = [50,20,30,128,55,22,33,127];
        await Check(new TlgImageDecoder(), "a.tlg", raw, pixels);
        var tags = "4:left=2:-7,3:top=1:3,4:name=3:cat,"u8.ToArray();
        byte[] wrapper = [.. "TLG0.0\0sds\x1a"u8, .. I(raw.Length), .. raw, .. "tags"u8, .. I(tags.Length), .. tags];
        await Check(new TlgImageDecoder(), "a.tlg", wrapper, pixels, -7, 3);
        using var source = new MemoryBinarySource(wrapper);
        using var set = (await new TlgImageDecoder().DecodeAsync("a.tlg", source, Default)).Value;
        Assert.Equal("cat", set.Images[0].Metadata["name"]);
        I(30001).CopyTo(raw, 12);
        using var huge = new MemoryBinarySource(raw);
        var result = await new TlgImageDecoder().DecodeAsync("a.tlg", huge, Default);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, result.Error!.Code);
    }

    [Fact]
    public async Task Tlg6GolombAndColor()
    {
        // One nonzero +1 (1101 in read order), zero run, one nonzero -1 (111).
        byte[] file = [.. "TLG6.0\0raw\x1a"u8, 3, 0, 0, 0, .. I(1), .. I(1), .. I(4),
            .. I(2), 0, 0, .. I(4), 11, .. I(2), 2, .. I(3), 7];
        await Check(new TlgImageDecoder(), "a.tlg", file, [255,0,1,255]);
        file[32] = 32;
        using var bad = new MemoryBinarySource(file);
        Assert.False((await new TlgImageDecoder().DecodeAsync("a.tlg", bad, Default)).IsSuccess);
    }

    [Fact]
    public async Task TlgTagsAllowBinaryValues()
    {
        byte[] raw = [.. "TLG5.0\0raw\x1a"u8, 4, .. I(2), .. I(1), .. I(1), .. I(29),
            1, .. I(2), 10, 1, 0, .. I(3), 0, 20, 2, 1, .. I(2), 30, 3, 1, .. I(2), 128, 255];
        byte[] pixels = [50,20,30,128,55,22,33,127];
        // Mirrors real tags chunks: ASCII keys/values mixed with binary payloads
        // such as 1:<0x02>=4:<0xAA 0x02 0x3A 0x00>, plus a text tag after it.
        byte[] binaryTags = [
            (byte)'1', (byte)':', 0x02, (byte)'=', (byte)'4', (byte)':', 0xAA, 0x02, (byte)':', 0x00, (byte)',',
            .. "4:left=3:-12,"u8,
            .. "4:name=3:cat,"u8,
        ];
        byte[] wrapper = [.. "TLG0.0\0sds\x1a"u8, .. I(raw.Length), .. raw, .. "tags"u8, .. I(binaryTags.Length), .. binaryTags];
        await Check(new TlgImageDecoder(), "a.tlg", wrapper, pixels, -12, 0);
        using var source = new MemoryBinarySource(wrapper);
        using var set = (await new TlgImageDecoder().DecodeAsync("a.tlg", source, Default)).Value;
        Assert.Equal("cat", set.Images[0].Metadata["name"]);
    }

    [Fact]
    public async Task G00TrueColorAndPalette()
    {
        var decoder = new G00ImageDecoder();
        byte[] color = [0,2,0,1,0, .. I(14), .. I(8), 1,3,2,1,16,0];
        await Check(decoder, "c.g00", color, [1,2,3,255,1,2,3,255]);
        color[^2] = 48;
        using var invalid = new MemoryBinarySource(color);
        Assert.False((await decoder.DecodeAsync("bad.g00", invalid, Default)).IsSuccess);
        byte[] palette = [1,1,0,1,0, .. I(16), .. I(7), 127,1,0,70,60,50,40,0];
        await Check(decoder, "p.g00", palette, [50,60,70,40]);
        palette[^1] = 1;
        using var bad = new MemoryBinarySource(palette);
        Assert.False((await decoder.DecodeAsync("bad.g00", bad, Default)).IsSuccess);
    }

    [Fact]
    public async Task G00CutTable()
    {
        byte[] cut = [1,0,1,0, .. new byte[24], .. I(1), .. I(1), .. new byte[80],
            .. new byte[6], 1,0,1,0, .. new byte[82], 10,20,30,40];
        byte[] data = [.. I(2), .. I(20), .. I(cut.Length), .. I(20 + cut.Length), .. I(cut.Length), .. cut, .. cut];
        byte[] packed = data.Chunk(8).SelectMany(b => b.Prepend((byte)255)).ToArray();
        byte[] file = [2,4,0,5,0, .. I(2), .. I(-2), .. I(4), .. new byte[16], .. new byte[24],
            .. I(packed.Length + 8), .. I(data.Length), .. packed];
        await Check(new G00ImageDecoder(), "s.g00", file, [30,20,10,40], -2, 4, reader: new G00SpriteMetadataReader());
        using var source = new MemoryBinarySource(file);
        using var set = (await new G00ImageDecoder().DecodeAsync("s.g00", source, Default)).Value;
        Assert.Equal(2, set.Images.Count);
    }

    [Fact]
    public async Task BgiRawAndLossless()
    {
        var decoder = new BgiImageDecoder();
        byte[] raw = [1,0,1,0,32,0,0,0, .. L(0), 11,22,33,44];
        await Check(decoder, "raw.bg", raw, [33,22,11,44]);
        // With 256 equal weights, each MSB-first Huffman code is its own symbol.
        var table = new byte[256];
        uint state = 0;
        for (int i = 0; i < table.Length; i++)
        {
            ulong product = (ulong)state * 22695477;
            table[i] = (byte)(1 + (product >> 16));
            state = (uint)(product + 1);
        }
        byte[] file = [.. "CompressedBG___\0"u8, 2,0,1,0, .. I(24), .. L(0), .. I(5), .. I(0),
            .. I(256), 0,0,1,0, .. table, 3,11,22,33,3];
        await Check(decoder, "a.cbg", file, [33,22,11,255,33,22,11,255]);
        file[44] = 1;
        using var bad = new MemoryBinarySource(file);
        Assert.False((await decoder.DecodeAsync("a.cbg", bad, Default)).IsSuccess);
    }

    [Fact]
    public async Task BgiCompressedV2DecodesDctBlocks()
    {
        const uint stateSeed = 123456789;
        const int encryptedLength = 0x80;
        byte[] header = new byte[0x30];
        "CompressedBG___\0"u8.CopyTo(header);
        header[16] = 8;
        header[18] = 8;
        I(24).CopyTo(header, 20);
        I((int)stateSeed).CopyTo(header, 36);
        I(encryptedLength).CopyTo(header, 40);
        header[44] = 128; // sum of 128 one-bytes
        header[45] = 0;   // xor of an even number of one-bytes
        header[46] = 2;

        byte[] encrypted = new byte[encryptedLength];
        uint state = stateSeed;
        for (int i = 0; i < encrypted.Length; i++)
        {
            ulong product = (ulong)state * 22695477;
            encrypted[i] = (byte)(1 + ((product >> 16) & 0xFF));
            state = (uint)(product + 1);
        }

        byte[] tree1 = [1, .. new byte[15]];
        byte[] tree2 = [1, .. new byte[175]];
        const int streamStart = 0x30 + encryptedLength;
        const int dataStart = streamStart + 16 + 176 + 4;
        const int relativeBase = dataStart - streamStart;
        byte[] inputData = [0, 0xC0, 0x01, 0, 0]; // row padding + varint(192) + DC/AC zero bits
        byte[] file =
        [
            .. header,
            .. encrypted,
            .. tree1,
            .. tree2,
            .. I(relativeBase),
            .. inputData
        ];

        byte[] expected = Enumerable.Repeat(new byte[] { 128, 128, 128, 255 }, 64).SelectMany(p => p).ToArray();
        using var source = new MemoryBinarySource(file);
        var result = await new BgiImageDecoder().DecodeAsync("dct.cbg", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var images = result.Value;
        Assert.Equal(expected, images.Images[0].Pixels);
    }

    private sealed class Resolver(byte[] data) : ICompanionResolver
    {
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(["a.msk"]);

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            Assert.Equal("a.msk", referencePath);
            return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
        }
    }

    [Fact]
    public async Task WipOpaqueOrMask()
    {
        byte[] wip = [.. "WIPF"u8, 1,0,24,0, .. I(1), .. I(1), .. I(-1), .. I(5), .. I(0), .. I(4), 7,1,2,3];
        var sink = new ListDiagnosticSink();
        await Check(new WipImageDecoder(), "a.wip", wip, [3,2,1,255], -1, 5, new() { Diagnostics = sink });
        var warning = Assert.Single(sink.Snapshot());
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(DiagnosticCode.MissingCompanion, warning.Code);
        byte[] mask = [.. "WIPF"u8, 1,0,8,0, .. I(1), .. I(1), .. new byte[12], .. I(2),
            20,40,60,0, .. new byte[1020], 1,0];
        await Check(new WipImageDecoder(), "a.wip", wip, [3,2,1,40], -1, 5, Default.WithCompanionResolver(new Resolver(mask)));
    }

    [Fact]
    public async Task PnaLayersAndIntegrity()
    {
        var png = Convert.FromHexString("89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c4890000000d49444154789c63e01291fb0f0001a4013c938b0eb70000000049454e44ae426082");
        byte[] layer = [.. L(0), .. I(-9), .. I(4), .. I(1), .. I(1), .. new byte[12], .. I(png.Length)];
        byte[] file = [.. "PNAP"u8, .. I(0), .. I(20), .. I(30), .. I(2), .. layer, .. layer, .. png, .. png];
        await Check(new PnaImageDecoder(), "a.pna", file, [10,20,30,255], -9, 4, reader: new PnaSpriteMetadataReader());
        using var source = new MemoryBinarySource(file);
        var limit = new OperationContext { Limits = new() { MaxDecodedImageBytes = 4 } };
        byte[] small = [.. file];
        I(1).CopyTo(small, 8);
        I(1).CopyTo(small, 12);
        using var layers = new MemoryBinarySource(small);
        var overflow = await new PnaImageDecoder().DecodeAsync("a.pna", layers, limit);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, overflow.Error!.Code);
        using var decoded = (await new PnaImageDecoder().DecodeAsync("a.pna", source, Default)).Value;
        Assert.Equal(2, decoded.Images.Count);
        Assert.Equal((20,30), (decoded.CanvasWidth, decoded.CanvasHeight));
        file[^1] ^= 1;
        using var bad = new MemoryBinarySource(file);
        Assert.False((await new PnaImageDecoder().DecodeAsync("a.pna", bad, Default)).IsSuccess);
    }

    [Fact]
    public async Task Hg3TwoFrames()
    {
        // Interleaved bit pairs yield 2,4,6,1 => signed deltas +1,+2,+3,-1.
        byte[] values = Z([0,0,20,98]), commands = Z([9,1]);
        byte[] body = [.. I(0), .. I(1), .. I(values.Length), .. I(4), .. I(commands.Length), .. I(2), .. values, .. commands];
        byte[] frame = [.. I(0), .. I(0), .. "stdinfo\0"u8, .. I(56), .. I(40), .. I(1), .. I(1), .. I(32),
            .. I(-8), .. I(9), .. I(10), .. I(12), .. new byte[12], .. "img0000\0"u8, .. I(0), .. I(body.Length), .. body];
        byte[] file = [.. "HG-3"u8, .. I(12), .. I(0x300), .. I(frame.Length), .. frame[4..], .. frame];
        await Check(new Hg3ImageDecoder(), "a.hg3", file, [3,2,1,255], -8, 9, reader: new Hg3SpriteMetadataReader());
        file[12] = 1;
        using var bad = new MemoryBinarySource(file);
        Assert.False((await new Hg3ImageDecoder().DecodeAsync("a.hg3", bad, Default)).IsSuccess);
    }
}
