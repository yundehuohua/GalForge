using System.Collections.Concurrent;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;
using GalForge.Infrastructure.Vfs;

namespace GalForge.Application;

public sealed class VirtualFileSystem : IVirtualFileSystem
{
    private readonly FormatRegistry _registry;
    private readonly string _rootPath;
    private readonly ConcurrentDictionary<string, NodeRecord> _nodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IArchiveSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<VfsNode>> _childrenCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _nodeLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _autoRecoveryAttempted = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CompanionIndex> _indexes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _siblingBaseLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (IArchiveSession Session, CompanionIndex Index, IReadOnlyList<ArchiveEntry> Entries)> _siblingBaseSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _siblingBaseFailed = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _admission = new(1, 1);
    private readonly object _activity = new();
    private TaskCompletionSource? _idle;
    private long _nextId;
    private int _disposed;
    private int _activeOps;

    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public string HostRootPath => _rootPath;
    public string RootLabel { get; }
    public VfsNode Root { get; }

    private enum ListingMode { Standard, Quick, Explorer }

    private readonly ListingMode _mode;
    private readonly ConcurrentDictionary<string, LevelReport> _reports = new(StringComparer.Ordinal);

    public LevelReport? GetLevelReport(VfsNodeId id) => _reports.GetValueOrDefault(id.Value);

    private readonly HashSet<string> _archiveExtensions;

    private VirtualFileSystem(FormatRegistry registry, string rootPath, VfsNode root, NodeRecord rootRecord, ListingMode mode)
    {
        _registry = registry;
        _mode = mode;
        _archiveExtensions = registry.ArchiveFormats.SelectMany(f => f.KnownExtensions)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _rootPath = rootPath;
        Root = root;
        RootLabel = root.Name;
        _nodes[root.Id.Value] = rootRecord;
    }

    public static ValueTask<Result<VirtualFileSystem>> OpenPathAsync(
        string path,
        FormatRegistry registry,
        OperationContext context,
        bool quickBrowse = false) =>
        OpenAsync(path, registry, context, quickBrowse ? ListingMode.Quick : ListingMode.Standard);

    public static ValueTask<Result<VirtualFileSystem>> OpenForExplorerAsync(
        string path, FormatRegistry registry, OperationContext context) =>
        OpenAsync(path, registry, context, ListingMode.Explorer);

    private static ValueTask<Result<VirtualFileSystem>> OpenAsync(
        string path, FormatRegistry registry, OperationContext context, ListingMode mode)
    {
        ArgumentNullException.ThrowIfNull(registry);
        context.CancellationToken.ThrowIfCancellationRequested();

        return new(Task.Run(() => OpenPath(path, registry, context, mode), context.CancellationToken));
    }

