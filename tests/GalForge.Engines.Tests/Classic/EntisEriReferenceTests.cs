using GalForge.Infrastructure.Vfs;

namespace GalForge.Engines.Tests.Classic;

public class EntisEriReferenceTests
{
    private const int KindRgb = 1;
    private const int KindRgba = 0x04000001;
    private const int KindIndexed = 0x01000001;
    private const int KindGray = 2;

    private static byte[] Chunk(string tag, byte[] body) =>
        [.. Encoding.ASCII.GetBytes(tag), .. L(body.Length), .. body];

    private static string Gamma(int n) =>
        string.Concat(Convert.ToString(n, 2)[1..].Select(ch => "1" + ch)) + "0";

    /// <summary>
    /// Encodes a single-tile (degree = 1, 2x2) lossless gamma frame from visual top-down RGBA pixels.
    /// Pixels are provided row-major from top to bottom as (R, G, B, A).
    /// </summary>
    private static byte[] BuildEri(
        int width,
        int signedHeight,
        int kind,
        int depth,
        byte[] rgbaTopDown,
        byte[]? descript = null,
        byte[]? palette = null,
        int transform = 0x03020000,
        bool extraDescript = false)
    {
        int height = Math.Abs(signedHeight);
        if (width is <= 0 or > 2 || height is <= 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(width));

        int channels = (kind, depth) switch
        {
            (KindRgb, 24 or 32) => 3,
            (KindRgba, 32) => 4,
            (KindIndexed or KindGray, 8) => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        const int tile = 2;
        const int area = tile * tile;
        var block = new byte[area * channels];
        bool useCarry = kind != KindIndexed;

        for (int channel = 0; channel < channels; channel++)
        {
            var prevRow = new byte[tile];
            for (int y = 0; y < tile; y++)
            {
                int visualRow = signedHeight > 0 ? height - 1 - y : y;
                byte prevDelta = 0;
                for (int x = 0; x < tile; x++)
                {
                    byte target = 0;
                    if (y < height && x < width && visualRow is >= 0 && visualRow < height)
                    {
                        int p = (visualRow * width + x) * 4;
                        target = channel switch
                        {
                            0 => channels == 1 ? rgbaTopDown[p] : rgbaTopDown[p + 2], // B or Gray/Index
                            1 => rgbaTopDown[p + 1],                                 // G
                            2 => rgbaTopDown[p],                                     // R
                            3 => rgbaTopDown[p + 3],                                 // A
                            _ => 0
                        };
                    }

                    if (!useCarry)
                    {
                        block[channel * area + y * tile + x] = target;
                    }
                    else
                    {
                        byte delta = unchecked((byte)(target - prevRow[x]));
                        byte raw = unchecked((byte)(delta - prevDelta));
                        prevRow[x] = target;
                        prevDelta = delta;
                        block[channel * area + y * tile + x] = raw;
                    }
                }
            }
        }

        byte[] bits = EncodeGammaFrame(block, includeColorOp: channels > 1);
        byte[] info =
        [
            .. I(0x20100), .. I(transform), .. I(-1), .. I(kind),
            .. I(width), .. I(signedHeight), .. I(depth),
            .. new byte[24], .. I(1), .. new byte[12]
        ];

        var headerChunks = new List<byte>();
        headerChunks.AddRange(Chunk("ImageInf", info));
        if (descript is not null)
            headerChunks.AddRange(Chunk("descript", descript));
        if (extraDescript)
            headerChunks.AddRange(Chunk("descript", Encoding.UTF8.GetBytes("second")));

        var streamChunks = new List<byte>();
        if (palette is not null)
            streamChunks.AddRange(Chunk("Palette ", palette));
        streamChunks.AddRange(Chunk("ImageFrm", [1, 0, 0, 0, .. bits]));

        byte[] body =
        [
            .. Chunk("Header  ", [.. headerChunks]),
            .. Chunk("Stream  ", [.. streamChunks])
        ];
        return
        [
            .. "Entis\x1a"u8, .. new byte[10],
            .. "Entis Rasterized Image"u8, .. new byte[18],
            .. L(body.Length), .. body
        ];
    }

    private static byte[] EncodeGammaFrame(byte[] values, bool includeColorOp)
    {
        var sb = new StringBuilder();
        sb.Append('0'); // frame marker
        if (includeColorOp)
            sb.Append("0000"); // color op 0 (vertical+horizontal carry only)

        bool literal = values[0] != 0;
        sb.Append(literal ? '1' : '0');

        int index = 0;
        while (index < values.Length)
        {
            int end = index;
            while (end < values.Length && (values[end] != 0) == literal)
                end++;

            int count = end - index;
            sb.Append(Gamma(count));
            if (literal)
            {
                for (int i = index; i < end; i++)
                {
                    sb.Append('0');
                    sb.Append(Gamma(values[i]));
                }
            }

            index = end;
            literal = !literal;
        }

        while (sb.Length % 8 != 0)
            sb.Append('0');

        string bitString = sb.ToString();
        return Enumerable.Range(0, bitString.Length / 8)
            .Select(i => Convert.ToByte(bitString.Substring(i * 8, 8), 2))
            .ToArray();
    }

    private static byte[] DescRef(string referencePath, string lineEnding = "\r\n", bool utf16 = false,
        bool utf8Bom = false, bool trailingNull = false)
    {
        string text = $"#reference-file{lineEnding}{referencePath}{lineEnding}" + (trailingNull ? "\0" : string.Empty);
        if (utf16)
            return [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return utf8Bom ? [0xEF, 0xBB, 0xBF, .. bytes] : bytes;
    }

    private sealed class TrackingBinarySource(byte[] data) : IBinarySource
    {
        private readonly MemoryBinarySource _inner = new(data);
        public int DisposeCount { get; private set; }
        public long Length => _inner.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(DisposeCount > 0, this);
            return _inner.ReadAt(offset, destination);
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(DisposeCount > 0, this);
            return _inner.ReadAtAsync(offset, destination, cancellationToken);
        }

        public IBinarySource Slice(long offset, long length)
        {
            ObjectDisposedException.ThrowIf(DisposeCount > 0, this);
            return _inner.Slice(offset, length);
        }

        public Stream OpenRead()
        {
            ObjectDisposedException.ThrowIf(DisposeCount > 0, this);
            return _inner.OpenRead();
        }

        public void Dispose()
        {
            DisposeCount++;
            _inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TrackingCompanionResolver(
        IReadOnlyDictionary<string, byte[]> files,
        CancellationTokenSource? cancelOnPath = null,
        string? cancelTrigger = null) : ICompanionResolver
    {
        public List<string> RequestedPaths { get; } = [];
        public List<(string Path, TrackingBinarySource Source)> OpenedSources { get; } = [];

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            RequestedPaths.Add(referencePath);
            if (cancelTrigger is not null && string.Equals(referencePath, cancelTrigger, StringComparison.Ordinal))
                cancelOnPath?.Cancel();

            if (!files.TryGetValue(referencePath, out byte[]? bytes))
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"Missing test companion: {referencePath}",
                    referencePath));
            }

            var tracked = new TrackingBinarySource(bytes);
            OpenedSources.Add((referencePath, tracked));
            return ValueTask.FromResult(Result<IBinarySource>.Ok(tracked));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());
    }

    [Fact]
    public async Task CompositesRgbaModulo256AcrossMixedOrientations()
    {
        byte[] basePixels =
        [
            10, 200, 250, 200,   1, 2, 3, 255,
            100, 50, 25, 10,     240, 241, 242, 243
        ];
        byte[] deltaPixels =
        [
            5, 100, 10, 100,     255, 255, 255, 1,
            200, 206, 231, 246,  20, 19, 18, 17
        ];

        // Base is bottom-up (signedHeight > 0), delta is top-down (signedHeight < 0).
        byte[] baseFile = BuildEri(2, 2, KindRgba, 32, basePixels);
        byte[] deltaFile = BuildEri(2, -2, KindRgba, 32, deltaPixels, DescRef("base.eri"));

        var resolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["base.eri"] = baseFile
        });
        using var root = new TrackingBinarySource(deltaFile);
        var ctx = Default.WithCompanionResolver(resolver);

        using var set = (await new EntisEriImageDecoder().DecodeAsync("delta.eri", root, ctx)).Value;
        byte[] expected =
        [
            15, 44, 4, 44,     0, 1, 2, 0,
            44, 0, 0, 0,       4, 4, 4, 4
        ];
        Assert.Equal(expected, Assert.Single(set.Images).Pixels);
        Assert.Equal("1", set.Metadata["eri.referenceCount"]);
        Assert.Equal(0, root.DisposeCount);
        Assert.Single(resolver.OpenedSources);
        Assert.Equal(1, resolver.OpenedSources[0].Source.DisposeCount);
    }

    [Theory]
    [InlineData(KindRgb, 24, KindRgb, 24, 255)]
    [InlineData(KindRgb, 32, KindRgb, 32, 255)]
    [InlineData(KindRgb, 32, KindRgba, 32, 128)]
    [InlineData(KindRgb, 24, KindRgba, 32, 128)]
    [InlineData(KindRgba, 32, KindRgb, 24, 255)]
    [InlineData(KindRgba, 32, KindRgb, 32, 255)]
    public async Task PreservesOpaqueAndNonAlphaFormats(
        int baseKind, int baseDepth, int deltaKind, int deltaDepth, byte expectedAlpha)
    {
        byte[] basePixels = [10, 200, 250, 190];
        byte[] deltaPixels = [5, 100, 10, 128];

        byte[] baseFile = BuildEri(1, -1, baseKind, baseDepth, basePixels);
        byte[] deltaFile = BuildEri(1, -1, deltaKind, deltaDepth, deltaPixels, DescRef("base.eri"));

        var resolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["base.eri"] = baseFile
        });
        using var root = new TrackingBinarySource(deltaFile);
        using var set = (await new EntisEriImageDecoder().DecodeAsync(
            "delta.eri", root, Default.WithCompanionResolver(resolver))).Value;

        Assert.Equal(new byte[] { 15, 44, 4, expectedAlpha }, Assert.Single(set.Images).Pixels);
        Assert.Equal(1, resolver.OpenedSources[0].Source.DisposeCount);
    }

    [Fact]
    public async Task RejectsIndexedAndGrayscaleReferenceCombinations()
    {
        var decoder = new EntisEriImageDecoder();
        byte[] baseRgb = BuildEri(1, -1, KindRgb, 24, [10, 20, 30, 255]);
        byte[] grayWithRef = BuildEri(1, -1, KindGray, 8, [5, 5, 5, 255], DescRef("base.eri"));
        byte[] indexedWithRef = BuildEri(1, -1, KindIndexed, 8, [1, 0, 0, 255], DescRef("base.eri"),
            palette: [0, 0, 0, 0, 3, 2, 1, 255]);
        byte[] rgbToGray = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255], DescRef("gray.eri"));
        byte[] grayBase = BuildEri(1, -1, KindGray, 8, [10, 10, 10, 255]);

        var resolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["base.eri"] = baseRgb,
            ["gray.eri"] = grayBase
        });
        var ctx = Default.WithCompanionResolver(resolver);

        using var s1 = new TrackingBinarySource(grayWithRef);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await decoder.DecodeAsync("g.eri", s1, ctx)).Error!.Code);

        using var s2 = new TrackingBinarySource(indexedWithRef);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await decoder.DecodeAsync("i.eri", s2, ctx)).Error!.Code);

        using var s3 = new TrackingBinarySource(rgbToGray);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await decoder.DecodeAsync("d.eri", s3, ctx)).Error!.Code);
        Assert.Equal(1, resolver.OpenedSources.Single().Source.DisposeCount);
    }

    [Fact]
    public async Task SupportsUtf16Utf8BomSjisAndIgnoresCommentMentions()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sjis = Encoding.GetEncoding(932);
        byte[] baseFile = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255]);
        byte[] expected = [11, 22, 33, 255];

        var cases = new (string Path, byte[] Descript)[]
        {
            ("utf16.eri", DescRef("base.eri", "\r\n", utf16: true, trailingNull: true)),
            ("utf8bom.eri", DescRef("base.eri", "\n", utf8Bom: true)),
            ("cr.eri", DescRef("./sub\\base.eri", "\r")),
            ("sjis.eri", sjis.GetBytes("#reference-file\r\n差分\\基礎.eri\r\n")),
            ("tags.eri", Encoding.UTF8.GetBytes("#comment\n##reference-file\nignored.eri\n# reference-file \nbase.eri\n#resolution\n800 600\n"))
        };

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["base.eri"] = baseFile,
            ["sub/base.eri"] = baseFile,
            ["差分/基礎.eri"] = baseFile
        };
        var resolver = new TrackingCompanionResolver(files);
        var ctx = Default.WithCompanionResolver(resolver);
        var decoder = new EntisEriImageDecoder();

        foreach (var (path, descript) in cases)
        {
            using var s = new MemoryBinarySource(BuildEri(1, -1, KindRgb, 24, [10, 20, 30, 255], descript));
            using var set = (await decoder.DecodeAsync(path, s, ctx)).Value;
            Assert.Equal(expected, Assert.Single(set.Images).Pixels);
        }

        // Plain comment mentioning #reference-file and escaped empty tag are treated as standalone.
        byte[] commentOnly = BuildEri(1, -1, KindRgb, 24, [10, 20, 30, 255],
            Encoding.UTF8.GetBytes("note: #reference-file\r\nbase.eri"));
        byte[] emptyRef = BuildEri(1, -1, KindRgb, 24, [10, 20, 30, 255],
            Encoding.UTF8.GetBytes("#reference-file\r\n\r\n#comment\r\nhi"));
        foreach (byte[] standalone in new[] { commentOnly, emptyRef })
        {
            using var s = new MemoryBinarySource(standalone);
            using var set = (await decoder.DecodeAsync("solo.eri", s, Default)).Value;
            Assert.Equal(new byte[] { 10, 20, 30, 255 }, Assert.Single(set.Images).Pixels);
        }
    }

    [Fact]
    public async Task RejectsDuplicateReferenceTagDuplicateDescriptAndBadUtf16()
    {
        var decoder = new EntisEriImageDecoder();
        byte[] dupTag = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255],
            Encoding.UTF8.GetBytes("#reference-file\na.eri\n#reference-file\nb.eri\n"));
        byte[] dupSection = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255],
            Encoding.UTF8.GetBytes("first"), extraDescript: true);
        byte[] oddUtf16 = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255], [0xFF, 0xFE, (byte)'#']);

        foreach (byte[] file in new[] { dupTag, dupSection, oddUtf16 })
        {
            using var s = new MemoryBinarySource(file);
            Assert.Equal(DiagnosticCode.MalformedData, (await decoder.DecodeAsync("bad.eri", s, Default)).Error!.Code);
        }
    }

    [Fact]
    public async Task ResolvesNestedRelativeChainAndAllowsSameBasenameInSubdirectory()
    {
        byte[] rootFile = BuildEri(1, -1, KindRgba, 32, [1, 2, 3, 4], DescRef("sub/a.eri"));
        byte[] midFile = BuildEri(1, -1, KindRgba, 32, [10, 20, 30, 40], DescRef("base.eri"));
        byte[] baseFile = BuildEri(1, -1, KindRgba, 32, [100, 110, 120, 130]);

        var resolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["sub/a.eri"] = midFile,
            ["sub/base.eri"] = baseFile
        });
        using var root = new TrackingBinarySource(rootFile);
        using var set = (await new EntisEriImageDecoder().DecodeAsync(
            "ev/a.eri", root, Default.WithCompanionResolver(resolver))).Value;

        Assert.Equal(new byte[] { 111, 132, 153, 174 }, Assert.Single(set.Images).Pixels);
        Assert.Equal(new[] { "sub/a.eri", "sub/base.eri" }, resolver.RequestedPaths);
        Assert.Equal("2", set.Metadata["eri.referenceCount"]);
        Assert.All(resolver.OpenedSources, entry => Assert.Equal(1, entry.Source.DisposeCount));
    }

    [Theory]
    [InlineData("../escape.eri")]
    [InlineData("sub/../base.eri")]
    [InlineData("/abs.eri")]
    [InlineData(@"\abs.eri")]
    [InlineData(@"C:\a.eri")]
    [InlineData(@"\\server\share\a.eri")]
    [InlineData("CON.eri")]
    [InlineData("bad./a.eri")]
    [InlineData("bad.eri.")]
    [InlineData("a:stream")]
    [InlineData("a\0b.eri")]
    [InlineData("a.eri\nb.eri")]
    public async Task RejectsUnsafeReferencePathsWithoutCallingResolver(string unsafePath)
    {
        var resolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>());
        byte[] file = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255], DescRef(unsafePath));
        using var s = new MemoryBinarySource(file);

        var res = await new EntisEriImageDecoder().DecodeAsync(
            "delta.eri", s, Default.WithCompanionResolver(resolver));

        Assert.Equal(DiagnosticCode.PathValidationFailed, res.Error!.Code);
        Assert.Empty(resolver.RequestedPaths);
    }

    [Fact]
    public async Task DetectsDirectAndIndirectCyclesAndDisposesOpenedSources()
    {
        var decoder = new EntisEriImageDecoder();
        byte[] selfRef = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255], DescRef("./SELF.ERI"));
        byte[] a = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255], DescRef("sub/b.eri"));
        byte[] b = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255], DescRef("b.eri"));

        var selfResolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>());
        using (var s = new TrackingBinarySource(selfRef))
        {
            Assert.Equal(DiagnosticCode.MalformedData,
                (await decoder.DecodeAsync("self.eri", s, Default.WithCompanionResolver(selfResolver))).Error!.Code);
            Assert.Empty(selfResolver.RequestedPaths);
        }

        var cycleResolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["sub/b.eri"] = b
        });
        using (var s = new TrackingBinarySource(a))
        {
            Assert.Equal(DiagnosticCode.MalformedData,
                (await decoder.DecodeAsync("a.eri", s, Default.WithCompanionResolver(cycleResolver))).Error!.Code);
            Assert.Equal(0, s.DisposeCount);
            Assert.Equal(1, cycleResolver.OpenedSources.Single().Source.DisposeCount);
        }
    }

    [Fact]
    public async Task EnforcesNestingDepthAndMissingOrInvalidCompanions()
    {
        var decoder = new EntisEriImageDecoder();
        byte[] r0 = BuildEri(1, -1, KindRgb, 24, [1, 1, 1, 255], DescRef("r1.eri"));
        byte[] r1 = BuildEri(1, -1, KindRgb, 24, [2, 2, 2, 255], DescRef("r2.eri"));
        byte[] r2 = BuildEri(1, -1, KindRgb, 24, [4, 4, 4, 255], DescRef("r3.eri"));
        byte[] r3 = BuildEri(1, -1, KindRgb, 24, [8, 8, 8, 255]);
        byte[] r2Leaf = BuildEri(1, -1, KindRgb, 24, [4, 4, 4, 255]);

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["r1.eri"] = r1,
            ["r2.eri"] = r2,
            ["r3.eri"] = r3
        };
        var resolver = new TrackingCompanionResolver(files);

        using (var s = new TrackingBinarySource(r0))
        {
            var depthZero = new OperationContext { CompanionResolver = resolver, Limits = new() { MaxNestingDepth = 0 } };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("r0.eri", s, depthZero)).Error!.Code);

            var depthTwo = new OperationContext { CompanionResolver = resolver, Limits = new() { MaxNestingDepth = 2 } };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("r0.eri", s, depthTwo)).Error!.Code);
            Assert.All(resolver.OpenedSources, entry => Assert.Equal(1, entry.Source.DisposeCount));

            files["r2.eri"] = r2Leaf;
            using var set = (await decoder.DecodeAsync("r0.eri", s, depthTwo)).Value;
            Assert.Equal(new byte[] { 7, 7, 7, 255 }, Assert.Single(set.Images).Pixels);
            Assert.Equal(0, s.DisposeCount);

            // Missing CompanionResolver.
            Assert.Equal(DiagnosticCode.MissingCompanion, (await decoder.DecodeAsync("r0.eri", s, Default)).Error!.Code);
        }

        // Invalid companion header and dimension mismatch and lossy reference transform.
        byte[] wrongSize = BuildEri(2, -1, KindRgb, 24, [1, 1, 1, 255, 2, 2, 2, 255]);
        byte[] lossyBase = BuildEri(1, -1, KindRgb, 24, [1, 1, 1, 255], transform: 0x03020001);
        var badResolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["bad.eri"] = "not an eri"u8.ToArray(),
            ["size.eri"] = wrongSize,
            ["lossy.eri"] = lossyBase
        });
        var badCtx = Default.WithCompanionResolver(badResolver);

        foreach (var (refName, expectedCode) in new[]
                 {
                     ("missing.eri", DiagnosticCode.MissingCompanion),
                     ("bad.eri", DiagnosticCode.MalformedData),
                     ("size.eri", DiagnosticCode.MalformedData),
                     ("lossy.eri", DiagnosticCode.UnsupportedVariant)
                 })
        {
            using var s = new MemoryBinarySource(BuildEri(1, -1, KindRgb, 24, [1, 1, 1, 255], DescRef(refName)));
            Assert.Equal(expectedCode, (await decoder.DecodeAsync("d.eri", s, badCtx)).Error!.Code);
        }
        Assert.All(badResolver.OpenedSources, entry => Assert.Equal(1, entry.Source.DisposeCount));
    }

    [Fact]
    public async Task EnforcesCumulativeBudgetsAcrossReferenceChain()
    {
        var decoder = new EntisEriImageDecoder();
        byte[] a = BuildEri(2, -2, KindRgb, 24, new byte[16], DescRef("b.eri"));
        byte[] b = BuildEri(2, -2, KindRgb, 24, new byte[16]);
        var resolver = new TrackingCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["b.eri"] = b
        });

        using var s = new TrackingBinarySource(a);

        // Two 2x2 RGBA outputs require 32 bytes cumulatively.
        var okDecoded = new OperationContext { CompanionResolver = resolver, Limits = new() { MaxDecodedImageBytes = 32 } };
        using (var set = (await decoder.DecodeAsync("a.eri", s, okDecoded)).Value)
            Assert.Equal(16, Assert.Single(set.Images).Pixels.Length);

        var lowDecoded = new OperationContext { CompanionResolver = resolver, Limits = new() { MaxDecodedImageBytes = 31 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.eri", s, lowDecoded)).Error!.Code);

        // Cumulative metadata bytes (Header  size for a + b).
        long headerA = BitConverter.ToInt64(a, 72);
        var lowMeta = new OperationContext { CompanionResolver = resolver, Limits = new() { MaxMetadataBytes = headerA } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.eri", s, lowMeta)).Error!.Code);

        // Cumulative memory cache bytes (frame.Length + scratch for a + b).
        // For a 2x2 degree=1 RGB frame, scratch = 4*3 + 2*2*3 = 24 bytes.
        long frameA = BitConverter.ToInt64(a, a.AsSpan().IndexOf("ImageFrm"u8) + 8);
        var lowMem = new OperationContext { CompanionResolver = resolver, Limits = new() { MaxMemoryCacheBytes = frameA + 24 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.eri", s, lowMem)).Error!.Code);

        // Cumulative section count.
        var lowSections = new OperationContext { CompanionResolver = resolver, Limits = new() { MaxEntryCount = 8 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.eri", s, lowSections)).Error!.Code);

        Assert.Equal(0, s.DisposeCount);
        Assert.All(resolver.OpenedSources, entry => Assert.Equal(1, entry.Source.DisposeCount));
    }

    [Fact]
    public async Task CancelsAndDisposesAlreadyOpenedCompanions()
    {
        var decoder = new EntisEriImageDecoder();
        byte[] a = BuildEri(1, -1, KindRgb, 24, [1, 2, 3, 255], DescRef("b.eri"));
        byte[] b = BuildEri(1, -1, KindRgb, 24, [4, 5, 6, 255], DescRef("c.eri"));
        byte[] c = BuildEri(1, -1, KindRgb, 24, [7, 8, 9, 255]);

        // Pre-cancelled token never calls resolver.
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            var resolver = new TrackingCompanionResolver(new Dictionary<string, byte[]> { ["b.eri"] = b });
            using var root = new TrackingBinarySource(a);
            var ctx = new OperationContext { CompanionResolver = resolver, CancellationToken = preCancelled.Token };
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await decoder.DecodeAsync("a.eri", root, ctx));
            Assert.Empty(resolver.RequestedPaths);
            Assert.Equal(0, root.DisposeCount);
        }

        // Cancelled while resolving second reference disposes first companion source.
        using (var cts = new CancellationTokenSource())
        {
            var resolver = new TrackingCompanionResolver(
                new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { ["b.eri"] = b, ["c.eri"] = c },
                cancelOnPath: cts,
                cancelTrigger: "c.eri");
            using var root = new TrackingBinarySource(a);
            var ctx = new OperationContext { CompanionResolver = resolver, CancellationToken = cts.Token };
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await decoder.DecodeAsync("a.eri", root, ctx));
            Assert.Equal(0, root.DisposeCount);
            Assert.All(resolver.OpenedSources, entry => Assert.Equal(1, entry.Source.DisposeCount));
        }
    }

    [Fact]
    public async Task ResolvesViaHostCompanionResolverInNestedDirectory()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "galforge-eri-ref-" + Guid.NewGuid().ToString("N"));
        try
        {
            string subDir = Path.Combine(tempRoot, "ev", "sub");
            Directory.CreateDirectory(subDir);
            byte[] baseFile = BuildEri(1, -1, KindRgb, 24, [20, 30, 40, 255]);
            byte[] deltaFile = BuildEri(1, -1, KindRgb, 24, [5, 6, 7, 255], DescRef("sub/base.eri"));
            await File.WriteAllBytesAsync(Path.Combine(subDir, "base.eri"), baseFile);
            await File.WriteAllBytesAsync(Path.Combine(tempRoot, "ev", "delta.eri"), deltaFile);

            var ctx = Default.WithCompanionResolver(new HostCompanionResolver(tempRoot, "ev"));
            using var root = new MemoryBinarySource(deltaFile);
            using var set = (await new EntisEriImageDecoder().DecodeAsync("ev/delta.eri", root, ctx)).Value;
            Assert.Equal(new byte[] { 25, 36, 47, 255 }, Assert.Single(set.Images).Pixels);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
