using System.Collections.Concurrent;
using GalForge.Core.Archives;
using GalForge.Core.IO;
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
    private readonly ConcurrentDictionary<string, IReadOnlyList<VfsNodeId>> _childrenCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _nodeLocks = new(StringComparer.Ordinal);
    private long _nextId;

    public string RootLabel { get; }
    public VfsNode Root { get; }

    private VirtualFileSystem(FormatRegistry registry, string rootPath, VfsNode root, NodeRecord rootRecord)
    {
        _registry = registry;
        _rootPath = rootPath;
        Root = root;
        RootLabel = root.Name;
        _nodes[root.Id.Value] = rootRecord;
    }

    public static ValueTask<Result<VirtualFileSystem>> OpenPathAsync(
        string path,
        FormatRegistry registry,
        OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(registry);
        context.CancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(path))
        {
            return ValueTask.FromResult(Result<VirtualFileSystem>.Fail(DiagnosticCode.IoError, "Path is empty."));
        }

        string fullPath = Path.GetFullPath(path);
        if (SafePathValidator.IsReparsePoint(fullPath))
        {
            return ValueTask.FromResult(Result<VirtualFileSystem>.Fail(
                DiagnosticCode.PathValidationFailed,
                $"Selected root path is a reparse point or symlink: {fullPath}",
                fullPath));
        }

        if (Directory.Exists(fullPath))
        {
            var id = new VfsNodeId("root");
            string name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(name)) name = fullPath;
            var node = new VfsNode(id, null, name, "/", VfsNodeKind.Directory, null, ArchiveEntryCapabilities.Directory);
            var rec = new NodeRecord(node, HostPath: fullPath, HostRoot: fullPath, SessionKey: null, Entry: null, Depth: 0);
            return ValueTask.FromResult(Result<VirtualFileSystem>.Ok(new VirtualFileSystem(registry, fullPath, node, rec)));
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

            using (var src = new FileBinarySource(fullPath))
            {
                var arch = registry.MatchArchive(fi.Name, src, context.Limits);
                if (arch is not null)
                {
                    kind = VfsNodeKind.Archive;
                    caps |= ArchiveEntryCapabilities.NestedArchive;
                    if (arch.Value.Probe.IsProtected) caps |= ArchiveEntryCapabilities.Protected;
                    formatId = arch.Value.Format.FormatId;
                    family = arch.Value.Format.EngineFamily;
                }
                else
                {
                    caps |= ClassifyMediaCapabilities(registry, fi.Name, src, context.Limits);
                }
            }

            var node = new VfsNode(id, null, fi.Name, fi.Name, kind, fi.Length, caps, formatId, family);
            var rec = new NodeRecord(node, HostPath: fullPath, HostRoot: hostRoot, SessionKey: null, Entry: null, Depth: 0);
            return ValueTask.FromResult(Result<VirtualFileSystem>.Ok(new VirtualFileSystem(registry, hostRoot, node, rec)));
        }

        return ValueTask.FromResult(Result<VirtualFileSystem>.Fail(DiagnosticCode.IoError, $"Path does not exist: {fullPath}", fullPath));
    }

    public ValueTask<Result<VfsNode>> GetNodeAsync(VfsNodeId nodeId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _nodes.TryGetValue(nodeId.Value, out var rec)
            ? ValueTask.FromResult(Result<VfsNode>.Ok(rec.Node))
            : ValueTask.FromResult(Result<VfsNode>.Fail(DiagnosticCode.IoError, $"VFS node not found: {nodeId}"));
    }

    public async ValueTask<Result<IReadOnlyList<VfsNode>>> ListChildrenAsync(VfsNodeId nodeId, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (!_nodes.TryGetValue(nodeId.Value, out var rec))
        {
            return Result<IReadOnlyList<VfsNode>>.Fail(DiagnosticCode.IoError, $"VFS node not found: {nodeId}");
        }

        if (_childrenCache.TryGetValue(nodeId.Value, out var cachedIds))
        {
            return Result<IReadOnlyList<VfsNode>>.Ok(cachedIds.Select(id => _nodes[id.Value].Node).ToArray());
        }

        var gate = _nodeLocks.GetOrAdd(nodeId.Value, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(context.CancellationToken).ConfigureAwait(false);
        try
        {
            if (_childrenCache.TryGetValue(nodeId.Value, out cachedIds))
            {
                return Result<IReadOnlyList<VfsNode>>.Ok(cachedIds.Select(id => _nodes[id.Value].Node).ToArray());
            }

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

                var children = new List<VfsNode>();
                var childIds = new List<VfsNodeId>();

                foreach (var dir in Directory.EnumerateDirectories(rec.HostPath, "*", enumOpts).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (SafePathValidator.IsReparsePoint(dir)) continue;

                    string name = Path.GetFileName(dir);
                    var childId = NewNodeId();
                    string rel = CombineDisplay(rec.Node.DisplayPath, name);
                    var childNode = new VfsNode(childId, nodeId, name, rel, VfsNodeKind.Directory, null, ArchiveEntryCapabilities.Directory);
                    _nodes[childId.Value] = new NodeRecord(childNode, dir, rec.HostRoot, null, null, rec.Depth);
                    children.Add(childNode);
                    childIds.Add(childId);
                }

                foreach (var file in Directory.EnumerateFiles(rec.HostPath, "*", enumOpts).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (SafePathValidator.IsReparsePoint(file)) continue;

                    var fi = new FileInfo(file);
                    var childId = NewNodeId();
                    string rel = CombineDisplay(rec.Node.DisplayPath, fi.Name);
                    var caps = ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess;
                    var kind = VfsNodeKind.File;
                    string? formatId = null;
                    string? family = null;

                    try
                    {
                        using var src = new FileBinarySource(file);
                        var arch = _registry.MatchArchive(fi.Name, src, context.Limits);
                        if (arch is not null)
                        {
                            kind = VfsNodeKind.Archive;
                            caps |= ArchiveEntryCapabilities.NestedArchive;
                            if (arch.Value.Probe.IsProtected) caps |= ArchiveEntryCapabilities.Protected;
                            formatId = arch.Value.Format.FormatId;
                            family = arch.Value.Format.EngineFamily;
                        }
                        else
                        {
                            caps |= ClassifyMediaCapabilities(_registry, fi.Name, src, context.Limits);
                        }
                    }
                    catch
                    {
                        // Surface unreadable files later when opened.
                    }

                    var childNode = new VfsNode(childId, nodeId, fi.Name, rel, kind, fi.Length, caps, formatId, family);
                    _nodes[childId.Value] = new NodeRecord(childNode, file, rec.HostRoot, null, null, rec.Depth);
                    children.Add(childNode);
                    childIds.Add(childId);
                }

                _childrenCache[nodeId.Value] = childIds;
                return Result<IReadOnlyList<VfsNode>>.Ok(children);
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

                var sessionResult = await EnsureArchiveSessionLockedAsync(nodeId, rec, context).ConfigureAwait(false);
                if (!sessionResult.IsSuccess)
                {
                    return sessionResult.MapFailure<IReadOnlyList<VfsNode>>();
                }

                var (sessionKey, session) = sessionResult.Value;
                var children = new List<VfsNode>();
                var childIds = new List<VfsNodeId>();
                int count = 0;

                await foreach (var entry in session.EnumerateEntriesAsync(context).ConfigureAwait(false))
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    count++;
                    if (count > context.Limits.MaxEntryCount)
                    {
                        return Result<IReadOnlyList<VfsNode>>.Fail(
                            DiagnosticCode.ResourceLimitExceeded,
                            $"Archive entry count exceeds limit ({context.Limits.MaxEntryCount}).",
                            rec.Node.DisplayPath);
                    }

                    var childId = NewNodeId();
                    var caps = entry.Capabilities | ClassifyByExtension(entry.NormalizedPath);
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
                        entry.Metadata);

                    _nodes[childId.Value] = new NodeRecord(childNode, null, rec.HostRoot, sessionKey, entry, rec.Depth + 1);
                    children.Add(childNode);
                    childIds.Add(childId);
                }

                _childrenCache[nodeId.Value] = childIds;
                return Result<IReadOnlyList<VfsNode>>.Ok(children);
            }

            return Result<IReadOnlyList<VfsNode>>.Ok(Array.Empty<VfsNode>());
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask<Result<IBinarySource>> OpenSourceAsync(VfsNodeId nodeId, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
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
    {
        if (!_nodes.TryGetValue(nodeId.Value, out var rec))
        {
            return new HostCompanionResolver(_rootPath);
        }

        if (rec.SessionKey is not null && _sessions.TryGetValue(rec.SessionKey, out var session) && rec.Entry is not null)
        {
            string entryDir = Path.GetDirectoryName(rec.Entry.NormalizedPath.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
            var hostFallback = new HostCompanionResolver(rec.HostRoot);
            return new ArchiveCompanionResolver(session, entryDir.Replace('\\', '/'), hostFallback);
        }

        string currentDir = rec.HostPath is not null
            ? (Directory.Exists(rec.HostPath) ? rec.HostPath : Path.GetDirectoryName(rec.HostPath) ?? rec.HostRoot)
            : rec.HostRoot;

        string relativeDir = Path.GetRelativePath(rec.HostRoot, currentDir);
        if (relativeDir == ".") relativeDir = string.Empty;
        return new HostCompanionResolver(rec.HostRoot, relativeDir);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (_, session) in _sessions)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        _sessions.Clear();
        foreach (var (_, gate) in _nodeLocks)
        {
            gate.Dispose();
        }
        _nodeLocks.Clear();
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

        var sourceResult = await OpenSourceAsync(nodeId, context).ConfigureAwait(false);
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
            if (!opened.IsSuccess)
            {
                return opened.MapFailure<(string, IArchiveSession)>();
            }

            // Ownership transferred to the opened session.
            var session = opened.Value;
            sourceToDispose = null;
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
            if (SafePathValidator.IsReparsePoint(hostRoot))
            {
                error = DiagnosticMessage.Error(DiagnosticCode.PathValidationFailed, $"Host root is a reparse point: {hostRoot}", hostRoot);
                return false;
            }
            error = null;
            return true;
        }

        string rel = Path.GetRelativePath(hostRoot, hostPath);
        var check = SafePathValidator.ResolveSafeFullPath(hostRoot, rel);
        if (!check.IsSuccess)
        {
            error = check.Error;
            return false;
        }

        error = null;
        return true;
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
        var caps = ClassifyByExtension(name);
        if (registry.MatchImage(name, source, limits) is not null)
        {
            caps |= ArchiveEntryCapabilities.PreviewImage;
        }

        if (registry.MatchAudio(name, source, limits) is not null)
        {
            caps |= ArchiveEntryCapabilities.PreviewAudio;
        }

        if (registry.MatchSpriteMetadata(name, source, limits) is not null)
        {
            caps |= ArchiveEntryCapabilities.SpriteMetadata;
        }

        return caps;
    }

    private static ArchiveEntryCapabilities ClassifyByExtension(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".tlg" or ".g00" or ".hg3" or ".wip" or ".pna" or ".rpgmvp" or ".png_" or ".ctex"
                => ArchiveEntryCapabilities.PreviewImage,
            ".wav" or ".ogg" or ".mp3" or ".flac" or ".m4a" or ".rpgmvo" or ".ogg_" or ".rpgmvm" or ".m4a_"
                => ArchiveEntryCapabilities.PreviewAudio,
            ".txt" or ".ks" or ".scn" or ".ast" or ".ipt" or ".json" or ".xml" or ".ini" or ".sinfo" or ".rpy" or ".lua"
                => ArchiveEntryCapabilities.PreviewText,
            ".pimg" or ".pbd" => ArchiveEntryCapabilities.SpriteMetadata | ArchiveEntryCapabilities.PreviewImage,
            ".xp3" or ".pfs" or ".arc" or ".int" or ".pck" or ".ovk" or ".asar" or ".rpa" or ".bundle" or ".unity3d" or ".assets"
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

    private sealed class ArchiveCompanionResolver(
        IArchiveSession session,
        string entryDir,
        HostCompanionResolver fallback) : ICompanionResolver
    {
        private List<ArchiveEntry>? _cachedEntries;
        private readonly SemaphoreSlim _cacheLock = new(1, 1);

        public async ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(referencePath))
            {
                return Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "Companion reference path is empty.");
            }

            var norm = SafePathValidator.NormalizeRelativePath(referencePath);
            if (!norm.IsSuccess)
            {
                return norm.MapFailure<IBinarySource>();
            }

            await EnsureEntriesAsync(context).ConfigureAwait(false);

            string targetName = norm.Value;
            string relativeCandidate = string.IsNullOrEmpty(entryDir) ? targetName : $"{entryDir}/{targetName}";

            var match = _cachedEntries!.FirstOrDefault(e =>
                            string.Equals(e.NormalizedPath.Replace('\\', '/'), relativeCandidate, StringComparison.OrdinalIgnoreCase))
                        ?? _cachedEntries!.FirstOrDefault(e =>
                            string.Equals(e.NormalizedPath.Replace('\\', '/'), targetName, StringComparison.OrdinalIgnoreCase))
                        ?? _cachedEntries!.FirstOrDefault(e =>
                            string.Equals(Path.GetFileName(e.NormalizedPath), Path.GetFileName(targetName), StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                return await session.OpenEntrySourceAsync(match.Id, context).ConfigureAwait(false);
            }

            return await fallback.TryOpenCompanionAsync(targetName, context).ConfigureAwait(false);
        }

        public async ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
        {
            await EnsureEntriesAsync(new OperationContext { CancellationToken = cancellationToken }).ConfigureAwait(false);
            string dir = string.IsNullOrWhiteSpace(directoryOrEmpty) ? entryDir : directoryOrEmpty.Replace('\\', '/').Trim('/');
            return _cachedEntries!
                .Select(e => e.NormalizedPath.Replace('\\', '/'))
                .Where(p => string.Equals(
                    (Path.GetDirectoryName(p) ?? string.Empty).Replace('\\', '/'),
                    dir,
                    StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileName)
                .Where(static n => !string.IsNullOrEmpty(n))
                .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray()!;
        }

        private async ValueTask EnsureEntriesAsync(OperationContext context)
        {
            if (_cachedEntries is not null) return;
            await _cacheLock.WaitAsync(context.CancellationToken).ConfigureAwait(false);
            try
            {
                if (_cachedEntries is not null) return;
                var list = new List<ArchiveEntry>();
                await foreach (var entry in session.EnumerateEntriesAsync(context).ConfigureAwait(false))
                {
                    list.Add(entry);
                    if (list.Count >= context.Limits.MaxEntryCount) break;
                }
                _cachedEntries = list;
            }
            finally
            {
                _cacheLock.Release();
            }
        }
    }
}
