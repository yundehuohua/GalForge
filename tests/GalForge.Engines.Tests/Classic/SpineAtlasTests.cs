using System.Buffers.Binary;
using System.IO.Compression;
using GalForge.Infrastructure.Vfs;

namespace GalForge.Engines.Tests.Classic;

public sealed class SpineAtlasTests
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            table[i] = crc;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in bytes)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static byte[] PngChunk(string tag, ReadOnlySpan<byte> body)
    {
        byte[] chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, body.Length);
        Encoding.ASCII.GetBytes(tag).CopyTo(chunk, 4);
        body.CopyTo(chunk.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(
            chunk.AsSpan(8 + body.Length),
            Crc32(chunk.AsSpan(4, 4 + body.Length)));
        return chunk;
    }

    private static byte[] MakePng(int width, int height, byte[] pixels, byte colorType = 6)
    {
        int bpp = colorType == 2 ? 3 : 4;
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8;
        ihdr[9] = colorType;

        int rowBytes = width * bpp;
        byte[] scanlines = new byte[height * (rowBytes + 1)];
        for (int y = 0; y < height; y++)
            pixels.AsSpan(y * rowBytes, rowBytes).CopyTo(scanlines.AsSpan(y * (rowBytes + 1) + 1));

        byte[] packed;
        using (var memory = new MemoryStream())
        {
            using (var zlib = new ZLibStream(memory, CompressionLevel.Fastest, true))
                zlib.Write(scanlines);
            packed = memory.ToArray();
        }

        return
        [
            137, 80, 78, 71, 13, 10, 26, 10,
            .. PngChunk("IHDR", ihdr),
            .. PngChunk("IDAT", packed),
            .. PngChunk("IEND", [])
        ];
    }

    private static byte[] MakeBmp24(int width, int height, byte[] rgbTopDown)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int pixelBytes = rowStride * height;
        byte[] bmp = new byte[54 + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), pixelBytes);

        for (int y = 0; y < height; y++)
        {
            int dstRow = 54 + (height - 1 - y) * rowStride;
            int srcRow = y * width * 3;
            for (int x = 0; x < width; x++)
            {
                bmp[dstRow + x * 3] = rgbTopDown[srcRow + x * 3 + 2];
                bmp[dstRow + x * 3 + 1] = rgbTopDown[srcRow + x * 3 + 1];
                bmp[dstRow + x * 3 + 2] = rgbTopDown[srcRow + x * 3];
            }
        }

        return bmp;
    }

    private static byte[] RotatePixels(byte[] src, int width, int height, int packDegreesCcw)
    {
        int dstW = packDegreesCcw is 90 or 270 ? height : width;
        int dstH = packDegreesCcw is 90 or 270 ? width : height;
        byte[] dst = new byte[dstW * dstH * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int dx, dy;
                switch (packDegreesCcw)
                {
                    case 0:
                        dx = x;
                        dy = y;
                        break;
                    case 90:
                        dx = y;
                        dy = width - 1 - x;
                        break;
                    case 180:
                        dx = width - 1 - x;
                        dy = height - 1 - y;
                        break;
                    case 270:
                        dx = height - 1 - y;
                        dy = x;
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(packDegreesCcw));
                }

                src.AsSpan((y * width + x) * 4, 4).CopyTo(dst.AsSpan((dy * dstW + dx) * 4, 4));
            }
        }
        return dst;
    }

    private static void Blit(byte[] canvas, int canvasWidth, int dstX, int dstY, byte[] rect, int width, int height)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                rect.AsSpan((y * width + x) * 4, 4).CopyTo(canvas.AsSpan(((dstY + y) * canvasWidth + (dstX + x)) * 4, 4));
            }
        }
    }

    private static byte[] SampleRect3x2() =>
    [
        // Row 0: R, G, B
        255, 0, 0, 255,
        0, 255, 0, 200,
        0, 0, 255, 180,
        // Row 1: C, M, Y
        0, 255, 255, 160,
        255, 0, 255, 140,
        255, 255, 0, 120
    ];

    private sealed class MapCompanionResolver(
        IReadOnlyDictionary<string, byte[]> files,
        CancellationTokenSource? cancelOnPath = null,
        string? cancelTriggerPath = null) : ICompanionResolver
    {
        public List<string> RequestedPaths { get; } = [];

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            RequestedPaths.Add(referencePath);
            if (cancelTriggerPath is not null &&
                string.Equals(referencePath, cancelTriggerPath, StringComparison.Ordinal))
            {
                cancelOnPath?.Cancel();
                context.CancellationToken.ThrowIfCancellationRequested();
            }

            if (!files.TryGetValue(referencePath, out byte[]? data))
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"Missing test companion: {referencePath}",
                    referencePath));
            }

            return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());
    }

    private static async Task<DecodedImageSet> DecodeAsync(
        string atlasName,
        byte[] atlasBytes,
        IReadOnlyDictionary<string, byte[]> companions,
        OperationContext? context = null)
    {
        var decoder = new SpineAtlasImageDecoder();
        using var source = new MemoryBinarySource(atlasBytes);
        OperationContext ctx = (context ?? Default).WithCompanionResolver(
            (context ?? Default).CompanionResolver ?? new MapCompanionResolver(companions));
        FormatProbeResult probe = decoder.Probe(atlasName, source, ctx.Limits);
        Assert.True(probe.IsMatch);
        Assert.Equal("image.spine.atlas", probe.FormatId);
        Assert.False(probe.IsProtected);

        Result<DecodedImageSet> result = await decoder.DecodeAsync(atlasName, source, ctx);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    [Fact]
    public void ProbeMatchesLegacyAndModernSyntaxAndRejectsNonSpine()
    {
        var decoder = new SpineAtlasImageDecoder();

        const string legacy =
            "\r\nhero.png\r\n" +
            "size: 8, 8\r\n" +
            "format: RGBA8888\r\n" +
            "filter: Linear, Linear\r\n" +
            "repeat: none\r\n" +
            "head\r\n" +
            "  rotate: false\r\n" +
            "  xy: 1, 2\r\n" +
            "  size: 3, 2\r\n" +
            "  orig: 6, 8\r\n" +
            "  offset: 1, 2\r\n" +
            "  index: -1\r\n";
        byte[] legacyBom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(legacy)];
        using (var src = new MemoryBinarySource(legacyBom))
            Assert.True(decoder.Probe("hero.atlas", src, Default.Limits).IsMatch);

        const string modern =
            "hero.png\n" +
            "size: 16, 16\n" +
            "filter: Nearest, Nearest\n" +
            "pma: true\n" +
            "scale: 0.5\n" +
            "arm\n" +
            "bounds: 0, 0, 4, 4\n" +
            "offsets: 1, 2, 8, 8\n" +
            "rotate: 90\n";
        using (var src = new MemoryBinarySource(Encoding.UTF8.GetBytes(modern)))
        {
            Assert.True(decoder.Probe("hero.atlas", src, Default.Limits).IsMatch);
            // Truncated probe window inside valid page header still matches (includes complete size and filter lines).
            Assert.True(decoder.Probe("hero.atlas", src, new ResourceLimits { MaxProbeBytes = 48 }).IsMatch);
            // Wrong extension is rejected.
            Assert.False(decoder.Probe("hero.txt", src, Default.Limits).IsMatch);
        }

        byte[][] rejected =
        [
            [],
            new byte[200],
            [0xFF, 0xFE, 0xFD],
            Encoding.UTF8.GetBytes("name: hero.png\nsize: 8, 8\n"),
            Encoding.UTF8.GetBytes("hero.png\nbar: baz\n"),
            Encoding.UTF8.GetBytes("hero.png\nsize: 8, 8\n"),
            Encoding.UTF8.GetBytes("hero.png\nsize: abc, def\n"),
            Encoding.UTF8.GetBytes("hero.png\0extra\nsize: 8, 8\n")
        ];

        foreach (byte[] payload in rejected)
        {
            using var src = new MemoryBinarySource(payload);
            Assert.False(decoder.Probe("bad.atlas", src, Default.Limits).IsMatch);
        }
    }

    [Fact]
    public async Task LegacySyntaxCroppingRotationAndOriginalOffsets()
    {
        byte[] sample = SampleRect3x2();
        byte[] rotated90 = RotatePixels(sample, 3, 2, 90);
        byte[] page = new byte[8 * 8 * 4];
        Blit(page, 8, 1, 2, sample, 3, 2);
        Blit(page, 8, 5, 1, rotated90, 2, 3);

        const string atlas =
            "\r\nsheet.png\r\n" +
            "size: 8, 8\r\n" +
            "format: RGBA8888\r\n" +
            "filter: Linear, Linear\r\n" +
            "repeat: none\r\n" +
            "pose\r\n" +
            "  rotate: false\r\n" +
            "  xy: 1, 2\r\n" +
            "  size: 3, 2\r\n" +
            "  orig: 10, 12\r\n" +
            "  offset: 2, 3\r\n" +
            "  index: 0\r\n" +
            "pose\r\n" +
            "  rotate: true\r\n" +
            "  xy: 5, 1\r\n" +
            "  size: 3, 2\r\n" +
            "  orig: 12, 10\r\n" +
            "  offset: 4, 1\r\n" +
            "  index: 1\r\n";

        using DecodedImageSet set = await DecodeAsync(
            "hero.atlas",
            Encoding.UTF8.GetBytes(atlas),
            new Dictionary<string, byte[]> { ["sheet.png"] = MakePng(8, 8, page) });

        Assert.Equal(2, set.Images.Count);
        Assert.Equal((12, 12), (set.CanvasWidth, set.CanvasHeight));
        Assert.Equal("legacy", set.Metadata["spine.syntax"]);
        Assert.Equal("1", set.Metadata["spine.pages"]);
        Assert.Equal("2", set.Metadata["spine.regions"]);

        DecodedImage first = set.Images[0];
        Assert.Equal("pose_0", first.Name);
        Assert.Equal((3, 2), (first.Width, first.Height));
        Assert.Equal((2, 12 - 2 - 3), (first.OffsetX, first.OffsetY));
        Assert.Equal((10, 12), (first.CanvasWidth, first.CanvasHeight));
        Assert.Equal(sample, first.Pixels);
        Assert.Equal("0", first.Metadata["spine.rotate"]);
        Assert.Equal("2,3", first.Metadata["spine.offset"]);
        Assert.Equal("10,12", first.Metadata["spine.orig"]);

        DecodedImage second = set.Images[1];
        Assert.Equal("pose_1", second.Name);
        Assert.Equal((3, 2), (second.Width, second.Height));
        Assert.Equal((4, 10 - 2 - 1), (second.OffsetX, second.OffsetY));
        Assert.Equal((12, 10), (second.CanvasWidth, second.CanvasHeight));
        Assert.Equal(sample, second.Pixels);
        Assert.Equal("90", second.Metadata["spine.rotate"]);
    }

    [Fact]
    public async Task ModernSyntaxSupportsAllRotationAnglesAndOffsets()
    {
        byte[] sample = SampleRect3x2();
        byte[] page = new byte[12 * 8 * 4];
        Blit(page, 12, 0, 0, RotatePixels(sample, 3, 2, 0), 3, 2);
        Blit(page, 12, 4, 0, RotatePixels(sample, 3, 2, 90), 2, 3);
        Blit(page, 12, 7, 0, RotatePixels(sample, 3, 2, 180), 3, 2);
        Blit(page, 12, 0, 4, RotatePixels(sample, 3, 2, 270), 2, 3);

        // Omit size/filter/repeat to verify optional Spine 4.x page headers.
        const string atlas =
            "sheet.png\r" +
            "scale: 0.5\r" +
            "rot0\r" +
            "bounds: 0, 0, 3, 2\r" +
            "offsets: 1, 2, 6, 8\r" +
            "split: 1, 1, 0, 0\r" +
            "pad: 0, 1, 2, 3\r" +
            "rot90\r" +
            "bounds: 4, 0, 3, 2\r" +
            "offsets: 0, 3, 5, 7\r" +
            "rotate: 90\r" +
            "rot180\r" +
            "bounds: 7, 0, 3, 2\r" +
            "rotate: 180\r" +
            "rot270\r" +
            "bounds: 0, 4, 3, 2\r" +
            "rotate: 270\r";

        using DecodedImageSet set = await DecodeAsync(
            "angles.atlas",
            Encoding.UTF8.GetBytes(atlas),
            new Dictionary<string, byte[]> { ["sheet.png"] = MakePng(12, 8, page) });

        Assert.Equal("v4", set.Metadata["spine.syntax"]);
        Assert.Equal(4, set.Images.Count);
        foreach (DecodedImage image in set.Images)
        {
            Assert.Equal((3, 2), (image.Width, image.Height));
            Assert.Equal(sample, image.Pixels);
        }

        Assert.Equal((1, 8 - 2 - 2), (set.Images[0].OffsetX, set.Images[0].OffsetY));
        Assert.Equal("0.5", set.Images[0].Metadata["spine.scale"]);
        Assert.Equal("1,1,0,0", set.Images[0].Metadata["spine.split"]);
        Assert.Equal("0,1,2,3", set.Images[0].Metadata["spine.pad"]);
        Assert.Equal((0, 7 - 2 - 3), (set.Images[1].OffsetX, set.Images[1].OffsetY));
        Assert.Equal("180", set.Images[2].Metadata["spine.rotate"]);
        Assert.Equal("270", set.Images[3].Metadata["spine.rotate"]);
    }

    [Fact]
    public async Task MultiPageAndSharedTextureWithDifferentPmaSettings()
    {
        byte[] sharedPixels =
        [
            100, 50, 25, 128,   // valid premul-ish semi-transparent
            90, 40, 20, 0,      // zero alpha with nonzero RGB
            200, 100, 50, 100,  // R/G > A super-luminous PMA clamped on unpremul
            12, 34, 56, 255     // opaque
        ];
        byte[] page2Rgb =
        [
            11, 22, 33,
            44, 55, 66
        ];

        const string atlas =
            "shared.png\n" +
            "size: 2, 2\n" +
            "pma: false\n" +
            "straight\n" +
            "bounds: 0, 0, 2, 2\n" +
            "\n" +
            "sub\\page2.bmp\n" +
            "size: 2, 1\n" +
            "bmpRegion\n" +
            "bounds: 0, 0, 2, 1\n" +
            "\n\n" +
            "shared.png\n" +
            "size: 2, 2\n" +
            "pma: true\n" +
            "unpremul\n" +
            "bounds: 0, 0, 2, 2\n";

        var resolver = new MapCompanionResolver(new Dictionary<string, byte[]>
        {
            ["shared.png"] = MakePng(2, 2, sharedPixels),
            ["sub/page2.bmp"] = MakeBmp24(2, 1, page2Rgb)
        });

        using DecodedImageSet set = await DecodeAsync(
            "multi.atlas",
            Encoding.UTF8.GetBytes(atlas),
            new Dictionary<string, byte[]>(),
            Default.WithCompanionResolver(resolver));

        Assert.Equal(2, resolver.RequestedPaths.Count);
        Assert.Equal(new[] { "shared.png", "sub/page2.bmp" }, resolver.RequestedPaths);
        Assert.Equal(3, set.Images.Count);
        Assert.Equal("straight", set.Images[0].Name);
        Assert.Equal("bmpRegion", set.Images[1].Name);
        Assert.Equal("unpremul", set.Images[2].Name);

        Assert.Equal(sharedPixels, set.Images[0].Pixels);
        Assert.Equal<byte[]>([11, 22, 33, 255, 44, 55, 66, 255], set.Images[1].Pixels);

        byte[] expectedUnpremul =
        [
            (byte)Math.Min(255, (100 * 255 + 64) / 128),
            (byte)Math.Min(255, (50 * 255 + 64) / 128),
            (byte)Math.Min(255, (25 * 255 + 64) / 128),
            128,
            0, 0, 0, 0,
            255, 255, 128, 100,
            12, 34, 56, 255
        ];
        Assert.Equal(expectedUnpremul, set.Images[2].Pixels);
        Assert.Equal("true", set.Images[2].Metadata["spine.pma"]);
    }

    [Fact]
    public async Task PmaOpaqueAndSingleRegionFastPath()
    {
        byte[] pmaPixels =
        [
            64, 32, 16, 128,
            10, 20, 30, 255
        ];
        const string pmaAtlas =
            "one.png\n" +
            "size: 2, 1\n" +
            "pma: true\n" +
            "full\n" +
            "bounds: 0, 0, 2, 1\n";

        var exactLimit = new OperationContext
        {
            Limits = new ResourceLimits { MaxDecodedImageBytes = 8 }
        };

        using (DecodedImageSet set = await DecodeAsync(
                   "one.atlas",
                   Encoding.UTF8.GetBytes(pmaAtlas),
                   new Dictionary<string, byte[]> { ["one.png"] = MakePng(2, 1, pmaPixels) },
                   exactLimit))
        {
            DecodedImage image = Assert.Single(set.Images);
            Assert.Equal<byte[]>([128, 64, 32, 128, 10, 20, 30, 255], image.Pixels);
        }

        byte[] rgb = [100, 150, 200];
        const string opaqueAtlas =
            "rgb.png\n" +
            "size: 1, 1\n" +
            "pma: true\n" +
            "dot\n" +
            "bounds: 0, 0, 1, 1\n";

        using DecodedImageSet opaqueSet = await DecodeAsync(
            "rgb.atlas",
            Encoding.UTF8.GetBytes(opaqueAtlas),
            new Dictionary<string, byte[]> { ["rgb.png"] = MakePng(1, 1, rgb, colorType: 2) });

        Assert.Equal<byte[]>([100, 150, 200, 255], Assert.Single(opaqueSet.Images).Pixels);
    }

    [Fact]
    public async Task StrictPixelAndSyntaxValidation()
    {
        var decoder = new SpineAtlasImageDecoder();
        byte[] validPng4x2 = MakePng(4, 2, new byte[4 * 2 * 4]);
        var companions = new Dictionary<string, byte[]> { ["sheet.png"] = validPng4x2 };
        OperationContext ctx = Default.WithCompanionResolver(new MapCompanionResolver(companions));

        (string Atlas, DiagnosticCode Expected)[] badCases =
        [
            ("sheet.png\nsize: 8, 8\nr\nbounds: 0, 0, 1, 1\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nbounds: 3, 0, 2, 1\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nbounds: 2, 0, 3, 1\nrotate: 90\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nbounds: 0, 0, 2, 2\noffsets: 2, 0, 3, 2\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nbounds: 0, 0, 2, 2\noffsets: -1, 0, 4, 4\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nbounds: 0, 0, 2, 2\nxy: 0, 0\nsize: 2, 2\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nbounds: 0, 0, 2, 2\noffsets: 0, 0, 2, 2\norig: 2, 2\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nxy: 0, 0\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nxy: 0, 0\nsize: 2, 2\noffset: 0, 0\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\npma: true\npma: false\nr\nbounds: 0, 0, 1, 1\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nbounds: 0, 0, 1, 1\nbounds: 0, 0, 1, 1\n", DiagnosticCode.MalformedData),
            ("sheet.png\nsize: 4, 2\nr\nbounds: 0, 0, 1, 1\nrotate: 45\n", DiagnosticCode.UnsupportedVariant),
            ("sheet.png\nsize: 4, 2\n\nother.png\nsize: 4, 2\nr\nbounds: 0, 0, 1, 1\n", DiagnosticCode.MalformedData)
        ];

        foreach (var (atlasText, expectedCode) in badCases)
        {
            using var source = new MemoryBinarySource(Encoding.UTF8.GetBytes(atlasText));
            Result<DecodedImageSet> result = await decoder.DecodeAsync("bad.atlas", source, ctx);
            Assert.False(result.IsSuccess, atlasText);
            Assert.Equal(expectedCode, result.Error!.Code);
        }

        // Truncated PNG fails strictly.
        const string validAtlas = "sheet.png\nsize: 4, 2\nr\nbounds: 0, 0, 2, 2\n";
        using (var src = new MemoryBinarySource(Encoding.UTF8.GetBytes(validAtlas)))
        {
            var truncatedCtx = Default.WithCompanionResolver(
                new MapCompanionResolver(new Dictionary<string, byte[]> { ["sheet.png"] = validPng4x2[..^12] }));
            Result<DecodedImageSet> res = await decoder.DecodeAsync("trunc.atlas", src, truncatedCtx);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);

            // Missing resolver.
            Result<DecodedImageSet> noResolver = await decoder.DecodeAsync("nores.atlas", src, Default);
            Assert.False(noResolver.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, noResolver.Error!.Code);

            // Missing companion file.
            var missingCtx = Default.WithCompanionResolver(
                new MapCompanionResolver(new Dictionary<string, byte[]>()));
            Result<DecodedImageSet> missing = await decoder.DecodeAsync("miss.atlas", src, missingCtx);
            Assert.False(missing.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error!.Code);
        }
    }

    [Theory]
    [InlineData("../escape.png", DiagnosticCode.PathValidationFailed)]
    [InlineData("sub/../../escape.png", DiagnosticCode.PathValidationFailed)]
    [InlineData("/abs.png", DiagnosticCode.PathValidationFailed)]
    [InlineData(@"\\server\share\a.png", DiagnosticCode.PathValidationFailed)]
    [InlineData("CON.png", DiagnosticCode.PathValidationFailed)]
    [InlineData("bad./a.png", DiagnosticCode.PathValidationFailed)]
    [InlineData("bad.png.", DiagnosticCode.PathValidationFailed)]
    [InlineData(@"C:\abs.png", DiagnosticCode.MalformedData)]
    [InlineData("a.png:stream", DiagnosticCode.MalformedData)]
    public async Task StrictPathValidationBlocksUnsafeReferences(string unsafePath, DiagnosticCode expectedCode)
    {
        var decoder = new SpineAtlasImageDecoder();
        var resolver = new MapCompanionResolver(new Dictionary<string, byte[]>());
        string atlas = $"{unsafePath}\nsize: 1, 1\nr\nbounds: 0, 0, 1, 1\n";

        using var source = new MemoryBinarySource(Encoding.UTF8.GetBytes(atlas));
        Result<DecodedImageSet> result = await decoder.DecodeAsync(
            "unsafe.atlas",
            source,
            Default.WithCompanionResolver(resolver));

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedCode, result.Error!.Code);
        Assert.Empty(resolver.RequestedPaths);
    }

    [Fact]
    public async Task HostCompanionResolverLoadsSafeSubdirectoryTexture()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "galforge-spine-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            string pagesDir = Path.Combine(tempRoot, "chars", "pages");
            Directory.CreateDirectory(pagesDir);
            byte[] pixels = [10, 20, 30, 255];
            await File.WriteAllBytesAsync(Path.Combine(pagesDir, "p1.png"), MakePng(1, 1, pixels));

            const string atlas =
                "pages/p1.png\n" +
                "size: 1, 1\n" +
                "dot\n" +
                "bounds: 0, 0, 1, 1\n";
            var resolver = new HostCompanionResolver(tempRoot, "chars");
            using DecodedImageSet set = await DecodeAsync(
                "hero.atlas",
                Encoding.UTF8.GetBytes(atlas),
                new Dictionary<string, byte[]>(),
                Default.WithCompanionResolver(resolver));

            Assert.Equal(pixels, Assert.Single(set.Images).Pixels);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task StrictResourceLimitsAndCancellation()
    {
        var decoder = new SpineAtlasImageDecoder();
        byte[] png = MakePng(4, 2, new byte[4 * 2 * 4]);
        const string atlas =
            "sheet.png\n" +
            "size: 4, 2\n" +
            "a\n" +
            "bounds: 0, 0, 2, 2\n" +
            "b\n" +
            "bounds: 2, 0, 2, 2\n";
        byte[] atlasBytes = Encoding.UTF8.GetBytes(atlas);
        var files = new Dictionary<string, byte[]> { ["sheet.png"] = png };

        using var source = new MemoryBinarySource(atlasBytes);

        // MaxMetadataBytes.
        var metaLimit = new OperationContext
        {
            CompanionResolver = new MapCompanionResolver(files),
            Limits = new ResourceLimits { MaxMetadataBytes = atlasBytes.Length - 1 }
        };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.atlas", source, metaLimit)).Error!.Code);

        // MaxMemoryCacheBytes on companion encoded bytes.
        var cacheLimit = new OperationContext
        {
            CompanionResolver = new MapCompanionResolver(files),
            Limits = new ResourceLimits { MaxMemoryCacheBytes = png.Length - 1 }
        };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.atlas", source, cacheLimit)).Error!.Code);

        // MaxImageDimension on page.
        var dimLimit = new OperationContext
        {
            CompanionResolver = new MapCompanionResolver(files),
            Limits = new ResourceLimits { MaxImageDimension = 3 }
        };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.atlas", source, dimLimit)).Error!.Code);

        // MaxImageDimension on region orig.
        using (var bigOrig = new MemoryBinarySource(Encoding.UTF8.GetBytes(
                   "sheet.png\nsize: 4, 2\na\nbounds: 0, 0, 1, 1\noffsets: 0, 0, 100, 100\n")))
        {
            var origDimLimit = new OperationContext
            {
                CompanionResolver = new MapCompanionResolver(files),
                Limits = new ResourceLimits { MaxImageDimension = 16 }
            };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.atlas", bigOrig, origDimLimit)).Error!.Code);
        }

        // MaxDecodedImageBytes (page 32 + region a 16 + region b 16 = 64 > 60).
        var memLimit = new OperationContext
        {
            CompanionResolver = new MapCompanionResolver(files),
            Limits = new ResourceLimits { MaxDecodedImageBytes = 60 }
        };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.atlas", source, memLimit)).Error!.Code);

        // MaxEntryCount.
        var entryLimit = new OperationContext
        {
            CompanionResolver = new MapCompanionResolver(files),
            Limits = new ResourceLimits { MaxEntryCount = 1 }
        };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.atlas", source, entryLimit)).Error!.Code);

        // Pre-cancelled token.
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            var cancelCtx = new OperationContext
            {
                CompanionResolver = new MapCompanionResolver(files),
                CancellationToken = preCancelled.Token
            };
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await decoder.DecodeAsync("a.atlas", source, cancelCtx));
        }

        // Cancelled mid-decode while opening page 2.
        const string twoPageAtlas =
            "sheet.png\n" +
            "size: 4, 2\n" +
            "a\n" +
            "bounds: 0, 0, 2, 2\n" +
            "\n" +
            "sheet2.png\n" +
            "size: 4, 2\n" +
            "b\n" +
            "bounds: 0, 0, 2, 2\n";
        using var twoPageSrc = new MemoryBinarySource(Encoding.UTF8.GetBytes(twoPageAtlas));
        using var midCancel = new CancellationTokenSource();
        var midResolver = new MapCompanionResolver(
            new Dictionary<string, byte[]> { ["sheet.png"] = png, ["sheet2.png"] = png },
            midCancel,
            "sheet2.png");
        var midCtx = new OperationContext
        {
            CompanionResolver = midResolver,
            CancellationToken = midCancel.Token
        };
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await decoder.DecodeAsync("two.atlas", twoPageSrc, midCtx));
    }
}
