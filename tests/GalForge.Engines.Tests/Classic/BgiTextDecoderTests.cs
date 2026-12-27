using System.Buffers.Binary;
using System.Text.Json;

namespace GalForge.Engines.Tests.Classic;

public class BgiTextDecoderTests
{
    private const uint InitialKey = 0x12345678;

    [Fact]
    public void DscDecodesLiteralsAndOverlappingBackReferences()
    {
        var depths = new byte[512];
        foreach (int symbol in new[] { 'A', 'B', 257, 260 }) depths[symbol] = 9;
        byte[] expected = Encoding.ASCII.GetBytes("ABABABABABA");
        byte[] dsc = BuildDsc(
            expected,
            depths,
            [(65, 0), (66, 0), (257, 2), (260, 2)]);

        byte[] decoded = BgiDscCodec.Decode(dsc);

        Assert.Equal(expected, decoded);
    }

    [Fact]
    public void DscRejectsTruncatedOrInconsistentStreams()
    {
        byte[] payload = Encoding.ASCII.GetBytes("DSC payload");
        byte[] dsc = BuildLiteralDsc(payload);

        Assert.False(BgiDscCodec.TryDecode(dsc[..0x100], 1 << 20, out _, out string? truncated));
        Assert.NotNull(truncated);

        byte[] corrupt = (byte[])dsc.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(corrupt.AsSpan(0x14), (uint)payload.Length + 1);
        Assert.False(BgiDscCodec.TryDecode(corrupt, 1 << 20, out _, out _));
    }

    [Fact]
    public void DisassemblesV1BytecodeWithUnalignedStringTable()
    {
        byte[] script = BuildScript();
        Assert.NotEqual(0, script.Length % 4);
        Assert.True(BgiScriptDisassembler.LooksLikeBytecode(script));

        string text = BgiScriptDisassembler.Disassemble(script, out int codeSize);

        Assert.Equal(24, codeSize);
        Assert.Contains("push_offset(L0000C)", text);
        Assert.Contains("push_string(\"#Test\")", text);
        Assert.Contains("ret()", text);
    }

