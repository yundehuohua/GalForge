using GalForge.Core.Operations;

namespace GalForge.Core.Archives;

public sealed record ArchiveWriteEntry(string RelativePath, string SourcePath, long Length);

public sealed record ArchiveWriteOptions(
    bool Compress = true,
    string? Variant = null,
    IReadOnlyDictionary<string, string>? ExtraOptions = null);

public sealed record ArchiveRepackSummary(
    string FormatId, string OutputPath, int EntryCount, long TotalInputBytes, long OutputBytes);

public interface IArchiveWriter
{
    string FormatId { get; }
    string DisplayName { get; }
    string EngineFamily { get; }
    string DefaultExtension { get; }
    IReadOnlyList<string> SupportedExtensions { get; }
    bool SupportsCompression { get; }
    bool SupportsEncryption { get; }
    IReadOnlyList<string> SupportedVariants { get; }
    IReadOnlyList<string> EncryptionKeyNames { get; }

    /// <summary>Writes to an empty, seekable output stream owned by the caller.</summary>
    ValueTask<Result<ArchiveRepackSummary>> WriteAsync(
        IReadOnlyList<ArchiveWriteEntry> entries,
        Stream output,
        ArchiveWriteOptions options,
        OperationContext context);
}
