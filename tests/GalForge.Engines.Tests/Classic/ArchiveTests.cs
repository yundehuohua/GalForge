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
        Assert.Equal(597, all.Count);
        Assert.Equal(all.Count, all.Select(f => f.FormatId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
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
        Assert.Equal(expected, await data.ReadAllBytesBoundedAsync(1024 * 1024));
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
    public async Task AdvHdLegacyThirteenByteNames()
    {
        // Single OGG group with 13-byte names, matching BGM_01.OGG-style WillPlus archives.
        byte[] file =
        [
            .. I(1), .. "OGG\0"u8, .. I(1), .. I(16),
            .. Encoding.ASCII.GetBytes("BGM_01"), .. new byte[7],
            .. I(3), .. I(37), 1, 2, 3
        ];
        await Verify(new AdvHdArcArchiveFormat(), "Bgm.arc", file, "BGM_01.OGG", [1, 2, 3]);

        // Two groups that both parse as valid under a 9-byte name guess (with zero sizes);
        // the 13-byte layout is the one with positive sizes and data directly after the tables.
        byte[] msk = new byte[200];
        byte[] png = new byte[100];
        Array.Fill(msk, (byte)0xA5);
        Array.Fill(png, (byte)0x5A);
        byte[] ambiguous =
        [
            .. I(2), .. "MSK\0"u8, .. I(1), .. I(28), .. "PNG\0"u8, .. I(1), .. I(49),
            .. Encoding.ASCII.GetBytes("I0034"), .. new byte[8], .. I(200), .. I(70),
            .. Encoding.ASCII.GetBytes("I0034"), .. new byte[8], .. I(100), .. I(270),
            .. msk, .. png
        ];
        var format = new AdvHdArcArchiveFormat();
        using var source = new MemoryBinarySource(ambiguous);
        Assert.True(format.Probe("Chip_I.arc", source, Default.Limits).IsMatch);
        var opened = await format.OpenAsync("Chip_I.arc", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default)) entries.Add(entry);
        Assert.Equal(2, entries.Count);
        Assert.Equal("I0034.MSK", entries[0].NormalizedPath);
        Assert.Equal(200, entries[0].UnpackedSize);
        Assert.Equal("I0034.PNG", entries[1].NormalizedPath);
        Assert.Equal(100, entries[1].UnpackedSize);
        var mskOpen = await session.OpenEntrySourceAsync(entries[0].Id, Default);
        Assert.True(mskOpen.IsSuccess);
        await using (var mskSource = mskOpen.Value) Assert.Equal(msk, mskSource.ReadBytesAt(0, msk.Length));
        var pngOpen = await session.OpenEntrySourceAsync(entries[1].Id, Default);
        Assert.True(pngOpen.IsSuccess);
        await using (var pngSource = pngOpen.Value) Assert.Equal(png, pngSource.ReadBytesAt(0, png.Length));
    }

    [Fact]
    public async Task SiglusAudioAndSceneTables()
    {
        var f = new SiglusPckArchiveFormat();
        byte[] ovk = [.. I(1), .. I(4), .. I(20), .. I(42), .. I(0), .. "OggS"u8];
        await Verify(f, "voice.ovk", ovk, "00042.ogg", "OggS"u8.ToArray());
        using var other = new MemoryBinarySource("GDPC"u8.ToArray());
        Assert.False(f.Probe("other.pck", other, Default.Limits).IsMatch);
        byte[] plainScene = BuildSceneHeaderPlain();
        byte[] plainChunk = BuildLiteralLzssChunk(plainScene);
        byte[] key = [0x10, 0x32, 0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE, 0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF];
        byte[] encryptedChunk = new byte[plainChunk.Length];
        for (int i = 0; i < plainChunk.Length; i++)
            encryptedChunk[i] = (byte)(plainChunk[i] ^ SiglusCrypto.EasyTable[i & 255] ^ key[i % key.Length]);
        string keyHex = Convert.ToHexString(key);

        byte[] scene = BuildSiglusScenePck([7, 5, 3], encrypted: false);
        await Verify(f, "Scene.pck", scene, "a.ss", [7, 5, 3]);
        byte[] protectedScene = BuildSiglusScenePck(encryptedChunk, encrypted: true);
        var error = await Reject(f, "Scene.pck", protectedScene);
        Assert.Equal(DiagnosticCode.KeyRequired, error.Code);
        Assert.Equal("siglus_key", Assert.Single(error.Requirement!.RequiredParameters).KeyName);
        Assert.Equal(DiagnosticCode.ProtectedResource, (await Reject(f, "Scene.pck", protectedScene, With("siglus_key", "bad"))).Code);
        await Verify(f, "Scene.pck", protectedScene, "a.ss", plainScene, With("siglus_key", keyHex));
    }

    private static byte[] BuildSceneHeaderPlain()
    {
        byte[] plain = new byte[132];
        BitConverter.GetBytes(132).CopyTo(plain, 0);
        BitConverter.GetBytes(132).CopyTo(plain, 4);
        BitConverter.GetBytes(0).CopyTo(plain, 8);
        BitConverter.GetBytes(132).CopyTo(plain, 12);
        BitConverter.GetBytes(0).CopyTo(plain, 16);
        BitConverter.GetBytes(132).CopyTo(plain, 20);
        BitConverter.GetBytes(0).CopyTo(plain, 24);
        return plain;
    }

    private static byte[] BuildLiteralLzssChunk(byte[] plain)
    {
        int arcSize = 8 + ((plain.Length + 7) / 8) * 9;
        var data = new List<byte>();
        data.AddRange(I(arcSize));
        data.AddRange(I(plain.Length));
        for (int i = 0; i < plain.Length; i += 8)
        {
            data.Add(0xFF);
            for (int j = 0; j < 8; j++)
                data.Add(i + j < plain.Length ? plain[i + j] : (byte)0);
        }
        return data.ToArray();
    }

    private static byte[] BuildSiglusScenePck(byte[] payload, bool encrypted)
    {
        var bytes = new List<byte>();
        bytes.AddRange(I(92));
        bytes.AddRange(new byte[48]);
        bytes.AddRange(I(92));
        bytes.AddRange(I(1));
        bytes.AddRange(I(100));
        bytes.AddRange(I(1));
        bytes.AddRange(I(102));
        bytes.AddRange(I(1));
        bytes.AddRange(I(110));
        bytes.AddRange(I(1));
        bytes.AddRange(I(encrypted ? 1 : 0));
        bytes.AddRange(I(0));
        bytes.AddRange(I(0));
        bytes.AddRange(I(1));
        bytes.Add(97);
        bytes.Add(0);
        bytes.AddRange(I(0));
        bytes.AddRange(I(payload.Length));
        bytes.AddRange(payload);
        return bytes.ToArray();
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
        var wrongKey = await f.OpenAsync("a.xp3", s, With("xp3_xor_key", "FF"));
        Assert.False(wrongKey.IsSuccess);
        Assert.Equal(DiagnosticCode.ProtectedResource, wrongKey.Error!.Code);
        Assert.NotNull(wrongKey.Error.Requirement);
    }

    private static byte[] Xp3ObfuscatedIndex()
    {
        static byte[] Chunk(string tag, byte[] data) => [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];
        static byte[] Info(uint flags, long orig, long packed, string name) =>
        [
            .. I((int)flags), .. L(orig), .. L(packed),
            .. BitConverter.GetBytes((ushort)name.Length), .. Encoding.Unicode.GetBytes(name)
        ];
        static byte[] OneSegment() => [.. I(0), .. L(19), .. L(4), .. L(4)];

        byte[] plain = "REAL"u8.ToArray();
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] real = Chunk("File",
        [
            .. Chunk("info", Info(0, 12, 4, "a.txt")),
            .. Chunk("segm", [.. OneSegment(), .. OneSegment(), .. OneSegment()]),
            .. Chunk("adlr", I((int)checksum))
        ]);
        byte[] decoy = Chunk("File",
        [
            .. Chunk("info", Info(0, 4, 4, "a.txt.警告/../a.txt")),
            .. Chunk("segm", OneSegment())
        ]);
        byte[] bogus = Chunk("File",
        [
            .. Chunk("info", Info(0, uint.MaxValue, 4, "~")),
            .. Chunk("segm", OneSegment())
        ]);
        byte[] index = [.. real, .. decoy, .. bogus];
        long indexOffset = 19 + plain.Length;
        return
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. L(indexOffset),
            .. plain,
            0,
            .. L(index.Length),
            .. index
        ];
    }

    [Fact]
    public async Task Xp3ObfuscatedIndexDropsDecoysAndDummySegments()
    {
        byte[] archive = Xp3ObfuscatedIndex();
        using var source = new MemoryBinarySource(archive);
        var opened = await new Xp3ArchiveFormat().OpenAsync("a.xp3", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(Default))
            entries.Add(entry);
        ArchiveEntry single = Assert.Single(entries);
        Assert.Equal("a.txt", single.NormalizedPath);
        var read = await session.OpenEntrySourceAsync(single.Id, Default);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var data = read.Value;
        Assert.Equal("REAL"u8.ToArray(), await data.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task Xp3CyclicIndexAndLimit()
    {
        var f = new Xp3ArchiveFormat();
        var file = Xp3(false, true);
        int pos = BitConverter.ToInt32(file, 11);
        L(pos).CopyTo(file, pos + 9);
        var cyclic = await Reject(f, "a.xp3", file);
        Assert.Equal(DiagnosticCode.MalformedData, cyclic.Code);
        Assert.Contains("cyclic", cyclic.Message, StringComparison.OrdinalIgnoreCase);

        byte[] outside = Xp3(false, false);
        L((long)outside.Length + 64).CopyTo(outside, 11);
        var outOfRange = await Reject(f, "a.xp3", outside);
        Assert.Equal(DiagnosticCode.MalformedData, outOfRange.Code);
        Assert.Contains("outside", outOfRange.Message, StringComparison.OrdinalIgnoreCase);

        byte[] truncated =
        [
            88,80,51,13,10,32,10,26,139,103,1,
            .. L(19),
            0x80, .. L(0)
        ];
        var missingNextPointer = await Reject(f, "a.xp3", truncated);
        Assert.Equal(DiagnosticCode.MalformedData, missingNextPointer.Code);
        Assert.Contains("pointer", missingNextPointer.Message, StringComparison.OrdinalIgnoreCase);

        var limited = new OperationContext { Limits = new() { MaxIndexBytes = 2 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await Reject(f, "a.xp3", Xp3(false, false), limited)).Code);
    }

    [Fact]
    public async Task Xp3Hxv4VariantExplainsWhyGenericKeyCannotValidateIt()
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];

        byte[] info =
        [
            .. I(unchecked((int)0x80000000u)),
            .. L(1),
            .. L(1),
            .. BitConverter.GetBytes((ushort)1),
            .. Encoding.Unicode.GetBytes("\u5001")
        ];
        byte[] BuildIndex(long dataOffset)
        {
            byte[] hxv4 = Chunk("Hxv4", [.. L(19), .. I(16), 1, 0]);
            byte[] segm = Chunk("segm", [.. I(0), .. L(dataOffset), .. L(1), .. L(1)]);
            byte[] file = Chunk("File", [.. Chunk("info", info), .. segm, .. Chunk("adlr", I(0))]);
            return [.. hxv4, .. file];
        }

        long dataOffset = 19 + 9 + BuildIndex(0).Length;
        byte[] index = BuildIndex(dataOffset);
        byte[] xp3 =
        [
            88,80,51,13,10,32,10,26,139,103,1,
            .. L(19),
            0, .. L(index.Length),
            .. index,
            1
        ];

        var error = await Reject(new Xp3ArchiveFormat(), "protected.xp3", xp3);
        Assert.Equal(DiagnosticCode.KeyRequired, error.Code);
        Assert.Equal("xp3_cxdec_scheme", Assert.Single(error.Requirement!.RequiredParameters).KeyName);
        Assert.Contains("HXV4", error.Message, StringComparison.OrdinalIgnoreCase);

        using var source = new MemoryBinarySource(xp3);
        var plan = await Xp3SchemeValidator.LoadPlanAsync("protected.xp3", source, Default.Limits);
        Assert.True(plan.IsSuccess, plan.Error?.Message);
        Assert.NotNull(plan.Value.Hxv4);
        Assert.Empty(Xp3SchemeValidator.FindKeylessSchemes(plan.Value));
        Assert.False(Xp3SchemeValidator.ValidateXor(plan.Value, "01").IsValid);
    }
}