    [Fact]
    public async Task DecodesDscWrappedScriptThroughTextDecoder()
    {
        byte[] script = BuildScript();
        Assert.NotEqual(0, script.Length % 4);
        byte[] dsc = BuildLiteralDsc(script);
        var decoder = new BgiTextDecoder();
        using var source = new MemoryBinarySource(dsc);

        Assert.True(decoder.Probe("Scenario0000", source, ResourceLimits.Default).IsMatch);

        var result = await decoder.DecodeAsync("Scenario0000", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Contains("push_string(\"#Test\")", result.Value.Text);
        Assert.Equal(script, result.Value.DecodedBytes);
        Assert.Equal("true", result.Value.Metadata!["bgi.dsc"]);
        Assert.Equal(".txt", result.Value.SuggestedExtension);
    }

    [Fact]
    public void ResolvesOptionalOperandOfOpcode016()
    {
        using var noArg = new MemoryStream();
        WriteU32(noArg, 0x10);
        WriteU32(noArg, 0x16);
        WriteU32(noArg, 0x03);
        WriteU32(noArg, 20);
        WriteU32(noArg, 0x1B);
        noArg.Write("#Test\0"u8);
        string noArgText = BgiScriptDisassembler.Disassemble(noArg.ToArray(), out int noArgCodeSize);
        Assert.Equal(20, noArgCodeSize);
        Assert.Contains("f_016();", noArgText);
        Assert.Contains("push_string(\"#Test\")", noArgText);

        using var withArg = new MemoryStream();
        WriteU32(withArg, 0x10);
        WriteU32(withArg, 0x16);
        WriteU32(withArg, 0x1234);
        WriteU32(withArg, 0x1B);
        string withArgText = BgiScriptDisassembler.Disassemble(withArg.ToArray(), out int withArgCodeSize);
        Assert.Equal(16, withArgCodeSize);
        Assert.Contains("f_016(4660);", withArgText);
    }

    [Fact]
    public async Task RecognizesBitmapNameDbAndScenarioDb()
    {
        byte[] bitmap = BuildBitmapNameDb(("bg01.png", 0x3F800000), ("ev01.png", 0x3F400000));
        byte[] scenario = BuildScenarioDb("scenario01", "scenario02");
        var decoder = new BgiTextDecoder();
        using var bitmapSource = new MemoryBinarySource(BuildLiteralDsc(bitmap));
        using var scenarioSource = new MemoryBinarySource(scenario);

        Assert.True(decoder.Probe("BitmapNameDB", bitmapSource, ResourceLimits.Default).IsMatch);
        Assert.True(decoder.Probe("ScenarioDB", scenarioSource, ResourceLimits.Default).IsMatch);

        var bitmapResult = await decoder.DecodeAsync("BitmapNameDB", bitmapSource, OperationContext.Default);
        Assert.True(bitmapResult.IsSuccess, bitmapResult.Error?.Message);
        Assert.Contains("BitmapNameDB", bitmapResult.Value.Text);
        Assert.Contains("bg01.png", bitmapResult.Value.Text);
        Assert.Contains("ev01.png", bitmapResult.Value.Text);

        var scenarioResult = await decoder.DecodeAsync("ScenarioDB", scenarioSource, OperationContext.Default);
        Assert.True(scenarioResult.IsSuccess, scenarioResult.Error?.Message);
        Assert.Contains("ScenarioDB", scenarioResult.Value.Text);
        Assert.Contains("scenario01", scenarioResult.Value.Text);
        Assert.Contains("scenario02", scenarioResult.Value.Text);
    }

    [Fact]
    public void DoesNotMatchUnrelatedBinaryData()
    {
        var decoder = new BgiTextDecoder();
        byte[] noise = Enumerable.Range(0, 96).Select(i => (byte)(i * 37 + 11)).ToArray();
        using var source = new MemoryBinarySource(noise);

        Assert.False(decoder.Probe("unknown.bin", source, ResourceLimits.Default).IsMatch);
    }

    [Fact]
    public async Task DecodesBsiStringTableAsJson()
    {
        using var stream = new MemoryStream();
        WriteU32(stream, 2);
        stream.Write("main\0"u8);
        WriteU32(stream, 2);
        stream.Write("k1\0こんにちは\0"u8);
        stream.Write("quote\0say \"hi\"\0"u8);
        stream.Write("empty\0"u8);
        WriteU32(stream, 0);
        byte[] bsi = stream.ToArray();
        var decoder = new BgiTextDecoder();
        using var rawSource = new MemoryBinarySource(bsi);
        Assert.True(decoder.Probe("sc._bsi", rawSource, ResourceLimits.Default).IsMatch);

        using var dscSource = new MemoryBinarySource(BuildLiteralDsc(bsi));
        var result = await decoder.DecodeAsync("sc._bsi", dscSource, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(".json", result.Value.SuggestedExtension);
        Assert.Contains("BSI 字符串表", result.Value.Metadata!["bgi.detail"]);
        using var document = JsonDocument.Parse(result.Value.Text);
        Assert.Equal("こんにちは", document.RootElement.GetProperty("main").GetProperty("k1").GetString());
        Assert.Equal("say \"hi\"", document.RootElement.GetProperty("main").GetProperty("quote").GetString());
        Assert.Empty(document.RootElement.GetProperty("empty").EnumerateObject());
    }

    [Fact]
    public async Task FallbackExtractsCp932StringsFromWrappedBinary()
    {
        byte[] payload = [0x10, 0, 0, 0, 0, 0, 0, 0, 0x16, 0, 0, 0, 0];
        byte[] text = CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetBytes("テスト");
        byte[] dsc = BuildLiteralDsc([.. payload, .. text, 0, .. "ABC\0"u8]);
        var decoder = new BgiTextDecoder();
        using var source = new MemoryBinarySource(dsc);

        var result = await decoder.DecodeAsync("dialog._bp", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Contains("テスト", result.Value.Text);
        Assert.Contains("ABC", result.Value.Text);
    }

    [Fact]
    public async Task BgiArcUnpacksDscEntriesOnOpen()
    {
        byte[] script = BuildScript();
        byte[] dsc = BuildLiteralDsc(script);
        byte[] arc = BuildPackFile(("Scenario0000", dsc));
        using var source = new MemoryBinarySource(arc);
        var format = new BgiArcArchiveFormat();

        var opened = await format.OpenAsync("data010.arc", source, OperationContext.Default);

        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entry = Assert.Single(await CollectEntries(session));
        Assert.Equal(script.Length, (int)entry.UnpackedSize!.Value);
        var entrySource = await session.OpenEntrySourceAsync(entry.Id, OperationContext.Default);
        Assert.True(entrySource.IsSuccess, entrySource.Error?.Message);
        await using var openedSource = entrySource.Value;
        Assert.Equal(script, openedSource.ReadBytesAt(0, script.Length));
    }

    [Fact]
    public void RecognizesBpScriptHeaderForStringFallback()
    {
        byte[] bp = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(bp.AsSpan(0), 0x10);
        BinaryPrimitives.WriteUInt32LittleEndian(bp.AsSpan(4), 16);
        "ABC\0"u8.CopyTo(bp.AsSpan(16));
        using var source = new MemoryBinarySource(bp);

        Assert.True(new BgiTextDecoder().Probe("title._bp", source, ResourceLimits.Default).IsMatch);
    }

    private static byte[] BuildScript()
    {
        using var stream = new MemoryStream();
        WriteU32(stream, 0x10);              // load_base
        WriteU32(stream, 0x01);              // push_offset
        WriteU32(stream, 12);                // target L0000C
        WriteU32(stream, 0x03);              // push_string
        WriteU32(stream, 24);                // string table starts right after code
        WriteU32(stream, 0x1B);              // ret
        stream.Write("#Test\0"u8);
        return stream.ToArray();
    }

    private static byte[] BuildLiteralDsc(byte[] payload)
    {
        var depths = new byte[512];
        for (int symbol = 0; symbol < 256; symbol++) depths[symbol] = 8;
        return BuildDsc(payload, depths, payload.Select(b => ((int)b, 0)).ToArray());
    }

    private static byte[] BuildDsc(
        byte[] output,
        byte[] depths,
        IReadOnlyList<(int Symbol, int Distance)> tokens)
    {
        const int bitStreamOffset = BgiDscCodec.BitStreamOffset;
        var codes = new (long Code, int Depth)[512];
        long nextCode = 0;
        int previousDepth = 0;
        foreach (int symbol in Enumerable.Range(0, 512)
                     .Where(s => depths[s] > 0)
                     .OrderBy(s => depths[s])
                     .ThenBy(s => s))
        {
            int depth = depths[symbol];
            nextCode <<= depth - previousDepth;
            codes[symbol] = (nextCode, depth);
            nextCode++;
            previousDepth = depth;
        }

        var bits = new List<int>();
        foreach (var (symbol, distance) in tokens)
        {
            var (code, depth) = codes[symbol];
            for (int shift = depth - 1; shift >= 0; shift--)
                bits.Add((int)((code >> shift) & 1));
            if (symbol >= 256)
            {
                if (distance < 2) throw new ArgumentOutOfRangeException(nameof(tokens));
                int value = distance - 2;
                for (int shift = 11; shift >= 0; shift--)
                    bits.Add((value >> shift) & 1);
            }
        }

        byte[] result = new byte[bitStreamOffset + (bits.Count + 7) / 8];
        Encoding.ASCII.GetBytes("DSC FORMAT 1.00\0", result.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x10), InitialKey);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x14), (uint)output.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x18), (uint)tokens.Count);

