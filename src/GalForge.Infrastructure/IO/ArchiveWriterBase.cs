using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Security;

namespace GalForge.Infrastructure.IO;

public abstract class ArchiveWriterBase(
    string formatId, string displayName, string engineFamily, string extension,
    bool supportsCompression = false, params string[] variants) : IArchiveWriter
{
    public string FormatId => formatId;
    public string DisplayName => displayName;
    public string EngineFamily => engineFamily;
    public string DefaultExtension => extension;
    public virtual IReadOnlyList<string> SupportedExtensions { get; } = [extension];
    public bool SupportsCompression => supportsCompression;
    public virtual bool SupportsEncryption => false;
    public IReadOnlyList<string> SupportedVariants { get; } = variants;
    public virtual IReadOnlyList<string> EncryptionKeyNames => [];

    protected sealed class ArchiveWriteException(DiagnosticCode code, string message) : Exception(message)
    {
        public DiagnosticCode Code => code;
    }

    public async ValueTask<Result<ArchiveRepackSummary>> WriteAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (!output.CanWrite || !output.CanSeek || output.Position != 0 || output.Length != 0)
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.IoError, "Expected an empty, seekable output stream.");
        if (entries.Count == 0)
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.MalformedData, "No files to pack.");
        if (!string.IsNullOrWhiteSpace(options.Variant) && !variants.Contains(options.Variant, StringComparer.OrdinalIgnoreCase))
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.UnsupportedVariant,
                $"Unsupported variant '{options.Variant}' for {DisplayName}.");

        try
        {
            long total = 0;
            foreach (var entry in entries)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (entries.Count > context.Limits.MaxEntryCount || entry.Length < 0 ||
                    entry.Length > context.Limits.MaxExtractionBytes - total)
                    throw new OverflowException("Input exceeds the configured repack limits.");
                total += entry.Length;
            }

            var session = new WriteSession(context, total, FormatId, EngineFamily);
            await WriteArchiveAsync(entries, output, options, session).ConfigureAwait(false);
            context.CancellationToken.ThrowIfCancellationRequested();
            return Result<ArchiveRepackSummary>.Ok(new(FormatId, Destination(output, options), entries.Count, total, output.Length));
        }
        catch (ArchiveWriteException ex)
        {
            return Result<ArchiveRepackSummary>.Fail(ex.Code, ex.Message);
        }
        catch (OverflowException ex)
        {
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.ResourceLimitExceeded, $"{DisplayName}: {ex.Message}");
        }
        catch (InvalidDataException ex)
        {
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.MalformedData, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Result<ArchiveRepackSummary>.Fail(DiagnosticCode.IoError, ex.Message);
        }
    }

    // Some formats select per-entry transforms based on the final name, not the temporary file.
    protected static string Destination(Stream output, ArchiveWriteOptions options) =>
        options.ExtraOptions?.GetValueOrDefault("OutputPath") ?? (output as FileStream)?.Name ?? string.Empty;

    protected abstract ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session);

    protected sealed class WriteSession(OperationContext context, long total, string formatId, string engineFamily)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private long _completed;
        public OperationContext Context => context;
        public CancellationToken Token => context.CancellationToken;
        public ResourceLimits Limits => context.Limits;

        public void ReportDiagnostic(DiagnosticMessage message) => context.Diagnostics.Report(message);

        public string? TryGetKey(string keyName, ArchiveWriteOptions options)
        {
            bool preserveWhitespace = string.Equals(keyName, "zip_password", StringComparison.OrdinalIgnoreCase);

            string? Normalize(string? raw)
            {
                if (preserveWhitespace)
                    return string.IsNullOrEmpty(raw) ? null : raw;
                return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
            }

            if (options.ExtraOptions is { } extra)
            {
                if (extra.TryGetValue(keyName, out string? direct))
                    return Normalize(direct);
                foreach (var (k, v) in extra)
                {
                    if (string.Equals(k, keyName, StringComparison.OrdinalIgnoreCase))
                        return Normalize(v);
                }
            }

            if (context.Keys.TryGetValue(formatId, keyName, out string? value) ||
                context.Keys.TryGetValue(engineFamily, keyName, out value))
            {
                return Normalize(value);
            }

            return null;
        }

        public void CheckIndex(long length)
        {
            Token.ThrowIfCancellationRequested();
            if (length > Limits.MaxIndexBytes || length > Array.MaxLength)
                throw new OverflowException("Archive index exceeds the configured size limit.");
        }

        public async ValueTask<byte[]> ReadAllBytesAsync(ArchiveWriteEntry entry, long? maxBytes = null)
        {
            Token.ThrowIfCancellationRequested();
            long limit = Math.Min(maxBytes ?? Limits.MaxMemoryCacheBytes, Array.MaxLength);
            if (entry.Length < 0 || entry.Length > limit)
                throw new OverflowException($"Entry '{entry.RelativePath}' exceeds the memory budget ({entry.Length} > {limit}).");

            var validated = SafePathValidator.ValidateRootPath(entry.SourcePath);
            if (!validated.IsSuccess) throw new IOException(validated.Error!.Message);
            await using var input = new FileStream(entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length != entry.Length)
                throw new IOException($"Source size changed: {entry.RelativePath}");

            byte[] data = entry.Length == 0 ? [] : new byte[(int)entry.Length];
            int offset = 0;
            do
            {
                int count = (int)Math.Min(_buffer.Length, entry.Length - offset);
                if (count > 0)
                    await input.ReadExactlyAsync(data.AsMemory(offset, count), Token).ConfigureAwait(false);
                offset += count;
                _completed += count;
                context.Progress?.Report(new("pack.write", _completed, total, entry.RelativePath));
                Token.ThrowIfCancellationRequested();
            } while (offset < entry.Length);

            if (input.Length != entry.Length)
                throw new IOException($"Source size changed: {entry.RelativePath}");
            return data;
        }

        public async ValueTask CopyAsync(ArchiveWriteEntry entry, Stream destination,
            Func<Memory<byte>, long, ReadOnlyMemory<byte>>? transform = null)
        {
            Token.ThrowIfCancellationRequested();
            // A parent directory can be replaced by a junction after enumeration.
            var validated = SafePathValidator.ValidateRootPath(entry.SourcePath);
            if (!validated.IsSuccess) throw new IOException(validated.Error!.Message);
            await using var input = new FileStream(entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length != entry.Length)
                throw new IOException($"Source size changed: {entry.RelativePath}");

            long offset = 0;
            do
            {
                var chunk = _buffer.AsMemory(0, (int)Math.Min(_buffer.Length, entry.Length - offset));
                await input.ReadExactlyAsync(chunk, Token).ConfigureAwait(false);
                await destination.WriteAsync(transform?.Invoke(chunk, offset) ?? chunk, Token).ConfigureAwait(false);
                offset += chunk.Length;
                _completed += chunk.Length;
                context.Progress?.Report(new("pack.write", _completed, total, entry.RelativePath));
                Token.ThrowIfCancellationRequested();
            } while (offset < entry.Length);

            if (input.Length != entry.Length)
                throw new IOException($"Source size changed: {entry.RelativePath}");
        }
    }
}
