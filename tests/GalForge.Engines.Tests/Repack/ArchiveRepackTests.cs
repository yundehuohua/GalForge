using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Engines.Tests.Repack;

public sealed class ArchiveRepackTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("GalForge-Repack-");
    private readonly ServiceProvider _services = GalForgeServices.BuildServiceProvider();
    private FormatRegistry Registry => _services.GetRequiredService<FormatRegistry>();
    private ArchiveRepackService Service => _services.GetRequiredService<ArchiveRepackService>();
    private string Input => _root.CreateSubdirectory("input").FullName;
    private string Output(string name) => Path.Combine(_root.FullName, name);

    public void Dispose()
    {
        _services.Dispose();
        _root.Delete(recursive: true);
    }

    [Theory]
    [InlineData("archive.xp3", "data.xp3", true)]
    [InlineData("archive.xp3", "data.xp3", false)]
    [InlineData("archive.zip", "data.zip", true)]
    [InlineData("archive.zip", "data.zip", false)]
    [InlineData("archive.artemis.pfs", "data.pfs", false)]
    [InlineData("archive.artemis.pfs", "data.pfs", false, "v6")]
    [InlineData("archive.bgi.arc", "data.arc", false)]
    [InlineData("archive.bgi.arc", "data.arc", false, "arc20")]
    [InlineData("archive.advhd.arc", "data.arc", false)]
    [InlineData("archive.advhd.arc", "Model.ar2", false)]
    [InlineData("archive.catsystem2.int", "data.int", false)]
    [InlineData("archive.nscripter.nsa", "data.nsa", false)]
    [InlineData("archive.renpy.rpa", "data.rpa", false)]
    [InlineData("archive.godot.pck", "data.pck", false)]
    public async Task RoundTripsThroughRegisteredReader(string id, string file, bool compress, string? variant = null)
    {
        var expected = new Dictionary<string, byte[]>
        {
            ["z/空.txt"] = [],
            ["日/絵.bin"] = Enumerable.Range(0, 131077).Select(i => (byte)(i % 193)).ToArray(),
            ["abc.txt"] = "Wikipedia"u8.ToArray()
        };
        if (id is not ("archive.bgi.arc" or "archive.nscripter.nsa" or "archive.catsystem2.int"))
            expected["nested/场景/朝🌅.txt"] = "おはよう"u8.ToArray();
        if (id == "archive.advhd.arc")
        {
            expected["script/test.ws2"] = [0, 1, 2, 128, 255];
            expected["config.json"] = "{\"id\":1}"u8.ToArray();
            expected["texture.psp"] = expected["日/絵.bin"];
        }
        if (variant == "arc20") expected["long/path/名前が長い.dat"] = [3, 4, 5];
        foreach (var (name, data) in expected)
        {
            string path = Path.Combine(Input, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
        }

        string output = Output(file);
        long total = expected.Values.Sum(x => x.LongLength);
        var progress = new List<OperationProgress>();
        var context = new OperationContext { Progress = new InlineProgress(progress.Add) };
        var repack = await Service.RepackAsync(Input, output, id, new(compress, variant), context: context);
        Assert.True(repack.IsSuccess, repack.Error?.Message);
        Assert.Equal(new ArchiveRepackSummary(id, output, expected.Count, total, new FileInfo(output).Length), repack.Value);
        Assert.Equal(total, progress.Last(p => p.Stage == "pack.write").Completed);
        byte[] header = File.ReadAllBytes(output);
        if (id == "archive.bgi.arc")
            Assert.Equal(variant == "arc20" ? "BURIKO ARC20" : "PackFile    ", Encoding.ASCII.GetString(header, 0, 12));
        if (id == "archive.artemis.pfs")
            Assert.Equal(variant == "v6" ? "pf6" : "pf8", Encoding.ASCII.GetString(header, 0, 3));
        if (id == "archive.xp3")
        {
            Assert.Equal(23L, BitConverter.ToInt64(header, 11));
            Assert.Equal(0x80, header[23]);
        }
        if (id == "archive.zip")
        {
            Assert.Equal(0x800, BitConverter.ToUInt16(header, 6) & 0x800);
            Assert.Equal(compress ? 8 : 0, BitConverter.ToUInt16(header, 8));
            Assert.Equal(0xadaac02eu, BitConverter.ToUInt32(header, 14)); // CRC-32 of "Wikipedia"
        }
        if (id == "archive.godot.pck")
        {
            Assert.Equal(2, BitConverter.ToInt32(header, 4));
            int nameSize = BitConverter.ToInt32(header, 100);
            Assert.Equal(MD5.HashData(expected["abc.txt"]), header.AsSpan(120 + nameSize, 16).ToArray());
        }

        using var source = new FileBinarySource(output);
        var reader = Assert.Single(Registry.ArchiveFormats, f => f.FormatId == (id == "archive.nscripter.nsa" ? "archive.nscripter" : id));
        Assert.True(reader.Probe(file, source, context.Limits).IsMatch);
        var opened = await reader.OpenAsync(file, source, context);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var archive = opened.Value;
        await foreach (var item in archive.EnumerateEntriesAsync(context))
        {
            Assert.True(expected.Remove(item.NormalizedPath, out byte[]? bytes), item.NormalizedPath);
            Assert.Equal(bytes.LongLength, item.UnpackedSize);
            if (id == "archive.xp3" && item.NormalizedPath == "abc.txt")
                Assert.Equal("11E60398", item.Metadata!["adlr"]);
            if (id is "archive.xp3" or "archive.zip" && item.NormalizedPath == "日/絵.bin")
                Assert.Equal(compress, item.PackedSize < item.UnpackedSize);
            var read = await archive.OpenEntryStreamAsync(item.Id, context);
            Assert.True(read.IsSuccess, read.Error?.Message);
            await using var stream = read.Value;
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
        }
        Assert.Empty(expected);
    }

    [Fact]
    public async Task InfersUniqueExtensionsAndRequiresExplicitChoiceForArc()
    {
        Assert.Equal(9, Registry.ArchiveWriters.Count);
        Assert.Equal("archive.zip", Registry.FindArchiveWriter("ZIP")?.FormatId);
        Assert.Equal("archive.advhd.arc", Registry.FindArchiveWriter(".AR2")?.FormatId);
        Assert.Equal("archive.bgi.arc", Registry.FindArchiveWriter("ARCHIVE.BGI.ARC")?.FormatId);
        Assert.Null(Registry.FindArchiveWriter(".arc"));
        Assert.Equal(DiagnosticCode.AmbiguousMatch, (await Service.RepackAsync(Input, Output("data.arc"))).Error?.Code);
        Assert.Equal(DiagnosticCode.UnsupportedFormat, (await Service.RepackAsync(Input, Output("data.unknown"))).Error?.Code);
    }

    [Fact]
    public async Task OverwriteExcludesOutputAndProducesStableArchive()
    {
        File.WriteAllText(Path.Combine(Input, "B.txt"), "2");
        File.WriteAllText(Path.Combine(Input, "a.txt"), "1");
        string target = Path.Combine(Input, "out.zip");
        var first = await Service.RepackAsync(Input, target);
        Assert.True(first.IsSuccess);
        byte[] original = File.ReadAllBytes(target);
        var denied = await Service.RepackAsync(Input, target);
        Assert.Equal(DiagnosticCode.CollisionDetected, denied.Error?.Code);
        Assert.Equal(original, File.ReadAllBytes(target));
        var replaced = await Service.RepackAsync(Input, target, overwrite: true);
        Assert.Equal(2, replaced.Value.EntryCount);
        Assert.Equal(original, File.ReadAllBytes(target));
        using var zip = System.IO.Compression.ZipFile.OpenRead(target);
        Assert.Equal(["a.txt", "B.txt"], zip.Entries.Select(x => x.FullName));
    }

    [Fact]
    public async Task DestinationCreatedDuringWriteIsNotOverwritten()
    {
        File.WriteAllText(Path.Combine(Input, "test.txt"), "payload");
        string target = Output("new.zip");
        var context = new OperationContext
        {
            Progress = new InlineProgress(p =>
            {
                if (p.Stage == "pack.write") File.WriteAllText(target, "other process");
            })
        };
        var result = await Service.RepackAsync(Input, target, context: context);
        Assert.False(result.IsSuccess);
        Assert.Equal("other process", File.ReadAllText(target));
        Assert.Equal(target, Assert.Single(Directory.GetFiles(_root.FullName)));
    }

    [Fact]
    public async Task RefusesChangedInputInsteadOfWritingAnInvalidIndex()
    {
        string path = Path.Combine(Input, "file.txt");
        File.WriteAllText(path, "old");
        var context = new OperationContext
        {
            Progress = new InlineProgress(p =>
            {
                if (p.Stage == "pack.scan" && p.Completed == 1) File.AppendAllText(path, "new");
            })
        };
        var result = await Service.RepackAsync(Input, Output("changed.nsa"), context: context);
        Assert.Equal(DiagnosticCode.IoError, result.Error?.Code);
        Assert.Empty(Directory.GetFiles(_root.FullName));
    }

    [Fact]
    public async Task WriterFailurePreservesOriginalAndRemovesTemporaryFile()
    {
        File.WriteAllText(Path.Combine(Input, "longer-than-16-bytes.txt"), "data");
        string target = Output("old.arc");
        File.WriteAllText(target, "original");
        var failed = await Service.RepackAsync(Input, target, "archive.bgi.arc", overwrite: true);
        Assert.Equal(DiagnosticCode.MalformedData, failed.Error?.Code);
        Assert.Equal("original", File.ReadAllText(target));
        Assert.Equal(target, Assert.Single(Directory.GetFiles(_root.FullName)));
    }

    [Fact]
    public async Task MidWriteCancellationPreservesOriginalAndRemovesTemporaryFile()
    {
        File.WriteAllBytes(Path.Combine(Input, "file"), new byte[200000]);
        string target = Output("old.pck");
        File.WriteAllText(target, "original");
        using var cts = new CancellationTokenSource();
        var context = new OperationContext
        {
            CancellationToken = cts.Token,
            Progress = new InlineProgress(p =>
            {
                if (p.Stage == "pack.write" && p.Completed > 0 && p.Completed < p.Total) cts.Cancel();
            })
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service.RepackAsync(Input, target, overwrite: true, context: context));
        Assert.Equal("original", File.ReadAllText(target));
        Assert.Equal(target, Assert.Single(Directory.GetFiles(_root.FullName)));
    }

    [Fact]
    public async Task EnforcesLimitsAndValidatesPathsAndVariants()
    {
        string target = Output("out.zip");
        Assert.Equal(DiagnosticCode.PathValidationFailed, (await Service.RepackAsync(Output("missing"), target)).Error?.Code);
        Assert.Equal(DiagnosticCode.PathValidationFailed, (await Service.RepackAsync(Input, Output("NUL.zip"))).Error?.Code);
        Assert.Equal(DiagnosticCode.MalformedData, (await Service.RepackAsync(Input, target)).Error?.Code);
        File.WriteAllBytes(Path.Combine(Input, "a"), [1, 2]);
        File.WriteAllBytes(Path.Combine(Input, "b"), [3, 4]);
        foreach (var limits in new[] { new ResourceLimits { MaxEntryCount = 1 }, new ResourceLimits { MaxExtractionBytes = 3 } })
        {
            var result = await Service.RepackAsync(Input, target, context: new OperationContext { Limits = limits });
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, result.Error?.Code);
        }
        Assert.Equal(DiagnosticCode.UnsupportedVariant,
            (await Service.RepackAsync(Input, target, options: new(Variant: "bad"))).Error?.Code);
        Assert.Empty(Directory.GetFiles(_root.FullName));
    }

    [Fact]
    public async Task SkipsLinkedDirectoriesAndRejectsLinkedRoots()
    {
        string outside = _root.CreateSubdirectory("outside").FullName;
        File.WriteAllText(Path.Combine(outside, "private"), "skip");
        File.WriteAllText(Path.Combine(Input, "public"), "keep");
        string link = Path.Combine(Input, "link");
        if (OperatingSystem.IsWindows())
        {
            // Directory junctions do not require developer mode or elevated privileges.
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", @"/d /c mklink /J input\link outside")
            {
                WorkingDirectory = _root.FullName, UseShellExecute = false, CreateNoWindow = true
            })!;
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, outside);
            File.CreateSymbolicLink(Path.Combine(Input, "linked-file"), Path.Combine(outside, "private"));
        }

        try
        {
            var result = await Service.RepackAsync(Input, Output("out.zip"));
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal(1, result.Value.EntryCount);
            Assert.Equal(DiagnosticCode.PathValidationFailed, (await Service.RepackAsync(link, Output("bad.zip"))).Error?.Code);
            Assert.Equal(DiagnosticCode.PathValidationFailed, (await Service.RepackAsync(Input, Path.Combine(link, "bad.zip"))).Error?.Code);
        }
        finally { Directory.Delete(link, recursive: false); }
    }

    private sealed class InlineProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }
}
