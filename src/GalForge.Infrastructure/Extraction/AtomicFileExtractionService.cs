using System.Buffers;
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

    public ValueTask<Result<string>> WriteStreamAtomicAsync(
        string outputRoot,
        string relativePath,
        Stream source,
        OperationContext context,
        bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        return WriteAtomicAsync(outputRoot, relativePath, source, default, context, overwrite);
    }

    private static async ValueTask<Result<string>> WriteAtomicAsync(
        string outputRoot, string relativePath, Stream? source, ReadOnlyMemory<byte> data,
        OperationContext context, bool overwrite)
    {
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

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(parentDir);
            // Re-check reparse points after directory creation.
            var recheck = SafePathValidator.ResolveSafeFullPath(outputRoot, relativePath);
            if (!recheck.IsSuccess) return recheck;
            context.CancellationToken.ThrowIfCancellationRequested();
            tempPath = Path.Combine(parentDir, $".galforge.{Guid.NewGuid():N}.tmp");
            await using (var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.Asynchronous))
            {
                if (source is null)
                {
                    await target.WriteAsync(data, context.CancellationToken).ConfigureAwait(false);
                }
                else
                {
                    long written = 0;
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
                    try
                    {
                        while (true)
                        {
                            int read = await source.ReadAsync(buffer.AsMemory(0, 65536), context.CancellationToken).ConfigureAwait(false);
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
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }

                await target.FlushAsync(context.CancellationToken).ConfigureAwait(false);
            }

            context.CancellationToken.ThrowIfCancellationRequested();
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

        return await WriteAtomicAsync(outputRoot, relativePath, null, data, context, overwrite).ConfigureAwait(false);
    }
}
