using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GalForge.Application;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.Integration.Tests;

/// <summary>
/// Runs the real compiled GalForge CLI as a child process in isolated temp directories.
/// On Linux/macOS, XDG_DATA_HOME / HOME are redirected into the temp workspace. On Windows
/// the per-user profile comes from the shell known-folder API (not the LOCALAPPDATA env var),
/// so the test additionally detours SHGetKnownFolderPath inside the child process — before
/// any GalForge code runs — to keep the real user profile (settings, personal schemes,
/// installed scheme packs) untouched.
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

        var imported = await ws.RunCliAsync("schemes", "--import-pack", packV1, "--json");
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

        var listed = await ws.RunCliAsync("schemes", "--list-packs", "--json");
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
        var duplicate = await ws.RunCliAsync("schemes", "--import-pack", packV1, "--json");
        Assert.NotEqual(0, duplicate.ExitCode);
        Assert.Contains("\"ok\": false", duplicate.StdOut, StringComparison.Ordinal);
        Assert.Contains("1.0.0", await File.ReadAllTextAsync(ws.PackFilePath), StringComparison.Ordinal);

        // --overwrite replaces the installed version atomically.
        var replaced = await ws.RunCliAsync("schemes", "--import-pack", packV2, "--overwrite", "--json");
        Assert.Equal(0, replaced.ExitCode);
        using (var doc = JsonDocument.Parse(replaced.StdOut))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("replacedExisting").GetBoolean());
            Assert.Equal("2.0.0", root.GetProperty("pack").GetProperty("version").GetString());
        }
        var afterReplace = await ws.RunCliAsync("schemes", "--list-packs", "--json");
        Assert.Equal(0, afterReplace.ExitCode);
        using (var doc = JsonDocument.Parse(afterReplace.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            var pack = Assert.Single(doc.RootElement.GetProperty("packs").EnumerateArray());
            Assert.Equal("2.0.0", pack.GetProperty("version").GetString());
        }

        var removed = await ws.RunCliAsync("schemes", "--remove-pack", PackId, "--json");
        Assert.Equal(0, removed.ExitCode);
        using (var doc = JsonDocument.Parse(removed.StdOut))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
            Assert.Equal(PackId, doc.RootElement.GetProperty("packId").GetString());
        }
        Assert.False(File.Exists(ws.PackFilePath), "Removed pack file still present.");

        var afterRemove = await ws.RunCliAsync("schemes", "--list-packs", "--json");
        Assert.Equal(0, afterRemove.ExitCode);
        using (var doc = JsonDocument.Parse(afterRemove.StdOut))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Empty(doc.RootElement.GetProperty("packs").EnumerateArray());
        }
    }

    [Fact]
    public async Task MalformedPackJsonIsRejected()
    {
        using var ws = new TempWorkspace();
        string brokenPath = ws.WriteFile("broken-pack.json", "{ \"schemaVersion\": 1, \"packId\": ");

        var rejected = await ws.RunCliAsync("schemes", "--import-pack", brokenPath, "--json");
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
        private static readonly Lazy<string> WindowsIsolationHook = new(BuildWindowsIsolationHook);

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

        public async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(params string[] args)
        {
            string cliDll = Path.Combine(
                Path.GetDirectoryName(typeof(CliEndToEndWorkflowTests).Assembly.Location)!, "galforge.dll");
            Assert.True(File.Exists(cliDll), $"CLI binary not found: {cliDll}");

            var psi = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (OperatingSystem.IsWindows())
            {
                // Environment.GetFolderPath(LocalApplicationData) ignores the LOCALAPPDATA env var
                // on Windows (it asks the shell), so a startup hook detours SHGetKnownFolderPath
                // inside the child to GALFORGE_E2E_USER_DATA_ROOT before any GalForge code runs.
                psi.Environment["DOTNET_STARTUP_HOOKS"] = WindowsIsolationHook.Value;
            }
            psi.ArgumentList.Add(cliDll);
            foreach (string arg in args) psi.ArgumentList.Add(arg);

            // Isolate every per-user data resolution path (Windows / XDG / HOME fallbacks).
            psi.Environment["LOCALAPPDATA"] = UserDataRoot;
            psi.Environment["XDG_DATA_HOME"] = UserDataRoot;
            psi.Environment["HOME"] = UserDataRoot;
            psi.Environment["TEMP"] = Root;
            psi.Environment["TMP"] = Root;
            psi.Environment["GALFORGE_E2E_USER_DATA_ROOT"] = UserDataRoot;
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

        /// <summary>
        /// Compiles a tiny DOTNET_STARTUP_HOOKS assembly whose StartupHook.Initialize runs in the
        /// child before the CLI entry point. It swaps the shell32 ILT slot for SHGetKnownFolderPath
        /// (the API behind Environment.GetFolderPath) with a redirect to GALFORGE_E2E_USER_DATA_ROOT,
        /// so the real per-user profile is never read or written. Built once per test run with the
        /// Roslyn compiler shipped in the SDK; the compiled copy lives in the build output.
        /// </summary>
        private static string BuildWindowsIsolationHook()
        {
            const string source = """
                using System;
                using System.Runtime.InteropServices;
                using System.Text;

                internal static class StartupHook
                {
                    // FOLDERID_LocalAppData {F1B32785-6FBA-4FCF-9D55-7B8E7F157091}
                    private static readonly Guid LocalAppData = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
                    private static SHGetKnownFolderPathDelegate? _hook;
                    private static CoTaskMemAllocDelegate? _alloc;

                    public static void Initialize()
                    {
                        try
                        {
                            string? root = Environment.GetEnvironmentVariable("GALFORGE_E2E_USER_DATA_ROOT");
                            if (string.IsNullOrEmpty(root)) return;
                            nint shell32 = NativeLibrary.Load("shell32.dll");
                            nint ole32 = NativeLibrary.Load("ole32.dll");
                            nint export = NativeLibrary.GetExport(shell32, "SHGetKnownFolderPath");
                            // The export is an ILT thunk: 48 FF 25 disp32 -> IAT slot holding the
                            // implementation address. Swap the slot pointer instead of patching
                            // code so every caller (including GetFolderPath) hits the redirect.
                            if (!(Marshal.ReadByte(export) == 0x48 &&
                                  Marshal.ReadByte(export, 1) == 0xFF &&
                                  Marshal.ReadByte(export, 2) == 0x25)) return;
                            int disp = Marshal.ReadInt32(export, 3);
                            nint slot = export + 7 + disp;
                            _alloc = Marshal.GetDelegateForFunctionPointer<CoTaskMemAllocDelegate>(
                                NativeLibrary.GetExport(ole32, "CoTaskMemAlloc"));
                            _hook = Redirected; // rooted for the process lifetime
                            nint hookPtr = Marshal.GetFunctionPointerForDelegate(_hook);
                            if (!VirtualProtect(slot, (nuint)nint.Size, 0x04 /* RW */, out uint old)) return;
                            Marshal.WriteIntPtr(slot, hookPtr);
                            VirtualProtect(slot, (nuint)nint.Size, old, out _);
                        }
                        catch
                        {
                            // Leave the process untouched if the shell layout is unexpected;
                            // the lifecycle test asserts on the isolated pack path and will fail
                            // loudly rather than silently writing to the real profile.
                        }
                    }

                    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
                    private delegate int SHGetKnownFolderPathDelegate(
                        ref Guid rfid, uint dwFlags, nint hToken, out nint ppszPath);

                    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
                    private delegate nint CoTaskMemAllocDelegate(nuint size);

                    private static int Redirected(ref Guid rfid, uint dwFlags, nint hToken, out nint ppszPath)
                    {
                        if (rfid == LocalAppData)
                        {
                            string root = Environment.GetEnvironmentVariable("GALFORGE_E2E_USER_DATA_ROOT")!;
                            byte[] wide = Encoding.Unicode.GetBytes(root + "\0");
                            ppszPath = _alloc!((nuint)wide.Length);
                            if (ppszPath == 0) return unchecked((int)0x8007000E); // E_OUTOFMEMORY
                            Marshal.Copy(wide, 0, ppszPath, wide.Length);
                            return 0; // S_OK
                        }
                        // Other known folders report "not found"; callers fall back to their defaults.
                        ppszPath = 0;
                        return unchecked((int)0x80070002); // HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND)
                    }

                    [DllImport("kernel32.dll")]
                    private static extern bool VirtualProtect(nint address, nuint size, uint newProtect, out uint oldProtect);
                }
                """;

            // Keep the compiled hook beside the test binaries for the whole run; deleting it
            // between parallel tests would break children that are still loading it.
            string dir = Path.Combine(
                Path.GetDirectoryName(typeof(CliEndToEndWorkflowTests).Assembly.Location)!,
                "e2e-isolation-hook");
            Directory.CreateDirectory(dir);
            string sourcePath = Path.Combine(dir, "hook.cs");
            string outputPath = Path.Combine(dir, "GalForgeE2EIsolationHook.dll");
            File.WriteAllText(sourcePath, source, Utf8NoBom);

            string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            // csc.dll ships with the SDK, not the shared runtime; locate it via the dotnet root.
            string dotnetRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(runtimeDir)))!;
            string? cscPath = Directory.EnumerateDirectories(Path.Combine(dotnetRoot, "sdk"))
                .OrderByDescending(static d => d, StringComparer.OrdinalIgnoreCase)
                .Select(static d => Path.Combine(d, "Roslyn", "bincore", "csc.dll"))
                .FirstOrDefault(File.Exists);
            Assert.True(cscPath is not null, "Roslyn compiler (csc.dll) not found in the installed .NET SDKs.");

            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(cscPath!);
            psi.ArgumentList.Add("-nologo");
            psi.ArgumentList.Add("-target:library");
            psi.ArgumentList.Add("-optimize+");
            psi.ArgumentList.Add("-nullable:enable");
            psi.ArgumentList.Add($"-out:{outputPath}");
            psi.ArgumentList.Add($"-r:{Path.Combine(runtimeDir, "System.Private.CoreLib.dll")}");
            psi.ArgumentList.Add($"-r:{Path.Combine(runtimeDir, "System.Runtime.dll")}");
            psi.ArgumentList.Add($"-r:{Path.Combine(runtimeDir, "System.Runtime.InteropServices.dll")}");
            psi.ArgumentList.Add(sourcePath);
            using var proc = Process.Start(psi)!;
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0 && File.Exists(outputPath),
                $"Failed to compile the Windows user-data isolation hook: {stdout} {stderr}");
            return outputPath;
        }
    }
}