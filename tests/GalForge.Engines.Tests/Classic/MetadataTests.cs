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
}
