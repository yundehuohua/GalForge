using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class BgiBpDisassemblerTests
{
    [Fact]
    public void DisassemblesFixedVariableAndStringInstructions()
    {
        byte[] bp = BuildBp(out int stringOffset);
        Assert.True(BgiBpDisassembler.LooksLikeBp(bp));

        string text = BgiBpDisassembler.Disassemble(bp, out int codeSize);

        Assert.Equal(16, codeSize);
        Assert.Contains("load_base();", text);
        Assert.Contains("push_word(0x1234);", text);
        Assert.Contains("add();", text);
        Assert.Contains("store_base();", text);
        Assert.Contains("push_string(\"こんにちは\");", text);
        Assert.Contains("push_offset(L0000F);", text);
        Assert.Contains("pushx(0x80, 5);", text);
        Assert.Contains("L0000F:", text);
        Assert.Contains("ret();", text);
        _ = stringOffset;
    }

    [Fact]
    public void ToleratesCodeSizeFieldLargerThanPayload()
    {
        byte[] bp = BuildBp(out _, declaredCodeSizeDelta: 92);
        Assert.True(BgiBpDisassembler.LooksLikeBp(bp));

        string text = BgiBpDisassembler.Disassemble(bp, out int codeSize);

        Assert.Equal(16, codeSize);
        Assert.Contains("push_string(\"こんにちは\");", text);
    }

    [Fact]
    public async Task TextDecoderUsesBpDisassemblyInsteadOfStringFallback()
    {
        byte[] bp = BuildBp(out _);
        using var source = new MemoryBinarySource(bp);
        var decoder = new BgiTextDecoder();
        Assert.True(decoder.Probe("title._bp", source, ResourceLimits.Default).IsMatch);

        var result = await decoder.DecodeAsync("title._bp", source, OperationContext.Default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Contains("BGI/Ethornell BP script disassembly", result.Value.Text);
        Assert.DoesNotContain("No recognized BGI structure", result.Value.Text);
        Assert.Contains("BP 系统脚本", result.Value.Metadata!["bgi.detail"]);
    }

    private static byte[] BuildBp(out int stringOffset, uint declaredCodeSizeDelta = 0)
    {
        var code = new List<byte>();
        code.Add(0x10);                       // load_base
        code.Add(0x01);                       // push_word(0x1234)
        code.Add(0x34);
        code.Add(0x12);
        code.Add(0x20);                       // add
        code.Add(0x11);                       // store_base
        int stringRefAddr = code.Count;
        code.Add(0x05);                       // push_string, patched later
        code.Add(0);
        code.Add(0);
        int offsetRefAddr = code.Count;
        code.Add(0x06);                       // push_offset, patched later
        code.Add(0);
        code.Add(0);
        code.Add(0x03);                       // pushx(0x80, 5)
        code.Add(0x80);
        code.Add(0x05);
        int retAddr = code.Count;
        code.Add(0x17);                       // ret
        while (code.Count < 32) code.Add(0);

        stringOffset = code.Count;
        byte[] text = CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetBytes("こんにちは");
        code.AddRange(text);
        code.Add(0);
        code.AddRange("ABC\0"u8.ToArray());

        byte[] codeArray = code.ToArray();
        short stringRel = (short)(stringOffset - stringRefAddr);
        BinaryPrimitives.WriteInt16LittleEndian(codeArray.AsSpan(stringRefAddr + 1), stringRel);
        short offsetRel = (short)(retAddr - offsetRefAddr);
        BinaryPrimitives.WriteInt16LittleEndian(codeArray.AsSpan(offsetRefAddr + 1), offsetRel);

        uint codeLength = (uint)codeArray.Length;
        byte[] result = new byte[16 + codeArray.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), codeLength + declaredCodeSizeDelta);
        codeArray.CopyTo(result, 16);
        return result;
    }
}
