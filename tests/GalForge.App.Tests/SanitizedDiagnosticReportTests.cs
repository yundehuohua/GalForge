using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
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
    [InlineData(@"C:\Users\Alice Smith\作品\game.xp3", "<path>/game.xp3")]
    [InlineData(@"张三\作品\game.dat", "<path>/game.dat")]
    [InlineData("/home/alice", "<path>")]
    [InlineData("/home/alice.smith", "<path>")]
    [InlineData(@"C:\Users\alice.smith", "<path>")]
    [InlineData(@"at X in C:\Users\张 三\项目\a.cs:line 30", "at X in <path>/a.cs:line 30")]
    [InlineData(@"在 Foo.Bar() 位置 C:\Users\张 三\项目\a.cs:行号 30", "在 Foo.Bar() 位置 <path>/a.cs:行号 30")]
    [InlineData("file:///C:/Users/Alice%20Smith/game.xp3", "<path>/game.xp3")]
    [InlineData("file:///home/alice", "<path>")]
    [InlineData("file:///C:/Users/Alice%20Smith/My%20File.xp3", "<path>")]
    [InlineData(@"""C:\Users\Alice Smith\My Game\data.arc""", @"""<path>/data.arc""")]
    [InlineData("'/Users/bob smith/My Game'", "'<path>'")]
    [InlineData(@"""C:\Users\Alice Smith\My Game\My Secret File.arc""", @"""<path>""")]
    [InlineData(@"打开 张三\作品\game.dat 失败", "打开 <path>/game.dat 失败")]
    [InlineData(@"张三\作品\子目录", "<path>")]
    [InlineData(@"C:\Users\Alice Smith\a.xp3 与 D:\Bob Jones\b.xp3", "<path>/a.xp3 与 <path>/b.xp3")]
    [InlineData("/Users/alice/dir/data.xp3", "<path>/data.xp3")]
    [InlineData("/root/work/game.dat", "<path>/game.dat")]
    [InlineData("/tmp/stage/dump.bin", "<path>/dump.bin")]
    [InlineData("/var/log/app/trace.log", "<path>/trace.log")]
    [InlineData("/opt/tool/pkg.arc", "<path>/pkg.arc")]
    [InlineData("/mnt/drive/game/pack.pck", "<path>/pack.pck")]
    [InlineData("/media/user/disc/data.bin", "<path>/data.bin")]
    [InlineData("/media/user", "<path>")]
    [InlineData("/mnt/drive", "<path>")]
    [InlineData("/Users/alice", "<path>")]
    public void RedactPathsRemovesEveryPathFormAndIsIdempotent(string raw, string expected)
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(raw);
        Assert.Equal(expected, redacted);
        Assert.Equal(expected, SanitizedDiagnosticReportBuilder.RedactPaths(redacted));
    }

    [Theory]
    [InlineData("https://github.com/org/repo/blob/main/home/alice/file.cs")]
    [InlineData("http://localhost:8080/Users/docs/guide.html")]
    [InlineData("archive.xp3")]
    [InlineData("image.standard.magic")]
    [InlineData("A/B")]
    [InlineData("BGI / Ethornell")]
    public void RedactPathsPreservesUrlsFormatIdsAndOrdinaryText(string raw)
    {
        string redacted = SanitizedDiagnosticReportBuilder.RedactPaths(raw);
        Assert.Equal(raw, redacted);
        Assert.Equal(raw, SanitizedDiagnosticReportBuilder.RedactPaths(redacted));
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
        Assert.Equal(redacted, SanitizedDiagnosticReportBuilder.RedactPaths(redacted));
    }

    [Fact]
    public void RedactPathsHandlesNestedQuotesAndWindowsParenDirectories()
    {
        string nested = SanitizedDiagnosticReportBuilder.RedactPaths(@"""Cannot open '/Users/bob smith/My Game'""");
        Assert.Equal(@"""Cannot open '<path>'""", nested);
        Assert.Equal(nested, SanitizedDiagnosticReportBuilder.RedactPaths(nested));

        string paren = SanitizedDiagnosticReportBuilder.RedactPaths(@"C:\Program Files (x86)\My Game\data.xp3");
        Assert.Equal("<path>/data.xp3", paren);
        Assert.Equal(paren, SanitizedDiagnosticReportBuilder.RedactPaths(paren));

        string uriQuoted = SanitizedDiagnosticReportBuilder.RedactPaths(@"""file:///C:/Users/Alice%20Smith/game.xp3""");
        Assert.Equal(@"""<path>/game.xp3""", uriQuoted);
        Assert.Equal(uriQuoted, SanitizedDiagnosticReportBuilder.RedactPaths(uriQuoted));

        string proseAfterUnix = SanitizedDiagnosticReportBuilder.RedactPaths("/home/alice/dir and A/B");
        Assert.Equal("<path> and A/B", proseAfterUnix);
        Assert.Equal(proseAfterUnix, SanitizedDiagnosticReportBuilder.RedactPaths(proseAfterUnix));
    }

    [Fact]
    public void BareFileNameHandlesBothSeparatorsDirectoriesAndFileUris()
    {
        Assert.Equal("data.xp3", SanitizedDiagnosticReportBuilder.BareFileName(@"C:\Users\Alice\Games\data.xp3"));
        Assert.Equal("data.xp3", SanitizedDiagnosticReportBuilder.BareFileName("/home/alice/games/data.xp3"));
        Assert.Equal("arc.bin", SanitizedDiagnosticReportBuilder.BareFileName(@"\\FILESRV\Share\alice\arc.bin"));
        Assert.Equal("game.xp3", SanitizedDiagnosticReportBuilder.BareFileName("file:///C:/Users/Alice%20Smith/game.xp3"));
        Assert.Equal("plain.dat", SanitizedDiagnosticReportBuilder.BareFileName("plain.dat"));
        Assert.Equal("inr-A01-0003", SanitizedDiagnosticReportBuilder.BareFileName("inr-A01-0003"));
        Assert.Equal("mystery.bin", SanitizedDiagnosticReportBuilder.BareFileName("inner/mystery.bin"));
        Assert.Equal(string.Empty, SanitizedDiagnosticReportBuilder.BareFileName(null));
        Assert.Equal(string.Empty, SanitizedDiagnosticReportBuilder.BareFileName(@"C:\Users\Alice\"));
        Assert.Equal(string.Empty, SanitizedDiagnosticReportBuilder.BareFileName("/home/alice"));
        Assert.Equal(string.Empty, SanitizedDiagnosticReportBuilder.BareFileName(@"C:\Users\Alice Smith\My Game"));
        Assert.Equal(string.Empty, SanitizedDiagnosticReportBuilder.BareFileName("file:///home/alice"));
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
    public void ReportStrictlySanitizesAllFieldsIncludingDirectoryFileNameSourceAndStackTrace()
    {
        string dirOnlyReport = SanitizedDiagnosticReportBuilder.Build(new()
        {
            Version = "1.2.2",
            FileName = "/home/alice",
            InspectionSummary = @"扫描 张三\作品\game.dat 完成",
            Diagnostics =
            [
                DiagnosticMessage.Error(
                    DiagnosticCode.IoError,
                    @"打开失败 ""C:\Users\Alice Smith\My Game\data.arc""",
                    source: @"C:\Users\Alice Smith\My Game",
                    detail: @"at X in C:\Users\张 三\项目\a.cs:line 30"),
                DiagnosticMessage.Warn(
                    DiagnosticCode.UnsupportedFormat,
                    "无法识别 file:///C:/Users/Alice%20Smith/game.xp3",
                    source: "张三/作品/game.dat",
                    detail: "参考 https://github.com/org/repo/blob/main/home/alice/file.cs")
            ]
        });

        Assert.Contains("未选择文件", dirOnlyReport);
        Assert.Contains("扫描 <path>/game.dat 完成", dirOnlyReport);
        Assert.Contains(@"<path>: 打开失败 ""<path>/data.arc""", dirOnlyReport);
        Assert.Contains("at X in <path>/a.cs:line 30", dirOnlyReport);
        Assert.Contains("<path>/game.dat: 无法识别 <path>/game.xp3", dirOnlyReport);
        Assert.Contains("https://github.com/org/repo/blob/main/home/alice/file.cs", dirOnlyReport);
        Assert.DoesNotContain("Alice Smith", dirOnlyReport);
        Assert.DoesNotContain("My Game", dirOnlyReport);
        Assert.DoesNotContain("张三", dirOnlyReport);
        Assert.DoesNotContain("张 三", dirOnlyReport);
        Assert.DoesNotContain("项目", dirOnlyReport);
        Assert.DoesNotContain("/home/alice\n", dirOnlyReport);
        Assert.DoesNotContain("`/home/alice`", dirOnlyReport);

        string uriFileNameReport = SanitizedDiagnosticReportBuilder.Build(new()
        {
            Version = "1.2.2",
            FileName = "file:///C:/Users/Alice%20Smith/game.xp3",
            FileLength = 512,
            Header = Xp3Magic
        });
        Assert.Contains("- 文件名：`game.xp3`", uriFileNameReport);
        Assert.DoesNotContain("Alice", uriFileNameReport);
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

    [Fact]
    public Task ConcurrentStateMutationDuringSlowHeaderReadPreservesSnapshot()
    {
        var slowFormat = new SlowTestArchiveFormat(PngBytes());
        return host.Run(async (vm, dir) =>
        {
            string archivePath = Path.Combine(dir, "snapshot.slowarc");
            await File.WriteAllBytesAsync(archivePath, "SLOWARC!"u8.ToArray());

            Assert.True(await vm.OpenPathAsync(archivePath), vm.StatusText);
            var targetNode = vm.VisibleEntries.Single(n => n.Name == "target.bin");
            var otherNode = vm.VisibleEntries.Single(n => n.Name == "other.bin");
            vm.SelectedFileNode = targetNode;
            await ViewModelHost.WaitForPreview(vm);

            vm.InspectionSummary = @"INITIAL_SUMMARY C:\Users\InitialUser\init.xp3";
            vm.DetectedEngines.ReplaceAll(
            [
                new EngineInspectionItem("InitialEngine", "archive.initial", EngineSupportStatus.Supported, 0.95, [], [])
            ]);
            vm.Diagnostics.Clear();
            vm.Diagnostics.Add(DiagnosticMessage.Info("INITIAL_DIAG", source: @"C:\Users\InitialUser\initial.pak"));

            slowFormat.Arm();
            Task<string> reportTask = vm.BuildSanitizedDiagnosticReportAsync();
            await slowFormat.WaitForReadStartedAsync().WaitAsync(TimeSpan.FromSeconds(5));

            try
            {
                vm.SelectedFileNode = otherNode;
                vm.SelectedFileNode = null;
                vm.InspectionSummary = @"MUTATED_SUMMARY C:\Users\MutatedUser\secret.bin";
                vm.DetectedEngines.ReplaceAll(
                [
                    new EngineInspectionItem("MutatedEngine", "archive.mutated", EngineSupportStatus.Unknown, 0.1, [], [])
                ]);
                for (int i = 0; i < 10; i++)
                {
                    vm.Diagnostics.Clear();
                    vm.Diagnostics.Add(DiagnosticMessage.Error(DiagnosticCode.IoError, $"MUTATED_DIAG_{i}"));
                }
            }
            finally
            {
                slowFormat.Release();
            }

            string report = await reportTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains("- 文件名：`target.bin`", report);
            Assert.Contains("0000: 89 50 4E 47", report);
            Assert.Contains("image.standard.magic", report);
            Assert.Contains("INITIAL_SUMMARY <path>/init.xp3", report);
            Assert.Contains("archive.initial（InitialEngine）", report);
            Assert.Contains("INITIAL_DIAG", report);
            Assert.Contains("<path>/initial.pak", report);
            Assert.DoesNotContain("InitialUser", report);
            Assert.DoesNotContain("other.bin", report);
            Assert.DoesNotContain("MUTATED_SUMMARY", report);
            Assert.DoesNotContain("MutatedUser", report);
            Assert.DoesNotContain("archive.mutated", report);
            Assert.DoesNotContain("MutatedEngine", report);
            Assert.DoesNotContain("MUTATED_DIAG", report);
        }, configure: registry => registry.AddArchiveFormat(slowFormat));
    }

    private sealed class SlowTestArchiveFormat(byte[] targetPayload) : IArchiveFormat
    {
        private static readonly byte[] Magic = "SLOWARC!"u8.ToArray();
        private readonly Lock _gate = new();
        private bool _armed;
        private TaskCompletionSource? _readStarted;
        private TaskCompletionSource? _allowFinish;

        public string FormatId => "archive.test.slow";
        public string DisplayName => "Slow Test Archive";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".slowarc"];

        public void Arm()
        {
            lock (_gate)
            {
                _armed = true;
                _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _allowFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public Task WaitForReadStartedAsync()
        {
            lock (_gate)
                return _readStarted?.Task ?? Task.CompletedTask;
        }

        public void Release()
        {
            TaskCompletionSource? finish;
            lock (_gate)
            {
                _armed = false;
                finish = _allowFinish;
                _allowFinish = null;
                _readStarted = null;
            }
            finish?.TrySetResult();
        }

        private (TaskCompletionSource? Started, TaskCompletionSource? Finish) TakeGate()
        {
            lock (_gate)
            {
                if (!_armed) return (null, null);
                _armed = false;
                return (_readStarted, _allowFinish);
            }
        }

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        {
            if (source.Length < Magic.Length) return FormatProbeResult.NoMatch(FormatId);
            byte[] head = source.ReadBytesAt(0, Magic.Length);
            return head.SequenceEqual(Magic)
                ? new FormatProbeResult(FormatId, 0.99, ["SLOWARC magic"])
                : FormatProbeResult.NoMatch(FormatId);
        }

        public ValueTask<Result<IArchiveSession>> OpenAsync(
            string virtualName, IBinarySource source, OperationContext context) =>
            ValueTask.FromResult(Result<IArchiveSession>.Ok(new SlowSession(this, virtualName, source, targetPayload)));

        private sealed class SlowSession(
            SlowTestArchiveFormat owner,
            string sourceName,
            IBinarySource archiveSource,
            byte[] targetPayload) : IArchiveSession
        {
            private static readonly ArchiveEntryId TargetId = new(1);
            private static readonly ArchiveEntryId OtherId = new(2);
            private static readonly byte[] OtherPayload = new byte[16];

            public string FormatId => owner.FormatId;
            public string EngineFamily => owner.EngineFamily;
            public string SourceName => sourceName;
            public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

            public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
            {
                yield return new ArchiveEntry(TargetId, "target.bin", "target.bin", targetPayload.Length, targetPayload.Length,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
                yield return new ArchiveEntry(OtherId, "other.bin", "other.bin", OtherPayload.Length, OtherPayload.Length,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
                await Task.CompletedTask;
            }

            public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
            {
                if (entryId == TargetId)
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new SlowBinarySource(owner, targetPayload)));
                if (entryId == OtherId)
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(OtherPayload)));
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, "Unknown entry"));
            }

            public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context) =>
                throw new NotSupportedException();

            public ValueTask DisposeAsync() => archiveSource.DisposeAsync();
        }

        private sealed class SlowBinarySource(SlowTestArchiveFormat owner, byte[] payload) : IBinarySource
        {
            private readonly MemoryBinarySource _inner = new(payload);
            public long Length => _inner.Length;

            public int ReadAt(long offset, Span<byte> destination) => _inner.ReadAt(offset, destination);

            public async ValueTask<int> ReadAtAsync(
                long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
            {
                var (started, finish) = owner.TakeGate();
                if (started is not null && finish is not null)
                {
                    started.TrySetResult();
                    await finish.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                return await _inner.ReadAtAsync(offset, destination, cancellationToken).ConfigureAwait(false);
            }

            public IBinarySource Slice(long offset, long length) => _inner.Slice(offset, length);
            public Stream OpenRead() => _inner.OpenRead();
            public void Dispose() => _inner.Dispose();
            public ValueTask DisposeAsync() => _inner.DisposeAsync();
        }
    }
}
