using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Core.Vfs;

public readonly record struct VfsNodeId(string Value)
{
    public override string ToString() => Value;
}

public enum VfsNodeKind
{
    Directory = 0,
    File = 1,
    Archive = 2,
    ArchiveEntry = 3
}

public sealed record VfsNode(
    VfsNodeId Id,
    VfsNodeId? ParentId,
    string Name,
    string DisplayPath,
    VfsNodeKind Kind,
    long? Size,
    ArchiveEntryCapabilities Capabilities,
    string? FormatId = null,
    string? EngineFamily = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>Detected entry format. FormatId retains the owning archive for extraction.</summary>
    public string? ContentFormatId { get; init; }

    /// <summary>Archive entries are shown with their archive-relative path so same-named files in different folders stay distinguishable.</summary>
    public string ListLabel => Kind is VfsNodeKind.ArchiveEntry or VfsNodeKind.Archive &&
        DisplayPath.Length > Name.Length && DisplayPath.EndsWith("/" + Name, StringComparison.Ordinal)
        ? DisplayPath
        : Name;

    public bool IsCompanionGroup => Capabilities.HasFlag(ArchiveEntryCapabilities.CompanionGroup);
}

public interface IVirtualFileSystem : IAsyncDisposable
{
    string RootLabel { get; }
    VfsNode Root { get; }

    ValueTask<Result<IReadOnlyList<VfsNode>>> ListChildrenAsync(
        VfsNodeId nodeId,
        OperationContext context);

    ValueTask<Result<VfsNode>> GetNodeAsync(
        VfsNodeId nodeId,
        CancellationToken cancellationToken = default);

    ValueTask<Result<IBinarySource>> OpenSourceAsync(
        VfsNodeId nodeId,
        OperationContext context);

    ICompanionResolver CreateCompanionResolver(VfsNodeId nodeId);

    ValueTask InvalidateArchiveAsync(VfsNodeId nodeId);
}
