using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class NexasTextDecoderTests
{
    private static readonly Encoding Cp932 = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;

    [Fact]
    public async Task NexasDecodesScriptStringPool()
    {
        byte[] script = BuildNexas(
            [],
            Cp932.GetBytes("L_Cook10"),
            Cp932.GetBytes("@v04040001「焼けた～」"),
            Gbk.GetBytes("中文对话"),
            Cp932.GetBytes("SelectEvent.bin"));
        var decoder = new NexasTextDecoder();
        using var source = new MemoryBinarySource(script);
        Assert.True(decoder.Probe("かすり01.bin", source, ResourceLimits.Default).IsMatch);

        var decoded = await decoder.DecodeAsync("かすり01.bin", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# NeXAS script — pool layout — 5 code words, 5 strings, 4 text entries", decoded.Value.Text);
        Assert.Contains("LABEL\tL_Cook10", decoded.Value.Text);
        Assert.Contains("TEXT\t@v04040001「焼けた～」", decoded.Value.Text);
        Assert.Contains("TEXT\t中文对话", decoded.Value.Text);
        Assert.Contains("TEXT\tSelectEvent.bin", decoded.Value.Text);
        Assert.Equal("pool", decoded.Value.Metadata!["nexas.layout"]);
        Assert.StartsWith("A ", decoded.Value.Metadata!["nexas.family"]);
        Assert.Equal("5", decoded.Value.Metadata!["nexas.codeWords"]);
        Assert.Equal("5", decoded.Value.Metadata!["nexas.strings"]);
        Assert.Equal("1", decoded.Value.Metadata!["nexas.labels"]);
        Assert.Equal("4", decoded.Value.Metadata!["nexas.texts"]);
        Assert.Equal(".txt", decoded.Value.SuggestedExtension);

        using (var wrongExtension = new MemoryBinarySource(script))
            Assert.False(decoder.Probe("script.dat", wrongExtension, ResourceLimits.Default).IsMatch);

        using (var broken = new MemoryBinarySource(script[..^1]))
        {
            var result = await decoder.DecodeAsync("broken.bin", broken, OperationContext.Default);
            Assert.False(result.IsSuccess);
        }
    }

    [Fact]
    public async Task NexasDecodesInlineInstructionStream()
    {
        byte[] script = BuildInline(
            Cp932.GetBytes("「……はぁっ」"),
            Cp932.GetBytes("@f1A0301「……情報室に@r仕掛ける@ハックする@のなら…」"));
        var decoder = new NexasTextDecoder();
        using var source = new MemoryBinarySource(script);
        Assert.True(decoder.Probe("ayane01.bin", source, ResourceLimits.Default).IsMatch);

        var decoded = await decoder.DecodeAsync("ayane01.bin", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# NeXAS script — inline layout — 5 instructions, 2 strings, 2 text entries", decoded.Value.Text);
        Assert.Contains("TEXT\t「……はぁっ」", decoded.Value.Text);
        Assert.Contains("TEXT\t@f1A0301「……情報室に@r仕掛ける@ハックする@のなら…」", decoded.Value.Text);
        Assert.Equal("inline", decoded.Value.Metadata!["nexas.layout"]);
        Assert.Equal("5", decoded.Value.Metadata!["nexas.instructions"]);
        Assert.Equal("2", decoded.Value.Metadata!["nexas.strings"]);
        Assert.Equal("2", decoded.Value.Metadata!["nexas.texts"]);

        using (var wrongExtension = new MemoryBinarySource(script))
            Assert.False(decoder.Probe("script.pac", wrongExtension, ResourceLimits.Default).IsMatch);
    }

    [Fact]
    public async Task NexasDecodesLegacyPoolAndWrappedHeader()
    {
        byte[] legacy = BuildLegacy(
            Cp932.GetBytes("タイトル画面"),
            Cp932.GetBytes("@v0001「開始」"));
        var decoder = new NexasTextDecoder();
        using (var source = new MemoryBinarySource(legacy))
        {
            Assert.True(decoder.Probe("EventMode.bin", source, ResourceLimits.Default).IsMatch);
            var decoded = await decoder.DecodeAsync("EventMode.bin", source, OperationContext.Default);
            Assert.True(decoded.IsSuccess, decoded.Error?.Message);
            Assert.Contains("# NeXAS script — pool layout — 2 code words, 2 strings, 2 text entries", decoded.Value.Text);
            Assert.Contains("TEXT\tタイトル画面", decoded.Value.Text);
            Assert.StartsWith("B ", decoded.Value.Metadata!["nexas.family"]);
            Assert.Equal("2", decoded.Value.Metadata!["nexas.strings"]);
        }

        byte[] wrapped = BuildNexas(new byte[][] { [], Cp932.GetBytes("L_Start"), Cp932.GetBytes("@v0002「続き」") }, wrapped: true);
        using (var source = new MemoryBinarySource(wrapped))
        {
            Assert.True(decoder.Probe("title.bin", source, ResourceLimits.Default).IsMatch);
            var decoded = await decoder.DecodeAsync("title.bin", source, OperationContext.Default);
            Assert.True(decoded.IsSuccess, decoded.Error?.Message);
            Assert.Contains("LABEL\tL_Start", decoded.Value.Text);
            Assert.Contains("TEXT\t@v0002「続き」", decoded.Value.Text);
            Assert.StartsWith("A ", decoded.Value.Metadata!["nexas.family"]);
        }
    }

    [Fact]
    public void NexasRejectsUnrelatedBinaryFiles()
    {
        var decoder = new NexasTextDecoder();
        byte[] noise = [0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04];
        using var noisy = new MemoryBinarySource(noise);
        Assert.False(decoder.Probe("data.bin", noisy, ResourceLimits.Default).IsMatch);

        byte[] random = new byte[256];
        for (int i = 0; i < random.Length; i++) random[i] = (byte)(i * 37 + 11);
        using var arbitrary = new MemoryBinarySource(random);
        Assert.False(decoder.Probe("blob.bin", arbitrary, ResourceLimits.Default).IsMatch);
    }

    private static byte[] BuildNexas(params byte[][] strings) => BuildNexas(strings, wrapped: false);

    private static byte[] BuildNexas(byte[][] strings, bool wrapped)
    {
        int codeWords = Math.Max(5, strings.Length);
        int baseOffset = wrapped ? 32 : 0;
        int poolOffset = baseOffset + 12 + codeWords * 8;
        int stringsSize = strings.Sum(value => value.Length + 1);
        byte[] data = new byte[poolOffset + stringsSize];
        if (wrapped)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), 0x0E);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(baseOffset), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(baseOffset + 4), (uint)codeWords);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(baseOffset + 8), 27);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(poolOffset - 8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(poolOffset - 4), (uint)strings.Length);
        int pos = poolOffset;
        foreach (byte[] value in strings)
        {
            value.CopyTo(data, pos);
            pos += value.Length + 1;
        }
        return data;
    }

    private static byte[] BuildLegacy(params byte[][] strings)
    {
        int codeWords = Math.Max(2, strings.Length);
        int poolOffset = codeWords * 8 + 8;
        int stringsSize = strings.Sum(value => value.Length + 1);
        byte[] data = new byte[poolOffset + stringsSize];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)codeWords);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(codeWords * 8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(codeWords * 8 + 4), (uint)strings.Length);
        int pos = poolOffset;
        foreach (byte[] value in strings)
        {
            value.CopyTo(data, pos);
            pos += value.Length + 1;
        }
        return data;
    }

    private static byte[] BuildInline(params byte[][] strings)
    {
        var instructions = new List<byte[]>();
        foreach (byte[] value in strings)
        {
            byte[] text = new byte[value.Length + 1];
            value.CopyTo(text, 0);
            instructions.Add([0x0C, 0x00, 0, 0, 0, 0]);
            byte[] load = new byte[6 + text.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(load, 0x0B);
            BinaryPrimitives.WriteUInt32LittleEndian(load.AsSpan(2), (uint)text.Length);
            text.CopyTo(load, 6);
            instructions.Add(load);
        }
        instructions.Add([0x08, 0x00, 0xFF, 0xFF, 0xFF, 0xFF]);
        int codeSize = instructions.Sum(part => part.Length);
        int tableCount = 2;
        byte[] data = new byte[16 + tableCount * 4 + codeSize];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), (uint)tableCount);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), (uint)codeSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), 0);
        int pos = 16 + tableCount * 4;
        foreach (byte[] part in instructions)
        {
            part.CopyTo(data, pos);
            pos += part.Length;
        }
        return data;
    }
}
