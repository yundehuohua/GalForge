using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using GalForge.Studio;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace GalForge.Integration.Tests;

public sealed class EndToEndPipelineTests
{
    [Fact]
    public async Task UnsupportedSignaturesAreNotReportedAsExtractable()
    {
        var dir = Directory.CreateTempSubdirectory("galforge-identify-");
        try
        {
            var detector = new EngineDetector(new FormatRegistry());
            var ctx = OperationContext.Default;
            string dummy = Path.Combine(dir.FullName, "dummy.bin");
            File.WriteAllBytes(dummy, [1]);
            Assert.Empty((await detector.InspectDirectoryAsync(dir.FullName, ctx)).Value.DetectedEngines);
            File.WriteAllBytes(Path.Combine(dir.FullName, "image.rct"),
                [0x98, 0x5a, 0x92, 0x9a, .. "TS00"u8, .. new byte[12]]);
            var report = (await detector.InspectDirectoryAsync(dir.FullName, ctx)).Value;
            Assert.Single(report.DetectedEngines);
            Assert.All(report.DetectedEngines, e => Assert.Equal(EngineSupportStatus.UnsupportedVariant, e.Status));
        }
        finally { dir.Delete(true); }
    }

    private static readonly byte[] Tlg5Body2x1 =
    [
        .. "TLG5.0\0raw\x1a"u8, 4,
        2, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 29, 0, 0, 0,
        1, 2, 0, 0, 0, 10, 1, 0, 3, 0, 0, 0, 0, 20, 2, 1,
        2, 0, 0, 0, 30, 3, 1, 2, 0, 0, 0, 128, 255
    ];

    private static readonly byte[] Tlg6Face1x1 =
    [
        .. "TLG6.0\0raw\x1a"u8, 3, 0, 0, 0,
        1, 0, 0, 0, 1, 0, 0, 0, 4, 0, 0, 0,
        2, 0, 0, 0, 0, 0, 4, 0, 0, 0, 11,
        2, 0, 0, 0, 2, 3, 0, 0, 0, 7
    ];

    [Fact]
    public async Task SyntheticXp3WithTlgAndMetadataFlowsToPngAndPsd()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            byte[] sinfo = Encoding.UTF8.GetBytes("body.tlg\t0\t0\t2\t1\nface.tlg\t1\t0\t1\t1");
            byte[] xp3 = BuildXp3(
            [
                ("body.tlg", Tlg5Body2x1),
                ("face.tlg", Tlg6Face1x1),
                ("hero.sinfo", sinfo)
            ]);
            string xp3Path = Path.Combine(tempDir, "data.xp3");
            await File.WriteAllBytesAsync(xp3Path, xp3);

            using var sp = GalForgeServices.BuildServiceProvider();
            var detector = sp.GetRequiredService<EngineDetector>();
            var registry = sp.GetRequiredService<FormatRegistry>();
            var compositor = sp.GetRequiredService<ISpriteCompositor>();

            var reportRes = await detector.InspectDirectoryAsync(tempDir, OperationContext.Default);
            Assert.True(reportRes.IsSuccess, reportRes.Error?.Message);
            Assert.Contains(reportRes.Value.DetectedEngines, e => e.FormatId == "archive.xp3" && e.Status == EngineSupportStatus.Supported);

