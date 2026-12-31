using GalForge.Application;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.App.Tests;

public sealed class SanitizedDiagnosticReportTests
{
    private static readonly byte[] Xp3Magic = [88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1];

    [Fact]
    public void HexDumpFormatsPrintableAsciiAndReplacesNonPrintableBytes()
    {
        byte[] data = new byte[16];
        for (int i = 0; i < 16; i++) data[i] = (byte)('A' + i);
        data[3] = 0x00;   // control byte
        data[7] = 0x1F;   // control byte
        data[11] = 0x7F;  // DEL, outside printable range
        data[15] = 0x80;  // high byte

        string dump = SanitizedDiagnosticReportBuilder.FormatHexDump(data);
        string[] rows = dump.Split('\n');
        Assert.Single(rows);
        Assert.StartsWith("0000: 41 42 43 00 45 46 47 1F  49 4A 4B 7F 4D 4E 4F 80  ", rows[0]);
        Assert.EndsWith(" ABC.EFG.IJK.MNO.", rows[0]);
    }

    [Fact]
    public void HexDumpHandlesEmptyAndShortFiles()
    {
        Assert.Equal(string.Empty, SanitizedDiagnosticReportBuilder.FormatHexDump([]));

        // Same column layout as UiFormat.HexDump: 16 columns of "XX " (or 3 spaces when absent),
        // an extra group space before column 8, then one space before the ASCII section.
        string dump = SanitizedDiagnosticReportBuilder.FormatHexDump("HELLO"u8);
        Assert.Equal("0000: 48 45 4C 4C 4F " + new string(' ', 3 * 11 + 1 + 1) + "HELLO", dump);

        string report = SanitizedDiagnosticReportBuilder.Build(new()
        {
            Version = "1.2.2",
            FileName = "empty.bin",
            FileLength = 0,
            Header = ReadOnlyMemory<byte>.Empty
        });
        Assert.Contains("0 字节", report);
        Assert.Contains("（无法读取文件头或文件为空）", report);
    }

    [Fact]
    public void HexDumpUsesSixteenByteRowsAndBuildCapsAtSixtyFourBytes()
    {
        byte[] data = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();

        string dump = SanitizedDiagnosticReportBuilder.FormatHexDump(data.AsSpan(0, 64));
        string[] rows = dump.Split('\n');
        Assert.Equal(4, rows.Length);
        Assert.StartsWith("0000: ", rows[0]);
        Assert.StartsWith("0010: ", rows[1]);
        Assert.StartsWith("0020: ", rows[2]);
        Assert.StartsWith("0030: 30 31 32 33 34 35 36 37  38 39 3A 3B 3C 3D 3E 3F  ", rows[3]);

        string report = SanitizedDiagnosticReportBuilder.Build(new()
        {
            FileName = "big.dat",
            FileLength = data.Length,
            Header = data
        });
        Assert.Contains("0030: ", report);
        Assert.DoesNotContain("0040: ", report);
        Assert.Contains("200 字节", report);
    }

    [Fact]
    public void ProbeCandidatesRecognizeXp3HeaderFromFullRegistry()
    {
        using var provider = GalForgeServices.BuildServiceProvider();
        var registry = provider.GetRequiredService<FormatRegistry>();
        byte[] header = new byte[64];
        Xp3Magic.CopyTo(header, 0);

        var candidates = SanitizedDiagnosticReportBuilder.ProbeCandidates(registry, "data.xp3", header, fileLength: 4096);

        var xp3 = Assert.Single(candidates, c => c.FormatId == "archive.xp3");
        Assert.Equal("Kirikiri", xp3.EngineFamily);
        Assert.Equal("归档", xp3.ProbeKind);
        Assert.True(xp3.Confidence > 0.25);
        Assert.InRange(candidates.Count, 1, 10);

        string report = SanitizedDiagnosticReportBuilder.Build(new()
        {
            Version = "1.2.2",
            FileName = "data.xp3",
            FileLength = 4096,
            Header = header,
            Candidates = candidates
        });
        Assert.Contains("archive.xp3", report);
        Assert.Contains("Kirikiri XP3", report);
    }

    [Fact]
    public void ProbeCandidatesDetectPngContentUnderUnknownExtension()
    {
        using var provider = GalForgeServices.BuildServiceProvider();
        var registry = provider.GetRequiredService<FormatRegistry>();
        byte[] header = new byte[64];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(header, 0);

        var candidates = SanitizedDiagnosticReportBuilder.ProbeCandidates(registry, "mystery.bin", header);

        Assert.Contains(candidates, c => c.FormatId == "image.standard.magic" && c.ProbeKind == "图像");
    }

