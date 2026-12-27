using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.IO;

namespace GalForge.Core.Tests;

public sealed class VfsLifetimeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly TestFormat _format = new();
    private static readonly OperationContext Context = OperationContext.Default;

    public void Dispose() => _dir.Delete(true);

    private async Task<VirtualFileSystem> OpenAsync()
    {
        var path = Path.Combine(_dir.FullName, "outer.arc");
        await File.WriteAllBytesAsync(path, [1]);
        return (await VirtualFileSystem.OpenPathAsync(path, new FormatRegistry().AddArchiveFormat(_format), Context)).Value;
    }

    [Fact]
    public async Task FailedAndCancelledListingsDoNotPublishPartialChildren()
    {
        await using var vfs = await OpenAsync();
        var small = new OperationContext { Limits = ResourceLimits.Default with { MaxEntryCount = 1 } };
        var fail = await vfs.ListChildrenAsync(vfs.Root.Id, small);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, fail.Error!.Code);
        Assert.False((await vfs.GetNodeAsync(new("n1"))).IsSuccess);
        using var cancel = new CancellationTokenSource();
        _format.AfterFirst = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await vfs.ListChildrenAsync(vfs.Root.Id, new OperationContext { CancellationToken = cancel.Token }));
        Assert.False((await vfs.GetNodeAsync(new("n2"))).IsSuccess);
        _format.AfterFirst = null;
        var children = (await vfs.ListChildrenAsync(vfs.Root.Id, Context)).Value;
        Assert.Equal(4, children.Count);
        Assert.Same(children, (await vfs.ListChildrenAsync(vfs.Root.Id, Context)).Value);
    }

    [Fact]
    public async Task SharedIndexPreservesRelativeRootBasenameAndOffsetPrecedence()
    {
        await using var vfs = await OpenAsync();
        var nodes = (await vfs.ListChildrenAsync(vfs.Root.Id, Context)).Value;
        var first = vfs.CreateCompanionResolver(nodes[0].Id);
        var second = vfs.CreateCompanionResolver(nodes[1].Id);
        using var relative = (await first.TryOpenCompanionAsync("A.TXT", Context)).Value;
        using var root = (await second.TryOpenCompanionAsync("a.txt", Context)).Value;
        using var basename = (await second.TryOpenCompanionAsync("missing/a.txt", Context)).Value;
        using var offset = (await ((IArchiveOffsetResolver)first).TryOpenAtOffsetAsync(42, Context)).Value;
        Assert.Equal(3, relative.ReadUInt8(0));
        Assert.Equal(2, root.ReadUInt8(0));
        Assert.Equal(2, basename.ReadUInt8(0));
        Assert.Equal(4, offset.ReadUInt8(0));
        Assert.Equal(new[] { "a.txt", "seed.txt" }, await first.ListSiblingsAsync(""));
        Assert.Equal(1, _format.Enumerations);
    }

    [Fact]
    public async Task InvalidatingNestedArchiveKeepsRetryIdAndParentDisposesDescendantsFirst()
    {
        await using var vfs = await OpenAsync();
        var nodes = (await vfs.ListChildrenAsync(vfs.Root.Id, Context)).Value;
        var inner = nodes[^1];
        var leaf = Assert.Single((await vfs.ListChildrenAsync(inner.Id, Context)).Value);
        var resolver = vfs.CreateCompanionResolver(leaf.Id);
        using var sibling = (await resolver.TryOpenCompanionAsync("a.txt", Context)).Value;
        Assert.Equal(2, sibling.ReadUInt8(0));
        await vfs.InvalidateArchiveAsync(inner.Id);
        Assert.False((await vfs.GetNodeAsync(leaf.Id)).IsSuccess);
        Assert.True((await vfs.GetNodeAsync(inner.Id)).IsSuccess);
        var replacement = Assert.Single((await vfs.ListChildrenAsync(inner.Id, Context)).Value);
        Assert.False((await resolver.TryOpenCompanionAsync("a.txt", Context)).IsSuccess);
        await vfs.InvalidateArchiveAsync(vfs.Root.Id);
        Assert.False((await vfs.GetNodeAsync(replacement.Id)).IsSuccess);
        Assert.False((await vfs.GetNodeAsync(inner.Id)).IsSuccess);
        Assert.Equal(new[] { "inner.arc", "inner.arc", "outer.arc" }, _format.Disposed);
    }

    [Fact]
    public async Task RefreshCanBeCancelledWhileWaitingForAStalledReader()
    {
        await using var vfs = await OpenAsync();
        var nodes = (await vfs.ListChildrenAsync(vfs.Root.Id, Context)).Value;
        var resolver = vfs.CreateCompanionResolver(nodes[0].Id);
        _format.BlockOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = resolver.TryOpenCompanionAsync("a.txt", Context).AsTask();
        using var stop = new CancellationTokenSource();
        try
        {
            var refresh = vfs.InvalidateArchiveAsync(vfs.Root.Id, stop.Token).AsTask();
            Assert.False(refresh.IsCompleted);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Same(nodes, (await vfs.ListChildrenAsync(vfs.Root.Id, Context)).Value);
        }
        finally { _format.BlockOpen.SetResult(); }
        using var source = (await pending).Value;
    }

    [Fact]
    public async Task ConcurrentDisposeWaitsForBorrowedResolverOperation()
    {
        await using var vfs = await OpenAsync();
        var nodes = (await vfs.ListChildrenAsync(vfs.Root.Id, Context)).Value;
        var resolver = vfs.CreateCompanionResolver(nodes[0].Id);
        _format.BlockOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = resolver.TryOpenCompanionAsync("a.txt", Context).AsTask();
        var first = vfs.DisposeAsync().AsTask();
        var second = vfs.DisposeAsync().AsTask();
        try
        {
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.Empty(_format.Disposed);
        }
        finally { _format.BlockOpen.SetResult(); }
        using var result = (await pending).Value;
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(_format.Disposed);
        Assert.False((await resolver.TryOpenCompanionAsync("a.txt", Context)).IsSuccess);
    }

    private sealed class TestFormat : IArchiveFormat
    {
        public string FormatId => "test";
        public string EngineFamily => "Test";
        public string DisplayName => "Test";
        public IReadOnlyList<string> KnownExtensions => [".arc"];
        public int Enumerations;
        public readonly List<string> Disposed = [];
        public Action? AfterFirst;
        public TaskCompletionSource? BlockOpen;

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
            => new(FormatId, 1, []);

        public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
            => ValueTask.FromResult(Result<IArchiveSession>.Ok(new Session(this, virtualName, source)));

        private sealed class Session(TestFormat format, string name, IBinarySource owner) : IArchiveSession
        {
            public string FormatId => format.FormatId;
            public string EngineFamily => format.EngineFamily;
            public string SourceName => name;
            public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

            public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
            {
                await Task.CompletedTask;
                format.Enumerations++;
                string[] paths = name == "outer.arc" ? ["dir/seed.txt", "a.txt", "dir/a.txt", "inner.arc"] : ["leaf.txt"];
                for (int i = 0; i < paths.Length; i++)
                {
                    yield return new(new(i + 1), paths[i], paths[i], 1, 1, ArchiveEntryCapabilities.Extract,
                        Metadata: i == 3 ? new Dictionary<string, string> { ["archiveOffset"] = "42" } : null);
                    if (i == 0) format.AfterFirst?.Invoke();
                }
            }

            public async ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
            {
                if (format.BlockOpen is { } block) await block.Task;
                return Result<IBinarySource>.Ok(new MemoryBinarySource(new byte[] { (byte)entryId.Value }));
            }

            public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
                => throw new NotSupportedException();

            public ValueTask DisposeAsync()
            {
                format.Disposed.Add(name);
                return owner.DisposeAsync();
            }
        }
    }
}