            await using var vfs = (await VirtualFileSystem.OpenPathAsync(xp3Path, registry, OperationContext.Default)).Value;
            var childrenRes = await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default);
            Assert.True(childrenRes.IsSuccess, childrenRes.Error?.Message);
            Assert.Equal(3, childrenRes.Value.Count);

            var metaNode = Assert.Single(childrenRes.Value, n => n.Name == "hero.sinfo");
            var metaSrcRes = await vfs.OpenSourceAsync(metaNode.Id, OperationContext.Default);
            Assert.True(metaSrcRes.IsSuccess, metaSrcRes.Error?.Message);
            await using var metaSrc = metaSrcRes.Value;

            var metaMatch = registry.MatchSpriteMetadata(metaNode.Name, metaSrc, ResourceLimits.Default);
            Assert.NotNull(metaMatch);
            var compsRes = await metaMatch!.Value.Reader.ReadAsync(metaNode.Name, metaSrc, OperationContext.Default);
            Assert.True(compsRes.IsSuccess, compsRes.Error?.Message);
            var comp = Assert.Single(compsRes.Value);
            Assert.Equal((2, 1), (comp.CanvasWidth, comp.CanvasHeight));

            var companion = vfs.CreateCompanionResolver(metaNode.Id);
            var resolved = new List<(SpriteLayerDefinition Layer, DecodedImage Image)>();
            try
            {
                async ValueTask<Result<DecodedImage>> ResolveAsync(SpriteLayerDefinition layer, CancellationToken ct)
                {
                    var open = await companion.TryOpenCompanionAsync(layer.SourceRef, new OperationContext { CancellationToken = ct });
                    if (!open.IsSuccess) return open.MapFailure<DecodedImage>();
                    await using var src = open.Value;
                    var decMatch = registry.MatchImage(layer.SourceRef, src, ResourceLimits.Default);
                    if (decMatch is null) return Result<DecodedImage>.Fail(DiagnosticCode.UnsupportedFormat, layer.SourceRef);
                    var dec = await decMatch.Value.Decoder.DecodeAsync(layer.SourceRef, src, new OperationContext { CancellationToken = ct });
                    if (!dec.IsSuccess) return dec.MapFailure<DecodedImage>();
                    using var set = dec.Value;
                    var img = set.Images[0];
                    return Result<DecodedImage>.Ok(new DecodedImage(img.Width, img.Height, img.Pixels.ToArray(), img.Stride)
                    {
                        OffsetX = img.OffsetX,
                        OffsetY = img.OffsetY,
                        Name = layer.DisplayName
                    });
                }

                var mergedRes = await compositor.RenderAsync(comp, ResolveAsync);
                Assert.True(mergedRes.IsSuccess, mergedRes.Error?.Message);
                using var merged = mergedRes.Value;
                Assert.Equal((2, 1), (merged.Width, merged.Height));
                // Pixel (0,0) from TLG5 body; pixel (1,0) overwritten by opaque TLG6 face.
                Assert.Equal([50, 20, 30, 128, 255, 0, 1, 255], merged.Pixels);

                var pngRes = compositor.EncodePng(merged);
                Assert.True(pngRes.IsSuccess, pngRes.Error?.Message);
                Assert.Equal([0x89, 0x50, 0x4E, 0x47], pngRes.Value[..4]);

                foreach (var layer in comp.Layers)
                {
                    var lr = await ResolveAsync(layer, CancellationToken.None);
                    Assert.True(lr.IsSuccess, lr.Error?.Message);
                    resolved.Add((layer, lr.Value));
                }

                var psdRes = PsdWriter.WritePsd(comp, resolved, merged, usePackBitsRle: true);
                Assert.True(psdRes.IsSuccess, psdRes.Error?.Message);
                Assert.Equal("8BPS"u8.ToArray(), psdRes.Value[..4]);
                Assert.Equal(1, (psdRes.Value[4] << 8) | psdRes.Value[5]);
            }
            finally
            {
                foreach (var (_, img) in resolved) img.Dispose();
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CliExtractSkipsNestedDestinationAndRequiresExplicitOverwrite()
    {
        var root = Directory.CreateTempSubdirectory("galforge-cli-overwrite-");
        try
        {
            string cli = Path.Combine(AppContext.BaseDirectory, "galforge.dll");
            string output = root.CreateSubdirectory("export").FullName;
            string existing = Path.Combine(output, "notes.txt");
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "notes.txt"), "new");
            await File.WriteAllTextAsync(existing, "keep");

            var first = await RunCliAsync(cli, "extract", root.FullName, "-o", output, "--json");
            Assert.Equal(1, first.ExitCode);
            Assert.Equal("keep", await File.ReadAllTextAsync(existing));
            Assert.False(Directory.Exists(Path.Combine(output, "export")));

            var retry = await RunCliAsync(cli, "extract", root.FullName, "-o", output, "--overwrite");
            Assert.True(retry.ExitCode == 0, retry.StdErr + retry.StdOut);
            Assert.Equal("new", await File.ReadAllTextAsync(existing));
            Assert.False(Directory.Exists(Path.Combine(output, "export")));
            var same = await RunCliAsync(cli, "extract", root.FullName, "-o", root.FullName, "--overwrite");
            Assert.Equal(2, same.ExitCode);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task CliSingleAtlasListsAndExportsRegions()
    {
        var dir = Directory.CreateTempSubdirectory("galforge-atlas-");
        try
        {
            string cli = Path.Combine(AppContext.BaseDirectory, "galforge.dll");
            string atlas = Path.Combine(dir.FullName, "poses.atlas.txt");
            string output = Path.Combine(dir.FullName, "out");
            await File.WriteAllBytesAsync(Path.Combine(dir.FullName, "page.png"), MakeSolidPng(4, 2, 21, 99, 8, 255));
            await File.WriteAllTextAsync(atlas, "page.png\nsize: 4,2\na\nbounds: 0,0,2,2\nb\nbounds: 2,0,2,1\n", Encoding.UTF8);
            var (code, text, error) = await RunCliAsync(cli, "list", atlas, "--json");
            Assert.True(code == 0, error);
            Assert.Contains("poses.atlas.txt", text);
            var (rc, summary, err) = await RunCliAsync(cli, "extract", atlas, "--output", output, "--decode-images", "--json");
            Assert.True(rc == 0, err + summary);
            var files = Directory.GetFiles(output, "*.png").Order().ToArray();
            Assert.Equal(2, files.Length);
            using var second = SKBitmap.Decode(files[1]);
            Assert.Equal((2, 1), (second.Width, second.Height));
            Assert.Equal(new SKColor(21, 99, 8), second.GetPixel(0, 0));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task CliEndToEndCommandsSucceed()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-cli-{Guid.NewGuid():N}");
        string gameDir = Path.Combine(tempDir, "game");
        string extractDir = Path.Combine(tempDir, "extracted");
        string spriteDir = Path.Combine(tempDir, "sprites");
        string batchDir = Path.Combine(tempDir, "batch");
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(spriteDir);

        try
        {
            string xp3Path = Path.Combine(gameDir, "data.xp3");
            await File.WriteAllBytesAsync(xp3Path, BuildXp3([("body.tlg", Tlg5Body2x1), ("face.tlg", Tlg6Face1x1)]));

            // Loose same-canvas PNGs for smart grouping + PNG/PSD/batch compose.
            await File.WriteAllBytesAsync(Path.Combine(spriteDir, "ch01_body_01.png"), MakeSolidPng(4, 4, 20, 40, 200, 255));
            await File.WriteAllBytesAsync(Path.Combine(spriteDir, "ch01_face_smile.png"), MakeSolidPng(4, 4, 250, 220, 10, 128));
            await File.WriteAllBytesAsync(Path.Combine(spriteDir, "ch01_face_sad.png"), MakeSolidPng(4, 4, 80, 120, 255, 128));

            string cliDll = Path.Combine(Path.GetDirectoryName(typeof(EndToEndPipelineTests).Assembly.Location)!, "galforge.dll");
            Assert.True(File.Exists(cliDll), $"CLI binary not found: {cliDll}");

            var (rcSchemes, outSchemes, errSchemes) = await RunCliAsync(cliDll, "schemes", "--json");
            Assert.True(rcSchemes == 0, errSchemes);
            using (var doc = JsonDocument.Parse(outSchemes))
                Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());

            var (rcDetect, outDetect, errDetect) = await RunCliAsync(cliDll, "detect", gameDir, "--json");
            Assert.True(rcDetect == 0, errDetect);
            Assert.Contains("archive.xp3", outDetect);

            var (rcList, outList, errList) = await RunCliAsync(cliDll, "list", xp3Path, "--json");
            Assert.True(rcList == 0, errList);
            Assert.Contains("body.tlg", outList);
            Assert.Contains("face.tlg", outList);

            var (rcExtract, _, errExtract) = await RunCliAsync(cliDll, "extract", xp3Path, "--output", extractDir, "--decode-images", "--json");
            Assert.True(rcExtract == 0, errExtract);
            string bodyPng = Path.Combine(extractDir, "body.png");
            string facePng = Path.Combine(extractDir, "face.png");
            Assert.True(File.Exists(bodyPng));
            Assert.True(File.Exists(facePng));
            Assert.Equal([0x89, 0x50, 0x4E, 0x47], (await File.ReadAllBytesAsync(bodyPng))[..4]);

            string outPng = Path.Combine(tempDir, "composed.png");
            var (rcPng, _, errPng) = await RunCliAsync(cliDll, "compose", spriteDir, "--output", outPng, "--json");
            Assert.True(rcPng == 0, errPng);
            Assert.True(File.Exists(outPng));

            string outPsd = Path.Combine(tempDir, "composed.psd");
            var (rcPsd, _, errPsd) = await RunCliAsync(cliDll, "compose", spriteDir, "--output", outPsd, "--format", "psd", "--rle", "--json");
            Assert.True(rcPsd == 0, errPsd);
            byte[] psdBytes = await File.ReadAllBytesAsync(outPsd);
            Assert.Equal("8BPS"u8.ToArray(), psdBytes[..4]);

            var (rcBatch, outBatch, errBatch) = await RunCliAsync(cliDll, "compose", spriteDir, "--output", batchDir, "--batch", "--json");
            Assert.True(rcBatch == 0, $"{errBatch}\n{outBatch}");
            Assert.True(Directory.GetFiles(batchDir, "*.png").Length >= 2);

            // Regression: host directory traversal deeper than 2 levels must succeed without truncation.
            string deepDir = Path.Combine(gameDir, "a", "b", "c");
            Directory.CreateDirectory(deepDir);
            await File.WriteAllBytesAsync(Path.Combine(deepDir, "deep.txt"), "hello"u8.ToArray());
            string deepOut = Path.Combine(tempDir, "deep_out");
            var (rcDeep, _, errDeep) = await RunCliAsync(cliDll, "extract", gameDir, "--output", deepOut, "--json");
            Assert.True(rcDeep == 0, errDeep);
            Assert.True(File.Exists(Path.Combine(deepOut, "a", "b", "c", "deep.txt")));

            // Regression: corrupt nested archive inside game folder must yield non-zero exit code.
            await File.WriteAllBytesAsync(Path.Combine(gameDir, "bad.rpa"), "RPA-3.0 zzzzzzzz badkey00\n012345"u8.ToArray());
            var (rcBad, outBad, _) = await RunCliAsync(cliDll, "extract", gameDir, "--output", Path.Combine(tempDir, "bad_out"), "--json");
            Assert.NotEqual(0, rcBad);
            Assert.Contains("MalformedData", outBad, StringComparison.OrdinalIgnoreCase);

            // Regression: CLI compose rejects traversal SourceRef in project JSON.
            string badProj = Path.Combine(tempDir, "bad.galproj.json");
            await File.WriteAllTextAsync(badProj, """{"schemaVersion":1,"id":"p","name":"p","canvasWidth":4,"canvasHeight":4,"groups":[],"layers":[{"layerId":"l1","displayName":"l1","sourceRef":"../escape.png"}]}""");
            var (rcTrav, outTrav, _) = await RunCliAsync(cliDll, "compose", badProj, "--output", Path.Combine(tempDir, "trav.png"), "--json");
            Assert.NotEqual(0, rcTrav);
            Assert.Contains("pathValidationFailed", outTrav, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(string cliDll, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)!;
        string stdout = await proc.StandardOutput.ReadToEndAsync();
        string stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, stdout, stderr);
    }

    private static byte[] MakeSolidPng(int w, int h, byte r, byte g, byte b, byte a)
    {
        using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var col = new SKColor(r, g, b, a);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                bmp.SetPixel(x, y, col);
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] BuildXp3(IReadOnlyList<(string Name, byte[] Data)> entries)
    {
        static byte[] I(int n) => BitConverter.GetBytes(n);
        static byte[] L(long n) => BitConverter.GetBytes(n);
        static byte[] Chunk(string tag, byte[] data) => [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];

        byte[] header = [88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1];
        long dataPos = header.Length + 8;
        using var body = new MemoryStream();
        using var index = new MemoryStream();

        foreach (var (name, data) in entries)
        {
            long offset = dataPos + body.Position;
            body.Write(data);

            byte[] nameBytes = Encoding.Unicode.GetBytes(name);
            byte[] info = [.. I(0), .. L(data.Length), .. L(data.Length), .. BitConverter.GetBytes((ushort)name.Length), .. nameBytes];
            byte[] segm = [.. I(0), .. L(offset), .. L(data.Length), .. L(data.Length)];
            byte[] fileChunk = Chunk("File", [.. Chunk("info", info), .. Chunk("segm", segm)]);
            index.Write(fileChunk);
        }

        byte[] indexBytes = index.ToArray();
        long indexOffset = dataPos + body.Position;
        using var full = new MemoryStream();
        full.Write(header);
        full.Write(L(indexOffset));
        full.Write(body.ToArray());
        full.WriteByte(0); // uncompressed index
        full.Write(L(indexBytes.Length));
        full.Write(indexBytes);
        return full.ToArray();
    }
}