        uint key = InitialKey;
        uint magic = (uint)BinaryPrimitives.ReadUInt16LittleEndian(result) << 16;
        for (int symbol = 0; symbol < 512; symbol++)
            result[BgiDscCodec.HeaderSize + symbol] = (byte)(depths[symbol] + NextKey(ref key, magic));
        for (int i = 0; i < bits.Count; i++)
        {
            if (bits[i] != 0)
                result[bitStreamOffset + (i >> 3)] |= (byte)(0x80 >> (i & 7));
        }
        return result;
    }

    private static byte NextKey(ref uint key, uint magic)
    {
        unchecked
        {
            uint low = 20021u * (key & 0xffff);
            uint high = magic | (key >> 16);
            high = high * 20021u + key * 346u;
            high = (high + (low >> 16)) & 0xffff;
            key = (high << 16) + (low & 0xffff) + 1;
            return (byte)high;
        }
    }

    private static byte[] BuildBitmapNameDb(params (string Name, uint Value)[] entries)
    {
        byte[] data = new byte[4 + entries.Length * 32];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            int record = 4 + i * 32;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(record), entries[i].Value);
            Encoding.ASCII.GetBytes(entries[i].Name, data.AsSpan(record + 4, 28));
        }
        return data;
    }

    private static byte[] BuildScenarioDb(params string[] names)
    {
        byte[] data = new byte[4 + names.Length * 64];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)names.Length);
        for (int i = 0; i < names.Length; i++)
            Encoding.ASCII.GetBytes(names[i], data.AsSpan(4 + i * 64, 64));
        return data;
    }

    private static void WriteU32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static byte[] BuildPackFile(params (string Name, byte[] Data)[] entries)
    {
        using var stream = new MemoryStream();
        stream.Write("PackFile    "u8);
        WriteU32(stream, (uint)entries.Length);
        int offset = 0;
        foreach (var (name, data) in entries)
        {
            byte[] nameField = new byte[16];
            Encoding.ASCII.GetBytes(name, nameField.AsSpan(0, 16));
            stream.Write(nameField);
            WriteU32(stream, (uint)offset);
            WriteU32(stream, (uint)data.Length);
            WriteU32(stream, 0);
            WriteU32(stream, 0);
            offset += data.Length;
        }
        foreach (var (_, data) in entries) stream.Write(data);
        return stream.ToArray();
    }

    private static async Task<List<ArchiveEntry>> CollectEntries(IArchiveSession session)
    {
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default))
            entries.Add(entry);
        return entries;
    }
}
