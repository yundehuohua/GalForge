using System.Buffers.Binary;
using System.Diagnostics;
using GalForge.Application;
using VGAudio.Codecs.CriHca;
using VGAudio.Containers.Hca;
using VGAudio.Formats.Pcm16;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;

namespace GalForge.Integration.Tests;

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute(
        bool requireNativeProbe = false,
        bool requireNativeProxy = false,
        bool requireNativeX86Probe = false,
        bool requireCharmap = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows-only integration test.";
        }
        else if (!File.Exists(Path.Combine(Environment.SystemDirectory, "waitfor.exe")))
        {
            Skip = "waitfor.exe is not available on this system.";
        }
        else if (requireNativeProbe && !NativeProbeAssets.HasEmbeddedPayload)
        {
            Skip = "Optional native x64 probe binary is not built in this source-only checkout (run scripts/build-native-probe.ps1).";
        }
        else if (requireNativeProxy && (!NativeProbeAssets.HasEmbeddedPayload || !NativeProbeAssets.HasEmbeddedProxyDll("version.dll", x86: false)))
        {
            Skip = "Optional native x64 proxy DLLs are not built in this source-only checkout (run scripts/build-native-probe.ps1 and scripts/build-proxy-dlls.py).";
        }
        else if (requireNativeX86Probe && (!NativeProbeAssets.HasEmbeddedX86Payload || !NativeProbeAssets.HasEmbeddedInjector32 || !NativeProbeAssets.HasEmbeddedProxyDll("glu32.dll", x86: true)))
        {
            Skip = "Optional native x86 probe/injector/proxy binaries are not built in this source-only checkout (run scripts/build-native-probe.ps1 and scripts/build-proxy-dlls.py).";
        }
        else if (requireCharmap && !File.Exists(Path.Combine(Environment.SystemDirectory, "charmap.exe")))
        {
            Skip = "charmap.exe is not available on this system.";
        }
    }
}

public sealed class RuntimeKeyExtractorTests
{
    [Theory]
    [InlineData("archive.siglus.pck", true)]
    [InlineData("archive.catsystem2.int", true)]
    [InlineData("media.rpgmaker", true)]
    [InlineData("archive.xp3", true)]
    [InlineData("archive.lucifen.lpk", true)]
    [InlineData("audio.cri.hca", true)]
    [InlineData("archive.godot.pck", false)]
    [InlineData("archive.unknown", false)]
    public void RuntimeCandidateValidatorCoverageIsExplicit(string formatId, bool expected) =>
        Assert.Equal(expected, RuntimeKeyExtractor.HasRuntimeCandidateValidator(formatId));

    [Fact]
    public void SiglusRawKeyBufferScanFindsAligned16ByteKey()
    {
        byte[] key =
        [
            0x10, 0x32, 0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE,
            0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF
        ];
        byte[] plain = BuildSiglusPlainChunk();
        byte[] encrypted = new byte[plain.Length];
        for (int i = 0; i < plain.Length; i++)
            encrypted[i] = (byte)(plain[i] ^ SiglusCrypto.EasyTable[i & 255] ^ key[i % key.Length]);
        var sample = new SiglusSceneKeyValidator.Sample(encrypted, encrypted.Length);

        byte[] buffer = new byte[160];
        key.CopyTo(buffer, 72);
        var hits = RuntimeKeyExtractor.ScanBufferForSiglusRawKeys(buffer, sample);

        var hit = Assert.Single(hits);
        Assert.Equal(Convert.ToHexString(key), hit.Value);
        Assert.True(hit.Verified);
        Assert.Contains("LZSS", hit.Evidence);
    }

