using System.Diagnostics;
using System.Text;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;

namespace GalForge.Infrastructure.Tools;

/// <summary>
/// Disabled-by-default external CLI converter runner with explicit opt-in, tokenized ArgumentList
/// substitution (no shell/command-line splitting injection), timeout bounds, and continuously drained
/// bounded stdout/stderr capture.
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
        if (inputFull.Any(char.IsControl) || fullOutputDir.Any(char.IsControl))
        {
            return Result<ExternalToolExecutionResult>.Fail(
                DiagnosticCode.PathValidationFailed,
                "Input or output path contains control characters unsafe for external process execution.");
        }

        string outputFile = Path.Combine(fullOutputDir, Path.GetFileNameWithoutExtension(inputFull) + ".wav");
        string template = string.IsNullOrWhiteSpace(config.ArgumentsTemplate)
            ? "{input} -o {output_dir}"
            : config.ArgumentsTemplate;

        var tokens = TokenizeArguments(template);
        if (tokens.Count == 0)
        {
            return Result<ExternalToolExecutionResult>.Fail(DiagnosticCode.ExternalToolFailed, "Arguments template produced no arguments.", config.ToolId);
        }

        var psi = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(config.ExecutablePath),
            WorkingDirectory = fullOutputDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (string token in tokens)
        {
            string substituted = token
                .Replace("{input}", inputFull, StringComparison.Ordinal)
                .Replace("{output_dir}", fullOutputDir, StringComparison.Ordinal)
                .Replace("{output_file}", outputFile, StringComparison.Ordinal);
            psi.ArgumentList.Add(substituted);
        }

        var beforeFiles = new HashSet<string>(Directory.EnumerateFiles(fullOutputDir), StringComparer.OrdinalIgnoreCase);
        using var process = new Process { StartInfo = psi };

        int timeoutSec = Math.Clamp(config.TimeoutSeconds, 1, 600);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        string stdoutText;
        string stderrText;
        try
        {
            if (!process.Start())
            {
                return Result<ExternalToolExecutionResult>.Fail(DiagnosticCode.ExternalToolFailed, "Failed to start external tool.", config.ToolId);
            }

            Task<string> outTask = ReadBoundedDrainAsync(process.StandardOutput, MaxCapturedChars, timeoutCts.Token);
            Task<string> errTask = ReadBoundedDrainAsync(process.StandardError, MaxCapturedChars, timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            stdoutText = await outTask.ConfigureAwait(false);
            stderrText = await errTask.ConfigureAwait(false);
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
            TryKill(process);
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
                stderrText);
        }

        return Result<ExternalToolExecutionResult>.Ok(
            new ExternalToolExecutionResult(process.ExitCode, stdoutText, stderrText, createdFiles));
    }

    internal static List<string> TokenizeArguments(string template)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        bool tokenStarted = false;

        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                tokenStarted = true;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (tokenStarted)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    tokenStarted = false;
                }
                continue;
            }

            current.Append(c);
            tokenStarted = true;
        }

        if (tokenStarted)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static async Task<string> ReadBoundedDrainAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        const string suffix = "...[truncated]";
        var captured = new StringBuilder(Math.Min(maxChars, 4096));
        char[] buffer = new char[4096];
        bool truncated = false;

        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0) break;

            if (!truncated)
            {
                int remaining = maxChars - captured.Length;
                if (read <= remaining)
                {
                    captured.Append(buffer, 0, read);
                }
                else
                {
                    if (remaining > 0)
                    {
                        captured.Append(buffer, 0, remaining);
                    }
                    truncated = true;
                }
            }
        }

        if (truncated)
        {
            if (maxChars >= suffix.Length)
            {
                int keep = maxChars - suffix.Length;
                if (captured.Length > keep)
                {
                    captured.Length = keep;
                }
                captured.Append(suffix);
            }
            else
            {
                captured.Length = Math.Min(captured.Length, maxChars);
            }
        }

        return captured.ToString();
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
