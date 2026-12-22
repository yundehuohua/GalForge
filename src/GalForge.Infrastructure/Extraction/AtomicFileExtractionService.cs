using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Security;

namespace GalForge.Infrastructure.Extraction;

public sealed class AtomicFileExtractionService : IExtractionService
{
    public Result<string> ValidateDestinationPath(string outputRoot, string relativePath)
        => SafePathValidator.ResolveSafeFullPath(outputRoot, relativePath);

    public IReadOnlyList<string> DetectCollisions(string outputRoot, IEnumerable<string> relativePaths)
        => SafePathValidator.DetectCaseInsensitiveCollisions(relativePaths);

    public async ValueTask<Result<string>> WriteStreamAtomicAsync(
        string outputRoot,
        string relativePath,
        Stream source,
        OperationContext context,
        bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        context.CancellationToken.ThrowIfCancellationRequested();

        var pathResult = SafePathValidator.ResolveSafeFullPath(outputRoot, relativePath);
        if (!pathResult.IsSuccess)
        {
            return pathResult;
        }

        string destination = pathResult.Value;
        if (!overwrite && File.Exists(destination))
        {
            return Result<string>.Fail(
                DiagnosticCode.CollisionDetected,
                $"Destination file already exists and overwrite is disabled: {relativePath}",
                relativePath);
        }

        string? parentDir = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(parentDir))
        {
            return Result<string>.Fail(DiagnosticCode.PathValidationFailed, "Destination parent directory is invalid.", relativePath);
        }

        Directory.CreateDirectory(parentDir);

        // Re-check reparse points after directory creation.
        var recheck = SafePathValidator.ResolveSafeFullPath(outputRoot, relativePath);
        if (!recheck.IsSuccess)
        {
            return recheck;
        }

        string tempPath = Path.Combine(parentDir, $".galforge.{Guid.NewGuid():N}.tmp");
        try
        {
            long written = 0;
            byte[] buffer = new byte[81920];

            await using (var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(), context.CancellationToken).ConfigureAwait(false);
                    if (read == 0) break;

                    written = checked(written + read);
                    if (written > context.Limits.MaxExtractionBytes)
                    {
                        return Result<string>.Fail(
                            DiagnosticCode.ResourceLimitExceeded,
                            $"Output exceeds max extraction size limit ({context.Limits.MaxExtractionBytes} bytes).",
                            relativePath);
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), context.CancellationToken).ConfigureAwait(false);
                }

                await target.FlushAsync(context.CancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, destination, overwrite);
            tempPath = string.Empty;
            return Result<string>.Ok(destination);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<string>.Fail(DiagnosticCode.IoError, ex.Message, relativePath);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* Best-effort cleanup */ }
            }
        }
    }

    public async ValueTask<Result<string>> WriteBytesAtomicAsync(
        string outputRoot,
        string relativePath,
        ReadOnlyMemory<byte> data,
        OperationContext context,
        bool overwrite = true)
    {
        if (data.Length > context.Limits.MaxExtractionBytes)
        {
            return Result<string>.Fail(
                DiagnosticCode.ResourceLimitExceeded,
                $"Output exceeds max extraction size limit ({context.Limits.MaxExtractionBytes} bytes).",
                relativePath);
        }

        await using var ms = new MemoryStream(data.ToArray(), writable: false);
        return await WriteStreamAtomicAsync(outputRoot, relativePath, ms, context, overwrite).ConfigureAwait(false);
    }
}
