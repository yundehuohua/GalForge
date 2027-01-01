using System.Buffers.Binary;
using System.IO.Compression;

namespace GalForge.Engines.Tests.Classic;

public sealed class ScriptTextDecoderTests
{
    private static readonly Encoding Cp932 = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;

    [Fact]
    public async Task CatSceneDecodesCommandsTextAndNames()
    {
        byte[] script = BuildCatScene(
            (0x3001, Cp932.GetBytes("initialize_header")),
            (0x2001, Cp932.GetBytes("こんにちは")),
            (0x2101, Cp932.GetBytes("名前")),
            (0x2001, Gbk.GetBytes("中文对话")),
            (0x0201, []));
        using var source = new MemoryBinarySource(script);
        var decoder = new CatSceneTextDecoder();
        Assert.True(decoder.Probe("aft_001.cst", source, ResourceLimits.Default).IsMatch);

        var decoded = await decoder.DecodeAsync("aft_001.cst", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# CatSystem2 CatScene script", decoded.Value.Text);
        Assert.Contains("CMD\tinitialize_header", decoded.Value.Text);
        Assert.Contains("TEXT\tこんにちは", decoded.Value.Text);
        Assert.Contains("NAME\t名前", decoded.Value.Text);
        Assert.Contains("TEXT\t中文对话", decoded.Value.Text);
        Assert.Contains("0x0201", decoded.Value.Text);
        Assert.Equal("5", decoded.Value.Metadata!["catsystem.entries"]);

        using var bad = new MemoryBinarySource(script[..20]);
        var badResult = await decoder.DecodeAsync("bad.cst", bad, OperationContext.Default);
        Assert.False(badResult.IsSuccess);
    }

    [Fact]
    public async Task MajiroDecodesPlaintextAndEncryptedScripts()
    {
        byte[] code = BuildMajiroCode();
        byte[] plain = BuildMajiro(code, encrypted: false);
        var decoder = new MajiroTextDecoder();
        using (var source = new MemoryBinarySource(plain))
        {
            Assert.True(decoder.Probe("sample.mjo", source, ResourceLimits.Default).IsMatch);
            var decoded = await decoder.DecodeAsync("sample.mjo", source, OperationContext.Default);
            Assert.True(decoded.IsSuccess, decoded.Error?.Message);
            Assert.Contains("ldstr", decoded.Value.Text);
            Assert.Contains("\"こんにちは\"", decoded.Value.Text);
            Assert.Contains("text", decoded.Value.Text);
            Assert.Contains("\"選択肢\"", decoded.Value.Text);
            Assert.Contains("syscall", decoded.Value.Text);
            Assert.Contains("ret", decoded.Value.Text);
            Assert.Equal("false", decoded.Value.Metadata!["majiro.encrypted"]);
        }

        byte[] encryptedCode = (byte[])code.Clone();
        byte[] key = BuildMajiroKey();
        for (int i = 0; i < encryptedCode.Length; i++) encryptedCode[i] ^= key[i & 0x3FF];
        byte[] encrypted = BuildMajiro(encryptedCode, encrypted: true);
        using var encryptedSource = new MemoryBinarySource(encrypted);
        var encryptedResult = await decoder.DecodeAsync("sample.mjo", encryptedSource, OperationContext.Default);
        Assert.True(encryptedResult.IsSuccess, encryptedResult.Error?.Message);
        Assert.Contains("\"こんにちは\"", encryptedResult.Value.Text);
        Assert.Equal("true", encryptedResult.Value.Metadata!["majiro.encrypted"]);

        byte[] invalidCode = [0xFF, 0xFF, 0x00, 0x00];
        byte[] invalid = BuildMajiro(invalidCode, encrypted: false);
        using var invalidSource = new MemoryBinarySource(invalid);
        var invalidResult = await decoder.DecodeAsync("broken.mjo", invalidSource, OperationContext.Default);
        Assert.False(invalidResult.IsSuccess);
    }

    [Fact]
    public async Task NScripterDecodesXorAndPlainScripts()
    {
        var decoder = new NScripterTextDecoder();
        string sourceText = ";mode800\r\n*define\r\nbg \"room\",1\r\n";
        byte[] encoded = Cp932.GetBytes(sourceText);
        byte[] obfuscated = encoded.Select(b => (byte)(b ^ 0x84)).ToArray();
        using var datSource = new MemoryBinarySource(obfuscated);
        Assert.True(decoder.Probe("nscript.dat", datSource, ResourceLimits.Default).IsMatch);
        var dat = await decoder.DecodeAsync("nscript.dat", datSource, OperationContext.Default);
        Assert.True(dat.IsSuccess, dat.Error?.Message);
        Assert.Equal(sourceText, dat.Value.Text);
        Assert.Equal("xor 0x84", dat.Value.Metadata!["plainScript.obfuscation"]);

        byte[] scr = Cp932.GetBytes("N\r\n\r\nbgm1 \"bgm05\"\r\n「テスト」\r\n");
        using var scrSource = new MemoryBinarySource(scr);
        Assert.True(decoder.Probe("00-001.scr", scrSource, ResourceLimits.Default).IsMatch);
        var scrResult = await decoder.DecodeAsync("00-001.scr", scrSource, OperationContext.Default);
        Assert.True(scrResult.IsSuccess, scrResult.Error?.Message);
        Assert.Contains("「テスト」", scrResult.Value.Text);
        Assert.Equal(".txt", scrResult.Value.SuggestedExtension);

        byte[] utf16 = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("var x = 1;\r\n")];
        using var tjsSource = new MemoryBinarySource(utf16);
        Assert.True(decoder.Probe("default.tjs", tjsSource, ResourceLimits.Default).IsMatch);
        var tjs = await decoder.DecodeAsync("default.tjs", tjsSource, OperationContext.Default);
        Assert.True(tjs.IsSuccess, tjs.Error?.Message);
        Assert.Contains("var x = 1;", tjs.Value.Text);
        Assert.Equal("UTF-16 LE", tjs.Value.Metadata!["plainScript.encoding"]);

        byte[] binary = [0x0C, 0x05, 0xD4, 0xC3, 0xF1, 0x9B, 0xD5, 0x15, 0x5E, 0xAE];
        using var binarySource = new MemoryBinarySource(binary);
        Assert.False(decoder.Probe("encrypted.tjs", binarySource, ResourceLimits.Default).IsMatch);
        Assert.False(decoder.Probe("compiled.scr", binarySource, ResourceLimits.Default).IsMatch);
        Assert.False(decoder.Probe("binary.bin", binarySource, ResourceLimits.Default).IsMatch);

        byte[] ks = Cp932.GetBytes("*p0|\r\n; 次の選択肢へジャンプ\r\n@set_gonextselect storage=\"07_b.ks\"\r\n");
        using var ksSource = new MemoryBinarySource(ks);
        Assert.True(decoder.Probe("00_プロローグ.ks", ksSource, ResourceLimits.Default).IsMatch);
        var ksResult = await decoder.DecodeAsync("00_プロローグ.ks", ksSource, OperationContext.Default);
        Assert.True(ksResult.IsSuccess, ksResult.Error?.Message);
        Assert.Contains("次の選択肢へジャンプ", ksResult.Value.Text);

        byte[] ast = Encoding.UTF8.GetBytes("astver = 2.0\r\nast = {\r\n    block_00000 = {\r\n        {\"savetitle\", text = \"共通パート\"},\r\n");
        using var astSource = new MemoryBinarySource(ast);
        Assert.True(decoder.Probe("01_c01.ast", astSource, ResourceLimits.Default).IsMatch);
        var astResult = await decoder.DecodeAsync("01_c01.ast", astSource, OperationContext.Default);
        Assert.True(astResult.IsSuccess, astResult.Error?.Message);
        Assert.Contains("共通パート", astResult.Value.Text);

        byte[] lua = Cp932.GetBytes("-- 作品ごとに使用するluaマクロ\r\nfunction tags.clearflag(e, param)\r\nend\r\n");
        using var luaSource = new MemoryBinarySource(lua);
        Assert.True(decoder.Probe("macro.lua", luaSource, ResourceLimits.Default).IsMatch);
        var luaResult = await decoder.DecodeAsync("macro.lua", luaSource, OperationContext.Default);
        Assert.True(luaResult.IsSuccess, luaResult.Error?.Message);
        Assert.Contains("作品ごとに使用するluaマクロ", luaResult.Value.Text);

        byte[] plainBin = Cp932.GetBytes(";.goto #hoge\r\n@ 主人公部屋朝\r\n「出来た……っ」\r\n");
        using var binSource = new MemoryBinarySource(plainBin);
        Assert.True(decoder.Probe("03F553CE.bin", binSource, ResourceLimits.Default).IsMatch);
        var binResult = await decoder.DecodeAsync("03F553CE.bin", binSource, OperationContext.Default);
        Assert.True(binResult.IsSuccess, binResult.Error?.Message);
        Assert.Contains("「出来た……っ」", binResult.Value.Text);
    }

