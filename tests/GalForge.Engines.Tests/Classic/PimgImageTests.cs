using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class PimgImageTests
{
    [Fact]
    public async Task StudioReadsAllEmbeddedLayersAndBaseIdsBeyondPreviewLimit()
    {
        var layers = Enumerable.Range(1, 10).Select(i =>
            new LayerSpec(i, $"L{i}", 0, 0, 1, 1, DiffId: i == 1 ? -1 : 1)).ToArray();
        var data = Pimg(1, 1, layers, layers.Select(l => (l.Id, Tlg5(1, 1, (byte)l.Id, 20, 30, 255))).ToArray());
        using var source = new MemoryBinarySource(data);
        var reader = new PimgSpriteMetadataReader();
        var definition = Assert.Single((await reader.ReadAsync("actor.pimg", source, Default)).Value);
        var basis = definition.Layers.Single(l => l.LayerId == "1");
        Assert.All(definition.Layers.Skip(1), l =>
        {
            Assert.Equal("1", l.Metadata!["diff_id"]);
            Assert.True(l.ZIndex > basis.ZIndex);
        });
        var seen = new HashSet<string>();
        foreach (var (id, image) in reader.ReadEmbeddedLayers(source, definition, Default))
        {
            using var owned = image;
            Assert.Equal(byte.Parse(id), image.Pixels[0]);
            seen.Add(id);
        }
        Assert.Equal(10, seen.Count);
    }

    private sealed record LayerSpec(
        int Id, string Name, int Left, int Top, int Width, int Height,
        int DiffId = -1, int GroupId = -1, int LayerType = 0, int Opacity = 255, int Visible = 1);

    [Fact]
    public async Task DiffLayersCompositeOntoBase()
    {
        byte[] data = Pimg(4, 4,
            [new(7, "base", 0, 0, 4, 4), new(8, "face", 1, 1, 2, 2, DiffId: 7)],
            [(7, Tlg5(4, 4, 10, 20, 30, 255)), (8, Tlg5(2, 2, 200, 100, 50, 128))]);
        var decoder = new PimgImageDecoder();
        using var source = new MemoryBinarySource(data);
        Assert.Equal("image.psb.pimg", decoder.Probe("actor.pimg", source, Default.Limits).FormatId);
        var result = await decoder.DecodeAsync("actor.pimg", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal((4, 4), (set.CanvasWidth, set.CanvasHeight));
        Assert.Equal(2, set.Images.Count);
        var baseImage = set.Images[0];
        Assert.Equal("base", baseImage.Name);
        Assert.Equal((10, 20, 30, 255), Pixel(baseImage, 0, 0));
        var variant = set.Images[1];
        Assert.Equal("face", variant.Name);
        Assert.Equal((10, 20, 30, 255), Pixel(variant, 0, 0));
        Assert.Equal((105, 60, 40, 255), Pixel(variant, 1, 1));
        Assert.Equal((105, 60, 40, 255), Pixel(variant, 2, 2));
        Assert.Equal((10, 20, 30, 255), Pixel(variant, 3, 3));
        Assert.Equal("7", variant.Metadata["pimg.baseLayerId"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task LayersWithoutDiffAreComposited(int groupVisible)
    {
        byte[] data = Pimg(4, 4,
            [
                new(9, "overlay", 1, 1, 1, 1, GroupId: 100),
                new(7, "base", 0, 0, 4, 4),
                new(100, "group", 0, 0, 0, 0, LayerType: 2, Visible: groupVisible)
            ],
            [(7, Tlg5(4, 4, 10, 20, 30, 255)), (9, Tlg5(1, 1, 200, 100, 50, 255))]);
        using var source = new MemoryBinarySource(data);
        var result = await new PimgImageDecoder().DecodeAsync("ui.pimg", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((10, 20, 30, 255), Pixel(image, 0, 0));
        Assert.Equal(groupVisible == 0 ? (10, 20, 30, 255) : (200, 100, 50, 255), Pixel(image, 1, 1));
    }

    [Fact]
    public async Task HiddenBaseStillFeedsVisibleDiffLayer()
    {
        byte[] data = Pimg(4, 4,
            [new(8, "face", 1, 1, 2, 2, DiffId: 7), new(7, "hidden", 0, 0, 4, 4, Visible: 0)],
            [(7, Tlg5(4, 4, 10, 20, 30, 255)), (8, Tlg5(2, 2, 200, 100, 50, 255))]);
        using var source = new MemoryBinarySource(data);
        var result = await new PimgImageDecoder().DecodeAsync("actor.pimg", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((10, 20, 30, 255), Pixel(image, 0, 0));
        Assert.Equal((200, 100, 50, 255), Pixel(image, 1, 1));
    }

    [Fact]
    public async Task GroupOpacityAndNestedVisibilityApply()
    {
        byte[] data = Pimg(4, 4,
            [
                new(9, "overlay", 1, 1, 1, 1, GroupId: 101),
                new(7, "base", 0, 0, 4, 4),
                new(101, "inner", 0, 0, 0, 0, GroupId: 100, LayerType: 2, Opacity: 128),
                new(100, "outer", 0, 0, 0, 0, LayerType: 2, Opacity: 128)
            ],
            [(7, Tlg5(4, 4, 10, 20, 30, 255)), (9, Tlg5(1, 1, 200, 100, 50, 255))]);
        using var source = new MemoryBinarySource(data);
        var result = await new PimgImageDecoder().DecodeAsync("ui.pimg", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var pixel = Pixel(Assert.Single(set.Images), 1, 1);
        Assert.True(pixel.R > 10 && pixel.R < 200, pixel.ToString());
        Assert.Equal(255, pixel.A);
        var project = Assert.Single((await new PimgSpriteMetadataReader().ReadAsync("ui.pimg", source, Default)).Value);
        Assert.Equal("100", project.Groups.Single(g => g.GroupId == "101").ParentGroupId);
        Assert.Equal(64f / 255, project.Layers.Single(l => l.LayerId == "9").Opacity);
    }

    [Fact]
    public async Task MdfWrapperAndResourceBytes()
    {
        byte[] psb = Pimg(2, 2, [new(7, "base", 0, 0, 2, 2)], [(7, Tlg5(2, 2, 1, 2, 3, 255))]);
        byte[] expected = Tlg5(2, 2, 1, 2, 3, 255);
        byte[] mdf = [.. "mdf\0"u8, .. I(psb.Length), .. Z(psb)];
        using var source = new MemoryBinarySource(mdf);
        using var document = PsbBinaryReader.Open(source, Default.Limits);
        var root = Assert.IsType<System.Text.Json.Nodes.JsonObject>(document.Root);
        var value = Assert.IsAssignableFrom<System.Text.Json.Nodes.JsonValue>(root["7.tlg"]);
        Assert.True(value.TryGetValue<PsbBinaryReader.Resource>(out var resource));
        Assert.Equal(expected, document.ReadResource(resource, 1024 * 1024));
        using var decoderSource = new MemoryBinarySource(mdf);
        var result = await new PimgImageDecoder().DecodeAsync("a.pimg", decoderSource, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal((1, 2, 3, 255), Pixel(Assert.Single(set.Images), 0, 0));
    }

    [Fact]
    public async Task FlaggedPlaintextAndEncryptedMetadata()
    {
        byte[] plain = Pimg(2, 2, [new(7, "base", 0, 0, 2, 2)], [(7, Tlg5(2, 2, 1, 2, 3, 255))]);
        using var wrongExt = new MemoryBinarySource(plain);
        var decoder = new PimgImageDecoder();
        Assert.False(decoder.Probe("scene.psb", wrongExt, Default.Limits).IsMatch);
        Assert.False(decoder.Probe("actor.pimg", new MemoryBinarySource(new byte[] { 1, 2, 3, 4 }), Default.Limits).IsMatch);

        // Some E-mote releases set flag bit 0 while leaving the metadata plaintext.
        byte[] flagged = (byte[])plain.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(flagged.AsSpan(6), 1);
        using var flaggedSource = new MemoryBinarySource(flagged);
        Assert.False(decoder.Probe("actor.pimg", flaggedSource, Default.Limits).IsProtected);
        var flaggedResult = await decoder.DecodeAsync("actor.pimg", flaggedSource, Default);
        Assert.True(flaggedResult.IsSuccess, flaggedResult.Error?.Message);
        using (flaggedResult.Value)
            Assert.Equal((1, 2, 3, 255), Pixel(Assert.Single(flaggedResult.Value.Images), 0, 0));

        // Metadata encrypted with a bundled GARbro-Mod PSB key still decodes.
        byte[] encrypted = EncryptPsb(plain, 970396437u);
        using var encryptedSource = new MemoryBinarySource(encrypted);
        var encryptedResult = await decoder.DecodeAsync("actor.pimg", encryptedSource, Default);
        Assert.True(encryptedResult.IsSuccess, encryptedResult.Error?.Message);
        using (encryptedResult.Value)
            Assert.Equal((1, 2, 3, 255), Pixel(Assert.Single(encryptedResult.Value.Images), 0, 0));

        // Unknown key: reported as protected with a requirement.
        byte[] unknown = EncryptPsb(plain, 0x12345678u);
        using var unknownSource = new MemoryBinarySource(unknown);
        Assert.True(decoder.Probe("actor.pimg", unknownSource, Default.Limits).IsProtected);
        var error = (await decoder.DecodeAsync("actor.pimg", unknownSource, Default)).Error!;
        Assert.Equal(DiagnosticCode.ProtectedResource, error.Code);
        Assert.NotNull(error.Requirement);
    }

    private static byte[] EncryptPsb(byte[] plain, uint key)
    {
        var data = (byte[])plain.Clone();
        int version = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
        int headerEnd = version > 3 ? 56 : 40;
        int names = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12));
        int chunkOffsets = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(24));
        var cipher = new TestPsbCipher(key);
        cipher.Xor(data, 8, headerEnd - 8);
        cipher.Xor(data, names, chunkOffsets - names);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), 3);
        return data;
    }

    private sealed class TestPsbCipher(uint key)
    {
        private readonly uint[] _key = [0x075BCD15, 0x159A55E5, 0x1F123BB5, key, 0, 0];

        public void Xor(byte[] data, int offset, int length)
        {
            for (int i = 0; i < length; i++)
            {
                if (_key[4] == 0)
                {
                    uint previous = _key[3];
                    uint mixed = _key[0] ^ (_key[0] << 11);
                    _key[0] = _key[1];
                    _key[1] = _key[2];
                    uint next = mixed ^ previous ^ ((mixed ^ (previous >> 11)) >> 8);
                    _key[2] = previous;
                    _key[3] = next;
                    _key[4] = next;
                }
                data[offset + i] ^= (byte)_key[4];
                _key[4] >>= 8;
            }
        }
    }

    private static (int R, int G, int B, int A) Pixel(DecodedImage image, int x, int y)
    {
        int i = y * image.Stride + x * 4;
        byte[] p = image.Pixels;
        return (p[i], p[i + 1], p[i + 2], p[i + 3]);
    }

    private static byte[] Tlg5(int width, int height, byte r, byte g, byte b, byte a)
    {
        var data = new List<byte>();
        data.AddRange("TLG5.0\0raw\x1a"u8.ToArray());
        data.Add(4);
        data.AddRange(I(width));
        data.AddRange(I(height));
        data.AddRange(I(height));
        data.AddRange(I(0));
        void Plane(byte first)
        {
            data.Add(1);
            data.AddRange(I(width * height));
            data.Add(first);
            data.AddRange(new byte[width * height - 1]);
        }
        Plane(unchecked((byte)(b - g)));
        Plane(g);
        Plane(unchecked((byte)(r - g)));
        Plane(a);
        return data.ToArray();
    }

    private static byte[] Pimg(int width, int height, LayerSpec[] layers, (int Id, byte[] Data)[] resources)
    {
        var keyOrder = new List<string>();
        var keyIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        int Key(string key)
        {
            if (!keyIndex.TryGetValue(key, out int index))
            {
                index = keyOrder.Count;
                keyOrder.Add(key);
                keyIndex.Add(key, index);
            }
            return index;
        }
        var strings = new List<string>();
        int Text(string text)
        {
            int index = strings.IndexOf(text);
            if (index >= 0) return index;
            strings.Add(text);
            return strings.Count - 1;
        }
        static byte[] Table16(IEnumerable<int> values)
        {
            ushort[] numbers = values.Select(v => (ushort)v).ToArray();
            return [14, .. BitConverter.GetBytes((ushort)numbers.Length), 14, .. numbers.SelectMany(BitConverter.GetBytes)];
        }
        static byte[] Map(byte[] keys, byte[] children, byte[] payload) => [33, .. keys, .. children, .. payload];
        byte[] NodeMap(params (string Key, byte[] Value)[] pairs)
        {
            byte[] keys = Table16(pairs.Select(p => Key(p.Key)));
            int offset = 0;
            var offsets = new int[pairs.Length];
            for (int i = 0; i < pairs.Length; i++)
            {
                offsets[i] = offset;
                offset += pairs[i].Value.Length;
            }
            return Map(keys, Table16(offsets), [.. pairs.SelectMany(p => p.Value)]);
        }
        byte[] NodeArray(byte[][] items)
        {
            int offset = 0;
            var offsets = new int[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                offsets[i] = offset;
                offset += items[i].Length;
            }
            return [32, .. Table16(offsets), .. items.SelectMany(i => i)];
        }
        static byte[] VInt(int value) => [8, .. I(value)];
        static byte[] VRes(int index) => [25, (byte)index];
        static byte[] VStr(int index) => [21, (byte)index];

        var layerNodes = new List<byte[]>();
        foreach (var layer in layers)
        {
            var fields = new List<(string, byte[])>
            {
                ("layer_id", VInt(layer.Id)), ("name", VStr(Text(layer.Name))),
                ("left", VInt(layer.Left)), ("top", VInt(layer.Top)),
                ("width", VInt(layer.Width)), ("height", VInt(layer.Height)),
                ("opacity", VInt(layer.Opacity)), ("visible", VInt(layer.Visible)),
                ("layer_type", VInt(layer.LayerType))
            };
            if (layer.DiffId >= 0) fields.Add(("diff_id", VInt(layer.DiffId)));
            if (layer.GroupId >= 0) fields.Add(("group_layer_id", VInt(layer.GroupId)));
            layerNodes.Add(NodeMap(fields.ToArray()));
        }
        var rootFields = new List<(string, byte[])>
        {
            ("width", VInt(width)), ("height", VInt(height)), ("layers", NodeArray(layerNodes.ToArray()))
        };
        for (int i = 0; i < resources.Length; i++) rootFields.Add(($"{resources[i].Id}.tlg", VRes(i)));
        byte[] root = NodeMap(rootFields.ToArray());

        int trieSize = 128 * (1 + keyOrder.Sum(key => key.Length + 1));
        var bases = new ushort[trieSize];
        var parents = new ushort[trieSize];
        var leaves = new List<ushort>();
        int page = 1;
        foreach (string word in keyOrder)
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
        static byte[] TrieTable(ushort[] values) => [14, .. BitConverter.GetBytes((ushort)values.Length), 14,
            .. values.SelectMany(BitConverter.GetBytes)];
        byte[] trie = [.. TrieTable(bases), .. TrieTable(parents), .. TrieTable(leaves.ToArray())];

        int stringOffset = 0;
        byte[] stringOffsets = new byte[strings.Count];
        for (int i = 0; i < strings.Count; i++)
        {
            stringOffsets[i] = (byte)stringOffset;
            stringOffset += strings[i].Length + 1;
        }
        byte[] stringTable = [13, (byte)strings.Count, 13, .. stringOffsets];
        byte[] stringData = [.. strings.SelectMany(s => Encoding.UTF8.GetBytes(s + "\0"))];

        var resourceOffsets = new ushort[resources.Length];
        var resourceSizes = new ushort[resources.Length];
        int dataSize = 0;
        for (int i = 0; i < resources.Length; i++)
        {
            resourceOffsets[i] = (ushort)dataSize;
            resourceSizes[i] = (ushort)resources[i].Data.Length;
            dataSize += resources[i].Data.Length;
        }
        byte[] RTable(ushort[] values) => [14, .. BitConverter.GetBytes((ushort)values.Length), 14,
            .. values.SelectMany(BitConverter.GetBytes)];
        byte[] offsetsTable = RTable(resourceOffsets), sizesTable = RTable(resourceSizes);
        byte[] resourceData = [.. resources.SelectMany(r => r.Data)];

        const int header = 44;
        int namesOffset = header;
        int stringsOffset = namesOffset + trie.Length;
        int stringBase = stringsOffset + stringTable.Length;
        int resourceOffsetsOffset = stringBase + stringData.Length;
        int resourceSizesOffset = resourceOffsetsOffset + offsetsTable.Length;
        int dataBase = resourceSizesOffset + sizesTable.Length;
        int rootOffset = dataBase + resourceData.Length;
        byte[] result = new byte[rootOffset + root.Length];
        "PSB\0"u8.CopyTo(result);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), header);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12), namesOffset);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16), stringsOffset);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(20), stringBase);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(24), resourceOffsetsOffset);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(28), resourceSizesOffset);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(32), dataBase);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(36), rootOffset);
        int position = namesOffset;
        trie.CopyTo(result, position);
        position += trie.Length;
        stringTable.CopyTo(result, position);
        position += stringTable.Length;
        stringData.CopyTo(result, position);
        // Resource offsets table and data follow the string table.
        position = resourceOffsetsOffset;
        offsetsTable.CopyTo(result, position);
        position += offsetsTable.Length;
        sizesTable.CopyTo(result, position);
        position += sizesTable.Length;
        resourceData.CopyTo(result, position);
        position += resourceData.Length;
        root.CopyTo(result, position);
        return result;
    }
}
