using System.Buffers.Binary;
using System.Diagnostics;
using GalForge.Application;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace GalForge.Engines.Tests.Classic;

public sealed class FormatRegistryDispatchTests(ITestOutputHelper output) : IDisposable
{
    private readonly ServiceProvider _provider = GalForgeServices.BuildServiceProvider();
    private FormatRegistry Registry => _provider.GetRequiredService<FormatRegistry>();
    private static readonly ResourceLimits Limits = ResourceLimits.Default;
    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly byte[] Ogg = "OggS\0\u0002\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\u0001\u0007\u0001vorbis"u8.ToArray();
    private static readonly byte[] Xp3 = [88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1];

    public void Dispose() => _provider.Dispose();

    [Fact]
    public void RealHeadersAndRenamedFilesMatchLinearScan()
    {
        var r = Registry;
        output.WriteLine($"Registered probes: {r.ArchiveFormats.Count} archives, {r.ImageDecoders.Count} images, " +
            $"{r.AudioDecoders.Count} audio, {r.SpriteMetadataReaders.Count} sprite, {r.TextDecoders.Count} text, " +
            $"{r.AnimationProviders.Count} animations.");
        Assert.True(r.ArchiveFormats.Count >= 498 && r.ImageDecoders.Count >= 313 && r.AudioDecoders.Count >= 66);
        Assert.True(r.SpriteMetadataReaders.Count >= 6 && r.TextDecoders.Count >= 13 && r.AnimationProviders.Count >= 2);

        (string Extension, byte[] Signature, string? Expected)[] samples =
        [
            ("png", Png, "image.standard.magic"), ("jpg", [0xFF, 0xD8, 0xFF, 0xE0], "image.standard.magic"),
            ("webp", "RIFF\0\0\0\0WEBP"u8.ToArray(), "image.standard.magic"),
            ("bmp", [66, 77, .. new byte[12], 40], "image.standard.magic"),
            ("gif", "GIF89a"u8.ToArray(), "image.standard.magic"),
            ("ogg", Ogg, "audio.standard.magic"), ("wav", "RIFF\0\0\0\0WAVE"u8.ToArray(), "audio.standard.magic"),
            ("xp3", Xp3, "archive.xp3"), ("hg3", "HG-3\u000c"u8.ToArray(), "image.catsystem2.hg3"),
            ("pna", [.. "PNAP"u8, .. new byte[12], 1], "image.advhd.pna"),
            ("wip", [.. "WIPF"u8, 1, 0, 24], "image.advhd.wip"),
            ("cbg", "CompressedBG___\0"u8.ToArray(), "image.bgi"),
            ("zip", [80, 75, 3, 4], "archive.zip"), ("bundle", "UnityFS\0"u8.ToArray(), "archive.unity.bundle"),
            ("bundle", "prefix:UnityFS\0"u8.ToArray(), "archive.unity.bundle"),
            ("rpa", "RPA-3.0 0000000000000022 00000000\n"u8.ToArray(), "archive.renpy.rpa"),
            ("tlg", "TLG5.0\0raw\u001a"u8.ToArray(), null), ("pak", [0xE1, 0x12, 0x6F, 0x5A], null)
        ];

        foreach (var (extension, signature, expected) in samples)
        {
            var bytes = Pad(signature);
            Check("file." + extension, bytes);
            Check("renamed.bin", bytes, expected);
            Check("renamed", bytes, expected);
        }

        Check("file.G00", [0, 1, 0, 1, 0, 9, 0, 0, 0, 3, 0, 0, 0, 0], "image.g00");
        Check("file.RPGMVP", Pad("RPGMV"u8), "media.rpgmaker.image");
        Check("file.ogg_", Pad("RPGMV"u8), "media.rpgmaker.audio");
        Check("file.resS", Pad("raw"u8));
        Check("file.utoc", Pad("-==--==--==--==-"u8));
        byte[] footer = new byte[256];
        "STKFile0PIDX"u8.CopyTo(footer.AsSpan(^32));
        Check("file.gpk", footer);

        // Keep a corpus independent of the index, including alternate and incomplete headers.
        (string Extension, string Signature)[] headers =
        [
            ("kcap", "KCAP"), ("lac", "LAC\0"), ("pak", "PAKU"), ("ypf", "YPF\0"),
            ("tlg", "TLG6.0\0raw\u001a"), ("tlg", "TLG0.0\0sds\u001a"), ("pck", "SIGLUS"),
            ("bgi", "BurikoCompiledScriptVer1.00"), ("arc", "PackFile "), ("arc", "BURIKO ARC20"),
            ("pac", "PAC "), ("pac", "PAC1"), ("pac", "PAC0"), ("pak", "PACK"),
            ("arc", "ARC0"), ("arc", "TFA0"), ("arc", "ARC1"), ("arc", "ARC2"), ("arc", "ARC4"),
            ("arc", "MajiroArcV3.000"), ("cpk", "CPK "), ("cpz", "CPZ7"), ("cpz", "CPZ1"),
            ("cpz", "CPZ2"), ("cpz", "CPZ3"), ("npa", "NPA"), ("npk", "NPK2"), ("npk", "NPK3"),
            ("afa", "AFAH"), ("alk", "ALK0"), ("afs", "AFS\0"), ("afs", "AFS "),
            ("pfs", "pf8"), ("hfa", "HUNEXGGEFA10"), ("xpck", "XPCK"), ("ykc", "YKC001"),
            ("lib", "LIBP"), ("lib", "LIBU"), ("war", "war "), ("gar", "GAR "),
            ("acv", "ACV1"), ("gaf", "GAF4"), ("xarc", "XARC"), ("link", "LINK"),
            ("pak", "FARC"), ("mpk", "MPK\0"), ("dat", "CHERRY PACK 2.0"), ("arc", "CHERRY PACK 3.0"),
            ("dat", "MYK0"), ("dat", "CHE0"), ("gxp", "GXP\0"), ("bin", "DataPack5"),
            ("pak", "GsPack4"), ("pak", "GsPack5"), ("zip", "PK\u0007\u0008"), ("rgssad", "RGSSAD\0\u0001"),
            ("rgss3a", "RGSSAD\0\u0003"), ("pck", "GDPC\u0001"), ("rpa", "RPA-2.0 "),
            ("unity3d", "UnityWeb\0"), ("bundle", "UnityRaw\0"), ("asar", "\u0004\0\0\0"),
            ("fsb", "FSB5"), ("flac", "fLaC"), ("mp3", "ID3"), ("aiff", "FORM\0\0\0\0AIFF"),
            ("voc", "Creative Voice File\u001a"), ("hca", "HCA\0"), ("xpcm", "XPCM"),
            ("ikm", "IKM\0"), ("wst", "WST2"), ("aog", "AoiOgg"), ("esd", "ESD "),
            ("hg2", "HG-2"), ("qnt", "QNT\0"), ("ajp", "AJP\0"), ("dds", "DDS "),
            ("psd", "8BPS"), ("psb", "PSB\0"), ("psb", "mdf\0"), ("dpng", "DPNG"),
            ("eri", "Entis\u001a"), ("crx", "CRXG"), ("crx", "CRXD"), ("qoi", "qoif"),
            ("gim", "MIG.00.1PSP"), ("gim", "GIM"), ("anm", "AN20"), ("anm", "AN21"),
            ("kbp", "KBP1"), ("kbp", "KBP2"), ("mwp", "TEYL"), ("mwp", "MWP\u0010"),
            ("gpc", "GPC0"), ("rmt", "RMT "), ("alp", "ALPd"), ("tex", "TEX "),
            ("moc3", "MOC3"), ("json", "{\"Version\":3}"), ("txt", "plain text"), ("emote", "PSB\0")
        ];
        Assert.True(headers.Length + samples.Length >= 100);
        foreach (var (extension, signature) in headers)
        {
            byte[] bytes = Pad(Encoding.ASCII.GetBytes(signature));
            Check("sample." + extension, bytes);
            Check("noextension", bytes);
        }
    }