    [Theory]
    [InlineData(@"C:\Users\SecretName\Games\Title\data.xp3", "<path>/data.xp3")]
    [InlineData(@"E:/Users/SecretName/data.pak", "<path>/data.pak")]
    [InlineData(@"\\FILESRV\Share\alice\arc.bin", "<path>/arc.bin")]
    [InlineData("/Users/alice/games/a.pck", "<path>/a.pck")]
    [InlineData("/home/bob/game/b.dat", "<path>/b.dat")]
    public void RedactPathsRemovesEveryPathForm(string raw, string expected)
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(raw);
        Assert.Equal(expected, redacted);
        // Redaction must be stable when applied again.
        Assert.Equal(expected, SanitizedDiagnosticReportBuilder.RedactPaths(redacted));
    }

    [Fact]
    public void RedactPathsHandlesEmbeddedPathsAndDirectorySegmentsWithSpaces()
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(
            @"打开失败：C:\Users\Secret Name\Games\Title\data.xp3（拒绝访问） \\SRV\share\b.bin /home/bob/x.dat");
        Assert.Contains("<path>/data.xp3", redacted);
        Assert.Contains("<path>/b.bin", redacted);
        Assert.Contains("<path>/x.dat", redacted);
        Assert.DoesNotContain("Secret", redacted);
        Assert.DoesNotContain("C:", redacted);
        Assert.DoesNotContain("SRV", redacted);
        Assert.DoesNotContain("bob", redacted);
        Assert.DoesNotContain("Title", redacted);
    }

    [Fact]
    public void BareFileNameHandlesBothSeparatorsOnAnyPlatform()
    {
        Assert.Equal("data.xp3", SanitizedDiagnosticReportBuilder.BareFileName(@"C:\Users\Alice\Games\data.xp3"));
        Assert.Equal("data.xp3", SanitizedDiagnosticReportBuilder.BareFileName("/home/alice/games/data.xp3"));
        Assert.Equal("arc.bin", SanitizedDiagnosticReportBuilder.BareFileName(@"\\FILESRV\Share\alice\arc.bin"));
        Assert.Equal("plain.dat", SanitizedDiagnosticReportBuilder.BareFileName("plain.dat"));
        Assert.Equal(string.Empty, SanitizedDiagnosticReportBuilder.BareFileName(null));
        Assert.Equal(string.Empty, SanitizedDiagnosticReportBuilder.BareFileName(@"C:\Users\Alice\"));
    }

    [Fact]
    public void ReportRedactsPathsInFileMetadataAndDiagnosticMessages()
    {
        DiagnosticMessage[] diagnostics =
        [
            DiagnosticMessage.Error(DiagnosticCode.IoError,
                @"无法读取 C:\Users\SecretName\Games\Title\data.xp3",
                source: @"E:/Users/SecretName/data.pak",
                detail: @"\\FILESRV\Share\alice\arc.bin 与 /Users/alice/games/a.pck 均失败；/home/bob/game/b.dat"),
            DiagnosticMessage.Warn(DiagnosticCode.UnsupportedFormat, "未知格式", source: "/home/bob/game/b.dat")
        ];

        string report = SanitizedDiagnosticReportBuilder.Build(new()
        {
            Version = "1.2.2",
            FileName = @"C:\Users\SecretName\Games\Title\data.xp3",
            FileLength = 1234,
            Header = Xp3Magic,
            InspectionSummary = @"全局扫描 C:\Users\SecretName\Games\Title\",
            Diagnostics = diagnostics
        });

        Assert.Contains("data.xp3", report);
        Assert.Contains("1,234 字节", report);
        foreach (string forbidden in new[]
                 { "SecretName", "C:", "E:", "FILESRV", "alice", "bob", "Users", "Games", "Title", "Share" })
        {
            Assert.DoesNotContain(forbidden, report);
        }
        Assert.Contains("<path>/data.xp3", report);
        Assert.Contains("<path>/data.pak", report);
        Assert.Contains("<path>/arc.bin", report);
        Assert.Contains("<path>/a.pck", report);
        Assert.Contains("<path>/b.dat", report);
    }

    [Fact]
    public void ReportCapsDiagnosticMessagesAtTwenty()
    {
        var diagnostics = Enumerable.Range(0, 30)
            .Select(i => DiagnosticMessage.Info($"消息 {i}"))
            .ToArray();
        string report = SanitizedDiagnosticReportBuilder.Build(new() { Diagnostics = diagnostics });
        Assert.Contains("消息 19", report);
        Assert.DoesNotContain("消息 20", report);
    }

    [Fact]
    public void ReportWithoutSelectionStillContainsVersionAndOs()
    {
        string report = SanitizedDiagnosticReportBuilder.Build(new() { Version = "9.9.9" });
        Assert.Contains("9.9.9", report);
        Assert.Contains("未选择文件", report);
        Assert.Contains(System.Runtime.InteropServices.RuntimeInformation.OSDescription.Split('\n')[0].Trim(), report);
    }
}

[Collection("ViewModels")]
public sealed class SanitizedDiagnosticReportViewModelTests(ViewModelHost host)
{
    // Misnamed PNG: probeable content without a parseable archive index, so it opens as a plain file.
    private static byte[] PngBytes() =>
    [
        137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82,
        0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0, 31, 21, 196, 137,
        .. Enumerable.Repeat((byte)'A', 267)
    ];

    [Fact]
    public Task SelectedLocalFileProducesHeaderDumpAndCandidates() => host.Run(async (vm, dir) =>
    {
        byte[] data = PngBytes();
        string path = Path.Combine(dir, "mystery.bin");
        await File.WriteAllBytesAsync(path, data);

        Assert.True(await vm.OpenPathAsync(path), vm.StatusText);
        vm.SelectedFileNode = vm.VisibleEntries.Single(n => n.Name == "mystery.bin");

        string report = await vm.BuildSanitizedDiagnosticReportAsync();
        Assert.Contains("mystery.bin", report);
        Assert.Contains("300 字节", report);
        Assert.Contains("0000: 89 50 4E 47 0D 0A 1A 0A  00 00 00 0D 49 48 44 52 ", report);
        Assert.Contains("0030: ", report);
        Assert.DoesNotContain("0040: ", report);
        Assert.Contains("image.standard.magic", report);
        Assert.DoesNotContain(dir, report);
        Assert.DoesNotContain("GalForge-VM-", report);
    });

    [Fact]
    public Task ArchiveEntryReportUsesVfsSource() => host.Run(async (vm, dir) =>
    {
        string zipPath = Path.Combine(dir, "outer.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var entry = archive.CreateEntry("inner/mystery.bin").Open();
            byte[] png = PngBytes();
            entry.Write(png, 0, png.Length);
        }

        Assert.True(await vm.OpenPathAsync(zipPath), vm.StatusText);
        vm.SelectedFileNode = vm.VisibleEntries.Single(n => n.Name == "mystery.bin");

        string report = await vm.BuildSanitizedDiagnosticReportAsync();
        Assert.Contains("mystery.bin", report);
        Assert.Contains("300 字节", report);
        Assert.Contains("0000: 89 50 4E 47", report);
        Assert.Contains("image.standard.magic", report);
        Assert.DoesNotContain(dir, report);
        Assert.DoesNotContain("outer.zip", report.Replace("<path>/outer.zip", ""));
    });

    [Fact]
    public Task NoSelectionOrMissingFileNeverThrows() => host.Run(async (vm, dir) =>
    {
        string noSelection = await vm.BuildSanitizedDiagnosticReportAsync();
        Assert.Contains("未选择文件", noSelection);
        Assert.Contains("GalForge 诊断报告", noSelection);

        string path = Path.Combine(dir, "ghost.bin");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4, 5]);
        Assert.True(await vm.OpenPathAsync(path), vm.StatusText);
        vm.SelectedFileNode = vm.VisibleEntries.Single(n => n.Name == "ghost.bin");
        // Simulate a vanished selection: no VFS session and no readable host file.
        vm.SelectedFileNode = null;
        await vm.CloseRootCommand.ExecuteAsync(null);
        File.Delete(path);

        string report = await vm.BuildSanitizedDiagnosticReportAsync();
        Assert.Contains("未选择文件", report);
        Assert.Contains("GalForge 诊断报告", report);
        Assert.DoesNotContain(dir, report);

        string sync = vm.BuildSanitizedDiagnosticReport();
        Assert.Contains("GalForge 诊断报告", sync);
    });
}