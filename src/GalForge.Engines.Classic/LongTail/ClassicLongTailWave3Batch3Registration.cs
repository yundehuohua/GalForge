namespace GalForge.Engines.Classic;

internal static class ClassicLongTailWave3Batch3Registration
{
    internal static void RegisterMagic(Action<IArchiveFormat> add)
    {
        add(new MorningPakArchive());
        add(new MorningTtdArchive());
        add(new TailCafArchive());
        add(new TamamoPckArchive());
        add(new TopCatTcd1Archive());
        add(new TopCatTcd3Archive());
        add(new AnchorFpdArchive());
        add(new AdvRunArdArchive());
        // Register CP3 before CPF so CM3PKG CP3 archives win cleanly over CPF.
        add(new ComicPlayerCp3Archive());
        add(new ComicPlayerCpfArchive());
        add(new GssLsdArchive());
        add(new HexenhausArccArchive());
        add(new HexenhausOdioArchive());
        add(new HexenhausWagArchive());
        add(new VnMakerZipArchive());
        add(new YuukiPackageArchive());
        add(new AbelArcArchive());
        add(new AmaterasuAmiArchive());
        add(new AoiBoxArchive());
        add(new AoiMyArchive());
        add(new AoiMyUnicodeArchive());
    }

    internal static void RegisterStructural(Action<IArchiveFormat> add)
    {
        add(new MusicaMipArchive());
        add(new MusicaPakArchive());
        add(new ActgsCgArchive());
        add(new ActgsCg2Archive());
        add(new ActgsDatArchive());
        add(new BonkPackArchive());
        // Register specific Marble filename rules before generic MarbleMblArchive.
        add(new MarbleDnsArchive());
        add(new MarbleGraMblArchive());
        add(new MarbleMblArchive());
        add(new MarbleAnimArchive());
        add(new NekoNyanDatArchive());
    }

    internal static void RegisterImages(Action<IImageDecoder> add)
    {
        add(new TailCfpImage());
        add(new TailCfp2Image());
        add(new TopCatSpdImage());
        add(new ActgsPb6Image());
        add(new HexenhausImgdImage());
        add(new MarblePrsImage());
        add(new MarbleYpImage());
        add(new VnMakerPngImage());
        add(new AbelCbfImage());
        add(new AbelGpsImage());
        add(new AoiAgfImage());
    }

    internal static void RegisterAudio(Action<IAudioDecoder>? add)
    {
        if (add is null) return;
        add(new AnchorFcdAudio());
        add(new MarbleWadyAudio());
        add(new VnMakerMp3Audio());
        add(new VnMakerOggAudio());
    }
}