    private static Result<VirtualFileSystem> OpenPath(string path, FormatRegistry registry, OperationContext context, ListingMode mode)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path))
        {
            return Result<VirtualFileSystem>.Fail(DiagnosticCode.IoError, "Path is empty.");
        }

        var rootCheck = SafePathValidator.ValidateRootPath(path);
        if (!rootCheck.IsSuccess)
        {
            return rootCheck.MapFailure<VirtualFileSystem>();
        }

        string fullPath = rootCheck.Value;
        if (Directory.Exists(fullPath))
        {
            var id = new VfsNodeId("root");
            string name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(name)) name = fullPath;
            var node = new VfsNode(id, null, name, "/", VfsNodeKind.Directory, null, ArchiveEntryCapabilities.Directory);
            var rec = new NodeRecord(node, HostPath: fullPath, HostRoot: fullPath, SessionKey: null, Entry: null, Depth: 0);
            return Result<VirtualFileSystem>.Ok(new VirtualFileSystem(registry, fullPath, node, rec, mode));
        }

        if (File.Exists(fullPath))
        {
            var fi = new FileInfo(fullPath);
            var id = new VfsNodeId("root");
            string? hostRoot = Path.GetDirectoryName(fullPath) ?? fullPath;
            var caps = ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess;
            string? formatId = null;
            string? family = null;
            var kind = VfsNodeKind.File;

            LevelReport? singleReport = null;
            using (var file = new FileBinarySource(fullPath))
            {
                if (mode == ListingMode.Explorer)
                {
                    var inspection = new LevelInspection(registry, context);
                    var detected = inspection.Probe(fi.Name, fi.Name, file, caps | ClassifyByExtension(fi.Name));
                    caps = detected.Capabilities;
                    formatId = detected.FormatId;
                    family = detected.Family;
                    if ((caps & ArchiveEntryCapabilities.NestedArchive) != 0)
                        kind = VfsNodeKind.Archive;
                    else
                        singleReport = inspection.Finish();
                }
                else
                {
                    using var prefix = ProbeSource.Wrap(file, context.Limits);
                    IBinarySource src = prefix ?? (IBinarySource)file;
                    var arch = registry.MatchArchive(fi.Name, src, context.Limits);
                    if (arch is not null)
                    {
                        kind = VfsNodeKind.Archive;
                        caps |= ArchiveEntryCapabilities.NestedArchive;
                        if (arch.Value.Format is ICompanionGroupFormat) caps |= ArchiveEntryCapabilities.CompanionGroup;
                        if (arch.Value.Probe.IsProtected) caps |= ArchiveEntryCapabilities.Protected;
                        formatId = arch.Value.Format.FormatId;
                        family = arch.Value.Format.EngineFamily;
                    }
                    else
                    {
                        caps |= ClassifyMediaCapabilities(registry, fi.Name, src, context.Limits);
                    }
                }
            }

            var node = new VfsNode(id, null, fi.Name, fi.Name, kind, fi.Length, caps, formatId, family);
            var rec = new NodeRecord(node, HostPath: fullPath, HostRoot: hostRoot, SessionKey: null, Entry: null, Depth: 0);
            var vfs = new VirtualFileSystem(registry, hostRoot, node, rec, mode);
            if (singleReport is not null) vfs._reports[id.Value] = singleReport;
            return Result<VirtualFileSystem>.Ok(vfs);
        }

        return Result<VirtualFileSystem>.Fail(DiagnosticCode.IoError, $"Path does not exist: {fullPath}", fullPath);
    }

    public ValueTask<Result<VfsNode>> GetNodeAsync(VfsNodeId nodeId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _nodes.TryGetValue(nodeId.Value, out var rec)
            ? ValueTask.FromResult(Result<VfsNode>.Ok(rec.Node))
            : ValueTask.FromResult(Result<VfsNode>.Fail(DiagnosticCode.IoError, $"VFS node not found: {nodeId}"));
    }

    public string? TryGetHostAnchorPath(VfsNodeId nodeId)
    {
        string? currentId = nodeId.Value;
        for (int depth = 0; depth < 32 && currentId is not null; depth++)
        {
            if (!_nodes.TryGetValue(currentId, out var rec))
                return null;
            if (rec.HostPath is not null)
                return rec.HostPath;

            if (rec.SessionKey is not null && !string.Equals(rec.SessionKey, currentId, StringComparison.Ordinal))
                currentId = rec.SessionKey;
            else
                currentId = rec.Node.ParentId?.Value;
        }
        return null;
    }

    public ValueTask<Result<IReadOnlyList<VfsNode>>> ListChildrenAsync(VfsNodeId nodeId, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (SynchronizationContext.Current is null && Thread.CurrentThread.IsThreadPoolThread)
            return ListChildrenCoreAsync(nodeId, context);

        return new(Task.Run(() => ListChildrenCoreAsync(nodeId, context).AsTask(), context.CancellationToken));
    }

    private async ValueTask<Result<IReadOnlyList<VfsNode>>> ListChildrenCoreAsync(VfsNodeId nodeId, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (!await EnterOpAsync(context.CancellationToken).ConfigureAwait(false))
        {
            return Result<IReadOnlyList<VfsNode>>.Fail(DiagnosticCode.Cancelled, "VirtualFileSystem has been disposed.");
        }

        try
        {
            if (!_nodes.TryGetValue(nodeId.Value, out var rec))
            {
                return Result<IReadOnlyList<VfsNode>>.Fail(DiagnosticCode.IoError, $"VFS node not found: {nodeId}");
            }

            if (_childrenCache.TryGetValue(nodeId.Value, out var cachedChildren))
            {
                return Result<IReadOnlyList<VfsNode>>.Ok(cachedChildren);
            }

            var gate = _nodeLocks.GetOrAdd(nodeId.Value, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(context.CancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return Result<IReadOnlyList<VfsNode>>.Fail(DiagnosticCode.Cancelled, "VirtualFileSystem has been disposed.");
                }

                if (_childrenCache.TryGetValue(nodeId.Value, out cachedChildren))
                {
                    return Result<IReadOnlyList<VfsNode>>.Ok(cachedChildren);
                }

                var inspection = _mode == ListingMode.Explorer
                    ? new LevelInspection(
                        _registry,
                        rec.Node.Kind == VfsNodeKind.Directory
                            ? context
                            : context.WithCompanionResolver(CreateCompanionResolver(nodeId)))
                    : null;
                if (rec.Node.Kind == VfsNodeKind.Directory && rec.HostPath is not null)
                {
                    if (!ValidateHostNodePath(rec.HostRoot, rec.HostPath, out var pathErr))
                    {
                        return Result<IReadOnlyList<VfsNode>>.Fail(pathErr!);
                    }

                    var enumOpts = new EnumerationOptions
                    {
                        RecurseSubdirectories = false,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    };

                    var pending = new List<NodeRecord>();

                    int sampled = 0;
                    // Directory enumeration already supplies lengths and attributes on Windows.
                    // Avoid an extra attributes/length query and a second directory walk per listing.
                    foreach (var info in new DirectoryInfo(rec.HostPath).EnumerateFileSystemInfos("*", enumOpts))
                    {
                        context.CancellationToken.ThrowIfCancellationRequested();
                        if (pending.Count >= context.Limits.MaxEntryCount)
                            return Result<IReadOnlyList<VfsNode>>.Fail(DiagnosticCode.ResourceLimitExceeded,
                                $"Directory entry count exceeds limit ({context.Limits.MaxEntryCount}).", rec.HostPath);
                        if ((pending.Count & 63) == 0)
                            context.Progress?.Report(new(inspection is null ? "browse.directory" : "browse.formats", pending.Count, CurrentItem: info.Name));

                        var childId = NewNodeId();
                        string rel = CombineDisplay(rec.Node.DisplayPath, info.Name);
                        if (info is DirectoryInfo)
                        {
                            var directory = new VfsNode(childId, nodeId, info.Name, rel, VfsNodeKind.Directory, null, ArchiveEntryCapabilities.Directory);
                            pending.Add(new NodeRecord(directory, info.FullName, rec.HostRoot, null, null, rec.Depth));
                            continue;
                        }

                        var fi = (FileInfo)info;
                        var caps = ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess;
                        var kind = VfsNodeKind.File;
                        string? formatId = null;
                        string? family = null;
                        var hint = ClassifyByExtension(fi.Name);
                        bool candidate = _mode == ListingMode.Quick && (_archiveExtensions.Contains(fi.Extension) ||
                            ClassifyByExtension(fi.Name, nested: true).HasFlag(ArchiveEntryCapabilities.NestedArchive));
                        if ((_mode != ListingMode.Standard && fi.Attributes.HasFlag(FileAttributes.Offline)) ||
                            (_mode == ListingMode.Quick && !candidate && (hint != ArchiveEntryCapabilities.None || sampled++ >= 24)))
                        {
                            inspection?.Skip();
                            caps |= hint;
                            if (fi.Extension.ToLowerInvariant() is ".g00" or ".hg3" or ".pna" or ".atx" or ".s25" or ".wip" or ".pimg" or ".pbd" or ".ipt" or ".stand" or ".sinfo" or ".lsf" or ".lay" or ".plt" or ".abm" or ".mca" or ".tan")
                                caps |= ArchiveEntryCapabilities.SpriteMetadata;
                        }
                        else
                        {
                            try
                            {
                                using var input = new FileBinarySource(fi.FullName);
                                if (inspection is not null)
                                {
                                    var detected = inspection.Probe(fi.Name, fi.Name, input, caps | hint);
                                    caps = detected.Capabilities;
                                    formatId = detected.FormatId;
                                    family = detected.Family;
                                    if ((caps & ArchiveEntryCapabilities.NestedArchive) != 0) kind = VfsNodeKind.Archive;
                                }
                                else
                                {
                                    using var prefix = ProbeSource.Wrap(input, context.Limits);
                                    IBinarySource src = prefix ?? (IBinarySource)input;
                                    var arch = _registry.MatchArchive(fi.Name, src, context.Limits);
                                    if (arch is not null)
                                    {
                                        kind = VfsNodeKind.Archive;
                                        caps |= ArchiveEntryCapabilities.NestedArchive;
                                        if (arch.Value.Format is ICompanionGroupFormat) caps |= ArchiveEntryCapabilities.CompanionGroup;
                                        if (arch.Value.Probe.IsProtected) caps |= ArchiveEntryCapabilities.Protected;
                                        formatId = arch.Value.Format.FormatId;
                                        family = arch.Value.Format.EngineFamily;
                                    }
                                    else
                                        caps |= ClassifyMediaCapabilities(_registry, fi.Name, src, context.Limits);
                                }
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                // One locked file can still be listed. Don't keep opening files on a missing drive.
                                if (!Directory.Exists(rec.HostPath)) throw;
                                inspection?.Skip();
                                caps |= hint;
                            }
                        }

                        var childNode = new VfsNode(childId, nodeId, fi.Name, rel, kind, fi.Length, caps, formatId, family);
                        pending.Add(new NodeRecord(childNode, fi.FullName, rec.HostRoot, null, null, rec.Depth));
                    }
                    pending.Sort(static (a, b) =>
                    {
                        int dir = (b.Node.Kind == VfsNodeKind.Directory).CompareTo(a.Node.Kind == VfsNodeKind.Directory);
                        return dir != 0 ? dir : StringComparer.OrdinalIgnoreCase.Compare(a.Node.Name, b.Node.Name);
                    });

                    return PublishChildren(nodeId, pending, inspection, context.CancellationToken);
                }

                if (rec.Node.Kind == VfsNodeKind.Archive || (rec.Node.Capabilities & ArchiveEntryCapabilities.NestedArchive) != 0)
                {
                    if (rec.Depth >= context.Limits.MaxNestingDepth)
                    {
                        return Result<IReadOnlyList<VfsNode>>.Fail(
                            DiagnosticCode.ResourceLimitExceeded,
                            $"Archive nesting depth exceeds limit ({context.Limits.MaxNestingDepth}).",
                            rec.Node.DisplayPath);
                    }

                    context.Progress?.Report(new("browse.index", 0, CurrentItem: rec.Node.Name));
                    var sessionResult = await EnsureArchiveSessionLockedAsync(nodeId, rec, context).ConfigureAwait(false);
                    if (!sessionResult.IsSuccess)
                    {
                        return sessionResult.MapFailure<IReadOnlyList<VfsNode>>();
                    }

                    var (sessionKey, session) = sessionResult.Value;
                    var pending = new List<NodeRecord>();
                    int count = 0;
                    int samplesLeft = 24;
                    long sampleBytesLeft = 4 * 1024 * 1024;

                    await foreach (var entry in session.EnumerateEntriesAsync(context).ConfigureAwait(false))
                    {
                        context.CancellationToken.ThrowIfCancellationRequested();
                        count++;
                        if ((count & 63) == 1)
                            context.Progress?.Report(new(inspection is null ? "browse.entries" : "browse.formats", count, CurrentItem: entry.NormalizedPath));
                        if (count > context.Limits.MaxEntryCount)
                        {
                            return Result<IReadOnlyList<VfsNode>>.Fail(
                                DiagnosticCode.ResourceLimitExceeded,
                                $"Archive entry count exceeds limit ({context.Limits.MaxEntryCount}).",
                                rec.Node.DisplayPath);
                        }

                        var childId = NewNodeId();
                        bool unavailable = entry.Metadata?.ContainsKey("unavailableReason") == true;
                        // Some NOA directories contain zero-byte ERI placeholders. Keep their raw export
                        // capability, but don't offer previews or open another stream just to sniff them.
                        bool inspect = !unavailable && !(entry.PackedSize == 0 && entry.UnpackedSize == 0);
                        var caps = !inspect
                            ? entry.Capabilities
                            : entry.Capabilities | ClassifyByExtension(entry.NormalizedPath, nested: true);
                        if (rec.Node.IsCompanionGroup) caps &= ~ArchiveEntryCapabilities.NestedArchive;
                        string? contentFormat = null;
                        if (inspection is not null)
                        {
                            if ((caps & ArchiveEntryCapabilities.Directory) != 0)
                            {
                                // Directory entries inside an archive are not files; do not count them as skipped.
                            }
                            else if (!inspect || (caps & ArchiveEntryCapabilities.Protected) != 0)
                            {
                                inspection.Skip();
                            }
                            else if ((entry.Capabilities & (ArchiveEntryCapabilities.PreviewImage |
                                                              ArchiveEntryCapabilities.PreviewAudio |
                                                              ArchiveEntryCapabilities.PreviewVideo |
                                                              ArchiveEntryCapabilities.PreviewText)) != 0)
                            {
                                // The archive session already declares an authoritative media kind.
                                // Do not open the payload merely to sniff it: some sessions decode the
                                // entire entry on open (e.g. Unity textures decoded from streaming data).
                                inspection.Known();
                            }
                            else
                            {
                                var detected = await inspection.ProbeEntryAsync(session, entry, caps, !rec.Node.IsCompanionGroup)
                                    .ConfigureAwait(false);
                                caps = detected.Capabilities;
                                contentFormat = detected.FormatId;
                            }
                        }
                        else
                        {
                            if (inspect && (caps & ArchiveEntryCapabilities.NestedArchive) != 0)
                            {
                                caps = await VerifyNestedArchiveAsync(_registry, session, entry, caps, context).ConfigureAwait(false);
                            }
                            // Some sessions decompress the entire entry on OpenEntrySourceAsync.
                            // Keep listing I/O bounded. Preview and extraction still inspect the selected data.
                            long cost = Math.Max(entry.PackedSize ?? 0, entry.UnpackedSize ?? long.MaxValue);
                            if (inspect && (_mode != ListingMode.Quick || (samplesLeft > 0 && cost >= 0 && cost <= sampleBytesLeft &&
                                (caps & ArchiveEntryCapabilities.NestedArchive) == 0)) &&
                                (caps & (ArchiveEntryCapabilities.PreviewImage |
                                                      ArchiveEntryCapabilities.PreviewAudio |
                                                      ArchiveEntryCapabilities.PreviewText |
                                                      ArchiveEntryCapabilities.PreviewVideo |
                                                      ArchiveEntryCapabilities.SpriteMetadata)) == 0 &&
                                !string.Equals(entry.Metadata?.GetValueOrDefault("xp3.protected"), "true", StringComparison.OrdinalIgnoreCase))
                            {
                                if (_mode == ListingMode.Quick)
                                {
                                    samplesLeft--;
                                    sampleBytesLeft -= cost;
                                }
                                caps |= await SniffEntryCapabilitiesAsync(_registry, session, entry, context).ConfigureAwait(false);
                            }
                        }
                        var kind = (caps & ArchiveEntryCapabilities.NestedArchive) != 0
                            ? VfsNodeKind.Archive
                            : VfsNodeKind.ArchiveEntry;

                        var childNode = new VfsNode(
                            childId,
                            nodeId,
                            Path.GetFileName(entry.NormalizedPath.Replace('\\', '/')),
                            entry.NormalizedPath,
                            kind,
                            entry.UnpackedSize ?? entry.PackedSize,
                            caps,
                            session.FormatId,
                            session.EngineFamily,
                            entry.Metadata)
                        {
                            ContentFormatId = contentFormat
                        };

                        pending.Add(new NodeRecord(childNode, null, rec.HostRoot, sessionKey, entry, rec.Depth + 1));
                    }

                    return PublishChildren(nodeId, pending, inspection, context.CancellationToken);
                }

                return Result<IReadOnlyList<VfsNode>>.Ok(Array.Empty<VfsNode>());
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            ExitOp();
        }
    }

    private Result<IReadOnlyList<VfsNode>> PublishChildren(VfsNodeId parent, List<NodeRecord> pending, LevelInspection? inspection, CancellationToken ct)
    {
        // Publish only a complete listing. A failed or cancelled enumeration leaves no orphan IDs.
        ct.ThrowIfCancellationRequested();
        var children = new VfsNode[pending.Count];
        for (int i = 0; i < children.Length; i++)
        {
            var record = pending[i];
            children[i] = record.Node;
            _nodes[record.Node.Id.Value] = record;
        }
        var snapshot = Array.AsReadOnly(children);
        if (inspection is not null) _reports[parent.Value] = inspection.Finish();
        _childrenCache[parent.Value] = snapshot;
        return Result<IReadOnlyList<VfsNode>>.Ok(snapshot);
    }

    public async ValueTask<Result<IBinarySource>> OpenSourceAsync(VfsNodeId nodeId, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (!await EnterOpAsync(context.CancellationToken).ConfigureAwait(false))
        {
            return Result<IBinarySource>.Fail(DiagnosticCode.Cancelled, "VirtualFileSystem has been disposed.");
        }

        try
        {
            return await OpenSourceCoreAsync(nodeId, context).ConfigureAwait(false);
        }
        finally
        {
            ExitOp();
        }
    }

    private async ValueTask<Result<IBinarySource>> OpenSourceCoreAsync(VfsNodeId nodeId, OperationContext context)
    {
        if (!_nodes.TryGetValue(nodeId.Value, out var rec))
        {
            return Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"VFS node not found: {nodeId}");
        }

        if (rec.HostPath is not null)
        {
            if (!ValidateHostNodePath(rec.HostRoot, rec.HostPath, out var pathErr))
            {
                return Result<IBinarySource>.Fail(pathErr!);
            }

            if (!File.Exists(rec.HostPath))
            {
                return Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Host file no longer exists: {rec.Node.DisplayPath}", rec.HostPath);
            }

            try
            {
                return Result<IBinarySource>.Ok(new FileBinarySource(rec.HostPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Result<IBinarySource>.Fail(DiagnosticCode.IoError, ex.Message, rec.HostPath);
            }
        }

        if (rec.SessionKey is not null && rec.Entry is not null && _sessions.TryGetValue(rec.SessionKey, out var session))
        {
            var innerCtx = context.WithCompanionResolver(CreateCompanionResolver(nodeId));
            return await session.OpenEntrySourceAsync(rec.Entry.Id, innerCtx).ConfigureAwait(false);
        }

        return Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Node cannot be opened as a binary source: {rec.Node.DisplayPath}");
    }

    public ICompanionResolver CreateCompanionResolver(VfsNodeId nodeId)
        => CreateCompanionResolverInternal(nodeId, depth: 0);

    public ValueTask InvalidateArchiveAsync(VfsNodeId nodeId) => InvalidateArchiveAsync(nodeId, CancellationToken.None);

    public async ValueTask InvalidateArchiveAsync(VfsNodeId nodeId, CancellationToken ct)
    {
        await _admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed != 0) return;
            await WaitForIdleAsync().WaitAsync(ct).ConfigureAwait(false);
            // Once removal starts, always finish it to keep session leases consistent.
            ct.ThrowIfCancellationRequested();
            if (!_nodes.TryGetValue(nodeId.Value, out var rec)) return;

            // A nested archive owns its own session. Keep its enclosing archive (and retry ID) alive.
            string key = rec.Node.Kind == VfsNodeKind.Archive ? nodeId.Value : rec.SessionKey ?? nodeId.Value;
            if (SynchronizationContext.Current is null)
                await RemoveSubtreeAsync(key).ConfigureAwait(false);
            else
                await Task.Run(() => RemoveSubtreeAsync(key).AsTask()).ConfigureAwait(false);
        }
        finally
        {
            _admission.Release();
        }
    }

    private async ValueTask RemoveSubtreeAsync(string key)
    {
        if (_childrenCache.TryRemove(key, out var children))
        {
            foreach (var child in children)
            {
                string id = child.Id.Value;
                if (_childrenCache.ContainsKey(id) || _sessions.ContainsKey(id))
                    await RemoveSubtreeAsync(id).ConfigureAwait(false);
                _nodes.TryRemove(id, out _);
                _autoRecoveryAttempted.TryRemove(id, out _);
                if (_nodeLocks.TryRemove(id, out var gate)) gate.Dispose();
            }
        }
        _autoRecoveryAttempted.TryRemove(key, out _);
        _indexes.TryRemove(key, out _);
        _reports.TryRemove(key, out _);
        if (_sessions.TryRemove(key, out var session))
            await session.DisposeAsync().ConfigureAwait(false);
    }

    private ICompanionResolver CreateCompanionResolverInternal(VfsNodeId nodeId, int depth)
    {
        if (depth > 16 || !_nodes.TryGetValue(nodeId.Value, out var rec))
        {
            return new HostCompanionResolver(_rootPath);
        }

        if (rec.SessionKey is not null && _sessions.TryGetValue(rec.SessionKey, out var session) && rec.Entry is not null)
        {
            string entryDir = Path.GetDirectoryName(rec.Entry.NormalizedPath.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
            // Chain to the enclosing archive's companion resolver (e.g., bundle -> CAB -> sibling .resS in bundle)
            // before falling back to host directory.
            ICompanionResolver parentFallback = !string.Equals(rec.SessionKey, nodeId.Value, StringComparison.Ordinal)
                ? CreateCompanionResolverInternal(new VfsNodeId(rec.SessionKey), depth + 1)
                : new HostCompanionResolver(rec.HostRoot);
            return new ArchiveCompanionResolver(this, rec.SessionKey, session, entryDir.Replace('\\', '/'),
                parentFallback, rec.Node.IsCompanionGroup);
        }

        string currentDir = rec.HostPath is not null
            ? (Directory.Exists(rec.HostPath) ? rec.HostPath : Path.GetDirectoryName(rec.HostPath) ?? rec.HostRoot)
            : rec.HostRoot;

        string relativeDir = Path.GetRelativePath(rec.HostRoot, currentDir);
        if (relativeDir == ".") relativeDir = string.Empty;
        return new HostCompanionResolver(rec.HostRoot, relativeDir, strictRelative: rec.Node.IsCompanionGroup);
    }

    public async ValueTask DisposeAsync()
    {
        await _admission.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await WaitForIdleAsync().ConfigureAwait(false);
            // Close nested readers before releasing their backing archives.
            var sessions = _sessions.OrderByDescending(pair => _nodes.TryGetValue(pair.Key, out var n) ? n.Depth : -1).ToArray();
            _sessions.Clear();
            _siblingBaseSessions.Clear();
            _siblingBaseFailed.Clear();
            foreach (var gate in _siblingBaseLocks.Values) gate.Dispose();
            _siblingBaseLocks.Clear();
            _indexes.Clear();
            _reports.Clear();
            _childrenCache.Clear();
            _nodes.Clear();
            _autoRecoveryAttempted.Clear();
            foreach (var gate in _nodeLocks.Values) gate.Dispose();
            _nodeLocks.Clear();
            List<Exception>? errors = null;
            foreach (var (_, session) in sessions)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            if (errors is not null) throw new AggregateException(errors);
        }
        finally
        {
            _admission.Release();
        }
    }

    // Admission is held briefly by readers and exclusively during invalidation/disposal.
    // A reader may call its resolver while an exclusive operation is waiting to drain.
    private async ValueTask<bool> EnterOpAsync(CancellationToken ct, bool companion = false)
    {
        if (companion)
        {
            lock (_activity)
            {
                if (_activeOps != 0)
                {
                    _activeOps++;
                    return true;
                }
            }
        }
        await _admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed != 0) return false;
            lock (_activity) _activeOps++;
            return true;
        }
        finally
        {
            _admission.Release();
        }
    }

    private Task WaitForIdleAsync()
    {
        lock (_activity)
        {
            if (_activeOps == 0) return Task.CompletedTask;
            _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task;
        }
    }

    private void ExitOp()
    {
        lock (_activity)
        {
            if (--_activeOps == 0)
            {
                _idle?.TrySetResult();
                _idle = null;
            }
        }
    }

    private async ValueTask<Result<(string SessionKey, IArchiveSession Session)>> EnsureArchiveSessionLockedAsync(
        VfsNodeId nodeId,
        NodeRecord rec,
        OperationContext context)
    {
        if (_sessions.TryGetValue(nodeId.Value, out var existing))
        {
            return Result<(string, IArchiveSession)>.Ok((nodeId.Value, existing));
        }

        var sourceResult = await OpenSourceCoreAsync(nodeId, context).ConfigureAwait(false);
        if (!sourceResult.IsSuccess)
        {
            return sourceResult.MapFailure<(string, IArchiveSession)>();
        }

        IBinarySource? sourceToDispose = sourceResult.Value;
        try
        {
            var match = _registry.MatchArchive(rec.Node.Name, sourceToDispose, context.Limits);
            if (match is null)
            {
                return Result<(string, IArchiveSession)>.Fail(
                    DiagnosticCode.UnsupportedFormat,
                    $"No registered archive format matched '{rec.Node.Name}'.",
                    rec.Node.DisplayPath);
            }

            var openCtx = context.WithCompanionResolver(CreateCompanionResolver(nodeId));
            var opened = await match.Value.Format.OpenAsync(rec.Node.Name, sourceToDispose, openCtx).ConfigureAwait(false);
            if (!opened.IsSuccess &&
                AutomaticOfflineArchiveKeyRecovery.ShouldAttempt(
                    opened.Error,
                    match.Value.Format.FormatId,
                    match.Value.Format.EngineFamily,
                    openCtx,
                    rec.HostPath) &&
                _autoRecoveryAttempted.TryAdd(nodeId.Value, 0))
            {
                var recoveredKeys = await AutomaticOfflineArchiveKeyRecovery.TryRecoverAsync(
                    rec.HostPath!,
                    rec.HostRoot,
                    match.Value.Format.FormatId,
                    match.Value.Format.EngineFamily,
                    openCtx).ConfigureAwait(false);
                if (recoveredKeys.Count > 0)
                {
                    DiagnosticMessage? originalError = opened.Error;
                    foreach (var recoveredKey in recoveredKeys)
                    {
                        OperationContext retryCtx = AutomaticOfflineArchiveKeyRecovery.WithRecoveredKey(
                            openCtx,
                            recoveredKey);
                        var retried = await match.Value.Format
                            .OpenAsync(rec.Node.Name, sourceToDispose, retryCtx)
                            .ConfigureAwait(false);
                        if (retried.IsSuccess)
                        {
                            opened = retried;
                            openCtx.Diagnostics.Report(DiagnosticMessage.Info(
                                $"已自动离线恢复 {rec.Node.Name} 的 {match.Value.Format.FormatId} 密钥（仅当前会话有效）。",
                                rec.Node.DisplayPath));
                            break;
                        }
                    }

                    if (!opened.IsSuccess && originalError is not null)
                        opened = Result<IArchiveSession>.Fail(originalError);
                }
            }
            if (!opened.IsSuccess)
            {
                return opened.MapFailure<(string, IArchiveSession)>();
            }

            var session = opened.Value;
            sourceToDispose = null;

            if (Volatile.Read(ref _disposed) != 0)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return Result<(string, IArchiveSession)>.Fail(DiagnosticCode.Cancelled, "VirtualFileSystem was disposed while opening archive.");
            }

            _sessions[nodeId.Value] = session;
            return Result<(string, IArchiveSession)>.Ok((nodeId.Value, session));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<(string, IArchiveSession)>.Fail(DiagnosticCode.MalformedData, ex.Message, rec.Node.DisplayPath);
        }
        finally
        {
            if (sourceToDispose is not null)
            {
                await sourceToDispose.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static bool ValidateHostNodePath(string hostRoot, string hostPath, out DiagnosticMessage? error)
    {
        if (string.Equals(Path.GetFullPath(hostRoot), Path.GetFullPath(hostPath), StringComparison.OrdinalIgnoreCase))
        {
            var rootCheck = SafePathValidator.ValidateRootPath(hostRoot);
            error = rootCheck.IsSuccess ? null : rootCheck.Error;
            return rootCheck.IsSuccess;
        }

        string rel = Path.GetRelativePath(hostRoot, hostPath);
        var check = SafePathValidator.ResolveSafeFullPath(hostRoot, rel);
        error = check.IsSuccess ? null : check.Error;
        return check.IsSuccess;
    }

    private VfsNodeId NewNodeId() => new($"n{Interlocked.Increment(ref _nextId)}");

    private static string CombineDisplay(string parent, string name)
        => parent == "/" ? $"/{name}" : $"{parent.TrimEnd('/')}/{name}";

    private static ArchiveEntryCapabilities ClassifyMediaCapabilities(
        FormatRegistry registry,
        string name,
        IBinarySource source,
        ResourceLimits limits)
    {
        using var prefix = ProbeSource.Wrap(source, limits);
        source = prefix ?? source;
        var caps = ClassifyByExtension(name);
        Span<byte> head = stackalloc byte[4096];
        int prefixLength = 0;
        try
        {
            prefixLength = source.ReadAt(0, head);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Extension classification remains available when a source cannot be probed.
        }
        var video = VideoFormatSniffer.Detect(name, head[..prefixLength]);
        if (video is not null)
        {
            caps |= ArchiveEntryCapabilities.PreviewVideo;
        }
        else if (registry.MatchImage(name, source, limits) is not null)
        {
            caps |= ArchiveEntryCapabilities.PreviewImage;
        }

        if (video is null && registry.MatchAudio(name, source, limits) is not null)
        {
            caps |= ArchiveEntryCapabilities.PreviewAudio;
        }

        if (registry.MatchSpriteMetadata(name, source, limits) is not null)
        {
            caps |= ArchiveEntryCapabilities.SpriteMetadata;
        }

        if (registry.MatchText(name, source, limits) is not null)
        {
            caps |= ArchiveEntryCapabilities.PreviewText;
        }

        return caps;
    }

    private static async ValueTask<ArchiveEntryCapabilities> SniffEntryCapabilitiesAsync(
        FormatRegistry registry,
        IArchiveSession session,
        ArchiveEntry entry,
        OperationContext context)
    {
        try
        {
            var opened = session is IArchiveEntryProbeSession probeSession
                ? await probeSession.OpenEntryProbeSourceAsync(entry.Id, context).ConfigureAwait(false)
                : await session.OpenEntrySourceAsync(entry.Id, context).ConfigureAwait(false);
            if (!opened.IsSuccess) return ArchiveEntryCapabilities.None;
            await using var source = opened.Value;
            return ClassifyMediaCapabilities(
                registry,
                entry.NormalizedPath,
                source,
                context.Limits);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return ArchiveEntryCapabilities.None;
        }
    }

    private static async ValueTask<ArchiveEntryCapabilities> VerifyNestedArchiveAsync(
        FormatRegistry registry,
        IArchiveSession session,
        ArchiveEntry entry,
        ArchiveEntryCapabilities caps,
        OperationContext context)
    {
        try
        {
            var opened = session is IArchiveEntryProbeSession probeSession
                ? await probeSession.OpenEntryProbeSourceAsync(entry.Id, context).ConfigureAwait(false)
                : await session.OpenEntrySourceAsync(entry.Id, context).ConfigureAwait(false);
            if (!opened.IsSuccess)
                return caps;
            await using var source = opened.Value;
            using var probe = ProbeSource.Wrap(source, context.Limits);
            IBinarySource probeSource = probe ?? source;
            var match = registry.MatchArchive(entry.NormalizedPath, probeSource, context.Limits);
            if (match?.Format is ICompanionGroupFormat) return caps | ArchiveEntryCapabilities.CompanionGroup;
            return match is not null
                ? caps
                : caps & ~ArchiveEntryCapabilities.NestedArchive;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return caps;
        }
    }

    private static ArchiveEntryCapabilities ClassifyByExtension(string path, bool nested = false)
    {
        if (path.EndsWith(".atlas.txt", StringComparison.OrdinalIgnoreCase))
            return ArchiveEntryCapabilities.PreviewImage | ArchiveEntryCapabilities.PreviewText;
        if (nested && path.EndsWith(".zip.001", StringComparison.OrdinalIgnoreCase))
            return ArchiveEntryCapabilities.NestedArchive;
        if (nested && (path.EndsWith(".model3.json", StringComparison.OrdinalIgnoreCase) ||
                       path.EndsWith(".model.json", StringComparison.OrdinalIgnoreCase)))
            return ArchiveEntryCapabilities.NestedArchive | ArchiveEntryCapabilities.PreviewText;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".crx" when nested => ArchiveEntryCapabilities.PreviewImage,
            ".hfa" or ".mpk" or ".pac" or ".nwk" or ".aos" or ".ykc" or ".crm" or ".nsa" or ".sar"
                or ".ald" or ".noa" or ".nw" or ".love" or ".zip" or ".apk" or ".jar" or ".004" or ".gaf" when nested
                => ArchiveEntryCapabilities.NestedArchive,
            ".png" or ".mng" or ".ykg" or ".kgf" or ".atx" or ".acd" or ".mcg" or ".mca" or ".clm" or ".ico" or ".cur" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif" or ".tif" or ".tiff" or ".tlg" or ".g00" or ".g01" or ".chg" or ".hg3" or ".hg2" or ".wip" or ".pna" or ".elg" or ".wcg" or ".psd" or ".tga" or ".dds" or ".mgf" or ".s25"
                or ".ggp" or ".gg" or ".gg0" or ".gg1" or ".gg2" or ".gg3" or ".ggd" or ".drg" or ".dgd"
                or ".pb3" or ".pb2" or ".pgx" or ".qnt" or ".ajp" or ".eri" or ".atlas" or ".agf" or ".rpgmvp" or ".png_" or ".ctex"
                or ".dcf" or ".crxd" or ".ydg" or ".qoi" or ".dzi" or ".typ1" or ".igf" or ".zit" or ".mfp" or ".gpcf"
                or ".wm2" or ".wmk" or ".bgra" or ".cwl" or ".zbm" or ".crz" or ".cwp" or ".gax" or ".bpic"
                or ".lff" or ".lcf" or ".mfg" or ".mi4" or ".lgf" or ".lfb" or ".lbg" or ".klz" or ".tm2" or ".lim" or ".bjr"
                or ".epa" or ".mgd" or ".fwgi" or ".fwei" or ".cz" or ".cz0" or ".cz1" or ".cz2" or ".cz3" or ".cz4" or ".bsg" or ".gcp" or ".gfb"
                or ".akb" or ".iarbin" or ".ycg" or ".pga" or ".fcb" or ".cpb" or ".pdt" or ".lfg" or ".ipg"
                or ".alp" or ".bg_" or ".cg_" or ".cgw" or ".sp_" or ".aps"
                or ".syg" or ".ipf" or ".iph" or ".cgd" or ".opf" or ".lag" or ".ant" or ".dbm" or ".pbm"
                or ".piz" or ".rmt" or ".kbp" or ".jbp" or ".mal" or ".gpd" or ".msk" or ".mwp" or ".texb"
                or ".pcg" or ".wbm" or ".sur" or ".btn" or ".ngp" or ".lsg" or ".ext" or ".lpg"
                or ".g16" or ".g24" or ".g32" or ".gp8" or ".zaw" or ".grp" or ".af" or ".tx" or ".tmx"
                or ".agi" or ".fac" or ".tag" or ".tex" or ".txf" or ".gim" or ".mig" or ".gpc"
                or ".alo" or ".kgp" or ".ksl" or ".gcc" or ".gph" or ".dwq" or ".gec" or ".mag" or ".kg" or ".pict" or ".pct" or ".tim" or ".dgc" or ".gbc" or ".gal"
                or ".acg" or ".ag" or ".alb" or ".amp" or ".b5" or ".bc" or ".bgd" or ".bpc" or ".brs" or ".cb" or ".cbf" or ".clb" or ".cp" or ".crgb" or ".cts"
                or ".dpo" or ".ed8" or ".edt" or ".eenc" or ".eenz" or ".ema" or ".gbp" or ".gd" or ".gdt" or ".gh" or ".ghp" or ".gp2" or ".gps" or ".gra" or ".grc"
                or ".grd" or ".gwd" or ".ibm" or ".ies" or ".imgd" or ".isg" or ".ls8" or ".ls8b" or ".mfc" or ".mg2" or ".mtl" or ".pb00" or ".pb6" or ".pmp" or ".prs"
                or ".pt1" or ".sal" or ".sbi" or ".scp" or ".sgf" or ".spl" or ".tgf" or ".tic" or ".tig" or ".tpw" or ".xl24" or ".xmg" or ".yb" or ".yp"
                => ArchiveEntryCapabilities.PreviewImage,
            ".wav" or ".ogg" or ".mp3" or ".flac" or ".m4a" or ".owp" or ".rpgmvo" or ".ogg_" or ".rpgmvm" or ".m4a_"
                or ".xwm" or ".mio" or ".wma" or ".aac" or ".m4b" or ".adx" or ".hca" or ".waf" or ".aog" or ".eog" or ".p16" or ".vwf" or ".oggpak"
                or ".dwv" or ".kog" or ".ikm" or ".pcm" or ".tmr" or ".esd" or ".pw" or ".wst" or ".kaas" or ".wpn"
                or ".vzy" or ".vaw" or ".adp"
                or ".adp4" or ".adps" or ".edim" or ".fcd" or ".pmw" or ".snd" or ".um3" or ".wa1" or ".wa2" or ".wady" or ".way" or ".wwa"
                => ArchiveEntryCapabilities.PreviewAudio,
            ".mp4" or ".m4v" or ".mov" or ".mkv" or ".webm" or ".avi" or ".wmv" or ".asf" or ".mpg" or ".mpeg" or ".mpe"
                or ".m2v" or ".mpv" or ".vob" or ".m2ts" or ".mts" or ".3gp" or ".3g2" or ".flv" or ".amv" or ".divx"
                or ".rm" or ".rmvb" or ".bik" or ".bk2" or ".usm" or ".f4v" or ".m1v" or ".m2p" or ".sfd" or ".pss"
                or ".pmf" or ".psmf" or ".thp" or ".mjp" or ".mjpg" or ".mjpeg" or ".smk" or ".fli" or ".flc"
                or ".y4m" or ".ivf" or ".nsv"
                => ArchiveEntryCapabilities.PreviewVideo,
            ".txt" or ".ks" or ".scn" or ".ast" or ".ipt" or ".json" or ".xml" or ".ini" or ".sinfo" or ".stand" or ".tbl" or ".rpy" or ".lua" or ".csv"
                => ArchiveEntryCapabilities.PreviewText,
            ".c24" or ".c25" or ".cp3" or ".raw" => ArchiveEntryCapabilities.PreviewImage | (nested ? ArchiveEntryCapabilities.NestedArchive : ArchiveEntryCapabilities.None),
            ".koe" => ArchiveEntryCapabilities.PreviewAudio | (nested ? ArchiveEntryCapabilities.NestedArchive : ArchiveEntryCapabilities.None),
            ".pimg" => ArchiveEntryCapabilities.SpriteMetadata | ArchiveEntryCapabilities.PreviewImage,
            ".pbd" => ArchiveEntryCapabilities.SpriteMetadata,
            ".xp3" or ".pfs" or ".arc" or ".int" or ".pck" or ".ovk" or ".lpk" or ".asar" or ".rpa" or ".bundle" or ".unity3d" or ".assets"
                or ".npa" or ".npk" or ".alf" or ".aai" or ".cpk" or ".g2" or ".lib" or ".cpn" or ".rgssad" or ".rgss2a" or ".rgss3a"
                or ".gan" or ".moc" or ".moc3" or ".utoc" or ".pak"
                or ".afs" or ".alk" or ".aar" or ".red" or ".farc" or ".gpda" or ".zt" or ".lin2" or ".lwg" or ".ifl"
                or ".awf" or ".npp" or ".fjsys" or ".iga" or ".gxp" or ".mcdat" or ".vndat" or ".nkpack" or ".flt" or ".bsa" or ".bsc"
                or ".saf" or ".ddp" or ".hxp" or ".gpk2" or ".pkg" or ".ar2"
                or ".ipq" or ".fa2" or ".cfp" or ".ifp" or ".ifx" or ".fpk" or ".tlz" or ".glk" or ".mlk"
                or ".slk" or ".ets" or ".etg" or ".etm" or ".vsd" or ".mc" or ".gsd" or ".wrc" or ".wvx"
                or ".cab" or ".ipac" or ".pb" or ".am2" or ".cdt" or ".vdt" or ".ovd" or ".pcd" or ".dpk"
                or ".vol" or ".sud" or ".iaf" or ".pack" or ".lzs" or ".qpk" or ".spd" or ".cls" or ".gr2" or ".vic"
                or ".apg" or ".wax" or ".six" or ".gx" or ".fx" or ".vx" or ".vpk" or ".mbf"
                or ".vfs" or ".bmx" or ".pcarc" or ".sqz" or ".ani"
                or ".pkd" or ".kpc" or ".dpm" or ".gpk" or ".det" or ".dsk" or ".axr" or ".pcf" or ".cgf" or ".pk" or ".vf"
                or ".adf" or ".air" or ".amr" or ".anim" or ".ard" or ".ark" or ".bdf" or ".caf" or ".cct" or ".cml" or ".cpf" or ".csaf" or ".cxt" or ".dcr"
                or ".dns" or ".dvn" or ".dxr" or ".eme" or ".epk" or ".fpd" or ".gdp" or ".jmv" or ".lax" or ".mbl" or ".mgs" or ".mip" or ".mma" or ".mpf"
                or ".nfs" or ".npf" or ".pbx" or ".pcs" or ".pk0" or ".pka" or ".pkb" or ".pkc" or ".pke" or ".pkf" or ".pkz" or ".pma" or ".pmx" or ".pp"
                or ".rec" or ".rre" or ".scb" or ".ska" or ".smv" or ".snl" or ".snn" or ".stx" or ".swf" or ".szs" or ".tac" or ".tcd" or ".tpk" or ".ttd"
                or ".umpk" or ".wag" or ".wbp" or ".wpk" when nested
                => ArchiveEntryCapabilities.NestedArchive,
            _ => ArchiveEntryCapabilities.None
        };
    }

    private sealed record NodeRecord(
        VfsNode Node,
        string? HostPath,
        string HostRoot,
        string? SessionKey,
        ArchiveEntry? Entry,
        int Depth);

    private IReadOnlyList<string> GetSiblingPfsPaths(string sessionKey)
    {
        if (!_nodes.TryGetValue(sessionKey, out var rec) || string.IsNullOrEmpty(rec.HostPath))
            return [];
        string hostPath = rec.HostPath;
        string fileName = Path.GetFileName(hostPath);
        int dot = fileName.LastIndexOf('.');
        if (dot <= 4 || dot >= fileName.Length - 1) return [];
        ReadOnlySpan<char> suffix = fileName.AsSpan(dot + 1);
        if (suffix.Length is < 1 or > 3) return [];
        foreach (char ch in suffix)
            if (!char.IsAsciiDigit(ch)) return [];
        if (!int.TryParse(suffix, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int currentPatch))
            return [];

        string baseName = fileName[..dot];
        if (!baseName.EndsWith(".pfs", StringComparison.OrdinalIgnoreCase)) return [];
        string? dir = Path.GetDirectoryName(hostPath);
        if (string.IsNullOrEmpty(dir)) return [];

        var patches = new List<(int Number, string Path)>();
        try
        {
            foreach (string candidate in Directory.EnumerateFiles(dir, baseName + ".*"))
            {
                string candName = Path.GetFileName(candidate);
                if (candName.Length <= baseName.Length + 1 ||
                    !candName.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase))
                    continue;
                ReadOnlySpan<char> candSuffix = candName.AsSpan(baseName.Length + 1);
                if (candSuffix.Length is < 1 or > 3) continue;
                bool allDigits = true;
                foreach (char ch in candSuffix)
                    if (!char.IsAsciiDigit(ch)) { allDigits = false; break; }
                if (!allDigits) continue;
                if (!int.TryParse(candSuffix, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int patchNum))
                    continue;
                if (patchNum >= currentPatch) continue;
                if (SafePathValidator.IsReparsePoint(candidate) || !ValidateHostNodePath(rec.HostRoot, candidate, out _))
                    continue;
                patches.Add((patchNum, candidate));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var result = new List<string>(Math.Min(17, patches.Count + 1));
        foreach (var (_, path) in patches.OrderByDescending(p => p.Number).Take(16))
            result.Add(path);

        string baseCandidate = Path.Combine(dir, baseName);
        if (File.Exists(baseCandidate) &&
            !SafePathValidator.IsReparsePoint(baseCandidate) &&
            ValidateHostNodePath(rec.HostRoot, baseCandidate, out _))
        {
            result.Add(baseCandidate);
        }
        return result;
    }

    private async ValueTask<(IArchiveSession Session, CompanionIndex Index, IReadOnlyList<ArchiveEntry> Entries)?> EnsureSiblingPfsAsync(
        string basePath, OperationContext context)
    {
        if (string.IsNullOrEmpty(basePath)) return null;

        string cacheKey = $"__sibling_base__:{basePath}";
        if (_siblingBaseSessions.TryGetValue(cacheKey, out var cached))
            return cached;
        if (_siblingBaseFailed.ContainsKey(cacheKey))
            return null;

        var gate = _siblingBaseLocks.GetOrAdd(cacheKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(context.CancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            if (_siblingBaseSessions.TryGetValue(cacheKey, out cached))
                return cached;
            if (_siblingBaseFailed.ContainsKey(cacheKey))
                return null;

            FileBinarySource? source = new(basePath);
            IArchiveSession? session = null;
            try
            {
                string fileName = Path.GetFileName(basePath);
                var match = _registry.MatchArchive(fileName, source, context.Limits);
                if (match is null)
                {
                    _siblingBaseFailed[cacheKey] = 1;
                    return null;
                }
                var opened = await match.Value.Format.OpenAsync(fileName, source, context).ConfigureAwait(false);
                if (!opened.IsSuccess)
                {
                    _siblingBaseFailed[cacheKey] = 1;
                    return null;
                }
                session = opened.Value;
                source = null;

                var entries = new List<ArchiveEntry>();
                await foreach (var entry in session.EnumerateEntriesAsync(context).ConfigureAwait(false))
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (entries.Count >= context.Limits.MaxEntryCount) break;
                    entries.Add(entry);
                }
                var index = CompanionIndex.FromEntries(entries);
                var record = (session, index, (IReadOnlyList<ArchiveEntry>)entries);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    session = null;
                    return null;
                }
                _sessions[cacheKey] = session;
                _siblingBaseSessions[cacheKey] = record;
                session = null;
                return record;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                _siblingBaseFailed[cacheKey] = 1;
                return null;
            }
            finally
            {
                if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
                if (source is not null) await source.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // Build once from the published listing. TryAdd retains the first match in archive order.
    private sealed class CompanionIndex
    {
        private readonly object _gate = new();
        private volatile bool _ready;
        private readonly IReadOnlyList<VfsNode>? _nodes;
        private readonly IReadOnlyList<ArchiveEntry>? _entries;
        private readonly Dictionary<string, int> _paths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _names = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _offsets = new(StringComparer.Ordinal);

        public CompanionIndex(IReadOnlyList<VfsNode> nodes) => _nodes = nodes;

        private CompanionIndex(IReadOnlyList<ArchiveEntry> entries) => _entries = entries;

        public static CompanionIndex FromEntries(IReadOnlyList<ArchiveEntry> entries) => new(entries);

        public void EnsureBuilt(CancellationToken ct)
        {
            if (_ready) return;
            lock (_gate)
            {
                if (_ready) return;
                if (_nodes is not null)
                {
                    for (int i = 0; i < _nodes.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var node = _nodes[i];
                        _paths.TryAdd(node.DisplayPath.Replace('\\', '/'), i);
                        _names.TryAdd(node.Name, i);
                        if (node.Metadata?.TryGetValue("archiveOffset", out var offset) == true)
                            _offsets.TryAdd(offset, i);
                    }
                }
                else if (_entries is not null)
                {
                    for (int i = 0; i < _entries.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = _entries[i];
                        string path = entry.NormalizedPath.Replace('\\', '/');
                        _paths.TryAdd(path, i);
                        _names.TryAdd(Path.GetFileName(path), i);
                    }
                }
                _ready = true;
            }
        }

        private int? FindIndex(Dictionary<string, int> map, string key, int limit)
            => map.TryGetValue(key, out int i) && i < limit ? i : null;

        public VfsNode? ByOffset(long offset, int limit) =>
            FindIndex(_offsets, offset.ToString(System.Globalization.CultureInfo.InvariantCulture), limit) is int i ? _nodes![i] : null;

        public VfsNode? ByPath(string relative, string target, int limit, bool strictRelative) =>
            (FindIndex(_paths, relative, limit) ?? (strictRelative ? null :
                FindIndex(_paths, target, limit) ?? FindIndex(_names, Path.GetFileName(target), limit))) is int i
                ? _nodes![i]
                : null;

        public ArchiveEntry? EntryByPath(string relative, string target, int limit, bool strictRelative) =>
            (FindIndex(_paths, relative, limit) ?? (strictRelative ? null :
                FindIndex(_paths, target, limit) ?? FindIndex(_names, Path.GetFileName(target), limit))) is int i
                ? _entries![i]
                : null;
    }

    private sealed class ArchiveCompanionResolver(
        VirtualFileSystem owner, string sessionKey, IArchiveSession session,
        string entryDir, ICompanionResolver parentFallback, bool strictRelative) : ICompanionResolver, IArchiveOffsetResolver
    {
        private bool IsCurrent => owner._sessions.TryGetValue(sessionKey, out var current) &&
            ReferenceEquals(current, session) && owner._childrenCache.ContainsKey(sessionKey);

        public ValueTask<Result<IBinarySource>> TryOpenAtOffsetAsync(long offset, OperationContext context)
            => OpenAsync(null, offset, context);

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(referencePath))
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "Companion reference path is empty."));

            var norm = SafePathValidator.NormalizeRelativePath(referencePath);
            return norm.IsSuccess ? OpenAsync(norm.Value, 0, context) : ValueTask.FromResult(norm.MapFailure<IBinarySource>());
        }

        private async ValueTask<Result<IBinarySource>> OpenAsync(string? target, long offset, OperationContext context)
        {
            var ct = context.CancellationToken;
            ct.ThrowIfCancellationRequested();
            if (!await owner.EnterOpAsync(ct, companion: true).ConfigureAwait(false))
                return Result<IBinarySource>.Fail(DiagnosticCode.Cancelled, "VirtualFileSystem has been disposed.");
            try
            {
                if (!IsCurrent)
                    return Result<IBinarySource>.Fail(DiagnosticCode.Cancelled, "Archive session is no longer active.");

                var index = owner._indexes.GetOrAdd(sessionKey, static (key, vfs) =>
                    new CompanionIndex(vfs._childrenCache[key]), owner);
                index.EnsureBuilt(ct);
                int limit = context.Limits.MaxEntryCount;
                string rel = target is null ? string.Empty : (string.IsNullOrEmpty(entryDir) ? target : $"{entryDir}/{target}");
                var match = target is null ? index.ByOffset(offset, limit) :
                    index.ByPath(rel, target, limit, strictRelative);
                if (match is not null)
                    return await session.OpenEntrySourceAsync(owner._nodes[match.Id.Value].Entry!.Id, context).ConfigureAwait(false);
                if (target is null || strictRelative)
                    return Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "No matching archive entry.");
                var fallbackRes = await parentFallback.TryOpenCompanionAsync(target, context).ConfigureAwait(false);
                if (fallbackRes.IsSuccess) return fallbackRes;

                foreach (string siblingPath in owner.GetSiblingPfsPaths(sessionKey))
                {
                    ct.ThrowIfCancellationRequested();
                    var siblingBase = await owner.EnsureSiblingPfsAsync(siblingPath, context).ConfigureAwait(false);
                    if (siblingBase is { } baseArch)
                    {
                        baseArch.Index.EnsureBuilt(ct);
                        if (baseArch.Index.EntryByPath(rel, target, limit, strictRelative: false) is { } baseEntry)
                            return await baseArch.Session.OpenEntrySourceAsync(baseEntry.Id, context).ConfigureAwait(false);
                    }
                }
                return fallbackRes;
            }
            finally { owner.ExitOp(); }
        }

        public async ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await owner.EnterOpAsync(cancellationToken, companion: true).ConfigureAwait(false)) return [];
            try
            {
                if (!IsCurrent) return [];
                string dir = string.IsNullOrWhiteSpace(directoryOrEmpty) ? entryDir : directoryOrEmpty.Replace('\\', '/').Trim('/');
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var names = new List<string>();
                foreach (var node in owner._childrenCache[sessionKey])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string path = node.DisplayPath.Replace('\\', '/');
                    int slash = path.LastIndexOf('/');
                    if (node.Name.Length > 0 && path.AsSpan(0, Math.Max(0, slash)).Equals(dir, StringComparison.OrdinalIgnoreCase) &&
                        seen.Add(node.Name))
                        names.Add(node.Name);
                }

                if (!strictRelative)
                {
                    var siblingCtx = new OperationContext { CancellationToken = cancellationToken };
                    foreach (string siblingPath in owner.GetSiblingPfsPaths(sessionKey))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var siblingBase = await owner.EnsureSiblingPfsAsync(siblingPath, siblingCtx).ConfigureAwait(false);
                        if (siblingBase is { } baseArch)
                        {
                            foreach (var entry in baseArch.Entries)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                string path = entry.NormalizedPath.Replace('\\', '/');
                                int slash = path.LastIndexOf('/');
                                string leaf = slash >= 0 ? path[(slash + 1)..] : path;
                                if (leaf.Length > 0 && path.AsSpan(0, Math.Max(0, slash)).Equals(dir, StringComparison.OrdinalIgnoreCase) &&
                                    seen.Add(leaf))
                                    names.Add(leaf);
                            }
                        }
                    }
                }
                names.Sort(StringComparer.OrdinalIgnoreCase);
                return names;
            }
            finally { owner.ExitOp(); }
        }
    }
}
