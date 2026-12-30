using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public partial class ClassicLongTailTests
{
    private static readonly Dictionary<string, IFormatProbe> Formats = Collect();

    private static Dictionary<string, IFormatProbe> Collect()
    {
        var all = new List<IFormatProbe>();
        ClassicLongTailRegistration.RegisterMagic(all.Add);
        ClassicLongTailRegistration.RegisterStructural(all.Add);
        ClassicLongTailRegistration.RegisterImages(all.Add);
        ClassicLongTailRegistration.RegisterAudio(all.Add);
        return all.ToDictionary(f => f.FormatId, StringComparer.OrdinalIgnoreCase);
    }

    private static readonly byte[] Sample = [1, 2, 3, 4];

    private static byte[] Be(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Make(int size, params (int Offset, object Value)[] parts)
    {
        var data = new byte[size];
        foreach (var (p, value) in parts)
        {
            byte[] bytes = value switch
            {
                string text => Encoding.ASCII.GetBytes(text),
                int number => I(number),
                byte[] raw => raw,
                _ => throw new ArgumentException()
            };
            bytes.CopyTo(data, p);
        }
        return data;
    }

    public static IEnumerable<object[]> ArchiveCases()
    {
        const string file = "a.bin";
        static object[] Case(string id, string name, byte[] data, string path = file, byte[]? expected = null) =>
            ["archive." + id, name, data, path, expected ?? Sample];

        yield return Case("abogado.pak", "a.pak", Make(80, (0, 1), (4, file), (68, 76), (72, 4), (76, Sample)));
        byte[] index = Z(Make(32, (0, file), (28, 4)));
        yield return Case("csware.dat", "a.dat", [.. I(1), .. I(index.Length), .. index, .. Sample]);
        byte[] compressed = Z(Sample);
        yield return Case("densdk.daf1", "a.dat", Make(52 + compressed.Length, (0, "DAF1"), (4, 20),
            (8, 1), (16, 52), (20, 32), (24, 52), (28, compressed.Length), (32, 4), (40, 1), (44, file), (52, compressed)));
        yield return Case("ffa.m2", "a.arc", Make(64, (0, "M2TYPE_WAV"), (16, Sample), (20, file),
            (36, 16), (40, 4), (52, 24), (56, 1)));
        yield return Case("ism.isa", "a.isa", Make(52, (0, "ISM ARCHIVED"), (12, 1), (16, file),
            (32, 48), (36, 4), (48, Sample)));
        yield return Case("ism.isa", "a.isa", Make(84, (0, "ISM ENGLISH "), (12, 65537), (16, file),
            (68, 80), (72, 4), (80, Sample)));
        foreach (string signature in new[] { "MIK01\x1a", "USG01\x1a", "BLD012\x1a" })
            yield return Case(signature[0] == 'B' ? "bellda.bld" : "maika.mik01", "a.dat",
                Make(36, (0, signature), (8, 1), (10, 20), (16, Sample), (20, file), (32, 4)));
        foreach (int variant in new[] { 1, 2 })
        {
            byte[] bpr = [.. Encoding.ASCII.GetBytes("BPR0" + variant), (byte)(variant == 1 ? 1 : 3),
                .. I(3), 22, 0, .. I(1), 19, 255];
            byte[] lz = [255, .. bpr[..8], 255, .. bpr[8..16], 255, .. bpr[16..]];
            int pos = 26 + lz.Length;
            yield return Case("maika.mik01", "a.mik", Make(pos + 16, (0, "MIK01\x1a"), (8, 1), (10, pos),
                (16, "C1"), (18, lz.Length), (26, lz), (pos, file), (pos + 12, pos - 16)), file, [22, 22, 22, 19]);
        }
        yield return Case("cromwell.pak", "a.pak", Make(40 + compressed.Length, (0, "Graphic PackData"),
            (16, 1), (20, file), (32, 40), (36, 4), (40, compressed)));
        yield return Case("cromwell.opk", "a.opk", Make(40, (0, "VoiceOggPackFile"), (16, 1), (20, 28),
            (24, 32), (28, Sample), (32, "a")), "a.ogg");
        yield return Case("nipponichi.casn", "a.dat", Make(60, (0, "CASN"), (4, Be(1)), (40, Be(56)),
            (44, Be(4)), (48, file), (56, Sample)));
        yield return Case("nipponichi.psfs", "a.dat", Make(100, (0, "PS_FS_V1"), (8, Be(1)), (16, file),
            (68, Be(20)), (76, Be(80)), (96, Sample)));
        yield return Case("ads.pog", "a.pog", Make(46, (0, "POG"), (4, 28), (8, 1), (16, 24),
            (20, 28), (24, Sample), (32, 10), (40, file)));
        yield return Case("seraphim.voice", "Voice1.dat", Make(10, (0, 1), (2, 6), (6, "RIFF")),
            "00000.wav", "RIFF"u8.ToArray());
        yield return Case("seraphim.voice", "Voicepac.dat", Make(22, (0, 1), (6, 18), (10, 4), (18, "OggS")),
            "00000.ogg", "OggS"u8.ToArray());
        yield return Case("youkai.group", "a.dat", Make(308, (0, 1), (32, file), (288, 4), (292, 304), (304, Sample)));
        yield return Case("youkai.group", "a.dat", Make(344, (0, 1), (32, file + ".pr3"), (288, 40),
            (292, 304), (304, "ACMPRS03"), (324, 4), (328, 1), (340, Sample)));
        yield return Case("youkai.group", "a.dat", Make(344, (0, 1), (32, file + ".pr3"), (288, 40),
            (292, 304), (304, "PRS06X"), (324, 4), (340, new byte[] { 1, 22, 0xee, 0xf0 })), file, [22, 22, 22, 22]);
        yield return Case("youkai.voice", "a.dat", Make(276, (0, 272), (4, 1), (8, file), (264, 4), (268, 272), (272, Sample)));
        yield return Case("youkai.sound", "a.dat", Make(268, (0, 1), (4, file), (260, 4), (264, Sample)));
        byte[] grx = Grx();
        yield return Case("umesoft.mgx", "a.grx", [.. "MGX\x1a"u8, .. I(1), .. I(12), .. grx], "a#0000.GRX", grx);
        yield return Case("triangle.bmx", "a.bmx", [.. I(1), .. I(12), .. I(16), .. Sample], "a#0000");
        byte[] face = Tri("fACE", Sample);
        yield return Case("triangle.bmx", "a.fx", [.. I(1), .. I(12), .. I(12 + face.Length), .. face], "a#0000");
        foreach (int version in new[] { 0, 1 })
        {
            byte[] wav = ClassicWavHelper.CreatePcmWav(Sample, version == 0 ? 44100u : 22050u, version == 0 ? 2 : 1, 16, 1024);
            yield return Case("tanaka.wsm" + version, "a.wsm", Make(44, (0, "WSM" + version), (4, 40),
                (8, 1), (16, 20), (20, "\x03" + "a"), (25, new byte[] { 1, 16 }), (27, 22050),
                (31, 40), (35, 4), (40, Sample)), "a.wav", wav);
        }
        foreach (int version in new[] { 2, 3 })
        {
            byte[] sound = [.. new byte[20], .. Sample];
            yield return Case("tanaka.wsm2", "a.wsm", Make(152, (0, "WSM" + version), (4, 64), (12, 1),
                (16, 32), (20, 1), (64, 4), (69, "\x04" + "a"), (96, 148), (100, 2),
                (104, version == 3 ? 2 : 4), (128, sound)), "a.wav", sound);
        }
        yield return Case("tanaka.wsm4", "a.wsm", Make(184, (0, "WSM4"), (4, 180), (12, 1),
            (16, 144), (20, 1), (68, file), (144, 180), (148, 4), (180, Sample)));
    }

    [Theory]
    [MemberData(nameof(ArchiveCases))]
    public async Task ExtractAndRejectBadDirectory(string id, string name, byte[] input, string path, byte[] expected)
    {
        var format = Assert.IsAssignableFrom<IArchiveFormat>(Formats[id]);
        using var s = new MemoryBinarySource(input);
        Assert.True(format.Probe(name, s, Default.Limits).IsMatch, id);
        var opened = await format.OpenAsync(name, s, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default)) entries.Add(entry);
        var e = Assert.Single(entries);
        Assert.Equal(path, e.NormalizedPath);
        var read = await session.OpenEntrySourceAsync(e.Id, Default);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var payload = read.Value;
        Assert.Equal(expected, await payload.ReadAllBytesBoundedAsync(65536));

        using var truncated = new MemoryBinarySource(input[..Math.Min(12, input.Length - 1)]);
        Assert.False((await format.OpenAsync(name, truncated, Default)).IsSuccess);
        Assert.False((await format.OpenAsync(name, s, new() { Limits = Default.Limits with { MaxEntryCount = 0 } })).IsSuccess);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await format.OpenAsync(name, s, new() { CancellationToken = new(true) }));
    }

    [Fact]
    public async Task RejectInvalidSecondRangeAndCorruptCompressedPayload()
    {
        var pak = (IArchiveFormat)Formats["archive.abogado.pak"];
        byte[] two = Make(156, (0, 2), (4, "a"), (68, 148), (72, 4), (76, "b"), (140, 152), (144, 5));
        using var badRange = new MemoryBinarySource(two);
        Assert.True(pak.Probe("bad.pak", badRange, Default.Limits).IsMatch);
        Assert.False((await pak.OpenAsync("bad.pak", badRange, Default)).IsSuccess);

        var zlib = (IArchiveFormat)Formats["archive.cromwell.pak"];
        var compressed = Z(Sample);
        compressed[^1] ^= 1;
        using var input = new MemoryBinarySource(Make(40 + compressed.Length, (0, "Voice PackData. "),
            (16, 1), (20, "voice"), (32, 40), (36, 4), (40, compressed)));
        await using var session = (await zlib.OpenAsync("bad.pak", input, Default)).Value;
        var read = await session.OpenEntrySourceAsync(new ArchiveEntryId(0), Default);
        Assert.False(read.IsSuccess);
    }

    [Fact]
    public async Task DelayedEntryReadsPreserveOffsetsAndCheckOutputBudget()
    {
        var format = (IArchiveFormat)Formats["archive.cromwell.pak"];
        byte[] first = Z(Sample), second = Z([5, 6]);
        using var input = new MemoryBinarySource(Make(60 + first.Length + second.Length, (0, "Graphic PackData"),
            (16, 2), (20, "a"), (32, 60), (36, 4), (40, "b"), (52, 60 + first.Length), (56, 2),
            (60, first), (60 + first.Length, second)));
        await using var session = (await format.OpenAsync("two.pak", input, Default)).Value;
        using var b = (await session.OpenEntrySourceAsync(new ArchiveEntryId(1), Default)).Value;
        using var a = (await session.OpenEntrySourceAsync(new ArchiveEntryId(0), Default)).Value;
        Assert.Equal(Sample, a.ReadBytesAt(0, 4));
        Assert.Equal(new byte[] { 5, 6 }, b.ReadBytesAt(0, 2));
        var limited = new OperationContext { Limits = Default.Limits with { MaxExtractionBytes = 3 } };
        var denied = await session.OpenEntrySourceAsync(new ArchiveEntryId(0), limited);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, denied.Error?.Code);
    }

    [Fact]
    public async Task RejectDescendingOffsetsAndOverlongRuns()
    {
        using var offsets = new MemoryBinarySource(Make(40, (0, "MGX\x1a"), (4, 2), (8, 20), (12, 16)));
        Assert.False((await new UmeMgx().OpenAsync("a.grx", offsets, Default)).IsSuccess);
        byte[] image = Grx();
        image[16] = 9; // two literals in a one-pixel row
        using var source = new MemoryBinarySource(image);
        Assert.False((await new UmeGrx("GRX").DecodeAsync("a.grx", source, Default)).IsSuccess);
        byte[] wv = Make(20, (0, "WV5A"), (4, 1), (6, 22050), (10, 1), (14, 1), (18, new byte[] { 4, 1 }));
        using var sound = new MemoryBinarySource(wv);
        Assert.False((await new MaikaWv5().DecodeAsync("bad.wv5", sound, Default)).IsSuccess);
    }

    [Fact]
    public void CoverageIncludesEveryNewRegistration()
    {
        var ids = ArchiveCases().Concat(ImageCases()).Concat(AudioCases()).Select(row => (string)row[0])
            .Concat(ClassicLongTailWave2Tests.CoveredFormatIds)
            .Distinct();
        Assert.Equal(Formats.Keys.Order(), ids.Order());
        var registered = new List<IFormatProbe>();
        ClassicEngineRegistration.Register(registered.Add, registered.Add, registered.Add, registered.Add);
        foreach (var id in Formats.Keys) Assert.Single(registered, probe => probe.FormatId == id);
    }

    [Fact]
    public void RejectStandardMediaAndZeroesEvenWithMatchingExtensions()
    {
        byte[][] signatures = [[], [137,80,78,71,13,10,26,10], [255,216,255,224], "BM"u8.ToArray(),
            "GIF89a"u8.ToArray(), "RIFF____WAVE"u8.ToArray(), "OggS"u8.ToArray(), "ID3"u8.ToArray(),
            [255,251,144,0], [80,75,3,4], "MZ"u8.ToArray(), [127,69,76,70]];
        foreach (var format in Formats.Values)
        foreach (string ext in format.KnownExtensions)
        foreach (byte[] signature in signatures)
        {
            byte[] data = new byte[1024];
            if (signature.Length > 0)
            {
                data[30] = 1;
                "OggS"u8.CopyTo(data.AsSpan(33));
                signature.CopyTo(data, 0);
            }
            using var source = new MemoryBinarySource(data);
            Assert.False(format.Probe("Voice1" + ext, source, Default.Limits).IsMatch, format.FormatId);
        }
    }
}
