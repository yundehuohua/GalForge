using SkiaSharp;
using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class GarbroModWave2ImageTests
{
    private static readonly List<IImageDecoder> Decoders = GetDecoders();

    private static List<IImageDecoder> GetDecoders()
    {
        List<IImageDecoder> list = [];
        ClassicEngineRegistration.Register(_ => { }, list.Add, _ => { });
        return list;
    }

    private static async Task Check(string ext, string format, byte[] data, byte[] expected, int frame = 0)
    {
        string name = "sample." + ext;
        using var source = new MemoryBinarySource(data);
        var matches = Decoders.Where(d => d.Probe(name, source, Default.Limits).IsMatch).ToList();
        Assert.True(matches.Count > 0, "No match: " + format);
        Assert.Equal("image." + format, matches[0].FormatId);
        var result = await matches[0].DecodeAsync(name, source, Default);
        Assert.True(result.IsSuccess, format + " " + result.Error?.Message);
        using var images = result.Value;
        Assert.Equal(expected, images.Images[frame].Pixels[..expected.Length]);
        var tiny = new OperationContext { Limits = new ResourceLimits { MaxDecodedImageBytes = 3 } };
        Assert.False((await matches[0].DecodeAsync(name, source, tiny)).IsSuccess);
        using var truncated = new MemoryBinarySource(data[..(data.Length / 2)]);
        Assert.False((await matches[0].DecodeAsync(name, truncated, Default)).IsSuccess, format);
    }

    private static byte[] Literals(byte[] bytes, bool leaf = false)
    {
        List<byte> list = [];
        foreach (byte[] group in bytes.Chunk(8))
        {
            list.Add(leaf ? (byte)0 : (byte)255);
            foreach (byte b in group) list.Add(leaf ? (byte)~b : b);
        }
        return [.. list];
    }

    [Fact]
    public async Task IarSkipsEmptySlotsWithoutRenumberingAndRejectsBadOffsets()
    {
        byte[] file = [.. "iar "u8, .. I(4), .. new byte[16], .. I(4), .. I(4), .. L(56), .. L(56), .. L(58), 2, 3, 4];
        using var src = new MemoryBinarySource(file);
        var decoder = new Sas5IarArchiveFormat();
        await using var session = (await decoder.OpenAsync("test.iar", src, Default)).Value;
        List<string> paths = [];
        await foreach (var entry in session.EnumerateEntriesAsync(Default)) paths.Add(entry.NormalizedPath);
        Assert.Equal(["test#00001.iarbin", "test#00002.iarbin"], paths);
        foreach (int bad in new[] { 0, 48, 55, 57, 60 })
        {
            byte[] broken = (byte[])file.Clone();
            broken[32] = (byte)bad;
            using var s = new MemoryBinarySource(broken);
            Assert.False((await decoder.OpenAsync("test.iar", s, Default)).IsSuccess);
        }
        file[4] = 3;
        using var old = new MemoryBinarySource(file);
        Assert.False(decoder.Probe("test.iar", old, Default.Limits).IsMatch);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnmUsesStoredFramesAndPreservesOffsets(int version)
    {
        byte[] canvas = [.. I(2), .. I(3), .. I(8), .. I(8)];
        byte[] header = version == 2 ? [.. "AN20"u8, .. I(1), 1, .. L(0), 0,0,1,0, .. canvas]
            : [.. Encoding.ASCII.GetBytes($"AN{version}0"), .. canvas, .. I(1), .. I(0), 1,0];
        byte[] channels = version == 0 ? [] : I(4);
        byte[] raw = [.. header, .. I(4), .. I(2), .. I(1), .. I(2), .. channels, 7,6,5,8, 3,2,1,4];
        await Check("anm", "kaguya.anm", raw, [1,2,3,4,5,6,7,8]);
        using var src = new MemoryBinarySource(raw);
        using var set = (await new KaguyaAnmImageDecoder().DecodeAsync("a.anm", src, Default)).Value;
        Assert.Equal((6, 5), (set.Images[0].OffsetX, set.Images[0].OffsetY));
        Assert.Equal(8, set.CanvasWidth);
    }

    [Fact]
    public async Task An21AppliesRunsToThePrecedingFrameAndPreservesPlacement()
    {
        byte[] raw = [.. "AN21"u8, .. I(0), 0,0, .. "[PIC]10"u8, 3,0, .. new byte[16], .. I(-4), .. I(2),
            .. I(3), .. I(1), .. I(1), 254,9,7,
            1,.. I(3), 2,2,1,
            1,.. I(3), 3,5,7];
        await Check("anm", "kaguya.anm", raw, [0,0,0,255,11,11,11,255,9,9,9,255], 1);
        await Check("anm", "kaguya.anm", raw, [3,3,3,255,16,16,16,255,16,16,16,255], 2);
        using var src = new MemoryBinarySource(raw);
        var decoder = new KaguyaAnmImageDecoder();
        using var set = (await decoder.DecodeAsync("a.anm", src, Default)).Value;
        Assert.Equal((-4, 2), (set.Images[1].OffsetX, set.Images[1].OffsetY));
        var limited = new OperationContext { Limits = new ResourceLimits { MaxDecodedImageBytes = 35 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.anm", src, limited)).Error?.Code);
        raw[^8] = 0;
        using var invalid = new MemoryBinarySource(raw);
        Assert.False((await decoder.DecodeAsync("a.anm", invalid, Default)).IsSuccess);
    }

    [Fact]
    public async Task KidPrtUsesTopDownAlphaOverBottomUpBgr()
    {
        await Check("prt", "kid.prt", [.. "PRT\0"u8, 102,0,24,0, 0,0,28,0, 1,0,2,0, .. I(1), .. I(-3), .. I(8),
            6,5,4,0, 3,2,1,0, 90,100], [1,2,3,90,4,5,6,100]);
    }

    [Fact]
    public async Task KidLbgUsesColumnStripsAndBipRestoresTiles()
    {
        await Check("lbg", "kid.lbg", [.. "LBG "u8, 1,0,1,0, .. L(0), 1,2,3,90], [1,2,3,180]);
        byte[] bip = new byte[256 + 16 * 512 * 4];
        bip[0] = 5; bip[17] = bip[21] = 1; bip[0x88] = bip[0x8A] = 16; bip[0x92] = 1;
        new byte[] { 11,22,33,128 }.CopyTo(bip, 256);
        await Check("bip", "kid.bip", bip, [11,22,33,255]);
        await Check("bip", "kid.packed", [.. I(bip.Length), .. Literals(bip)], [11,22,33,255]);
        byte[] lbg = [.. "LBG "u8, 1,0,1,0, .. L(0), 1,2,3,90];
        await Check("spc", "kid.packed", [.. I(lbg.Length), .. Literals(lbg)], [1,2,3,180]);
    }

    [Fact]
    public async Task KidKlzHasBigEndianBlocksAndLittleEndianTim2()
    {
        byte[] tim = [.. "TIM2"u8, 4,0,1,0, .. L(0), .. I(52), .. I(0), .. I(4), .. I(48),
            0,1,0,3, 1,0,1,0, .. new byte[24], 1,2,3,64];
        List<byte> block = [];
        foreach (var group in tim.Chunk(8)) { block.Add(0); block.AddRange(group); }
        await Check("klz", "kid.klz", [0,0,0,(byte)tim.Length,0,(byte)block.Count,.. block], [1,2,3,128]);
        await Check("tm2", "kid.klz", tim, [1,2,3,128]);
    }

    [Fact]
    public async Task ForestChdKeepsSparseColumnsAndMai4RepeatsLiteral()
    {
        await Check("chd", "shiinario.chd", [.. "CHD\0"u8, .. I(1), .. I(0), .. I(16), .. I(2), .. I(1),
            .. L(0), .. I(36), 1,1,1], [0,0,0,255,88,88,88,255]);
        await Check("mi4", "shiinario.mi4", [.. "MAI4"u8, .. I(0), .. I(2), .. I(1), 0,0,0,0x60, 3,2,1],
            [1,2,3,255,1,2,3,255]);
    }

    [Fact]
    public async Task LimReadsBothRgb565AndVariableWidthChannelIndices()
    {
        await Check("lim", "liar.lim", [.. "LM"u8, 0x12,1,16,0,0,0, .. I(1), .. I(1), 0,248,155], [255,0,0,100]);
        static byte[] Plane(byte value) => [.. I(1), .. I(1), .. I(1), value, 0x20];
        await Check("lim", "liar.lim", [.. "LM"u8, 3,0,32,0,0,0, .. I(1), .. I(1),
            .. Plane(55), .. Plane(1), .. Plane(2), .. Plane(3)], [1,2,3,200]);
    }

    [Fact]
    public async Task LeafAndEaglsRespectDifferentPackedBitmapChannelOrders()
    {
        byte[] bmp = [.. "BM"u8, .. I(58), .. I(0), .. I(54), .. I(40), .. I(1), .. I(1), 1,0,32,0,
            .. new byte[24], 4,3,2,1];
        await Check("lfb", "leaf.lfb", [.. I(bmp.Length), .. Literals(bmp, true)], [1,2,3,4]);
        await Check("gr", "eagls.gr", Literals(bmp), [2,3,4,1]);
        await Check("lgf", "leaf.lgf", [.. "lgf"u8, 24,1,0,1,0, .. I(0), 3,2,1], [1,2,3,255]);
        await Check("lcf", "leaf.cfl", [.. "LEAFCFL"u8,0,.. I(0),2,0,1,0,.. I(24),.. I(5),
            .. Literals([0,80,3,2,1], true)], [0,0,0,0,1,2,3,80]);
        await Check("lff", "leaf.cfl", [.. "LEAFFUL"u8,0,.. I(0),1,0,1,0,.. I(20),
            .. Literals([3,2,1], true)], [1,2,3,255]);
    }

    [Fact]
    public async Task LeafPxIncludesSecondFrameAndDecodesSparseRuns()
    {
        byte[] frame = [.. I(1), .. I(1), .. L(0), 10,0,32,0, .. new byte[12]];
        await Check("px", "leaf.px", [.. I(0),.. I(2),.. L(0),.. I(0x90),.. "Leaf"u8,.. L(0),
            .. frame, 3,2,1,4, .. frame, 7,6,5,8], [5,6,7,8], 1);
        await Check("px", "leaf.px", [.. I(1),.. I(1),.. L(0),4,0,32,0,.. I(1),.. I(1),.. I(0),
            .. L(0),.. I(1),3,2,1,0,.. I(-1)], [1,2,3,255]);
    }

    [Fact]
    public async Task Fc01TileAndMasksAndG2UseExpectedChannels()
    {
        await Check("til", "fc01.til", [.. "TIL0"u8,.. I(1),.. I(1),.. I(1),.. I(1),.. I(20),
            .. I(1),.. I(0),.. I(1),3,2,1,4], [1,2,3,4]);
        await Check("wm2", "fc01.wm2", [.. I(0x302E32),.. I(1),.. I(1),.. I(1),.. I(0),.. I(1),.. I(0),99], [99,99,99,255]);
        await Check("wmk", "fc01.wmk", [.. I(1),.. I(1),42,.. L(0)], [42,42,42,255]);
        await Check("bgra", "g2.bgra", [.. "BGRA"u8, .. I(0x08080808),.. I(1),.. I(1),3,2,1,4], [1,2,3,4]);
    }

    [Fact]
    public async Task SoftpalAndGsWinAreDistinguishedByStructure()
    {
        await Check("pic", "softpal.pic", [1,0,1,0,1,0,1,1,0x81], [255,255,255,255]);
        await Check("bpic", "softpal.bpic", [.. "BPIC"u8,.. I(1),.. I(1),.. I(4),1,2,3,4], [1,2,3,4]);
        await Check("pic", "gspack.gs", [.. new byte[16],.. I(1),.. I(1),.. I(24),.. new byte[12],3,2,1], [1,2,3,255]);
        await Check("tb1", "cyberworks.tb1", [.. "LEAF64K"u8,.. new byte[5],1,0,1,0,24,0,.. new byte[6],
            .. Literals([3,2,1], true)], [1,2,3,255]);
    }

    [Fact]
    public async Task HuneXHuffmanLiteralStripeAndSilkyMmo()
    {
        byte[] weights = new byte[256];
        weights[1] = weights[42] = 1;
        await Check("cbg", "hunex.cbg", [.. "CompressedBG_MT\0"u8,.. I(1),.. I(1),.. I(1),.. I(8),.. new byte[16],
            .. I(52),.. I(2),.. weights,2], [42,42,42,255]);
        await Check("mmo", "silky.mmo", [.. "MMO "u8,.. L(0),.. I(1),.. I(1),.. L(0),.. I(1),.. I(1),
            .. I(0),7,3,2,1], [1,2,3,255]);
    }

    [Fact]
    public async Task QoiRejectsTruncatedLiteralsAndOverlongRuns()
    {
        byte[] prefix = [.. "qoif"u8, 0,0,0,1, 0,0,0,1, 4,0];
        byte[] end = [0,0,0,0,0,0,0,1];
        await Check("qoi", "qoi", [.. prefix,254,1,2,3,.. end], [1,2,3,255]);
        foreach (byte[] broken in new byte[][] { [254,1,2], [255,1,2,3], [0x82], [0xC1] })
        {
            using var src = new MemoryBinarySource((byte[])[.. prefix, .. broken, .. end]);
            Assert.False((await new QoiImageDecoder().DecodeAsync("a.qoi", src, Default)).IsSuccess);
        }
    }

    [Fact]
    public async Task XuseAndCrowdPngWrappers()
    {
        using var bmp = new SKBitmap(1, 1, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bmp.Erase(new SKColor(1, 2, 3));
        using var image = SKImage.FromBitmap(bmp);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        byte[] png = encoded.ToArray();
        await Check("p", "xuse.p4ag", png[2..], [1,2,3,255]);
        int idat = png.AsSpan().IndexOf("IDAT"u8);
        int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(idat - 4));
        await Check("cwp", "crowd.cwp", [.. "CWDP"u8,.. png[16..33],.. png[(idat - 4)..idat],
            .. png[(idat + 4)..(idat + 8 + length)]], [3,2,1,255]);
    }
}
