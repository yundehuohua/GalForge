using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.IO;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class BrowseIoTests(ViewModelHost host)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancellingAStalledArchiveKeepsTheLastListingAndIgnoresLateResults(bool nested)
    {
        var format = new CountingArchive { Stall = true };
        return host.Run(async (vm, dir) =>
        {
            string game = Directory.CreateDirectory(Path.Combine(dir, "first")).FullName;
            string other = Directory.CreateDirectory(Path.Combine(dir, "second")).FullName;
            string path = Path.Combine(game, "blocked.slow");
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
            Assert.True(await vm.OpenPathAsync(game));
            var row = Assert.Single(vm.VisibleEntries);
            var root = vm.SelectedTreeNode;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                Task pending = nested ? vm.OpenEntryAsync(row) : vm.OpenPathAsync(path);
                await format.Entered.Task.WaitAsync(timeout.Token);
                while (vm.BrowseStatus == null) await Task.Delay(25, timeout.Token);
                Assert.True(vm.ShowCancelButton);
                Assert.True(vm.ShowIndeterminateProgress);
                vm.CancelActiveOperationCommand.Execute(null);
                await pending.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(vm.ShowCancelButton);
                Assert.Same(row, Assert.Single(vm.VisibleEntries));
                Assert.Same(root, vm.SelectedTreeNode);
                Assert.True(await vm.OpenPathAsync(other));
                Assert.Empty(vm.VisibleEntries);
                Assert.False(format.Release.Task.IsCompleted);
                format.Release.TrySetResult();
                await format.Disposed.Task.WaitAsync(timeout.Token);
                Assert.Equal(other, vm.OpenedRootPath);
                Assert.Empty(vm.VisibleEntries);
            }
            finally { format.Release.TrySetResult(); }
        }, configure: registry => registry.AddArchiveFormat(format));
    }

    [Fact]
    public Task CancellingExtractionOfStalledArchiveUnblocksImmediatelyAndKeepsAppUsable()
    {
        var format = new CountingArchive { Stall = true };
        return host.Run(async (vm, dir) =>
        {
            string game = Directory.CreateDirectory(Path.Combine(dir, "game")).FullName;
            string other = Directory.CreateDirectory(Path.Combine(dir, "other")).FullName;
            string output = Path.Combine(dir, "out");
            await File.WriteAllBytesAsync(Path.Combine(game, "blocked.slow"), [1, 2, 3, 4]);
            Assert.True(await vm.OpenPathAsync(game));
            vm.SelectedFileNode = Assert.Single(vm.VisibleEntries);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                var extract = vm.ExtractSelectedAsync(output);
                await format.Entered.Task.WaitAsync(timeout.Token);
                Assert.True(vm.IsBusy);
                Assert.True(vm.ShowCancelButton);
                vm.CancelActiveOperationCommand.Execute(null);
                await extract.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(vm.IsBusy);
                Assert.False(vm.ShowCancelButton);
                Assert.True(vm.CanOpenRoot);
                Assert.Contains("取消", vm.StatusText);
                Assert.False(Directory.Exists(output));
                Assert.True(await vm.OpenPathAsync(other));
                Assert.Equal(other, vm.OpenedRootPath);
            }
            finally
            {
                format.Release.TrySetResult();
                await format.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }, configure: registry => registry.AddArchiveFormat(format));
    }

    [Fact]
    public Task DeviceLossMidListingDoesNotPublishPartialRowsAndRetryWorks()
    {
        var format = new CountingArchive { Disconnect = true };
        return host.Run(async (vm, dir) =>
        {
            string path = Path.Combine(dir, "interrupted.slow");
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
            Assert.True(await vm.OpenPathAsync(dir));
            var previous = Assert.Single(vm.VisibleEntries);
            Assert.False(await vm.OpenPathAsync(path));
            Assert.Same(previous, Assert.Single(vm.VisibleEntries));
            Assert.True(vm.CanOpenRoot);
            Assert.Contains("磁盘连接", vm.StatusText);
            format.Disconnect = false;
            Assert.True(await vm.OpenPathAsync(path));
            Assert.Equal(1001, vm.VisibleEntries.Count);
        }, configure: registry => registry.AddArchiveFormat(format));
    }

    [Fact]
    public Task OpeningArchiveAutomaticallyInspectsAllReadableEntriesIncludingLargeFiles()
    {
        var format = new CountingArchive();
        return host.Run(async (vm, dir) =>
        {
            string path = Path.Combine(dir, "many.slow");
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
            Assert.True(await vm.OpenPathAsync(path), vm.StatusText);
            Assert.Equal(1001, vm.VisibleEntries.Count);
            Assert.Equal(1001, format.Reads);
            Assert.Equal(1, format.LargeReads);
            await vm.InspectFullyCommand.ExecuteAsync(null);
            Assert.Equal(1001, vm.VisibleEntries.Count);
            Assert.Equal(2002, format.Reads);
            Assert.Equal(2, format.LargeReads);
        }, configure: registry => registry.AddArchiveFormat(format));
    }

    [Fact]
    public Task UnreadableEntryDoesNotStopInspectionOfLaterFiles()
    {
        var format = new CountingArchive { FailOneEntry = true };
        return host.Run(async (vm, dir) =>
        {
            string path = Path.Combine(dir, "partial.slow");
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
            Assert.True(await vm.OpenPathAsync(path), vm.StatusText);
            Assert.Equal(1001, format.Reads);
            Assert.Equal(1001, vm.VisibleEntries.Count);
            Assert.Contains("跳过 1 项", vm.InspectionSummary);
            var last = vm.VisibleEntries.Single(n => n.Name == "1000.unknown");
            Assert.True(last.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage));
            Assert.Equal(1, vm.CurrentFolderSummary?.Images);
        }, configure: registry => registry.AddArchiveFormat(format));
    }

    [Fact]
    public async Task ListingCommonMediaUsesDirectoryMetadataAndReusesTheSnapshot()
    {
        var folder = Directory.CreateTempSubdirectory("galforge-metadata-");
        try
        {
            for (int i = 0; i < 300; i++)
                await File.WriteAllBytesAsync(Path.Combine(folder.FullName, $"asset{i:D4}.png"), [1, 2, 3, 4]);
            var format = new CountingArchive();
            var registry = new FormatRegistry().AddArchiveFormat(format);
            var ctx = OperationContext.Default;
            foreach (bool quick in new[] { true, false })
            {
                format.Probes = 0;
                await using var fs = (await VirtualFileSystem.OpenPathAsync(folder.FullName, registry, ctx, quick)).Value;
                var list = (await fs.ListChildrenAsync(fs.Root.Id, ctx)).Value;
                Assert.Equal(300, list.Count);
                Assert.All(list, n => Assert.True(n.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage)));
                Assert.Same(list, (await fs.ListChildrenAsync(fs.Root.Id, ctx)).Value);
                Assert.Equal(quick ? 0 : 300, format.Probes);
                Assert.Equal("asset0000.png", list[0].Name);
                Assert.Equal(4, list[0].Size);
            }
        }
        finally { folder.Delete(true); }
    }

    private sealed class CountingArchive : IArchiveFormat
    {
        public string FormatId => "test.slow";
        public string DisplayName => "Slow volume";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".slow"];
        public bool Stall;
        public bool Disconnect;
        public bool FailOneEntry;
        public int Reads, LargeReads, Probes;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FormatProbeResult Probe(string name, IBinarySource source, ResourceLimits limits)
        {
            Interlocked.Increment(ref Probes);
            return new(FormatId, name.EndsWith(".slow", StringComparison.Ordinal) ? 1 : 0, []);
        }

        public ValueTask<Result<IArchiveSession>> OpenAsync(string name, IBinarySource source, OperationContext context)
            => ValueTask.FromResult(Result<IArchiveSession>.Ok(new Session(this, source)));

        private sealed class Session(CountingArchive format, IBinarySource source) : IArchiveSession
        {
            public string SourceName => "test.slow";
            public string FormatId => format.FormatId;
            public string EngineFamily => format.EngineFamily;
            public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

            public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
            {
                format.Entered.TrySetResult();
                if (format.Stall) await format.Release.Task; // Deliberately ignores cancellation like a blocked driver.
                for (int i = 0; i <= 1000; i++)
                {
                    if (format.Disconnect && i == 10) throw new IOException("Device disconnected");
                    string name = $"{i}.unknown";
                    yield return new(new(i), name, name, 4, i == 0 ? 1024 * 1024 * 16 : 4, ArchiveEntryCapabilities.Extract);
                }
            }

            public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId id, OperationContext context)
            {
                if (id.Value == 0) format.LargeReads++;
                format.Reads++;
                if (format.FailOneEntry && id.Value == 5) throw new InvalidDataException("Truncated entry");
                byte[] bytes = format.FailOneEntry && id.Value == 1000
                    ? StandardImagePreviewTests.CreatePngBytes(3, 2) : [1, 2, 3, 4];
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(bytes)));
            }

            public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId id, OperationContext context)
                => throw new NotSupportedException();

            public async ValueTask DisposeAsync()
            {
                await source.DisposeAsync();
                format.Disposed.TrySetResult();
            }
        }
    }
}
