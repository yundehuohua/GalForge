namespace GalForge.Engines.Classic;

internal static class ClassicLongTailWave3Batch1Registration
{
    internal static void RegisterMagic(Action<IArchiveFormat> add)
    {
        add(new EllefinEpkArchive());
        add(new MasysMgdArchive());
        add(new MasysMgsArchive());
        add(new BlueGaleAmvArchive());
        add(new FamilyAdvCsafArchive());
        add(new MixwillArc0Archive());
        add(new StudioJikkenshitsuUmpkArchive());
        add(new SuperNekoXGpcArchive());
        add(new SviuKlzArchive());
        add(new SviuPkzArchive());
        add(new SviuMovArchive());
        add(new ApricotMpf2Archive());
    }

    internal static void RegisterStructural(Action<IArchiveFormat> add)
    {
        add(new IrrlichtArkArchive());
        add(new SeraphimArchAngelArchive());
        add(new SeraphimArchPacArchive());
        add(new SeraphimScnArchive());
        add(new SeraphimScn95Archive());
        add(new BlueGaleSnnArchive());
        add(new DogenzakaBinArchive());
        add(new DogenzakaGamedatArchive());
        add(new MiscBinArchive());
        add(new TmrHiroPacArchive());
        add(new YaneSdkDatArchive());
        add(new YaneSdkHibikiArchive());
        add(new AdsPacArchive());
        add(new GrooverPcgArchive());
    }

    internal static void RegisterImages(Action<IImageDecoder> add)
    {
        add(new BellDaCpImage());
        add(new KurumiGraImage());
        add(new MasysAgImage());
        add(new ScoopScpImage());
        add(new SeraphimCfImage());
        add(new SeraphimCtImage());
        add(new SeraphimCbImage());
        add(new SeraphimCxImage());
        add(new SuccubusGhImage());
        add(new DogenzakaRc4PngImage());
        add(new MixwillPb00Image());
        add(new StudioJikkenshitsuDatImage());
        add(new StudioJikkenshitsuGrcImage());
        add(new StudioJikkenshitsuGrdImage());
        add(new SviuGbpImage());
        add(new TmrHiroGrdImage());
        add(new BrunsEencImage());
    }

    internal static void RegisterAudio(Action<IAudioDecoder>? add)
    {
        if (add is null) return;
        add(new BrunsUm3Audio());
    }
}
