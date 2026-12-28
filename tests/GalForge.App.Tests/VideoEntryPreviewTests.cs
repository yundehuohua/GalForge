using System.Buffers.Binary;
using System.Text;
using GalForge.App.Presentation;
using GalForge.App.ViewModels;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class VideoEntryPreviewTests(ViewModelHost host)
{
    [Fact]
    public Task VideoEntryUsesDedicatedPreviewAndFilter() => host.Run(async (vm, dir) =>
    {
        string folder = Directory.CreateDirectory(Path.Combine(dir, "game")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "movie.bin"), BuildMp4());
        await File.WriteAllTextAsync(Path.Combine(folder, "scenario.ts"), "export const notVideo = true;");
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.txt"), "hello");

        Assert.True(await vm.OpenPathAsync(folder), vm.StatusText);
        var movie = Assert.Single(vm.VisibleEntries, n => n.Name == "movie.bin");
        Assert.True((movie.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0);
        Assert.Equal("视频", UiFormat.KindLabel(movie));
        Assert.Equal("Icon.Video", UiFormat.IconKey(movie));
        Assert.Contains("视频 (1", vm.FilterVideoLabel);

        vm.SelectedFileNode = movie;
        await ViewModelHost.WaitForPreview(vm);

        Assert.Equal(InspectorState.Video, vm.InspectorState);
        Assert.True(vm.HasVideoPreview);
        Assert.True(vm.CanOpenVideoExternally);
        Assert.True(vm.OpenSelectedEntryCommand.CanExecute(null));
        Assert.Contains("原样读取", vm.VideoStatus);
        Assert.Empty(vm.PreviewHex);

        vm.MediaFilterIndex = 3;
        Assert.Equal("movie.bin", Assert.Single(vm.VisibleEntries).Name);
    });

    [Fact]
    public Task LargeArchiveVideoIsDetectedBeforeSelection() => host.Run(async (vm, dir) =>
    {
        string archivePath = Path.Combine(dir, "large.stub");
        await File.WriteAllBytesAsync(archivePath, [1]);

        Assert.True(await vm.OpenPathAsync(archivePath), vm.StatusText);
        var node = Assert.Single(vm.VisibleEntries, n => n.Name == "movie.bin");
        Assert.True((node.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0);
        Assert.Equal(1, vm.CurrentFolderSummary?.Videos);

        vm.SelectedFileNode = node;
        await ViewModelHost.WaitForPreview(vm);

        Assert.Equal(InspectorState.Video, vm.InspectorState);
        Assert.True(vm.HasVideoPreview);
        var promoted = Assert.Single(vm.VisibleEntries, n => n.Name == "movie.bin");
        Assert.True((promoted.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0);
        Assert.Equal("视频", UiFormat.KindLabel(promoted));
        Assert.Contains("视频 (1", vm.FilterVideoLabel);
        Assert.Equal(1, vm.CurrentFolderSummary?.Videos);
        Assert.True(vm.OpenSelectedEntryCommand.CanExecute(null));
    }, configure: registry => registry.AddArchiveFormat(new LargeVideoArchiveFormat()));

    [Fact]
    public Task AudioAndImageIsoMediaAreNotClassifiedAsVideo() => host.Run(async (vm, dir) =>
    {
        string folder = Directory.CreateDirectory(Path.Combine(dir, "game")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "song.m4a"), BuildMp4("M4A "));
        await File.WriteAllBytesAsync(Path.Combine(folder, "voice.wma"), BuildAsf());
        await File.WriteAllBytesAsync(Path.Combine(folder, "icon.avif"), BuildMp4("avif"));

        Assert.True(await vm.OpenPathAsync(folder), vm.StatusText);

        foreach (var name in new[] { "song.m4a", "voice.wma", "icon.avif" })
        {
            var node = Assert.Single(vm.VisibleEntries, n => n.Name == name);
            Assert.True((node.Capabilities & ArchiveEntryCapabilities.PreviewVideo) == 0, name);
        }
        var m4a = Assert.Single(vm.VisibleEntries, n => n.Name == "song.m4a");
        var wma = Assert.Single(vm.VisibleEntries, n => n.Name == "voice.wma");
        Assert.True((m4a.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0);
        Assert.True((wma.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0);
        Assert.Contains("视频 (0", vm.FilterVideoLabel);
    });

    [Fact]
    public Task MeiEntryIsClassifiedAsSpecializedVideoAndExternalHandoffIsDisabled() => host.Run(async (vm, dir) =>
    {
        string folder = Directory.CreateDirectory(Path.Combine(dir, "game")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "opening.mei"), BuildMei());

        Assert.True(await vm.OpenPathAsync(folder), vm.StatusText);
        var node = Assert.Single(vm.VisibleEntries, n => n.Name == "opening.mei");
        Assert.True((node.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0);
        Assert.True((node.Capabilities & ArchiveEntryCapabilities.PreviewImage) == 0);
        Assert.Equal("视频", UiFormat.KindLabel(node));
        Assert.Equal("Icon.Video", UiFormat.IconKey(node));
        Assert.Contains("视频 (1", vm.FilterVideoLabel);

        vm.SelectedFileNode = node;
        await ViewModelHost.WaitForPreview(vm);

        Assert.Equal(InspectorState.Video, vm.InspectorState);
        Assert.True(vm.HasVideoPreview);
        Assert.True(vm.VideoRequiresSpecializedPlayer);
        Assert.False(vm.CanOpenVideoExternally);
        Assert.False(vm.OpenVideoExternallyCommand.CanExecute(null));
        Assert.Contains("MEI", vm.VideoStatus);
        Assert.Contains("仅支持识别", vm.VideoStatus);
        Assert.Contains("专有", vm.PreviewNote ?? string.Empty);
        Assert.Empty(vm.PreviewHex);

        await vm.OpenEntryAsync(node);
        Assert.Equal(InspectorState.Video, vm.InspectorState);
        Assert.True(vm.VideoRequiresSpecializedPlayer);
        Assert.False(vm.CanOpenVideoExternally);
        Assert.Contains("专有", vm.StatusText);
    });

    private static byte[] BuildMei()
    {
        byte[] bytes = new byte[128];
        "Entis\x1a"u8.CopyTo(bytes);
        "Moving Entis Image"u8.CopyTo(bytes.AsSpan(16));
        "Header  "u8.CopyTo(bytes.AsSpan(64));
        return bytes;
    }

    private static byte[] BuildMp4(string brand = "isom")
    {
        byte[] bytes = new byte[512];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, 24);
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        Encoding.ASCII.GetBytes(brand).CopyTo(bytes, 8);
        return bytes;
    }

    private static byte[] BuildAsf()
    {
        byte[] bytes = new byte[64];
        new byte[]
        {
            0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
            0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C
        }.CopyTo(bytes, 0);
        return bytes;
    }

    private sealed class LargeVideoArchiveFormat : IArchiveFormat
    {
        private static readonly byte[] VideoBytes = BuildLargeTransportStream();

        public string FormatId => "archive.test.large-video";
        public string DisplayName => "Large video test archive";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions { get; } = [".stub"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
            => Path.GetExtension(virtualName).Equals(".stub", StringComparison.OrdinalIgnoreCase)
                ? new FormatProbeResult(FormatId, 0.9, ["large video test"])
                : FormatProbeResult.NoMatch(FormatId);

        public ValueTask<Result<IArchiveSession>> OpenAsync(
            string virtualName,
            IBinarySource source,
            OperationContext context)
            => ValueTask.FromResult(Result<IArchiveSession>.Ok(new LargeVideoSession(source, VideoBytes)));

        private static byte[] BuildLargeTransportStream()
        {
            byte[] bytes = new byte[4 * 1024 * 1024 + 4096];
            for (int offset = 0; offset < 4096; offset += 188)
                bytes[offset] = 0x47;
            return bytes;
        }
    }

    private sealed class LargeVideoSession(IBinarySource source, byte[] data) : IArchiveSession
    {
        public string FormatId => "archive.test.large-video";
        public string EngineFamily => "Test";
        public string SourceName => "large.stub";
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.Yield();
            yield return new ArchiveEntry(
                new ArchiveEntryId(1),
                "movie.bin",
                "movie.bin",
                data.LongLength,
                data.LongLength,
                ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
            => ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));

        public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
            => ValueTask.FromResult(Result<Stream>.Ok(new MemoryStream(data, writable: false)));

        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
}
