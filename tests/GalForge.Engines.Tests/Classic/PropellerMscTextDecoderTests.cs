using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class PropellerMscTextDecoderTests
{
    private static readonly Encoding Cp932 = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;

    [Fact]
    public async Task PropellerDecodesDialogueRecordsAndXorVariant()
    {
        byte[] script = BuildMsc(
            Gbk.GetBytes("　山间染上了鲜艳的色彩。"),
            Cp932.GetBytes("「次の朝が始まる」"));
        var decoder = new PropellerMscTextDecoder();
        using var source = new MemoryBinarySource(script);
        Assert.True(decoder.Probe("asairo0101.msc", source, ResourceLimits.Default).IsMatch);

        var decoded = await decoder.DecodeAsync("asairo0101.msc", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# Propeller MSC script — code at 0x17, 1 table entries, 2 text entries", decoded.Value.Text);
        Assert.Contains("TEXT\t　山间染上了鲜艳的色彩。", decoded.Value.Text);
        Assert.Contains("TEXT\t「次の朝が始まる」", decoded.Value.Text);
        Assert.Equal("2", decoded.Value.Metadata!["propeller.msc.texts"]);
        Assert.Equal(".txt", decoded.Value.SuggestedExtension);

        byte[] xored = (byte[])script.Clone();
        for (int i = 0; i < xored.Length; i++) xored[i] ^= 0x88;
        using var obfuscated = new MemoryBinarySource(xored);
        Assert.True(decoder.Probe("encoded.msc", obfuscated, ResourceLimits.Default).IsMatch);
        var xoredResult = await decoder.DecodeAsync("encoded.msc", obfuscated, OperationContext.Default);
        Assert.True(xoredResult.IsSuccess, xoredResult.Error?.Message);
        Assert.Contains("TEXT\t　山间染上了鲜艳的色彩。", xoredResult.Value.Text);

        using var wrongExtension = new MemoryBinarySource(script);
        Assert.False(decoder.Probe("script.bin", wrongExtension, ResourceLimits.Default).IsMatch);
    }

    [Fact]
    public async Task PropellerAcceptsEmptyScripts()
    {
        byte[] empty = BuildMsc();
        var decoder = new PropellerMscTextDecoder();
        using var source = new MemoryBinarySource(empty);
        Assert.True(decoder.Probe("00dialog.msc", source, ResourceLimits.Default).IsMatch);
        var decoded = await decoder.DecodeAsync("00dialog.msc", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# Propeller MSC script — code at 0x17, 1 table entries, 0 text entries", decoded.Value.Text);
        Assert.Equal("0", decoded.Value.Metadata!["propeller.msc.texts"]);
    }

    [Fact]
    public void PropellerRejectsInvalidHeaders()
    {
        var decoder = new PropellerMscTextDecoder();
        byte[] body = BuildMsc(Cp932.GetBytes("テスト"));
        byte[] bad = (byte[])body.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(2), 0x100); // codeStart violates table layout
        using var badSource = new MemoryBinarySource(bad);
        Assert.False(decoder.Probe("broken.msc", badSource, ResourceLimits.Default).IsMatch);
        using var noise = new MemoryBinarySource(new byte[128]);
        Assert.False(decoder.Probe("noise.msc", noise, ResourceLimits.Default).IsMatch);
    }

    private static byte[] BuildMsc(params byte[][] lines)
    {
        const int codeOffset = 23;
        var code = new List<byte> { 0x01, 0x00, 0x00, 0x02, 0x05, 0x00, 0x00, 0x7F, 0x00 };
        for (int i = 0; i < lines.Length; i++)
        {
            code.Add(0x05);
            code.Add(0x00);
            code.Add(0x00);
            code.AddRange(BitConverter.GetBytes((uint)i));
            code.AddRange(BitConverter.GetBytes((uint)lines[i].Length));
            code.AddRange(lines[i]);
        }
        byte[] data = new byte[codeOffset + code.Count];
        BinaryPrimitives.WriteUInt16LittleEndian(data, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(2), codeOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(6), 9);
        // Table 1 entry: flags 0, id 1, offset 0.
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(11), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(15), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(19), 0); // table 2 byte count
        code.CopyTo(data, codeOffset);
        return data;
    }
}
