using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class SiglusSceneTextDecoderTests
{
    [Fact]
    public async Task SiglusSceneDecodesXorStringsAndNames()
    {
        byte[] script = BuildScene(
            ["_save", "初雪", "「こんにちは」", "テスト"],
            nameIndices: [1],
            useXor: true);
        var decoder = new SiglusSceneTextDecoder();
        using var source = new MemoryBinarySource(script);
        Assert.True(decoder.Probe("1話1205.ss", source, ResourceLimits.Default).IsMatch);

        var decoded = await decoder.DecodeAsync("1話1205.ss", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# Siglus Scene script — 4 strings, 1 names, scn 4 bytes", decoded.Value.Text);
        Assert.Contains("NAME\t初雪", decoded.Value.Text);
        Assert.Contains("TEXT\t「こんにちは」", decoded.Value.Text);
        Assert.Contains("TEXT\tテスト", decoded.Value.Text);
        Assert.Equal("4", decoded.Value.Metadata!["siglus.ss.strings"]);
        Assert.Equal("1", decoded.Value.Metadata!["siglus.ss.names"]);
        Assert.Equal("0x7087", decoded.Value.Metadata!["siglus.ss.stringXor"]);
        Assert.Equal(".txt", decoded.Value.SuggestedExtension);
    }

    [Fact]
    public async Task SiglusSceneSupportsUnencodedStringTables()
    {
        byte[] script = BuildScene(["名前", "本文"], nameIndices: [0], useXor: false);
        var decoder = new SiglusSceneTextDecoder();
        using var source = new MemoryBinarySource(script);
        Assert.True(decoder.Probe("scene.ss", source, ResourceLimits.Default).IsMatch);

        var decoded = await decoder.DecodeAsync("scene.ss", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("NAME\t名前", decoded.Value.Text);
        Assert.Contains("TEXT\t本文", decoded.Value.Text);
        Assert.Equal("none", decoded.Value.Metadata!["siglus.ss.stringXor"]);
    }

    [Fact]
    public void SiglusSceneRejectsMalformedHeadersAndOtherExtensions()
    {
        var decoder = new SiglusSceneTextDecoder();
        byte[] script = BuildScene(["テスト"], [], useXor: true);
        using var wrongExtension = new MemoryBinarySource(script);
        Assert.False(decoder.Probe("scene.bin", wrongExtension, ResourceLimits.Default).IsMatch);

        byte[] wrongHeader = (byte[])script.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(wrongHeader, 128);
        using var wrongHeaderSource = new MemoryBinarySource(wrongHeader);
        Assert.False(decoder.Probe("bad.ss", wrongHeaderSource, ResourceLimits.Default).IsMatch);

        byte[] wrongCount = (byte[])script.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(wrongCount.AsSpan(6 * 4), 9);
        using var wrongCountSource = new MemoryBinarySource(wrongCount);
        Assert.False(decoder.Probe("badcount.ss", wrongCountSource, ResourceLimits.Default).IsMatch);

        using var noise = new MemoryBinarySource(new byte[256]);
        Assert.False(decoder.Probe("noise.ss", noise, ResourceLimits.Default).IsMatch);
    }

    private static byte[] BuildScene(string[] strings, int[] nameIndices, bool useXor)
    {
        int count = strings.Length;
        int listOffset = 132 + count * 8;
        var blob = new List<byte>();
        var pairs = new List<(uint Offset, uint Length)>();
        for (int i = 0; i < count; i++)
        {
            byte[] text = Encoding.Unicode.GetBytes(strings[i]);
            int key = useXor ? 0x7087 * i & 0xFFFF : 0;
            if (key != 0)
            {
                for (int b = 0; b < text.Length; b += 2)
                {
                    text[b] ^= (byte)key;
                    text[b + 1] ^= (byte)(key >> 8);
                }
            }
            pairs.Add(((uint)(blob.Count / 2), (uint)strings[i].Length));
            blob.AddRange(text);
        }
        int scnOffset = listOffset + blob.Count;
        const int scnSize = 4;
        int nameOffset = scnOffset + scnSize;
        int total = nameOffset + nameIndices.Length * 4;
        byte[] data = new byte[total];
        void Put(int index, int value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(index * 4), (uint)value);
        Put(0, 132);
        Put(1, scnOffset);
        Put(2, scnSize);
        Put(3, 132);
        Put(4, count);
        Put(5, listOffset);
        Put(6, count);
        Put(29, nameOffset);
        Put(30, nameIndices.Length);
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(132 + i * 8), pairs[i].Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(132 + i * 8 + 4), pairs[i].Length);
        }
        blob.CopyTo(data, listOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(scnOffset), 0xDEADBEEF);
        for (int i = 0; i < nameIndices.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(nameOffset + i * 4), (uint)nameIndices[i]);
        return data;
    }
}
