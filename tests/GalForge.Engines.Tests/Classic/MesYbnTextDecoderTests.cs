using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class MesYbnTextDecoderTests
{
    private static readonly Encoding Cp932 = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;

    [Fact]
    public async Task MesDecodesOffset1AndOffset2Scripts()
    {
        var decoder = new MesTextDecoder();

        byte[] offset1 = BuildMesOffset1();
        using (var source = new MemoryBinarySource(offset1))
        {
            Assert.True(decoder.Probe("script.mes", source, ResourceLimits.Default).IsMatch);
            var decoded = await decoder.DecodeAsync("script.mes", source, OperationContext.Default);
            Assert.True(decoded.IsSuccess, decoded.Error?.Message);
            Assert.Contains("# Circus MES script — version 0x7B6B (offset1)", decoded.Value.Text);
            Assert.Contains("STR\tSCEAN_START", decoded.Value.Text);
            Assert.Contains("ENC\tテスト", decoded.Value.Text);
            Assert.Contains("ENC\t中文", decoded.Value.Text);
            Assert.DoesNotContain("ignored", decoded.Value.Text);
            Assert.Equal("7", decoded.Value.Metadata!["circus.mes.tokens"]);
            Assert.Equal("3", decoded.Value.Metadata!["circus.mes.texts"]);
            Assert.Equal(".txt", decoded.Value.SuggestedExtension);
        }

        byte[] offset2 = BuildMesOffset2();
        using (var source = new MemoryBinarySource(offset2))
        {
            Assert.True(decoder.Probe("script.mes", source, ResourceLimits.Default).IsMatch);
            var decoded = await decoder.DecodeAsync("script.mes", source, OperationContext.Default);
            Assert.True(decoded.IsSuccess, decoded.Error?.Message);
            Assert.Contains("# Circus MES script — version 0x9F9A (offset2)", decoded.Value.Text);
            Assert.Contains("STR\tMENU", decoded.Value.Text);
            Assert.Contains("ENC\tテスト", decoded.Value.Text);
            Assert.Equal("3", decoded.Value.Metadata!["circus.mes.tokens"]);
        }

        using var wrongExtension = new MemoryBinarySource(offset1);
        Assert.False(decoder.Probe("script.bin", wrongExtension, ResourceLimits.Default).IsMatch);

        using var truncated = new MemoryBinarySource(offset1[..^3]);
        var broken = await decoder.DecodeAsync("broken.mes", truncated, OperationContext.Default);
        Assert.False(broken.IsSuccess);
    }

    [Fact]
    public async Task YurisDecodesV2VersionsAndDerivesKey()
    {
        var decoder = new YurisYstbTextDecoder();
        byte[] key263 = [0x11, 0x22, 0x33, 0x44];
        byte[] key290 = [0x55, 0x66, 0x77, 0x88];

        byte[] v263 = BuildYbnV2(0x107, key263, msgOp: 0x54, callOp: 0x19);
        using (var source = new MemoryBinarySource(v263))
        {
            Assert.True(decoder.Probe("script.ybn", source, ResourceLimits.Default).IsMatch);
            var decoded = await decoder.DecodeAsync("script.ybn", source, OperationContext.Default);
            Assert.True(decoded.IsSuccess, decoded.Error?.Message);
            Assert.Contains("# YU-RIS YSTB script — version 0x0107 (V2)", decoded.Value.Text);
            Assert.Contains("# key 0x44332211", decoded.Value.Text);
            Assert.Contains("NAME\tテスト", decoded.Value.Text);
            Assert.Contains("NAME\t小雪", decoded.Value.Text);
            Assert.Contains("TEXT\t中文对话", decoded.Value.Text);
            Assert.Contains("TEXT\tさようなら", decoded.Value.Text);
            Assert.Equal("0x44332211", decoded.Value.Metadata!["yuris.key"]);
        }

        byte[] v290 = BuildYbnV2(0x122, key290, msgOp: 0x57, callOp: 0x1A);
        using (var source = new MemoryBinarySource(v290))
        {
            Assert.True(decoder.Probe("script.ybn", source, ResourceLimits.Default).IsMatch);
            var decoded = await decoder.DecodeAsync("script.ybn", source, OperationContext.Default);
            Assert.True(decoded.IsSuccess, decoded.Error?.Message);
            Assert.Contains("# YU-RIS YSTB script — version 0x0122 (V2)", decoded.Value.Text);
            Assert.Contains("# key 0x88776655", decoded.Value.Text);
            Assert.Contains("NAME\tテスト", decoded.Value.Text);
            Assert.Contains("TEXT\t中文对话", decoded.Value.Text);
        }

        using var wrongExtension = new MemoryBinarySource(v263);
        Assert.False(decoder.Probe("script.dat", wrongExtension, ResourceLimits.Default).IsMatch);

        using var truncated = new MemoryBinarySource(v263[..^10]);
        Assert.False(decoder.Probe("broken.ybn", truncated, ResourceLimits.Default).IsMatch);
        Assert.False((await decoder.DecodeAsync("broken.ybn", truncated, OperationContext.Default)).IsSuccess);
    }

    [Fact]
    public async Task YurisDecodesV5Scripts()
    {
        var decoder = new YurisYstbTextDecoder();
        byte[] script = BuildYbnV5(0xA1B2C3D4);
        using var source = new MemoryBinarySource(script);
        Assert.True(decoder.Probe("script.ybn", source, ResourceLimits.Default).IsMatch);
        var decoded = await decoder.DecodeAsync("script.ybn", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# YU-RIS YSTB script — version 0x022B (V5)", decoded.Value.Text);
        Assert.Contains("# key 0xA1B2C3D4", decoded.Value.Text);
        Assert.Contains("NAME\tテスト", decoded.Value.Text);
        Assert.Contains("CHOICE\tはい", decoded.Value.Text);
        Assert.Contains("CHOICE\tいいえ", decoded.Value.Text);
        Assert.Contains("TEXT\t如果", decoded.Value.Text);
        Assert.Equal("V5", decoded.Value.Metadata!["yuris.layout"]);

        byte[] invalidKey = (byte[])script.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(invalidKey.AsSpan(12), 0); // instIndexSize mismatch
        using var invalidSource = new MemoryBinarySource(invalidKey);
        Assert.False(decoder.Probe("broken.ybn", invalidSource, ResourceLimits.Default).IsMatch);
        Assert.False((await decoder.DecodeAsync("broken.ybn", invalidSource, OperationContext.Default)).IsSuccess);
    }

    private static byte[] BuildMesOffset1()
    {
        byte[] encJapanese = EncStr("テスト\0");
        byte[] encChinese = EncStr("中文\0", Gbk);

        var tokens = new List<byte>();
        tokens.AddRange([0x16, 0x01, 0x02]);                 // uint8x2
        tokens.AddRange([0x2A, 0x05, .. "AB\0"u8]);           // uint8str (not extracted)
        tokens.AddRange([0x35, .. "SCEAN_START\0"u8]);       // opstr string
        tokens.AddRange([0x40, .. "ignored\0"u8]);           // string, not in opstr table
        tokens.AddRange([0x4C, .. encJapanese]);             // encstr
        tokens.AddRange([0x4D, .. encChinese]);              // encstr
        tokens.AddRange([0x50, 1, 0, 2, 0, 3, 0, 4, 0]);     // uint16x4

        const int count = 2;
        var file = new List<byte>();
        file.AddRange(B(count));
        file.AddRange(B(0));                                 // head1 != 3
        file.AddRange(B(0));                                 // single label slot
        file.AddRange(U(0x7B6B));
        file.AddRange(tokens);
        return [.. file];
    }

    private static byte[] BuildMesOffset2()
    {
        byte[] enc = EncStr("テスト\0");
        var tokens = new List<byte>();
        tokens.AddRange([0x00, 0x01, 0x02]);
        tokens.AddRange([0x54, .. "MENU\0"u8]);
        tokens.AddRange([0x5F, .. enc]);

        var file = new List<byte>();
        file.AddRange(B(1));
        file.AddRange(B(3));
        file.AddRange(U(0)); // placeholder / label byte
        file.AddRange(U(0x9F9A));
        file.Add((byte)0); // layout flag byte before token stream
        file.AddRange(tokens);
        return [.. file];
    }

    private static byte[] EncStr(string plaintext, Encoding? encoding = null)
    {
        byte[] plain = (encoding ?? Cp932).GetBytes(plaintext);
        byte[] encoded = new byte[plain.Length];
        for (int i = 0; i < plain.Length; i++)
            encoded[i] = plain[i] == 0 ? (byte)0 : unchecked((byte)(plain[i] - 0x20));
        return encoded;
    }

    private static byte[] BuildYbnV2(uint version, byte[] key, byte msgOp, byte callOp)
    {
        var args = new List<byte>();
        var code = new List<byte>();
        byte[] Res(string text, Encoding encoding)
        {
            byte[] payload = encoding.GetBytes($"\"{text}\"");
            return [0x4D, .. U(payload.Length), .. payload];
        }
        int AddArg(int type, byte[] data)
        {
            int offset = args.Count;
            args.AddRange(data);
            return offset;
        }
        void AddCall(byte op, uint line, params (string Text, Encoding Encoding)[] texts)
        {
            var entries = new List<byte>();
            entries.AddRange([op, (byte)texts.Length]);
            entries.AddRange(I((int)line));
            foreach ((string text, Encoding encoding) in texts)
            {
                byte[] res = Res(text, encoding);
                int offset = AddArg(3, res);
                entries.AddRange(U(0));
                entries.AddRange(U(3));
                entries.AddRange(I(res.Length));
                entries.AddRange(I(offset));
            }
            code.AddRange(entries);
        }
        void AddMessage(byte op, uint line, byte[] raw)
        {
            int offset = AddArg(0, raw);
            code.AddRange([op, 1]);
            code.AddRange(I((int)line));
            code.AddRange(U(0));
            code.AddRange(U(0));
            code.AddRange(I(raw.Length));
            code.AddRange(I(offset));
        }

        AddCall(callOp, 1, ("es.char.name", Cp932), ("テスト", Cp932), ("小雪", Gbk));
        AddMessage(msgOp, 2, Gbk.GetBytes("中文对话"));
        code.AddRange([0x38, 0, 0, 0, 0, 0, 0, 0, 0, 0]); // special fixed 0xA instruction
        AddMessage(msgOp, 4, Cp932.GetBytes("さようなら"));

        byte[] keyBytes = key;
        byte[] plainCode = [.. code];
        byte[] plainArgs = [.. args];
        byte[] encryptedCode = Xor(plainCode, keyBytes);
        byte[] encryptedArgs = Xor(plainArgs, keyBytes);
        var file = new List<byte>();
        file.AddRange("YSTB"u8);
        file.AddRange(B((int)version));
        file.AddRange(B(plainCode.Length));
        file.AddRange(B(plainArgs.Length));
        file.AddRange(B(32 + plainCode.Length));
        file.AddRange(B(0));
        file.AddRange(B(0));
        file.AddRange(B(0));
        file.AddRange(encryptedCode);
        file.AddRange(encryptedArgs);
        return [.. file];
    }

    private static byte[] BuildYbnV5(uint keyValue)
    {
        var data = new List<byte>();
        var argIndex = new List<byte>();
        var instructions = new List<byte>();

        void AddResource(string text, Encoding encoding)
        {
            byte[] payload = encoding.GetBytes($"\"{text}\"");
            byte[] resource = [0x4D, .. U(payload.Length), .. payload];
            int offset = data.Count;
            data.AddRange(resource);
            argIndex.AddRange(U(0));
            argIndex.AddRange(U(3));
            argIndex.AddRange(I(resource.Length));
            argIndex.AddRange(I(offset));
        }
        void AddRaw(byte[] raw)
        {
            int offset = data.Count;
            data.AddRange(raw);
            argIndex.AddRange(U(0));
            argIndex.AddRange(U(0));
            argIndex.AddRange(I(raw.Length));
            argIndex.AddRange(I(offset));
        }
        void AddImmediate()
        {
            argIndex.AddRange(U(0));
            argIndex.AddRange(U(1));
            argIndex.AddRange(I(7));
            argIndex.AddRange(I(0));
        }

        AddResource("es.char.name", Cp932);
        AddResource("テスト", Cp932);
        AddImmediate();
        instructions.AddRange([0x2B, 3, 0, 0]);

        AddResource("es.sel.set", Cp932);
        AddResource("はい", Cp932);
        AddResource("いいえ", Cp932);
        instructions.AddRange([0x2B, 3, 0, 0]);

        AddRaw(Cp932.GetBytes("如果"));
        instructions.AddRange([0x6C, 1, 0, 0]);

        int instCount = 3;
        int instIndexSize = instCount * 4;
        int argsIndexSize = argIndex.Count;
        int argsDataSize = data.Count;
        int lineNumbersSize = instCount * 4;
        byte[] plainInst = [.. instructions];
        byte[] plainArgsIndex = [.. argIndex];
        byte[] plainArgsData = [.. data];
        byte[] plainLines = new byte[lineNumbersSize];
        byte[] keyBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, keyValue);
        byte[] encryptedInst = Xor(plainInst, keyBytes);
        byte[] encryptedArgsIndex = Xor(plainArgsIndex, keyBytes);
        byte[] encryptedArgsData = Xor(plainArgsData, keyBytes);
        byte[] encryptedLines = Xor(plainLines, keyBytes);

        var file = new List<byte>();
        file.AddRange("YSTB"u8);
        file.AddRange(B(555));
        file.AddRange(B(instCount));
        file.AddRange(B(instIndexSize));
        file.AddRange(B(argsIndexSize));
        file.AddRange(B(argsDataSize));
        file.AddRange(B(lineNumbersSize));
        file.AddRange(B(0));
        file.AddRange(encryptedInst);
        file.AddRange(encryptedArgsIndex);
        file.AddRange(encryptedArgsData);
        file.AddRange(encryptedLines);
        return [.. file];
    }

    private static byte[] Xor(byte[] data, byte[] key)
    {
        byte[] result = new byte[data.Length];
        for (int i = 0; i < data.Length; i++) result[i] = (byte)(data[i] ^ key[i & 3]);
        return result;
    }

    private static byte[] U(int value)
    {
        byte[] bytes = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value);
        return bytes;
    }

    private static byte[] I(int value) => B(value);

    private static byte[] B(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }
}
