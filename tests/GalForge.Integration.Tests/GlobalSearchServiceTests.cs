using System.IO.Compression;
using System.Text;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;

namespace GalForge.Integration.Tests;

public sealed class GlobalSearchServiceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("galforge-search-");
    private readonly FormatRegistry _registry = new FormatRegistry()
        .AddArchiveFormat(new ZipGameArchiveFormat()).AddTextDecoder(new NScripterTextDecoder());

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task FileNamesUseHostSegmentsAndArchivePathsWithoutOpeningPayloads()
    {
        var folder = _root.CreateSubdirectory("part");
        File.WriteAllText(Path.Combine(folder.FullName, "alpha.txt"), "host");
        File.WriteAllBytes(Path.Combine(folder.FullName, "first.zip"), Zip(("inner/Alpha.txt", "content"u8.ToArray())));
        File.WriteAllBytes(Path.Combine(_root.FullName, "second.zip"), Zip(("other/alpha.png", new byte[64])));
        var format = new CountingZip();
        var service = new GlobalSearchService(new FormatRegistry().AddArchiveFormat(format));
        var hits = new List<GlobalSearchHit>();
        var result = await service.SearchAsync(_root.FullName, null, new("alpha"), OperationContext.Default, hits.Add);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(new GlobalSearchSummary(2, 5, 3, false, 0), result.Value);
        Assert.Equal(["part"], Assert.Single(hits, h => h.TargetEntryPath == "alpha.txt").ContainerSegments);
        var inner = Assert.Single(hits, h => h.TargetEntryPath == "inner/Alpha.txt");
        Assert.Equal("Alpha.txt", inner.EntryName);
        Assert.Equal(["part", "first.zip"], inner.ContainerSegments);
        Assert.Equal(["second.zip"], Assert.Single(hits, h => h.TargetEntryPath == "other/alpha.png").ContainerSegments);
        Assert.Equal(0, format.PayloadOpens);
        Assert.Equal(2, format.Disposals);
    }

    [Fact]
    public async Task ProtectedArchivesAreCountedWithoutStoppingTheWalk()
    {
        var format = new CountingZip();
        var service = new GlobalSearchService(new FormatRegistry().AddArchiveFormat(format));
        byte[] contents = Zip(("entry.txt", "test"u8.ToArray()));
        foreach (var name in new[] { "key.zip", "protected.zip", "readable.zip" })
            File.WriteAllBytes(Path.Combine(_root.FullName, name), contents);
        var result = await service.SearchAsync(_root.FullName, null, new("entry"), OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(new GlobalSearchSummary(1, 4, 1, false, 2), result.Value);
        Assert.Equal(1, format.Disposals);
    }

    [Fact]
    public async Task TextSearchDecodesHostAndArchivedUtf8ShiftJisAndWrappedScenarios()
    {
        GalForgeServices.EnsureCodePagesRegistered();
        const string text = "head\r\n  青空 AbC42  \nend";
        var files = new (string Name, byte[] Data)[]
        {
            ("plain.txt", Encoding.UTF8.GetBytes(text)),
            ("legacy.txt", Encoding.GetEncoding(932).GetBytes(text)),
            ("wrapped.ks", WrappedScript(text))
        };
        foreach (var file in files) File.WriteAllBytes(Path.Combine(_root.FullName, file.Name), file.Data);
        File.WriteAllBytes(Path.Combine(_root.FullName, "scripts.zip"), Zip(files));

        var hits = await FindAsync(new("青空 abc", GlobalSearchMode.ScriptText));
        Assert.Equal(6, hits.Count);
        Assert.All(hits, hit =>
        {
            Assert.Equal(2, hit.LineNumber);
            Assert.Equal(8, hit.MatchStartIndex);
            Assert.Equal(6, hit.MatchLength);
            Assert.Equal("青空 AbC42", hit.MatchSnippet);
            if (hit.EntryName == "wrapped.ks")
                Assert.Equal(new NScripterTextDecoder().DisplayName, hit.DecoderFormatName);
        });

        var regex = new GlobalSearchOptions(@"AbC\d+", GlobalSearchMode.ScriptText,
            GlobalSearchScope.CurrentLocation, UseRegex: true, CaseSensitive: true);
        var archived = await FindAsync(regex, ["scripts.zip"]);
        Assert.Equal(3, archived.Count);
        Assert.All(archived, hit =>
        {
            Assert.Equal(["scripts.zip"], hit.ContainerSegments);
            Assert.Equal(11, hit.MatchStartIndex);
            Assert.Equal(5, hit.MatchLength);
        });
        Assert.Empty(await FindAsync(regex with { Query = @"abc\d+" }, ["scripts.zip"]));
    }

    [Fact]
    public async Task SingleArchiveAndNestedScopesKeepEachArchiveEntryAsOneSegment()
    {
        var folder = _root.CreateSubdirectory("part");
        byte[] nested = Zip(("leaf.txt", "needle"u8.ToArray()));
        string archive = Path.Combine(folder.FullName, "outer.zip");
        File.WriteAllBytes(archive, Zip(("one/inner.zip", nested), ("two/inner.zip", nested),
            ("local.txt", "needle"u8.ToArray())));
        File.WriteAllText(Path.Combine(_root.FullName, "root.txt"), "needle");
        var options = new GlobalSearchOptions("needle", GlobalSearchMode.ScriptText, GlobalSearchScope.CurrentLocation);
        string[] segments = ["part", "outer.zip", "two/inner.zip"];
        var leaf = Assert.Single(await FindAsync(options, segments));
        Assert.Equal(segments, leaf.ContainerSegments);
        Assert.Equal("leaf.txt", leaf.TargetEntryPath);
        Assert.Empty(await FindAsync(options, ["part", "outer.zip", "inner.zip"]));
        Assert.Equal(3, (await FindAsync(options, ["part"])).Count);
        Assert.Equal(4, (await FindAsync(options, [])).Count);

        var inside = await FindAsync(options, root: archive);
        Assert.Empty(Assert.Single(inside, h => h.EntryName == "local.txt").ContainerSegments);
        Assert.Equal(2, (await FindAsync(new("leaf.txt"), root: archive)).Count);
        Assert.Empty(await FindAsync(new("leaf.txt", MaxArchiveDepth: 1), root: archive));
    }

    [Fact]
    public async Task RawTextHonorsBomBinaryFiltersLimitsAndPerFileCap()
    {
        const string text = "head\r" + "match match match match match match";
        File.WriteAllBytes(Path.Combine(_root.FullName, "items.zip"), Zip(
            ("plain", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)]),
            ("little.txt", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("match")]),
            ("big.txt", [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes("match")]),
            ("nul.txt", "match\0raw"u8.ToArray()), ("audio.txt", "OggSmatch"u8.ToArray()),
            ("oversize.txt", Encoding.UTF8.GetBytes("match" + new string('a', 1024)))));
        var options = new GlobalSearchOptions("match", GlobalSearchMode.ScriptText, MaxScriptBytes: 256);
        var hits = await FindAsync(options);
        Assert.Equal(7, hits.Count);
        Assert.Equal([5, 11, 17, 23, 29], hits.Where(h => h.EntryName == "plain").Select(h => h.MatchStartIndex!.Value));
        Assert.Contains(hits, h => h.EntryName == "little.txt");
        Assert.Contains(hits, h => h.EntryName == "big.txt");

        var service = new GlobalSearchService(_registry);
        var limited = await service.SearchAsync(_root.FullName, null, options with { MaxResults = 2 }, OperationContext.Default);
        Assert.True(limited.Value.Truncated);
        Assert.Equal(2, limited.Value.MatchesFound);
        var capped = await service.SearchAsync(_root.FullName, null, options with { MaxFilesScanned = 2 }, OperationContext.Default);
        Assert.True(capped.Value.Truncated);
        Assert.Equal(2, capped.Value.FilesScanned);
        Assert.Equal(5, capped.Value.MatchesFound);
    }

    [Theory]
    [InlineData("[", true)]
    [InlineData("  ", false)]
    public async Task InvalidQueryReturnsDiagnostic(string query, bool regex)
    {
        var service = new GlobalSearchService(_registry);
        var result = await service.SearchAsync(_root.FullName, null, new(query, UseRegex: regex), OperationContext.Default);
        Assert.False(result.IsSuccess);
        Assert.Equal(DiagnosticCode.InvalidInput, result.Error?.Code);
    }

    [Fact]
    public async Task CancellationFromFirstHitStopsDeliveryAndDisposesArchive()
    {
        using var cts = new CancellationTokenSource();
        string archive = Path.Combine(_root.FullName, "content.zip");
        File.WriteAllBytes(archive, Zip(("a.txt", "repeat repeat"u8.ToArray())));
        int count = 0;
        var service = new GlobalSearchService(_registry);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SearchAsync(archive, null,
            new("repeat", GlobalSearchMode.ScriptText), new OperationContext { CancellationToken = cts.Token },
            _ => { count++; cts.Cancel(); }));
        Assert.Equal(1, count);
        using var exclusive = File.Open(archive, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.True(exclusive.CanRead);
    }

    [Fact]
    public async Task RootPlainFileIsSearchedWithoutMatchingTheRootArchiveItself()
    {
        string script = Path.Combine(_root.FullName, "root.txt");
        File.WriteAllText(script, "needle");

        var byName = Assert.Single(await FindAsync(new("root"), root: script));
        Assert.Equal("root.txt", byName.EntryName);
        Assert.Equal("root.txt", byName.DisplayLocation);
        Assert.Empty(byName.ContainerSegments);

        var byText = Assert.Single(await FindAsync(new("needle", GlobalSearchMode.ScriptText), root: script));
        Assert.Equal("root.txt", byText.EntryName);
        Assert.Equal(1, byText.LineNumber);
        Assert.Equal("needle", byText.MatchSnippet);

        string archive = Path.Combine(_root.FullName, "content.zip");
        File.WriteAllBytes(archive, Zip(("leaf.txt", "needle"u8.ToArray())));
        Assert.Empty(await FindAsync(new("content"), root: archive));
        Assert.Empty(await FindAsync(new("content.zip"), root: archive));
        Assert.Single(await FindAsync(new("leaf.txt"), root: archive));
        Assert.Single(await FindAsync(new("needle", GlobalSearchMode.ScriptText), root: archive));
    }

    [Fact]
    public async Task NumberedPatchArchivesAreRecursedDespiteTheirLastExtension()
    {
        var format = new CountingZip([".pfs"]);
        var service = new GlobalSearchService(new FormatRegistry().AddArchiveFormat(format));
        File.WriteAllBytes(Path.Combine(_root.FullName, "game.pfs.010"),
            Zip(("patch/scene.txt", "needle"u8.ToArray())));

        var byName = new List<GlobalSearchHit>();
        var nameResult = await service.SearchAsync(_root.FullName, null, new("scene"),
            OperationContext.Default, byName.Add);
        Assert.True(nameResult.IsSuccess, nameResult.Error?.Message);
        Assert.Equal(1, nameResult.Value.ArchivesOpened);
        var nameHit = Assert.Single(byName);
        Assert.Equal(["game.pfs.010"], nameHit.ContainerSegments);
        Assert.Equal("patch/scene.txt", nameHit.TargetEntryPath);

        var byText = new List<GlobalSearchHit>();
        var textResult = await service.SearchAsync(_root.FullName, null,
            new("needle", GlobalSearchMode.ScriptText), OperationContext.Default, byText.Add);
        Assert.True(textResult.IsSuccess, textResult.Error?.Message);
        Assert.Equal(1, textResult.Value.ArchivesOpened);
        Assert.Equal("scene.txt", Assert.Single(byText).EntryName);
    }

    [Fact]
    public async Task ProtectedScriptEntriesAreCountedInScriptMode()
    {
        var format = new CountingZip { ProtectedEntryOpen = true };
        var service = new GlobalSearchService(new FormatRegistry().AddArchiveFormat(format));
        File.WriteAllBytes(Path.Combine(_root.FullName, "scripts.zip"),
            Zip(("secret.ks", "needle"u8.ToArray())));
        var result = await service.SearchAsync(_root.FullName, null,
            new("needle", GlobalSearchMode.ScriptText), OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, result.Value.ProtectedArchivesSkipped);
        Assert.Equal(0, result.Value.MatchesFound);
    }

    private async Task<List<GlobalSearchHit>> FindAsync(GlobalSearchOptions options, string[]? segments = null, string? root = null)
    {
        var hits = new List<GlobalSearchHit>();
        var result = await new GlobalSearchService(_registry).SearchAsync(root ?? _root.FullName, segments,
            options, OperationContext.Default, hits.Add);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(hits.Count, result.Value.MatchesFound);
        return hits;
    }

    private static byte[] Zip(params (string Name, byte[] Data)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in files)
            {
                using var output = zip.CreateEntry(name).Open();
                output.Write(data);
            }
        }
        return stream.ToArray();
    }

    private static byte[] WrappedScript(string text)
    {
        byte[] data = Encoding.Unicode.GetBytes(text);
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)(((data[i] & 0xAA) >> 1) | ((data[i] & 0x55) << 1));
        return [0xFE, 0xFE, 1, 0xFF, 0xFE, .. data];
    }

    private sealed class CountingZip(string[]? extensions = null) : IArchiveFormat
    {
        private readonly ZipGameArchiveFormat _zip = new();
        public int PayloadOpens;
        public int Disposals;
        public bool ProtectedEntryOpen { get; init; }
        public string FormatId => _zip.FormatId;
        public string DisplayName => _zip.DisplayName;
        public string EngineFamily => _zip.EngineFamily;
        public IReadOnlyList<string> KnownExtensions => extensions ?? _zip.KnownExtensions;
        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            _zip.Probe(virtualName, source, limits);

        public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
        {
            if (virtualName == "key.zip") return Result<IArchiveSession>.Fail(DiagnosticCode.KeyRequired, "Missing key");
            if (virtualName == "protected.zip") return Result<IArchiveSession>.Fail(DiagnosticCode.ProtectedResource, "Protected");
            var opened = await _zip.OpenAsync(virtualName, source, context);
            return opened.IsSuccess ? Result<IArchiveSession>.Ok(new Session(this, opened.Value)) : opened;
        }

        private sealed class Session(CountingZip owner, IArchiveSession inner) : IArchiveSession
        {
            public string FormatId => inner.FormatId;
            public string EngineFamily => inner.EngineFamily;
            public string SourceName => inner.SourceName;
            public IReadOnlyDictionary<string, string> Metadata => inner.Metadata;
            public IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context) =>
                inner.EnumerateEntriesAsync(context);

            public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
            {
                owner.PayloadOpens++;
                if (owner.ProtectedEntryOpen)
                    return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.ProtectedResource, "Protected"));
                return inner.OpenEntrySourceAsync(entryId, context);
            }

            public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
            {
                owner.PayloadOpens++;
                if (owner.ProtectedEntryOpen)
                    return ValueTask.FromResult(Result<Stream>.Fail(DiagnosticCode.ProtectedResource, "Protected"));
                return inner.OpenEntryStreamAsync(entryId, context);
            }

            public ValueTask DisposeAsync()
            {
                owner.Disposals++;
                return inner.DisposeAsync();
            }
        }
    }
}
