using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GalForge.Application;
using GalForge.Cli;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.Integration.Tests;

/// <summary>
/// Runs the real compiled GalForge CLI as a child process in isolated temp directories for
/// script encoding, extraction, image conversion, and argument validation, and invokes
/// <see cref="SchemePackCommand.RunStandalone"/> directly against an isolated temp packs
/// directory for pack lifecycle tests so the real user profile is never touched.
/// </summary>
public sealed class CliEndToEndWorkflowTests
{
    private const string PackId = "e2e-sample-pack";

    // Minimal valid 1x1 semi-transparent red RGBA PNG, generated inline (no external sample files).
    // The alpha < 255 keeps the TLG encoder on its 4-channel path.
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP4z8DQAAAEgQGA8wvcoAAAAABJRU5ErkJggg==");

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    [Fact]
    public async Task EscudeMessageEncodeAndExtractRoundTrip()
    {
        using var ws = new TempWorkspace();
        // Plain Japanese / ASCII rows only: no backslash escapes and no characters outside the
        // default Shift-JIS encoding, so the round trip is unambiguous regardless of future
        // escaping changes. (Chinese text needs an explicit --encoding gbk / utf-8.)
        string scriptText = "0000\tこんにちは\n0001\tさようなら\n0002\tHello ASCII\n";
        string inputPath = ws.WriteFile("mess.txt", scriptText);
        string outputPath = Path.Combine(ws.Root, "mess.001");

        var encoded = await ws.RunCliAsync("encode-script", inputPath, outputPath,
            "--format", "text.escude.mess", "--json");
        Assert.Equal(0, encoded.ExitCode);
        using (var doc = JsonDocument.Parse(encoded.StdOut))
        {
            var root = doc.RootElement;
            Assert.Equal("text.escude.mess", root.GetProperty("formatId").GetString());
            Assert.Equal(3, root.GetProperty("entryCount").GetInt32());
            Assert.True(root.GetProperty("outputBytes").GetInt64() > 0);
        }
        byte[] bytes = await File.ReadAllBytesAsync(outputPath);
        Assert.True(bytes.AsSpan(0, 8).SequenceEqual("@mess:__"u8), "Missing Escu:de message header.");
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8)));

        // The real CLI must recognize the encoded file through the VFS ...
        var listed = await ws.RunCliAsync("list", outputPath, "--json");
        Assert.Equal(0, listed.ExitCode);
        using (var doc = JsonDocument.Parse(listed.StdOut))
        {
            Assert.Contains(doc.RootElement.EnumerateArray(),
                node => node.GetProperty("name").GetString() == "mess.001");
        }

        // ... and decode it back to readable text with --decode-scripts.
        string extractDir = Path.Combine(ws.Root, "extracted");
        var extracted = await ws.RunCliAsync("extract", outputPath, "--output", extractDir,
            "--decode-scripts", "--json");
        Assert.Equal(0, extracted.ExitCode);
        using (var doc = JsonDocument.Parse(extracted.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("succeeded").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("failed").GetInt32());
        }
        // Extraction appends the target extension to the original file name (mess.001 -> mess.001.txt).
        string decodedPath = Path.Combine(extractDir, "mess.001.txt");
        Assert.True(File.Exists(decodedPath), $"Decoded script not found: {decodedPath}");
        string decoded = await File.ReadAllTextAsync(decodedPath);
        Assert.Contains("0000\tこんにちは", decoded, StringComparison.Ordinal);
        Assert.Contains("0001\tさようなら", decoded, StringComparison.Ordinal);
        Assert.Contains("0002\tHello ASCII", decoded, StringComparison.Ordinal);

        // Direct decoder round trip against the exact encoded bytes as an extra guard.
        GalForgeServices.EnsureCodePagesRegistered();
        var registry = new FormatRegistry();
        GalForge.Engines.Classic.ClassicEngineRegistration.Register(
            _ => { }, _ => { }, _ => { }, _ => { }, t => registry.AddTextDecoder(t));
        using var source = new FileBinarySource(outputPath);
        var match = registry.MatchText("mess.001", source, ResourceLimits.Default);
        Assert.NotNull(match);
        var result = await match.Value.Decoder.DecodeAsync("mess.001", source, new OperationContext());
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("text.escude", result.Value.FormatId);
        Assert.Contains("0000\tこんにちは", result.Value.Text, StringComparison.Ordinal);
        Assert.Contains("0001\tさようなら", result.Value.Text, StringComparison.Ordinal);
        Assert.Contains("0002\tHello ASCII", result.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CatSceneStandaloneEncodeProducesValidContainerAndRoundTrips()
    {
        using var ws = new TempWorkspace();
        // UTF-8 keeps the mixed Japanese name / Chinese dialogue deterministic on decode.
        string scriptText = "0000\tCMD\tload_base\n0001\tNAME\t太郎\n0002\tTEXT\t你好，世界\n";
        string inputPath = ws.WriteFile("scene.txt", scriptText);
        string outputPath = Path.Combine(ws.Root, "scene.cst");

        var encoded = await ws.RunCliAsync("encode-script", inputPath, outputPath,
            "--format", "text.catsystem2.cst", "--encoding", "utf-8", "--compress", "--json");
        Assert.Equal(0, encoded.ExitCode);
        using (var doc = JsonDocument.Parse(encoded.StdOut))
        {
            Assert.Equal("text.catsystem2.cst", doc.RootElement.GetProperty("formatId").GetString());
            Assert.Equal(3, doc.RootElement.GetProperty("entryCount").GetInt32());
        }

        byte[] bytes = await File.ReadAllBytesAsync(outputPath);
        Assert.True(bytes.AsSpan(0, 8).SequenceEqual("CatScene"u8), "Missing CatScene container header.");
        int compressed = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
        int decompressed = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
        Assert.Equal(bytes.Length - 16, compressed);
        Assert.True(decompressed >= 16);
        Assert.Equal(0x78, bytes[16]); // RFC 1950 zlib framing (CMF).

        // Round-trip decode of the standalone container through the registered text decoder.
        GalForgeServices.EnsureCodePagesRegistered();
        var registry = new FormatRegistry();
        GalForge.Engines.Classic.ClassicEngineRegistration.Register(
            _ => { }, _ => { }, _ => { }, _ => { }, t => registry.AddTextDecoder(t));
        using var source = new FileBinarySource(outputPath);
        var match = registry.MatchText("scene.cst", source, ResourceLimits.Default);
        Assert.NotNull(match);
        Assert.Equal("text.catsystem2.cst", match.Value.Probe.FormatId);
        var result = await match.Value.Decoder.DecodeAsync("scene.cst", source, new OperationContext());
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Contains("0000\tCMD\tload_base", result.Value.Text, StringComparison.Ordinal);
        Assert.Contains("0001\tNAME\t太郎", result.Value.Text, StringComparison.Ordinal);
        Assert.Contains("0002\tTEXT\t你好，世界", result.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConvertImagePngToTlgRoundTripsThroughRealCli()
    {
        using var ws = new TempWorkspace();
        string inputPath = Path.Combine(ws.Root, "pixel.png");
        await File.WriteAllBytesAsync(inputPath, OnePixelPng);
        string outputPath = Path.Combine(ws.Root, "pixel.tlg");

        var converted = await ws.RunCliAsync("convert-image", inputPath, "--output", outputPath,
            "--format", "image.tlg", "--json");
        Assert.Equal(0, converted.ExitCode);
        using (var doc = JsonDocument.Parse(converted.StdOut))
        {
            var root = doc.RootElement;
            Assert.Equal("image.tlg", root.GetProperty("formatId").GetString());
            Assert.Equal(1, root.GetProperty("width").GetInt32());
            Assert.Equal(1, root.GetProperty("height").GetInt32());
            Assert.True(root.GetProperty("outputBytes").GetInt64() > 0);
        }

        byte[] tlg = await File.ReadAllBytesAsync(outputPath);
        Assert.True(tlg.Length > 24);
        Assert.True(tlg.AsSpan(0, 11).SequenceEqual("TLG5.0\0raw\x1a"u8), "Missing TLG5 signature.");
        Assert.Equal(4, tlg[11]); // RGBA channel count.
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(tlg.AsSpan(12)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(tlg.AsSpan(16)));

        // Decode the produced TLG back to pixels through the registered image decoder.
        var registry = new FormatRegistry();
        GalForge.Engines.Classic.ClassicEngineRegistration.Register(
            _ => { }, d => registry.AddImageDecoder(d), _ => { });
        using var source = new FileBinarySource(outputPath);
        var match = registry.MatchImage("pixel.tlg", source, ResourceLimits.Default);
        Assert.NotNull(match);
        var decoded = await match.Value.Decoder.DecodeAsync("pixel.tlg", source, new OperationContext());
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        using var set = decoded.Value;
        var image = Assert.Single(set.Images);
        using (image)
        {
            Assert.Equal(1, image.Width);
            Assert.Equal(1, image.Height);
            Assert.Equal(new byte[] { 255, 0, 0, 128 }, image.Pixels.Take(4).ToArray());
        }
    }

    [Fact]
    public async Task SchemePackImportOverwriteAndRemoveLifecycle()
    {
        using var ws = new TempWorkspace();
        string packV1 = ws.WriteFile("pack-v1.json", PackJson("1.0.0"));
        string packV2 = ws.WriteFile("pack-v2.json", PackJson("2.0.0"));

        var imported = ws.RunPackCommand("schemes", "--import-pack", packV1, "--json");
        Assert.Equal(0, imported.ExitCode);
        using (var doc = JsonDocument.Parse(imported.StdOut))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.False(root.GetProperty("replacedExisting").GetBoolean());
            var pack = root.GetProperty("pack");
            Assert.Equal(PackId, pack.GetProperty("packId").GetString());
            Assert.Equal("1.0.0", pack.GetProperty("version").GetString());
            Assert.Equal(1, pack.GetProperty("catalogSchemeCount").GetInt32());
        }
        Assert.True(File.Exists(ws.PackFilePath), "Imported pack file missing from isolated user data directory.");

        var listed = ws.RunPackCommand("schemes", "--list-packs", "--json");
        Assert.Equal(0, listed.ExitCode);
        using (var doc = JsonDocument.Parse(listed.StdOut))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal(1, root.GetProperty("count").GetInt32());
            var pack = Assert.Single(root.GetProperty("packs").EnumerateArray());
            Assert.Equal(PackId, pack.GetProperty("packId").GetString());
            Assert.Equal("1.0.0", pack.GetProperty("version").GetString());
        }

        // Duplicate import without --overwrite must fail without touching the installed pack.
        var duplicate = ws.RunPackCommand("schemes", "--import-pack", packV1, "--json");
        Assert.NotEqual(0, duplicate.ExitCode);
        Assert.Contains("\"ok\": false", duplicate.StdOut, StringComparison.Ordinal);
        Assert.Contains("1.0.0", await File.ReadAllTextAsync(ws.PackFilePath), StringComparison.Ordinal);

        // --overwrite replaces the installed version atomically.
        var replaced = ws.RunPackCommand("schemes", "--import-pack", packV2, "--overwrite", "--json");
        Assert.Equal(0, replaced.ExitCode);
        using (var doc = JsonDocument.Parse(replaced.StdOut))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("replacedExisting").GetBoolean());
            Assert.Equal("2.0.0", root.GetProperty("pack").GetProperty("version").GetString());
        }
        var afterReplace = ws.RunPackCommand("schemes", "--list-packs", "--json");
        Assert.Equal(0, afterReplace.ExitCode);
        using (var doc = JsonDocument.Parse(afterReplace.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            var pack = Assert.Single(doc.RootElement.GetProperty("packs").EnumerateArray());
            Assert.Equal("2.0.0", pack.GetProperty("version").GetString());
        }

        var removed = ws.RunPackCommand("schemes", "--remove-pack", PackId, "--json");
        Assert.Equal(0, removed.ExitCode);
        using (var doc = JsonDocument.Parse(removed.StdOut))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
            Assert.Equal(PackId, doc.RootElement.GetProperty("packId").GetString());
        }
        Assert.False(File.Exists(ws.PackFilePath), "Removed pack file still present.");

        var afterRemove = ws.RunPackCommand("schemes", "--list-packs", "--json");
        Assert.Equal(0, afterRemove.ExitCode);
        using (var doc = JsonDocument.Parse(afterRemove.StdOut))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Empty(doc.RootElement.GetProperty("packs").EnumerateArray());
        }
    }

    [Fact]
    public void MalformedPackJsonIsRejected()
    {
        using var ws = new TempWorkspace();
        string brokenPath = ws.WriteFile("broken-pack.json", "{ \"schemaVersion\": 1, \"packId\": ");

        var rejected = ws.RunPackCommand("schemes", "--import-pack", brokenPath, "--json");
        Assert.Equal(1, rejected.ExitCode);
        using (var doc = JsonDocument.Parse(rejected.StdOut))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        }
        Assert.False(File.Exists(ws.PackFilePath), "Malformed pack must not be installed.");
        Assert.False(Directory.Exists(ws.PacksDirectory) &&
                     Directory.EnumerateFiles(ws.PacksDirectory).Any(), "Malformed pack left files behind.");
    }

    [Fact]
    public async Task InvalidOptionsExitWithCodeTwo()
    {
        using var ws = new TempWorkspace();

        var unknownEncodeOption = await ws.RunCliAsync("encode-script", "--bogus-option");
        Assert.Equal(2, unknownEncodeOption.ExitCode);
        Assert.Contains("Unknown option", unknownEncodeOption.StdErr, StringComparison.Ordinal);

        var unknownPackOption = await ws.RunCliAsync("schemes", "--list-packs", "--bogus-option", "--json");
        Assert.Equal(2, unknownPackOption.ExitCode);
        Assert.Contains("\"ok\": false", unknownPackOption.StdOut, StringComparison.Ordinal);

        var unknownCommand = await ws.RunCliAsync("not-a-real-command");
        Assert.Equal(2, unknownCommand.ExitCode);
        Assert.Contains("Unknown command", unknownCommand.StdErr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--json")]
    [InlineData("--json-v2")]
    public async Task UnknownCommandSkipsBrokenCatalogAndReturnsJsonUsageError(string flag)
    {
        using var ws = new TempWorkspace();
        // Corrupt only a private installation copy, never the shared test assets or user profile.
        ws.UseBrokenCatalog();
        var result = await ws.RunCliAsync("not-a-real-command", flag);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.StdErr);
        using var doc = JsonDocument.Parse(result.StdOut);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Contains("Unknown command", root.GetProperty("error").GetProperty("message").GetString());
        if (flag == "--json-v2")
        {
            Assert.Equal("not-a-real-command", root.GetProperty("command").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("data").ValueKind);
        }
    }

    [Theory]
    [InlineData("detect", "--json", "--bogus")]
    [InlineData("detect", "--json")]
    [InlineData("list", "--json-v2")]
    [InlineData("extract", "--json")]
    [InlineData("compose", "--json-v2")]
    [InlineData("runtime-key", "--json")]
    [InlineData("render-anim", "--json-v2")]
    [InlineData("encode-script", "--json-v2")]
    [InlineData("schemes", "--json-v2", "--import-pack")]
    public async Task InvalidArgumentsReturnJsonUsageErrors(string command, string flag, params string[] args)
    {
        using var ws = new TempWorkspace();
        var result = await ws.RunCliAsync([command, .. args, flag]);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.StdErr);
        using var doc = JsonDocument.Parse(result.StdOut);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("malformedData", root.GetProperty("error").GetProperty("code").GetString());
        if (flag == "--json-v2")
        {
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(command, root.GetProperty("command").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("data").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("diagnostics").ValueKind);
        }
    }

    [Theory]
    [InlineData("schemes")]
    [InlineData("pack", "--list-formats")]
    [InlineData("convert-image", "--list-formats")]
    [InlineData("encode-script", "--list-formats")]
    public async Task JsonV2WrapsLegacyCommandData(string command, params string[] args)
    {
        using var ws = new TempWorkspace();
        var legacy = await ws.RunCliAsync([command, .. args, "--json"]);
        Assert.Equal(0, legacy.ExitCode);
        var result = await ws.RunCliAsync([command, .. args, "--json-v2"]);
        Assert.Equal(0, result.ExitCode);
        using var doc = JsonDocument.Parse(result.StdOut);
        using var original = JsonDocument.Parse(legacy.StdOut);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(command, root.GetProperty("command").GetString());
        Assert.True(JsonElement.DeepEquals(original.RootElement, root.GetProperty("data")));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        Assert.Equal(JsonValueKind.Array, root.GetProperty("diagnostics").ValueKind);
    }

    [Theory]
    [InlineData("--json")]
    [InlineData("--json-v2")]
    public async Task ScriptDirectoryReportsFailureAndWritesLaterFiles(string flag)
    {
        using var ws = new TempWorkspace();
        string input = Directory.CreateDirectory(Path.Combine(ws.Root, "input")).FullName;
        string output = Path.Combine(ws.Root, "output");
        await File.WriteAllTextAsync(Path.Combine(input, "a.txt"), "0000\tFirst");
        await File.WriteAllBytesAsync(Path.Combine(input, "b.txt"), [0xff]);
        await File.WriteAllTextAsync(Path.Combine(input, "c.txt"), "0000\tLast");

        var result = await ws.RunCliAsync("encode-script", input, output, "--format", "text.escude.mess", flag);
        Assert.Equal(1, result.ExitCode);
        using var doc = JsonDocument.Parse(result.StdOut);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("malformedData", root.GetProperty("error").GetProperty("code").GetString());
        var batch = flag == "--json-v2" ? root.GetProperty("data") : root;
        Assert.Equal(2, batch.GetProperty("succeededCount").GetInt32());
        Assert.Equal(1, batch.GetProperty("failedCount").GetInt32());
        Assert.Equal(0, batch.GetProperty("skippedCount").GetInt32());
        Assert.Equal(["a.001", "c.001"], batch.GetProperty("succeeded").EnumerateArray()
            .Select(item => Path.GetFileName(item.GetProperty("outputPath").GetString())));
        var failure = Assert.Single(batch.GetProperty("failed").EnumerateArray());
        Assert.Equal("b.txt", failure.GetProperty("relativePath").GetString());
        Assert.Equal("malformedData", failure.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(batch.GetProperty("skipped").EnumerateArray());
        Assert.True(File.Exists(Path.Combine(output, "a.001")));
        Assert.False(File.Exists(Path.Combine(output, "b.001")));
        Assert.True(File.Exists(Path.Combine(output, "c.001")));
    }

    [Fact]
    public async Task ScriptDirectoryPreservesLegacySuccessArrayAndDescribesTextFailures()
    {
        using var ws = new TempWorkspace();
        string input = Directory.CreateDirectory(Path.Combine(ws.Root, "input")).FullName;
        string output = Path.Combine(ws.Root, "output");
        await File.WriteAllTextAsync(Path.Combine(input, "a.txt"), "0000\tFirst");
        string[] args = ["encode-script", input, output, "--format", "text.escude.mess"];
        var success = await ws.RunCliAsync([.. args, "--json"]);
        Assert.Equal(0, success.ExitCode);
        using var doc = JsonDocument.Parse(success.StdOut);
        var item = Assert.Single(doc.RootElement.EnumerateArray());
        Assert.Equal("a.001", Path.GetFileName(item.GetProperty("outputPath").GetString()));

        await File.WriteAllBytesAsync(Path.Combine(input, "b.txt"), [0xff]);
        var partial = await ws.RunCliAsync([.. args, "--overwrite"]);
        Assert.Equal(1, partial.ExitCode);
        Assert.Contains("1 succeeded, 1 failed, 0 skipped", partial.StdOut);
        Assert.Contains("a.001", partial.StdOut);
        Assert.Contains("b.txt", partial.StdErr);
    }

    [Fact]
    public async Task ImageConversionRefusesToOverwriteItsOwnInput()
    {
        using var ws = new TempWorkspace();
        string path = Path.Combine(ws.Root, "pixel.png");
        await File.WriteAllBytesAsync(path, OnePixelPng);
        var result = await ws.RunCliAsync("convert-image", path, "--output", Path.Combine(ws.Root, ".", "pixel.png"),
            "--format", "image.tlg", "--overwrite", "--json-v2");
        Assert.Equal(1, result.ExitCode);
        using var doc = JsonDocument.Parse(result.StdOut);
        Assert.Equal("pathValidationFailed", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(OnePixelPng, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ScriptDirectorySkipsRemainingFilesOnlyAfterCumulativeOutputLimit()
    {
        using var ws = new TempWorkspace();
        string input = Directory.CreateDirectory(Path.Combine(ws.Root, "input")).FullName;
        string output = Path.Combine(ws.Root, "output");
        await File.WriteAllBytesAsync(Path.Combine(input, "a.txt"), new byte[44]);
        foreach (string name in new[] { "b.txt", "c.txt", "d.txt" })
            await File.WriteAllTextAsync(Path.Combine(input, name), "0000\tx");

        GalForgeServices.EnsureCodePagesRegistered();
        var encoders = new List<ITextEncoder>();
        GalForge.Engines.Classic.ClassicScriptEncoderRegistration.Register(encoders.Add);
        var service = new ScriptWritebackService(encoders);
        // The first input is too large. Two 22-byte outputs would exceed the shared 43-byte budget.
        var context = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 43 } };
        var result = await service.EncodeDirectoryDetailedAsync(input, output, ".001", null, new(), false, context);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("b.001", Path.GetFileName(Assert.Single(result.Value.Succeeded).OutputPath));
        Assert.Equal(["a.txt", "c.txt"], result.Value.Failed.Select(f => f.RelativePath));
        Assert.All(result.Value.Failed, f => Assert.Equal(DiagnosticCode.ResourceLimitExceeded, f.Error.Code));
        Assert.Equal(["d.txt"], result.Value.Skipped);
        Assert.Equal("b.001", Path.GetFileName(Assert.Single(Directory.GetFiles(output))));
    }

    [Fact]
    public async Task ComposeSupportsDirectMetadataFilterRenderOptionsPsdVisibleOnlyAndBatchAll()
    {
        using var ws = new TempWorkspace();
        string charsDir = Directory.CreateDirectory(Path.Combine(ws.Root, "chars")).FullName;
        static void WritePng(string path, int w, int h, byte r, byte g, byte b)
        {
            using var bmp = new SkiaSharp.SKBitmap(w, h);
            bmp.Erase(new SkiaSharp.SKColor(r, g, b, 255));
            using var data = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, data.ToArray());
        }

        WritePng(Path.Combine(charsDir, "alice_0.png"), 20, 20, 255, 0, 0);
        WritePng(Path.Combine(charsDir, "alice_1.png"), 20, 20, 0, 255, 0);
        WritePng(Path.Combine(charsDir, "alice_2.png"), 6, 6, 0, 0, 255);
        await File.WriteAllTextAsync(Path.Combine(charsDir, "alice.txt"),
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\n" +
            "0\tbodyA\t0\t0\t20\t20\t0\t1\n" +
            "0\tbodyB\t0\t0\t20\t20\t1\t0\n" +
            "0\tface1\t4\t4\t6\t6\t2\t1\n");
        await File.WriteAllTextAsync(Path.Combine(charsDir, "alice_info.txt"),
            "dress\td1\tdiff\tp1\tbodyA\n" +
            "dress\td2\tdiff\tp1\tbodyB\n" +
            "face\tf1\tbase\tface1\n");

        WritePng(Path.Combine(charsDir, "bob_0.png"), 8, 8, 10, 200, 100);
        await File.WriteAllTextAsync(Path.Combine(charsDir, "bob.txt"),
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\n" +
            "0\tbody\t0\t0\t8\t8\t0\t1\n");

        string filteredDir = Path.Combine(ws.Root, "filtered");
        var filtered = await ws.RunCliAsync("compose", Path.Combine(charsDir, "alice.txt"),
            "-o", filteredDir, "--batch", "--filter", "dress=d1_p1", "--filter", "face=f1",
            "--template", "{name}_{dress}_{face}.png", "--trim", "--trim-padding", "2",
            "--max-width", "16", "--max-height", "16", "--json");
        Assert.Equal(0, filtered.ExitCode);
        var filteredPng = Assert.Single(Directory.GetFiles(filteredDir, "*.png"));
        Assert.Equal("alice_d1_p1_f1.png", Path.GetFileName(filteredPng));
        using (var codec = SkiaSharp.SKCodec.Create(filteredPng))
        {
            Assert.NotNull(codec);
            Assert.InRange(codec.Info.Width, 1, 16);
            Assert.InRange(codec.Info.Height, 1, 16);
        }

        string psdPath = Path.Combine(ws.Root, "vis.psd");
        var psd = await ws.RunCliAsync("compose", Path.Combine(charsDir, "alice.txt"),
            "-o", psdPath, "--format", "psd", "--visible-only", "--json");
        Assert.Equal(0, psd.ExitCode);
        using (var doc = JsonDocument.Parse(psd.StdOut))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("layers").GetInt32());
        }

        string queueDir = Path.Combine(ws.Root, "queue_out");
        var queued = await ws.RunCliAsync("compose", charsDir, "-o", queueDir, "--batch-all", "--json");
        Assert.Equal(0, queued.ExitCode);
        using (var doc = JsonDocument.Parse(queued.StdOut))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("succeededCharacters").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("totalFailedImages").GetInt32());
        }
        Assert.Equal(2, Directory.GetFiles(Path.Combine(queueDir, "alice"), "*.png").Length);
        Assert.Single(Directory.GetFiles(Path.Combine(queueDir, "bob"), "*.png"));
    }

    [Fact]
    public async Task ComposeMixedSizePosPngFolderAndPatchPfsBatchAll()
    {
        using var ws = new TempWorkspace();
        byte[] bodyPng = CreateSolidPosPng(240, 480, 100, 50, SkiaSharp.SKColors.Blue);
        byte[] face1Png = CreateSolidPosPng(80, 60, 180, 120, SkiaSharp.SKColors.Red);
        byte[] face2Png = CreateSolidPosPng(80, 60, 180, 120, SkiaSharp.SKColors.Yellow);

        // 1. Mixed-size pos-PNG folder composes relative offsets accurately via SpriteDiffSetAssembler.
        string posDir = Directory.CreateDirectory(Path.Combine(ws.Root, "pos_folder")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(posDir, "abc_z2a0800.png"), bodyPng);
        await File.WriteAllBytesAsync(Path.Combine(posDir, "face_01.png"), face1Png);

        string outPng = Path.Combine(ws.Root, "composed.png");
        var single = await ws.RunCliAsync("compose", posDir, "-o", outPng, "--json");
        Assert.True(single.ExitCode == 0, $"compose folder failed: {single.StdOut}\n{single.StdErr}");
        Assert.True(File.Exists(outPng));
        using (var bmp = SkiaSharp.SKBitmap.Decode(outPng))
        {
            Assert.NotNull(bmp);
            Assert.Equal((240, 480), (bmp.Width, bmp.Height));
            var bg = bmp.GetPixel(10, 10);
            var fg = bmp.GetPixel(80, 70);
            Assert.Equal((0, 0, 255), ((int)bg.Red, (int)bg.Green, (int)bg.Blue));
            Assert.Equal((255, 0, 0), ((int)fg.Red, (int)fg.Green, (int)fg.Blue));
        }

        // 2. Patch .pfs.010 batch-all resolves sibling face overlays from base .pfs.
        string basePfs = Path.Combine(ws.Root, "sample.pfs");
        string patchPfs = Path.Combine(ws.Root, "sample.pfs.010");
        await File.WriteAllBytesAsync(basePfs, BuildSimplePfs6([
            ("image/fg/abc/z2/a0001.png", face1Png),
            ("image/fg/abc/z2/a0002.png", face2Png),
        ]));
        await File.WriteAllBytesAsync(patchPfs, BuildSimplePfs6([
            ("image/fg/abc/z2/abc_z2a0800.png", bodyPng),
        ]));

        string batchOut = Path.Combine(ws.Root, "pfs_batch_out");
        var batch = await ws.RunCliAsync("compose", patchPfs, "-o", batchOut, "--batch-all", "--json");
        Assert.True(batch.ExitCode == 0, $"compose patch pfs failed: {batch.StdOut}\n{batch.StdErr}");
        using (var doc = JsonDocument.Parse(batch.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("succeededCharacters").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("totalFailedImages").GetInt32());
        }
        Assert.Equal(2, Directory.GetFiles(batchOut, "*.png", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task ComposeSingleOutputIsAtomicRefusesOverwriteAndProtectsInputs()
    {
        using var ws = new TempWorkspace();
        string dir = Directory.CreateDirectory(Path.Combine(ws.Root, "compose_single")).FullName;
        static void WritePng(string path, int w, int h, byte r, byte g, byte b)
        {
            using var bmp = new SkiaSharp.SKBitmap(w, h);
            bmp.Erase(new SkiaSharp.SKColor(r, g, b, 255));
            using var data = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, data.ToArray());
        }

        string layerPng = Path.Combine(dir, "alice_0.png");
        WritePng(layerPng, 8, 8, 255, 0, 0);
        string metadata = Path.Combine(dir, "alice.txt");
        await File.WriteAllTextAsync(metadata,
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\n" +
            "0\tbody\t0\t0\t8\t8\t0\t1\n");
        byte[] layerBefore = await File.ReadAllBytesAsync(layerPng);
        byte[] metadataBefore = await File.ReadAllBytesAsync(metadata);

        string outPng = Path.Combine(ws.Root, "composed.png");
        var created = await ws.RunCliAsync("compose", metadata, "-o", outPng, "--json");
        Assert.Equal(0, created.ExitCode);
        byte[] composed = await File.ReadAllBytesAsync(outPng);
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, composed[..4]);

        // Existing output is refused without --overwrite and left untouched.
        byte[] marker = [1, 2, 3, 4];
        await File.WriteAllBytesAsync(outPng, marker);
        var refused = await ws.RunCliAsync("compose", metadata, "-o", outPng, "--json");
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Equal(marker, await File.ReadAllBytesAsync(outPng));

        // --overwrite replaces it atomically.
        var replaced = await ws.RunCliAsync("compose", metadata, "-o", outPng, "--overwrite", "--json");
        Assert.Equal(0, replaced.ExitCode);
        Assert.Equal(composed, await File.ReadAllBytesAsync(outPng));

        // WebP and PSD follow the same overwrite protection.
        string outWebp = Path.Combine(ws.Root, "composed.webp");
        var createdWebp = await ws.RunCliAsync("compose", metadata, "-o", outWebp, "--format", "webp", "--json");
        Assert.Equal(0, createdWebp.ExitCode);
        byte[] webpBytes = await File.ReadAllBytesAsync(outWebp);
        Assert.Equal("WEBP"u8.ToArray(), webpBytes[8..12]);
        await File.WriteAllBytesAsync(outWebp, marker);
        var refusedWebp = await ws.RunCliAsync("compose", metadata, "-o", outWebp, "--format", "webp", "--json");
        Assert.NotEqual(0, refusedWebp.ExitCode);
        Assert.Equal(marker, await File.ReadAllBytesAsync(outWebp));

        string outPsd = Path.Combine(ws.Root, "composed.psd");
        var createdPsd = await ws.RunCliAsync("compose", metadata, "-o", outPsd, "--format", "psd", "--json");
        Assert.Equal(0, createdPsd.ExitCode);
        byte[] psdBytes = await File.ReadAllBytesAsync(outPsd);
        await File.WriteAllBytesAsync(outPsd, marker);
        var refusedPsd = await ws.RunCliAsync("compose", metadata, "-o", outPsd, "--format", "psd", "--json");
        Assert.NotEqual(0, refusedPsd.ExitCode);
        Assert.Equal(marker, await File.ReadAllBytesAsync(outPsd));
        var replacedPsd = await ws.RunCliAsync("compose", metadata, "-o", outPsd, "--format", "psd", "--overwrite", "--json");
        Assert.Equal(0, replacedPsd.ExitCode);
        Assert.Equal(psdBytes, await File.ReadAllBytesAsync(outPsd));

        // Input files themselves are never overwritten, even with --overwrite.
        var self = await ws.RunCliAsync("compose", metadata, "-o", metadata, "--overwrite", "--json");
        Assert.NotEqual(0, self.ExitCode);
        Assert.Equal(metadataBefore, await File.ReadAllBytesAsync(metadata));
        var layerOverwrite = await ws.RunCliAsync("compose", metadata, "-o", layerPng, "--overwrite", "--json");
        Assert.NotEqual(0, layerOverwrite.ExitCode);
        Assert.Equal(layerBefore, await File.ReadAllBytesAsync(layerPng));
    }

    [Fact]
    public async Task ComposeBatchRejectsUnsupportedFormatsAndEmptyPlans()
    {
        using var ws = new TempWorkspace();
        string dir = Directory.CreateDirectory(Path.Combine(ws.Root, "compose_batch")).FullName;
        static void WritePng(string path, int w, int h, byte r, byte g, byte b)
        {
            using var bmp = new SkiaSharp.SKBitmap(w, h);
            bmp.Erase(new SkiaSharp.SKColor(r, g, b, 255));
            using var data = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, data.ToArray());
        }

        WritePng(Path.Combine(dir, "alice_0.png"), 20, 20, 255, 0, 0);
        WritePng(Path.Combine(dir, "alice_1.png"), 20, 20, 0, 255, 0);
        WritePng(Path.Combine(dir, "alice_2.png"), 6, 6, 0, 0, 255);
        string metadata = Path.Combine(dir, "alice.txt");
        await File.WriteAllTextAsync(metadata,
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\n" +
            "0\tbodyA\t0\t0\t20\t20\t0\t1\n" +
            "0\tbodyB\t0\t0\t20\t20\t1\t0\n" +
            "0\tface1\t4\t4\t6\t6\t2\t1\n");
        await File.WriteAllTextAsync(Path.Combine(dir, "alice_info.txt"),
            "dress\td1\tdiff\tp1\tbodyA\n" +
            "dress\td2\tdiff\tp1\tbodyB\n" +
            "face\tf1\tbase\tface1\n");

        string batchOut = Path.Combine(ws.Root, "batch_out");
        foreach (var args in new[]
        {
            new[] { "compose", metadata, "-o", batchOut, "--batch", "--format", "psd", "--json" },
            new[] { "compose", metadata, "-o", batchOut, "--batch", "--format", "gif", "--json" },
            new[] { "compose", dir, "-o", batchOut, "--batch-all", "--format", "psd", "--json" },
            new[] { "compose", metadata, "-o", batchOut, "--batch", "--filter", "dress=missing", "--json" }
        })
        {
            var result = await ws.RunCliAsync(args);
            Assert.NotEqual(0, result.ExitCode);
            using var doc = JsonDocument.Parse(result.StdOut);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(Directory.Exists(batchOut), $"Unexpected output directory for: {string.Join(' ', args)}");
        }
    }

    [Fact]
    public async Task ComposeProtectsFallbackCompanionLayersAndInputsInSingleAndBatch()
    {
        using var ws = new TempWorkspace();
        string dir = Directory.CreateDirectory(Path.Combine(ws.Root, "compose_fallback")).FullName;
        static void WritePng(string path, int w, int h, byte r, byte g, byte b)
        {
            using var bmp = new SkiaSharp.SKBitmap(w, h);
            bmp.Erase(new SkiaSharp.SKColor(r, g, b, 255));
            using var data = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, data.ToArray());
        }

        string layerPng = Path.Combine(dir, "alice_0.png");
        WritePng(layerPng, 8, 8, 255, 0, 0);
        string metadata = Path.Combine(dir, "alice.txt");
        // The metadata references a missing .tlg; the loader must fall back to the sibling PNG
        // and report that actual PNG as the source file used for rendering.
        await File.WriteAllTextAsync(metadata,
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\tsource\n" +
            "0\tbody\t0\t0\t8\t8\t0\t1\talice_0.tlg\n");
        byte[] layerBefore = await File.ReadAllBytesAsync(layerPng);
        byte[] metadataBefore = await File.ReadAllBytesAsync(metadata);

        string singleOut = Path.Combine(ws.Root, "fallback_single.png");
        var composed = await ws.RunCliAsync("compose", metadata, "-o", singleOut, "--json");
        Assert.True(composed.ExitCode == 0, $"compose fallback layer failed: {composed.StdOut}\n{composed.StdErr}");
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, (await File.ReadAllBytesAsync(singleOut))[..4]);

        // Single output must not overwrite the fallback PNG layer even with --overwrite.
        var singleConflict = await ws.RunCliAsync("compose", metadata, "-o", layerPng, "--overwrite", "--json");
        Assert.NotEqual(0, singleConflict.ExitCode);
        using (var doc = JsonDocument.Parse(singleConflict.StdOut))
            Assert.Equal("collisionDetected", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(layerBefore, await File.ReadAllBytesAsync(layerPng));

        // --batch custom templates must not overwrite the fallback layer or the metadata input.
        var batchLayerConflict = await ws.RunCliAsync("compose", metadata, "-o", dir,
            "--batch", "--template", "alice_0.png", "--overwrite", "--json");
        Assert.NotEqual(0, batchLayerConflict.ExitCode);
        using (var doc = JsonDocument.Parse(batchLayerConflict.StdOut))
            Assert.Equal("collisionDetected", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(layerBefore, await File.ReadAllBytesAsync(layerPng));

        var batchMetadataConflict = await ws.RunCliAsync("compose", metadata, "-o", dir,
            "--batch", "--template", "alice.txt", "--overwrite", "--json");
        Assert.NotEqual(0, batchMetadataConflict.ExitCode);
        using (var doc = JsonDocument.Parse(batchMetadataConflict.StdOut))
            Assert.Equal("collisionDetected", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(metadataBefore, await File.ReadAllBytesAsync(metadata));

        // --overwrite still replaces unrelated existing batch outputs.
        string batchOut = Directory.CreateDirectory(Path.Combine(ws.Root, "fallback_batch_out")).FullName;
        string existingOut = Path.Combine(batchOut, "alice_0.png");
        byte[] marker = [1, 2, 3, 4];
        await File.WriteAllBytesAsync(existingOut, marker);
        var overwrite = await ws.RunCliAsync("compose", metadata, "-o", batchOut,
            "--batch", "--template", "alice_0.png", "--overwrite", "--json");
        Assert.True(overwrite.ExitCode == 0, $"batch overwrite failed: {overwrite.StdOut}\n{overwrite.StdErr}");
        byte[] overwritten = await File.ReadAllBytesAsync(existingOut);
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, overwritten[..4]);
        Assert.False(overwritten.AsSpan().SequenceEqual(marker));
        Assert.Equal(layerBefore, await File.ReadAllBytesAsync(layerPng));
        Assert.Equal(metadataBefore, await File.ReadAllBytesAsync(metadata));
    }

    private static byte[] CreateSolidPosPng(int w, int h, int ox, int oy, SkiaSharp.SKColor color)
    {
        using var bmp = new SkiaSharp.SKBitmap(w, h);
        bmp.Erase(color);
        using var encoded = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        byte[] png = encoded.ToArray();
        byte[] payload = Encoding.Latin1.GetBytes($"comment\0pos,{ox},{oy},{w},{h}");
        using var ms = new MemoryStream();
        ms.Write(png, 0, 33);
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)payload.Length);
        ms.Write(buf);
        byte[] tag = Encoding.ASCII.GetBytes("tEXt");
        ms.Write(tag);
        ms.Write(payload);
        uint crc = uint.MaxValue;
        foreach (byte b in tag) { crc ^= b; for (int t = 0; t < 8; t++) crc = (crc >> 1) ^ (0xedb88320u * (crc & 1)); }
        foreach (byte b in payload) { crc ^= b; for (int t = 0; t < 8; t++) crc = (crc >> 1) ^ (0xedb88320u * (crc & 1)); }
        BinaryPrimitives.WriteUInt32BigEndian(buf, ~crc);
        ms.Write(buf);
        ms.Write(png, 33, png.Length - 33);
        return ms.ToArray();
    }

    private static byte[] BuildSimplePfs6(IReadOnlyList<(string Path, byte[] Data)> files)
    {
        using var indexBody = new MemoryStream();
        indexBody.Write(BitConverter.GetBytes(files.Count));
        long indexLen = 4;
        foreach (var (p, _) in files)
            indexLen += 4 + Encoding.UTF8.GetByteCount(p) + 4 + 8;

        long dataOff = 7 + indexLen;
        foreach (var (p, data) in files)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(p);
            indexBody.Write(BitConverter.GetBytes(pathBytes.Length));
            indexBody.Write(pathBytes);
            indexBody.Write(new byte[4]);
            indexBody.Write(BitConverter.GetBytes((uint)dataOff));
            indexBody.Write(BitConverter.GetBytes((uint)data.Length));
            dataOff += data.Length;
        }
        byte[] idxBytes = indexBody.ToArray();
        using var ms = new MemoryStream();
        ms.Write("pf6"u8);
        ms.Write(BitConverter.GetBytes((uint)idxBytes.Length));
        ms.Write(idxBytes);
        foreach (var (_, data) in files) ms.Write(data);
        return ms.ToArray();
    }

    private static string PackJson(string version) => $$"""
        {
          "schemaVersion": 1,
          "packId": "{{PackId}}",
          "name": "E2E Sample Pack",
          "version": "{{version}}",
          "catalogSchemes": [
            {
              "schemeId": "example.custom",
              "engineFamily": "ExampleEngine",
              "formatId": "archive.example.custom",
              "displayName": "Example Custom Archive",
              "defaultStatus": "protectedResource",
              "extensions": [".exc"],
              "parameters": []
            }
          ]
        }
        """;

    private sealed class TempWorkspace : IDisposable
    {
        public string Root { get; } =
            Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"galforge-cli-e2e-{Guid.NewGuid():N}")).FullName;

        /// <summary>Stands in for LOCALAPPDATA / XDG_DATA_HOME / HOME; the CLI appends "GalForge".</summary>
        public string UserDataRoot => Path.Combine(Root, "profile");

        public string PacksDirectory => Path.Combine(UserDataRoot, "GalForge", "scheme-packs");

        public string PackFilePath => Path.Combine(PacksDirectory, PackId + ".json");

        public string WriteFile(string name, string content)
        {
            string path = Path.Combine(Root, name);
            File.WriteAllText(path, content, Utf8NoBom);
            return path;
        }

        public (int ExitCode, string StdOut, string StdErr) RunPackCommand(params string[] args)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = SchemePackCommand.RunStandalone(args, PacksDirectory, stdout, stderr);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }

        private string _cliDirectory = Path.GetDirectoryName(typeof(CliEndToEndWorkflowTests).Assembly.Location)!;

        public void UseBrokenCatalog()
        {
            string install = Directory.CreateDirectory(Path.Combine(Root, "cli")).FullName;
            foreach (string file in Directory.EnumerateFiles(_cliDirectory, "*.dll"))
                File.Copy(file, Path.Combine(install, Path.GetFileName(file)));
            foreach (string file in new[] { "galforge.deps.json", "galforge.runtimeconfig.json" })
                File.Copy(Path.Combine(_cliDirectory, file), Path.Combine(install, file));
            string data = Directory.CreateDirectory(Path.Combine(install, "data")).FullName;
            File.WriteAllText(Path.Combine(data, "schemes.builtin.json"), "{");
            _cliDirectory = install;
        }

        public async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(params string[] args)
        {
            string cliDll = Path.Combine(_cliDirectory, "galforge.dll");
            Assert.True(File.Exists(cliDll), $"CLI binary not found: {cliDll}");

            var psi = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(cliDll);
            foreach (string arg in args) psi.ArgumentList.Add(arg);

            // Isolate per-user data resolution paths (XDG / HOME / TEMP).
            psi.Environment["LOCALAPPDATA"] = UserDataRoot;
            psi.Environment["XDG_DATA_HOME"] = UserDataRoot;
            psi.Environment["HOME"] = UserDataRoot;
            psi.Environment["TEMP"] = Root;
            psi.Environment["TMP"] = Root;
            if (!OperatingSystem.IsWindows())
            {
                psi.Environment["TMPDIR"] = Root;
            }

            using var proc = Process.Start(psi)!;
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await proc.WaitForExitAsync(timeout.Token);
            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup; never fail a test run over a lingering temp handle.
            }
        }
    }
}