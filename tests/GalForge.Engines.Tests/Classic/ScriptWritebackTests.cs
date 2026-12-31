using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using GalForge.Application;

namespace GalForge.Engines.Tests.Classic;

public sealed class ScriptWritebackTests
{
    private static ScriptWritebackService Service()
    {
        var encoders = new List<ITextEncoder>();
        ClassicScriptEncoderRegistration.Register(encoders.Add);
        return new(encoders);
    }

    private static async Task<byte[]> Encode(ITextEncoder encoder, string text,
        ReadOnlyMemory<byte>? template = null, ScriptEncodeOptions? options = null)
    {
        var result = await encoder.EncodeAsync(text, template, options ?? new(), Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static async Task<string> Decode(ITextDecoder decoder, byte[] data, string extension, OperationContext? context = null)
    {
        using var source = new MemoryBinarySource(data);
        var result = await decoder.DecodeAsync("script" + extension, source, context ?? Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value.Text;
    }

    private static void Put(byte[] bytes, int pos, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(pos), value);
    private static int Word(byte[] bytes, int pos) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos));

    private static byte[] Scene(bool xored, string dialogue = "こんにちは。きょうもいいおてんきですね。")
    {
        string[] lines = ["name", dialogue, "", "old message"];
        const int start = 132 + 32;
        int code = start + lines.Sum(s => s.Length * 2);
        var data = new byte[code + 8];
        Put(data, 0, 132);
        Put(data, 4, code);
        Put(data, 8, 4);
        Put(data, 12, 132);
        Put(data, 16, lines.Length);
        Put(data, 20, start);
        Put(data, 24, lines.Length);
        Put(data, 116, code + 4);
        Put(data, 120, 1);
        Put(data, code, 0x12345678);
        int p = start;
        for (int i = 0; i < lines.Length; i++)
        {
            Put(data, 132 + i * 8, (p - start) / 2);
            Put(data, 136 + i * 8, lines[i].Length);
            foreach (char c in lines[i])
            {
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(p), (ushort)(c ^ (xored ? i * 0x7087 : 0)));
                p += 2;
            }
        }
        return data;
    }

