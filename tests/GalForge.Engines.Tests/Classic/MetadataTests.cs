namespace GalForge.Engines.Tests.Classic;

public class MetadataTests
{
    private static async Task<SpriteCompositionDefinition> Read(ISpriteMetadataReader reader, string name, byte[] data)
    {
        using var source = new MemoryBinarySource(data);
        Assert.True(reader.Probe(name, source, Default.Limits).IsMatch);
        var result = await reader.ReadAsync(name, source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        var definition = Assert.Single(result.Value);
        Assert.Equal(reader.FormatId, definition.SourceFormatId);
        return definition;
    }

    [Theory]
    [InlineData("hero.txt", "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\n0\teye\t-3\t4\t6\t7\t1", "hero_1.png")]
    [InlineData("hero.sinfo", "eye.png\t-3\t4\t6\t7", "eye.png")]
    [InlineData("hero.json", "{\"layers\":[{\"file\":\"eye.png\",\"left\":-3,\"top\":4,\"width\":6,\"height\":7}]}", "eye.png")]
    [InlineData("hero.ipt", "sprite={ file=\"eye.png\", x=-3, y=4, width=6, height=7 }", "eye.png")]
    [InlineData("hero.ast", "{storage='eye.png', left:-3, top:4, width:6, height:7}", "eye.png")]
    public async Task StandCoordinates(string name, string text, string reference)
    {
        ISpriteMetadataReader reader = Path.GetExtension(name) is ".ipt" or ".ast"
            ? new ArtemisSpriteMetadataReader() : new KrkrFgimageMetadataReader();
        var definition = await Read(reader, name, Encoding.UTF8.GetBytes(text));
        var layer = Assert.Single(definition.Layers);
        Assert.Equal(reference, layer.SourceRef);
        Assert.Equal((-3, 4), (layer.OffsetX, layer.OffsetY));
        Assert.Equal((3, 11), (definition.CanvasWidth, definition.CanvasHeight));
        using var invalid = new MemoryBinarySource(Encoding.UTF8.GetBytes(text.Replace("-3", "2147483647")));
        Assert.False((await reader.ReadAsync(name, invalid, Default)).IsSuccess);
    }

    [Fact]
    public async Task BinaryDictionary()
    {
        static byte[] Text(string word) => [(byte)(160 + word.Length), .. Encoding.Unicode.GetBytes(word)];
        byte[] data = [.. "KBAD100\0"u8, 0x81, .. Text("layers"), 0x91, 0x84,
            .. Text("source"), .. Text("額.png"), .. Text("x"), 0xfc, .. Text("y"), 0xd1, 47, 1, .. Text("visible"), 0xc3];
        var reader = new KrkrFgimageMetadataReader();
        var layer = Assert.Single((await Read(reader, "a.pbd", data)).Layers);
        Assert.Equal("額.png", layer.SourceRef);
        Assert.Equal((-4,303), (layer.OffsetX, layer.OffsetY));
        Assert.False(layer.Visible);
        using var invalid = new MemoryBinarySource(data[..^1]);
        Assert.False((await reader.ReadAsync("a.pbd", invalid, Default)).IsSuccess);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task PimgLayerTree(int version, bool wrapped)
    {
        byte[] psb = Document(version);
        byte[] data = wrapped ? [.. "mdf\0"u8, .. I(psb.Length), .. Z(psb)] : psb;
        var reader = new PimgSpriteMetadataReader();
        var sprite = await Read(reader, "actor.pimg", data);
        Assert.Equal((80, 90), (sprite.CanvasWidth, sprite.CanvasHeight));
        Assert.Equal("9", Assert.Single(sprite.Groups).GroupId);
        var layer = Assert.Single(sprite.Layers);
        Assert.Equal("eye", layer.DisplayName);
        Assert.Equal("actor_7.png", layer.SourceRef);
        Assert.Equal("9", layer.GroupId);
        Assert.Equal((-8, 13), (layer.OffsetX, layer.OffsetY));
        Assert.False(layer.Visible);
        Assert.Equal(128f / 255, layer.Opacity);
        Assert.Equal("11", layer.Metadata!["width"]);
        using var truncated = new MemoryBinarySource(data[..^1]);
        Assert.False((await reader.ReadAsync("actor.pimg", truncated, Default)).IsSuccess);
        using var limited = new MemoryBinarySource(data);
        var error = await reader.ReadAsync("actor.pimg", limited, new() { Limits = new() { MaxMetadataBytes = 10 } });
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, error.Error!.Code);
    }

    [Fact]
    public async Task ProtectedAndOutOfBoundsPsb()
    {
        var reader = new PimgSpriteMetadataReader();
        var data = Document(3);
        data[6] = 3;
        for (int i = 8; i < 40; i++) data[i] ^= 0x5A;
        using var encrypted = new MemoryBinarySource(data);
        var error = (await reader.ReadAsync("sprite.psb", encrypted, Default)).Error!;
        Assert.Equal(DiagnosticCode.ProtectedResource, error.Code);
        Assert.NotNull(error.Requirement);
        for (int i = 8; i < 40; i++) data[i] ^= 0x5A;
        data[6] = 0;
        I(int.MaxValue).CopyTo(data, 36);
        using var bad = new MemoryBinarySource(data);
        Assert.Equal(DiagnosticCode.MalformedData, (await reader.ReadAsync("sprite.psb", bad, Default)).Error!.Code);
    }

    [Fact]
    public async Task ArtemisScenarioScriptsAreRejectedAsSpriteMetadata()
    {
        var metadataReader = new ArtemisSpriteMetadataReader();
        var textDecoder = new NScripterTextDecoder();

        const string scenario = """
            astver = 2.0
            astname = "ast"
            ast = {
                ["0061_00001"] = {
                    {"savetitle", text="Common Route"},
                    {"bg", speed=80000, file="bg01a", path=":bg/", x2=0, y2=360, x=0, y=-360, ax=1280, ay=720, bx=-640, by=-360},
                    {"bgm", file="bgm01"},
                    {"text"},
                    text = {
                        ja = {
                            { name = {"A"}, "「……」", {"rt2"} },
                        },
                    },
                    linknext = "0061_00002",
                    line = 22,
                },
            }
            """;
        using var scenarioSource = new MemoryBinarySource(Encoding.UTF8.GetBytes(scenario));
        Assert.False(metadataReader.Probe("01_common58.ast", scenarioSource, Default.Limits).IsMatch);
        Assert.False((await metadataReader.ReadAsync("01_common58.ast", scenarioSource, Default)).IsSuccess);
        Assert.True(textDecoder.Probe("01_common58.ast", scenarioSource, Default.Limits).IsMatch);
        var decoded = await textDecoder.DecodeAsync("01_common58.ast", scenarioSource, Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Contains("Common Route", decoded.Value.Text);

        foreach (string snippet in new[]
                 {
                     """{"bg", speed=80000, file="bg01a", path=":bg/", x=0, y=-360}""",
                     """{"fg", ch="hero", file="ch01", x=10, y=20}"""
                 })
        {
            using var snippetSource = new MemoryBinarySource(Encoding.UTF8.GetBytes(snippet));
            Assert.False(metadataReader.Probe("stage.ast", snippetSource, Default.Limits).IsMatch);
            Assert.False((await metadataReader.ReadAsync("stage.ast", snippetSource, Default)).IsSuccess);
        }

        foreach (string invalidCoords in new[]
                 {
                     """{ file="eye.png", x="center", y=4 }""",
                     """{ file="eye.png", x=1.5, y=4 }"""
                 })
        {
            using var invalidSource = new MemoryBinarySource(Encoding.UTF8.GetBytes(invalidCoords));
            Assert.False(metadataReader.Probe("panel.ipt", invalidSource, Default.Limits).IsMatch);
        }

        const string ipt = """
            ipt = {
                version = 103,
                mode = "diff",
                { "face01", file = "chr01_f01.png", x = 120, y = 80, width = 200, height = 150 },
            }
            """;
        var parsed = await Read(metadataReader, "chr01.ipt", Encoding.UTF8.GetBytes(ipt));
        var layer = Assert.Single(parsed.Layers);
        Assert.Equal("chr01_f01.png", layer.SourceRef);
        Assert.Equal((120, 80), (layer.OffsetX, layer.OffsetY));
    }

    private static byte[] Document(int version)
    {
        string[] keys = ["width", "height", "layers", "layer_id", "group_layer_id", "visible", "opacity",
            "layer_type", "left", "top", "name"];
        // A deliberately sparse double-array trie. Every prefix owns a separate 128-slot page.
        var bases = new ushort[10000];
        var parents = new ushort[10000];
        var leaves = new List<ushort>();
        int page = 1;
        foreach (string word in keys)
        {
            ushort node = 0;
            foreach (char c in word + "\0")
            {
                if (bases[node] == 0) bases[node] = (ushort)(128 * page++);
                ushort child = (ushort)(bases[node] + c);
                parents[child] = node;
                node = child;
            }
            leaves.Add(node);
        }
        static byte[] Table(ushort[] values) => [14, .. BitConverter.GetBytes((ushort)values.Length), 14,
            .. values.SelectMany(BitConverter.GetBytes)];
        byte[] trie = [.. Table(bases), .. Table(parents), .. Table(leaves.ToArray())];
        int header = version switch { 2 => 40, 3 => 44, _ => 56 };
        int strings = header + trie.Length;
        byte[] str = [13,1,13,0, .. "eye\0"u8];
        int root = strings + str.Length;
        byte[] group = [33,13,2,13,3,7, 13,2,13,0,2, 5,9, 5,2];
        byte[] layer = [33, 13,10,13, 0,1,3,4,5,6,7,8,9,10,
            13,10,13, 0,2,4,6,8,9,12,13,15,17,
            5,11, 5,12, 5,7, 5,9, 2, 6,128,0, 4, 5,248, 5,13, 21,0];
        byte[] tree = [33, 13,3,13,0,1,2, 13,3,13,0,2,4, 5,80,5,90, 32,13,2,13,0,(byte)group.Length, .. group, .. layer];
        return [.. "PSB\0"u8, .. I(version), .. I(header), .. I(header), .. I(strings), .. I(strings + 4),
            .. new byte[12], .. I(root), .. new byte[header - 40], .. trie, .. str, .. tree];
    }

    [Fact]
    public async Task TlgDecoderReadsOffsXAndOffsYTags()
    {
        var encoder = new TlgImageEncoder();
        using var frame = new DecodedImage(4, 4, new byte[4 * 4 * 4],
            metadata: new Dictionary<string, string> { ["offs_x"] = "321", ["offs_y"] = "319" });
        var encoded = await encoder.EncodeAsync([frame], new ImageEncodeOptions(Variant: "tlg0"), Default);
        Assert.True(encoded.IsSuccess, encoded.Error?.Message);

        var decoder = new TlgImageDecoder();
        using var source = new MemoryBinarySource(encoded.Value);
        var decoded = await decoder.DecodeAsync("face.tlg", source, Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        using var set = decoded.Value;
        Assert.Equal(321, set.Images[0].OffsetX);
        Assert.Equal(319, set.Images[0].OffsetY);
    }

    [Fact]
    public async Task Ns0PbdWithCanvasHeaderAndLayerFilename()
    {
        byte[] payload = PbdArray(
            PbdDict(("height", PbdInt(1080)), ("width", PbdInt(1920))),
            PbdDict(
                ("height", PbdInt(1080)),
                ("layerFilename", PbdStr("title_logo")),
                ("layer_id", PbdInt(1)),
                ("layer_type", PbdInt(0)),
                ("left", PbdInt(0)),
                ("name", PbdStr("logo")),
                ("opacity", PbdInt(255)),
                ("top", PbdInt(0)),
                ("type", PbdInt(2)),
                ("visible", PbdInt(1)),
                ("width", PbdInt(1920))),
            PbdDict(
                ("height", PbdInt(1080)),
                ("layerFilename", PbdStr("title_bg0")),
                ("layer_id", PbdInt(2)),
                ("layer_type", PbdInt(0)),
                ("left", PbdInt(0)),
                ("name", PbdStr("bg0")),
                ("opacity", PbdInt(255)),
                ("top", PbdInt(0)),
                ("type", PbdInt(2)),
                ("visible", PbdInt(1)),
                ("width", PbdInt(1920))));
        byte[] pbd = WrapNs0(payload);

        var reader = new KrkrFgimageMetadataReader();
        var sprite = await Read(reader, "title_bg0_logo.pbd", pbd);
        Assert.Equal((1920, 1080), (sprite.CanvasWidth, sprite.CanvasHeight));
        Assert.Equal(2, sprite.Layers.Count);

        var logo = sprite.Layers.Single(l => l.DisplayName == "logo");
        var bg = sprite.Layers.Single(l => l.DisplayName == "bg0");
        Assert.Equal("title_logo", logo.SourceRef);
        Assert.Equal("title_bg0", bg.SourceRef);
        Assert.True(logo.ZIndex > bg.ZIndex);
        Assert.Equal(1f, logo.Opacity);
        Assert.True(logo.Visible);
    }

    [Fact]
    public async Task Ns0PbdWithFoldersZeroSizedLayerAndExtraTypes()
    {
        byte[] payload = PbdArray(
            PbdDict(("width", PbdInt(400)), ("height", PbdInt(600))),
            PbdDict(
                ("layer_id", PbdInt(10)),
                ("name", PbdStr("folder")),
                ("layer_type", PbdInt(2))),
            PbdDict(
                ("layer_id", PbdInt(11)),
                ("name", PbdStr("empty")),
                ("layer_type", PbdInt(0)),
                ("width", PbdInt(0)),
                ("height", PbdInt(0))),
            PbdDict(
                ("layer_id", PbdInt(12)),
                ("name", PbdStr("adjust")),
                ("layer_type", PbdInt(3)),
                ("width", PbdInt(100)),
                ("height", PbdInt(100))),
            PbdDict(
                ("layer_id", PbdInt(13)),
                ("group_layer_id", PbdInt(10)),
                ("name", PbdStr("face")),
                ("layer_type", PbdInt(0)),
                ("left", PbdInt(-12)),
                ("top", PbdInt(34)),
                ("width", PbdInt(80)),
                ("height", PbdInt(60)),
                ("opacity", PbdInt(1)),
                ("visible", PbdInt(0)),
                ("octet_data", PbdOctet([1, 2, 3, 4])),
                ("scale", PbdDouble(1.25)),
                ("empty_void", [0, 0]),
                ("null_obj", [1, 0])),
            PbdDict(
                ("layer_id", PbdInt(14)),
                ("name", PbdStr("body")),
                ("layer_type", PbdInt(0)),
                ("left", PbdInt(20)),
                ("top", PbdInt(10)),
                ("width", PbdInt(120)),
                ("height", PbdInt(300)),
                ("opacity", PbdInt(255)),
                ("visible", PbdInt(1))));

        var sprite = await Read(new KrkrFgimageMetadataReader(), "actor.pbd", WrapNs0(payload));
        Assert.Equal((400, 600), (sprite.CanvasWidth, sprite.CanvasHeight));
        Assert.Equal("10", Assert.Single(sprite.Groups).GroupId);
        Assert.Equal(2, sprite.Layers.Count);

        var face = sprite.Layers.Single(l => l.DisplayName == "face");
        var body = sprite.Layers.Single(l => l.DisplayName == "body");
        Assert.Equal("10", face.GroupId);
        Assert.Equal((-12, 34), (face.OffsetX, face.OffsetY));
        Assert.False(face.Visible);
        Assert.Equal(1f / 255f, face.Opacity, precision: 5);
        Assert.True(face.ZIndex > body.ZIndex);
        Assert.Equal((20, 10), (body.OffsetX, body.OffsetY));
        Assert.Equal(1f, body.Opacity);
    }

    [Fact]
    public async Task FourS0PbdIsParsedAsSpriteMetadata()
    {
        byte[] payload = PbdArray(
            PbdDict(("width", PbdInt(320)), ("height", PbdInt(240))),
            PbdDict(
                ("layer_id", PbdInt(7)),
                ("name", PbdStr("sprite")),
                ("layerFilename", PbdStr("hero_7")),
                ("left", PbdInt(15)),
                ("top", PbdInt(25)),
                ("width", PbdInt(64)),
                ("height", PbdInt(96)),
                ("opacity", PbdInt(200)),
                ("visible", PbdInt(1)),
                ("layer_type", PbdInt(0))));

        var sprite = await Read(new KrkrFgimageMetadataReader(), "hero.pbd", WrapFourS0(payload));
        Assert.Equal((320, 240), (sprite.CanvasWidth, sprite.CanvasHeight));
        var layer = Assert.Single(sprite.Layers);
        Assert.Equal("hero_7", layer.SourceRef);
        Assert.Equal((15, 25), (layer.OffsetX, layer.OffsetY));
        Assert.Equal(200f / 255f, layer.Opacity, precision: 5);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task KirikiriObfuscatedSinfoMetadata(byte mode)
    {
        const string tsv = "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\n0\tbody\t12\t34\t100\t200\t8818\n";
        byte[] wrapped = WrapKirikiriText(tsv, mode);
        var sprite = await Read(new KrkrFgimageMetadataReader(), "hero.sinfo", wrapped);
        var layer = Assert.Single(sprite.Layers);
        Assert.Equal("hero_8818.png", layer.SourceRef);
        Assert.Equal((12, 34), (layer.OffsetX, layer.OffsetY));
        Assert.Equal((112, 234), (sprite.CanvasWidth, sprite.CanvasHeight));
    }

    private static byte[] WrapNs0(byte[] payload) =>
        [.. "TJS/ns0\0"u8, .. "TJS\0\0\0\0\0"u8, .. payload];

    private static byte[] WrapFourS0(byte[] payload)
    {
        using var frame = new MemoryStream();
        int offset = 0;
        while (offset < payload.Length)
        {
            int chunk = Math.Min(payload.Length - offset, 60000);
            using var block = new MemoryStream();
            if (chunk < 15)
            {
                block.WriteByte((byte)(chunk << 4));
            }
            else
            {
                block.WriteByte(0xF0);
                int rem = chunk - 15;
                while (rem >= 255)
                {
                    block.WriteByte(255);
                    rem -= 255;
                }
                block.WriteByte((byte)rem);
            }
            block.Write(payload, offset, chunk);
            byte[] blockBytes = block.ToArray();
            frame.Write(BitConverter.GetBytes((ushort)blockBytes.Length));
            frame.Write(blockBytes);
            offset += chunk;
        }
        frame.Write([0, 0]);
        return [.. "TJS/4s0\0"u8, 0, 0, 0, 0, 0, 0, 0, 0, .. frame.ToArray()];
    }

    private static byte[] PbdInt(long value)
    {
        byte[] buf = new byte[10];
        buf[0] = 4;
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(2, 8), value);
        return buf;
    }

    private static byte[] PbdDouble(double value)
    {
        byte[] buf = new byte[10];
        buf[0] = 5;
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(2, 8), value);
        return buf;
    }

    private static byte[] PbdStr(string value) =>
        [2, 0, .. BitConverter.GetBytes((uint)value.Length), .. Encoding.Unicode.GetBytes(value)];

    private static byte[] PbdStrBody(string value) =>
        [.. BitConverter.GetBytes((uint)value.Length), .. Encoding.Unicode.GetBytes(value)];

    private static byte[] PbdOctet(byte[] data) =>
        [3, 0, .. BitConverter.GetBytes((uint)data.Length), .. data];

    private static byte[] PbdArray(params byte[][] items)
    {
        using var ms = new MemoryStream();
        ms.Write([0x81, 0]);
        ms.Write(BitConverter.GetBytes((uint)items.Length));
        foreach (byte[] item in items) ms.Write(item);
        return ms.ToArray();
    }

    private static byte[] PbdDict(params (string Key, byte[] Value)[] entries)
    {
        using var ms = new MemoryStream();
        ms.Write([0xC1, 0]);
        ms.Write(BitConverter.GetBytes((uint)entries.Length));
        foreach (var (key, value) in entries)
        {
            ms.Write(PbdStrBody(key));
            ms.Write(value);
        }
        return ms.ToArray();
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
}
