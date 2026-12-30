using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class FavoriteHcbTextDecoderTests
{
    private static readonly Encoding Cp932 = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;

    [Fact]
    public async Task FavoriteDecodesCp932ScriptAndAppendedStubs()
    {
        byte[] script = BuildHcb(Cp932, "テスト", ["こんにちは", "世界"], ["追加テキスト"]);
        var decoder = new FavoriteHcbTextDecoder();
        using var source = new MemoryBinarySource(script);
        Assert.True(decoder.Probe("akaseka.hcb", source, ResourceLimits.Default).IsMatch);

        var decoded = await decoder.DecodeAsync("akaseka.hcb", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# Favorite HCB script — shift_jis, 1 builtins, 3 text entries, title: テスト",
            decoded.Value.Text);
        Assert.Contains("TEXT\tこんにちは", decoded.Value.Text);
        Assert.Contains("TEXT\t世界", decoded.Value.Text);
        Assert.Contains("TEXT\t追加テキスト", decoded.Value.Text);
        Assert.Equal("shift_jis", decoded.Value.Metadata!["favorite.hcb.encoding"]);
        Assert.Equal("テスト", decoded.Value.Metadata!["favorite.hcb.title"]);
        Assert.Equal("3", decoded.Value.Metadata!["favorite.hcb.texts"]);
        Assert.Equal(".txt", decoded.Value.SuggestedExtension);

        byte[] bch = BuildHcb(Gbk, "中文标题", ["你好世界", "测试文本"], ["追加文本"]);
        using var bchSource = new MemoryBinarySource(bch);
        Assert.True(decoder.Probe("akaseka.bch", bchSource, ResourceLimits.Default).IsMatch);
        var gbkResult = await decoder.DecodeAsync("akaseka.bch", bchSource, OperationContext.Default);
        Assert.True(gbkResult.IsSuccess, gbkResult.Error?.Message);
        Assert.Contains("gb2312, 1 builtins, 3 text entries, title: 中文标题", gbkResult.Value.Text);
        Assert.Contains("TEXT\t你好世界", gbkResult.Value.Text);
        Assert.Contains("TEXT\t追加文本", gbkResult.Value.Text);
        Assert.Equal("gb2312", gbkResult.Value.Metadata!["favorite.hcb.encoding"]);

        using var wrongExtension = new MemoryBinarySource(script);
        Assert.False(decoder.Probe("script.bin", wrongExtension, ResourceLimits.Default).IsMatch);
    }

    [Fact]
    public void FavoriteRejectsInvalidHeaders()
    {
        var decoder = new FavoriteHcbTextDecoder();
        using var noise = new MemoryBinarySource(new byte[256]);
        Assert.False(decoder.Probe("noise.hcb", noise, ResourceLimits.Default).IsMatch);

        byte[] broken = BuildHcb(Cp932, "テスト", ["こんにちは"], []);
        broken[4] = 0; // instruction signature mismatch
        using var brokenSource = new MemoryBinarySource(broken);
        Assert.False(decoder.Probe("broken.hcb", brokenSource, ResourceLimits.Default).IsMatch);

        byte[] badMeta = BuildHcb(Cp932, "テスト", ["こんにちは"], []);
        BinaryPrimitives.WriteUInt32LittleEndian(badMeta, (uint)badMeta.Length + 10);
        using var badMetaSource = new MemoryBinarySource(badMeta);
        Assert.False(decoder.Probe("badmeta.bch", badMetaSource, ResourceLimits.Default).IsMatch);
    }

    private static byte[] BuildHcb(
        Encoding encoding,
        string title,
        string[] strings,
        string[] appendedStrings)
    {
        var body = new List<byte>();
        foreach (string value in strings)
        {
            byte[] text = encoding.GetBytes(value);
            body.Add(0x0E);
            body.Add((byte)(text.Length + 1));
            body.AddRange(text);
            body.Add(0x00);
            body.Add(0x02);
            body.Add(0x01);
        }
        int metadataOffset = 24 + body.Count;
        var all = new List<byte>();
        all.AddRange(new byte[24]);
        all.AddRange(body);
        // Metadata prefix: u32 + three u16 values (unused by the decoder).
        all.AddRange(new byte[] { 0, 0, 0, 0, 1, 0, 2, 0, 3, 0 });
        byte[] titleBytes = encoding.GetBytes(title);
        all.Add((byte)(titleBytes.Length + 1));
        all.AddRange(titleBytes);
        all.Add(0x00);
        all.AddRange(BitConverter.GetBytes((ushort)1));
        all.Add(0x00);
        all.Add(0x02);
        all.Add((byte)'X');
        all.Add(0x00);
        foreach (string value in appendedStrings)
        {
            byte[] text = encoding.GetBytes(value);
            all.Add(0x0E);
            all.Add((byte)(text.Length + 1));
            all.AddRange(text);
            all.Add(0x00);
        }
        byte[] data = all.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)metadataOffset);
        data[4] = 0x01;
        data[5] = 0x03;
        data[6] = 0x00;
        data[7] = 0x0C;
        data[8] = 0x01;
        data[9] = 0x15;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), 0x1234);
        data[12] = 0x0F;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(13), 0x1234);
        data[15] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 0x1F34);
        data[20] = 0x0F;
        data[21] = 0x34;
        data[22] = 0x12;
        data[23] = 0x0C;
        return data;
    }
}
