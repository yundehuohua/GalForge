using System.Buffers.Binary;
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
        Assert.Equal(20, Registry.ArchiveWriters.Count);
        Assert.Equal("archive.zip", Registry.FindArchiveWriter("ZIP")?.FormatId);
        Assert.Equal("archive.advhd.arc", Registry.FindArchiveWriter(".AR2")?.FormatId);
        Assert.Equal("archive.bgi.arc", Registry.FindArchiveWriter("ARCHIVE.BGI.ARC")?.FormatId);
        Assert.Null(Registry.FindArchiveWriter(".arc"));
        Assert.Null(Registry.FindArchiveWriter(".pck"));
        Assert.Equal(DiagnosticCode.AmbiguousMatch, (await Service.RepackAsync(Input, Output("data.arc"))).Error?.Code);
        Assert.Equal(DiagnosticCode.AmbiguousMatch, (await Service.RepackAsync(Input, Output("data.pck"))).Error?.Code);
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
            Service.RepackAsync(Input, target, "archive.godot.pck", overwrite: true, context: context));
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

    [Theory]
    [InlineData("archive.escude.bin", "data.bin", false, "v2", null, null)]
    [InlineData("archive.escude.bin", "data.bin", false, "v1", "escude_seed", "0xCAFEBABE")]
    [InlineData("archive.majiro.arc", "data.arc", false, "v2", null, null)]
    [InlineData("archive.majiro.arc", "data.arc", false, "v3", null, null)]
    [InlineData("archive.majiro.arc", "data.arc", false, "v1", null, null)]
    [InlineData("archive.yuris.ypf", "data.ypf", true, "v500", null, null)]
    [InlineData("archive.yuris.ypf", "data.ypf", false, "v500", "ypf_name_key", "0x5A")]
    [InlineData("archive.yuris.ypf", "data.ypf", true, "v290", null, null)]
    [InlineData("archive.yuris.ypf", "data.ypf", false, "v290", "ypf_name_key", "0x33")]
    [InlineData("archive.yuka.ykc", "data.ykc", false, null, null, null)]
    [InlineData("archive.gamedat.pac2", "data.pak", false, "pac2", null, null)]
    [InlineData("archive.gamedat.pac2", "data.dat", false, "pack", null, null)]
    [InlineData("archive.hunex.hfa", "data.hfa", false, null, null, null)]
    [InlineData("archive.mages.mpk", "data.mpk", true, null, null, null)]
    [InlineData("archive.mages.mpk", "data.mpk", false, null, null, null)]
    public async Task RoundTripsClassicWriters(
        string id, string file, bool compress, string? variant, string? keyName, string? keyValue)
    {
        var expected = new Dictionary<string, byte[]>
        {
            ["abc.txt"] = "Wikipedia-Wikipedia-Wikipedia-Wikipedia"u8.ToArray(),
            ["empty.bin"] = [],
            ["data.dat"] = Enumerable.Range(0, 4099).Select(i => (byte)((i * 7) % 199)).ToArray()
        };
        if (id == "archive.yuris.ypf")
        {
            // Extensionless entry sorted before .txt verifies YPF reorders for TryGuessNameKey.
            expected["00_noext"] = "extensionless-entry"u8.ToArray();
            expected["日本語.txt"] = "おはよう"u8.ToArray();
        }
        else if (variant != "pack")
        {
            expected["日/絵.bin"] = "テスト"u8.ToArray();
        }

        string inputDir = _root.CreateSubdirectory($"in-{Guid.NewGuid():N}").FullName;
        foreach (var (name, data) in expected)
        {
            string path = Path.Combine(inputDir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
        }

        string output = Output($"{Guid.NewGuid():N}-{file}");
        var keys = new DictionaryKeyMaterialProvider();
        if (keyName is not null && keyValue is not null)
            keys.SetForEngine(id, keyName, keyValue);

        var progress = new List<OperationProgress>();
        var context = new OperationContext { Keys = keys, Progress = new InlineProgress(progress.Add) };
        var repack = await Service.RepackAsync(inputDir, output, id, new(compress, variant), context: context);
        Assert.True(repack.IsSuccess, repack.Error?.Message);
        Assert.Equal(expected.Count, repack.Value.EntryCount);
        Assert.Equal(expected.Values.Sum(x => x.LongLength), progress.Last(p => p.Stage == "pack.write").Completed);

        var actual = await ReadArchiveAsync(id, file, output, context);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (name, bytes) in expected)
            Assert.Equal(bytes, actual[name]);
    }

    [Fact]
    public async Task SoftPalPacRoundTripsAndEncryptsDollarScripts()
    {
        byte[] script = [.. "$SCRPT0123456789"u8, .. Enumerable.Range(0, 64).Select(i => (byte)i)];
        byte[] png = [.. "$PNG_RAW_HEADER_"u8, 1, 2, 3, 4, 5, 6, 7, 8];
        var expected = new Dictionary<string, byte[]>
        {
            ["main.scr"] = script,
            ["icon.png"] = png,
            ["tiny.txt"] = "short"u8.ToArray()
        };
        WriteFiles(Input, expected);
        string output = Output("data.pac");
        var repack = await Service.RepackAsync(Input, output, "archive.softpal.pac");
        Assert.True(repack.IsSuccess, repack.Error?.Message);

        byte[] raw = File.ReadAllBytes(output);
        Assert.Equal("PAC \0\0\0\0", Encoding.ASCII.GetString(raw, 0, 8));
        Assert.Equal("EOF ", Encoding.ASCII.GetString(raw, raw.Length - 4, 4));
        Assert.Equal(-1, raw.AsSpan().IndexOf(script.AsSpan(16)));
        Assert.True(raw.AsSpan().IndexOf(png) >= 0);

        var actual = await ReadArchiveAsync("archive.softpal.pac", "data.pac", output, OperationContext.Default);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (name, bytes) in expected)
            Assert.Equal(bytes, actual[name]);
    }

    [Fact]
    public async Task LiarXflRoundTripsFlatAndNestedDirectories()
    {
        var files = new Dictionary<string, byte[]>
        {
            ["root.bin"] = [1, 2, 3, 4],
            ["sub.xfl/inner.bin"] = [9, 8, 7],
            ["dir/nested/file.txt"] = "hello-xfl"u8.ToArray()
        };
        WriteFiles(Input, files);
        string output = Output("root.xfl");
        var repack = await Service.RepackAsync(Input, output, "archive.liar.xfl");
        Assert.True(repack.IsSuccess, repack.Error?.Message);

        var actual = await ReadArchiveAsync("archive.liar.xfl", "root.xfl", output, OperationContext.Default);
        Assert.Equal(3, actual.Count);
        Assert.Equal(files["root.bin"], actual["root.bin"]);
        Assert.Equal(files["sub.xfl/inner.bin"], actual["sub.xfl/inner.bin"]);
        Assert.Equal(files["dir/nested/file.txt"], actual["dir.xfl/nested.xfl/file.txt"]);
    }

    [Theory]
    [InlineData("data.arc", true)]
    [InlineData("data.chs", false)]
    public async Task SilkysArcRoundTripsWithLzssAndRawFallback(string file, bool compress)
    {
        byte[] compressible = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("SILKYS_LZSS_PATTERN_", 100)));
        byte[] incompressible = new byte[512];
        new Random(42).NextBytes(incompressible);
        var expected = new Dictionary<string, byte[]>
        {
            ["repeat.txt"] = compressible,
            ["random.bin"] = incompressible,
            ["empty.dat"] = [],
            ["日本語.txt"] = "テスト"u8.ToArray()
        };
        WriteFiles(Input, expected);
        string output = Output(file);
        var repack = await Service.RepackAsync(Input, output, "archive.silkys.arc", new(compress));
        Assert.True(repack.IsSuccess, repack.Error?.Message);

        using var source = new FileBinarySource(output);
        var reader = Assert.Single(Registry.ArchiveFormats, f => f.FormatId == "archive.silkys.arc");
        Assert.True(reader.Probe(file, source, ResourceLimits.Default).IsMatch);
        var opened = await reader.OpenAsync(file, source, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var archive = opened.Value;
        await foreach (var item in archive.EnumerateEntriesAsync(OperationContext.Default))
        {
            Assert.True(expected.Remove(item.NormalizedPath, out byte[]? bytes), item.NormalizedPath);
            if (item.NormalizedPath == "repeat.txt")
                Assert.Equal(compress, item.PackedSize < item.UnpackedSize);
            if (item.NormalizedPath == "random.bin")
                Assert.Equal(item.UnpackedSize, item.PackedSize);
            await using var stream = (await archive.OpenEntryStreamAsync(item.Id, OperationContext.Default)).Value;
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            Assert.Equal(bytes, ms.ToArray());
        }
        Assert.Empty(expected);
    }

    [Fact]
    public async Task SiglusOvkAndPlaintextPckRoundTrip()
    {
        byte[] ogg1 = [.. "OggS"u8, 0, 2, 0, 0, 1, 2, 3, 4];
        byte[] ogg2 = [.. "OggS"u8, 0, 2, 0, 0, 5, 6, 7, 8];
        string ovkIn = _root.CreateSubdirectory("ovk-in").FullName;
        WriteFiles(ovkIn, new() { ["00007.ogg"] = ogg1, ["voice.ogg"] = ogg2 });
        string ovkOut = Output("voice.ovk");
        var ovkRepack = await Service.RepackAsync(ovkIn, ovkOut, "archive.siglus.pck");
        Assert.True(ovkRepack.IsSuccess, ovkRepack.Error?.Message);
        var ovkActual = await ReadArchiveAsync("archive.siglus.pck", "voice.ovk", ovkOut, OperationContext.Default);
        Assert.Equal(ogg1, ovkActual["00007.ogg"]);
        Assert.Equal(ogg2, ovkActual["00000.ogg"]);

        string pckIn = _root.CreateSubdirectory("pck-in").FullName;
        byte[] scene = CreateSyntheticSiglusScene(256);
        WriteFiles(pckIn, new() { ["start.ss"] = scene, ["scene01.ss"] = scene });
        string pckOut = Output("Scene.pck");
        var pckRepack = await Service.RepackAsync(pckIn, pckOut, "archive.siglus.pck");
        Assert.True(pckRepack.IsSuccess, pckRepack.Error?.Message);
        var pckActual = await ReadArchiveAsync("archive.siglus.pck", "Scene.pck", pckOut, OperationContext.Default);
        Assert.Equal(scene, pckActual["start.ss"]);
        Assert.Equal(scene, pckActual["scene01.ss"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SiglusEncryptedPckRoundTripsAndValidatesKey(bool compress)
    {
        const string keyHex = "0123456789ABCDEF0011223344556677";
        byte[] scene1 = CreateSyntheticSiglusScene(1024);
        byte[] scene2 = CreateSyntheticSiglusScene(300);
        WriteFiles(Input, new() { ["alpha.ss"] = scene1, ["beta.ss"] = scene2 });
        string output = Output("Scene.pck");
        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("archive.siglus.pck", "siglus_key", keyHex);
        var ctx = new OperationContext { Keys = keys };

        var repack = await Service.RepackAsync(Input, output, "archive.siglus.pck", new(compress), context: ctx);
        Assert.True(repack.IsSuccess, repack.Error?.Message);

        byte[] raw = File.ReadAllBytes(output);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(84, 4)));

        // Missing or wrong key must fail validation.
        var reader = Assert.Single(Registry.ArchiveFormats, f => f.FormatId == "archive.siglus.pck");
        using (var src = new FileBinarySource(output))
        {
            Assert.Equal(DiagnosticCode.KeyRequired, (await reader.OpenAsync("Scene.pck", src, OperationContext.Default)).Error?.Code);
            var wrongKeys = new DictionaryKeyMaterialProvider();
            wrongKeys.SetForEngine("archive.siglus.pck", "siglus_key", "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF");
            Assert.Equal(DiagnosticCode.ProtectedResource, (await reader.OpenAsync("Scene.pck", src, new OperationContext { Keys = wrongKeys })).Error?.Code);
        }

        var actual = await ReadArchiveAsync("archive.siglus.pck", "Scene.pck", output, ctx);
        Assert.Equal(scene1, actual["alpha.ss"]);
        Assert.Equal(scene2, actual["beta.ss"]);
    }

    [Theory]
    [InlineData("xp3_xor_key", "0x5A", 128)]
    [InlineData("xp3_xor_key", "0102030405", 128)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"yuzu\"}", 128)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"akabei\",\"seed\":\"0x12345678\"}", 128)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"fate\"}", 0x2EB00)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"mizukake\"}", 0x4000)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"ninkiseiyuu\",\"key1\":12345,\"key2\":67890,\"key3\":13579}", 256)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"flyingshine\"}", 128)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"dieselmine\"}", 512)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"seiten\"}", 256)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"pinpoint\"}", 128)]
    [InlineData("xp3_cxdec_scheme", "{\"profile\":\"stripe\",\"key\":\"0x7E\"}", 128)]
    public async Task Xp3EncryptedRoundTrips(string keyName, string keyValue, int payloadSize)
    {
        byte[] payload = Enumerable.Range(0, payloadSize).Select(i => (byte)((i * 37 + 11) & 0xFF)).ToArray();
        var expected = new Dictionary<string, byte[]>
        {
            ["data/sample.bin"] = payload,
            ["hello.txt"] = "Encrypted XP3 payload verification!"u8.ToArray(),
            ["empty.txt"] = []
        };
        WriteFiles(Input, expected);
        string output = Output("enc.xp3");
        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("archive.xp3", keyName, keyValue);
        var ctx = new OperationContext { Keys = keys };

        var repack = await Service.RepackAsync(Input, output, "archive.xp3", new(Compress: false), context: ctx);
        Assert.True(repack.IsSuccess, repack.Error?.Message);

        var actual = await ReadArchiveAsync("archive.xp3", "enc.xp3", output, ctx);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (name, bytes) in expected)
            Assert.Equal(bytes, actual[name]);
    }

    [Fact]
    public async Task Xp3CxdecRespectsStartupTjsAndRejectsHxv4AndMemoryOverflow()
    {
        uint[] controlBlock = Enumerable.Range(0, 1024).Select(i => (uint)(i * 2654435761u)).ToArray();
        byte[] controlBytes = new byte[4096];
        for (int i = 0; i < controlBlock.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(controlBytes.AsSpan(i * 4, 4), controlBlock[i]);
        string controlBase64 = Convert.ToBase64String(controlBytes);

        string cxdecJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            profile = "cxdec",
            mask = 0xFFu,
            offset = 16u,
            prolog = new[] { 0, 1, 2 },
            odd = new[] { 0, 1, 2, 3, 4, 5 },
            even = new[] { 0, 1, 2, 3, 4, 5, 6, 7 },
            controlBlock = controlBase64,
            startupTjsNotEncrypted = true
        });
        byte[] startup = "var x = 'plaintext-startup';"u8.ToArray();
        byte[] body = "encrypted-body-content-0123456789"u8.ToArray();
        WriteFiles(Input, new() { ["startup.tjs"] = startup, ["body.txt"] = body });

        string output = Output("cxdec.xp3");
        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("archive.xp3", "xp3_cxdec_scheme", cxdecJson);
        var ctx = new OperationContext { Keys = keys };

        var repack = await Service.RepackAsync(Input, output, "archive.xp3", new(Compress: true), context: ctx);
        Assert.True(repack.IsSuccess, repack.Error?.Message);

        byte[] raw = File.ReadAllBytes(output);
        Assert.Equal(-1, raw.AsSpan().IndexOf(body));

        using (var src = new FileBinarySource(output))
        {
            var reader = Assert.Single(Registry.ArchiveFormats, f => f.FormatId == "archive.xp3");
            var opened = await reader.OpenAsync("cxdec.xp3", src, ctx);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var archive = opened.Value;
            await foreach (var entry in archive.EnumerateEntriesAsync(ctx))
            {
                if (entry.NormalizedPath == "startup.tjs")
                    Assert.False(entry.Metadata?.ContainsKey("xp3.protected") == true);
                else
                    Assert.Equal("true", entry.Metadata?["xp3.protected"]);
                await using var stream = (await archive.OpenEntryStreamAsync(entry.Id, ctx)).Value;
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                Assert.Equal(entry.NormalizedPath == "startup.tjs" ? startup : body, ms.ToArray());
            }
        }

        // Memory budget exceeded returns ResourceLimitExceeded.
        var tinyLimits = new ResourceLimits { MaxMemoryCacheBytes = 10 };
        var over = await Service.RepackAsync(Input, Output("over.xp3"), "archive.xp3", new(Compress: false),
            context: new OperationContext { Keys = keys, Limits = tinyLimits });
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, over.Error?.Code);

        // HXV4 scheme returns UnsupportedVariant.
        string hxv4Json = System.Text.Json.JsonSerializer.Serialize(new
        {
            profile = "hxv4",
            key = new string('1', 64),
            nonce0 = new string('2', 48),
            nonce1 = new string('3', 48),
            @params = "00010203040506070001020304050001020000000000",
            controlTable = controlBase64,
            holderLow = 1u,
            holderHigh = 2u
        });
        var hxv4Keys = new DictionaryKeyMaterialProvider();
        hxv4Keys.SetForEngine("archive.xp3", "xp3_cxdec_scheme", hxv4Json);
        var hxv4Result = await Service.RepackAsync(Input, Output("hxv4.xp3"), "archive.xp3",
            context: new OperationContext { Keys = hxv4Keys });
        Assert.Equal(DiagnosticCode.UnsupportedVariant, hxv4Result.Error?.Code);
    }

    [Fact]
    public async Task CatSystem2IntEncryptedRoundTripsAndAutoRecoversKnownPassphrase()
    {
        var expected = new Dictionary<string, byte[]>
        {
            ["a.txt"] = "CatSystem2-encrypted-text-payload!"u8.ToArray(),
            ["b.bin"] = Enumerable.Range(0, 100).Select(i => (byte)(i * 3)).ToArray(),
            ["c.cst"] = "CST-script-data-12345"u8.ToArray()
        };
        WriteFiles(Input, expected);

        string explicitOut = Output("explicit.int");
        var explicitKeys = new DictionaryKeyMaterialProvider();
        explicitKeys.SetForEngine("archive.catsystem2.int", "v_code2", "CUSTOM-KEY-1234");
        explicitKeys.SetForEngine("archive.catsystem2.int", "kif_seed", "0xDEADBEEF");
        var explicitCtx = new OperationContext { Keys = explicitKeys };
        var r1 = await Service.RepackAsync(Input, explicitOut, "archive.catsystem2.int", context: explicitCtx);
        Assert.True(r1.IsSuccess, r1.Error?.Message);
        byte[] raw1 = File.ReadAllBytes(explicitOut);
        Assert.Equal("__key__.dat\0", Encoding.ASCII.GetString(raw1, 8, 12));
        Assert.Equal(-1, raw1.AsSpan().IndexOf(expected["a.txt"]));
        var actual1 = await ReadArchiveAsync("archive.catsystem2.int", "explicit.int", explicitOut, explicitCtx);
        foreach (var (name, bytes) in expected) Assert.Equal(bytes, actual1[name]);

        // Known passphrase auto-recovers on open without supplying v_code2.
        string knownOut = Output("known.int");
        var knownKeys = new DictionaryKeyMaterialProvider();
        knownKeys.SetForEngine("archive.catsystem2.int", "v_code2", "NXT-M81ERGNE");
        var r2 = await Service.RepackAsync(Input, knownOut, "archive.catsystem2.int",
            context: new OperationContext { Keys = knownKeys });
        Assert.True(r2.IsSuccess, r2.Error?.Message);
        var actual2 = await ReadArchiveAsync("archive.catsystem2.int", "known.int", knownOut, OperationContext.Default);
        foreach (var (name, bytes) in expected) Assert.Equal(bytes, actual2[name]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ZipEncryptedRoundTripsAndAutoDecryptsKnownKey(bool compress)
    {
        var expected = new Dictionary<string, byte[]>
        {
            ["empty.txt"] = [],
            ["日本語/note.txt"] = "ZipCrypto round-trip 日本語テスト!"u8.ToArray(),
            ["data.bin"] = Enumerable.Range(0, 4096).Select(i => (byte)(i % 197)).ToArray()
        };
        WriteFiles(Input, expected);

        string customOut = Output($"custom-{compress}.zip");
        var customKeys = new DictionaryKeyMaterialProvider();
        customKeys.SetForEngine("archive.zip", "zip_password", "pass with space!");
        var customCtx = new OperationContext { Keys = customKeys };
        var r1 = await Service.RepackAsync(Input, customOut, "archive.zip", new(compress), context: customCtx);
        Assert.True(r1.IsSuccess, r1.Error?.Message);
        byte[] header = File.ReadAllBytes(customOut);
        Assert.Equal(0x0801, BitConverter.ToUInt16(header, 6));
        var actual1 = await ReadArchiveAsync("archive.zip", Path.GetFileName(customOut), customOut, customCtx);
        foreach (var (name, bytes) in expected) Assert.Equal(bytes, actual1[name]);

        string knownOut = Output($"irsys-{compress}.zip");
        var knownKeys = new DictionaryKeyMaterialProvider();
        knownKeys.SetForEngine("archive.zip", "zip_password", "IrsysPack_CipherKey");
        var r2 = await Service.RepackAsync(Input, knownOut, "archive.zip", new(compress),
            context: new OperationContext { Keys = knownKeys });
        Assert.True(r2.IsSuccess, r2.Error?.Message);
        var actual2 = await ReadArchiveAsync("archive.zip", Path.GetFileName(knownOut), knownOut, OperationContext.Default);
        foreach (var (name, bytes) in expected) Assert.Equal(bytes, actual2[name]);
    }

    private static void WriteFiles(string root, Dictionary<string, byte[]> files)
    {
        foreach (var (name, data) in files)
        {
            string path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
        }
    }

    private async Task<Dictionary<string, byte[]>> ReadArchiveAsync(
        string writerId, string fileName, string path, OperationContext context)
    {
        string readerId = writerId == "archive.nscripter.nsa" ? "archive.nscripter" : writerId;
        var reader = Assert.Single(Registry.ArchiveFormats, f => f.FormatId == readerId);
        using var source = new FileBinarySource(path);
        Assert.True(reader.Probe(fileName, source, context.Limits).IsMatch, $"{readerId} did not match {fileName}");
        var opened = await reader.OpenAsync(fileName, source, context);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var archive = opened.Value;
        var results = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await foreach (var item in archive.EnumerateEntriesAsync(context))
        {
            var openedEntry = await archive.OpenEntryStreamAsync(item.Id, context);
            Assert.True(openedEntry.IsSuccess, openedEntry.Error?.Message);
            await using var stream = openedEntry.Value;
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            results[item.NormalizedPath] = ms.ToArray();
        }
        return results;
    }

    private static byte[] CreateSyntheticSiglusScene(int size)
    {
        byte[] data = new byte[Math.Max(132, size)];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), 132u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 132u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), 132u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20, 4), 132u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24, 4), 0u);
        for (int i = 132; i < data.Length; i++)
            data[i] = (byte)(i % 13);
        return data;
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
