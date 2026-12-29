using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class AdditionalClassicTests
{
    private static readonly List<IArchiveFormat> Archives = [];
    private static readonly List<IImageDecoder> Images = [];
    private static readonly List<IAudioDecoder> Audio = [];

    static AdditionalClassicTests() =>
        ClassicEngineRegistration.Register(Archives.Add, Images.Add, _ => { }, Audio.Add);

    private static byte[] Buffer(int size, params (int Position, object Value)[] fields)
    {
        byte[] data = new byte[size];
        foreach (var (p, value) in fields)
        {
            byte[] raw = value switch
            {
                string text => Encoding.ASCII.GetBytes(text),
                int n => I(n),
                long n => L(n),
                short n => BitConverter.GetBytes(n),
                byte b => [b],
                byte[] bytes => bytes,
                _ => throw new ArgumentException()
            };
            raw.CopyTo(data, p);
        }
        return data;
    }

    private static async Task<byte[]> Extract(string id, string name, byte[] input, string expected, OperationContext? context = null)
    {
        using var source = new MemoryBinarySource(input);
        var format = Archives.FirstOrDefault(a => a.Probe(name, source, Default.Limits).IsMatch);
        Assert.Equal("archive." + id, format?.FormatId);
        var opened = await format!.OpenAsync(name, source, context ?? Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        var entry = Assert.Single(entries);
        Assert.Equal(expected, entry.NormalizedPath);
        var result = await session.OpenEntrySourceAsync(entry.Id, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var file = result.Value;
        return await file.ReadAllBytesBoundedAsync(100000);
    }

    [Theory]
    [InlineData("succubus.arc1", ".arc")]
    [InlineData("microvision.gsd", ".gsd", "00000.wav")]
    [InlineData("tanaka.arc0", ".arc")]
    [InlineData("tanaka.wvx", ".wrc")]
    [InlineData("tail.pkg", ".pkg", "a#0000")]
    [InlineData("entexec.cab", ".cab")]
    [InlineData("ipac.ipac", ".ipac")]
    [InlineData("softwarehouseparsley.pac", ".pac")]
    [InlineData("taskforce.dat", ".dat")]
    [InlineData("cdpa.pack", "")]
    [InlineData("ucom.uk", "")]
    [InlineData("advsys.fpk", ".fpk")]
    [InlineData("kaas.pb", ".pb", "0000")]
    [InlineData("valkyria.am2", ".am2", "a#0000.mg2")]
    [InlineData("ankh.dat", ".dat")]
    [InlineData("winters.dat", ".dat")]
    [InlineData("winters.cfp", ".cfp")]
    [InlineData("winters.ifp", ".ifp", "a#00000.png")]
    [InlineData("winters.ifx", ".ifx", "a#00000")]
    [InlineData("antique.dat", ".dat")]
    [InlineData("abel.fpk", ".fpk")]
    [InlineData("eternity.glnk", ".glk")]
    [InlineData("otemoto.tlz", ".tlz")]
    [InlineData("elf.vsd", ".vsd", "a.mpg")]
    [InlineData("elf.vol", ".vol", "a#0000")]
    [InlineData("triangle.dat", ".dat")]
    [InlineData("triangle.sud", ".sud", "00000.ogg")]
    [InlineData("irrlicht.pack", ".pack")]
    [InlineData("seraphim.mc", ".mc", "a#0000.cb")]
    [InlineData("carriere.arc", ".arc")]
    [InlineData("hcsystem.pak", ".pak")]
    [InlineData("oneup.arc", ".arc")]
    [InlineData("sysd.dpk", ".dpk")]
    [InlineData("ego.dat0", ".dat")]
    [InlineData("ego.dat1", ".dat")]
    [InlineData("kitsunemimi.pak", ".pak")]
    public async Task ArchiveRoundTrip(string id, string ext, string path = "x.bin")
    {
        byte[] header = id switch
        {
            "succubus.arc1" => Buffer(40, (0, "ARC1"), (4, 1), (8, 16), (16, path), (32, 4), (36, 40)),
            "microvision.gsd" => Buffer(84, (0, "GSD"), (8, 84), (28, 1), (56, 4)),
            "tanaka.arc0" => Buffer(48, (0, "TFA0"), (4, 52), (8, 1), (16, 48), (20, 4), (28, path)),
            "tanaka.wvx" => Buffer(48, (0, "WVX0"), (4, 52), (8, 1), (16, path), (44, 48)),
            "tail.pkg" => Buffer(16, (0, "PKG "), (4, 1), (8, 16), (12, 4)),
            "entexec.cab" => Buffer(280, (0, "PackDat3"), (8, 1), (12, path), (268, 280), (272, 4), (276, 4)),
            "ipac.ipac" => Buffer(52, (0, "IPAC"), (4, 1), (8, path), (44, 52), (48, 4)),
            "softwarehouseparsley.pac" => Buffer(48, (0, "PAC0"), (4, 1), (8, path), (40, 48), (44, 4)),
            "taskforce.dat" => Buffer(280, (0, "tskforce"), (8, 1), (12, path), (268, 280), (272, 4), (276, 4)),
            "cdpa.pack" => Buffer(48, (0, "PACK"), (4, 1), (8, path), (40, 4), (44, 48)),
            "ucom.uk" => Buffer(28, (0, "UK"), (2, (short)1), (4, path), (20, 28), (24, 4)),
            "advsys.fpk" => Buffer(48, (0, "MFWY"), (4, 1), (8, 48), (16, path), (40, 4), (44, 48)),
            "kaas.pb" => Buffer(24, (0, 1), (16, 24), (20, 4)),
            "valkyria.am2" => Buffer(24, (0, 12), (4, 1), (16, 4)),
            "ankh.dat" => Buffer(24, (0, 1), (4, path), (16, 4), (20, 24)),
            "winters.dat" => Buffer(38, (0, "CAPYBARA DAT 001"), (16, 32), (20, 6), (24, 38), (28, 4), (32, path + "\n")),
            "winters.cfp" => Buffer(50, (0, "CAPYBARA DAT 002"), (20, 44), (24, 6), (32, 50), (36, 4), (44, path + "\n")),
            "winters.ifp" => Buffer(48, (0, "IAGS_IFP_01     "), (16, 1), (24, 32), (32, 12), (36, 48), (40, 4)),
            "winters.ifx" => Buffer(65536, (0, 101), (32, 1), (36, 65536), (40, 4)),
            "antique.dat" => Buffer(42, (0, "ACHV"), (12, 1), (16, 6), (20, 42), (24, 4), (36, path)),
            "abel.fpk" => Buffer(26, (0, "FPK"), (4, 1), (8, 6), (12, 26), (16, 4), (20, path)),
            "eternity.glnk" => Buffer(36, (0, "GLNK"), (4, (short)110), (6, 1), (10, 18), (14, 18), (18, (byte)5), (19, path), (24, 36), (28, 4)),
            "otemoto.tlz" => Buffer(37, (0, "TLZ1"), (4, 16), (12, 1), (16, 4), (20, 4), (24, 37), (28, 5), (32, path)),
            "elf.vsd" => Buffer(10, (0, "VSD1"), (4, 2)),
            "elf.vol" => Buffer(16, (0, 16), (4, 20)),
            "triangle.dat" => Buffer(38, (0, 2), (4, 38), (8, path), (21, 42)),
            "triangle.sud" => I(4),
            "irrlicht.pack" => Buffer(266, (0, path), (261, 4)),
            "seraphim.mc" => Buffer(24, (4, "MC"), (8, 1), (16, 8), (20, 4)),
            "carriere.arc" => Buffer(284, (0, unchecked((int)0x8f949b87)), (4, unchecked((int)0x869e919a)), (8, 1), (12, path), (272, 284), (276, 4), (280, 4)),
            "hcsystem.pak" => Buffer(56, (0, "PACK"), (4, 1), (12, path), (44, 4), (52, 56)),
            "oneup.arc" => Buffer(30, (0, "\0ARC"), (4, 30), (8, 1), (12, 10), (16, Encoding.Unicode.GetBytes(path)), (26, 4)),
            "sysd.dpk" => Buffer(28, (0, "PA"), (2, (short)1), (4, 32), (8, path), (24, 4)),
            "ego.dat0" => Buffer(22, (0, 18), (4, 18), (8, 22), (12, 4), (16, path)),
            "ego.dat1" => Buffer(26, (0, 22), (4, 22), (12, 26), (16, 4), (20, path)),
            "kitsunemimi.pak" => Buffer(30, (0, "FOXPAK00"), (8, 1), (13, 30), (17, 4), (21, 5), (25, path)),
            _ => throw new ArgumentException(id)
        };
        byte[] payload = "OggS"u8.ToArray();
        Assert.Equal(payload, await Extract(id, "a" + ext, [.. header, .. payload], path));
        if (id is "elf.vsd" or "tanaka.wvx") return;
        using var truncated = new MemoryBinarySource((byte[])[.. header, 1, 2, 3]);
        var format = Archives.Single(a => a.FormatId == "archive." + id);
        var result = await format.OpenAsync("a" + ext, truncated, Default);
        Assert.False(result.IsSuccess, id);
    }

    [Fact]
    public async Task ArchivesWithFooterTables()
    {
        byte[] body = [1, 2, 3, 4];
        var fa = Buffer(64, (0, "FA2"), (8, 32), (12, 1), (16, body), (32, "a"), (56, 4), (60, 4));
        Assert.Equal(body, await Extract("foster.fa2", "x.fa2", fa, "a"));
        var myk = Buffer(36, (0, "MYK00\u001a"), (8, (short)1), (10, 20), (16, body), (20, "a"), (32, 4));
        Assert.Equal(body, await Extract("cherry.dat", "x.dat", myk, "a"));
        var cdt = Buffer(48, (0, body), (4, "a"), (20, 4), (24, 4), (36, "RK1"), (40, 1), (44, 4));
        Assert.Equal(body, await Extract("nejii.cdt", "x.cdt", cdt, "a"));
        var arc = Buffer(44, (0, "@ARCH000"), (8, body), (12, 1), (16, (byte)1), (17, "a"), (18, 8L), (26, 4L), (36, 12L));
        Assert.Equal(body, await Extract("edoire.arc", "x.arc", arc, "a"));
    }

    [Fact]
    public async Task CompressedEntriesAndIafFrames()
    {
        byte[] ipac = Buffer(64, (0, "IPAC"), (4, 1), (8, "x"), (44, 52), (48, 12), (52, "IEL1"), (56, 3), (60, (byte)7), (61, "abc"));
        Assert.Equal("abc"u8.ToArray(), await Extract("ipac.ipac", "a.ipac", ipac, "x"));
        byte[] z = Z("abc"u8.ToArray());
        var mf = Buffer(44 + z.Length, (0, new byte[] {119,119,119,119,73,135,71,18}), (28, 1), (32, (short)1), (34, (short)'x'), (40, z.Length), (44, z));
        Assert.Equal("abc"u8.ToArray(), await Extract("clickteam.mfs", "a.exe", mf, "x"));
        using var iaf = new MemoryBinarySource(Buffer(52, (1, 1), (27, 1)));
        var opened = await Archives.Single(a => a.FormatId == "archive.triangle.iaf").OpenAsync("a.iaf", iaf, Default);
        Assert.True(opened.IsSuccess);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        Assert.Equal(2, entries.Count);
    }

    private static async Task<byte[]> PixelsOf(string id, string ext, byte[] data, OperationContext? context = null)
    {
        using var source = new MemoryBinarySource(data);
        string name = "test." + ext;
        var decoder = Images.FirstOrDefault(d => d.Probe(name, source, Default.Limits).IsMatch);
        Assert.Equal("image." + id, decoder?.FormatId);
        var result = await decoder!.DecodeAsync(name, source, context ?? Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        return Assert.Single(set.Images).Pixels.ToArray();
    }

    [Theory]
    [InlineData("risa.syg", "syg")]
    [InlineData("carriere.cgd", "cgd")]
    [InlineData("hcsystem.opf", "opf")]
    [InlineData("ego.ant", "ant")]
    [InlineData("strikes.lag", "lag")]
    [InlineData("emic.mwp", "mwp")]
    [InlineData("gamesystem.texb", "texb")]
    [InlineData("softwarehouseparsley.pcg", "pcg")]
    [InlineData("elf.rmt", "rmt")]
    [InlineData("tamasoft.sur", "sur")]
    [InlineData("tamasoft.btn", "btn")]
    public async Task AlphaIsStraight(string id, string ext)
    {
        byte[] bgra = [3, 2, 1, 77];
        byte[] sur = Buffer(37, (0, "ESUR"), (8, 1), (12, 1), (32, (byte)15), (33, bgra));
        byte[] input = ext switch
        {
            "syg" => Buffer(36, (0, "$SYG"), (16, 1), (20, 1), (28, 3), (32, bgra)),
            "cgd" => Buffer(24, (0, "cgd"), (12, 1), (16, 1), (20, bgra)),
            "opf" => Buffer(36, (0, "OPF "), (4, 1), (8, 1), (12, 32), (16, 4), (20, 32), (24, 4), (32, bgra)),
            "ant" => Buffer(28, (0, "ANTI"), (12, 1), (16, 1), (24, new byte[] {77, 3, 2, 1})),
            "lag" => Buffer(44, (0, 0x414c1001), (4, new byte[] {0,1,0,1,0,4,56}), (23, (byte)8), (35, (byte)8), (38, (byte)4), (40, new byte[] {1,2,3,77})),
            "mwp" => Buffer(16, (0, "MWP\u0010"), (4, 1), (8, 1), (12, bgra)),
            "pcg" => Buffer(24, (0, "PCG0"), (12, 1), (16, 1), (20, bgra)),
            "texb" => [..I(1), ..I(1), ..bgra],
            "rmt" => Buffer(25, (0, "RMT "), (12, 1), (16, 1), (20, (byte)15), (21, bgra)),
            "sur" => sur,
            "btn" => Buffer(52 + sur.Length, (0, "EBTN"), (4, 1), (52, sur)),
            _ => throw new ArgumentException()
        };
        Assert.Equal(new byte[] {1,2,3,77}, await PixelsOf(id, ext, input));
        var dec = Images.Single(x => x.FormatId == "image." + id);
        using var truncated = new MemoryBinarySource(input[..^1]);
        Assert.False((await dec.DecodeAsync("test." + ext, truncated, Default)).IsSuccess);
    }

    [Theory]
    [InlineData("ankh.gpd", "gpd")]
    [InlineData("ankh.msk", "msk")]
    [InlineData("gamesystem.alp", "alp")]
    [InlineData("hypatia.wbm", "wbm")]
    [InlineData("sviu.kbp", "kbp")]
    [InlineData("valkyria.mal", "mal")]
    [InlineData("sysd.dbm", "dbm")]
    public async Task TwoRowOrientation(string id, string ext)
    {
        byte[] input = ext switch
        {
            "gpd" => [.."gpd\0"u8, ..I(1), ..I(2), 63, 2,2,2,1,1,1],
            "msk" => [.."msk\0"u8, ..I(1), ..I(2), ..I(0), 3,2,1],
            "alp" => [..I(1), ..I(2), 2,1],
            "wbm" => Buffer(14, (0, "!WBM"), (4, 0x20001), (12, (short)513)),
            "kbp" => Buffer(22, (0, "KBP2"), (8, 1), (12, 2), (16, 20), (20, (short)513)),
            "mal" => Buffer(20, (0, "MICOMSK00"), (10, 0x20001), (14, new byte[] {1,0,1,1,128,2})),
            "dbm" => Buffer(39, (0, "DM"), (4, 39), (10, 0x20001), (25, 15), (29, 6), (33, new byte[] {2,2,2,1,1,1})),
            _ => throw new ArgumentException()
        };
        Assert.Equal(new byte[] {1,1,1,255,2,2,2,255}, await PixelsOf(id, ext, input));
    }

    [Theory]
    [InlineData("c24")]
    [InlineData("c25")]
    public async Task FosterSingleFrameCanBeOpenedAfterExtraction(string ext)
    {
        byte[] row = ext == "c24" ? [0, 1, 3, 2, 1] : [0xf1, 3, 2, 1, 255];
        byte[] src = Buffer(40 + row.Length, (0, ext.ToUpperInvariant()), (4, 2), (12, 20), (20, 1), (24, 1), (36, 40), (40, row));
        byte[] frame = await Extract("foster." + ext, "a." + ext, src, "a@0001." + ext);
        Assert.Equal(new byte[] {1,2,3,255}, await PixelsOf("foster." + ext, ext, frame));
    }

    [Fact]
    public async Task TechnoBrainFrameAndHighColor()
    {
        var src = Buffer(108, (0, "RIFF"), (4, 100), (8, "IPQ fmt "), (16, 36),
            (56, "anim"), (60, 8), (64, 1), (68, 72), (72, "bmp "), (76, 28), (80, 0x10001), (104, 75));
        byte[] frame = await Extract("technobrain.ipq", "a.ipq", src, "a#000.ipf");
        Assert.Equal(new byte[] {75,75,75,255}, await PixelsOf("technobrain.ipf", "ipf", frame));
        var iph = Buffer(90, (0, "RIFF"), (4, 56), (8, "IPH fmt "), (56, "bmp "), (64, 0x10001), (80, 16), (88, (short)0x7c00));
        Assert.Equal(new byte[] {255,0,0,255}, await PixelsOf("technobrain.iph", "iph", iph));
    }

    [Fact]
    public async Task WrappedBitmaps()
    {
        var bmp = Buffer(58, (0, "BM"), (2, 58), (10, 54), (14, 40), (18, 1), (22, 1), (26, 0x180001), (34, 4), (54, 0x010203));
        byte[] z = Z(bmp);
        var literal = new List<byte>(I(bmp.Length));
        foreach (var group in bmp.Chunk(8)) { literal.Add(255); literal.AddRange(group); }
        byte[] expected = [1,2,3,255];
        Assert.Equal(expected, await PixelsOf("advrun.piz", "piz", [.. I(z.Length), .. z]));
        Assert.Equal(expected, await PixelsOf("nekopunch.pbm", "pbm", [.. literal]));
    }

    [Fact]
    public async Task MaskAndSurfaceBoundaries()
    {
        byte[] surf = Buffer(39, (0, "ESUR"), (8, 2), (12, 1), (32, new byte[] {15,3,2,1,9,0xfe,0xe1}));
        Assert.Equal(new byte[] {1,2,3,9,1,2,3,9}, await PixelsOf("tamasoft.sur", "sur", surf));
        var mask = Images.Single(x => x.FormatId == "image.valkyria.mal");
        foreach (int code in new[] { 0, 2, 0x8000, 0x8002 })
        {
            using var invalid = new MemoryBinarySource(Buffer(18, (0, "MICOMSK00"), (10, 0x10001), (14, code)));
            Assert.False((await mask.DecodeAsync("a.mal", invalid, Default)).IsSuccess);
        }
    }

    [Theory]
    [InlineData("sviu.kog", "kog", 8)]
    [InlineData("microvision.ikm", "ikm", 64)]
    [InlineData("aoi.aog", "aog", 44)]
    [InlineData("aoi.aog", "aog", 56)]
    public async Task WrappedOggChecksFirstPage(string id, string ext, int start)
    {
        byte[] page = Buffer(29, (0, "OggS"), (26, (byte)1), (27, (byte)1), (28, (byte)42));
        byte[] input = start switch
        {
            8 => Buffer(37, (0, "KOGG"), (4, 8), (8, page)),
            64 => Buffer(93, (0, "IKM"), (36, 29), (64, page)),
            _ => Buffer(start + 29, (0, "AoiOgg"), (12, "Decode"), (start, page))
        };
        using var s = new MemoryBinarySource(input);
        string name = "a." + ext;
        var decoder = Audio.FirstOrDefault(x => x.Probe(name, s, Default.Limits).IsMatch);
        Assert.Equal("audio." + id, decoder?.FormatId);
        var result = await decoder!.DecodeAsync(name, s, Default);
        Assert.True(result.IsSuccess);
        Assert.Equal(page, result.Value.Data);
        using var truncated = new MemoryBinarySource(input[..^1]);
        Assert.False(decoder.Probe(name, truncated, Default.Limits).IsMatch);
    }

    [Theory]
    [InlineData("kaas.kaas", "kaas")]
    [InlineData("ankh.pcm", "pcm")]
    [InlineData("tmrhiro.tmr", "tmr")]
    [InlineData("tamasoft.esd", "esd")]
    [InlineData("bellda.pw", "pw")]
    [InlineData("technobrain.wape", "wav")]
    [InlineData("sysd.dwv", "dwv")]
    [InlineData("ipac.wst", "wst")]
    public async Task WrappedAudioPayload(string id, string ext)
    {
        byte[] pcm = [1,2,3,4];
        byte[] input = ext switch
        {
            "kaas" => Buffer(18, (0, 2), (4, 2048), (8, 8000), (12, unchecked((int)0x84be2329)), (16, new byte[] {1,128})),
            "pcm" => Buffer(26, (0, 0x10001), (4, 8000), (8, 16000), (12, 0x100002), (18, 4), (22, pcm)),
            "tmr" => Buffer(13, (0, "D"), (5, 4), (9, pcm)),
            "esd" => Buffer(36, (0, "ESD "), (8, 44100), (12, 16), (16, 2), (32, pcm)),
            "pw" => Buffer(46, (0, "PW10"), (12, "fmt "), (16, 16), (20, 0x10001), (24, 8000), (36, "data"), (40, 2), (44, new byte[] {0,255})),
            "wav" => Buffer(50, (0, "RIFF"), (4, 42), (8, "WAPEfmt "), (16, 16), (20, 0x10001), (24, 8000), (28, 8000), (32, 0x80001), (36, "data"), (40, 6), (44, 2), (48, (short)0x0201)),
            "dwv" => Buffer(32, (0, "DW"), (4, 32), (8, 0x10001), (12, 8000), (16, 16000), (20, 2), (24, 4), (28, pcm)),
            "wst" => Buffer(54, (0, "WST2"), (50, pcm)),
            _ => throw new ArgumentException()
        };
        using var s = new MemoryBinarySource(input);
        string name = "a." + ext;
        var decoder = Audio.FirstOrDefault(d => d.Probe(name, s, Default.Limits).IsMatch);
        Assert.Equal("audio." + id, decoder?.FormatId);
        var result = await decoder!.DecodeAsync(name, s, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        byte[] wav = result.Value.Data;
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(wav.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4)));
        byte[] expected = ext switch
        {
            "kaas" => [1,0,255,255],
            "pw" => [0,128,255,127],
            "wav" => [2,4],
            "wst" => [..new byte[10], ..pcm],
            _ => pcm
        };
        Assert.Equal(expected, wav[(ext == "wst" ? 78 : 44)..]);
    }

    private sealed class Companion(string path, byte[] data) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context) =>
            ValueTask.FromResult(relativePath == path ? Result<IBinarySource>.Ok(new MemoryBinarySource(data))
                : Result<IBinarySource>.Fail(DiagnosticCode.IoError, "Missing sibling"));
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePath, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>([path]);
    }

    [Theory]
    [InlineData("scoop.apg", "a.wax", "a#000.wav")]
    [InlineData("scoop.gx", "a.gx", "x")]
    [InlineData("lambda.cls", "a.cls", "x")]
    [InlineData("nekopunch.pak", "a.pak", "x")]
    [InlineData("advsys.gr2", "a.gr2", "x")]
    [InlineData("digitalworks.ps2", "a.pac", "x")]
    [InlineData("digitalworks.lzs", "a.lzs", "a.tm2")]
    [InlineData("tanaka.vpk", "a.vpk", "a_01_002.wav")]
    [InlineData("tanaka.mbf", "a.mbf", "x")]
    [InlineData("hypatia.lpk", "a.lpk", "x")]
    [InlineData("mugi.bin", "a.bin", "x")]
    [InlineData("parsley.scn", "scn.dat", "x")]
    public async Task OtherTables(string id, string file, string path)
    {
        byte[] data = id switch
        {
            "digitalworks.lzs" => "TIM2"u8.ToArray(),
            "tanaka.mbf" => [.. "BC"u8, .. I(6)],
            _ => "abc"u8.ToArray()
        };
        byte[] z = Z(data);
        byte[] src = id switch
        {
            "scoop.apg" => [1, ..I(9), ..I(12), ..data],
            "scoop.gx" => Buffer(36 + z.Length, (0, "PARROT1.0"), (10, (short)1), (12, 36), (16, (short)2), (18, 34), (22, 36), (26, z.Length), (30, 3), (34, "x"), (36, z)),
            "lambda.cls" => Buffer(95, (0, "CLS_FILELINK"), (16, 1), (24, 28), (28, "x"), (72, 92), (76, 3), (92, data)),
            "nekopunch.pak" => Buffer(96, (0, "PACK"), (4, 1), (8, 1), (16, "x"), (80, 3), (84, 4), (88, 92), (92, (byte)7), (93, data)),
            "advsys.gr2" => Buffer(48, (0, "PACK"), (4, 1), (8, 40), (16, "x"), (32, 8), (36, 40), (40, "LL5"), (44, (byte)253), (45, data)),
            "digitalworks.ps2" => Buffer(87, (0, "PAC"), (4, 20), (8, 1), (12, 84), (16, 3), (20, "x"), (84, data)),
            "digitalworks.lzs" => [.."LZS\0"u8, ..I(4), 15, ..data],
            "tanaka.vpk" => Buffer(51, (0, "VPK0"), (4, 35), (8, 1), (12, 16), (32, "a"), (34, (short)1), (36, 2), (40, 48), (44, 3), (48, data)),
            "tanaka.mbf" => Buffer(41, (0, "MBF1"), (4, 2), (8, 35), (32, (short)3), (34, "x"), (35, data)),
            "hypatia.lpk" => Buffer(0x2803, (0, "x"), (0x2004, 3), (0x2800, data)),
            "mugi.bin" => Buffer(0xc003, (0, "x"), (0x8000, 0xc000), (0x8004, 0xc003), (0xa000, 3), (0xc000, data)),
            "parsley.scn" => Buffer(0x1403, (0, "x"), (36, 3), (0x1400, data)),
            _ => throw new ArgumentException()
        };
        Assert.Equal(data, await Extract(id, file, src, path));
    }

    [Theory]
    [InlineData("digitalworks.pac", "pac", "hed", "x")]
    [InlineData("psp.qpk", "qpk", "qpi", "a#00000")]
    [InlineData("slg.spd", "spd", "spl", "x")]
    public async Task CompanionIndexes(string id, string ext, string indexExt, string path)
    {
        byte[] data = [5,6,7];
        byte[] z = Z(data);
        byte[] source = ext switch
        {
            "qpk" => Buffer(28 + z.Length, (0, "QPK"), (16, "CZL"), (20, z.Length), (28, z)),
            _ => Buffer(19, (0, ext == "pac" ? "PPAC-PAC" : "SFP"), (16, data))
        };
        byte[] index = ext switch
        {
            "qpk" => Buffer(36, (0, "QPI"), (4, 1), (28, 16), (32, 0x40000003)),
            "spd" => Buffer(50, (0, "SFP"), (12, 16), (32, 48), (36, 3), (40, 1), (48, "x")),
            _ => Buffer(48, (0, "PPAC-HED"), (16, "x"), (36, 3))
        };
        string file = "a." + ext;
        var context = new OperationContext { CompanionResolver = new Companion("a." + indexExt.ToUpperInvariant(), index) };
        Assert.Equal(data, await Extract(id, file, source, path, context));
        using var s = new MemoryBinarySource(source);
        var archive = Archives.Single(x => x.FormatId == "archive." + id);
        Assert.Equal(DiagnosticCode.MissingCompanion, (await archive.OpenAsync(file, s, Default)).Error?.Code);
    }

    [Fact]
    public async Task CompanionPalettesAndInlineAlpha()
    {
        byte[] palette = Buffer(768, (6, new byte[] {3,5,7}));
        var wbm = Buffer(13, (0, "!WBM"), (4, 0x10001), (12, (byte)2));
        var lsg = Buffer(21, (0, "BM"), (4, 1), (8, 8), (12, 1), (16, 1), (20, (byte)2));
        foreach (var (ext, path, input) in new[] { ("wbm", "data.act", wbm), ("lsg", "base.pal", lsg) })
        {
            var context = new OperationContext { CompanionResolver = new Companion(path, palette) };
            Assert.Equal(new byte[] {3,5,7,255}, await PixelsOf("hypatia." + ext, ext, input, context));
        }
        var lpg = Buffer(1054, (0, 1), (4, 32), (16, 1), (20, 1), (36, new byte[] {7,5,3}), (1052, (short)0x4402));
        Assert.Equal(new byte[] {3,5,7,68}, await PixelsOf("hypatia.lpg", "lpg", lpg));
    }

    [Fact]
    public async Task AdditionalRasters()
    {
        byte[] data = [7,5,3,68], z = Z(data);
        byte[] ngp = Buffer(260 + z.Length, (0, "NGP "), (18, z.Length), (22, 1), (26, 1), (30, (short)4), (256, 4), (260, z));
        byte[] ext = Buffer(260, (0, "EXT0"), (12, 1), (16, 1), (36, (byte)32), (256, data));
        Assert.Equal(new byte[] {3,5,7,68}, await PixelsOf("nags.ngp", "ngp", ngp));
        Assert.Equal(new byte[] {3,5,7,68}, await PixelsOf("frontierworks.ext", "ext", ext));
        byte[] alp = Buffer(24, (0, "ALPd"), (5, 2), (9, 1), (17, 2), (21, new byte[] {160,2,0}));
        Assert.Equal(new byte[] {127,127,127,255,127,127,127,255}, await PixelsOf("masys.alp", "alp", alp));
    }

    [Theory]
    [InlineData("g16")]
    [InlineData("g24")]
    [InlineData("g32")]
    [InlineData("gp8")]
    [InlineData("msk")]
    public async Task ElfFlipAndPadding(string ext)
    {
        byte[] header = Buffer(8, (0, 0x20001), (4, 0x20001));
        byte[] data = ext switch
        {
            "gp8" => [..header, ..Buffer(1024, (4, 0xff0000), (8, 0xff)), 3, 2, 1],
            "msk" => [..header, 3, 0, 255],
            "g16" => [..header, 255, 31,0,0,0,0,124,0,0],
            "g24" => [..header, 255, 255,0,0,0,0,0,255,0],
            _ => [..header, 255, 255,0,0,255,0,0,255,255]
        };
        byte[] expected = ext == "msk" ? [255,255,255,255,0,0,0,255] : [255,0,0,255,0,0,255,255];
        string id = ext switch { "gp8" => "elf.gp8", "msk" => "elf.msk", _ => "elf.g24" };
        Assert.Equal(expected, await PixelsOf(id, ext, data));
    }

    [Fact]
    public async Task ElfMaskIntensity()
    {
        Assert.Equal(new byte[] {127,127,127,255}, await PixelsOf("elf.msk16", "msk", [1,0,1,0,4]));
    }

    [Theory]
    [InlineData(0, 0x78213545u)]
    [InlineData(1, 0x11edc948u)]
    [InlineData(2, 0xabb8cd5fu)]
    [InlineData(3, 0xc2743152u)]
    public async Task ZawColorModesAndCrc(int mode, uint crc)
    {
        byte[] raw = mode switch { 0 => [7], 1 => [7,6,5], 2 => [7,64], _ => [7,6,5,64] };
        var z = Z(raw);
        byte[] file = Buffer(64 + z.Length, (0, "ZAW"), (4, unchecked((int)crc)), (12, mode), (16, 1), (20, 1), (64, z));
        byte[] expected = mode % 2 == 0 ? [7,7,7,255] : [7,6,5,255];
        if (mode >= 2) expected[3] = 127;
        Assert.Equal(expected, await PixelsOf("vnengine.zaw", "zaw", file));
        file[4]++;
        using var invalid = new MemoryBinarySource(file);
        Assert.False(Images.Single(x => x.FormatId == "image.vnengine.zaw").Probe("a.zaw", invalid, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task NejiiPcdWaveOutput()
    {
        var file = Buffer(48, (0, "1.wav"), (16, 0x10001), (20, 8000), (24, 16000), (28, 0x100002), (32, 12), (36, 123));
        var wave = await Extract("nejii.pcd", "a.pcd", file, "1.wav");
        Assert.Equal(56, wave.Length);
        Assert.Equal(48, BitConverter.ToInt32(wave, 4));
        Assert.Equal(file[36..], wave[44..]);
    }

    [Fact]
    public async Task RejectBadIndexAndCancelledDecode()
    {
        byte[] table = Buffer(88, (0, "PAC0"), (4, 2), (8, "x"), (40, 88), (48, "y"), (80, 89), (84, 1));
        var pac = Archives.Single(a => a.FormatId == "archive.softwarehouseparsley.pac");
        using var invalid = new MemoryBinarySource(table);
        Assert.False((await pac.OpenAsync("x.pac", invalid, Default)).IsSuccess);
        Assert.False(pac.Probe("x.pac", invalid, Default.Limits with { MaxIndexBytes = 79 }).IsMatch);
        using var source = new MemoryBinarySource(Buffer(16, (0, "TEYL"), (4, 1), (8, 1)));
        var image = Images.Single(x => x.FormatId == "image.emic.mwp");
        Assert.False(image.Probe("x.mwp", source, Default.Limits with { MaxDecodedImageBytes = 3 }).IsMatch);
        var cancelled = new OperationContext { CancellationToken = new CancellationToken(true) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => image.DecodeAsync("x.mwp", source, cancelled).AsTask());
    }

    [Theory]
    [InlineData("tanaka.bmx", "a.bmx")]
    [InlineData("abel.bin", "a.bin")]
    [InlineData("advsys.dat", "arc001.dat")]
    [InlineData("myadv.pac", "a.pac")]
    [InlineData("vnsystem.vfs", "a.vfs")]
    [InlineData("aoi.vfs", "old.vfs")]
    [InlineData("aoi.vfs", "new.vfs")]
    public async Task IndexedAndSequentialLayouts(string id, string file)
    {
        byte[] body = [65,65,65], packedName = Z([120]), packed = Z(body);
        int p = 16 + packedName.Length;
        byte[] input = id switch
        {
            "tanaka.bmx" => Buffer(51, (0, 51), (4, 1), (16, "x"), (44, 48), (48, body)),
            "abel.bin" => Buffer(41, (0, 41), (4, 1), (8, 38), (20, 24), (24, 36), (28, 38), (32, 3), (36, "x"), (38, body)),
            "advsys.dat" => Buffer(14, (0, 3), (8, (short)1), (10, "x"), (11, body)),
            "myadv.pac" => Buffer(p + 12 + packed.Length, (0, 1), (4, 1), (8, 1), (12, packedName.Length),
                (16, packedName), (p, p + 12), (p + 4, packed.Length), (p + 8, 3), (p + 12, packed)),
            // Literal 'A', two copies at distance one.
            "vnsystem.vfs" => Buffer(50, (0, "VFS File"), (8, 1), (12, 1), (16, "x"), (40, 6), (44, 3), (48, new byte[] {0x20,0xf8})),
            _ when file == "old.vfs" => Buffer(51, (0, "VF"), (2, (short)256), (4, (short)1), (6, (short)32),
                (8, 32), (12, 51), (16, "x"), (35, 48), (39, 3), (43, 3), (48, body)),
            _ => Buffer(55, (0, "VL"), (2, (short)512), (4, (short)1), (6, (short)24),
                (8, 36), (12, 55), (26, 52), (30, 3), (34, 3), (40, 2), (48, "x"), (52, body))
        };
        Assert.Equal(body, await Extract(id, file, input, "x"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultiImageEntriesAreIndependentFiles(bool cp3)
    {
        byte[] pixel = [3,2,1,123];
        byte[] container = cp3
            ? Buffer(80, (0, "CP3X"), (8, 2), (68, 1), (72, 1), (76, pixel))
            : Buffer(56, (0, "RAW\u0004"), (4, 48), (20, 1), (24, 1), (28, pixel), (44, 1), (48, 1), (52, pixel));
        string id = cp3 ? "seraphim.cp3" : "patisserie.raw", ext = cp3 ? "cp3" : "raw";
        string file = "a." + ext;
        using var source = new MemoryBinarySource(container);
        var archive = Archives.First(a => a.Probe(file, source, Default.Limits).IsMatch);
        Assert.Equal("archive." + id, archive.FormatId);
        var result = await archive.OpenAsync(file, source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var session = result.Value;
        int count = 0;
        await foreach (var entry in session.EnumerateEntriesAsync(Default))
        {
            Assert.Equal($"a#{(cp3 ? 1 : count):D4}.{ext}", entry.NormalizedPath);
            using var frame = (await session.OpenEntrySourceAsync(entry.Id, Default)).Value;
            Assert.False(archive.Probe(file, frame, Default.Limits).IsMatch);
            Assert.Equal(new byte[] {1,2,3,123}, await PixelsOf(id, ext, frame.ReadBytesAt(0, (int)frame.Length)));
            count++;
        }
        Assert.Equal(cp3 ? 1 : 2, count);
    }

    [Fact]
    public async Task TiledTextureReordersBlocksAndRetainsPaletteAlpha()
    {
        byte[] src = Buffer(16 + 131072 + 1024, (0, "TX"), (2, (short)2), (4, (short)1), (6, (byte)1),
            (16 + 65536, (byte)1), (16 + 131072 + 4, new byte[] {3,2,1,42}));
        var pixels = await PixelsOf("digitalworks.tx", "tx", src);
        Assert.Equal(new byte[] {1,2,3,42}, pixels[1024..1028]);
        Assert.Equal(0, pixels[2048]);
    }

    [Fact]
    public async Task AfBackReferenceAndGrpFlip()
    {
        var mask = Buffer(24, (0, "AMAP"), (4, 0x10004), (16, 4), (20, new byte[] {1,99,0xee,0xff}));
        var pixels = await PixelsOf("tanukisoft.af", "af", mask);
        Assert.Equal(Enumerable.Repeat(new byte[] {99,99,99,255}, 4).SelectMany(r => r).ToArray(), pixels);
        var grp = Buffer(20, (0, "GRP"), (4, -1), (8, 0x20001), (12, new byte[] {3,2,1,0,7,6,5,4}));
        Assert.Equal(new byte[] {5,6,7,4,1,2,3,0}, await PixelsOf("amaterasu.grp", "grp", grp));
    }

    [Fact]
    public async Task WpnSeparateChunksAndOddLength()
    {
        var src = Buffer(64, (0, "WBD\u001aWAV"), (8, 2), (16, 48), (20, 16), (28, 36), (32, 3),
            (36, "abc"), (48, 65537), (52, 8000), (56, 8000), (60, 0x80001));
        using var s = new MemoryBinarySource(src);
        var decoder = Audio.First(d => d.Probe("a.wpn", s, Default.Limits).IsMatch);
        Assert.Equal("audio.wildbug.wpn", decoder.FormatId);
        var wav = (await decoder.DecodeAsync("a.wpn", s, Default)).Value.Data;
        Assert.Equal(48, wav.Length);
        Assert.Equal(3, BitConverter.ToInt32(wav, 40));
        Assert.Equal("abc\0"u8.ToArray(), wav[44..]);
    }

    [Theory]
    [InlineData("agi")]
    [InlineData("fac")]
    [InlineData("txf")]
    [InlineData("tex")]
    [InlineData("tag")]
    public async Task Ps2IndexedLayouts(string ext)
    {
        byte[] pixel = [9,15,66,64];
        byte[] file = ext switch
        {
            "agi" => Buffer(113, (4, 65537), (8, 48), (14, (byte)4), (24, 65537), (28, 49), (48, (byte)8), (81, pixel)),
            "fac" => Buffer(1105, (56, 65537), (68, 1), (76, 0x100010), (80, (byte)8), (145, pixel)),
            "txf" => Buffer(1121, (48, 64), (68, 1), (72, 32), (78, (byte)0x13), (88, 65537), (96, (byte)8), (161, pixel)),
            "tex" => Buffer(1089, (0, "TEX "), (20, 1), (24, 1), (32, 64), (36, 65537), (46, (byte)0x13),
                (56, 65537), (60, 1), (64, (byte)8), (129, pixel)),
            "tag" => Buffer(240, (4, 16), (16, 0x10000002), (32, 1), (52, 16), (56, 1), (60, 0x52),
                (64, 0x30000004), (68, 160), (80, 0x10000002), (96, 1), (116, 1), (120, 1), (124, 0x52),
                (128, 0x30000001), (132, 224), (192, pixel), (224, (byte)8)),
            _ => throw new ArgumentException()
        };
        Assert.Equal(new byte[] {9,15,66,127}, await PixelsOf("artdink." + ext, ext, file));
        using var shortFile = new MemoryBinarySource(file[..^1]);
        var decoder = Images.Single(x => x.FormatId == "image.artdink." + ext);
        Assert.False(decoder.Probe("a." + ext, shortFile, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task Ps2StackedStripsAndTransferCycle()
    {
        byte[] tex = Buffer(109, (0, "TEX "), (20, 1), (24, 3), (32, 100), (36, 3),
            (46, (byte)2), (56, 65537), (60, 2), (66, (byte)1), (76, 65537));
        I(5).CopyTo(tex, 80);
        I(65537).CopyTo(tex, 96);
        new byte[] {31,0, 7,8,9, 3,2,1,128}.CopyTo(tex, 100);
        Assert.Equal(new byte[] {255,0,0,255, 7,8,9,255, 3,2,1,255}, await PixelsOf("artdink.tex", "tex", tex));
        using var loop = new MemoryBinarySource(Buffer(64, (4, 16), (16, 0x20000000), (20, 16)));
        Assert.False(Images.Single(x => x.FormatId == "image.artdink.tag").Probe("a.tag", loop, Default.Limits).IsMatch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GimBothByteOrders(bool little)
    {
        byte[] file = Buffer(80, (0, little ? "MIG." : "GIM."));
        void Word(int offset, int n) => BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(offset),
            little ? n : BinaryPrimitives.ReverseEndianness(n));
        void Short(int offset, ushort n) => BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(offset),
            little ? n : BinaryPrimitives.ReverseEndianness(n));
        Short(16, 4);
        Word(20, 64);
        Word(28, 16);
        Short(36, 2);
        Short(40, 1);
        Short(42, 1);
        Short(44, 16);
        Word(60, 32);
        Short(64, 0xf123);
        Assert.Equal(new byte[] {17,34,51,255}, await PixelsOf("psp.gim", "gim", file));
        Word(60, 48);
        using var wrong = new MemoryBinarySource(file);
        Assert.False(Images.Single(x => x.FormatId == "image.psp.gim").Probe("a.gim", wrong, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task GimSwizzledOddWidthAndNibbles()
    {
        byte[] file = Buffer(384, (0, "MIG."), (16, 4), (20, 304), (28, 16), (36, 65540),
            (40, 65569), (44, 4), (60, 32), (64, (byte)0x10), (192, (byte)1),
            (320, 5), (324, 64), (332, 16), (340, 3), (364, 32), (372, new byte[] {9,8,7,6}));
        byte[] rgba = await PixelsOf("psp.gim", "gim", file);
        Assert.Equal(132, rgba.Length);
        Assert.Equal(new byte[] {0,0,0,0,9,8,7,6}, rgba[..8]);
        Assert.Equal(new byte[] {9,8,7,6}, rgba[^4..]);
    }

    [Fact]
    public async Task GpcV2Only()
    {
        byte[] src = Buffer(148, (0, "GPC0"), (12, 0x2000), (80, 65537), (84, 1), (144, new byte[] {6,5,4,3}));
        Assert.Equal(new byte[] {4,5,6,3}, await PixelsOf("microvision.gpc", "gpc", src));
        src[13] = 16;
        using var s = new MemoryBinarySource(src);
        Assert.False(Images.Single(x => x.FormatId == "image.microvision.gpc").Probe("x.gpc", s, Default.Limits).IsMatch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MusicaPngFrames(bool sqz)
    {
        byte[] bgra = [1,2,3,255], z = Z(bgra);
        byte[] file = sqz
            ? Buffer(28 + z.Length, (0, "SQZ1"), (4, 1), (8, 1), (12, 1), (16, 24), (20, 28), (24, z.Length), (28, z))
            : Buffer(24, (0, 0x10100), (8, "x"), (10, 65537), (14, (short)32), (20, bgra));
        string ext = sqz ? "sqz" : "ani";
        var png = await Extract("musica." + ext, "a." + ext, file, sqz ? "a#0000.png" : "a#x.png");
        using var image = SkiaSharp.SKBitmap.Decode(png);
        Assert.NotNull(image);
        Assert.Equal(new SkiaSharp.SKColor(3,2,1,255), image.GetPixel(0, 0));
    }

    [Fact]
    public async Task PcArcDirectoryAndGzip()
    {
        using var sink = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(sink, System.IO.Compression.CompressionLevel.Fastest, true))
            gzip.Write("example"u8);
        byte[] data = sink.ToArray();
        byte[] file = Buffer(560 + data.Length, (0, "0100"), (4, 1), (8, 560L), (16, 400L), (400, "dir"),
            (464, 1), (480, "x.txt.gz"), (552, data.Length), (560, data));
        Assert.Equal("example"u8.ToArray(), await Extract("frontierworks.pcarc", "a.pcarc", file, "dir/x.txt"));
    }

    [Fact]
    public async Task EntergramPaddedSizeCanLookLikeAValidShortRecord()
    {
        byte[] first = Buffer(69, (0, "PAC VER-1.00"), (16, "a"), (48, 48L), (58, 1L), (68, (byte)42));
        byte[] second = Buffer(52 + 66000, (0, "b"), (32, 101L), (42, 66000L));
        using var source = new MemoryBinarySource((byte[])[..first, ..second]);
        var format = Archives.Single(x => x.FormatId == "archive.pac.ver1");
        var result = await format.OpenAsync("a.pac", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var session = result.Value;
        using var file = (await session.OpenEntrySourceAsync(new(0), Default)).Value;
        Assert.Equal(1, file.Length);
        Assert.Equal(42, file.ReadUInt8(0));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EntergramUtf8Records(bool wide, bool quick)
    {
        byte[] data = "payload"u8.ToArray();
        byte[] record = quick ? [0x5f, ..I(20), ..I(7), ..I(int.MinValue), ..data] : data;
        byte[] header = Buffer(wide ? 68 : 64, (0, "PAC VER-1.00"), (16, Encoding.UTF8.GetBytes("素材.txt")),
            (48, 48L), (wide ? 58 : 56, (long)record.Length));
        Assert.Equal(data, await Extract("pac.ver1", quick ? "a_c.pac" : "a.pac", [..header, ..record], "素材.txt"));
    }
}
