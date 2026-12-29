using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Core.Archives;

public sealed record FormatProbeResult(
    string FormatId,
    double Confidence,
    IReadOnlyList<string> Evidence,
    bool IsProtected = false,
    string? VariantHint = null)
{
    public static FormatProbeResult NoMatch(string formatId)
        => new(formatId, 0.0, Array.Empty<string>());

    public bool IsMatch => Confidence > 0.25;
    public bool IsUnsupportedVariant { get; init; }
}

public interface IFormatProbe
{
    string FormatId { get; }
    string DisplayName { get; }
    string EngineFamily { get; }
    IReadOnlyList<string> KnownExtensions { get; }

    FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits);
}

public readonly record struct ArchiveEntryId(long Value)
{
    public override string ToString() => Value.ToString();
}

[Flags]
public enum ArchiveEntryCapabilities
{
    None = 0,
    Extract = 1 << 0,
    RandomAccess = 1 << 1,
    PreviewImage = 1 << 2,
    PreviewAudio = 1 << 3,
    PreviewText = 1 << 4,
    SpriteMetadata = 1 << 5,
    NestedArchive = 1 << 6,
    Protected = 1 << 7,
    Directory = 1 << 8,
    CompanionGroup = 1 << 9,
    PreviewVideo = 1 << 10
}

public sealed record ArchiveEntry(
    ArchiveEntryId Id,
    string OriginalName,
    string NormalizedPath,
    long? PackedSize,
    long? UnpackedSize,
    ArchiveEntryCapabilities Capabilities,
    string? MediaTypeHint = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public interface IArchiveOffsetResolver
{
    // Only resolve the start of a known entry in the same archive.
    ValueTask<Result<IBinarySource>> TryOpenAtOffsetAsync(long offset, OperationContext context);
}

public interface ICompanionResolver
{
    /// <summary>
    /// Resolves a sibling or relative companion resource strictly within authorized roots.
    /// Caller owns and must dispose the returned binary source.
    /// </summary>
    ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(
        string referencePath,
        OperationContext context);

    ValueTask<IReadOnlyList<string>> ListSiblingsAsync(
        string directoryOrEmpty,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional capability for companion resolvers backed by a real host directory.
/// Engines may use it for bounded read-only searches in parent directories that the
/// resolver's authorized root does not cover (e.g. backup archives needing the game root plugin folder).
/// </summary>
public interface IHostCompanionDirectory
{
    string? HostDirectory { get; }
}

public interface IArchiveSession : IAsyncDisposable
{
    string FormatId { get; }
    string EngineFamily { get; }
    string SourceName { get; }
    IReadOnlyDictionary<string, string> Metadata { get; }

    IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context);

    ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(
        ArchiveEntryId entryId,
        OperationContext context);

    ValueTask<Result<Stream>> OpenEntryStreamAsync(
        ArchiveEntryId entryId,
        OperationContext context);
}

/// <summary>
/// Optional fast-path for archive sessions whose full entry open is expensive (e.g. compressed/encrypted streams).
/// Returns a source readable at least up to <see cref="ResourceLimits.MaxProbeBytes"/> for header sniffing.
/// </summary>
public interface IArchiveEntryProbeSession
{
    ValueTask<Result<IBinarySource>> OpenEntryProbeSourceAsync(
        ArchiveEntryId entryId,
        OperationContext context);
}

/// <summary>Logical collection of sibling files. Expand only on an explicit open.</summary>
public interface ICompanionGroupFormat : IArchiveFormat { }

public interface IArchiveFormat : IFormatProbe
{
    ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context);
}
