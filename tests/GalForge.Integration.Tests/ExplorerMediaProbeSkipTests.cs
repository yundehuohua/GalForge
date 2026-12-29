using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.IO;

namespace GalForge.Integration.Tests;

public sealed class ExplorerMediaProbeSkipTests
{
    [Fact]
    public async Task ExplorerListingSkipsContentProbeForDeclaredMediaEntries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-explorer-media-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string archivePath = Path.Combine(tempDir, "sample.stub");
        await File.WriteAllBytesAsync(archivePath, [1]);

        try
        {
            var format = new StubArchiveFormat();
            var registry = new FormatRegistry().AddArchiveFormat(format);
            await using var vfs = (await VirtualFileSystem.OpenForExplorerAsync(tempDir, registry, OperationContext.Default)).Value;

            var rootChildren = await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default);
            Assert.True(rootChildren.IsSuccess, rootChildren.Error?.Message);
            var archiveNode = Assert.Single(rootChildren.Value, n => n.Name == "sample.stub");
            Assert.Equal(VfsNodeKind.Archive, archiveNode.Kind);

            var children = await vfs.ListChildrenAsync(archiveNode.Id, OperationContext.Default);
            Assert.True(children.IsSuccess, children.Error?.Message);

            var image = Assert.Single(children.Value, n => n.Name == "texture.png");
            Assert.Equal(VfsNodeKind.ArchiveEntry, image.Kind);
            Assert.True(image.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage));
            var audio = Assert.Single(children.Value, n => n.Name == "clip.fsb");
            Assert.Equal(VfsNodeKind.ArchiveEntry, audio.Kind);
            Assert.True(audio.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewAudio));

            // Entries without an authoritative media capability are still probed.
            Assert.Equal(["mystery.bin"], format.Session!.OpenedEntries);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class StubArchiveFormat : IArchiveFormat
    {
        public StubArchiveSession? Session { get; private set; }
        public string FormatId => "archive.test.media";
        public string DisplayName => "Media probe test archive";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions { get; } = [".stub"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
            => Path.GetExtension(virtualName).Equals(".stub", StringComparison.OrdinalIgnoreCase)
                ? new FormatProbeResult(FormatId, 0.9, ["test signature"])
                : FormatProbeResult.NoMatch(FormatId);

        public ValueTask<Result<IArchiveSession>> OpenAsync(
            string virtualName,
            IBinarySource source,
            OperationContext context)
        {
            Session = new StubArchiveSession(virtualName, source);
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(Session));
        }
    }

    private sealed class StubArchiveSession(string sourceName, IBinarySource source) : IArchiveSession
    {
        public List<string> OpenedEntries { get; } = [];
        public string FormatId => "archive.test.media";
        public string EngineFamily => "Test";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.Yield();
            yield return new ArchiveEntry(
                new ArchiveEntryId(1), "texture.png", "texture.png", 100, 100,
                ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.PreviewImage);
            yield return new ArchiveEntry(
                new ArchiveEntryId(2), "clip.fsb", "clip.fsb", 100, 100,
                ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.PreviewAudio);
            yield return new ArchiveEntry(
                new ArchiveEntryId(3), "mystery.bin", "mystery.bin", 16, 16,
                ArchiveEntryCapabilities.Extract);
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            string name = entryId.Value switch
            {
                1 => "texture.png",
                2 => "clip.fsb",
                _ => "mystery.bin"
            };
            OpenedEntries.Add(name);
            return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(new byte[16])));
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(entry.OpenRead());
        }

        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
}
