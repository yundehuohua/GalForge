global using GalForge.Core.Archives;
global using GalForge.Core.IO;
global using GalForge.Core.Media;
global using GalForge.Core.Operations;
global using GalForge.Core.Studio;
global using GalForge.Engines.Classic;
global using GalForge.Infrastructure.IO;
global using System.Text;
global using static GalForge.Engines.Tests.Classic.Fixture;
using System.IO.Compression;

namespace GalForge.Engines.Tests.Classic;

internal static class Fixture
{
    public static readonly OperationContext Default = OperationContext.Default;
    public static byte[] I(int n) => BitConverter.GetBytes(n);
    public static byte[] L(long n) => BitConverter.GetBytes(n);
    public static byte[] Z(byte[] data)
    {
        using var result = new MemoryStream();
        using (var stream = new ZLibStream(result, CompressionLevel.Fastest, true)) stream.Write(data);
        return result.ToArray();
    }
    public static OperationContext With(string key, string value)
    {
        var provider = new DictionaryKeyMaterialProvider();
        provider.Set(key, value);
        return new() { Keys = provider };
    }
}

public class ArchiveTests
{
    [Fact]
    public void RegistrationRejectsExtensionOnly()
    {
        var all = new List<IFormatProbe>();
        ClassicEngineRegistration.Register(all.Add, all.Add, all.Add);
        Assert.Equal(20, all.Select(f => f.FormatId).Distinct().Count());
        using var nonsense = new MemoryBinarySource(new byte[200]);
        foreach (var f in all)
        foreach (var ext in f.KnownExtensions)
            Assert.False(f.Probe("test" + ext, nonsense, Default.Limits).IsMatch, f.FormatId);
    }