    [Theory]
    [InlineData(true, "auto", true)]
    [InlineData(false, "auto", false)]
    [InlineData(true, "plain", false)]
    [InlineData(false, "xored", true)]
    public async Task SiglusPreservesCodeAndNamesAndReusesFinalPool(bool sourceXor, string variant, bool targetXor)
    {
        byte[] raw = Scene(sourceXor);
        var decoder = new SiglusSceneTextDecoder();
        var encoder = new SiglusSceneTextEncoder();
        string script = await Decode(decoder, raw, ".ss");
        Assert.Contains("old message", script);
        string edit = script.Replace("NAME\tname", "NAME\t新名字")
            .Replace("old message", @"x\n\t\\");
        byte[] result = await Encode(encoder, edit, raw, new(variant, "utf-16le"));
        Assert.Equal(raw.Length, Word(result, 20));
        Assert.Equal(raw[164..], result[164..raw.Length]);
        Assert.Equal(raw[..20], result[..20]);
        Assert.Equal(raw[24..132], result[24..132]);
        Assert.Equal(0, Word(result, 152));
        Assert.Equal((ushort)('こ' ^ (targetXor ? 0x7087 : 0)), BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(raw.Length + 6)));
        Assert.Equal(4, Word(result, 160));
        foreach (var (c, i) in "x\n\t\\".Select((c, i) => (c, i)))
            Assert.Equal((ushort)(c ^ (targetXor ? 3 * 0x7087 : 0)), BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(result.Length - 8 + i * 2)));
        string decoded = await Decode(decoder, result, ".ss");
        Assert.Contains("NAME\t新名字", decoded);
        Assert.Contains("TEXT\tx\\n\\t\\", decoded);
        Assert.Contains("こんにちは", decoded);
        byte[] shorter = await Encode(encoder, "[0000] A", result);
        Assert.Equal(raw.Length, Word(shorter, 20));
        Assert.Equal(result.Length - 4, shorter.Length);
        Assert.Contains("NAME\tA", await Decode(decoder, shorter, ".ss"));
    }

    [Theory]
    [InlineData("shift_jis", "こんにちは", true)]
    [InlineData("gbk", "中文对话", false)]
    [InlineData("utf-8", "汉", true)]
    public async Task CatSceneRebuildsOffsetsAndPreservesPrefix(string encoding, string value, bool compress)
    {
        var encoder = new CatSceneTextEncoder();
        var decoder = new CatSceneTextDecoder();
        const string source = "0000\tCMD\tgo\n0001\tNAME\tname\n0002\tTEXT\told\n0003\tEMPTY\n0004\t0x1234\n";
        var packed = await Encode(encoder, source);
        byte[] body = InflateScene(packed);
        byte[] extended = [.. I(body.Length - 12), .. I(42), .. I(4), .. I(24), 7, 6, 5, 4, .. body[16..]];
        byte[] z = Z(extended);
        byte[] raw = [.. "CatScene"u8, .. I(z.Length), .. I(extended.Length), .. z];
        string edit = (await Decode(decoder, raw, ".cst")).Replace("old", value + @"\r\n\t\\")
            .Replace("name", "n");
        byte[] result = await Encode(encoder, edit, raw, new("cst", encoding, compress));
        Assert.Equal(edit, await Decode(decoder, result, ".cst"));
        Assert.Equal(extended[4..20], InflateScene(result)[4..20]);
        Assert.Equal(result.Length - 16, Word(result, 8));
    }

    [Fact]
    public async Task SiglusWarnsIfShortControlHeavyEditChangesDecoderHeuristic()
    {
        byte[] raw = Scene(false, "こんにちは");
        var diagnostics = new ListDiagnosticSink();
        var context = new OperationContext { Diagnostics = diagnostics };
        var result = await new SiglusSceneTextEncoder().EncodeAsync(@"[0003] x\n\t\\", raw, new("plain"), context);
        Assert.True(result.IsSuccess);
        Assert.Equal(Encoding.Unicode.GetBytes("x\n\t\\"), result.Value[^8..]);
        Assert.Equal(DiagnosticCode.AmbiguousMatch, Assert.Single(diagnostics.Snapshot()).Code);
    }

    private static byte[] InflateScene(byte[] data)
    {
        using var z = new ZLibStream(new MemoryStream(data[16..]), CompressionMode.Decompress);
        var bytes = new byte[Word(data, 12)];
        z.ReadExactly(bytes);
        return bytes;
    }

    [Theory]
    [InlineData("shift_jis", "ありがとう")]
    [InlineData("gbk", "中文对话")]
    [InlineData("utf-8", "中文消息")]
    public async Task EscudeWritesRelativeOffsetsAndObfuscatedTerminators(string encoding, string value)
    {
        var encoder = new EscudeMessageTextEncoder();
        var decoder = new EscudeTextDecoder();
        byte[] raw = await Encode(encoder, "0000\tA\n0001\tbefore\n0002\t\n");
        string edit = (await Decode(decoder, raw, ".001")).Replace("\tA", "\t" + value + @"\n\t\\").Replace("before", "s");
        byte[] result = await Encode(encoder, edit, raw, new("mess", encoding));
        Assert.Equal(3, Word(result, 8));
        Assert.Equal(result.Length - 28, Word(result, 12));
        Assert.Equal(0x55, result[^1]);
        Assert.Equal(0x55, result[28 + Word(result, 20) - 1]);
        string decoded = await Decode(decoder, result, ".bin");
        Assert.Contains(value + "\\n\t\\", decoded);
        Assert.Contains("0001\ts", decoded);
        Assert.Contains("0002\t", decoded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BgiBsiJsonRoundTripsUtf8AndEmptyBlocks(bool compress)
    {
        var encoder = new BgiTextEncoder();
        var decoder = new BgiTextDecoder();
        byte[] raw = await Encode(encoder, """{"main":{"first":"あ","second":"longer"},"empty":{}}""");
        string edit = (await Decode(decoder, raw, ".bsi")).Replace("あ", @"中文\n\t\\日本語").Replace("longer", "b");
        byte[] result = await Encode(encoder, edit, raw, new("bsi", "utf-8", compress));
        Assert.Equal(compress, BgiDscCodec.IsDsc(result));
        string json = await Decode(decoder, result, ".bsi");
        using var document = JsonDocument.Parse(json);
        Assert.Equal("中文\n\t\\日本語", document.RootElement.GetProperty("main").GetProperty("first").GetString());
        Assert.Equal(edit, json);
    }

    [Theory]
    [InlineData("bitmap-db", "shift_jis", "テスト")]
    [InlineData("scenario-db", "gbk", "测")]
    [InlineData("scenario-db", "utf-8", "汉")]
    public async Task BgiDatabaseNamesAndFloatBitsRoundTrip(string variant, string encoding, string value)
    {
        bool bitmap = variant == "bitmap-db";
        string columns = bitmap ? "0x3F800000\t1\t" : "";
        string source = $"0000\t{columns}A\n0001\t{columns}old name";
        var encoder = new BgiTextEncoder();
        var decoder = new BgiTextDecoder();
        byte[] raw = await Encode(encoder, source, options: new(variant));
        string edit = (await Decode(decoder, raw, ".bgi")).Replace("\tA", "\t" + value).Replace("old name", "x");
        byte[] result = await Encode(encoder, edit, raw, new("auto", encoding, true));
        Assert.Equal(edit, await Decode(decoder, result, ".bgi"));
        byte[] data = BgiDscCodec.Decode(result);
        Assert.Equal(4 + 2 * (bitmap ? 32 : 64), data.Length);
        if (bitmap) Assert.Equal(0x3F800000, Word(data, 4));
    }

    private static byte[] BgiScript(bool header)
    {
        byte[] code = [.. I(0x10), .. I(3), .. I(36), .. I(3), .. I(38),
            .. I(0x7F), .. I(45), .. I(3), .. I(0x1B), .. "A\0longer\0file\0"u8];
        return header ? [.. "BurikoCompiledScriptVer1.00\0"u8, .. I(8), .. I(0), .. code] : code;
    }

    [Theory]
    [InlineData(true, "v1")]
    [InlineData(false, "auto")]
    public async Task BgiRelocatesStringsAndLineReferencesOnly(bool header, string variant)
    {
        var decoder = new BgiTextDecoder();
        var encoder = new BgiTextEncoder();
        byte[] raw = BgiScript(header);
        string edit = (await Decode(decoder, raw, ".bgi")).Replace("\"A\"", "\"こんにちは\\n\\t\\\\\\\"\"").Replace("longer", "x");
        byte[] packed = await Encode(encoder, edit, raw, new(variant, "shift_jis", true));
        Assert.Equal(edit, await Decode(decoder, packed, ".bgi"));
        byte[] data = BgiDscCodec.Decode(packed);
        int start = header ? 36 : 0;
        Assert.Equal(raw[..(start + 16)], data[..(start + 16)]);
        Assert.Equal(51, Word(data, start + 16));
        Assert.Equal(53, Word(data, start + 24));
        Assert.Equal(3, Word(data, start + 28));
        byte[] smaller = await Encode(encoder, edit.Replace("こんにちは", "a"), packed);
        Assert.Contains("push_string(\"a\\n", await Decode(decoder, smaller, ".bgi"));
    }

    [Theory]
    [InlineData(0x16)]
    [InlineData(0x456)]
    [InlineData(0x700)]
    public async Task BgiRejectsUnknownOrVariableWidthOpcodes(int opcode)
    {
        byte[] raw = BgiScript(true);
        Put(raw, 36, opcode);
        var result = await new BgiTextEncoder().EncodeAsync("", raw, new("v1"), Default);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, result.Error?.Code);
    }

    [Fact]
    public async Task BgiSharedPointersCanDivergeAndUnusedBytesSurvive()
    {
        byte[] raw = [.. BgiScript(true), .. "debug\0"u8];
        Put(raw, 36 + 16, 36); // Both push_string instructions now refer to "A".
        var decoder = new BgiTextDecoder();
        string script = await Decode(decoder, raw, ".bgi");
        int first = script.IndexOf("\"A\"", StringComparison.Ordinal);
        string edit = script.Remove(first, 3).Insert(first, "\"translation\"");
        byte[] result = await Encode(new BgiTextEncoder(), edit, raw);
        Assert.Equal(edit, await Decode(decoder, result, ".bgi"));
        Assert.NotEqual(Word(result, 36 + 8), Word(result, 36 + 16));
        Assert.True(result.AsSpan().EndsWith("longer\0file\0debug\0"u8));
    }

    [Fact]
    public async Task EscudeTemplateDisambiguatesUnchangedLiteralBackslashes()
    {
        var encoder = new EscudeMessageTextEncoder();
        byte[] source = await Encode(encoder, "0000\t" + @"folder\\name\\test");
        string decoded = await Decode(new EscudeTextDecoder(), source, ".001");
        Assert.Contains(@"folder\name\test", decoded);
        Assert.Equal(source, await Encode(encoder, decoded, source));
    }

    private static byte[] NexasPool(bool legacy, bool wrapper)
    {
        int start = legacy ? 32 : wrapper ? 68 : 36;
        byte[] data = [.. new byte[start], .. "\0L_start\0old text\0"u8, 0xCC, 0xDD, 0xFF];
        if (legacy)
        {
            Put(data, 0, 3);
            Put(data, 24, 42);
        }
        else
        {
            if (wrapper)
            {
                Put(data, 0, 4);
                Put(data, 12, 14);
            }
            Put(data, start - 32, 3);
            Put(data, start - 28, 27);
        }
        Put(data, start - 4, 3);
        return data;
    }

    [Theory]
    [InlineData(false, false, "pool-a", "shift_jis", "こんにちは")]
    [InlineData(false, true, "pool-a", "gbk", "中文对话")]
    [InlineData(true, false, "pool-b", "utf-8", "汉")]
    [InlineData(true, false, "auto", "shift_jis", "テスト")]
    public async Task NexasKeepsWrapperEmptyStringAndDebugSymbols(bool legacy, bool wrapper,
        string variant, string encoding, string value)
    {
        byte[] raw = NexasPool(legacy, wrapper);
        var decoder = new NexasTextDecoder();
        string edit = (await Decode(decoder, raw, ".bin")).Replace("old text", value + @"\n\t\\").Replace("L_start", "L_s");
        byte[] result = await Encode(new NexasTextEncoder(), edit, raw, new(variant, encoding));
        int start = legacy ? 32 : wrapper ? 68 : 36;
        Assert.Equal(raw[..(start + 1)], result[..(start + 1)]);
        Assert.Equal(raw[^3..], result[^3..]);
        string decoded = await Decode(decoder, result, ".bin");
        Assert.Contains("LABEL\tL_s", decoded);
        Assert.Contains("TEXT\t" + value + "\\n\\t\\", decoded);
    }

    private static byte[] Inline()
    {
        byte[] code = [12, 0, .. I(0), 11, 0, .. I(2), .. "a\0"u8, 11, 0, .. I(7), .. "longer\0"u8, 8, 0, .. I(-1)];
        return [.. I(0), .. I(0), .. I(4), .. I(code.Length), .. I(-1), .. I(0), .. I(14), .. I(code.Length), .. code];
    }

    [Fact]
    public async Task NexasInlineAdjustsTableAndBodySize()
    {
        byte[] raw = Inline();
        var decoder = new NexasTextDecoder();
        string edit = (await Decode(decoder, raw, ".bin")).Replace("TEXT\ta", "TEXT\tこんにちは").Replace("longer", "x");
        byte[] result = await Encode(new NexasTextEncoder(), edit, raw, new("inline-c"));
        Assert.Equal(result.Length - 32, Word(result, 12));
        Assert.Equal(-1, Word(result, 16));
        Assert.Equal(23, Word(result, 24));
        Assert.Equal(result.Length - 32, Word(result, 28));
        Assert.Equal(11, Word(result, 40));
        Assert.Equal(raw[^6..], result[^6..]);
        string decoded = await Decode(decoder, result, ".bin");
        Assert.Contains("TEXT\tこんにちは", decoded);
        Assert.Contains("TEXT\tx", decoded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NexasRefusesUnclearJumpOrInteriorOffset(bool jump)
    {
        byte[] raw = Inline();
        string edit = (await Decode(new NexasTextDecoder(), raw, ".bin")).Replace("longer", "x");
        if (jump) raw[32] = 0x55;
        else Put(raw, 24, 13);
        var result = await new NexasTextEncoder().EncodeAsync(edit, raw, new(), Default);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, result.Error?.Code);
    }

    private sealed class ChsResolver(byte[] table) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context) =>
            ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(table)));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePath, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>(["CHS.TBL"]);
    }

    [Fact]
    public async Task NexasReversesChsMapping()
    {
        using var folder = new TestDirectory();
        string path = folder.FilePath("CHS.TBL");
        byte[] table = new byte[122880];
        BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(0x8140 * 2), 0xD6D0);
        await File.WriteAllBytesAsync(path, table);
        byte[] raw = NexasPool(false, false);
        var decoder = new NexasTextDecoder();
        string edit = (await Decode(decoder, raw, ".bin")).Replace("old text", "中文");
        byte[] result = await Encode(new NexasTextEncoder(), edit, raw,
            new(ExtraOptions: new Dictionary<string, string> { ["chs_tbl"] = path }));
        Assert.Equal(new byte[] { 0x81, 0x40, 0xCE, 0xC4 }, result[^8..^4]);
        Assert.Contains("TEXT\t中文", await Decode(decoder, result, ".bin", Default.WithCompanionResolver(new ChsResolver(table))));
    }

    [Fact]
    public async Task RejectsBadIndexesUnrepresentableCharactersAndInvalidStructures()
    {
        var service = Service();
        Assert.Equal(5, service.Encoders.Count);
        Assert.Null(service.FindEncoder(".bin"));
        Assert.IsType<SiglusSceneTextEncoder>(service.FindEncoder("SS"));
        Assert.IsType<NexasTextEncoder>(service.FindEncoder("TEXT.NEXAS.BIN"));
        foreach (var (format, variant, text) in new[]
        {
            (".cst", "cst", "0001\tTEXT\tbad index"),
            (".001", "mess", "0000\t😀"),
            (".001", "mess", "0000\ttext\0rest"),
            (".bgi", "bsi", """{"block":{"key":123}}"""),
            (".bgi", "bitmap-db", "0000\t0x0\t0\t" + new string('a', 28)),
            (".bgi", "scenario-db", "0000\t" + new string('a', 64))
        })
        {
            var result = await service.FindEncoder(format)!.EncodeAsync(text, null, new(variant), Default);
            Assert.Equal(DiagnosticCode.MalformedData, result.Error?.Code);
        }
        var small = new OperationContext { Limits = new ResourceLimits { MaxEntryCount = 1 } };
        var limited = await service.FindEncoder(".001")!.EncodeAsync("0000\ta\n0001\tb", null, new(), small);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, limited.Error?.Code);
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("GalForge-Script-");
        public string FilePath(string name) => Path.Combine(_root.FullName, name);
        public void Dispose() => _root.Delete(true);
    }

    private sealed class Callback(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }

    [Fact]
    public async Task ServiceWritesUtf8AndRejectsMissingTemplatesAmbiguityAndOverwrite()
    {
        using var folder = new TestDirectory();
        string input = folder.FilePath("scene.txt"), output = folder.FilePath("scene.001");
        var service = Service();
        await File.WriteAllTextAsync(input, "0000\t中文消息\n0001\tこんにちは", Encoding.UTF8);
        var options = new ScriptEncodeOptions(EncodingName: "utf-8");
        var result = await service.EncodeFileAsync(input, output, ".001", null, options, false, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, result.Value.EntryCount);
        byte[] first = await File.ReadAllBytesAsync(output);
        Assert.Equal(first.LongLength, result.Value.OutputBytes);
        Assert.Contains("中文消息", await Decode(new EscudeTextDecoder(), first, ".001"));
        await File.WriteAllTextAsync(input, "0000\tother");
        var blocked = await service.EncodeFileAsync(input, output, ".001", null, options, false, Default);
        Assert.Equal(DiagnosticCode.CollisionDetected, blocked.Error?.Code);
        Assert.Equal(first, await File.ReadAllBytesAsync(output));
        var replaced = await service.EncodeFileAsync(input, output, ".001", null, options, true, Default);
        Assert.True(replaced.IsSuccess);
        Assert.Equal(1, replaced.Value.EntryCount);
        var missing = await service.EncodeFileAsync(input, output, ".ss", null, new(), true, Default);
        Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error?.Code);
        var ambiguous = await service.EncodeFileAsync(input, output, ".bin", null, new(), true, Default);
        Assert.Equal(DiagnosticCode.AmbiguousMatch, ambiguous.Error?.Code);
        var unsafePath = await service.EncodeFileAsync(input, folder.FilePath("CON.001"), ".001", null, new(), true, Default);
        Assert.Equal(DiagnosticCode.PathValidationFailed, unsafePath.Error?.Code);
        await File.WriteAllBytesAsync(input, [0xFF, 0xFF]);
        var invalid = await service.EncodeFileAsync(input, output, ".001", null, options, true, Default);
        Assert.Equal(DiagnosticCode.MalformedData, invalid.Error?.Code);
    }

    [Fact]
    public async Task ServicePreflightsTemplatesAndKeepsDirectoryProgressMonotonic()
    {
        using var folder = new TestDirectory();
        string input = folder.FilePath("scripts"), output = Path.Combine(input, "output"), templates = folder.FilePath("templates");
        Directory.CreateDirectory(Path.Combine(input, "scene"));
        Directory.CreateDirectory(Path.Combine(templates, "scene"));
        Directory.CreateDirectory(output);
        await File.WriteAllTextAsync(Path.Combine(output, "skip.txt"), "skip");
        await File.WriteAllTextAsync(Path.Combine(input, "a.txt"), "[0000] Alice");
        await File.WriteAllTextAsync(Path.Combine(input, "scene/b.ss.txt"), "[0000] Bob");
        await File.WriteAllBytesAsync(Path.Combine(templates, "a.ss"), Scene(true));
        var service = Service();
        var missing = await service.EncodeDirectoryAsync(input, output, ".ss", templates, new(), false, Default);
        Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error?.Code);
        Assert.False(File.Exists(Path.Combine(output, "a.ss")));
        await File.WriteAllBytesAsync(Path.Combine(templates, "scene/b.ss"), Scene(false));
        var updates = new List<OperationProgress>();
        var context = Default.WithProgress(new Callback(updates.Add));
        var batch = await service.EncodeDirectoryAsync(input, output, ".ss", templates, new(), false, context);
        Assert.True(batch.IsSuccess, batch.Error?.Message);
        Assert.Equal(2, batch.Value.Count);
        Assert.All(updates, p => Assert.True(p.Stage is "script.scan" or "script.batch"));
        Assert.Equal(new long[] { 0, 1, 2 }, updates.Where(p => p.Stage == "script.batch").Select(p => p.Completed));
        Assert.Contains("NAME\tAlice", await Decode(new SiglusSceneTextDecoder(), await File.ReadAllBytesAsync(Path.Combine(output, "a.ss")), ".ss"));
        Assert.Contains("NAME\tBob", await Decode(new SiglusSceneTextDecoder(), await File.ReadAllBytesAsync(Path.Combine(output, "scene/b.ss")), ".ss"));
        var collision = await service.EncodeDirectoryAsync(input, output, ".ss", templates, new(), false, Default);
        Assert.Equal(DiagnosticCode.CollisionDetected, collision.Error?.Code);
    }

    [Fact]
    public async Task CancellationDuringTemporaryWritePreservesExistingDestination()
    {
        using var folder = new TestDirectory();
        string input = folder.FilePath("script.txt"), output = folder.FilePath("script.001");
        await File.WriteAllTextAsync(input, "0000\t" + new string('A', 150000));
        await File.WriteAllTextAsync(output, "original");
        using var cts = new CancellationTokenSource();
        var context = new OperationContext
        {
            CancellationToken = cts.Token,
            Progress = new Callback(p =>
            {
                if (p.Stage != "script.write") return;
                Assert.Single(Directory.GetFiles(folder.FilePath(""), "*.tmp"));
                cts.Cancel();
            })
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service().EncodeFileAsync(input, output, ".001", null, new(), true, context));
        Assert.Equal("original", await File.ReadAllTextAsync(output));
        Assert.Empty(Directory.GetFiles(folder.FilePath(""), "*.tmp"));
    }
}
