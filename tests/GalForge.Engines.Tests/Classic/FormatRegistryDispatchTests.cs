using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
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
    public void PositivePayloadsMatchLinearAcrossNamesAlternatesTruncationsAndLimits()
    {
        (string FileName, byte[] Payload, string Expected, bool ContentDetected)[] fixtures =
        [
            ("image.png", Pad(Png), "image.standard.magic", true),
            ("image.jpg", Pad([0xFF, 0xD8, 0xFF, 0xE0]), "image.standard.magic", true),
            ("image.bmp", Pad([66, 77, .. new byte[12], 40]), "image.standard.magic", true),
            ("image.gif", Pad("GIF89a"u8), "image.standard.magic", true),
            ("image.webp", Pad("RIFF\0\0\0\0WEBP"u8), "image.standard.magic", true),
            ("sound.ogg", Pad(Ogg), "audio.standard.magic", true),
            ("sound.wav", Pad("RIFF\0\0\0\0WAVE"u8), "audio.standard.magic", true),
            ("sound.flac", Pad("fLaC"u8), "audio.standard.magic", true),
            ("pack.zip", CreateZipBytes(), "archive.zip", true),
            ("data.xp3", Pad(Xp3), "archive.xp3", true),
            ("scene.pck", CreateSiglusPck(), "archive.siglus.pck", false),
            ("sprite.g00", [0, 1, 0, 1, 0, 9, 0, 0, 0, 3, 0, 0, 0, 0], "image.g00", false),
            ("data.arc", CreateBgiArc("PackFile    "), "archive.bgi.arc", true),
            ("data.int", CreateCatSystem2Int(), "archive.catsystem2.int", true),
            ("adv.arc", CreateAdvHdArc(), "archive.advhd.arc", false),
            ("sprite.pna", Pad([.. "PNAP"u8, .. new byte[12], 1]), "image.advhd.pna", true),
            ("esc.bin", Pad("ESC-ARC2"u8), "archive.escude.bin", true),
            ("maj.arc", Pad("MajiroArcV3.000\0"u8), "archive.majiro.arc", true),
            ("nex.pac", CreateNexasPac(), "archive.nexas.pac", true),
            ("yur.ypf", CreateYurisYpf(), "archive.yuris.ypf", true),
            ("game.rpa", Pad("RPA-3.0 0000000000000022 00000000\n"u8), "archive.renpy.rpa", true),
            ("game.pck", CreateGodotPck(2), "archive.godot.pck", true)
        ];

        int[] truncationLengths = [0, 1, 2, 3, 4, 7, 8, 12, 16, 20, 24, 32];
        int[] probeBudgets = [0, 1, 2, 3, 4, 8, 16, 32];

        foreach (var (fileName, payload, expected, contentDetected) in fixtures)
        {
            // (a) Normal filename
            if (expected == "image.standard.magic")
                Check(fileName, payload);
            else
                Check(fileName, payload, expected);

            // (b) Renamed .bin and extensionless
            string? renamedExpected = contentDetected ? expected : null;
            Check("renamed.bin", payload, renamedExpected);
            Check("renamed", payload, renamedExpected);

            // (c) Truncated headers
            foreach (int length in truncationLengths)
            {
                if (length >= payload.Length) continue;
                Check(fileName, payload[..length]);
            }

            // (d) Reduced ResourceLimits budgets
            foreach (int budget in probeBudgets)
                Check(fileName, payload, limits: Limits with { MaxProbeBytes = budget });
            Check(fileName, payload, limits: Limits with { MaxEntryCount = 0 });
            Check(fileName, payload, limits: Limits with { MaxIndexBytes = 16 });
        }

        // (c) Alternate format headers
        (string FileName, byte[] Payload, string Expected, bool ContentDetected)[] alternates =
        [
            ("bgi2.arc", CreateBgiArc("BURIKO ARC20"), "archive.bgi.arc", true),
            ("esc1.bin", Pad("ESC-ARC1"u8), "archive.escude.bin", true),
            ("maj2.arc", Pad("MajiroArcV2.000\0"u8), "archive.majiro.arc", true),
            ("rpa2.rpa", Pad("RPA-2.0 0000000000000022\n"u8), "archive.renpy.rpa", true),
            ("godot1.pck", CreateGodotPck(1), "archive.godot.pck", true),
            ("godot3.pck", CreateGodotPck(3), "archive.godot.pck", true),
            ("godot99.pck", CreateGodotPck(99), "archive.godot.pck", true),
            ("voice.ovk", CreateSiglusOvk(), "archive.siglus.pck", false),
            ("legacy.arc", CreateAdvHdLegacyArc(), "archive.advhd.arc", false),
            ("old.gif", Pad("GIF87a"u8), "image.standard.magic", true)
        ];

        foreach (var (fileName, payload, expected, contentDetected) in alternates)
        {
            if (expected == "image.standard.magic")
                Check(fileName, payload);
            else
                Check(fileName, payload, expected);

            Check("renamed.bin", payload, contentDetected ? expected : null);
            Check("renamed", payload, contentDetected ? expected : null);
            Check(fileName, payload, limits: Limits with { MaxProbeBytes = 4 });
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

        Check("scene.PCK", CreateSiglusPck(), "archive.siglus.pck");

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
    public void TwentyFourEqualConfidenceProbesPreserveAscendingRegistrationOrder()
    {
        var log = new List<string>();
        var registry = new FormatRegistry();
        string[] expectedOrder = new string[24];
        for (int i = 0; i < 24; i++)
        {
            string id = $"tie-{i:D2}";
            expectedOrder[i] = id;
            (FormatProbeHints hints, string[] exts) = (i % 5) switch
            {
                0 => (FormatProbeHints.ByExtension, new[] { ".png" }),
                1 => (FormatProbeHints.FromMagic(Png), new[] { ".bin" }),
                2 => (new FormatProbeHints(MagicWordsLE: [0x5089]), Array.Empty<string>()),
                3 => (new FormatProbeHints(MagicDwordsLE: [0x474E5089], MagicWordsLE: [0x5089], RequiresKnownExtension: true), new[] { "PNG", ".png" }),
                _ => (FormatProbeHints.None, Array.Empty<string>())
            };
            registry.AddImageDecoder(new Spy(id, log, hints, exts));
        }

        using var source = new MemoryBinarySource(Png);

        Assert.Equal("tie-00", registry.MatchImage("sample.PNG", source, Limits)?.Decoder.FormatId);
        Assert.Equal("tie-00", registry.MatchImageLinear("sample.PNG", source, Limits)?.Decoder.FormatId);

        var indexed = registry.ProbeAll("sample.PNG", source, Limits, linear: false, out _);
        var linear = registry.ProbeAll("sample.PNG", source, Limits, linear: true, out _);
        Assert.Equal(expectedOrder, indexed.Select(x => x.Probe.FormatId));
        Assert.Equal(expectedOrder, linear.Select(x => x.Probe.FormatId));

        // Verify mixed confidences across categories sort by confidence descending, then registration ordinal ascending.
        registry.AddArchiveFormat(new ArchiveSpy("high-arc", 0.95));
        registry.AddTextDecoder(new TextSpy("low-txt", 0.50));
        string[] mixedExpected = ["high-arc", .. expectedOrder, "low-txt"];
        Assert.Equal(mixedExpected, registry.ProbeAll("sample.PNG", source, Limits, linear: false, out _).Select(x => x.Probe.FormatId));
        Assert.Equal(mixedExpected, registry.ProbeAll("sample.PNG", source, Limits, linear: true, out _).Select(x => x.Probe.FormatId));
    }

    [Fact]
    public async Task ConcurrentRegistrationAndSnapshotEnumerationNeverThrow()
    {
        var registry = new FormatRegistry();
        using var source = new MemoryBinarySource(Png);
        using var stop = new CancellationTokenSource();
        int writerCount = 0;

        Task writer = Task.Run(() =>
        {
            for (int i = 0; i < 150; i++)
            {
                string id = $"concurrent-{i}";
                registry.AddArchiveFormat(new ArchiveSpy(id, 0.5));
                registry.AddArchiveWriter(new DummyArchiveWriter(id, ".arc"));
                registry.AddImageDecoder(new CachedSpy(id, FormatProbeHints.ByExtension, ".png"));
                registry.AddImageEncoder(new DummyImageEncoder(id, ".png"));
                registry.AddTextEncoder(new DummyTextEncoder(id, ".txt"));
                Interlocked.Increment(ref writerCount);
            }
            stop.Cancel();
        });

        Task[] readers = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(() =>
        {
            _ = readerIndex;
            while (!stop.IsCancellationRequested)
            {
                _ = registry.ArchiveFormats.Count;
                foreach (var x in registry.ArchiveFormats) _ = x.FormatId;
                foreach (var x in registry.ArchiveWriters) _ = x.FormatId;
                foreach (var x in registry.ImageDecoders) _ = x.FormatId;
                foreach (var x in registry.ImageEncoders) _ = x.FormatId;
                foreach (var x in registry.AudioDecoders) _ = x.FormatId;
                foreach (var x in registry.SpriteMetadataReaders) _ = x.FormatId;
                foreach (var x in registry.TextDecoders) _ = x.FormatId;
                foreach (var x in registry.TextEncoders) _ = x.FormatId;
                foreach (var x in registry.AnimationProviders) _ = x.FormatId;

                _ = registry.FindArchiveWriter(".arc");
                _ = registry.WritersForExtension(".arc").Count();
                _ = registry.FindImageEncoder(".png");
                _ = registry.EncodersForExtension(".png").Count();
                _ = registry.FindTextEncoder(".txt");
                _ = registry.TextEncodersForExtension(".txt").Count();
                _ = registry.ProbeAll("sample.png", source, Limits);
            }
        })).ToArray();

        await Task.WhenAll([writer, .. readers]);
        Assert.Equal(150, Volatile.Read(ref writerCount));
        Assert.Equal(150, registry.ArchiveFormats.Count);
        Assert.Equal(150, registry.ArchiveWriters.Count);
        Assert.Equal(150, registry.ImageDecoders.Count);
        Assert.Equal(150, registry.ImageEncoders.Count);
        Assert.Equal(150, registry.TextEncoders.Count);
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
    public void ProbeAllAllocationMeasurement()
    {
        var r = Registry;
        byte[] noise = new byte[512];
        new Random(125).NextBytes(noise);
        (string Name, MemoryBinarySource Source)[] samples =
        [
            ("a.png", new MemoryBinarySource(Pad(Png))),
            ("b.ogg", new MemoryBinarySource(Pad(Ogg))),
            ("c.xp3", new MemoryBinarySource(Pad(Xp3))),
            ("noise", new MemoryBinarySource(noise)),
            ("renamed.bin", new MemoryBinarySource(Pad(Png))),
            ("scene.pck", new MemoryBinarySource(CreateSiglusPck()))
        ];

        try
        {
            const int warmup = 20;
            const int iterations = 200;

            foreach (var (name, source) in samples)
            {
                for (int i = 0; i < warmup; i++)
                {
                    r.ProbeAll(name, source, Limits, linear: false, out _);
                    r.ProbeAll(name, source, Limits, linear: true, out _);
                }

                long beforeIndexed = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < iterations; i++)
                    r.ProbeAll(name, source, Limits, linear: false, out _);
                long indexedBytes = GC.GetAllocatedBytesForCurrentThread() - beforeIndexed;

                long beforeLinear = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < iterations; i++)
                    r.ProbeAll(name, source, Limits, linear: true, out _);
                long linearBytes = GC.GetAllocatedBytesForCurrentThread() - beforeLinear;

                double indexedPerCall = (double)indexedBytes / iterations;
                double linearPerCall = (double)linearBytes / iterations;
                output.WriteLine($"{name}: indexed {indexedPerCall:F1} B/call, linear {linearPerCall:F1} B/call");
                Assert.True(indexedPerCall < linearPerCall,
                    $"Expected indexed allocation ({indexedPerCall:F1} B/call) < linear ({linearPerCall:F1} B/call) for {name}.");
            }

            // Measure pure FormatRegistry dispatch overhead with cached-result probes.
            var spyRegistry = new FormatRegistry()
                .AddImageDecoder(new CachedSpy("ext.png", FormatProbeHints.ByExtension, ".png"))
                .AddImageDecoder(new CachedSpy("ext.jpg", FormatProbeHints.ByExtension, ".jpg"));
            using var pngSource = new MemoryBinarySource(Pad(Png));
            using var missSource = new MemoryBinarySource(noise);

            for (int i = 0; i < warmup; i++)
            {
                _ = spyRegistry.MatchImage("sprite.PNG", pngSource, Limits);
                _ = spyRegistry.ProbeAll("sprite.bin", missSource, Limits);
            }

            long beforeMatch = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
                _ = spyRegistry.MatchImage("sprite.PNG", pngSource, Limits);
            long matchBytes = GC.GetAllocatedBytesForCurrentThread() - beforeMatch;

            long beforeMiss = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
                _ = spyRegistry.ProbeAll("sprite.bin", missSource, Limits);
            long missBytes = GC.GetAllocatedBytesForCurrentThread() - beforeMiss;

            output.WriteLine($"Pure dispatch overhead: MatchImage {matchBytes / (double)iterations:F1} B/call, " +
                $"0-match ProbeAll {missBytes / (double)iterations:F1} B/call");
            Assert.Equal(0, matchBytes);
            Assert.Equal(0, missBytes);
        }
        finally
        {
            foreach (var (_, source) in samples)
                source.Dispose();
        }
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

    private static byte[] CreateZipBytes()
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("a.txt").Open();
            entry.Write("hi"u8);
        }
        return ms.ToArray();
    }

    private static byte[] CreateSiglusPck()
    {
        byte[] siglus = new byte[128];
        siglus[0] = 84;
        siglus[52] = 84;
        siglus[56] = 1;
        siglus[60] = 92;
        siglus[68] = 96;
        siglus[72] = 1;
        siglus[76] = 104;
        return siglus;
    }

    private static byte[] CreateSiglusOvk()
    {
        byte[] ovk = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(ovk.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ovk.AsSpan(4, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(ovk.AsSpan(8, 4), 20);
        "OggS"u8.CopyTo(ovk.AsSpan(20));
        return ovk;
    }

    private static byte[] CreateBgiArc(string signature)
    {
        byte[] arc = new byte[64];
        Encoding.ASCII.GetBytes(signature).CopyTo(arc, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(12, 4), 1);
        return arc;
    }

    private static byte[] CreateCatSystem2Int()
    {
        byte[] kif = new byte[80];
        "KIF\0"u8.CopyTo(kif);
        BinaryPrimitives.WriteUInt32LittleEndian(kif.AsSpan(4, 4), 1);
        return kif;
    }

    private static byte[] CreateAdvHdArc()
    {
        byte[] arc = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(4, 4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(8, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(12, 4), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(arc.AsSpan(16, 2), 'A');
        return arc;
    }

    private static byte[] CreateAdvHdLegacyArc()
    {
        byte[] arc = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(0, 4), 1);
        arc[4] = (byte)'A';
        arc[7] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(8, 4), 10);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(12, 4), 16);
        return arc;
    }

    private static byte[] CreateNexasPac()
    {
        byte[] pac = new byte[64];
        "PAC\0"u8.CopyTo(pac);
        BinaryPrimitives.WriteUInt32LittleEndian(pac.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(pac.AsSpan(8, 4), 0);
        return pac;
    }

    private static byte[] CreateYurisYpf()
    {
        byte[] ypf = new byte[128];
        "YPF\0"u8.CopyTo(ypf);
        BinaryPrimitives.WriteUInt32LittleEndian(ypf.AsSpan(4, 4), 263);
        BinaryPrimitives.WriteUInt32LittleEndian(ypf.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ypf.AsSpan(12, 4), 64);
        return ypf;
    }

    private static byte[] CreateGodotPck(uint version)
    {
        byte[] pck = new byte[96];
        "GDPC"u8.CopyTo(pck);
        BinaryPrimitives.WriteUInt32LittleEndian(pck.AsSpan(4, 4), version);
        return pck;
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

    private sealed class CachedSpy(string id, FormatProbeHints hints, params string[] extensions)
        : IImageDecoder, IFormatProbeHints
    {
        private readonly FormatProbeResult _match = new(id, 0.9, []);
        private readonly FormatProbeResult _miss = FormatProbeResult.NoMatch(id);
        public string FormatId => id;
        public string DisplayName => id;
        public string EngineFamily => "test";
        public IReadOnlyList<string> KnownExtensions => extensions;
        public FormatProbeHints ProbeHints => hints;

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        {
            for (int i = 0; i < extensions.Length; i++)
            {
                if (virtualName.EndsWith(extensions[i], StringComparison.OrdinalIgnoreCase))
                    return _match;
            }
            return _miss;
        }

        public ValueTask<Result<DecodedImageSet>> DecodeAsync(string name, IBinarySource source, OperationContext context)
            => throw new NotSupportedException();
    }

    private sealed class ArchiveSpy(string id, double confidence) : IArchiveFormat
    {
        private readonly FormatProbeResult _result = new(id, confidence, []);
        public string FormatId => id;
        public string DisplayName => id;
        public string EngineFamily => "test";
        public IReadOnlyList<string> KnownExtensions => [];
        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) => _result;
        public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
            => throw new NotSupportedException();
    }

    private sealed class TextSpy(string id, double confidence) : ITextDecoder
    {
        private readonly FormatProbeResult _result = new(id, confidence, []);
        public string FormatId => id;
        public string DisplayName => id;
        public string EngineFamily => "test";
        public IReadOnlyList<string> KnownExtensions => [];
        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) => _result;
        public ValueTask<Result<DecodedText>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
            => throw new NotSupportedException();
    }

    private sealed class DummyArchiveWriter(string id, params string[] extensions) : IArchiveWriter
    {
        public string FormatId => id;
        public string DisplayName => id;
        public string EngineFamily => "test";
        public string DefaultExtension => extensions.FirstOrDefault() ?? ".bin";
        public IReadOnlyList<string> SupportedExtensions => extensions;
        public bool SupportsCompression => false;
        public bool SupportsEncryption => false;
        public IReadOnlyList<string> SupportedVariants => [];
        public IReadOnlyList<string> EncryptionKeyNames => [];
        public ValueTask<Result<ArchiveRepackSummary>> WriteAsync(
            IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, OperationContext context)
            => throw new NotSupportedException();
    }

    private sealed class DummyImageEncoder(string id, params string[] extensions) : IImageEncoder
    {
        public string FormatId => id;
        public string DisplayName => id;
        public string EngineFamily => "test";
        public string DefaultExtension => extensions.FirstOrDefault() ?? ".png";
        public IReadOnlyList<string> SupportedExtensions => extensions;
        public bool SupportsCompression => false;
        public bool SupportsMultiFrame => false;
        public IReadOnlyList<string> SupportedVariants => [];
        public ValueTask<Result<byte[]>> EncodeAsync(
            IReadOnlyList<DecodedImage> frames, ImageEncodeOptions options, OperationContext context)
            => throw new NotSupportedException();
    }

    private sealed class DummyTextEncoder(string id, params string[] extensions) : ITextEncoder
    {
        public string FormatId => id;
        public string DisplayName => id;
        public string EngineFamily => "test";
        public string DefaultExtension => extensions.FirstOrDefault() ?? ".txt";
        public IReadOnlyList<string> SupportedExtensions => extensions;
        public bool RequiresOriginalTemplate => false;
        public bool SupportsCompression => false;
        public IReadOnlyList<string> SupportedVariants => [];
        public IReadOnlyList<string> SupportedEncodings => [];
        public ValueTask<Result<byte[]>> EncodeAsync(
            string scriptText, ReadOnlyMemory<byte>? originalTemplate, ScriptEncodeOptions options, OperationContext context)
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