    private static async Task Verify(IArchiveFormat f, string name, byte[] bytes, string path, byte[] expected, OperationContext? ctx = null)
    {
        ctx ??= Default;
        using var s = new MemoryBinarySource(bytes);
        Assert.True(f.Probe(name, s, ctx.Limits).IsMatch, f.FormatId);
        var result = await f.OpenAsync(name, s, ctx);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var session = result.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(ctx)) entries.Add(e);
        var entry = Assert.Single(entries);
        Assert.Equal(path, entry.NormalizedPath);
        var read = await session.OpenEntrySourceAsync(entry.Id, ctx);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var data = read.Value;
        using var stream = (await session.OpenEntryStreamAsync(entry.Id, ctx)).Value;
        await session.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => s.ReadUInt8(0));
        Assert.Equal(expected, await data.ReadAllBytesBoundedAsync(100));
        byte[] copy = new byte[expected.Length];
        await stream.ReadExactlyAsync(copy);
        Assert.Equal(expected, copy);
        await Reject(f, name, bytes[..^1], ctx);
        await Reject(f, name, bytes[..8], ctx);
    }

    private static async Task<DiagnosticMessage> Reject(IArchiveFormat f, string name, byte[] bytes, OperationContext? ctx = null)
    {
        using var source = new MemoryBinarySource(bytes);
        var failed = await f.OpenAsync(name, source, ctx ?? Default);
        Assert.False(failed.IsSuccess);
        Assert.Equal(bytes[0], source.ReadUInt8(0));
        return failed.Error!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BgiTables(bool modern)
    {
        byte[] data = [.. Encoding.ASCII.GetBytes(modern ? "BURIKO ARC20" : "PackFile    "), .. I(1),
            65, .. new byte[modern ? 95 : 15], .. I(0), .. I(2), .. new byte[modern ? 24 : 8], 50, 60];
        using var s = new MemoryBinarySource(data);
        Assert.False(new AdvHdArcArchiveFormat().Probe("a.arc", s, Default.Limits).IsMatch);
        await Verify(new BgiArcArchiveFormat(), "a.arc", data, "A", [50, 60]);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(8)]
    public async Task PfsVersions(int version)
    {
        byte[] index = version == 2
            ? [.. I(0), .. I(1), .. I(1), 97, .. new byte[12], .. I(40), .. I(3)]
            : [.. I(1), .. I(1), 97, .. I(0), .. I(28), .. I(3)];
        // SHA-1 of the 21-byte index begins E1 22 4E.
        byte[] payload = version == 8 ? [0xe0, 0x20, 0x4d] : [1, 2, 3];
        byte[] file = [112, 102, (byte)(48 + version), .. I(index.Length), .. index, .. payload];
        await Verify(new ArtemisPfsArchiveFormat(), "a.pfs", file, "a", [1, 2, 3]);
    }

    [Fact]
    public async Task AdvHdGroupedAndUnicode()
    {
        byte[] group = [.. I(1), .. "WIP\0"u8, .. I(1), .. I(16), 65, .. new byte[8], .. I(1), .. I(33), 255];
        await Verify(new AdvHdArcArchiveFormat(), "a.arc", group, "A.WIP", [255]);
        byte[] wide = [.. I(1), .. I(12), .. I(1), .. I(0), 0xe5, 0x65, 0, 0, 123];
        await Verify(new AdvHdArcArchiveFormat(), "a.arc", wide, "日", [123]);
        wide[19] = 1;
        await Reject(new AdvHdArcArchiveFormat(), "a.arc", wide);
    }

    [Fact]
    public async Task SiglusAudioAndSceneTables()
    {
        var f = new SiglusPckArchiveFormat();
        byte[] ovk = [.. I(1), .. I(4), .. I(20), .. I(42), .. I(0), .. "OggS"u8];
        await Verify(f, "voice.ovk", ovk, "00042.ogg", "OggS"u8.ToArray());
        using var other = new MemoryBinarySource("GDPC"u8.ToArray());
        Assert.False(f.Probe("other.pck", other, Default.Limits).IsMatch);
        byte[] scene = [.. I(92), .. new byte[48], .. I(92), .. I(1), .. I(100), .. I(1),
            .. I(102), .. I(1), .. I(110), .. I(1), .. I(0), .. I(0),
            .. I(0), .. I(1), 97, 0, .. I(0), .. I(3), 7, 5, 3];
        await Verify(f, "Scene.pck", scene, "a.ss", [7, 5, 3]);
        scene[84] = 1;
        var error = await Reject(f, "Scene.pck", scene);
        Assert.Equal(DiagnosticCode.KeyRequired, error.Code);
        Assert.Equal("siglus_key", Assert.Single(error.Requirement!.RequiredParameters).KeyName);
        Assert.Equal(DiagnosticCode.ProtectedResource, (await Reject(f, "Scene.pck", scene, With("siglus_key", "bad"))).Code);
        await Verify(f, "Scene.pck", scene, "a.ss", [6, 7, 0], With("siglus_key", "0102030405060708090A0B0C0D0E0F10"));
    }

    [Fact]
    public async Task KifPlainAndKeyed()
    {
        var f = new CatSystem2IntArchiveFormat();
        byte[] plain = [.. "KIF\0"u8, .. I(1), 65, .. new byte[63], .. I(80), .. I(1), 47];
        await Verify(f, "a.int", plain, "A", [47]);
        // Independent OpenSSL BF_encrypt vector: seed 42, TOC (152, 9), one block plus a clear tail.
        byte[] file = [.. "KIF\0"u8, .. I(2), .. "__key__.dat"u8, .. new byte[53], .. I(0), .. I(42),
            .. "gufd.tlf"u8, .. new byte[56], .. Convert.FromHexString("888DC282166C8A77879E15D53BD8907E"), 73];
        var error = await Reject(f, "a.int", file);
        Assert.Equal(DiagnosticCode.KeyRequired, error.Code);
        Assert.Equal("v_code2", Assert.Single(error.Requirement!.RequiredParameters).KeyName);
        await Verify(f, "a.int", file, "test.bin", "ABCDEFGHI"u8.ToArray(), With("v_code2", "CODE"));
    }

    private static byte[] Xp3(bool encrypted, bool v2)
    {
        static byte[] Chunk(string tag, byte[] data) => [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];
        byte[] tail = Z(encrypted ? [0xe8, 0xe9] : [66, 67]);
        byte[] info = [.. I(encrypted ? int.MinValue : 0), .. L(3), .. L(1 + tail.Length), 1, 0, 65];
        byte[] segments = [.. I(0), .. L(19), .. L(1), .. L(1), .. I(1), .. L(20), .. L(2), .. L(tail.Length)];
        byte[] index = [.. Chunk("File", [.. Chunk("info", info), .. Chunk("segm", segments),
            .. Chunk("time", L(123)), .. Chunk("adlr", I(0x018d00c7))])];
        if (v2) index = [.. Chunk("hnfn", [.. I(0x018d00c7), 1, 0, 0xe5, 0x65]), .. index];
        byte[] z = Z(index);
        int pos = 20 + tail.Length;
        byte[] body = v2 ? [128, .. L(0), .. L(pos + 17), 1, .. L(z.Length), .. L(index.Length), .. z]
            : [0, .. L(index.Length), .. index];
        return [88,80,51,13,10,32,10,26,139,103,1, .. L(pos), (byte)(encrypted ? 0xeb : 65), .. tail, .. body];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Xp3IndexSegmentsAndTransforms(bool v2)
    {
        var f = new Xp3ArchiveFormat();
        string name = v2 ? "日" : "A";
        await Verify(f, "a.xp3", Xp3(false, v2), name, [65, 66, 67]);
        var file = Xp3(true, v2);
        Assert.Equal(DiagnosticCode.KeyRequired, (await Reject(f, "a.xp3", file)).Code);
        await Verify(f, "a.xp3", file, name, [65, 66, 67], With("xp3_xor_key", "0xAA"));
        const string json = """{"mask":0,"offset":3,"blocks":{"018D00C7":"000000000000AA00"}}""";
        await Verify(f, "a.xp3", file, name, [65, 66, 67], With("xp3_cxdec_scheme", json));
        foreach (string invalid in new[] { "{}", "[]", "{", json.Replace("\"mask\"", "\"hack\""), json.Replace("{\"mask\"", "{\"mask\":1,\"mask\"") })
        {
            var error = await Reject(f, "a.xp3", file, With("xp3_cxdec_scheme", invalid));
            Assert.Equal(DiagnosticCode.ProtectedResource, error.Code);
            Assert.NotNull(error.Requirement);
        }
        using var s = new MemoryBinarySource(file);
        await using var session = (await f.OpenAsync("a.xp3", s, With("xp3_xor_key", "FF"))).Value;
        var failure = await session.OpenEntrySourceAsync(new(0), Default);
        Assert.Equal(DiagnosticCode.ProtectedResource, failure.Error!.Code);
        Assert.NotNull(failure.Error.Requirement);
    }

    [Fact]
    public async Task Xp3CyclicIndexAndLimit()
    {
        var f = new Xp3ArchiveFormat();
        var file = Xp3(false, true);
        int pos = BitConverter.ToInt32(file, 11);
        L(pos).CopyTo(file, pos + 9);
        Assert.Equal(DiagnosticCode.MalformedData, (await Reject(f, "a.xp3", file)).Code);
        var limited = new OperationContext { Limits = new() { MaxIndexBytes = 2 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await Reject(f, "a.xp3", Xp3(false, false), limited)).Code);
    }
}