    [Fact]
    public void ScenarioTextDecodesMappedChinesePool()
    {
        byte[] table = new byte[0x20000];
        BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(0x81A0 * 2), 0xC4E3); // GBK 你
        BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(0x8F40 * 2), 0xBAC3); // GBK 好
        byte[] raw = [0x41, 0x81, 0xA0, 0x8F, 0x40, 0x42];
        Assert.Equal("A你好B", ScenarioText.DecodeMapped(raw, table));
        Assert.Equal(string.Empty, ScenarioText.DecodeMapped([], table));
    }

    [Fact]
    public async Task SoftPalTextListDecodesEntries()
    {
        byte[] table = BuildSoftpalTextList(
            Cp932.GetBytes("システムメニュー"),
            Gbk.GetBytes("中文对话"),
            Cp932.GetBytes("「君のツレなら、いけそうだよね」"));
        var decoder = new SoftpalTextListDecoder();
        using var source = new MemoryBinarySource(table);
        Assert.True(decoder.Probe("TEXT.DAT", source, ResourceLimits.Default).IsMatch);

        var decoded = await decoder.DecodeAsync("TEXT.DAT", source, OperationContext.Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("# SoftPal TEXT.DAT — 3 entries, 3 text entries", decoded.Value.Text);
        Assert.Contains("TEXT\tシステムメニュー", decoded.Value.Text);
        Assert.Contains("TEXT\t中文对话", decoded.Value.Text);
        Assert.Contains("TEXT\t「君のツレなら、いけそうだよね」", decoded.Value.Text);
        Assert.Equal("3", decoded.Value.Metadata!["softpal.entries"]);
        Assert.Equal("3", decoded.Value.Metadata!["softpal.texts"]);

        using var broken = new MemoryBinarySource(table[..^1]);
        var result = await decoder.DecodeAsync("TEXT.DAT", broken, OperationContext.Default);
        Assert.False(result.IsSuccess);
    }

    private static byte[] BuildSoftpalTextList(params byte[][] entries)
    {
        var body = new List<byte>();
        for (int i = 0; i < entries.Length; i++)
        {
            body.AddRange(B(0x1000 + i));
            body.AddRange(entries[i]);
            body.Add(0);
        }
        return [.. "$TEXT_LIST__"u8, .. B(entries.Length), .. body];
    }

    private static byte[] BuildCatScene(params (int Type, byte[] Content)[] entries)
    {
        int offsetTable = 8;
        int stringTable = offsetTable + entries.Length * 4;
        byte[] strings = [];
        uint[] offsets = new uint[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            offsets[i] = (uint)strings.Length;
            byte[] entry = [.. U(entries[i].Type), .. entries[i].Content, 0];
            strings = [.. strings, .. entry];
        }
        byte[] payload = [.. new byte[8], .. offsets.SelectMany(o => B((int)o)), .. strings];
        byte[] decompressed = [.. I(payload.Length), .. I(1), .. I(offsetTable), .. I(stringTable), .. payload];

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(decompressed);
        byte[] z = compressed.ToArray();
        return [.. "CatScene"u8, .. I(z.Length), .. I(decompressed.Length), .. z];
    }

    [Theory]
    [InlineData("facezoom.csv", 0)]
    [InlineData("facezoom.csv", 1)]
    [InlineData("hero.stand", 1)]
    [InlineData("scene.ks", 2)]
    public async Task NScripterDecodesKirikiriObfuscatedTextModes(string fileName, byte mode)
    {
        var decoder = new NScripterTextDecoder();
        const string expected = "name,x,y,w,h\r\n傑a,321,319,128,128\r\n";
        byte[] wrapped = WrapKirikiriText(expected, mode);
        using var source = new MemoryBinarySource(wrapped);
        Assert.True(decoder.Probe(fileName, source, ResourceLimits.Default).IsMatch);
        var result = await decoder.DecodeAsync(fileName, source, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(expected, result.Value.Text);
        Assert.Equal($"kirikiri mode {mode}", result.Value.Metadata!["plainScript.obfuscation"]);
        Assert.Equal("UTF-16 LE", result.Value.Metadata["plainScript.encoding"]);
    }

    [Fact]
    public async Task NScripterRejectsCorruptKirikiriObfuscatedHeaders()
    {
        var decoder = new NScripterTextDecoder();
        byte[][] invalidSamples =
        [
            [0xFE, 0xFE, 1, 0xFF, 0xFE, 0x41],
            [0xFE, 0xFE, 2, 0xFF, 0xFE, 1, 0, 0, 0, 0, 0, 0, 0, 10, 0, 0, 0, 0, 0, 0, 0],
            [0xFE, 0xFE, 3, 0xFF, 0xFE, 0x41, 0x00]
        ];
        foreach (byte[] sample in invalidSamples)
        {
            using var source = new MemoryBinarySource(sample);
            Assert.False(decoder.Probe("bad.csv", source, ResourceLimits.Default).IsMatch);
            Assert.False((await decoder.DecodeAsync("bad.csv", source, OperationContext.Default)).IsSuccess);
        }
    }

    private static byte[] WrapKirikiriText(string text, byte mode)
    {
        byte[] utf16 = Encoding.Unicode.GetBytes(text);
        if (mode is 0 or 1)
        {
            byte[] output = new byte[5 + utf16.Length];
            output[0] = 0xFE; output[1] = 0xFE; output[2] = mode; output[3] = 0xFF; output[4] = 0xFE;
            for (int i = 0; i < utf16.Length; i += 2)
            {
                ushort value = (ushort)(utf16[i] | (utf16[i + 1] << 8));
                if (mode == 1)
                    value = (ushort)(((value & 0xAAAA) >> 1) | ((value & 0x5555) << 1));
                else if (value >= 0x20)
                    value ^= (ushort)(((value & 0x00FE) << 8) ^ 1);
                output[5 + i] = (byte)value;
                output[5 + i + 1] = (byte)(value >> 8);
            }
            return output;
        }

        using var compressed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(utf16);
        byte[] body = compressed.ToArray();
        return [0xFE, 0xFE, 2, 0xFF, 0xFE, .. BitConverter.GetBytes((long)body.Length), .. BitConverter.GetBytes((long)utf16.Length), .. body];
    }

    private static byte[] BuildMajiroCode()
    {
        var code = new List<byte>();
        void Op(int value) => code.AddRange(U(value));
        void Str(string text)
        {
            byte[] bytes = Cp932.GetBytes(text);
            code.AddRange(U(bytes.Length + 1));
            code.AddRange(bytes);
            code.Add(0);
        }
        Op(0x0801); Str("こんにちは");          // ldstr
        Op(0x0800); code.AddRange(I(42));        // ldc.i
        Op(0x0840); Str("選択肢");               // text
        Op(0x083A); code.AddRange(U(7));         // line 7
        Op(0x0834); code.AddRange(U(0x5678)); code.AddRange(U(0x1234)); code.AddRange(U(2)); // syscall $12345678 (2)
        Op(0x082B);                              // ret
        return [.. code];
    }

    private static byte[] BuildMajiro(byte[] code, bool encrypted)
    {
        byte[] signature = Encoding.ASCII.GetBytes(encrypted ? "MajiroObjX1.000\0" : "MajiroObjV1.000\0");
        return [.. signature, .. I(0), .. I(0), .. I(1), .. I(0x12345678), .. I(0), .. I(code.Length), .. code];
    }

    private static byte[] BuildMajiroKey()
    {
        const uint polynomial = 0xEDB88320;
        byte[] key = new byte[1024];
        for (int i = 0; i < 256; i++)
        {
            uint value = (uint)i;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? (value >> 1) ^ polynomial : value >> 1;
            BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(i * 4), value);
        }
        return key;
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