    [Fact]
    public void AlternateLayoutsAndFooterSignaturesMatchLinearScan()
    {
        Check("renamed", [4, 0, 0, 0, .. "OggS"u8], "archive.triangle.sud");
        Check("image.IAF", [1, 1, .. new byte[30]], "archive.triangle.iaf");
        Check("file.pack", [65, .. new byte[260], 1, .. new byte[5]], "archive.irrlicht.pack");
        Check("file.mc", [0, 0, 0, 0, 77, 67, 0, 0, 1, .. new byte[11]], "archive.seraphim.mc");
        Check("file.pak", [.. "KCAP"u8, 1, .. new byte[27], 40, .. new byte[7]], "archive.leaf.kcap");
        Check("file.ypf", [.. "YPF\0"u8, 7, 1, 0, 0, 1, 0, 0, 0, 64, .. new byte[100]], "archive.yuris.ypf");

        byte[] siglus = new byte[128];
        siglus[0] = siglus[52] = 84;
        siglus[56] = siglus[72] = 1;
        siglus[60] = 92;
        siglus[68] = 96;
        siglus[76] = 104;
        Check("scene.PCK", siglus, "archive.siglus.pck");

        byte[] pak = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(^44), 0x5A6F12E1);
        pak[^40] = 3;
        pak[^28] = 8;
        Check("game.PAK", pak, "archive.unreal.pak");
        Check("game.bin", pak);
    }

    [Fact]
    public void EveryRegisteredBucketMatchesLinearScan()
    {
        var r = Registry;
        IFormatProbe[] probes = [.. r.ArchiveFormats, .. r.ImageDecoders, .. r.AudioDecoders,
            .. r.SpriteMetadataReaders, .. r.TextDecoders, .. r.AnimationProviders];
        foreach (var probe in probes)
        {
            if (probe is not IFormatProbeHints hinted) continue;
            var hints = hinted.ProbeHints;
            string name = "item" + probe.KnownExtensions.FirstOrDefault();
            foreach (uint magic in hints.MagicDwordsLE ?? [])
            {
                byte[] bytes = new byte[256];
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, magic);
                Check(name, bytes);
            }
            foreach (ushort magic in hints.MagicWordsLE ?? [])
            {
                byte[] bytes = new byte[256];
                BinaryPrimitives.WriteUInt16LittleEndian(bytes, magic);
                Check(name, bytes);
            }
            if (hints.RequiresKnownExtension)
                foreach (string ext in probe.KnownExtensions)
                    Check("item" + ext.ToUpperInvariant(), new byte[256]);
        }
    }

    [Fact]
    public void ShortInputsNoiseAndSmallBudgetsMatchLinearScan()
    {
        string[] names = ["file", "x.bin", "x.PnG", "x.arc", "x.dat", "x.ogg", "x.pak", "x.g00", "x.txt", "x.XP3"];
        for (int length = 0; length < 16; length++)
        {
            Check("short.xp3", Pad(Xp3)[..length]);
            Check("short", Pad(Png)[..length]);
            Check("short.ogg", Ogg[..length]);
        }
        var random = new Random(77293);
        for (int i = 0; i < 120; i++)
        {
            byte[] data = new byte[random.Next(1, 2048)];
            random.NextBytes(data);
            Check(names[i % names.Length], data);
        }
        for (int budget = 0; budget <= 4; budget++)
            Check("tiny.bin", Pad(Ogg), limits: Limits with { MaxProbeBytes = budget });
    }

    [Fact]
    public void OverlappingBucketsDeduplicateInRegistrationOrderAndPreserveTies()
    {
        var log = new List<string>();
        var registry = new FormatRegistry()
            .AddImageDecoder(new Spy("ext", log, FormatProbeHints.ByExtension, "PNG"))
            .AddImageDecoder(new Spy("fallback", log, FormatProbeHints.None))
            .AddImageDecoder(new Spy("overlap", log, new([0x474E5089], [0x5089], true), ".PNG", "png"))
            .AddImageDecoder(new Spy("word", log, new(MagicWordsLE: [0x5089])))
            .AddImageDecoder(new Spy("other", log, new(MagicDwordsLE: [0x12345678])))
            .AddImageDecoder(new Spy("dword", log, new(MagicDwordsLE: [0x474E5089])))
            .AddImageDecoder(new Spy("missing", log, FormatProbeHints.ByExtension))
            .AddImageDecoder(new Spy("short", log, new(MinLength: 9)));
        using var source = new MemoryBinarySource(Png);
        string[] order = ["ext", "fallback", "overlap", "word", "dword", "missing"];
        Assert.Equal("ext", registry.MatchImage("folder/image.pNg", source, Limits)?.Decoder.FormatId);
        Assert.Equal(order, log);
        log.Clear();
        var all = registry.ProbeAll("image.PNG", source, Limits);
        Assert.Equal(order, log);
        Assert.Equal(order, all.Select(x => x.Probe.FormatId));

        log.Clear();
        using var word = new MemoryBinarySource(Png[..2]);
        registry.MatchImage("renamed", word, Limits);
        Assert.Equal(["fallback", "overlap", "word", "missing"], log);
    }

    [Fact]
    public void LateRegistrationInvalidatesTheSnapshotAndHonorsShortSignatures()
    {
        var log = new List<string>();
        var registry = new FormatRegistry();
        using var source = new MemoryBinarySource(new byte[] { 1, 0 });
        Assert.Empty(registry.ProbeAll("file", source, Limits));
        registry.AddImageDecoder(new Spy("dword", log, new(MagicDwordsLE: [1])));
        Assert.Null(registry.MatchImage("file", source, Limits));
        registry.AddImageDecoder(new Spy("word", log, new(MagicWordsLE: [1])));
        Assert.Equal("word", registry.MatchImage("file", source, Limits)?.Decoder.FormatId);
        using var shorter = new MemoryBinarySource(new byte[] { 1 });
        Assert.Empty(registry.ProbeAll("file", shorter, Limits));
        Assert.Equal(["word"], log);
    }

    [Fact]
    public void RegistrationDuringAProbeOnlyAffectsTheNextPass()
    {
        var registry = new FormatRegistry();
        var log = new List<string>();
        var later = new Spy("later", log, FormatProbeHints.None);
        var first = new Spy("first", log, FormatProbeHints.None)
        {
            OnProbe = () => registry.AddImageDecoder(later)
        };
        registry.AddImageDecoder(first);
        using var source = new MemoryBinarySource(Png);
        var matches = registry.ProbeAll("a", source, Limits);
        Assert.Same(first, Assert.Single(matches).Probe);
        first.OnProbe = null;
        Assert.Equal(["first", "later"], registry.ProbeAll("b", source, Limits).Select(x => x.Probe.FormatId));
    }

    [Fact]
    public void ProbeAllSharesOneReadAndFallsBackOnReadFailure()
    {
        var log = new List<string>();
        var registry = new FormatRegistry()
            .AddImageDecoder(new Spy("word", log, FormatProbeHints.FromMagic("AB"u8)))
            .AddImageDecoder(new Spy("other", log, FormatProbeHints.FromMagic("ZZ"u8)));
        using var source = new CountingSource();
        registry.ProbeAll("a", source, Limits);
        Assert.Equal(1, source.Reads);
        Assert.Equal(["word"], log);
        log.Clear();
        source.Fail = true;
        registry.ProbeAll("b", source, Limits);
        Assert.Equal(["word", "other"], log);
    }

    [Fact]
    public void ProbeCallReductionAndThroughput()
    {
        var r = Registry;
        byte[] noise = new byte[512];
        new Random(125).NextBytes(noise);
        (string Name, byte[] Data)[] samples =
            [("a.png", Pad(Png)), ("b.ogg", Pad(Ogg)), ("c.xp3", Pad(Xp3)), ("noise", noise)];
        foreach (var (name, data) in samples)
        {
            using var source = new MemoryBinarySource(data);
            r.ProbeAll(name, source, Limits, linear: true, out int total);
            r.ProbeAll(name, source, Limits, linear: false, out int indexed);
            output.WriteLine($"{name}: {indexed}/{total} calls ({(double)indexed / total:P2})");
            Assert.True(indexed < 0.35 * total, $"{name}: {indexed}/{total}");
        }

        double Measure(bool linear, int rounds)
        {
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < rounds; i++)
                foreach (var (name, data) in samples)
                {
                    using var source = new MemoryBinarySource(data);
                    r.ProbeAll(name, source, Limits, linear, out _);
                }
            return timer.Elapsed.TotalSeconds;
        }

        Measure(true, 20);
        Measure(false, 20);
        const int rounds = 100;
        double baseline = 0, indexedTime = 0;
        for (int i = 0; i < 6; i++)
        {
            bool linearFirst = i % 2 == 0;
            double first = Measure(linearFirst, rounds);
            double second = Measure(!linearFirst, rounds);
            baseline += linearFirst ? first : second;
            indexedTime += linearFirst ? second : first;
        }
        int passes = 6 * rounds * samples.Length;
        output.WriteLine($"{passes} ProbeAll passes each: linear {passes / baseline:F0}/s, " +
            $"indexed {passes / indexedTime:F0}/s, {baseline / indexedTime:F2}x.");
    }

    private static byte[] Pad(ReadOnlySpan<byte> header)
    {
        byte[] bytes = new byte[512];
        header.CopyTo(bytes);
        return bytes;
    }

    private void Check(string name, byte[] bytes, string? expected = null, ResourceLimits? limits = null)
    {
        var r = Registry;
        limits ??= Limits;
        using var source = new MemoryBinarySource(bytes);
        var baseline = r.ProbeAll(name, source, limits, linear: true, out _);
        var indexed = r.ProbeAll(name, source, limits);
        if (expected is not null) Assert.Contains(baseline, x => x.Probe.FormatId == expected);
        Assert.Equal(baseline.Select(Signature), indexed.Select(Signature));
        Compare(r.MatchArchiveLinear(name, source, limits), r.MatchArchive(name, source, limits));
        Compare(r.MatchImageLinear(name, source, limits), r.MatchImage(name, source, limits));
        Compare(r.MatchAudioLinear(name, source, limits), r.MatchAudio(name, source, limits));
        Compare(r.MatchSpriteMetadataLinear(name, source, limits), r.MatchSpriteMetadata(name, source, limits));
        Compare(r.MatchTextLinear(name, source, limits), r.MatchText(name, source, limits));
        Compare(r.MatchAnimationLinear(name, source, limits), r.MatchAnimation(name, source, limits));

        static (string, string, double, bool, bool, string?) Signature((IFormatProbe Probe, FormatProbeResult Result) match)
            => (match.Probe.FormatId, match.Result.FormatId, match.Result.Confidence, match.Result.IsProtected,
                match.Result.IsUnsupportedVariant, match.Result.VariantHint);

        static void Compare<T>((T Probe, FormatProbeResult Result)? linear, (T Probe, FormatProbeResult Result)? fast)
            where T : class, IFormatProbe
        {
            Assert.Same(linear?.Probe, fast?.Probe);
            Assert.Equal(linear?.Result.FormatId, fast?.Result.FormatId);
            Assert.Equal(linear?.Result.Confidence, fast?.Result.Confidence);
        }
    }

    private sealed class Spy(string id, List<string> log, FormatProbeHints hints, params string[] extensions)
        : IImageDecoder, IFormatProbeHints
    {
        public Action? OnProbe { get; set; }
        public string FormatId => id;
        public string DisplayName => id;
        public string EngineFamily => "test";
        public IReadOnlyList<string> KnownExtensions => extensions;
        public FormatProbeHints ProbeHints => hints;

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        {
            log.Add(id);
            OnProbe?.Invoke();
            return new(id, 0.9, []);
        }

        public ValueTask<Result<DecodedImageSet>> DecodeAsync(string name, IBinarySource source, OperationContext context)
            => throw new NotSupportedException();
    }

    private sealed class CountingSource : IBinarySource
    {
        public long Length => 4;
        public int Reads { get; private set; }
        public bool Fail { get; set; }

        public int ReadAt(long offset, Span<byte> destination)
        {
            Reads++;
            if (Fail) throw new IOException();
            "ABCD"u8.CopyTo(destination);
            return 4;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IBinarySource Slice(long offset, long length) => throw new NotSupportedException();
        public Stream OpenRead() => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => default;
    }
}
