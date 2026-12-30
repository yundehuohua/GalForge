using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class YukaYksTextDecoderTests
{
    private static readonly Encoding Cp932 = CodePagesEncodingProvider.Instance.GetEncoding(932)!;

    [Fact]
    public async Task YukaDecodesDialogueAndXorVariant()
    {
        byte[] script = BuildYks(encrypted: false);
        var decoder = new YukaYksTextDecoder();
        using var source = new MemoryBinarySource(script);
        Assert.True(decoder.Probe("trial_01.yks", source, ResourceLimits.Default).IsMatch);

        var decoded = await decoder.DecodeAsync("trial_01.yks", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# Yuka YKS script — v0, 6 tokens, 6 records, 2 text entries", decoded.Value.Text);
        Assert.Contains("NAME\t千夏", decoded.Value.Text);
        Assert.Contains("TEXT\t「テスト」", decoded.Value.Text);
        Assert.Equal("0", decoded.Value.Metadata!["yuka.yks.version"]);
        Assert.Equal("false", decoded.Value.Metadata!["yuka.yks.encrypted"]);
        Assert.Equal("2", decoded.Value.Metadata!["yuka.yks.texts"]);
        Assert.Equal(".txt", decoded.Value.SuggestedExtension);

        byte[] encrypted = BuildYks(encrypted: true);
        using var obfuscated = new MemoryBinarySource(encrypted);
        Assert.True(decoder.Probe("encoded.YKS", obfuscated, ResourceLimits.Default).IsMatch);
        var encryptedResult = await decoder.DecodeAsync("encoded.YKS", obfuscated, OperationContext.Default);
        Assert.True(encryptedResult.IsSuccess, encryptedResult.Error?.Message);
        Assert.Contains("v1, XOR 0xAA", encryptedResult.Value.Text);
        Assert.Contains("TEXT\t「テスト」", encryptedResult.Value.Text);
        Assert.Equal("true", encryptedResult.Value.Metadata!["yuka.yks.encrypted"]);

        using var wrongExtension = new MemoryBinarySource(script);
        Assert.False(decoder.Probe("script.bin", wrongExtension, ResourceLimits.Default).IsMatch);
    }

    [Fact]
    public async Task YukaAcceptsEmptyScript()
    {
        byte[] empty = BuildEmptyYks();
        var decoder = new YukaYksTextDecoder();
        using var source = new MemoryBinarySource(empty);
        Assert.True(decoder.Probe("roll_e.YKS", source, ResourceLimits.Default).IsMatch);
        var decoded = await decoder.DecodeAsync("roll_e.YKS", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("0 tokens, 0 records, 0 text entries", decoded.Value.Text);
    }

    [Fact]
    public void YukaRejectsMalformedHeaders()
    {
        var decoder = new YukaYksTextDecoder();
        using var noise = new MemoryBinarySource(new byte[64]);
        Assert.False(decoder.Probe("noise.yks", noise, ResourceLimits.Default).IsMatch);

        byte[] bad = BuildYks(encrypted: false);
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(0x18), 0x100); // wrong record table offset
        using var badSource = new MemoryBinarySource(bad);
        Assert.False(decoder.Probe("broken.yks", badSource, ResourceLimits.Default).IsMatch);
    }

    private static byte[] BuildEmptyYks()
    {
        byte[] data = new byte[48];
        "YKS001"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 48);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 48);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), 48);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32), 48);
        return data;
    }

    private static byte[] BuildYks(bool encrypted)
    {
        byte[] callNwc = Cp932.GetBytes("StrOutNWC\0");
        byte[] callOut = Cp932.GetBytes("StrOut\0");
        byte[] speaker = Cp932.GetBytes("千夏\0");
        byte[] text = Cp932.GetBytes("「テスト」\0");
        int callNwcOff = 0;
        int callOutOff = callNwc.Length;
        int speakerOff = callOutOff + callOut.Length;
        int textOff = speakerOff + speaker.Length;
        int poolSize = textOff + text.Length;
        int recordCount = 6;
        int tokenCount = 6;
        int recordOffset = 48 + tokenCount * 4;
        int poolOffset = recordOffset + recordCount * 16;
        byte[] data = new byte[poolOffset + poolSize];
        "YKS001"u8.CopyTo(data);
        data[6] = encrypted ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 48);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 48);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), (uint)tokenCount);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), (uint)recordOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28), (uint)recordCount);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32), (uint)poolOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(36), (uint)poolSize);
        for (int i = 0; i < tokenCount; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(48 + i * 4), (uint)i);
        WriteRecord(data, recordOffset, 0, callNwcOff, 0, 0);
        WriteRecord(data, recordOffset + 16, 0, 4, 0, 0);
        WriteRecord(data, recordOffset + 32, 5, 0, speakerOff, 0);
        WriteRecord(data, recordOffset + 48, 0, callOutOff, 0, 0);
        WriteRecord(data, recordOffset + 64, 4, 0, 0, 0);
        WriteRecord(data, recordOffset + 80, 5, 0, textOff, 0);
        callNwc.CopyTo(data, poolOffset);
        callOut.CopyTo(data, poolOffset + callOutOff);
        speaker.CopyTo(data, poolOffset + speakerOff);
        text.CopyTo(data, poolOffset + textOff);
        if (encrypted)
        {
            for (int i = poolOffset; i < data.Length; i++) data[i] ^= 0xAA;
        }
        return data;
    }

    private static void WriteRecord(byte[] data, int offset, int op, int a, int b, int c)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), (uint)op);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 4), (uint)a);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 8), (uint)b);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 12), (uint)c);
    }
}
