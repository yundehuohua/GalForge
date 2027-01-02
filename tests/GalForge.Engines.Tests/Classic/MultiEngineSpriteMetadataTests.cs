using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Engines.Classic;

namespace GalForge.Engines.Tests.Classic;

public sealed class MultiEngineSpriteMetadataTests
{
    private static byte[] PngWithChunks(int width, int height, params (string Tag, byte[] Payload)[] preIdatChunks)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        static void WriteChunk(Stream s, string tag, byte[] payload)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
            s.Write(len);
            byte[] tagBytes = Encoding.ASCII.GetBytes(tag);
            s.Write(tagBytes);
            s.Write(payload);
            uint crc = uint.MaxValue;
            foreach (byte b in tagBytes) { crc ^= b; for (int t = 0; t < 8; t++) crc = (crc >> 1) ^ (0xedb88320u * (crc & 1)); }
            foreach (byte b in payload) { crc ^= b; for (int t = 0; t < 8; t++) crc = (crc >> 1) ^ (0xedb88320u * (crc & 1)); }
            BinaryPrimitives.WriteUInt32BigEndian(len, ~crc);
            s.Write(len);
        }

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8; ihdr[9] = 6;
        WriteChunk(ms, "IHDR", ihdr);
        foreach (var (tag, payload) in preIdatChunks)
            WriteChunk(ms, tag, payload);
        WriteChunk(ms, "IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static byte[] PosPng(int w, int h, int x, int y, int? frames = null, string? mode = null)
    {
        string text = frames is > 1
            ? $"pos,{x},{y},{w},{h / frames.Value},{frames.Value}" + (mode is null ? "" : $",{mode}")
            : $"pos,{x},{y},{w},{h}";
        return PngWithChunks(w, h, ("tEXt", Encoding.Latin1.GetBytes($"comment\0{text}")));
    }

    private static byte[] OffsPng(int w, int h, int x, int y)
    {
        byte[] offs = new byte[9];
        BinaryPrimitives.WriteInt32BigEndian(offs.AsSpan(0, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(offs.AsSpan(4, 4), y);
        offs[8] = 0;
        return PngWithChunks(w, h, ("oFFs", offs));
    }

    private sealed class MapCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            string norm = referencePath.Replace('\\', '/').TrimStart('/');
            if (files.TryGetValue(norm, out byte[]? data))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            string leaf = Path.GetFileName(norm);
            foreach (var (k, v) in files)
            {
                if (string.Equals(Path.GetFileName(k), leaf, StringComparison.OrdinalIgnoreCase))
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(v)));
            }
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, $"Missing {norm}"));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
        {
            string dir = directoryOrEmpty.Replace('\\', '/').Trim('/');
            var list = files.Keys
                .Where(k =>
                {
                    string p = k.Replace('\\', '/');
                    int slash = p.LastIndexOf('/');
                    return dir.Length == 0 ? slash < 0 : string.Equals(p[..Math.Max(0, slash)], dir, StringComparison.OrdinalIgnoreCase);
                })
                .Select(k => Path.GetFileName(k)!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return ValueTask.FromResult<IReadOnlyList<string>>(list);
        }
    }

    [Fact]
    public void PngCoordinateMetadataParsesPosFramesAndOffs()
    {
        byte[] artemis = PosPng(400, 1136, 441, 94);
        Assert.True(PngCoordinateMetadata.TryRead(artemis, out var info));
        Assert.True(info.IsArtemisPos);
        Assert.Equal((400, 1136, 441, 94, 1), (info.Width, info.Height, info.OffsetX, info.OffsetY, info.FrameCount));

        byte[] anim = PosPng(120, 270, 50, 80, frames: 3, mode: "blink");
        Assert.True(PngCoordinateMetadata.TryRead(anim, out var ainfo));
        Assert.Equal((120, 90, 3, "blink"), (ainfo.FrameWidth, ainfo.FrameHeight, ainfo.FrameCount, ainfo.CommentMode));

        byte[] offs = OffsPng(128, 64, -12, 34);
        Assert.True(PngCoordinateMetadata.TryRead(offs, out var oinfo));
        Assert.False(oinfo.IsArtemisPos);
        Assert.Equal((-12, 34), (oinfo.OffsetX, oinfo.OffsetY));

        byte[] plain = PngWithChunks(128, 64);
        Assert.False(PngCoordinateMetadata.TryRead(plain, out _));
    }

    [Fact]
    public async Task ArtemisIptSupportsDiffCutAnimeAndComments()
    {
        var reader = new ArtemisSpriteMetadataReader();

        const string diffIpt = """
            -- comment line should be ignored
            ipt = {
                mode = "diff",
                base = { "ev_01_00", x=-34, y=-23, w=1668, h=946 },
                { id=1, file="ev_01_01", x=711, y=269 },
            }
            """;
        using (var src = new MemoryBinarySource(Encoding.UTF8.GetBytes(diffIpt)))
        {
            Assert.True(reader.Probe("ev_01_01.ipt", src, Default.Limits).IsMatch);
            var def = Assert.Single((await reader.ReadAsync("ev_01_01.ipt", src, Default)).Value);
            Assert.Equal((1668, 946), (def.CanvasWidth, def.CanvasHeight));
            Assert.Equal(2, def.Layers.Count);
            Assert.Equal("ev_01_00", def.Layers[0].SourceRef);
            Assert.Equal((0, 0), (def.Layers[0].OffsetX, def.Layers[0].OffsetY));
            Assert.Equal("ev_01_01", def.Layers[1].SourceRef);
            Assert.Equal((711, 269), (def.Layers[1].OffsetX, def.Layers[1].OffsetY));
        }

        const string cutIpt = """
            ipt = {
                mode = "cut",
                base = { "scroll_bg", x=0, y=0, w=1280, h=6774 },
                { id=1, file="scroll_01", x=0, y=0 },
                { id=2, file="scroll_02", x=0, y=4096 },
            }
            """;
        using (var src = new MemoryBinarySource(Encoding.UTF8.GetBytes(cutIpt)))
        {
            var def = Assert.Single((await reader.ReadAsync("scroll_bg.ipt", src, Default)).Value);
            Assert.Equal((1280, 6774), (def.CanvasWidth, def.CanvasHeight));
            Assert.Equal(2, def.Layers.Count);
            Assert.Equal(["scroll_01", "scroll_02"], def.Layers.Select(l => l.SourceRef));
        }

        const string animeIpt = """
            ipt = {
                mode = "anime_full",
                base = { x=0, y=0, w=1920, h=1080 },
                { "line11" },
                { "line12" },
            }
            """;
        using (var src = new MemoryBinarySource(Encoding.UTF8.GetBytes(animeIpt)))
        {
            var def = Assert.Single((await reader.ReadAsync("line.ipt", src, Default)).Value);
            Assert.True(Assert.Single(def.Groups).MutuallyExclusive);
            Assert.Equal(2, def.Layers.Count);
            Assert.True(def.Layers[0].Visible);
            Assert.False(def.Layers[1].Visible);
        }

        const string favoIpt = """favoipt = { ["A"] = "0,1,192,109", ["B"] = "0,113,192,109" }""";
        using (var src = new MemoryBinarySource(Encoding.UTF8.GetBytes(favoIpt)))
            Assert.False(reader.Probe("char.ipt", src, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task ArtemisPosPngReaderGroupsBodiesAndMultipartOverlaysAndSkipsFa()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["chr_z2a0200.png"] = PosPng(1000, 2840, 135, -22),
            ["chr_z2a0800.png"] = PosPng(1000, 2840, 135, -22),
            ["a0001.png"] = PosPng(200, 150, 330, 205),
            ["a_brow0001.png"] = PosPng(120, 40, 360, 210),
            ["a_lips0001.png"] = PosPng(80, 120, 380, 310, frames: 3, mode: "lip"),
        };
        var ctx = new OperationContext { CompanionResolver = new MapCompanionResolver(files) };
        var reader = new ArtemisPosPngSpriteMetadataReader();

        using (var faSrc = new MemoryBinarySource(files["a0001.png"]))
            Assert.False(reader.Probe("image/fg/chr/fa/a0001.png", faSrc, Default.Limits).IsMatch);
        using (var faceSrc = new MemoryBinarySource(files["a0001.png"]))
            Assert.False(reader.Probe("image/fg/chr/z2/a0001.png", faceSrc, Default.Limits).IsMatch);

        using var bodySrc = new MemoryBinarySource(files["chr_z2a0800.png"]);
        Assert.True(reader.Probe("image/fg/chr/z2/chr_z2a0800.png", bodySrc, Default.Limits).IsMatch);
        var def = Assert.Single((await reader.ReadAsync("image/fg/chr/z2/chr_z2a0800.png", bodySrc, ctx)).Value);
        Assert.Equal(5, def.Layers.Count);
        Assert.Equal((1000, 2840), (def.CanvasWidth, def.CanvasHeight));
        Assert.Equal((195, 227), (def.Layers.Single(l => l.DisplayName == "a0001").OffsetX, def.Layers.Single(l => l.DisplayName == "a0001").OffsetY));
        Assert.Equal(new SpriteSourceRect(0, 0, 80, 40), def.Layers.Single(l => l.DisplayName == "a_lips0001").SourceRect);
        Assert.Contains(def.VariantAxes!, a => a.Id == "dress" && a.Choices.Count == 2);
        Assert.Contains(def.VariantAxes!, a => a.Id == "face" && a.Choices.Count == 1);
        Assert.Contains(def.VariantAxes!, a => a.Id == "brow" && a.Choices.Count == 1);
        Assert.Contains(def.VariantAxes!, a => a.Id == "mouth" && a.Choices.Count == 1);
        Assert.True(def.Metadata!.ContainsKey("batch_dedup_key"));

        // Zero overlays returns failure so Studio falls back to single image import.
        var lonelyCtx = new OperationContext { CompanionResolver = new MapCompanionResolver(new() { ["chr_z2a0800.png"] = files["chr_z2a0800.png"] }) };
        Assert.False((await reader.ReadAsync("chr_z2a0800.png", bodySrc, lonelyCtx)).IsSuccess);
    }

    [Fact]
    public async Task ArtemisExlistReaderParsesMultipleCharacters()
    {
        const string tbl = """
            exfgtable = {
                fg = {
                    size = { "no", "z2" },
                    {
                        path = ":fg/abc/",
                        head = "abc_",
                        fuku = { "02", "05" },
                        pose = { { "a", "0", 10 } },
                        face = { a = { "a0001", "a0002" } },
                    },
                    {
                        path = ":fg/def/",
                        head = "def_",
                        fuku = { "02" },
                        pose = { { "a", "0", 10 } },
                        face = { a = { "a0001" } },
                    },
                },
            }
            """;
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["image/fg/abc/z2/abc_z2a0200.png"] = PosPng(400, 1000, 100, 10),
            ["image/fg/abc/z2/abc_z2a0500.png"] = PosPng(400, 1000, 100, 10),
            ["image/fg/abc/z2/a0001.png"] = PosPng(100, 80, 250, 150),
            ["image/fg/abc/z2/a0002.png"] = PosPng(100, 80, 250, 150),
            ["image/fg/def/z2/def_z2a020.png"] = PosPng(400, 1000, 100, 10),
            ["image/fg/def/z2/a0001.png"] = PosPng(100, 80, 250, 150),
        };
        var ctx = new OperationContext { CompanionResolver = new MapCompanionResolver(files) };
        var reader = new ArtemisExlistMetadataReader();
        using var src = new MemoryBinarySource(Encoding.UTF8.GetBytes(tbl));
        Assert.True(reader.Probe("system/table/exlist.tbl", src, Default.Limits).IsMatch);
        var defs = (await reader.ReadAsync("system/table/exlist.tbl", src, ctx)).Value;
        Assert.Equal(2, defs.Count);
        var def = defs[0];
        Assert.Equal("abc", def.Name);
        Assert.Equal(4, def.Layers.Count);
        Assert.Equal(2, def.VariantAxes![0].Choices.Count);
        Assert.Equal(2, def.VariantAxes![1].Choices.Count);
        Assert.Equal("def", defs[1].Name);
        Assert.Equal(2, defs[1].Layers.Count);
    }

    [Fact]
    public async Task KirikiriKagexSinfoDummyBaseSuffixAndStandWork()
    {
        const string coord = "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\n" +
                             "0\tbody\t0\t0\t200\t400\t1\n" +
                             "0\thand_open\t20\t20\t50\t50\t2\n" +
                             "0\thand_blink\t20\t20\t50\t50\t3\n" +
                             "0\tface_normal\t40\t40\t80\t60\t4\n" +
                             "0\tface_smile\t40\t40\t80\t60\t5\n";
        const string sinfo = "facegroup\tF_\nfacegroup\tH_\n" +
                             "fgname\tF_normal\tface_normal\n" +
                             "fgname\tF_smile\tface_smile\n" +
                             "fgname\tH_open\thand_open\teye2\n" +
                             "fgname\tH_open\thand_blink\teye0\n" +
                             "fgalias\tnormal\tF_normal\tH_open\n" +
                             "fgalias\tsmile\tF_smile\tH_open\n";
        const string stand = "const list = %[ poses => %[ front => %[ filename => \"heroA\" ] ] ];";

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hero/heroA_l.txt"] = Encoding.UTF8.GetBytes(coord),
            ["info/heroA.sinfo"] = Encoding.UTF8.GetBytes(sinfo),
        };
        var ctx = new OperationContext { CompanionResolver = new MapCompanionResolver(files) };
        var fgReader = new KrkrFgimageMetadataReader();

        // _l suffix + info/<stem>.sinfo + KAGEX fgname/fgalias + resting blink frame selection
        using (var src = new MemoryBinarySource(files["hero/heroA_l.txt"]))
        {
            var def = Assert.Single((await fgReader.ReadAsync("hero/heroA_l.txt", src, ctx)).Value);
            var faceAxis = Assert.Single(def.VariantAxes!);
            Assert.Equal("face", faceAxis.Id);
            Assert.Equal(2, faceAxis.Choices.Count);
            Assert.All(faceAxis.Choices, c => Assert.DoesNotContain("3", c.LayerIds)); // eye0 blink frame excluded
            Assert.False(def.Layers.Single(l => l.LayerId == "3").Visible);
        }

        // Direct .sinfo opening resolves companion coordinate table
        using (var sinfoSrc = new MemoryBinarySource(files["info/heroA.sinfo"]))
        {
            Assert.True(fgReader.Probe("info/heroA.sinfo", sinfoSrc, Default.Limits).IsMatch);
            var def = Assert.Single((await fgReader.ReadAsync("info/heroA.sinfo", sinfoSrc, ctx)).Value);
            Assert.Equal(5, def.Layers.Count);
            Assert.Single(def.VariantAxes!);
        }

        // .stand resolves pose filename stem (unquoted and quoted TJS keys)
        var standReader = new KrkrStandMetadataReader();
        using (var standSrc = new MemoryBinarySource(Encoding.UTF8.GetBytes(stand)))
        {
            Assert.True(standReader.Probe("hero.stand", standSrc, Default.Limits).IsMatch);
            var def = Assert.Single((await standReader.ReadAsync("hero.stand", standSrc, ctx)).Value);
            Assert.Equal("heroA", def.Metadata!["stand.file"]);
        }

        const string quotedStand = "[%[\n \"filename\"=>\"heroA\",\n \"xoffset\"=>22\n],void]";
        using (var qStandSrc = new MemoryBinarySource(Encoding.UTF8.GetBytes(quotedStand)))
        {
            Assert.True(standReader.Probe("hero_q.stand", qStandSrc, Default.Limits).IsMatch);
            var def = Assert.Single((await standReader.ReadAsync("hero_q.stand", qStandSrc, ctx)).Value);
            Assert.Equal("heroA", def.Metadata!["stand.file"]);
        }

        // dress ... base dummy no longer drops the outfit
        const string dummyCoord = "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\n" +
                                  "0\tuni\t0\t0\t100\t200\t1\n" +
                                  "0\tnorm\t10\t10\t40\t40\t2\n";
        const string dummySinfo = "dress\tuniform\tbase\tdummy\n" +
                                  "dress\tuniform\tdiff\tfront\tuni\n" +
                                  "face\tnormal\tbase\tnorm\n";
        var dummyCtx = new OperationContext
        {
            CompanionResolver = new MapCompanionResolver(new() { ["unit.sinfo"] = Encoding.UTF8.GetBytes(dummySinfo) })
        };
        using var dSrc = new MemoryBinarySource(Encoding.UTF8.GetBytes(dummyCoord));
        var dummyDef = Assert.Single((await fgReader.ReadAsync("unit.txt", dSrc, dummyCtx)).Value);
        Assert.Equal(2, dummyDef.VariantAxes!.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PsdSpriteMetadataReaderExtractsLayersGroupsUnicodeAndRlePixels(bool useRle)
    {
        byte[] psd = BuildTwoLayerPsd(useRle);
        var reader = new PsdSpriteMetadataReader();
        using var src = new MemoryBinarySource(psd);
        Assert.True(reader.Probe("sprite.psd", src, Default.Limits).IsMatch);
        var def = Assert.Single((await reader.ReadAsync("sprite.psd", src, Default)).Value);
        Assert.Equal((8, 6), (def.CanvasWidth, def.CanvasHeight));
        Assert.Equal("表情", Assert.Single(def.Groups).DisplayName);
        Assert.Equal(2, def.Layers.Count);

        var body = def.Layers[0];
        var face = def.Layers[1];
        Assert.Equal("body", body.DisplayName);
        Assert.Equal("笑", face.DisplayName);
        Assert.Equal(SpriteBlendMode.Multiply, face.BlendMode);
        Assert.Equal((2, 1), (face.OffsetX, face.OffsetY));
        Assert.NotNull(face.GroupId);

        var embedded = reader.ReadEmbeddedLayers(src, def, Default).ToDictionary(x => x.LayerId, x => x.Image);
        try
        {
            Assert.Equal((byte)200, embedded[face.LayerId].Pixels[0]);
            Assert.Equal((byte)100, embedded[face.LayerId].Pixels[1]);
            Assert.Equal((byte)50, embedded[face.LayerId].Pixels[2]);
            Assert.Equal((byte)255, embedded[face.LayerId].Pixels[3]);
        }
        finally
        {
            foreach (var img in embedded.Values) img.Dispose();
        }

        // Single-layer flat PSD must not match as sprite metadata.
        byte[] flat = BuildSingleLayerPsd();
        using var flatSrc = new MemoryBinarySource(flat);
        Assert.False(reader.Probe("flat.psd", flatSrc, Default.Limits).IsMatch);
    }

    [Fact]
    public void MultiFrameReadersRejectSingleFrameVariants()
    {
        // Single-frame S25 rejected
        byte[] s25 = new byte[64];
        "S25\0"u8.CopyTo(s25);
        BinaryPrimitives.WriteUInt32LittleEndian(s25.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(s25.AsSpan(8), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(s25.AsSpan(16), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(s25.AsSpan(20), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(s25.AsSpan(36), 44);
        using (var s = new MemoryBinarySource(s25))
            Assert.False(new ShiinaRioS25SpriteMetadataReader().Probe("bg.s25", s, Default.Limits).IsMatch);

        // Single-frame WIP rejected
        byte[] wip = new byte[32];
        "WIPF"u8.CopyTo(wip);
        BinaryPrimitives.WriteUInt16LittleEndian(wip.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wip.AsSpan(6), 24);
        using (var s = new MemoryBinarySource(wip))
            Assert.False(new AdvHdWipSpriteMetadataReader().Probe("bg.wip", s, Default.Limits).IsMatch);

        // Single-group DZI rejected
        byte[] dzi = Encoding.ASCII.GetBytes("DZI\n256,256\n1\n1,1\nt0\n");
        using (var s = new MemoryBinarySource(dzi))
            Assert.False(new MalieDziSpriteMetadataReader().Probe("bg.dzi", s, Default.Limits).IsMatch);

        // Two-group DZI matches
        byte[] dzi2 = Encoding.ASCII.GetBytes("DZI\n256,256\n2\n1,1\nt0\n1,1\nt1\n");
        using (var s = new MemoryBinarySource(dzi2))
            Assert.True(new MalieDziSpriteMetadataReader().Probe("cg.dzi", s, Default.Limits).IsMatch);
    }

    private static byte[] BuildSingleLayerPsd()
    {
        using var ms = new MemoryStream();
        void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); ms.Write(b); }
        void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); ms.Write(b); }
        ms.Write("8BPS"u8); U16(1); ms.Write(new byte[6]); U16(4); U32(4); U32(4); U16(8); U16(3);
        U32(0); U32(0);
        U32(6); U32(2); U16(1);
        return ms.ToArray();
    }

    private static byte[] BuildTwoLayerPsd(bool useRle)
    {
        using var layerInfo = new MemoryStream();
        static void WriteU16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        static void WriteI16(Stream s, short v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(b, v); s.Write(b); }
        static void WriteI32(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
        static void WriteU32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }

        static byte[] BuildExtra(string asciiName, string? unicodeName, int? lsctType)
        {
            using var ex = new MemoryStream();
            WriteU32(ex, 0); // mask
            WriteU32(ex, 0); // blending ranges
            byte[] nameBytes = Encoding.ASCII.GetBytes(asciiName);
            ex.WriteByte((byte)nameBytes.Length);
            ex.Write(nameBytes);
            int pad = (((nameBytes.Length + 1) + 3) & ~3) - (nameBytes.Length + 1);
            if (pad > 0) ex.Write(new byte[pad]);
            if (unicodeName is not null)
            {
                byte[] ub = Encoding.BigEndianUnicode.GetBytes(unicodeName);
                ex.Write("8BIMluni"u8);
                WriteU32(ex, (uint)(4 + ub.Length));
                WriteU32(ex, (uint)unicodeName.Length);
                ex.Write(ub);
                if ((ub.Length & 1) != 0) ex.WriteByte(0);
            }
            if (lsctType is int t)
            {
                ex.Write("8BIMlsct"u8);
                WriteU32(ex, 4);
                WriteI32(ex, t);
            }
            return ex.ToArray();
        }

        static byte[] Plane(int width, int height, byte fill, bool rle)
        {
            if (!rle)
            {
                byte[] raw = new byte[2 + width * height];
                raw.AsSpan(2).Fill(fill);
                return raw;
            }
            using var p = new MemoryStream();
            p.WriteByte(0);
            p.WriteByte(1); // PackBits RLE
            Span<byte> u16 = stackalloc byte[2];
            for (int y = 0; y < height; y++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(u16, 2);
                p.Write(u16);
            }
            byte hdr = width > 1 ? unchecked((byte)(-(width - 1))) : (byte)0;
            for (int y = 0; y < height; y++)
            {
                p.WriteByte(hdr);
                p.WriteByte(fill);
            }
            return p.ToArray();
        }

        // Bottom-to-top: [body], [</grp> type=3], [face], [<grp "表情"> type=1]
        WriteI16(layerInfo, 4);

        var recs = new (int T, int L, int B, int R, string Blend, byte Opacity, byte Flags, string Ascii, string? Uni, int? Div, byte[] ChData)[]
        {
            (0, 0, 6, 8, "norm", 255, 0, "body", null, null, [.. Plane(8, 6, 255, useRle), .. Plane(8, 6, 10, useRle), .. Plane(8, 6, 20, useRle), .. Plane(8, 6, 30, useRle)]),
            (0, 0, 0, 0, "norm", 255, 0, "end", null, 3, [0, 0, 0, 0, 0, 0, 0, 0]),
            (1, 2, 3, 4, "mul ", 255, 0, "face", "笑", null, [.. Plane(2, 2, 255, useRle), .. Plane(2, 2, 200, useRle), .. Plane(2, 2, 100, useRle), .. Plane(2, 2, 50, useRle)]),
            (0, 0, 0, 0, "norm", 255, 0, "grp", "表情", 1, [0, 0, 0, 0, 0, 0, 0, 0]),
        };

        foreach (var r in recs)
        {
            WriteI32(layerInfo, r.T); WriteI32(layerInfo, r.L); WriteI32(layerInfo, r.B); WriteI32(layerInfo, r.R);
            WriteU16(layerInfo, 4);
            int perCh = r.ChData.Length / 4;
            WriteI16(layerInfo, -1); WriteU32(layerInfo, (uint)perCh);
            WriteI16(layerInfo, 0); WriteU32(layerInfo, (uint)perCh);
            WriteI16(layerInfo, 1); WriteU32(layerInfo, (uint)perCh);
            WriteI16(layerInfo, 2); WriteU32(layerInfo, (uint)perCh);
            layerInfo.Write("8BIM"u8);
            layerInfo.Write(Encoding.ASCII.GetBytes(r.Blend));
            layerInfo.WriteByte(r.Opacity);
            layerInfo.WriteByte(0); // clipping
            layerInfo.WriteByte(r.Flags);
            layerInfo.WriteByte(0);
            byte[] ex = BuildExtra(r.Ascii, r.Uni, r.Div);
            WriteU32(layerInfo, (uint)ex.Length);
            layerInfo.Write(ex);
        }
        foreach (var r in recs) layerInfo.Write(r.ChData);

        byte[] infoBytes = layerInfo.ToArray();
        using var ms = new MemoryStream();
        ms.Write("8BPS"u8); WriteU16(ms, 1); ms.Write(new byte[6]); WriteU16(ms, 4);
        WriteU32(ms, 6); WriteU32(ms, 8); WriteU16(ms, 8); WriteU16(ms, 3);
        WriteU32(ms, 0); // color mode
        WriteU32(ms, 0); // image resources
        WriteU32(ms, (uint)(4 + infoBytes.Length));
        WriteU32(ms, (uint)infoBytes.Length);
        ms.Write(infoBytes);
        return ms.ToArray();
    }

    [Fact]
    public async Task FvpNvsgPairsWithCompanionBaseAndRejectsSingleFrame()
    {
        byte[] BuildHzc(ushort type, ushort w, ushort h, short ox, short oy, uint frames)
        {
            byte[] buf = new byte[12 + 32];
            "hzc1"u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)(w * h * 4 * Math.Max(1u, frames)));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), 32);
            "NVSG"u8.CopyTo(buf.AsSpan(12));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16), 0x100);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18), type);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(20), w);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(22), h);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(24), ox);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(26), oy);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32), frames);
            return buf;
        }

        byte[] baseHzc = BuildHzc(1, 200, 300, 100, 50, 1);
        byte[] faceHzc = BuildHzc(2, 80, 90, 40, 20, 3);
        var reader = new FvpNvsgSpriteMetadataReader();

        using (var baseSrc = new MemoryBinarySource(baseHzc))
            Assert.False(reader.Probe("hero_C", baseSrc, Default.Limits).IsMatch);

        var ctx = new OperationContext { CompanionResolver = new MapCompanionResolver(new() { ["hero_C"] = baseHzc }) };
        using var faceSrc = new MemoryBinarySource(faceHzc);
        Assert.True(reader.Probe("hero_C_表情", faceSrc, Default.Limits).IsMatch);
        var def = Assert.Single((await reader.ReadAsync("hero_C_表情", faceSrc, ctx)).Value);
        Assert.Equal((200, 300), (def.CanvasWidth, def.CanvasHeight));
        Assert.Equal(4, def.Layers.Count);
        Assert.Equal("hero_C", def.Layers[0].SourceRef);
        Assert.Equal((0, 0), (def.Layers[0].OffsetX, def.Layers[0].OffsetY));
        Assert.Equal((40, 20), (def.Layers[1].OffsetX, def.Layers[1].OffsetY));
        Assert.Equal(3, Assert.Single(def.VariantAxes!).Choices.Count);

        // Standalone (no companion base) falls back to multi-frame canvas.
        using var soloRes = new MemoryBinarySource(faceHzc);
        var solo = Assert.Single((await reader.ReadAsync("solo_fx", soloRes, Default)).Value);
        Assert.Equal((80, 90), (solo.CanvasWidth, solo.CanvasHeight));
        Assert.Equal(3, solo.Layers.Count);
    }

    [Fact]
    public async Task EscudeLsfParsesBlendOpacityAndStateAxes()
    {
        byte[] lsf = new byte[28 + 3 * 164];
        "LSF\0"u8.CopyTo(lsf);
        BinaryPrimitives.WriteUInt16LittleEndian(lsf.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(lsf.AsSpan(10), 3);
        BinaryPrimitives.WriteInt32LittleEndian(lsf.AsSpan(12), 1280);
        BinaryPrimitives.WriteInt32LittleEndian(lsf.AsSpan(16), 720);

        void WriteRec(int i, string name, int l, int t, int r, int b, byte state, byte idx, byte mode, byte op)
        {
            int p = 28 + i * 164;
            Encoding.ASCII.GetBytes(name).CopyTo(lsf, p);
            BinaryPrimitives.WriteInt32LittleEndian(lsf.AsSpan(p + 0x80), l);
            BinaryPrimitives.WriteInt32LittleEndian(lsf.AsSpan(p + 0x84), t);
            BinaryPrimitives.WriteInt32LittleEndian(lsf.AsSpan(p + 0x88), r);
            BinaryPrimitives.WriteInt32LittleEndian(lsf.AsSpan(p + 0x8C), b);
            lsf[p + 0x98] = state; lsf[p + 0x99] = idx; lsf[p + 0x9A] = mode; lsf[p + 0x9B] = op;
        }
        WriteRec(0, "EV_01_001", 0, 0, 1280, 720, 0, 1, 0, 255);
        WriteRec(1, "EV_01_002", 100, 50, 200, 150, 2, 1, 3, 128);
        WriteRec(2, "EV_01_003", 100, 50, 200, 150, 2, 2, 1, 255);

        var reader = new EscudeLsfSpriteMetadataReader();
        using var src = new MemoryBinarySource(lsf);
        Assert.True(reader.Probe("EV_01.lsf", src, Default.Limits).IsMatch);
        var def = Assert.Single((await reader.ReadAsync("EV_01.lsf", src, Default)).Value);
        Assert.Equal((1280, 720), (def.CanvasWidth, def.CanvasHeight));
        Assert.Equal(3, def.Layers.Count);
        Assert.Equal(SpriteBlendMode.Multiply, def.Layers[1].BlendMode);
        Assert.Equal(SpriteBlendMode.Add, def.Layers[2].BlendMode);
        Assert.InRange(def.Layers[1].Opacity, 0.49f, 0.51f);
        Assert.Equal(2, def.VariantAxes!.Count);
        Assert.Single(def.VariantAxes[0].Choices);
        Assert.Equal(3, def.VariantAxes[1].Choices.Count); // "无" + 2 variants
    }

    [Fact]
    public async Task MagesLayReadsTightBoundsScopedAxesAndEmbeddedPixels()
    {
        byte[] atlas = BuildSolidPng(64, 64, 12, 34, 56, 255);
        byte[] lay = BuildSampleMagesLay();
        var ctx = new OperationContext { CompanionResolver = new MapCompanionResolver(new() { ["CHR_A.png"] = atlas }) };
        var reader = new MagesLaySpriteMetadataReader();
        using var src = new MemoryBinarySource(lay);
        Assert.True(reader.Probe("CHR_A_.lay", src, Default.Limits).IsMatch);
        var def = Assert.Single((await reader.ReadAsync("CHR_A_.lay", src, ctx)).Value);
        Assert.Equal((1920, 1080), (def.CanvasWidth, def.CanvasHeight));
        Assert.Equal(3, def.Layers.Count);
        Assert.Equal((960, 540), (def.Layers[0].OffsetX, def.Layers[0].OffsetY));
        Assert.Equal(2, def.VariantAxes!.Count);
        Assert.Equal("face", def.VariantAxes[0].Id);
        Assert.Equal("overlay", def.VariantAxes[1].Id);
        Assert.Equal(2, def.VariantAxes[1].Choices.Count); // "闭口/默认" + overlay

        var embedded = reader.ReadEmbeddedLayers(src, def, ctx).ToDictionary(x => x.LayerId, x => x.Image);
        try
        {
            Assert.Equal(3, embedded.Count);
            var img = embedded[def.Layers[0].LayerId];
            Assert.Equal((32, 32), (img.Width, img.Height));
            Assert.Equal([12, 34, 56, 255], img.Pixels[..4]);
        }
        finally
        {
            foreach (var img in embedded.Values) img.Dispose();
        }

        // Newer .lay variant with trailing coordCount-byte flag array and 0x60xxxxxx overlay IDs.
        byte[] layV2 = BuildSampleMagesLay(overlayId: 0x60000100u, appendTailBytes: true);
        using (var srcV2 = new MemoryBinarySource(layV2))
        {
            Assert.True(reader.Probe("CHR_A_.lay", srcV2, Default.Limits).IsMatch);
            var defV2 = Assert.Single((await reader.ReadAsync("CHR_A_.lay", srcV2, ctx)).Value);
            Assert.Equal(3, defV2.Layers.Count);
            Assert.Equal(2, defV2.VariantAxes!.Count);
        }
    }

    [Fact]
    public async Task EntisLayerSetAndHotSpotAlignLayersAndGroupExpressions()
    {
        byte[] desc = Encoding.UTF8.GetBytes("#hot-spot\r\n-500,98\r\n#resolution\r\n0.\r\n");
        Assert.True(EntisEriReference.TryExtractHotSpot(desc, CancellationToken.None, out int hx, out int hy));
        Assert.Equal((-500, 98), (hx, hy));

        byte[] basePng = PngWithChunks(200, 300, ("tEXt", Encoding.Latin1.GetBytes("comment\0pos,500,-98,200,300")));
        byte[] eye1 = PngWithChunks(50, 40, ("tEXt", Encoding.Latin1.GetBytes("comment\0pos,550,-40,50,40")));
        byte[] eye2 = PngWithChunks(50, 40, ("tEXt", Encoding.Latin1.GetBytes("comment\0pos,550,-40,50,40")));
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <layer_set>
              <layer file="body.png" mask="mask.png"/>
              <layer action="eye" expr="norm" file="eye_n.png"/>
              <layer action="rel_eye" expr="norm" file="eye_n.png"/>
              <layer action="eye" expr="smile" file="eye_s.png"/>
            </layer_set>
            """;
        var ctx = new OperationContext
        {
            CompanionResolver = new MapCompanionResolver(new()
            {
                ["body.png"] = basePng,
                ["eye_n.png"] = eye1,
                ["eye_s.png"] = eye2,
            })
        };
        var reader = new EntisLayerSetMetadataReader();
        using var src = new MemoryBinarySource(Encoding.UTF8.GetBytes(xml));
        Assert.True(reader.Probe("hero.xml", src, Default.Limits).IsMatch);
        var def = Assert.Single((await reader.ReadAsync("hero.xml", src, ctx)).Value);
        Assert.Equal((200, 300), (def.CanvasWidth, def.CanvasHeight));
        Assert.Equal(4, def.Layers.Count);
        Assert.Equal((50, 58), (def.Layers[1].OffsetX, def.Layers[1].OffsetY));
        var axis = Assert.Single(def.VariantAxes!);
        Assert.Equal("face", axis.Id);
        Assert.Equal(2, axis.Choices.Count);
        Assert.Equal(2, axis.Choices[0].LayerIds.Count); // eye + rel_eye paired for "norm"
    }

    [Fact]
    public async Task QlieAbmpKaguyaFc01IkuraAndLilimReadersMatchMultiFrameAndRejectSingleFrame()
    {
        // QLIE abmp12 with 2 PNG images
        byte[] pngA = BuildSolidPng(320, 320, 255, 0, 0, 255);
        byte[] pngB = BuildSolidPng(320, 320, 0, 255, 0, 255);
        byte[] abmp = BuildTwoImageAbmp12(pngA, pngB);
        var abmpReader = new QlieAbmpSpriteMetadataReader();
        using (var src = new MemoryBinarySource(abmp))
        {
            Assert.True(abmpReader.Probe("anim.b", src, Default.Limits).IsMatch);
            var def = Assert.Single((await abmpReader.ReadAsync("anim.b", src, Default)).Value);
            Assert.Equal(2, def.Layers.Count);
            var embedded = abmpReader.ReadEmbeddedLayers(src, def, Default).ToList();
            try { Assert.Equal(2, embedded.Count); }
            finally { foreach (var (_, img) in embedded) img.Dispose(); }
        }

        // QLIE abmp12 with nested abmp12 container
        byte[] nestedChild = BuildTwoImageAbmp12(pngA, pngB);
        byte[] nestedRoot = BuildTwoImageAbmp12(nestedChild, pngA);
        using (var srcNested = new MemoryBinarySource(nestedRoot))
        {
            Assert.True(abmpReader.Probe("nested.b", srcNested, Default.Limits).IsMatch);
            var defNested = Assert.Single((await abmpReader.ReadAsync("nested.b", srcNested, Default)).Value);
            Assert.Equal(3, defNested.Layers.Count);
            var embNested = abmpReader.ReadEmbeddedLayers(srcNested, defNested, Default).ToList();
            try { Assert.Equal(3, embNested.Count); }
            finally { foreach (var (_, img) in embNested) img.Dispose(); }
        }

        // Reject single-frame PL00, PL10, MCA, TAN, ABM
        byte[] pl00 = new byte[48];
        "PL00"u8.CopyTo(pl00); BinaryPrimitives.WriteUInt16LittleEndian(pl00.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(pl00.AsSpan(14), 2); BinaryPrimitives.WriteInt32LittleEndian(pl00.AsSpan(18), 2);
        BinaryPrimitives.WriteInt32LittleEndian(pl00.AsSpan(30), 2); BinaryPrimitives.WriteInt32LittleEndian(pl00.AsSpan(34), 2);
        BinaryPrimitives.WriteInt32LittleEndian(pl00.AsSpan(38), 1);
        using (var s = new MemoryBinarySource(pl00))
            Assert.False(new KaguyaPl00SpriteMetadataReader().Probe("a.plt", s, Default.Limits).IsMatch);

        byte[] pl10 = (byte[])pl00.Clone(); "PL10"u8.CopyTo(pl10);
        using (var s = new MemoryBinarySource(pl10))
            Assert.False(new KaguyaPl10SpriteMetadataReader().Probe("a.plt", s, Default.Limits).IsMatch);

        byte[] mca = new byte[0x40]; "MCA "u8.CopyTo(mca);
        BinaryPrimitives.WriteUInt32LittleEndian(mca.AsSpan(0x10), 0x30);
        BinaryPrimitives.WriteInt32LittleEndian(mca.AsSpan(0x14), 24);
        BinaryPrimitives.WriteInt32LittleEndian(mca.AsSpan(0x20), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mca.AsSpan(0x30), 0x38);
        using (var s = new MemoryBinarySource(mca))
            Assert.False(new Fc01McaSpriteMetadataReader().Probe("a.mca", s, Default.Limits).IsMatch);

        byte[] tan = new byte[2 + 4 + 0x406 + 8];
        BinaryPrimitives.WriteUInt16LittleEndian(tan.AsSpan(0), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tan.AsSpan(6), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(tan.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(tan.AsSpan(6 + 0x404), 1);
        using (var s = new MemoryBinarySource(tan))
            Assert.False(new IkuraTanSpriteMetadataReader().Probe("a.tan", s, Default.Limits).IsMatch);

        byte[] abm = new byte[0x50];
        "BM"u8.CopyTo(abm); abm[0x1C] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(abm.AsSpan(0x12), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(abm.AsSpan(0x16), 2);
        BinaryPrimitives.WriteInt16LittleEndian(abm.AsSpan(0x3A), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(abm.AsSpan(0x42), 0x46);
        using (var s = new MemoryBinarySource(abm))
            Assert.False(new LilimAbmSpriteMetadataReader().Probe("a.abm", s, Default.Limits).IsMatch);
    }

    [Fact]
    public void QlieAbmpRejectsEmptySlotsNonImagePayloadsAndUiWidgets()
    {
        var spriteReader = new QlieAbmpSpriteMetadataReader();
        var archiveFormat = new QlieAbmpArchiveFormat();

        byte[] largeA = BuildSolidPng(320, 320, 255, 0, 0, 255);
        byte[] largeB = BuildSolidPng(800, 600, 0, 255, 0, 255);

        // 1 valid image + 1 empty placeholder slot: not sprite metadata, still readable as archive.
        byte[] emptySlot = BuildTwoImageAbmp12(largeA, []);
        using (var s = new MemoryBinarySource(emptySlot))
        {
            Assert.False(spriteReader.Probe("scene.b", s, Default.Limits).IsMatch);
            Assert.True(archiveFormat.Probe("scene.b", s, Default.Limits).IsMatch);
        }

        // 1 valid image + 1 non-image payload (e.g., movie header bytes).
        byte[] nonImagePayload = Encoding.ASCII.GetBytes("IMOAVI\0\0payload-bytes");
        byte[] mixedMedia = BuildTwoImageAbmp12(largeA, nonImagePayload);
        using (var s = new MemoryBinarySource(mixedMedia))
        {
            Assert.False(spriteReader.Probe("effect.b", s, Default.Limits).IsMatch);
            Assert.True(archiveFormat.Probe("effect.b", s, Default.Limits).IsMatch);
        }

        // Small UI-sized PNG pairs under neutral filenames.
        byte[] smallPanel = BuildTwoImageAbmp12(
            BuildSolidPng(134, 50, 10, 20, 30, 255),
            BuildSolidPng(134, 50, 40, 50, 60, 255));
        using (var s = new MemoryBinarySource(smallPanel))
        {
            Assert.False(spriteReader.Probe("panel.b", s, Default.Limits).IsMatch);
            Assert.True(archiveFormat.Probe("panel.b", s, Default.Limits).IsMatch);
        }

        byte[] wideStrip = BuildTwoImageAbmp12(
            BuildSolidPng(1266, 248, 10, 20, 30, 255),
            BuildSolidPng(1266, 248, 40, 50, 60, 255));
        using (var s = new MemoryBinarySource(wideStrip))
        {
            Assert.False(spriteReader.Probe("strip.b", s, Default.Limits).IsMatch);
            Assert.True(archiveFormat.Probe("strip.b", s, Default.Limits).IsMatch);
        }

        // Large PNG pairs under explicit UI widget names.
        byte[] largePair = BuildTwoImageAbmp12(largeB, largeB);
        using (var s = new MemoryBinarySource(largePair))
        {
            foreach (string uiPath in new[]
            {
                "script/config/button_page.b",
                "button_page.b",
                "avg/window/windowframe_full.b",
                "script/config/hscroll_bar.b",
                "script/customconfig/img/scrollbar.b",
            })
            {
                Assert.False(spriteReader.Probe(uiPath, s, Default.Limits).IsMatch);
            }

            // Genuine scene/transition containers remain matched.
            Assert.True(spriteReader.Probe("misc/fade_inscroll.b", s, Default.Limits).IsMatch);
            Assert.True(spriteReader.Probe("script/endroll/ed_demo.b", s, Default.Limits).IsMatch);
        }
    }

    [Fact]
    public async Task BgiBaseSpriteMetadataReaderPairsSameCanvasOverlaysAndRejectsMismatches()
    {
        static byte[] MakeCbgHeader(int width, int height, int depth, ushort version = 1)
        {
            byte[] buf = new byte[64];
            "CompressedBG___\0"u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), (ushort)height);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(20, 2), (ushort)depth);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(46, 2), version);
            return buf;
        }

        static byte[] MakeRawBgiBitmap(int width, int height, int depth)
        {
            byte[] buf = new byte[16 + width * height * (depth / 8)];
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), (ushort)height);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)depth);
            return buf;
        }

        var reader = new BgiBaseSpriteMetadataReader();

        // Probe filters: valid base stems pass; overlays, small images, and UI stems are rejected.
        using (var raw256 = new MemoryBinarySource(MakeRawBgiBitmap(256, 256, 32)))
        {
            Assert.True(reader.Probe("hero01A_base", raw256, Default.Limits).IsMatch);
            Assert.True(reader.Probe("hero01A_BASE", raw256, Default.Limits).IsMatch);
            Assert.False(reader.Probe("hero01A_001", raw256, Default.Limits).IsMatch);
            Assert.False(reader.Probe("SGCnfg_base", raw256, Default.Limits).IsMatch);
            Assert.False(reader.Probe("ui_button_base", raw256, Default.Limits).IsMatch);
            // Respects reduced MaxProbeBytes.
            Assert.False(reader.Probe("hero01A_base", raw256, Default.Limits with { MaxProbeBytes = 8 }).IsMatch);
        }
        using (var small = new MemoryBinarySource(MakeCbgHeader(128, 128, 32)))
            Assert.False(reader.Probe("hero01A_base", small, Default.Limits).IsMatch);
        using (var cbg = new MemoryBinarySource(MakeCbgHeader(256, 256, 32)))
            Assert.False(reader.Probe("hero01A_base", cbg, Default.Limits with { MaxProbeBytes = 32 }).IsMatch);

        // Case 1: Separated _base + same-canvas overlays (excludes mismatched size and other prefix).
        var case1Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hero01A_base"] = MakeCbgHeader(256, 256, 32),
            ["hero01A_001"] = MakeRawBgiBitmap(256, 256, 32),
            ["hero01A_001a"] = MakeCbgHeader(256, 256, 32),
            ["hero01A_504a"] = MakeCbgHeader(256, 256, 32),
            ["hero01A_504a_small"] = MakeCbgHeader(128, 128, 32),
            ["hero01B_base"] = MakeCbgHeader(256, 256, 32),
            ["hero01B_001"] = MakeCbgHeader(256, 256, 32),
        };
        var ctx1 = Default.WithCompanionResolver(new MapCompanionResolver(case1Files));
        using (var baseSrc = new MemoryBinarySource(case1Files["hero01A_base"]))
        {
            var def = Assert.Single((await reader.ReadAsync("hero01A_base", baseSrc, ctx1)).Value);
            Assert.Equal("hero01A", def.Name);
            Assert.Equal((256, 256), (def.CanvasWidth, def.CanvasHeight));
            Assert.Equal(4, def.Layers.Count);
            Assert.Equal("base", def.Layers[0].LayerId);
            Assert.Equal(0, def.Layers[0].ZIndex);
            Assert.Equal(0, def.Layers[0].SubImageIndex);
            Assert.True(def.Layers[0].Visible);
            Assert.Equal(["hero01A_001", "hero01A_001a", "hero01A_504a"],
                def.Layers.Skip(1).Select(l => l.DisplayName).ToArray());

            var axis = Assert.Single(def.VariantAxes!);
            Assert.Equal("face", axis.Id);
            Assert.Equal(3, axis.Choices.Count);
            Assert.All(axis.Choices, c =>
            {
                Assert.Equal(2, c.LayerIds.Count);
                Assert.Equal("base", c.LayerIds[0]);
            });

            // Even if all layers are hidden first, batch plan yields 3 combinations with base + overlay active.
            var hidden = def with { Layers = def.Layers.Select(l => l with { Visible = false }).ToArray() };
            var plan = GalForge.Studio.BatchSpriteExporter.BuildPlan(hidden, "{name}_{index:D4}.png", Default.Limits, inferGroups: true);
            Assert.Equal(3, plan.TotalCombinations);
            var inspector = GalForge.Studio.SpriteVariantInspector.Inspect(hidden, inferGroups: true);
            foreach (var opt in Assert.Single(inspector.Axes).Options)
            {
                var active = GalForge.Studio.SpriteVariantInspector.ResolveActiveManagedLayers(
                    inspector, new Dictionary<string, string> { ["face"] = opt.Key });
                Assert.Contains("base", active);
                Assert.Equal(2, active.Count);
            }
        }

        // Case 2: Digit-joined <prefix><digit>base excludes animation strips, timing files, and longer digit prefix.
        var case2Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["st_01_d_1base"] = MakeCbgHeader(256, 256, 32),
            ["st_01_d_1a01"] = MakeCbgHeader(256, 256, 32),
            ["st_01_d_1a02"] = MakeCbgHeader(256, 256, 32),
            ["st_01_d_1a01_"] = MakeCbgHeader(512, 64, 32),
            ["st_01_d_1a01_+"] = [1, 2, 3, 4],
            ["st_01_d_10a01"] = MakeCbgHeader(256, 256, 32),
        };
        var ctx2 = Default.WithCompanionResolver(new MapCompanionResolver(case2Files));
        using (var baseSrc2 = new MemoryBinarySource(case2Files["st_01_d_1base"]))
        {
            var def2 = Assert.Single((await reader.ReadAsync("st_01_d_1base", baseSrc2, ctx2)).Value);
            Assert.Equal(["st_01_d_1a01", "st_01_d_1a02"],
                def2.Layers.Skip(1).Select(l => l.DisplayName).ToArray());
            Assert.Equal(2, Assert.Single(def2.VariantAxes!).Choices.Count);
        }

        // Case 3: Standalone base with only mismatched-size siblings fails ReadAsync for graceful single-image fallback.
        var case3Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["end_c_base"] = MakeCbgHeader(256, 256, 32),
            ["end_c_1"] = MakeCbgHeader(320, 240, 32),
        };
        var ctx3 = Default.WithCompanionResolver(new MapCompanionResolver(case3Files));
        using (var baseSrc3 = new MemoryBinarySource(case3Files["end_c_base"]))
        {
            var res3 = await reader.ReadAsync("end_c_base", baseSrc3, ctx3);
            Assert.False(res3.IsSuccess);
        }

        // Case 4: Overlays located past sibling index 1,024 are still discovered cleanly.
        var case4Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 1200; i++)
            case4Files[$"aaa_{i:D4}"] = [0];
        case4Files["late01A_base"] = MakeCbgHeader(256, 256, 32);
        case4Files["late01A_001"] = MakeCbgHeader(256, 256, 32);
        var ctx4 = Default.WithCompanionResolver(new MapCompanionResolver(case4Files));
        using (var baseSrc4 = new MemoryBinarySource(case4Files["late01A_base"]))
        {
            var def4 = Assert.Single((await reader.ReadAsync("late01A_base", baseSrc4, ctx4)).Value);
            Assert.Equal(["late01A_001"], def4.Layers.Skip(1).Select(l => l.DisplayName).ToArray());
            Assert.Single(Assert.Single(def4.VariantAxes!).Choices);
        }
    }

    private static byte[] BuildSolidPng(int w, int h, byte r, byte g, byte b, byte a)
    {
        using var bmp = new SkiaSharp.SKBitmap(w, h, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul);
        bmp.Erase(new SkiaSharp.SKColor(r, g, b, a));
        using var enc = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return enc.ToArray();
    }

    private static byte[] BuildSampleMagesLay(uint overlayId = 0x40000100u, bool appendTailBytes = false)
    {
        using var ms = new MemoryStream();
        void I32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); ms.Write(b); }
        void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); ms.Write(b); }
        void F32(float v) => I32(BitConverter.SingleToInt32Bits(v));
        I32(3); I32(3);
        U32(0x00000001u); I32(0); I32(1);
        U32(0x20000001u); I32(1); I32(1);
        U32(overlayId); I32(2); I32(1);
        // tx=-1 -> dx0=960, ty=-1 -> dy0=540, sx=1 -> sx0=0, sy=1 -> sy0=0
        for (int i = 0; i < 3; i++) { F32(-1f); F32(-1f); F32(1f); F32(1f); }
        if (appendTailBytes) ms.Write(new byte[3]);
        return ms.ToArray();
    }

    private static byte[] BuildTwoImageAbmp12(byte[] pngA, byte[] pngB)
    {
        using var ms = new MemoryStream();
        byte[] tag = new byte[16];
        void WriteTag(string text) { Array.Clear(tag); Encoding.ASCII.GetBytes(text).CopyTo(tag, 0); ms.Write(tag); }
        void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); ms.Write(b); }
        void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); ms.Write(b); }
        WriteTag("abmp12");
        WriteTag("abimage10");
        ms.WriteByte(2);
        foreach (var (name, data) in new[] { ("layerA", pngA), ("layerB", pngB) })
        {
            WriteTag("abimgdat10");
            byte[] nb = Encoding.ASCII.GetBytes(name);
            U16((ushort)nb.Length);
            ms.Write(nb);
            ms.WriteByte(0);
            U32((uint)data.Length);
            ms.Write(data);
        }
        return ms.ToArray();
    }
}
