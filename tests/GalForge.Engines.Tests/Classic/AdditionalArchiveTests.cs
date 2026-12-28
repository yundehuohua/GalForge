using System.IO.Compression;

namespace GalForge.Engines.Tests.Classic;

public class AdditionalArchiveTests
{
    [Theory]
    [InlineData("nw", CompressionLevel.Optimal)]
    [InlineData("love", CompressionLevel.NoCompression)]
    [InlineData("apk", CompressionLevel.Fastest)]
    public async Task ZipGamesCheckCrc(string extension, CompressionLevel level)
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
        {
            zip.CreateEntry("assets/");
            using var stream = zip.CreateEntry("assets/声.txt", level).Open();
            stream.Write("abcdef"u8);
        }
        var bytes = data.ToArray();
        var format = new ZipGameArchiveFormat();
        await Check(format, extension, bytes, "abcdef"u8.ToArray(), "assets/声.txt");
        int lastRecord = bytes.AsSpan().LastIndexOf("PK\x01\x02"u8);
        bytes[lastRecord + 16] ^= 1;
        using var bad = new MemoryBinarySource(bytes);
        await using var session = (await format.OpenAsync("game.zip", bad, Default)).Value;
        Assert.False((await session.OpenEntrySourceAsync(new(0), Default)).IsSuccess);
    }

    [Fact]
    public async Task ZipSignatureIsRecognizedEvenWithXp3Extension()
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
        {
            using var stream = zip.CreateEntry("assets/mislabeled.txt").Open();
            stream.Write("mislabeled-zip"u8);
        }

        byte[] bytes = data.ToArray();
        await Check(new ZipGameArchiveFormat(), "xp3", bytes,
            "mislabeled-zip"u8.ToArray(), "assets/mislabeled.txt");

        using var source = new MemoryBinarySource(bytes);
        Assert.False(new Xp3ArchiveFormat().Probe("update.xp3", source, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task ZipSelectsPlausibleLegacyNameEncoding()
    {
        static Encoding Legacy(int codePage) => CodePagesEncodingProvider.Instance.GetEncoding(
            codePage,
            EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback)!;

        static byte[] BuildZip(Encoding encoding, string path, byte[] content)
        {
            using var data = new MemoryStream();
            using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true, encoding))
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(content);
            }
            return data.ToArray();
        }

        foreach ((Encoding Encoding, string Path) fixture in new[]
                 {
                     (Legacy(936), "サガプラ怪盗　特典.txt"),
                     (Legacy(932), "サガプラ怪盗　特典.txt")
                 })
        {
            byte[] payload = "legacy-name"u8.ToArray();
            using var source = new MemoryBinarySource(BuildZip(fixture.Encoding, fixture.Path, payload));
            var opened = await new ZipGameArchiveFormat().OpenAsync("update.xp3", source, Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var session = opened.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var entry in session.EnumerateEntriesAsync(Default)) entries.Add(entry);
            var single = Assert.Single(entries);
            Assert.Equal(fixture.Path, single.NormalizedPath);
            using var content = (await session.OpenEntrySourceAsync(single.Id, Default)).Value;
            Assert.Equal(payload, await content.ReadAllBytesBoundedAsync(1024));
        }
    }

    private static byte[] Field(string name, int width) => Encoding.ASCII.GetBytes(name.PadRight(width, '\0'));

    [Fact]
    public async Task ZipDiskBudgetAndSliceLifetime()
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
        {
            using var stream = zip.CreateEntry("large.bin").Open();
            stream.Write(new byte[8192]);
            stream.WriteByte(42);
        }
        using var source = new MemoryBinarySource(data.ToArray());
        await using var session = (await new ZipGameArchiveFormat().OpenAsync("game.nw", source, Default)).Value;
        var dir = Directory.CreateTempSubdirectory("galforge-zip-");
        try
        {
            var low = new OperationContext { TempDirectory = dir.FullName,
                Limits = new() { MaxMemoryCacheBytes = 1024, MaxTempDiskBytes = 8192 } };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(0), low)).Error!.Code);
            var ok = new OperationContext { TempDirectory = dir.FullName, Limits = low.Limits with { MaxTempDiskBytes = 8193 } };
            using (var stream = (await session.OpenEntryStreamAsync(new(0), ok)).Value)
            {
                Assert.Single(dir.GetFiles());
                stream.Seek(-1, SeekOrigin.End);
                Assert.Equal(42, stream.ReadByte());
            }
            Assert.Empty(dir.GetFiles());
        }
        finally { dir.Delete(); }
    }

    private static async Task Check(IArchiveFormat format, string ext, byte[] file, byte[] expected, string path = "a")
    {
        using var source = new MemoryBinarySource(file);
        string name = "test." + ext;
        Assert.True(format.Probe(name, source, Default.Limits).IsMatch, format.FormatId);
        var opened = await format.OpenAsync(name, source, Default);
        Assert.True(opened.IsSuccess, format.FormatId + " " + opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default)) entries.Add(entry);
        var single = Assert.Single(entries);
        Assert.Equal(path, single.NormalizedPath);
        var read = await session.OpenEntrySourceAsync(single.Id, Default);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var bytes = read.Value;
        Assert.Equal(expected, bytes.ReadBytesAt(0, (int)bytes.Length));
        using var truncated = new MemoryBinarySource(file[..^1]);
        Assert.False((await format.OpenAsync(name, truncated, Default)).IsSuccess, format.FormatId);
        using var limited = new MemoryBinarySource(file);
        Assert.False((await format.OpenAsync(name, limited, new() { Limits = new() { MaxEntryCount = 0 } })).IsSuccess);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task MajiroVersions(int version)
    {
        int names = version == 2 ? 40 : 44;
        byte[] row = version == 1 ? [.. I(0), .. I(46), .. I(0), .. I(48)] :
            [.. new byte[version == 2 ? 4 : 8], .. I(names + 2), .. I(2)];
        await Check(new MajiroArcArchiveFormat(), "arc",
            [.. Field($"MajiroArcV{version}.000", 16), .. I(1), .. I(names), .. I(names + 2), .. row, 97, 0, 7, 9], [7, 9]);
    }

    [Fact]
    public async Task FixedTables()
    {
        await Check(new HunexHfaArchiveFormat(), "hfa",
            [.. "HUNEXGGEFA10"u8, .. I(1), .. Field("a", 96), .. I(0), .. I(2), .. new byte[24], 1, 2], [1, 2]);
        await Check(new SoftPalPacArchiveFormat(), "pac",
            [.. Field("PAC ", 8), .. I(1), .. new byte[2040], .. Field("a", 32), .. I(1), .. I(2092), 6, .. "EOF "u8], [6]);
        await Check(new KidLnkArchiveFormat(), "dat",
            [.. Field("LNK", 4), .. I(1), .. L(0), .. I(0), .. I(2), .. Field("a", 24), 5], [5]);
        await Check(new AosArchiveFormat(), "aos",
            [.. I(0), .. I(313), .. I(40), .. new byte[261], .. Field("a", 32), .. I(0), .. I(1), 3], [3]);
        byte[] nwa = [1, 0, 16, 0, .. new byte[40]];
        await Check(new RealLiveNwkArchiveFormat(), "nwk",
            [.. I(1), .. I(44), .. I(16), .. I(3), .. nwa], nwa, "00003.nwa");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MpkRawAndCompressed(bool compressed)
    {
        byte[] raw = [8, 6, 4, 2], data = compressed ? Z(raw) : raw;
        await Check(new MagesMpkArchiveFormat(), "mpk",
            [.. "MPK\0"u8, .. I(0x20000), .. I(1), .. new byte[52], .. I(compressed ? 1 : 0), .. I(0),
             .. L(320), .. L(data.Length), .. L(4), .. Field("a", 224), .. data], raw);

        // Some CHAOS;CHILD archives include a final all-zero 256-byte table slot.
        byte[] raw2 = [3, 1, 4, 1], sentinelData = compressed ? Z(raw2) : raw2;
        await Check(new MagesMpkArchiveFormat(), "mpk-sentinel",
            [.. "MPK\0"u8, .. I(0x20000), .. I(2), .. new byte[52], .. I(compressed ? 1 : 0), .. I(0),
             .. L(576), .. L(sentinelData.Length), .. L(4), .. Field("a", 224), .. new byte[256],
             .. sentinelData], raw2);
    }

    [Fact]
    public async Task NamesAndSections()
    {
        await Check(new GameDatArchiveFormat(), "dat",
            [.. "GAMEDAT PAC2"u8, .. I(1), .. Field("a", 32), .. I(0), .. I(1), 9], [9]);
        await Check(new YukaYkcArchiveFormat(), "ykc",
            [.. Field("YKC001", 8), .. I(24), .. I(0), .. I(26), .. I(20), 97, 0,
             .. I(24), .. I(2), .. I(46), .. I(1), .. I(0), 8], [8]);
        await Check(new FpkArchiveFormat(), "pk",
            [.. "fPK "u8, .. I(79), .. "cLST"u8, .. I(36), .. I(24), .. I(1), .. I(1), .. I(0),
             .. I(0), .. I(0), .. I(1), .. "cNAM"u8, .. I(22), .. I(20), .. L(0), 97, 0,
             .. "cDAT"u8, .. I(13), .. I(12), 7], [7]);
        await Check(new AliceAldArchiveFormat(), "ald",
            [1,0,0, 2,0,0, 3,0,0, .. new byte[503], .. I(32), .. I(1), .. L(0), .. Field("a", 16), 7,
             .. new byte[223], .. I(0x14c4e), .. I(16), .. I(257), .. I(0)], [7]);
    }

    [Fact]
    public async Task AliceAldAllowsIndexOnlyMasterVolumeAndRejectsZeroedTable()
    {
        var format = new AliceAldArchiveFormat();

        // Valid index-only master volume: table_len=256 (1), ptr[1]=footer=512 (2), valid NL footer.
        byte[] indexOnly = new byte[528];
        indexOnly[0] = 1;
        indexOnly[3] = 2;
        indexOnly[256] = 13; // sample volume map entry
        "NL\x01\0\x10\0\0\0"u8.CopyTo(indexOnly.AsSpan(indexOnly.Length - 16));

        using (var src = new MemoryBinarySource(indexOnly))
        {
            Assert.True(format.Probe("master.ald", src, Default.Limits).IsMatch);
            var open = await format.OpenAsync("master.ald", src, Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(Default))
                entries.Add(e);
            Assert.Empty(entries);
        }

        // Zeroed/corrupt table (ptr[1] == 0 with no entries) must still fail.
        byte[] zeroed = new byte[528];
        zeroed[0] = 1;
        "NL\x01\0\x10\0\0\0"u8.CopyTo(zeroed.AsSpan(zeroed.Length - 16));

        using (var src = new MemoryBinarySource(zeroed))
        {
            var open = await format.OpenAsync("corrupt.ald", src, Default);
            Assert.False(open.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, open.Error!.Code);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task NsaPrefixAndLzss(int prefix)
    {
        // Literal A, followed by a three-byte overlapping copy from ring position 239.
        await Check(new NScripterArchiveFormat(), "nsa",
            [.. new byte[prefix], 0,1, 0,0,0,21, 97,0, 2, 0,0,0,0, 0,0,0,3, 0,0,0,4, 0xa0,0xbb,0xc4], [65,65,65,65]);
    }

    [Fact]
    public async Task SarBigEndian()
    {
        await Check(new NScripterArchiveFormat(), "sar", [0,1, 0,0,0,16, 97,0, 0,0,0,0, 0,0,0,2, 9,2], [9,2]);
    }

    [Fact]
    public async Task CrmUsesPhysicalOrder()
    {
        using var s = new MemoryBinarySource((byte[])[.. "CRXB"u8, .. I(1), .. I(2), .. I(0),
            .. I(83), .. I(0), .. Field("a", 24), .. I(80), .. I(0), .. Field("b", 24), 1,2,3,4]);
        await using var session = (await new CrmArchiveFormat().OpenAsync("x.crm", s, Default)).Value;
        using var first = (await session.OpenEntrySourceAsync(new(0), Default)).Value;
        using var second = (await session.OpenEntrySourceAsync(new(1), Default)).Value;
        Assert.Equal(4, first.ReadUInt8(0));
        Assert.Equal(3, second.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    public async Task NoaUnavailableEntriesCannotBeRead(int encoding)
    {
        byte[] file = [.. Field("Entis\x1a", 16), .. Field("ERISA-Archive", 48), .. "DirEntry"u8, .. L(46),
            .. I(1), .. L(1), .. I(0), .. I(encoding), .. L(62), .. L(0), .. I(0), .. I(2), 97,0,
            .. "filedata"u8, .. L(1), 5];
        if (encoding == 0) { await Check(new EntisNoaArchiveFormat(), "noa", file, [5]); return; }
        using var s = new MemoryBinarySource(file);
        await using var session = (await new EntisNoaArchiveFormat().OpenAsync("x.noa", s, Default)).Value;
        await foreach (var e in session.EnumerateEntriesAsync(Default))
        {
            Assert.Equal(ArchiveEntryCapabilities.None, e.Capabilities);
            Assert.Contains("unavailableReason", e.Metadata!.Keys);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, (await session.OpenEntrySourceAsync(e.Id, Default)).Error!.Code);
        }
    }
}
