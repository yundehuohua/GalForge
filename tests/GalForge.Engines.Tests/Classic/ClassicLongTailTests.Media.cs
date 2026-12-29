namespace GalForge.Engines.Tests.Classic;

public partial class ClassicLongTailTests
{
    private static byte[] Grx() => Make(22, (0, "GRX\x1a"), (4, new byte[] { 1, 1, 24, 0 }),
        (8, 65537), (12, 4), (16, new byte[] { 8, 3, 2, 1, 0, 4 }));

    private static byte[] Tri(string tag, byte[] input)
    {
        var result = new List<byte>(Encoding.ASCII.GetBytes(tag));
        result.AddRange(I(input.Length ^ 0x65641538));
        byte previous = 127;
        for (int i = 0; i < input.Length; i++)
        {
            if (i % 31 == 0) result.AddRange(I(1));
            result.Add((byte)(input[i] ^ previous));
            previous = input[i];
        }
        return result.ToArray();
    }

    public static IEnumerable<object[]> ImageCases()
    {
        static object[] Case(string id, byte[] input, byte[]? pixel = null) => ["image." + id, input, pixel ?? Sample];
        byte[] hiz = Make(81, (0, "hiz"), (4, 100), (8, unchecked((int)0xaa5a5a5b)),
            (12, unchecked((int)0xac9326ae)), (20, 0x19739d6e), (76, new byte[] { 15, 3, 2, 1, 4 }));
        yield return Case("elf.hiz", hiz);
        yield return Case("elf.hip", Make(105, (0, "hip"), (12, 24), (24, hiz)));
        yield return Case("nipponichi.nmt", Make(52, (0, "nismultitexform"), (38, 65537),
            (48, new byte[] { 3, 2, 1, 4 })));
        yield return Case("umesoft.grx", Grx());
        yield return Case("umesoft.mgx", [.. "MGX\x1a"u8, .. I(1), .. I(12), .. Grx()]);
        yield return Case("umesoft.sgx", [.. "SGX\x1a"u8, .. I(24), .. I(1), .. new byte[12], .. Grx()]);
        yield return Case("umesoft.grx", Make(32, (0, "GRX\x1a"), (6, 32), (8, 65537),
            (16, new byte[] { 3, 2, 1, 0 })), [1, 2, 3, 255]);
        byte[] bmp = Make(100, (0, "BM"), (2, 100), (10, 96), (14, 40), (18, 1), (22, 1), (26, 1),
            (28, 24), (34, 4), (96, new byte[] { 3, 2, 1 }));
        yield return Case("triangle.tri", Tri("TRIz", bmp), [1, 2, 3, 255]);
        byte[] inverted = bmp.Select(b => (byte)~b).ToArray();
        yield return Case("bluegale.bbm", inverted, [1, 2, 3, 255]);
        byte[] packed = new byte[102];
        byte[] bytes = [100, .. inverted];
        for (int i = 0; i < bytes.Length; i++)
        {
            packed[i] |= (byte)(bytes[i] >> 1);
            packed[i + 1] = (byte)(bytes[i] << 7);
        }
        yield return Case("bluegale.zbm", Make(116, (0, "amp_"), (4, 1), (6, 100), (10, 14), (14, packed)), [1, 2, 3, 255]);
    }

    [Theory]
    [MemberData(nameof(ImageCases))]
    public async Task DecodePixelAndCheckLimits(string id, byte[] data, byte[] expected)
    {
        var image = Assert.IsAssignableFrom<IImageDecoder>(Formats[id]);
        using var s = new MemoryBinarySource(data);
        string name = "pic" + image.KnownExtensions[0];
        Assert.True(image.Probe(name, s, Default.Limits).IsMatch);
        var result = await image.DecodeAsync(name, s, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal(expected, Assert.Single(set.Images).Pixels);
        using var shortData = new MemoryBinarySource(data[..^1]);
        Assert.False((await image.DecodeAsync(name, shortData, Default)).IsSuccess);
        var limited = new OperationContext { Limits = Default.Limits with { MaxDecodedImageBytes = 3 } };
        Assert.False((await image.DecodeAsync(name, s, limited)).IsSuccess);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await image.DecodeAsync(name, s, new() { CancellationToken = new(true) }));
    }

    public static IEnumerable<object[]> AudioCases()
    {
        byte[] ogg = Make(28, (0, "OggS"));
        yield return ["audio.slg.voi", Make(65, (30, 5), (37, ogg)), ogg];
        yield return ["audio.animegamesystem.pcm", new byte[] { 87, 65, 86, 11, 1, 2, 3, 4 }, Sample];
        yield return ["audio.sviu.kpv", Make(62, (0, "KPV0"), (4, 58), (8, 4), (16, 8), (22, 2),
            (24, 22050), (34, 16), (42, 1), (46, 3), (58, new byte[] { 1, 2, 65, 63 })),
            new byte[] { 4, 0, 8, 0, 16, 0, 4, 0 }];
        yield return ["audio.maika.wv5", Make(26, (0, "WV5A"), (4, 2), (6, 44100), (10, 2),
            (14, 2), (18, new byte[] { 0, 2, 1, 2, 3, 2, 0, 129 })), new byte[] { 1, 0, 2, 0, 0, 0, 1, 0 }];
    }

    [Theory]
    [MemberData(nameof(AudioCases))]
    public async Task DecodeAudioAndCheckLimits(string id, byte[] data, byte[] expected)
    {
        var audio = Assert.IsAssignableFrom<IAudioDecoder>(Formats[id]);
        string name = "sound" + audio.KnownExtensions[0];
        using var s = new MemoryBinarySource(data);
        Assert.True(audio.Probe(name, s, Default.Limits).IsMatch);
        var decoded = await audio.DecodeAsync(name, s, Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        if (decoded.Value.ContainerFormat == "ogg") Assert.Equal(expected, decoded.Value.Data);
        else
        {
            Assert.Equal("RIFF", Encoding.ASCII.GetString(decoded.Value.Data, 0, 4));
            Assert.Equal(expected, decoded.Value.Data[44..]);
        }
        using var truncated = new MemoryBinarySource(data[..^2]);
        Assert.False((await audio.DecodeAsync(name, truncated, Default)).IsSuccess);
        var limited = new OperationContext { Limits = Default.Limits with { MaxMemoryCacheBytes = 3 } };
        Assert.False((await audio.DecodeAsync(name, s, limited)).IsSuccess);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await audio.DecodeAsync(name, s, new() { CancellationToken = new(true) }));
    }
}
