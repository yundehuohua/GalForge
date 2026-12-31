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