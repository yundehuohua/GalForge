using System.Diagnostics;
using System.Text;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;

namespace GalForge.Infrastructure.Tools;

/// <summary>
/// Disabled-by-default external CLI converter runner with explicit opt-in, timeout bounds,
/// and strict output capture limits. Never executes tools unless the user explicitly enables them.
/// </summary>
public sealed class ExternalToolRunner : IExternalToolRunner
{
    private const int MaxCapturedChars = 64 * 1024;

    public async ValueTask<Result<ExternalToolExecutionResult>> RunAsync(
        ExternalToolConfig config,
        string inputPath,
        string outputDirectory,
        OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(config);
        context.CancellationToken.ThrowIfCancellationRequested();

        if (!config.Enabled)
        {
            return Result<ExternalToolExecutionResult>.Fail(
                DiagnosticCode.ExternalToolDisabled,
                $"External tool '{config.DisplayName}' is disabled. Enable it explicitly in External Tools settings.",
                config.ToolId);
        }

        if (string.IsNullOrWhiteSpace(config.ExecutablePath) || !File.Exists(config.ExecutablePath))
        {
            return Result<ExternalToolExecutionResult>.Fail(
                DiagnosticCode.ExternalToolFailed,
                $"Configured executable does not exist: {config.ExecutablePath}",
                config.ToolId);
        }

        if (!File.Exists(inputPath))
        {
            return Result<ExternalToolExecutionResult>.Fail(DiagnosticCode.IoError, $"Input file not found: {inputPath}", inputPath);
        }

        string fullOutputDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullOutputDir);

        string inputFull = Path.GetFullPath(inputPath);
        string template = string.IsNullOrWhiteSpace(config.ArgumentsTemplate)
            ? "\"{input}\" -o \"{output_dir}\""
            : config.ArgumentsTemplate;

        // Parse simple token placeholders safely into ArgumentList when possible? Use direct ProcessStartInfo.Arguments
        // with strictly quoted paths (rejecting embedded quotes/control chars in input/output paths).
        if (inputFull.Contains('"') || fullOutputDir.Contains('"') ||
            inputFull.Any(char.IsControl) || fullOutputDir.Any(char.IsControl))
        {
            return Result<ExternalToolExecutionResult>.Fail(
                DiagnosticCode.PathValidationFailed,
                "Input or output path contains characters unsafe for external process execution.");
        }

        string outputFile = Path.Combine(fullOutputDir, Path.GetFileNameWithoutExtension(inputFull) + ".wav");
        string args = template
            .Replace("{input}", inputFull, StringComparison.Ordinal)
            .Replace("{output_dir}", fullOutputDir, StringComparison.Ordinal)
            .Replace("{output_file}", outputFile, StringComparison.Ordinal);

        var psi = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(config.ExecutablePath),
            Arguments = args,
            WorkingDirectory = fullOutputDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var beforeFiles = new HashSet<string>(Directory.EnumerateFiles(fullOutputDir), StringComparer.OrdinalIgnoreCase);

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => AppendBounded(stdout, e.Data);
        process.ErrorDataReceived += (_, e) => AppendBounded(stderr, e.Data);

        int timeoutSec = Math.Clamp(config.TimeoutSeconds, 1, 600);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            if (!process.Start())
            {
                return Result<ExternalToolExecutionResult>.Fail(DiagnosticCode.ExternalToolFailed, "Failed to start external tool.", config.ToolId);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            return Result<ExternalToolExecutionResult>.Fail(
                DiagnosticCode.ExternalToolFailed,
                $"External tool timed out after {timeoutSec}s.",
                config.ToolId);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        catch (Exception ex)
        {
            return Result<ExternalToolExecutionResult>.Fail(DiagnosticCode.ExternalToolFailed, ex.Message, config.ToolId);
        }

        string[] createdFiles = Directory.EnumerateFiles(fullOutputDir)
            .Where(f => !beforeFiles.Contains(f))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (process.ExitCode != 0)
        {
            return Result<ExternalToolExecutionResult>.Fail(
                DiagnosticCode.ExternalToolFailed,
                $"External tool exited with code {process.ExitCode}.",
                config.ToolId,
                stderr.ToString());
        }

        return Result<ExternalToolExecutionResult>.Ok(
            new ExternalToolExecutionResult(process.ExitCode, stdout.ToString(), stderr.ToString(), createdFiles));
    }

    private static void AppendBounded(StringBuilder sb, string? line)
    {
        if (line is null) return;
        lock (sb)
        {
            if (sb.Length < MaxCapturedChars)
            {
                sb.AppendLine(line);
            }
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch { }
    }
}
