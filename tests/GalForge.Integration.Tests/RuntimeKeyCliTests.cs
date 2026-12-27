using System.Diagnostics;
using System.Text.Json;

namespace GalForge.Integration.Tests;

public sealed class RuntimeKeyCliTests
{
    [Fact]
    public void CliArgsRejectsMissingValuesAndUnknownOptions()
    {
        var missing = CliArgs.Parse(["--exe"]);
        Assert.Contains(missing.Errors, error => error.Contains("--exe", StringComparison.Ordinal));

        var unknown = CliArgs.Parse(["--not-a-real-option"]);
        Assert.Contains(unknown.Errors, error => error.Contains("Unknown option", StringComparison.Ordinal));

        var badInt = CliArgs.Parse(["--delay", "abc"]);
        Assert.Contains(badInt.Errors, error => error.Contains("integer", StringComparison.Ordinal));

        var valid = CliArgs.Parse(["--exe", "game.exe", "--delay", "5", "--show-secret", "folder"]);
        Assert.Empty(valid.Errors);
        Assert.Equal("game.exe", valid.Exe);
        Assert.Equal(5, valid.DelaySeconds);
        Assert.True(valid.ShowSecret);
        Assert.Equal(["folder"], valid.Positionals);

        var injected = CliArgs.Parse(["--mode", "inject", "--probe-dll", "probe.dll", "folder"]);
        Assert.Empty(injected.Errors);
        Assert.Equal("inject", injected.RuntimeMode);
        Assert.Equal("probe.dll", injected.ProbeDll);

        var proxy = CliArgs.Parse(["--mode", "proxy", "--args", "game.exe --windowed", "folder"]);
        Assert.Empty(proxy.Errors);
        Assert.Equal("proxy", proxy.RuntimeMode);
        Assert.Equal("game.exe --windowed", proxy.Arguments);
    }

    [Fact]
    public async Task RuntimeKeyRequiresExplicitExeAndRejectsUnknownArguments()
    {
        string cliDll = CliDllPath();
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-cli-args-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var missingExe = await RunCliAsync(
                cliDll,
                "runtime-key",
                tempDir,
                "--format",
                "archive.siglus.pck",
                "--key-name",
                "siglus_key");
            Assert.Equal(2, missingExe.ExitCode);
            Assert.Contains("--exe", missingExe.StdErr, StringComparison.Ordinal);

            string executable = Path.Combine(tempDir, "game.exe");
            await File.WriteAllBytesAsync(executable, []);

            var trailingExe = await RunCliAsync(cliDll, "runtime-key", tempDir, "--exe");
            Assert.Equal(2, trailingExe.ExitCode);
            Assert.Contains("requires a value", trailingExe.StdErr, StringComparison.Ordinal);

            var unknown = await RunCliAsync(
                cliDll,
                "runtime-key",
                tempDir,
                "--exe",
                executable,
                "--format",
                "archive.siglus.pck",
                "--key-name",
                "siglus_key",
                "--unknown-option");
            Assert.Equal(2, unknown.ExitCode);
            Assert.Contains("Unknown option", unknown.StdErr, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [WindowsFact]
    public async Task RuntimeKeyJsonMasksCandidatesUnlessShowSecretIsPassed()
    {
        string token = Guid.NewGuid().ToString("N").ToUpperInvariant();
        string cliDll = CliDllPath();
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-cli-key-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string waitfor = Path.Combine(tempDir, $"galforge-waitfor-{Guid.NewGuid():N}.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "waitfor.exe"), waitfor);

        var startInfo = new ProcessStartInfo(waitfor)
        {
            WorkingDirectory = tempDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/t");
        startInfo.ArgumentList.Add("30");
        startInfo.ArgumentList.Add(token);

        using var process = Process.Start(startInfo)!;
        try
        {
            await Task.Delay(400);

            var maskedRun = await RunCliAsync(
                cliDll,
                "runtime-key",
                tempDir,
                "--exe",
                waitfor,
                "--format",
                "archive.siglus.pck",
                "--key-name",
                "siglus_key",
                "--delay",
                "0",
                "--json");
            Assert.Equal(3, maskedRun.ExitCode);
            Assert.DoesNotContain(token, maskedRun.StdOut, StringComparison.OrdinalIgnoreCase);
            using (var doc = JsonDocument.Parse(maskedRun.StdOut))
            {
                var root = doc.RootElement;
                Assert.False(root.GetProperty("ok").GetBoolean());
                Assert.False(root.GetProperty("verified").GetBoolean());
                Assert.True(root.GetProperty("attachedToExistingProcess").GetBoolean());
                var candidates = root.GetProperty("candidates").EnumerateArray().ToArray();
                Assert.NotEmpty(candidates);
                Assert.All(candidates, candidate => Assert.False(candidate.TryGetProperty("value", out _)));
                string expectedMasked = $"{token[..4]}…{token[^4..]}";
                Assert.Contains(candidates, candidate =>
                    string.Equals(candidate.GetProperty("maskedValue").GetString(), expectedMasked, StringComparison.Ordinal));
            }

            var revealedRun = await RunCliAsync(
                cliDll,
                "runtime-key",
                tempDir,
                "--exe",
                waitfor,
                "--format",
                "archive.siglus.pck",
                "--key-name",
                "siglus_key",
                "--delay",
                "0",
                "--show-secret",
                "--json");
            Assert.Equal(3, revealedRun.ExitCode);
            using (var doc = JsonDocument.Parse(revealedRun.StdOut))
            {
                var candidates = doc.RootElement.GetProperty("candidates").EnumerateArray().ToArray();
                Assert.All(candidates, candidate => Assert.True(candidate.TryGetProperty("value", out _)));
                string expectedMasked = $"{token[..4]}…{token[^4..]}";
                var target = Assert.Single(candidates, candidate =>
                    string.Equals(candidate.GetProperty("maskedValue").GetString(), expectedMasked, StringComparison.Ordinal));
                Assert.Equal(token, target.GetProperty("value").GetString());
            }
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(3000);
                }
            }
            catch
            {
            }
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string CliDllPath()
    {
        string cliDll = Path.Combine(
            Path.GetDirectoryName(typeof(RuntimeKeyCliTests).Assembly.Location)!,
            "galforge.dll");
        Assert.True(File.Exists(cliDll), $"CLI binary not found: {cliDll}");
        return cliDll;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(
        string cliDll,
        params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)!;
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }
}