    [WindowsFact(requireNativeProbe: true)]
    public async Task ExtractAsyncAutoModeInjectsBuiltInProbeDll()
    {
        Assert.True(NativeProbeAssets.HasEmbeddedPayload);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-probe-inject-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string waitfor = CreateUniqueWaitfor(tmpDir);
        string token = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var request = new RuntimeKeyExtractionRequest(
            tmpDir,
            waitfor,
            ArchivePath: null,
            "archive.siglus.pck",
            "siglus_key",
            "SiglusEngine",
            Arguments: $"/t 20 {token}",
            StartupDelayMilliseconds: 700,
            MaxScanBytes: 128L * 1024 * 1024,
            Mode: RuntimeKeyExtractionMode.DllInjection);

        try
        {
            var result = await new RuntimeKeyExtractor().ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal("dll-injection", result.Value.Strategy);
            Assert.True(result.Value.ProcessId > 0);
        }
        finally
        {
            TerminateProcessesRunning(waitfor);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [WindowsFact(requireNativeProxy: true)]
    public async Task ExtractAsyncAutoModeUsesProxyDllForLaunchTimeImports()
    {
        Assert.True(NativeProbeAssets.HasEmbeddedPayload);
        Assert.True(NativeProbeAssets.HasEmbeddedProxyDll("version.dll", x86: false));
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-proxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string waitfor = CreateUniqueWaitfor(tmpDir);
        string token = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var request = new RuntimeKeyExtractionRequest(
            tmpDir,
            waitfor,
            ArchivePath: null,
            "archive.siglus.pck",
            "siglus_key",
            "SiglusEngine",
            Arguments: $"/t 20 {token}",
            StartupDelayMilliseconds: 700,
            MaxScanBytes: 128L * 1024 * 1024,
            Mode: RuntimeKeyExtractionMode.Auto);

        try
        {
            var result = await new RuntimeKeyExtractor().ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal("proxy-dll", result.Value.Strategy);
            Assert.Contains(result.Value.Diagnostics, line => line.Contains("version.dll", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TerminateProcessesRunning(waitfor);
            string proxyPath = Path.Combine(tmpDir, "version.dll");
            for (int attempt = 0; attempt < 30 && File.Exists(proxyPath); attempt++)
                Thread.Sleep(100);
            Assert.False(File.Exists(proxyPath), "The staged proxy should be removed after the test process exits.");
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [WindowsFact(requireNativeProxy: true, requireCharmap: true)]
    public void ProxyTargetResolverHandlesLauncherArguments()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-proxy-target-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string launcher = Path.Combine(tmpDir, "launcher.exe");
        string child = Path.Combine(tmpDir, "game-waitfor.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "charmap.exe"), launcher);
        File.Copy(Path.Combine(Environment.SystemDirectory, "waitfor.exe"), child);
        try
        {
            bool resolved = ProxyDllStaging.TryResolveTarget(
                launcher,
                "game-waitfor.exe",
                tmpDir,
                out ProxyTargetSelection? target,
                out string? error);
            Assert.True(resolved, error);
            Assert.NotNull(target);
            Assert.True(target.ViaLauncher);
            Assert.Equal(child, target.ExecutablePath, ignoreCase: true);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [WindowsFact(requireNativeX86Probe: true)]
    public async Task ExtractAsyncAutoModeInjectsBuiltInX86ProbeDll()
    {
        Assert.True(NativeProbeAssets.HasEmbeddedX86Payload);
        Assert.True(NativeProbeAssets.HasEmbeddedInjector32);
        Assert.True(NativeProbeAssets.HasEmbeddedProxyDll("glu32.dll", x86: true));
        string cmd = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "cmd.exe");
        Assert.True(File.Exists(cmd), "SysWOW64 cmd.exe is required for the x86 injection test.");
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-probe-x86-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var request = new RuntimeKeyExtractionRequest(
            tmpDir,
            cmd,
            ArchivePath: null,
            "archive.siglus.pck",
            "siglus_key",
            "SiglusEngine",
            Arguments: "/c ping -n 12 127.0.0.1 > nul",
            StartupDelayMilliseconds: 1500,
            MaxScanBytes: 32L * 1024 * 1024,
            Mode: RuntimeKeyExtractionMode.Auto);

        int processId = 0;
        try
        {
            var result = await new RuntimeKeyExtractor().ExtractAsync(request, new OperationContext());
            if (result.IsSuccess) processId = result.Value.ProcessId;
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal("dll-injection", result.Value.Strategy);
        }
        finally
        {
            if (processId > 0)
            {
                try
                {
                    var process = Process.GetProcessById(processId);
                    process.Kill();
                    process.WaitForExit(5000);
                }
                catch (ArgumentException)
                {
                }
            }
            try
            {
                if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            }
            catch (IOException)
            {
                // The killed process may still be releasing its working directory.
            }
        }
    }

    [WindowsFact]
    public async Task ExtractAsyncLaunchesGameProcessAndFindsValidatedCatSystem2Passphrase()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-runtime-key-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string waitfor = CreateUniqueWaitfor(tmpDir);
        string passphrase = Guid.NewGuid().ToString("N").ToUpperInvariant();
        string archivePath = Path.Combine(tmpDir, "test.int");
        await File.WriteAllBytesAsync(archivePath, KifArchiveFixture.Build(passphrase));

        var request = new RuntimeKeyExtractionRequest(
            tmpDir,
            waitfor,
            archivePath,
            "archive.catsystem2.int",
            "v_code2",
            "CatSystem2",
            Arguments: $"/t 20 {passphrase}",
            StartupDelayMilliseconds: 700,
            MaxScanBytes: 256L * 1024 * 1024);

        try
        {
            var extractor = new RuntimeKeyExtractor();
            var result = await extractor.ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            var report = result.Value;
            Assert.False(report.AttachedToExistingProcess);
            Assert.Contains(report.Candidates, c =>
                c.Verified &&
                string.Equals(c.Value, passphrase, StringComparison.Ordinal) &&
                c.Evidence.Contains("CatSystem2", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(passphrase, string.Join('\n', report.Diagnostics), StringComparison.Ordinal);
        }
        finally
        {
            TerminateProcessesRunning(waitfor);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [WindowsFact]
    public async Task ExtractAsyncFindsUnvalidatedHexCandidateWhenNoArchiveIsSupplied()
    {
        string token = Guid.NewGuid().ToString("N").ToUpperInvariant();
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-runtime-hex-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string waitfor = CreateUniqueWaitfor(tmpDir);
        var request = new RuntimeKeyExtractionRequest(
            tmpDir,
            waitfor,
            ArchivePath: null,
            "archive.siglus.pck",
            "siglus_key",
            "SiglusEngine",
            Arguments: $"/t 20 {token}",
            StartupDelayMilliseconds: 700,
            MaxScanBytes: 256L * 1024 * 1024);

        try
        {
            var extractor = new RuntimeKeyExtractor();
            var result = await extractor.ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            var report = result.Value;
            Assert.False(report.AttachedToExistingProcess);
            var candidate = Assert.Single(report.Candidates, c =>
                string.Equals(c.Value, token, StringComparison.OrdinalIgnoreCase));
            Assert.False(candidate.Verified);
            Assert.Contains("未验证", candidate.Evidence, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TerminateProcessesRunning(waitfor);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [WindowsFact]
    public async Task ExtractAsyncValidatesSiglusHexKeyAgainstPckLzssChunk()
    {
        byte[] key = Guid.NewGuid().ToByteArray();
        byte[] plain = BuildSiglusPlainChunk();
        byte[] encrypted = new byte[plain.Length];
        for (int i = 0; i < plain.Length; i++)
            encrypted[i] = (byte)(plain[i] ^ SiglusCrypto.EasyTable[i & 255] ^ key[i % key.Length]);
        byte[] pck =
        [
            .. BitConverter.GetBytes(92), .. new byte[48],
            .. BitConverter.GetBytes(92), .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(100), .. BitConverter.GetBytes(1),
            .. BitConverter.GetBytes(102), .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(110), .. BitConverter.GetBytes(1),
            .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(0),
            .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(1), 97, 0,
            .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(encrypted.Length), .. encrypted
        ];

        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-runtime-siglus-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string waitfor = CreateUniqueWaitfor(tmpDir);
        string archivePath = Path.Combine(tmpDir, "Scene.pck");
        await File.WriteAllBytesAsync(archivePath, pck);
        string hexKey = Convert.ToHexString(key);

        var request = new RuntimeKeyExtractionRequest(
            tmpDir,
            waitfor,
            archivePath,
            "archive.siglus.pck",
            "siglus_key",
            "SiglusEngine",
            Arguments: $"/t 20 {hexKey}",
            StartupDelayMilliseconds: 700,
            MaxScanBytes: 256L * 1024 * 1024);

        try
        {
            var extractor = new RuntimeKeyExtractor();
            var result = await extractor.ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            var report = result.Value;
            Assert.False(report.AttachedToExistingProcess);
            Assert.Contains(report.Candidates, c =>
                c.Verified &&
                string.Equals(c.Value, hexKey, StringComparison.OrdinalIgnoreCase) &&
                c.Evidence.Contains("LZSS", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TerminateProcessesRunning(waitfor);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [WindowsFact]
    public async Task ExtractAsyncFindsAkabeiSeedFromNumericProcessMemory()
    {
        const uint seed = 0x12345678u;
        byte[] plain =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            .. System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("akabei-seed-test-", 160)))
        ];
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] encrypted = (byte[])plain.Clone();
        Xp3CryptoScheme.CreateSeed("akabei", seed).Apply(encrypted, checksum);
        byte[] archive = BuildProtectedXp3("image.png", plain.Length, encrypted, checksum);

        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-runtime-akabei-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string waitfor = CreateUniqueWaitfor(tmpDir);
        string archivePath = Path.Combine(tmpDir, "data.xp3");
        await File.WriteAllBytesAsync(archivePath, archive);
        var request = new RuntimeKeyExtractionRequest(
            tmpDir,
            waitfor,
            archivePath,
            "archive.xp3",
            "xp3_xor_key",
            "Kirikiri",
            Arguments: $"/t 20 {seed}",
            StartupDelayMilliseconds: 700,
            MaxScanBytes: 256L * 1024 * 1024,
            Mode: RuntimeKeyExtractionMode.MemoryScan);

        try
        {
            var result = await new RuntimeKeyExtractor().ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal("memory-scan", result.Value.Strategy);
            Assert.Contains(result.Value.Candidates, candidate =>
                candidate.Verified &&
                candidate.Confidence >= RuntimeKeyCandidate.StrongVerificationThreshold &&
                candidate.Value.Contains("\"profile\":\"akabei\"", StringComparison.Ordinal) &&
                candidate.Value.Contains("\"seed\":\"0x12345678\"", StringComparison.Ordinal));
        }
        finally
        {
            TerminateProcessesRunning(waitfor);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("qword")]
    [InlineData("swapped")]
    [InlineData("unaligned4")]
    [InlineData("utf16odd")]
    [InlineData("hex14")]
    public async Task ExtractAsyncOfflineRecoversHcaType56KeyFromExecutableOrConfig(string storage)
    {
        ulong key = storage == "hex14" ? 0x00A1B2C3D4E5F607UL : 0x1122334455667788UL;
        byte[] hca = EncodeHca(1, key);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-hca-offline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string archivePath = Path.Combine(tmpDir, "sample.hca");
            await File.WriteAllBytesAsync(archivePath, hca);
            string exePath = Path.Combine(tmpDir, "game.exe");
            byte[] exe = new byte[0x400];
            for (int i = 0; i < exe.Length; i++) exe[i] = (byte)(i * 17 + 3);
            if (storage == "qword")
            {
                BinaryPrimitives.WriteUInt64LittleEndian(exe.AsSpan(0x180), key);
            }
            else if (storage == "swapped")
            {
                // Two 32-bit halves stored in the opposite order from a little-endian qword.
                BinaryPrimitives.WriteUInt32LittleEndian(exe.AsSpan(0x180), (uint)(key >> 32));
                BinaryPrimitives.WriteUInt32LittleEndian(exe.AsSpan(0x184), unchecked((uint)key));
            }
            else if (storage == "unaligned4")
            {
                BinaryPrimitives.WriteUInt64LittleEndian(exe.AsSpan(0x184), key);
            }
            else if (storage == "utf16odd")
            {
                byte[] textBytes = System.Text.Encoding.Unicode.GetBytes($"hca_key={key}");
                await File.WriteAllBytesAsync(Path.Combine(tmpDir, "config.txt"), [0x00, .. textBytes]);
            }
            else if (storage == "hex14")
            {
                await File.WriteAllTextAsync(Path.Combine(tmpDir, "config.txt"), $"audio_key={key:X14}\r\n");
            }
            await File.WriteAllBytesAsync(exePath, exe);

            var request = new RuntimeKeyExtractionRequest(
                tmpDir,
                exePath,
                archivePath,
                "audio.cri.hca",
                "hca_key",
                "CRIWARE",
                Mode: RuntimeKeyExtractionMode.Offline);
            var result = await new RuntimeKeyExtractor().ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            var candidate = Assert.Single(result.Value.Candidates, c =>
                c.Verified && c.Value == CriHcaKeyValidator.FormatKeyCode(key));
            Assert.True(candidate.Confidence >= 0.9);
            Assert.DoesNotContain($"{key:X}", string.Join('\n', result.Value.Diagnostics), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [WindowsFact]
    public async Task ExtractAsyncOfflineRecoversHcaKeyFromKnownPublicTable()
    {
        const ulong known = 0x4C8UL;
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-hca-known-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string archivePath = Path.Combine(tmpDir, "sample.hca");
            await File.WriteAllBytesAsync(archivePath, EncodeHca(1, known));
            var request = new RuntimeKeyExtractionRequest(
                tmpDir,
                Path.Combine(tmpDir, "missing.exe"),
                archivePath,
                "audio.cri.hca",
                "hca_key",
                "CRIWARE",
                Mode: RuntimeKeyExtractionMode.Offline);
            var result = await new RuntimeKeyExtractor().ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Contains(result.Value.Candidates, c =>
                c.Verified && c.Value == CriHcaKeyValidator.FormatKeyCode(known));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [WindowsFact]
    public async Task ExtractAsyncMemoryScanFindsHcaKeyFromWideNumericProcessArgument()
    {
        const ulong key = 0x1122334455667788UL;
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-hca-memory-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string archivePath = Path.Combine(tmpDir, "sample.hca");
        await File.WriteAllBytesAsync(archivePath, EncodeHca(2, key));
        string waitfor = CreateUniqueWaitfor(tmpDir);
        string decimalKey = key.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var request = new RuntimeKeyExtractionRequest(
            tmpDir,
            waitfor,
            archivePath,
            "audio.cri.hca",
            "hca_key",
            "CRIWARE",
            Arguments: $"/t 20 {decimalKey}",
            StartupDelayMilliseconds: 700,
            MaxScanBytes: 128L * 1024 * 1024,
            Mode: RuntimeKeyExtractionMode.MemoryScan);

        try
        {
            var result = await new RuntimeKeyExtractor().ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Contains(result.Value.Candidates, c =>
                c.Verified && c.Value == CriHcaKeyValidator.FormatKeyCode(key));
            Assert.DoesNotContain(decimalKey, string.Join('\n', result.Value.Diagnostics), StringComparison.Ordinal);
        }
        finally
        {
            TerminateProcessesRunning(waitfor);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static byte[] EncodeHca(int channels, ulong key)
    {
        short[][] input = new short[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            input[ch] = new short[2687];
            input[ch][137 + ch * 313] = 20000;
            input[ch][1847 + ch * 127] = -15000;
        }
        byte[] data = new HcaWriter().GetFile(new Pcm16Format(input, 44100), new HcaConfiguration());
        int headerSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        int frameSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(28));
        int ciph = data.AsSpan(0, headerSize).IndexOf("ciph"u8);
        Assert.True(ciph > 0);
        data[ciph + 5] = 56;
        SetCrc(data.AsSpan(0, headerSize));
        byte[] table = new CriHcaKey(key).EncryptionTable;
        for (int p = headerSize; p < data.Length; p += frameSize)
        {
            var frame = data.AsSpan(p, frameSize);
            for (int i = 0; i < frame.Length - 2; i++) frame[i] = table[frame[i]];
            SetCrc(frame);
        }
        return data;

        static void SetCrc(Span<byte> bytes) =>
            BinaryPrimitives.WriteUInt16BigEndian(bytes[^2..], CriHcaAudioDecoder.ComputeChecksum(bytes[..^2]));
    }

    private static string CreateUniqueWaitfor(string tmpDir)
    {
        string source = Path.Combine(Environment.SystemDirectory, "waitfor.exe");
        string copy = Path.Combine(tmpDir, $"galforge-waitfor-{Guid.NewGuid():N}.exe");
        File.Copy(source, copy);
        return copy;
    }

    private static void TerminateProcessesRunning(string executablePath)
    {
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return; }

        string fullPath = Path.GetFullPath(executablePath);
        foreach (var process in processes)
        {
            try
            {
                if (!process.HasExited &&
                    process.MainModule?.FileName is { } runningPath &&
                    string.Equals(Path.GetFullPath(runningPath), fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill();
                    process.WaitForExit(3000);
                }
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static byte[] BuildSiglusPlainChunk()
    {
        byte[] scene = new byte[132];
        BitConverter.GetBytes(132).CopyTo(scene, 0);
        BitConverter.GetBytes(132).CopyTo(scene, 4);
        BitConverter.GetBytes(0).CopyTo(scene, 8);
        BitConverter.GetBytes(132).CopyTo(scene, 12);
        BitConverter.GetBytes(0).CopyTo(scene, 16);
        BitConverter.GetBytes(132).CopyTo(scene, 20);
        BitConverter.GetBytes(0).CopyTo(scene, 24);

        var data = new List<byte>();
        data.AddRange(BitConverter.GetBytes(8 + 17 * 9));
        data.AddRange(BitConverter.GetBytes(scene.Length));
        for (int i = 0; i < scene.Length; i += 8)
        {
            data.Add(0xFF);
            for (int j = 0; j < 8; j++)
                data.Add(i + j < scene.Length ? scene[i + j] : (byte)0);
        }
        return data.ToArray();
    }

    private static byte[] BuildProtectedXp3(string name, int rawSize, byte[] encrypted, uint checksum)
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. System.Text.Encoding.ASCII.GetBytes(tag), .. BitConverter.GetBytes((long)data.Length), .. data];
        byte[] info =
        [
            .. BitConverter.GetBytes(0x80000000u),
            .. BitConverter.GetBytes((long)rawSize),
            .. BitConverter.GetBytes((long)encrypted.Length),
            .. BitConverter.GetBytes((ushort)name.Length),
            .. System.Text.Encoding.Unicode.GetBytes(name)
        ];
        byte[] segment =
        [
            .. BitConverter.GetBytes(0u),
            .. BitConverter.GetBytes(19L),
            .. BitConverter.GetBytes((long)rawSize),
            .. BitConverter.GetBytes((long)encrypted.Length)
        ];
        byte[] file = Chunk("File",
        [
            .. Chunk("info", info),
            .. Chunk("segm", segment),
            .. Chunk("adlr", BitConverter.GetBytes(checksum))
        ]);
        return
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. BitConverter.GetBytes(19L + encrypted.Length),
            .. encrypted,
            0,
            .. BitConverter.GetBytes((long)file.Length),
            .. file
        ];
    }
}

internal static class KifArchiveFixture
{
    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    public static byte[] Build(string key, int entryCount = 12)
    {
        int count = entryCount + 1;
        long tocLength = count * 72L;
        long dataStart = 8 + tocLength;
        byte[] payload = "ABCDEFGHI"u8.ToArray();
        byte[] file = new byte[dataStart + payload.Length];
        "KIF\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)count);
        "__key__.dat\0"u8.CopyTo(file.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(8 + 64), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(8 + 68), 42);
        payload.CopyTo(file.AsSpan((int)dataStart));

        uint seed = ComputeSeed(key);
        var cipher = new KifBlowfish(FirstRandom(42));
        for (int i = 1; i <= entryCount; i++)
        {
            int p = 8 + i * 72;
            byte[] name = EncodeName($"img{i:D3}.png", i, seed);
            name.CopyTo(file.AsSpan(p));
            byte[] block = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(0), (uint)dataStart);
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4), (uint)payload.Length);
            cipher.Encrypt(block);
            uint encPos = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(0));
            uint encLen = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 64), unchecked(encPos - (uint)i));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 68), encLen);
        }
        return file;
    }

    private static byte[] EncodeName(string plain, int index, uint seed)
    {
        byte[] name = new byte[64];
        System.Text.Encoding.ASCII.GetBytes(plain).CopyTo(name, 0);
        uint r = FirstRandom(unchecked(seed + (uint)index));
        int shift = (byte)(r + (r >> 8) + (r >> 16) + (r >> 24));
        for (int j = 0; j < name.Length; j++)
        {
            int p = Letters.IndexOf((char)name[j]);
            if (p >= 0)
            {
                int k = ((51 - p - shift - j) % 52 + 52) % 52;
                name[j] = (byte)Letters[k];
            }
        }
        return name;
    }

    private static uint ComputeSeed(string code)
    {
        uint seed = uint.MaxValue;
        foreach (char ch in code)
        {
            seed ^= (uint)ch << 24;
            for (int j = 0; j < 8; j++) seed = (seed << 1) ^ ((seed >> 31) * 0x04c11db7u);
            seed = ~seed;
        }
        return seed;
    }

    private static uint FirstRandom(uint seed)
    {
        uint Word()
        {
            uint hi = seed & 0xffff0000;
            seed = seed * 69069 + 1;
            uint value = hi | (seed >> 16);
            seed = seed * 69069 + 1;
            return value;
        }

        uint pair = (Word() & 0x80000000) | (Word() & 0x7fffffff);
        for (int i = 2; i < 397; i++) Word();
        uint x = Word() ^ (pair >> 1) ^ ((pair & 1) * 0x9908b0df);
        x ^= x >> 11;
        x ^= (x << 7) & 0x9d2c5680;
        x ^= (x << 15) & 0xefc60000;
        return x ^ (x >> 18);
    }
}
