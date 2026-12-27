using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.Integration.Tests;

public sealed class UnavailableArchiveEntryTests
{
    [Fact]
    public async Task VirtualFileSystemDoesNotReclassifyUnavailableImageEntries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-unavailable-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string archivePath = Path.Combine(tempDir, "test.stub");
        await File.WriteAllBytesAsync(archivePath, [1]);

        try
        {
            var registry = new FormatRegistry().AddArchiveFormat(new StubArchiveFormat());
            await using var vfs = (await VirtualFileSystem.OpenPathAsync(archivePath, registry, OperationContext.Default)).Value;
            var children = await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default);
            Assert.True(children.IsSuccess, children.Error?.Message);

            var entry = Assert.Single(children.Value, x => x.Name == "broken.elg");
            Assert.Equal(ArchiveEntryCapabilities.None, entry.Capabilities);
            Assert.Equal("不可提取", entry.Metadata!["unavailableReason"]);
            var empty = Assert.Single(children.Value, x => x.Name == "empty.eri");
            Assert.Equal(ArchiveEntryCapabilities.Extract, empty.Capabilities);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class StubArchiveFormat : IArchiveFormat
    {
        public string FormatId => "archive.test.unavailable";
        public string DisplayName => "Unavailable test archive";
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
            => ValueTask.FromResult(Result<IArchiveSession>.Ok(new StubArchiveSession(virtualName, source)));
    }

    private sealed class StubArchiveSession(string sourceName, IBinarySource source) : IArchiveSession
    {
        public string FormatId => "archive.test.unavailable";
        public string EngineFamily => "Test";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.Yield();
            yield return new ArchiveEntry(new ArchiveEntryId(1), "empty.eri", "empty.eri", 0, 0,
                ArchiveEntryCapabilities.Extract);
            yield return new ArchiveEntry(
                new ArchiveEntryId(0),
                "broken.elg",
                "broken.elg",
                10,
                10,
                ArchiveEntryCapabilities.None,
                Metadata: new Dictionary<string, string> { ["unavailableReason"] = "不可提取" });
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
            => ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MalformedData, "Unavailable."));

        public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
            => ValueTask.FromResult(Result<Stream>.Fail(DiagnosticCode.MalformedData, "Unavailable."));

        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
}
