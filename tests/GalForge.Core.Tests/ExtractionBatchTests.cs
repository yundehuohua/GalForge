using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Extraction;
using GalForge.Infrastructure.IO;
using GalForge.Studio;

namespace GalForge.Core.Tests;

public sealed class ExtractionBatchTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("galforge-batch-");
    private string Output => Path.Combine(_root.FullName, "out");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultipleFramesCountAsOneSourceAndNeverFallBackAfterAWriteFailure(bool blockFirst)
    {
        Directory.CreateDirectory(Output);
        string first = Path.Combine(Output, "sheet_000.png");
        if (blockFirst) await File.WriteAllTextAsync(first, "keep");

        var summary = await ExtractAsync("sheet.frames", new ExtractionOptions(Overwrite: false));

        Assert.Equal(blockFirst ? 0 : 1, summary.Succeeded);
        Assert.Equal(blockFirst ? 1 : 0, summary.Failed);
        Assert.True(File.Exists(first));
        if (blockFirst) Assert.Equal("keep", await File.ReadAllTextAsync(first));
        Assert.True(File.Exists(Path.Combine(Output, "sheet_001.png")));
        Assert.False(File.Exists(Path.Combine(Output, "sheet.frames")));
    }

    [Theory]
    [InlineData("folder/cOm1.part.frames", "folder/_cOm1.part.frames")]
    [InlineData("NUL/COM10.frames", "_NUL/COM10.frames")]
    [InlineData("日本語\\./絵?.frames", "日本語/絵？.frames")]
    [InlineData("/./one//../two./file*.frames. ", "one/_/two/file＊.frames")]
    public async Task FailedDecodeKeepsOriginalBytesUnderASafeName(string path, string expected)
    {
        var summary = await ExtractAsync(path, new ExtractionOptions(), failDecode: true);

        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(0, summary.Failed);
        Assert.Contains(summary.Diagnostics, d => d.Code == DiagnosticCode.MalformedData);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(Output, expected)));
    }

    [Fact]
    public async Task FlattenedNamesCannotOverwriteEachOtherEvenWhenOverwriteIsEnabled()
    {
        string input = Path.Combine(_root.FullName, "input.bin");
        await File.WriteAllTextAsync(input, "original");
        var registry = new FormatRegistry();
        var exporter = new ExtractionOrchestrator(registry, new AtomicFileExtractionService(), new SkiaSpriteCompositor());
        var context = OperationContext.Default;
        await using var vfs = (await VirtualFileSystem.OpenPathAsync(input, registry, context)).Value;
        var first = vfs.Root with { Name = "part.bin", DisplayPath = "a/part.bin" };
        var second = vfs.Root with { Name = "PART.bin", DisplayPath = "b/PART.bin" };
        var options = new ExtractionOptions(DecodeImagesToPng: false, Overwrite: true,
            PreserveDirectoryStructure: false, DecodeAudioToStandard: false, DecodeScriptsToText: false);

        var summary = await exporter.ExtractNodesAsync(vfs, [first, second], Output, options, context);

        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(DiagnosticCode.CollisionDetected, Assert.Single(summary.Diagnostics).Code);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(Output, "part.bin")));
    }

    [Fact]
    public async Task UnexpectedDecoderExceptionKeepsTheOriginalAndContinuesTheBatch()
    {
        var summary = await ExtractPairAsync(new NotSupportedException("Unexpected decoder state"));

        Assert.Equal(2, summary.Succeeded);
        Assert.Equal(0, summary.Failed);
        var diagnostic = Assert.Single(summary.Diagnostics);
        Assert.Equal(DiagnosticCode.MalformedData, diagnostic.Code);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(Output, "bad.frames")));
        Assert.True(File.Exists(Path.Combine(Output, "good.png")));
    }

    [Fact]
    public async Task DecoderCancellationStillStopsTheBatch()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ExtractPairAsync(new OperationCanceledException()));

        Assert.False(File.Exists(Path.Combine(Output, "bad.frames")));
        Assert.False(File.Exists(Path.Combine(Output, "good.png")));
    }

    [Fact]
    public async Task EntryThatThrowsWhileOpeningDoesNotAbortTheBatch()
    {
        string input = Path.Combine(_root.FullName, "game.faulty");
        await File.WriteAllTextAsync(input, "archive");
        var registry = new FormatRegistry().AddArchiveFormat(new FaultyArchive());
        var exporter = new ExtractionOrchestrator(registry, new AtomicFileExtractionService(), new SkiaSpriteCompositor());
        var context = OperationContext.Default;
        await using var vfs = (await VirtualFileSystem.OpenPathAsync(input, registry, context)).Value;
        var listing = await vfs.ListChildrenAsync(vfs.Root.Id, context);
        Assert.True(listing.IsSuccess, listing.Error?.Message);
        Assert.Equal(2, listing.Value.Count);

        var summary = await exporter.ExtractNodesAsync(vfs, listing.Value, Output, new ExtractionOptions(), context);

        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, Assert.Single(summary.Diagnostics).Code);
        var written = Assert.Single(Directory.GetFiles(Output, "*", SearchOption.AllDirectories));
        Assert.Equal("good.bin", Path.GetFileName(written));
    }

    private async Task<ExtractionSummary> ExtractPairAsync(Exception badFileError)
    {
        string input = Path.Combine(_root.FullName, "sheet.frames");
        await File.WriteAllTextAsync(input, "original");
        var registry = new FormatRegistry().AddImageDecoder(new ThrowingDecoder(badFileError));
        var exporter = new ExtractionOrchestrator(registry, new AtomicFileExtractionService(), new SkiaSpriteCompositor());
        var context = OperationContext.Default;
        await using var vfs = (await VirtualFileSystem.OpenPathAsync(input, registry, context)).Value;
        var bad = vfs.Root with { Name = "bad.frames", DisplayPath = "bad.frames" };
        var good = vfs.Root with { Name = "good.frames", DisplayPath = "good.frames" };
        return await exporter.ExtractNodesAsync(vfs, [bad, good], Output, new ExtractionOptions(), context);
    }

    private async Task<ExtractionSummary> ExtractAsync(string path, ExtractionOptions options, bool failDecode = false)
    {
        string input = Path.Combine(_root.FullName, "sheet.frames");
        await File.WriteAllTextAsync(input, "original");
        var registry = new FormatRegistry().AddImageDecoder(new FrameDecoder(failDecode));
        var exporter = new ExtractionOrchestrator(registry, new AtomicFileExtractionService(), new SkiaSpriteCompositor());
        var context = OperationContext.Default;
        await using var vfs = (await VirtualFileSystem.OpenPathAsync(input, registry, context)).Value;
        var node = vfs.Root with { DisplayPath = path };
        return await exporter.ExtractNodesAsync(vfs, [node], Output, options, context);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class FaultyArchive : IArchiveFormat
    {
        public string FormatId => "archive.test.faulty";
        public string DisplayName => "Test faulty archive";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".faulty"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            virtualName.EndsWith(".faulty", StringComparison.Ordinal)
                ? new(FormatId, 1, ["Synthetic archive"])
                : FormatProbeResult.NoMatch(FormatId);

        public ValueTask<Result<IArchiveSession>> OpenAsync(
            string virtualName, IBinarySource source, OperationContext context) =>
            ValueTask.FromResult(Result<IArchiveSession>.Ok(new Session(virtualName, source)));

        private sealed class Session(string name, IBinarySource source) : IArchiveSession
        {
            private static readonly string[] Names = ["bad.bin", "good.bin"];

            public string FormatId => "archive.test.faulty";
            public string EngineFamily => "Test";
            public string SourceName => name;
            public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

            public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
            {
                await Task.CompletedTask;
                for (int i = 0; i < Names.Length; i++)
                    yield return new(new(i), Names[i], Names[i], 4, 4, ArchiveEntryCapabilities.Extract);
            }

            public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context) =>
                entryId.Value == 0
                    ? throw new OutOfMemoryException("Declared size is too large")
                    : ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(new byte[] { 1, 2, 3, 4 })));

            public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context) =>
                throw new NotSupportedException();

            public ValueTask DisposeAsync() => source.DisposeAsync();
        }
    }

    private sealed class ThrowingDecoder(Exception error) : IImageDecoder
    {
        public string FormatId => "test.throwing";
        public string DisplayName => "Test throwing decoder";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".frames"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            new(FormatId, 1, ["Synthetic frames"]);

        public ValueTask<Result<DecodedImageSet>> DecodeAsync(
            string virtualName, IBinarySource source, OperationContext context) =>
            virtualName == "bad.frames"
                ? throw error
                : ValueTask.FromResult(Result<DecodedImageSet>.Ok(
                    new DecodedImageSet([new DecodedImage(1, 1, [255, 0, 0, 255])])));
    }

    private sealed class FrameDecoder(bool fail) : IImageDecoder
    {
        public string FormatId => "test.frames";
        public string DisplayName => "Test frames";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".frames"];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            new(FormatId, 1, ["Synthetic frames"]);

        public ValueTask<Result<DecodedImageSet>> DecodeAsync(
            string virtualName, IBinarySource source, OperationContext context) =>
            ValueTask.FromResult(fail
                ? Result<DecodedImageSet>.Fail(DiagnosticCode.MalformedData, "Invalid frame")
                : Result<DecodedImageSet>.Ok(new DecodedImageSet([
                    new DecodedImage(1, 1, [255, 0, 0, 255]),
                    new DecodedImage(1, 1, [0, 255, 0, 255])
                ])));
    }
}
