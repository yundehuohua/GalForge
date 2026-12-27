using System.Buffers.Binary;
using System.Text;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Integration.Tests;

public sealed class VideoClassificationPipelineTests
{
    [Fact]
    public async Task ArchiveEntriesAreClassifiedAndExtractedWithoutChangingVideoBytes()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-video-pipeline-{Guid.NewGuid():N}");
        string output = Path.Combine(root, "out");
        Directory.CreateDirectory(root);
        try
        {
            string archivePath = Path.Combine(root, "videos.stub");
            await File.WriteAllBytesAsync(archivePath, [1]);
            var format = new StubVideoArchiveFormat();
            using var services = GalForgeServices.BuildServiceProvider();
            FormatRegistry registry = services.GetRequiredService<FormatRegistry>();
            registry.AddArchiveFormat(format);
            var context = new OperationContext();

            var opened = await VirtualFileSystem.OpenPathAsync(archivePath, registry, context);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var vfs = opened.Value;
            var listed = await vfs.ListChildrenAsync(vfs.Root.Id, context);
            Assert.True(listed.IsSuccess, listed.Error?.Message);

            VfsNode movie = Assert.Single(listed.Value, n => n.Name == "movie.bin");
            Assert.True((movie.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0);
            Assert.True((movie.Capabilities & ArchiveEntryCapabilities.PreviewAudio) == 0);
            Assert.True((movie.Capabilities & ArchiveEntryCapabilities.PreviewImage) == 0);

            VfsNode transport = Assert.Single(listed.Value, n => n.Name == "real.ts");
            Assert.True((transport.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0);
            VfsNode text = Assert.Single(listed.Value, n => n.Name == "clip.TS");
            Assert.True((text.Capabilities & ArchiveEntryCapabilities.PreviewVideo) == 0);
            VfsNode shiinaAudio = Assert.Single(listed.Value, n => n.Name == "music.ogv");
            Assert.True((shiinaAudio.Capabilities & ArchiveEntryCapabilities.PreviewVideo) == 0);
            VfsNode theora = Assert.Single(listed.Value, n => n.Name == "movie.ogv");
            Assert.True((theora.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0);

            ExtractionOrchestrator orchestrator = services.GetRequiredService<ExtractionOrchestrator>();
            var summary = await orchestrator.ExtractNodesAsync(
                vfs,
                [movie],
                output,
                new ExtractionOptions(DecodeImagesToPng: false, DecodeAudioToStandard: false, DecodeScriptsToText: false),
                context);

            Assert.Equal(1, summary.Succeeded);
            Assert.Equal(0, summary.Failed);
            Assert.Equal(
                format.Entries[1],
                await File.ReadAllBytesAsync(Path.Combine(output, "movie.bin")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class StubVideoArchiveFormat : IArchiveFormat
    {
        public string FormatId => "archive.test.video";
        public string DisplayName => "Video test archive";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions { get; } = [".stub"];

        public Dictionary<long, byte[]> Entries { get; } = new()
        {
            [1] = BuildMp4(),
            [2] = Encoding.UTF8.GetBytes("export const notVideo = true;"),
            [3] = BuildTransportStream(),
            [4] = "OGV\u0000"u8.ToArray(),
            [5] = BuildTheora()
        };

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
            => Path.GetExtension(virtualName).Equals(".stub", StringComparison.OrdinalIgnoreCase)
                ? new FormatProbeResult(FormatId, 0.9, ["test video archive"])
                : FormatProbeResult.NoMatch(FormatId);

        public ValueTask<Result<IArchiveSession>> OpenAsync(
            string virtualName,
            IBinarySource source,
            OperationContext context)
            => ValueTask.FromResult(Result<IArchiveSession>.Ok(new StubSession(source, Entries)));

        private static byte[] BuildMp4()
        {
            byte[] bytes = new byte[256];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, 24);
            "ftyp"u8.CopyTo(bytes.AsSpan(4));
            "isom"u8.CopyTo(bytes.AsSpan(8));
            for (int i = 16; i < bytes.Length; i++) bytes[i] = (byte)i;
            return bytes;
        }

        private static byte[] BuildTransportStream()
        {
            byte[] bytes = new byte[188 * 3];
            bytes[0] = bytes[188] = bytes[376] = 0x47;
            return bytes;
        }

        private static byte[] BuildTheora()
        {
            byte[] packet = new byte[7];
            packet[0] = 0x80;
            "theora"u8.CopyTo(packet.AsSpan(1));
            byte[] bytes = new byte[27 + 1 + packet.Length];
            "OggS"u8.CopyTo(bytes);
            bytes[5] = 0x02;
            bytes[26] = 1;
            bytes[27] = (byte)packet.Length;
            packet.CopyTo(bytes, 28);
            return bytes;
        }
    }

    private sealed class StubSession(IBinarySource source, IReadOnlyDictionary<long, byte[]> entries) : IArchiveSession
    {
        public string FormatId => "archive.test.video";
        public string EngineFamily => "Test";
        public string SourceName => "videos.stub";
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.Yield();
            yield return Entry(1, "movie.bin");
            yield return Entry(2, "clip.TS");
            yield return Entry(3, "real.ts");
            yield return Entry(4, "music.ogv");
            yield return Entry(5, "movie.ogv");
        }

        private ArchiveEntry Entry(long id, string name)
        {
            long size = entries[id].Length;
            return new ArchiveEntry(
                new ArchiveEntryId(id),
                name,
                name,
                size,
                size,
                ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
            => ValueTask.FromResult(Result<IBinarySource>.Ok(new MemorySource(entries[entryId.Value])));

        public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
            => ValueTask.FromResult(Result<Stream>.Ok(new MemoryStream(entries[entryId.Value], writable: false)));

        public ValueTask DisposeAsync() => source.DisposeAsync();
    }

    private sealed class MemorySource(byte[] data) : IBinarySource
    {
        public long Length => data.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            if (offset < 0 || offset >= data.Length || destination.Length == 0) return 0;
            int count = (int)Math.Min(destination.Length, data.Length - offset);
            data.AsSpan((int)offset, count).CopyTo(destination);
            return count;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long length)
            => new MemorySource(data.AsSpan((int)offset, (int)length).ToArray());

        public Stream OpenRead() => new MemoryStream(data, writable: false);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
